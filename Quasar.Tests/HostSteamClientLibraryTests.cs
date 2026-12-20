extern alias Host;
using Quasar.Host.Contract.V1;
using Quasar.Services;
using Xunit;
using HostApp = Host::Quasar.Host;

namespace Quasar.Tests;

[CollectionDefinition("Host HOME", DisableParallelization = true)]
public sealed class HostHomeCollection;

// SE-2926: the Host staged Quasar's steamclient.so at ~/.steam/sdk64/steamclient.so on every deploy whose copy
// differed, renaming over whatever was there. A Steam client keeps a link to its own build there, so the account's
// games then loaded the SteamCMD build, which crashed SteamAPI_Init in game clients without a running Steam.
// The Host keeps its copy in its own state folder now and hands it to the Gateway through LD_LIBRARY_PATH.
[Collection("Host HOME")]
public sealed class HostSteamClientLibraryTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "host-steamclient-" + Guid.NewGuid().ToString("N")
    );
    private readonly string _variable =
        "QUASAR_TEST_STEAMCLIENT_EXECUTOR_" + Guid.NewGuid().ToString("N");
    private readonly string? _home = Environment.GetEnvironmentVariable("HOME");

    public HostSteamClientLibraryTests() =>
        Environment.SetEnvironmentVariable(_variable, "fixture-token");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HOME", _home);
        Environment.SetEnvironmentVariable(_variable, null);
        if (Directory.Exists(_root))
            TestDirectory.Delete(_root);
    }

    private string State => Path.Combine(_root, "state");

    [Fact]
    public async Task InstallLeavesTheSteamClientLinkInTheHomeFolderAlone()
    {
        if (!OperatingSystem.IsLinux())
            return;
        // What a Steam client leaves in the account: ~/.steam/sdk64/steamclient.so links to its own build.
        string home = Path.Combine(_root, "home");
        string steamBuild = Path.Combine(home, ".local/share/Steam/linux64/steamclient.so");
        Directory.CreateDirectory(Path.GetDirectoryName(steamBuild)!);
        File.WriteAllText(steamBuild, "steam client build");
        string link = Path.Combine(home, ".steam/sdk64/steamclient.so");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        File.CreateSymbolicLink(link, steamBuild);
        string source = Path.Combine(_root, "steamcmd/linux64/steamclient.so");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllText(source, "steamcmd build");
        Environment.SetEnvironmentVariable("HOME", home);

        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        string url = $"http://127.0.0.1:{port}";
        var config = new HostApp.HostExecutorConfig(
            "executor",
            "gateway-host",
            2,
            [],
            State,
            new(url, _variable)
        );
        using var shutdown = new CancellationTokenSource();
        using var server = new HostApp.HostCommandServer(
            config.Command!,
            config,
            new HostApp.AttachmentStore(State, []),
            new HostApp.GatewaySpecStore(State),
            new HostApp.GatewayActualizer(State, "gateway-host")
        );
        server.Start(shutdown.Token);
        try
        {
            var cluster = new Quasar.Models.ClusterDefinition
            {
                UniqueName = "cluster",
                HostCommandUrl = url,
                HostCommandTokenEnvironmentVariable = _variable,
            };
            var hosts = new ClusterHostClient(new HttpClient());
            for (int deploy = 0; deploy < 2; deploy++)
                Assert.Null(
                    await ClusterSteamClientLibrary.ProvisionAsync(
                        hosts,
                        cluster,
                        new(null, DisableSteam: false),
                        null,
                        default,
                        source
                    )
                );
        }
        finally
        {
            shutdown.Cancel();
        }

        Assert.Equal(steamBuild, new FileInfo(link).LinkTarget);
        Assert.Equal("steam client build", File.ReadAllText(link));
        Assert.Equal([link], Directory.GetFiles(Path.GetDirectoryName(link)!));
        Assert.Equal(
            "steamcmd build",
            File.ReadAllText(HostApp.SteamClientLibrary.TargetPath(State))
        );
    }

    [Fact]
    public void GatewayFindsTheHostCopyThroughTheLibraryPath()
    {
        var spec = new GatewaySpec(
            "cluster",
            GatewayGoal.On,
            Path.Combine(_root, "bundle.json"),
            new string('a', 64),
            "revision",
            [],
            Path.Combine(_root, "run")
        );
        var spawn = new HostApp.GatewaySpawnSpec(
            "gateway",
            "",
            [],
            new() { ["LD_LIBRARY_PATH"] = "/bundle/lib" }
        );
        var without = HostApp.GatewayActualizer.CreateStartInfo(
            spec,
            spawn,
            _root,
            "/bin/sleep",
            stateDirectory: State
        );
        Assert.Equal("/bundle/lib", without.Environment["LD_LIBRARY_PATH"]);

        string copy = HostApp.SteamClientLibrary.TargetPath(State);
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.WriteAllText(copy, "steamcmd build");
        var start = HostApp.GatewayActualizer.CreateStartInfo(
            spec,
            spawn,
            _root,
            "/bin/sleep",
            stateDirectory: State
        );
        Assert.Equal(
            OperatingSystem.IsWindows()
                ? "/bundle/lib"
                : Path.GetDirectoryName(copy) + ":/bundle/lib",
            start.Environment["LD_LIBRARY_PATH"]
        );
    }
}
