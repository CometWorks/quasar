extern alias Updater;
using System.Net.Http.Json;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Quasar.Services.Discord;
using Quasar.Services.Restart;
using Quasar.Services.Plugins;
using Microsoft.Extensions.Logging.Abstractions;
using CometWorks.ClusterGateway.AdminContract.V1;
using Quasar.Host.Contract.V1;
using Quasar.Models;
using Quasar.Services;
using Xunit;

namespace Quasar.Tests;

public sealed class ClusterDeploymentTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "cluster-activation-" + Guid.NewGuid());
    private readonly string credential = "ACTIVATION_TEST_" + Guid.NewGuid().ToString("N");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    // The default lease lives in MagnetarPaths' Quasar folder, which other test classes point at their own
    // temp roots while they run. Backups of this class keep their lease in this class's root instead.
    private string Lease => Path.Combine(root, "cluster-backup.lock");

    [Fact]
    public async Task QueuedContentPersistsExactVersionsAndBlocksActivationWithoutChangingShutdownProof()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        var deployments = Service(catalog, handler);
        await deployments.ActivateAsync("demo", Request(), "initial", "test", default);
        var cluster = catalog.GetCluster("demo")!;
        var proof = new ClusterShutdownProof(cluster.GetLifecycleId(), DateTimeOffset.UtcNow,
            new GatewayStopFence(123, DateTimeOffset.UtcNow));
        await catalog.RecordShutdownProofAsync(cluster, proof, default);
        var snapshot = new ClusterContentSnapshot("demo", cluster.ActiveDeployment!.Revision, DateTimeOffset.UtcNow, [],
            [new("mod", "123", "Mod", null, "1700000000", "1700000010", DateTimeOffset.UtcNow, null, null),
             new("plugin", "plugin", "Plugin", new string('a', 40), null, new string('b', 40), DateTimeOffset.UtcNow, null, null)], null, null);
        await catalog.QueueContentUpdatesAsync("demo", snapshot);
        using (var reloaded = Catalog())
        {
            var queued = reloaded.GetCluster("demo")!;
            Assert.Equal(new[] { "1700000010", new string('b', 40) }, queued.QueuedContentUpdates!.Items.Select(i => i.TargetVersion));
            Assert.Equal(proof, queued.ShutdownProof);
            Assert.Equal(cluster.GetLifecycleId(), queued.GetLifecycleId());
        }
        var candidate = Request() with { ExpectedRevision = cluster.ActiveDeployment.Revision, Revision = "candidate" };
        var activationError = await Assert.ThrowsAsync<InvalidOperationException>(() => deployments.ActivateAsync("demo", candidate, "blocked", "test", default));
        Assert.Contains("queued mod/plugin", activationError.Message);
        var operations = new ClusterOperationStore(Path.Combine(root, "queue-operations"));
        using var updates = new ClusterUpdateService(catalog, deployments, null!, null!, operations, NullLogger<ClusterUpdateService>.Instance);
        var updateError = await Assert.ThrowsAsync<InvalidOperationException>(() => updates.BeginAsync("demo", new(Guid.NewGuid(), candidate), "blocked", "test", default));
        Assert.Contains("Queued mod/plugin", updateError.Message);
        Assert.Equal(2, handler.Applied.Count); // Initial activation only; queuing never contacts Hosts.
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.QueueContentUpdatesAsync("demo", snapshot with { DeploymentRevision = "stale" }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.QueueContentUpdatesAsync("demo", snapshot with { CheckError = "offline" }));
        await catalog.ClearQueuedContentUpdatesAsync("demo");
        Assert.Null(catalog.GetCluster("demo")!.QueuedContentUpdates);
        Assert.Equal(proof, catalog.GetCluster("demo")!.ShutdownProof);
    }

    [Fact]
    public async Task PreparedContentClearsOnlyTheVerifiedQueueAndUnblocksTheUpdate()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        var deployments = Service(catalog, handler);
        await deployments.ActivateAsync("demo", Request(), "initial", "test", default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        var cluster = catalog.GetCluster("demo")!;
        var snapshot = new ClusterContentSnapshot("demo", cluster.ActiveDeployment!.Revision, DateTimeOffset.UtcNow, [],
            [new("plugin", "plugin", "Plugin", new string('a', 40), null, new string('b', 40), DateTimeOffset.UtcNow, null, null)], null, null);
        cluster = await catalog.QueueContentUpdatesAsync("demo", snapshot);
        var queued = cluster.QueuedContentUpdates!;
        var candidate = Request() with { ExpectedRevision = cluster.ActiveDeployment!.Revision, Revision = "candidate" };
        var preparation = new ClusterPreparationRequest(new string('a', 64), "{}", "http://gateway.test", []);
        await catalog.RecordPreparationAsync(cluster, preparation, candidate, default);
        var changed = queued with { Items = [queued.Items[0] with { TargetVersion = new string('c', 40) }] };
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.RecordSelectedReleasePreparationAsync(
            catalog.GetCluster("demo")!, candidate, default, preparedContentUpdates: changed));
        Assert.NotNull(catalog.GetCluster("demo")!.QueuedContentUpdates);
        Assert.False(catalog.GetCluster("demo")!.PreparedForSelectedRelease);
        // Queue arrays reconstructed by reload must compare by durable content.
        using var reloaded = Catalog();
        await reloaded.RecordSelectedReleasePreparationAsync(reloaded.GetCluster("demo")!, candidate, default,
            preparedContentUpdates: queued);
        cluster = reloaded.GetCluster("demo")!;
        Assert.Null(cluster.QueuedContentUpdates);
        Assert.True(cluster.HasPreparedUpdate);
        Assert.True(cluster.PreparedForSelectedRelease);
        Assert.Equal(DedicatedServerGoalState.On, cluster.GoalState);
        Assert.Equal("revision", cluster.ActiveDeployment!.Revision);
        Assert.Equal(2, handler.Applied.Count);
        using var persisted = Catalog();
        Assert.Null(persisted.GetCluster("demo")!.QueuedContentUpdates);
        handler.Revision = "candidate";
        using var updates = new ClusterUpdateService(persisted, Service(persisted, handler), null!, null!,
            new ClusterOperationStore(Path.Combine(root, "content-update-operations")), NullLogger<ClusterUpdateService>.Instance);
        await updates.BeginAsync("demo", new(Guid.NewGuid(), candidate), "prepared-content", "test", default);
        Assert.Equal(ClusterUpdatePhase.Stopping, persisted.GetCluster("demo")!.Update!.Phase);
    }

    [Theory]
    [InlineData("active", "candidate", true)]
    [InlineData("active", "active", false)]
    [InlineData("stale", "candidate", false)]
    public void PendingConfigurationDoesNotRequireANewerPackage(string expected, string prepared, bool pending)
    {
        var cluster = new ClusterDefinition { ActiveDeployment = new("active", [], DateTimeOffset.UtcNow, "1.1.6"),
            PreparedDeployment = new(expected, prepared, []), PreparedForSelectedRelease = false };
        Assert.Equal(pending, cluster.HasPreparedUpdate);
    }

    [Fact]
    public async Task PreparedCandidateSurvivesCatalogReload()
    {
        using var catalog = Catalog();
        var preparation = new ClusterPreparationRequest(new string('a', 64), "{\"clusterId\":\"demo\"}",
            "http://127.0.0.1:28016", []);
        var candidate = Request();
        await catalog.RecordPreparationAsync(catalog.GetCluster("demo")!, preparation, candidate, default);
        await catalog.RecordSelectedReleasePreparationAsync(catalog.GetCluster("demo")!, candidate, default);
        using var reloaded = Catalog();
        Assert.Equal(candidate.Revision, reloaded.GetCluster("demo")!.PreparedDeployment?.Revision);
        Assert.True(reloaded.GetCluster("demo")!.PreparedForSelectedRelease);
        await reloaded.RecordPreparationAsync(reloaded.GetCluster("demo")!, preparation, candidate, default);
        Assert.False(reloaded.GetCluster("demo")!.PreparedForSelectedRelease);
    }

    [Fact]
    public async Task DeleteObservationArchivesDefinitionAndPreservesData()
    {
        using var catalog = Catalog();
        string data = Path.Combine(root, "clusters", "demo", "world.dat");
        await File.WriteAllTextAsync(data, "world data");
        bool notified = false;
        catalog.Changed += () => notified = true;
        await Service(catalog, new Handler(credential)).DeleteAsync("demo");
        Assert.Null(catalog.GetCluster("demo"));
        Assert.True(notified);
        Assert.Equal("world data", await File.ReadAllTextAsync(data));
        Assert.Single(Directory.GetFiles(Path.Combine(root, "clusters", "demo", "History"), "*-deleted.json"));
        using var reloaded = new ClusterCatalog(NullLogger<ClusterCatalog>.Instance, new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Quasar:ClusterCatalogPath"] = Path.Combine(root, "clusters") }).Build());
        Assert.Null(reloaded.GetCluster("demo"));
    }

    [Fact]
    public async Task ForgetRequiresExactConfirmationAndPreventsIdentityReuse()
    {
        using var catalog = Catalog();
        var service = Service(catalog, new Handler(credential));
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ForgetAsync("demo", "DEMO"));
        var definition = catalog.GetCluster("demo")!;
        await service.ForgetAsync("demo", "demo");
        Assert.Null(catalog.GetCluster("demo"));
        foreach (string id in new[] { "demo", "DEMO" })
            await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.CreateAsync(new(id, definition.DisplayName,
                definition.GatewayUrl, definition.GatewayAdminTokenEnvironmentVariable), default));
    }

    [Theory]
    [InlineData("stopped")]
    [InlineData("gateway-running")]
    [InlineData("gateway-failed")]
    [InlineData("gateway-conflict")]
    [InlineData("gateway-running-node-running")]
    [InlineData("node-running")]
    [InlineData("host-offline")]
    [InlineData("goal-on")]
    [InlineData("deployment-pending")]
    [InlineData("detach-refused")]
    [InlineData("old-host")]
    public async Task DeleteManagedRequiresStoppedFleet(string state)
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        var service = Service(catalog, handler);
        await service.ActivateAsync("demo", Request(), "initial", "test", default);
        handler.Deletion = state;
        if (state == "goal-on") await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        if (state == "deployment-pending") await catalog.RecordPendingDeploymentAsync(catalog.GetCluster("demo")!, "pending", default);
        handler.RefuseRecovery = state == "gateway-running-node-running";
        bool stopsGateway = state is "gateway-running" or "gateway-failed";
        if (state is "stopped" or "detach-refused" or "old-host" || stopsGateway)
        {
            await service.DeleteAsync("demo");
            Assert.Null(catalog.GetCluster("demo"));
            // A Gateway left over from an unclean shutdown is stopped exactly once, with the fence of its process.
            Assert.Equal(stopsGateway ? 1 : 0, handler.GatewayStops);
            Assert.Equal(stopsGateway ? new[] { "one", "two", "one", "two" } : new[] { "one", "two" }, handler.DeletePreviews);
            // Each Host stops supervising the deleted cluster; one that cannot never undoes the deletion.
            Assert.Equal(state == "old-host" ? [] : new[] { "one", "two" }, handler.Detaches);
        }
        else
        {
            var error = await Record.ExceptionAsync(() => service.DeleteAsync("demo"));
            Assert.True(error is InvalidOperationException or ClusterHostException, error?.ToString());
            Assert.NotNull(catalog.GetCluster("demo"));
            Assert.Empty(handler.Detaches);
            Assert.Equal(0, handler.GatewayStops);
        }
        Assert.Equal(2, handler.Applied.Count); // Deletion never activates or erases Host data.
    }

    [Fact]
    public async Task DeleteRefusesPendingOperations()
    {
        using var catalog = Catalog();
        var operations = new ClusterOperationStore(Path.Combine(root, "operations"));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = operations.ExecuteAsync("demo", "test.operation", "pending", "test", new { }, async token =>
        {
            entered.SetResult();
            await finish.Task;
            return new CometWorks.ClusterGateway.AdminContract.V1.AdminEnvelope<bool>(1, DateTimeOffset.UtcNow, true);
        }, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var service = new ClusterDeploymentService(catalog, new ClusterHostClient(new HttpClient(new Handler(credential))), operations);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeleteAsync("demo"));
            Assert.NotNull(catalog.GetCluster("demo"));
        }
        finally { finish.TrySetResult(); await pending; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoveryRequiresStoppedFleetThenCommitsReplayableGeneration(bool nodeAppearedDuringStop)
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        var service = Service(catalog, handler);
        await service.ActivateAsync("demo", Request(), "initial", "test", default);
        var before = catalog.GetCluster("demo")!;
        var generation = Guid.NewGuid();
        handler.Recovery = true;
        handler.RefuseRecovery = !nodeAppearedDuringStop;
        handler.RefusePreview = nodeAppearedDuringStop;
        var failed = await service.RecoverClusterAsync("demo", generation, "recover", "test", default);
        Assert.Equal(ClusterOperationState.Failed, failed.State);
        Assert.Equal(before.Gateway!.StartGeneration, catalog.GetCluster("demo")!.Gateway!.StartGeneration);
        Assert.Equal(nodeAppearedDuringStop ? 1 : 0, handler.GatewayStops);
        handler.RefuseRecovery = handler.RefusePreview = false;
        var done = await service.RecoverClusterAsync("demo", generation, "recover-retry", "test", default);
        Assert.Equal(ClusterOperationState.Succeeded, done.State);
        var recovered = catalog.GetCluster("demo")!;
        Assert.Equal(generation, recovered.Gateway!.StartGeneration);
        Assert.True(recovered.Gateway.Recover);
        Assert.Equal(DedicatedServerGoalState.On, recovered.GoalState);
        Assert.Null(recovered.ShutdownProof);
        Assert.Equal(before.ActiveDeployment, recovered.ActiveDeployment);
        int stops = handler.GatewayStops;
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.Off);
        await service.RecoverClusterAsync("demo", generation, "lost-ack", "test", default);
        Assert.Equal(stops, handler.GatewayStops);
        Assert.Equal(DedicatedServerGoalState.Off, catalog.GetCluster("demo")!.GoalState);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        Assert.False(catalog.GetCluster("demo")!.Gateway!.Recover);
    }

    [Fact]
    public async Task CommittedBackupRetriesHostCleanupButRejectsAnotherLifecycle()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        await Service(catalog, handler).ActivateAsync("demo", Request(), "initial", "test", default);
        var cluster = catalog.GetCluster("demo")!;
        await catalog.RecordShutdownProofAsync(cluster, new(cluster.GetLifecycleId(), DateTimeOffset.UtcNow,
            new GatewayStopFence(123, DateTimeOffset.UtcNow)), default);
        cluster = catalog.GetCluster("demo")!;
        Guid id = Guid.NewGuid();
        string Hash(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        string backupRoot = Path.Combine(root, "backups");
        string directory = Path.Combine(backupRoot, "Clusters", Hash(System.Text.Encoding.UTF8.GetBytes("demo")), id.ToString("N"));
        Directory.CreateDirectory(directory);
        byte[] archive = [1, 2, 3];
        var snapshots = cluster.ActiveDeployment!.Hosts.Select(h => new HostSnapshot("demo", h.HostId, id, "revision",
            h.Deployment.BundleManifestSha256, Hash(archive), archive.Length)).ToArray();
        foreach (var host in snapshots)
            await File.WriteAllBytesAsync(Path.Combine(directory, Hash(System.Text.Encoding.UTF8.GetBytes(host.HostId)) + ".tar"), archive);
        var backup = new ClusterBackup(id, "demo", DateTimeOffset.UtcNow,
            CometWorks.ClusterGateway.AdminContract.V1.ExportConsistency.Quiescent, cluster, snapshots, false);
        await File.WriteAllTextAsync(Path.Combine(directory, "backup.json"), JsonSerializer.Serialize(backup, Json));
        var cleanup = new SnapshotCleanupHandler();
        var service = new ClusterBackupService(catalog, new ClusterHostClient(new HttpClient(cleanup)),
            new ClusterOperationStore(Path.Combine(root, "backup-operations")), null!, new WebServiceOptions { BackupDirectory = backupRoot }, null!, null!) { BackupLeasePath = Lease };
        // One torn manifest must not hide the cluster's other backups from listing, scheduling and retention.
        string torn = Path.Combine(Path.GetDirectoryName(directory)!, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(torn);
        await File.WriteAllBytesAsync(Path.Combine(torn, "backup.json"), []);
        Assert.Equal(id, Assert.Single(service.List("demo")).SnapshotId);
        Assert.Equal(ClusterOperationState.Succeeded, (await service.CaptureAsync("demo", new(id), "retry", "test", default)).State);
        Assert.Equal(2, cleanup.Releases);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.Off);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CaptureAsync("demo",
            new(id, AllowCrashConsistent: true), "different-cut", "test", default));
        Assert.Equal(2, cleanup.Releases);
    }

    [Fact]
    public async Task ScheduledBackupRetriesAFailedCaptureOnlyAfterTheDelay()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential) { FailCaptures = 1 };
        await Service(catalog, handler).ActivateAsync("demo", Request(), "initial", "test", default);
        var cluster = catalog.GetCluster("demo")!;
        await catalog.RecordShutdownProofAsync(cluster, new(cluster.GetLifecycleId(), DateTimeOffset.UtcNow,
            new GatewayStopFence(123, DateTimeOffset.UtcNow)), default);
        var settings = new QuasarBackupSettings { Server = new() { Enabled = true, Frequency = BackupFrequency.Hourly } };
        var operations = new ClusterOperationStore(Path.Combine(root, "scheduled-operations"));
        ClusterBackupService Backups(TimeSpan retryDelay) => new(catalog, new ClusterHostClient(new HttpClient(handler)), operations, null!,
            new WebServiceOptions { BackupDirectory = Path.Combine(root, "scheduled-backups") }, null!, null!) { ScheduledRetryDelay = retryDelay };

        await Backups(TimeSpan.FromHours(1)).CaptureDueAsync(settings, default);
        var failed = Assert.Single(handler.Captures);
        Assert.Empty(Backups(TimeSpan.FromHours(1)).List("demo"));
        // Within the delay the failed attempt stands: no second capture.
        await Backups(TimeSpan.FromHours(1)).CaptureDueAsync(settings, default);
        Assert.Single(handler.Captures);
        // After it, a new attempt captures the same cut under a new operation key.
        var backups = Backups(TimeSpan.Zero);
        await backups.CaptureDueAsync(settings, default);
        var backup = Assert.Single(backups.List("demo"));
        Assert.Equal(failed.Request.SnapshotId, backup.SnapshotId);
        Assert.True(backup.Automatic);
        Assert.False(backup.Online);
        Assert.Equal(CometWorks.ClusterGateway.AdminContract.V1.ExportConsistency.Quiescent, backup.Consistency);
        Assert.All(handler.Captures, c => Assert.False(c.Request.Online));
        // Done for this interval: the next pass captures nothing.
        int captures = handler.Captures.Count;
        await backups.CaptureDueAsync(settings, default);
        Assert.Equal(captures, handler.Captures.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedRestartBackupGetsAnOnlineCatchUpOnlyWhenOptedIn(bool onlineWithRestartBackups)
    {
        using var catalog = Catalog();
        var handler = new Handler(credential) { FailCaptures = 1 };
        await Service(catalog, handler)
            .ActivateAsync("demo", Request(), "initial", "test", default);
        var cluster = catalog.GetCluster("demo")!;
        await catalog.RecordShutdownProofAsync(
            cluster,
            new(
                cluster.GetLifecycleId(),
                DateTimeOffset.UtcNow,
                new GatewayStopFence(123, DateTimeOffset.UtcNow)
            ),
            default
        );
        var store = new RestartScheduleStore(Path.Combine(root, "schedule.json"));
        store.Update(
            RestartTargetKind.Cluster,
            "demo",
            entry =>
            {
                entry.Schedule.Enabled = true;
                entry.Schedule.BackupBeforeStart = true;
            }
        );
        var operations = new ClusterOperationStore(Path.Combine(root, "operations"));
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IHostApplicationLifetime, StopLifetime>()
            .AddSingleton<ClusterMaintenanceJobs>()
            .AddSingleton(operations);
        var client = new ClusterHostClient(new HttpClient(handler));
        var gateway = new ClusterGatewayClient(new HttpClient(new OnlineGatewayHandler(handler)));
        await using var reloaded = services.BuildServiceProvider();
        using var schedule = new ScheduledRestartService(
            store,
            reloaded,
            NullLogger<ScheduledRestartService>.Instance
        );
        var backups = new ClusterBackupService(
            catalog,
            client,
            operations,
            null!,
            new WebServiceOptions { BackupDirectory = Path.Combine(root, "backups") },
            null!,
            gateway,
            restarts: schedule
        ) { BackupLeasePath = Lease };
        await using var provider = services.AddSingleton(backups).BuildServiceProvider();
        var target = new RestartTargets(provider).Resolve("demo");
        var id = Guid.NewGuid();
        target.BeginBackup(id, 7, TimeSpan.FromMinutes(60));
        await RunningServer.WaitUntilAsync(() => target.BackupStatus(id) is not null);
        Assert.False(target.BackupStatus(id));
        Assert.False(new RestartTargets(reloaded).Resolve("demo").BackupStatus(id));
        Assert.Single(handler.Captures);

        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        var rules = new QuasarBackupSettings
        {
            Server = new() { Enabled = true },
            OnlineClusterBackupsWithRestartBackups = onlineWithRestartBackups,
        };
        await backups.CaptureDueAsync(rules, default);
        // SE-2870: opted in, the running cluster gets the rule's online backup beside its restart backups.
        if (onlineWithRestartBackups)
        {
            Assert.True(Assert.Single(backups.List("demo")).Online);
            return;
        }
        Assert.Empty(backups.List("demo"));
        Assert.Single(handler.Captures);
        store.Update(
            RestartTargetKind.Cluster,
            "demo",
            entry => entry.Schedule.BackupBeforeStart = false
        );
        await backups.CaptureDueAsync(rules, default);
        Assert.True(Assert.Single(backups.List("demo")).Online);
    }

    [Fact]
    public async Task AStalledRestartBackupFailsAtItsTimeout()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        await Service(catalog, handler)
            .ActivateAsync("demo", Request(), "initial", "test", default);
        var cluster = catalog.GetCluster("demo")!;
        await catalog.RecordShutdownProofAsync(
            cluster,
            new(
                cluster.GetLifecycleId(),
                DateTimeOffset.UtcNow,
                new GatewayStopFence(123, DateTimeOffset.UtcNow)
            ),
            default
        );
        handler.StallCaptures = true;
        var operations = new ClusterOperationStore(Path.Combine(root, "operations"));
        var backups = new ClusterBackupService(
            catalog,
            new ClusterHostClient(new HttpClient(handler)),
            operations,
            null!,
            new WebServiceOptions { BackupDirectory = Path.Combine(root, "backups") },
            null!,
            new ClusterGatewayClient(new HttpClient(new OnlineGatewayHandler(handler)))
        ) { BackupLeasePath = Lease };
        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IHostApplicationLifetime, StopLifetime>()
            .AddSingleton<ClusterMaintenanceJobs>()
            .AddSingleton(operations)
            .AddSingleton(backups)
            .BuildServiceProvider();
        var target = new RestartTargets(provider).Resolve("demo");
        var id = Guid.NewGuid();
        target.BeginBackup(id, 7, TimeSpan.FromMilliseconds(500));
        await RunningServer.WaitUntilAsync(() => target.BackupStatus(id) is not null);
        Assert.False(target.BackupStatus(id));
        Assert.Contains("did not finish", provider.GetRequiredService<ClusterMaintenanceJobs>().Get("demo")!.Message);
        Assert.NotEmpty(handler.Captures);
        Assert.Null(target.Busy);
        Assert.Empty(backups.List("demo"));
    }

    [Fact]
    public async Task ScheduledBackupCopiesARunningClusterOnlineAfterTheRegistryCopy()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        await Service(catalog, handler).ActivateAsync("demo", Request(), "initial", "test", default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        var gatewayHandler = new OnlineGatewayHandler(handler);
        var backups = new ClusterBackupService(catalog, new ClusterHostClient(new HttpClient(handler)),
            new ClusterOperationStore(Path.Combine(root, "online-operations")), null!,
            new WebServiceOptions { BackupDirectory = Path.Combine(root, "online-backups") }, null!,
            new ClusterGatewayClient(new HttpClient(gatewayHandler))) { BackupLeasePath = Lease };
        var settings = new QuasarBackupSettings { Server = new() { Enabled = true }, OnlineClusterMiBPerSecond = 8 };

        await backups.CaptureDueAsync(settings, default);

        var backup = Assert.Single(backups.List("demo"));
        Assert.True(backup.Online);
        Assert.True(backup.Automatic);
        Assert.Equal(CometWorks.ClusterGateway.AdminContract.V1.ExportConsistency.CrashConsistent, backup.Consistency);
        // save-all pins the saves, the registry copy comes next, the Hosts copy after it, then the copy is released
        // as a stored backup: SE-1351, that release runs the nodes' bot ship cleanup.
        Assert.Equal(["POST /admin/v1/save-all", "POST /admin/v1/registry-backups", "GET /admin/v1/artifacts/registry-r1",
            "host one", "host two", "DELETE /admin/v1/artifacts/registry-r1?backup=stored"],
            gatewayHandler.Calls.Where(c => !c.StartsWith("GET /admin/v1/capabilities") && !c.StartsWith("GET /admin/v1/status")));
        Assert.Equal(["one", "two"], handler.Captures.Select(c => c.Host));
        Assert.All(handler.Captures, c => Assert.True(c.Request.Online && c.Request.BytesPerSecond == 8L * 1024 * 1024));
        Assert.Equal(("registry-r1", OnlineGatewayHandler.RegistrySha256),
            (handler.Captures[0].Request.RegistryArtifactId, handler.Captures[0].Request.RegistrySha256));
        Assert.Null(handler.Captures[1].Request.RegistryArtifactId);
        Assert.NotEqual(catalog.GetCluster("demo")!.GetLifecycleId(), handler.Captures[0].Request.CaptureFence);
    }

    // SE-2157: a deploy turned the hourly backups on and Quasar copied the running cluster at once, for 25 minutes on
    // a live-sized world, minutes after the update's own backup. A restore after a failed deploy was refused meanwhile.
    [Fact]
    public async Task ScheduledBackupCountsTheUpdatesBackupAsTheLastOne()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        await Service(catalog, handler).ActivateAsync("demo", Request(), "initial", "test", default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        var gatewayHandler = new OnlineGatewayHandler(handler);
        string backupRoot = Path.Combine(root, "after-update-backups");
        var backups = new ClusterBackupService(catalog, new ClusterHostClient(new HttpClient(handler)),
            new ClusterOperationStore(Path.Combine(root, "after-update-operations")), null!,
            new WebServiceOptions { BackupDirectory = backupRoot }, null!,
            new ClusterGatewayClient(new HttpClient(gatewayHandler))) { BackupLeasePath = Lease };
        var settings = new QuasarBackupSettings { Server = new() { Enabled = true, Frequency = BackupFrequency.Hourly }, OnlineClusterMiBPerSecond = 8 };
        string manifest = Path.Combine(ClusterBackupService.Root(backupRoot, "demo"), Guid.NewGuid().ToString("N"), "backup.json");
        void UpdateBackup(DateTimeOffset at)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(manifest)!);
            File.WriteAllText(manifest, JsonSerializer.Serialize(new ClusterBackup(Guid.Parse(Path.GetFileName(Path.GetDirectoryName(manifest))!),
                "demo", at, CometWorks.ClusterGateway.AdminContract.V1.ExportConsistency.Quiescent, catalog.GetCluster("demo")!, [], false,
                Purpose: "update"), Json));
        }

        // The update's backup is 20 minutes old: the first scheduled one waits for the rest of the hour.
        UpdateBackup(DateTimeOffset.UtcNow.AddMinutes(-20));
        await backups.CaptureDueAsync(settings, default);
        Assert.Empty(handler.Captures);
        Assert.Empty(gatewayHandler.Calls.Where(c => c.StartsWith("POST")));

        // An hour after it, the schedule copies the running cluster as before.
        UpdateBackup(DateTimeOffset.UtcNow.AddMinutes(-61));
        await backups.CaptureDueAsync(settings, default);
        Assert.Single(backups.List("demo"), b => b.Automatic && b.Online);
    }

    // SE-1351: a planned Quasar restart stopped the service during an online capture. The Host request broke
    // (host_timeout), and the release in the finally block moved the Gateway's backup time: the bot ship cleanup
    // removed ships against a backup that was never stored.
    [Fact]
    public async Task PlannedRestartDuringOnlineCaptureReleasesTheHoldWithoutBackupTimeAndRetriesAfterRestart()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        await Service(catalog, handler).ActivateAsync("demo", Request(), "initial", "test", default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        var gatewayHandler = new OnlineGatewayHandler(handler);
        var settings = new QuasarBackupSettings { Server = new() { Enabled = true }, OnlineClusterMiBPerSecond = 8 };
        string lease = Path.Combine(root, "restart-lease", "cluster-backup.lock");
        ClusterBackupService Quasar(StopLifetime lifetime) => new(catalog, new ClusterHostClient(new HttpClient(handler)),
            new ClusterOperationStore(Path.Combine(root, "restart-operations")), null!,
            new WebServiceOptions { BackupDirectory = Path.Combine(root, "restart-backups") }, null!,
            new ClusterGatewayClient(new HttpClient(gatewayHandler)), lifetime: lifetime) { BackupLeasePath = lease };

        // The service stops while the Gateway Host copies; its tunnel drops the request.
        var stopping = new StopLifetime();
        var observed = handler.CaptureObserved!;
        handler.CaptureObserved = host => { observed(host); stopping.StopApplication(); throw new TaskCanceledException("tunnel closed"); };
        var before = Quasar(stopping);
        await before.CaptureDueAsync(settings, default);

        Assert.Empty(before.List("demo"));
        var interrupted = Assert.Single(new ClusterOperationStore(Path.Combine(root, "restart-operations")).GetRecent(["demo"], 10));
        Assert.Equal((ClusterOperationState.Failed, "operation_cancelled"), (interrupted.State, interrupted.Error!.Code));
        // The registry copy's hold is still released, but not as a stored backup.
        Assert.Equal("DELETE /admin/v1/artifacts/registry-r1", gatewayHandler.Calls.Last());

        // Quasar is back: the backup is retried at once, not an hour later, and only it counts as done.
        handler.CaptureObserved = observed;
        gatewayHandler.Calls.Clear();
        var after = Quasar(new StopLifetime());
        await after.CaptureDueAsync(settings, default);

        Assert.True(Assert.Single(after.List("demo")).Online);
        Assert.Equal("DELETE /admin/v1/artifacts/registry-r1?backup=stored", gatewayHandler.Calls.Last());
        Assert.Single(gatewayHandler.Calls, c => c.StartsWith("DELETE"));
    }

    // SE-1351: the updater holds the backup lease from just before it stops Quasar until the new release is healthy.
    [Fact]
    public async Task ScheduledBackupWaitsForAPlannedRestart()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        await Service(catalog, handler).ActivateAsync("demo", Request(), "initial", "test", default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        var gatewayHandler = new OnlineGatewayHandler(handler);
        string lease = Path.Combine(root, "deferred-lease", "cluster-backup.lock");
        var backups = new ClusterBackupService(catalog, new ClusterHostClient(new HttpClient(handler)),
            new ClusterOperationStore(Path.Combine(root, "deferred-operations")), null!,
            new WebServiceOptions { BackupDirectory = Path.Combine(root, "deferred-backups") }, null!,
            new ClusterGatewayClient(new HttpClient(gatewayHandler))) { BackupLeasePath = lease };
        var settings = new QuasarBackupSettings { Server = new() { Enabled = true }, OnlineClusterMiBPerSecond = 8 };

        using (var restart = global::Quasar.Updates.ClusterBackupLease.TryAcquire(lease))
        {
            Assert.NotNull(restart);
            await backups.CaptureDueAsync(settings, default);
            await Assert.ThrowsAsync<InvalidOperationException>(() => backups.CaptureAsync("demo",
                new ClusterBackupRequest(Guid.NewGuid(), AllowCrashConsistent: true, Online: true), "manual", "test", default));
            Assert.Empty(gatewayHandler.Calls);
            Assert.Empty(handler.Captures);
            Assert.Empty(new ClusterOperationStore(Path.Combine(root, "deferred-operations")).GetRecent(["demo"], 10));
        }

        await backups.CaptureDueAsync(settings, default);
        Assert.Single(backups.List("demo"));
    }

    // SE-1405: a starting or stopping cluster made every scheduled backup a failed operation, retried an hour later.
    [Fact]
    public async Task ScheduledOnlineBackupWaitsForAServingCluster()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        await Service(catalog, handler).ActivateAsync("demo", Request(), "initial", "test", default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        var gatewayHandler = new OnlineGatewayHandler(handler) { Phase = ClusterPhase.Bootstrapping };
        var operations = new ClusterOperationStore(Path.Combine(root, "bootstrapping-operations"));
        var backups = new ClusterBackupService(catalog, new ClusterHostClient(new HttpClient(handler)), operations, null!,
            new WebServiceOptions { BackupDirectory = Path.Combine(root, "bootstrapping-backups") }, null!,
            new ClusterGatewayClient(new HttpClient(gatewayHandler))) { BackupLeasePath = Path.Combine(root, "bootstrapping-lease", "lock") };
        var settings = new QuasarBackupSettings { Server = new() { Enabled = true }, OnlineClusterMiBPerSecond = 8 };

        await backups.CaptureDueAsync(settings, default);
        Assert.Empty(operations.GetRecent(["demo"], 10));
        Assert.Empty(handler.Captures);

        gatewayHandler.Phase = ClusterPhase.Serving;
        await backups.CaptureDueAsync(settings, default);
        Assert.Single(backups.List("demo"));
    }

    // SE-1405: the copy was stored, then releasing the Host's archive waited behind an update's capture past
    // the 30 s deadline, and the stored backup was reported as failed with host_timeout.
    [Fact]
    public async Task StoredOnlineBackupSucceedsWhenAHostKeepsItsCopy()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        await Service(catalog, handler).ActivateAsync("demo", Request(), "initial", "test", default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        handler.FailReleases = true;
        var backups = new ClusterBackupService(catalog, new ClusterHostClient(new HttpClient(handler)),
            new ClusterOperationStore(Path.Combine(root, "kept-copy-operations")), null!,
            new WebServiceOptions { BackupDirectory = Path.Combine(root, "kept-copy-backups") }, null!,
            new ClusterGatewayClient(new HttpClient(new OnlineGatewayHandler(handler)))) { BackupLeasePath = Lease };
        var result = await backups.CaptureAsync("demo", new ClusterBackupRequest(Guid.NewGuid(), AllowCrashConsistent: true, Online: true),
            "kept", "test", 1024, default);
        Assert.Equal(ClusterOperationState.Succeeded, result.State);
        Assert.Single(backups.List("demo"));
    }

    // SE-2419: the live cluster's 17:18Z backup of 2026-12-06 was stored at 17:42:21Z, then a Quasar update stopped
    // the service while the Host hashed its 37 GB copy to release it. The stored, listed backup was reported as
    // failed (operation_cancelled).
    [Fact]
    public async Task QuasarStopWhileAHostReleasesItsCopyKeepsTheStoredBackupDone()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        await Service(catalog, handler).ActivateAsync("demo", Request(), "initial", "test", default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        var gatewayHandler = new OnlineGatewayHandler(handler);
        var settings = new QuasarBackupSettings { Server = new() { Enabled = true }, OnlineClusterMiBPerSecond = 8 };
        var operations = new ClusterOperationStore(Path.Combine(root, "release-stop-operations"));
        var stopping = new StopLifetime();
        var backups = new ClusterBackupService(catalog, new ClusterHostClient(new HttpClient(handler)), operations, null!,
            new WebServiceOptions { BackupDirectory = Path.Combine(root, "release-stop-backups") }, null!,
            new ClusterGatewayClient(new HttpClient(gatewayHandler)), lifetime: stopping)
            { BackupLeasePath = Path.Combine(root, "release-stop-lease", "lock") };
        handler.ReleaseObserved = async token => { stopping.StopApplication(); await Task.Delay(Timeout.Infinite, token); };

        await backups.CaptureDueAsync(settings, default);

        Assert.True(Assert.Single(backups.List("demo")).Online);
        var done = Assert.Single(operations.GetRecent(["demo"], 10));
        Assert.Equal(ClusterOperationState.Succeeded, done.State);
        Assert.Equal("DELETE /admin/v1/artifacts/registry-r1?backup=stored", gatewayHandler.Calls.Last());
    }

    // SE-1351: a restart waits for a running backup within a bound, then goes ahead and interrupts it.
    [Fact]
    public async Task PlannedRestartWaitsForARunningBackupWithinABound()
    {
        string lease = Path.Combine(root, "updater-lease", "cluster-backup.lock");
        var installation = new Updater::Quasar.Updates.QuasarServiceInstallation { InstallDirectory = root, DataDirectory = root };
        var operation = new Updater::Quasar.Updates.QuasarUpdateOperation { Id = Guid.NewGuid(), Version = "1.0.0" };
        Updater::QuasarUpdater Updater(TimeSpan wait) => new(installation, NullLogger<Updater::QuasarUpdater>.Instance)
            { BackupLeasePath = lease, BackupWait = wait };

        var backup = global::Quasar.Updates.ClusterBackupLease.TryAcquire(lease)!;
        var waiting = Updater(TimeSpan.FromSeconds(30)).AcquireBackupLeaseAsync(operation, default);
        await Task.Delay(300);
        Assert.False(waiting.IsCompleted);
        backup.Dispose(); // the backup finished
        using (var restart = await waiting)
        {
            Assert.NotNull(restart);
            Assert.Null(global::Quasar.Updates.ClusterBackupLease.TryAcquire(lease)); // a due backup waits now
        }

        using (global::Quasar.Updates.ClusterBackupLease.TryAcquire(lease))
            Assert.Null(await Updater(TimeSpan.FromSeconds(1)).AcquireBackupLeaseAsync(operation, default));
    }

    private sealed class StopLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _stopping = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => _stopping.Cancel();
    }

    [Fact]
    public async Task OnlineBackupRefusesAGatewayThatCannotCopyItsRegistry()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        await Service(catalog, handler).ActivateAsync("demo", Request(), "initial", "test", default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        var gatewayHandler = new OnlineGatewayHandler(handler) { RegistryBackups = false };
        var backups = new ClusterBackupService(catalog, new ClusterHostClient(new HttpClient(handler)),
            new ClusterOperationStore(Path.Combine(root, "old-gateway-operations")), null!,
            new WebServiceOptions { BackupDirectory = Path.Combine(root, "old-gateway-backups") }, null!,
            new ClusterGatewayClient(new HttpClient(gatewayHandler))) { BackupLeasePath = Lease };
        var request = new ClusterBackupRequest(Guid.NewGuid(), AllowCrashConsistent: true, Online: true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => backups.CaptureAsync("demo", request, "old", "test", 1024, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => backups.CaptureAsync("demo",
            request with { SnapshotId = Guid.NewGuid(), AllowCrashConsistent = false }, "implicit", "test", 1024, default));
        Assert.DoesNotContain(gatewayHandler.Calls, c => c.StartsWith("POST"));
        Assert.Empty(handler.Captures);
    }

    // #1397: one pre-update backup per managed update used to pile up forever.
    [Fact]
    public async Task UpdateBackupsKeepOnlyTheNewestFewAndNothingElseIsPruned()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        await Service(catalog, handler).ActivateAsync("demo", Request(), "initial", "test", default);
        var cluster = catalog.GetCluster("demo")!;
        await catalog.RecordShutdownProofAsync(cluster, new(cluster.GetLifecycleId(), DateTimeOffset.UtcNow,
            new GatewayStopFence(123, DateTimeOffset.UtcNow)), default);
        cluster = catalog.GetCluster("demo")!;
        string backupRoot = Path.Combine(root, "purpose-backups");
        var backups = new ClusterBackupService(catalog, new ClusterHostClient(new HttpClient(handler)),
            new ClusterOperationStore(Path.Combine(root, "purpose-operations")), null!,
            new WebServiceOptions { BackupDirectory = backupRoot }, null!, null!) { BackupLeasePath = Lease };
        string Hash(string text) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
        var start = DateTimeOffset.UtcNow.AddDays(-1);
        Guid Write(int hour, string? purpose, bool automatic = false)
        {
            var id = Guid.NewGuid();
            string directory = Path.Combine(backupRoot, "Clusters", Hash("demo"), id.ToString("N"));
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "backup.json"), JsonSerializer.Serialize(new ClusterBackup(id, "demo", start.AddHours(hour),
                CometWorks.ClusterGateway.AdminContract.V1.ExportConsistency.Quiescent, cluster, [], automatic, Purpose: purpose), Json));
            return id;
        }
        Guid manual = Write(0, null), conversion = Write(1, "conversion"), scheduled = Write(2, null, automatic: true);
        Guid[] updates = [Write(3, "update"), Write(4, "update"), Write(5, "update"), Write(6, "update")];
        var taken = await backups.CaptureCoreAsync(cluster, new(Guid.NewGuid()), default, purpose: "update");
        Assert.Equal("update", taken.Purpose);
        Assert.Equal(new[] { taken.SnapshotId, updates[3], updates[2], scheduled, conversion, manual },
            backups.List("demo").Select(b => b.SnapshotId));
        // A clock step back: three older backups dated after the one just taken. It is still kept.
        Guid[] future = [Write(48, "update"), Write(49, "update"), Write(50, "update")];
        var stepped = await backups.CaptureCoreAsync(cluster, new(Guid.NewGuid()), default, purpose: "update");
        Assert.Equal(new[] { future[2], future[1], stepped.SnapshotId, scheduled, conversion, manual },
            backups.List("demo").Select(b => b.SnapshotId));
    }

    // SE-2651: a backup pulled every Host's whole archive each time, also what the store had; over the link to a
    // region host that kept players out for an hour. A Host that can sends only what the store lacks.
    // SE-2873: an incremental Host streams its stopped runtime instead of writing an archive; the store seals it.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ABackupTransfersOnlyWhatTheStoreLacksFromAHostThatCan(bool sparse, bool incremental)
    {
        using var catalog = Catalog();
        byte[] Archive(int save, int manifest) => ClusterBackupStoreTests.Tar(
            ("runtime/nodes/a/data/cluster/voxel/base/planet.vx2", ClusterBackupStoreTests.Bytes(400_000, 1)),
            ("runtime/nodes/a/data/premade-world/SANDBOX_0_0_0_.sbs", ClusterBackupStoreTests.Bytes(300_000, 2)),
            ("runtime/nodes/a/data/cluster/saves/P-1/g1.mps", ClusterBackupStoreTests.Bytes(20_000, save)),
            ("snapshot.json", ClusterBackupStoreTests.Bytes(9_000, manifest)));
        var handler = new Handler(credential) { Archive = Archive(3, 4), SparseSnapshots = sparse, IncrementalSnapshots = incremental };
        await Service(catalog, handler).ActivateAsync("demo", Request(), "initial", "test", default);
        string backupRoot = Path.Combine(root, "sparse-backups-" + sparse + incremental);
        var backups = new ClusterBackupService(catalog, new ClusterHostClient(new HttpClient(handler)),
            new ClusterOperationStore(Path.Combine(root, "sparse-operations-" + sparse + incremental)), null!, new WebServiceOptions { BackupDirectory = backupRoot }, null!, null!) { BackupLeasePath = Lease };

        async Task<ClusterBackup> Backup()
        {
            var cluster = catalog.GetCluster("demo")!;
            await catalog.RecordShutdownProofAsync(cluster, new(cluster.GetLifecycleId(), DateTimeOffset.UtcNow,
                new GatewayStopFence(123, DateTimeOffset.UtcNow)), default);
            return await backups.CaptureCoreAsync(catalog.GetCluster("demo")!, new(Guid.NewGuid()), default, purpose: "update");
        }
        // The first backup of the two Hosts: the first Host's files are new to the store, the second Host's are the same.
        await Backup();
        long first = handler.SnapshotBytesServed;
        Assert.InRange(first, handler.Archive.Length, 2 * handler.Archive.Length + 200);

        // The cluster ran and stopped: one save changed on each Host.
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.Off);
        handler.Archive = Archive(5, 6);
        handler.SnapshotBytesServed = 0;
        var second = await Backup();
        Assert.Equal(2, second.Hosts.Length);
        Assert.All(second.Hosts, h => Assert.Equal(handler.Archive.Length, h.ArchiveBytes));
        // An incremental Host gives no hash; the backup records the one the store sealed, which is the archive's.
        Assert.All(second.Hosts, h => Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(handler.Archive)),
            h.ArchiveSha256, ignoreCase: true));
        Assert.All(handler.Captures.TakeLast(2), c => Assert.Equal(incremental, c.Request.Incremental));
        if (!sparse)
            // A Host from before: both whole archives cross again, 1.4 MB for 20 kB that changed.
            Assert.Equal(2L * handler.Archive.Length, handler.SnapshotBytesServed);
        else
            Assert.True(handler.SnapshotBytesServed < 100_000,
                $"{handler.SnapshotBytesServed} bytes crossed for two archives of {handler.Archive.Length}; only the changed save and the tar headers should");

        // What a restore sends back to a Host is still the Host's archive, byte for byte.
        string clusterRoot = ClusterBackupService.Root(backupRoot, "demo");
        using var archive = ClusterBackupStore.Open(clusterRoot, Path.Combine(clusterRoot, second.SnapshotId.ToString("N"),
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(second.Hosts[0].HostId))) + ".tar"));
        using var bytes = new MemoryStream();
        archive.CopyTo(bytes);
        Assert.Equal(handler.Archive, bytes.ToArray());
    }

    // SE-1349: a stopped cluster gets one scheduled backup per stop; its archives go into the object store,
    // a second backup of the same content adds no object, and the bytes uploaded for a restore are the Host's.
    [Fact]
    public async Task ScheduledBackupsShareTheClusterObjectStoreAndSkipAnUnchangedStop()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential) { Archive = ClusterBackupStoreTests.Tar(("runtime/world/save.sbs", ClusterBackupStoreTests.Bytes(50_000, 1)),
            ("runtime/nodes/a/data/save.mps", ClusterBackupStoreTests.Bytes(20_000, 2)), ("snapshot.json", ClusterBackupStoreTests.Bytes(9_000, 3))) };
        await Service(catalog, handler).ActivateAsync("demo", Request(), "initial", "test", default);
        async Task Stop()
        {
            var stopping = catalog.GetCluster("demo")!;
            await catalog.RecordShutdownProofAsync(stopping, new(stopping.GetLifecycleId(), DateTimeOffset.UtcNow,
                new GatewayStopFence(123, DateTimeOffset.UtcNow)), default);
        }
        await Stop();
        var settings = new QuasarBackupSettings { Server = new() { Enabled = true, Frequency = BackupFrequency.Hourly, RetentionCount = 5 } };
        string backupRoot = Path.Combine(root, "store-backups");
        var backups = new ClusterBackupService(catalog, new ClusterHostClient(new HttpClient(handler)),
            new ClusterOperationStore(Path.Combine(root, "store-operations")), null!, new WebServiceOptions { BackupDirectory = backupRoot }, null!, null!) { BackupLeasePath = Lease };
        string clusterRoot = ClusterBackupService.Root(backupRoot, "demo");
        string[] Objects() => Directory.Exists(Path.Combine(clusterRoot, ClusterBackupStore.Objects))
            ? Directory.GetFiles(Path.Combine(clusterRoot, ClusterBackupStore.Objects), "*", SearchOption.AllDirectories) : [];
        void Age()
        {
            foreach (var old in backups.List("demo"))
            {
                string manifest = Path.Combine(clusterRoot, old.SnapshotId.ToString("N"), "backup.json");
                File.WriteAllText(manifest, JsonSerializer.Serialize(old with { CreatedAt = old.CreatedAt.AddHours(-2) }, Json));
            }
        }

        await backups.CaptureDueAsync(settings, default);
        var first = Assert.Single(backups.List("demo"));
        string directory = Path.Combine(clusterRoot, first.SnapshotId.ToString("N"));
        Assert.Empty(Directory.GetFiles(directory, "*.tar"));
        Assert.Equal(2, Directory.GetFiles(directory, "*" + ClusterBackupStore.SkeletonSuffix).Length);
        Assert.Equal(2, Objects().Length); // two files of two Hosts with the same content; snapshot.json stays in the skeleton
        int captures = handler.Captures.Count;

        // Due again, but the cluster has not run since: no capture.
        Age();
        await backups.CaptureDueAsync(settings, default);
        Assert.Equal(captures, handler.Captures.Count);
        Assert.Single(backups.List("demo"));

        // Started and stopped again: a new backup, and content the store has adds no object.
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.Off);
        await Stop();
        handler.Archive = ClusterBackupStoreTests.Tar(("runtime/world/save.sbs", ClusterBackupStoreTests.Bytes(50_000, 1)),
            ("runtime/nodes/a/data/save.mps", ClusterBackupStoreTests.Bytes(20_000, 2)), ("snapshot.json", ClusterBackupStoreTests.Bytes(9_000, 4)));
        await backups.CaptureDueAsync(settings, default);
        Assert.Equal(2, backups.List("demo").Length);
        Assert.Equal(2, Objects().Length);

        // A changed file adds its object; pruning the backups that used the old one collects it.
        Age();
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.Off);
        await Stop();
        byte[] latest = ClusterBackupStoreTests.Tar(("runtime/world/save.sbs", ClusterBackupStoreTests.Bytes(50_000, 5)),
            ("runtime/nodes/a/data/save.mps", ClusterBackupStoreTests.Bytes(20_000, 2)), ("snapshot.json", ClusterBackupStoreTests.Bytes(9_000, 6)));
        handler.Archive = latest;
        await backups.CaptureDueAsync(settings, default);
        Assert.Equal(3, Objects().Length);
        backups.Prune("demo", 1);
        var kept = Assert.Single(backups.List("demo"));
        Assert.Equal(2, Objects().Length);

        // What a restore sends to a Host is the archive the Host gave, byte for byte.
        var stored = kept.Hosts[0];
        using (var archive = ClusterBackupStore.Open(clusterRoot, Path.Combine(clusterRoot, kept.SnapshotId.ToString("N"),
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(stored.HostId))) + ".tar")))
        {
            var target = kept.Deployment.Clone();
            target.HostCommandUrl = "http://" + stored.HostId;
            target.HostCommandTokenEnvironmentVariable = credential;
            await new ClusterHostClient(new HttpClient(handler)).TransferSnapshotAsync(target, stored, "unused", true, default, archive);
        }
        Assert.Equal(latest, Assert.Single(handler.Uploads));
    }

    [Fact]
    public async Task RetentionKeepsTheNewestQuiescentBackupBeyondTheCount()
    {
        using var catalog = Catalog();
        await Service(catalog, new Handler(credential)).ActivateAsync("demo", Request(), "initial", "test", default);
        var cluster = catalog.GetCluster("demo")!;
        string backupRoot = Path.Combine(root, "retention-backups");
        var backups = new ClusterBackupService(catalog, null!, new ClusterOperationStore(Path.Combine(root, "retention-operations")),
            null!, new WebServiceOptions { BackupDirectory = backupRoot }, null!, null!) { BackupLeasePath = Lease };
        string Hash(string text) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
        var start = DateTimeOffset.UtcNow.AddDays(-1);
        Guid Write(int hour, bool quiescent, bool automatic = true)
        {
            var id = Guid.NewGuid();
            string directory = Path.Combine(backupRoot, "Clusters", Hash("demo"), id.ToString("N"));
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "backup.json"), JsonSerializer.Serialize(new ClusterBackup(id, "demo", start.AddHours(hour),
                quiescent ? CometWorks.ClusterGateway.AdminContract.V1.ExportConsistency.Quiescent : CometWorks.ClusterGateway.AdminContract.V1.ExportConsistency.CrashConsistent,
                cluster, [], automatic, Online: !quiescent), Json));
            return id;
        }
        Guid oldClean = Write(0, true), newestClean = Write(1, true), manual = Write(2, true, automatic: false);
        Guid[] online = [Write(3, false), Write(4, false), Write(5, false)];
        backups.Prune("demo", 2);
        Assert.Equal(new[] { online[2], online[1], manual, newestClean }, backups.List("demo").Select(b => b.SnapshotId));
        Assert.DoesNotContain(oldClean, backups.List("demo").Select(b => b.SnapshotId));
    }

    // A Gateway serving the online backup steps; host captures are logged into the same call order.
    private sealed class OnlineGatewayHandler : HttpMessageHandler
    {
        internal const string RegistrySha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        internal bool RegistryBackups = true;
        internal ClusterPhase Phase = ClusterPhase.Serving;
        internal readonly List<string> Calls = [];
        internal OnlineGatewayHandler(Handler hosts) => hosts.CaptureObserved = host => Calls.Add("host " + host);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string path = request.RequestUri!.AbsolutePath;
            Calls.Add(request.Method + " " + request.RequestUri.PathAndQuery);
            AdminOperation Done(string kind, Dictionary<string, string> result) => new(kind + "-1", kind, AdminOperationState.Succeeded, "quasar",
                request.Headers.GetValues("Idempotency-Key").Single(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, result, null);
            object data = path switch
            {
                "/admin/v1/capabilities" => new AdminCapabilities("gateway", AdminScope.Manage,
                    // The current contract lists the registry copy; an older Gateway lacks it.
                    [.. AdminProtocol.Operations.Where(o => RegistryBackups || o != "POST /admin/v1/registry-backups")], new Dictionary<string, string>()),
                "/admin/v1/status" => new ClusterStatus("demo", "world", Phase, StartupKind.Warm,
                    null, null, false, false, [], new(0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0), new(null, 0, 0, default), [], [], true,
                    AdminHealth.Healthy, [], DateTimeOffset.UtcNow, "revision", true),
                "/admin/v1/save-all" => Done("save-all", new() { ["snapshotId"] = "save-all-1" }),
                "/admin/v1/registry-backups" => Done("registry-backup", new() { ["artifactId"] = "registry-r1" }),
                "/admin/v1/artifacts/registry-r1" when request.Method == HttpMethod.Get => new ArtifactDescriptor("registry-r1",
                    "ClusterRegistrySqlite", "save-all-1", ExportConsistency.CrashConsistent, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(6),
                    4096, new string('a', 64), new Dictionary<string, string> { ["registry.db"] = RegistrySha256 },
                    new(ArtifactRetrievalKind.SharedPath, "/runs/one/gateway/exports/registry-r1"), []),
                "/admin/v1/artifacts/registry-r1" => Done("artifact-release", new()),
                _ => throw new InvalidOperationException("Unexpected Gateway call " + path),
            };
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new AdminEnvelope<object>(1, DateTimeOffset.UtcNow, data)) };
            response.Headers.Add("X-Cluster-Gateway-Protocol", "1");
            return Task.FromResult(response);
        }
    }

    private sealed class SnapshotCleanupHandler : HttpMessageHandler
    {
        internal int Releases;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Delete, request.Method);
            Releases++;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new HostEnvelope<object>(1, DateTimeOffset.UtcNow, new { })) };
            response.Headers.Add(HostProtocol.HeaderName, "1");
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task PreflightRejectsMissingFleetBeforeAnyMutation()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        var service = Service(catalog, handler);
        var request = Request() with { Hosts = [Request().Hosts[0]] };
        await Assert.ThrowsAsync<InvalidDataException>(() => service.ActivateAsync("demo", request, "missing", "test", default));
        Assert.Empty(handler.Applied);
        Assert.Null(catalog.GetCluster("demo")!.PendingDeploymentHash);
    }

    [Fact]
    public async Task PartialActivationBlocksStartAndCanResumeAfterRestart()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential) { FailSecond = true };
        var service = Service(catalog, handler);
        var failed = await service.ActivateAsync("demo", Request(), "first", "test", default);
        Assert.Equal(ClusterOperationState.Failed, failed.State);
        Assert.Equal(["one"], handler.Applied);
        Assert.Null(catalog.GetCluster("demo")!.ActiveDeployment);
        Assert.NotNull(catalog.GetCluster("demo")!.PendingDeploymentHash);
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On));
        using var recovered = Catalog();
        var resumed = Service(recovered, handler);
        handler.FailSecond = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => resumed.ActivateAsync("demo",
            Request() with { Revision = "different" }, "different", "test", default));
        var result = await resumed.ActivateAsync("demo", Request(), "resume", "test", default);
        Assert.Equal(ClusterOperationState.Succeeded, result.State);
        Assert.Null(recovered.GetCluster("demo")!.PendingDeploymentHash);
        Assert.Equal("revision", recovered.GetCluster("demo")!.ActiveDeployment!.Revision);
        int writes = handler.Applied.Count;
        await resumed.ActivateAsync("demo", Request(), "lost-catalog-ack", "test", default);
        Assert.Equal(writes, handler.Applied.Count);
        await recovered.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
    }

    // SE-2370: the evidence is written before the fenced stop. A Gateway that dies before that stop is respawned by its
    // Host; in the gap no process runs, so the Host's preview passes and the respawn then refuses the activation for
    // good. The activation also needs the Gateway's Host to show the stop the evidence names.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActivationNeedsTheHostToShowTheStopTheEvidenceNames(bool stopped)
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        var service = Service(catalog, handler);
        await service.ActivateAsync("demo", Request(), "first", "test", default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        var off = await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.Off);
        var fence = new GatewayStopFence(123, DateTimeOffset.UnixEpoch);
        await catalog.RecordShutdownProofAsync(off, new(off.GetLifecycleId(), DateTimeOffset.UnixEpoch, fence), default);
        Assert.True(catalog.GetCluster("demo")!.IsProvenStopped());
        var gateway = catalog.GetCluster("demo")!.Gateway!;
        handler.GatewayView = new("demo", stopped ? GatewayGoal.Off : GatewayGoal.On,
            stopped ? GatewayObservedState.Missing : GatewayObservedState.Failed, gateway.BundleManifestSha256,
            gateway.ConfigRevision, gateway.Ports, gateway.RunRoot, null, null, stopped ? null : "exited with code 1",
            stopped ? fence : null, gateway.StartGeneration);

        handler.Revision = "second";
        handler.Applied.Clear();
        Task<ClusterOperation> Activate() =>
            service.ActivateAsync("demo", Next("revision", "second", 'a', 'b'), "second", "test", default);

        if (stopped)
            Assert.Equal(ClusterOperationState.Succeeded, (await Activate()).State);
        else
            Assert.Contains("does not show the Gateway stopped",
                (await Assert.ThrowsAsync<InvalidOperationException>(Activate)).Message);
        var cluster = catalog.GetCluster("demo")!;
        Assert.Equal(stopped ? "second" : "revision", cluster.ActiveDeployment!.Revision);
        Assert.Null(cluster.PendingDeploymentHash);
        Assert.Equal(stopped ? ["one", "two"] : [], handler.Applied);
    }

    [Fact]
    public async Task ActivationIsProvenStoppedUntilTheGatewayFirstStarts()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        var service = Service(catalog, handler);
        await service.ActivateAsync("demo", Request(), "first", "test", default);
        var first = catalog.GetCluster("demo")!;
        Assert.True(first.HasActivationProof());
        Assert.Null(first.ActivationProof!.CleanShutdownAt);
        Assert.True(first.IsProvenStopped());
        Assert.False(first.IsProvenStopped(requireRun: true));
        var recover = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RecoverGatewayAsync("demo", "recover", "test", default)
        );
        Assert.Contains("normal start", recover.Message);

        // A second activation before the first start no longer needs a clean Down that never happened.
        handler.Revision = "second";
        var second = await service.ActivateAsync(
            "demo",
            Next("revision", "second", 'a', 'b'),
            "second",
            "test",
            default
        );
        Assert.Equal(ClusterOperationState.Succeeded, second.State);
        var activated = catalog.GetCluster("demo")!;
        Assert.Equal("second", activated.ActiveDeployment!.Revision);
        Assert.True(activated.HasActivationProof());
        Assert.Null(activated.ActivationProof!.CleanShutdownAt);

        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        Assert.Null(catalog.GetCluster("demo")!.ActivationProof);
        var stopped = await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.Off);
        Assert.False(stopped.IsProvenStopped());
        var clean = new ClusterShutdownProof(
            stopped.GetLifecycleId(),
            DateTimeOffset.UnixEpoch,
            new GatewayStopFence(123, DateTimeOffset.UtcNow)
        );
        await catalog.RecordShutdownProofAsync(stopped, clean, default);

        // After a clean Down the record keeps the time of that Down, so conversion may use it.
        handler.Revision = "third";
        await service.ActivateAsync(
            "demo",
            Next("second", "third", 'b', 'c'),
            "third",
            "test",
            default
        );
        var third = catalog.GetCluster("demo")!;
        Assert.Null(third.ShutdownProof);
        Assert.Equal(DateTimeOffset.UnixEpoch, third.ActivationProof!.CleanShutdownAt);
        Assert.True(third.IsProvenStopped(requireRun: true));
    }

    [Fact]
    public async Task UpdateOfADeploymentThatNeverRanActivatesWithoutAShutdown()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        var operations = new ClusterOperationStore(Path.Combine(root, "update-operations"));
        var client = new ClusterHostClient(new HttpClient(handler));
        var deployment = new ClusterDeploymentService(catalog, client, operations);
        await deployment.ActivateAsync("demo", Request(), "initial", "test", default);
        var update = new ClusterUpdateService(
            catalog,
            deployment,
            new ClusterGatewayClient(new HttpClient(new GatewayHandler())),
            client,
            operations,
            NullLogger<ClusterUpdateService>.Instance,
            // SE-783: it has no world to back up, so a capture would hold the update back
            new ClusterBackupService(catalog, client, operations, null!,
                new WebServiceOptions { BackupDirectory = Path.Combine(root, "never-ran-backups") }, null!, null!) { BackupLeasePath = Lease }
        );
        handler.Revision = "candidate";

        await update.BeginAsync(
            "demo",
            new(Guid.NewGuid(), Next("revision", "candidate", 'a', 'b')),
            "begin",
            "test",
            default
        );
        await update.AdvanceAllAsync(default);
        await update.AdvanceAllAsync(default);

        var cluster = catalog.GetCluster("demo")!;
        Assert.Equal("candidate", cluster.ActiveDeployment!.Revision);
        // SE-1342: it was stopped before the update, so it stays stopped.
        Assert.Equal(ClusterUpdatePhase.Complete, cluster.Update!.Phase);
        Assert.Null(cluster.Update.LastError);
        Assert.Equal(DedicatedServerGoalState.Off, cluster.GoalState);
        Assert.True(cluster.IsProvenStopped());
        Assert.Equal(0, handler.GatewayStops);
        Assert.Null(cluster.Update.Backup);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(false, true)]
    public async Task QueuedDeploymentSurvivesReloadAndRunsOnceOnManualOrScheduledRestartWithoutAutomaticChecks(
        bool manual,
        bool backup = false
    )
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        var operations = new ClusterOperationStore(Path.Combine(root, "queue-operations"));
        var client = new ClusterHostClient(new HttpClient(handler));
        var deployment = new ClusterDeploymentService(catalog, client, operations);
        await deployment.ActivateAsync("demo", Request(), "initial", "test", default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        var candidate = Next("revision", "candidate", 'a', 'b');
        var preparation = new ClusterPreparationRequest("inputs",
            $$"""{"adminTokenEnvironmentVariable":"{{credential}}"}""", "http://gateway.test", []);
        await catalog.RecordPreparationAsync(catalog.GetCluster("demo")!, preparation, candidate, default);
        var before = catalog.GetCluster("demo")!;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            catalog.SetRestartUpdateAsync("demo", "stale", true, null!, default));
        var queued = await catalog.SetRestartUpdateAsync("demo", "candidate", true, null!, default);
        Assert.Equal(before.GetLifecycleId(), queued.GetLifecycleId());
        Assert.Equal(DedicatedServerGoalState.On, queued.GoalState);
        using (var reloaded = Catalog()) Assert.True(reloaded.GetCluster("demo")!.RestartUpdateQueued);
        var held = await catalog.SetRestartUpdateAsync("demo", "candidate", false, null!, default);
        Assert.False(held.RestartUpdateQueued);
        Assert.True(held.HasPreparedUpdate);
        await catalog.SetRestartUpdateAsync("demo", "candidate", true, null!, default);
        await catalog.RecordPreparationAsync(before, preparation, candidate with { Revision = "replacement" }, default);
        Assert.Null(catalog.GetCluster("demo")!.RestartUpdate);
        await catalog.RecordPreparationAsync(before, preparation, candidate, default);
        await catalog.SetRestartUpdateAsync("demo", "candidate", true, null!, default);

        var store = new RestartScheduleStore(Path.Combine(root, "schedule.json"));
        var id = Guid.NewGuid();
        store.Update(RestartTargetKind.Cluster, "demo", entry =>
        {
            entry.Schedule.Enabled = !manual;
            entry.Schedule.AutoUpdate = false;
            entry.Run = manual ? null : new() { Phase = RestartRunPhase.Waiting, UpdateId = id };
        });
        var observed = new GatewayHandler { Ready = true, Revision = "candidate" };
        var gateway = new ClusterGatewayClient(new HttpClient(observed));
        var backups = new ClusterBackupService(
            catalog,
            client,
            operations,
            null!,
            new WebServiceOptions { BackupDirectory = Path.Combine(root, "queue-backups") },
            null!,
            null!
        ) { BackupLeasePath = Lease };
        using var updates = new ClusterUpdateService(
            catalog,
            deployment,
            gateway,
            client,
            operations,
            NullLogger<ClusterUpdateService>.Instance,
            backups
        );
        var restart = new ClusterRestartUpdates(catalog, store, null!, null!, null!, updates);
        handler.Revision = "candidate";
        if (manual)
        {
            await restart.BeginManualAsync(catalog.GetCluster("demo")!, "restart", "admin", default);
            id = catalog.GetCluster("demo")!.Update!.Id;
        }
        else await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.Off);
        var stopped = catalog.GetCluster("demo")!;
        Assert.Equal(DedicatedServerGoalState.Off, stopped.GoalState);
        await catalog.RecordShutdownProofAsync(stopped, new(stopped.GetLifecycleId(), DateTimeOffset.UtcNow,
            new GatewayStopFence(123, DateTimeOffset.UtcNow)), default);
        if (!manual)
        {
            var clean = catalog.GetCluster("demo")!;
            Assert.True(clean.RestartUpdateQueued);
            if (backup)
            {
                await using var services = new ServiceCollection()
                    .AddLogging()
                    .AddSingleton<IHostApplicationLifetime, StopLifetime>()
                    .AddSingleton<ClusterMaintenanceJobs>()
                    .AddSingleton(backups)
                    .AddSingleton(operations)
                    .BuildServiceProvider();
                var target = new RestartTargets(services).Resolve("demo");
                target.BeginBackup(id, 7, TimeSpan.FromMinutes(60));
                await RunningServer.WaitUntilAsync(() => target.BackupStatus(id) is not null);
                Assert.True(target.BackupStatus(id));
                Assert.True(Assert.Single(backups.List("demo")).Automatic);
                Assert.Equal(["one", "two"], handler.Captures.Select(c => c.Host));
                Assert.All(
                    handler.Captures,
                    c => Assert.False(c.Request.Online || c.Request.BytesPerSecond > 0)
                );
            }
            Assert.Null(
                await restart.BeginScheduledAsync(clean, id, new Progress<string>(), default)
            );
        }
        Assert.Null(catalog.GetCluster("demo")!.RestartUpdate);
        for (int i = 0; i < 3; i++) await updates.AdvanceAllAsync(default);
        var result = catalog.GetCluster("demo")!;
        Assert.Equal("candidate", result.ActiveDeployment!.Revision);
        Assert.Equal(ClusterUpdatePhase.Complete, result.Update!.Phase);
        Assert.Equal(id, result.Update.Backup);
        Assert.Equal(2, handler.Captures.Count);
        Assert.Equal(manual ? DedicatedServerGoalState.On : DedicatedServerGoalState.Off, result.GoalState);
    }

    [LinuxTheory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, false, "archive")]
    [InlineData(true, true, false, "offline")]
    public async Task ScheduledUpdateCommitsAfterPreviewBacksUpOnceAndWaitsForScheduledStart(bool pending, bool queue, bool upgrade,
        string source = "published")
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        var operations = new ClusterOperationStore(Path.Combine(root, "scheduled-operations"));
        var client = new ClusterHostClient(new HttpClient(handler));
        var deployment = new ClusterDeploymentService(catalog, client, operations);
        var observed = new GatewayHandler { Ready = true };
        var gateway = new ClusterGatewayClient(new HttpClient(observed));
        using var updates = new ClusterUpdateService(catalog, deployment, gateway, client, operations,
            NullLogger<ClusterUpdateService>.Instance,
            new ClusterBackupService(catalog, client, operations, null!,
                new WebServiceOptions { BackupDirectory = Path.Combine(root, "scheduled-backups") }, null!, null!) { BackupLeasePath = Lease });
        var commands = new ClusterCommandService(catalog, operations, gateway, client);
        using var fixture = await ClusterDependencyTests.Fixture.CreateAsync();
        var installed = await fixture.Packages.Service.GetInstalledAsync(fixture.Packages.Request, default);
        var selection = await catalog.SelectPackageAsync("demo", 0, installed, "old", default);
        var pin = await fixture.Service.InspectAsync(fixture.Cluster, default);
        var request = new ClusterDependencyRequest(pin.ManifestSha256, 1, null);
        await fixture.Service.StageAsync(fixture.Cluster, request, default);
        await catalog.SelectDependenciesAsync("demo", request, default);
        var inputs = await fixture.Service.GetDeploymentInputsAsync(catalog.GetCluster("demo")!, default);
        var original = new ClusterPreparationRequest(ClusterDeployment.ClusterDeploymentFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(inputs, Json)),
            $$"""
            {"clusterId":"demo","adminTokenEnvironmentVariable":"{{credential}}","gatewayHost":"one","sharedStorageRoot":"/shared",
             "hosts":[{"id":"one","runRoot":"/runs/one"},{"id":"two","runRoot":"/runs/two"}]}
            """,
            "http://gateway.test", new[] { "one", "two" }.Select(id => new ClusterPreparationHost(id, "http://" + id, credential,
                credential, "/installation", "/world", "/configuration/original")).ToArray());
        var revision = ClusterDependencyService.DeploymentRevision(original);
        handler.Revision = handler.SnapshotRevision = revision;
        var initial = Request() with { Revision = revision };
        await catalog.RecordPreparationAsync(catalog.GetCluster("demo")!, original, initial, default);
        await deployment.ActivateAsync("demo", initial, "initial", "test", default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.Off);
        var cluster = catalog.GetCluster("demo")!;
        Assert.False(cluster.IsProvenStopped());
        await catalog.RecordShutdownProofAsync(cluster, new(cluster.GetLifecycleId(), DateTimeOffset.UtcNow,
            new GatewayStopFence(123, DateTimeOffset.UtcNow)), default);
        cluster = catalog.GetCluster("demo")!;
        Assert.True(ClusterUpdatePreparationService.CanMergeRestart(cluster));
        var staged = cluster.Clone();
        staged.PackageSelection = selection with { Revision = 2, Version = "1.0.4", IdempotencyKey = "new" };
        staged.DependencyManifestSha256 = new string('c', 64);
        staged.Preparation = original with { InputsSha256 = new string('b', 64) };
        string next = ClusterDependencyService.DeploymentRevision(staged.Preparation);
        staged.PreparedDeployment = Next(revision, next, 'a', 'b');
        staged.PreparedForSelectedRelease = true;
        staged.StagedRevision = next;
        Assert.True(ClusterUpdatePreparationService.CanMergeRestart(staged));
        // SE-3438: a release staged before the restart is applied, so the result must not say that the old one stays.
        ClusterReleaseSnapshot pinned = new(null, DateTimeOffset.UtcNow, null, FromArchive: true);
        ClusterContentSnapshot nothing = new("demo", revision, DateTimeOffset.UtcNow, [], [], null, null);
        Assert.Contains("stays at", ClusterRestartUpdates.LeftOutNote(cluster, pinned, nothing, false));
        Assert.Null(ClusterRestartUpdates.LeftOutNote(staged, pinned, nothing, false));
        var found = nothing with { Items = [new("mod", "123", "Found mod", "100", null, "101", DateTimeOffset.UtcNow, null, null)] };
        Assert.Equal("Updates found but not applied: Found mod.", ClusterRestartUpdates.LeftOutNote(staged, pinned, found, false));
        Assert.Null(ClusterRestartUpdates.LeftOutNote(staged, pinned, found, true));
        Assert.EndsWith("not applied: Found mod.", ClusterRestartUpdates.NothingStagedMessage(cluster, pinned, found));
        Assert.StartsWith("No updates found. The cluster release stays at", ClusterRestartUpdates.NothingStagedMessage(cluster, pinned, nothing));

        // A host that prepared something else must not leave the candidate selected.
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            updates.BeginRestartAsync(cluster, staged, Guid.NewGuid(), "preview-failed", "restart-schedule", default));
        Assert.Equal(selection, catalog.GetCluster("demo")!.PackageSelection);
        Assert.Null(catalog.GetCluster("demo")!.PreparedDeployment);
        handler.Revision = next;
        // An admin queued an update after preparation. Keep their work and reject our stale preview.
        await catalog.QueueContentUpdatesAsync("demo", new("demo", revision, DateTimeOffset.UtcNow, [],
            [new("mod", "123", "Mod", "100", null, "101", DateTimeOffset.UtcNow, null, null)], null, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            updates.BeginRestartAsync(cluster, staged, Guid.NewGuid(), "preview-race", "restart-schedule", default));
        Assert.True(ClusterUpdatePreparationService.CanMergeRestart(catalog.GetCluster("demo")!));
        Assert.NotNull(catalog.GetCluster("demo")!.QueuedContentUpdates);
        await catalog.ClearQueuedContentUpdatesAsync("demo");

        // Run the real background job, using a local release archive and the two test Hosts.
        string version = upgrade ? "1.0.4" : selection.Version;
        using var latest = new ClusterPackageTests.Fixture(ClusterPackageTests.CreateArchive(version: version), version);
        string? archive = null;
        if (source == "archive")
        {
            archive = Path.Combine(root, $"ClusterForLinux-{version}.tar.gz");
            byte[] bytes = ClusterPackageTests.CreateArchive(version: version);
            await File.WriteAllBytesAsync(archive, bytes);
            await File.WriteAllTextAsync(Path.Combine(root, "SHA256SUMS"),
                $"{Convert.ToHexStringLower(SHA256.HashData(bytes))}  {Path.GetFileName(archive)}\n");
        }
        // The release check fails: the archive it names is missing.
        if (source == "offline") archive = Path.Combine(root, "missing", $"ClusterForLinux-{version}.tar.gz");
        var packages = new ClusterPackageService(latest, () => latest.Token, fixture.Root, archive is null ? null : "file://" + archive);
        using var releases = new ClusterReleaseMonitor(catalog, packages, new(), NullLogger<ClusterReleaseMonitor>.Instance);
        using var content = new ClusterContentMonitor(catalog.GetClusters, _ => [], fixture.Service.ReadActivePluginPinsAsync,
            (_, _) => throw new InvalidOperationException(), _ => Task.FromResult<IReadOnlyList<QuasarPluginCatalogEntry>>([]),
            Path.Combine(root, "content.json"), new(), NullLogger<ClusterContentMonitor>.Instance);
        var preparation = new ClusterUpdatePreparationService(catalog, fixture.Service, client, deployment, null!,
            null!, null!, null!, packages, NullLogger<ClusterUpdatePreparationService>.Instance);
        if (pending)
        {
            await preparation.StageNamesAsync("demo", "Staged name", "Staged world", "test", default);
            var prepared = catalog.GetCluster("demo")!;
            Assert.True(prepared.HasPreparedUpdate);
            if (queue)
            {
                string reviewed = prepared.PreparedDeployment!.Revision;
                await catalog.SetRestartUpdateAsync("demo", reviewed, true, null!, default);
                var held = await catalog.SetRestartUpdateAsync("demo", reviewed, false, null!, default);
                Assert.False(ClusterUpdatePreparationService.CanMergeRestart(held));
                Assert.True(held.IsProvenStopped());
                await catalog.SetRestartUpdateAsync("demo", reviewed, true, null!, default);
            }
            Assert.True(catalog.GetCluster("demo")!.IsProvenStopped());
        }
        var store = new RestartScheduleStore(Path.Combine(root, "schedule.json"));
        var id = Guid.NewGuid();
        store.Update(RestartTargetKind.Cluster, "demo", entry =>
        {
            entry.Schedule.Enabled = true;
            entry.Run = new() { Phase = RestartRunPhase.Waiting, UpdateId = id };
        });
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IHostApplicationLifetime, StopLifetime>()
            .AddSingleton<ClusterMaintenanceJobs>().AddSingleton<ClusterRestartUpdates>().AddSingleton(catalog).AddSingleton(store).AddSingleton(releases)
            .AddSingleton(content).AddSingleton(preparation).AddSingleton(commands).AddSingleton(updates).BuildServiceProvider();
        var target = new RestartTargets(services).Resolve("demo");
        Assert.Equal(queue, target.UpdateQueued);
        target.BeginUpdate(id);
        var jobs = services.GetRequiredService<ClusterMaintenanceJobs>();
        await RunningServer.WaitUntilAsync(() => jobs.Get("demo") is { Complete: true });
        var job = jobs.Get("demo")!;
        Assert.False(job.Failed, job.Message);
        Assert.Equal(id, catalog.GetCluster("demo")!.Update?.Id);
        Assert.True(target.UpdateStatus(id).Pending);
        Assert.Equal(upgrade ? 1 : 0, latest.Downloads);
        await updates.AdvanceAllAsync(default);
        await updates.AdvanceAllAsync(default);
        cluster = catalog.GetCluster("demo")!;
        Assert.Equal(ClusterUpdatePhase.Complete, cluster.Update!.Phase);
        Assert.Equal(id, cluster.Update.Backup);
        Assert.Equal(2, handler.Captures.Count);
        Assert.Equal(DedicatedServerGoalState.Off, cluster.GoalState);
        Assert.Equal(version, cluster.ActiveDeployment!.PackageVersion);
        Assert.Null(cluster.RestartUpdate);
        if (pending)
        {
            using var spec = JsonDocument.Parse(cluster.ActiveDeployment.Provenance!.Preparation.SpecificationJson);
            Assert.Equal("Staged name", spec.RootElement.GetProperty("serverName").GetString());
            Assert.Equal("Staged world", spec.RootElement.GetProperty("worldName").GetString());
        }
        Assert.Equal(upgrade, pin.ManifestSha256 != cluster.ActiveDeployment.Provenance!.DependencyManifestSha256);
        Assert.Equal(cluster.DependencyManifestSha256, cluster.ActiveDeployment.Provenance.DependencyManifestSha256);
        string expected = upgrade ? version : "Applied the cluster update";
        Assert.Contains(expected, target.UpdateStatus(id).Message);
        if (!upgrade) Assert.Contains($"on release {version}.", target.UpdateStatus(id).Message);
        // SE-3438: the result names a release that was left out and why.
        string? left = source switch
        {
            "archive" => $"The cluster release stays at {version}: QUASAR_CLUSTER_ARCHIVE_URL names the package",
            "offline" => $"The cluster release stays at {version}: the release check failed.",
            _ => null,
        };
        if (left is null) Assert.DoesNotContain("stays at", target.UpdateStatus(id).Message);
        else Assert.Contains(left, target.UpdateStatus(id).Message);
        Assert.True(cluster.HasActivationProof());
        Assert.Equal(0, handler.GatewayStops);

        Assert.NotNull(await updates.StartScheduledAsync("demo", id, commands, default));
        handler.GatewayStopped = true;
        Assert.NotNull(await updates.StartScheduledAsync("demo", Guid.NewGuid(), commands, default));
        Assert.Null(await target.StartAsync(id, default));
        Assert.True(target.UpdateStatus(id).Started);
        cluster = catalog.GetCluster("demo")!;
        Assert.Equal(ClusterUpdatePhase.Starting, cluster.Update!.Phase);
        Assert.Equal(id, cluster.Update.Backup);
        Assert.Equal(DedicatedServerGoalState.On, cluster.Update.GoalBefore);
        Assert.Equal(DedicatedServerGoalState.On, cluster.GoalState);
        Assert.NotNull(await updates.StartScheduledAsync("demo", id, commands, default));
        await updates.AdvanceAllAsync(default);
        Assert.True(target.UpdateStatus(id).Pending); // The Gateway still reports another revision.
        observed.Revision = handler.Revision;
        await updates.AdvanceAllAsync(default);
        Assert.Equal(ClusterUpdatePhase.Complete, catalog.GetCluster("demo")!.Update!.Phase);
        Assert.False(target.UpdateStatus(id).Pending);
        Assert.Contains(expected, target.UpdateStatus(id).Message);
        Assert.Equal(2, handler.Captures.Count);
    }

    [Theory]
    [InlineData("""{"profileSettingsXml":"<Settings/>"}""")]
    [InlineData("""{"modFiles":{"item":"new"}}""")]
    public async Task ProfileMigrationCanSkipTheBackup(string spec)
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        var operations = new ClusterOperationStore(Path.Combine(root, "migration-operations"));
        var client = new ClusterHostClient(new HttpClient(handler));
        var deployment = new ClusterDeploymentService(catalog, client, operations);
        await deployment.ActivateAsync("demo", Request(), "initial", "test", default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        var preparation = new ClusterPreparationRequest("inputs", spec, "http://gateway.test", []);
        string revision = ClusterDependencyService.DeploymentRevision(preparation);
        var candidate = Next("revision", revision, 'a', 'b');
        await catalog.RecordPreparationAsync(
            catalog.GetCluster("demo")!,
            preparation,
            candidate,
            default
        );
        var service = new ClusterUpdateService(
            catalog,
            deployment,
            new ClusterGatewayClient(new HttpClient(new FailingGatewayHandler())),
            client,
            operations,
            NullLogger<ClusterUpdateService>.Instance,
            new ClusterBackupService(
                catalog,
                client,
                operations,
                null!,
                new WebServiceOptions { BackupDirectory = Path.Combine(root, "migration-backups") },
                null!,
                null!
            ) { BackupLeasePath = Lease }
        );
        handler.Revision = revision;
        // SE-2868: a mod or settings change is a routine deploy; the operator decides on the backup.
        var request = new ClusterUpdateRequest(Guid.NewGuid(), candidate, SkipBackup: true);
        await service.BeginAsync("demo", request, "skip", "test", default);
        var cluster = catalog.GetCluster("demo")!;
        Assert.True(cluster.Update!.SkipBackup);
        Assert.True(cluster.Update.BackupRequired);
        Assert.Equal(ClusterUpdatePhase.Stopping, cluster.Update.Phase);
        Assert.Equal(DedicatedServerGoalState.Off, cluster.GoalState);
        Assert.Empty(handler.Captures);
    }

    [Theory]
    [InlineData(
        """{"profileSettingsXml":"same","modFiles":{"b":"2","a":"1"},"pluginConfigurations":{}}""",
        false
    )]
    [InlineData("""{"profileSettingsXml":"new","modFiles":{"a":"1","b":"2"}}""", true)]
    [InlineData("""{"profileSettingsXml":"same","modFiles":{"a":"3","b":"2"}}""", true)]
    [InlineData("""{"profileSettingsXml":"same"}""", true)]
    public void ProfileMigrationChecksTheActiveSettingsAndModInventory(string spec, bool changed)
    {
        var active = new ClusterPreparationRequest(
            "old",
            """{"profileSettingsXml":"same","modFiles":{"a":"1","b":"2"}}""",
            "http://gateway.test",
            []
        );
        var staged = active with { InputsSha256 = "new", SpecificationJson = spec };
        var cluster = new ClusterDefinition
        {
            Preparation = staged,
            ActiveDeployment = new("active", [], DateTimeOffset.UtcNow)
            {
                Provenance = new(new(1, "1.0", "sha", "commit", "key"), "dependencies", active),
            },
        };
        var revision = ClusterDependencyService.DeploymentRevision(staged);
        Assert.Equal(
            changed,
            ClusterUpdatePreparationService.RequiresProfileMigration(cluster, revision)
        );
        Assert.True(
            ClusterUpdatePreparationService.RequiresProfileMigration(
                cluster,
                revision,
                includeUnchanged: true
            )
        );
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task UpdateOfAStoppedClusterLeavesItStoppedUntilStartedOnTheNewVersion(
        bool skipBackup,
        bool reuseSnapshot
    )
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        var operations = new ClusterOperationStore(Path.Combine(root, "update-operations"));
        var client = new ClusterHostClient(new HttpClient(handler));
        var deployment = new ClusterDeploymentService(catalog, client, operations);
        await deployment.ActivateAsync("demo", Request(), "initial", "test", default);
        // It ran, then stopped cleanly. No Gateway answers: nothing in the update may need the live cluster.
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.Off);
        var stopped = catalog.GetCluster("demo")!;
        await catalog.RecordShutdownProofAsync(
            stopped,
            new(
                stopped.GetLifecycleId(),
                DateTimeOffset.UtcNow,
                new GatewayStopFence(123, DateTimeOffset.UtcNow)
            ),
            default
        );
        var backups = new ClusterBackupService(
            catalog,
            client,
            operations,
            null!,
            new WebServiceOptions
            {
                BackupDirectory = Path.Combine(root, "stopped-update-backups"),
            },
            null!,
            null!
        ) { BackupLeasePath = Lease };
        var update = new ClusterUpdateService(
            catalog,
            deployment,
            new ClusterGatewayClient(new HttpClient(new FailingGatewayHandler())),
            client,
            operations,
            NullLogger<ClusterUpdateService>.Instance,
            backups
        );
        handler.Revision = "candidate";
        var id = Guid.NewGuid();
        if (reuseSnapshot)
        {
            await backups.CaptureCoreAsync(catalog.GetCluster("demo")!, new(id), default);
            Assert.Equal(2, handler.Captures.Count);
        }

        var request = new ClusterUpdateRequest(
            id,
            Next("revision", "candidate", 'a', 'b'),
            SkipBackup: skipBackup
        );
        await update.BeginAsync("demo", request, "begin", "test", default);
        Assert.Equal(skipBackup, catalog.GetCluster("demo")!.Update!.SkipBackup);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            update.BeginAsync(
                "demo",
                request with
                {
                    SkipBackup = !skipBackup,
                },
                "changed",
                "test",
                default
            )
        );
        for (int i = 0; i < 3; i++) await update.AdvanceAllAsync(default);

        var cluster = catalog.GetCluster("demo")!;
        Assert.Equal("candidate", cluster.ActiveDeployment!.Revision);
        Assert.Equal("revision", cluster.PreviousDeployment!.Revision);
        Assert.Equal(id, cluster.Update!.Id);
        Assert.Equal(ClusterUpdatePhase.Complete, cluster.Update!.Phase);
        Assert.Null(cluster.Update.LastError);
        Assert.Equal(skipBackup ? null : id, cluster.Update.Backup);
        if (skipBackup)
            Assert.Empty(handler.Captures);
        else
            Assert.NotEmpty(handler.Captures);
        Assert.Equal(DedicatedServerGoalState.Off, cluster.GoalState);
        Assert.True(cluster.IsProvenStopped(requireRun: true));
        Assert.Equal(0, handler.GatewayStops);

        // Starting it later is the operator's separate decision, and it starts the new deployment.
        var generation = cluster.Gateway!.StartGeneration;
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        cluster = catalog.GetCluster("demo")!;
        Assert.Equal(DedicatedServerGoalState.On, cluster.GoalState);
        Assert.Equal("candidate", cluster.ActiveDeployment!.Revision);
        Assert.NotEqual(generation, cluster.Gateway!.StartGeneration);
        Assert.False(cluster.Gateway.Recover);
    }

    // SE-2631: the stopped-fleet update activates a new host machine inventory, which activation alone refuses, and
    // detaches the host it removed once it is done.
    // SE-2648: only the World Authority's Host has its mod Storage, so an activation with several Hosts copies it to the
    // others while the cluster is stopped; a cluster whose World Authority never ran has none to copy.
    [Fact]
    public async Task ActivationCopiesTheWorldAuthoritysModStorageToTheOtherHosts()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential) { ModStorageHost = null };
        var deployment = new ClusterDeploymentService(catalog, new ClusterHostClient(new HttpClient(handler)),
            new ClusterOperationStore(Path.Combine(root, "mod-storage-operations")));
        await deployment.ActivateAsync("demo", Request(), "initial", "test", default);
        Assert.Empty(handler.ModStorageUploads);

        handler.ModStorageHost = "one";
        handler.Revision = "candidate";
        await deployment.ActivateCoreAsync(catalog.GetCluster("demo")!, Next("revision", "candidate", 'a', 'b'), default);
        var upload = Assert.Single(handler.ModStorageUploads);
        Assert.Equal("two", upload.Host);
        Assert.Equal("?sha256=" + new string('c', 64), upload.Query);
        Assert.Equal([4, 5, 6], upload.Archive);
    }

    [Fact]
    public async Task UpdateAddsAHostMachineAndDetachesTheOneItRemoves()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        var operations = new ClusterOperationStore(Path.Combine(root, "inventory-operations"));
        var client = new ClusterHostClient(new HttpClient(handler));
        var deployment = new ClusterDeploymentService(catalog, client, operations);
        await deployment.ActivateAsync("demo", Request(), "initial", "test", default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.Off);
        var stopped = catalog.GetCluster("demo")!;
        await catalog.RecordShutdownProofAsync(stopped, new(stopped.GetLifecycleId(), DateTimeOffset.UtcNow,
            new GatewayStopFence(123, DateTimeOffset.UtcNow)), default);
        handler.Revision = "candidate";
        handler.RequiredHosts = ["one", "three"];
        var candidate = new ClusterDeploymentRequest("revision", "candidate", [
            Next("revision", "candidate", 'a', 'b').Hosts[0],
            Host("three") with { Activation = Host("three").Activation with { BundleManifestSha256 = new string('b', 64) } }]);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            deployment.ActivateCoreAsync(catalog.GetCluster("demo")!, candidate, default, dryRun: true));
        Assert.Equal("Host inventory changes require explicit migration before deployment activation.", refused.Message);
        // A node still running on the host the update drops keeps the activation from going ahead (QuasarCluster
        // model, RegionLeaveStray): the dropped host's own offline preview refuses, as for a delete.
        handler.StrayHost = "two";
        var stray = await Assert.ThrowsAsync<ClusterHostException>(() =>
            deployment.ActivateCoreAsync(catalog.GetCluster("demo")!, candidate, default, dryRun: true, update: true));
        Assert.Equal("Node still running", stray.InnerException!.Message);
        Assert.Contains("two", handler.DeletePreviews);
        handler.StrayHost = null;

        var update = new ClusterUpdateService(catalog, deployment,
            new ClusterGatewayClient(new HttpClient(new FailingGatewayHandler())), client, operations,
            NullLogger<ClusterUpdateService>.Instance,
            new ClusterBackupService(catalog, client, operations, null!,
                new WebServiceOptions { BackupDirectory = Path.Combine(root, "inventory-backups") }, null!, null!) { BackupLeasePath = Lease });
        var id = Guid.NewGuid();
        await update.BeginAsync("demo", new(id, candidate), "begin", "test", default);
        for (int i = 0; i < 3; i++) await update.AdvanceAllAsync(default);

        var cluster = catalog.GetCluster("demo")!;
        Assert.Equal(ClusterUpdatePhase.Complete, cluster.Update!.Phase);
        Assert.Null(cluster.Update.LastError);
        Assert.Equal(["one", "three"], cluster.ActiveDeployment!.Hosts.Select(h => h.HostId).Order());
        Assert.Equal(["two"], handler.Detaches);
        // The previous installation ran on the old hosts; a rollback says so instead of failing on a missing host.
        var rollback = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            update.BeginAsync("demo", new(Guid.NewGuid(), Rollback: true), "rollback", "test", default));
        Assert.Equal("The previous installation ran on other host machines. Restore a backup from before the host change.", rollback.Message);
    }

    [Fact]
    public async Task UpdateCheckpointsSurviveRestartAndOnlyCompleteForExactReadyRevision()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        var operations = new ClusterOperationStore(Path.Combine(root, "update-operations"));
        var client = new ClusterHostClient(new HttpClient(handler));
        var deployment = new ClusterDeploymentService(catalog, client, operations);
        await deployment.ActivateAsync("demo", Request(), "initial", "test", default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        var gateway = new GatewayHandler();
        ClusterUpdateService UpdateService(ClusterCatalog c) => new(c, new ClusterDeploymentService(c, client, operations),
            new ClusterGatewayClient(new HttpClient(gateway)), client, operations, NullLogger<ClusterUpdateService>.Instance);
        var update = UpdateService(catalog);
        handler.Revision = "candidate";
        var candidate = new ClusterDeploymentRequest("revision", "candidate", Request().Hosts.Select(h => h with {
            Activation = h.Activation with { ExpectedBundleManifestSha256 = h.Activation.BundleManifestSha256,
                BundleManifestSha256 = new string('b', 64) } }).ToArray());
        var request = new ClusterUpdateRequest(Guid.NewGuid(), candidate);
        handler.Revision = "wrong-preview";
        await Assert.ThrowsAsync<InvalidDataException>(() => update.BeginAsync("demo", request, "bad-preview", "test", default));
        Assert.Equal(DedicatedServerGoalState.On, catalog.GetCluster("demo")!.GoalState);
        Assert.Null(catalog.GetCluster("demo")!.Update);
        handler.Revision = "candidate";
        await update.BeginAsync("demo", request, "begin", "test", default);
        Assert.Equal(DedicatedServerGoalState.Off, catalog.GetCluster("demo")!.GoalState);
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On));
        await update.AdvanceAllAsync(default);
        Assert.Equal(ClusterUpdatePhase.Stopping, catalog.GetCluster("demo")!.Update!.Phase);
        // A file-watcher reload reconstructs arrays inside the workflow. CAS compares
        // durable content, not those arrays' object identities.
        var reloaded = JsonSerializer.Deserialize<ClusterDefinition>(JsonSerializer.Serialize(catalog.GetCluster("demo"), Json), Json)!;
        await catalog.RecordUpdateAsync(reloaded, reloaded.Update!, default);
        var changed = reloaded.Clone();
        changed.Update = changed.Update! with { Deployment = candidate with { Revision = "different" } };
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.RecordUpdateAsync(changed, changed.Update, default));
        var stopped = catalog.GetCluster("demo")!;
        await catalog.RecordShutdownProofAsync(stopped, new(stopped.GetLifecycleId(), DateTimeOffset.UtcNow,
            new GatewayStopFence(123, DateTimeOffset.UtcNow)), default);
        await update.AdvanceAllAsync(default);
        Assert.Equal(ClusterUpdatePhase.Activating, catalog.GetCluster("demo")!.Update!.Phase);
        handler.FailSecond = true;
        await update.AdvanceAllAsync(default);
        Assert.NotNull(catalog.GetCluster("demo")!.PendingDeploymentHash);
        using var recovered = Catalog();
        update = UpdateService(recovered);
        handler.FailSecond = false;
        await update.AdvanceAllAsync(default);
        Assert.Equal(ClusterUpdatePhase.Starting, recovered.GetCluster("demo")!.Update!.Phase);
        Assert.Equal("revision", recovered.GetCluster("demo")!.PreviousDeployment!.Revision);
        gateway.Offline = true;
        await update.AdvanceAllAsync(default);
        var starting = recovered.GetCluster("demo")!;
        Assert.Equal(ClusterUpdatePhase.Starting, starting.Update!.Phase);
        Assert.Null(starting.Update.LastError);
        Assert.Equal(DedicatedServerGoalState.On, starting.GoalState);
        await recovered.RecordUpdateAsync(starting, starting.Update with {
            PhaseStartedAt = DateTimeOffset.UtcNow - ClusterUpdateService.StartingDeadline
        }, default);
        await update.AdvanceAllAsync(default);
        Assert.Contains("Still waiting for the updated Gateway", recovered.GetCluster("demo")!.Update!.LastError);
        gateway.Offline = false;
        await update.AdvanceAllAsync(default);
        Assert.Equal(ClusterUpdatePhase.Starting, recovered.GetCluster("demo")!.Update!.Phase);
        gateway.Ready = true;
        await update.AdvanceAllAsync(default);
        Assert.Equal(ClusterUpdatePhase.Complete, recovered.GetCluster("demo")!.Update!.Phase);
        Assert.Equal("candidate", recovered.GetCluster("demo")!.ActiveDeployment!.Revision);
        handler.Revision = "revision";
        await update.BeginAsync("demo", new(Guid.NewGuid(), Rollback: true), "rollback", "test", default);
        stopped = recovered.GetCluster("demo")!;
        await recovered.RecordShutdownProofAsync(stopped, new(stopped.GetLifecycleId(), DateTimeOffset.UtcNow,
            new GatewayStopFence(456, DateTimeOffset.UtcNow)), default);
        await update.AdvanceAllAsync(default);
        await update.AdvanceAllAsync(default);
        Assert.Equal("revision", recovered.GetCluster("demo")!.ActiveDeployment!.Revision);
        Assert.Equal("candidate", recovered.GetCluster("demo")!.PreviousDeployment!.Revision);
        gateway.Revision = "revision";
        await update.AdvanceAllAsync(default);
        Assert.Equal(ClusterUpdatePhase.Complete, recovered.GetCluster("demo")!.Update!.Phase);
    }

    [Fact]
    public async Task StuckUpdateReportsItsDeadlineAndCanBeAbandonedUnlessHostsAreHalfActivated()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        var operations = new ClusterOperationStore(Path.Combine(root, "abandon-operations"));
        var client = new ClusterHostClient(new HttpClient(handler));
        await new ClusterDeploymentService(catalog, client, operations).ActivateAsync("demo", Request(), "initial", "test", default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        var update = new ClusterUpdateService(catalog, new ClusterDeploymentService(catalog, client, operations),
            new ClusterGatewayClient(new HttpClient(new GatewayHandler())), client, operations, NullLogger<ClusterUpdateService>.Instance);
        handler.Revision = "candidate";
        var candidate = new ClusterDeploymentRequest("revision", "candidate", Request().Hosts.Select(h => h with {
            Activation = h.Activation with { ExpectedBundleManifestSha256 = h.Activation.BundleManifestSha256,
                BundleManifestSha256 = new string('b', 64) } }).ToArray());
        await update.BeginAsync("demo", new(Guid.NewGuid(), candidate), "begin", "test", default);

        // The clean shutdown never arrives: past the deadline the reason is recorded once.
        await update.AdvanceAllAsync(default);
        Assert.Null(catalog.GetCluster("demo")!.Update!.LastError);
        var waiting = catalog.GetCluster("demo")!;
        await catalog.RecordUpdateAsync(waiting, waiting.Update! with { StartedAt = DateTimeOffset.UtcNow - ClusterUpdateService.StoppingDeadline - TimeSpan.FromSeconds(1) }, default);
        await update.AdvanceAllAsync(default);
        Assert.Contains("abandon the update", catalog.GetCluster("demo")!.Update!.LastError);
        Assert.Equal(ClusterUpdatePhase.Stopping, catalog.GetCluster("demo")!.Update!.Phase);
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On));

        var abandoned = await update.AbandonAsync("demo", "abandon", "operator", default);

        Assert.Equal(ClusterOperationState.Succeeded, abandoned.State);
        var cluster = catalog.GetCluster("demo")!;
        Assert.Equal(ClusterUpdatePhase.Complete, cluster.Update!.Phase);
        Assert.StartsWith("Abandoned by operator while Stopping", cluster.Update.LastError);
        Assert.Equal("revision", cluster.ActiveDeployment!.Revision);
        Assert.Equal(DedicatedServerGoalState.Off, cluster.GoalState);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On); // the lifecycle tools are unlocked again
        await update.AdvanceAllAsync(default);
        Assert.Equal(ClusterUpdatePhase.Complete, catalog.GetCluster("demo")!.Update!.Phase);

        // A half-activated fleet must be settled by the deployment's own resume or recovery.
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.Off);
        await Assert.ThrowsAsync<InvalidOperationException>(() => update.BeginAsync("demo",
            new(Guid.NewGuid(), candidate), "missing-clean-shutdown", "test", default));
        var clean = catalog.GetCluster("demo")!;
        await catalog.RecordShutdownProofAsync(clean, new(clean.GetLifecycleId(), DateTimeOffset.UtcNow,
            new GatewayStopFence(122, DateTimeOffset.UtcNow)), default);
        await update.BeginAsync("demo", new(Guid.NewGuid(), candidate), "begin-2", "test", default);
        var stopped = catalog.GetCluster("demo")!;
        await catalog.RecordShutdownProofAsync(stopped, new(stopped.GetLifecycleId(), DateTimeOffset.UtcNow,
            new GatewayStopFence(123, DateTimeOffset.UtcNow)), default);
        await update.AdvanceAllAsync(default);
        handler.FailSecond = true;
        await update.AdvanceAllAsync(default);
        Assert.NotNull(catalog.GetCluster("demo")!.PendingDeploymentHash);
        await Assert.ThrowsAsync<InvalidOperationException>(() => update.AbandonAsync("demo", "abandon-2", "operator", default));
        Assert.Equal(ClusterUpdatePhase.Activating, catalog.GetCluster("demo")!.Update!.Phase);
    }

    [Fact]
    public async Task UpdateDespiteADirtyShutdownFencesTheStopBacksUpAndStartsARecoveryUpdate()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        var operations = new ClusterOperationStore(Path.Combine(root, "dirty-update-operations"));
        var client = new ClusterHostClient(new HttpClient(handler));
        await new ClusterDeploymentService(catalog, client, operations).ActivateAsync("demo", Request(), "initial", "test", default);
        // It ran and stopped dirty: no clean shutdown proof, the Gateway still runs, Down.
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.Off);
        Assert.False(catalog.GetCluster("demo")!.IsProvenStopped());
        handler.StartGeneration = catalog.GetCluster("demo")!.Gateway!.StartGeneration!.Value;
        handler.Recovery = true;
        var backups = new ClusterBackupService(catalog, client, operations, null!,
            new WebServiceOptions { BackupDirectory = Path.Combine(root, "dirty-update-backups") }, null!, null!) { BackupLeasePath = Lease };
        var gateway = new DirtyGatewayHandler(["partition:836", "node:local-node-0"]);
        var update = new ClusterUpdateService(catalog, new ClusterDeploymentService(catalog, client, operations),
            new ClusterGatewayClient(new HttpClient(gateway)), client, operations, NullLogger<ClusterUpdateService>.Instance, backups);
        handler.Revision = "candidate";
        var candidate = Next("revision", "candidate", 'a', 'b');
        string[] shown = await update.GetRecordedDirtyShutdownAsync("demo", default);
        Assert.Equal(["node:local-node-0", "partition:836"], shown);

        var plain = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            update.BeginAsync("demo", new(Guid.NewGuid(), candidate), "plain", "test", default));
        Assert.Contains("update it despite the recorded dirty shutdown", plain.Message);
        var skip = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            update.BeginAsync(
                "demo",
                new(Guid.NewGuid(), candidate, AcceptDirtyShutdown: shown, SkipBackup: true),
                "skip",
                "test",
                default
            )
        );
        Assert.Contains("requires a backup", skip.Message);
        var stale = await Assert.ThrowsAsync<InvalidOperationException>(() => update.BeginAsync("demo",
            new(Guid.NewGuid(), candidate, AcceptDirtyShutdown: ["node:local-node-0"]), "stale", "test", default));
        Assert.Contains("It now lists: node:local-node-0, partition:836.", stale.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => update.BeginAsync("demo",
            new(Guid.NewGuid(), Rollback: true, AcceptDirtyShutdown: shown), "rollback", "test", default));
        // The candidate's release must accept a recovery start with a new revision; without a known package it is refused.
        var release = await Assert.ThrowsAsync<InvalidOperationException>(() => update.BeginAsync("demo",
            new(Guid.NewGuid(), candidate, AcceptDirtyShutdown: shown), "release", "test", default));
        Assert.Contains("prepared from the selected cluster release", release.Message);
        Assert.Null(catalog.GetCluster("demo")!.Update);

        update.RequireRecoveryUpdateAsync = (_, _, _) => Task.CompletedTask;
        var id = Guid.NewGuid();
        await update.BeginAsync("demo", new(id, candidate, AcceptDirtyShutdown: ["partition:836", "node:local-node-0"]), "begin", "test", default);
        Assert.Equal(shown, catalog.GetCluster("demo")!.Update!.DirtyShutdown);

        // Stopping: the fenced stop is checkpointed, so a retry after a later failure does not stop again.
        handler.Revision = "revision";
        await update.AdvanceAllAsync(default);
        var cluster = catalog.GetCluster("demo")!;
        Assert.Equal(ClusterUpdatePhase.Stopping, cluster.Update!.Phase);
        Assert.True(cluster.Update.FencedStop);
        Assert.Equal(1, handler.GatewayStops);
        Assert.NotNull(cluster.Update.LastError);
        handler.Revision = "candidate";
        await update.AdvanceAllAsync(default);
        cluster = catalog.GetCluster("demo")!;
        Assert.Equal(ClusterUpdatePhase.Activating, cluster.Update!.Phase);
        Assert.Equal(1, handler.GatewayStops);
        Assert.Equal(id, cluster.Update.Backup);
        Assert.Equal(CometWorks.ClusterGateway.AdminContract.V1.ExportConsistency.CrashConsistent,
            Assert.Single(backups.List("demo")).Consistency);

        // Activating: the new deployment's first start is a recovery start that may change the revision.
        await update.AdvanceAllAsync(default);
        cluster = catalog.GetCluster("demo")!;
        Assert.Equal(ClusterUpdatePhase.Starting, cluster.Update!.Phase);
        Assert.Equal("candidate", cluster.ActiveDeployment!.Revision);
        Assert.Equal(DedicatedServerGoalState.On, cluster.GoalState);
        Assert.True(cluster.Gateway!.Recover && cluster.Gateway.RecoveryUpdate);

        // An ordinary start later clears both flags.
        await update.AbandonAsync("demo", "abandon", "test", default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.Off);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        Assert.False(catalog.GetCluster("demo")!.Gateway!.Recover || catalog.GetCluster("demo")!.Gateway!.RecoveryUpdate);
    }

    // A stopped Gateway, Down, whose last shutdown's CleanShutdown snapshot lists dirty state.
    private sealed class DirtyGatewayHandler(string[] dirty) : HttpMessageHandler
    {
        private readonly DateTimeOffset shutdown = DateTimeOffset.UtcNow;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            object data = request.RequestUri!.AbsolutePath.EndsWith("/snapshots")
                ? new[] { new CometWorks.ClusterGateway.AdminContract.V1.SnapshotSummary("s1",
                    CometWorks.ClusterGateway.AdminContract.V1.AdminSnapshotKind.CleanShutdown, shutdown.UtcTicks, 3, true, 0, dirty) }
                : new CometWorks.ClusterGateway.AdminContract.V1.ClusterStatus("demo", "world",
                    CometWorks.ClusterGateway.AdminContract.V1.ClusterPhase.Down, CometWorks.ClusterGateway.AdminContract.V1.StartupKind.Warm,
                    shutdown, shutdown, false, false, [], new(0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0), new(null, 0, 0, default), [], [], false,
                    CometWorks.ClusterGateway.AdminContract.V1.AdminHealth.Healthy, [], DateTimeOffset.UtcNow, "revision", false);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(
                new CometWorks.ClusterGateway.AdminContract.V1.AdminEnvelope<object>(1, DateTimeOffset.UtcNow, data)) };
            response.Headers.Add("X-Cluster-Gateway-Protocol", "1");
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task FailedUpdateKeepsThePreviousVersionOrNamesItsBackup()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        var operations = new ClusterOperationStore(Path.Combine(root, "timeout-operations"));
        var client = new ClusterHostClient(new HttpClient(handler));
        await new ClusterDeploymentService(catalog, client, operations).ActivateAsync("demo", Request(), "initial", "test", default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        var backups = new ClusterBackupService(catalog, client, operations, null!,
            new WebServiceOptions { BackupDirectory = Path.Combine(root, "update-backups") }, null!, null!) { BackupLeasePath = Lease };
        var update = new ClusterUpdateService(catalog, new ClusterDeploymentService(catalog, client, operations),
            new ClusterGatewayClient(new HttpClient(new GatewayHandler())), client, operations, NullLogger<ClusterUpdateService>.Instance, backups);
        handler.Revision = "candidate";
        var candidate = new ClusterDeploymentRequest("revision", "candidate", Request().Hosts.Select(h => h with {
            Activation = h.Activation with { ExpectedBundleManifestSha256 = h.Activation.BundleManifestSha256,
                BundleManifestSha256 = new string('b', 64) } }).ToArray());
        async Task Backdate(TimeSpan age)
        {
            var current = catalog.GetCluster("demo")!;
            var past = DateTimeOffset.UtcNow - age - TimeSpan.FromSeconds(1);
            await catalog.RecordUpdateAsync(current, current.Update! with { StartedAt = past, PhaseStartedAt = past }, default);
        }
        async Task ProveCleanShutdown(int pid)
        {
            var stopped = catalog.GetCluster("demo")!;
            await catalog.RecordShutdownProofAsync(stopped, new(stopped.GetLifecycleId(), DateTimeOffset.UtcNow,
                new GatewayStopFence(pid, DateTimeOffset.UtcNow)), default);
        }

        // Stopping never finishes while the old Gateway still runs: the previous version carries on.
        await update.BeginAsync("demo", new(Guid.NewGuid(), candidate), "begin-1", "test", default);
        Assert.Equal(DedicatedServerGoalState.Off, catalog.GetCluster("demo")!.GoalState);
        await Backdate(ClusterUpdateService.StoppingTimeout);
        handler.Recovery = true; // Host reports the Gateway running
        await update.AdvanceAllAsync(default);
        handler.Recovery = false;
        var cluster = catalog.GetCluster("demo")!;
        Assert.Equal(ClusterUpdatePhase.Complete, cluster.Update!.Phase);
        Assert.StartsWith("Update failed after 60 minutes in Stopping: still waiting for a verified clean shutdown (if it ended dirty, abandon this update", cluster.Update.LastError);
        Assert.EndsWith("stays on its current deployment and its goal is On again.", cluster.Update.LastError);
        Assert.Equal("revision", cluster.ActiveDeployment!.Revision);
        Assert.Equal(DedicatedServerGoalState.On, cluster.GoalState);

        // The same, but the Gateway is gone without clean proof: it must not start unverified.
        await update.BeginAsync("demo", new(Guid.NewGuid(), candidate), "begin-2", "test", default);
        await Backdate(ClusterUpdateService.StoppingTimeout);
        await update.AdvanceAllAsync(default);
        cluster = catalog.GetCluster("demo")!;
        Assert.Equal(ClusterUpdatePhase.Complete, cluster.Update!.Phase);
        Assert.EndsWith("stays stopped: its Gateway has no clean shutdown proof; recover it in Maintenance → Recovery.", cluster.Update.LastError);
        Assert.Equal(DedicatedServerGoalState.Off, cluster.GoalState);

        // Activating: every Host refuses before anything was applied; a cluster stopped before the update stays stopped.
        await ProveCleanShutdown(121);
        await update.BeginAsync("demo", new(Guid.NewGuid(), candidate), "begin-3", "test", default);
        await update.AdvanceAllAsync(default);
        Assert.Equal(ClusterUpdatePhase.Activating, catalog.GetCluster("demo")!.Update!.Phase);
        handler.Deletion = "host-offline";
        await update.AdvanceAllAsync(default);
        Assert.Equal(ClusterUpdatePhase.Activating, catalog.GetCluster("demo")!.Update!.Phase);
        Assert.Null(catalog.GetCluster("demo")!.PendingDeploymentHash);
        await Backdate(ClusterUpdateService.ActivatingTimeout);
        await update.AdvanceAllAsync(default);
        handler.Deletion = null;
        cluster = catalog.GetCluster("demo")!;
        Assert.Equal(ClusterUpdatePhase.Complete, cluster.Update!.Phase);
        Assert.StartsWith("Update failed after 30 minutes in Activating: Cannot reach the Host executor", cluster.Update.LastError);
        Assert.EndsWith("stays stopped: it was stopped before the update.", cluster.Update.LastError);
        Assert.Equal("revision", cluster.ActiveDeployment!.Revision);
        Assert.Equal(DedicatedServerGoalState.Off, cluster.GoalState);

        // Activating, half applied for a while: resuming still works (the revert after its timeout is tested separately).
        // The cluster runs before this update, so it starts again afterwards.
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        var id = Guid.NewGuid();
        await update.BeginAsync("demo", new(id, candidate), "begin-4", "test", default);
        await ProveCleanShutdown(122);
        await update.AdvanceAllAsync(default);
        Assert.Equal(id, catalog.GetCluster("demo")!.Update!.Backup);
        Assert.Single(backups.List("demo"), b => b.SnapshotId == id);
        handler.FailSecond = true;
        await update.AdvanceAllAsync(default);
        Assert.NotNull(catalog.GetCluster("demo")!.PendingDeploymentHash);
        await update.AdvanceAllAsync(default);
        Assert.Equal(ClusterUpdatePhase.Activating, catalog.GetCluster("demo")!.Update!.Phase);
        handler.FailSecond = false;
        await update.AdvanceAllAsync(default);
        Assert.Equal(ClusterUpdatePhase.Starting, catalog.GetCluster("demo")!.Update!.Phase);

        // Starting: the new deployment never serves, so the update reverts from its pre-update backup.
        await update.AdvanceAllAsync(default);
        Assert.Equal(ClusterUpdatePhase.Starting, catalog.GetCluster("demo")!.Update!.Phase);
        await Backdate(ClusterUpdateService.StartingTimeout);
        await update.AdvanceAllAsync(default);
        cluster = catalog.GetCluster("demo")!;
        Assert.Equal(ClusterUpdatePhase.Reverting, cluster.Update!.Phase);
        Assert.StartsWith(
            "Update failed after 60 minutes in Starting: still waiting for the Gateway",
            cluster.Update.Failure
        );
        Assert.EndsWith(
            $"Reverting to the previous version and world from backup {id:D}.",
            cluster.Update.LastError
        );
        Assert.Equal(DedicatedServerGoalState.Off, cluster.GoalState);

        // A revert that cannot even stop the failed deployment gives up and names the backup.
        await Backdate(ClusterUpdateService.RevertingTimeout);
        await update.AdvanceAllAsync(default);
        cluster = catalog.GetCluster("demo")!;
        Assert.Equal(ClusterUpdatePhase.Complete, cluster.Update!.Phase);
        Assert.StartsWith("Update failed after 60 minutes in Starting", cluster.Update.LastError);
        Assert.Contains("The revert did not finish within 3 hours", cluster.Update.LastError);
        Assert.EndsWith($"restore backup {id:D} in Maintenance.", cluster.Update.LastError);
        Assert.Equal("candidate", cluster.ActiveDeployment!.Revision);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On); // the lifecycle tools are unlocked again
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedStartRevertsFromThePreUpdateBackupAndStartsThePreviousVersion(bool gatewayDown)
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        var operations = new ClusterOperationStore(Path.Combine(root, "revert-operations"));
        var client = new ClusterHostClient(new HttpClient(handler));
        var deployments = new ClusterDeploymentService(catalog, client, operations);
        await deployments.ActivateAsync("demo", Request(), "initial", "test", default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        var backups = new ClusterBackupService(
            catalog,
            client,
            operations,
            null!,
            new WebServiceOptions { BackupDirectory = Path.Combine(root, "revert-backups") },
            null!,
            null!
        ) { BackupLeasePath = Lease };
        var gateway = new GatewayHandler();
        var update = new ClusterUpdateService(
            catalog,
            deployments,
            new ClusterGatewayClient(new HttpClient(gateway)),
            client,
            operations,
            NullLogger<ClusterUpdateService>.Instance,
            backups
        );
        handler.Revision = "candidate";
        var candidate = new ClusterDeploymentRequest(
            "revision",
            "candidate",
            Request()
                .Hosts.Select(h =>
                    h with
                    {
                        Activation = h.Activation with
                        {
                            ExpectedBundleManifestSha256 = h.Activation.BundleManifestSha256,
                            BundleManifestSha256 = new string('b', 64),
                        },
                    }
                )
                .ToArray()
        );
        // The restore path itself (fresh preparation, snapshot restore) is the operator's; here it re-activates
        // a restored revision so the update's own steps can be checked end to end.
        int prepared = 0;
        update.PrepareRevertAsync = (cluster, workflow, token) =>
        {
            prepared++;
            return Task.FromResult(
                new ClusterRestoreRequest(
                    workflow.Backup!.Value,
                    workflow.RevertRestoreId!.Value,
                    new(
                        "candidate",
                        "restored",
                        candidate
                            .Hosts.Select(h =>
                                h with
                                {
                                    Activation = h.Activation with
                                    {
                                        ExpectedBundleManifestSha256 =
                                            h.Activation.BundleManifestSha256,
                                        BundleManifestSha256 = new string('c', 64),
                                    },
                                }
                            )
                            .ToArray()
                    )
                )
            );
        };
        update.ApplyRevertAsync = async (cluster, workflow, token) =>
        {
            handler.Recovery = false;
            handler.GatewayStopped = true;
            handler.Revision = "restored";
            await deployments.ActivateCoreAsync(
                cluster,
                workflow.Revert!.Deployment,
                token,
                restore: true,
                update: true
            );
        };

        var id = Guid.NewGuid();
        await update.BeginAsync("demo", new(id, candidate), "begin", "test", default);
        var stopped = catalog.GetCluster("demo")!;
        await catalog.RecordShutdownProofAsync(
            stopped,
            new(
                stopped.GetLifecycleId(),
                DateTimeOffset.UtcNow,
                new GatewayStopFence(123, DateTimeOffset.UtcNow)
            ),
            default
        );
        await update.AdvanceAllAsync(default);
        await update.AdvanceAllAsync(default);
        var cluster = catalog.GetCluster("demo")!;
        Assert.Equal(ClusterUpdatePhase.Starting, cluster.Update!.Phase);
        Assert.Equal(id, cluster.Update.Backup);
        async Task Backdate(TimeSpan age)
        {
            var current = catalog.GetCluster("demo")!;
            await catalog.RecordUpdateAsync(
                current,
                current.Update! with
                {
                    PhaseStartedAt = DateTimeOffset.UtcNow - age - TimeSpan.FromSeconds(1),
                },
                default
            );
        }
        await Backdate(ClusterUpdateService.StartingTimeout);
        await update.AdvanceAllAsync(default);
        Assert.Equal(ClusterUpdatePhase.Reverting, catalog.GetCluster("demo")!.Update!.Phase);

        // First the reconciler gets its chance to stop the failed deployment cleanly.
        await update.AdvanceAllAsync(default);
        Assert.Equal(0, prepared);
        Assert.Equal(0, handler.GatewayStops);

        // Then a fenced stop: the Gateway runs the generation the update started, and every node is down.
        // A Gateway already Down, as after a start where no node ever ran, won't get cleaner, so it needs no grace.
        if (gatewayDown) gateway.Phase = ClusterPhase.Down;
        else await Backdate(ClusterUpdateService.RevertStopGrace);
        handler.Recovery = true;
        handler.StartGeneration = catalog.GetCluster("demo")!.Gateway!.StartGeneration!.Value;
        await update.AdvanceAllAsync(default);
        Assert.Equal(1, handler.GatewayStops);
        Assert.Equal(1, prepared);
        cluster = catalog.GetCluster("demo")!;
        Assert.Equal(ClusterUpdatePhase.Reverting, cluster.Update!.Phase);
        Assert.Equal("restored", cluster.ActiveDeployment!.Revision);
        Assert.Equal(DedicatedServerGoalState.On, cluster.GoalState);
        Assert.EndsWith(
            $"Reverted to the previous version and world from backup {id:D}. Starting it again.",
            cluster.Update.LastError
        );

        await update.AdvanceAllAsync(default);
        Assert.Equal(ClusterUpdatePhase.Reverting, catalog.GetCluster("demo")!.Update!.Phase);
        gateway.Phase = ClusterPhase.Serving;
        gateway.Revision = "restored";
        gateway.Ready = true;
        await update.AdvanceAllAsync(default);
        cluster = catalog.GetCluster("demo")!;
        Assert.Equal(ClusterUpdatePhase.Complete, cluster.Update!.Phase);
        Assert.Equal(
            $"{cluster.Update.Failure} Reverted to the previous version and world from backup {id:D}.",
            cluster.Update.LastError
        );
        Assert.Equal(1, prepared);
    }

    [Fact]
    public async Task HalfAppliedActivationRevertsFromThePreUpdateBackup()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        var operations = new ClusterOperationStore(Path.Combine(root, "half-operations"));
        var client = new ClusterHostClient(new HttpClient(handler));
        var deployments = new ClusterDeploymentService(catalog, client, operations);
        await deployments.ActivateAsync("demo", Request(), "initial", "test", default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        var backups = new ClusterBackupService(
            catalog,
            client,
            operations,
            null!,
            new WebServiceOptions { BackupDirectory = Path.Combine(root, "half-backups") },
            null!,
            null!
        ) { BackupLeasePath = Lease };
        var gateway = new GatewayHandler();
        var update = new ClusterUpdateService(
            catalog,
            deployments,
            new ClusterGatewayClient(new HttpClient(gateway)),
            client,
            operations,
            NullLogger<ClusterUpdateService>.Instance,
            backups
        );
        string previous = Request().Hosts[0].Activation.BundleManifestSha256;
        handler.Revision = "candidate";
        var candidate = new ClusterDeploymentRequest(
            "revision",
            "candidate",
            Request()
                .Hosts.Select(h =>
                    h with
                    {
                        Activation = h.Activation with
                        {
                            ExpectedBundleManifestSha256 = h.Activation.BundleManifestSha256,
                            BundleManifestSha256 = new string('b', 64),
                        },
                    }
                )
                .ToArray()
        );
        // As a fresh preparation would: every Host is expected to run the recorded (previous) deployment.
        update.PrepareRevertAsync = (cluster, workflow, token) =>
            Task.FromResult(
                new ClusterRestoreRequest(
                    workflow.Backup!.Value,
                    workflow.RevertRestoreId!.Value,
                    new(
                        "revision",
                        "restored",
                        Request()
                            .Hosts.Select(h =>
                                h with
                                {
                                    Activation = h.Activation with
                                    {
                                        ExpectedBundleManifestSha256 = previous,
                                        BundleManifestSha256 = new string('c', 64),
                                    },
                                }
                            )
                            .ToArray()
                    )
                )
            );
        update.ApplyRevertAsync = async (cluster, workflow, token) =>
        {
            handler.GatewayStopped = true;
            handler.Revision = "restored";
            await deployments.ActivateCoreAsync(
                cluster,
                workflow.Revert!.Deployment,
                token,
                restore: true,
                update: true,
                supersede: true
            );
        };

        var id = Guid.NewGuid();
        await update.BeginAsync("demo", new(id, candidate), "begin", "test", default);
        var stopped = catalog.GetCluster("demo")!;
        await catalog.RecordShutdownProofAsync(
            stopped,
            new(
                stopped.GetLifecycleId(),
                DateTimeOffset.UtcNow,
                new GatewayStopFence(123, DateTimeOffset.UtcNow)
            ),
            default
        );
        await update.AdvanceAllAsync(default);
        handler.FailSecond = true; // Host one switches to the new bundle, Host two never does
        await update.AdvanceAllAsync(default);
        var cluster = catalog.GetCluster("demo")!;
        Assert.NotNull(cluster.PendingDeploymentHash);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            update.AbandonAsync("demo", "abandon", "operator", default)
        );

        var current = catalog.GetCluster("demo")!;
        await catalog.RecordUpdateAsync(
            current,
            current.Update! with
            {
                PhaseStartedAt =
                    DateTimeOffset.UtcNow
                    - ClusterUpdateService.ActivatingTimeout
                    - TimeSpan.FromSeconds(1),
            },
            default
        );
        await update.AdvanceAllAsync(default);
        cluster = catalog.GetCluster("demo")!;
        Assert.Equal(ClusterUpdatePhase.Reverting, cluster.Update!.Phase);
        Assert.StartsWith("Update failed after 30 minutes in Activating", cluster.Update.Failure);

        // No process ran, so the clean proof still holds and no stop is needed. Each Host is restored from the bundle it runs.
        handler.FailSecond = false;
        await update.AdvanceAllAsync(default);
        cluster = catalog.GetCluster("demo")!;
        Assert.Equal(0, handler.GatewayStops);
        var expected = cluster.Update!.Revert!.Deployment.Hosts.ToDictionary(
            h => h.HostId,
            h => h.Activation.ExpectedBundleManifestSha256
        );
        Assert.Equal(new string('b', 64), expected["one"]);
        Assert.Equal(previous, expected["two"]);
        Assert.Null(cluster.PendingDeploymentHash);
        Assert.Equal("restored", cluster.ActiveDeployment!.Revision);
        Assert.Equal(DedicatedServerGoalState.On, cluster.GoalState);

        gateway.Revision = "restored";
        gateway.Ready = true;
        await update.AdvanceAllAsync(default);
        cluster = catalog.GetCluster("demo")!;
        Assert.Equal(ClusterUpdatePhase.Complete, cluster.Update!.Phase);
        Assert.EndsWith(
            $"Reverted to the previous version and world from backup {id:D}.",
            cluster.Update.LastError
        );
    }

    // The cluster runs a release with partitions and the update's release runs units only.
    private async Task<(ClusterUpdateService Update, Handler Handler, ClusterDeploymentRequest Candidate)> UnitsUpdate(
        ClusterCatalog catalog, bool hostConverts = true, (bool?, bool?)? releases = null, bool severalHosts = false)
    {
        var handler = new Handler(credential) { UnitConversion = hostConverts };
        if (!severalHosts) handler.RequiredHosts = ["one"];
        var operations = new ClusterOperationStore(Path.Combine(root, "units-operations"));
        var client = new ClusterHostClient(new HttpClient(handler));
        var deployments = new ClusterDeploymentService(catalog, client, operations);
        ClusterDeploymentRequest Hosts(ClusterDeploymentRequest all) => severalHosts ? all : all with { Hosts = [all.Hosts[0]] };
        await deployments.ActivateAsync("demo", Hosts(Request()), "initial", "test", default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        var backups = new ClusterBackupService(catalog, client, operations, null!,
            new WebServiceOptions { BackupDirectory = Path.Combine(root, "units-backups") }, null!, null!)
        { BackupLeasePath = Lease };
        var update = new ClusterUpdateService(catalog, deployments, new ClusterGatewayClient(new HttpClient(new GatewayHandler())),
            client, operations, NullLogger<ClusterUpdateService>.Instance, backups)
        { UnitsReleasesAsync = (_, _, _) => Task.FromResult(releases ?? (false, true)) };
        handler.Revision = "candidate";
        return (update, handler, Hosts(Next("revision", "candidate", 'a', 'b')));
    }

    private async Task StopAndAdvanceToActivation(ClusterCatalog catalog, ClusterUpdateService update, Handler handler)
    {
        var stopped = catalog.GetCluster("demo")!;
        var fence = new GatewayStopFence(123, DateTimeOffset.UtcNow);
        await catalog.RecordShutdownProofAsync(stopped, new(stopped.GetLifecycleId(), DateTimeOffset.UtcNow, fence), default);
        var gateway = stopped.Gateway!;
        handler.GatewayView = new("demo", GatewayGoal.Off, GatewayObservedState.Missing, gateway.BundleManifestSha256,
            gateway.ConfigRevision, gateway.Ports, gateway.RunRoot, null, null, null, fence, gateway.StartGeneration);
        await update.AdvanceAllAsync(default);
        await update.AdvanceAllAsync(default);
    }

    [Fact]
    public async Task UpdateToAUnitsReleaseConvertsTheWorldBeforeAnyHostSwitches()
    {
        using var catalog = Catalog();
        var (update, handler, candidate) = await UnitsUpdate(catalog);
        await update.BeginAsync("demo", new(Guid.NewGuid(), candidate), "begin", "test", default);
        int applied = handler.Applied.Count;

        await StopAndAdvanceToActivation(catalog, update, handler);

        var cluster = catalog.GetCluster("demo")!;
        Assert.Equal(["one"], handler.Conversions);
        Assert.Equal(applied + 1, handler.Applied.Count);
        Assert.NotNull(cluster.Update!.Backup);
        Assert.Equal("World converted to units: 3 units, 4 grids.", cluster.Update.WorldConversion);
    }

    [Fact]
    public async Task ARefusedWorldConversionKeepsTheClusterOnItsRelease()
    {
        using var catalog = Catalog();
        var (update, handler, candidate) = await UnitsUpdate(catalog);
        handler.ConversionRefusal = "The new deployment lacks mods the world uses.";
        await update.BeginAsync("demo", new(Guid.NewGuid(), candidate), "begin", "test", default);
        int applied = handler.Applied.Count;

        await StopAndAdvanceToActivation(catalog, update, handler);

        var cluster = catalog.GetCluster("demo")!;
        Assert.Equal(applied, handler.Applied.Count);
        Assert.Equal("revision", cluster.ActiveDeployment!.Revision);
        Assert.Equal(DedicatedServerGoalState.On, cluster.GoalState);
        Assert.Contains("lacks mods the world uses", cluster.Update!.LastError);
        Assert.Contains("Nothing was activated", cluster.Update.LastError);
    }

    [Fact]
    public async Task AConversionThatFailsDuringTheActivationRevertsAtOnce()
    {
        using var catalog = Catalog();
        var (update, handler, candidate) = await UnitsUpdate(catalog);
        await update.BeginAsync("demo", new(Guid.NewGuid(), candidate), "begin", "test", default);
        handler.FailConversion = true;

        await StopAndAdvanceToActivation(catalog, update, handler);

        var cluster = catalog.GetCluster("demo")!;
        // Recorded before the activation, so an interrupted one still reports it.
        Assert.Equal("World converted to units: 3 units, 4 grids.", cluster.Update!.WorldConversion);
        Assert.Equal(ClusterUpdatePhase.Reverting, cluster.Update!.Phase);
        Assert.NotNull(cluster.Update.Backup);
        Assert.Contains("apply failed", cluster.Update.Failure);
    }

    [Theory]
    [InlineData("old-host", "Update that Quasar Host")]
    [InlineData("skip-backup", "requires a backup")]
    [InlineData("downgrade", "predates world units")]
    [InlineData("several-hosts", "stop the cluster, then apply the update")]
    public async Task AUnitsUpdateThatCannotSucceedIsRefusedBeforeTheClusterStops(string fault, string expected)
    {
        using var catalog = Catalog();
        var (update, handler, candidate) = await UnitsUpdate(catalog, hostConverts: fault != "old-host",
            releases: fault == "downgrade" ? (true, false) : null, severalHosts: fault == "several-hosts");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => update.BeginAsync("demo",
            new(Guid.NewGuid(), candidate, SkipBackup: fault == "skip-backup"), "begin", "test", default));

        Assert.Contains(expected, error.Message);
        Assert.Equal(DedicatedServerGoalState.On, catalog.GetCluster("demo")!.GoalState);
        Assert.Null(catalog.GetCluster("demo")!.Update);
        Assert.Empty(handler.Conversions);
    }

    [Fact]
    public async Task NodesFailingAtStartupSayWhyAndEndTheUpdateEarly()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        var operations = new ClusterOperationStore(Path.Combine(root, "failing-operations"));
        var client = new ClusterHostClient(new HttpClient(handler));
        await new ClusterDeploymentService(catalog, client, operations).ActivateAsync("demo", Request(), "initial", "test", default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        var gateway = new GatewayHandler();
        var update = new ClusterUpdateService(catalog, new ClusterDeploymentService(catalog, client, operations),
            new ClusterGatewayClient(new HttpClient(gateway)), client, operations, NullLogger<ClusterUpdateService>.Instance,
            new ClusterBackupService(catalog, client, operations, null!,
                new WebServiceOptions { BackupDirectory = Path.Combine(root, "skipped-backups") }, null!, null!) { BackupLeasePath = Lease });
        handler.Revision = "candidate";
        var candidate = new ClusterDeploymentRequest("revision", "candidate", Request().Hosts.Select(h => h with {
            Activation = h.Activation with { ExpectedBundleManifestSha256 = h.Activation.BundleManifestSha256,
                BundleManifestSha256 = new string('b', 64) } }).ToArray());
        await update.BeginAsync("demo", new(Guid.NewGuid(), candidate, SkipBackup: true), "begin", "test", default);
        var stopped = catalog.GetCluster("demo")!;
        await catalog.RecordShutdownProofAsync(stopped, new(stopped.GetLifecycleId(), DateTimeOffset.UtcNow,
            new GatewayStopFence(124, DateTimeOffset.UtcNow)), default);
        await update.AdvanceAllAsync(default);
        await update.AdvanceAllAsync(default);
        Assert.Equal(ClusterUpdatePhase.Starting, catalog.GetCluster("demo")!.Update!.Phase);

        Assert.Empty(handler.Captures);
        Assert.Null(catalog.GetCluster("demo")!.Update!.Backup);

        // Nothing failed yet: a slow start is only waited for.
        NodePlan Slot(string key, NodeObservation observed, string? failure, bool alert = false) => new(key, "one", NodeRole.Regular,
            NodeGoal.Wanted, observed, null, IncumbentAction.None, null, 0, null, null, failure, null, 1, alert, false);
        gateway.Plan = [Slot("a", NodeObservation.Spawning, null), Slot("b", NodeObservation.Spawning, null)];
        await update.AdvanceAllAsync(default);
        Assert.Null(catalog.GetCluster("demo")!.Update!.LastError);

        // One slot alerts, the other runs: it is named, but the cluster may still come up, so the long timeout holds.
        gateway.Plan = [Slot("a", NodeObservation.Failed, "ready_timeout", alert: true), Slot("b", NodeObservation.Ready, null)];
        await update.AdvanceAllAsync(default);
        Assert.Contains("a: ready_timeout.", catalog.GetCluster("demo")!.Update!.LastError);
        async Task Backdate(TimeSpan age)
        {
            var current = catalog.GetCluster("demo")!;
            await catalog.RecordUpdateAsync(current, current.Update! with { PhaseStartedAt = DateTimeOffset.UtcNow - age - TimeSpan.FromSeconds(1) }, default);
        }
        await Backdate(ClusterUpdateService.NodesFailingTimeout);
        await update.AdvanceAllAsync(default);
        Assert.Equal(ClusterUpdatePhase.Starting, catalog.GetCluster("demo")!.Update!.Phase);

        // Every node failed the same way: the Registry halts spawns. The operator reads why, and how to get out.
        await Backdate(TimeSpan.Zero);
        gateway.SpawnHalted = true;
        gateway.Plan = [Slot("a", NodeObservation.Failed, "process_exited"), Slot("b", NodeObservation.Failed, "process_exited")];
        handler.NodeFailures = [new("demo", "a", "process_exited", "System.InvalidOperationException: boom at Preloader.Fail()", "/run/a/config/info.log"),
            new("demo", "b", "process_exited", "System.InvalidOperationException: boom at Preloader.Fail()", "/run/b/config/info.log"),
            new("other", "a", "process_exited", "not this cluster", null)];
        await update.AdvanceAllAsync(default);
        var cluster = catalog.GetCluster("demo")!;
        Assert.Equal(ClusterUpdatePhase.Starting, cluster.Update!.Phase);
        Assert.StartsWith("Nodes do not start. a, b: process_exited (System.InvalidOperationException: boom at Preloader.Fail()). Node log: /run/a/config/info.log.",
            cluster.Update.LastError);
        string refused = cluster.BusyMessage("changing profiles");
        Assert.StartsWith("Finish the current setup, update or activation before changing profiles.", refused);
        Assert.Contains("boom", refused);
        Assert.Contains("cluster update-abandon", refused);
        DateTimeOffset recorded = cluster.Update.UpdatedAt;
        await update.AdvanceAllAsync(default);
        Assert.Equal(recorded, catalog.GetCluster("demo")!.Update!.UpdatedAt);

        // The retry failed too. Without a backup there is nothing to revert to, so the cluster keeps the new deployment.
        await Backdate(ClusterUpdateService.NodesFailingTimeout);
        await update.AdvanceAllAsync(default);
        cluster = catalog.GetCluster("demo")!;
        Assert.Equal(ClusterUpdatePhase.Complete, cluster.Update!.Phase);
        Assert.StartsWith("Update failed after 12 minutes in Starting: Nodes do not start. a, b: process_exited (System.InvalidOperationException: boom",
            cluster.Update.LastError);
        Assert.EndsWith("The cluster keeps the new deployment. Start a rollback update if it cannot serve.", cluster.Update.LastError);
    }

    [Fact]
    public async Task StoppingSaysAtOnceWhenTheShutdownEndedDirty()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        var operations = new ClusterOperationStore(Path.Combine(root, "stopped-dirty-operations"));
        var client = new ClusterHostClient(new HttpClient(handler));
        await new ClusterDeploymentService(catalog, client, operations).ActivateAsync("demo", Request(), "initial", "test", default);
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        var update = new ClusterUpdateService(catalog, new ClusterDeploymentService(catalog, client, operations),
            new ClusterGatewayClient(new HttpClient(new DirtyGatewayHandler(["global"]))), client, operations, NullLogger<ClusterUpdateService>.Instance);
        handler.Revision = "candidate";
        var candidate = new ClusterDeploymentRequest("revision", "candidate", Request().Hosts.Select(h => h with {
            Activation = h.Activation with { ExpectedBundleManifestSha256 = h.Activation.BundleManifestSha256,
                BundleManifestSha256 = new string('b', 64) } }).ToArray());
        await update.BeginAsync("demo", new(Guid.NewGuid(), candidate), "begin", "test", default);

        await update.AdvanceAllAsync(default);

        var cluster = catalog.GetCluster("demo")!;
        Assert.Equal(ClusterUpdatePhase.Stopping, cluster.Update!.Phase);
        Assert.StartsWith("The last cluster shutdown left unsaved state: global.", cluster.Update.LastError);
        Assert.Contains("Update despite the recorded dirty shutdown", cluster.Update.LastError);
    }

    [Fact]
    public void NodeFailureCauseIsTheOutermostAndInnermostException()
    {
        Exception thrown;
        try
        {
            try { try { throw new InvalidOperationException("boom"); } catch (Exception inner) { throw new TypeInitializationException("Preloader", inner); } }
            catch (Exception middle) { throw new InvalidOperationException("Preloader plugin 'Performance_a1b2' failed", middle); }
        }
        catch (Exception outer) { thrown = outer; }
        string summary = Quasar.Diagnostics.DiagnosticCollector.Summarize(thrown.ToString());
        Assert.StartsWith("System.InvalidOperationException: Preloader plugin 'Performance_a1b2' failed caused by System.InvalidOperationException: boom at ", summary);
        Assert.Contains(nameof(NodeFailureCauseIsTheOutermostAndInnermostException), summary);
        Assert.Equal("System.Exception: plain", Quasar.Diagnostics.DiagnosticCollector.Summarize("System.Exception: plain"));
        Assert.EndsWith("…", Quasar.Diagnostics.DiagnosticCollector.Summarize(new string('x', 900)));
    }

    [Fact]
    public async Task AStoppedClusterThatIsTurnedOnIsStartingUntilItServes()
    {
        using var catalog = Catalog();
        using var handler = new Handler(credential);
        using var hostHttp = new HandlerHttp(handler);
        using var host = hostHttp.CreateClient();
        using var gatewayHandler = new GatewayHandler { Ready = true };
        using var gatewayHttp = new HandlerHttp(gatewayHandler);
        using var gateway = gatewayHttp.CreateClient();
        await new ClusterDeploymentService(catalog, new(host), new(Path.Combine(root, "start-operations")))
            .ActivateAsync("demo", Request(), "initial", "test", default);
        var bridge = new DiscordClusterBridge(catalog, new(gateway), null!,
            new AgentRegistry(null!, null!, null!, null!), null!, NullLogger<DiscordClusterBridge>.Instance);
        var options = new DiscordOptions { Servers = [new()
        {
            UniqueName = "demo", IsCluster = true, EnablePlayerNotifications = false, EnableServerNotifications = false, EnableChatRelay = false,
        }] };
        string Transition() => bridge.Observe("demo")!.Transition.ToString();

        await bridge.PollAsync(null!, options, default);
        Assert.Equal("None", Transition());
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        Assert.Equal("Starting", Transition());
        await bridge.PollAsync(null!, options, default);
        Assert.Equal(ClusterPhase.Serving, bridge.Observe("demo")!.Status!.Phase);
        Assert.Equal("None", Transition());
    }

    [Fact]
    public async Task ARestartLastsUntilTheClusterServesOrItsGoalChanges()
    {
        using var catalog = Catalog();
        using var handler = new Handler(credential);
        using var hostHttp = new HandlerHttp(handler);
        using var host = hostHttp.CreateClient();
        using var gatewayHandler = new GatewayHandler();
        using var gatewayHttp = new HandlerHttp(gatewayHandler);
        using var gateway = gatewayHttp.CreateClient();
        var operations = new ClusterOperationStore(Path.Combine(root, "restart-operations"));
        var client = new ClusterHostClient(host);
        await new ClusterDeploymentService(catalog, client, operations).ActivateAsync("demo", Request(), "initial", "test", default);
        handler.GatewayStopped = true;
        var commands = new ClusterCommandService(catalog, operations, new(gateway), client);
        bool Restarting() => commands.IsRestarting(catalog.GetCluster("demo")!);
        async Task RestartAsync(string key)
        {
            var start = await commands.StartAfterStopAsync("demo", key, "test");
            Assert.Null(start.Error);
        }

        Assert.False(Restarting());
        await RestartAsync("first");
        Assert.Equal(DedicatedServerGoalState.On, catalog.GetCluster("demo")!.GoalState);
        Assert.True(Restarting());
        commands.CompleteRestart("another");
        Assert.True(Restarting());
        commands.CompleteRestart("demo");
        Assert.False(Restarting());

        // Another caller that waited for the same stop gives up without ending the restart.
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.Off);
        using var cancel = new CancellationTokenSource();
        var first = commands.StartAfterStopAsync("demo", "second", "test", cancel.Token);
        var other = commands.StartAfterStopAsync("demo", "third", "test", CancellationToken.None);
        Assert.True(Restarting());
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System, CancellationToken.None));
        Assert.True(Restarting());
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System, CancellationToken.None));
        Assert.False(Restarting());
    }

    [Fact]
    public async Task EmergencyShutdownEndsAnUpdateOnlyWhileItStopsOrStarts()
    {
        using var catalog = Catalog();
        var handler = new Handler(credential);
        var operations = new ClusterOperationStore(Path.Combine(root, "emergency-operations"));
        var client = new ClusterHostClient(new HttpClient(handler));
        await new ClusterDeploymentService(catalog, client, operations).ActivateAsync(
            "demo",
            Request(),
            "initial",
            "test",
            default
        );
        await catalog.SetGoalStateAsync("demo", DedicatedServerGoalState.On);
        var gatewayHandler = new GatewayHandler();
        var gateway = new ClusterGatewayClient(new HttpClient(gatewayHandler));
        var update = new ClusterUpdateService(
            catalog,
            new ClusterDeploymentService(catalog, client, operations),
            gateway,
            client,
            operations,
            NullLogger<ClusterUpdateService>.Instance
        );
        // Own store: a pending emergency shutdown would rightly hold back the second update's activation.
        var commands = new ClusterCommandService(
            catalog,
            new ClusterOperationStore(Path.Combine(root, "emergency-commands")),
            gateway,
            client
        );
        handler.Revision = "candidate";
        var candidate = new ClusterDeploymentRequest(
            "revision",
            "candidate",
            Request()
                .Hosts.Select(h =>
                    h with
                    {
                        Activation = h.Activation with
                        {
                            ExpectedBundleManifestSha256 = h.Activation.BundleManifestSha256,
                            BundleManifestSha256 = new string('b', 64),
                        },
                    }
                )
                .ToArray()
        );
        ClusterAdminCommand Shutdown(bool emergency) =>
            ClusterAdminCommand.Create(
                "shutdown",
                new CometWorks.ClusterGateway.AdminContract.V1.ShutdownRequest(Emergency: emergency)
            );

        await update.BeginAsync("demo", new(Guid.NewGuid(), candidate), "begin-1", "test", default);
        var refused = await Assert.ThrowsAsync<ClusterOperationConflictException>(() =>
            commands.SubmitAsync("demo", Shutdown(false), "graceful", "operator")
        );
        Assert.Equal("deployment_pending", refused.Code);
        await Assert.ThrowsAsync<ClusterOperationConflictException>(() =>
            commands.SubmitAsync("demo", ClusterAdminCommand.Create("save-all"), "save", "operator")
        );
        Assert.Empty(gatewayHandler.Posts);

        var operation = await commands.SubmitAsync("demo", Shutdown(true), "emergency", "operator");
        Assert.NotEqual(ClusterOperationState.Failed, operation.State); // Running until the Gateway reports Down
        var cluster = catalog.GetCluster("demo")!;
        Assert.Equal(ClusterUpdatePhase.Complete, cluster.Update!.Phase);
        Assert.Equal(
            "Abandoned by operator for an emergency shutdown while Stopping.",
            cluster.Update.LastError
        );
        Assert.Equal("revision", cluster.ActiveDeployment!.Revision);
        var post = Assert.Single(gatewayHandler.Posts);
        Assert.EndsWith("/shutdown", post.Path);
        Assert.Contains("\"emergency\":true", post.Body);

        // While Hosts switch deployments the Gateway is already down; nothing may interrupt that.
        var stopped = catalog.GetCluster("demo")!;
        await catalog.RecordShutdownProofAsync(
            stopped,
            new(
                stopped.GetLifecycleId(),
                DateTimeOffset.UtcNow,
                new GatewayStopFence(121, DateTimeOffset.UtcNow)
            ),
            default
        );
        await update.BeginAsync("demo", new(Guid.NewGuid(), candidate), "begin-2", "test", default);
        await update.AdvanceAllAsync(default);
        Assert.Equal(ClusterUpdatePhase.Activating, catalog.GetCluster("demo")!.Update!.Phase);
        await Assert.ThrowsAsync<ClusterOperationConflictException>(() =>
            commands.SubmitAsync("demo", Shutdown(true), "emergency-2", "operator")
        );
        Assert.Equal(ClusterUpdatePhase.Activating, catalog.GetCluster("demo")!.Update!.Phase);
    }

    // A stopped cluster's Gateway does not answer.
    private sealed class FailingGatewayHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("Gateway is down.");
    }

    private sealed class GatewayHandler : HttpMessageHandler
    {
        internal bool Ready, Offline;
        internal string Revision = "candidate";
        internal bool SpawnHalted;
        internal ClusterPhase Phase = ClusterPhase.Serving;
        internal NodePlan[] Plan = [];
        internal readonly List<(string Path, string Body)> Posts = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (Offline) throw new HttpRequestException("Gateway restarting.");
            if (request.Method == HttpMethod.Post)
                Posts.Add((request.RequestUri!.AbsolutePath, request.Content?.ReadAsStringAsync(token).GetAwaiter().GetResult() ?? ""));
            if (request.RequestUri!.AbsolutePath.EndsWith("/plan", StringComparison.Ordinal))
            {
                var planned = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(
                    new AdminEnvelope<NodePlan[]>(1, DateTimeOffset.UtcNow, Plan)) };
                planned.Headers.Add("X-Cluster-Gateway-Protocol", "1");
                return Task.FromResult(planned);
            }
            var status = new CometWorks.ClusterGateway.AdminContract.V1.ClusterStatus("demo", "world",
                Phase, CometWorks.ClusterGateway.AdminContract.V1.StartupKind.Warm,
                null, null, false, SpawnHalted, [], new(0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0), new(null, 0, 0, default), [], [], true,
                CometWorks.ClusterGateway.AdminContract.V1.AdminHealth.Healthy, [], DateTimeOffset.UtcNow,
                Ready ? Revision : "revision", Ready);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(
                new CometWorks.ClusterGateway.AdminContract.V1.AdminEnvelope<object>(1, DateTimeOffset.UtcNow, status)) };
            response.Headers.Add("X-Cluster-Gateway-Protocol", "1");
            return Task.FromResult(response);
        }
    }

    private ClusterCatalog Catalog()
    {
        Environment.SetEnvironmentVariable(credential, "token");
        var path = Path.Combine(root, "clusters", "demo", "cluster.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path)) File.WriteAllText(path, """{"uniqueName":"demo","gatewayUrl":"http://gateway.test"}""");
        return new ClusterCatalog(NullLogger<ClusterCatalog>.Instance, new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Quasar:ClusterCatalogPath"] = Path.Combine(root, "clusters") }).Build());
    }

    private ClusterDeploymentService Service(ClusterCatalog catalog, Handler handler) => new(catalog,
        new ClusterHostClient(new HttpClient(handler)), new ClusterOperationStore(Path.Combine(root, "operations")));

    private ClusterDeploymentRequest Request() => new(null, "revision", [Host("one"), Host("two")]);
    private ClusterDeploymentRequest Next(string expected, string revision, char from, char to) => new(expected, revision,
        Request().Hosts.Select(h => h with { Activation = h.Activation with {
            ExpectedBundleManifestSha256 = new string(from, 64), BundleManifestSha256 = new string(to, 64) } }).ToArray());
    private ClusterHostActivation Host(string id) => new(id, "http://" + id, credential,
        new("demo", null, "/" + id + "/bundle.json", new string('a', 64), "http://gateway.test", credential));

    private sealed class Handler(string credential) : HttpMessageHandler
    {
        internal bool FailSecond;
        internal bool UnitConversion; // the Hosts can convert a world to units
        internal string? ConversionRefusal;
        internal bool FailConversion; // the conversion itself fails, inside the activation
        internal readonly List<string> Conversions = [];
        internal bool Recovery, RefuseRecovery, RefusePreview;
        internal int GatewayStops;
        private readonly DateTimeOffset launched = DateTimeOffset.UtcNow;
        internal Guid StartGeneration = Guid.NewGuid();
        internal bool GatewayStopped; // GET reports the Gateway Off and Missing, as after a fresh activation
        internal GatewayStatus? GatewayView; // GET reports this Gateway on host one
        internal string Revision = "revision";
        internal string SnapshotRevision = "revision";
        internal string[] RequiredHosts = ["one", "two"];
        internal string? Deletion;
        internal string? StrayHost; // a node of the cluster still runs on this host
        internal string? ModStorageHost = "one"; // the Host that answers with the World Authority's mod Storage
        internal readonly List<(string Host, string Query, byte[] Archive)> ModStorageUploads = [];
        internal HostNodeFailure[]? NodeFailures;
        internal readonly List<string> DeletePreviews = [];
        internal readonly List<string> Detaches = [];
        private readonly Dictionary<string, string> active = [];
        internal readonly List<string> Applied = [];
        internal int FailCaptures;
        /// <summary>Capture requests never answer until cancelled, as from a Host that dropped off the network.</summary>
        internal bool StallCaptures;
        internal bool FailReleases;
        internal Func<CancellationToken, Task>? ReleaseObserved;
        internal Action<string>? CaptureObserved;
        internal readonly List<(string Host, HostSnapshotRequest Request)> Captures = [];
        internal byte[] Archive = [1, 2, 3]; // what each Host's snapshot download returns
        internal bool SparseSnapshots; // SE-2651: the Hosts can leave out what the backup store has
        internal bool IncrementalSnapshots; // SE-2873: the Hosts stream a stopped snapshot without writing it
        internal long SnapshotBytesServed; // archive, index and sparse bytes the Hosts sent
        // The files of the archive a real Host knows the SHA-256 of from its snapshot manifest.
        private List<Quasar.ClusterDeployment.SparseArchive.Candidate> Candidates()
        {
            var hashes = new Dictionary<string, string>();
            using (var reader = new System.Formats.Tar.TarReader(new MemoryStream(Archive)))
                while (reader.GetNextEntry() is { } entry)
                    if (entry.DataStream is { } content && entry.Name != "snapshot.json")
                    {
                        using var copy = new MemoryStream();
                        content.CopyTo(copy);
                        hashes[entry.Name] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(copy.ToArray()));
                    }
            return Quasar.ClusterDeployment.SparseArchive.Candidates(new MemoryStream(Archive), hashes.GetValueOrDefault);
        }
        internal readonly List<byte[]> Uploads = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string host = request.RequestUri!.Host;
            object data;
            if (Deletion == "host-offline") throw new HttpRequestException("Host unreachable");
            if (request.RequestUri.AbsolutePath == HostProtocol.RoutePrefix + "/mod-storages/demo")
            {
                if (request.Method == HttpMethod.Get)
                {
                    if (host != ModStorageHost) return new HttpResponseMessage(HttpStatusCode.NotFound);
                    var archive = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([4, 5, 6]) };
                    archive.Headers.Add("X-Quasar-Sha256", new string('c', 64));
                    return archive;
                }
                ModStorageUploads.Add((host, request.RequestUri.Query, await request.Content!.ReadAsByteArrayAsync(token)));
                var stored = new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = JsonContent.Create(new HostEnvelope<object>(1, DateTimeOffset.UtcNow, new { hostId = host })) };
                stored.Headers.Add(HostProtocol.HeaderName, "1");
                return stored;
            }
            if (request.RequestUri.AbsolutePath.Contains("/deployment-inputs/"))
            {
                var missing = new HttpResponseMessage(HttpStatusCode.NotFound)
                    { Content = JsonContent.Create(new HostErrorEnvelope(1, DateTimeOffset.UtcNow, new("not_found", "No inputs."))) };
                missing.Headers.Add(HostProtocol.HeaderName, "1");
                return missing;
            }
            if (request.RequestUri.AbsolutePath.Contains("/unit-conversions/")
                || FailConversion && request.Method == HttpMethod.Put && request.RequestUri.AbsolutePath.Contains("/deployments/"))
            {
                if (request.Method == HttpMethod.Post) Conversions.Add(host);
                if ((request.Method == HttpMethod.Put ? "apply failed" : ConversionRefusal) is { } refusal)
                {
                    var refused = new HttpResponseMessage(HttpStatusCode.Conflict)
                        { Content = JsonContent.Create(new HostErrorEnvelope(1, DateTimeOffset.UtcNow, new("unit_conversion_refused", refusal))) };
                    refused.Headers.Add(HostProtocol.HeaderName, "1");
                    return refused;
                }
                data = new HostUnitConversion("demo", true, "World converted to units: 3 units, 4 grids.");
            }
            else if (request.RequestUri.AbsolutePath.Contains("/conversion-inputs/"))
                data = new HostConversionPaths(host, "/installation", "/configuration", "/run");
            else if (request.RequestUri.AbsolutePath.Contains("/deployment-preparations/"))
            {
                var prepared = (await request.Content!.ReadFromJsonAsync<HostDeploymentPreparation>(token))!;
                Revision = ClusterDependencyService.DeploymentRevision(new(prepared.InputsSha256, prepared.SpecificationJson, "", []));
                data = new HostPreparedConfiguration(host, Revision, "/" + host + "/bundle.json", new string('b', 64));
            }
            else if (request.RequestUri.AbsolutePath.Contains("/snapshots/"))
            {
                byte[] archive = Archive;
                if (request.Method == HttpMethod.Put) Uploads.Add(await request.Content!.ReadAsByteArrayAsync(token));
                if (request.Method == HttpMethod.Get && request.RequestUri.Query == "?index=true")
                {
                    var index = new MemoryStream();
                    Quasar.ClusterDeployment.SparseArchive.WriteIndex(Candidates(), index);
                    SnapshotBytesServed += index.Length;
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(index.ToArray()) };
                }
                if (request.Method == HttpMethod.Post && request.RequestUri.Query == "?sparse=true")
                {
                    var frames = new MemoryStream();
                    Quasar.ClusterDeployment.SparseArchive.WriteSparse(new MemoryStream(archive), Candidates(),
                        await request.Content!.ReadAsByteArrayAsync(token), frames);
                    SnapshotBytesServed += frames.Length;
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(frames.ToArray()) };
                }
                if (request.Method == HttpMethod.Get) // the archive download is raw bytes, not an envelope
                {
                    SnapshotBytesServed += archive.Length;
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) };
                }
                if (request.Method == HttpMethod.Post)
                {
                    var capture = JsonSerializer.Deserialize<HostSnapshotRequest>(await request.Content!.ReadAsStringAsync(token), Json)!;
                    Captures.Add((host, capture));
                    CaptureObserved?.Invoke(host);
                    if (FailCaptures > 0 && FailCaptures-- > 0) throw new HttpRequestException("disk full");
                    if (StallCaptures) await Task.Delay(Timeout.Infinite, token);
                    Assert.Equal(capture.Online, request.RequestUri.Query == "?online=true");
                    Assert.True(IncrementalSnapshots || !capture.Incremental);
                    data = capture.Incremental
                        ? new HostSnapshot("demo", host, capture.SnapshotId, SnapshotRevision, capture.ExpectedBundleManifestSha256, "", 0)
                        : new HostSnapshot("demo", host, capture.SnapshotId, SnapshotRevision, capture.ExpectedBundleManifestSha256,
                            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(archive)), archive.Length);
                }
                else if (request.Method == HttpMethod.Delete && FailReleases) throw new TaskCanceledException("Host busy");
                else if (request.Method == HttpMethod.Delete && ReleaseObserved is not null) { await ReleaseObserved(token); data = new { }; }
                else data = new { };
            }
            else if (request.Method == HttpMethod.Delete && request.RequestUri.AbsolutePath == HostProtocol.ClusterRoute("demo"))
            {
                Assert.Equal("?sha256=" + active[host], request.RequestUri.Query);
                Detaches.Add(host);
                if (Deletion == "detach-refused" && host == "one")
                    throw new HttpRequestException("Every node and the Gateway must be verifiably stopped");
                data = new HostClusterDetach("demo", ["attachment"], "/state/detached/demo");
            }
            else if (Deletion is not null && request.Method == HttpMethod.Get && !request.RequestUri.AbsolutePath.Contains("/recovery-readiness/"))
            {
                GatewayObservedState? left = GatewayStops > 0 ? null : Deletion switch
                {
                    "gateway-running" or "gateway-running-node-running" => GatewayObservedState.Running,
                    "gateway-failed" => GatewayObservedState.Failed,
                    "gateway-conflict" => GatewayObservedState.UnmanagedConflict,
                    _ => null,
                };
                data = new HostStatus(host, host, [], host == "one" ? [new("demo", left is null ? GatewayGoal.Off : GatewayGoal.On,
                    left ?? GatewayObservedState.Missing, active[host], Revision, [29416], "/runs/one/gateway",
                    left is null ? null : 123, left is null ? null : launched, null, StartGeneration: StartGeneration)] : [], true,
                    ClusterDetach: Deletion != "old-host");
            }
            else if (request.RequestUri.AbsolutePath.Contains("/recovery-readiness/"))
            {
                if (host == "two" && RefuseRecovery) throw new HttpRequestException("nodes still running");
                data = new HostRecoveryReadiness(host, active[host]);
            }
            else if (request.RequestUri.AbsolutePath.Contains("/gateways/"))
            {
                var spec = JsonSerializer.Deserialize<GatewaySpec>(await request.Content!.ReadAsStringAsync(token), Json)!;
                Assert.Equal(GatewayGoal.Off, spec.Goal);
                Assert.Equal(new GatewayStopFence(123, launched), spec.StopFence);
                GatewayStops++;
                data = new GatewayStatus("demo", GatewayGoal.Off, GatewayObservedState.Missing,
                    spec.BundleManifestSha256, spec.ConfigRevision, spec.Ports, spec.RunRoot, null, null, null,
                    spec.StopFence, spec.StartGeneration);
            }
            else if (request.Method == HttpMethod.Get && GatewayView is not null)
                data = new HostStatus(host, host, [], host == "one" ? [GatewayView] : [], true, UnitConversion: UnitConversion);
            else if (request.Method == HttpMethod.Get && Recovery)
                data = new HostStatus(host, host, [], [new("demo", GatewayGoal.On, GatewayObservedState.Running,
                    active[host], Revision, [29416], "/runs/one/gateway", 123, launched, null, StartGeneration: StartGeneration)], true);
            else if (request.Method == HttpMethod.Get) data = new HostStatus(host, host, active.TryGetValue(host, out var hash)
                ? [new("demo", "http://gateway.test", true, hash, "/runs/" + host)] : [],
                GatewayStopped && host == "one" ? [new("demo", GatewayGoal.Off, GatewayObservedState.Missing, active[host], Revision,
                    [29416], "/runs/one/gateway", null, null, null, StartGeneration: StartGeneration)] : null, GatewayStopped, NodeFailures: NodeFailures,
                SparseSnapshots: SparseSnapshots, IncrementalSnapshots: IncrementalSnapshots,
                UnitConversion: UnitConversion);
            else
            {
                if (StrayHost == host && request.Method == HttpMethod.Post)
                {
                    DeletePreviews.Add(host);
                    throw new HttpRequestException("Node still running");
                }
                if (Deletion is not null && request.Method == HttpMethod.Post)
                {
                    DeletePreviews.Add(host);
                    if (Deletion == "node-running" && host == "two") throw new HttpRequestException("Node still running");
                }
                if (Recovery && RefusePreview && request.Method == HttpMethod.Post)
                    throw new HttpRequestException("node appeared during Gateway stop");
                if (request.Method == HttpMethod.Put)
                {
                    if (host == "two" && FailSecond) throw new HttpRequestException("lost connection");
                    Applied.Add(host);
                }
                var activation = JsonSerializer.Deserialize<HostDeploymentActivation>(await request.Content!.ReadAsStringAsync(token), Json)!;
                if (request.Method == HttpMethod.Put) active[host] = activation.BundleManifestSha256;
                data = new HostActiveDeployment("demo", Revision, activation.BundleManifestSha256,
                    new("demo", "http://gateway.test", credential, activation.BundleManifestPath, activation.BundleManifestSha256, "/runs/" + host),
                    host == "one" ? new("demo", GatewayGoal.Off, activation.BundleManifestPath, activation.BundleManifestSha256,
                        Revision, [29416], "/runs/one/gateway", StartGeneration: StartGeneration) : null, RequiredHosts);
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(new HostEnvelope<object>(1, DateTimeOffset.UtcNow, data)) };
            response.Headers.Add(HostProtocol.HeaderName, "1");
            return response;
        }
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(credential, null);
        TestDirectory.Delete(root);
    }
}
