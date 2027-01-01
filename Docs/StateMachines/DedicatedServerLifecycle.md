# Dedicated Server Lifecycle

Quasar supervises each managed Dedicated Server (DS) like an infrastructure
reconciler: an operator sets the **desired goal**, and the supervisor drives the
**observed process** toward it while a **health** assessment feeds automated
recovery. Three separate-but-related state values describe one server:

| State value | Enum | Meaning |
| --- | --- | --- |
| Goal state | [`DedicatedServerGoalState`](../../Quasar/Models/DedicatedServerGoalState.cs) | Desired reconciled outcome (`Off` / `On`). |
| Process state | [`DedicatedServerProcessState`](../../Quasar/Models/DedicatedServerProcessState.cs) | Observed supervisor lifecycle stage. |
| Health state | [`DedicatedServerHealthState`](../../Quasar/Models/DedicatedServerHealthState.cs) | Liveness/quality assessment of a running server. |

The reconciliation loop ([`DedicatedServerSupervisor.ReconcileAsync`](../../Quasar/Services/DedicatedServerSupervisor.cs))
runs every ~2 seconds: it evaluates health, detects process transitions, and
queues `Start` / `Stop` / `Restart` actions to close the gap between goal and
observed state.

---

## Goal state

The desired state. Operator actions usually mutate goal state first, then let
reconciliation perform the transition. Quasar Agent owns the in-game `!stop`,
`!quit`, and `!restart` roots for managed servers. `!stop` saves and reports
`AdminStop`; `!quit` reports `AdminStop` and exits immediately without saving.
Both flip the goal to `Off` (and therefore do **not** treat the shutdown as a
crash to restart). `!restart [seconds]` broadcasts a chat countdown (10 seconds
by default, up to 3600 seconds; longer delays use periodic checkpoint
announcements plus the final 10 seconds), then reports `AdminRestart`, keeps the
goal `On`, moves the observed process to `Restarting`, and lets Quasar relaunch
after the process exits.

Discord bridge `start` and `stop` commands persist the same `On` / `Off` goal
and `AutoStart` setting as the UI before driving the process transition. `start`
also explicitly retries a `Crashed` or `Faulted` server. Repeating `start` on a
running server or `stop` on a stopped server does not request a restart. This
behavior also applies to container deployments; commands control the managed
Dedicated Server, not the Quasar container. Discord message handling runs off
the gateway task, in arrival order, so runtime preparation, graceful shutdown,
and agent replies do not block gateway processing. Command names use the
configured per-server prefix (for example, `;;start` and `;;stop`).

```mermaid
stateDiagram-v2
    [*] --> Off
    Off --> On: operator Start / SetGoalStateAsync(On)
    On --> Off: operator Stop / SetGoalStateAsync(Off)
    On --> Off: Quasar Agent !stop / !quit (AdminStop signal)
    On --> On: Quasar Agent !restart [seconds] countdown (AdminRestart signal)
    On --> Off: Discord !stop command
```

![Dedicated server goal state](diagrams/ds-goal-state.png)

| Transition | Trigger | Source |
| --- | --- | --- |
| `Off → On` | Operator/API `SetGoalStateAsync(On)` | `DedicatedServerSupervisor.SetGoalStateAsync` |
| `On → Off` | Operator/API `SetGoalStateAsync(Off)` | `DedicatedServerSupervisor.SetGoalStateAsync` |
| `On → Off` | Quasar Agent `!stop` / `!quit` → agent `AdminStop` | `AgentSocketHandler.ProcessMessageAsync` (`AdminStop` case) |
| `On → On` | Quasar Agent `!restart [seconds]` countdown → agent `AdminRestart` | `AgentSocketHandler.ProcessMessageAsync` (`AdminRestart` case), `DedicatedServerSupervisor.BeginAdminRestartAsync` |
| `Off → On` | Discord `start` command | `DiscordCommandDispatcher.DispatchAsync` |
| `On → Off` | Discord `stop` command | `DiscordCommandDispatcher.DispatchAsync` |

---

## World file maintenance

