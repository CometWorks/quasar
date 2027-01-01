extern alias Host;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Quasar.Host.Contract.V1;
using Xunit;
using HostApp = Host::Quasar.Host;

namespace Quasar.Tests;

// #1433: the first start's data seeding took 35 s inside the Gateway apply, beyond Quasar's 30 s
// Host command deadline, so the reconciler recorded Failed/host_timeout while the Host went on to start it.
public sealed class HostGatewayPreparationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "host-gateway-preparation-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        TestDirectory.Delete(_root);
    }

    [Fact]
    public async Task SlowFirstStartPreparationReportsMissingWithoutFailureThenLaunches()
    {
        if (!OperatingSystem.IsLinux()) return;
        GatewaySpec spec = CreateBundle();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actualizer = new HostApp.GatewayActualizer(Path.Combine(_root, "state"), "host")
        {
            PreparationWait = TimeSpan.FromMilliseconds(200),
            BeforePreparation = () => release.Task,
        };

        var watch = Stopwatch.StartNew();
        GatewayStatus preparing = await actualizer.ReconcileAsync(spec, CancellationToken.None);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"Gateway apply waited {watch.Elapsed} for the preparation.");
        Assert.Equal(GatewayObservedState.Missing, preparing.Observed);
        Assert.Equal(GatewayGoal.On, preparing.Goal);
        Assert.Null(preparing.Failure);
        Assert.Null(preparing.ProcessId);
        // Activation, restore and snapshots must not touch the runtime root while it is being seeded.
        Assert.Throws<InvalidOperationException>(() => actualizer.EnsureStopped(spec.ClusterId));
        // Later passes observe the same preparation instead of starting another.
        Assert.Equal(GatewayObservedState.Missing, (await actualizer.ReconcileAsync(spec, CancellationToken.None)).Observed);
        Assert.False(File.Exists(Path.Combine(_root, "runtime/world/world.dat")));

        release.SetResult();
        GatewayStatus running = await ReconcileUntilAsync(actualizer, spec, GatewayObservedState.Running);
        Assert.Null(running.Failure);
        Assert.Equal("original world", File.ReadAllText(Path.Combine(_root, "runtime/world/world.dat")));
        await StopAsync(actualizer, spec, running);
        actualizer.EnsureStopped(spec.ClusterId);
    }

    [Fact]
    public async Task QuickPreparationLaunchesWithinTheSameApply()
    {
        if (!OperatingSystem.IsLinux()) return;
        GatewaySpec spec = CreateBundle();
        var actualizer = new HostApp.GatewayActualizer(Path.Combine(_root, "state"), "host");
        GatewayStatus running = await actualizer.ReconcileAsync(spec, CancellationToken.None);
        Assert.Equal(GatewayObservedState.Running, running.Observed);
        Assert.Null(running.Failure);
        Assert.True(File.Exists(Path.Combine(_root, "runtime/world/world.dat")));
        try
        {
            var first = await actualizer.ReconcileAsync(spec, CancellationToken.None);
            Assert.NotNull(first.Metrics);
            Assert.Null(first.Metrics.CpuPercent);
            Assert.True(first.Metrics.MemoryWorkingSetBytes > 0);
            var second = await actualizer.ReconcileAsync(spec, CancellationToken.None);
            Assert.NotNull(second.Metrics?.CpuPercent);
            Assert.True(second.Metrics.CpuPercent >= 0);
            Assert.True(second.Metrics.CapturedAt >= first.Metrics.CapturedAt);
            // Intent is persisted launch metadata; publishing a new revision must not restart a live process.
            var changed = await actualizer.ReconcileAsync(spec with { PlayerAccess = new(20, true, true) }, CancellationToken.None);
            Assert.Equal(running.ProcessId, changed.ProcessId);
            Assert.Equal(running.LaunchedAt, changed.LaunchedAt);
        }
        finally { await StopAsync(actualizer, spec, running); }
    }

    [Fact]
    public async Task FailedPreparationIsReportedAsSpawnPreflightFailure()
    {
        if (!OperatingSystem.IsLinux()) return;
        GatewaySpec spec = CreateBundle();
        File.WriteAllText(Path.Combine(_root, "bundle/seed/world.dat"), "tampered world");
        var actualizer = new HostApp.GatewayActualizer(Path.Combine(_root, "state"), "host");
        GatewayStatus failed = await ReconcileUntilAsync(actualizer, spec, GatewayObservedState.Failed);
        Assert.StartsWith("spawn_preflight_failed:", failed.Failure);
        Assert.Null(failed.ProcessId);
        actualizer.EnsureStopped(spec.ClusterId);
    }

    // SE-235: goal Off ends the respawn of a Gateway that never started, and launches nothing.
    [Fact]
    public async Task UnfencedOffEndsTheRespawnOfAFailedGateway()
    {
        if (!OperatingSystem.IsLinux()) return;
        GatewaySpec spec = CreateBundle();
        File.WriteAllText(Path.Combine(_root, "bundle/seed/world.dat"), "tampered world");
        var actualizer = new HostApp.GatewayActualizer(Path.Combine(_root, "state"), "host");
        GatewayStatus failed = await ReconcileUntilAsync(actualizer, spec, GatewayObservedState.Failed);
        Assert.Equal(1, failed.LaunchAttempts);

        GatewaySpec off = spec with { Goal = GatewayGoal.Off };
        actualizer.RefuseOffOverLiveProcess(off);
        GatewayStatus halted = await actualizer.ReconcileAsync(off, CancellationToken.None);
        Assert.Equal(GatewayObservedState.Missing, halted.Observed);
        Assert.Null(halted.Failure);
        Assert.Null(halted.CompletedStopFence);
        Assert.Null(halted.LaunchAttempts);
        Assert.Equal(GatewayObservedState.Missing, (await actualizer.ReconcileAsync(off, CancellationToken.None)).Observed);
        actualizer.EnsureStopped(spec.ClusterId);

        // Recovery starts it again at once, under a new generation.
        File.WriteAllText(Path.Combine(_root, "bundle/seed/world.dat"), "original world");
        GatewaySpec recovered = spec with { StartGeneration = Guid.NewGuid() };
        GatewayStatus running = await ReconcileUntilAsync(actualizer, recovered, GatewayObservedState.Running);
        Assert.Null(running.Failure);
        await StopAsync(actualizer, recovered, running);
    }

    // SE-769: a goal On right after setup's "Ready to start" failed with cluster_start_unavailable,
    // because the Host's status didn't name the activated start generation until its next poll.
    [Fact]
    public async Task ActivationAnswersOnlyOnceTheStatusAllowsTheFirstStart()
    {
        if (!OperatingSystem.IsLinux()) return;
        string state = Path.Combine(_root, "state"), runtime = Path.Combine(_root, "runtime");
        Directory.CreateDirectory(_root);
        string manifest = Path.Combine(_root, "bundle.json");
        File.WriteAllBytes(manifest, JsonSerializer.SerializeToUtf8Bytes(new HostApp.BundleManifest(1, "revision-1", [], [],
            new HostApp.GatewaySpawnSpec("gateway", "{runRoot}", [], [], ReservedPorts: [29416]), RuntimeRoot: runtime,
            ClusterId: "demo", HostId: "host", StorageFormats: new() { ["world"] = "test-v1", ["registry"] = "test-v1", ["plugins"] = "test-v1" }),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        string url = $"http://127.0.0.1:{port}";
        string tokenVariable = "HOST_ACTIVATION_STATUS_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(tokenVariable, "test-token");
        var config = new HostApp.HostExecutorConfig("executor", "host", 2, [], state, new(url, tokenVariable));
        using var shutdown = new CancellationTokenSource();
        // No poll loop runs here, as for the seconds before its next round on a real Host.
        using var server = new HostApp.HostCommandServer(config.Command!, config, new HostApp.AttachmentStore(state, []),
            new HostApp.GatewaySpecStore(state), new HostApp.GatewayActualizer(state, "host"));
        server.Start(shutdown.Token);
        using var client = new HttpClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "test-token");
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
        try
        {
            string sha256 = HostApp.ExecutionBundle.Hash(File.ReadAllBytes(manifest));
            using HttpResponseMessage activated = await client.PutAsync(url + HostProtocol.RoutePrefix + "/deployments/demo",
                System.Net.Http.Json.JsonContent.Create(new HostDeploymentActivation("demo", null, manifest, sha256, "http://127.0.0.1:29416", "EXECUTOR_TOKEN"), options: json));
            string answer = await activated.Content.ReadAsStringAsync();
            Assert.True(activated.IsSuccessStatusCode, answer);
            HostActiveDeployment deployment = JsonSerializer.Deserialize<HostEnvelope<HostActiveDeployment>>(answer, json)!.Data;
            using HttpResponseMessage status = await client.GetAsync(url + HostProtocol.StatusRoute);
            HostStatus host = JsonSerializer.Deserialize<HostEnvelope<HostStatus>>(await status.Content.ReadAsStringAsync(), json)!.Data;
            var cluster = new Quasar.Models.ClusterDefinition
            {
                UniqueName = "demo",
                Gateway = deployment.Gateway,
                ActiveDeployment = new("revision-1", [new("host", url, tokenVariable, deployment)], DateTimeOffset.UnixEpoch),
            };
            Assert.True(Quasar.Services.ClusterCommandService.CanStartFromHostState(cluster, host));
        }
        finally
        {
            shutdown.Cancel();
            Environment.SetEnvironmentVariable(tokenVariable, null);
        }
    }

    // SE-1405: an online backup held the Host's storage for 9 minutes. Quasar gave up on its collections after
    // 30 s, but the Host ran them once the copy ended, with references from before an update's preparation,
    // and deleted the prepared configuration. A collection that cannot start in time must not run later.
    [Fact]
    public async Task CollectionRefusesInsteadOfRunningAfterQuasarGaveUp()
    {
        if (!OperatingSystem.IsLinux()) return;
        string state = Path.Combine(_root, "state");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        string url = $"http://127.0.0.1:{port}";
        string tokenVariable = "HOST_COLLECTION_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(tokenVariable, "test-token");
        var config = new HostApp.HostExecutorConfig("executor", "host", 2, [], state, new(url, tokenVariable));
        using var shutdown = new CancellationTokenSource();
        using var server = new HostApp.HostCommandServer(config.Command!, config, new HostApp.AttachmentStore(state, []),
            new HostApp.GatewaySpecStore(state), new HostApp.GatewayActualizer(state, "host")) { CollectionWait = TimeSpan.FromSeconds(1) };
        server.Start(shutdown.Token);
        using var client = new HttpClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "test-token");
        Task<HttpResponseMessage> Collect() => client.PostAsync(url + HostProtocol.RoutePrefix + "/deployment-references/demo",
            System.Net.Http.Json.JsonContent.Create(new HostDeploymentReferences([], [], [], [])));

        var copying = await Host::Quasar.ClusterDeployment.ClusterStorageActivity.BeginAsync(default); // the online capture
        var watch = Stopwatch.StartNew();
        using (var busy = await Collect())
        {
            Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
            Assert.Contains("Cluster storage is in use", await busy.Content.ReadAsStringAsync());
        }
        Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(10));
        copying.Dispose();

        using var idle = await Collect();
        Assert.True(idle.IsSuccessStatusCode, await idle.Content.ReadAsStringAsync());
    }

    // SE-3485: two confirmed rolls in a row took the relay's and the storage service's bundle out of Quasar's references
    // while both still ran from it. The collection deleted it, and the Host no longer knew its own processes.
    [Theory]
    [InlineData("gateways")]
    [InlineData("relays")]
    [InlineData("storages")]
    public async Task CollectionKeepsTheBundleAProcessOfTheHostStartedFrom(string kind)
    {
        if (!OperatingSystem.IsLinux()) return;
        string state = Path.Combine(_root, "state");
        (string Directory, string Manifest, string Sha256, string Installation) Prepared(string name)
        {
            const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            byte[] program = System.Text.Encoding.UTF8.GetBytes(name);
            byte[] inputs = JsonSerializer.SerializeToUtf8Bytes(new ClusterDeploymentInputs("demo", 1, "0.1.0", new string('a', 64),
                name, new string('b', 64), "/package", "/dependencies",
                new() { ["Package/program"] = new(HostApp.ExecutionBundle.Hash(program), program.Length, false) }),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            string installation = Path.Combine(state, "conversions/installations", HostApp.ExecutionBundle.Hash(inputs));
            Directory.CreateDirectory(Path.Combine(installation, "Package"), Private);
            File.WriteAllBytes(Path.Combine(installation, "inputs.json"), inputs);
            File.WriteAllBytes(Path.Combine(installation, "Package/program"), program);
            string directory = Path.Combine(state, "conversions", "work", name);
            string path = Path.Combine(directory, "bundle.json");
            Directory.CreateDirectory(directory, Private);
            var manifest = new HostApp.BundleManifest(1, name, [], [], RuntimeRoot: Path.Combine(_root, "runtime"),
                ClusterId: "demo", HostId: "host", ArtifactRoot: installation);
            File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            HostApp.DeploymentConfigurationReferences.Track(state, "demo", directory);
            return (directory, path, HostApp.ExecutionBundle.Hash(File.ReadAllBytes(path)), installation);
        }
        var running = Prepared("running");
        var unused = Prepared("unused");

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        string url = $"http://127.0.0.1:{port}";
        string tokenVariable = "HOST_COLLECTION_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(tokenVariable, "test-token");
        var stores = new[] { "gateways", "relays", "storages" }.ToDictionary(name => name, name => new HostApp.GatewaySpecStore(state, name));
        stores[kind].Apply(new GatewaySpec("demo", GatewayGoal.On, running.Manifest, running.Sha256, "running", [29416],
            Path.Combine(_root, "runtime", kind), StartGeneration: Guid.NewGuid()));
        var config = new HostApp.HostExecutorConfig("executor", "host", 2, [], state, new(url, tokenVariable));
        using var shutdown = new CancellationTokenSource();
        using var server = new HostApp.HostCommandServer(config.Command!, config, new HostApp.AttachmentStore(state, []),
            stores["gateways"], new HostApp.GatewayActualizer(state, "host"), relays: stores["relays"], storages: stores["storages"]);
        server.Start(shutdown.Token);
        using var client = new HttpClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "test-token");

        using var answer = await client.PostAsync(url + HostProtocol.RoutePrefix + "/deployment-references/demo",
            System.Net.Http.Json.JsonContent.Create(new HostDeploymentReferences([], [], [], [])));

        Assert.True(answer.IsSuccessStatusCode, await answer.Content.ReadAsStringAsync());
        Assert.True(File.Exists(running.Manifest));
        Assert.True(File.Exists(Path.Combine(running.Installation, "Package/program")));
        Assert.False(Directory.Exists(unused.Directory));
        Assert.False(Directory.Exists(unused.Installation));
        Environment.SetEnvironmentVariable(tokenVariable, null);
    }

    // A respawn between Quasar's status read and its write must not leave a live Gateway under goal Off.
    [Fact]
    public async Task HostRefusesAnOffThatCannotStopTheLiveGatewayBeforePersistingIt()
    {
        if (!OperatingSystem.IsLinux()) return;
        GatewaySpec spec = CreateBundle() with { Recover = true, RecoveryUpdate = true };
        string state = Path.Combine(_root, "state");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        string url = $"http://127.0.0.1:{port}";
        string tokenVariable = "HOST_OFF_GUARD_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(tokenVariable, "test-token");
        var config = new HostApp.HostExecutorConfig("executor", "host", 2, [], state, new(url, tokenVariable));
        var store = new HostApp.GatewaySpecStore(state);
        var actualizer = new HostApp.GatewayActualizer(state, "host");
        using var shutdown = new CancellationTokenSource();
        using var server = new HostApp.HostCommandServer(config.Command!, config, new HostApp.AttachmentStore(state, []), store, actualizer);
        server.Start(shutdown.Token);
        using var client = new HttpClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "test-token");
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
        Task<HttpResponseMessage> Put(GatewaySpec body) =>
            client.PutAsync(url + HostProtocol.GatewayRoute(body.ClusterId), System.Net.Http.Json.JsonContent.Create(body, options: json));
        try
        {
            using HttpResponseMessage started = await Put(spec);
            Assert.True(started.IsSuccessStatusCode, await started.Content.ReadAsStringAsync());
            GatewayStatus running = await ReconcileUntilAsync(actualizer, spec, GatewayObservedState.Running);
            using (var access = await client.PutAsync(url + HostProtocol.GatewayRoute(spec.ClusterId) + "/player-access",
                System.Net.Http.Json.JsonContent.Create(new GatewayPlayerAccessIntent(20, true, true), options: json)))
            {
                Assert.True(access.IsSuccessStatusCode, await access.Content.ReadAsStringAsync());
                var persisted = store.GetAll().Single();
                Assert.Equal(new GatewayPlayerAccessIntent(20, true, true), persisted.PlayerAccess);
                Assert.True(persisted.Recover);
                Assert.True(persisted.RecoveryUpdate);
                Assert.Equal(spec.StartGeneration, persisted.StartGeneration);
                Assert.Equal(running.ProcessId, (await actualizer.ReconcileAsync(persisted, default)).ProcessId);
            }
            var fence = new GatewayStopFence(running.ProcessId!.Value, running.LaunchedAt!.Value);
            foreach (GatewayStopFence? refused in new GatewayStopFence?[] { null, fence with { ProcessId = fence.ProcessId + 1 } })
            {
                using HttpResponseMessage response = await Put(spec with { Goal = GatewayGoal.Off, StopFence = refused });
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                Assert.Equal(GatewayGoal.On, store.GetAll().Single().Goal);
                Assert.Equal(GatewayGoal.On, new HostApp.GatewaySpecStore(state).GetAll().Single().Goal);
            }
            using HttpResponseMessage stopped = await Put(spec with { Goal = GatewayGoal.Off, StopFence = fence });
            Assert.True(stopped.IsSuccessStatusCode, await stopped.Content.ReadAsStringAsync());
            Assert.Equal(GatewayGoal.Off, store.GetAll().Single().Goal);
            actualizer.EnsureStopped(spec.ClusterId);
        }
        finally
        {
            shutdown.Cancel();
            Environment.SetEnvironmentVariable(tokenVariable, null);
        }
    }

    [Fact]
    public void PlayerAccessIntentSurvivesMissingSettingsAndRejectsStaleOrConflictingRevisions()
    {
        var spec = new GatewaySpec("cluster", GatewayGoal.Off, Path.Combine(_root, "bundle.json"),
            new string('a', 64), "revision", [29416], Path.Combine(_root, "run"),
            PlayerAccess: new(20, true, true));
        var store = new HostApp.GatewaySpecStore(_root);
        store.Apply(spec);
        Assert.Equal(spec.PlayerAccess, store.Apply(spec with { PlayerAccess = null }).PlayerAccess);
        Assert.Throws<InvalidOperationException>(() => store.Apply(spec with { PlayerAccess = new(19, false, false) }));
        Assert.Throws<InvalidOperationException>(() => store.Apply(spec with { PlayerAccess = new(20, false, false) }));
        var disabled = store.Apply(spec with { PlayerAccess = new(21, false, false) });
        Assert.Equal(disabled.PlayerAccess, new HostApp.GatewaySpecStore(_root).GetAll().Single().PlayerAccess);
    }

    [Fact]
    public void TrustedLaunchIntentOverridesBundleEnvironmentAndNeverLeaksFromTheHost()
    {
        var spec = new GatewaySpec("cluster", GatewayGoal.On, Path.Combine(_root, "bundle.json"),
            new string('a', 64), "revision", [29416], Path.Combine(_root, "run"),
            PlayerAccess: new(20, true, true));
        var spawn = new HostApp.GatewaySpawnSpec("gateway", "", [], new()
        { ["QUASAR_PLAYER_WHITELIST"] = "false", ["QUASAR_PLAYER_ACCESS_REVISION"] = "0" });
        var start = HostApp.GatewayActualizer.CreateStartInfo(spec, spawn, _root, "/bin/sleep");
        Assert.Equal("true", start.Environment["QUASAR_PLAYER_WHITELIST"]);
        Assert.Equal("20", start.Environment["QUASAR_PLAYER_ACCESS_REVISION"]);
        var absent = HostApp.GatewayActualizer.CreateStartInfo(spec with { PlayerAccess = null }, spawn, _root, "/bin/sleep");
        Assert.False(absent.Environment.ContainsKey("QUASAR_PLAYER_WHITELIST"));
        Assert.False(absent.Environment.ContainsKey("QUASAR_PLAYER_ACCESS_REVISION"));
    }

    [Fact]
    public async Task ActiveAuthenticationRefusesAnOldGatewayPackageWithoutLaunchingIt()
    {
        if (!OperatingSystem.IsLinux()) return;
        var spec = CreateBundle() with { PlayerAccess = new(20, true, true) };
        using var actualizer = new HostApp.GatewayActualizer(Path.Combine(_root, "state"), "host");
        var failed = await ReconcileUntilAsync(actualizer, spec, GatewayObservedState.Failed);
        Assert.Contains("does not declare player authentication", failed.Failure);
        Assert.Null(failed.ProcessId);
    }

    [Fact]
    public async Task BusyGatewayPortReportsConflictWithoutLaunching()
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var spec = CreateBundle() with { Ports = [port] };
        using var actualizer = new HostApp.GatewayActualizer(Path.Combine(_root, "state"), "host");
        var status = await ReconcileUntilAsync(
            actualizer,
            spec,
            GatewayObservedState.UnmanagedConflict
        );
        Assert.Contains($"reserved port {port} is already in use", status.Failure);
        Assert.Null(status.ProcessId);
    }

    private GatewaySpec CreateBundle()
    {
        string bundle = Path.Combine(_root, "bundle");
        Directory.CreateDirectory(Path.Combine(bundle, "seed"));
        // Named sleep: on uutils coreutils (Ubuntu 26.04) /bin/sleep is a multicall binary that
        // picks the tool by argv[0], so a copy named anything else exits at once.
        string executable = Path.Combine(bundle, "sleep");
        File.Copy("/bin/sleep", executable);
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(Path.Combine(bundle, "seed/world.dat"), "original world");
        string Hash(string path) => HostApp.ExecutionBundle.Hash(File.ReadAllBytes(path));
        var manifest = new HostApp.BundleManifest(1, "revision-1", [new("sleep", Hash(executable))], [],
            new HostApp.GatewaySpawnSpec("sleep", "", ["60"], new()),
            ConfigFiles: [new("seed/world.dat", Hash(Path.Combine(bundle, "seed/world.dat")))],
            RuntimeRoot: Path.Combine(_root, "runtime"), InitialDirectories: new() { ["world"] = "seed" },
            ClusterId: "cluster", HostId: "host");
        string path = Path.Combine(bundle, "bundle.json");
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        // The sleep stub never listens. Choose an unused port below Linux's default ephemeral
        // range so the command server and other tests do not get it from bind(0).
        var network = IPGlobalProperties.GetIPGlobalProperties();
        var busy = network.GetActiveTcpListeners().Concat(network.GetActiveUdpListeners());
        int port = Enumerable
            .Range(10000, 10000)
            .Except(busy.Select(endpoint => endpoint.Port))
            .First();
        return new GatewaySpec("cluster", GatewayGoal.On, path, Hash(path), "revision-1", [port],
            Path.Combine(_root, "runtime/gateway"), StartGeneration: Guid.NewGuid());
    }

    private static async Task<GatewayStatus> ReconcileUntilAsync(HostApp.GatewayActualizer actualizer, GatewaySpec spec,
        GatewayObservedState expected)
    {
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            GatewayStatus status = await actualizer.ReconcileAsync(spec, CancellationToken.None);
            if (status.Observed == expected)
                return status;
            if (
                status.Observed != GatewayObservedState.Missing
                || deadline.Elapsed > TimeSpan.FromSeconds(30)
            )
                Assert.Fail($"Expected {expected}, observed {status.Observed}: {status.Failure}");
            await Task.Delay(50);
        }
    }

    private static async Task StopAsync(HostApp.GatewayActualizer actualizer, GatewaySpec spec, GatewayStatus running)
    {
        GatewayStatus stopped = await actualizer.ReconcileAsync(spec with
        {
            Goal = GatewayGoal.Off,
            StopFence = new(running.ProcessId!.Value, running.LaunchedAt!.Value),
        }, CancellationToken.None);
        Assert.Equal(GatewayObservedState.Missing, stopped.Observed);
        Assert.Null(stopped.Metrics);
    }
}
