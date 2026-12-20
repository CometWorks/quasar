# QuasarCapture model

The incremental capture of a stopped cluster on one Host and the backup store that keeps it (SE-2873).
The Host lists the runtime and takes each file's SHA-256 from its capture cache when the file's key
(size, modification and change time, inode) is the one the cache recorded, and reads the file
otherwise. It streams the archive with a reference for every file whose hash names an object the
store has, and the store seals the archive by reading it back. The model checks that a cache hit
always gives the file's current bytes and that every sealed backup restores the runtime as the
listing found it.

Left out: when an update takes the backup and what it does after ([QuasarUpdate](../QuasarUpdate/README.md),
[QuasarCluster](../QuasarCluster/README.md)), several Hosts (each has its own cache and its own
archive in the store), online captures (they write an archive as before), the restore itself and the
retention that decides which objects a collection may remove.

## Sources

- Code: `Quasar.Host/DeploymentSnapshots.Incremental.cs` (`Plan`, `StreamPlan`, `Stat`, `LoadCache`,
  `SaveCache`, `CacheSettle`), `Quasar/Services/ClusterBackupService.cs` (`StoreArchiveAsync` with an
  incremental snapshot, `CaptureCoreAsync`), `Quasar/Services/ClusterBackupStore.cs` (`WriteFrames`,
  `Seal`, `Collect`), `Shared/ClusterDeployment/SparseArchive.cs` (`FrameWriter`, `Reader.TakeObject`).
- No state machine page describes the capture. The admin handbook page `skills/quasar-book/Backups.md`
  says what a backup keeps.

Compared with the code of the SE-2873 branch on 2026-12-19.

## Actors and state

| Model | Meaning | Code |
| --- | --- | --- |
| `now` | The kernel's coarse clock, which stamps a file's change time | `statx` `stx_ctime`; the listing reads `DateTime.UtcNow` (`UnixNow`) |
| `running` | The cluster's nodes and Gateway run and write the runtime | goal On; the capture runs between the update's stop and its activation |
| `content`, `ctime` | A file's bytes (a version; equal versions are equal bytes) and its change time | runtime files, `Stat` |
| `cache` | Per file the key and hash the last stream saw, if the key had settled | `capture-cache.bin`, `LoadCache`, `SaveCache` |
| `objects`, `damaged` | The store's objects, and those whose bytes no longer match their name | `.objects` in the cluster's backup folder |
| `phase`, `plan`, `planTick` | The Host's plan in memory and the listing's time | `_plans`, `CapturePlan.ListedNs` |
| `archive` | What the stored skeleton names for each file | `<host>.tar.skeleton`, `.objects` list |
| `atPlan`, `badSeal` | History for the properties | |

The key is modeled as the change time alone. Size and inode only make a key differ more often, so the
model keeps the worst case: a rewrite of the same size in place.

## Actions

| Action | Meaning | Code |
| --- | --- | --- |
| `Tick` | The coarse clock moves on | |
| `Write(f)` | A running node writes a file; its change time is the current tick | |
| `Stop`, `Start` | The update stops the cluster before its backup and starts it after | `ClusterUpdateService.AdvanceAllAsync` |
| `Plan` | List the stopped runtime; a cached key gives the hash, any other file is read | `DeploymentSnapshots.Plan` |
| `HostRestart` | The Host restarts and loses its plan; the capture fails and is taken again | `_plans` is in memory |
| `Stream` | Under the store's lock: a file whose key changed fails the capture; a file whose hash the store has is a reference; the others are read and stored; the cache is saved for keys older than the listing | `StreamPlan`, `ClusterBackupStore.WriteFrames`, `SaveCache` |
| `Seal` | Read the stored archive back; a damaged object fails the seal and is deleted | `ClusterBackupStore.Seal` |
| `Damage(v)` | An object's bytes go bad | |
| `Collect(v)` | Pruning removes an object, never while a capture holds the store's lock | `ClusterBackupStore.Collect`, `ClusterBackupService.Store` |

## Simplifications and assumptions

- Nothing writes the runtime while the cluster is stopped: the Host checks that its nodes and Gateway
  are stopped before it lists and again before it streams. A write in that window that kept a file's key
  would mix two states, as it would in an archive the Host writes.
- `GuardStrict` stands for `CacheSettle`. The listing reads the precise clock while a change time comes
  from the coarse one, which lags by up to a tick. A settle time longer than that lag means that every
  cached key is older than the listing's tick (`GuardStrict = TRUE`). Without it, a file changed in the
  listing's own tick can be cached, and a write later in that tick keeps its key (`FALSE`).
- An object's name is the SHA-256 of the bytes it was written from, so a damaged object is one whose
  name no longer matches; a hash collision is not modeled.

## Properties

| | Property | Promise |
| --- | --- | --- |
| S1 | `CacheHitsAreTrue` | A hash the cache gives for a file's current key is the hash of the file's current bytes |
| S2 | `SealedRestoresRuntime` | Every sealed backup restores the runtime as its listing found it, from objects that hold their bytes |

## Runs

| Configuration | Constants | Expectation | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- |
| `Main.cfg` | 2 files, 4 writes, 2 ticks, 3 captures, 1 damage, 1 collection, 1 Host restart | S1, S2 | 729,758, 272,745 | 1 s |
| `NoSettle.cfg` | `Main` with `GuardStrict = FALSE` | violates S1 | 1,344, 961 | 1 s |
| `NoObjectCheck.cfg` | `Main` with `CheckObjects = FALSE` | violates S2 | 678, 497 | 0 s |
| `Large.cfg` (manual) | 5 writes, 3 ticks, 4 captures, 2 damages | S1, S2 | 33,172,126, 10,058,418 | 14 s |

Run on msi on 2026-12-19, 8 workers.

## Findings

- `NoSettle.cfg`: the cluster writes a file, stops, and the capture lists it in the same tick; the cache
  keeps that key. The cluster starts and writes the file again in the same tick: the key stays and the
  cache now names the old bytes. The next capture would leave the file out as unchanged. This is why the
  code caches only files whose times are at least `CacheSettle` (2 s) older than the listing.
- `NoObjectCheck.cfg`: an object goes bad after the store wrote it; the next capture refers to it and a
  seal that only hashes the archive accepts the backup, which a restore then cannot use (its per-file
  check fails). The seal checks every object against its name and deletes one that fails, so the next
  capture stores that file again.
