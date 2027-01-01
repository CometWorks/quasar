# QuasarLifecycle model

One standalone Dedicated Server under Quasar's supervisor: the goal an admin sets, the reconcile
tick that drives the process toward it, the agent connection that carries save and stop, the
per-server maintenance slot with the world backup and restore jobs that take it, automatic
restarts, and Quasar itself stopping and coming back while the server keeps running. The model
looks for interleavings between these that the per-machine pages do not cover.

Left to other models: Quasar's own update, cluster backups and the daily restart of a cluster
([QuasarUpdate](../QuasarUpdate/README.md)), and clusters, the Host executor and regions
([QuasarCluster](../QuasarCluster/README.md)).

## Sources

- Pages: [Dedicated Server Lifecycle](../../DedicatedServerLifecycle.md), [Backup Jobs](../../BackupJobs.md),
  [Agent Connection](../../AgentConnection.md), [Managed Runtime Provisioning](../../ManagedRuntimeProvisioning.md),
  [Config Profile Changes](../../ConfigProfileChanges.md).
- Code: `Quasar/Services/DedicatedServerSupervisor.cs`, `Quasar/Services/Backup/ServerRestoreCoordinator.cs`,
  `Quasar/Services/Backup/QuasarBackupService.cs`, `Quasar/Services/Backup/AutomaticBackupService.cs`,
  `Quasar/Services/AgentRegistry.cs`, `Quasar/Services/AgentSocketHandler.cs`,
  `Quasar/Services/DedicatedServerCatalog.cs`, `Quasar/Services/ManagedDedicatedServerRuntimeResolver.cs`.

Last compared with the code on 2026-12-06, Quasar `main` at `3463911e`. None of the files above
changed since the model was written (`44969f4b`), so the model, its maps and its findings stand.
The daily restart added meanwhile (`Quasar/Services/Restart/ScheduledRestartService.cs`, SE-2377)
sends no stop or start to a standalone server: `RestartTargets` resolves clusters only and the
API refuses kind `Server`. It is modeled in QuasarUpdate.
On 2026-12-09 (`main` at `75405524`, unchanged files) the fixes of SE-2355, SE-2356, SE-2359 and
SE-2361 went into the code and the model together.
On 2027-01-01 (DIS-0277) the supervisor's timeouts moved to `AwakeClock`, which leaves out host
sleep. The model has no clock: a timeout is an action that can fire at any time its guard allows,
so no action or property changed. Only the `orphanWait` row and the `OrphanTimeout` assumption did.
On 2027-01-01 the Magnetar swap of DIS-0171 went into both; the other files were not compared again.

Where the pages and the code differed (the model follows the code; the pages were corrected with
this model unless noted):

| Page said | Code does |
| --- | --- |
| A clean exit nobody requested ends `Stopped` | With `RestartOnCrash` it restarts through `Restarting` like a crash; `HandleProcessExitedAsync` does not look at the exit code there |
| Reconcile never retries `Crashed` or `Faulted` | True while Quasar runs. Both are in memory only: after a Quasar restart the server is `Stopped` and reconcile starts it if the goal is `On` |
| (nothing) | A Quasar restart forgets a restart that waits for the old process to exit, and any running backup or restore |
| The maintenance slot is for restores and imports | World backups take it too, and reconcile skips the server while one runs |
| `LatestSave` uses the latest `Backup` snapshot "when one exists" | Otherwise it archives the world folder itself, and since SE-2357 only while the server is inactive |
| Self-update page: no word on cluster backups | `cluster-backup.lock`, see QuasarUpdate |

## Actors and state

