using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Quasar.Host.Contract.V1;
using Quasar.Models;
using Quasar.Services;
using Xunit;

namespace Quasar.Tests;

public sealed class ClusterHostClientTests
{
    private const string TokenVariable = "QUASAR_TEST_HOST_COMMAND_TOKEN";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task StatusQueryUsesVersionedBearerContract()
    {
        string? previous = Environment.GetEnvironmentVariable(TokenVariable);
        try
        {
            Environment.SetEnvironmentVariable(TokenVariable, "test-host-token");
            var envelope = new HostEnvelope<HostStatus>(HostProtocol.Version, DateTimeOffset.UtcNow,
                new HostStatus("executor-a", "host-a", []));
            var handler = new StubHandler(_ => Response(HttpStatusCode.OK, envelope));
            var client = new ClusterHostClient(new HttpClient(handler));

            HostEnvelope<HostStatus> result = await client.GetStatusAsync(
                Definition(), CancellationToken.None);

            Assert.Equal("host-a", result.Data.HostId);
            Assert.Equal("http://host.test:28400/host/v1/status", handler.RequestUri?.ToString());
            Assert.Equal(new AuthenticationHeaderValue("Bearer", "test-host-token"), handler.Authorization);
        }
        finally
        {
            Environment.SetEnvironmentVariable(TokenVariable, previous);
        }
    }

    [Fact]
    public async Task QueryRejectsMismatchedProtocolHeader()
    {
        string? previous = Environment.GetEnvironmentVariable(TokenVariable);
        try
        {
            Environment.SetEnvironmentVariable(TokenVariable, "test-host-token");
            var envelope = new HostEnvelope<HostStatus>(HostProtocol.Version, DateTimeOffset.UtcNow,
                new HostStatus("executor-a", "host-a", []));
            HttpResponseMessage response = Response(HttpStatusCode.OK, envelope);
            response.Headers.Remove(HostProtocol.HeaderName);
            response.Headers.Add(HostProtocol.HeaderName, "2");
            var client = new ClusterHostClient(new HttpClient(new StubHandler(_ => response)));

            ClusterHostException exception = await Assert.ThrowsAsync<ClusterHostException>(() =>
                client.GetStatusAsync(Definition(), CancellationToken.None));

            Assert.Equal(HttpStatusCode.BadGateway, exception.StatusCode);
            Assert.Equal("host_protocol_mismatch", exception.Code);
        }
        finally
        {
            Environment.SetEnvironmentVariable(TokenVariable, previous);
        }
    }

