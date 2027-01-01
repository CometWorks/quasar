using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Quasar.Client.Clusters;
using Quasar.Models;
using Quasar.Plugin.Abstractions.Operations;
using Quasar.Services.Auth;

namespace Quasar.Services.Plugins;

internal static partial class QuasarClusterDetailOperations
{
    internal sealed record MaintenanceInput(string UniqueName, string? ArtifactId = null, Guid SnapshotId = default,
        string[]? Dirty = null, string? Revision = null, Guid? UpdateId = null, bool RefreshRelease = false, string? ProfileId = null);
    private static readonly JsonSerializerOptions MaintenanceJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal static void AddQuasarClusterMaintenance(this IServiceCollection services)
    {
        services.AddSingleton<ClusterMaintenanceJobs>();
        services.AddQuasarRead<MaintenanceInput>(Plugin, "cluster.maintenance.status", Manage, async (caller, input, _) =>
        {
            var sp = caller.Services;
            // A completed submission has already persisted the workflow it started.
            var job = string.IsNullOrWhiteSpace(input.UniqueName) ? null : sp.GetRequiredService<ClusterMaintenanceJobs>().Get(input.UniqueName);
            var cluster = Cluster(caller, input.UniqueName);
            var monitor = sp.GetRequiredService<ClusterReleaseMonitor>();
            // The periodic check runs every 15 minutes; a page visit asks for a fresh one, picked up by the next poll.
            if (input.RefreshRelease) monitor.RefreshIfStale(TimeSpan.FromMinutes(1));
            var observed = monitor.GetSnapshot();
            var latest = observed.Release;
            var profiles = sp.GetRequiredService<QuasarConfigProfileCatalog>();
            var profile = string.IsNullOrEmpty(cluster.ConfigProfileId) ? null : profiles.GetProfile(cluster.ConfigProfileId);
            var (profileChanged, profileStaged) = ProfileState(cluster, profile);
            bool mayEdit = await MayEditConfigs(caller);
            var (stagedRelease, stagedProfile, stagedProfileStale) = PendingContents(cluster, profiles);
            var state = new ClusterMaintenance(cluster.ActiveDeployment?.Revision, ClusterReleaseMonitor.IsOnLatestRelease(cluster, latest), latest?.Version,
                cluster.Preparation is not null, cluster.PackageSelection is not null, cluster.DependencyManifestSha256 is not null, cluster.ConfigProfileId,
                cluster.PreparedDeployment is {} prepared ? JsonSerializer.Serialize(prepared, MaintenanceJson) : null, cluster.HasPreparedUpdate,
                cluster.GoalState == DedicatedServerGoalState.Off, cluster.Gateway is not null, cluster.IsProvenStopped(),
                cluster.PendingDeploymentHash is not null || cluster.PendingRestoreHash is not null, cluster.PreviousDeployment is not null,
                mayEdit, cluster.QueuedContentUpdates?.Items.Select(i => new MaintenanceContent(i.Name, i.Kind, i.TargetVersion)).ToArray(),
                cluster.Update is {} update ? UpdateStatus(cluster, update) : null,
                sp.GetRequiredService<ClusterBackupService>().List(cluster.UniqueName).Select(b => new MaintenanceBackup(b.SnapshotId, b.CreatedAt, b.Consistency.ToString(), b.Online)).ToArray(),
                job, latest is not null && !ClusterReleaseMonitor.IsUpdateAvailable(cluster, latest), profileChanged, profileStaged,
                mayEdit ? ProfileChoices(profiles, cluster) : null, cluster.PreparedProfile?.ProfileId,
                stagedRelease, stagedProfile, stagedProfileStale, cluster.RestartUpdateQueued, observed.FromArchive);
            return MaintenanceRead(state);
        }, Read with { Description = "Returns deployment state and latest maintenance job progress." });
        services.AddQuasarRead<MaintenanceInput>(Plugin, "cluster.maintenance.preparation", Manage, (caller, input, _) =>
        {
            var cluster = Cluster(caller, input.UniqueName);
            return Task.FromResult(MaintenanceRead(cluster.Preparation ?? throw new QuasarOperationException(404, "No generated preparation is available."), cluster.UniqueName + "-preparation.json"));
        }, Read with { Description = "Returns the prepared activation document for the selected cluster." });
        services.AddQuasarOperation<MaintenanceInput, string[]>(Plugin, "cluster.maintenance.dirty", Manage, (caller, input, token) =>
            caller.Services.GetRequiredService<ClusterUpdateService>().GetRecordedDirtyShutdownAsync(Cluster(caller, input.UniqueName).UniqueName, token), Read with { Description = "Lists dirty-shutdown evidence for the selected cluster." });

        foreach (var action in new[] { "archive", "backup", "online-backup", "prepare-restore", "stage-latest", "stage-content",
            "clear-content", "select-release", "freeze", "stage-selected", "queue-restart", "cancel-restart-update",
            "apply", "apply-dirty", "rollback", "abandon", "recover", "recover-stopped" })
        {
            var policies = action == "stage-content" ? [.. Manage, QuasarPolicyNames.CanEditConfigs] : Manage;
            services.AddQuasarOperation<MaintenanceInput, MaintenanceJob>(Plugin, "cluster.maintenance." + action, policies,
                (caller, input, _) => BeginMaintenance(caller, input, action), Change with { Description = $"Starts the {action} maintenance job on the selected cluster and returns its status." });
        }
        foreach (var action in new[] { "restore", "prepare", "activate", "update-json" })
        {
            services.AddQuasarUpload<MaintenanceInput, MaintenanceJob>(Plugin, "cluster.maintenance." + action, Manage, 24L * 1024 * 1024,
                (caller, input, staged, _) =>
                {
                    Cluster(caller, input.UniqueName);
                    return Task.FromResult(new QuasarUpload<MaintenanceJob>(async token =>
                    {
                        using var parsed = await JsonDocument.ParseAsync(staged, cancellationToken: token);
                        await caller.EnsureAuthorizedAsync(token);
                        return await BeginMaintenance(caller, input, action, parsed.RootElement.Clone());
                    }));
                }, Change with { Description = $"Starts the {action} maintenance job on the selected cluster and returns its status." });
        }
    }

