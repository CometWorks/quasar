using Magnetar.Protocol.Model;
using Quasar.Models;
using Quasar.Services.Plugins;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace Quasar.Services.Restart;

internal enum RestartTargetState
{
    Missing,
    Running,
    Starting,
    Stopping,
    Stopped,

    /// <summary>Off, but not cleanly stopped: it needs an admin, such as a recovery.</summary>
    Failed,
}

internal sealed record RestartUpdateStatus(string Message, bool Pending = false, bool Started = false);

/// <summary>What the scheduled restart needs of a cluster.</summary>
internal interface IRestartTarget
{
    RestartTargetState State { get; }

    /// <summary>Why it must not be restarted now, such as an update in progress. Null when it may.</summary>
    string? Busy { get; }

    /// <summary>Why the stop must wait a little, such as a backup copying the files. Null when it may go on.</summary>
    string? Hold { get; }

    /// <summary>The state in words, for the run's message.</summary>
    string Detail { get; }

    Task SendChatAsync(string text, CancellationToken token);

    /// <summary>The clean stop the Stop button does.</summary>
    Task StopAsync(CancellationToken token);

    /// <summary>Starts it once it may start. Returns why it can't start yet, or null when the start was requested.</summary>
    Task<string?> StartAsync(Guid? updateId, CancellationToken token);

    QuasarBackupRuleSettings BackupRule { get; }
    void BeginBackup(Guid id, int retention, TimeSpan timeout);
    bool? BackupStatus(Guid id);

    bool UpdateQueued { get; }

    /// <summary>Submit maintenance without blocking other clusters' restart ticks.</summary>
    void BeginUpdate(Guid id);

    RestartUpdateStatus UpdateStatus(Guid id);
}

internal interface IRestartTargets
{
    IRestartTarget Resolve(string uniqueName);
}

internal sealed class RestartTargets(IServiceProvider services) : IRestartTargets
{
    internal const string Actor = "restart-schedule";

    public IRestartTarget Resolve(string uniqueName) => new ClusterTarget(services, uniqueName);

