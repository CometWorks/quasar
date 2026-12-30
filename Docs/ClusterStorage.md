# Cluster input storage and retention

See the [deployed filesystem audit](ClusterStorageAudit.md) for measured storage,
the reversible legacy cleanup and remaining retention opportunities.

Deployment snapshots are pinned manifests plus filesystem references to content objects.
Payload bytes are keyed by SHA-256 and executable mode; identical files across releases,
dependency snapshots, mod versions and generated configurations share their objects.
Linux hard links preserve the existing package directory layout without following symbolic
links. The objects and references are read-only. Mutable runtime worlds and configuration
receive independent writable copies; saving a game cannot modify a deployment snapshot.
Node mods are the exception: a server process only reads them, so each node's `Mods`
folder (and the runtime `world/Mods`) holds hard links to the read-only objects instead of
a 1.7 GB copy per process. Files a server adds there (`.sbcB5` prefab caches, extracted
legacy Workshop archives) are new files of that node; a read-only object refuses writes.
On another filesystem, or for a writable seed file, the Host copies as before.

Quasar uses `ManagedRuntime/Tools/.objects`; each Host uses
`state/conversions/.objects`. These are separate distribution endpoints. A different
filesystem gets a local object store because hard links cannot cross devices. Offline
Host commands use a store beside the requested installation root.

## Reference lifetime

Catalog selection, active deployment provenance, prepared changes, the previous rollback
revision and an interrupted update retain their inputs. Retained managed backups retain
their saved deployment inputs too. Historical operation receipts alone do not retain
payloads. Completed updates do not keep their old workflow reference indefinitely.

Recovery/export backups outside the managed backup format can include a
`deployment-references.json` file under the backup directory. Its value is an array of
cluster-definition storage roots: `uniqueName`, `dependencyManifestSha256`, and optionally
`preparation`. It records storage dependencies, not active runtime state. Removing the
backup also releases these roots. Unreadable backup/reference metadata or missing
provenance blocks collection rather than being interpreted as an empty reference set.

Catalog changes and completion of storage work trigger collection, and an hourly check applies
the retention of deleted clusters. There is no age-based retention window for unused versions
of live clusters. Collection waits for in-progress workflows, including
the interval between uploading files and committing the prepared deployment. Once a
snapshot is released, its hard links are removed; an object whose last snapshot reference
has disappeared is unlinked immediately. Multiple clusters can retain the same world/mod
input. A Host independently protects the artifact and configuration roots of its active
attachments. Offline/unreachable Hosts defer cleanup with a bounded request and retry.
For the local Host, a request starts the executor if needed and waits for its
authenticated connection within a 30-second connection deadline. Collection can
therefore run during Quasar startup without treating a Host that is still starting
as offline. If launch or connection fails, collection is deferred with a one-minute
retry backoff while Quasar keeps running.

Existing dependency and Host installation copies are migrated by verified, atomic file
replacement, preserving the approved paths and hashes. Generated configurations are pruned
only after preparation registered ownership. Unregistered operator recovery directories,
runtime directories and standalone servers are never swept. An audit is still required
for old unregistered conversion/configuration directories.

Completed setup/conversion deletes temporary installation trees and transfer archives.
Abandoned `ClusterUpdates` work directories are removed when no storage workflow is active.
Cached cluster releases are kept when a retained deployment names them, plus the newest two
staged. A restore keeps the newest `runtime.before-restore-<id>` of a runtime and removes older
ones.

## Deleted clusters

Deleting a cluster keeps its data for `DeletedClusterRetentionDays` (default 7, Backup page,
0 keeps it forever), counted from the deletion. Then Quasar removes the cluster's backups, manual
ones and exports included, and `ClusterSetup/<Cluster ID>`. The next collection pass releases what
they pinned, and each Host removes the cluster's preparation workspaces under `state/conversions`
with the runtime in them, its snapshots, its `state/detached` records and its launch records.

A purge (`DELETE /api/v1/clusters/{id}/retained-data`, `Quasar cluster purge`) ends the retention at
once and frees the ID. It asks the Hosts first, removes what the end of the retention removes, and
moves the deleted definitions, the cluster's operation records and the profiles and templates it
owns to `Clusters/.purged/<timestamp>-<id>/`. Without it a new cluster with the same ID would
resume the old `ClusterSetup/<id>`, replay its setup operation and seed from the old runtime, whose
Host workspace is derived from the ID.

A Host refuses while it still supervises the cluster or a process of it runs. It leaves any path
that is not a `state/conversions/<id>` workspace alone, so a run root an operator chose stays. A
Host that refuses or can't be reached is tried again a day later. A cluster named by a
`deployment-references.json` keeps its Host data until that file is removed.

