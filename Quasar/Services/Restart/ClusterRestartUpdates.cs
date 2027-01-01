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
            string? note = null;
            if (checks is { } result)
            {
                var (latest, snapshot) = result;
                staged = await preparation.PrepareRestartAsync(cluster, latest.Release, snapshot, actor, token, progress);
                if (staged is null) return (null, NothingStagedMessage(cluster, latest, snapshot));
                note = LeftOutNote(cluster, latest, snapshot, preparation.StagesContent(cluster, snapshot));
            }
            if (!Enabled()) return (null, "Restart update cancelled.");
            var operation = await updates.BeginRestartAsync(cluster, staged, scheduledId, key, actor, token);
            return (operation, note);
        }, token);
    }

    /// <summary>The restart result when nothing was staged. Notes on items, like dev overrides and UI-plugin
    /// companions, are information and never count as failed checks (SE-2820).</summary>
    internal static string NothingStagedMessage(ClusterDefinition cluster, ClusterReleaseSnapshot latest,
        ClusterContentSnapshot snapshot) =>
        latest.Error is not null || ClusterUpdatePreparationService.NewerRelease(cluster, latest.Release)
            || snapshot.CheckedAt is null || snapshot.CheckError is not null || snapshot.InventoryError is not null
            || snapshot.Items.Any(item => item.Error is not null || item.HasUpdate)
            ? Join("Some updates could not be checked or staged. See Maintenance.", ReleaseNote(cluster, latest), NotApplied(snapshot))
            : Join("No updates found.", ReleaseNote(cluster, latest));

    /// <summary>What a restart that applies an update leaves out, null when nothing.</summary>
    internal static string? LeftOutNote(ClusterDefinition cluster, ClusterReleaseSnapshot latest,
        ClusterContentSnapshot snapshot, bool contentApplied)
    {
        bool failed = snapshot.CheckedAt is null || snapshot.CheckError is not null || snapshot.InventoryError is not null
            || snapshot.Items.Any(item => item.Error is not null);
        string note = Join(ReleaseNote(cluster, latest), failed ? "Some mods or plugins could not be checked. See Maintenance." : null,
            contentApplied ? null : NotApplied(snapshot));
        return note.Length == 0 ? null : note;
    }

    /// <summary>Why the cluster keeps its release without a check of the published ones, else null (SE-3438).</summary>
    private static string? ReleaseNote(ClusterDefinition cluster, ClusterReleaseSnapshot latest)
    {
        // A newer release found now, or one staged before, is what the restart applies.
        var version = ClusterReleaseMonitor.GetDeployedVersion(cluster);
        if (version is null || cluster.PackageSelection?.Version != version
            || ClusterUpdatePreparationService.NewerRelease(cluster, latest.Release)) return null;
        string stays = $"The cluster release stays at {version}: ";
        return latest.Error is not null ? stays + "the release check failed."
            : latest.FromArchive ? stays + "QUASAR_CLUSTER_ARCHIVE_URL names the package, so Quasar does not look for published releases."
            : null;
    }

    private static string? NotApplied(ClusterContentSnapshot snapshot) =>
        snapshot.Updates() is { Length: > 0 } updates ? $"Updates found but not applied: {string.Join(", ", updates.Select(u => u.Name))}." : null;

    internal static string Join(params string?[] sentences) => string.Join(" ", sentences.Where(text => text is not null));
}
