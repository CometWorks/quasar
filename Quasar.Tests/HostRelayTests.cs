extern alias Host;
using System.Diagnostics;
using System.Text.Json;
using Quasar.Host.Contract.V1;
using Xunit;
using HostApp = Host::Quasar.Host;

namespace Quasar.Tests;

// SE-2198: a region host runs the cluster's region relay from the bundle's "relay" entry, supervised like the Gateway.
// The stub relay is a sleeping process.
public sealed class HostRelayTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "host-relay-" + Guid.NewGuid().ToString("N")
    );

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    private (string Path, string Hash) CreateBundle(bool gateway = false)
    {
        string bundle = Path.Combine(_root, "bundle");
        Directory.CreateDirectory(bundle);
        // Named sleep: on uutils coreutils /bin/sleep picks the tool by argv[0].
        string executable = Path.Combine(bundle, "sleep");
        File.Copy("/bin/sleep", executable, true);
        File.SetUnixFileMode(
            executable,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        );
        string Hash(string path) => HostApp.ExecutionBundle.Hash(File.ReadAllBytes(path));
        var spawn = new HostApp.GatewaySpawnSpec(
            "sleep",
            "",
            ["60"],
            new() { ["RELAY_REGION"] = "us" },
            ReservedPorts: [27016]
        );
        var manifest = new HostApp.BundleManifest(
            1,
            "revision-1",
            [new("sleep", Hash(executable))],
            [],
            Gateway: gateway ? spawn : null,
            RuntimeRoot: Path.Combine(_root, "runtime"),
            ClusterId: "cluster",
            HostId: "us1",
            RequiredHosts: ["eu1", "us1"],
            StorageFormats: new()
            {
                ["world"] = "test-v1",
                ["registry"] = "test-v1",
                ["plugins"] = "test-v1",
            },
            Relay: spawn
        );
        string path = Path.Combine(bundle, "bundle.json");
        File.WriteAllBytes(
            path,
            JsonSerializer.SerializeToUtf8Bytes(
                manifest,
                new JsonSerializerOptions(JsonSerializerDefaults.Web)
            )
        );
        return (path, Hash(path));
    }

    [Fact]
    public async Task TheRelayRunsFromItsBundleEntryAndStopsOnlyWithItsFence()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var (path, hash) = CreateBundle();
        string state = Path.Combine(_root, "state");
        var relay = new HostApp.GatewayActualizer(
            state,
            "us1",
            role: HostApp.GatewayProcessRole.Relay
        );
        var spec = new GatewaySpec(
            "cluster",
            GatewayGoal.On,
            path,
            hash,
            "revision-1",
            [27016],
            Path.Combine(_root, "runtime/relay"),
            StartGeneration: Guid.NewGuid()
        );

        GatewayStatus running = await UntilAsync(
            relay,
            spec,
            s => s.Observed == GatewayObservedState.Running
        );
        Assert.Equal(GatewayObservedState.Running, running.Observed);
        Assert.True(
            File.Exists(Path.Combine(_root, "runtime/relay/relay.log")),
            "the relay writes its own log in its run root"
        );
        Assert.Single(Directory.GetFiles(Path.Combine(state, "relay-launch-records")));
        Assert.False(
            Directory.Exists(Path.Combine(state, "gateway-launch-records")),
            "a relay is not recorded as the Gateway"
        );
        Assert.Throws<InvalidOperationException>(() => relay.EnsureStopped("cluster"));

        // An Off that does not name the live process is refused, like the Gateway's.
        Assert.Throws<InvalidOperationException>(() =>
            relay.RefuseOffOverLiveProcess(spec with { Goal = GatewayGoal.Off })
        );
        GatewayStatus stopped = await relay.ReconcileAsync(
            spec with
            {
                Goal = GatewayGoal.Off,
                StopFence = new(running.ProcessId!.Value, running.LaunchedAt!.Value),
            },
            CancellationToken.None
        );
        Assert.Equal(GatewayObservedState.Missing, stopped.Observed);
        relay.EnsureStopped("cluster");
        Assert.False(Alive(running.ProcessId.Value));
    }

    [Fact]
    public async Task TheGatewaySupervisorFindsNoGatewayInARegionHostBundle()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var (path, hash) = CreateBundle();
        var gateway = new HostApp.GatewayActualizer(Path.Combine(_root, "state"), "us1");
        var spec = new GatewaySpec(
            "cluster",
            GatewayGoal.On,
            path,
            hash,
            "revision-1",
            [27016],
            Path.Combine(_root, "runtime/gateway"),
            StartGeneration: Guid.NewGuid()
        );
        GatewayStatus failed = await UntilAsync(
            gateway,
            spec,
            s => s.Observed != GatewayObservedState.Missing
        );
        Assert.Equal(GatewayObservedState.Failed, failed.Observed);
        Assert.Contains("no Gateway spawn specification", failed.Failure);
    }

    [Fact]
    public void ActivationRecordsTheRelayOffAndKeepsAMainRelayBesideTheGateway()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var (path, hash) = CreateBundle();
        string state = Path.Combine(_root, "state");
        var attachments = new HostApp.AttachmentStore(state, []);
        var relays = new HostApp.GatewaySpecStore(state, "relays");
        var activation = new HostApp.DeploymentActivation(
            state,
            "us1",
            attachments,
            new HostApp.GatewaySpecStore(state),
            new HostApp.NodeActualizer(state, "us1"),
            new HostApp.GatewayActualizer(state, "us1"),
            relays,
            new HostApp.GatewayActualizer(state, "us1", role: HostApp.GatewayProcessRole.Relay)
        );

        var active = activation.Apply(
            new("cluster", null, path, hash, "http://10.8.0.1:28016", "EXECUTOR_TOKEN")
        );

        Assert.Null(active.Gateway);
        Assert.NotNull(active.Relay);
        Assert.Equal(GatewayGoal.Off, active.Relay!.Goal);
        Assert.Equal(Path.Combine(_root, "runtime/relay"), active.Relay.RunRoot);
        Assert.Equal([27016], active.Relay.Ports);
        Assert.NotNull(active.Relay.StartGeneration);
        Assert.Equal(active.Relay.StartGeneration, Assert.Single(relays.GetAll()).StartGeneration);
        Assert.Empty(new HostApp.GatewaySpecStore(state).GetAll());
        // A Host executor that persists it finds it again after a restart.
        Assert.Single(new HostApp.GatewaySpecStore(state, "relays").GetAll());

        var detached = activation.Detach("cluster", hash);
        Assert.Contains("relay", detached.Detached);
        Assert.True(File.Exists(Path.Combine(detached.ArchiveDirectory!, "relay.json")));

        // A Host that can't run relays refuses the bundle instead of dropping its relay.
        string legacyState = Path.Combine(_root, "legacy");
        var legacy = new HostApp.DeploymentActivation(
            legacyState,
            "us1",
            new HostApp.AttachmentStore(legacyState, []),
            new HostApp.GatewaySpecStore(legacyState),
            new HostApp.NodeActualizer(legacyState, "us1"),
            new HostApp.GatewayActualizer(legacyState, "us1")
        );
        Assert.Throws<InvalidDataException>(() =>
            legacy.Apply(
                new("cluster", null, path, hash, "http://10.8.0.1:28016", "EXECUTOR_TOKEN")
            )
        );

        var (both, bothHash) = CreateBundle(gateway: true);
        string otherState = Path.Combine(_root, "other");
        var other = new HostApp.DeploymentActivation(
            otherState,
            "us1",
            new HostApp.AttachmentStore(otherState, []),
            new HostApp.GatewaySpecStore(otherState),
            new HostApp.NodeActualizer(otherState, "us1"),
            new HostApp.GatewayActualizer(otherState, "us1"),
            new HostApp.GatewaySpecStore(otherState, "relays"),
            new HostApp.GatewayActualizer(otherState, "us1", role: HostApp.GatewayProcessRole.Relay)
        );
        // The Gateway host can run the main relay as a process of its own beside the Gateway.
        var main = other.Apply(
            new("cluster", null, both, bothHash, "http://10.8.0.1:28016", "EXECUTOR_TOKEN")
        );
        Assert.Equal(Path.Combine(_root, "runtime/gateway"), main.Gateway!.RunRoot);
        Assert.Equal(Path.Combine(_root, "runtime/relay"), main.Relay!.RunRoot);
    }

    private static async Task<GatewayStatus> UntilAsync(
        HostApp.GatewayActualizer actualizer,
        GatewaySpec spec,
        Func<GatewayStatus, bool> done
    )
    {
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            GatewayStatus status = await actualizer.ReconcileAsync(spec, CancellationToken.None);
            if (done(status) || deadline.Elapsed > TimeSpan.FromSeconds(20))
                return status;
            await Task.Delay(200);
        }
    }

    private static bool Alive(int processId)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