## Leftovers and records

Workflows remove their staging in `finally` blocks, so only a killed process leaves any.

- The Host sweeps at startup, before its command server opens: `.stage-*`, `.transfer-*` and
  `.world-*` of its inputs, `.restore-*` of its workspaces, `*.upload-*` and `*.tmp` of its
  snapshots, and empty workspaces. `.seed-*` inside a runtime goes with that runtime.
- Quasar sweeps once after startup: `.stage-*` of cached releases and mod versions, `.capture-*`
  and `exports/*.partial` of backups. It only touches entries older than the process.
- Host snapshot archives are copies. A successful backup releases them. Those of a failed backup
  or a finished restore go after 24 hours, at Host startup and with each collection, unless the
  journal of an interrupted restore names them. A retried backup captures again and a restore
  uploads its own.
- Operation records in `Operations/Clusters` that ended over 30 days ago are removed at Quasar
  startup, except the newest of each kind per cluster, which keeps a failed attempt terminal for
  its lifecycle. An idempotent replay of a removed record runs the request again. Quarantined
  `.corrupt` records follow the same age.

Windows has no collection: cluster deployments require Linux.

## Cluster backups

A Host snapshot leaves out what a restore does not need, because a restore always activates a
newly prepared revision built from the backup's recorded inputs:

- the profile-pinned `Mods` folder of every node, which activating that revision writes again
  from its bundle (`rebuiltMods` in the snapshot manifest);
- every other `Mods` folder a data seed pins, in practice `world/Mods` with the Workshop mods.
  Seeds are written only once, so the restore itself links or copies them again from the new
  revision's seed (`reseededMods`);
- each node's configuration files its seed pins, the plugins in `config/Local` included. The
  Host writes them again before every node start (`pinnedConfig`). Files a plugin wrote there
  itself stay in the snapshot;
- what processes write again on their own: Magnetar's patched game assemblies in
  `config/Preloader`, `data/NativeWrapperCache`, `data/Performance/Cache`, the node logs in
  `config` and `data`, and `gateway/gateway.log` with its rotations `gateway.log.<n>` (`regenerated`);
- the cluster plugin's `data/cluster/handover-diff` dumps, which are diagnostics.

A restore refuses a candidate deployment that does not pin or seed what its snapshot left out.
Such a snapshot has manifest schema 4, which older Hosts refuse to restore instead of restoring
it without its mods. `plugin-shared` stays in: plugins keep state there. On the Octahedron test
cluster's 8.6 GB backup of 2026-11-11 these rules leave out 4.2 GB (SE-1348).

Scheduled backups follow the Servers backup rule's retention. Quasar records the purpose of
backups made during managed updates and conversions
(`purpose`: `update` or `conversion`) and Quasar keeps the newest 3 of each per cluster.
Backups taken before this, and manual backups, stay for as long as the cluster exists.

A stopped cluster gets one scheduled backup per stop: while its lifecycle has not changed since
the newest automatic backup, the scheduler skips it, since nothing could have changed the runtime.

All backups of a cluster share one content-addressed store (SE-1349). Quasar streams each Host's
archive into it as it downloads it: every file of 4 KiB or more becomes an object under
`.objects/<first two hex digits>/<sha256>` in the cluster's backup folder, written only when the
store does not have it yet. What is left of the archive, its tar headers, small files and the
Host's `snapshot.json`, goes gzipped into `<host>.tar.skeleton` in the backup's folder, next to
`<host>.tar.objects`, the list of objects it refers to. The skeleton rebuilds the Host's archive
byte for byte, so `backup.json` keeps its SHA-256 and size, every read checks them, and a restore
uploads the same archive the Host sent. Bytes that do not parse as tar stay in the skeleton as
they are. After pruning, Quasar deletes the objects no backup's list names; the staging folder of
a capture in progress counts too. One capture, collection or restore upload at a time uses a
cluster's store. Backups taken before this kept the archive as `<host>.tar`; they are read and
restored as before. An older Quasar cannot read the new format, so it cannot restore these
backups.

New objects are written by a few threads (half the cores, at most 8) at nice 5 while the archive
keeps streaming in, with at most 256 MiB of file content waiting for them (SE-1969). An object
whose file compresses is kept gzipped (level 5) as `<sha256>.gz`: its name is still the hash of
the file, so deduplication works across gzipped and plain objects. Files Quasar knows are
compressed already are not tried: partition saves (`.mps`), voxel files (`.vx2`), the game's
binary saves (`.sbcB5`, `.sbsB5`), images and archives. Any other file is gzipped and kept plain
when that saves less than a tenth. A Quasar from before this cannot read gzipped objects.

