using System.Security.Claims;
using Quasar.Plugin.Abstractions.Notifications;
using Quasar.Services.Auth;

namespace Quasar.Services.Restart;

internal sealed class RestartBackupNotices(RestartScheduleStore schedules) : IQuasarNoticeSource
{
    public ValueTask<IReadOnlyList<QuasarNotice>> GetNoticesAsync(
        ClaimsPrincipal subscriber,
        CancellationToken token
    )
    {
        List<QuasarNotice> notices = [];
        foreach (var entry in schedules.GetAll())
        {
            if (
                entry.BackupFailedAtUtc is not { } failed
                || !subscriber.CanQueryCluster(entry.UniqueName)
            )
                continue;
            notices.Add(
                new(
                    $"restart-backup:{entry.UniqueName}:{failed.UtcTicks}",
                    "Restart backup failed",
                    $"Quasar could not finish the backup of {entry.UniqueName}. Check Maintenance before applying updates.",
                    "/clusters/" + Uri.EscapeDataString(entry.UniqueName),
                    failed,
                    "critical"
                )
            );
        }
        return ValueTask.FromResult<IReadOnlyList<QuasarNotice>>(notices);
    }
}
