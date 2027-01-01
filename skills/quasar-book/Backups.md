# Backups

The **Backups** page creates, schedules, stores and restores ZIP backups of Quasar's configuration, of individual servers, and of world saves. This page covers what each backup type contains, schedules and retention, where the files go, how restore works and what blocks it. Cluster backups are summarized at the end.

## The Backups page

Open **Backups** in the nav menu (Infrastructure & tools group). The URL is `/backup`. Only the Admin role can open it or download backup files.

The page has four parts:

- **Create & restore**: **Back up Quasar configuration to file** downloads a configuration backup straight to your browser. **Restore backup from ZIP file…** uploads any Quasar backup ZIP (configuration, server or world) and restores it according to its type.
- **Version compatibility**: the restore version rules (see [Version rules](#version-rules)).
- **Server & world backups**: one row per server with four buttons: **Back up server**, **Restore latest server backup**, **Back up world**, **Restore latest world backup**. Below it, **Automatic backups** lets you select a server, set rules and run them.
- **Stored backups**: the backup folder setting and a table of every ZIP in that folder, with **Download**, **Restore** and **Delete** per file.

## Backup types

Every ZIP has a `quasar-backup.json` manifest at its root with the backup type, the Quasar version it came from, the creation time, the host name, and for server and world backups the server's unique name and display name.

| Type | Contains | Does not contain |
| --- | --- | --- |
| Quasar config | Quasar's own catalogs and settings (list below) | DS app data, Magnetar app data, world saves |
| Server | One server's `server.json`, Dedicated Server and Magnetar app data, external `SpaceEngineers-Dedicated.cfg` and selected world including its configuration | Other saves, snapshot history and caches (list below) |
| World | One server's world save files, plus its `server.json` for identification | `Sandbox_config.sbc` (world config) |

### Quasar config backup contents

From the install root, when present: `known-players.json`, `known-player-settings.json`, `data-handling-consent.json`, `server-list.json`, `discord.json`, `death-messages.json`, `branding.json`, `control-mode.json`, `steam-workshop.json`, `rbac.json`, `dev-folders.json`, `plugin-hubs.json`, `prebuilt-plugins.json`, every `Magnetars/*/server.json`, every `ConfigProfiles/*/profile.json`, every `WorldTemplates/*/template.json`, and all files in `Branding/`.

It does not include `appsettings.json`, `backup-settings.json`, `restart-schedules.json`, `github-updates.json`, `discord-status-messages.json`, the `DataProtection-Keys/` folder, server history, world template world files, or logs. Without the Data Protection keys, encrypted secrets such as the Steam Workshop API key do not decrypt on another machine. Re-enter them after moving a backup to a new machine.

### What server backups skip

- other saves, nested `Backup` history and the `.new` staging folder. The selected save appears once under `world/`.
- `content/` inside the Dedicated Server app data (workshop content cache)
- `GitHub/`, `NuGet/`, `Preloader/` and `Sources/Plugins/` inside the Magnetar app data
- `Local/Harmony0.dll`, `Local/Magnetar.Protocol.dll` and `Local/Quasar.Agent.dll` inside the Magnetar app data
- the `Local/{id}/` copies of [prebuilt plugins](Plugins.md#prebuilt-plugins) that Quasar staged, and their record `prebuilt-plugins-staged.json`. The next start copies them again from the folders `prebuilt-plugins.json` lists; a server backup fails while that record is damaged.

### World backups of running servers

When you press **Back up world** for a running server, Quasar opens a modal with three choices:

- **Save and back up** requests a world save and waits for the agent to confirm completion before creating the ZIP. The server keeps running. Quasar uses a valid Space Engineers snapshot at least as recent as the current save. Without one (the world's Max Backup Saves is 0) the backup fails, because the running server can write the world folder while Quasar reads it: use **Stop and back up** instead.
- **Stop and back up** first waits for a successful save, then stops the server gracefully and waits for it to exit. It backs up the current world folder and leaves the server stopped with auto-start disabled. Start it yourself when ready.
- **Cancel** closes the modal without queuing a backup, saving, or stopping the server.

A stopped server queues its backup immediately, without this modal. Wait for a server that is starting, stopping, or restarting to finish that transition before making a manual world backup. A missing agent, rejected save, disconnection, timeout, or incomplete stop fails the requested operation without creating a backup ZIP. If stopping has already begun, the server's goal remains Off even if the operation later fails.

**Back up server** and scheduled server and world backups use the selected save on disk while stopped. An active server needs a game snapshot under `Backup`. Quasar uses the newest snapshot containing `Sandbox.sbc`. Missing or differently sized sector and voxel files cause the backup to fail. It does not force a save or stop the server. If no snapshot is available, a full backup fails without publishing a server-only ZIP. Enable **Max Backup Saves** and wait for a save, or take the backup after stopping the server. A full ZIP can take much more disk space than an older server-only ZIP.

## Making backups by hand

- **Back up Quasar configuration to file** builds the ZIP in memory and downloads it. Nothing is written to the backup folder.
- **Back up server** and **Back up world** queue a job and show "Server backup queued." or "World backup queued.". For a running world's backup, first choose an action in the modal described above. The selected save and stop actions run in the background queue, so closing the page after queuing does not cancel them. The ZIP lands in the backup folder. When the job finishes, the page (if still open) shows "Server backup created with its world save." or the failure, such as "World backup failed: <reason>".
- **Run all enabled rules now** runs the saved configuration and all saved server and world rules. **Run saved rules for this server** runs only the selected server's saved rules. Both count toward automatic retention. A single-server run updates custom schedule times and leaves shared default times alone.

Backup jobs run one at a time in the background. A queued job is Queued, then Running, then Succeeded or Failed.
Server backups, world backups and restores of the same server cannot overlap. Quasar also defers starting that server until its world backup finishes.

## Automatic backups

In **Automatic backups**, choose **Defaults and Quasar settings** for the global configuration schedule, default server and world schedules, and cluster settings. Existing schedules remain the defaults after upgrading.

To customize one server, select it in **Backup schedule for**, turn on **Use custom rules for this server** and edit **Server backups** and **World-only backups**. Both start as copies of the defaults. You can switch servers while editing. Press **Save rules** to save all edits. To return to the defaults, turn off custom rules and save. Quasar tracks custom rules by server unique name. If you rename a server, check its schedules.

New installations start with all rules off. Each rule has these settings.

| Field | Values | Default |
| --- | --- | --- |
| Enable switch | on/off | off |
| Frequency | Hourly, Daily, Weekly | Daily |
| Time of day | Daily and Weekly only | 03:00 |
| Day of week | Weekly only | Sunday |
| Keep last N backups (per server for Servers and Worlds) | 1 to 1000 | 10 |

Press **Save rules** to apply. Quasar stores the rules in `<install root>/backup-settings.json` and reloads that file when it is edited by hand.

How scheduling works:

- The scheduler starts 10 seconds after Quasar starts and checks every minute.
- A rule that has never run is due at the next check, so the first backup comes within about a minute of enabling it.
- Hourly runs one hour after the last run. Daily runs at the next occurrence of the time of day after the last run. Weekly runs at that time on the chosen day.
- Times are the Quasar host's local time.
- Each custom rule has its own last run time. Servers without custom rules share the default schedule. A world-only rule can run more often than full backups.
- If Quasar was down at the scheduled time, the rule is due at the first check after startup.

### Retention

After each automatic backup, Quasar deletes the oldest automatic backups of that type beyond the rule's count. For Servers and Worlds the count is per server. Retention only touches files whose name ends in `-auto.zip`. Manual backups stay until you delete them. The exception is a deleted cluster, whose backups all go when its [retention](Clusters.md#delete-or-forget-a-cluster) ends.

## Where backup files go

The default folder is `<install root>/Backups/` (Linux default install root: `~/.local/share/Quasar`). To change it:

- On **Backups**, under **Stored backups**, type a path in **Backup folder** (or use **Browse**), then press **Save folder**. On a Windows Quasar host, **Drives** in the browser's path row lets you switch drives. **Use default** clears the setting. The change applies to new backup operations immediately.
- Or set `Quasar:BackupDirectory` in `<install root>/appsettings.json` and restart Quasar.
- Or set the `QUASAR_BACKUP_DIR` environment variable. It wins over the other two, and the page shows the folder read-only with "QUASAR_BACKUP_DIR is set to <path>, so this page cannot override it."

An empty value means the default. A relative path resolves under the install root. For a network share, mount it before Quasar starts and give the Quasar service account permission to create, list, read and delete files there. Quasar does not move existing ZIPs when the folder changes. Move them by hand if they should show up in the new folder.

In Docker, the documented example sets `QUASAR_BACKUP_DIR=/data/Backups`, inside the `quasar-data` volume. See [Docker](Docker.md).

### File names

| Type | Name |
| --- | --- |
| Quasar config | `quasar-backup-yyyyMMdd-HHmmss.zip` |
| Server | `quasar-server-<unique name>-yyyyMMdd-HHmmss.zip` |
| World | `quasar-world-<unique name>-yyyyMMdd-HHmmss.zip` |

Automatic backups add `-auto` before `.zip`. If the name already exists, Quasar appends `-2`, `-3` and so on. The timestamp is local time. Quasar creates each ZIP as an owner-readable/writable `<name>.zip.tmp` on Unix and renames it when done; the completed ZIP keeps that mode. At startup it deletes leftover `*.tmp` files from interrupted backups. Uploaded restore archives use an owner-only temporary staging file too. Backups can contain tokens, server passwords, and private plugin state, so protect the backup directory on every platform.

The **Stored backups** table lists only `*.zip` files directly in the backup folder. The Type column distinguishes **Server + world** from older **Server only** archives. **World** means a world-only ZIP. Automatic archives show "(auto)".

## Restoring

Restore from a row in **Stored backups**, from the **Restore latest ...** buttons in the server table, or by uploading a ZIP with **Restore backup from ZIP file…** (up to 10 GiB through the browser). Quasar asks for confirmation first. The browser reads the ZIP directory and manifest locally before uploading. The directory limit is 32 MiB and the manifest limit is 64 KiB.

| Type | Restore behavior |
| --- | --- |
| Quasar config | Merges by ID. Files from the backup overwrite files with the same path, new IDs are added, and items missing from the backup stay. For a clean restore, delete the configs in Quasar first. The result says "Restored N configuration file(s). Restart Quasar to be sure every component picks up the change." |
| Server | Restores the definition and app data. Choose the world separately in the dialog. Quasar can recreate a missing server with standard paths. For custom paths outside the server folder, configure the destination first. |
| World | Overwrites the world save files of an existing server. The server's current `Sandbox_config.sbc` and server settings stay. Result: "Restored N world file(s) for <name>; existing world and server config was kept." |

Every restored `server.json`, from a server backup or a configuration backup, comes back with goal state Off and auto-start disabled. Start the server yourself once its world is in place.

Restore extracts and overwrites files. It does not delete files that exist on disk but not in the backup.

### Choosing a world during server restore

The same dialog opens for a stored server backup, **Restore latest server backup** and an uploaded server ZIP. Check the server name and ZIP before pressing **Restore server**.

- **Leave current world as is** is selected initially. It keeps the selected save and its files.
- **World included in this backup** brings back the save captured with that server ZIP. Older server-only backups lack this option.
- **Latest backed-up world** uses the newest save from the same server's full or world-only ZIPs, including the selected ZIP.
- **Choose a world save point** lists those saves by time and file name. For older files without a save timestamp, Quasar shows the archive creation time.

World choices overwrite files in the server's selected save folder. Make a separate backup first if you need the current state. World-only sources preserve `Sandbox_config.sbc`. A full source includes its world configuration. The server settings always come from the server backup you opened. A server restore replaces the plugin files, so it discards [plugin settings saved for the next start](Plugins.md#editing-a-stopped-server); the dialog says so. If a selected archive disappears or fails the version check, Quasar refuses the restore.

### Server must be stopped

Server and world restores refuse to run while that server is Starting, Running, Restarting or Stopping. The restore buttons are disabled with the tooltip "Stop the server before restoring." While a restore runs, Quasar will not start that server. The same holds while a full or world-only backup of that server runs. A crash restart or an automatic restart that comes due meanwhile waits and starts the server once the restore or backup ends. Before SE-2355 was fixed, such a server stayed "Restarting" until an admin pressed Kill and then Start. Configuration restores are never blocked by running servers.

A server or world restore writes `Magnetars/<server>/restore-in-progress` in the Quasar folder before it overwrites the first file and deletes it after the last. If the restore stops in between (Quasar stopped, crashed or updated, or a file could not be written), the file stays, and starting that server fails with "Restore was interrupted (...), so the server's files may be half restored." Restore the backup again; a completed restore removes the file. To start on the files as they are, delete the file named in the message.

### Version rules

The manifest's Quasar version must have the same major.minor as the running Quasar. Patch differences are fine in both directions.

- Older major.minor: "Restoring a backup from older Quasar X.Y into A.B is not supported."
- Newer major.minor: "Cannot restore a backup from a newer Quasar (X.Y) into this older one (A.B). Downgrading across major.minor versions is not supported."

Take a fresh configuration backup after each Quasar update that changes the major or minor version, since older backups stop being restorable.

## Cluster backups

To back up a cluster at full speed while stopped, enable [Back up during restart](DailyRestart.md#restart-backups). This replaces timed captures for that cluster, unless **Also back up running clusters whose daily restart takes a backup** is on, and keeps the default **Server backups** rule’s retention count.

By default, managed clusters follow the default **Server backups** rule's schedule and retention. A cluster that is proven stopped gets a clean backup. Its Hosts send only the files that changed since the last backup the store holds, so a clean backup mostly costs one read of the stored backup. A running cluster is copied without downtime at up to **Running cluster copy rate (MiB/s)** (default 32, range 1 to 4096). Each Host counts the full tar archive, including file headers and the manifest. The backup restores to the state of a crash at the start of the copy. Retention always keeps the newest clean backup in addition to the last N. A failed scheduled cluster backup is retried one hour later. Quasar measures the hour from the newest backup of any kind. Taking a backup during an update or by hand gives you an hour to start a restore before the next scheduled copy. An update with `skipBackup` leaves the schedule unchanged, so a due copy can start as soon as the update ends. A restore must wait for that copy to finish (about 25 minutes for a 48 GB world at 32 MiB/s).

An update that reuses a restart backup leaves it under the default **Server backups** rule. Quasar keeps the three newest backups made specifically for managed updates and the three newest made for conversions to standalone servers. The backup just taken is never deleted, since it is the way back from that update or conversion.

**Keep deleted clusters (days)**, under **Cluster backups** (default 7, range 0 to 3650), sets how long a deleted cluster's backups, world and Host data stay. After that Quasar removes them all, manual backups included. 0 keeps them forever. See [Delete or forget a cluster](Clusters.md#delete-or-forget-a-cluster).

A cluster backup holds the world, the saves and the cluster's own state. It leaves out what a restore deploys again from the backup's recorded deployment: Workshop mods, the plugins Quasar prepared for each node, Magnetar's patched game files, caches and logs. A restore prepares that deployment anew, so it brings them back, and the restored cluster starts with the same plugins and mods.

A cluster's backups share their content: each file is stored once, and a new backup adds only the files that changed since the backups already kept. An hourly backup of a running cluster then takes a few hundred MB instead of the whole cluster. Files that compress, such as the voxel journals and the cluster registry, are stored gzipped; partition saves are compressed already and are stored as they are. While a cluster stays stopped it gets one scheduled backup, not one an hour. When retention deletes a backup, the content no other backup uses is freed. Don't move or delete files inside a cluster's backup folder by hand: the `.objects` folder there belongs to all of its backups.

Cluster backups are stored under `<backup folder>/Clusters/<hash of the cluster name>/<snapshot id>/` and do not appear in the **Stored backups** table. Conversion receipts and working copies live in `<backup folder>/Conversions/<id>/` and stay until you remove them. Restoring a cluster and taking manual cluster backups happen from the cluster's own page. See [Clusters](Clusters.md).

## Common problems

- **"This ZIP is not a Quasar backup (missing quasar-backup.json)."** The file was not made by Quasar, or was repacked.
- **"The selected file is not a valid ZIP archive."** The upload is damaged or not a ZIP.
- **"The backup manifest is missing version information."** or **"The backup manifest could not be read."** The manifest is damaged.
- **"Server '<name>' is running. Stop it before restoring its server backup."** (or world backup). Stop the server and try again.
- **"A restore is already in progress for '<name>'. Wait for it to finish before restoring again."**
- **"World backup targets server '<name>', but that server does not exist in Quasar."** World backups only restore into an existing server with the same unique name. Restore its server backup first, or recreate the server.
- **"Server '<name>' has no world save selected."** Select a world for the server before taking a world backup.
- **A scheduled rule keeps failing.** Check the server name and cause in the Quasar log. Check the selected world and game snapshots first. Other servers can still back up.
- **Backups do not show up after changing the folder.** Existing ZIPs stay in the old folder. Move them.
- **"QUASAR_BACKUP_DIR is set; remove it before editing the backup folder from the web UI."** Remove the environment variable and restart Quasar, or change the variable instead.
- **Steam Workshop API key missing after restoring on another machine.** Data Protection keys are not in backups. Enter the key again.

On the RTC development branch, backup download buttons use the core browser SDK.
Nebula-hosted sessions stream through the peer; local downloads retain HTTP.
The operation keeps its Admin default, named-file checks and ranges. Direct
failure is reported without silently relaying the archive over HTTP.

## Direct world import

To load a raw world folder or ZIP into an existing standalone server without a
Quasar backup manifest, use [direct world import](ConfigProfiles.md#importing-a-world-directly-to-a-server).
It creates a new save and retains the previous one. Backups, restores and imports share a
maintenance slot, so they cannot run together or race a server start.

## Sources

- `Quasar/Services/Plugins/QuasarCoreOperations.cs`
- `Docs/StateMachines/BackupJobs.md`
- `Docs/Configuration.md`
- `Docs/Docker.md`
- `Quasar/Services/Backup/AutomaticBackupService.cs`
- `Quasar/Services/Backup/QuasarBackupService.cs`
- `Quasar/Services/QuasarPrebuiltPlugin.cs`
- `Quasar/Services/Backup/QuasarBackupSettingsService.cs`
- `Quasar/Services/Backup/BackupCompatibility.cs`
- `Quasar/Services/Backup/ServerRestoreCoordinator.cs`
- `Quasar/Services/DedicatedServerSupervisor.cs`
- `Quasar.Client/Administration/QuasarBackupSettings.cs`
- `Quasar.Client/Administration/QuasarBackupManifest.cs`
- `Quasar.Client/Administration/ServerRestoreDialog.razor`
- `Quasar.Client/Administration/BackupUpload.cs`
- `Quasar.Client/Administration/BackupRuleEditor.razor`
- `Quasar.Client/Administration/BackupFolderPicker.razor`
- `Quasar/Services/FileBrowserService.cs`
- `Quasar/Services/Plugins/QuasarBackupDashboardOperations.cs`
- `Quasar/Services/Plugins/QuasarBackupOperations.cs`
- `Quasar/Services/ClusterBackupService.cs`
- `Quasar/Services/ClusterConversionService.cs`
- `Docs/ClusterConversion.md`
- `Quasar/Services/WebServiceOptions.cs`
- `Quasar/Program.cs`
- `Quasar.Client/Administration/Backups.razor`
- `Quasar/Components/Layout/NavMenu.razor`
- `Magnetar.Protocol/Runtime/MagnetarPaths.cs`
- `Quasar/Services/ServerWorldImportService.cs`
