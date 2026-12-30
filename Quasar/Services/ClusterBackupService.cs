using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using Magnetar.Protocol.Runtime;
using Quasar.Models;
using Quasar.Services.Backup;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;
using HostContract = global::Quasar.Host.Contract.V1;

namespace Quasar.Services;

public sealed class ClusterBackupService(ClusterCatalog catalog, ClusterHostClient hosts, ClusterOperationStore operations,
    ClusterDeploymentService deployments, WebServiceOptions options, QuasarBackupSettingsService settings, ClusterGatewayClient gateway,
    ILogger<ClusterBackupService>? logger = null, ClusterDependencyService? dependencies = null,
    ClusterCredentialStore? credentials = null, QuasarConfigProfileCatalog? profiles = null,
    IHostApplicationLifetime? lifetime = null, Restart.ScheduledRestartService? restarts = null,
    ClusterPackageService? packages = null)
{
    // A failed scheduled capture is tried again this long after its failure. One a Quasar stop interrupted
    // is tried again as soon as Quasar is back.
    internal TimeSpan ScheduledRetryDelay { get; init; } = TimeSpan.FromHours(1);
    // SE-1351: shared with the updater, so a planned restart and a backup never overlap.
    internal string? BackupLeasePath { get; init; }
    private string LeasePath => BackupLeasePath ?? Quasar.Updates.ClusterBackupLease.DefaultPath;
    private CancellationToken Stopping => lifetime?.ApplicationStopping ?? CancellationToken.None;
    private readonly object _leaseGate = new();
    private FileStream? _lease;
    private int _leaseUsers;

    // Backups in this process share one hold of the lease; null while the updater holds it.
    private IDisposable? EnterBackupLease()
    {
        lock (_leaseGate)
        {
            if (_leaseUsers == 0 && (_lease = Quasar.Updates.ClusterBackupLease.TryAcquire(LeasePath)) is null) return null;
            _leaseUsers++;
            return new LeaseUse(this);
        }
    }

    private sealed class LeaseUse(ClusterBackupService owner) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (owner._leaseGate)
                if (--owner._leaseUsers == 0) { owner._lease!.Dispose(); owner._lease = null; }
        }
    }
    private static readonly TimeSpan GatewayStepTimeout = TimeSpan.FromMinutes(10);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _unreadable = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { Converters = { new JsonStringEnumConverter() } };
    private string Root(string cluster) => Root(options.BackupDirectory, cluster);
    internal static string Root(string backupDirectory, string cluster) => Path.Combine(backupDirectory, "Clusters", Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(cluster))));
    public ClusterBackup[] List(string cluster) => !Directory.Exists(Root(cluster)) ? []
        : Directory.EnumerateDirectories(Root(cluster)).Where(p => !Path.GetFileName(p).StartsWith('.'))
            .Select(p => Path.Combine(p, "backup.json")).Where(File.Exists)
            .Select(TryRead).OfType<ClusterBackup>().OrderByDescending(b => b.CreatedAt).ToArray();

    // SE-1349: one writer at a time per cluster's object store. A capture adds objects and their references
    // under it, a collection removes unreferenced objects under it, and a restore reads objects under it.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _stores = new(StringComparer.Ordinal);
    private SemaphoreSlim Store(string cluster) => _stores.GetOrAdd(cluster, _ => new SemaphoreSlim(1, 1));

    // Streams a Host's archive into the cluster's object store: the files no backup of the cluster has yet become
    // objects, the rest of the archive its skeleton. Nothing is written for content the store already has.
    // SE-2651: a Host that can leaves out the files the store has already, so a backup costs the link to a region
    // host only what changed since the last one. The store still reads the whole archive and checks its SHA-256.
    // SE-2873: an incremental snapshot exists only as the Host's frames. The store keeps a file the Host left out as a
    // reference without reading it, then seals the stored archive in one pass: that gives the snapshot its SHA-256 and
    // length, and checks every object on the way. Returns the snapshot as the backup records it.
    internal async Task<HostContract.HostSnapshot> StoreArchiveAsync(ClusterDefinition target, HostContract.HostSnapshot snapshot, string path,
        CancellationToken token, bool incremental = false)
    {
        bool sparse = incremental || (await hosts.GetStatusAsync(target, token)).Data.SparseSnapshots;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        string root = Root(target.UniqueName);
        var gate = Store(target.UniqueName);
        await gate.WaitAsync(token);
        try
        {
            var pipe = new System.IO.Pipelines.Pipe();
            using var abort = CancellationTokenSource.CreateLinkedTokenSource(token);
            var stored = Task.Run(() =>
            {
                try
                {
                    using var input = pipe.Reader.AsStream();
                    if (!incremental) return ClusterBackupStore.Write(root, path, input);
                    using var frames = new Quasar.ClusterDeployment.SparseArchive.Reader(input, sha => ClusterBackupStore.OpenObject(root, sha));
                    return (ClusterBackupStore.WriteFrames(root, path, frames), "");
                }
                catch { abort.Cancel(); throw; } // No point in downloading the rest.
            }, CancellationToken.None);
            try
            {
                if (incremental)
                {
                    long transferred = await hosts.TransferSnapshotFramesAsync(target, snapshot.SnapshotId, sha => ClusterBackupStore.HasObject(root, sha),
                        pipe.Writer.AsStream(leaveOpen: true), abort.Token);
                    logger?.LogInformation("Cluster {Cluster} backup: host {Host} streamed its snapshot in {Seconds:F1} s, {Transferred} MiB transferred.",
                        target.UniqueName, snapshot.HostId, watch.Elapsed.TotalSeconds, transferred / (1024 * 1024));
                }
                else if (sparse)
                {
                    var (transferred, reusedBytes, reusedFiles) = await hosts.TransferSnapshotSparseAsync(target, snapshot,
                        sha => ClusterBackupStore.HasObject(root, sha), sha => ClusterBackupStore.OpenObject(root, sha),
                        pipe.Writer.AsStream(leaveOpen: true), abort.Token);
                    logger?.LogInformation("Cluster {Cluster} backup: snapshot of host {Host} is {MiB} MiB, {Transferred} MiB of it transferred in {Seconds:F0} s; {Files} files ({Reused} MiB) were in the backup store already.",
                        target.UniqueName, snapshot.HostId, snapshot.ArchiveBytes / (1024 * 1024), transferred / (1024 * 1024),
                        watch.Elapsed.TotalSeconds, reusedFiles, reusedBytes / (1024 * 1024));
                }
                else
                {
                    await hosts.TransferSnapshotAsync(target, snapshot, path, false, abort.Token, pipe.Writer.AsStream(leaveOpen: true));
                    logger?.LogInformation("Cluster {Cluster} backup: snapshot of host {Host} is {MiB} MiB, transferred whole in {Seconds:F0} s.",
                        target.UniqueName, snapshot.HostId, snapshot.ArchiveBytes / (1024 * 1024), watch.Elapsed.TotalSeconds);
                }
                await pipe.Writer.CompleteAsync();
            }
            catch (Exception error)
            {
                await pipe.Writer.CompleteAsync(error);
                Exception? storing = null;
                try { await stored; }
                catch (Exception failure) { storing = failure; }
                // A store failure cancelled the download: report the store's error, else the download's.
                if (storing is not null && error is OperationCanceledException && !token.IsCancellationRequested)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(storing);
                throw;
            }
            var (bytes, sha256) = await stored;
            if (incremental)
            {
                watch.Restart();
                var seal = await Task.Run(() => ClusterBackupStore.Seal(root, path), token);
                if (seal.Bytes != bytes)
                    throw new InvalidDataException("The stored snapshot does not read back as the Host's stream.");
                logger?.LogInformation("Cluster {Cluster} backup: snapshot of host {Host} is {MiB} MiB, sealed in {Seconds:F1} s.",
                    target.UniqueName, snapshot.HostId, bytes / (1024 * 1024), watch.Elapsed.TotalSeconds);
                return snapshot with { ArchiveSha256 = seal.Sha256, ArchiveBytes = seal.Bytes };
            }
            if (bytes != snapshot.ArchiveBytes || !sha256.Equals(snapshot.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The stored snapshot does not match the Host's archive.");
            return snapshot;
        }
        finally { gate.Release(); }
    }

    // Objects that no retained backup refers to any more go; run after backups were deleted.
    private void CollectObjects(string clusterId)
    {
        var gate = Store(clusterId);
        gate.Wait();
        try
        {
            long freed = ClusterBackupStore.Collect(Root(clusterId));
            if (freed > 0) logger?.LogInformation("Cluster {Cluster} backups: removed {MiB} MiB of content no backup refers to.", clusterId, freed / (1024 * 1024));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(error, "Cluster {Cluster} backups: unreferenced content was not removed; the next pruning tries again.", clusterId);
        }
        finally { gate.Release(); }
    }

    // One unreadable manifest must not break listing, scheduling and retention for the cluster's other backups.
    private ClusterBackup? TryRead(string path)
    {
        try { return Read(path); }
        catch (Exception error) when (error is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            if (_unreadable.TryAdd(path, true)) logger?.LogError(error, "Cluster backup manifest {Path} is unreadable; that backup is not listed.", path);
            return null;
        }
    }

    public Task<ClusterOperation> ArchiveExportAsync(string clusterId, string artifactId, string key, string actor, CancellationToken token, IProgress<string>? progress = null) =>
        operations.ExecuteAsync(clusterId, "cluster.export.archive", key, actor, new { artifactId }, async ct => await catalog.WithLifecycleAsync(clusterId, async cluster =>
        {
            OperationStageProgress.Report(progress, 1, 3, "Reading the world export…");
            if (cluster.ActiveDeployment is null) throw new InvalidOperationException("Export retrieval needs a managed Gateway Host.");
            var owner = cluster.ActiveDeployment.Hosts.Single(h => h.Deployment.Gateway is not null);
            string directory = Path.Combine(Root(clusterId), "exports", Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(artifactId))));
            Admin.ArtifactDescriptor descriptor;
            if (Directory.Exists(directory))
            {
                descriptor = JsonSerializer.Deserialize<Admin.ArtifactDescriptor>(File.ReadAllBytes(Path.Combine(directory, "export.json")), Json)
                    ?? throw new InvalidDataException("Export backup metadata is missing.");
                if (descriptor.ArtifactId != artifactId) throw new InvalidDataException("Export backup identity mismatch.");
            }
            else
            {
                descriptor = (await gateway.GetArtifactAsync(cluster, artifactId, ct)).Data;
                string staging = directory + ".partial";
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
                Directory.CreateDirectory(staging);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(staging, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                try
                {
                    await hosts.RetrieveArtifactAsync(Target(cluster, owner), descriptor, Path.Combine(staging, "world"), ct);
                    await File.WriteAllBytesAsync(Path.Combine(staging, "export.json"), JsonSerializer.SerializeToUtf8Bytes(descriptor, Json), ct);
                    Directory.Move(staging, directory);
                }
                finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
            }
            OperationStageProgress.Report(progress, 2, 3, "Verifying the archived files…");
            string manifest = string.Join('\n', descriptor.FileChecksums.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + ":" + p.Value));
            if (!Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(manifest))).Equals(descriptor.ManifestSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Stored export manifest checksum mismatch.");
            string world = Path.Combine(directory, "world");
            if (Directory.EnumerateFiles(world, "*", SearchOption.AllDirectories).Count() != descriptor.FileChecksums.Count)
                throw new InvalidDataException("Stored export inventory mismatch.");
            long bytes = 0;
            foreach (var (relative, expected) in descriptor.FileChecksums)
            {
                if (Path.IsPathRooted(relative) || relative.Contains('\\') || relative.Split('/').Any(p => p is "" or "." or ".."))
                    throw new InvalidDataException("Export backup path is invalid.");
                using var file = File.OpenRead(Path.Combine(directory, "world", relative));
                bytes += file.Length;
                if (!Convert.ToHexString(SHA256.HashData(file)).Equals(expected, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Stored export checksum mismatch; Gateway artifact was not released.");
            }
            if (bytes != descriptor.SizeBytes) throw new InvalidDataException("Stored export size mismatch.");
            // Release only after a complete verified local copy. Release itself is a durable Gateway operation.
            OperationStageProgress.Report(progress, 3, 3, "Releasing the verified export…");
            await operations.ExecuteGatewayAsync(cluster, "cluster.artifact.release", "DELETE", "artifacts/" + Uri.EscapeDataString(artifactId),
                new { }, "archived-" + descriptor.ManifestSha256, actor, gateway, ct);
            return new Admin.AdminEnvelope<Admin.ArtifactDescriptor>(Admin.AdminProtocol.Version, DateTimeOffset.UtcNow, descriptor);
        }, ct), token);

    internal Task CaptureDueAsync(CancellationToken token) => CaptureDueAsync(settings.GetSettings(), token);

    internal async Task CaptureDueAsync(QuasarBackupSettings current, CancellationToken stoppingToken)
    {
        var rule = current.Server;
        if (!rule.Enabled) return;
        // The updater holds the lease while it restarts Quasar: the backups wait for the next pass.
        using var lease = EnterBackupLease();
        if (lease is null)
        {
            logger?.LogInformation("Scheduled cluster backups wait: Quasar is restarting for an update.");
            return;
        }
        // A Quasar stop interrupts the capture at once instead of letting it fail half way through shutdown.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, Stopping);
        var token = linked.Token;
        foreach (var cluster in catalog.GetClusters())
        {
            if (
                cluster.ActiveDeployment is null
                || cluster.PendingDeploymentHash is not null
                || cluster.PendingRestoreHash is not null
                || cluster.Update is { Phase: not ClusterUpdatePhase.Complete }
            )
                continue;
            // A missed or failed restart backup must not trigger an online catch-up, unless the admin also wants the
            // online backup at the rule's time (SE-2870).
            if (!current.OnlineClusterBackupsWithRestartBackups && restarts?.UsesRestartBackup(cluster.UniqueName) == true)
                continue;
            // SE-2377: a scheduled restart neither waits behind a backup nor starts late because of an offline one.
            if (restarts?.IsRestarting(RestartTargetKind.Cluster, cluster.UniqueName) == true)
            {
                logger?.LogInformation("Scheduled backup of cluster {Cluster} waits: a scheduled restart is under way.", cluster.UniqueName);
                continue;
            }
            // A proven stopped cluster gets an offline backup. A running one gets an online backup, which is
            // crash-consistent: without it a cluster that never stops would never be backed up.
            bool offline = cluster.GoalState == DedicatedServerGoalState.Off && cluster.IsProvenStopped();
            bool online = cluster.GoalState == DedicatedServerGoalState.On && cluster.Gateway is not null;
            if (!offline && !online) continue;
            try
            {
                // SE-2157: the interval runs from the newest backup of any kind. An update's own backup holds what
                // a scheduled one would, and an online one taken right after the update copied the runtime for
                // half an hour, refusing the restore a failed update needs.
                rule.LastBackupUtc = List(cluster.UniqueName).Select(b => (DateTimeOffset?)b.CreatedAt).FirstOrDefault();
                if (!AutomaticBackupService.IsDue(rule, DateTimeOffset.UtcNow)) continue;
                // SE-1405: a cluster that is starting or stopping is not a failed backup. Wait for it to serve.
                if (online && (await gateway.GetStatusAsync(cluster, token)).Data.Phase is var phase && phase != Admin.ClusterPhase.Serving)
                {
                    logger?.LogInformation("Scheduled backup of cluster {Cluster} waits: the cluster is {Phase}.", cluster.UniqueName, phase);
                    continue;
                }
                // SE-1349: nothing changes a stopped cluster without changing its lifecycle, so the newest backup
                // of this same stop already holds what another one would.
                if (offline && List(cluster.UniqueName).FirstOrDefault(b => b.Automatic) is { } newest
                    && newest.Deployment.GetLifecycleId() == cluster.GetLifecycleId()) continue;
                // Stable within the lifecycle: a lost response does not capture another cut.
                // A failed capture keeps its snapshot ID but is retried under a new operation key.
                var id = new Guid(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(cluster.GetLifecycleId() + ":" + rule.LastBackupUtc))[..16]);
                string key = operations.AttemptKey(cluster.UniqueName, "cluster.backup.create", "scheduled-" + id.ToString("N"), ScheduledRetryDelay,
                    retryCancelledAtOnce: true);
                bool replay = operations.Find(cluster.UniqueName, "cluster.backup.create", key) is not null;
                var result = await CaptureAsync(cluster.UniqueName,
                    new(id, AllowCrashConsistent: online, Automatic: true, Online: online), key, "backup-scheduler",
                    current.OnlineClusterMiBPerSecond * 1024L * 1024, token);
                if (result.State == ClusterOperationState.Failed && !replay)
                    logger?.LogError("Scheduled backup of cluster {Cluster} failed: {Code}: {Message}", cluster.UniqueName, result.Error?.Code, result.Error?.Message);
                if (result.State == ClusterOperationState.Succeeded) Prune(cluster.UniqueName, rule.RetentionCount);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) when (Stopping.IsCancellationRequested)
            {
                logger?.LogInformation("Scheduled backup of cluster {Cluster} was interrupted by a Quasar stop; it is retried once Quasar is back.", cluster.UniqueName);
                return;
            }
            // One cluster's failure must not skip the scheduled backups of the others.
            catch (Exception error)
            {
                logger?.LogError(error, "Scheduled backup of cluster {Cluster} failed.", cluster.UniqueName);
            }
        }
    }

    // Keeps the newest automatic backups, plus the newest Quiescent one: online backups must not push out
    // the last clean cut of a cluster that rarely stops.
    internal void Prune(string clusterId, int retentionCount)
    {
        var automatic = List(clusterId).Where(b => b.Automatic).ToArray();
        var keep = automatic.Take(retentionCount)
            .Concat(automatic.Where(b => b.Consistency == Admin.ExportConsistency.Quiescent).Take(1))
            .Select(b => b.SnapshotId).ToHashSet();
        foreach (var old in automatic.Where(b => !keep.Contains(b.SnapshotId)))
        {
            Directory.Delete(Path.Combine(Root(clusterId), old.SnapshotId.ToString("N")), true);
            Quasar.ClusterDeployment.ClusterStorageActivity.MarkChanged(); // Its references are gone: collect after this workflow.
        }
        CollectObjects(clusterId);
    }

    public async Task<ClusterOperation> CaptureAsync(string clusterId, ClusterBackupRequest request, string key, string actor, CancellationToken token, IProgress<string>? progress = null)
    {
        using var lease = EnterBackupLease()
            ?? throw new InvalidOperationException("Quasar is restarting for an update. Take the backup once it is back.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, Stopping);
        return await CaptureAsync(clusterId, request, key, actor, request.Online ? settings.GetSettings().OnlineClusterMiBPerSecond * 1024L * 1024 : 0, linked.Token, progress);
    }

    internal Task<ClusterOperation> CaptureAsync(string clusterId, ClusterBackupRequest request, string key, string actor,
        long bytesPerSecond, CancellationToken token, IProgress<string>? progress = null) =>
        operations.ExecuteAsync(clusterId, "cluster.backup.create", key, actor, request,
            async ct => new Admin.AdminEnvelope<ClusterBackup>(Admin.AdminProtocol.Version, DateTimeOffset.UtcNow, request.Online
                ? await CaptureOnlineCoreAsync(catalog.GetCluster(clusterId) ?? throw new KeyNotFoundException(clusterId), request, key, bytesPerSecond, ct, progress)
                : await catalog.WithLifecycleAsync(clusterId, cluster => CaptureCoreAsync(cluster, request, ct, progress: progress), ct)), token);

    // #1397: how many pre-update and how many pre-conversion backups a cluster keeps. They were never pruned:
    // one full backup per managed update. The newest is the way back from the update that took it.
    internal const int KeptPurposeBackups = 3;

    // Pre-update backups say "update", pre-conversion ones "conversion"; only those are pruned by purpose.
    // The backup just taken is the way back from its update and is never pruned, even when a clock step
    // dated older backups after it. An unreadable manifest is not listed, so it is never deleted either.
    internal void PrunePurpose(string clusterId, string purpose, int keep, Guid taken)
    {
        foreach (var old in List(clusterId).Where(b => b.Purpose == purpose && !b.Automatic && b.SnapshotId != taken).Skip(keep - 1))
        {
            Directory.Delete(Path.Combine(Root(clusterId), old.SnapshotId.ToString("N")), true);
            Quasar.ClusterDeployment.ClusterStorageActivity.MarkChanged();
        }
        CollectObjects(clusterId);
    }

    internal async Task<ClusterBackup> CaptureCoreAsync(ClusterDefinition cluster, ClusterBackupRequest request, CancellationToken token,
        Guid? updateId = null, string? purpose = null, IProgress<string>? progress = null)
    {
        OperationStageProgress.Report(progress, 1, 3, "Checking the stopped cluster and backup destination…");
        purpose ??= updateId is null ? null : "update";
        if (cluster.Update is { Phase: not ClusterUpdatePhase.Complete } activeUpdate
            && (updateId is null || activeUpdate.Id != updateId || activeUpdate.Phase != ClusterUpdatePhase.Stopping)
            || request.SnapshotId == Guid.Empty || cluster.GoalState != DedicatedServerGoalState.Off
            || cluster.ActiveDeployment is null || cluster.PendingDeploymentHash is not null || cluster.PendingRestoreHash is not null)
            throw new InvalidOperationException("Backup requires a snapshot ID, goal Off and a complete managed deployment.");
        bool clean = cluster.IsProvenStopped();
        if (!clean && !request.AllowCrashConsistent)
            throw new InvalidOperationException("Clean-Down proof is absent; explicitly request a crash-consistent backup.");
        string destination = Path.Combine(Root(cluster.UniqueName), request.SnapshotId.ToString("N"));
        if (Directory.Exists(destination))
        {
            var existing = Verify(destination, cluster.UniqueName);
            if (existing.Deployment.GetLifecycleId() != cluster.GetLifecycleId())
                throw new InvalidOperationException("Snapshot ID belongs to a different stopped lifecycle.");
            await ReleaseHostCopiesAsync(existing, token);
            return existing;
        }
        Directory.CreateDirectory(Root(cluster.UniqueName));
        string staging = Path.Combine(Root(cluster.UniqueName), ".capture-" + request.SnapshotId.ToString("N"));
        if (Directory.Exists(staging)) Directory.Delete(staging, true);
        Directory.CreateDirectory(staging);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(staging, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var snapshots = new List<HostContract.HostSnapshot>();
            var sealedHosts = new HashSet<string>(StringComparer.Ordinal);
            foreach (var host in cluster.ActiveDeployment.Hosts)
            {
                var target = Target(cluster, host);
                OperationStageProgress.Report(progress, 2, 3, $"Copying snapshot from host {host.HostId} ({snapshots.Count + 1} of {cluster.ActiveDeployment.Hosts.Length})…");
                // SE-2873: a Host that can streams the stopped runtime instead of writing an archive of it first.
                bool incremental = (await hosts.GetStatusAsync(target, token)).Data.IncrementalSnapshots;
                var snapshot = (await hosts.CaptureSnapshotAsync(target,
                    new(cluster.UniqueName, request.SnapshotId, host.Deployment.BundleManifestSha256, cluster.GetLifecycleId(),
                        Incremental: incremental), token)).Data;
                if (snapshot.ClusterId != cluster.UniqueName || snapshot.HostId != host.HostId
                    || snapshot.SnapshotId != request.SnapshotId || snapshot.Revision != cluster.ActiveDeployment.Revision
                    || snapshot.BundleManifestSha256 != host.Deployment.BundleManifestSha256)
                    throw new InvalidDataException("Host snapshot does not match the stopped deployment.");
                snapshot = await StoreArchiveAsync(target, snapshot, Path.Combine(staging, FileName(snapshot.HostId)), token, incremental);
                if (incremental) sealedHosts.Add(snapshot.HostId);
                snapshots.Add(snapshot);
            }
            OperationStageProgress.Report(progress, 3, 3, "Verifying and storing the backup…");
            var backup = new ClusterBackup(request.SnapshotId, cluster.UniqueName, DateTimeOffset.UtcNow,
                clean ? Admin.ExportConsistency.Quiescent : Admin.ExportConsistency.CrashConsistent,
                cluster.Clone(), snapshots.ToArray(), request.Automatic, Purpose: purpose);
            await File.WriteAllBytesAsync(Path.Combine(staging, "backup.json"), JsonSerializer.SerializeToUtf8Bytes(backup, Json), token);
            // A sealed snapshot was just read back from the store whole; reading it again would only cost the time.
            Verify(staging, cluster.UniqueName, sealedHosts);
            Directory.Move(staging, destination);
            await ReleaseStoredAsync(backup, token);
            if (purpose is not null) PrunePurpose(cluster.UniqueName, purpose, KeptPurposeBackups, request.SnapshotId);
            return backup;
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
    }

    // A running cluster, copied so that a restore is a crash at the registry copy time: save-all pins the
    // newest saves against retention, the Gateway copies its registry, then each Host streams its runtime,
    // the Gateway Host first. Saves are write-once and catalogued only once complete, so every save the
    // registry copy names is copied whole, and newer files are uncatalogued and ignored by recovery.
    // No lifecycle gate: a stop or an emergency shutdown must not wait for the copy. Hosts refuse to
    // activate or restore a cluster while they copy it.
    internal async Task<ClusterBackup> CaptureOnlineCoreAsync(ClusterDefinition cluster, ClusterBackupRequest request, string key,
        long bytesPerSecond, CancellationToken token, IProgress<string>? progress = null)
    {
        OperationStageProgress.Report(progress, 1, 3, "Checking the running cluster and saving its registry…");
        if (request.SnapshotId == Guid.Empty || !request.AllowCrashConsistent || bytesPerSecond <= 0
            || cluster.GoalState != DedicatedServerGoalState.On || cluster.ActiveDeployment is null || cluster.Gateway is null
            || cluster.PendingDeploymentHash is not null || cluster.PendingRestoreHash is not null
            || cluster.Update is { Phase: not ClusterUpdatePhase.Complete })
            throw new InvalidOperationException("An online backup requires an explicit crash-consistent request, goal On and a complete managed deployment.");
        string destination = Path.Combine(Root(cluster.UniqueName), request.SnapshotId.ToString("N"));
        if (Directory.Exists(destination))
        {
            var existing = Verify(destination, cluster.UniqueName);
            if (existing.Deployment.GetLifecycleId() != cluster.GetLifecycleId())
                throw new InvalidOperationException("Snapshot ID belongs to a different lifecycle.");
            await ReleaseHostCopiesAsync(existing, token);
            return existing;
        }
        var capabilities = (await gateway.GetCapabilitiesAsync(cluster, token)).Data;
        if (!capabilities.Operations.Contains("POST " + Admin.AdminProtocol.RoutePrefix + "/registry-backups"))
            throw new InvalidOperationException("This cluster's Gateway cannot copy its registry while it runs. Update the cluster to get online backups.");
        var phase = (await gateway.GetStatusAsync(cluster, token)).Data.Phase;
        if (phase != Admin.ClusterPhase.Serving)
            throw new InvalidOperationException($"An online backup needs a serving cluster; this one is {phase}.");
        // The Gateway steps follow the attempt, so a retry after a failure runs them again.
        string gatewayKey = "quasar-backup-" + Convert.ToHexString(SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(cluster.UniqueName + ":" + key)))[..32].ToLowerInvariant();
        await RunGatewayAsync(cluster, "save-all", new Admin.SaveAllRequest(), gatewayKey + "-save", token);
        var copy = await RunGatewayAsync(cluster, "registry-backups", new { ttlHours = 6 }, gatewayKey + "-registry", token);
        string artifactId = copy.Result?.GetValueOrDefault("artifactId") ?? throw new InvalidDataException("The Gateway's registry copy has no artifact.");
        Directory.CreateDirectory(Root(cluster.UniqueName));
        string staging = Path.Combine(Root(cluster.UniqueName), ".capture-" + request.SnapshotId.ToString("N"));
        bool stored = false;
        try
        {
            var descriptor = (await gateway.GetArtifactAsync(cluster, artifactId, token)).Data;
            if (descriptor.ArtifactId != artifactId || descriptor.FileChecksums.Count != 1
                || !descriptor.FileChecksums.TryGetValue("registry.db", out var registrySha256))
                throw new InvalidDataException("The Gateway's registry copy is not a single registry database.");
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            Directory.CreateDirectory(staging);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(staging, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            // Not the stopped lifecycle: conversion, which starts from a stopped cut, refuses this capture.
            string fence = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                "online:" + request.SnapshotId.ToString("N")))).ToLowerInvariant();
            var snapshots = new List<HostContract.HostSnapshot>();
            foreach (var host in cluster.ActiveDeployment.Hosts.OrderByDescending(h => h.Deployment.Gateway is not null))
            {
                bool owner = host.Deployment.Gateway is not null;
                var target = Target(cluster, host);
                OperationStageProgress.Report(progress, 2, 3, $"Copying snapshot from host {host.HostId} ({snapshots.Count + 1} of {cluster.ActiveDeployment.Hosts.Length})…");
                var snapshot = (await hosts.CaptureSnapshotAsync(target, new(cluster.UniqueName, request.SnapshotId,
                    host.Deployment.BundleManifestSha256, fence, Online: true, RegistryArtifactId: owner ? artifactId : null,
                    RegistrySha256: owner ? registrySha256 : null, BytesPerSecond: bytesPerSecond), token)).Data;
                if (snapshot.ClusterId != cluster.UniqueName || snapshot.HostId != host.HostId
                    || snapshot.SnapshotId != request.SnapshotId || snapshot.Revision != cluster.ActiveDeployment.Revision
                    || snapshot.BundleManifestSha256 != host.Deployment.BundleManifestSha256)
                    throw new InvalidDataException("Host snapshot does not match the running deployment.");
                await StoreArchiveAsync(target, snapshot, Path.Combine(staging, FileName(snapshot.HostId)), token);
                snapshots.Add(snapshot);
            }
            OperationStageProgress.Report(progress, 3, 3, "Verifying and storing the backup…");
            var backup = new ClusterBackup(request.SnapshotId, cluster.UniqueName, DateTimeOffset.UtcNow,
                Admin.ExportConsistency.CrashConsistent, cluster.Clone(), snapshots.ToArray(), request.Automatic, Online: true);
            await File.WriteAllBytesAsync(Path.Combine(staging, "backup.json"), JsonSerializer.SerializeToUtf8Bytes(backup, Json), token);
            Verify(staging, cluster.UniqueName);
            Directory.Move(staging, destination);
            stored = true;
            await ReleaseStoredAsync(backup, token);
            return backup;
        }
        // SE-1351: a Quasar stop can break the Host request before the token says so (a tunnel closing), which
        // read as host_timeout. It is an interruption: the scheduler retries it once Quasar is back.
        catch (Exception error) when (!stored && error is not OperationCanceledException && Stopping.IsCancellationRequested)
        {
            throw new OperationCanceledException("Quasar stopped during the backup.", error, Stopping);
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            try
            {
                // SE-1351: only a stored, verified backup tells the Gateway it is done; that time runs the nodes'
                // bot ship cleanup. A failed or interrupted copy only ends the retention hold.
                await gateway.MutateAsync(cluster, "artifacts/" + Uri.EscapeDataString(artifactId) + (stored ? "?backup=stored" : ""),
                    HttpMethod.Delete, null, gatewayKey + (stored ? "-release-stored" : "-release"), CancellationToken.None);
            }
            // It expires on its own; a cluster stopped during the copy cannot release it now.
            catch (Exception error) when (error is ClusterGatewayException or HttpRequestException or TaskCanceledException)
            {
                logger?.LogWarning("Registry copy {Artifact} of cluster {Cluster} was not released: {Message}", artifactId, cluster.UniqueName, error.Message);
            }
        }
    }

    private async Task<Admin.AdminOperation> RunGatewayAsync(ClusterDefinition cluster, string route, object body, string key, CancellationToken token)
    {
        var operation = (await gateway.MutateAsync(cluster, route, HttpMethod.Post, body, key, token)).Data;
        var deadline = DateTimeOffset.UtcNow + GatewayStepTimeout;
        while (operation.State == Admin.AdminOperationState.Running)
        {
            if (DateTimeOffset.UtcNow > deadline)
                throw new InvalidOperationException($"The Gateway's {route} did not finish within {GatewayStepTimeout.TotalMinutes:0} minutes.");
            await Task.Delay(TimeSpan.FromSeconds(1), token);
            operation = (await gateway.GetOperationAsync(cluster, operation.OperationId, token)).Data;
        }
        if (operation.State == Admin.AdminOperationState.Failed)
            throw new InvalidOperationException($"The Gateway's {route} failed: {operation.Error?.Code}: {operation.Error?.Message}");
        return operation;
    }

    // Conversion works against this verified stopped cut, never a live Host runtime.
    internal async Task<Dictionary<string, string>> ExtractConversionSnapshotAsync(ClusterBackup backup, string destination, CancellationToken token)
    {
        string source = Path.Combine(Root(backup.ClusterId), backup.SnapshotId.ToString("N"));
        Verify(source, backup.ClusterId);
        Directory.CreateDirectory(destination);
        Quasar.ClusterDeployment.ClusterWorldFiles.Private(destination);
        var roots = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var host in backup.Hosts)
        {
            string root = Path.Combine(destination, Path.GetFileNameWithoutExtension(FileName(host.HostId)));
            if (Directory.Exists(root)) Directory.Delete(root, true); // Derived copy of the retained verified backup.
            Directory.CreateDirectory(root);
            using var input = ClusterBackupStore.Open(Root(backup.ClusterId), Path.Combine(source, FileName(host.HostId)));
            using var reader = new System.Formats.Tar.TarReader(input);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            long total = 0;
            while (await reader.GetNextEntryAsync(cancellationToken: token) is { } entry)
            {
                string name = entry.Name.TrimEnd('/');
                Quasar.ClusterDeployment.ClusterWorldFiles.Relative(name);
                if (!seen.Add(name) || seen.Count > 200_000 || (total += entry.Length) > host.ArchiveBytes
                    || entry.EntryType is not (System.Formats.Tar.TarEntryType.RegularFile or System.Formats.Tar.TarEntryType.Directory))
                    throw new InvalidDataException("Invalid snapshot entry.");
                string path = Path.Combine(root, name);
                if (entry.EntryType == System.Formats.Tar.TarEntryType.Directory) Directory.CreateDirectory(path);
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    using var output = new FileStream(path, FileMode.CreateNew);
                    if (entry.DataStream is not null) await entry.DataStream.CopyToAsync(output, token);
                }
            }
            using var manifest = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(root, "snapshot.json"), token));
            var metadata = manifest.RootElement;
            if (metadata.GetProperty("clusterId").GetString() != backup.ClusterId
                || metadata.GetProperty("hostId").GetString() != host.HostId
                || metadata.GetProperty("snapshotId").GetGuid() != backup.SnapshotId
                || metadata.GetProperty("revision").GetString() != host.Revision
                || metadata.GetProperty("bundleManifestSha256").GetString() != host.BundleManifestSha256
                || metadata.GetProperty("captureFence").GetString() != backup.Deployment.GetLifecycleId())
                throw new InvalidDataException("Snapshot conversion identity mismatch.");
            var expected = metadata.GetProperty("files").Deserialize<Dictionary<string, string>>()!;
            var actual = await Quasar.ClusterDeployment.ClusterDeploymentFiles.InspectAsync(Path.Combine(root, "runtime"), token);
            if (expected.Count != actual.Count || actual.Any(p => !expected.TryGetValue("runtime/" + p.Key, out var hash)
                || !p.Value.Sha256.Equals(hash, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Snapshot conversion inventory mismatch.");
            roots.Add(host.HostId, Path.Combine(root, "runtime"));
        }
        return roots;
    }

    // SE-1405, SE-2419: the backup is complete once stored, so releasing the Hosts' copies must not fail it. A
    // release hashes the whole archive first, over a minute for a 37 GB one, so a Quasar stop or a Host busy
    // with a stop or another capture often breaks it. The Host collects an unreleased copy itself after a day.
    private async Task ReleaseStoredAsync(ClusterBackup backup, CancellationToken token)
    {
        try { await ReleaseHostCopiesAsync(backup, token); }
        catch (Exception error)
        {
            logger?.LogWarning("Backup {Snapshot} of cluster {Cluster} is stored, but a Host kept its copy: {Message}",
                backup.SnapshotId, backup.ClusterId, error.Message);
        }
    }

    private async Task ReleaseHostCopiesAsync(ClusterBackup backup, CancellationToken token)
    {
        foreach (var host in backup.Deployment.ActiveDeployment!.Hosts)
            await hosts.ReleaseSnapshotAsync(Target(backup.Deployment, host), backup.Hosts.Single(s => s.HostId == host.HostId), token);
    }

    public Task<ClusterOperation> PrepareRestoreAsync(string clusterId, Guid snapshotId, Guid restoreId,
        string key, string actor, CancellationToken token, string? dependencies = null, IProgress<string>? progress = null)
    {
        bool backupDependencies = BackupDependencies(dependencies);
        return operations.ExecuteAsync(clusterId, "cluster.backup.prepare-restore", key, actor,
            new { snapshotId, restoreId, dependencies = backupDependencies ? "backup" : "current" },
            async ct => new Admin.AdminEnvelope<ClusterRestoreRequest>(Admin.AdminProtocol.Version, DateTimeOffset.UtcNow,
                await catalog.WithLifecycleAsync(clusterId,
                    cluster => PrepareRestoreCoreAsync(cluster, snapshotId, restoreId, actor, ct,
                        backupDependencies: backupDependencies, progress: progress), ct)), token);
    }

    // SE-1988: a restore brings back the world. It runs on the cluster's current package and dependency freeze
    // unless the backup's own are asked for, so it never rolls the game back unasked.
    internal static bool BackupDependencies(string? dependencies) => dependencies switch
    {
        null or "" or "current" => false,
        "backup" => true,
        _ => throw new InvalidDataException("Dependencies must be current or backup."),
    };

    /// <summary>
    /// Prepares and restores a backup in one operation that runs apart from the request that started it, so a client
    /// timeout or disconnect does not cancel it (SE-1988). Poll the operation for the result. When the cluster has an
    /// interrupted restore of the same backup, this resumes it with its original preparation.
    /// </summary>
    public Task<ClusterOperation> StartRestoreAsync(string clusterId, ClusterRestoreRunRequest request, string key, string actor)
    {
        if (request.SnapshotId == Guid.Empty) throw new InvalidDataException("A backup snapshot ID is required.");
        string? dependencies = BackupDependencies(request.Dependencies) ? "backup" : null;
        return operations.StartAsync(clusterId, "cluster.backup.restore-run", key, actor, request, async ct =>
        {
            var prepared = InterruptedRestore(clusterId, request.SnapshotId);
            if (prepared is null)
                prepared = Completed<ClusterRestoreRequest>(await PrepareRestoreAsync(clusterId, request.SnapshotId,
                    Guid.NewGuid(), "run-" + Guid.NewGuid().ToString("N"), actor, ct, dependencies));
            var active = Completed<ClusterActiveRevision>(await RestoreAsync(clusterId, prepared,
                "run-" + Guid.NewGuid().ToString("N"), actor, ct));
            return new Admin.AdminEnvelope<ClusterActiveRevision>(Admin.AdminProtocol.Version, DateTimeOffset.UtcNow, active);
        }, Stopping);
    }

    // The preparation of the cluster's interrupted restore of this backup, from its operation record.
    private ClusterRestoreRequest? InterruptedRestore(string clusterId, Guid snapshotId)
    {
        if (catalog.GetCluster(clusterId)?.PendingRestoreHash is not { } pending) return null;
        return operations.List(clusterId, "cluster.backup.prepare-restore")
            .Where(o => o.State == ClusterOperationState.Succeeded).Select(operations.WithResult).Where(o => o.Result is not null)
            .Select(o => o.Result!.Value.Deserialize<ClusterRestoreRequest>(Json))
            .FirstOrDefault(r => r is not null && r.SnapshotId == snapshotId && RequestHash(r) == pending);
    }

    private static T Completed<T>(ClusterOperation operation) => operation.State == ClusterOperationState.Succeeded
        ? operation.Result!.Value.Deserialize<T>(Json) ?? throw new InvalidDataException("The operation returned no result.")
        : throw new ClusterOperationConflictException(409, operation.Error?.Code ?? "operation_failed",
            operation.Error?.Message ?? "The operation failed.");

    private static string RequestHash(ClusterRestoreRequest request) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, Json)));

    internal async Task<ClusterRestoreRequest> PrepareRestoreCoreAsync(
        ClusterDefinition cluster,
        Guid snapshotId,
        Guid restoreId,
        string actor,
        CancellationToken token,
        Guid? updateId = null,
        bool backupDependencies = false, IProgress<string>? progress = null
    )
    {
        OperationStageProgress.Report(progress, 1, 3, "Checking the saved backup and deployment…");
        if (snapshotId == Guid.Empty || restoreId == Guid.Empty || cluster.GoalState != DedicatedServerGoalState.Off
            || cluster.ActiveDeployment is null || cluster.PendingDeploymentHash is not null && updateId is null
            || cluster.PendingRestoreHash is not null || !RevertsOrIsSettled(cluster, updateId))
            throw new InvalidOperationException("Prepare a restore only for a stopped, settled managed cluster.");
        if (dependencies is null || credentials is null)
            throw new InvalidOperationException("Restore preparation services are unavailable.");
        await StopGatewayForRestoreAsync(cluster, token);
        var backup = Verify(Path.Combine(Root(cluster.UniqueName), snapshotId.ToString("N")), cluster.UniqueName);
        var provenance = backup.Deployment.ActiveDeployment?.Provenance
            ?? throw new InvalidDataException("The backup has no active deployment provenance.");
        var original = provenance.Preparation;
        if (backup.Deployment.ActiveDeployment!.Revision != ClusterDependencyService.DeploymentRevision(original))
            throw new InvalidDataException("Backup preparation does not identify the saved deployment.");
        string inputsSha256 = original.InputsSha256;
        byte[]? currentInputs = null;
        if (backupDependencies)
        {
            var source = backup.Deployment.Clone();
            source.PackageSelection = provenance.PackageSelection;
            source.DependencyManifestSha256 = provenance.DependencyManifestSha256;
            var inputs = await dependencies.GetDeploymentInputsAsync(source, token);
            if (Quasar.ClusterDeployment.ClusterDeploymentFiles.Hash(JsonSerializer.SerializeToUtf8Bytes(inputs, Json)) != original.InputsSha256)
                throw new InvalidDataException("Backup installation inputs are no longer available or verified.");
        }
        else
        {
            // The backup's specification (topology, profile, mods) fits its data; only the installation is the
            // current one, the way an update would run the same data.
            if (cluster.PackageSelection is null || cluster.DependencyManifestSha256 is null)
                throw new InvalidOperationException("The cluster has no package and dependency freeze selected; restore with the backup's dependencies instead.");
            // A release that runs world units only cannot start a backup taken before the world was converted.
            if (packages is not null && await packages.RunsUnitsOnlyAsync(cluster.PackageSelection, token) == true
                && await packages.RunsUnitsOnlyAsync(provenance.PackageSelection, token) == false)
                throw new InvalidOperationException("This backup holds a world from before world units, which the selected cluster release "
                    + "cannot read. Restore it with the backup's dependencies (Quasar cluster restore ... --dependencies backup), "
                    + "then apply the newer release as a managed update.");
            var inputs = await dependencies.GetDeploymentInputsAsync(cluster, token);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(inputs, Json);
            inputsSha256 = Quasar.ClusterDeployment.ClusterDeploymentFiles.Hash(bytes);
            if (inputsSha256 != original.InputsSha256) currentInputs = bytes;
            RequireMatchingPluginConfigurations(cluster, original.SpecificationJson, inputsSha256);
        }
        string generation = restoreId.ToString("N");
        string purpose = "restore:" + generation + ":";
        string owner = "cluster:" + cluster.UniqueName;
        string Ref(string name) => HostContract.ManagedCredentialReference.Cluster(cluster.UniqueName, purpose + name);
        string Secret(string name) => credentials.Resolve(credentials.Create(owner, purpose + name))!;
        string admin = Secret("admin"), join = Secret("join");
        // SE-2631: the revert of an update that added or removed host machines restores the backup's inventory.
        if (updateId is null && !original.Hosts.Select(h => h.HostId).Order(StringComparer.Ordinal)
                .SequenceEqual(cluster.ActiveDeployment.Hosts.Select(h => h.HostId).Order(StringComparer.Ordinal)))
            throw new InvalidDataException("Backup Host inventory differs from the active cluster.");
        var executor = original.Hosts.ToDictionary(h => h.HostId, h => Secret("executor:" + h.HostId));
        var values = new HostContract.HostManagedCredentials(cluster.UniqueName, admin, join, executor, generation);
        var spec = JsonNode.Parse(original.SpecificationJson)!.AsObject();
        spec["joinTokenEnvironmentVariable"] = Ref("join");
        spec["adminTokenEnvironmentVariable"] = Ref("admin");
        spec["adminTokensFileEnvironmentVariable"] = Ref("token-file");
        foreach (var host in spec["hosts"]!.AsArray())
        {
            string id = host!["id"]!.GetValue<string>();
            if (!executor.ContainsKey(id)) throw new InvalidDataException("Backup Host inventory differs from the active cluster.");
            host["executorTokenEnvironmentVariable"] = Ref("executor:" + id);
        }
        if (currentInputs is not null) ClusterConversionService.AddSharedStorage(spec);
        string specification = spec.ToJsonString();
        var preparedHosts = new List<ClusterPreparationHost>();
        string workspace = Path.Combine(MagnetarPaths.GetQuasarDirectory(), "ClusterUpdates", "restore-" + generation);
        try
        {
            foreach (var old in original.Hosts)
            {
                OperationStageProgress.Report(progress, 2, 3, $"Preparing restore credentials and files on host {old.HostId}…");
                var active = SavedHost(cluster, backup, old.HostId, updateId);
                var target = Target(cluster, active);
                await hosts.InstallCredentialsAsync(target, values, token);
                string installation = old.InstallationDirectory;
                if (currentInputs is not null)
                {
                    Directory.CreateDirectory(workspace);
                    Quasar.ClusterDeployment.ClusterWorldFiles.Private(workspace);
                    var remote = await ClusterUpdatePreparationService.TransferInstallationAsync(hosts, target, old.HostId,
                        cluster.Preparation?.InputsSha256 ?? original.InputsSha256, Guid.NewGuid(), currentInputs, inputsSha256,
                        Path.Combine(workspace, "installation.tar"), token, null);
                    if (remote.HostId != old.HostId) throw new InvalidDataException("Transfer returned another Host identity.");
                    installation = remote.Directory;
                }
                preparedHosts.Add(old with { CommandUrl = active.CommandUrl,
                    TokenEnvironmentVariable = active.TokenEnvironmentVariable,
                    ExecutorTokenEnvironmentVariable = Ref("executor:" + old.HostId),
                    InstallationDirectory = installation,
                    ConfigurationDirectory = Path.Combine(Path.GetDirectoryName(old.ConfigurationDirectory)!, "restore-" + generation) });
            }
        }
        finally { if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true); }
        var preparation = original with { InputsSha256 = inputsSha256, SpecificationJson = specification, Hosts = preparedHosts.ToArray() };
        OperationStageProgress.Report(progress, 3, 3, "Validating the restore deployment…");
        var staged = await deployments.PrepareAsync(cluster.UniqueName, preparation,
            "restore-prepare-" + generation, actor, token);
        if (staged.State != ClusterOperationState.Succeeded)
            throw new InvalidOperationException(staged.Error?.Message ?? "Restore preparation failed.");
        var deployment = staged.Result!.Value.Deserialize<ClusterDeploymentRequest>(Json)
            ?? throw new InvalidDataException("Restore preparation returned no deployment.");
        return new(snapshotId, restoreId, deployment);
    }

    /// <summary>SE-2031: the backup's specification carries each plugin's canonical configuration, its schema and
    /// defaults as the backup's plugin builds made them. On another dependency freeze a plugin whose build changed
    /// them refuses that configuration, so every node fails its managed plugin inventory and restarts in a loop.
    /// The current freeze's own canonical configurations are in the preparation made for it, when there is one:
    /// a restore whose plugins would not match them is refused before it changes anything.</summary>
    internal static void RequireMatchingPluginConfigurations(ClusterDefinition cluster, string backupSpecification, string inputsSha256)
    {
        var current = new[] { cluster.Preparation, cluster.ActiveDeployment?.Provenance?.Preparation }
            .FirstOrDefault(p => p?.InputsSha256 == inputsSha256);
        if (current is null) return;
        var differ = PluginConfigurationDifferences(backupSpecification, current.SpecificationJson);
        if (differ.Count != 0)
            throw new InvalidOperationException("The cluster's current plugin builds expect other configuration than the backup holds ("
                + string.Join(", ", differ) + "); its nodes would restart in a loop. Restore with the backup's dependencies "
                + "(--dependencies backup), which brings back the plugin builds the backup ran.");
    }

    /// <summary>The plugin configuration types whose schema or defaults differ between two specifications, and
    /// those only one of them has. Values may differ: they are the restored settings.</summary>
    internal static List<string> PluginConfigurationDifferences(string backupSpecification, string currentSpecification)
    {
        static Dictionary<string, JsonNode?> Shapes(string specification)
        {
            var shapes = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
            if (JsonNode.Parse(specification)?["pluginConfigurations"] is not JsonObject plugins) return shapes;
            foreach (var (id, plugin) in plugins)
            {
                if (plugin is not JsonObject entry) continue;
                var configs = entry["configurations"] is JsonArray array ? array.OfType<JsonObject>() : [entry];
                foreach (var config in configs)
                {
                    var shape = config["configuration"]?.DeepClone() as JsonObject;
                    shape?.Remove("values");
                    shapes[config["configType"]?.GetValue<string>() ?? id] = shape;
                }
            }
            return shapes;
        }
        var backup = Shapes(backupSpecification);
        var current = Shapes(currentSpecification);
        return backup.Keys.Union(current.Keys, StringComparer.OrdinalIgnoreCase)
            .Where(type => !backup.TryGetValue(type, out var saved) || !current.TryGetValue(type, out var now)
                || !JsonNode.DeepEquals(saved, now))
            .Order(StringComparer.Ordinal).ToList();
    }

    public Task<ClusterOperation> RestoreAsync(string clusterId, ClusterRestoreRequest request, string key, string actor, CancellationToken token, IProgress<string>? progress = null) =>
        operations.ExecuteAsync(clusterId, "cluster.backup.restore", key, actor, request,
            async ct => new Admin.AdminEnvelope<ClusterActiveRevision>(Admin.AdminProtocol.Version, DateTimeOffset.UtcNow,
                await catalog.WithLifecycleAsync(clusterId, cluster => RestoreCoreAsync(cluster, request, ct, progress: progress), ct)), token);

    // A failed update reverts through the operator's own restore path; nothing else may run during an update.
    private static bool RevertsOrIsSettled(ClusterDefinition cluster, Guid? updateId) =>
        cluster.Update is not { Phase: not ClusterUpdatePhase.Complete } update
        || update.Phase == ClusterUpdatePhase.Reverting && update.Id == updateId;

    /// <summary>SE-2011: the Off goal stops a Gateway only after it has drained, and the Host keeps its goal On
    /// until then. A Gateway stuck before Serving (a failed start) never drains, and the Host respawns it whenever it
    /// dies, so the restore's activation found it running and refused. A restore replaces the runtime data, so it
    /// stops the live Gateway itself with a fenced Off naming that process, which also ends the Host's respawns.</summary>
    internal async Task StopGatewayForRestoreAsync(ClusterDefinition cluster, CancellationToken token)
    {
        if (cluster.Gateway is null || cluster.ActiveDeployment is null) return;
        HostContract.HostStatus host = (await hosts.GetStatusAsync(cluster, token)).Data;
        HostContract.GatewayStatus? current = host.Gateways?.FirstOrDefault(gateway =>
            string.Equals(gateway.ClusterId, cluster.UniqueName, StringComparison.OrdinalIgnoreCase));
        if (current is null
            || current is { Goal: HostContract.GatewayGoal.Off, Observed: HostContract.GatewayObservedState.Missing })
            return;
        await hosts.RequireNodesStoppedAsync(cluster, token);
        HostContract.GatewayStopFence? fence = current is { ProcessId: { } processId, LaunchedAt: { } launchedAt }
            ? new HostContract.GatewayStopFence(processId, launchedAt)
            : null;
        HostContract.GatewayStatus stopped = (await hosts.ApplyGatewayAsync(cluster, cluster.Gateway with
        {
            ClusterId = cluster.UniqueName,
            Goal = HostContract.GatewayGoal.Off,
            StartGeneration = current.StartGeneration,
            StopFence = fence,
            Ports = [.. cluster.Gateway.Ports],
        }, token)).Data;
        if (stopped.Observed != HostContract.GatewayObservedState.Missing)
            throw new InvalidOperationException("The Gateway could not be stopped for the restore: "
                + (stopped.Failure ?? stopped.Observed.ToString()));
    }

    internal async Task<ClusterActiveRevision> RestoreCoreAsync(
        ClusterDefinition cluster,
        ClusterRestoreRequest request,
        CancellationToken token,
        Guid? updateId = null, IProgress<string>? progress = null
    )
    {
        OperationStageProgress.Report(progress, 1, 3, "Verifying the backup and stopped deployment…");
        if (!RevertsOrIsSettled(cluster, updateId) || request.RestoreId == Guid.Empty || cluster.GoalState != DedicatedServerGoalState.Off || cluster.ActiveDeployment is null)
            throw new InvalidOperationException("Restore requires a restore ID and a stopped managed cluster.");
        string hash = RequestHash(request);
        if (cluster.LastRestoreHash == hash && cluster.ActiveDeployment.Revision == request.Deployment.Revision)
        {
            if (cluster.PreviousDeployment is null
                && cluster.ActiveDeployment.Provenance?.Preparation is { } activePreparation
                && ClusterDependencyService.DeploymentRevision(activePreparation) == request.Deployment.Revision)
                return cluster.ActiveDeployment;
            var saved = Verify(Path.Combine(Root(cluster.UniqueName), request.SnapshotId.ToString("N")), cluster.UniqueName);
            await catalog.RecordRestoredProvenanceAsync(cluster.UniqueName, request.Deployment.Revision,
                saved.Deployment, RestoredProfileId(saved), RestoredStop(saved), token);
            return catalog.GetCluster(cluster.UniqueName)!.ActiveDeployment!;
        }
        string directory = Path.Combine(Root(cluster.UniqueName), request.SnapshotId.ToString("N"));
        var backup = Verify(directory, cluster.UniqueName);
        if (backup.Deployment.ActiveDeployment?.Provenance is null)
            throw new InvalidDataException("The backup has no active deployment provenance; restore cannot verify its saved package and dependencies.");
        if (!backup.Hosts.Select(h => h.HostId).Order().SequenceEqual(request.Deployment.Hosts.Select(h => h.HostId).Order())
            || updateId is null && !backup.Hosts.Select(h => h.HostId).Order().SequenceEqual(cluster.ActiveDeployment.Hosts.Select(h => h.HostId).Order()))
            throw new InvalidDataException("Restore must retain the complete saved Host inventory.");

        if (cluster.PendingRestoreHash is { } pending && pending != hash)
            throw new InvalidOperationException("Resume the original interrupted restore before requesting another.");
        bool update = updateId is not null;
        await StopGatewayForRestoreAsync(cluster, token);
        await deployments.ActivateCoreAsync(cluster, request.Deployment, token, restore: true, dryRun: true, update: update, supersede: update);
        var prepared = new List<(ClusterDefinition Target, HostContract.HostSnapshotRestore Request)>();
        foreach (var host in backup.Hosts.Select(h => SavedHost(cluster, backup, h.HostId, updateId)))
        {
            OperationStageProgress.Report(progress, 2, 3, $"Transferring and checking the snapshot on host {host.HostId}…");
            var candidate = request.Deployment.Hosts.Single(h => h.HostId == host.HostId);
            if (candidate.CommandUrl != host.CommandUrl || candidate.TokenEnvironmentVariable != host.TokenEnvironmentVariable)
                throw new InvalidDataException("Restore cannot relocate Hosts.");
            var target = Target(cluster, host);
            var snapshot = backup.Hosts.Single(h => h.HostId == host.HostId);
            var gate = Store(cluster.UniqueName);
            await gate.WaitAsync(token);
            try
            {
                await using var archive = ClusterBackupStore.Open(Root(cluster.UniqueName), Path.Combine(directory, FileName(host.HostId)));
                await hosts.TransferSnapshotAsync(target, snapshot, Path.Combine(directory, FileName(host.HostId)), true, token, archive);
            }
            finally { gate.Release(); }
            var restore = new HostContract.HostSnapshotRestore(cluster.UniqueName, request.RestoreId, request.SnapshotId,
                snapshot.ArchiveSha256, candidate.Activation.BundleManifestPath, candidate.Activation.BundleManifestSha256,
                candidate.Activation.ExecutorTokenEnvironmentVariable);
            await hosts.RestoreSnapshotAsync(target, restore, token, preview: true);
            prepared.Add((target, restore));
        }
        OperationStageProgress.Report(progress, 3, 3, "Restoring host snapshots and activating the deployment…");
        await catalog.RecordPendingDeploymentAsync(cluster, hash, token, restore: true);
        await operations.FenceGatewayOperationsForRestoreAsync(cluster.UniqueName, token);
        foreach (var (target, restore) in prepared) await hosts.RestoreSnapshotAsync(target, restore, token);
        var active = await deployments.ActivateCoreAsync(cluster, request.Deployment, token, restore: true, update: update, supersede: update);
        await catalog.RecordRestoredProvenanceAsync(cluster.UniqueName, active.Revision, backup.Deployment,
            RestoredProfileId(backup), RestoredStop(backup), token);
        return catalog.GetCluster(cluster.UniqueName)!.ActiveDeployment!;
    }

    // SE-1988: a backup of a cleanly stopped cluster holds the Registry of that clean Down, and nothing has run since the
    // restore, so the restored cluster is as cleanly down as it was then: deployable and startable without recovery.
    // A crash-consistent copy proves nothing, so that restore still needs explicit recovery.
    internal static ClusterActivationProof? RestoredStop(ClusterBackup backup)
    {
        var saved = backup.Deployment;
        return backup.Consistency != Admin.ExportConsistency.Quiescent ? null
            : new(string.Empty, saved.HasCleanShutdownProof() ? saved.ShutdownProof!.CleanShutdownAt
                : saved.HasActivationProof() ? saved.ActivationProof!.CleanShutdownAt : null);
    }

    private string RestoredProfileId(ClusterBackup backup)
    {
        if (profiles is null) return backup.Deployment.ConfigProfileId;
        var profile = profiles.GetProfile(backup.Deployment.ConfigProfileId);
        return profile is not null && profile.UpdatedAtUtc <= backup.Deployment.ActiveDeployment!.ActivatedAt
            ? profile.ConfigProfileId : string.Empty;
    }

    /// <summary>The active revision of a host in the backup. The revert of an update that removed it (SE-2631) finds it in
    /// the backup's deployment; it stays attached until that update completes.</summary>
    private static ClusterHostRevision SavedHost(ClusterDefinition cluster, ClusterBackup backup, string hostId, Guid? updateId) =>
        cluster.ActiveDeployment!.Hosts.SingleOrDefault(h => h.HostId == hostId)
        ?? (updateId is not null ? backup.Deployment.ActiveDeployment?.Hosts.SingleOrDefault(h => h.HostId == hostId) : null)
        ?? throw new InvalidDataException("Restore must retain the complete saved Host inventory.");

    private static ClusterDefinition Target(ClusterDefinition cluster, ClusterHostRevision host)
    { var target = cluster.Clone(); target.HostCommandUrl = host.CommandUrl; target.HostCommandTokenEnvironmentVariable = host.TokenEnvironmentVariable; return target; }
    private static string FileName(string host) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(host))) + ".tar";
    private static ClusterBackup Read(string path) => JsonSerializer.Deserialize<ClusterBackup>(File.ReadAllBytes(path), Json)
        ?? throw new InvalidDataException("Backup manifest is empty.");
    private static ClusterBackup Verify(string directory, string clusterId, IReadOnlySet<string>? sealedHosts = null)
    {
        var backup = Read(Path.Combine(directory, "backup.json"));
        if (backup.ClusterId != clusterId || backup.Hosts.Length == 0
            || backup.Hosts.Select(h => h.HostId).Distinct().Count() != backup.Hosts.Length)
            throw new InvalidDataException("Backup identity or inventory is invalid.");
        foreach (var host in backup.Hosts.Where(h => sealedHosts?.Contains(h.HostId) != true))
        {
            // A tar file before SE-1349, a skeleton and the cluster's objects since.
            using var input = ClusterBackupStore.Open(Path.GetDirectoryName(Path.GetFullPath(directory))!, Path.Combine(directory, FileName(host.HostId)));
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[1024 * 1024];
            long length = 0;
            for (int read; (read = input.Read(buffer)) > 0; length += read) hash.AppendData(buffer, 0, read);
            if (length != host.ArchiveBytes || !Convert.ToHexString(hash.GetHashAndReset()).Equals(host.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Backup archive checksum mismatch.");
        }
        return backup;
    }
}

// Online copies a running cluster (crash-consistent, so AllowCrashConsistent is required too).
public sealed record ClusterBackupRequest(Guid SnapshotId, bool AllowCrashConsistent = false, bool Automatic = false, bool Online = false);
public sealed record ClusterRestorePreparationRequest(Guid SnapshotId, Guid RestoreId, string? Dependencies = null);
/// <summary>Prepare and restore in one background operation. Dependencies: current (default) or backup.</summary>
public sealed record ClusterRestoreRunRequest(Guid SnapshotId, string? Dependencies = null);
public sealed record ClusterRestoreRequest(Guid SnapshotId, Guid RestoreId, ClusterDeploymentRequest Deployment);
public sealed record ClusterBackup(Guid SnapshotId, string ClusterId, DateTimeOffset CreatedAt, Admin.ExportConsistency Consistency,
    ClusterDefinition Deployment, HostContract.HostSnapshot[] Hosts, bool Automatic, bool Online = false, string? Purpose = null);