A stopped capture does not build the Host's archive in full (SE-2873). The Host keeps the size,
modification and change times, inode and SHA-256 of each runtime file in `capture-cache.bin` and
hashes only the files of 4 KiB or more the cache cannot vouch for. A file changed less than two
seconds before the listing is hashed again next time, since a later write in the same tick would
leave its times alone. Quasar tells the Host which of those hashes the store holds, and the Host
streams the archive with those files left out, without reading them and without writing a local
tar. If a file changed since the listing, the Host fails the capture. Quasar then reads the stored
backup once: that pass gives `backup.json` its SHA-256 and size and checks every object against
its name, so it replaces the verification read. An object that fails the check is deleted, and
the next capture sends that file again. Online captures and Hosts from before this write the whole
archive on the Host first, as before. The stored format is the same either way.

Measured on the 42.4 GB Host archive of a copy of Octahedron's live world (2026-11-26, 497,745
files), stored into an empty store on one laptop NVMe: the store took 17.5 GB instead of 23.2 GB
(93,889 objects gzipped, mostly voxel journals, the registry and configuration), and 9.3 minutes
instead of 34, most of that gain from writing objects on several threads. Reading the archive back
for a restore took 64 s either way.

What a live Octahedron backup holds is mostly partition saves (33.6 of 41 GB): 25.7 GB are saves
of archived partitions, which the cluster keeps for `retention.archiveFileDays`, and the rest
includes old saves that registry snapshots still pin (SE-2008). The store keeps the two copies of
each save once.

On copies of five octahedron-test backups of 2026-11-11 (two online, three stopped, 43.9 GB of
tar), the store took 5.6 GB: the first backup added 4.9 GB of objects, each later one up to
0.25 GB (none for a stop with nothing changed) plus a 22 MB skeleton.

## World conversion to units

Cluster releases from 0.4 run world units only (registry format 2) and refuse a partition
registry. A release is recognised by `--convert-units` in its `cli/managed_deployment.py`.
The managed full-stop update from an older release converts the world with the new release's
own tools (cluster `Docs/GhostGrids.md`, "Converting a world"):

| Step | Where | Changes the world |
| --- | --- | --- |
| Refuse a downgrade, an older Host, `skipBackup`, a dirty shutdown, a running multi-host cluster | Quasar, before the goal goes Off | No |
| Pre-update backup (also of a cluster activated but not run since) | Quasar | No |
| `--convert-units plan`, `MagnetarWorld to-units --dry-run`, then `to-units` | Gateway Host, `POST /host/v1/unit-conversions/{clusterId}`, outside the execution gate | No |
| Copy the registry, `--convert-units apply` | Gateway Host, inside the activation transaction, before the new Gateway spec is written | `registry.db` |

`to-units` gets the game assemblies of the new installation and every mod folder the Host has
(`MAGNETAR_WORLD_MODS`: the candidate's and the installed World Authority seeds and each node's
data). Problems, or saves with unnamed subtypes (blocks of a mod that is missing), refuse the
conversion (`unit_conversion_refused`); the update is then abandoned on the old release. A failed
`apply` restores the copied registry, and so does the activation replayed after a Host restart
in the middle of `apply`, which then converts again. A replay after `apply` finished finds the
registry converted and skips the step.

The Host keeps the registry from before the conversion in
`<state>/unit-conversions/<hash>/registry-before` until the next conversion or the cluster's
deletion. The way back is the update's backup restored with its own dependencies; the automatic
revert of a failed start does exactly that. A release without the converter never takes this
path. Catalogued partition saves stay on disk (the cluster's `--convert-units cleanup` is not run).

## Combined updates and transfer

Staging a release with queued content builds one candidate using the selected release,
resolved profile, exact queued versions and preserved topology/world seed. One managed
apply performs the existing backup, shutdown, migration and restart. Queues are cleared
only when every Host prepares successfully and the queue/profile still match.

The UI reports release verification, individual mod reuse/download, plugin preparation,
changed-file packaging, transfer size and Host preparation. Workshop versions are cached
only with a version receipt and verified payload inventory. Versions are observed before
and after download; missing receipts require one download to establish provenance.
MagnetarMod is a required Workshop entry in the cluster profile. Its deployed version
and files are pinned with the other selected mods. Only references from retained deployment specifications keep mod versions.

An authenticated Host inventory permits sparse installation/mod archives. Received entries
and reused content are checked against the new pins before atomic publication. Reuse is
allowed only for matching path, SHA-256, byte count and executable mode. Removed files
are absent from the candidate. Old Hosts without inventory endpoints receive full archives
and retain their old storage behavior until upgraded. Manifests remain compatible with the
existing packaged deployment generator; its writable working copies are disposable.
