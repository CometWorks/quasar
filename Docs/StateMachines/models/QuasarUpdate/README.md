# QuasarUpdate model

Quasar's own update and a cluster's daily restart against the cluster backup. The updater is a
separate service: it stops Quasar, replaces the application and starts it again. A cluster backup
runs inside Quasar and keeps a registry copy held on the Gateway until it is stored. The daily
restart (SE-2377) runs inside Quasar too: it stops the cluster through its goal at a set time and
starts it again, and its run is kept in a file so a Quasar restart resumes it.

The model checks the lock that keeps update and backup apart (`cluster-backup.lock`, SE-1351) and
reproduces the incident on the variant without it, and the state of an install whose updater was
never replaced (SE-2040). For the daily restart it checks that a cluster the schedule stopped is
started again whatever Quasar does in between, that a stop missed while Quasar was down does not
run late, and that the scheduled backup and the restart stay out of each other's way. After a
cluster update (a deploy) it checks that no scheduled backup copies the cluster in the hour after
the update's own backup, so the restore of that backup is not refused (SE-2157).

Left out: what the capture, the stop and the start do on the Hosts and the Gateway
([QuasarCluster](../QuasarCluster/README.md); here the cluster is five states as the restart
reads them), the update's staging, file replacement and rollback, and standalone servers
([QuasarLifecycle](../QuasarLifecycle/README.md): for them an update is a Quasar stop with the
servers preserved, and the daily restart does not apply).

## Sources

- Pages: [Self-Update and Release Cutover](../../SelfUpdateAndRelease.md), which describes the lock.
  The daily restart has no state machine page; the admin handbook page
  `skills/quasar-book/DailyRestart.md` describes it.
- Code: `Shared/Updates/ClusterBackupLease.cs`, `Quasar.Updater/QuasarUpdater.cs`
  (`AcquireBackupLeaseAsync`, `BackupWait`), `Quasar/Services/ClusterBackupService.cs`
  (`EnterBackupLease`, `CaptureDueAsync`, `CaptureOnlineCoreAsync`, `CaptureCoreAsync` with an
  update ID),
  `Quasar/Services/Restart/ScheduledRestartService.cs`, `RestartTargets.cs`, `ClusterRestartUpdates.cs`,
  `RestartScheduleStore.cs`, `ClusterCatalog.cs` and `ClusterUpdateService.cs`.