| Model | Meaning | Page | Code |
| --- | --- | --- | --- |
| `goal` | Desired state On/Off, on disk | Lifecycle, Goal state | `DedicatedServerDefinition.GoalState`, `DedicatedServerCatalog.SetGoalStateAsync` |
| `pidFile` | Saved pid of the launched process | Lifecycle, last bullet of Restart policy | `PersistStateSnapshotAsync`, `supervisor-state.json` |
| `world`, `marker` | World files whole or half restored. A server restore with an embedded or selected world uses the same write phase. Keeping the current world (rsKeep) requires no interrupted restore and leaves the world whole (KeepWorldSafe). Also models the restore-in-progress marker (SE-2358) | Backup Jobs | `QuasarBackupService.RestoreWorldEntries`, `ServerRestoreMarker` |
| `alive`, `crashed`, `nextPid` | Server processes of this server and their exit codes | | `Process`, `IsProcessActive` |
| `qUp` | The Quasar process | Self-Update | |
| `st` | Process state; `Faulted` is folded into `Crashed` | Lifecycle, Process state | `ManagedServerState.State` |
| `proc`, `stopReq`, `restartPending`, `startInProgress` | Supervisor fields of the server | Lifecycle | `ManagedServerState.Process`, `StopRequested`, `IsRestartPending`, `StartInProgress` |
| `persistDue` | A launch (or adoption) whose pid is not saved yet | | end of `StartProcessAsync`; `NotifyChanged` after an adoption |
| `intent` | The launch saved before the process starts, until its pid is saved (SE-2359) | | `ManagedServerState.LaunchingSinceUtc`, saved in `supervisor-state.json` |
| `orphanWait` | After a Quasar restart: a saved launch without a pid; reconcile waits for its agent | | `ManagedServerState.OrphanWatchUntilAwake` |
| `relaunch` | The exit handler's delayed start | Lifecycle, Crash detection | tail of `HandleProcessExitedAsync` |
| `queuedRestart` | A restart reconcile decided and has not run yet | Lifecycle, Planned restarts | `ReconcileAction.Restart` in `ReconcileAsync` |
| `restartRec`, `restartOf` | A pending restart record and the process it asked to exit | Lifecycle | `LastRestart`, `IsAwaitingRestartExit` |
| `restartStage` | `RestartServerAsync` between its stop and its start | | `RestartServerAsync` |
| `watch`, `delivered` | The stop watch and whether the current connection got save and stop | Lifecycle, "No automatic kill" | `WatchStopAsync` |
| `gate` | The maintenance slot and the phase of the job holding it | Lifecycle, World file maintenance; Backup Jobs | `ServerRestoreCoordinator`, `WriteWorldBackupFileAsync`, `TryBeginServerRestore` |
| `conn`, `stopSent` | The agent connection the registry holds for this server and a stop queued on it | Agent Connection, Supervisor side | `AgentRegistry.TryUpsertHello`, `MarkDisconnected`, `SendCommandAsync` |
| `wanted`, `misdelivered`, `updatedWhileUp` | History for S7, S2, S6 | | |

## Actions

