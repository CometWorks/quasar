# Config profiles, world templates and saves

This page covers config profiles (the reusable world settings, mod list and plugin selection that Quasar applies to servers), world templates, world saves, and what Quasar writes into a server's files when it starts. Server lifecycle and Workshop downloads are on [Servers](Servers.md).

## How the pieces fit

- A **config profile** holds world settings, access lists, the Steam Workshop mod list and the Magnetar plugin selection. Several servers can share one profile.
- A **world template** is a stored copy of a Space Engineers world folder. Quasar never runs a template directly.
- A **world save** is the world folder one server actually runs. Create it from a template or import it directly into a new or existing server.

Each server definition points to one profile (**Configuration profile**) and one save (**World save**). On every start Quasar renders the profile into the server's DS config and into the save's `Sandbox_config.sbc`, so the profile wins over whatever the world had before.

## Config profiles

In [Simple mode](DashboardMode.md#what-simple-mode-shows) the same editor is split over **Settings**, **Mods** and **Plugins** and shows only the managed server's profile.

Open **Configs** in the navigation menu (page title "Configuration profiles"). The dashboard links to the selected profile. Both `configs?profileId=<id>` and `configs?profile=<id>` open the same browser editor. A viewer can browse the profile, including the password-configured indicator. Quasar checks edit permissions on the worker before applying changes. Workshop Web API keys and Steam passwords stay on the worker.

The left column lists profiles. Type a name in **New profile name** and click **Create profile** to add an empty profile. Each profile has **Clone <name>** and **Delete <name>** buttons.

- **Clone** creates "<name> (Copy)" with the same content.
- A new profile starts with the Bugfixes and Performance server plugins selected. See [Plugins](Plugins.md#default-plugins).
- **Delete** is refused while servers use the profile: "Profile still assigned to servers. Reassign or clear them first." Otherwise it asks for confirmation.

The editor header shows **Profile name**, **Description**, the **Cluster profile** checkbox, counters for plugins, mods and **Assigned Servers** (**Assigned Clusters** on a cluster profile), and "Applied to:" with the Server IDs that use it. Buttons:

- **Save profile** writes the profile. It is disabled while an Access list has invalid SteamIDs.
- **Reset** discards unsaved edits and reloads the profile from disk.
- **Clear mods** empties the mod list (save to keep it).
- **Clone for Crossplay** creates a new profile with Network Type EOS, Cross Platform on, Experimental Mode off and all mods removed. The current profile does not change. It is disabled on a cluster profile.

Editing profiles needs the config edit permission (see [Access control](AccessControl.md)).

### Cluster profiles

A profile is either for clusters or for standalone Magnetar servers. Turn on **Cluster profile** in the editor header to mark it for clusters, then save. The profile list shows "Cluster profile" in its summary.

- Profile choices list only the matching kind. Cluster setup and a cluster's **Configuration profile** setting offer cluster profiles. The server editor, **New server**, the first-setup guide and world import offer the other profiles. A server or cluster that already uses a profile of the other kind keeps seeing it, so nothing is unassigned by the change.
- Saving refuses the other kind: "Profile <name> is a cluster profile. Choose a profile for standalone servers." for a server, and "Profile <name> is not a cluster profile. Mark it as a cluster profile under Configs, or choose another." for a new cluster setup.
- The checkbox is disabled while servers of the other kind use the profile. Its hint says what to reassign first. Saving gives the same answer with the names.
- A cluster profile hides the settings a cluster does not use. The cluster writes its own Dedicated Server configuration on every node and keeps only **Message of the Day** and **MOTD URL** from the profile. Hidden: everything under Automation (auto-restart, watcher interval and minimum simulation speed, auto-update) and Moderation, **Server Description**, **Cross Platform**, **Verbose Network Logging**, **Pause Game When Empty**, and **Max Backup Saves** (a node keeps no world backups). Hidden values stay in the profile and come back when the mark is removed.
- The cluster ships its own Direct Transport, Concealment, Cluster Node and World Authority plugins. A cluster profile cannot select them. Turning the mark on removes them from the plugin list (save to keep it), and saving a cluster profile that still lists them is refused: "The cluster supplies its own Concealment. Remove it from this cluster profile's plugins."
- A warning lists what still keeps a cluster from running the profile: a server password, the group whitelist, reserved slots or bans, an Online Mode other than Public, or fewer than 2 max players.

### What a profile holds

The profile editor has four tabs plus a **Developer** panel:

- **World**: all DS world options, grouped into Server, Automation, Moderation, General, Survival, Multipliers, Player & Progression, Blocks & Combat, NPCs & World, Trash & Cleanup, Economy & Contracts and Advanced, plus the **Access** section. **Search world options** filters them.
- **Plugins**: Magnetar plugins to load. See [Plugins](Plugins.md).
- **Mods**: the Steam Workshop mod list in load order. Disabled while **Cross Platform** is on ("Mods are disabled while Cross Platform is enabled. Turn off Cross Platform to add or edit mods.").
- **Command aliases**: shortcuts for in-game commands, with the target command's permissions. See [Command aliases](#command-aliases).
- **Developer**: local plugin dev folders and extra plugin hubs. See [Plugins](Plugins.md).

The profile does not hold the game port, listen IP, server and world names, restart or health policy. Those belong to the server definition (see [Servers](Servers.md#creating-a-server)).

In an expanded section, options sit in a grid of equal-width columns. The number
of columns follows the window width, and multi-line fields take a full row.

Hover over an option to see a tooltip explaining what it does in game. Most
tooltips follow the descriptions Space Engineers gives its own world settings.
Number options also show their allowed range, for example "Allowed: 1,000 to
20,000." for **Sync Distance**. The limits are the ones the game's own dedicated
server configurator uses, so typing a value outside them snaps it to the
nearest limit. Values already saved in a profile are not changed until you edit
them. Two exceptions: **Max Floating Objects** goes up to 1024, as the game's
world settings allow in experimental mode, and **Max Players** has no upper
limit because a cluster uses it as the player limit across all nodes (the game
allows 64 for one server).

The other profile fields, such as the profile name, plugin and mod fields,
plugin hub fields and command aliases, have tooltips too.
Expanded sections keep space below the final field and its help text, including
**Solar Radiation Intensity** and its oxygen pressurization and radiation requirements.
World option search highlights and mod dependency cycle warnings use colors from
your active [Appearance palette](Monitoring.md#appearance).

### Command aliases

Open **Configs**, select a profile, then open **Command aliases**. Add a source
such as `!grids list` and target `!ess grids list`, then **Save profile**. Each
profile keeps its own aliases, including when cloned. Remove rows and save to
clear them. Restart assigned standalone servers to apply the profile. For a
cluster, stage and apply the selected profile so the pinned Agent configuration
reaches every node; saving alone does not change a running server.

An alias matches a whole command-word prefix, ignoring case. The longest source
wins and intentionally overrides a registered command with the same path.
Remaining arguments keep their quoted or escaped grouping. For example,
`!grids list "Big Ship"` becomes `!ess grids list "Big Ship"`. Expansion happens
once; aliases do not chain. An unavailable target produces a private error and
the command text is suppressed from normal chat. Target plugins must be enabled.

The original player's identity and target-command permissions still apply.
Aliases do not grant console or admin access. Quasar's Chat console can also use
aliases with its existing console permissions. Generated `!help` continues to list
the registered targets rather than aliases.

Sources and targets start with `!` and contain ASCII letters, digits, underscores
or hyphens separated by spaces or tabs. A profile supports 64 aliases, with up to
512 characters per path. Duplicate sources, exact self aliases and sources
starting with `!help` are rejected. Fixed quoted arguments in configured paths
are not supported; players can still quote arguments when invoking them.

Aliases need the matching Quasar.Agent and Magnetar with PluginSdk contract 1.1
(or a later 1.x contract). Quasar refuses to start or stage a profile with aliases
on an older runtime. Profiles without aliases continue to work on older Magnetar.
Standalone preparation replaces `CommandAliases.json` under the server's Magnetar
data directory, including an empty snapshot when aliases are cleared. Clusters
carry the same values in their existing canonical plugin configuration. Profile
staging overrides any previous Agent alias values. Edit this setting in the profile
for persistence; temporary plugin-config edits are replaced by the next profile
application.

### Where profiles are stored

| Path | Contents |
| --- | --- |
| `<quasar-root>/ConfigProfiles/<profile id>/profile.json` | The profile. |
| `<quasar-root>/ConfigProfiles/<profile id>/History/<timestamp>.json` | A copy on every save. Delete writes `<timestamp>-deleted.json` here and removes `profile.json`. |

The profile id is a slug made from the name when the profile is created. Quasar writes profiles and their history atomically and owner-readable/writable only on Unix, then checks every `ConfigProfiles/<profile id>/profile.json` for changes every 2 seconds: editing `profile.json` by hand works, and the UI reloads the change. Only a `profile.json` directly in a profile folder counts. World templates work the same way with `WorldTemplates/<template id>/template.json`. Quasar does not create or restore built-in default profiles.

### Unsaved changes

When you switch to another profile in the list, navigate to another Quasar page
(including browser Back and Forward), or close the **Config profiles** dialog with
**Done** or the back arrow while the editor has unsaved changes, Quasar shows
**Unsaved config changes** with:

- **Cancel**: stay and keep the edits.
- **Discard**: drop the edits and continue.
- **Save**: save the profile, then continue.

If saving fails or the profile has invalid values, you stay in the editor with
your changes. Refreshing, closing the browser tab or leaving Quasar shows the
browser's standard unsaved-changes warning instead. Saved profiles do not prompt.
Opening a profile only checks mod dependencies; that check does not create
unsaved edits. **Auto sort dependencies** saves the profile, including any other
pending edits, after validation.

### When profile changes take effect

Quasar applies a profile only when a server starts. Saving a profile does not change running servers. Restart each assigned server (the **Applied to** list) to apply changes. The profile editor does not mark which changes need a restart: all of them do.

Plugin configuration edited through plugin config panels is a separate mechanism; see [Plugins](Plugins.md).

### Access lists: admins, reserved slots, banned users

In the **World** tab, **Access** section:

- **Whitelist group ID** sets the standalone server's native Steam group restriction. Use `0` to disable it. Manage Quasar's Steam and Discord whitelist under [Server access](AccessControl.md#player-authentication).
- **Admin user IDs**, **Reserved Slot User IDs**, **Banned / Blacklisted User IDs**: SteamID64 values separated by commas, semicolons, spaces or new lines. Each must be exactly 17 digits. Invalid entries stay in the field with an error, and the profile cannot be saved until you fix them ("Fix the SteamID64 values in Access before saving this profile.").

On every start Quasar replaces the `Administrators` and `Reserved` lists and `GroupID` in the server's `SpaceEngineers-Dedicated.cfg` with the profile's values. To keep a user an admin across restarts, put them in the profile.

The `Banned` list works differently. Bans made on the server (in game, from the [Players page](Monitoring.md#players) or with the Discord `ban` command) are saved by the dedicated server in that file, and Quasar keeps them at every start, together with the profile's bans. A profile ban applies to every server that uses the profile; a ban made on a server applies only to that server. To lift a ban made on a server, unban the player there. To lift a profile ban, remove it from the profile: an unban on the server lasts only until the next start. Quasar records the profile bans it wrote last in `Quasar-ProfileBans.txt` next to the server's `SpaceEngineers-Dedicated.cfg`, so it can tell a ban made on the server from a profile ban you removed.

### Server password

**Server Password** is in the World tab, Server group. Quasar stores it as plain text in the owner-only `profile.json` and history files; treat configuration backups as secrets too. When rendering `SpaceEngineers-Dedicated.cfg` it writes only `ServerPasswordHash` and `ServerPasswordSalt` (a new random salt on every start). An empty password clears both, so the server has no password.

### Online mode and Offline safety

**Online Mode** (World tab, General group) has Offline, Public, Friends and Private. New profiles default to **Public**, including profiles created from a world template; Quasar does not copy a template world's online mode.

Offline is unsafe on a dedicated server because Space Engineers gives every connected user Owner-level permissions. The editor warns: "World is set to Offline, everyone will be granted Admin permissions and players will not be able to join from outside localhost." When a server starts with an Offline profile, Quasar:

- writes `127.0.0.1` as the DS listen IP instead of the server's **Listen IP**, and
- Quasar.Agent rejects every client whose direct address is not loopback. Relayed connections are rejected too.

Public, Friends and Private use the server's own **Listen IP**.

### Warfare 3 and grid storage settings

Open **Configs**, select the profile, and open **World**. Under **Blocks & Combat**, set:

| Setting | Default | Effect |
| --- | --- | --- |
| **Allow Gravity Drives** | Off | Allows artificial gravity to affect Artificial Mass blocks and Space Balls. |
| **Allow Dampening to Hostile Grids** | Off | Lets characters use relative dampeners to match the movement of hostile grids. |
| **Enable Jump Detection** | On | Allows large or heavy grids making long jumps to leave temporary GPS markers at their destinations. |

Under **Economy & Contracts**, the grid storage settings include:

| Setting | Default | Effect |
| --- | --- | --- |
| **Grid Storage Minutes Per Km** | 0.004 | Adds retrieval time per kilometer between the storage location and the retrieval terminal. |
| **Grid Storage Combat Cooldown (sec)** | 60 | Sets how long a grid must be out of combat before it can be stored. Set to 0 to disable the cooldown. |
| **Grid Storage Max Retrieval Distance (m)** | 0 | Limits how far the retrieval terminal can be from the storage location. Set to 0 for unlimited distance. |

World imports that read session settings pick up these values from the world XML. Older profiles use the game defaults above for missing values. If you set a custom value directly in the game's XML, enter it in the profile before applying it.

Save the profile and restart an assigned standalone server. For a cluster, [stage and apply the profile changes](Clusters.md#cluster-settings-and-configuration-profile). If a profile change was already staged before Quasar added these settings, stage it again before applying it.

### Procedural asteroids

**Procedural Density** (World tab, Multipliers group) sets how densely asteroids are generated, from 0 to 1. 0 means no procedural asteroids. The game's own presets are 0.1 (lowest), 0.25 (low), 0.35 (normal) and 0.5 (high).

**Procedural Seed** is the starting number for generating asteroids and encounters. Any whole number works, and the same seed always gives the same layout. The dice button next to the field fills in a random seed. Changing the seed on an existing world regenerates the asteroids nobody has edited yet in a different layout.

### Mods

The Mods tab has these panels:

- **Mod list**: the profile's mods in load order. Drag a row to reorder, or use its **Move up** and **Move down** buttons. **Filter selected mods**, **Merge from World Template**, **Auto sort dependencies** and **Remove dead mods** are above the list.
- **Steam Workshop**: **Search Workshop** and **Popular mods** (both need the Steam Web API key), **Add API Key** / **Update API Key**, and **Add SteamCMD account**. See [Servers](Servers.md#steam-web-api-key-and-steamcmd-account).
- **Advanced/manual mod setup**: paste Workshop URLs, IDs or a collection URL/ID into **Workshop URLs, IDs, or collection** (collections expand into their items), or add one mod with **Mod name** and **Workshop ID**. Then click **Resolve and Add Workshop Mods**. Unlisted, friends-only and private items are hidden from Steam's public Workshop API. Quasar looks them up again with the saved Steam Web API key. If the key's account cannot see an item either, Quasar adds it by ID with the warning "Workshop item <id> is hidden from the public Workshop API (unlisted, friends-only, private or removed) and was added by ID." Steam gives a mistyped ID the same answer, so check the ID if the mod does not download. Quasar skips items that belong to another game, worlds, blueprints and scripts, and collections it cannot expand into items. It reports items that Steam does not return as "Workshop item <id> not found."

Dependency handling:

- Opening a profile checks the declared Workshop dependencies (needs the API key) and shows an outline and warnings without changing the profile. Saving, cloning or importing mods adds missing dependencies and marks them as dependencies. These checks do not reorder the list.
- **Auto sort dependencies** sorts the list so dependencies load before the mods that need them, then saves the profile and any other pending edits. Invalid values or a failed save leave edits pending. Quasar warns when a dependency is listed after its dependent, when Steam reports a circular dependency, or when a dependency cannot be satisfied.
- After a check, a **Dependency outline** panel shows the dependency tree. It is not saved.
- Removing a row marked **Dependency** excludes it from the profile, for example when another selected mod is a patched copy or fork that conflicts with it. Dependency checks (save, **Auto sort dependencies**, clone, world and template mod merges, cluster staging) then skip it: they do not add it back or warn about it. **Excluded dependencies** under the mod list shows the excluded mods. **Restore dependency** lifts the exclusion, and the next save or sort adds the mod back. Adding the mod by hand also lifts it. Keep other dependency warnings fixed: while they turn **Autodetect Dependencies** on, the DS can load the excluded mod by itself.
- Quasar manages the DS **Autodetect Dependencies** setting (hidden in the World tab). Applying a clean check or a successful sort turns it off, so the DS loads exactly the list Quasar wrote. It turns it on when the list was changed by hand, the API key is missing, the check failed or warnings remain. The check on opening a profile leaves it unchanged.
- Without an API key or when Steam is unreachable, Quasar keeps the list as it is and shows a warning; saving still works.
- Opening the Mods tab refreshes mod display names from Steam (no API key needed). The new names are unsaved edits until you save.
- **Remove dead mods** asks Steam about every selected mod and removes the ones Steam reports as unavailable. This includes mods hidden from the public Workshop API (unlisted, friends-only or private), so check the removed list and add those back by ID. Save the profile to keep the change.

## World templates

Open **Worlds**, then **Templates**. **Add template...** opens predefined worlds and custom folder/ZIP import. The **Server worlds** tab lists the saves selected by standalone servers and supports [direct import](#importing-a-world-directly-to-a-server). Templates are stored here:

| Path | Contents |
| --- | --- |
| `<quasar-root>/WorldTemplates/<template id>/template.json` | Name, description, timestamp. |
| `<quasar-root>/WorldTemplates/<template id>/World/` | The copied world files. |
| `<quasar-root>/WorldTemplates/<template id>/History/` | `<timestamp>-deleted.json` after a delete. |

When Quasar copies a world into a template, it skips the world's `Backup` subfolder. The source must contain valid XML `Sandbox.sbc`, otherwise: "Source directory '<path>' does not contain Sandbox.sbc." or "Source world directory not found: <path>".

Ways to create a template:

- **Predefined worlds** tab: lists the worlds shipped with the installed Dedicated Server (`Content/CustomWorlds`, `Content/QuickStarts` and `Content/Scenarios`, shown as DS Custom Worlds, DS Quick Starts and DS Scenarios). **Use this world** selects one and then offers to create a config profile from it.
- **Custom import** tab in Add Template: enter **Template name** and **Description (optional)**. Choose **Server folder** or **Upload ZIP**, then **Read world**. A folder must be on the Quasar machine; confirm the source is stopped. Continue to review the profile choice, then create the template.
- **Create world template** in a server's menu on the Dashboard: copies the server's current save. The server must be stopped with goal Off ("Stop the server before creating a world template from its current state."). The default name is "<server name> Snapshot <date time>".
- **New Template** in the **Create world save** dialog opens a quick import dialog with the same two tabs (see [Quick import](#quick-import)). The Dashboard setup guide uses the same dialog, titled **Choose Dedicated Server World**.

While the managed runtime is still being prepared, the **Predefined worlds** tab of the quick import dialog (and the Dashboard setup guide) shows the preparation steps: SteamCMD, the Dedicated Server files with their starting worlds, and Magnetar. You can pick a world once the Dedicated Server files are ready; Magnetar only has to be ready when the server starts. If preparation fails, fix the reported problem and click **Retry preparation**.

Discovery runs in the background and uses the runtime-selected Dedicated Server installation as well as configured and managed locations. The chooser checks again automatically when server files become ready. **Where Quasar looked** lists searched folders; unreadable folders show warnings. **Refresh** retries discovery, and **Clear search** removes a filter with no matches. If no worlds are found after preparation, use **Updates > Check Dedicated Server**, then refresh, or choose **Custom import**.

Import progress shows the number of copied files. The source stays unchanged; a canceled or failed copy removes the incomplete template and publishes no template entry.

The **Templates** table lists templates with size, update time, name and description. Row actions:

- **Create config profile from world settings**: reads the template's `Sandbox_config.sbc` and shows how many session settings and mods it found. Creates a profile with those settings and mods, except Online Mode, which stays Public.
- **Clone template**: copies it as "<name> (Copy)".
- **Delete template**: permanently deletes the template and its world files. Servers whose saves were created from it are not affected, because each save is a separate copy.

### Quick import

The quick import dialog adds a **Template config profile** step after you pick the source world. It reads the source's `Sandbox_config.sbc` and offers:

- **Create new config profile from world settings** (enter **Profile name** and **Description**),
- **Import mods into existing config profile** (choose **Config profile**; only mods not already in it are added),
- **Import the world template only**.

### Merging template mods into a profile

In a profile's Mods tab, **Merge from World Template** opens **Merge mods from world template**. Pick a template; the dialog shows how many new mods it would add and how many are already in the profile. Only missing mods are added, at the end of the list. Save the profile afterwards.

## World saves

A server's saves live in its saves path, by default `<quasar-root>/Magnetars/<Server ID>/DedicatedServer/Saves/`. The **World save** field in the server editor lists the folders there. A save is valid when its folder contains `Sandbox.sbc`.

You can also copy any Space Engineers save folder into the saves path by hand and then select it.

### Importing a world directly to a server

Open **Worlds > Import world to server...** and choose **New server** or
**Existing server** in the destination step. **Import world...** in a server
menu or a row on **Worlds > Server worlds** preselects that server. Both paths
require server editing permission. An existing server must be inactive, have
goal Off and have no backup, restore or import in progress.

Choose **Server folder** on the Quasar machine or **Upload ZIP** from your
browser, then **Read world**. On a Windows Quasar host, choose **Drives** in the
folder browser's path row to switch drives. Confirm that folder sources are
stopped or completed snapshots. The ZIP may contain one world at its root or in
an enclosing folder, excluding Backup. Enter a single folder name in **New save
folder name**. The wizard shows progress and **Cancel transfer** while reading
the source.

For an existing server, choose one of these configuration options.

- **Keep current profile**: its settings and mod list apply on the next start,
  replacing imported settings/mods. A missing or unreadable `Sandbox_config.sbc`
  requires this choice if you continue.
- **Create a separate profile using imported world settings and mods**: copies
  the current profile, applies readable source session settings and the source
  mod list, and assigns the new profile to this server. Plugins, access settings,
  aliases and Online Mode stay as they were. Other servers keep their existing
  profile. This requires configuration editing permission. Steam dependency
  autodetection is enabled for the imported mods.

**Import and select save** selects the complete save and leaves the server
stopped. Previous saves stay on disk. Select the old save and profile in the
server editor to return to them.

For a new server, review its name, ID and public UDP port in the final step.
Use an existing profile or, with configuration editing permission, make a
profile from the world's readable settings and mods or from defaults. **Create
server and import** creates the standalone server with the imported save selected
and goal Off. Both destinations leave the source files untouched and use no
world template.

Quasar rejects unsafe ZIP paths, links/junctions, reserved names and duplicate or
case-conflicting paths. Limits are 10 GiB uploaded ZIP, 50 GiB world data and
100,000 entries. Checkpoint XML is bounded to 256 MiB characters and world config
to 16 MiB characters. `Backup` history is skipped; voxel and mod-storage files
are included. Custom saves paths work but cannot use links.

Failed/canceled imports keep the old selection and remove owned staging and
unselected profiles. Starts/backups/restores and conflicting definition changes are
excluded during activation. A process crash can leave unselected private
`.world-import-*` staging or an unselected complete save. Remove leftovers only
when no import is running. Cluster worlds use their cluster deployment flow.

### Creating a world save from a template

In the server editor, click **Create from template** under **World save**. The **Create world save** dialog asks for a **World template** ("Template world files will be copied into a new save folder.") and has **New Template** to import one first. **Create Save**:

- needs a Server ID in the editor first ("Server ID required before creating a world save."),
- copies the template's world files (without `Backup`) into a new folder in the saves path, named after the template (with " 2", " 3" and so on when the name is taken),
- selects the new save in the editor.

The folder is created right away, even if you then cancel the server editor.

## What Quasar writes on every start

Before each launch Quasar prepares the server's files in this order. If the profile has command aliases and the server's Magnetar is too old for them, it stops before step 1 (see [Command aliases](#command-aliases)).

1. Repairs the Steam Workshop cache if needed (see [Servers](Servers.md#workshop-cache-repair)).
2. Writes the profile's `CommandAliases.json` snapshot into the Magnetar app-data folder.
3. Renders `SpaceEngineers-Dedicated.cfg` in the DS app-data folder. It starts from the existing file (or an empty one) and sets: `IgnoreLastSession` false, `ServerPort`, `SteamPort` (game port + 1000), `RemoteApiPort` (game port + 2000), `IP` (`127.0.0.1` when Offline), every World-tab option, block type limits, `GroupID`, `Administrators`, `Reserved`, `Banned` (the profile's bans plus bans made on the server, see [Access lists](#access-lists-admins-reserved-slots-banned-users)), the password hash and salt, `ServerName` and `WorldName`.
4. Writes Magnetar's `Sources/sources.xml` and `Profiles/Current.xml` from the profile's plugin selection and deploys Quasar.Agent into `Local/`.
5. Rewrites the save's `Sandbox_config.sbc`: `SessionName` (the in-game world name), every session setting from the profile, and the `Mods` list in the profile's order. If the save has no `Sandbox_config.sbc`, Quasar skips this step and logs a warning.
6. Writes `Saves/LastSession.sbl` pointing at the selected save.

Because of step 5, world settings or mods changed outside the profile (in-game admin changes, a tool that edits the save) are overwritten at the next start. Make such changes in the profile.

Step 5 runs before the oxygen check, so the profile's **Enable Oxygen** decides whether a world with oxygen blocks may start (see [Servers](Servers.md#launch-failures-that-fault-a-server)).

## Common problems

- **"Profile still assigned to servers. Reassign or clear them first."**: change the **Configuration profile** of every server listed under "Applied to", then delete.
- **Save profile disabled**: an Access list has an entry that is not a 17-digit SteamID64. Fix or remove it.
- **Settings changed but the server still uses the old ones**: restart the server. Profiles apply only at start.
- **Mods disappeared from a world**: the server's profile does not list them. Add them to the profile or use **Merge Into <profile>** in the server editor.
- **Mods tab grayed out**: **Cross Platform** is on. Turn it off to edit mods.
- **A profile is missing from a server's or cluster's profile list**: the list shows only profiles of the matching kind. Turn **Cluster profile** on or off in the profile editor. See [Cluster profiles](#cluster-profiles).
- **Auto-restart or watcher settings are gone from a profile**: it is a cluster profile, which hides settings a cluster does not use.
- **"Workshop API key needed"**: add a Steam Web API key in the Mods tab. Dependency checks, search and **Auto sort dependencies** need it.
- **An admin added to the DS config is gone after restart**: Quasar replaces the admin and reserved lists from the profile on every start. Add the SteamID64 to the profile's Access lists. Bans made on the server are kept.
- **An unbanned player is banned again after restart**: the profile lists the player. Remove the SteamID64 from the profile's **Banned / Blacklisted User IDs**.
- **Players cannot join, profile is Offline**: Offline restricts the server to connections from the same machine. Use Public, Friends or Private.
- **"Selected world save is missing Sandbox.sbc."**: the folder is not a valid save. Create a save from a template or copy a complete save folder.

## Sources
- `Quasar.Client/Configs/QuasarClusterProfileRules.cs`
- `Quasar.Client/Configs/QuasarModDependencyExclusions.cs`
- `Quasar.Client/Configs/ConfigEditor.razor`
- `Quasar.Client/Components/FleetPreparation.razor`
- `Quasar.Client/Configs/QuasarDefaultPlugins.cs`
- `Docs/StateMachines/ConfigProfileChanges.md`
- `Docs/Configuration.md`
- `Docs/QuasarArchitecture.md`
- `Magnetar.Protocol/Runtime/MagnetarPaths.cs`
- `Quasar.Client/Configs/QuasarConfigProfile.cs`
- `Quasar/Models/QuasarWorldTemplate.cs`
- `Quasar/Models/DedicatedServerPathResolver.cs`
- `Quasar/Services/QuasarConfigProfileCatalog.cs`
- `Quasar/Services/QuasarWorkshopModResolver.cs`
- `Quasar/Services/ChildFileWatcher.cs`
- `Quasar.Client/Configs/QuasarConfigMetadata.cs`
- `Quasar.Client/Configs/QuasarConfigDescriptions.cs`
- `Quasar/Services/QuasarWorldTemplateCatalog.cs`
- `Quasar/Services/WorldTemplateImportLocationService.cs`
- `Quasar/Services/WorldSandboxConfigEditor.cs`
- `Quasar/Services/WorldStartupCompatibilityGuard.cs`
- `Quasar/Services/DedicatedServerRuntimePreparer.cs`
- `Quasar/Services/Plugins/QuasarFleetDashboardOperations.Editor.cs`
- `Quasar/Components/Layout/NavMenu.razor`
- `Quasar.Client/Configs/ConfigEditor.razor`
- `Quasar.Client/Configs/ConfigEditor.razor.css`
- `Quasar.Client/Configs/ConfigProfilePendingChangesDialog.razor`
- `Quasar.Client/Components/FleetQuickProfile.razor`
- `Quasar.Client/Components/WorldLibrary.razor`
- `Quasar.Client/Components/WorldImportDialog.razor`
- `Quasar.Client/Components/WorldImportForm.razor`
- `Quasar/Services/Plugins/QuasarWorldDashboardOperations.cs`
- `Quasar.Client/Pages/WorldTemplateFromServerDialog.razor`
- `Quasar.Client/Configs/MergeWorldTemplateModsDialog.razor`
- `Quasar.Client/Components/FleetChooseTemplate.razor`
- `Quasar.Client/Components/FleetServerEditor.razor`
- `Quasar.Agent/OfflineModeNetworkGuard.cs`
- `Quasar/Services/QuasarCommandAliases.cs`
- `Quasar.Client/Configs/CommandAliasesEditor.razor`
- `Quasar.Client/Configs/ConfigProfileReadOnly.razor`
- `Quasar.Agent/CommandAliasConfiguration.cs`
- `Quasar.Agent/AdminPlugin.cs`
- `Quasar/Services/ClusterSetupService.cs`
- `Quasar/Services/ClusterConversionService.cs`
- `Quasar/Services/ClusterUpdatePreparationService.cs`
- `Docs/WorldImport.md`
- `Quasar/Services/WorldSaveFiles.cs`
- `Quasar/Services/ServerWorldImportService.cs`
- `Quasar/Services/ServerWorldImportApi.cs`
- `Quasar/Services/Backup/ServerRestoreCoordinator.cs`
