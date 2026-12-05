# QuasarUpdate model

Quasar's own update against an online cluster backup. The updater is a separate service: it stops
Quasar, replaces the application and starts it again. A cluster backup runs inside Quasar and keeps
a registry copy held on the Gateway until it is stored. The model checks the lock that keeps the
two apart (`cluster-backup.lock`, SE-1351) and reproduces the incident on the variant without it,
and the state of an install whose updater was never replaced (SE-2040).

Left out: what the capture does on the Hosts and the Gateway (the integration model, SE-2324), the
update's staging, file replacement and rollback, and standalone servers
([QuasarLifecycle](../QuasarLifecycle/README.md): for them an update is a Quasar stop with the
servers preserved).

## Sources

- Page: [Self-Update and Release Cutover](../../SelfUpdateAndRelease.md), which now describes the lock.
- Code: `Shared/Updates/ClusterBackupLease.cs`, `Quasar.Updater/QuasarUpdater.cs`
  (`AcquireBackupLeaseAsync`, `BackupWait`), `Quasar/Services/ClusterBackupService.cs`
  (`EnterBackupLease`, `CaptureDueAsync`, `CaptureOnlineCoreAsync`).
- Tickets SE-1351 (fixed by quasar#394 and cluster#67) and SE-2040 (open).

## Actors and state

| Model | Meaning | Code |
| --- | --- | --- |
| `qUp` | The Quasar process | |
| `backup`, `due` | A capture in flight; a scheduled backup that is due or due again | `ClusterBackupService`, `AttemptKey` retry |
| `hold` | The Gateway keeps a registry copy for the capture | registry artifact, released in the capture's `finally` |
| `lease` | Who holds `cluster-backup.lock` | `ClusterBackupLease` |
| `upd`, `waited` | The updater's stage; whether its wait for the lock ran out | `QuasarUpdater`, `UpdateStage` |
| `stored`, `cutShort`, `movedOnFailure` | History for the properties | |

## Actions

| Action | Meaning | Code |
| --- | --- | --- |
| `BackupDue`, `BackupStart` | Schedule; take the lease (skipped while the updater holds it) and start the capture | `CaptureDueAsync`, `EnterBackupLease` |
| `BackupStore` | Verified store, release with `?backup=stored` | `CaptureOnlineCoreAsync` |
| `BackupFail` | The capture fails on its own (Host timeout) and releases the copy | same, `finally` |
| `UpdateReady`, `UpdAcquire`, `UpdWaitExpired` | Update staged; take the lease, or go on after 30 minutes | `AcquireBackupLeaseAsync` |
| `UpdStop`, `UpdStart`, `UpdHealthy` | Stop Quasar (a running capture is cancelled), start it, release the lease when healthy | `QuasarUpdater` |
| `QuasarCrash`, `QuasarRestart` | Unplanned crash and the service manager's restart; the OS frees Quasar's lock | |

## Variants

| Constant | `FALSE` | `TRUE` |
| --- | --- | --- |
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
| L1 | `DueGetsStored` | A due backup is stored once failures stop |
| L2 | `UpdateFinishes`, `LeaseReleased` | An update finishes and the lease does not stay taken |

## Runs

Bounds: 2 backups, 2 updates, 1 failed capture, 1 expired wait, 1 Quasar crash. sirius, 2026-12-05.

| Configuration | Variant | Expectation | Distinct states | Time |
| --- | --- | --- | --- | --- |
| `Fixed.cfg` | all three on | S1 to S4 hold | 729 | under 1 s |
| `FixedLive.cfg` | all three on | L1, L2 hold | 729 | 1 s |
| `Se1351Restart.cfg` | all off | violates S1: the incident of 2026-11-11 | | 1 s |
| `Se1351Cleanup.cfg` | all off | violates S2: ships cleaned up after a failed backup | | under 1 s |
| `Se2040OldUpdater.cfg` | Quasar on, updater off | violates S1: the incident of 2026-11-28 | | 1 s |

## Findings

Nothing new. SE-1351 is reproduced in 5 steps (backup due, capture starts, update ready, the
updater goes on without the lease, it stops Quasar), and the fix carries S1 to S3. SE-2040 is the
same trace with a new Quasar and an old updater: Quasar's half of the lock does nothing alone.

After an unplanned Quasar crash the Gateway's registry copy stays held (`hold`): the capture's
`finally` never runs. What frees it is the Gateway's side and belongs to SE-2324.
