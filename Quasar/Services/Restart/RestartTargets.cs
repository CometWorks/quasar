using Magnetar.Protocol.Model;
using Magnetar.Protocol.Transport;
using Quasar.Models;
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

/// <summary>What the scheduled restart needs of a server or a cluster.</summary>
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
    Task<string?> StartAsync(CancellationToken token);
}

internal interface IRestartTargets
{
    IRestartTarget Resolve(RestartTargetKind kind, string uniqueName);
}

internal sealed class RestartTargets(IServiceProvider services) : IRestartTargets
{
    internal const string Actor = "restart-schedule";

    public IRestartTarget Resolve(RestartTargetKind kind, string uniqueName) =>
        kind == RestartTargetKind.Cluster
            ? new ClusterTarget(services, uniqueName)
            : new ServerTarget(services, uniqueName);

    /// <summary>
    /// A cluster's restart goes through its goal like the Stop and Start buttons: goal Off drains, saves and
    /// records the clean-Down proof, and goal On waits for that proof.
    /// </summary>
    private sealed class ClusterTarget(IServiceProvider services, string uniqueName)
        : IRestartTarget
    {
        // The Direct Transport server id every node has: the World Authority sends the text as the server's
        // message, which the chat spam check skips (as deploy-octahedron's warnings do).
        internal const ulong ServerSender = 0xFF00000000000001;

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
            var operation = await Commands.SubmitAsync(
                uniqueName,
                ClusterAdminCommand.Create("chat", new Admin.ChatSendRequest(text, ServerSender)),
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

        public async Task<string?> StartAsync(CancellationToken token)
        {
            if (Cluster is not { } cluster)
                return "the cluster is gone";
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

    /// <summary>A single server goes through its goal like the Stop and Start buttons: goal Off saves and stops.</summary>
    private sealed class ServerTarget(IServiceProvider services, string uniqueName) : IRestartTarget
    {
        private DedicatedServerSupervisor Supervisor =>
            services.GetRequiredService<DedicatedServerSupervisor>();

        private DedicatedServerRuntimeSnapshot? Snapshot =>
            Supervisor
                .GetSnapshots()
                .FirstOrDefault(snapshot =>
                    string.Equals(
                        snapshot.UniqueName,
                        uniqueName,
                        StringComparison.OrdinalIgnoreCase
                    )
                );

        public RestartTargetState State =>
            services.GetRequiredService<DedicatedServerCatalog>().GetServer(uniqueName) is null
                ? RestartTargetState.Missing
                : Snapshot?.State switch
                {
                    DedicatedServerProcessState.Running => RestartTargetState.Running,
                    DedicatedServerProcessState.Starting
                    or DedicatedServerProcessState.Restarting => RestartTargetState.Starting,
                    DedicatedServerProcessState.Stopping => RestartTargetState.Stopping,
                    DedicatedServerProcessState.Crashed or DedicatedServerProcessState.Faulted =>
                        RestartTargetState.Failed,
                    _ => RestartTargetState.Stopped,
                };

        public string? Busy =>
            Snapshot?.State == DedicatedServerProcessState.Restarting ? "it is restarting" : null;

        public string? Hold => null;

        public string Detail => Snapshot?.LastMessage ?? string.Empty;

        public async Task SendChatAsync(string text, CancellationToken token)
        {
            var agent =
                services
                    .GetRequiredService<AgentRegistry>()
                    .GetAgents()
                    .FirstOrDefault(agent =>
                        agent.IsConnected
                        && !agent.IsCluster
                        && agent.UniqueNameKey.Equals(
                            uniqueName,
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                ?? throw new InvalidOperationException($"Server '{uniqueName}' is not connected.");
            var result = await services
                .GetRequiredService<AgentRegistry>()
                .SendCommandAndWaitAsync(
                    new ServerCommandEnvelope
                    {
                        UniqueName = agent.UniqueNameKey,
                        AgentId = agent.AgentId,
                        ServerId = agent.ServerKey,
                        CommandType = ServerCommandType.SendChat,
                        Text = text,
                    },
                    TimeSpan.FromSeconds(15),
                    token
                );
            if (!result.Success)
                throw new InvalidOperationException(result.Message);
        }

        public Task StopAsync(CancellationToken token) =>
            Supervisor.SetGoalStateAsync(uniqueName, DedicatedServerGoalState.Off, token);

        public async Task<string?> StartAsync(CancellationToken token)
        {
            await Supervisor.SetGoalStateAsync(uniqueName, DedicatedServerGoalState.On, token);
            return null;
        }
    }
}
