using Quasar.Client.Clusters;
using Quasar.Ui;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace Quasar.Client.Lifecycle;

/// <summary>
/// A cluster's lifecycle as the admin sees it. Quasar tracks several values for a cluster: the goal, the automatic
/// cluster control (ClusterReconciler) state, the Gateway's phase and an update workflow. This folds them into one state.
/// See Docs/StateMachines/ClusterLifecycle.md.
/// </summary>
public static class ClusterLifecycle
{
    public const string NotDeployed = "NotDeployed", Stopped = "Stopped", Updating = "Updating", Starting = "Starting",
        Serving = "Serving", Degraded = "Degraded", Stopping = "Stopping", RecoveryRequired = "RecoveryRequired",
        NeedsAttention = "NeedsAttention";

    // Defaults until measured durations replace them.
    internal static readonly TimeSpan Request = TimeSpan.FromSeconds(10), Bootstrap = TimeSpan.FromMinutes(3),
        Takeover = TimeSpan.FromMinutes(2), Update = TimeSpan.FromMinutes(15), Setup = TimeSpan.FromMinutes(15),
        Recovery = TimeSpan.FromMinutes(5), HostStop = TimeSpan.FromMinutes(1);

    private static readonly LifecycleState[] States =
    [
        new(NotDeployed, "Not deployed", "The cluster is registered, but nothing is installed on its host machines yet.", QuasarTone.Default, 0, 0),
        new(Stopped, "Stopped", "The cluster shut down cleanly and its Gateway process is stopped.", QuasarTone.Default, 1, 0),
        new(Starting, "Starting", "The goal is On. The Gateway is launching and its nodes load the world.", QuasarTone.Warning, 2, 0),
        new(Serving, "Serving", "Every wanted node is ready and players can join.", QuasarTone.Success, 3, 0),
        new(Updating, "Updating", "An update runs: the cluster stops, the new deployment is activated, then it starts again if it was running.", QuasarTone.Info, 0, 1),
        new(Stopping, "Stopping", "The goal is Off. The cluster saves, drains its nodes, then Quasar stops the Gateway.", QuasarTone.Warning, 1, 1),
        new(Degraded, "Degraded", "The cluster runs, but some nodes are not ready. Players stay on the remaining nodes.", QuasarTone.Warning, 3, 1),
        new(RecoveryRequired, "Recovery required", "Quasar cannot prove a clean shutdown, so it will not start or stop the cluster on its own.", QuasarTone.Error, 1, 2),
        new(NeedsAttention, "Needs attention", "The last automatic cluster check failed. Quasar keeps retrying every few seconds.", QuasarTone.Error, 2, 2),
    ];