    /// <summary>The profiles a cluster can stage: cluster profiles, and its active and pending ones.</summary>
    internal static ClusterProfileChoice[] ProfileChoices(QuasarConfigProfileCatalog profiles, ClusterDefinition cluster) =>
        profiles.GetProfiles().Where(p => p.ClusterProfile || p.ConfigProfileId == cluster.ConfigProfileId
                || p.ConfigProfileId == cluster.PreparedProfile?.ProfileId)
            .Select(p => new ClusterProfileChoice(p.ConfigProfileId, p.Name, QuasarDefaultPlugins.Pending(p).Select(d => d.DisplayName).ToArray()))
            .ToArray();

    /// <summary>Whether the cluster's profile differs from the one its running deployment was staged from (null when
    /// that is not recorded), and whether the prepared update already carries the current profile.</summary>
    internal static (bool? Changed, bool Staged) ProfileState(ClusterDefinition cluster, QuasarConfigProfile? profile) => (
        profile is not null && cluster.ActiveDeployment?.ProfileSha256 is { } deployed
            ? !ClusterUpdatePreparationService.MatchesPreparedProfile(profile, deployed) : null,
        profile is not null && cluster.PreparedProfile is { ProfileSha256: { } staged } prepared
            && prepared.DeploymentRevision == cluster.PreparedDeployment?.Revision
            && ClusterUpdatePreparationService.MatchesPreparedProfile(profile, staged));

