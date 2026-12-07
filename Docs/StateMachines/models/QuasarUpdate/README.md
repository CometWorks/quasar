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
  `Quasar/Services/Restart/ScheduledRestartService.cs`, `RestartTargets.cs` and
  `RestartScheduleStore.cs`.
- Tickets SE-1351 (fixed by quasar#394 and cluster#67), SE-2040 (open), SE-2377 (daily restart),
  SE-2415 and SE-2416 (found here), SE-2157 (the scheduled backup after a cluster update).

Last compared with the code on 2026-12-06, Quasar `main` at `3463911e`. The updater, the lease and
the capture are as they were; the daily restart and the backup's wait for it are new. The release
workflow now publishes only on a version bump (quasar#528), which changes how often an update is
offered and nothing in this model. 2026-12-07, for SE-2157: `CaptureDueAsync` counts the newest
backup of any kind as the last one, not only the scheduled ones.

## Actors and state

| Model | Meaning | Code |
| --- | --- | --- |
| `qUp` | The Quasar process | |
| `backup`, `due` | A capture in flight; a scheduled backup that is due or due again | `ClusterBackupService`, `AttemptKey` retry |
| `hold` | The Gateway keeps a registry copy for the capture | registry artifact, released in the capture's `finally` |
| `lease` | Who holds `cluster-backup.lock` | `ClusterBackupLease` |
| `upd`, `waited` | The updater's stage; whether its wait for the lock ran out | `QuasarUpdater`, `UpdateStage` |
| `cl` | The cluster as the restart reads it: `running`, `stopping`, `stopped` (clean-Down proof), `failed` (needs a recovery), `starting` | `RestartTargets.ClusterTarget.State`: goal, `ClusterReconcileStatus`, `IsProvenStopped` |
| `run` | The restart run on disk: `none`, `countdown`, `stopping`, `waiting`, `starting` | `RestartRun.Phase` in `restart-schedules.json` |
| `mid` | The goal is Off and the run's `Stopping` phase is not saved yet (in memory) | between `target.StopAsync` and `Save` in `CountDownAsync` |
| `holdOut`, `missed` | The stop's wait for a backup ran out; Quasar was down until over 5 minutes past the stop | `HoldLimit`, `MissedStopGrace` |
| `recent` | The newest backup is a cluster update's and less than an hour old | `List(...).FirstOrDefault()` in `CaptureDueAsync` as `LastBackupUtc`, `AutomaticBackupService.IsDue` |
| `stored`, `cutShort`, `movedOnFailure`, `owed`, `lateStop` | History for the properties | |

## Actions

| Action | Meaning | Code |
| --- | --- | --- |
| `BackupDue` | The hour since the newest backup is over (any kind, SE-2157) | `CaptureDueAsync`, `IsDue` |
| `ClusterUpdateBackup`, `HourPasses` | A cluster update stores a backup in its stop, which makes a due scheduled backup not due; an hour passes | `ClusterUpdateService` Stopping, `CaptureCoreAsync` |
| `BackupStart` | Schedule; take the lease (skipped while the updater holds it or a daily restart runs) and start the capture | `CaptureDueAsync`, `EnterBackupLease`, `IsRestarting` |
| `BackupStore` | Verified store, release with `?backup=stored` | `CaptureOnlineCoreAsync` |
| `BackupFail` | The capture fails on its own (Host timeout) and releases the copy | same, `finally` |
| `UpdateReady`, `UpdAcquire`, `UpdWaitExpired` | Update staged; take the lease, or go on after 30 minutes | `AcquireBackupLeaseAsync` |
| `UpdStop`, `UpdStart`, `UpdHealthy` | Stop Quasar (a running capture is cancelled), start it, release the lease when healthy | `QuasarUpdater` |
| `QuasarCrash`, `QuasarRestart` | Unplanned crash and the service manager's restart; the OS frees Quasar's lock, the run on disk stays | |
| `SchedBegin` | First reminder due, cluster running and not busy: the run starts | `BeginAsync` |
| `HoldExpires`, `LongOutage` | Time passing: the 10 minute hold; Quasar down past the stop time by over 5 minutes | `HoldLimit`, `MissedStopGrace` |
| `SchedStop`, `SchedStopSaved` | Stop time: goal Off, then the saved `Stopping` phase (two steps in the code, one with `FixStopIntent`) | `CountDownAsync` |
| `SchedCalledOff` | The countdown finds the cluster not running and ends the run | `CountDownAsync` |
| `ClusterStopped`, `ClusterStopUnclean`, `ClusterServing` | The reconciler's outcomes of a stop and a start | `ClusterReconciler` (detail in QuasarCluster) |
| `SchedSeesStopped`, `SchedSeesFailed` | Clean stop: wait for the start. Unclean stop: the run ends, the admin recovers | `AdvanceAsync`, `Stopping` |
| `SchedStart`, `SchedDone` | Earliest start time, network check and `CanStartAsync` passed: goal On; the run ends when the cluster serves | `WaitToStartAsync`, `AdvanceAsync` |

Reminders, chat messages, time zones, the measured start and stop times and the network probe are
left out, and so are the run's other exits: an admin starting or stopping the cluster during the
run, the schedule turned off, an update or roll-out that calls the countdown off, and the one hour
limit on a stop or start. A manual backup during a run is left out as well; only the scheduled one
waits.

## Variants

| Constant | `FALSE` | `TRUE` |
| --- | --- | --- |
| `QuasarUsesLease` | before quasar#394 | Quasar holds the lease while it backs up |
| `UpdaterUsesLease` | before quasar#394, or an updater installed before it (SE-2040) | the updater takes the lease before stopping Quasar |
| `StoredRelease` | every release of the registry copy moves the Gateway's last-backup time | only a release after a verified store does (quasar#394 with cluster#67) |

The SE-1351 fix is merged, so its switches would normally be gone. They stay because SE-2040 keeps
the half-fixed combination alive on existing installs.

| Constant | `FALSE` (the code) | `TRUE` (the fix its ticket suggests) |
| --- | --- | --- |
| `FixStopIntent` (SE-2415) | goal Off first, `Stopping` saved after | the run records its stop before the goal changes, or a resumed countdown recognizes its own stop |
| `FixMissedStop` (SE-2416) | a run in its countdown stops the cluster however late Quasar comes back | a stop missed by over 5 minutes is skipped, as for a run that had not begun |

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
| L1 | `DueGetsStored` | A due backup is stored once failures stop |
| L2 | `UpdateFinishes`, `LeaseReleased` | An update finishes and the lease does not stay taken |
| L3 | `RunEnds`, `ComesBack` | A daily restart ends, and the cluster it stopped serves again unless the stop was unclean |

## Runs

Bounds: 2 backups, 2 updates, 1 failed capture, 1 expired wait, 1 Quasar crash, 1 daily restart,
1 expired hold, 1 unclean stop, 1 long outage, 1 cluster update. sirius, 4 workers, 2026-12-07.

| Configuration | Variant | Expectation | Distinct states | Time |
| --- | --- | --- | --- | --- |
| `Fixed.cfg` | lock on, both restart fixes | S1 to S8 hold | 47,097 | 1 s |
| `FixedLive.cfg` | lock on, both restart fixes | L1 to L3 hold | 47,097 | 4 s |
| `Se1351Restart.cfg` | lock off | violates S1: the incident of 2026-11-11 | | under 1 s |
| `Se1351Cleanup.cfg` | lock off | violates S2: ships cleaned up after a failed backup | | 1 s |
| `Se2040OldUpdater.cfg` | Quasar on, updater off | violates S1: the incident of 2026-11-28 | | under 1 s |
| `MainStopNotSaved.cfg` | all but SE-2415 | violates S5 | | 1 s |
| `MainLateStop.cfg` | all but SE-2416 | violates S6 | | 1 s |

## Findings

SE-1351 is reproduced in 5 steps (backup due, capture starts, update ready, the updater goes on
without the lease, it stops Quasar), and the fix carries S1 to S3. SE-2040 is the same trace with
a new Quasar and an old updater: Quasar's half of the lock does nothing alone.

The daily restart has two defects. Both were checked against the code by reading it; neither was
reproduced on a running Quasar. Each `Fix...` constant and its `Main...` configuration go when the
fix is merged.

| Ticket | Constant | What TLC found |
| --- | --- | --- |
| SE-2415 | `FixStopIntent` | A Quasar crash between the goal Off and the saved `Stopping` phase: the resumed run is still in its countdown, finds the cluster not running, calls itself off, and nothing starts the cluster again (6 states) |
| SE-2416 | `FixMissedStop` | Quasar goes down during the countdown and comes back long after the stop time: the run stops the cluster at once, late and without reminders. The 5 minute grace applies only to a run that had not begun |

Holds as built: the scheduled backup does not start during a run and the stop waits for a running
one up to its limit (S7), so the two do not hold each other up; with the two fixes every run ends
and the cluster comes back (L3). A crash between the goal On and the saved `Starting` phase is
harmless: the resumed run ends as "Started by someone else".

After an unplanned Quasar crash the Gateway's registry copy stays held (`hold`): the capture's
`finally` never runs. What frees it is the Gateway's side and belongs to QuasarCluster.

SE-2157: with the scheduler of Quasar 1.8.3, which counted only scheduled backups, TLC breaks S8 in
5 states: a backup is due, a cluster update stores its own backup, and the due backup starts at
once and copies the running cluster. On the live world that copy takes about 25 minutes, and a
restore asked for meanwhile is refused with `host_state_conflict`. With the newest backup of any
kind as the last one, the update's backup makes the due one wait an hour, and S8 holds. The old
variant was a local edit for this check, not a configuration: the fix comes in the same pull
request.
