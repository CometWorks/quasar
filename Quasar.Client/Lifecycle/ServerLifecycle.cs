using Quasar.Ui;

namespace Quasar.Client.Lifecycle;

/// <summary>
/// The standalone server's process state machine (DedicatedServerProcessState), as the supervisor drives it.
/// See Docs/StateMachines/DedicatedServerLifecycle.md.
/// </summary>
public static class ServerLifecycle
{
    public const string Stopped = "Stopped", Starting = "Starting", Running = "Running", Stopping = "Stopping",
        Restarting = "Restarting", Crashed = "Crashed", Faulted = "Faulted";

    // Defaults until measured durations replace them.
    internal static readonly TimeSpan Request = TimeSpan.FromSeconds(5), WorldLoad = TimeSpan.FromMinutes(3),
        SaveAndExit = TimeSpan.FromSeconds(45), Relaunch = TimeSpan.FromMinutes(1);

    private static readonly LifecycleState[] States =
    [
        new(Stopped, "Stopped", "No server process is running.", QuasarTone.Default, 0, 0),
        new(Starting, "Starting", "The process is launching and loading the world; Quasar.Agent has not reported yet.", QuasarTone.Warning, 1, 0),
        new(Running, "Running", "The process is up and Quasar.Agent reports from it.", QuasarTone.Success, 2, 0),
        new(Stopping, "Stopping", "Quasar asked the server to save and exit, and waits for the process to end.", QuasarTone.Warning, 0, 1),
        new(Restarting, "Restarting", "A restart is in progress: the old process stops, then a new one launches.", QuasarTone.Warning, 1.5, 1),
        new(Crashed, "Crashed", "The process ended without being asked to.", QuasarTone.Error, 2.5, 1),
        new(Faulted, "Faulted", "Quasar could not launch the server or gave up restarting it. Fix the cause, then start it.", QuasarTone.Error, 0.75, 2),
    ];

    /// <summary>
    /// The machine for one server. Controls are added only when the viewer may control servers; the fleet page asks its
    /// usual confirmation before Stop and Kill.
    /// </summary>
    public static LifecycleSnapshot Snapshot(string state, bool canControl, bool canStart = true)
    {
        LifecycleAction? Act(LifecycleAction action) => canControl ? action : null;
        var start = canStart ? Act(new("Start", "servers.start")) : null;
        var kill = Act(new("Kill", "fleet.kill"));
        var clear = Act(new("Clear error", "fleet.clear"));
        LifecycleTransition[] transitions =
        [
            new(Stopped, Starting, "Start: the goal becomes On", Request, start),
            new(Stopped, Restarting, "Goal On with a restart pending", Request),
            new(Starting, Running, "Quasar.Agent attaches and sends its first snapshot", WorldLoad),
            new(Starting, Stopping, "Kill the launch", Request, kill),
            new(Starting, Restarting, "Quasar.Agent did not attach in time; Quasar retries the launch", null),
            new(Starting, Crashed, "The process exits before the world is ready", null),
            new(Starting, Faulted, "Launch preparation fails, or attach retries run out", null),
            new(Running, Stopping, "Stop: save, then exit", Request, Act(new("Stop", "servers.stop"))),
            new(Running, Restarting, "Restart, or an unhealthy, uptime or scheduled restart", Request, Act(new("Restart", "servers.restart"))),
            new(Running, Crashed, "The process exits unexpectedly", null),
            new(Running, Stopped, "The process exits cleanly without being asked to", null),
            new(Restarting, Starting, "The old process has ended; the new one launches", Relaunch),
            new(Restarting, Stopping, "Kill the pending launch", Request, kill),
            new(Restarting, Faulted, "Restart attempts run out", null),
            new(Stopping, Stopped, "The process exits", SaveAndExit),
            new(Stopping, Stopped, "Kill a stuck stop", Request, kill),
            new(Stopping, Faulted, "The stop fails", null),
            new(Crashed, Restarting, "Restart on crash, while restart attempts remain", TimeSpan.FromSeconds(5)),
            new(Crashed, Starting, "Start again", Request, start),
            new(Crashed, Stopped, "Clear error status: the goal becomes Off", Request, clear),
            new(Faulted, Starting, "Start after fixing the cause", Request, start),
            new(Faulted, Stopped, "Clear error status: the goal becomes Off", Request, clear),
        ];
        var machine = new LifecycleMachine("Server lifecycle", States, transitions);
        return machine.State(state) is null
            ? new(machine, null, $"Quasar reports the state {state}, which this diagram does not know.")
            : new(machine, state);
    }
}
