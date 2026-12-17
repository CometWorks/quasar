using Quasar.Models;

namespace Quasar.Services.Restart;

/// <summary>Builds one deployment for a restart. Manual restarts opt in by queuing the prepared
/// revision. Daily restarts can also merge staged changes and fresh upstream updates.</summary>
public sealed class ClusterRestartUpdates(ClusterCatalog catalog, RestartScheduleStore schedules,
    ClusterReleaseMonitor releases, ClusterContentMonitor content, ClusterUpdatePreparationService preparation,
    ClusterUpdateService updates)
{
    internal async Task<ClusterOperation> BeginManualAsync(ClusterDefinition before, string key, string actor,
        CancellationToken token)
    {
        var (operation, message) = await BeginAsync(before, null, key, actor, null, token);
        return operation ?? throw new InvalidOperationException(message);
    }

    internal async Task<string?> BeginScheduledAsync(ClusterDefinition before, Guid id, IProgress<string> progress,
        CancellationToken token)
    {
        var (operation, message) = await BeginAsync(before, id, "restart-" + id.ToString("N"), RestartTargets.Actor, progress, token);
        if (operation is not null && operation.State != ClusterOperationState.Succeeded)
            throw new InvalidOperationException(operation.Error?.Message ?? "Scheduled update failed.");
        return message;
    }

    private async Task<(ClusterOperation? Operation, string? Message)> BeginAsync(ClusterDefinition before,
        Guid? scheduledId, string key, string actor, IProgress<string>? progress, CancellationToken stopping)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        deadline.CancelAfter(ScheduledRestartService.PhaseLimit);
        var token = deadline.Token;
        var name = before.UniqueName;
        RestartScheduleEntry? Schedule() => schedules.Get(RestartTargetKind.Cluster, name);
        bool queued = before.RestartUpdateQueued == true;
        bool automatic = Schedule()?.Schedule is { Enabled: true, AutoUpdate: true } && content.ScheduledChecksEnabled
            && ClusterUpdatePreparationService.CanMergeRestart(before);
        bool Enabled()
        {
            var entry = Schedule();
            return (scheduledId is null || entry?.Schedule.Enabled == true && entry.Run?.UpdateId == scheduledId)
                && (!automatic || entry?.Schedule is { Enabled: true, AutoUpdate: true });
        }

        if (!queued && (!automatic || scheduledId is null))
            return (null, "Restart update skipped. Check automatic updates and staged changes in Maintenance.");
        if (!Enabled()) return (null, "Restart update cancelled.");

        (ClusterReleaseSnapshot Release, ClusterContentSnapshot Content)? checks = null;
        if (automatic)
        {
            progress?.Report("Checking the cluster release, mods and plugins…");
            await releases.CheckNowAsync(token);
            checks = (releases.GetSnapshot(), await preparation.CheckRestartContentAsync(before, content, token));
        }

        return await catalog.WithLifecycleAsync<(ClusterOperation?, string?)>(name, async cluster =>
        {
            if (!Enabled() || !ClusterCatalog.SameInputs(cluster, before))
                return (null, "Restart update skipped because the schedule or deployment changed.");

            var staged = cluster;
            if (checks is { } result)
            {
                var (latest, snapshot) = result;
                staged = await preparation.PrepareRestartAsync(cluster, latest.Release, snapshot, actor, token, progress);
                if (staged is null) return (null, NothingStagedMessage(cluster, latest, snapshot));
            }
            if (!Enabled()) return (null, "Restart update cancelled.");
            var operation = await updates.BeginRestartAsync(cluster, staged, scheduledId, key, actor, token);
            return (operation, null);
        }, token);
    }

    /// <summary>The restart result when nothing was staged. Notes on items, like dev overrides and UI-plugin
    /// companions, are information and never count as failed checks (SE-2820).</summary>
    internal static string NothingStagedMessage(ClusterDefinition cluster, ClusterReleaseSnapshot latest,
        ClusterContentSnapshot snapshot) =>
        latest.Error is not null || ClusterUpdatePreparationService.NewerRelease(cluster, latest.Release)
            || snapshot.CheckedAt is null || snapshot.CheckError is not null || snapshot.InventoryError is not null
            || snapshot.Items.Any(item => item.Error is not null || item.HasUpdate)
            ? "Some updates could not be checked or staged. See Maintenance."
            : "No updates found.";
}