    /// <summary>What the prepared update changes besides the running deployment's settings: the release it moves to, the
    /// name of the profile staged with it, and whether that profile was edited or deleted since (activation refuses it
    /// then).</summary>
    internal static (string? Release, string? Profile, bool ProfileStale) PendingContents(ClusterDefinition cluster,
        QuasarConfigProfileCatalog profiles)
    {
        if (!cluster.HasPreparedUpdate) return (null, null, false);
        string? release = cluster.PreparedForSelectedRelease && cluster.PackageSelection?.Version is { } version
            && version != cluster.ActiveDeployment!.PackageVersion ? version : null;
        if (cluster.PreparedProfile is not { } staged || staged.DeploymentRevision != cluster.PreparedDeployment!.Revision)
            return (release, null, false);
        var profile = profiles.GetProfile(staged.ProfileId);
        return (release, profile?.Name ?? staged.ProfileId, profile is null || staged.ProfileSha256 is null
            || !ClusterUpdatePreparationService.MatchesPreparedProfile(profile, staged.ProfileSha256));
    }

    internal static MaintenanceUpdate UpdateStatus(ClusterDefinition cluster, ClusterUpdate update)
    {
        int total = ClusterUpdateService.StaysStopped(update) ? 4 : 5;
        var (stage, activity) = update.Phase switch
        {
            ClusterUpdatePhase.Stopping when cluster.IsProvenStopped() || update.FencedStop => (3, "Checking the stopped deployment and any required backup"),
            ClusterUpdatePhase.Stopping => (2, "Waiting for the cluster to stop"),
            ClusterUpdatePhase.Activating => (4, update.WorldConversion ?? "Activating the deployment on the hosts"),
            ClusterUpdatePhase.Starting => (5, "Waiting for the updated cluster to serve"),
            ClusterUpdatePhase.Complete when update.LastError is null => (total, ClusterUpdateService.StaysStopped(update)
                ? "Update complete. The deployment was activated and the cluster was left stopped."
                : "Update complete. The updated cluster reached Serving."),
            _ => (0, (string?)null)
        };
        if (update.Phase == ClusterUpdatePhase.Reverting)
        {
            total = update.GoalBefore == DedicatedServerGoalState.On ? 3 : 2;
            (stage, activity) = update.Revert is null ? (1, "Preparing to restore the previous deployment")
                : cluster.GoalState == DedicatedServerGoalState.On ? (3, "Waiting for the restored cluster to serve")
                : (2, "Restoring the previous deployment and world");
        }
        if (update is { WorldConversion: { } converted, LastError: null }
            && update.Phase is ClusterUpdatePhase.Starting or ClusterUpdatePhase.Complete)
            activity += " " + converted;
        return new(update.Id, update.Phase.ToString(), update.Backup is not null,
            update.LastError, stage, total, activity);
    }

    private static async Task<MaintenanceJob> BeginMaintenance(QuasarOperationContext caller, MaintenanceInput input, string action, JsonElement document = default)
    {
        var cluster = Cluster(caller, input.UniqueName);
        var allowed = await MayEditConfigs(caller);
        if (action is "stage-selected" or "stage-latest" && !allowed
            && ClusterUpdatePreparationService.ProfileToStageWithRelease(cluster) is not null)
            throw new QuasarOperationException(403, "Configuration editing permission is required to stage a release together with staged profile changes or queued content.");
        if (action is "apply" or "apply-dirty" or "queue-restart" or "cancel-restart-update"
            && (string.IsNullOrWhiteSpace(input.Revision) || cluster.PreparedDeployment?.Revision != input.Revision))
            throw new QuasarOperationException(409, "The prepared deployment changed. Review it again.");
        if (action == "abandon" && cluster.Update?.Id != input.UpdateId)
            throw new QuasarOperationException(409, "The active update changed. Review it again.");
        var actor = caller.User.Identity?.Name ?? "web-ui";
        var jobs = caller.Services.GetRequiredService<ClusterMaintenanceJobs>();
        return jobs.Start(cluster.UniqueName, action, (services, progress, token) =>
            RunMaintenance(services, cluster, input, action, actor, allowed, document, progress, token));
    }

