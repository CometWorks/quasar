# Backup Jobs

Quasar takes versioned ZIP backups of configuration, per-server runtime state,
and world-only data. Automatic backups are queued by a scheduler (or manually)
and run one at a time, emitting a completion event and pruning old archives by
retention policy.

Relevant source:
[`AutomaticBackupService.cs`](../../Quasar/Services/Backup/AutomaticBackupService.cs),
[`QuasarBackupManifest.cs`](../../Quasar.Client/Administration/QuasarBackupManifest.cs),
[`BackupCompatibility.cs`](../../Quasar/Services/Backup/BackupCompatibility.cs).

There are three [`QuasarBackupKind`](../../Quasar.Client/Administration/QuasarBackupKind.cs)
values — `Configuration`, `Server`, `World` — corresponding to the queued job
kinds `EnabledRules`, `Server`, and `World`.

---

## Queued job lifecycle

```mermaid
stateDiagram-v2
    [*] --> Queued
    Queued --> Running: scheduler tick or manual dequeue
    Running --> Succeeded: archive written
    Running --> Failed: error / nothing to back up
    Succeeded --> [*]: QueuedBackupCompleted event
    Failed --> [*]: QueuedBackupCompleted event
    note right of Succeeded
        Retention prune removes the oldest
        archives beyond RetentionCount
    end note
```

![Backup job lifecycle](diagrams/backup-job.png)

| State | Meaning |
| --- | --- |
| `Queued` | A `QueuedBackupJob` (unique id + kind) is on the unbounded channel — enqueued by the per-minute scheduler tick for due rules, or by a manual request. |
| `Running` | `RunQueuedBackupAsync` dequeues and runs the kind-specific backup. |
| `Succeeded` / `Failed` | Result carries `Success`, `CreatedCount`, `Message`, and an optional exception; raised as `QueuedBackupCompleted`. |

After a successful backup, `PruneAutomaticBackups` removes the oldest archives
beyond the rule's `RetentionCount`. Each automatic backup kind (config / server /
world) has its own schedule and retention. Servers can override both server and
world rules by unique name. The scheduler evaluates the overrides independently
and prunes each server and kind separately. Cluster jobs use the server default.

---

## Backup scopes and restore behavior

- `Configuration` backups contain Quasar-managed catalog and settings files:
  server definitions, config profiles, world-template definitions, branding,
  Discord, players, security/RBAC and other singleton settings. They do not
  include Dedicated Server app data, Magnetar app data or world save files.
- `Server` backups contain one server definition plus that server's non-cache
  Dedicated Server and Magnetar app data and the selected save under `world/`.
  The restore dialog can keep the current world, use the included save, or pick
  the latest or a specific same-server world from a full or world-only archive.
  Both parts run under one reservation and one restore marker. Older server-only
  archives remain usable. A conversion uses its existing offline reservation
  to write the full and world-only archives.
- `World` backups contain world save files for one server. They use the latest
  valid Space Engineers `Backup` snapshot while active and leave the current
  server/world config in place on restore. Automatic backups do not request a save.

Manual world backups of a running server show **Save and back up**, **Stop and
back up**, and **Cancel**. The queued world job carries a `WorldBackupAction`:

- `LatestSave`: used directly for stopped servers and by automatic rules. It
  archives the selected save while stopped and the newest `Backup` snapshot
  with `Sandbox.sbc` while active. Server backups follow this rule too. Quasar
  checks for missing or incomplete sector and voxel copies before archiving
  a snapshot. The world folder is archived only while the
  server is inactive: with the slot held, `IsServerProcessActive` is checked again
  and an active server without a snapshot fails the job with `LiveWorldBackupRefusedException`
  (SE-2357). An automatic rule skips that server and backs up the others.
- `SaveAndBackUp`: wait for the agent's successful save result before archiving;
  do not select a snapshot older than the current save. Without such a snapshot
  (`MaxBackupSaves` 0) it fails the same way, since the server keeps running.
- `StopAndBackUp`: wait for a successful save, persist goal Off with auto-start
  disabled, then wait for a graceful stop before archiving the current world.
  The server stays stopped. No forced kill is used by this backup operation.

Cancel queues nothing. Manual world backups are refused during start/stop/restart
transitions. Failed saves, disconnected agents, and stop timeouts produce Failed
without publishing a ZIP. A stop already requested remains Off after failure.
`ServerRestoreCoordinator` reserves the server throughout a world backup, excluding
concurrent restores and deferring supervised starts until the operation finishes.
World archives exclude nested `Backup` history and `.new` save staging files.

Restored server definitions are always written with `GoalState = Off` and
`AutoStart = false`, both for server backups and configuration backups that
contain server definitions. This prevents restore from re-starting a server
before its matching world files have been restored.

---

## Restore compatibility

Restore is gated by a semantic-version check
([`BackupCompatibility.Evaluate`](../../Quasar/Services/Backup/BackupCompatibility.cs)):

- same `Major.Minor` → allowed;
- older backup than the running build → rejected;
- newer backup than the running build → rejected (no downgrade).

The archive's `quasar-backup.json` manifest records `FormatVersion` (archive
layout) and `QuasarVersion` (the build it was taken from) to drive these rules.

---

## Related

- [Architecture › Configuration Management](../QuasarArchitecture.md#configuration-management)
- Back to the [State Machine Index](Index.md).