    /// <summary>The machine for one cluster and its current state, from what the cluster page already reads.</summary>
    public static LifecycleSnapshot Snapshot(ClusterDashboard cluster, ClusterRuntime? runtime, string? readError = null)
    {
        string name = Uri.EscapeDataString(cluster.UniqueName);
        bool control = cluster.CanManage && cluster.ManagedLifecycle;
        LifecycleAction? Act(LifecycleAction action) => control ? action : null;
        LifecycleAction? Link(LifecycleAction action) => cluster.CanManage ? action : null;
        var stop = Act(new("Stop", "cluster.stop", Confirm: "Players disconnect while the cluster saves and drains. It stays off until you start it."));
        var maintenance = Link(new("Open Maintenance", Href: $"clusters/{name}#cluster-configuration"));
        var drain = TimeSpan.FromSeconds(cluster.ShutdownGracePeriodSeconds) + HostStop;
        LifecycleTransition[] transitions =
        [
            new(NotDeployed, Stopped, "Guided setup installs and activates the cluster", Setup,
                Link(new(cluster.SetupPhase is null ? "Set up" : "Resume setup", Href: cluster.SetupPhase is null ? "clusters/new" : $"clusters/new?resume={name}"))),
            new(Stopped, Starting, "Start: the goal becomes On", Request, Act(new("Start", "cluster.start"))),
            new(Stopped, Updating, "Apply a prepared update in Maintenance", Request, maintenance),
            new(Updating, Stopped, "The update finishes; a cluster that was stopped stays stopped", Update),
            new(Updating, Starting, "The update finishes and starts the cluster again", Update),
            new(Starting, Serving, "Every wanted node is ready", Bootstrap),
            new(Starting, Degraded, "Some nodes do not become ready", null),
            new(Starting, Stopping, "Stop", Request, stop),
            new(Starting, NeedsAttention, "The Gateway or host machine reports an error", null),
            new(Starting, RecoveryRequired, "The Gateway is Down after a shutdown Quasar cannot prove clean", null),
            new(Serving, Degraded, "A node fails or its partitions move", null),
            new(Serving, Stopping, "Stop", Request, stop),
            new(Serving, Stopping, "Restart: stop, then start once it is cleanly stopped", Request,
                Act(new("Restart", "cluster.restart", Confirm: "Players disconnect while the cluster saves and drains. Quasar applies any update queued for restart before starting the cluster again."))),
            new(Serving, Updating, "Apply a prepared update in Maintenance; it stops the cluster first", Request, maintenance),
            new(Degraded, Serving, "A hot spare takes over, or the failed node is ready again", Takeover),
            new(Degraded, Stopping, "Stop", Request, stop),
            new(Stopping, Stopped, "Clean shutdown proven; the Gateway process stops", drain),
            new(Stopping, RecoveryRequired, "The shutdown left unsaved state, or could not be verified", null),
            new(RecoveryRequired, Stopping, "Stop, while the goal is still On", Request, cluster.GoalOn ? stop : null),
            new(RecoveryRequired, Stopped, "Recover in Maintenance → Recovery", Recovery, cluster.GoalOn ? null : maintenance),
            new(NeedsAttention, Starting, "The cause clears and the next automatic check succeeds", null),
            new(NeedsAttention, Stopping, "Stop", Request, cluster.GoalOn ? stop : null),
        ];
        var machine = new LifecycleMachine("Cluster lifecycle", States, transitions);
        var (current, note) = Current(cluster, runtime, readError);
        return new(machine, current, note);
    }

    internal static (string? State, string? Note) Current(ClusterDashboard cluster, ClusterRuntime? runtime, string? readError)
    {
        if (!cluster.Deployed) return (NotDeployed, cluster.SetupPhase);
        if (cluster.UpdatePhase is { } phase) return (Updating, $"Update phase: {phase}.");
        if (runtime is null) return (null, readError ?? "Reading the cluster status.");
        switch (runtime.ReconcileState)
        {
            case "ConfigurationRequired": return (RecoveryRequired, runtime.ReconcileMessage);
            case "Failed": return (NeedsAttention, runtime.ReconcileMessage);
            case "Pending": return (null, runtime.ReconcileMessage);
        }
        Admin.ClusterPhase? gateway = runtime.Status?.Phase;
        if (!cluster.ManagedLifecycle)
            return (gateway switch
            {
                Admin.ClusterPhase.Bootstrapping => Starting,
                Admin.ClusterPhase.Serving => Serving,
                Admin.ClusterPhase.Degraded => Degraded,
                Admin.ClusterPhase.Draining => Stopping,
                Admin.ClusterPhase.Down => Stopped,
                _ => null,
            }, "Quasar observes this cluster but does not start or stop it.");
        if (!cluster.GoalOn) return (runtime.Stopped ? Stopped : Stopping, runtime.Stopped ? null : runtime.ReconcileMessage);
        return gateway switch
        {
            Admin.ClusterPhase.Serving => (Serving, null),
            Admin.ClusterPhase.Degraded => (Degraded, null),
            Admin.ClusterPhase.Draining => (Stopping, runtime.ReconcileMessage),
            null when runtime.ReconcileState == "Converged" => (Serving, null),
            _ => (Starting, runtime.ReconcileMessage),
        };
    }
}
