using System.Security.Claims;
using Quasar.Models;
using Quasar.Plugin.Abstractions.Notifications;
using Quasar.Services.Auth;

namespace Quasar.Services.Restart;

internal sealed class RestartBackupNotices : IQuasarNoticeSource
{
    /// <summary>A day between daily restarts, plus slack for a late start or a long backup.</summary>
    internal static readonly TimeSpan Overdue = TimeSpan.FromHours(26);

    private readonly RestartScheduleStore _schedules;
    private readonly Func<string, DateTimeOffset?> _newestBackup;
    private readonly TimeProvider _clock;

    public RestartBackupNotices(RestartScheduleStore schedules, IServiceProvider services)
        : this(
            schedules,
            cluster =>
                services
                    .GetService<ClusterBackupService>()
                    ?.List(cluster)
                    .FirstOrDefault()
                    ?.CreatedAt,
            TimeProvider.System
        ) { }

    internal RestartBackupNotices(
        RestartScheduleStore schedules,
        Func<string, DateTimeOffset?> newestBackup,
        TimeProvider clock
    )
    {
        _schedules = schedules;
        _newestBackup = newestBackup;
        _clock = clock;
    }

    public ValueTask<IReadOnlyList<QuasarNotice>> GetNoticesAsync(
        ClaimsPrincipal subscriber,
        CancellationToken token
    )
    {
        List<QuasarNotice> notices = [];
        var now = _clock.GetUtcNow();
        foreach (var entry in _schedules.GetAll())
        {
            if (!subscriber.CanQueryCluster(entry.UniqueName))
                continue;
            var url = "/clusters/" + Uri.EscapeDataString(entry.UniqueName);
            if (entry.BackupFailedAtUtc is { } failed)
            {
                notices.Add(
                    new(
                        $"restart-backup:{entry.UniqueName}:{failed.UtcTicks}",
                        "Restart backup failed",
                        $"Quasar could not finish the backup of {entry.UniqueName}. Check Maintenance before applying updates.",
                        url,
                        failed,
                        "critical"
                    )
                );
                continue;
            }
            // Restart backups turn off the timed ones, so a skipped restart or a paused rule leaves no backup at all.
            if (
                entry.Kind != RestartTargetKind.Cluster
                || entry.Schedule is not { Enabled: true, BackupBeforeStart: true }
            )
                continue;
            var newest = _newestBackup(entry.UniqueName);
            if (newest is { } at && now - at < Overdue)
                continue;
            notices.Add(
                new(
                    $"restart-backup-overdue:{entry.UniqueName}:{newest?.UtcTicks ?? 0}",
                    "Restart backup overdue",
                    newest is { } last
                        ? $"The newest backup of {entry.UniqueName} is from {last:yyyy-MM-dd HH:mm} UTC. Check that the daily restart runs and the Servers backup rule is on."
                        : $"{entry.UniqueName} has no backup. Check that the daily restart runs and the Servers backup rule is on.",
                    url,
                    newest,
                    "warning"
                )
            );
        }
        return ValueTask.FromResult<IReadOnlyList<QuasarNotice>>(notices);
    }
}
