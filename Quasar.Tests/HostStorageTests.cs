extern alias Host;
using System.Diagnostics;
using System.Text.Json;
using Quasar.Host.Contract.V1;
using Xunit;
using HostApp = Host::Quasar.Host;

namespace Quasar.Tests;

// SE-2296: the Gateway host of a deployment with several Hosts runs the cluster's shared storage service from the
// bundle's "storage" entry. It has no goal of its own; it runs while the Gateway's goal is On. The stub service is a
// sleeping process.
public sealed class HostStorageTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "host-storage-" + Guid.NewGuid().ToString("N")
    );

    public void Dispose()
    {
        if (Directory.Exists(_root))
            TestDirectory.Delete(_root);
    }

    private (string Path, string Hash) CreateBundle(
        string name,
        bool storage = true,
        bool relay = false
    )
    {
        string bundle = Path.Combine(_root, name);
        Directory.CreateDirectory(bundle);
        // Named sleep: on uutils coreutils /bin/sleep picks the tool by argv[0].
        string executable = Path.Combine(bundle, "sleep");
        File.Copy("/bin/sleep", executable, true);
        File.SetUnixFileMode(
            executable,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        );
        string Hash(string path) => HostApp.ExecutionBundle.Hash(File.ReadAllBytes(path));
        var manifest = new HostApp.BundleManifest(
            1,
            "revision-" + name,
            [new("sleep", Hash(executable))],
            [],
            Gateway: new HostApp.GatewaySpawnSpec("sleep", "", ["60"], [], ReservedPorts: [28016]),
            RuntimeRoot: Path.Combine(_root, "runtime"),
            ClusterId: "cluster",
            HostId: "eu1",
            RequiredHosts: ["eu1", "us1"],
            StorageFormats: new()
            {
                ["world"] = "test-v1",
                ["registry"] = "test-v1",
                ["plugins"] = "test-v1",
            },
            Storage: storage
                ? new HostApp.GatewaySpawnSpec("sleep", "", ["60"], [], ReservedPorts: [28199])
                : null,
            Relay: relay
                ? new HostApp.GatewaySpawnSpec("sleep", "", ["60"], [], ReservedPorts: [27016])
                : null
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

    private sealed record Host(
        HostApp.DeploymentActivation Activation,
        HostApp.GatewaySpecStore Gateways,
        HostApp.GatewaySpecStore Storages,
        HostApp.GatewayActualizer Storage,
        HostApp.AttachmentStore Attachments,
        HostApp.GatewaySpecStore Relays
    );

    private Host CreateHost(string name, bool runsStorage = true)
    {
        string state = Path.Combine(_root, name);
        var gateways = new HostApp.GatewaySpecStore(state);
        var storages = new HostApp.GatewaySpecStore(state, "storages");
        var storage = new HostApp.GatewayActualizer(
            state,
            "eu1",
            role: HostApp.GatewayProcessRole.Storage
        );
        var attachments = new HostApp.AttachmentStore(state, []);
        var relays = new HostApp.GatewaySpecStore(state, "relays");
        var activation = new HostApp.DeploymentActivation(
            state,
            "eu1",
            attachments,
            gateways,
            new HostApp.NodeActualizer(state, "eu1"),
            new HostApp.GatewayActualizer(state, "eu1"),
            relays,
            new HostApp.GatewayActualizer(state, "eu1", role: HostApp.GatewayProcessRole.Relay),
            storages: runsStorage ? storages : null,
            storage: runsStorage ? storage : null
        );
        return new(activation, gateways, storages, storage, attachments, relays);
    }

    [Fact]
    public void ActivationRecordsTheStorageServiceOffBesideTheGateway()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var (path, hash) = CreateBundle("with");
        Host host = CreateHost("state");

        var active = host.Activation.Apply(
            new("cluster", null, path, hash, "http://10.8.0.1:28016", "EXECUTOR_TOKEN")
        );

        Assert.NotNull(active.Gateway);
        Assert.NotNull(active.Storage);
        Assert.Equal(GatewayGoal.Off, active.Storage!.Goal);
        Assert.Equal(Path.Combine(_root, "runtime/storage"), active.Storage.RunRoot);
        Assert.Equal([28199], active.Storage.Ports);
        Assert.NotNull(active.Storage.StartGeneration);
        // A Host executor that persists it finds it again after a restart.
        Assert.Single(
            new HostApp.GatewaySpecStore(Path.Combine(_root, "state"), "storages").GetAll()
        );

        // A deployment that went back to one Host has no service; its spec goes, so nothing starts it again.
        var (without, withoutHash) = CreateBundle("without", storage: false);
        var single = host.Activation.Apply(
            new("cluster", hash, without, withoutHash, "http://10.8.0.1:28016", "EXECUTOR_TOKEN")
        );
        Assert.Null(single.Storage);
        Assert.Empty(host.Storages.GetAll());
        Assert.Empty(
            new HostApp.GatewaySpecStore(Path.Combine(_root, "state"), "storages").GetAll()
        );

        host.Activation.Apply(
            new("cluster", withoutHash, path, hash, "http://10.8.0.1:28016", "EXECUTOR_TOKEN")
        );
        var detached = host.Activation.Detach("cluster", hash);
        Assert.Contains("storage", detached.Detached);
        Assert.True(File.Exists(Path.Combine(detached.ArchiveDirectory!, "storage.json")));
    }

    [Fact]
    public void AHostThatCannotRunTheStorageServiceRefusesTheBundle()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var (path, hash) = CreateBundle("with");
        Host legacy = CreateHost("legacy", runsStorage: false);
        var error = Assert.Throws<InvalidDataException>(() =>
            legacy.Activation.Apply(
                new("cluster", null, path, hash, "http://10.8.0.1:28016", "EXECUTOR_TOKEN")
            )
        );
        Assert.Contains("shared storage service", error.Message);
    }

    [Fact]
    public async Task TheStorageServiceRunsWhileTheGatewayGoalIsOn()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var (path, hash) = CreateBundle("with");
        Host host = CreateHost("state");
        var active = host.Activation.Apply(
            new("cluster", null, path, hash, "http://10.8.0.1:28016", "EXECUTOR_TOKEN")
        );
        Task<GatewayStatus?> Follow() =>
            HostApp.StorageService.FollowGatewayAsync(
                "cluster",
                host.Gateways,
                host.Storages,
                host.Storage,
                CancellationToken.None
            );

        // Gateway goal Off, as after an activation: nothing runs.
        Assert.Equal(GatewayObservedState.Missing, (await Follow())!.Observed);

        // Quasar turns the Gateway on; the service comes up with it, before any node is started.
        host.Gateways.Apply(active.Gateway! with { Goal = GatewayGoal.On });
        GatewayStatus running = await UntilAsync(
            Follow,
            s => s.Observed == GatewayObservedState.Running
        );
        Assert.Equal(GatewayObservedState.Running, running.Observed);
        Assert.Equal(GatewayGoal.On, Assert.Single(host.Storages.GetAll()).Goal);
        Assert.Equal(running.ProcessId, Assert.Single(host.Storages.GetStatuses()).ProcessId);
        Assert.True(
            File.Exists(Path.Combine(_root, "runtime/storage/storage.log")),
            "the service writes its own log in its run root"
        );
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "state/storage-launch-records")));

        // It exits by itself: the next passes start it again.
        using (Process process = Process.GetProcessById(running.ProcessId!.Value))
        {
            process.Kill();
            process.WaitForExit();
        }
        GatewayStatus again = await UntilAsync(
            Follow,
            s => s.Observed == GatewayObservedState.Running && s.ProcessId != running.ProcessId
        );
        Assert.Equal(GatewayObservedState.Running, again.Observed);
        Assert.NotEqual(running.ProcessId, again.ProcessId);

        // The cluster stops: the Gateway's goal goes Off and the service stops, with no fence from Quasar.
        host.Gateways.Apply(active.Gateway! with { Goal = GatewayGoal.Off });
        GatewayStatus stopped = (await Follow())!;
        Assert.Equal(GatewayObservedState.Missing, stopped.Observed);
        Assert.Null(stopped.Failure);
        host.Storage.EnsureStopped("cluster");
        Assert.False(Alive(again.ProcessId!.Value));
        Assert.Equal(GatewayGoal.Off, Assert.Single(host.Storages.GetAll()).Goal);
    }

    // SE-3036: a confirmed roll lost both, so Quasar neither stopped nor started the relays after it.
    [Fact]
    public async Task AConfirmedRollKeepsTheRelayAndTheStorageServiceAndMovesThemAtTheNextStart()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var (path, hash) = CreateBundle("first", relay: true);
        var (nextPath, nextHash) = CreateBundle("second", relay: true);
        Host host = CreateHost("state");
        var active = host.Activation.Apply(
            new("cluster", null, path, hash, "http://10.8.0.1:28016", "EXECUTOR_TOKEN")
        );
        Task<GatewayStatus?> Follow() =>
            HostApp.StorageService.FollowGatewayAsync(
                "cluster",
                host.Gateways,
                host.Storages,
                host.Storage,
                CancellationToken.None
            );
        host.Gateways.Apply(active.Gateway! with { Goal = GatewayGoal.On });
        host.Relays.Apply(active.Relay! with { Goal = GatewayGoal.On });
        GatewayStatus running = await UntilAsync(
            Follow,
            s => s.Observed == GatewayObservedState.Running
        );

        host.Attachments.Apply(
            host.Attachments.GetAll().Single() with
            {
                CandidateBundleManifestPath = nextPath,
                CandidateBundleManifestSha256 = nextHash,
            }
        );
        using var gate = new SemaphoreSlim(1, 1);
        var promotion = new HostRollPromotion("cluster", hash, nextHash);
        // The second call is the retry of a confirm whose first answer was lost.
        foreach (int _ in new[] { 1, 2 })
        {
            var confirmed = await host.Activation.PromoteCandidateAsync(
                promotion,
                gate,
                CancellationToken.None
            );
            Assert.Equal(nextHash, confirmed.BundleManifestSha256);
            // The live processes run on from the bundle they were started from.
            Assert.Equal(hash, confirmed.Relay?.BundleManifestSha256);
            Assert.Equal(hash, confirmed.Storage?.BundleManifestSha256);
        }
        Assert.Equal(running.ProcessId, (await Follow())!.ProcessId);

        host.Gateways.Apply(active.Gateway! with { Goal = GatewayGoal.Off });
        Assert.Equal(GatewayObservedState.Missing, (await Follow())!.Observed);
        host.Gateways.Apply(
            active.Gateway! with
            {
                Goal = GatewayGoal.On,
                BundleManifestPath = nextPath,
                BundleManifestSha256 = nextHash,
                ConfigRevision = "revision-second",
            }
        );
        GatewayStatus started = await UntilAsync(
            Follow,
            s => s.Observed == GatewayObservedState.Running
        );
        Assert.Equal(GatewayObservedState.Running, started.Observed);
        Assert.Equal(nextHash, started.BundleManifestSha256);
        Assert.Equal("revision-second", started.ConfigRevision);

        host.Gateways.Apply(active.Gateway! with { Goal = GatewayGoal.Off });
        Assert.Equal(GatewayObservedState.Missing, (await Follow())!.Observed);
    }

    [Fact]
    public async Task AClusterWithoutTheServiceHasNothingToFollow()
    {
        if (!OperatingSystem.IsLinux())
            return;
        Host host = CreateHost("state");
        Assert.Null(
            await HostApp.StorageService.FollowGatewayAsync(
                "cluster",
                host.Gateways,
                host.Storages,
                host.Storage,
                CancellationToken.None
            )
        );
    }

    private static async Task<GatewayStatus> UntilAsync(
        Func<Task<GatewayStatus?>> follow,
        Func<GatewayStatus, bool> done
    )
    {
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            GatewayStatus status = (await follow())!;
            if (done(status) || deadline.Elapsed > TimeSpan.FromSeconds(30))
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