    private static async Task<bool> MayEditConfigs(QuasarOperationContext caller) =>
        (await caller.Services.GetRequiredService<IAuthorizationService>().AuthorizeAsync(caller.User, null, QuasarPolicyNames.CanEditConfigs)).Succeeded;

    private static QuasarRead MaintenanceRead<T>(T value, string? name = null)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, MaintenanceJson);
        return new(_ => Task.FromResult<Stream>(new MemoryStream(bytes, writable: false)), "application/json", name, bytes.LongLength);
    }

    private static async Task<string?> RunMaintenance(IServiceProvider services, ClusterDefinition cluster, MaintenanceInput input, string action,
        string actor, bool mayEdit, JsonElement document, IProgress<string> progress, CancellationToken token)
    {
        var name = cluster.UniqueName;
        var key = Guid.NewGuid().ToString("N");
        var deployments = services.GetRequiredService<ClusterDeploymentService>();
        var preparation = services.GetRequiredService<ClusterUpdatePreparationService>();
        var backups = services.GetRequiredService<ClusterBackupService>();
        var updates = services.GetRequiredService<ClusterUpdateService>();
        ClusterOperation? result;
        if (action is "apply" or "apply-dirty" or "update-json" or "rollback")
        {
            bool staysStopped = cluster.GoalState == DedicatedServerGoalState.Off && action != "apply-dirty";
            OperationStageProgress.Report(progress, 1, staysStopped ? 4 : 5, "Checking the candidate deployment on the hosts…");
        }
        switch (action)
        {
            case "queue-restart":
            case "cancel-restart-update":
                await services.GetRequiredService<ClusterCatalog>().SetRestartUpdateAsync(name, input.Revision,
                    action == "queue-restart", services.GetRequiredService<QuasarConfigProfileCatalog>(), token);
                return null;
            case "archive": result = await backups.ArchiveExportAsync(name, input.ArtifactId ?? "", key, actor, token, progress); break;
            case "backup":
            case "online-backup":
                var online = action == "online-backup";
                result = await backups.CaptureAsync(name, new(Guid.NewGuid(), AllowCrashConsistent: online, Online: online), key, actor, token, progress);
                break;
            case "restore": result = await backups.RestoreAsync(name, Required<ClusterRestoreRequest>(document), key, actor, token, progress); break;
            case "prepare-restore": result = await backups.PrepareRestoreAsync(name, input.SnapshotId, Guid.NewGuid(), key, actor, token, progress: progress); break;
            case "prepare":
                var request = Required<ClusterPreparationRequest>(document);
                using (var spec = JsonDocument.Parse(request.SpecificationJson))
                    if (request.Hosts is not { Length: > 0 } || !spec.RootElement.TryGetProperty("clusterId", out var id) || id.GetString() != name)
                        throw new InvalidDataException("Preparation must identify this cluster and at least one Host.");
                result = await deployments.PrepareAsync(name, request, key, actor, token, progress);
                break;
            case "stage-latest": result = await preparation.StageLatestReleaseAsync(name, actor, token, progress, mayEdit); break;
            case "stage-selected": result = await preparation.PrepareAsync(name, actor, token, progress, mayEdit); break;
            case "stage-content":
                // The profile chosen on the Maintenance tab; queued content alone stages the staged profile, else the
                // cluster's own, so it doesn't drop a staged switch to another profile.
                result = await preparation.StageProfileSelectionAsync(name, string.IsNullOrWhiteSpace(input.ProfileId)
                    ? cluster.PreparedProfile?.ProfileId ?? cluster.ConfigProfileId : input.ProfileId, actor, token, progress);
                break;
            case "clear-content":
                OperationStageProgress.Report(progress, 1, 1, "Removing queued content changes…");
                await services.GetRequiredService<ClusterCatalog>().ClearQueuedContentUpdatesAsync(name, token); return null;
            case "select-release": await preparation.SelectReleaseAsync(name, null, null, token, progress); return null;
            case "freeze": await preparation.FreezeDependenciesAsync(name, null, token, progress); return null;
            case "apply":
            case "apply-dirty":
                result = await updates.BeginAsync(name, new(Guid.NewGuid(), cluster.PreparedDeployment ?? throw new InvalidDataException("Prepare a deployment first."),
                    AcceptDirtyShutdown: action == "apply-dirty" ? input.Dirty ?? throw new InvalidDataException("Confirm the recorded dirty shutdown.") : null), key, actor, token);
                break;
            case "update-json": result = await updates.BeginAsync(name, new(Guid.NewGuid(), Required<ClusterDeploymentRequest>(document)), key, actor, token); break;
            case "rollback": result = await updates.BeginAsync(name, new(Guid.NewGuid(), Rollback: true), key, actor, token); break;
            case "abandon":
                OperationStageProgress.Report(progress, 1, 1, "Abandoning the update…");
                result = await updates.AbandonAsync(name, key, actor, token); break;
            case "activate": result = await deployments.ActivateAsync(name, Required<ClusterDeploymentRequest>(document), key, actor, token, progress); break;
            case "recover": result = await deployments.RecoverGatewayAsync(name, key, actor, token, progress); break;
            case "recover-stopped": result = await deployments.RecoverClusterAsync(name, Guid.NewGuid(), key, actor, token, progress); break;
            default: throw new InvalidOperationException("Unknown cluster maintenance action.");
        }
        if (result.State != ClusterOperationState.Succeeded) throw new InvalidOperationException(result.Error?.Message ?? $"{result.State}: {result.OperationId}");
        return action is "prepare-restore" or "prepare" ? result.Result?.GetRawText() : null;
    }

    private static T Required<T>(JsonElement value) where T : class =>
        value.Deserialize<T>(MaintenanceJson) ?? throw new InvalidDataException("A request is required.");
}