- Tickets SE-1351 (fixed by quasar#394 and cluster#67), SE-2040 (open), SE-2377 (daily restart),
  SE-2415 and SE-2416 (found here, now fixed), SE-2157 (the scheduled backup after a cluster update).

Last compared with the code on 2026-12-07, Quasar `main` at `a9453fab` with the SE-2415 and SE-2416
fixes. The updater, the lease and the capture are as they were on 2026-12-06, except that
`CaptureDueAsync` counts the newest backup of any kind as the last one, not only the scheduled ones
(SE-2157). The release workflow now publishes only on a version bump (quasar#528), which changes
how often an update is offered and nothing in this model.

## Actors and state

| Model | Meaning | Code |
| --- | --- | --- |
| `qUp` | The Quasar process | |
| `backup`, `due` | A capture in flight; a scheduled backup that is due or due again | `ClusterBackupService`, `AttemptKey` retry |
| `hold` | The Gateway keeps a registry copy for the capture | registry artifact, released in the capture's `finally` |
| `lease` | Who holds `cluster-backup.lock` | `ClusterBackupLease` |
| `upd`, `waited` | The updater's stage; whether its wait for the lock ran out | `QuasarUpdater`, `UpdateStage` |
| `cl` | The cluster as the restart reads it: `running`, `stopping`, `stopped` (clean-Down proof), `failed` (needs a recovery), `starting` | `RestartTargets.ClusterTarget.State`: goal, `ClusterReconcileStatus`, `IsProvenStopped` |
| `run` | The restart run on disk. Waiting includes `checking` or `queuedCheck` (attempt recorded), `changed` (preview invalidated), `updating` (managed update) and `ready` (done or skipped) | `RestartRun.Phase`, `UpdateId`, `UpdateMessage` and the matching cluster update in the catalog, with the run in `restart-schedules.json` |
| `mid` | The goal is Off and the run's `Stopping` phase is not saved yet (in memory) | between `target.StopAsync` and `Save` in `CountDownAsync` |
| `holdOut`, `missed` | The stop's wait for a backup ran out; Quasar was down until the stop's grace was over (5 minutes past the stop, or past the 10 minute hold when a backup held it) | `HoldLimit`, `MissedStopGrace`, `RestartRun.HeldUtc` |
| `recent` | The newest backup is a cluster update's and less than an hour old | `List(...).FirstOrDefault()` in `CaptureDueAsync` as `LastBackupUtc`, `AutomaticBackupService.IsDue` |
| `stored`, `cutShort`, `movedOnFailure`, `owed`, `lateStop` | History for the properties | |

## Actions

| Action | Meaning | Code |
| --- | --- | --- |
| `BackupDue` | The hour since the newest backup is over (any kind, SE-2157). Off with restart backups unless `OnlineWithRestartBackup` (SE-2870) | `CaptureDueAsync`, `IsDue`, `UsesRestartBackup`, `OnlineClusterBackupsWithRestartBackups` |
| `ManualUpdate(capture)`, `HourPasses` | A stopped update that takes a backup defers the next timed capture for an hour. Skipping it leaves the previous backup time and any due capture alone. | `ClusterUpdateRequest.SkipBackup`, `ClusterUpdateService.BeginCoreAsync` and Stopping in `AdvanceAllAsync`, `CaptureCoreAsync` |
| `BackupStart` | Schedule; take the lease (skipped while the updater holds it or a daily restart runs) and start the capture | `CaptureDueAsync`, `EnterBackupLease`, `IsRestarting` |
| `BackupStore` | Verified store, release with `?backup=stored` | `CaptureOnlineCoreAsync` |
| `BackupFail` | The capture fails on its own (Host timeout) and releases the copy | same, `finally` |
| `UpdateReady`, `UpdAcquire`, `UpdWaitExpired` | Update staged; take the lease, or go on after 30 minutes | `AcquireBackupLeaseAsync` |
| `UpdStop`, `UpdStart`, `UpdHealthy` | Stop Quasar (a running capture is cancelled), start it, release the lease when healthy | `QuasarUpdater` |
| `QuasarCrash`, `QuasarRestart` | Unplanned crash and the service manager's restart; the OS frees Quasar's lock, the run on disk stays | |
| `SchedBegin` | First reminder due, cluster running and not busy: the run starts | `BeginAsync` |
| `HoldExpires`, `LongOutage` | Time passing: the 10 minute hold; Quasar down past the stop's grace | `HoldLimit`, `MissedStopGrace` |
| `SchedStop`, `SchedStopSaved` | Stop time: goal Off, then the saved `Stopping` phase. Past the grace the run ends as skipped instead (SE-2416) | `CountDownAsync`, `Stopping` |
| `SchedAdopt` | A countdown at or past its stop time finds the goal already Off: the stop is its own, it saves `Stopping` (SE-2415) | `CountDownAsync`, its first check |
| `ClusterStopped`, `ClusterStopUnclean`, `ClusterServing` | The reconciler's outcomes of a stop and a start | `ClusterReconciler` (detail in QuasarCluster) |
| `SchedSeesStopped`, `SchedSeesFailed` | Clean stop: wait for the start. Unclean stop: the run ends, the admin recovers | `AdvanceAsync`, `Stopping` |
| `pending`, `EditPending` | Staging replaces the previous choice. Queue or cancel the prepared revision. Any change invalidates a preview in progress. Manual Restart with a queue uses the ordinary cluster update. | `ClusterCatalog.SetRestartUpdateAsync`, `RecordPreparationAsync`, `RecordUpdateAsync` |
| `window`, `SchedProbe`, `SchedRecheck` | The first successful check after the earliest start begins the stability interval. A failed check, a target change or a lost observation starts the wait over. | `WaitToStartAsync`, `_networkChecks`, `RestartRun.NetworkUpSinceUtc` |
| `SchedCapture`, `SchedCaptured` | Confirm connectivity at the end of the interval and persist the snapshot ID before starting the job. Success allows maintenance to reuse the snapshot. Failure, interruption or the backup timeout goes to `alert` and allows startup without consuming the queue. Beside a running online capture only `alert` is possible. The timeout (`BackupTimeoutMinutes`, cancel in the job plus a fallback one minute later in the schedule) is what justifies the weak fairness on `SchedCaptured`. | `WaitToStartAsync`, `RestartRun.BackupId`, `RestartTargets.ClusterTarget.BeginBackup`, `BackupStatus`, `ScheduledRestartService.BackupTimeoutGrace`, `RestartBackupNotices`, `DeploymentSnapshots.RefuseDuringOnlineCapture` |
| `SchedCheck`, `SchedSkip` | Record one attempt before launching maintenance, or skip it. A preparation failure or lost job leaves the normal start available. | `WaitToStartAsync`, `RestartTargets.ClusterTarget.BeginUpdate`, `ClusterRestartUpdates.BeginScheduledAsync` |
| `SchedUpdate`, `SchedUpdated` | The stopped update stores a backup or verifies the restart backup, then completes with goal Off. The run waits for its own update across Quasar restarts. | `ClusterUpdateService.AdvanceAllAsync`, `RestartTargets.ClusterTarget.UpdateStatus` |
| `SchedStart`, `SchedDone` | Earliest start time, network check and `CanStartAsync` passed: goal On; the run ends when the cluster serves | `WaitToStartAsync`, `AdvanceAsync` |

`ManualBackupChoices` covers both manual update paths. `SkipBackup.cfg` checks liveness when every manual update skips the backup. Scheduled updates still use `SchedUpdate`.

`MigrationSkip.cfg` sets `ProfileMigration` and requests only skips, with scheduled restarts disabled.
`MigrationSkipRefused` checks that no update starts. This maps to the profile check in
`ClusterUpdateService.BeginCoreAsync` before Quasar changes the goal. The model treats a changed
profile as an input. Service tests check how Quasar compares staged settings and mod files with
the active preparation.

In `RestartBackup.cfg`, the Servers rule is enabled and `UsesRestartBackup` suppresses `BackupDue`.
`RestartBackupOnline.cfg` turns on `OnlineWithRestartBackup` (`QuasarBackupSettings.OnlineClusterBackupsWithRestartBackups`,
SE-2870): `BackupDue` runs beside restart backups. An online backup still copying when the stop's 10 minute wait runs
out meets the restart's own capture, which the Host refuses (`RefuseDuringOnlineCapture`), so `SchedCaptured` can
only end in the alert then. `RestartBackupOnlineOverlap.cfg` shows that path as a violation of `RestartCaptureAlone`.
The model treats the offline job as a persisted attempt with two outcomes. It abstracts the file transfer,
lease and verification inside that job. The existing `backup` variable tracks timed captures only.

Liveness assumes that the targets eventually stop changing and the network stays up long enough
to finish the checks. The model abstracts the interval as `probing`. Clock-driven tests in
`ScheduledRestartTests` check the elapsed time and the final probe.

Reminders, chat messages, time zones, the measured start, stop and whole restart times and individual packets are
left out, and so are the run's other exits: an admin starting or stopping the cluster during the
run (an admin's stop before the stop time calls the run off: "it is not running"), the schedule turned off, an update or roll-out that calls the countdown off, and the one hour
limit on a stop or start. A manual backup during a run is left out as well; only the scheduled one
waits.

## Variants

| Constant | `FALSE` | `TRUE` |
| --- | --- | --- |
| `RestartBackup` | timed automatic captures | automatic capture during a clean daily restart |
| `OnlineWithRestartBackup` | restart backups only | timed online captures too, beside restart backups |
| `QuasarUsesLease` | before quasar#394 | Quasar holds the lease while it backs up |
| `UpdaterUsesLease` | before quasar#394, or an updater installed before it (SE-2040) | the updater takes the lease before stopping Quasar |
| `StoredRelease` | every release of the registry copy moves the Gateway's last-backup time | only a release after a verified store does (quasar#394 with cluster#67) |

The SE-1351 fix is merged, so its switches would normally be gone. They stay because SE-2040 keeps
the half-fixed combination alive on existing installs.

## Properties

| | Property | Promise |
| --- | --- | --- |
| S1 | `NoBackupCutShort` | A planned restart cuts a running backup short only after its 30 minute wait ran out |
| S2 | `BackupTimeOnlyWhenStored` | The Gateway's last-backup time (bot ship cleanup) moves only for a stored backup |
| S3 | `LeaseKeepsApart` | No capture runs while the updater holds the lease |
| S4 | `BackupNeedsQuasar` | A running capture means a running Quasar |
| S5 | `ScheduledStopHasOwner` | A cluster the schedule stopped has a run that will start it again (not after an unclean stop: that one is the admin's) |
| S6 | `NoLateStop` | A scheduled stop missed by more than 5 minutes does not run |
| S7 | `StopWaitsForBackup` | The scheduled stop goes ahead under a running backup only after its 10 minute wait |
| S8 | `RestoreFreeAfterUpdate` | In the hour after a cluster update's backup no scheduled backup copies the cluster, so the restore of that backup is not refused |
| S9 | `UpdateWhileStopped` | During a scheduled activation the cluster stays stopped and the scheduled backup waits |
| S10 | `RestartQueueSafe` | An explicit queue takes precedence, a held revision stays pending and accepting the combined deployment consumes the queue once |
| S11 | `RestartBackupSafe` | During the backup window the cluster stays cleanly stopped. The timed backup never runs on this schedule. |
| L1 | `DueGetsStored` | A due backup is stored once failures stop |
| L2 | `UpdateFinishes`, `LeaseReleased` | An update finishes and the lease does not stay taken |
| L3 | `RunEnds`, `ComesBack` | A daily restart ends, and the cluster it stopped serves again unless the stop was unclean |

## Runs

Bounds: 2 backups, 2 updates, 1 failed capture, 1 expired wait, 1 Quasar crash, 1 daily restart,
1 expired hold, 1 unclean stop, 1 long outage, 1 cluster update. The fixed runs include scheduled maintenance, checked with 8 workers on 2026-12-13.

| Configuration | Variant | Expectation | Distinct states | Time |
| --- | --- | --- | --- | --- |
| `Fixed.cfg` | lock on | S1 to S10 hold | 365,288 | 1 s |
| `RestartBackup.cfg` | daily restart owns automatic backups | S5, S10, S11 and L1 to L3 hold | 10,244 | 2 s |
| `FixedLive.cfg` | lock on | L1 to L3 hold | 365,288 | 18 s |
| `SkipBackup.cfg` | manual updates skip the backup | S8 and liveness hold | 269,124 | 20 s |
| `Se1351Restart.cfg` | lock off | violates S1: the incident of 2026-11-11 | | under 1 s |
| `Se1351Cleanup.cfg` | lock off | violates S2: ships cleaned up after a failed backup | | 1 s |
| `Se2040OldUpdater.cfg` | Quasar on, updater off | violates S1: the incident of 2026-11-28 | | under 1 s |

## Findings

SE-1351 is reproduced in 5 steps (backup due, capture starts, update ready, the updater goes on
without the lease, it stops Quasar), and the fix carries S1 to S3. SE-2040 is the same trace with
a new Quasar and an old updater: Quasar's half of the lock does nothing alone.

The daily restart had two defects, both fixed. The model found them before any rig did; the unit
tests in `ScheduledRestartTests` reproduce each one on the code before the fix.

| Ticket | What TLC found | The fix |
| --- | --- | --- |
| SE-2415 | A Quasar crash between the goal Off and the saved `Stopping` phase: the resumed run is still in its countdown, finds the cluster not running, calls itself off, and nothing starts the cluster again (6 states, violates S5) | `SchedAdopt`: a countdown at or past its stop time that finds the goal Off takes the stop as its own. The same covers a stop request that fails after the goal was written |
| SE-2416 | Quasar goes down during the countdown and comes back long after the stop time: the run stops the cluster at once, late and without reminders (violates S6). The 5 minute grace applied only to a run that had not begun | `SchedStop` skips a stop whose grace is over and tells the players the restart is called off |

Taking either fix back out of the model brings its violation back (checked 2026-12-07).

Holds as built: the scheduled backup does not start during a run and the stop waits for a running
one up to its limit (S7), so the two do not hold each other up; with the two fixes every run ends
and the cluster comes back (L3). A crash between the goal On and the saved `Starting` phase is
harmless. A scheduled update resumes its startup check by ID. An ordinary start ends the resumed
run as "Started by someone else".

After an unplanned Quasar crash the Gateway's registry copy stays held (`hold`): the capture's
`finally` never runs. What frees it is the Gateway's side and belongs to QuasarCluster.

SE-2157: with the scheduler of Quasar 1.8.3, which counted only scheduled backups, TLC breaks S8 in
5 states: a backup is due, a cluster update stores its own backup, and the due backup starts at
once and copies the running cluster. On the live world that copy takes about 25 minutes, and a
restore asked for meanwhile is refused with `host_state_conflict`. With the newest backup of any
kind as the last one, the update's backup makes the due one wait an hour, and S8 holds. The old
variant was a local edit for this check, not a configuration: the fix comes in the same pull
request.
