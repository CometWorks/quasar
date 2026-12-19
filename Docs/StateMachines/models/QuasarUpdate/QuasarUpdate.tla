----------------------------- MODULE QuasarUpdate -----------------------------
(***************************************************************************)
(* Quasar's own update and a cluster's daily restart against the cluster   *)
(* backup: the updater stops and restarts Quasar, a backup holds a         *)
(* registry copy on the Gateway, cluster-backup.lock keeps those two apart *)
(* (SE-1351), and the daily restart stops and starts the cluster through   *)
(* its goal while the scheduled backup waits (SE-2377). The schedule     *)
(* counts a cluster update's own backup as its last one (SE-2157).        *)
(* See README.md.                                                         *)
(***************************************************************************)
EXTENDS Naturals

CONSTANTS
    MaxBackups,         \* scheduled backup attempts
    MaxUpdates,         \* update operations
    MaxFailures,        \* captures that fail on their own (Host timeout)
    MaxExpiries,        \* times the updater's 30 minute wait for a backup runs out
    MaxQCrashes,        \* unplanned Quasar crashes
    MaxRuns,            \* daily restart runs
    MaxHoldExpiries,    \* times the stop's 10 minute wait for a backup runs out
    MaxUncleanStops,    \* cluster stops that end needing a recovery
    MaxLongOutages,     \* times Quasar stays down past a counted-down stop by over 5 minutes
    MaxClusterUpdates,  \* cluster updates (deploys)
    QuasarUsesLease,    \* quasar#394: Quasar holds the lease while it backs up
    UpdaterUsesLease,   \* quasar#394: the updater takes the lease before it stops Quasar
    StoredRelease       \* quasar#394 + cluster#67: only a stored backup moves backupAt

RestartBackup == FALSE
OnlineWithRestartBackup == FALSE   \* SE-2870: the Servers rule's online backup also runs beside restart backups
ManualBackupChoices == BOOLEAN
ProfileMigration == FALSE
NoManualBackup == {FALSE}

VARIABLES
    pending,            \* "none", "staged", "queued" for the next restart, or "held" after cancellation
    qUp,                \* the Quasar process
    backup,             \* "idle" / "running": ClusterBackupService capture in flight
    due,                \* a scheduled backup is due (again)
    hold,               \* the Gateway keeps a registry copy for a capture
    lease,              \* cluster-backup.lock: "free" / "quasar" / "updater"
    upd,                \* updater: "idle" "ready" "stopping" "down" "starting"
    waited,             \* the updater gave up waiting for the lease in this operation
    cl,                 \* the cluster as the daily restart sees it: "running" "stopping"
                        \* "stopped" (clean-Down proof) "failed" (needs a recovery) "starting"
    run,                \* restart-schedules.json plus the update attempt during "waiting"
    mid,                \* in memory: the goal is Off, the run's Stopping phase is not saved yet
    holdOut,            \* this run's wait for a running backup ran out
    missed,             \* Quasar was down from the countdown until past the stop's grace: 5 minutes
                        \* after the stop time, or after the 10 minute hold when a backup held it
    recent,             \* the newest backup is a cluster update's, less than an hour old
    \* history
    stored,             \* verified backups stored
    cutShort,           \* a planned restart cut a running backup short before the wait ran out
    movedOnFailure,     \* the Gateway moved backupAt (bot ship cleanup) for a failed attempt
    owed,               \* the schedule stopped the cluster and has not brought it back
    lateStop,           \* a scheduled stop ran over 5 minutes late, unannounced
    \* budgets used
    backups, updates, failures, expiries, qCrashes, runs, holdExpiries, uncleans, outages, clUpdates

sched == <<cl, run, mid, holdOut, missed, owed, lateStop>>
cnt == <<backups, updates, failures, expiries, qCrashes, runs, holdExpiries, uncleans, outages,
        clUpdates>>
ordinary == <<qUp, backup, due, hold, lease, upd, waited, stored, cutShort, movedOnFailure,
              recent, sched, cnt>>
vars == <<ordinary, pending>>

Init ==
    /\ pending = "none"
    /\ qUp = TRUE /\ backup = "idle" /\ due = FALSE /\ hold = FALSE /\ lease = "free"
    /\ upd = "idle" /\ waited = FALSE
    /\ stored = 0 /\ cutShort = FALSE /\ movedOnFailure = FALSE
    /\ cl = "running" /\ run = "none" /\ mid = FALSE /\ holdOut = FALSE /\ missed = FALSE
    /\ owed = FALSE /\ lateStop = FALSE /\ recent = FALSE
    /\ backups = 0 /\ updates = 0 /\ failures = 0 /\ expiries = 0 /\ qCrashes = 0
    /\ runs = 0 /\ holdExpiries = 0 /\ uncleans = 0 /\ outages = 0 /\ clUpdates = 0

\* The schedule makes a backup due
BackupDue ==
    /\ ~RestartBackup \/ OnlineWithRestartBackup
    /\ ~due /\ backup = "idle" /\ backups < MaxBackups /\ ~recent
    /\ backups' = backups + 1 /\ due' = TRUE
    /\ UNCHANGED <<recent, clUpdates, qUp, backup, hold, lease, upd, waited, stored, cutShort,
                   movedOnFailure, sched,
                   updates, failures, expiries, qCrashes, runs, holdExpiries, uncleans, outages>>

\* CaptureDueAsync / EnterBackupLease: skipped for this pass while the updater holds the lease,
\* and while a daily restart of the cluster is under way (IsRestarting, SE-2377)
BackupStart ==
    /\ qUp /\ due /\ backup = "idle" /\ run = "none"
    /\ QuasarUsesLease => lease = "free"
    /\ lease' = IF QuasarUsesLease THEN "quasar" ELSE lease
    /\ backup' = "running" /\ due' = FALSE /\ hold' = TRUE
    /\ UNCHANGED <<recent, qUp, upd, waited, stored, cutShort, movedOnFailure, sched, cnt>>

\* The attempt ends without Quasar stopping. Sets backup, hold, lease.
Release == backup' = "idle" /\ hold' = FALSE /\ lease' = IF lease = "quasar" THEN "free" ELSE lease

\* CaptureOnlineCoreAsync: verified Directory.Move, then the release with ?backup=stored
BackupStore ==
    /\ qUp /\ backup = "running"
    /\ Release /\ stored' = stored + 1
    /\ UNCHANGED <<recent, qUp, due, upd, waited, cutShort, movedOnFailure, sched, cnt>>

\* host_timeout and the like: the finally block releases the registry copy
BackupFail ==
    /\ qUp /\ backup = "running" /\ failures < MaxFailures
    /\ failures' = failures + 1
    /\ Release /\ due' = TRUE
    /\ movedOnFailure' = (movedOnFailure \/ ~StoredRelease)
    /\ UNCHANGED <<recent, clUpdates, qUp, upd, waited, stored, cutShort, sched,
                   backups, updates, expiries, qCrashes, runs, holdExpiries, uncleans, outages>>

\* The operator (or the schedule) starts an update; staging is done
UpdateReady ==
    /\ upd = "idle" /\ updates < MaxUpdates
    /\ updates' = updates + 1 /\ upd' = "ready" /\ waited' = FALSE
    /\ UNCHANGED <<recent, clUpdates, qUp, backup, due, hold, lease, stored, cutShort,
                   movedOnFailure, sched,
                   backups, failures, expiries, qCrashes, runs, holdExpiries, uncleans, outages>>

\* AcquireBackupLeaseAsync
UpdAcquire ==
    /\ upd = "ready"
    /\ UpdaterUsesLease => lease = "free"
    /\ lease' = IF UpdaterUsesLease THEN "updater" ELSE lease
    /\ upd' = "stopping"
    /\ UNCHANGED <<recent, qUp, backup, due, hold, waited, stored, cutShort, movedOnFailure, sched,
                   cnt>>

\* BackupWait (30 minutes) ran out: the restart goes on without the lease
UpdWaitExpired ==
    /\ upd = "ready" /\ UpdaterUsesLease /\ lease # "free" /\ expiries < MaxExpiries
    /\ expiries' = expiries + 1
    /\ upd' = "stopping" /\ waited' = TRUE
    /\ UNCHANGED <<recent, clUpdates, qUp, backup, due, hold, lease, stored, cutShort,
                   movedOnFailure, sched,
                   backups, updates, failures, qCrashes, runs, holdExpiries, uncleans, outages>>

\* The updater stops Quasar. A running capture is cancelled (ApplicationStopping): its
\* finally block releases the registry copy, and the attempt is due again at once.
\* A graceful stop lets the restart tick finish the step it is in (~mid).
UpdStop ==
    /\ upd = "stopping"    \* a Quasar that already crashed is stopped all the same
    /\ ~mid
    /\ qUp' = FALSE /\ upd' = "down"
    /\ IF backup = "running"
       THEN /\ backup' = "idle" /\ hold' = FALSE /\ due' = TRUE
            /\ cutShort' = (cutShort \/ ~waited)
            /\ movedOnFailure' = (movedOnFailure \/ ~StoredRelease)
       ELSE UNCHANGED <<recent, clUpdates, backup, hold, due, cutShort, movedOnFailure>>
    /\ lease' = IF lease = "quasar" THEN "free" ELSE lease
    /\ UNCHANGED <<recent, waited, stored, sched, cnt>>

UpdStart ==
    /\ upd = "down"
    /\ qUp' = TRUE /\ upd' = "starting"
    /\ UNCHANGED <<recent, backup, due, hold, lease, waited, stored, cutShort, movedOnFailure,
                   sched, cnt>>

\* WaitHealthyAsync passed (or the rollback did): the updater lets go of the lease
UpdHealthy ==
    /\ upd = "starting" /\ qUp
    /\ upd' = "idle" /\ lease' = IF lease = "updater" THEN "free" ELSE lease
    /\ UNCHANGED <<recent, qUp, backup, due, hold, waited, stored, cutShort, movedOnFailure, sched,
                   cnt>>

\* Quasar dies without running its finally blocks; the OS frees its lock, the service
\* manager starts it again. The Gateway's copy stays held until its own retention ends.
\* The restart run is on disk and survives; what the tick held in memory (mid) does not.
QuasarCrash ==
    /\ qUp /\ qCrashes < MaxQCrashes /\ upd \in {"idle", "ready"}
    /\ qCrashes' = qCrashes + 1
    /\ qUp' = FALSE /\ mid' = FALSE
    /\ due' = (due \/ backup = "running") /\ backup' = "idle"
    /\ lease' = IF lease = "quasar" THEN "free" ELSE lease
    /\ UNCHANGED <<recent, clUpdates, hold, upd, waited, stored, cutShort, movedOnFailure,
                   cl, run, holdOut, missed, owed, lateStop,
                   backups, updates, failures, expiries, runs, holdExpiries, uncleans, outages>>

QuasarRestart ==
    /\ ~qUp /\ upd \in {"idle", "ready"}
    /\ qUp' = TRUE
    /\ UNCHANGED <<recent, backup, due, hold, lease, upd, waited, stored, cutShort, movedOnFailure,
                   sched, cnt>>

(***************************************************************************)
(* The daily restart of the cluster (ScheduledRestartService, SE-2377).    *)
(* Its run is in restart-schedules.json; the cluster's goal is in the      *)
(* cluster catalog. Each step below is one tick's work on a running Quasar.*)
(***************************************************************************)
core == <<qUp, backup, due, hold, lease, upd, waited, stored, cutShort, movedOnFailure>>

\* BeginAsync: the first reminder is due and the cluster serves. A cluster that is not
\* running, or is busy with an update, is skipped for the day (no state change).
SchedBegin ==
    /\ qUp /\ run = "none" /\ cl = "running" /\ runs < MaxRuns
    /\ runs' = runs + 1
    /\ run' = "countdown" /\ holdOut' = FALSE /\ missed' = FALSE
    /\ UNCHANGED <<recent, clUpdates, core, cl, mid, owed, lateStop,
                   backups, updates, failures, expiries, qCrashes, holdExpiries, uncleans, outages>>

\* HoldLimit: the stop waited 10 minutes for the backup that copies the files
HoldExpires ==
    /\ run = "countdown" /\ backup = "running" /\ ~holdOut /\ holdExpiries < MaxHoldExpiries
    /\ holdExpiries' = holdExpiries + 1 /\ holdOut' = TRUE
    /\ UNCHANGED <<recent, clUpdates, core, cl, run, mid, missed, owed, lateStop,
                   backups, updates, failures, expiries, qCrashes, runs, uncleans, outages>>

\* Quasar is down from the countdown until the stop's grace is over (MissedStopGrace past the stop
\* time, or past the HoldLimit when a backup held the stop: RestartRun.HeldUtc)
LongOutage ==
    /\ ~qUp /\ run = "countdown" /\ ~missed /\ outages < MaxLongOutages
    /\ outages' = outages + 1 /\ missed' = TRUE
    /\ UNCHANGED <<recent, clUpdates, core, cl, run, mid, holdOut, owed, lateStop,
                   backups, updates, failures, expiries, qCrashes, runs, holdExpiries, uncleans>>

\* CountDownAsync at the stop time: the stop message, then target.StopAsync (goal Off), then
\* Save(Phase = Stopping). The goal comes first; a crash between the two leaves the goal Off
\* under a run that still says Countdown (mid), which SchedAdopt picks up.
\* A stop whose grace is over is skipped instead, as a stop that had not begun (SE-2416).
SchedStop ==
    /\ qUp /\ run = "countdown" /\ ~mid /\ cl = "running"
    /\ backup = "running" => holdOut
    /\ IF missed
       THEN run' = "none" /\ UNCHANGED <<clUpdates, cl, mid, owed, lateStop>>
       ELSE /\ cl' = "stopping" /\ owed' = TRUE /\ lateStop' = (lateStop \/ missed)
            /\ run' = run /\ mid' = TRUE /\ UNCHANGED clUpdates
    /\ UNCHANGED <<recent, core, holdOut, missed, cnt>>

SchedStopSaved ==
    /\ qUp /\ mid
    /\ run' = "stopping" /\ mid' = FALSE
    /\ UNCHANGED <<recent, core, cl, holdOut, missed, owed, lateStop, cnt>>

\* CountDownAsync, its first check (SE-2415): at or past the stop time the goal is already Off,
\* so the stop is the run's own. It saves the Stopping phase and starts the cluster later.
\* Before the grace check, so a run that stopped the cluster keeps it however late Quasar is back.
\* Here only the run's own stop turns the goal Off during a countdown; an admin's stop before the
\* stop time ("Called off: it is not running") is left out.
SchedAdopt ==
    /\ qUp /\ run = "countdown" /\ ~mid /\ cl \in {"stopping", "stopped", "failed"}
    /\ run' = "stopping"
    /\ UNCHANGED <<recent, core, cl, mid, holdOut, missed, owed, lateStop, cnt>>

\* The cluster drains and saves, and Quasar's reconciler records the clean-Down proof
ClusterStopped ==
    /\ qUp /\ cl = "stopping"
    /\ cl' = "stopped"
    /\ UNCHANGED <<recent, core, run, mid, holdOut, missed, owed, lateStop, cnt>>

\* The stop ends needing a recovery (shutdown_recovery_required and the like)
ClusterStopUnclean ==
    /\ qUp /\ cl = "stopping" /\ uncleans < MaxUncleanStops
    /\ uncleans' = uncleans + 1 /\ cl' = "failed"
    /\ UNCHANGED <<recent, clUpdates, core, run, mid, holdOut, missed, owed, lateStop,
                   backups, updates, failures, expiries, qCrashes, runs, holdExpiries, outages>>

\* AdvanceAsync, Stopping: cleanly stopped, so the run waits for its start
SchedSeesStopped ==
    /\ qUp /\ run = "stopping" /\ cl = "stopped"
    /\ run' = IF RestartBackup THEN "window" ELSE "waiting"
    /\ UNCHANGED <<recent, core, cl, mid, holdOut, missed, owed, lateStop, cnt>>

\* AdvanceAsync, Stopping: "The stop was not clean, so Quasar does not start it again".
\* The cluster is the admin's from here, by design.
SchedSeesFailed ==
    /\ qUp /\ run = "stopping" /\ cl = "failed"
    /\ run' = "none" /\ owed' = FALSE
    /\ UNCHANGED <<recent, core, cl, mid, holdOut, missed, lateStop, cnt>>

\* First successful probe after the earliest start. Changed targets or a lost
\* observation require a fresh interval before the backup can begin.
SchedProbe ==
    /\ qUp /\ run = "window" /\ cl = "stopped"
    /\ run' = "probing"
    /\ UNCHANGED <<recent, core, cl, mid, holdOut, missed, owed, lateStop, cnt>>

SchedRecheck ==
    /\ qUp /\ run = "probing"
    /\ run' = "window"
    /\ UNCHANGED <<recent, core, cl, mid, holdOut, missed, owed, lateStop, cnt>>

\* Once the network stays up, persist the snapshot id before submitting the job.
\* A failed or interrupted copy alerts the operator and bypasses updates for this run.
SchedCapture ==
    /\ qUp /\ run = "probing" /\ cl = "stopped"
    /\ run' = "capturing"
    /\ UNCHANGED <<recent, core, cl, mid, holdOut, missed, owed, lateStop, cnt>>

\* The capture ends: verified, failed, lost or cancelled at BackupTimeoutMinutes. The timeout is what
\* makes the weak fairness on this action hold for a copy that stalls on an unreachable Host.
\* The Host refuses an offline capture while an online one copies the cluster (RefuseDuringOnlineCapture), so a
\* restart capture beside a running online backup can only fail (SE-2870).
SchedCaptured ==
    /\ qUp /\ run = "capturing"
    /\ run' \in IF backup = "running" THEN {"alert"} ELSE {"waiting", "alert"}
    /\ UNCHANGED <<recent, core, cl, mid, holdOut, missed, owed, lateStop, cnt>>

\* Waiting with no attempt yet. The schedule records its id before submitting maintenance.
\* A disabled check skips directly to the ordinary start. A lost job, no change or a failed
\* preparation lets the run continue without a second attempt, even after Quasar restarts.
SchedCheck ==
    /\ qUp /\ run = "waiting" /\ cl = "stopped"
    /\ CASE pending = "queued" -> run' = "queuedCheck"
         [] pending = "held" -> run' = "ready"
         [] OTHER -> run' \in {"checking", "ready"}
    /\ UNCHANGED <<recent, core, cl, mid, holdOut, missed, owed, lateStop, cnt>>

SchedSkip ==
    /\ qUp /\ run \in {"checking", "queuedCheck", "changed"}
    /\ run' = "ready"
    /\ UNCHANGED <<recent, core, cl, mid, holdOut, missed, owed, lateStop, cnt>>

\* BeginRestartAsync while stopped. The update stores a backup or verifies the restart backup. It activates with
\* goal Off. The start still belongs to the schedule. QuasarCluster models activation in detail.
SchedUpdate ==
    /\ qUp /\ run \in {"checking", "queuedCheck"} /\ cl = "stopped" /\ backup = "idle"
    /\ pending' = "none"
    /\ clUpdates < MaxClusterUpdates
    /\ run' = "updating" /\ clUpdates' = clUpdates + 1 /\ recent' = TRUE /\ due' = FALSE
    /\ UNCHANGED <<qUp, backup, hold, lease, upd, waited, stored, cutShort, movedOnFailure,
                   cl, mid, holdOut, missed, owed, lateStop, backups, updates, failures, expiries,
                   qCrashes, runs, holdExpiries, uncleans, outages>>

SchedUpdated ==
    /\ qUp /\ run = "updating"
    /\ run' = "ready"
    /\ UNCHANGED <<recent, core, cl, mid, holdOut, missed, owed, lateStop, cnt>>

\* WaitToStartAsync: earliest start time, network check and CanStartAsync passed; goal On.
\* A crash between the goal and the saved phase is harmless: the resumed run sees the cluster
\* starting and ends as "Started by someone else".
SchedStart ==
    /\ qUp /\ run \in {"ready", "alert"} /\ cl = "stopped"
    /\ cl' = "starting" /\ run' = "starting"
    /\ UNCHANGED <<recent, core, mid, holdOut, missed, owed, lateStop, cnt>>

\* The reconciler converges with the cluster Serving
ClusterServing ==
    /\ qUp /\ cl = "starting"
    /\ cl' = "running" /\ owed' = FALSE
    /\ UNCHANGED <<recent, core, run, mid, holdOut, missed, lateStop, cnt>>

\* AdvanceAsync, Starting: "Back at ..."
SchedDone ==
    /\ qUp /\ run = "starting" /\ cl = "running"
    /\ run' = "none"
    /\ UNCHANGED <<recent, core, cl, mid, holdOut, missed, owed, lateStop, cnt>>

Sched ==
    \/ SchedBegin \/ HoldExpires \/ LongOutage \/ SchedStop \/ SchedStopSaved \/ SchedAdopt
    \/ ClusterStopped \/ ClusterStopUnclean \/ SchedSeesStopped \/ SchedSeesFailed
    \/ SchedProbe \/ SchedRecheck \/ SchedCapture \/ SchedCaptured
    \/ SchedCheck \/ SchedSkip \/ SchedUpdated
    \/ SchedStart \/ ClusterServing \/ SchedDone

(***************************************************************************)
(* A cluster update (a deploy) and the hour after it (SE-2157).            *)
(***************************************************************************)
\* Unless skipped, the update's stop stores a backup of the stopped cluster (purpose "update"). It does not
\* start under a running capture, and it calls a daily restart off (left out: run = "none").
\* CaptureDueAsync takes the newest backup of any kind as the last one, so a scheduled
\* backup that was due is not due any more.
ManualUpdate(capture) ==
    /\ ProfileMigration => capture
    /\ pending' = "none"  \* includes a manual Restart of an explicitly queued deployment
    /\ qUp /\ backup = "idle" /\ run = "none" /\ clUpdates < MaxClusterUpdates
    /\ clUpdates' = clUpdates + 1
    /\ IF capture THEN /\ recent' = TRUE /\ due' = FALSE
                  ELSE UNCHANGED <<recent, due>>
    /\ UNCHANGED <<qUp, backup, hold, lease, upd, waited, stored, cutShort, movedOnFailure, sched,
                   backups, updates, failures, expiries, qCrashes, runs, holdExpiries, uncleans,
                   outages>>

\* An hour passes since the update's backup
HourPasses ==
    /\ recent /\ recent' = FALSE
    /\ UNCHANGED <<qUp, backup, due, hold, lease, upd, waited, stored, cutShort, movedOnFailure,
                   sched, cnt>>

\* An edit before acceptance invalidates the in-flight preview, even if a different
\* revision is immediately queued. A failed preview leaves the intent on the catalog.
EditPending ==
    /\ qUp /\ run # "updating"
    /\ pending' \in {"staged", "queued", "held", "none"}
    /\ pending' = "queued" => pending \in {"staged", "held"}
    /\ pending' = "held" => pending = "queued"
    /\ run' = IF run \in {"checking", "queuedCheck"} THEN "changed" ELSE run
    /\ UNCHANGED <<recent, core, cl, mid, holdOut, missed, owed, lateStop, cnt>>

Ordinary ==
    \/ BackupDue \/ BackupStart \/ BackupStore \/ BackupFail
    \/ UpdateReady \/ UpdAcquire \/ UpdWaitExpired \/ UpdStop \/ UpdStart \/ UpdHealthy
    \/ QuasarCrash \/ QuasarRestart
    \/ HourPasses
    \/ Sched

Next ==
    \/ /\ Ordinary /\ UNCHANGED pending
    \/ EditPending \/ SchedUpdate
    \/ \E capture \in ManualBackupChoices : ManualUpdate(capture)

Spec == Init /\ [][Next]_vars

\* Editing the queue cannot discharge the fairness obligations of the restart and backup.
FairSpec ==
    /\ Spec
    /\ WF_ordinary(BackupStart) /\ WF_ordinary(BackupStore)
    /\ WF_ordinary(UpdAcquire \/ UpdWaitExpired) /\ WF_ordinary(UpdStop) /\ WF_ordinary(UpdStart)
    /\ WF_ordinary(UpdHealthy) /\ WF_ordinary(QuasarRestart)
    /\ WF_ordinary(SchedStop) /\ WF_ordinary(SchedStopSaved) /\ WF_ordinary(SchedAdopt)
    /\ WF_ordinary(ClusterStopped) /\ WF_ordinary(SchedSeesStopped) /\ WF_ordinary(SchedSeesFailed)
    /\ WF_ordinary(SchedProbe)
    \* Liveness assumes that probes eventually stay successful on a stable set of targets.
    /\ SF_ordinary(SchedCapture) /\ WF_ordinary(SchedCaptured)
    /\ WF_ordinary(SchedCheck) /\ WF_ordinary(SchedSkip \/ SchedUpdate) /\ WF_ordinary(SchedUpdated)
    /\ WF_ordinary(SchedStart) /\ WF_ordinary(ClusterServing) /\ WF_ordinary(SchedDone)

TypeOK ==
    /\ qUp \in BOOLEAN /\ backup \in {"idle", "running"} /\ due \in BOOLEAN /\ hold \in BOOLEAN
    /\ lease \in {"free", "quasar", "updater"}
    /\ upd \in {"idle", "ready", "stopping", "down", "starting"} /\ waited \in BOOLEAN
    /\ stored \in 0..(MaxBackups * (MaxFailures + MaxUpdates + MaxQCrashes + 1))
    /\ cutShort \in BOOLEAN /\ movedOnFailure \in BOOLEAN
    /\ cl \in {"running", "stopping", "stopped", "failed", "starting"}
    /\ pending \in {"none", "staged", "queued", "held"}
    /\ run \in {"none", "countdown", "stopping", "window", "probing", "capturing", "alert", "waiting", "checking", "queuedCheck", "changed", "updating", "ready",
               "starting"}
    /\ mid \in BOOLEAN /\ holdOut \in BOOLEAN /\ missed \in BOOLEAN
    /\ owed \in BOOLEAN /\ lateStop \in BOOLEAN /\ recent \in BOOLEAN
    /\ backups \in 0..MaxBackups /\ updates \in 0..MaxUpdates /\ failures \in 0..MaxFailures
    /\ expiries \in 0..MaxExpiries /\ qCrashes \in 0..MaxQCrashes
    /\ runs \in 0..MaxRuns /\ holdExpiries \in 0..MaxHoldExpiries
    /\ uncleans \in 0..MaxUncleanStops /\ outages \in 0..MaxLongOutages
    /\ clUpdates \in 0..MaxClusterUpdates

\* S1. A planned restart cuts a running backup short only after its wait ran out.
NoBackupCutShort == ~cutShort

\* S2. The Gateway's last-backup time moves only for a backup that was stored.
BackupTimeOnlyWhenStored == ~movedOnFailure

\* S3. No capture runs while the updater holds the lease.
LeaseKeepsApart == lease = "updater" => backup = "idle"

\* S4. A running capture means a running Quasar.
BackupNeedsQuasar == backup = "running" => qUp

\* S5. A cluster the schedule stopped has a run that will start it again.
ScheduledStopHasOwner == owed => run # "none"

\* S6. A scheduled stop missed by more than 5 minutes does not run.
NoLateStop == ~lateStop

\* S7. The scheduled stop goes ahead under a running backup only after its 10 minute wait.
StopWaitsForBackup == (cl = "stopping" /\ run \in {"countdown", "stopping"} /\ backup = "running") => holdOut

\* S8. In the hour after a cluster update's backup no scheduled backup copies the cluster, so a
\* restore of that backup (the way back from a failed deploy) is not refused (SE-2157).
RestoreFreeAfterUpdate == recent => backup = "idle"

\* With only migration requests that skip the backup and no scheduled updates, no update can start.
MigrationSkipRefused == clUpdates = 0

\* S9. No scheduled start or scheduled backup can overlap the stopped update.
UpdateWhileStopped == run = "updating" => cl = "stopped" /\ owed /\ backup = "idle"

\* S10. Only the reviewed queue can enter its preview. A combined update consumes it once.
RestartQueueSafe ==
    /\ run = "queuedCheck" => pending = "queued"
    /\ run = "checking" => pending \in {"none", "staged"}
    /\ run = "updating" => pending = "none"

RestartBackupSafe ==
    /\ RestartBackup /\ ~OnlineWithRestartBackup => ~due /\ backup = "idle"
    /\ run \in {"window", "probing", "capturing", "alert"} => RestartBackup /\ cl = "stopped" /\ owed

\* S11 (SE-2870). The restart's offline capture never runs beside an online capture. It does when an
\* online backup outlasts the stop's 10 minute wait; RestartBackupOnlineOverlap.cfg shows how.
RestartCaptureAlone == run = "capturing" => backup = "idle"

\* L1. A backup that is due gets stored once failures stop.
DueGetsStored == due ~> ~due
\* L2. An update finishes, and the lease does not stay taken.
UpdateFinishes == (upd # "idle") ~> (upd = "idle")
LeaseReleased == (lease # "free") ~> (lease = "free")
\* L3. A daily restart ends, and the cluster it stopped serves again unless the stop was unclean.
RunEnds == (run # "none") ~> (run = "none")
ComesBack == owed ~> ~owed

=============================================================================
