----------------------------- MODULE QuasarUpdate -----------------------------
(***************************************************************************)
(* Quasar's own update against an online cluster backup: the updater stops *)
(* and restarts Quasar, a backup holds a registry copy on the Gateway, and *)
(* cluster-backup.lock keeps the two apart (SE-1351). See README.md.       *)
(***************************************************************************)
EXTENDS Naturals

CONSTANTS
    MaxBackups,         \* scheduled backup attempts
    MaxUpdates,         \* update operations
    MaxFailures,        \* captures that fail on their own (Host timeout)
    MaxExpiries,        \* times the updater's 30 minute wait for a backup runs out
    MaxQCrashes,        \* unplanned Quasar crashes
    QuasarUsesLease,    \* quasar#394: Quasar holds the lease while it backs up
    UpdaterUsesLease,   \* quasar#394: the updater takes the lease before it stops Quasar
    StoredRelease       \* quasar#394 + cluster#67: only a stored backup moves backupAt

VARIABLES
    qUp,                \* the Quasar process
    backup,             \* "idle" / "running": ClusterBackupService capture in flight
    due,                \* a scheduled backup is due (again)
    hold,               \* the Gateway keeps a registry copy for a capture
    lease,              \* cluster-backup.lock: "free" / "quasar" / "updater"
    upd,                \* updater: "idle" "ready" "stopping" "down" "starting"
    waited,             \* the updater gave up waiting for the lease in this operation
    \* history
    stored,             \* verified backups stored
    cutShort,           \* a planned restart cut a running backup short before the wait ran out
    movedOnFailure,     \* the Gateway moved backupAt (bot ship cleanup) for a failed attempt
    \* budgets used
    backups, updates, failures, expiries, qCrashes

vars == <<qUp, backup, due, hold, lease, upd, waited, stored, cutShort, movedOnFailure,
          backups, updates, failures, expiries, qCrashes>>
cnt == <<backups, updates, failures, expiries, qCrashes>>

Init ==
    /\ qUp = TRUE /\ backup = "idle" /\ due = FALSE /\ hold = FALSE /\ lease = "free"
    /\ upd = "idle" /\ waited = FALSE
    /\ stored = 0 /\ cutShort = FALSE /\ movedOnFailure = FALSE
    /\ backups = 0 /\ updates = 0 /\ failures = 0 /\ expiries = 0 /\ qCrashes = 0

\* The schedule makes a backup due
BackupDue ==
    /\ ~due /\ backup = "idle" /\ backups < MaxBackups
    /\ backups' = backups + 1 /\ due' = TRUE
    /\ UNCHANGED <<qUp, backup, hold, lease, upd, waited, stored, cutShort, movedOnFailure,
                   updates, failures, expiries, qCrashes>>

\* CaptureDueAsync / EnterBackupLease: skipped for this pass while the updater holds the lease
BackupStart ==
    /\ qUp /\ due /\ backup = "idle"
    /\ QuasarUsesLease => lease = "free"
    /\ lease' = IF QuasarUsesLease THEN "quasar" ELSE lease
    /\ backup' = "running" /\ due' = FALSE /\ hold' = TRUE
    /\ UNCHANGED <<qUp, upd, waited, stored, cutShort, movedOnFailure, cnt>>

\* The attempt ends without Quasar stopping. Sets backup, hold, lease.
Release == backup' = "idle" /\ hold' = FALSE /\ lease' = IF lease = "quasar" THEN "free" ELSE lease

\* CaptureOnlineCoreAsync: verified Directory.Move, then the release with ?backup=stored
BackupStore ==
    /\ qUp /\ backup = "running"
    /\ Release /\ stored' = stored + 1
    /\ UNCHANGED <<qUp, due, upd, waited, cutShort, movedOnFailure, cnt>>

\* host_timeout and the like: the finally block releases the registry copy
BackupFail ==
    /\ qUp /\ backup = "running" /\ failures < MaxFailures
    /\ failures' = failures + 1
    /\ Release /\ due' = TRUE
    /\ movedOnFailure' = (movedOnFailure \/ ~StoredRelease)
    /\ UNCHANGED <<qUp, upd, waited, stored, cutShort, backups, updates, expiries, qCrashes>>

\* The operator (or the schedule) starts an update; staging is done
UpdateReady ==
    /\ upd = "idle" /\ updates < MaxUpdates
    /\ updates' = updates + 1 /\ upd' = "ready" /\ waited' = FALSE
    /\ UNCHANGED <<qUp, backup, due, hold, lease, stored, cutShort, movedOnFailure,
                   backups, failures, expiries, qCrashes>>

\* AcquireBackupLeaseAsync
UpdAcquire ==
    /\ upd = "ready"
    /\ UpdaterUsesLease => lease = "free"
    /\ lease' = IF UpdaterUsesLease THEN "updater" ELSE lease
    /\ upd' = "stopping"
    /\ UNCHANGED <<qUp, backup, due, hold, waited, stored, cutShort, movedOnFailure, cnt>>

\* BackupWait (30 minutes) ran out: the restart goes on without the lease
UpdWaitExpired ==
    /\ upd = "ready" /\ UpdaterUsesLease /\ lease # "free" /\ expiries < MaxExpiries
    /\ expiries' = expiries + 1
    /\ upd' = "stopping" /\ waited' = TRUE
    /\ UNCHANGED <<qUp, backup, due, hold, lease, stored, cutShort, movedOnFailure,
                   backups, updates, failures, qCrashes>>

\* The updater stops Quasar. A running capture is cancelled (ApplicationStopping): its
\* finally block releases the registry copy, and the attempt is due again at once.
UpdStop ==
    /\ upd = "stopping"    \* a Quasar that already crashed is stopped all the same
    /\ qUp' = FALSE /\ upd' = "down"
    /\ IF backup = "running"
       THEN /\ backup' = "idle" /\ hold' = FALSE /\ due' = TRUE
            /\ cutShort' = (cutShort \/ ~waited)
            /\ movedOnFailure' = (movedOnFailure \/ ~StoredRelease)
       ELSE UNCHANGED <<backup, hold, due, cutShort, movedOnFailure>>
    /\ lease' = IF lease = "quasar" THEN "free" ELSE lease
    /\ UNCHANGED <<waited, stored, cnt>>

UpdStart ==
    /\ upd = "down"
    /\ qUp' = TRUE /\ upd' = "starting"
    /\ UNCHANGED <<backup, due, hold, lease, waited, stored, cutShort, movedOnFailure, cnt>>

\* WaitHealthyAsync passed (or the rollback did): the updater lets go of the lease
UpdHealthy ==
    /\ upd = "starting" /\ qUp
    /\ upd' = "idle" /\ lease' = IF lease = "updater" THEN "free" ELSE lease
    /\ UNCHANGED <<qUp, backup, due, hold, waited, stored, cutShort, movedOnFailure, cnt>>

\* Quasar dies without running its finally blocks; the OS frees its lock, the service
\* manager starts it again. The Gateway's copy stays held until its own retention ends.
QuasarCrash ==
    /\ qUp /\ qCrashes < MaxQCrashes /\ upd \in {"idle", "ready"}
    /\ qCrashes' = qCrashes + 1
    /\ qUp' = FALSE
    /\ due' = (due \/ backup = "running") /\ backup' = "idle"
    /\ lease' = IF lease = "quasar" THEN "free" ELSE lease
    /\ UNCHANGED <<hold, upd, waited, stored, cutShort, movedOnFailure,
                   backups, updates, failures, expiries>>

QuasarRestart ==
    /\ ~qUp /\ upd \in {"idle", "ready"}
    /\ qUp' = TRUE
    /\ UNCHANGED <<backup, due, hold, lease, upd, waited, stored, cutShort, movedOnFailure, cnt>>

Next ==
    \/ BackupDue \/ BackupStart \/ BackupStore \/ BackupFail
    \/ UpdateReady \/ UpdAcquire \/ UpdWaitExpired \/ UpdStop \/ UpdStart \/ UpdHealthy
    \/ QuasarCrash \/ QuasarRestart

Spec == Init /\ [][Next]_vars

FairSpec ==
    /\ Spec
    /\ WF_vars(BackupStart) /\ WF_vars(BackupStore)
    /\ WF_vars(UpdAcquire \/ UpdWaitExpired) /\ WF_vars(UpdStop) /\ WF_vars(UpdStart)
    /\ WF_vars(UpdHealthy) /\ WF_vars(QuasarRestart)

TypeOK ==
    /\ qUp \in BOOLEAN /\ backup \in {"idle", "running"} /\ due \in BOOLEAN /\ hold \in BOOLEAN
    /\ lease \in {"free", "quasar", "updater"}
    /\ upd \in {"idle", "ready", "stopping", "down", "starting"} /\ waited \in BOOLEAN
    /\ stored \in 0..(MaxBackups * (MaxFailures + MaxUpdates + MaxQCrashes + 1))
    /\ cutShort \in BOOLEAN /\ movedOnFailure \in BOOLEAN
    /\ backups \in 0..MaxBackups /\ updates \in 0..MaxUpdates /\ failures \in 0..MaxFailures
    /\ expiries \in 0..MaxExpiries /\ qCrashes \in 0..MaxQCrashes

\* S1. A planned restart cuts a running backup short only after its wait ran out.
NoBackupCutShort == ~cutShort

\* S2. The Gateway's last-backup time moves only for a backup that was stored.
BackupTimeOnlyWhenStored == ~movedOnFailure

\* S3. No capture runs while the updater holds the lease.
LeaseKeepsApart == lease = "updater" => backup = "idle"

\* S4. A running capture means a running Quasar.
BackupNeedsQuasar == backup = "running" => qUp

\* L1. A backup that is due gets stored once failures stop.
DueGetsStored == due ~> ~due
\* L2. An update finishes, and the lease does not stay taken.
UpdateFinishes == (upd # "idle") ~> (upd = "idle")
LeaseReleased == (lease # "free") ~> (lease = "free")

=============================================================================
