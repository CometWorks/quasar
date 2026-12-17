using Microsoft.AspNetCore.Authorization;
using Quasar.Models;
using Quasar.Plugin.Abstractions.Notifications;
using Quasar.Plugin.Abstractions.Operations;
using Quasar.Services.Auth;
using Quasar.Services.Restart;

namespace Quasar.Services.Plugins;

/// <summary>The daily restart schedule of a cluster: read, list and save, for the UI and for scripts.</summary>
public static class QuasarRestartScheduleOperations
{
    /// <param name="Kind">Cluster; a standalone server is refused.</param>
    public sealed record RestartScheduleRequest(
        RestartTargetKind Kind = RestartTargetKind.Cluster,
        string UniqueName = ""
    );

    /// <param name="Schedule">The whole schedule; what Quasar measured and the run in progress are kept.</param>
    public sealed record RestartScheduleSaveRequest(
        RestartTargetKind Kind = RestartTargetKind.Cluster,
        string UniqueName = "",
        RestartSchedule? Schedule = null
    );

    public static void AddQuasarRestartScheduleOperations(this IServiceCollection services)
    {
        services.AddSingleton<IQuasarNoticeSource, RestartBackupNotices>();
        const string plugin = QuasarCoreOperations.PluginId;
        var read = new QuasarOperationMetadata { Effect = QuasarOperationEffect.Read };
        services.AddQuasarOperation<RestartScheduleRequest, RestartScheduleView>(
            plugin,
            "restart.schedule.get",
            [QuasarPolicyNames.CanView],
            (caller, input, _) =>
            {
                var name = Require(caller, input.Kind, input.UniqueName);
                return Task.FromResult(
                    Service(caller).GetView(input.Kind, name, DateTimeOffset.UtcNow)
                );
            },
            read with
            {
                Description =
                    "Returns the daily restart schedule of a cluster: its settings, the next stop and when it is expected back, the measured start, stop and whole restart times, the run in progress and the last result.",
            }
        );
        services.AddQuasarOperation<QuasarCoreOperations.EmptyRequest, RestartScheduleView[]>(
            plugin,
            "restart.schedule.list",
            [QuasarPolicyNames.CanView],
            (caller, _, _) =>
            {
                var service = Service(caller);
                var now = DateTimeOffset.UtcNow;
                return Task.FromResult(
                    caller
                        .Services.GetRequiredService<RestartScheduleStore>()
                        .GetAll()
                        .Where(entry => Visible(caller, entry.Kind, entry.UniqueName))
                        .Select(entry => service.GetView(entry.Kind, entry.UniqueName, now))
                        .ToArray()
                );
            },
            read with
            {
                Description = "Lists the clusters that have a daily restart schedule.",
            }
        );
        services.AddQuasarOperation<RestartScheduleSaveRequest, RestartScheduleView>(
            plugin,
            "restart.schedule.save",
            [QuasarPolicyNames.CanView],
            async (caller, input, token) =>
            {
                var name = Require(caller, input.Kind, input.UniqueName);
                if (
                    !(
                        await caller
                            .Services.GetRequiredService<IAuthorizationService>()
                            .AuthorizeAsync(caller.User, null, QuasarPolicyNames.ClusterManage)
                    ).Succeeded
                )
                    throw new QuasarOperationException(
                        403,
                        "Changing the restart schedule needs the right to manage the cluster."
                    );
                var schedule = (
                    input.Schedule
                    ?? throw new QuasarOperationException(400, "The schedule is missing.")
                ).Normalize();
                if (schedule.Validate() is { } problem)
                    throw new QuasarOperationException(400, problem);
                if (
                    schedule.Enabled
                    && (schedule.AutoUpdate || schedule.BackupBeforeStart)
                    && !(
                        await caller
                            .Services.GetRequiredService<IAuthorizationService>()
                            .AuthorizeAsync(caller.User, null, QuasarPolicyNames.CanEditConfigs)
                    ).Succeeded
                )
                    throw new QuasarOperationException(
                        403,
                        "Restart backups and automatic updates require configuration editing permission."
                    );
                caller.Undo!.Server = name;
                caller
                    .Services.GetRequiredService<RestartScheduleStore>()
                    .Update(input.Kind, name, entry => entry.Schedule = schedule);
                return Service(caller).GetView(input.Kind, name, DateTimeOffset.UtcNow);
            },
            new()
            {
                Reversal = QuasarReversal.NothingToReverse,
                Description =
                    "Saves the daily restart schedule of a cluster (standalone servers are refused): on/off, autoUpdate (default true), backupBeforeStart (default false) with backupTimeoutMinutes (default 60, then the backup counts as failed). Both options require configuration editing when enabled. Other settings include stop time and IANA time zone, reminder minutes, message templates ({in}, {back}, {backIn}), earliest start time, network check targets (gateway, host, host:port) and the startup time to assume before one is measured. A run in progress picks up the change; turning the schedule off calls it off.",
            }
        );
    }

    internal const string ServersRefused =
        "The daily restart is for clusters only. For a standalone server, use Essentials' scheduled auto commands or the server's Restart schedule (HH:mm) field.";

    private static ScheduledRestartService Service(QuasarOperationContext caller) =>
        caller.Services.GetRequiredService<ScheduledRestartService>();

    private static string Require(
        QuasarOperationContext caller,
        RestartTargetKind kind,
        string uniqueName
    )
    {
        var name = uniqueName?.Trim() ?? string.Empty;
        if (kind != RestartTargetKind.Cluster)
            throw new QuasarOperationException(400, ServersRefused);
        var cluster = caller.Services.GetService<ClusterCatalog>()?.GetCluster(name);
        if (cluster is null || !caller.User.CanQueryCluster(cluster.UniqueName))
            throw new QuasarOperationException(404, $"Cluster '{name}' not found.");
        return cluster.UniqueName;
    }

    private static bool Visible(
        QuasarOperationContext caller,
        RestartTargetKind kind,
        string uniqueName
    ) => kind == RestartTargetKind.Cluster && caller.User.CanQueryCluster(uniqueName);
}
