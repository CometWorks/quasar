using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Magnetar.Protocol.Runtime;
using Quasar.Models;

namespace Quasar.Services;

public sealed record ClusterAdministrationSettings(string DisplayName, int ShutdownGracePeriodSeconds);

public sealed class ClusterCatalog : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };
    private static readonly Regex UniqueNameRegex = new("^[a-zA-Z0-9_-]+$", RegexOptions.Compiled);
    private readonly object _sync = new();
    private readonly ILogger<ClusterCatalog> _logger;
    private readonly string _directory;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _lifecycleGates = new(StringComparer.OrdinalIgnoreCase);
    private List<ClusterDefinition> _clusters;
    private ChildFileWatcher? _watcher;

    public ClusterCatalog(ILogger<ClusterCatalog> logger, IConfiguration configuration)
    {
        _logger = logger;
        _directory = configuration["Quasar:ClusterCatalogPath"] ?? MagnetarPaths.GetQuasarClustersDirectory();
        _clusters = Load();
        StartWatching();
    }

    public event Action? Changed;

    // Serialize the reference check with cluster writes; removal must preserve all deployment inputs.
    internal async Task WithoutHostReferencesAsync(EnrolledClusterHost host, Action remove, CancellationToken token)
    {
        await _writeGate.WaitAsync(token);
        try
        {
            bool Matches(string id, string url, string credential) => id == host.Id
                || string.Equals(url.TrimEnd('/'), host.CommandUrl, StringComparison.OrdinalIgnoreCase)
                || credential == host.CredentialReference;
            var referenced = GetClusters().Where(c => Matches("", c.HostCommandUrl, c.HostCommandTokenEnvironmentVariable)
                || c.ActiveDeployment?.Hosts.Any(h => Matches(h.HostId, h.CommandUrl, h.TokenEnvironmentVariable)) == true
                || c.PreviousDeployment?.Hosts.Any(h => Matches(h.HostId, h.CommandUrl, h.TokenEnvironmentVariable)) == true
                || c.Preparation?.Hosts.Any(h => Matches(h.HostId, h.CommandUrl, h.TokenEnvironmentVariable)) == true
                || c.PreparedDeployment?.Hosts.Any(h => Matches(h.HostId, h.CommandUrl, h.TokenEnvironmentVariable)) == true
                || c.Update?.Deployment.Hosts.Any(h => Matches(h.HostId, h.CommandUrl, h.TokenEnvironmentVariable)) == true
                || c.Update?.Previous.Hosts.Any(h => Matches(h.HostId, h.CommandUrl, h.TokenEnvironmentVariable)) == true)
                .Select(c => c.UniqueName).ToArray();
            if (referenced.Length != 0)
                throw new InvalidOperationException($"Host machine is still referenced by cluster(s): {string.Join(", ", referenced)}. Remove those cluster references before removing its enrollment.");
            remove();
        }
        finally { _writeGate.Release(); }
    }

    // Caller holds the lifecycle gate and either verified stopped processes or confirmed explicit forget.
    internal async Task DeleteDefinitionAsync(ClusterDefinition expected, CancellationToken token, bool forget = false)
    {
        await _writeGate.WaitAsync(token);
        try
        {
            var current = GetCluster(expected.UniqueName) ?? throw new KeyNotFoundException(expected.UniqueName);
            if (current.GetLifecycleId() != expected.GetLifecycleId()
                || JsonSerializer.Serialize(current.ActiveDeployment, JsonOptions) != JsonSerializer.Serialize(expected.ActiveDeployment, JsonOptions)
                || !forget && (current.PendingDeploymentHash is not null || current.PendingRestoreHash is not null
                    || current.Update is { Phase: not ClusterUpdatePhase.Complete }))
                throw new InvalidOperationException("Cluster changed while deletion was being checked.");
            string path = ResolvePath(current.UniqueName);
            string history = Path.Combine(Path.GetDirectoryName(path)!, "History");
            Directory.CreateDirectory(history);
            await AtomicFileWriter.WriteTextAsync(RemovedPath(current.UniqueName), current.UniqueName, token);
            File.Move(path, Path.Combine(history, $"{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}-deleted.json"));
            lock (_sync) _clusters.RemoveAll(c => string.Equals(c.UniqueName, current.UniqueName, StringComparison.OrdinalIgnoreCase));
            _logger.LogInformation("Deleted cluster definition {Cluster}; runtime data retained", current.UniqueName);
        }
        finally { _writeGate.Release(); }
        Changed?.Invoke();
    }

    public IReadOnlyList<ClusterDefinition> GetClusters()
    {
        lock (_sync)
            return _clusters.Select(cluster => cluster.Clone())
                .OrderBy(cluster => cluster.UniqueName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public ClusterDefinition? GetCluster(string uniqueName)
    {
        lock (_sync)
            return _clusters.FirstOrDefault(cluster =>
                string.Equals(cluster.UniqueName, uniqueName, StringComparison.OrdinalIgnoreCase))?.Clone();
    }

    public async Task<ClusterDefinition> CreateAsync(ClusterCreateRequest request, CancellationToken token)
    {
        var candidate = new ClusterDefinition { UniqueName = request.UniqueName, DisplayName = request.DisplayName,
            GatewayUrl = request.GatewayUrl, GatewayAdminTokenEnvironmentVariable = request.GatewayAdminTokenEnvironmentVariable };
        Normalize(candidate);
        await _writeGate.WaitAsync(token);
        try
        {
            if (GetCluster(candidate.UniqueName) is { } existing)
            {
                if (existing.DisplayName == candidate.DisplayName && existing.GatewayUrl == candidate.GatewayUrl
                    && existing.GatewayAdminTokenEnvironmentVariable == candidate.GatewayAdminTokenEnvironmentVariable) return existing;
                throw new InvalidOperationException("A different cluster already uses this name.");
            }
            if (WasRemoved(candidate.UniqueName))
                throw new InvalidOperationException("This cluster ID was removed. Choose a new ID to avoid reusing retained Host state or operation history.");
            await SaveAsync(candidate, token);
            return candidate;
        }
        finally { _writeGate.Release(); }
    }

    // Caller holds the lifecycle gate; reserve generated endpoints before downloading or preparing inputs.
    internal Task<ClusterDefinition> ConfigureConversionAsync(ClusterDefinition expected, string gatewayUrl,
        string adminReference, CancellationToken token) => UpdateCoreAsync(expected.UniqueName, cluster =>
    {
        ClusterConversionService.RequireEmpty(cluster);
        if (cluster.GetLifecycleId() != expected.GetLifecycleId())
            throw new InvalidOperationException("Destination changed during conversion planning.");
        cluster.GatewayUrl = gatewayUrl;
        cluster.GatewayAdminTokenEnvironmentVariable = adminReference;
    }, token);

    public Task<ClusterDefinition> SetGoalStateAsync(string uniqueName, DedicatedServerGoalState goal,
        CancellationToken cancellationToken = default) =>
        WithLifecycleAsync(uniqueName, cluster => cluster.GoalState == goal
            ? Task.FromResult(cluster)
            : UpdateCoreAsync(uniqueName, current =>
            {
                if (current.PendingDeploymentHash is not null || current.PendingRestoreHash is not null || current.Update is { Phase: not ClusterUpdatePhase.Complete })
                    throw new InvalidOperationException("Complete the interrupted deployment before changing the lifecycle goal.");
                current.GoalState = goal;
                if (goal == DedicatedServerGoalState.On && current.Gateway?.StartGeneration is not null)
                    StartNewGeneration(current, Guid.NewGuid(), recover: false, recoveryUpdate: false);
            }, cancellationToken, keepStop: true), cancellationToken);

    public Task<ClusterDefinition> UpdateAdministrationAsync(string uniqueName, ClusterAdministrationSettings settings,
        CancellationToken cancellationToken = default)
    {
        string displayName = settings.DisplayName?.Trim() ?? string.Empty;
        if (displayName.Length == 0) throw new InvalidDataException("Server name is required.");
        if (settings.ShutdownGracePeriodSeconds is < 0 or > 3600)
            throw new InvalidDataException("Cluster shutdown grace period must be between 0 and 3600 seconds.");
        return WithLifecycleAsync(uniqueName, cluster =>
            cluster.DisplayName == displayName
                && cluster.ShutdownGracePeriodSeconds == settings.ShutdownGracePeriodSeconds
                ? Task.FromResult(cluster)
                : UpdateCoreAsync(uniqueName, current =>
                {
                    current.DisplayName = displayName;
                    current.ShutdownGracePeriodSeconds = settings.ShutdownGracePeriodSeconds;
                }, cancellationToken, preserveProof: true), cancellationToken);
    }

    public Task<ClusterDefinition> SetGatewayAsync(string uniqueName,
        Quasar.Host.Contract.V1.GatewaySpec gateway, CancellationToken cancellationToken = default) =>
        UpdateAsync(uniqueName, cluster =>
        {
            if (cluster.PendingDeploymentHash is not null || cluster.PendingRestoreHash is not null || cluster.ActiveDeployment is not null)
                throw new InvalidOperationException("Managed cluster-service specifications change through deployment activation.");
            cluster.Gateway = NormalizeGatewaySpec(cluster.UniqueName, gateway);
        },
            cancellationToken);

    // Caller holds the lifecycle gate while remote Hosts converge. Commit active identity only
    // after every Host confirms the same revision; retries replay their durable activation receipts.
    /// <summary>The profile a deployment being activated runs: the one staged with it, the one a rollback target was
    /// staged with, or, for a release-only update, the profile the running deployment already had.</summary>
    internal static string? DeployedProfile(ClusterDefinition cluster, string revision) =>
        cluster.PreparedProfile is { } prepared && prepared.DeploymentRevision == revision ? prepared.ProfileSha256
        : cluster.PreviousDeployment is { } previous && previous.Revision == revision ? previous.ProfileSha256
        : cluster.ActiveDeployment?.ProfileSha256;

    internal Task<ClusterDefinition> RecordActiveDeploymentAsync(ClusterDefinition expected,
        ClusterActiveRevision active, CancellationToken token) => UpdateCoreAsync(expected.UniqueName, cluster =>
        {
            if (cluster.GetLifecycleId() != expected.GetLifecycleId())
                throw new InvalidOperationException("Cluster lifecycle changed during deployment activation.");
            var host = active.Hosts.Single(host => host.Deployment.Gateway is not null);
            active = active with { ProfileSha256 = DeployedProfile(cluster, active.Revision) };
            cluster.PreviousDeployment = cluster.ActiveDeployment;
            cluster.ActiveDeployment = active;
            if (cluster.PreparedProfile?.DeploymentRevision == active.Revision)
                cluster.ConfigProfileId = cluster.PreparedProfile.ProfileId;
            cluster.PreparedProfile = null;
            cluster.StagedNames = null;
            cluster.StagedRevision = null;
            cluster.PreparedDeployment = null;
            cluster.PreparedForSelectedRelease = false;
            cluster.PendingDeploymentHash = null;
            cluster.LastRestoreHash = cluster.PendingRestoreHash ?? cluster.LastRestoreHash;
            cluster.PendingRestoreHash = null;
            cluster.Gateway = host.Deployment.Gateway;
            if (cluster.Preparation is { } preparation
                && ClusterDependencyService.DeploymentRevision(preparation) == active.Revision)
            {
                using var specification = JsonDocument.Parse(preparation.SpecificationJson);
                cluster.GatewayAdminTokenEnvironmentVariable = specification.RootElement
                    .GetProperty("adminTokenEnvironmentVariable").GetString() ?? string.Empty;
            }
            cluster.HostCommandUrl = host.CommandUrl;
            cluster.HostCommandTokenEnvironmentVariable = host.TokenEnvironmentVariable;
            cluster.GatewayUrl = host.Deployment.Attachment.GatewayUrl;
        }, token, activationProof: NotStartedSinceActivation);

    // The Host activates a Gateway with goal Off and a fresh start generation, so after a clean Down or on a
    // first deployment nothing runs yet. A restore gets no proof: its Registry state comes from a backup.
    private static ClusterActivationProof? NotStartedSinceActivation(ClusterDefinition before) =>
        before.PendingRestoreHash is not null ? null
        : before.HasCleanShutdownProof() ? new(string.Empty, before.ShutdownProof!.CleanShutdownAt)
        : before.HasActivationProof() ? before.ActivationProof
        : before.Gateway is null ? new(string.Empty, null)
        : null;

    internal async Task RecordPreparationAsync(ClusterDefinition expected, ClusterPreparationRequest request,
        ClusterDeploymentRequest deployment, CancellationToken token)
    {
        await _writeGate.WaitAsync(token);
        try
        {
            var current = GetCluster(expected.UniqueName) ?? throw new KeyNotFoundException(expected.UniqueName);
            if (current.ActiveDeployment?.Revision != expected.ActiveDeployment?.Revision
                || current.PackageSelection != expected.PackageSelection
                || current.DependencyManifestSha256 != expected.DependencyManifestSha256)
                throw new InvalidOperationException("Cluster package or deployment changed during preparation. Prepare the selected inputs again.");
            current.Preparation = request;
            current.PreparedDeployment = deployment;
            current.RestartUpdate = null;
            current.PreparedForSelectedRelease = false;
            current.PreparedProfile = null;
            current.StagedRevision = null;
            await SaveAsync(current, token);
        }
        finally { _writeGate.Release(); }
    }

    // Upgrade existing managed catalogs only after the caller verifies the retained inputs.
    // This must not advance the lifecycle or invalidate clean shutdown proof.
    internal async Task RecordActiveProvenanceAsync(ClusterDefinition expected, CancellationToken token)
    {
        await _writeGate.WaitAsync(token);
        try
        {
            var current = GetCluster(expected.UniqueName) ?? throw new KeyNotFoundException(expected.UniqueName);
            if (current.GetLifecycleId() != expected.GetLifecycleId()
                || current.ActiveDeployment?.Revision != expected.ActiveDeployment?.Revision
                || current.PackageSelection != expected.PackageSelection
                || current.DependencyManifestSha256 != expected.DependencyManifestSha256
                || current.Preparation != expected.Preparation)
                throw new InvalidOperationException("Active deployment inputs changed while recording provenance.");
            if (current.ActiveDeployment?.Provenance is not null) return;
            if (current.ActiveDeployment is null || current.PackageSelection is null
                || current.DependencyManifestSha256 is null || current.Preparation is null
                || ClusterDependencyService.DeploymentRevision(current.Preparation) != current.ActiveDeployment.Revision)
                throw new InvalidOperationException("Active deployment has no verified preparation provenance.");
            current.ActiveDeployment = current.ActiveDeployment with
            { Provenance = new(current.PackageSelection, current.DependencyManifestSha256, current.Preparation) };
            await SaveAsync(current, token);
        }
        finally { _writeGate.Release(); }
    }

    internal async Task RecordSelectedReleasePreparationAsync(ClusterDefinition expected,
        ClusterDeploymentRequest deployment, CancellationToken token, string? preparedProfileId = null,
        string? preparedProfileSha256 = null, ClusterContentUpdateQueue? preparedContentUpdates = null,
        ClusterStagedNames? stagedNames = null)
    {
        await _writeGate.WaitAsync(token);
        try
        {
            var current = GetCluster(expected.UniqueName) ?? throw new KeyNotFoundException(expected.UniqueName);
            if (current.PackageSelection != expected.PackageSelection
                || current.DependencyManifestSha256 != expected.DependencyManifestSha256
                || current.ActiveDeployment?.Revision != expected.ActiveDeployment?.Revision
                || JsonSerializer.Serialize(current.PreparedDeployment, JsonOptions) != JsonSerializer.Serialize(deployment, JsonOptions))
                throw new InvalidOperationException("Cluster inputs changed during preparation. Prepare the selected release again.");
            if (preparedContentUpdates is not null
                && (current.ActiveDeployment?.Revision != preparedContentUpdates.DeploymentRevision
                    || JsonSerializer.Serialize(current.QueuedContentUpdates, JsonOptions)
                        != JsonSerializer.Serialize(preparedContentUpdates, JsonOptions)))
                throw new InvalidOperationException("Queued content changed during preparation. Stage it again.");
            MarkPreparedForSelectedRelease(current, deployment, preparedProfileId, preparedProfileSha256);
            if (preparedContentUpdates is not null) current.QueuedContentUpdates = null;
            if (stagedNames is not null) current.StagedNames = stagedNames;
            await SaveAsync(current, token);
        }
        finally { _writeGate.Release(); }
    }

    internal static void MarkPreparedForSelectedRelease(ClusterDefinition current, ClusterDeploymentRequest deployment,
        string? preparedProfileId = null, string? preparedProfileSha256 = null)
    {
        if (preparedProfileId is not null)
        {
            if (preparedProfileSha256 is null || preparedProfileSha256.Length != 64
                || !preparedProfileSha256.All(Uri.IsHexDigit))
                throw new InvalidDataException("Prepared profile content hash is required.");
            using var specification = JsonDocument.Parse(current.Preparation?.SpecificationJson ?? "{}");
            if (!specification.RootElement.TryGetProperty("selectedConfigProfileId", out var selected)
                || selected.GetString() != preparedProfileId)
                throw new InvalidOperationException("Prepared profile does not match the deployment specification.");
        }
        current.PreparedForSelectedRelease = true;
        current.StagedRevision = deployment.Revision;
        if (preparedProfileId is not null)
            current.PreparedProfile = new(preparedProfileId, deployment.Revision, preparedProfileSha256);
    }

    /// <summary>SE-2097, SE-2421: a new start generation (Start, a restart after a machine shutdown, a recovery or an
    /// update's start) starts from the active deployment's Gateway bundle. A Gateway that started before a confirmed roll
    /// still names the old bundle, and one a Gateway swap moved names the roll's candidate; a new generation on the
    /// candidate installed it as the deployment while the Hosts still launch every node from the active bundle, and
    /// every node was refused. A roll that was not confirmed ends with its generation: the new one runs the active
    /// deployment, on every node and the Gateway. A confirmed roll leaves the relays on the old bundle too (SE-3036).</summary>
    internal static void StartNewGeneration(ClusterDefinition cluster, Guid? generation, bool recover, bool recoveryUpdate)
    {
        Quasar.Host.Contract.V1.GatewaySpec gateway = cluster.Gateway!;
        if (cluster.ActiveDeployment is { } deployed
            && deployed.Hosts.Any(host => host.Deployment.Relay is { } relay && relay.ConfigRevision != deployed.Revision))
            cluster.ActiveDeployment = deployed with
            {
                Hosts = [.. deployed.Hosts.Select(host => host.Deployment is { Relay: { } relay, Attachment.BundleManifestPath: { } bundle }
                    ? host with
                    {
                        Deployment = host.Deployment with
                        {
                            Relay = relay with
                            {
                                BundleManifestPath = bundle,
                                BundleManifestSha256 = host.Deployment.BundleManifestSha256,
                                ConfigRevision = deployed.Revision,
                            },
                        },
                    }
                    : host)],
            };
        if (cluster.ActiveDeployment is { } active && gateway.ConfigRevision != active.Revision
            && active.Hosts.SingleOrDefault(host => host.Deployment.Gateway is not null)?.Deployment is
                { Attachment.BundleManifestPath: { } path } deployment)
            gateway = gateway with
            {
                BundleManifestPath = path,
                BundleManifestSha256 = deployment.BundleManifestSha256,
                ConfigRevision = active.Revision,
            };
        cluster.Gateway = gateway with { StartGeneration = generation, Recover = recover, RecoveryUpdate = recoveryUpdate };
        cluster.Roll = null;
    }

    /// <summary>SE-2104: the Gateway runs another bundle after a swap, and the roll that names it (null after the swap
    /// back). The cluster kept running, so a clean-stop or activation proof stays valid.</summary>
    internal Task<ClusterDefinition> RecordGatewaySwapAsync(string uniqueName, Quasar.Host.Contract.V1.GatewaySpec gateway,
        ClusterRoll? roll, CancellationToken token) =>
        UpdateCoreAsync(uniqueName, cluster =>
        {
            cluster.Gateway = gateway;
            cluster.Roll = roll;
        }, token, preserveProof: true);

    /// <summary>SE-2095: records (or clears) the roll without touching the lifecycle identity: the cluster keeps running.</summary>
    internal async Task RecordRollAsync(string uniqueName, ClusterRoll? roll, CancellationToken token)
    {
        await _writeGate.WaitAsync(token);
        try
        {
            var current = GetCluster(uniqueName) ?? throw new KeyNotFoundException(uniqueName);
            current.Roll = roll;
            await SaveAsync(current, token);
        }
        finally { _writeGate.Release(); }
    }

    /// <summary>SE-2097: a confirmed roll's candidate becomes the active deployment while the cluster runs: no
    /// lifecycle change, the Gateway spec stays (the live Gateway keeps the bundle it was launched from, see
    /// <see cref="StartNewGeneration"/>), the staging it came from is done.</summary>
    internal async Task RecordRollConfirmedAsync(string uniqueName, ClusterActiveRevision active, CancellationToken token)
    {
        await _writeGate.WaitAsync(token);
        try
        {
            var current = GetCluster(uniqueName) ?? throw new KeyNotFoundException(uniqueName);
            current.PreviousDeployment = current.ActiveDeployment;
            current.ActiveDeployment = active;
            if (current.PreparedProfile?.DeploymentRevision == active.Revision)
                current.ConfigProfileId = current.PreparedProfile.ProfileId;
            current.PreparedProfile = null;
            current.StagedNames = null;
            current.StagedRevision = null;
            current.PreparedDeployment = null;
            current.PreparedForSelectedRelease = false;
            current.Roll = null;
            await SaveAsync(current, token);
        }
        finally { _writeGate.Release(); }
    }

    internal static bool SameInputs(ClusterDefinition current, ClusterDefinition expected) =>
        JsonSerializer.Serialize(current, JsonOptions) == JsonSerializer.Serialize(expected, JsonOptions);

    // Workflow checkpoints do not invalidate shutdown proof unless they change the lifecycle goal.
    // recoveryUpdate: an update despite a dirty shutdown starts its new deployment as a recovery start.
    internal async Task<ClusterDefinition> RecordUpdateAsync(ClusterDefinition expected, ClusterUpdate workflow,
        CancellationToken token, DedicatedServerGoalState? goal = null, bool recoveryUpdate = false,
        ClusterDefinition? scheduled = null)
    {
        await _writeGate.WaitAsync(token);
        try
        {
            var current = GetCluster(expected.UniqueName) ?? throw new KeyNotFoundException(expected.UniqueName);
            if (current.GetLifecycleId() != expected.GetLifecycleId()
                || JsonSerializer.Serialize(current.Update, JsonOptions) != JsonSerializer.Serialize(expected.Update, JsonOptions))
                throw new InvalidOperationException("Cluster changed during update checkpoint.");
            if (scheduled is not null)
            {
                // A manual package selection or preparation can run outside the lifecycle gate.
                // Publish the exact inputs we previewed together with the workflow, or neither.
                if (!SameInputs(current, expected)
                    || scheduled.PreparedDeployment?.Revision != workflow.Deployment.Revision)
                    throw new InvalidOperationException("Cluster inputs changed during scheduled maintenance.");
                current = scheduled.Clone();
                Normalize(current);
            }
            current.Update = workflow;
            if (goal is { } requested && current.GoalState != requested)
            {
                current.KeptStop = ProvenStop(current) ?? current.KeptStop; // SE-2368, as SetGoalStateAsync
                current.GoalState = requested;
                current.UpdatedAtUtc = DateTimeOffset.UtcNow;
                current.ShutdownProof = null;
                current.ActivationProof = null;
                if (requested == DedicatedServerGoalState.On && current.Gateway is not null)
                    StartNewGeneration(current, Guid.NewGuid(), recover: recoveryUpdate, recoveryUpdate: recoveryUpdate);
            }
            await SaveAsync(current, token);
            return current;
        }
        finally { _writeGate.Release(); }
    }

    internal async Task RecordPendingDeploymentAsync(
        ClusterDefinition expected,
        string hash,
        CancellationToken token,
        bool restore = false,
        bool supersede = false
    )
    {
        await _writeGate.WaitAsync(token);
        try
        {
            var current = GetCluster(expected.UniqueName) ?? throw new KeyNotFoundException(expected.UniqueName);
            if (current.GetLifecycleId() != expected.GetLifecycleId()
                || !supersede && (restore ? current.PendingRestoreHash : current.PendingDeploymentHash) is { } pending && pending != hash)
                throw new InvalidOperationException("Another lifecycle or deployment change is pending.");
            if (restore) current.PendingRestoreHash = hash;
            else current.PendingDeploymentHash = hash;
            await SaveAsync(current, token);
        }
        finally { _writeGate.Release(); }
    }

    internal Task<ClusterDefinition> RecordConversionProfileAsync(ClusterDefinition expected, string profileId, CancellationToken token, string? worldTemplateId = null) =>
        UpdateCoreAsync(expected.UniqueName, cluster =>
        {
            if (cluster.GetLifecycleId() != expected.GetLifecycleId()) throw new InvalidOperationException("Cluster changed during conversion.");
            cluster.ConfigProfileId = profileId;
            if (worldTemplateId is not null) cluster.WorldTemplateId = worldTemplateId;
        }, token);

    // restoredStop: the proof a cleanly stopped backup carries over; null leaves the restore to explicit recovery.
    internal Task<ClusterDefinition> RecordRestoredProvenanceAsync(string clusterId, string revision,
        ClusterDefinition saved, string restoredProfileId, ClusterActivationProof? restoredStop,
        CancellationToken token) => UpdateCoreAsync(clusterId, cluster =>
        {
            var provenance = saved.ActiveDeployment?.Provenance;
            if (cluster.ActiveDeployment?.Revision != revision || provenance is null
                || cluster.Preparation is not { } preparation
                || ClusterDependencyService.DeploymentRevision(preparation) != revision)
                throw new InvalidOperationException("Restored deployment or saved package provenance is unavailable.");
            cluster.ConfigProfileId = restoredProfileId;
            cluster.WorldTemplateId = saved.WorldTemplateId;
            // SE-1988: only a restore onto the backup's own inputs brings its package and dependencies back. One onto
            // the current freeze keeps the cluster's selection, which its activation recorded as the provenance.
            if (preparation.InputsSha256 == provenance.Preparation.InputsSha256)
            {
                cluster.PackageSelection = provenance.PackageSelection;
                cluster.DependencyManifestSha256 = provenance.DependencyManifestSha256;
                cluster.ActiveDeployment = cluster.ActiveDeployment with
                {
                    PackageVersion = provenance.PackageSelection.Version,
                    Provenance = provenance with { Preparation = preparation }
                };
            }
            else if (cluster.ActiveDeployment.Provenance is not { } current
                || ClusterDependencyService.DeploymentRevision(current.Preparation) != revision)
                throw new InvalidOperationException("The restored deployment's package and dependency selection is unavailable.");
            else
                cluster.ActiveDeployment = cluster.ActiveDeployment with { PackageVersion = current.PackageSelection.Version };
            cluster.PreviousDeployment = null;
        }, token, activationProof: before => before.HasCleanShutdownProof()
            ? new(string.Empty, before.ShutdownProof!.CleanShutdownAt)
            : before.HasActivationProof() ? before.ActivationProof : restoredStop);

    internal Task<ClusterDefinition> RecordRecoveryAsync(ClusterDefinition expected, Guid generation, CancellationToken token) =>
        UpdateCoreAsync(expected.UniqueName, cluster =>
        {
            if (cluster.GetLifecycleId() != expected.GetLifecycleId() || cluster.Gateway is null)
                throw new InvalidOperationException("Cluster changed during recovery.");
            cluster.Gateway = cluster.Gateway with { StopFence = null };
            StartNewGeneration(cluster, generation, recover: true, recoveryUpdate: false);
            cluster.GoalState = DedicatedServerGoalState.On;
        }, token, keepStop: true);

    internal Task<ClusterDefinition> RecordStartGenerationAsync(ClusterDefinition expected, Guid? generation,
        CancellationToken token) => UpdateCoreAsync(expected.UniqueName, cluster =>
        {
            if (cluster.GetLifecycleId() != expected.GetLifecycleId() || cluster.Gateway is null)
                throw new InvalidOperationException("Cluster lifecycle changed while adopting its running generation.");
            cluster.Gateway = cluster.Gateway with { StartGeneration = generation };
        }, token);

    internal Task<ClusterDefinition> RecordNextStartGenerationAsync(ClusterDefinition expected, CancellationToken token) =>
        UpdateCoreAsync(expected.UniqueName, cluster =>
        {
            if (cluster.GetLifecycleId() != expected.GetLifecycleId() || cluster.Gateway is null)
                throw new InvalidOperationException("Cluster lifecycle changed before its restart.");
            StartNewGeneration(cluster, Guid.NewGuid(), recover: false, recoveryUpdate: false);
        }, token);

    public void Dispose() => _watcher?.Dispose();

    // Keep goal/spec changes and the reconciler's external effects in order. Reload
    // and package staging use the short write gate; they never wait on network I/O.
    internal async Task<T> WithLifecycleAsync<T>(string uniqueName,
        Func<ClusterDefinition, Task<T>> action, CancellationToken token)
    {
        using var storage = await Quasar.ClusterDeployment.ClusterStorageActivity.BeginAsync(token);
        var gate = _lifecycleGates.GetOrAdd(uniqueName, _ => new(1, 1));
        await gate.WaitAsync(token);
        try
        {
            return await action(GetCluster(uniqueName)
                ?? throw new KeyNotFoundException($"Unknown cluster '{uniqueName}'."));
        }
        finally { gate.Release(); }
    }

    // For the background control loops: backup, restore and activation hold a cluster's gate for
    // up to hours, and waiting for it would stall every other cluster. A busy cluster is skipped
    // (false) and picked up again on a later pass.
    internal async Task<bool> TryWithLifecycleAsync(string uniqueName,
        Func<ClusterDefinition, Task> action, CancellationToken token)
    {
        using var storage = Quasar.ClusterDeployment.ClusterStorageActivity.TryBegin();
        if (storage is null) return false;
        var gate = _lifecycleGates.GetOrAdd(uniqueName, _ => new(1, 1));
        if (!await gate.WaitAsync(0, token)) return false;
        try
        {
            // Removed since the caller listed it.
            if (GetCluster(uniqueName) is { } cluster) await action(cluster);
            return true;
        }
        finally { gate.Release(); }
    }

    /// <summary>SE-2368: the evidence of this lifecycle as a kept stop, null when it is not proven stopped.</summary>
    private static ClusterKeptStop? ProvenStop(ClusterDefinition cluster) =>
        cluster.Gateway is not { } gateway ? null
        : cluster.HasCleanShutdownProof()
            ? new(gateway with { Ports = [.. gateway.Ports] }, cluster.Roll, cluster.ShutdownProof!.CleanShutdownAt,
                cluster.ShutdownProof.StopFence)
        : cluster.HasActivationProof()
            ? new(gateway with { Ports = [.. gateway.Ports] }, cluster.Roll, cluster.ActivationProof!.CleanShutdownAt, null)
        : null;

    /// <summary>SE-2368: the parts of a Gateway spec a new start generation changes, taken from the kept stop's.</summary>
    internal static Quasar.Host.Contract.V1.GatewaySpec WithKeptStart(Quasar.Host.Contract.V1.GatewaySpec spec, Quasar.Host.Contract.V1.GatewaySpec kept) => spec with
    {
        StartGeneration = kept.StartGeneration,
        Recover = kept.Recover,
        RecoveryUpdate = kept.RecoveryUpdate,
        BundleManifestPath = kept.BundleManifestPath,
        BundleManifestSha256 = kept.BundleManifestSha256,
        ConfigRevision = kept.ConfigRevision,
    };

    /// <summary>SE-2368: goal Off and the Host still shows the Gateway exactly as the kept stop left it, so nothing
    /// was started since. The catalog takes that start generation (and bundle and roll) back and the evidence is bound
    /// again.</summary>
    internal Task<ClusterDefinition> RebindKeptStopAsync(ClusterDefinition expected, ClusterKeptStop kept, CancellationToken token) =>
        UpdateCoreAsync(expected.UniqueName, cluster =>
        {
            if (cluster.GetLifecycleId() != expected.GetLifecycleId() || cluster.Gateway is null
                || cluster.GoalState != DedicatedServerGoalState.Off)
                throw new ClusterOperationConflictException(409, "lifecycle_changed",
                    "Cluster lifecycle configuration changed during reconciliation.");
            cluster.Gateway = WithKeptStart(cluster.Gateway, kept.Gateway);
            cluster.Roll = kept.Roll; // a new generation ended the roll that a swapped Gateway still runs
        }, token,
            activationProof: kept.StopFence is null ? _ => new(string.Empty, kept.CleanShutdownAt) : null,
            shutdownProof: kept.StopFence is { } fence ? new(string.Empty, kept.CleanShutdownAt!.Value, fence) : null);

    /// <summary>SE-2368: Quasar applied a spec that does not start the Gateway (halted respawn, fenced stop) or started
    /// it outside a goal change (Gateway recovery). The Host may show the kept stop's generation again although the
    /// Gateway ran, so that stop is no evidence any more. The lifecycle identity does not change.</summary>
    internal async Task ForgetKeptStopAsync(string uniqueName, CancellationToken token)
    {
        await _writeGate.WaitAsync(token);
        try
        {
            if (GetCluster(uniqueName) is not { KeptStop: not null } current) return;
            current.KeptStop = null;
            await SaveAsync(current, token);
        }
        finally { _writeGate.Release(); }
    }

    // Caller holds the lifecycle gate. Preserve candidate package changes made
    // while the Gateway request was in flight, and reject externally edited identity.
    internal async Task RecordShutdownProofAsync(ClusterDefinition expected,
        ClusterShutdownProof? proof, CancellationToken token)
    {
        await _writeGate.WaitAsync(token);
        try
        {
            var current = GetCluster(expected.UniqueName)
                ?? throw new KeyNotFoundException($"Unknown cluster '{expected.UniqueName}'.");
            if (current.GetLifecycleId() != expected.GetLifecycleId())
                throw new ClusterOperationConflictException(409, "lifecycle_changed",
                    "Cluster lifecycle configuration changed during reconciliation.");
            current.ShutdownProof = proof;
            await SaveAsync(current, token);
        }
        finally { _writeGate.Release(); }
    }

    internal async Task<ClusterPackageSelection> SelectPackageAsync(string uniqueName,
        long expectedRevision, ClusterPackageInstallation installation, string idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (expectedRevision < 0 || expectedRevision == long.MaxValue)
            throw new ArgumentException("Expected package selection revision is invalid.");
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Trim().Length > 128)
            throw new ArgumentException("A package selection idempotency key is required (maximum 128 characters).");
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            ClusterDefinition cluster = GetCluster(uniqueName)
                ?? throw new KeyNotFoundException($"Unknown cluster '{uniqueName}'.");
            var selected = new ClusterPackageSelection(expectedRevision + 1, installation.Release.Version,
                installation.Release.Sha256, installation.Commit, idempotencyKey.Trim());
            // Recover a crash after catalog persistence but before the operation result was saved.
            if (cluster.PackageSelection == selected) return selected;
            if ((cluster.PackageSelection?.Revision ?? 0) != expectedRevision)
                throw new ClusterOperationConflictException(409, "package_selection_conflict",
                    "Package selection changed; read its current revision before selecting again.");
            cluster.PackageSelection = selected;
            cluster.DependencyManifestSha256 = null;
            cluster.PreparedDeployment = null;
            cluster.PreparedForSelectedRelease = false;
            // A staged profile and the other staged changes stay staged: the next preparation builds on them and stages
            // the profile again on the new release, so a release and a profile update go out together. Discarding them
            // (SE-845) left plugins exported for the staged profile next to the active profile's settings and mods.
            Normalize(cluster);
            // UpdatedAtUtc participates in lifecycle request identity. Package staging must not change it.
            await SaveAsync(cluster, cancellationToken);
            return selected;
        }
        finally { _writeGate.Release(); }
    }

    internal async Task SelectDependenciesAsync(string uniqueName, ClusterDependencyRequest request,
        CancellationToken cancellationToken)
    {
        ClusterDependencyService.ValidateRequest(request);
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            var cluster = GetCluster(uniqueName) ?? throw new KeyNotFoundException($"Unknown cluster '{uniqueName}'.");
            if (cluster.PackageSelection?.Revision != request.ExpectedPackageRevision)
                throw new ClusterOperationConflictException(409, "package_selection_conflict", "Package selection changed.");
            if (cluster.DependencyManifestSha256 == request.ManifestSha256) return;
            if (cluster.DependencyManifestSha256 != request.ExpectedDependencySha256)
                throw new ClusterOperationConflictException(409, "dependency_selection_conflict", "Dependency selection changed.");
            cluster.DependencyManifestSha256 = request.ManifestSha256;
            cluster.PreparedDeployment = null;
            cluster.PreparedForSelectedRelease = false;
            await SaveAsync(cluster, cancellationToken);
        }
        finally { _writeGate.Release(); }
    }

    internal Task<ClusterDefinition> SetRestartUpdateAsync(string uniqueName, string? revision, bool queue,
        QuasarConfigProfileCatalog profiles, CancellationToken token) => UpdateQueueAsync(uniqueName, cluster =>
        {
            if (string.IsNullOrWhiteSpace(revision) || !cluster.HasPreparedUpdate || cluster.PreparedDeployment!.Revision != revision)
                throw new InvalidOperationException("The prepared deployment changed. Review it again.");
            if (queue)
            {
                if (cluster.Roll is not null || cluster.QueuedContentUpdates is not null)
                    throw new InvalidOperationException("Finish the roll-out and stage any queued content before queuing the deployment.");
                if (cluster.GoalState == DedicatedServerGoalState.Off && !cluster.IsProvenStopped())
                    throw new InvalidOperationException("Recover the stopped cluster before queuing the deployment.");
                if (cluster.PreparedProfile is { } profile)
                    ClusterDeploymentService.EnsurePreparedProfileCurrent(profile, revision, profiles.GetProfile(profile.ProfileId));
            }
            else if (cluster.RestartUpdateQueued != true)
                throw new InvalidOperationException("This deployment is no longer queued.");
            cluster.RestartUpdate = new(revision, queue);
        }, token);

    public Task<ClusterDefinition> QueueContentUpdatesAsync(string uniqueName, ClusterContentSnapshot snapshot,
        CancellationToken token = default) => UpdateQueueAsync(uniqueName, cluster =>
        {
            if (cluster.ActiveDeployment?.Revision != snapshot.DeploymentRevision || snapshot.ClusterId != uniqueName)
                throw new InvalidOperationException("Deployment changed. Refresh content observations before queuing updates.");
            var items = snapshot.Updates();
            if (snapshot.CheckError is not null || items.Length == 0)
                throw new InvalidOperationException("No successfully checked content changes are available to queue.");
            cluster.QueuedContentUpdates = new(snapshot.DeploymentRevision, DateTimeOffset.UtcNow, items);
        }, token);

    public Task<ClusterDefinition> ClearQueuedContentUpdatesAsync(string uniqueName, CancellationToken token = default) =>
        UpdateQueueAsync(uniqueName, cluster => cluster.QueuedContentUpdates = null, token);

    private Task<ClusterDefinition> UpdateQueueAsync(string uniqueName, Action<ClusterDefinition> update,
        CancellationToken token) => WithLifecycleAsync(uniqueName, async _ =>
        {
            await _writeGate.WaitAsync(token);
            try
            {
                var cluster = GetCluster(uniqueName) ?? throw new KeyNotFoundException(uniqueName);
                EnsureQueueEditable(cluster);
                update(cluster);
                // Queuing intent changes no running inputs, so retain the clean-shutdown proof.
                await SaveAsync(cluster, token);
                return cluster.Clone();
            }
            finally { _writeGate.Release(); }
        }, token);

    private static void EnsureQueueEditable(ClusterDefinition cluster)
    {
        if (cluster.ActiveDeployment is null || cluster.Update is { Phase: not ClusterUpdatePhase.Complete }
            || cluster.PendingDeploymentHash is not null || cluster.PendingRestoreHash is not null)
            throw new InvalidOperationException(cluster.BusyMessage("changing queued updates"));
    }

    private Task<ClusterDefinition> UpdateAsync(string uniqueName, Action<ClusterDefinition> update,
        CancellationToken cancellationToken) => WithLifecycleAsync(uniqueName,
        _ => UpdateCoreAsync(uniqueName, update, cancellationToken), cancellationToken);

    private async Task<ClusterDefinition> UpdateCoreAsync(string uniqueName, Action<ClusterDefinition> update,
        CancellationToken cancellationToken, bool preserveProof = false,
        Func<ClusterDefinition, ClusterActivationProof?>? activationProof = null, ClusterShutdownProof? shutdownProof = null,
        bool keepStop = false)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            ClusterDefinition cluster = GetCluster(uniqueName)
                ?? throw new KeyNotFoundException($"Unknown cluster '{uniqueName}'.");
            var cleanProof = shutdownProof ?? (preserveProof && cluster.HasCleanShutdownProof() ? cluster.ShutdownProof : null);
            var activation = activationProof is not null ? activationProof(cluster)
                : preserveProof && cluster.HasActivationProof() ? cluster.ActivationProof : null;
            var proven = ProvenStop(cluster);
            update(cluster);
            cluster.UpdatedAtUtc = DateTimeOffset.UtcNow;
            cluster.ShutdownProof = null;
            cluster.ActivationProof = null;
            Normalize(cluster);
            if (cleanProof is not null)
                cluster.ShutdownProof = cleanProof with { LifecycleId = cluster.GetLifecycleId() };
            if (activation is not null)
                cluster.ActivationProof = activation with { LifecycleId = cluster.GetLifecycleId() };
            // SE-2368: a goal change keeps the evidence it drops; any other write that drops it changed what the Host
            // would have to show, so an older kept stop goes too.
            if (cleanProof is null && activation is null)
                cluster.KeptStop = keepStop ? proven ?? cluster.KeptStop : null;
            await SaveAsync(cluster, cancellationToken);
            return cluster.Clone();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task SaveAsync(ClusterDefinition cluster, CancellationToken cancellationToken)
    {
        if (cluster.RestartUpdate is not null && (cluster.RestartUpdateQueued is null || cluster.ActiveUpdate is not null
            || cluster.PendingDeploymentHash is not null || cluster.PendingRestoreHash is not null || cluster.Roll is not null))
            cluster.RestartUpdate = null;
        await AtomicFileWriter.WriteTextAsync(ResolvePath(cluster.UniqueName),
            JsonSerializer.Serialize(cluster, JsonOptions), cancellationToken);
        lock (_sync)
        {
            int index = _clusters.FindIndex(existing => string.Equals(existing.UniqueName,
                cluster.UniqueName, StringComparison.OrdinalIgnoreCase));
            if (index >= 0) _clusters[index] = cluster.Clone();
            else _clusters.Add(cluster.Clone());
        }
        Changed?.Invoke();
    }

    private string ResolvePath(string uniqueName)
    {
        string conventional = Path.Combine(_directory, uniqueName, "cluster.json");
        if (File.Exists(conventional)) return conventional;
        foreach (string path in ChildFileWatcher.FindFiles(_directory, "cluster.json"))
        {
            try
            {
                ClusterDefinition? candidate = JsonSerializer.Deserialize<ClusterDefinition>(File.ReadAllText(path), JsonOptions);
                if (string.Equals(candidate?.UniqueName, uniqueName, StringComparison.OrdinalIgnoreCase)) return path;
            }
            catch (JsonException) { }
        }
        return conventional;
    }

    // The last definition of every deleted cluster ID. IDs are never reused, so nothing
    // live can still need the Host inputs these prepared.
    internal IReadOnlyList<(ClusterDefinition Cluster, DateTimeOffset DeletedAt)> GetDeletedClusters()
    {
        var result = new List<(ClusterDefinition, DateTimeOffset)>();
        if (!Directory.Exists(_directory)) return result;
        foreach (string history in Directory.EnumerateDirectories(_directory).Select(d => Path.Combine(d, "History")).Where(Directory.Exists))
        {
            string? latest = Directory.EnumerateFiles(history, "*-deleted.json").Order(StringComparer.Ordinal).LastOrDefault();
            if (latest is null) continue;
            try
            {
                ClusterDefinition cluster = JsonSerializer.Deserialize<ClusterDefinition>(File.ReadAllText(latest), JsonOptions)
                    ?? throw new InvalidDataException("Cluster definition is empty.");
                Normalize(cluster);
                // The file name's UTC stamp: the move keeps the definition's own last write time.
                var deletedAt = DateTimeOffset.ParseExact(Path.GetFileName(latest)[..17], "yyyyMMddHHmmssfff",
                    System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal);
                if (GetCluster(cluster.UniqueName) is null) result.Add((cluster, deletedAt));
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Failed to load deleted cluster definition from {Path}", latest);
            }
        }
        return result;
    }

    internal string PurgeArchive(string uniqueName) =>
        Path.Combine(_directory, ".purged", $"{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{uniqueName}");

    /// <summary>Releases a removed cluster ID: its deleted definitions move to <paramref name="archive"/> and its
    /// reservation goes, so CreateAsync accepts the ID again. Returns whether anything was there.</summary>
    internal async Task<bool> ReleaseRemovedIdAsync(string uniqueName, string archive, CancellationToken token)
    {
        await _writeGate.WaitAsync(token);
        try
        {
            if (GetCluster(uniqueName) is not null) throw new InvalidOperationException("Delete the cluster before purging it.");
            bool found = false;
            if (Directory.Exists(_directory))
                foreach (string directory in Directory.EnumerateDirectories(_directory).Where(d => !Path.GetFileName(d).StartsWith('.')))
                {
                    string history = Path.Combine(directory, "History");
                    bool named = Path.GetFileName(directory).Equals(uniqueName, StringComparison.OrdinalIgnoreCase);
                    if (File.Exists(Path.Combine(directory, "cluster.json"))) continue; // Another cluster lives there.
                    if (!named && !(Directory.Exists(history) && Directory.EnumerateFiles(history, "*-deleted.json").Any(path =>
                        JsonSerializer.Deserialize<ClusterDefinition>(File.ReadAllText(path), JsonOptions)?.UniqueName
                            .Equals(uniqueName, StringComparison.OrdinalIgnoreCase) == true)))
                        continue;
                    string target = Path.Combine(archive, "Clusters");
                    Directory.CreateDirectory(target);
                    Directory.Move(directory, Path.Combine(target, Path.GetFileName(directory)));
                    found = true;
                }
            if (File.Exists(RemovedPath(uniqueName))) { File.Delete(RemovedPath(uniqueName)); found = true; }
            if (!found) return false;
            _logger.LogInformation("Released removed cluster ID {Cluster}; its definitions are in {Archive}", uniqueName, archive);
        }
        finally { _writeGate.Release(); }
        // What only the purged cluster's backups kept goes in the next collection.
        Changed?.Invoke();
        return true;
    }

    private bool WasRemoved(string uniqueName) => File.Exists(RemovedPath(uniqueName))
        || Directory.Exists(Path.Combine(_directory, uniqueName, "History"))
        && Directory.EnumerateFiles(Path.Combine(_directory, uniqueName, "History"), "*-deleted.json").Any();

    /// <summary>True for the ID of a cluster, also of a removed one, whose ID stays reserved.</summary>
    internal bool IsIdTaken(string uniqueName) => GetCluster(uniqueName) is not null || WasRemoved(uniqueName);

    private string RemovedPath(string uniqueName) => Path.Combine(_directory, ".removed", uniqueName.ToLowerInvariant());

    private List<ClusterDefinition> Load()
    {
        if (!Directory.Exists(_directory))
            return [];
        var clusters = new List<ClusterDefinition>();
        foreach (string path in ChildFileWatcher.FindFiles(_directory, "cluster.json"))
        {
            try
            {
                ClusterDefinition cluster = JsonSerializer.Deserialize<ClusterDefinition>(File.ReadAllText(path), JsonOptions)
                    ?? throw new InvalidDataException("Cluster definition is empty.");
                Normalize(cluster);
                if (clusters.Any(existing => string.Equals(existing.UniqueName, cluster.UniqueName,
                        StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException($"Duplicate cluster name '{cluster.UniqueName}'.");
                clusters.Add(cluster);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Failed to load cluster definition from {Path}", path);
            }
        }
        return clusters;
    }

    private static void Normalize(ClusterDefinition cluster)
    {
        cluster.UniqueName = (cluster.UniqueName ?? string.Empty).Trim();
        if (!UniqueNameRegex.IsMatch(cluster.UniqueName))
            throw new InvalidDataException("Cluster ID must contain only letters, digits, underscores, and hyphens.");
        cluster.DisplayName = string.IsNullOrWhiteSpace(cluster.DisplayName)
            ? cluster.UniqueName
            : cluster.DisplayName.Trim();
        cluster.GatewayUrl = (cluster.GatewayUrl ?? string.Empty).Trim().TrimEnd('/');
        if (!Uri.TryCreate(cluster.GatewayUrl, UriKind.Absolute, out Uri? gateway)
            || gateway.Scheme is not ("http" or "https"))
            throw new InvalidDataException("Cluster Registry admin URL must be an absolute HTTP or HTTPS URL.");
        cluster.GatewayAdminTokenEnvironmentVariable =
            (cluster.GatewayAdminTokenEnvironmentVariable ?? string.Empty).Trim();
        cluster.HostCommandUrl = (cluster.HostCommandUrl ?? string.Empty).Trim().TrimEnd('/');
        cluster.HostCommandTokenEnvironmentVariable =
            (cluster.HostCommandTokenEnvironmentVariable ?? string.Empty).Trim();
        if (cluster.HostCommandUrl.Length != 0
            && (!Uri.TryCreate(cluster.HostCommandUrl, UriKind.Absolute, out Uri? hostCommand)
                || hostCommand.Scheme is not ("http" or "https")))
            throw new InvalidDataException("Host executor command URL must be an absolute HTTP or HTTPS URL.");
        if (cluster.HostCommandUrl.Length != 0 && cluster.HostCommandTokenEnvironmentVariable.Length == 0)
            throw new InvalidDataException("Host executor command credential environment variable is required.");
        cluster.ConfigProfileId = (cluster.ConfigProfileId ?? string.Empty).Trim();
        cluster.WorldTemplateId = (cluster.WorldTemplateId ?? string.Empty).Trim();
        if (cluster.ShutdownGracePeriodSeconds is < 0 or > 3600)
            throw new InvalidDataException("Cluster shutdown grace period must be between 0 and 3600 seconds.");
        if (cluster.Gateway != null)
            cluster.Gateway = NormalizeGatewaySpec(cluster.UniqueName, cluster.Gateway);
        if (cluster.PackageSelection is { } selection)
        {
            ClusterPackageService.ValidateVersion(selection.Version);
            if (selection.Revision <= 0 || !ClusterPackageService.IsHash(selection.Sha256, 64)
                || !ClusterPackageService.IsHash(selection.Commit, 40)
                || string.IsNullOrWhiteSpace(selection.IdempotencyKey) || selection.IdempotencyKey.Length > 128)
                throw new InvalidDataException("Cluster package selection is invalid.");
        }
        if (cluster.DependencyManifestSha256 is { } dependencies
            && (cluster.PackageSelection is null || !ClusterPackageService.IsHash(dependencies, 64)
                || dependencies != dependencies.ToLowerInvariant()))
            throw new InvalidDataException("Cluster dependency selection is invalid.");
    }

    internal static Quasar.Host.Contract.V1.GatewaySpec NormalizeGatewaySpec(string uniqueName,
        Quasar.Host.Contract.V1.GatewaySpec gateway)
    {
        string clusterId = gateway.ClusterId?.Trim() ?? string.Empty;
        if (!string.Equals(clusterId, uniqueName, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Cluster-service specification Cluster ID must match the registered Cluster ID.");
        string manifest = gateway.BundleManifestPath?.Trim() ?? string.Empty;
        string runRoot = gateway.RunRoot?.Trim() ?? string.Empty;
        string revision = gateway.ConfigRevision?.Trim() ?? string.Empty;
        string hash = gateway.BundleManifestSha256?.Trim().ToLowerInvariant() ?? string.Empty;
        int[] ports = gateway.Ports ?? [];
        if (manifest.Length == 0 || runRoot.Length == 0)
            throw new ArgumentException("Cluster-service bundle manifest and run root are required.");
        if (revision.Length is 0 or > 256)
            throw new ArgumentException("Cluster-service configuration revision is required and cannot exceed 256 characters.");
        if (hash.Length != 64 || hash.Any(character => !Uri.IsHexDigit(character)))
            throw new ArgumentException("Cluster-service bundle manifest SHA-256 must contain 64 hexadecimal characters.");
        if (ports.Length == 0 || ports.Any(port => port is < 1 or > 65535)
            || ports.Distinct().Count() != ports.Length)
            throw new ArgumentException("Cluster-service ports must contain unique values between 1 and 65535.");
        return gateway with
        {
            ClusterId = uniqueName,
            Goal = Quasar.Host.Contract.V1.GatewayGoal.On,
            StopFence = null,
            PlayerAccess = null, // Derived from the private player-access catalog at the Host client boundary.
            BundleManifestPath = manifest,
            BundleManifestSha256 = hash,
            ConfigRevision = revision,
            Ports = ports.Order().ToArray(),
            RunRoot = runRoot,
        };
    }

    private void StartWatching()
    {
        _watcher = new ChildFileWatcher(_directory, "cluster.json", Reload);
    }

    private void Reload()
    {
        // Do not let a watcher snapshot taken before a write replace the new CAS revision.
        _writeGate.Wait();
        try
        {
            List<ClusterDefinition> loaded = Load();
            lock (_sync)
                _clusters = loaded;
        }
        finally { _writeGate.Release(); }
        Changed?.Invoke();
    }
}

public sealed record ClusterCreateRequest(string UniqueName, string DisplayName, string GatewayUrl, string GatewayAdminTokenEnvironmentVariable);
