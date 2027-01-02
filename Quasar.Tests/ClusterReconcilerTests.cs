using System.Net.Http.Json;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Host.Contract.V1;
using Quasar.Models;
using Quasar.Services;
using Xunit;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace Quasar.Tests;

// A reconcile pass skips a cluster when it can't take the process-wide storage lease at once, and any
// other test touching that lease in parallel can make it miss, so these tests can't run alongside them.
[Collection("Cluster storage")]
public sealed class ClusterReconcilerTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"quasar-reconciler-{Guid.NewGuid():N}");
    private readonly string _tokenVariable = "QUASAR_RECONCILER_TEST_" + Guid.NewGuid().ToString("N");

    [Fact]
    public async Task ClusterBusyWithALongOperationIsSkippedInsteadOfStallingTheLoop()
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.On);
        int hostCalls = 0;
        var host = new ContractHandler((_, _) => { hostCalls++; return HostResponse(Host([GatewayStatus(GatewayGoal.On, GatewayObservedState.Running)])); });
        var gateway = new ContractHandler((_, _) => GatewayResponse(Status(Admin.ClusterPhase.Serving)));
        var reconciler = CreateReconciler(catalog, gateway, host);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // A backup, restore or activation holds the lifecycle gate for the whole transfer.
        Task busy = catalog.WithLifecycleAsync("demo", async _ => { entered.SetResult(); await release.Task; return true; }, default);
        await entered.Task;

        await reconciler.ReconcileAllAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, hostCalls);

        release.SetResult(); await busy;
        await reconciler.ReconcileAllAsync(CancellationToken.None);
        Assert.True(hostCalls > 0);
    }

    [Fact]
    public async Task OnStartsGatewayOnceThenOnlyObserves()
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.On);
        GatewayStatus hostState = GatewayStatus(GatewayGoal.Off, GatewayObservedState.Missing);
        int applies = 0;
        var host = new ContractHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Put)
            {
                applies++;
                hostState = GatewayStatus(GatewayGoal.On, GatewayObservedState.Running);
                return HostResponse(hostState);
            }
            return HostResponse(Host( [hostState]));
        });
        var gateway = new ContractHandler((_, _) => GatewayResponse(Status(Admin.ClusterPhase.Serving)));
        var reconciler = CreateReconciler(catalog, gateway, host);

        await reconciler.ReconcileAllAsync(CancellationToken.None);
        await reconciler.ReconcileAllAsync(CancellationToken.None);

        Assert.Equal(1, applies);
        Assert.Equal(ClusterReconcileState.Converged, reconciler.GetStatus("demo").State);
    }

    [Fact]
    public async Task OffGracefullyShutsGatewayBeforeStoppingProcess()
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.Off);
        var order = new List<string>();
        GatewayStatus hostState = GatewayStatus(GatewayGoal.On, GatewayObservedState.Running);
        var host = new ContractHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Put)
            {
                order.Add("host-off");
                var requestSpec = JsonSerializer.Deserialize<GatewaySpec>(
                    request.Content!.ReadAsStringAsync().GetAwaiter().GetResult(), JsonOptions)!;
                Assert.Equal(new GatewayStopFence(42, DateTimeOffset.UnixEpoch), requestSpec.StopFence);
                hostState = GatewayStatus(GatewayGoal.Off, GatewayObservedState.Missing);
                return HostResponse(hostState);
            }
            order.Add("host-status");
            return HostResponse(Host( [hostState]));
        });
        Admin.ClusterPhase phase = Admin.ClusterPhase.Bootstrapping;
        var gateway = new ContractHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                order.Add("gateway-shutdown");
                phase = Admin.ClusterPhase.Down;
                var result = new Admin.AdminOperation("shutdown-1", "shutdown", Admin.AdminOperationState.Succeeded,
                    "test", request.Headers.GetValues("Idempotency-Key").Single(), DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow, null, null, null);
                return GatewayResponse(result);
            }
            order.Add("gateway-status");
            return GatewayResponse(Status(phase));
        });
        var reconciler = CreateReconciler(catalog, gateway, host);

        await reconciler.ReconcileAllAsync(CancellationToken.None);

        Assert.Equal(["host-status", "gateway-status", "gateway-shutdown", "gateway-status", "host-off"], order);
        Assert.Equal(ClusterReconcileState.Converged, reconciler.GetStatus("demo").State);
    }

    [Fact]
    public async Task SaveAndStopAllIncludesClusterAndWaitsForItsFencedStopConfirmation()
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using var catalog = CreateCatalog(DedicatedServerGoalState.On);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GatewayStatus hostState = GatewayStatus(GatewayGoal.On, GatewayObservedState.Running);
        var phase = Admin.ClusterPhase.Serving;
        var host = new AsyncHandler(async (request, token) =>
        {
            if (request.Method == HttpMethod.Put)
            {
                Assert.Equal(Admin.ClusterPhase.Down, phase);
                var spec = JsonSerializer.Deserialize<GatewaySpec>(await request.Content!.ReadAsStringAsync(token), JsonOptions)!;
                Assert.Equal(new GatewayStopFence(42, DateTimeOffset.UnixEpoch), spec.StopFence);
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                hostState = GatewayStatus(GatewayGoal.Off, GatewayObservedState.Missing);
                return HostResponse(hostState);
            }
            return HostResponse(Host([hostState]));
        });
        var gateway = new ContractHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                Assert.EndsWith("/shutdown", request.RequestUri!.AbsolutePath);
                phase = Admin.ClusterPhase.Down;
                return GatewayResponse(new Admin.AdminOperation("shutdown-all", "shutdown", Admin.AdminOperationState.Succeeded,
                    "quasar-power", request.Headers.GetValues("Idempotency-Key").Single(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null, null));
            }
            return GatewayResponse(Status(phase));
        });
        var operations = new ClusterOperationStore(Path.Combine(_directory, "power-operations"));
        var client = new ClusterGatewayClient(new HttpClient(gateway));
        var hosts = new ClusterHostClient(new HttpClient(host));
        var reconciler = new ClusterReconciler(catalog, client, hosts, operations, NullLogger<ClusterReconciler>.Instance);
        var options = new WebServiceOptions();
        using var supervisor = new DedicatedServerSupervisor(null!, new AgentRegistry(null!, null!, null!, null!), null!, null!, null!, options, null!, NullLogger<DedicatedServerSupervisor>.Instance);
        var lifetime = new PowerLifetime();
        var service = new QuasarShutdownService(lifetime, supervisor, options, NullLogger<QuasarShutdownService>.Instance,
            catalog, new(catalog, operations, client, hosts), reconciler);
        var messages = new ConcurrentQueue<string>();
        var stopping = service.StopAllServersAsync(new ProgressSink(messages.Enqueue), setGoalStateOff: true);
        try
        {
            await Task.WhenAny(entered.Task, stopping).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(entered.Task.IsCompleted, stopping.Exception?.ToString());
            Assert.False(stopping.IsCompleted);
            Assert.Equal(DedicatedServerGoalState.Off, catalog.GetCluster("demo")!.GoalState);
            Assert.Contains(messages, message => message.Contains("Saving and stopping cluster 'Demo'"));
            Assert.DoesNotContain(messages, message => message.StartsWith("All managed"));
        }
        finally { release.TrySetResult(); }
        await stopping.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(catalog.GetCluster("demo")!.HasCleanShutdownProof());
        Assert.Equal("All managed servers and clusters have stopped.", messages.Last());
        Assert.False(lifetime.Stopped);
    }

    [Fact]
    public async Task SaveAndStopAllReportsDirtyClusterWithoutForcingTheGatewayOrStoppingQuasar()
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using var catalog = CreateCatalog(DedicatedServerGoalState.On);
        var host = new ContractHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return HostResponse(Host([GatewayStatus(GatewayGoal.On, GatewayObservedState.Running)]));
        });
        var gateway = new ContractHandler((_, _) => GatewayResponse(Status(Admin.ClusterPhase.Down)))
            { Snapshots = [Snapshot("partition:11")] };
        var operations = new ClusterOperationStore(Path.Combine(_directory, "power-operations"));
        var client = new ClusterGatewayClient(new HttpClient(gateway));
        var hosts = new ClusterHostClient(new HttpClient(host));
        var reconciler = new ClusterReconciler(catalog, client, hosts, operations, NullLogger<ClusterReconciler>.Instance);
        var options = new WebServiceOptions();
        using var supervisor = new DedicatedServerSupervisor(null!, new AgentRegistry(null!, null!, null!, null!), null!, null!, null!, options, null!, NullLogger<DedicatedServerSupervisor>.Instance);
        var lifetime = new PowerLifetime();
        var service = new QuasarShutdownService(lifetime, supervisor, options, NullLogger<QuasarShutdownService>.Instance,
            catalog, new(catalog, operations, client, hosts), reconciler);
        var messages = new ConcurrentQueue<string>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.StopAllServersAsync(new ProgressSink(messages.Enqueue), setGoalStateOff: true));
        Assert.Contains("partition:11", error.Message);
        Assert.Null(catalog.GetCluster("demo")!.ShutdownProof);
        Assert.Equal(DedicatedServerGoalState.Off, catalog.GetCluster("demo")!.GoalState);
        Assert.False(lifetime.Stopped);
        Assert.Contains(messages, message => message.Contains("Could not stop cluster"));
        Assert.DoesNotContain(messages, message => message.StartsWith("All managed"));
    }

    // SE-2011: a start that never served left the Gateway running in Bootstrapping. Goal Off waits for a drain that
    // never comes, so the Host kept its goal On and respawned the Gateway the operator killed, and the restore's
    // activation refused ("Gateway must be verifiably stopped before activation"). The restore now stops it first.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestoreStopsAGatewayStuckBeforeServingWithAFencedOff(bool stops)
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using var catalog = CreateCatalog(DedicatedServerGoalState.Off, managed: true);
        GatewaySpec? applied = null;
        bool nodesChecked = false;
        var host = new ContractHandler((request, _) =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path.Contains("/recovery-readiness/"))
            {
                nodesChecked = true;
                return HostResponse(new HostRecoveryReadiness("host", new string('a', 64)));
            }
            if (request.Method == HttpMethod.Put)
            {
                applied = request.Content!.ReadFromJsonAsync<GatewaySpec>(JsonOptions).GetAwaiter().GetResult();
                return HostResponse(stops
                    ? GatewayStatus(GatewayGoal.Off, GatewayObservedState.Missing)
                    : GatewayStatus(GatewayGoal.On, GatewayObservedState.Running) with { Failure = "stop_failed:busy" });
            }
            return HostResponse(Host([GatewayStatus(GatewayGoal.On, GatewayObservedState.Running)]));
        });
        var hosts = new ClusterHostClient(new HttpClient(host));
        var backups = new ClusterBackupService(catalog, hosts, new ClusterOperationStore(Path.Combine(_directory, "ops")),
            null!, new WebServiceOptions(), null!, new ClusterGatewayClient(new HttpClient(new ContractHandler((_, _) =>
                GatewayResponse(Status(Admin.ClusterPhase.Bootstrapping))))));

        Task stopping = backups.StopGatewayForRestoreAsync(catalog.GetCluster("demo")!, CancellationToken.None);
        if (stops) await stopping;
        else Assert.Contains("stop_failed:busy", (await Assert.ThrowsAsync<InvalidOperationException>(() => stopping)).Message);

        Assert.True(nodesChecked);
        Assert.NotNull(applied);
        Assert.Equal(GatewayGoal.Off, applied!.Goal);
        Assert.Equal(new GatewayStopFence(42, DateTimeOffset.UnixEpoch), applied.StopFence);
    }

    [Fact]
    public async Task RestoreLeavesAStoppedGatewayAlone()
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using var catalog = CreateCatalog(DedicatedServerGoalState.Off, managed: true);
        var host = new ContractHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return HostResponse(Host([GatewayStatus(GatewayGoal.Off, GatewayObservedState.Missing)]));
        });
        var backups = new ClusterBackupService(catalog, new ClusterHostClient(new HttpClient(host)),
            new ClusterOperationStore(Path.Combine(_directory, "ops")), null!, new WebServiceOptions(), null!,
            new ClusterGatewayClient(new HttpClient(host)));
        await backups.StopGatewayForRestoreAsync(catalog.GetCluster("demo")!, CancellationToken.None);
    }

    private sealed class ProgressSink(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    private sealed class PowerLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public bool Stopped { get; private set; }
        public void StopApplication() => Stopped = true;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedShutdownWithEmptyNodesRequiresRecoveryWithoutRepeatingMutation(bool retainEmptyNode)
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.Off);
        int shutdowns = 0;
        var host = new ContractHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return HostResponse(Host([GatewayStatus(GatewayGoal.On, GatewayObservedState.Running)]));
        });
        var emptyNode = new Admin.NodeStatus("world-authority", "wa", 2, Admin.NodeRole.WorldAuthority,
            Admin.NodeState.Empty, "127.0.0.1:28100", null, DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch, 0, 0, "host", false);
        var gateway = new ContractHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                shutdowns++;
                return GatewayError(HttpStatusCode.Conflict, "shutdown_failed",
                    "Graceful shutdown is waiting for Empty nodes and final saves; dirty: global");
            }
            return GatewayResponse(Status(Admin.ClusterPhase.Draining) with
                { Nodes = retainEmptyNode ? [emptyNode] : [] });
        });
        var reconciler = CreateReconciler(catalog, gateway, host);

        await reconciler.ReconcileAllAsync(default);
        await reconciler.ReconcileAllAsync(default);
        await CreateReconciler(catalog, gateway, host).ReconcileAllAsync(default);

        Assert.Equal(1, shutdowns);
        Assert.Equal(ClusterReconcileState.ConfigurationRequired, reconciler.GetStatus("demo").State);
        Assert.Equal("shutdown_recovery_required", reconciler.GetStatus("demo").ErrorCode);
        Assert.Contains("dirty: global", reconciler.GetStatus("demo").Message);
        Assert.Null(catalog.GetCluster("demo")!.ShutdownProof);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DirtyOrUnprovenShutdownIsNotRecordedAsClean(bool hasSnapshot)
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.Off);
        int hostApplies = 0;
        var host = new ContractHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Put) hostApplies++;
            return HostResponse(Host([GatewayStatus(GatewayGoal.On, GatewayObservedState.Running)]));
        });
        // An emergency shutdown also reaches Down with a marker; only its snapshot names the dirty state.
        var gateway = new ContractHandler((_, _) => GatewayResponse(Status(Admin.ClusterPhase.Down)))
        {
            Snapshots = hasSnapshot
                ? [Snapshot() with { SnapshotId = "earlier", ClusterTime = 1 }, Snapshot("partition:11", "node:node-1")]
                : [Snapshot() with { ClusterTime = 1 }],
        };
        var reconciler = CreateReconciler(catalog, gateway, host);

        await reconciler.ReconcileAllAsync(default);

        ClusterReconcileStatus status = reconciler.GetStatus("demo");
        Assert.Equal(0, hostApplies);
        Assert.Equal(ClusterReconcileState.ConfigurationRequired, status.State);
        Assert.Equal("shutdown_recovery_required", status.ErrorCode);
        if (hasSnapshot) Assert.Contains("partition:11, node:node-1", status.Message);
        Assert.Null(catalog.GetCluster("demo")!.ShutdownProof);
        Assert.False(new ClusterOperationStore(Path.Combine(_directory, "operations")).HasPendingShutdown("demo"));
    }

    [Fact]
    public async Task OnDoesNotRestartAfterDirtyShutdownAtHostRestart()
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using var catalog = CreateCatalog(DedicatedServerGoalState.On);
        Guid generation = Guid.NewGuid();
        await catalog.SetGatewayAsync("demo", Spec() with { StartGeneration = generation });
        var current = GatewayStatus(GatewayGoal.On, GatewayObservedState.Running) with { StartGeneration = generation };
        var host = new ContractHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return HostResponse(Host([current]) with { StartedAt = DateTimeOffset.UnixEpoch.AddSeconds(60) });
        });
        var gateway = new ContractHandler((_, _) => GatewayResponse(Status(Admin.ClusterPhase.Down)))
            { Snapshots = [Snapshot("global")] };
        var reconciler = CreateReconciler(catalog, gateway, host);

        await reconciler.ReconcileAllAsync(default);

        Assert.Equal(generation, catalog.GetCluster("demo")!.Gateway!.StartGeneration);
        Assert.Equal("cluster_down", reconciler.GetStatus("demo").ErrorCode);
    }

    [Fact]
    public async Task NewGenerationDoesNotStopDirtyDownGateway()
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using var catalog = CreateCatalog(DedicatedServerGoalState.On);
        Guid oldGeneration = Guid.NewGuid();
        await catalog.SetGatewayAsync("demo", Spec() with { StartGeneration = Guid.NewGuid() });
        var current = GatewayStatus(GatewayGoal.On, GatewayObservedState.Running) with { StartGeneration = oldGeneration };
        var host = new ContractHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return HostResponse(Host([current]));
        });
        var gateway = new ContractHandler((_, _) => GatewayResponse(Status(Admin.ClusterPhase.Down)))
            { Snapshots = [Snapshot("global")] };
        var reconciler = CreateReconciler(catalog, gateway, host);

        await reconciler.ReconcileAllAsync(default);

        Assert.Equal(ClusterReconcileState.ConfigurationRequired, reconciler.GetStatus("demo").State);
        Assert.Equal("shutdown_recovery_required", reconciler.GetStatus("demo").ErrorCode);
        Assert.Contains("global", reconciler.GetStatus("demo").Message);
    }

    [Fact]
    public async Task PersistedOffWithoutProofRequiresRecoveryAndDoesNotRestartGateway()
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.Off);
        int gatewayCalls = 0, hostApplies = 0;
        GatewayStatus hostState = GatewayStatus(GatewayGoal.Off, GatewayObservedState.Missing);
        var host = new ContractHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Put) hostApplies++;
            return request.Method == HttpMethod.Put
                ? HostResponse(hostState)
                : HostResponse(Host( [hostState]));
        });
        var gateway = new ContractHandler((_, _) =>
        {
            gatewayCalls++;
            return GatewayResponse(Status(Admin.ClusterPhase.Down));
        });
        var reconciler = CreateReconciler(catalog, gateway, host);

        await reconciler.ReconcileAllAsync(CancellationToken.None);

        Assert.Equal(0, gatewayCalls);
        Assert.Equal(0, hostApplies);
        Assert.Equal(ClusterReconcileState.ConfigurationRequired, reconciler.GetStatus("demo").State);
        Assert.Equal("shutdown_unverified", reconciler.GetStatus("demo").ErrorCode);
        Assert.Null(reconciler.GetStatus("demo").ClusterPhase);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public async Task ActivatedGatewayThatNeverRanIsCleanlyDown(
        bool currentProof,
        bool stopped,
        bool converged
    )
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(
            DedicatedServerGoalState.Off,
            activation: cluster =>
                new(currentProof ? cluster.GetLifecycleId() : "older-lifecycle", null)
        );
        int gatewayCalls = 0,
            hostApplies = 0;
        // A Gateway that ran and stopped reports the fence of its stop; a freshly activated one has none.
        GatewayStatus hostState = GatewayStatus(GatewayGoal.Off, GatewayObservedState.Missing);
        if (!stopped)
            hostState = hostState with { CompletedStopFence = null };
        var host = new ContractHandler(
            (request, _) =>
            {
                if (request.Method == HttpMethod.Put)
                    hostApplies++;
                return HostResponse(Host([hostState]));
            }
        );
        var gateway = new ContractHandler(
            (_, _) =>
            {
                gatewayCalls++;
                return GatewayResponse(Status(Admin.ClusterPhase.Down));
            }
        );
        var reconciler = CreateReconciler(catalog, gateway, host);

        await reconciler.ReconcileAllAsync(CancellationToken.None);

        var status = reconciler.GetStatus("demo");
        Assert.Equal(0, gatewayCalls);
        Assert.Equal(0, hostApplies);
        Assert.Equal(
            converged
                ? ClusterReconcileState.Converged
                : ClusterReconcileState.ConfigurationRequired,
            status.State
        );
        Assert.Equal(converged ? null : "shutdown_unverified", status.ErrorCode);
        Assert.Equal(converged ? Admin.ClusterPhase.Down : null, status.ClusterPhase);
    }

    // SE-2368: Start, then Stop before a pass applied the new spec (the Host did not answer). Nothing ran: the Host still
    // shows the stopped Gateway the evidence was written for, so the cluster is cleanly Down and can start again. A Host
    // that shows another stop (the Gateway ran since) is no evidence.
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    public async Task StartThenStopBeforeTheHostGotTheSpecKeepsTheEvidence(bool activated, bool ranSince, bool converged)
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        Guid generation = Guid.NewGuid();
        var fence = new GatewayStopFence(42, DateTimeOffset.UnixEpoch);
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.Off, managed: true, generation: generation,
            activation: activated ? cluster => new(cluster.GetLifecycleId(), null) : null,
            shutdown: activated ? null : cluster => new(cluster.GetLifecycleId(), DateTimeOffset.UnixEpoch, fence));
        GatewayStatus hostState = GatewayStatus(GatewayGoal.Off, GatewayObservedState.Missing) with
        {
            StartGeneration = generation,
            CompletedStopFence = activated ? null : ranSince ? new(77, DateTimeOffset.UnixEpoch) : fence,
        };
        int applies = 0;
        var host = new ContractHandler((request, _) =>
        {
            if (request.Method != HttpMethod.Put) return HostResponse(Host([hostState]));
            applies++;
            throw new HttpRequestException("Host did not answer");
        });
        var gateway = new ContractHandler((_, _) => throw new InvalidOperationException("No Gateway call expected."));
        var reconciler = CreateReconciler(catalog, gateway, host);
        Assert.True(ClusterCommandService.CanStartFromHostState(catalog.GetCluster("demo")!, Host([hostState])) || ranSince);

        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        await reconciler.ReconcileAllAsync(default);
        Assert.Equal(1, applies);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.Off);
        await reconciler.ReconcileAllAsync(default);

        var status = reconciler.GetStatus("demo");
        var cluster = catalog.GetCluster("demo")!;
        Assert.Equal(converged ? ClusterReconcileState.Converged : ClusterReconcileState.ConfigurationRequired, status.State);
        Assert.Equal(converged ? null : "shutdown_unverified", status.ErrorCode);
        Assert.Equal(converged ? Admin.ClusterPhase.Down : null, status.ClusterPhase);
        Assert.Equal(converged, cluster.IsProvenStopped());
        Assert.Equal(converged, ClusterCommandService.CanStartFromHostState(cluster, Host([hostState])));
        Assert.Equal(converged ? generation : cluster.Gateway!.StartGeneration, cluster.Gateway!.StartGeneration);
        Assert.Equal(1, applies);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanFencedStopCompletesShutdownJournalEvenWhenRemoteAcknowledgementWasLost(bool lostHostReply)
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using var catalog = CreateCatalog(DedicatedServerGoalState.Off);
        GatewayStatus state = GatewayStatus(GatewayGoal.On, GatewayObservedState.Running);
        bool down = false;
        var gateway = new ContractHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                down = true;
                return GatewayResponse(new Admin.AdminOperation("shutdown-1", "shutdown", Admin.AdminOperationState.Running,
                    "test", request.Headers.GetValues("Idempotency-Key").Single(), DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow, null, null, null));
            }
            return GatewayResponse(Status(down ? Admin.ClusterPhase.Down : Admin.ClusterPhase.Serving));
        });
        var host = new ContractHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Put)
            {
                state = GatewayStatus(GatewayGoal.Off, GatewayObservedState.Missing);
                if (lostHostReply) throw new HttpRequestException("stop reply lost");
                return HostResponse(state);
            }
            return HostResponse(Host([state]));
        });
        ClusterOperationStore Store() => new(Path.Combine(_directory, "operations"));
        await CreateReconciler(catalog, gateway, host).ReconcileAllAsync(default);
        Assert.True(Store().HasPendingShutdown("demo"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Store().CompleteShutdownAsync(catalog.GetCluster("demo")!, default));
        await CreateReconciler(catalog, gateway, host).ReconcileAllAsync(default);
        if (lostHostReply)
        {
            Assert.True(Store().HasPendingShutdown("demo"));
            state = state with { CompletedStopFence = new(43, DateTimeOffset.UnixEpoch) };
            await CreateReconciler(catalog, gateway, host).ReconcileAllAsync(default);
            Assert.True(Store().HasPendingShutdown("demo"));
            state = GatewayStatus(GatewayGoal.Off, GatewayObservedState.Missing);
            await CreateReconciler(catalog, gateway, host).ReconcileAllAsync(default);
        }
        Assert.False(Store().HasPendingShutdown("demo"));
        var record = Directory.EnumerateFiles(Path.Combine(_directory, "operations"), "*.json").Single();
        using var saved = JsonDocument.Parse(await File.ReadAllBytesAsync(record));
        Assert.Equal("clean-shutdown-proof", saved.RootElement.GetProperty("result").GetProperty("confirmation").GetString());
    }

    [Fact]
    public async Task OnWaitsWhileNewGatewayAdminApiStarts()
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.On);
        GatewayStatus hostState = GatewayStatus(GatewayGoal.Off, GatewayObservedState.Missing);
        var host = new ContractHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Put)
                hostState = GatewayStatus(GatewayGoal.On, GatewayObservedState.Running);
            return request.Method == HttpMethod.Put
                ? HostResponse(hostState)
                : HostResponse(Host( [hostState]));
        });
        var gateway = new ContractHandler((_, _) => throw new HttpRequestException("starting"));
        var reconciler = CreateReconciler(catalog, gateway, host);

        await reconciler.ReconcileAllAsync(CancellationToken.None);

        ClusterReconcileStatus status = reconciler.GetStatus("demo");
        Assert.Equal(ClusterReconcileState.Converging, status.State);
        Assert.Equal("gateway_api_starting", status.ErrorCode);
    }

    [Fact]
    public async Task FailedGatewayStartCarriesTheGatewayOutput()
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.On);
        string[] output = ["dlopen failed: steamclient.so", "Steam GameServer.Init failed on 0.0.0.0:31400"];
        GatewayStatus failed = GatewayStatus(GatewayGoal.On, GatewayObservedState.Failed)
            with { Failure = "process_exited:exit_code=1", Output = output };
        var host = new ContractHandler((request, _) =>
            request.Method == HttpMethod.Put ? HostResponse(failed) : HostResponse(Host([])));
        var gateway = new ContractHandler((_, _) => throw new HttpRequestException("not started"));
        var reconciler = CreateReconciler(catalog, gateway, host);

        await reconciler.ReconcileAllAsync(CancellationToken.None);

        ClusterReconcileStatus status = reconciler.GetStatus("demo");
        Assert.Equal("gateway_start_failed", status.ErrorCode);
        Assert.Equal("process_exited:exit_code=1", status.Message);
        Assert.Equal(output, status.GatewayOutput);
    }

    [Fact]
    public async Task CleanProofSurvivesLostHostResponseAndWorkerRestart()
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.Off);
        GatewayStatus hostState = GatewayStatus(GatewayGoal.On, GatewayObservedState.Running);
        var host = new ContractHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Put)
            {
                Assert.NotNull(catalog.GetCluster("demo")!.ShutdownProof);
                hostState = GatewayStatus(GatewayGoal.Off, GatewayObservedState.Missing);
                throw new HttpRequestException("response lost after stop");
            }
            return HostResponse(Host( [hostState]));
        });
        var gateway = new ContractHandler((_, _) => GatewayResponse(Status(Admin.ClusterPhase.Down)));
        await CreateReconciler(catalog, gateway, host).ReconcileAllAsync(default);

        using ClusterCatalog recovered = OpenCatalog();
        var unavailable = new ContractHandler((_, _) => throw new InvalidOperationException("Gateway must stay stopped"));
        var reconciler = CreateReconciler(recovered, unavailable, host);
        await reconciler.ReconcileAllAsync(default);
        Assert.Equal(ClusterReconcileState.Converged, reconciler.GetStatus("demo").State);
        Assert.Equal(Admin.ClusterPhase.Down, reconciler.GetStatus("demo").ClusterPhase);

        hostState = hostState with { CompletedStopFence = new(43, DateTimeOffset.UnixEpoch) };
        await reconciler.ReconcileAllAsync(default);
        Assert.Equal("shutdown_unverified", reconciler.GetStatus("demo").ErrorCode);
        hostState = GatewayStatus(GatewayGoal.Off, GatewayObservedState.Missing);

        // Repeating Off is idempotent; changing configuration invalidates the proof.
        string identity = recovered.GetCluster("demo")!.GetLifecycleId();
        await recovered.SetGoalStateAsync("demo", DedicatedServerGoalState.Off);
        Assert.Equal(identity, recovered.GetCluster("demo")!.GetLifecycleId());
        await recovered.SetGatewayAsync("demo", Spec() with { ConfigRevision = "r2" });
        await reconciler.ReconcileAllAsync(default);
        Assert.Equal("shutdown_unverified", reconciler.GetStatus("demo").ErrorCode);
        Assert.Null(recovered.GetCluster("demo")!.ShutdownProof);
    }

    [Fact]
    public async Task ShutdownJournalReplaysLostResponseThenPollsSameOperationAfterRestart()
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.Off);
        GatewayStatus hostState = GatewayStatus(GatewayGoal.On, GatewayObservedState.Running);
        int stops = 0, posts = 0, polls = 0;
        string? key = null;
        bool down = false;
        var host = new ContractHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Put)
            {
                stops++;
                hostState = GatewayStatus(GatewayGoal.Off, GatewayObservedState.Missing);
                return HostResponse(hostState);
            }
            return HostResponse(Host( [hostState]));
        });
        var gateway = new ContractHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                string attemptKey = request.Headers.GetValues("Idempotency-Key").Single();
                if (posts++ == 0)
                {
                    key = attemptKey;
                    throw new HttpRequestException("lost shutdown response");
                }
                Assert.Equal(key, attemptKey);
                return GatewayResponse(Operation(Admin.AdminOperationState.Running));
            }
            if (request.RequestUri!.AbsolutePath.EndsWith("/operations/shutdown-1"))
            {
                polls++;
                down = true;
                return GatewayResponse(Operation(Admin.AdminOperationState.Succeeded));
            }
            return GatewayResponse(Status(down ? Admin.ClusterPhase.Down : Admin.ClusterPhase.Serving));
        });
        await CreateReconciler(catalog, gateway, host).ReconcileAllAsync(default);
        Assert.Equal(0, stops);
        await CreateReconciler(catalog, gateway, host).ReconcileAllAsync(default);
        Assert.Equal(0, stops);
        var recovered = CreateReconciler(catalog, gateway, host);
        await recovered.ReconcileAllAsync(default);
        Assert.Equal(2, posts);
        Assert.Equal(1, polls);
        Assert.Equal(1, stops);
        Assert.Equal(ClusterReconcileState.Converged, recovered.GetStatus("demo").State);

        Admin.AdminOperation Operation(Admin.AdminOperationState state) => new(
            "shutdown-1", "shutdown", state, "test", key!, DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow, null, null, null);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(GatewayObservedState.Missing)]
    [InlineData(GatewayObservedState.Failed)]
    [InlineData(GatewayObservedState.UnmanagedConflict)]
    public async Task OffNeverLaunchesGatewayForRecovery(GatewayObservedState? observed)
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.Off);
        var host = new ContractHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return HostResponse(Host( observed is { } state
                ? [GatewayStatus(GatewayGoal.On, state)] : []));
        });
        var gateway = new ContractHandler((_, _) => throw new InvalidOperationException("must not contact Gateway"));
        var reconciler = CreateReconciler(catalog, gateway, host);
        await reconciler.ReconcileAllAsync(default);
        Assert.Equal(ClusterReconcileState.ConfigurationRequired, reconciler.GetStatus("demo").State);
    }

    [Theory]
    [InlineData(null)] // an older Host, without the Off guard
    [InlineData(1)] // one crash: this Gateway may come back for the graceful shutdown
    [InlineData(ClusterReconciler.HaltAfterLaunchAttempts - 1)]
    public async Task OffKeepsRespawningAGatewayThatMayComeBack(int? attempts)
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.Off, managed: true);
        var host = new ContractHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.DoesNotContain("recovery-readiness", request.RequestUri!.AbsolutePath);
            return HostResponse(Host([GatewayStatus(GatewayGoal.On, GatewayObservedState.Failed) with { LaunchAttempts = attempts }]));
        });
        var reconciler = CreateReconciler(catalog, new ContractHandler((_, _) => throw new InvalidOperationException("must not contact Gateway")), host);
        await reconciler.ReconcileAllAsync(default);
        Assert.Equal("gateway_recovery_required", reconciler.GetStatus("demo").ErrorCode);
    }

    [Fact]
    public async Task OffHaltsTheRespawnOfAGatewayThatKeepsFailingWhenNoNodeRuns()
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.Off, managed: true);
        var writes = new List<GatewaySpec>();
        int readinessChecks = 0;
        var host = new ContractHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("recovery-readiness"))
            {
                readinessChecks++;
                return HostResponse(new HostRecoveryReadiness("host", new string('a', 64)));
            }
            if (request.Method == HttpMethod.Put)
            {
                writes.Add(JsonSerializer.Deserialize<GatewaySpec>(request.Content!.ReadAsStringAsync().Result, JsonOptions)!);
                return HostResponse(GatewayStatus(GatewayGoal.Off, GatewayObservedState.Missing) with { CompletedStopFence = null });
            }
            return HostResponse(Host([writes.Count == 0
                ? GatewayStatus(GatewayGoal.On, GatewayObservedState.Failed) with
                {
                    LaunchAttempts = ClusterReconciler.HaltAfterLaunchAttempts,
                    Failure = "process_exited:exit_code=3;respawn_in_seconds=9",
                }
                : GatewayStatus(GatewayGoal.Off, GatewayObservedState.Missing) with { CompletedStopFence = null }]));
        });
        var reconciler = CreateReconciler(catalog, new ContractHandler((_, _) => throw new InvalidOperationException("must not contact Gateway")), host);

        await reconciler.ReconcileAllAsync(default);
        ClusterReconcileStatus halted = reconciler.GetStatus("demo");
        Assert.Equal("shutdown_unverified", halted.ErrorCode);
        Assert.Equal(ClusterReconcileState.ConfigurationRequired, halted.State);
        Assert.Contains("process_exited:exit_code=3)", halted.Message);
        GatewaySpec off = Assert.Single(writes);
        Assert.Equal(GatewayGoal.Off, off.Goal);
        Assert.Null(off.StopFence);
        Assert.Equal(1, readinessChecks);

        await reconciler.ReconcileAllAsync(default);
        Assert.Equal("shutdown_unverified", reconciler.GetStatus("demo").ErrorCode);
        Assert.Single(writes); // No clean stop is claimed and nothing more is written.
        Assert.Null(catalog.GetCluster("demo")!.ShutdownProof);
    }

    [Fact]
    public async Task OffKeepsRespawningAFailedGatewayWhileANodeRuns()
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.Off, managed: true);
        var host = new ContractHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return request.RequestUri!.AbsolutePath.Contains("recovery-readiness")
                ? HostError("All node processes must be verifiably stopped before activation.")
                : HostResponse(Host([GatewayStatus(GatewayGoal.On, GatewayObservedState.Failed) with { LaunchAttempts = 5 }]));
        });
        var reconciler = CreateReconciler(catalog, new ContractHandler((_, _) => throw new InvalidOperationException("must not contact Gateway")), host);
        await reconciler.ReconcileAllAsync(default);
        Assert.Equal("gateway_recovery_required", reconciler.GetStatus("demo").ErrorCode);
    }

    [Fact]
    public async Task OffHaltLosingARaceToARespawnFallsBackToGracefulShutdown()
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.Off, managed: true);
        int writes = 0;
        var host = new ContractHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("recovery-readiness"))
                return HostResponse(new HostRecoveryReadiness("host", new string('a', 64)));
            if (request.Method == HttpMethod.Put)
            {
                writes++;
                return HostError("The Gateway process is alive and this Off goal does not name it.");
            }
            return HostResponse(Host([writes == 0
                ? GatewayStatus(GatewayGoal.On, GatewayObservedState.Failed) with { LaunchAttempts = 3 }
                : GatewayStatus(GatewayGoal.On, GatewayObservedState.Running)]));
        });
        int shutdowns = 0;
        var gateway = new ContractHandler((request, _) =>
        {
            if (request.Method != HttpMethod.Post) return GatewayResponse(Status(Admin.ClusterPhase.Serving));
            shutdowns++;
            return GatewayResponse(new Admin.AdminOperation("shutdown-1", "shutdown", Admin.AdminOperationState.Running, "test",
                request.Headers.GetValues("Idempotency-Key").Single(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null, null));
        });
        var reconciler = CreateReconciler(catalog, gateway, host);

        await reconciler.ReconcileAllAsync(default);
        Assert.Equal("gateway_recovery_required", reconciler.GetStatus("demo").ErrorCode);
        Assert.Equal(1, writes);
        Assert.Equal(0, shutdowns);

        await reconciler.ReconcileAllAsync(default);
        Assert.Equal(1, writes);
        Assert.Equal(1, shutdowns);
        Assert.Equal(ClusterReconcileState.Converging, reconciler.GetStatus("demo").State);
    }

    [Fact]
    public async Task OffLeavesARunningGatewayUpAfterADirtyShutdown()
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.Off, managed: true);
        var host = new ContractHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method); // An update despite the dirty shutdown reads its list from this Gateway.
            return HostResponse(Host([GatewayStatus(GatewayGoal.On, GatewayObservedState.Running)]));
        });
        var gateway = new ContractHandler((_, _) => GatewayResponse(Status(Admin.ClusterPhase.Down))) { Snapshots = [Snapshot("global")] };
        var reconciler = CreateReconciler(catalog, gateway, host);
        await reconciler.ReconcileAllAsync(default);
        Assert.Equal("shutdown_recovery_required", reconciler.GetStatus("demo").ErrorCode);
    }

    [Fact]
    public async Task OnWaitsForPendingShutdownRecoveredFromJournal()
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.Off);
        var store = new ClusterOperationStore(Path.Combine(_directory, "operations"));
        var gateway = new ContractHandler((request, _) => GatewayResponse(new Admin.AdminOperation(
            "shutdown-1", "shutdown", Admin.AdminOperationState.Running, "test",
            request.Headers.GetValues("Idempotency-Key").Single(), DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow, null, null, null)));
        await store.ExecuteGatewayAsync(catalog.GetCluster("demo")!, "cluster.lifecycle.shutdown", "POST",
            "shutdown", new Admin.ShutdownRequest(), "stop", "test", new(new HttpClient(gateway)), default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);

        var forbidden = new ContractHandler((_, _) => throw new InvalidOperationException("must wait for shutdown"));
        var reconciler = CreateReconciler(catalog, forbidden, forbidden);
        await reconciler.ReconcileAllAsync(default);
        Assert.Equal("shutdown_pending", reconciler.GetStatus("demo").ErrorCode);
    }

    [Fact]
    public async Task ShutdownRefusesWrongClusterBeforeMutation()
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.Off);
        var host = new ContractHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return HostResponse(Host(
                [GatewayStatus(GatewayGoal.On, GatewayObservedState.Running)]));
        });
        var gateway = new ContractHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return GatewayResponse(Status(Admin.ClusterPhase.Serving) with { ClusterId = "different" });
        });
        var reconciler = CreateReconciler(catalog, gateway, host);
        await reconciler.ReconcileAllAsync(default);
        Assert.Equal("cluster_identity_mismatch", reconciler.GetStatus("demo").ErrorCode);
        Assert.Null(catalog.GetCluster("demo")!.ShutdownProof);
    }

    [Fact]
    public async Task ShutdownRefusesHostWithoutStopFencing()
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.Off);
        var host = new ContractHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return HostResponse(new HostStatus("old-executor", "host", [],
                [GatewayStatus(GatewayGoal.On, GatewayObservedState.Running)]));
        });
        var gateway = new ContractHandler((_, _) => throw new InvalidOperationException("must not begin shutdown"));
        var reconciler = CreateReconciler(catalog, gateway, host);
        await reconciler.ReconcileAllAsync(default);
        Assert.Equal("gateway_stop_fencing_unavailable", reconciler.GetStatus("demo").ErrorCode);
    }

    [Fact]
    public async Task GoalChangeWaitsForInFlightShutdownAndClearsItsProof()
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.Off);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new AsyncHandler(async (request, token) =>
        {
            if (request.Method == HttpMethod.Put)
            {
                entered.SetResult();
                await release.Task.WaitAsync(token);
                return HostResponse(GatewayStatus(GatewayGoal.Off, GatewayObservedState.Missing));
            }
            return HostResponse(Host(
                [GatewayStatus(GatewayGoal.On, GatewayObservedState.Running)]));
        });
        var gateway = new ContractHandler((_, _) => GatewayResponse(Status(Admin.ClusterPhase.Down)));
        var reconciler = CreateReconciler(catalog, gateway, host);
        Task reconcile = reconciler.ReconcileAllAsync(default);
        await Task.WhenAny(entered.Task, reconcile);
        Assert.True(entered.Task.IsCompleted, $"The pass ended before the Host stop: {reconciler.GetStatus("demo").Message}");
        Task goal = catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        try { Assert.False(goal.IsCompleted); }
        finally { release.SetResult(); }
        await Task.WhenAll(reconcile, goal);
        Assert.Equal(DedicatedServerGoalState.On, catalog.GetCluster("demo")!.GoalState);
        Assert.Null(catalog.GetCluster("demo")!.ShutdownProof);
    }

    [Fact]
    public async Task ObservationNeedsNoHostAndDoesNotApplyDefaultOffGoal()
    {
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.Off, observeOnly: true);
        var host = new ContractHandler((_, _) => throw new InvalidOperationException("must not contact host"));
        var gateway = new ContractHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return GatewayResponse(Status(Admin.ClusterPhase.Serving));
        });
        var reconciler = CreateReconciler(catalog, gateway, host);
        await reconciler.ReconcileAllAsync(CancellationToken.None);
        Assert.Equal(ClusterReconcileState.Observing, reconciler.GetStatus("demo").State);
        Assert.Equal(Admin.ClusterPhase.Serving, reconciler.GetStatus("demo").ClusterPhase);
    }

    [Theory]
    [InlineData(Admin.ClusterPhase.Serving, 0)]
    [InlineData(Admin.ClusterPhase.Draining, 0)]
    [InlineData(Admin.ClusterPhase.Down, 1)]
    public async Task NewGenerationPreservesLiveOrDrainingGatewayAndFencesCleanDown(Admin.ClusterPhase phase, int expectedStops)
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using var catalog = CreateCatalog(DedicatedServerGoalState.On);
        Guid oldGeneration = Guid.NewGuid(), desired = Guid.NewGuid();
        await catalog.SetGatewayAsync("demo", Spec() with { StartGeneration = desired });
        var current = GatewayStatus(GatewayGoal.On, GatewayObservedState.Running) with { StartGeneration = oldGeneration };
        int stops = 0;
        var host = new ContractHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Put)
            {
                var spec = JsonSerializer.Deserialize<GatewaySpec>(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult(), JsonOptions)!;
                if (spec.Goal == GatewayGoal.On)
                {
                    Assert.Equal(1, stops);
                    Assert.Equal(desired, spec.StartGeneration);
                    return HostResponse(current with { StartGeneration = desired });
                }
                Assert.Equal(GatewayGoal.Off, spec.Goal);
                Assert.Equal(oldGeneration, spec.StartGeneration);
                Assert.Equal(new GatewayStopFence(42, DateTimeOffset.UnixEpoch), spec.StopFence);
                stops++;
                return HostResponse(current with { Goal = GatewayGoal.Off, Observed = GatewayObservedState.Missing,
                    ProcessId = null, LaunchedAt = null, CompletedStopFence = spec.StopFence });
            }
            return HostResponse(Host([current]));
        });
        var gateway = new ContractHandler((_, _) => GatewayResponse(Status(phase)));
        var reconciler = CreateReconciler(catalog, gateway, host);
        await reconciler.ReconcileAllAsync(default);
        Assert.Equal(expectedStops, stops);
        Assert.Equal(phase == Admin.ClusterPhase.Serving ? oldGeneration : desired, catalog.GetCluster("demo")!.Gateway!.StartGeneration);
        Assert.Equal(ClusterReconcileState.Converging, reconciler.GetStatus("demo").State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnRestartsCleanDownOnlyAfterTheHostRestarted(bool hostRestarted)
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using var catalog = CreateCatalog(DedicatedServerGoalState.On);
        Guid generation = Guid.NewGuid();
        await catalog.SetGatewayAsync("demo", Spec() with { StartGeneration = generation });
        var current = GatewayStatus(GatewayGoal.On, GatewayObservedState.Running) with { StartGeneration = generation };
        // The Gateway's clean-shutdown marker is UnixEpoch.
        DateTimeOffset hostStarted = DateTimeOffset.UnixEpoch.AddSeconds(hostRestarted ? 60 : -60);
        int applies = 0;
        var host = new ContractHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Put) applies++;
            return HostResponse(Host([current]) with { StartedAt = hostStarted });
        });
        var gateway = new ContractHandler((_, _) => GatewayResponse(Status(Admin.ClusterPhase.Down)));
        var reconciler = CreateReconciler(catalog, gateway, host);

        await reconciler.ReconcileAllAsync(default);

        Assert.Equal(0, applies);
        Assert.Equal(hostRestarted, catalog.GetCluster("demo")!.Gateway!.StartGeneration != generation);
        Assert.Equal(hostRestarted ? ClusterReconcileState.Converging : ClusterReconcileState.ConfigurationRequired,
            reconciler.GetStatus("demo").State);
    }

    /// <summary>SE-2420: a Host whose Gateway runs on <paramref name="running"/> (a spec or revision r2 on bundle
    /// b). A PUT of the spec the process was launched with answers Running; any other answers running_spec_mismatch and
    /// is remembered as the Host's desired spec, the way GatewayActualizer does.</summary>
    private ContractHandler SwappedHost(GatewaySpec running, GatewaySpec desired, List<GatewaySpec> puts) =>
        new((request, _) =>
        {
            if (request.Method == HttpMethod.Put)
            {
                desired = JsonSerializer.Deserialize<GatewaySpec>(
                    request.Content!.ReadAsStringAsync().GetAwaiter().GetResult(), JsonOptions)!;
                puts.Add(desired);
            }
            bool same = desired.ConfigRevision == running.ConfigRevision
                && desired.BundleManifestSha256 == running.BundleManifestSha256;
            var status = new GatewayStatus("demo", GatewayGoal.On,
                same ? GatewayObservedState.Running : GatewayObservedState.Failed, desired.BundleManifestSha256,
                desired.ConfigRevision, [.. desired.Ports], desired.RunRoot, 42, DateTimeOffset.UnixEpoch,
                same ? null : "running_spec_mismatch");
            return request.Method == HttpMethod.Put ? HostResponse(status) : HostResponse(Host([status]));
        });

    private static GatewaySpec Candidate() => Spec() with
    {
        BundleManifestPath = "/bundle2/manifest.json", BundleManifestSha256 = new string('b', 64), ConfigRevision = "r2",
    };

    private async Task RecordCandidateRollAsync(ClusterCatalog catalog, string component = "cluster") =>
        await catalog.RecordRollAsync("demo", new ClusterRoll(Guid.NewGuid(), "r2", new("r1", "r2",
            [new("host", "http://host.test", _tokenVariable, new HostDeploymentActivation("demo", new string('a', 64),
                "/bundle2/manifest.json", new string('b', 64), "http://gateway.test", "token"))]),
            [component], DateTimeOffset.UnixEpoch, "test"), default);

    private static ContractHandler SwapGateway(string? gatewayRevision, Admin.ClusterPhase phase) =>
        new((request, _) => request.RequestUri!.AbsolutePath.EndsWith("/gateway/swap")
            ? GatewayResponse(new Admin.GatewaySwapStatus("instance-2", false, false, "r1", gatewayRevision, null))
            : GatewayResponse(Status(phase)));

    [Fact]
    public async Task AGatewaySwapQuasarDidNotSeeEndIsRecordedInsteadOfAppliedOver()
    {
        // The model trace MainSwapLost: Quasar stopped during the swap, the Gateway swapped onto the candidate on its
        // own, and the reconciler applied the old spec, which the Host refuses over the live process forever.
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.On, managed: true);
        await RecordCandidateRollAsync(catalog);
        var puts = new List<GatewaySpec>();
        var reconciler = CreateReconciler(catalog, SwapGateway("r2", Admin.ClusterPhase.Serving),
            SwappedHost(Candidate(), Spec(), puts));

        await reconciler.ReconcileAllAsync(default);
        await reconciler.ReconcileAllAsync(default);

        var cluster = catalog.GetCluster("demo")!;
        Assert.Equal("r2", cluster.Gateway!.ConfigRevision);
        Assert.Equal(new string('b', 64), cluster.Gateway.BundleManifestSha256);
        Assert.Equal("r2", cluster.Roll?.Revision);
        Assert.Equal(ClusterReconcileState.Converged, reconciler.GetStatus("demo").State);
        Assert.Equal(["r2"], puts.Select(spec => spec.ConfigRevision).Distinct());
    }

    [Fact]
    public async Task OffPutsTheCatalogsSpecBackWhenTheSwapEndedBeforeTheGatewayTookItUp()
    {
        // The swap put the candidate spec on the Host and ended before the old Gateway exited: it still runs the
        // catalog's bundle. Off must stop it gracefully rather than ask for recovery.
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.Off, managed: true);
        var puts = new List<GatewaySpec>();
        var reconciler = CreateReconciler(catalog, SwapGateway(null, Admin.ClusterPhase.Serving),
            SwappedHost(Spec(), Candidate(), puts));

        await reconciler.ReconcileAllAsync(default);

        Assert.Equal("r1", catalog.GetCluster("demo")!.Gateway!.ConfigRevision);
        Assert.Equal("r1", Assert.Single(puts).ConfigRevision);
        Assert.Equal("gateway_swap_adopted", reconciler.GetStatus("demo").ErrorCode);
    }

    [Fact]
    public async Task AGatewayOnABundleNeitherDeploymentNamesIsNotAdopted()
    {
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.On, managed: true);
        var puts = new List<GatewaySpec>();
        var reconciler = CreateReconciler(catalog, SwapGateway("r3", Admin.ClusterPhase.Serving),
            SwappedHost(Candidate() with { ConfigRevision = "r3" }, Spec(), puts));

        await reconciler.ReconcileAllAsync(default);

        Assert.Equal("r1", catalog.GetCluster("demo")!.Gateway!.ConfigRevision);
        Assert.Equal("gateway_start_failed", reconciler.GetStatus("demo").ErrorCode);
    }

    [Theory]
    [InlineData("r2")]
    [InlineData("r1")] // the active revision on the other bundle, as Quasar recorded it before SE-3482
    public async Task ACandidateGatewayTheRegistryNoLongerAdmitsFallsBackOntoTheActiveBundle(string recorded)
    {
        // A Gateway restart on the active bundle cleared the swap's authorization, then the catalog took the candidate
        // spec again: every launch of this generation exits 3 and nothing would move the catalog back.
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.On, managed: true);
        await RecordCandidateRollAsync(catalog);
        await catalog.RecordGatewaySwapAsync("demo", Candidate() with { ConfigRevision = recorded },
            catalog.GetCluster("demo")!.Roll, default);
        var puts = new List<GatewaySpec>();
        var host = new ContractHandler((request, _) =>
        {
            if (request.Method != HttpMethod.Put)
                return HostResponse(Host([new GatewayStatus("demo", GatewayGoal.On, GatewayObservedState.Failed,
                    new string('b', 64), recorded, [28000, 28016], "/runs/demo", 42, DateTimeOffset.UnixEpoch,
                    "process_exited:exit_code=3", Output: [ClusterReconciler.StartGenerationRefusal])]));
            var spec = JsonSerializer.Deserialize<GatewaySpec>(
                request.Content!.ReadAsStringAsync().GetAwaiter().GetResult(), JsonOptions)!;
            puts.Add(spec);
            return HostResponse(new GatewayStatus("demo", GatewayGoal.On, GatewayObservedState.Missing,
                spec.BundleManifestSha256, spec.ConfigRevision, [.. spec.Ports], spec.RunRoot, null, null, null));
        });
        var reconciler = CreateReconciler(catalog, SwapGateway(null, Admin.ClusterPhase.Serving), host);

        await reconciler.ReconcileAllAsync(default);

        var cluster = catalog.GetCluster("demo")!;
        Assert.Equal("r1", cluster.Gateway!.ConfigRevision);
        Assert.Equal(new string('a', 64), cluster.Gateway.BundleManifestSha256);
        Assert.Equal("r2", cluster.Roll?.Revision);
        Assert.Equal("r1", Assert.Single(puts).ConfigRevision);
        Assert.Equal("gateway_swap_fallback", reconciler.GetStatus("demo").ErrorCode);
    }

    [Theory]
    [InlineData("r2")]
    [InlineData("r1")] // the active revision on the other bundle, as Quasar recorded it before SE-3482
    public async Task AStopBetweenTheCrashAndTheFallbackStillGetsTheActiveBundle(string recorded)
    {
        // The stop came in while the Host still launched the refused bundle: without the fallback the stop never finds
        // its Gateway, and gateway-recover starts the same bundle again.
        Environment.SetEnvironmentVariable(_tokenVariable, "test-token");
        using ClusterCatalog catalog = CreateCatalog(DedicatedServerGoalState.Off, managed: true);
        await RecordCandidateRollAsync(catalog);
        await catalog.RecordGatewaySwapAsync("demo", Candidate() with { ConfigRevision = recorded },
            catalog.GetCluster("demo")!.Roll, default);
        var puts = new List<GatewaySpec>();
        var host = new ContractHandler((request, _) =>
        {
            if (request.Method != HttpMethod.Put)
                return HostResponse(Host([new GatewayStatus("demo", GatewayGoal.On, GatewayObservedState.Failed,
                    new string('b', 64), recorded, [28000, 28016], "/runs/demo", 42, DateTimeOffset.UnixEpoch,
                    "process_exited:exit_code=3", Output: [ClusterReconciler.StartGenerationRefusal])]));
            var spec = JsonSerializer.Deserialize<GatewaySpec>(
                request.Content!.ReadAsStringAsync().GetAwaiter().GetResult(), JsonOptions)!;
            puts.Add(spec);
            return HostResponse(new GatewayStatus("demo", GatewayGoal.On, GatewayObservedState.Missing,
                spec.BundleManifestSha256, spec.ConfigRevision, [.. spec.Ports], spec.RunRoot, null, null, null));
        });
        var reconciler = CreateReconciler(catalog, SwapGateway(null, Admin.ClusterPhase.Serving), host);

        await reconciler.ReconcileAllAsync(default);

        var cluster = catalog.GetCluster("demo")!;
        Assert.Equal("r1", cluster.Gateway!.ConfigRevision);
        Assert.Equal(new string('a', 64), cluster.Gateway.BundleManifestSha256);
        Assert.Equal("r2", cluster.Roll?.Revision);
        Assert.Equal("r1", Assert.Single(puts).ConfigRevision);
        Assert.Equal("gateway_swap_fallback", reconciler.GetStatus("demo").ErrorCode);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(_tokenVariable, null);
        TestDirectory.Delete(_directory);
    }

    private ClusterCatalog CreateCatalog(DedicatedServerGoalState goal, bool observeOnly = false,
        Func<ClusterDefinition, ClusterActivationProof>? activation = null, bool managed = false,
        Guid? generation = null, Func<ClusterDefinition, ClusterShutdownProof>? shutdown = null)
    {
        string directory = Path.Combine(_directory, "demo");
        Directory.CreateDirectory(directory);
        var cluster = new ClusterDefinition
        {
            UniqueName = "demo",
            DisplayName = "Demo",
            GatewayUrl = "http://gateway.test",
            HostCommandUrl = "http://host.test",
            HostCommandTokenEnvironmentVariable = _tokenVariable,
            GoalState = goal,
            ShutdownGracePeriodSeconds = 0,
            Gateway = observeOnly ? null : Spec() with { StartGeneration = generation },
            UpdatedAtUtc = DateTimeOffset.UnixEpoch,
        };
        cluster.ActivationProof = activation?.Invoke(cluster);
        cluster.ShutdownProof = shutdown?.Invoke(cluster);
        if (managed)
            cluster.ActiveDeployment = new("r1", [new("host", "http://host.test", _tokenVariable, new HostActiveDeployment("demo", "r1",
                new string('a', 64), new("demo", "http://gateway.test", "token", "/bundle/manifest.json", new string('a', 64), "/runs/demo"),
                Spec() with { StartGeneration = generation }, ["host"]))], DateTimeOffset.UnixEpoch);
        File.WriteAllText(Path.Combine(directory, "cluster.json"), JsonSerializer.Serialize(cluster, JsonOptions));
        return OpenCatalog();
    }

    private ClusterCatalog OpenCatalog()
    {
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Quasar:ClusterCatalogPath"] = _directory }).Build();
        return new ClusterCatalog(NullLogger<ClusterCatalog>.Instance, configuration);
    }

    private ClusterReconciler CreateReconciler(
        ClusterCatalog catalog, HttpMessageHandler gateway, HttpMessageHandler host) => new(
            catalog,
            new ClusterGatewayClient(new HttpClient(gateway)),
            new ClusterHostClient(new HttpClient(host)),
            new ClusterOperationStore(Path.Combine(_directory, "operations")),
            NullLogger<ClusterReconciler>.Instance);

    private static HostStatus Host(GatewayStatus[] gateways) => new("executor", "host", [], gateways, GatewayStopFencing: true);

    private static GatewaySpec Spec() => new("demo", GatewayGoal.On, "/bundle/manifest.json",
        new string('a', 64), "r1", [28000, 28016], "/runs/demo");

    private static GatewayStatus GatewayStatus(GatewayGoal goal, GatewayObservedState observed) => new(
        "demo", goal, observed, new string('a', 64), "r1", [28000, 28016], "/runs/demo",
        observed == GatewayObservedState.Running ? 42 : null,
        observed == GatewayObservedState.Running ? DateTimeOffset.UnixEpoch : null, null,
        goal == GatewayGoal.Off && observed == GatewayObservedState.Missing ? new(42, DateTimeOffset.UnixEpoch) : null);

    private static Admin.ClusterStatus Status(Admin.ClusterPhase phase) => new(
        "demo", "world", phase, Admin.StartupKind.Recovery, null,
        phase == Admin.ClusterPhase.Down ? DateTimeOffset.UnixEpoch : null,
        false, false, [], new Admin.ClusterCounts(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
        new Admin.WorldAuthorityStatus(null, 0, 0, DateTimeOffset.UnixEpoch), [], [], false, Admin.AdminHealth.Healthy, [], DateTimeOffset.UtcNow);

    private static HttpResponseMessage HostResponse<T>(T value) => Response(
        new HostEnvelope<T>(HostProtocol.Version, DateTimeOffset.UtcNow, value),
        HostProtocol.HeaderName, HostProtocol.Version);

    private static HttpResponseMessage HostError(string message)
    {
        var response = Response(new HostErrorEnvelope(HostProtocol.Version, DateTimeOffset.UtcNow,
            new global::Quasar.Host.Contract.V1.HostError("host_state_conflict", message)), HostProtocol.HeaderName, HostProtocol.Version);
        response.StatusCode = HttpStatusCode.Conflict;
        return response;
    }

    private static HttpResponseMessage GatewayResponse<T>(T value) => Response(
        new Admin.AdminEnvelope<T>(Admin.AdminProtocol.Version, DateTimeOffset.UtcNow, value),
        "X-Cluster-Gateway-Protocol", Admin.AdminProtocol.Version);

    private static HttpResponseMessage GatewayError(HttpStatusCode status, string code, string message)
    {
        var response = Response(new Admin.AdminErrorEnvelope(Admin.AdminProtocol.Version, DateTimeOffset.UtcNow,
            new Admin.AdminError(code, message)), "X-Cluster-Gateway-Protocol", Admin.AdminProtocol.Version);
        response.StatusCode = status;
        return response;
    }

    private static HttpResponseMessage Response<T>(T value, string header, int version)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value, JsonOptions), Encoding.UTF8, "application/json"),
        };
        response.Headers.Add(header, version.ToString());
        return response;
    }

    private static Admin.SnapshotSummary Snapshot(params string[] dirty) => new(
        "shutdown-0", Admin.AdminSnapshotKind.CleanShutdown, DateTimeOffset.UnixEpoch.UtcTicks, 2, true, 0, dirty);

    // Gateway snapshot reads are answered here so each test's handler only sees the calls it is about.
    // By default the Gateway's last shutdown, at UnixEpoch like Status(Down), left nothing dirty.
    private sealed class ContractHandler(
        Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> response) : HttpMessageHandler
    {
        public Admin.SnapshotSummary[] Snapshots { get; set; } = [Snapshot()];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/snapshots")
                ? GatewayResponse(Snapshots) : response(request, cancellationToken));
    }

    private sealed class AsyncHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            request.RequestUri!.AbsolutePath.EndsWith("/snapshots")
                ? Task.FromResult(GatewayResponse(new[] { Snapshot() })) : response(request, token);
    }
}
