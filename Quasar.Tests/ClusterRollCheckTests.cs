using System.Net;
using System.Net.Http.Json;
using CometWorks.ClusterGateway.AdminContract.V1;
using Magnetar.Protocol.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Host.Contract.V1;
using Quasar.Models;
using Quasar.Services;
using Xunit;

namespace Quasar.Tests;

/// <summary>SE-3067: an update asks what a roll would change, or why it is refused, before it warns the players.</summary>
public sealed class ClusterRollCheckTests : IDisposable
{
    private readonly string _token = "QSR_ROLL_CHECK_" + Guid.NewGuid().ToString("N");

    public ClusterRollCheckTests() => Environment.SetEnvironmentVariable(_token, Guid.NewGuid().ToString("N"));

    public void Dispose() => Environment.SetEnvironmentVariable(_token, null);

    [Fact]
    public async Task OneComponentPassesAndNothingIsStaged()
    {
        var handler = new Handler { Components = { ["one"] = ["plugin:A"], ["two"] = ["plugin:A"] } };
        ClusterRollCheck check = await Service(handler).CheckAsync(Cluster(), default);
        Assert.Equal("candidate", check.Candidate);
        Assert.Equal(["plugin:A"], check.Components);
        Assert.Equal(["POST one", "POST two"], handler.Calls);
    }

    [Fact]
    public async Task ASecondComponentOnAnotherHostIsRefused()
    {
        var handler = new Handler { Components = { ["one"] = ["plugin:A"], ["two"] = ["plugin:A", "mod:5"] } };
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Service(handler).CheckAsync(Cluster(), default));
        Assert.Contains("mod:5, plugin:A", refused.Message);
        Assert.Equal(["POST one", "POST two"], handler.Calls);
    }

    private static ClusterRollService Service(Handler handler)
    {
        var http = new HttpClient(handler);
        return new(null!, new ClusterGatewayClient(http), new ClusterHostClient(http), null!,
            NullLogger<ClusterRollService>.Instance);
    }

    private ClusterDefinition Cluster()
    {
        string[] hosts = ["one", "two"];
        return new()
        {
            UniqueName = "demo",
            GoalState = DedicatedServerGoalState.On,
            GatewayUrl = "http://gateway.test",
            GatewayAdminTokenEnvironmentVariable = _token,
            Gateway = new("demo", GatewayGoal.On, "/bundle", new string('a', 64), "active", [27032], "/run"),
            ActiveDeployment = new("active", [.. hosts.Select(id => new ClusterHostRevision(id, $"http://{id}.test", _token,
                new("demo", "active", new string('a', 64), new("demo", "http://gateway.test", ""), null)))], DateTimeOffset.UtcNow),
            PreparedDeployment = new("active", "candidate", [.. hosts.Select(id => new ClusterHostActivation(id,
                $"http://{id}.test", _token, new("demo", new string('a', 64), "/candidate", new string('b', 64), "", "")))]),
        };
    }

    private sealed class Handler : HttpMessageHandler
    {
        public Dictionary<string, string[]> Components { get; } = [];
        public List<string> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            object answer;
            if (request.RequestUri!.AbsolutePath == "/admin/v1/capabilities")
                answer = new AdminEnvelope<AdminCapabilities>(AdminProtocol.Version, DateTimeOffset.UtcNow,
                    new("gateway", AdminScope.Manage, [], new Dictionary<string, string> { ["roll"] = "v1" }));
            else
            {
                string host = request.RequestUri.Host.Split('.')[0];
                Calls.Add($"{request.Method} {host}");
                answer = new HostEnvelope<HostRollCandidateStatus>(HostProtocol.Version, DateTimeOffset.UtcNow,
                    new("demo", host, "active", "candidate", new string('b', 64), Components[host], []));
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(answer, answer.GetType()) };
            response.Headers.Add("X-Cluster-Gateway-Protocol", AdminProtocol.Version.ToString());
            response.Headers.Add(HostProtocol.HeaderName, HostProtocol.Version.ToString());
            return Task.FromResult(response);
        }
    }
}