    /// <summary>
    /// A cluster's restart goes through its goal like the Stop and Start buttons: goal Off drains, saves and
    /// records the clean-Down proof, and goal On waits for that proof.
    /// </summary>
    private sealed class ClusterTarget(IServiceProvider services, string uniqueName)
        : IRestartTarget
    {
        // Operations that mean an update, a restore or a recovery is under way.
        private static readonly string[] BusyKinds =
        [
            "cluster.update.begin",
            "cluster.deployment.prepare",
            "cluster.deployment.activate",
            "cluster.backup.restore",
            "cluster.backup.prepare-restore",
            "cluster.recover",
            "cluster.gateway.recover",
            "cluster.setup",
        ];

        // The reconciler's codes for a stop that was not clean and needs an explicit recovery.
        private static readonly string?[] UncleanCodes =
        [
            "shutdown_recovery_required",
            "shutdown_unverified",
            "gateway_recovery_required",
        ];

        private ClusterDefinition? Cluster =>
            services.GetService<ClusterCatalog>()?.GetCluster(uniqueName);

        private ClusterCommandService Commands =>
            services.GetRequiredService<ClusterCommandService>();

        private ClusterOperationStore Operations =>
            services.GetRequiredService<ClusterOperationStore>();

        private ClusterReconcileStatus Status =>
            services.GetRequiredService<ClusterReconciler>().GetStatus(uniqueName);

        public RestartTargetState State
        {
            get
            {
                if (Cluster is not { } cluster)
                    return RestartTargetState.Missing;
                var status = Status;
                if (cluster.GoalState == DedicatedServerGoalState.On)
                    return
                        status
                            is {
                                Goal: DedicatedServerGoalState.On,
                                State: ClusterReconcileState.Converged,
                                ClusterPhase: Admin.ClusterPhase.Serving
                            }
                        ? RestartTargetState.Running
                        : RestartTargetState.Starting;
                if (cluster.IsProvenStopped())
                    return RestartTargetState.Stopped;
                // Only a stop that needs a recovery is failed. A Gateway or Host that doesn't answer for a while is
                // still stopping: the reconciler tries again, and the run gives up after an hour.
                return
                    status.Goal == DedicatedServerGoalState.Off
                    && UncleanCodes.Contains(status.ErrorCode)
                    ? RestartTargetState.Failed
                    : RestartTargetState.Stopping;
            }
        }

        public string? Busy
        {
            get
            {
                if (Cluster is not { } cluster)
                    return null;
                if (cluster.Update is { Phase: not ClusterUpdatePhase.Complete })
                    return "an update is in progress";
                if (cluster.PendingDeploymentHash is not null)
                    return "a deployment is pending";
                if (cluster.PendingRestoreHash is not null)
                    return "a restore is pending";
                if (cluster.Roll is not null)
                    return "a roll-out is in progress";
                return
                    BusyKinds.FirstOrDefault(kind => Operations.List(uniqueName, kind).Any(Running))
                        is { } busy
                    ? $"{busy} is running"
                    : null;
            }
        }

        public string? Hold =>
            Operations.List(uniqueName, "cluster.backup.create").Any(Running)
                ? "a backup is running"
                : null;

        public string Detail => Status.Message;

        private static bool Running(ClusterOperation operation) =>
            operation.State == ClusterOperationState.Running;

        public async Task SendChatAsync(string text, CancellationToken token)
        {
            // The World Authority sends the text as the server's message, which the chat spam check skips
            // (as deploy-octahedron's warnings do).
            var operation = await Commands.SubmitAsync(
                uniqueName,
                ClusterAdminCommand.Create(
                    "chat",
                    new Admin.ChatSendRequest(text, ClusterServerSender.Id)
                ),
                "restart-chat-" + Guid.NewGuid().ToString("N"),
                Actor,
                token
            );
            if (operation.Error is { } error)
                throw new InvalidOperationException(error.Message);
        }

        public async Task StopAsync(CancellationToken token)
        {
            var operation = await Commands.SetGoalAsync(
                uniqueName,
                new(DedicatedServerGoalState.Off),
                "restart-stop-" + Guid.NewGuid().ToString("N"),
                Actor,
                token
            );
            if (operation.Error is { } error)
                throw new InvalidOperationException(error.Message);
        }

        private ClusterMaintenanceJobs Jobs => services.GetRequiredService<ClusterMaintenanceJobs>();

        public QuasarBackupRuleSettings BackupRule =>
            services.GetRequiredService<Backup.QuasarBackupSettingsService>().GetSettings().Server;

        public void BeginBackup(Guid id, int retention, TimeSpan timeout) =>
            Jobs.Start(
                uniqueName,
                "restart-backup",
                async (scope, progress, stopping) =>
                {
                    var backups = scope.GetRequiredService<ClusterBackupService>();
                    // A stalled copy, such as from a Host that dropped off the network, must not keep the cluster down.
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                    limit.CancelAfter(timeout);
                    bool TimedOut() => limit.IsCancellationRequested && !stopping.IsCancellationRequested;
                    var late = $"Restart backup did not finish in {timeout.TotalMinutes:0.#} minutes.";
                    ClusterOperation result;
                    try
                    {
                        result = await backups.CaptureAsync(
                            uniqueName,
                            new(id, Automatic: true),
                            BackupKey(id),
                            Actor,
                            limit.Token,
                            progress
                        );
                    }
                    catch (OperationCanceledException) when (TimedOut())
                    {
                        throw new TimeoutException(late);
                    }
                    if (result.State != ClusterOperationState.Succeeded)
                        throw new InvalidOperationException(
                            TimedOut() ? late : result.Error?.Message ?? "Restart backup failed."
                        );
                    backups.Prune(uniqueName, retention);
                    return null;
                },
                id
            );

        private static string BackupKey(Guid id) => "restart-backup-" + id.ToString("N");

        public bool? BackupStatus(Guid id)
        {
            if (Jobs.Get(uniqueName) is { Action: "restart-backup" } job && job.Id == id)
                return job.Complete ? !job.Failed : null;
            // The job is in memory. The operation survives a Quasar restart.
            return Operations.Find(uniqueName, "cluster.backup.create", BackupKey(id))?.State
                == ClusterOperationState.Succeeded;
        }

        public bool UpdateQueued => Cluster?.RestartUpdateQueued == true;

        public void BeginUpdate(Guid id)
        {
            var before = Cluster ?? throw new InvalidOperationException("The cluster is gone.");
            Jobs.Start(uniqueName, "scheduled-update", (scope, progress, stopping) =>
                scope.GetRequiredService<ClusterRestartUpdates>().BeginScheduledAsync(before, id, progress, stopping), id);
        }

        public RestartUpdateStatus UpdateStatus(Guid id)
        {
            // The catalog survives a Quasar restart. A lost preparation without an accepted
            // workflow changed no selections, so the regular start can go ahead.
            if (Cluster is { Update: { } update } cluster && update.Id == id)
            {
                bool started = update.GoalBefore == DedicatedServerGoalState.On;
                if (update.Phase != ClusterUpdatePhase.Complete)
                    return new($"Cluster update in progress ({update.Phase}).", Pending: true, Started: started);
                if (update.LastError is not null)
                    return new("Cluster update failed. See Maintenance for details.", Started: started);
                var version = cluster.ActiveDeployment?.PackageVersion;
                // The note is in memory: after a Quasar restart only the applied part is named.
                var note = Jobs.Get(uniqueName) is { Action: "scheduled-update" } done && done.Id == id ? done.Document : null;
                return new(ClusterRestartUpdates.Join(version != update.Previous.PackageVersion ? $"Updated the cluster to {version}."
                    : version is null ? "Applied the cluster update." : $"Applied the cluster update on release {version}.", note), Started: started);
            }
            if (Jobs.Get(uniqueName) is not { Action: "scheduled-update" } job || job.Id != id)
                return new("Restart update interrupted before activation.");
            if (!job.Complete) return new("Checking and preparing cluster, mod and plugin updates.", Pending: true);
            return new(job.Failed ? "Restart update failed. See Maintenance for details." : job.Document ?? "No updates found.");
        }

        public async Task<string?> StartAsync(Guid? updateId, CancellationToken token)
        {
            if (Cluster is not { } cluster)
                return "the cluster is gone";
            if (cluster.Update is { LastError: null } update && update.Id == updateId)
                return await services.GetRequiredService<ClusterUpdateService>()
                    .StartScheduledAsync(uniqueName, update.Id, Commands, token);
            if (!await Commands.CanStartAsync(cluster, token))
                return "the cluster can't start yet";
            var operation = await Commands.SetGoalAsync(
                uniqueName,
                new(DedicatedServerGoalState.On),
                "restart-start-" + Guid.NewGuid().ToString("N"),
                Actor,
                token
            );
            return operation.Error?.Message;
        }
    }
}
