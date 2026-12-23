# World import

Open **Worlds > Import world to server...** to import a Space Engineers save
into a new or existing standalone Magnetar server. The wizard asks for the
destination first, then the world source, then the save and configuration
details. A row's **Import world...** action, or the same action in a server's
menu on Dashboard or Servers, opens the wizard with that server selected.

An existing target must be inactive with goal **Off**, with no backup, restore
or import in progress. A new server is created with goal **Off** after Quasar
has validated and prepared its save. Importing uses no world template. Use the
cluster deployment and World Authority flow for cluster worlds.

## Folder or ZIP

The import dialog shows the current stage while Quasar reads the source, copies or extracts the files, and validates the world. During a folder copy it also shows the number of files copied. After review, a separate bar follows the chosen import through publication.

1. Choose **Server folder** or **Upload ZIP**.
2. For a folder, enter a path on the Quasar machine or use **Browse folders**.
   On a Windows Quasar host, choose **Drives** in the path row to switch drives.
   Confirm that the source is stopped or a completed save snapshot. For ZIP, choose a file from
   your browser machine. An archive may put the world at its root or inside an
   enclosing directory, but it must contain exactly one world outside Backup.
3. Click **Read world**. Quasar copies/extracts and validates a private staged
   save. Progress shows transferred MiB; **Cancel transfer** cancels the read.
4. In the review step, enter **New save folder name**. Use a single folder name.
5. Choose the configuration. For a new server, review its name, ID and public
   UDP port, then click **Create server and import**. For an existing server,
   click **Import and select save**.

The save must contain a valid XML Space Engineers checkpoint named `Sandbox.sbc`.
All world files, including sectors, voxels and mod storage, are copied, except
historical `Backup` contents. The source is never moved or changed. Stop an
external source server yourself; Quasar also rejects known live managed sources and holds
their maintenance slots during copying so starts and restores cannot race it.

For an existing server, import creates a new folder in its configured saves path, switches
`WorldSaveName`, clears old template provenance, and leaves the goal Off. Server
identity, port, paths and operational policy stay in place. The previous world
stays on disk. To switch back, select its save in the server editor and save the
server; select the previous profile too if import created a separate one.

## Configuration for an existing server

- **Keep current profile**: the server keeps its profile. Its session settings and
  mod list apply on the next start, replacing the imported world's values. The
  dialog warns about this. This option also works when `Sandbox_config.sbc` is
  missing or cannot be read.
- **Create a separate profile using imported world settings and mods**: Quasar
  copies the current profile, applies the source's readable session settings and
  ordered mod list, and assigns the new profile only to this server. Plugins,
  access settings, command aliases and Online Mode are kept from the current
  profile. Missing source settings keep current values. Steam dependency
  autodetection is enabled for the imported list. Other servers sharing the old
  profile are unaffected. This option requires a readable `Sandbox_config.sbc`
  and configuration editing permission.

## Configuration for a new server

Select an existing profile, create one from the world's readable
`Sandbox_config.sbc`, or create one with default settings. Creating profiles
requires configuration editing permission. Imported profiles use the world's
session settings and ordered mod list, with Steam dependency autodetection and
Quasar's default plugins. An existing or default profile applies its own
settings and mod list when the server starts. Quasar uses managed storage for
the new server and requires an unused server ID and public UDP port.

## Limits and failure behavior

Uploads stream to disk, with a 10 GiB ZIP limit, 50 GiB world limit and 100,000
file/folder entries. Checkpoint XML has a 256 MiB character bound; world config
XML has a 16 MiB character bound. ZIPs are ordinary world archives; use Backup
for Quasar backup packages rather than importing their full server configuration.

Paths must be safe on Windows and Linux. Quasar rejects traversal, absolute ZIP
paths, links/junctions, reserved filenames, duplicate or case-conflicting ZIP
paths, and destinations that already exist. Folder sources cannot contain the
staging destination. Custom saves paths are supported but cannot use links.

Private `.world-import-*` directories live in the existing server's saves
directory or under the managed servers directory when creating a server.
ZIP uploads temporarily need disk for both the archive and extracted world,
while retaining previous saves. Template input uses private temporary staging
and a separate copy in the template library.

Starts, backups and restores cannot proceed against a server while activation is in
progress. Server edits, renames, deletion and goal changes are refused during
activation. Quasar checks the selected server revision again before publishing
its new selection. Failed or canceled operations keep the existing selection,
or leave the new server unpublished, and clean up their own world files and
any unselected profile.
A process crash or cleanup permission failure can leave private unselected
staging or an unselected complete save. Remove it only when no import is running;
Quasar never selects an incomplete copy. No automatic disk cleanup deletes old
worlds.

## Worlds and templates

**Worlds > Server worlds** lists standalone servers, selected saves, profiles,
process status and goals. Viewers can browse but cannot import. Server editing
permission is required for direct import.

**Worlds > Templates > Add template...** opens predefined worlds and custom
folder/ZIP template import. The shared source fields use visible labels; Browse
aligns with the path input, and controls stack on narrow screens. Templates keep
clone, delete and profile-creation actions. Creating a save from a template still
works in the server editor. Both `/worlds` and the existing `/world-templates`
route open Worlds.

## API

The existing-server API uses the same ingestion and activation code as the
wizard. With authentication enabled, reads require `CanView` and imports
require `CanEditServers`. Importing world settings also requires
`CanEditConfigs`. Only `application/json` and `application/zip` request bodies
are accepted.

- `GET /api/servers/{uniqueName}/world` returns the selected save, profile, goal
  and `updatedAtUtc` revision.
- `POST /api/servers/{uniqueName}/world/import?saveName=Imported&importSettings=false&expectedUpdatedAtUtc=<URL-encoded revision>`
  imports and selects a world. A missing/stale revision returns 409.
- For folder input, use JSON with `sourcePath` and
  `sourceStoppedConfirmed: true`. Metadata is limited to 16 KiB.
- For ZIP input, use `Content-Type: application/zip` and stream the raw ZIP body.
  `importSettings=true` creates the separate profile described above. Supply
  `importSettings=true` or `false` explicitly; malformed or missing choices fail.
- Success returns the selected save/profile, Off goal, new revision and previous
  save name. No new world template is created.

Ownership is split between `WorldSaveFiles` (ingestion and validation),
`ServerWorldImportService` (profiles, maintenance and rollback), and
`DedicatedServerCatalog` (publishing a new server or updating an existing selection).