internal sealed class ClusterMaintenanceJobs(IServiceScopeFactory scopes, IHostApplicationLifetime lifetime, ILogger<ClusterMaintenanceJobs> logger)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, MaintenanceJob> _last = new(StringComparer.OrdinalIgnoreCase);
    public MaintenanceJob? Get(string cluster) { lock (_gate) return _last.GetValueOrDefault(cluster); }

    public MaintenanceJob Start(string cluster, string action, Func<IServiceProvider, IProgress<string>, CancellationToken, Task<string?>> run, Guid? id = null)
    {
        lock (_gate)
        {
            if (_last.GetValueOrDefault(cluster) is { Complete: false }) throw new QuasarOperationException(409, "Cluster maintenance is already running.");
            var job = new MaintenanceJob(id ?? Guid.NewGuid(), action, "Starting cluster maintenance…", false, false);
            _last[cluster] = job;
            _ = Task.Run(async () =>
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var progress = new OperationStageProgress((stage, total, message) =>
                    {
                        lock (_gate) if (_last[cluster] is { Complete: false } current && current.Id == job.Id)
                            _last[cluster] = current with { Message = message, Stage = stage ?? current.Stage, StageCount = total ?? current.StageCount };
                    });
                    var result = await run(scope.ServiceProvider, progress, lifetime.ApplicationStopping);
                    lock (_gate)
                    {
                        var last = _last[cluster];
                        _last[cluster] = last with { Complete = true, Stage = last.StageCount, Message = "Completed.", Document = result };
                    }
                }
                catch (Exception error)
                {
                    logger.LogWarning(error, "Cluster {Cluster} maintenance {Action} failed", cluster, action);
                    lock (_gate) _last[cluster] = _last[cluster] with { Complete = true, Failed = true, Message = error.Message };
                }
            });
            return job;
        }
    }
}
