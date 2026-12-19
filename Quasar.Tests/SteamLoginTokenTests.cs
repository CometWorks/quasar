using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Quasar.Models;
using Quasar.Services;
using Xunit;
using HostContract = Quasar.Host.Contract.V1;

namespace Quasar.Tests;

// SE-4087: Steam game server login tokens (GSLT) of standalone servers and cluster Gateways.
public sealed class SteamLoginTokenTests : IDisposable
{
    private const string Token = "0123456789ABCDEF0123456789ABCDEF";
    private const string Other = "FEDCBA9876543210FEDCBA9876543210";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "steam-login-token-" + Guid.NewGuid().ToString("N"));
    private readonly IDataProtectionProvider _protection = new EphemeralDataProtectionProvider();

    private string StorePath => Path.Combine(_root, "steam-login-tokens.json");
    private SteamLoginTokenStore Store() => new(_protection, StorePath);
    private static bool Everyone(SteamLoginTokenOwner _) => true;

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public async Task StoredTokenRoundTripsEncryptedAndReadsBackOnlyAsStatus()
    {
        var store = Store();
        var owner = SteamLoginTokenOwner.Server("Alpha");
        Assert.False(store.GetStatus(owner).IsSet);

        await store.SetAsync(owner, "  " + Token + "\n", Everyone);

        string file = await File.ReadAllTextAsync(StorePath);
        Assert.DoesNotContain(Token, file, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Token[^8..], file, StringComparison.OrdinalIgnoreCase);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(StorePath));

        var reloaded = Store();
        Assert.Equal(Token, reloaded.Get(SteamLoginTokenOwner.Server("alpha")));
        var status = reloaded.GetStatus(owner);
        Assert.True(status.IsSet);
        Assert.Equal("CDEF", status.LastFour);
        Assert.DoesNotContain(Token, JsonSerializer.Serialize(status));

        Assert.True(await reloaded.ClearAsync(owner));
        Assert.False(Store().GetStatus(owner).IsSet);
        Assert.Null(Store().Get(owner));
    }

    [Fact]
    public async Task ServerDefinitionsNeverCarryTheToken()
    {
        var definition = new DedicatedServerDefinition { UniqueName = "alpha", LaunchArguments = "-verbose" };
        await Store().SetAsync(SteamLoginTokenOwner.Server("alpha"), Token, Everyone);
        Assert.DoesNotContain(Token, JsonSerializer.Serialize(definition));
        Assert.DoesNotContain(Token, JsonSerializer.Serialize(definition.Clone()));
    }

    [Fact]
    public async Task ATokenAnotherLiveServerOrClusterUsesIsRefused()
    {
        var store = Store();
        await store.SetAsync(SteamLoginTokenOwner.Server("alpha"), Token, Everyone);
        // The same owner may save its own token again.
        await store.SetAsync(SteamLoginTokenOwner.Server("ALPHA"), Token, Everyone);

        var server = await Assert.ThrowsAsync<SteamLoginTokenInUseException>(() =>
            store.SetAsync(SteamLoginTokenOwner.Server("beta"), Token, Everyone));
        Assert.Contains("server alpha", server.Message);
        var cluster = await Assert.ThrowsAsync<SteamLoginTokenInUseException>(() =>
            store.SetAsync(SteamLoginTokenOwner.Cluster("demo"), Token, Everyone));
        Assert.Equal(SteamLoginTokenOwnerKind.Server, cluster.Owner.Kind);
        Assert.False(store.GetStatus(SteamLoginTokenOwner.Cluster("demo")).IsSet);

        await store.SetAsync(SteamLoginTokenOwner.Cluster("demo"), Other, Everyone);
        await Assert.ThrowsAsync<SteamLoginTokenInUseException>(() =>
            store.SetAsync(SteamLoginTokenOwner.Server("beta"), Other, Everyone));

        // A deleted server's leftover entry does not block its token.
        await store.SetAsync(SteamLoginTokenOwner.Server("beta"), Token, owner => owner.Name != "alpha");
        Assert.Equal(Token, store.Get(SteamLoginTokenOwner.Server("beta")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("has a space in it")]
    [InlineData("tab\tseparated-value")]
    public async Task MalformedTokensAreRefused(string token)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Store().SetAsync(SteamLoginTokenOwner.Server("alpha"), token, Everyone));
        Assert.False(File.Exists(StorePath));
    }

    [Fact]
    public async Task ConversionMovesTheTokenAndKeepsAnExistingOne()
    {
        var store = Store();
        var server = SteamLoginTokenOwner.Server("alpha");
        var cluster = SteamLoginTokenOwner.Cluster("demo");
        await store.SetAsync(server, Token, Everyone);

        Assert.True(await store.MoveAsync(server, cluster));
        Assert.False(store.GetStatus(server).IsSet);
        Assert.Equal(Token, store.Get(cluster));

        var back = SteamLoginTokenOwner.Server("restored");
        await store.SetAsync(back, Other, Everyone);
        Assert.False(await store.MoveAsync(cluster, back));
        Assert.Equal(Token, store.Get(cluster));
        Assert.Equal(Other, store.Get(back));
        Assert.False(await store.MoveAsync(SteamLoginTokenOwner.Server("missing"), SteamLoginTokenOwner.Server("other")));
    }

    [Fact]
    public async Task AnUnreadableFileIsSetAsideInsteadOfStoppingQuasar()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(StorePath, "{ torn");
        var store = Store();
        Assert.False(store.GetStatus(SteamLoginTokenOwner.Server("alpha")).IsSet);
        Assert.Single(Directory.GetFiles(_root, "steam-login-tokens.json.corrupt-*"));
    }

    [Theory]
    [InlineData("-loginToken ABC123SECRET", "")]
    [InlineData("-verbose -loginToken ABC123SECRET -consent accept", "-verbose")]
    [InlineData("-LOGINTOKEN \"ABC123 SECRET\" -verbose", "-verbose")]
    [InlineData("-loginToken=ABC123SECRET -verbose", "-verbose")]
    [InlineData("-loginToken:ABC123SECRET", "")]
    [InlineData("-loginToken", "")]
    public void UserLaunchArgumentsLoseTheLoginTokenOption(string input, string expected)
    {
        Assert.True(MagnetarSteamLoginToken.HasLaunchArgument(input));
        string sanitized = DedicatedServerRuntimePreparer.StripManagedArguments(input);
        Assert.Equal(expected, sanitized);
        Assert.DoesNotContain("SECRET", sanitized);
        Assert.False(MagnetarSteamLoginToken.HasLaunchArgument("-loginTokens x -myloginToken y"));
    }

    [Fact]
    public void LaunchArgumentsNeverCarryTheToken()
    {
        var definition = new DedicatedServerDefinition { UniqueName = "alpha", DisplayName = "Alpha", LaunchArguments = "-verbose -loginToken " + Token };
        string arguments = DedicatedServerRuntimePreparer.BuildLaunchArguments(definition, "/data/ds", "/data/magnetar", "/opt/ds64",
            "/data/ds/Saves/World", "/data/ds/SpaceEngineers-Dedicated.cfg", new WebServiceOptions(), true,
            MagnetarLaunchArgumentStyle.Current, "", new Version(2, 4, 3, 17));
        Assert.DoesNotContain(Token, arguments);
        Assert.DoesNotContain("loginToken", arguments, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("-verbose", arguments);
    }

    [Fact]
    public void TheEnvironmentVariableIsSetOnlyWhenATokenIsConfigured()
    {
        var start = new ProcessStartInfo("/bin/true");
        start.Environment[MagnetarSteamLoginToken.EnvironmentVariable] = "inherited-from-quasar";
        DedicatedServerSupervisor.ApplySteamLoginToken(start, null);
        Assert.False(start.Environment.ContainsKey(MagnetarSteamLoginToken.EnvironmentVariable));

        DedicatedServerSupervisor.ApplySteamLoginToken(start, Token);
        Assert.Equal(Token, start.Environment[MagnetarSteamLoginToken.EnvironmentVariable]);
        Assert.DoesNotContain(Token, start.Arguments);
    }

    [Fact]
    public void TheLaunchLogRedactsTheToken()
    {
        var start = new ProcessStartInfo("/opt/magnetar", "-verbose -loginToken " + Other);
        DedicatedServerSupervisor.ApplySteamLoginToken(start, Token);
        string log = DedicatedServerSupervisor.DescribeLaunchEnvironment("alpha", start);
        Assert.DoesNotContain(Token, log);
        Assert.DoesNotContain(Other, log);
        Assert.Contains(MagnetarSteamLoginToken.EnvironmentVariable + "=<redacted>", log);
        Assert.Contains("-loginToken <redacted>", log);
    }

    [Fact]
    public async Task TheGatewayHostGetsTheClusterTokenAndItsRemoval()
    {
        var store = Store();
        var handler = new HostHandler(supportsToken: true);
        var client = Client(handler, store);
        var cluster = Cluster();

        await store.SetAsync(SteamLoginTokenOwner.Cluster("demo"), Token, Everyone);
        await client.SyncSteamLoginTokenAsync(cluster, default);
        var put = Assert.Single(handler.Requests, r => r.Method == HttpMethod.Put);
        Assert.Equal(HostContract.HostProtocol.SteamLoginTokenRoute("demo"), put.Path);
        Assert.Equal(Token, JsonDocument.Parse(put.Body!).RootElement.GetProperty("token").GetString());

        await store.ClearAsync(SteamLoginTokenOwner.Cluster("demo"));
        await client.SyncSteamLoginTokenAsync(cluster, default);
        Assert.Single(handler.Requests, r => r.Method == HttpMethod.Delete && r.Path == HostContract.HostProtocol.SteamLoginTokenRoute("demo"));
        Assert.Null(store.GetDeliveryProblem(SteamLoginTokenOwner.Cluster("demo")));
    }

    [Fact]
    public async Task AnOldGatewayHostIsReportedWithoutBlockingTheGatewayStart()
    {
        var store = Store();
        var handler = new HostHandler(supportsToken: false);
        var client = Client(handler, store);
        await store.SetAsync(SteamLoginTokenOwner.Cluster("demo"), Token, Everyone);

        await client.ApplyGatewayAsync(Cluster(), Cluster().Gateway! with { Goal = HostContract.GatewayGoal.On }, default);

        Assert.Contains("Update the Host executor", store.GetDeliveryProblem(SteamLoginTokenOwner.Cluster("demo")));
        Assert.DoesNotContain(handler.Requests, r => r.Path.Contains("steam-login-tokens", StringComparison.Ordinal));
        Assert.Single(handler.Requests, r => r.Path == HostContract.HostProtocol.GatewayRoute("demo"));
    }

    private static ClusterHostClient Client(HostHandler handler, SteamLoginTokenStore store)
    {
        Environment.SetEnvironmentVariable("SE4087_HOST_TOKEN", "host-credential");
        return new ClusterHostClient(new HttpClient(handler), steamLoginTokens: store);
    }

    private static ClusterDefinition Cluster() => new()
    {
        UniqueName = "demo", GatewayUrl = "http://127.0.0.1:1", HostCommandUrl = "http://host.test:18432",
        HostCommandTokenEnvironmentVariable = "SE4087_HOST_TOKEN",
        Gateway = new HostContract.GatewaySpec("demo", HostContract.GatewayGoal.Off, "/bundle.json", new string('a', 64), "revision", [], "/run"),
    };

    private sealed record Seen(HttpMethod Method, string Path, string? Body);

    private sealed class HostHandler(bool supportsToken) : HttpMessageHandler
    {
        public List<Seen> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string path = request.RequestUri!.AbsolutePath;
            Requests.Add(new(request.Method, path, request.Content is null ? null : await request.Content.ReadAsStringAsync(token)));
            object data = path == HostContract.HostProtocol.StatusRoute
                ? new HostContract.HostStatus("executor", "host", [], [], GatewayStopFencing: true, SteamLoginToken: supportsToken)
                : path == HostContract.HostProtocol.GatewayRoute("demo")
                    ? new HostContract.GatewayStatus("demo", HostContract.GatewayGoal.On, HostContract.GatewayObservedState.Running,
                        new string('a', 64), "revision", [], "/run", null, null, null, null)
                    : new { set = request.Method == HttpMethod.Put };
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new HostContract.HostEnvelope<object>(
                    HostContract.HostProtocol.Version, DateTimeOffset.UtcNow, data), json), Encoding.UTF8, "application/json"),
            };
            response.Headers.Add(HostContract.HostProtocol.HeaderName, HostContract.HostProtocol.Version.ToString());
            return response;
        }
    }
}