Backup restores, world backups and direct world imports share a per-server
maintenance slot ([`ServerRestoreCoordinator`](../../Quasar/Services/Backup/ServerRestoreCoordinator.cs)),
one operation per server at a time. The slot is in memory only.
`StartServerAsync` checks that slot in the same locked block that claims a start,
and returns without starting while it is held. A deferred relaunch of a restart
falls back from `Restarting` to `Stopped`, so reconcile starts the server once the
slot is free and the goal is still On (SE-2355). A restore claims the slot and then
re-checks that the process is inactive. Reconcile skips a server for as long as
its world backup runs, so a goal-`Off` stop waits for the backup too.
A start counts as active from its claim: `IsServerProcessActive` is true while
`StartInProgress` is set, before the process exists. With the goal `Off`,
reconcile cancels a start still preparing its launch (`Stopping`, "Cancelling
start.") instead of marking a pending relaunch `Stopped`, and an earlier
process's exit handled after a new start was claimed only drops that process
(SE-2361).
Since the slot dies with Quasar, world and server restores also write a
`restore-in-progress` file in the server's Quasar folder before the first file and
delete it after the last ([`ServerRestoreMarker`](../../Quasar/Services/Backup/ServerRestoreMarker.cs)).
While it exists, `StartProcessAsync` faults the start with "Restore was interrupted"
instead of launching on half restored files (SE-2358).
A direct import claims the slot before rechecking that the process is inactive
and the goal is Off. While import activation holds it, catalog edits, deletion,
goal changes and restart requests are refused. A managed source world also holds
its maintenance slot while files are copied.

Import stages a complete new save and checks the server definition revision
before selecting it; the previous save stays on disk and the goal stays Off.
See [World import](../WorldImport.md).

## Process state

The observed supervisor lifecycle. The UI treats `Starting`, `Stopping`, and
`Restarting` as transitionary states: `Start`, `Stop`, `Restart`, and `Save`
actions are disabled while a server is already transitioning. `Starting` and
`Restarting` keep an immediate `Kill` action so an accidental or wedged launch
can still be cancelled before the agent attaches, and `Stopping` has it too
because Quasar never force-ends a stop on its own (see below). `Running` shows
`Stop`/`Restart`; `Stopped`, `Crashed`, and `Faulted` show `Start`. The
Dashboard problem banner can clear `Crashed`/`Faulted` error status back to
`Stopped` after setting the goal `Off`.

Restart is a supervisor-owned stop/start sequence. Reconciliation does not
auto-schedule an agent-refresh restart. If a connected running server's deployed
Magnetar local `Quasar.Agent.dll` hash differs from the bundled deployable
agent, Quasar warns that a manual restart is required; the subsequent launch prep
copies the bundled plugin into Magnetar's local plugin folder before starting
the DS process.

```mermaid
stateDiagram-v2
    direction LR
    [*] --> Stopped
    Stopped --> Starting: goal On (no restart pending)
    Stopped --> Restarting: goal On (restart pending)
    Starting --> Running: agent attached, snapshot ready
    Starting --> Restarting: startup inactivity/hard limit, retry budget remains
    Starting --> Stopping: operator Kill (cancel launch)
    Starting --> Faulted: launch preflight/prep failure / attach retries exhausted
    Starting --> Restarting: failed start, RestartOnCrash within budget
    Starting --> Crashed: failed start, RestartOnCrash off
    Running --> Stopping: goal Off
    Running --> Restarting: unhealthy, uptime or scheduled
    Running --> Crashed: unexpected exit (code != 0)
    Running --> Stopped: clean exit, not requested
    Restarting --> Starting: relaunch begins
    Restarting --> Stopping: operator Kill pending launch
    Restarting --> Faulted: attempts exhausted
    Stopping --> Stopped: process exited
    Stopping --> Stopped: operator Kill (stuck stop)
    Stopping --> Faulted: stop failure
    Crashed --> Restarting: RestartOnCrash, within budget
    Crashed --> Starting: operator Start retry
    Crashed --> Stopped: goal Off / clear error status
    Faulted --> Starting: operator Start after cause fixed
    Faulted --> Stopped: clear error status
```

![Dedicated server process state](diagrams/ds-process-state.png)

The dashboard shows this machine live under each server's **Live details → Lifecycle**
([`ServerLifecycle`](../../Quasar.Client/Lifecycle/ServerLifecycle.cs)). The current state is highlighted, and each
possible next state is listed with its event, a default expected wait and, when the admin can trigger it, the
**Start**, **Stop**, **Restart**, **Kill** or **Clear error** control. These controls use the same operations and
confirmations as the card buttons. See [Cluster Lifecycle](ClusterLifecycle.md#the-lifecycle-panel) for how the panel works.

| State | Meaning | Normal next states |
| --- | --- | --- |
| `Stopped` | No managed process is running. | `Starting`, `Restarting` |
| `Starting` | Launch in progress; agent/game snapshot not ready yet. | `Running`, `Stopping`, `Faulted` |
| `Running` | Process is alive; agent attached or reconnecting. | `Stopping`, `Restarting`, `Crashed` |
| `Stopping` | Graceful stop in progress; waiting for exit. | `Stopped`, `Faulted` |
| `Restarting` | Intentional restart sequence in progress. | `Starting`, `Running`, `Faulted` |
| `Crashed` | Process exited unexpectedly. | `Starting`, `Restarting`, `Stopped` |
| `Faulted` | Launch/restart failed or attempts exhausted. | `Starting` after the cause is fixed, `Stopped` after clear error status |

**Restart policy & faults** (all in [`DedicatedServerSupervisor`](../../Quasar/Services/DedicatedServerSupervisor.cs)):

- Crash detection: a non-zero exit with no stop requested becomes `Crashed`;
  `HandleProcessExitedAsync` re-launches via `Restarting` when `RestartOnCrash`
  is set (then also after an exit with code 0 that nobody requested; without
  it such an exit ends `Stopped` and reconcile starts the server again while
  the goal is `On`) and the consecutive attempt budget (`RestartAttempts` vs
  `MaxRestartAttempts`, default 3) is not exhausted, after
  `RestartDelaySeconds`. When the budget is exhausted the server becomes
  `Faulted` and reconciliation does not keep trying. The attempt counter resets
  after a server runs past the reset window.
- Failed start: a process that exits before it reaches `Running`, without a
  stop Quasar asked for, failed to start, even with exit code 0 (the DS gives up
  a world it can't load and exits on its own). It takes the crash path above
  with "Start failed: process exited with code N before the world was ready",
  so it ends `Crashed` or, after the restart budget, `Faulted`. The error line
  shown for it comes from the DS log first, which holds the reason. Quasar.Agent
  reports no `AdminStop` for a stop before the session is ready
  (`AdminPlugin.ReportRequestedStop`), so the goal stays `On`.
  The replacement process of a restart counts as starting too, so a start that
  keeps failing uses up the restart budget.
- `Faulted` is reached from `SetFaulted` on launch-prep failures (missing world
  save selection, missing save files, runtime not ready, executable/working-dir
  missing, world preflight failure, runtime prep failure, process start failure)
  or from crash-restart budget exhaustion. An
  explicit operator `Start` resets the streak and retries after the cause is
  fixed; the reconcile loop does not auto-retry `Crashed`/`Faulted` states.
  These two states are in memory only: after a Quasar restart a server without
  a process to adopt is `Stopped`, so reconcile starts it again if its goal is
  still `On`.
- A Quasar restart keeps the goal and the running process (adopted by its
  saved PID as `Running`, or `Starting` if that was saved), not what was in
  flight: a restart that was waiting for the old process to exit is forgotten,
  a goal-`Off` stop is asked again by the next reconcile pass, and a world
  backup or restore that was running ends with the process. A restore cut off
  this way leaves its marker behind, so the server faults instead of starting.
- World preflight blocks a known Space Engineers init crash: if
  `Sandbox_config.sbc` has `EnableOxygen=false` and the save contains
  oxygen-capable blocks or definitions such as O2/H2 generators, Quasar faults
  before starting the DS process. Enable oxygen or remove the oxygen blocks to
  start the world.
- Launch preparation validates Steam's per-instance `appworkshop_244850.acf`
  against the installed Workshop content directories. For a parseable manifest,
  Quasar removes only stale `WorkshopItemsInstalled` records whose content is
  missing; it preserves item details, healthy/local-overridden content, and
  partial downloads so Steam fetches only missing required items. A malformed
  manifest cannot be repaired by item ID, so Quasar moves that manifest and its
  partial `downloads` directory into `WorkshopCacheQuarantine` for a full rebuild.
- Clear error status is an explicit operator acknowledgement for a non-running
  `Crashed`/`Faulted` server. It sets the goal `Off`, resets health/restart
  counters and mod-download failure details, and returns the process state to
  `Stopped`.
- Agent attach retries: while a process is still `Starting`, health monitoring
  waits up to `AgentStartupHardLimitSeconds` for Quasar.Agent. During that
  window, writes to the Dedicated Server or Magnetar logs reset the
  `AgentStartupGraceSeconds` inactivity timer. A socket `hello` is not considered
  fully attached until the first telemetry snapshot arrives, so rollover and
  adopted-process reconnects use the same activity-aware policy instead of the
  shorter heartbeat timeout. If the agent does not attach and
  `AutoRestartOnUnhealthy` is enabled, the supervisor kills the starting process,
  waits `AgentAttachRetryDelaySeconds`, and relaunches. After
  `AgentAttachRetryAttempts` consecutive attach retries, the server becomes
  `Faulted`.
- Planned restarts come from the health policy (`Unhealthy` +
  `AutoRestartOnUnhealthy`), `MaximumUptime`, `DailyRestartTimeLocal`
  (optionally staggered by `AvoidSimultaneousScheduledRestarts`), and the
  Quasar Agent `!restart [seconds]` command. Agent-requested restart is tracked
  as `Restarting` after the chat countdown and before the process exits; the
  subsequent clean exit is relaunched without consuming crash-restart budget.
- Reconcile runs a planned restart after the other actions of its pass. The
  restart re-reads the goal then and gives up when it is `Off`; it never writes
  the goal. Only the admin's Restart and the in-game `!restart` set it `On`. A
  goal set `Off` while the restart waits for the old process to stop cancels
  the relaunch (SE-2356).
- Every restart records its cause, human-readable reason, request time,
  completion time, and outcome (`Pending`, `Recovered`, or `Failed`). The latest
  record is persisted with supervisor runtime state and appears in both
  Dashboard card and list views, so generic stop/start messages do not erase
  the original reason.
- Health-policy restart requests are warnings in Quasar's `quasar.log`. When
  the agent is connected, Quasar also sends the reason with the graceful-stop
  command; Quasar.Agent logs it through PluginSdk before shutdown, which writes
  it to the instance's Magnetar `info_*.log` and queues it for Recent plugin
  logs. If the unhealthy condition includes a missing or disconnected agent,
  Quasar logs that Magnetar-side delivery was unavailable while retaining the
  reason in Quasar's log and UI.
- No automatic kill of a running server. A stop or restart sends `SaveWorld`
  (15 s wait) and `StopServer` through `WatchStopAsync`, which polls every
  second until the process exits and resends both to every new agent
  connection, so a stop that began while the agent was offline still saves.
  `StopServerAsync` returns to its caller after `StopWaitBeforeReturn` (30 s;
  null waits for the exit) but the watch keeps going. After
  `StopAttentionDelay` (3 min) it raises an attention notice. A restart whose
  old process is still running stays `Restarting` with `IsRestartPending`, and
  the exit handler relaunches it. Only the operator's `KillServerAsync`
  (Starting, Restarting, Stopping) and the startup attach retry kill.
- Health-restart cap: `TryReserveHealthRestart` allows `HealthRestartLimit` (3)
  health-policy restarts per `HealthRestartWindow` (30 min). The next one sets
  `HealthRestartsPaused` and an attention notice instead. A manual restart, or
  the server being down with goal Off, resumes them. The count is in memory
  only.
- Attention: `AttentionMessage` / `AttentionAtUtc` on the runtime snapshot mark
  where Quasar stopped acting on its own. `InstanceNotificationMonitor` posts
  one "Instance needs an admin" notice per new `AttentionAtUtc` when the
  account's `NeedsAttention` preference is on (the default). A new process
  start clears them.
- Shutdown gate: `ApplicationStopping` closes every agent socket before the
  supervisor's `StopAsync` runs. From the moment it fires, reconcile queues no
  starts or automatic restarts and stops executing queued actions, and a
  process exit counts as requested, so the disconnects it causes never become
  health-policy or crash restarts. The token reports cancellation before its
  callbacks close the sockets, so a pass that saw the disconnect also sees the
  gate.
- The supervisor writes runtime state (`supervisor-state.json`) on a 150 ms
  debounce after every change, and immediately after launching a process, so
  a Quasar crash right after a start still leaves the new PID on disk for
  adoption. Writes are serialized and each takes a fresh snapshot.
- The launch itself is written before the process starts (`LaunchingSinceUtc`)
  and cleared with the PID. If Quasar dies in between, the next worker finds a
  launch without a PID: it starts nothing for `OrphanWatchSeconds` (at least the
  startup hard limit), counts the server as active for restores and imports,
  and adopts the process whose Quasar.Agent says hello for that server. The stop
  watch sends save and stop only to an agent whose hello names the process
  being stopped (SE-2359).

---

## Health state

Computed every reconcile pass by `EvaluateHealth`. Health drives automated
recovery: an `Unhealthy` server with `AutoRestartOnUnhealthy` is restarted;
`Warning` only surfaces in the UI / Discord presence.

```mermaid
stateDiagram-v2
    [*] --> Unknown
    Unknown --> Healthy: agent snapshot received, heartbeat fresh, sim progress OK
    Unknown --> Warning: startup logs active / waiting for first snapshot / goal Off but still running
    Unknown --> Unhealthy: startup inactivity or hard limit / not running while goal On
    Healthy --> Warning: uptime > warn threshold
    Healthy --> Unhealthy: heartbeat stale / sim progress stalled / uptime > recycle
    Warning --> Healthy: condition clears
    Warning --> Unhealthy: heartbeat stale / sim stalled / uptime > recycle
    Unhealthy --> Healthy: recovers (typically after restart)
    Unhealthy --> Warning: partial recovery
    note right of Unhealthy
        Unhealthy + AutoRestartOnUnhealthy
        triggers a reconcile restart
    end note
```

![Dedicated server health state](diagrams/ds-health-state.png)

| State | When | Effect |
| --- | --- | --- |
| `Unknown` | Monitoring disabled, or transitional (starting/restarting), or `goal Off` and stopped. | None. |
| `Healthy` | Agent telemetry snapshot received, heartbeat fresh, simulation progress above threshold, uptime under warn threshold. | None. |
| `Warning` | Agent startup logs remain active within the hard limit, waiting for the first telemetry snapshot, an established agent disconnected (or reconnected without a snapshot yet) for no longer than `AgentHeartbeatTimeoutSeconds` since its last telemetry (`LastAgentTelemetryAwake`), uptime past the warn threshold, or `goal Off` but process still running. | Surfaced in UI/Discord only. |
| `Unhealthy` | Agent startup log inactivity or hard limit expired, an established agent without telemetry for longer than `AgentHeartbeatTimeoutSeconds`, heartbeat stale beyond `AgentHeartbeatTimeoutSeconds`, simulation-frame progress stalled, uptime past recycle threshold, or process not running while `goal On`. | Auto-restart if `AutoRestartOnUnhealthy`, up to the health-restart cap. |

The simulation-frame check mirrors the dedicated server's own watcher:
`frameProgressScore = deltaFrames / (elapsedSeconds * 60)` is compared against a
configurable minimum, with save-in-progress windows resetting the baseline
instead of counting as a stall (`EvaluateSimulationProgress`).
Collecting the first simulation-progress baseline is `Unknown`, not `Warning`;
the card can show the state, but it does not raise a dashboard warning
notification.

These timeouts count only time the host was awake (`AwakeClock`), so a healthy
server isn't restarted when the PC wakes from sleep (DIS-0277): heartbeat age,
time without telemetry, the simulation-frame window, both agent startup limits,
`OrphanWatchSeconds` and `StopAttentionDelay`. A server that really hung is
found once the timeout has passed in time awake. `AwakeClock` reads
`QueryUnbiasedInterruptTime` on Windows and `Stopwatch` (`CLOCK_MONOTONIC`) on
Linux. On Windows with .NET 10, `Stopwatch` and `Environment.TickCount64` keep
counting during sleep. The frame window is the shorter of the time between the
agent's two captures (wall clock) and the time awake between receiving them, so
it needs nothing new from the agent. Process uptime (the warn and recycle
thresholds, `MaximumUptime`) and `DailyRestartTimeLocal` stay on the wall clock.

---

## Related

- [Agent Connection](AgentConnection.md) — the agent attach/heartbeat that feeds health.
- [Architecture › Process Supervision](../QuasarArchitecture.md#process-supervision)
- Back to the [State Machine Index](Index.md).