| Action | Meaning | Code |
| --- | --- | --- |
| `Claim` (definition) | Locked block of a start: refuse while stopping, active, starting; defer while the slot is held, and a deferred relaunch falls back to `Stopped` | `StartServerAsync` |
| `Stop` (definition) | Locked block of a stop, starts the watch | `StopServerAsync` |
| `StartLaunch` | Launch, or give up a cancelled or refused start (an interrupted restore's marker faults it); launch-time update of the shared installs | `StartProcessAsync`, `ResolveDedicatedServer64PathAsync`, `EnsureManagedMagnetarInstallAsync` |
| `MagnetarCheck` | The hourly or manual check swaps a new Magnetar release into the shared install, only while no process runs from it | `EnsureManagedMagnetarInstallAsync`, `GetMagnetarInstallUsers`, `FindProcessesRunningFrom` |
| `PersistPid` | Save the pid; the launch's `intent` goes with it | `PersistStateSnapshotAsync` |
| `AgentConnect`, `AgentDrop` | Hello accepted; socket lost, its queued commands cancelled | `AgentRegistry.TryUpsertHello`, `MarkDisconnected` |
| `WatchDeliver`, `AgentStop` | Save and stop sent to the connected agent if its hello names the process being stopped; the process saves and exits | `WatchStopAsync`, `RequestGracefulStopAsync`, Quasar.Agent `GameThreadCommandQueue` |
| `ProcCrash` | Process dies with a non-zero code, at any time, also during a stop | |
| `HandleProcessExited`, `Relaunch` | Exit handling and its delayed restart; a late exit only drops the old process while a start is claimed | `HandleProcessExitedAsync` |
| `RcStoppingDone`, `RcRestartCancelled`, `RcOnline`, `RcStart`, `RcStop`, `RcDecideRestart` | Branches of one reconcile pass; `RcStop` also cancels a start in flight when the goal is Off | `ReconcileAsync` |
| `RestartExec`, `RestartAfterStop` | Automatic restart: give up when the goal is Off, else stop; then the start (goal still On) or the wait for the old process | `RestartServerAsync` |
| `SetGoal`, `Kill`, `ClearErrorStatus` | Operator | `SetGoalStateAsync`, `KillServerAsync`, `ClearErrorStatusAsync` |
| `BackupLatest`, `BackupStopBegin`, `BackupSaved`, `BackupStopWaitDone`, `BackupStopTimeout`, `BackupDone` | World or full server backup: selected save while stopped, game snapshot while active, or stop and back up | `WriteSaveBackupAsync`, `ResolveWorldSnapshotSource`, `LiveWorldBackupRefusedException` |
| `RestoreClaim`, `RestoreRecheck`, `RestoreDone` | Server or world restore. Hold the slot and marker through both writes or preserve the world in rsKeep | `TryBeginServerRestore`, `RestoreServerArchiveAsync`, `RestoreWorldEntries` |
| `QuasarCrash`, `QuasarStart` | Quasar stops for any reason with servers preserved; adoption by saved pid, or a wait for the agent of a saved launch | `StopAsync` with `PreserveServersOnShutdown`, `RestorePersistedRuntimeState` |
| `RcAdopt`, `OrphanTimeout` | Reconcile adopts the process named by the agent's hello, or ends the wait after `OrphanWatchSeconds` | `ReconcileAsync`, `AdoptProcess` |

Failure actions: `QuasarCrash` at any step, `ProcCrash` (also during a stop), `AgentDrop` (a lost
command or response is a drop before the agent ran it), `SetGoal` during any job, two operator
actions in a row without reconcile in between, `BackupStopTimeout`.

## The interface for other models

SE-2324 (Quasar and cluster integration) builds on these names in `QuasarLifecycle.tla`:

- `gate`, with `GateFree`, `BackupHeld`, `RestoreHeld`: the per-server maintenance slot.
- `Jobs`: the lifecycle-changing jobs, `{"start", "stop", "restart", "backup", "restore"}`. A start
  is `startInProgress`, a stop is `watch # 0` or `st = "Stopping"`, a restart is `queuedRestart`,
  `restartStage` or `relaunch`, a backup or restore is the `gate` phase.
- `Active`, `ServerActive`: the two "is it running" tests of the code. `ServerActive` counts a
  claimed start (`startInProgress`, SE-2361) and the wait for a launch without a pid
  (`orphanWait`, SE-2359); use it to ask whether anything may write the world.
- `goal` and `wanted`: the durable goal and what the operator asked for last.

## Simplifications and assumptions

- One server. A standalone server's own schedule (`DailyRestartTimeLocal`), maximum uptime and the
  health policy are the three causes behind `RcDecideRestart`; the model does not tell them apart.
  The stagger of these restarts across servers is left out; another server on the
  shared Dedicated Server and Magnetar installs is the constant `OtherServerRuns`.
- `Faulted` is `Crashed`: both wait for the operator. Restart budgets and the health-restart cap
  are left out; the failure bounds stand in for them.
- The agent connects when the session is ready; hello without telemetry is not a separate state.
  The agent-attach retry (`RetryAgentAttachAsync`) is not modeled; it relaunches through the same
  `StartServerAsync` as a crash restart.
- In-game `!stop`, `!quit`, `!restart`, the Discord commands, the manual Restart, world import,
  Save and back up and configuration backups are not modeled. Import takes the same slot
  as a restore and also requires goal Off.
- A game-made `Backup` snapshot is taken as safe to read at any time. Not checked against the game.
- An adopted process is `Running` at once.
- Config profile changes have no lifecycle gate: restart-required changes are read at the next
  launch. They entered the model only through SE-2356 (a whole-definition write from a stale
  copy), which is fixed.
- Pid reuse by the operating system is ignored.
- Saving `supervisor-state.json` succeeds. A failed write is only logged, for the launch as for
  the pid.
- `OrphanTimeout` fires only when no process of the server runs: a process that runs has its agent
  connected within `OrphanWatchSeconds` (at least the startup hard limit and three reconnect
  intervals), since Quasar.Agent connects at plugin init, before the world loads. The window counts
  only time the host was awake, so a host sleep can't end it early (DIS-0277).
- The agent's hello carries the pid of the process Quasar launched: Magnetar runs the Dedicated
  Server in its own process. `AgentHello.ProcessId` 0 (an agent too old to send it) is not fenced.

## Properties

| | Property | Promise | Ticket plan item |
| --- | --- | --- | --- |
| S1 | `OneProcess` | One server never has two processes | one job at a time |
| S2 | `StopFenced` | A stop reaches only the process it was requested for | stop fencing |
| S3 | `BackupReadsQuiet` | A backup archives the live world folder only while nothing can write it | backup against start |
| S4 | `RestoreExclusive` | While a restore rewrites the world, no start is claimed and no process runs | one job at a time |
| S5 | `NoRunOnTornWorld` | No process runs on a world a restore left half written | backup against restore/start |
| S6 | `NoUpdateWhileUp` | The shared Dedicated Server and Magnetar installs are not updated under a running server | update with the server up |
| S7 | `GoalKept` | The goal on disk is the one the operator asked for last | goal change never lost |
| S8 | `RestartHasOwner` | A server waiting in `Restarting` without a process has something that will start it | (short trace for L1) |
| L1 | `Converges` | Once failures and operator actions stop: no process for Off; for On a running one or an error state | reconciler converges |
| L2 | `GateReleased` | No job holds the slot forever | no job holds the gate forever |

Fairness is on what Quasar, the agent and a running job do by themselves. A stop needs the agent:
a server whose agent never connects stays `Stopping` by design (Quasar does not kill), which the
fair agent actions exclude.

## Runs

Bounds unless noted: 3 launches, 2 operator actions, 1 Quasar stop, 1 process crash, 1 connection
loss, 1 automatic restart, 1 backup, 1 restore; `RestartOnCrash` on, no snapshot, another server
running. sdx2, 2 workers, 2026-12-09, with the fixes of SE-2355, SE-2356, SE-2359 and SE-2361 in
the model.

| Configuration | Variant | Expectation | Distinct states | Time |
| --- | --- | --- | --- | --- |
| `Fixed.cfg` | all fixes | S1 to S8 hold | 134,398 | 5 s |
| `FixedLive.cfg` | all fixes | L1, L2 hold | 134,398 | 32 s |
| `FixedNoCrashRestart.cfg`, `FixedLiveNoCrashRestart.cfg` | all fixes, `RestartOnCrash` off, snapshot exists | S1 to S8; L1, L2 | 90,415 | 4 s, 18 s |
| `Main.cfg` | no fix | `TypeOK` | 181,760 | 5 s |
| `FixedLarge.cfg` (manual) | all fixes; 4 launches, 3 operator actions, 2 Quasar stops, 2 crashes | S1 to S8 | 1,478,242 | 25 s |
| `FixedLiveLarge.cfg` (manual) | all fixes; 4 launches, 3 operator actions, 2 Quasar stops | L1, L2 | 582,564 | 100 s |

## Findings

Each was checked against the code by reading it; none was reproduced on a running Quasar. Every
`Fix...` constant is `FALSE` for the code as it is and `TRUE` for the fix its ticket suggests; the
constant and its `Main...` configuration go when the fix is merged; the row then says `fixed`,
and the model describes the fix as built. Each fixed one has a regression test in
`Quasar.Tests/ServerRestartLifecycleTests.cs`.

| Ticket | Constant | What TLC found |
| --- | --- | --- |
| SE-2355 | fixed | A relaunch (crash restart, automatic restart) that `StartServerAsync` defers because a backup or restore holds the slot is never retried: the server stays `Restarting` with no process. Reconcile only starts from `Stopped`. Fixed: the deferred relaunch falls back to `Stopped` |
| SE-2356 | fixed | A queued automatic restart writes goal On from a stale definition after the admin set it Off: the Off is lost and the server restarts. Fixed: an automatic restart re-reads the goal under the lock and never writes it; the admin's Restart and in-game `!restart` set it with `SetGoalStateAsync`; a goal set Off during the restart's stop cancels the relaunch |
| SE-2359 | fixed | A Quasar crash between the launch and the saved pid orphans the process: a second copy starts, and a stop goes to whichever agent holds the connection. Fixed: the launch is saved before the process starts; after a Quasar restart reconcile waits for the agent of such a launch and adopts the process its hello names, and `IsServerProcessActive` counts that wait; the stop watch sends save and stop only to the agent of the process it stops |
| SE-2361 | fixed | "Restart cancelled" in reconcile and a late exit handler set `Stopped` or `Crashed` while a start is in flight, so a restore passes its checks and writes under a launching server. Fixed: "Restart cancelled" waits for the start, reconcile cancels a start in flight when the goal is Off, a late exit handler only drops the old process, and `IsServerProcessActive` counts a claimed start |

Fixed and modeled as built (the constant and its `Main...` configuration are gone):

| Ticket | Fix | What TLC found before |
| --- | --- | --- |
| SE-2360 | `UpdateManagedDedicatedServerAsync` asks, under `_dedicatedServerInstallLock`, which other servers have a claimed start or a live process (`DedicatedServerSupervisor.GetServersUsingInstall`) and postpones `app_update` while there are any, at launch and for the manual check and cluster setup; the Updates page shows the postponement. `StartLaunch` updates only when `OtherServerRuns` is off. The model has one server, so the race of two launches is argued in the code: a later start waits on the install lock, an earlier one counts through `StartInProgress` | The launch-time `app_update` of the shared install runs while another server runs from it |
| DIS-0171 | A new Magnetar is prepared beside the shared install and swapped in by rename, under `_magnetarInstallLock`, only while `GetServersUsingInstall` names no server and no process runs from the folder (`FindProcessesRunningFrom`). `StartLaunch` covers the launch, `MagnetarCheck` the hourly and manual check | The install was deleted and written again under running servers. With only Quasar's own view of its servers, TLC finds S6 violated in 7 steps: Quasar stops before it saved a launch's pid, comes back, and swaps the install before it adopts that server |
| SE-2358 | `ServerRestoreMarker`: the world and server restores write `Magnetars/<server>/restore-in-progress` before the first file and delete it after the last. `StartProcessAsync` checks it first and faults with "Restore was interrupted". In the model `RestoreRecheck` sets `marker`, `RestoreDone` clears it, `StartLaunch` faults on it | A restore cut off by a Quasar stop leaves a half-written world; nothing remembers it and the server starts on it |
| SE-2357 | `WriteWorldBackupFileAsync` claims the slot, then fails a backup whose source is the live world folder while `IsServerProcessActive`; the automatic rule skips that server. `BackupLatest` carries the same guard | A `LatestSave` backup of a world without a snapshot archives the live folder while a start is in flight or the server runs |

The SE-2357 check is the restore's `IsServerProcessActive`, so it shares the hole of SE-2361: with
`FixCancelStart` off, TLC still finds S3 violated by the trace of `MainCancelStart.cfg` ending in
`BackupLatest` instead of `RestoreClaim` (sdx1, 2026-12-09). The SE-2361 fix closes it for both.

Seen in the model and not filed: after a Quasar restart `CompletePendingRestart` records a
forgotten restart as `Recovered` although the old process still runs. Cosmetic.

Holds as built: a stop is tied to the process object it was asked for (`WatchStopAsync` and
`KillServerAsync` capture it under the lock), and a queued `StopServer` dies with its connection,
and with the fencing of SE-2359 no stop reaches another process. The restore's
claim-then-re-check and the start's check-and-claim in one locked block exclude each other.