    [Fact]
    public async Task GatewayApplyUsesVersionedBearerContract()
    {
        string? previous = Environment.GetEnvironmentVariable(TokenVariable);
        try
        {
            Environment.SetEnvironmentVariable(TokenVariable, "test-host-token");
            var gateway = new GatewaySpec("demo", GatewayGoal.On, "/bundles/gateway.json",
                new string('a', 64), "config-7", [28000, 28016], "/runs/gateway", PlayerAccess: new(999, false, false));
            var envelope = new HostEnvelope<GatewayStatus>(HostProtocol.Version, DateTimeOffset.UtcNow,
                new GatewayStatus("demo", GatewayGoal.On, GatewayObservedState.Running,
                    gateway.BundleManifestSha256, gateway.ConfigRevision, gateway.Ports,
                    gateway.RunRoot, 42, DateTimeOffset.UtcNow, null));
            var handler = new StubHandler(_ => Response(HttpStatusCode.OK, envelope));
            var client = new ClusterHostClient(new HttpClient(handler));

            HostEnvelope<GatewayStatus> result = await client.ApplyGatewayAsync(
                Definition(), gateway, CancellationToken.None);

            Assert.Equal(GatewayObservedState.Running, result.Data.Observed);
            Assert.Equal(HttpMethod.Put, handler.Method);
            Assert.Equal("http://host.test:28400/host/v1/gateways/demo", handler.RequestUri?.ToString());
            Assert.Contains("\"goal\":\"On\"", handler.Body, StringComparison.Ordinal);
            Assert.Contains("\"playerAccess\":null", handler.Body, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(TokenVariable, previous);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GatewayAuthenticationUsesPrivatePolicyAndRequiresACapableHost(bool capable)
    {
        string directory = Path.Combine(Path.GetTempPath(), "host-access-" + Guid.NewGuid().ToString("N"));
        string variable = "HOST_ACCESS_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "test-host-token");
        try
        {
            var catalog = new Quasar.Services.Players.PlayerAccessCatalog(Path.Combine(directory, "access.json"));
            await catalog.SaveSettingsAsync(new() { Policies = [new() { Target = "cluster:demo", GuildId = 42, Enabled = true }] });
            var gateway = new GatewaySpec("demo", GatewayGoal.On, "/bundles/gateway.json",
                new string('a', 64), "config-7", [28016], "/runs/gateway", PlayerAccess: new(0, false, false));
            bool applied = false;
            var handler = new StubHandler(request =>
            {
                if (request.Method == HttpMethod.Get)
                    return Response(HttpStatusCode.OK, new HostEnvelope<HostStatus>(1, DateTimeOffset.UtcNow,
                        new("executor", "host", [], PlayerAccessFencing: capable)));
                applied = true;
                return Response(HttpStatusCode.OK, new HostEnvelope<GatewayStatus>(1, DateTimeOffset.UtcNow,
                    new("demo", GatewayGoal.On, GatewayObservedState.Running, gateway.BundleManifestSha256,
                        gateway.ConfigRevision, gateway.Ports, gateway.RunRoot, 42, DateTimeOffset.UtcNow, null)));
            });
            var client = new ClusterHostClient(new HttpClient(handler), playerAccess: catalog);
            var cluster = Definition();
            cluster.HostCommandTokenEnvironmentVariable = variable;
            cluster.Gateway = gateway;
            if (!capable)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => client.ApplyGatewayAsync(cluster, gateway, default));
                Assert.False(applied);
            }
            else
            {
                await client.ApplyGatewayAsync(cluster, gateway, default);
                using var body = JsonDocument.Parse(handler.Body);
                var intent = body.RootElement.GetProperty("playerAccess");
                Assert.Equal(catalog.GetSettings().Revision, intent.GetProperty("revision").GetInt64());
                Assert.True(intent.GetProperty("enabled").GetBoolean());
                Assert.True(intent.GetProperty("whitelist").GetBoolean());
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task DeploymentInputsCanTakeLongerThanAStatusQuery()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var cluster = Definition();
        string variable = "HOST_INPUTS_" + Guid.NewGuid().ToString("N");
        cluster.HostCommandTokenEnvironmentVariable = variable;
        Environment.SetEnvironmentVariable(variable, "test-host-token");
        try
        {
            var elapsed = TimeSpan.FromSeconds(45);
            var handler = new StubHandler(_ =>
            {
                clock.Advance(elapsed);
                return Response(
                    HttpStatusCode.NotFound,
                    new HostErrorEnvelope(
                        HostProtocol.Version,
                        clock.GetUtcNow(),
                        new HostError("missing", "No previous installation")
                    )
                );
            });
            var client = new ClusterHostClient(new HttpClient(handler)) { Clock = clock };
            Assert.Null(
                await client.GetDeploymentInputsAsync(cluster, new string('a', 64), default)
            );
            var error = await Assert.ThrowsAsync<ClusterHostException>(() =>
                client.GetStatusAsync(cluster, default)
            );
            Assert.Equal("host_timeout", error.Code);
            elapsed = TimeSpan.FromHours(2);
            var timeout = await Assert.ThrowsAsync<ClusterHostException>(() =>
                client.GetDeploymentInputsAsync(cluster, new string('a', 64), default)
            );
            Assert.Equal("host_timeout", timeout.Code);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    private static ClusterDefinition Definition() => new()
    {
        UniqueName = "demo",
        HostCommandUrl = "http://host.test:28400",
        HostCommandTokenEnvironmentVariable = TokenVariable,
    };

    private static HttpResponseMessage Response<T>(HttpStatusCode statusCode, T body)
    {
        var response = new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions),
                Encoding.UTF8, "application/json"),
        };
        response.Headers.Add(HostProtocol.HeaderName, HostProtocol.Version.ToString());
        return response;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public Uri? RequestUri { get; private set; }
        public AuthenticationHeaderValue? Authorization { get; private set; }
        public HttpMethod? Method { get; private set; }
        public string Body { get; private set; } = string.Empty;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri;
            Authorization = request.Headers.Authorization;
            Method = request.Method;
            Body = request.Content?.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult() ?? string.Empty;
            var response = respond(request);
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(response);
        }
    }
}
