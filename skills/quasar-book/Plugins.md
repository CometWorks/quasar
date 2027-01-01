# Magnetar server plugins

This page covers the plugins that run inside each managed Dedicated Server (DS): where Quasar gets the plugin catalog, how to pick plugins for a server, how to edit their settings, extra plugin hubs, local dev folders, and the Quasar.Agent plugin that Quasar deploys into every server. Quasar UI plugins, which run inside the Quasar web app, are a different thing; see [UI plugins](UiPlugins.md).

## Server plugins and UI plugins

| | Magnetar server plugins (this page) | Quasar UI plugins |
| --- | --- | --- |
| Runs in | Each DS process, loaded by Magnetar | The Quasar process |
| Catalog | Magnetar Hub, https://github.com/CometWorks/magnetar-hub, plus the plugin hubs you register | Quasar Hub, https://github.com/CometWorks/quasar-hub |
| Where you pick them | **Configs** page, per config profile | **UI Plugins** page, for the whole Quasar install |
| API | Magnetar PluginSdk | `Quasar.Plugin.Abstractions` |

## Where the catalog comes from

Quasar downloads the `main` branch of Magnetar Hub (`CometWorks/magnetar-hub`) as a zip archive from GitHub and reads every `.xml` file under `Plugins/`. Each file with an `<Id>` becomes one catalog entry. Registered [plugin hubs](#plugin-hubs) add their plugins to the same catalog. Quasar reads `Id`, `FriendlyName`, `Author`, `Description`, `Tooltip`, `Runtimes`, `RepoId`, `Commit` and `Hidden` from the manifest.

When Quasar refreshes the catalog:

- 2 seconds after Quasar starts, then every 8 hours.
- When you click **Refresh catalog** in a config profile's **Plugins** tab, and each time you open the **Plugin catalog** panel there.
- Before a server starts, when the profile selects a plugin id that the cached catalog does not have.

Each hub refreshes on its own. Quasar sends the previous ETag, so an unchanged hub is not downloaded again. The catalog is cached in `{Quasar install directory}/Caches/plugin-catalog.json`. The install directory is `~/.local/share/Quasar` for the default Linux user service; on Windows it is the folder the installer was extracted to (see [Configuration](Configuration.md)).

If a hub can't be read, Quasar keeps that hub's cached plugins, marks them "Hub unreachable, cached entry", shows the error in the hub list under **Developer**, and the profile editor shows a **Catalog stale** chip. **Refresh catalog** then warns "Some plugin hubs could not be read, their cached plugins are shown: ...". An empty catalog shows "Plugin catalog empty. Refresh to download the plugin hubs."

## Adding and removing plugins on a server

Plugins belong to a config profile, not to a single server. Every server assigned to the profile gets the same plugin list. See [Config profiles](ConfigProfiles.md) for profiles in general.

1. Open **Configs** in the navigation and select the profile.
2. Open the **Plugins** tab.
3. In **Plugin catalog**, tick **Use** next to each plugin you want. Search matches name, id, author, description and tooltip. Untick to remove, or use the delete button in **Plugins to load**.
4. To add a plugin by id without the catalog, open **Advanced/manual plugin setup**, type the id in **Add custom plugin ID** and click **Add custom**. If no hub or dev folder lists that id, Quasar adds it anyway and warns: "No plugin hub or dev folder lists this plugin yet. Magnetar won't load it, and cluster setup refuses it, until one does." **Plugins to load** marks it "Not listed by any plugin hub".
5. Click **Save profile**.

Quasar writes the plugin list into the server's Magnetar files each time it prepares a server start. A running server picks up plugin changes at its next start or restart.

Use **Show full description** in the catalog to read the plugin's description.
The dialog joins single line breaks, separates paragraphs at blank lines, and
shows lines starting with `- ` as bullets. `http://` and `https://` addresses are
links that open in a new tab.

Editing needs the `CanEditConfigs` permission. Viewers see a read-only summary of the profile, including its plugins. See [Access control](AccessControl.md).

### Default plugins

Every config profile Quasar creates selects the Magnetar Hub server plugins **Bugfixes** and **Performance** with their default settings: **Create profile** on the Configs page and in the server editor, the profile the setup guide or a world template creates from a world, and the profile an existing-server import creates. Guided cluster setup adds the same two to the cluster's copy of its profile (see [Clusters](Clusters.md#bugfixes-and-performance-by-default)).

To turn one off, remove it from **Plugins to load** and click **Save profile**. Quasar records in `profile.json` (`offeredDefaultPlugins`) that it offered them and never adds them to that profile again. Clones and converted profiles keep their source's plugins. Quasar does not add the defaults to existing profiles, so a new server that uses an existing profile runs that profile's plugins.

### Plugins you cannot select

- `dotnet-compat` and `error-reporting` (and the legacy `se-dotnet-compat`) are managed by Magnetar. Selecting them shows "This plugin is managed automatically by Magnetar and cannot be selected manually." Magnetar loads `dotnet-compat`, `error-reporting`, and `linux-compat` on Linux by itself, so they never need to be in a profile.
- Entries marked `Hidden` in their hub show "Hidden in hub" and cannot be ticked: "This plugin is hidden in {hub name} and cannot be selected manually."
- A plugin id that more than one hub lists shows "Listed by more than one hub: ..." and cannot be ticked. See [Plugin hubs](#plugin-hubs).

### Checking that plugins loaded

The server's detail panel on the Dashboard and in expanded server-list rows shows **Plugins** as loaded/selected, for example `3/4`. Quasar compares the profile's plugin list with the plugins the agent reports as loaded. The value turns to the warning color when the numbers differ. Hover over **Plugins** or its count to see the names of selected plugins not reported as loaded. The same description is available to screen readers. If the agent only reports a count, the tooltip says names are unavailable and points to the server logs. A missing plugin is not necessarily a confirmed load error; check the logs for the cause.

## Files Quasar writes for Magnetar

Each server has its own Magnetar app-data folder, by default `{Quasar install directory}/Magnetars/{server unique name}/Magnetar`. Quasar rewrites these files on every server start:

| File | Content |
| --- | --- |
| `Sources/sources.xml` | The Magnetar Hub source, every registered plugin hub (`LocalHub` or `RemoteHub`), per-plugin `RemotePlugin` entries pointing at Magnetar Hub manifests, every registered dev folder as a `LocalPlugin`, and the profile's Workshop mods |
| `Profiles/Current.xml` | Profile named after the config profile: selected hub plugins of any hub under `GitHub`, selected dev folders under `DevFolder`, and Quasar.Agent, UI plugin companions and selected [prebuilt plugins](#prebuilt-plugins) under `Local` |
| `Local/` | `Quasar.Agent.dll`, `Magnetar.Protocol.dll`, `0Harmony.dll`, built companions of enabled UI plugins, and a `{id}/` folder per selected prebuilt plugin |

Quasar uses one GitHub token for its own hub reads and passes the same token to Magnetar in the `PULSAR_GITHUB_TOKEN` environment variable for plugin hub downloads. It takes `QUASAR_GITHUB_TOKEN` from its environment first, then the token saved on the **Updates** page, then `GITHUB_TOKEN`. It never puts the token on the command line for current Magnetar builds. See [Updates](Updates.md).

## Plugin versions and updates

For a standalone server, Quasar does not pin plugin versions. The generated files point Magnetar at the Magnetar Hub manifests on the `main` branch and at each registered hub's branch or folder, and Quasar has no per-plugin update button for standalone servers. A plugin update in a hub reaches a server through Magnetar when the server starts.

Clusters work differently. Staging a cluster profile freezes the exact plugin builds and source commits, Quasar watches each plugin's hub for new commits, and you queue and apply plugin updates from **Maintenance** on the cluster page. See [Clusters](Clusters.md#mods-and-content-updates).

## Plugin configuration

The **Plugins** page (navigation **Plugins**, title "Plugin configuration") edits the settings of plugins that expose a configuration to Quasar, on running and [stopped](#editing-a-stopped-server) servers.

1. Pick the server in **Server**. Connected standalone servers that report at least one configurable plugin are listed, other standalone servers as "<name> (stopped)" or "<name> (not connected)", and each deployed cluster once, as "<name> (cluster)". With none, the page shows "No server or deployed cluster is exposing editable plugin configuration."
2. Expand a plugin. Quasar renders an editor from the plugin's own schema (tabs, sections, fields, lists, dictionaries), with padding below each expansion header, padded sections, and space between fields and tab content. Values that have no dedicated field type are edited as raw JSON text.
3. Click the apply button to save your edits together. For example, you can change a Block Limits rule's numeric **Limit** and add block types to its **BlockList** before applying. **Reset defaults** fills in the plugin's default values; you still have to apply them.

Some text fields and text lists have a search box below them, such as "Search and add to BlockList". The plugin marked them with PluginSdk's `[Lookup]`. Type a few letters and the running server lists matching values, such as block definitions from the game and its loaded mods. The search shows the first 50 matches. Click a match to add it to the list, or to set the field. Values already in the field show as added. You can still type a value by hand. For a cluster, a connected node answers the search, so the cluster must be running; with no node connected the box says so. "Search unavailable: ..." means the server could not answer, for example because its Magnetar predates config lookups or the plugin has not registered the source yet.

Quasar sends the new values to the server through the agent and the plugin applies them on the game thread. The success message ("Applied configuration to ...") means the plugin accepted them. If it refused, the message names the reason and the server console has the details. A busy server, or one still loading its world, can take longer than Quasar waits (20 seconds). Then the message says "The server has not confirmed the settings yet"; the server still applies them when it gets to them.

### Editing a stopped server

A standalone server that has run before can be edited while it is stopped, also after a crash. Pick it in **Server**. Quasar shows the settings of its last run and when it recorded them. **Save for next start** keeps the options you changed, and Quasar applies them right after the next start. A server that never ran shows "Start this server once to edit its plugin settings while it is stopped."

- The page lists the changed options of each plugin until they are applied. **Discard changes** drops them. Setting an option back to its old value removes it from the list too.
- Only options you changed are applied. All others keep the value the server has at that time. A list, dictionary or group of fields counts as one option.
- If someone changed the same option on the server meanwhile, your edit wins. The page then shows the replaced value to users who may edit configuration.
- The plugin gets the settings after the world has loaded. If a setting is only read while the server starts, restart once more.
- An option the plugin no longer has, or has with another type, is skipped and named on the page. If the plugin refuses the settings, they stay saved and the next start tries again. If the plugin does not load, they wait.
- If the connection broke before the server could confirm, and the option has changed on the server since, Quasar keeps the server's value and says so.
- If someone else saved the same plugin after you opened it, your save is refused: "These settings changed since you opened them." Click **Reload and drop my changes** and edit again.
- The search boxes need a running server; you can type values by hand. Configurations the plugin keeps private, and command aliases, are not listed here. Aliases belong to the [config profile](ConfigProfiles.md#command-aliases).
- Restoring a **server** backup discards saved changes, a world restore keeps them. Conversion to a cluster is refused until they are applied or discarded. Deleting the server deletes them.

The saved changes are in `{Quasar install directory}/PluginConfigSnapshots/Edits/`, readable by the Quasar user only on Linux. Quasar backups do not contain them.

Who may see and edit configuration:

- Any user with `CanView` can open the **Plugins** page and see the plugin list and logs.
- Configuration values need `CanEditConfigs`, because plugin settings may contain credentials. Others see "Configuration values require editor access because they may contain credentials."
- A cluster is configured once for all its nodes, so its nodes are not listed one by one. Selecting the cluster edits the plugins in its saved preparation: **Save and stage update** stages a pending update for every node, applied from **Maintenance** on the cluster page during full downtime. The header shows how many nodes are connected; editing works with none connected. Editing needs the `ClusterManage` permission; others see "Cluster plugin configuration requires cluster management access because it may contain credentials." The raw configuration document is never shown. The built-in networking plugin is called **Cluster networking**. See [Clusters](Clusters.md#plugin-settings).

### Configuration snapshots

Each time a standalone server's agent reports its plugin configuration, Quasar stores the last known copy in `{Quasar install directory}/PluginConfigSnapshots/`, one JSON file per server, named by a hash of the server name. On Linux the folder and files are readable by the Quasar user only. Quasar uses these snapshots when converting a standalone server into a cluster; and for [editing a stopped server](#editing-a-stopped-server). They are not live state and stay after the server stops. Deleting the server in Quasar deletes its snapshot. While a server starts, or when a selected plugin fails to load, Quasar keeps what it recorded about the missing plugins. See [Clusters](Clusters.md).

## Plugin logs

The **Plugin logs** section on the **Plugins** page shows structured log lines that plugins write through the PluginSdk logger on managed servers. Filters: **Server**, **Plugin**, **Level**, **Range** (last 1h, 24h, 7d or all), **Limit** and **Filter text**.

- Quasar keeps the newest 10,000 entries per server in memory. They are gone after a Quasar restart.
- While Quasar is unreachable, the agent buffers up to 10,000 lines and sends them after it reconnects.
- The agent also writes these lines into the server's Magnetar log (`info_*.log` in the server's Magnetar folder, `info.current` points at the active file), with the time in the server machine's local time zone like the rest of that log.
- Lines from Magnetar itself are not shown in this panel. The [Logs page](Monitoring.md#logs) has them.

Plugin logs and chat can contain player or server information, so think before sharing screenshots.

## Plugin hubs

A plugin hub is a list of plugin manifests: a GitHub repository and branch, or a local folder. Magnetar Hub is always used. Register another hub to select plugins that aren't in Magnetar Hub, such as a private plugin, a world's own plugin or an unpublished fork, on regular servers and clusters.

### Registering a hub

1. Open **Configs** and expand **Developer** at the bottom of the profile editor.
2. Under **Plugin hubs**, enter the **GitHub repository (owner/name)**, the **Branch** (default `main`) and an optional **Hub name**, then click **Add GitHub hub**. For a local hub, click **Add local hub folder...** and pick a folder on the Quasar machine. On Windows, click **Up** at a drive root to switch drives.
3. Quasar reads the hub right away and reports "Hub added with N plugins.", or "Hub added, but it could not be read: ..." when it can't reach it.
4. The hub's plugins appear in every profile's **Plugin catalog**, marked "Hub: {hub name}". Tick them like Magnetar Hub plugins.

Rules and errors:

- Each manifest needs an `<Id>`, plus `RepoId` and `Commit`, like a Magnetar Hub manifest. Quasar and Magnetar read every `.xml` manifest in the hub, in subfolders too.
- A private repository needs a GitHub token with read access, saved on the **Updates** page or set in `QUASAR_GITHUB_TOKEN`. Without one, the download fails with "Repository or branch not found. A private repository needs a GitHub token with read access in Updates.". See [Updates](Updates.md).
- A repository can be registered once, whatever the branch: "This repository is already a registered hub. Magnetar reads one branch per repository." Magnetar Hub itself can't be added, and hub names must be unique.
- A local hub folder must be an absolute path that exists.

Hubs are global to the Quasar install and stored in `{Quasar install directory}/plugin-hubs.json`. Every server's `sources.xml` lists every hub, but Magnetar loads only the plugins its profile selects. Adding and removing hubs needs `CanEditConfigs`.

### Two hubs with the same plugin id

Magnetar would load the plugin from whichever hub it reads first, so Quasar refuses to choose. The catalog entry shows "Listed by more than one hub: Magnetar Hub, {hub}", it can't be selected, and a server whose profile already selects it fails to start with "More than one plugin hub lists {id} ({hubs}). Remove the plugin from all but one hub, or remove a hub, then try again." The same applies to the compatibility plugins Magnetar loads by itself, such as `linux-compat`, even though no profile selects them. A dev folder with the same id is not a conflict; it overrides the hub plugin.

### Removing a hub

Click the delete button next to the hub. The confirmation names the config profiles that use plugins only that hub lists. After removal, regular servers start without those plugins (Quasar logs "Server {name} selects plugins that no plugin hub or dev folder lists"), and cluster setup and profile staging stop with "No plugin hub or dev folder lists the selected plugins ...". Remove the plugins from the profiles, or register a hub that lists them.

## Dev folders

A dev folder registers a local plugin source checkout so it shows up in the plugin catalog like a hub plugin. It is meant for plugin development.

### Registering a dev folder

1. Open **Configs** and expand **Developer** at the bottom of the profile editor.
2. Click **Add dev folder...** and pick the plugin's manifest XML on the Quasar machine. Type a folder in **Path** and press **Enter** or click **Go** to open it. On Windows, click **Up** at a drive root or submit a blank **Path** to list drives.
3. Quasar checks the file exists and is valid XML, then adds the folder. Errors: "Plugin manifest not found: {path}" or "Plugin manifest could not be parsed: {path} (...)".

The dev folder is the folder Magnetar compiles from: the nearest folder, from the manifest's own up to its git repository root, that holds every `<SourceDirectories>` entry of the manifest. A manifest in a subfolder of its repository, such as linux-compat's `ServerPlugin/ServerPlugin.xml` with `Shared` and `ServerPlugin` sources, registers the repository root, and the **Manifest** column shows the path relative to it. Asset paths in the manifest are relative to the same folder.
4. In the profile's **Plugins** tab, tick the dev folder entry in **Plugin catalog** (marked "Local dev folder") and save the profile.

Dev folders are global to the Quasar install and stored in `{Quasar install directory}/dev-folders.json`. Quasar lists every registered dev folder as a plugin source for every server, but Magnetar loads it only on servers whose profile selects it. Removing a dev folder needs `CanEditConfigs` and asks for confirmation.

### Plugin id

Quasar identifies a dev folder by the `<Id>` in its manifest, or by the folder name when the manifest has no `<Id>`. Magnetar uses the same id. Quasar re-reads the manifest id each time it loads the dev folder list, and maps profile selections saved by older Quasar releases (which used the folder name) to the manifest id.

When a dev folder has the same id as a hub plugin, the dev folder replaces the hub entry in the catalog, and servers load the dev folder build instead of the hub plugin.

### Build behavior

- For regular servers, Magnetar compiles the plugin from the folder when the server starts. The **Debug build** checkbox next to a selected dev folder in **Plugins to load** chooses a debug or release build. New dev folders default to debug.
- For clusters, Quasar builds each selected dev folder once, at cluster setup and whenever the profile is staged, always as a release build. The folder's git repository must have no uncommitted or untracked changes, the manifest needs a `RepoId`, and the cluster records the HEAD commit. Nodes keep running that build until the next staging, and the cluster content monitor never reports new dev folder commits. See [Clusters](Clusters.md).

### Dev overrides of hub plugins

A dev folder whose id a plugin hub lists too is a dev override: wherever that id loads, servers and clusters build the dev folder instead of the hub's pinned commit. The **Developer** list marks such a folder with a **Dev override** chip; its tooltip names the hub pin it replaces. Use it to run a branch build of a hub plugin on a test server or test cluster without changing the hub, which is a release.

- An ordinary plugin is replaced in every profile that selects its id.
- A core plugin that Magnetar loads by itself (`linux-compat`, `dotnet-compat`, `error-reporting`) is replaced on every server start and every cluster staging of this Quasar install, whatever the profile selects. Quasar logs "Server {name} loads dev overrides of Magnetar core plugins instead of their hub builds: ..." at each start. Cluster staging builds it as a Release build.
- Cluster setup and staging show "dev overrides, not the hub pins: {id} {commit} from {folder}" in their progress and log it as a warning. The cluster's content panel notes "Dev override: ..." for the plugin and offers no hub update for it. The note is not a failed check, so it doesn't change the daily restart's result.
- Dev folders belong to the whole Quasar install, not to one cluster. To test on one cluster only, run that cluster from its own Quasar install.

Native assets. Magnetar compiles the C# sources of a dev folder and resolves the manifest's `<Asset Path="...">` entries relative to the dev folder, so native libraries come from those paths. For linux-compat they are `../../linux-dependencies/dist/se1-dependencies.tar.gz` and `../../linux-native-wrappers/build`, outside the checkout. To run a branch build with the same native libraries as the hub pin, put the hub's pinned downloads there with `scripts/dev-override-assets.py` from the Quasar source:

```
python3 scripts/dev-override-assets.py ~/overrides/se1/linux-compat ServerPlugin/ServerPlugin.xml \
    https://raw.githubusercontent.com/CometWorks/magnetar-hub/main/Plugins/LinuxCompat.xml
```

It downloads each `<Asset Url="..." Sha256="...">` of the hub manifest, refuses a SHA-256 mismatch, and puts it at the dev manifest's path for the asset of the same name (extracted when that path is a folder). It refuses paths inside the checkout, because a cluster stages only a clean dev folder, and keeps existing files unless you pass `--force`. To test native changes instead, build them at those paths.

Running a branch build of linux-compat on a test cluster:

1. Clone the plugin repository at the commit to test, for example `git clone https://github.com/CometWorks/linux-compat ~/overrides/se1/linux-compat` and `git -C ~/overrides/se1/linux-compat checkout testing`. Keep the checkout clean.
2. Place the native assets with `scripts/dev-override-assets.py` as above.
3. **Configs → Developer → Add dev folder...**, pick `~/overrides/se1/linux-compat/ServerPlugin/ServerPlugin.xml`. The row shows the repository root, the manifest `ServerPlugin/ServerPlugin.xml` and the **Dev override** chip.
4. Stage the cluster's profile (**Stage profile changes**, or **Stage latest release**). The progress names the override with its commit.
5. Apply the pending update from **Maintenance** (full downtime).

To drop the override, remove the dev folder (one click in the **Developer** list), then stage and apply again. The next staging pins the hub build.

## Prebuilt plugins

A prebuilt plugin is a built DLL you give to Quasar directly, for a plugin whose source is private or that Magnetar doesn't build from source. There is no UI for it yet: list its folder in `{Quasar install directory}/prebuilt-plugins.json` with the SHA-256 of every file in it, for example `[{ "folder": "/srv/quasar-plugins/example", "files": { "example.dll": "<sha256>", "example.xml": "<sha256>" } }]`. Paths in `files` are relative to the folder and use `/`; hashes are 64 lowercase hexadecimal characters. This prints an entry for a folder: `python3 -c 'import hashlib,json,os,sys; d=sys.argv[1]; print(json.dumps({"folder": d, "files": {os.path.relpath(os.path.join(r, f), d).replace(os.sep, "/"): hashlib.sha256(open(os.path.join(r, f), "rb").read()).hexdigest() for r, _, fs in os.walk(d) for f in fs}}, indent=2))' /srv/quasar-plugins/example`. Quasar reads the file each time it lists the catalog or starts a server, so no restart is needed.

The folder path must be absolute, and the folder is named after the plugin id: letters, digits, `_`, `.` and `-`, starting and ending with a letter or digit, not ending in `.dll`, not a Windows device name such as `CON` or `NUL`, and not the id of a Magnetar core plugin, the Quasar Agent, or a plugin a cluster supplies itself (`direct-transport`, `cluster-node`, `cluster-wa`, Concealment). The folder holds `example.dll`, the files it needs, and an `example.xml` manifest: a `GitHubPlugin` `PluginData` with `<Id>example</Id>` and `<AssemblySha256>`, the DLL's SHA-256 as listed in `files`, and no `RepoId` or `Commit`. It must not hold a `plugin.dll`, a subfolder plugin such as `lib/lib.dll`, a `source-metadata.xml`, or a symbolic link: Magnetar would load or export those in place of the plugin.

- If the file can't be read or any entry breaks these rules, the catalog lists no prebuilt plugin, Quasar logs the error, and every server fails to start with "Prebuilt plugin entry ..." or "Prebuilt plugin list ... can't be read" until you fix or remove the file.
- The plugin appears in every profile's **Plugin catalog**, marked "Hub: prebuilt-plugins.json" and described as "Prebuilt plugin: {folder}" unless its manifest has a description. Tick it like a hub plugin.
- At each start of a server whose profile selects it, Quasar checks that the folder holds exactly the listed files, copies them to the server's Magnetar `Local/example/`, checks every copy's SHA-256, and adds `example` to the profile's `Local` list. The log shows "Staged prebuilt plugin example from {folder}: {n} files, example.dll SHA-256 {hash}."
- The server fails to start with "Prebuilt plugin example doesn't match its file list ..." when files are missing or unlisted, "... has a file {path} with SHA-256 ..." when a file changed, and "... needs a manifest that pins its assembly in one AssemblySha256 ..." when the manifest has no pin, another pin, an uppercase pin, a misspelt pin, or a `RepoId` or `Commit`. After replacing the DLL, update its hash in the list and in the manifest.
- Quasar records what it staged in `prebuilt-plugins-staged.json` in the server's Magnetar folder and removes the copy of a plugin the profile no longer selects, also after you remove it from the list. If that record is damaged, the server fails to start until you delete the `Local/` folders it names and the record.
- An id that a plugin hub also lists is a conflict, handled like [two hubs with the same plugin id](#two-hubs-with-the-same-plugin-id). A dev folder with the same id overrides the prebuilt plugin.
- The list's hashes cover every file when Quasar stages them; on a regular server nothing checks the copies again. Magnetar's `AssemblySha256` covers only `example.dll`. A cluster export must ship exactly the listed files with the listed hashes, apart from the manifest and `source-metadata.xml` that Magnetar writes.
- Listing a plugin trusts its code on the Quasar machine too: cluster setup and staging load it there to read its configuration types.
- The Quasar config backup includes `prebuilt-plugins.json`, not the plugin folders. Server backups leave out the staged copies: the next start copies them from the listed folders again.
- Clusters freeze it like other plugins; see [Clusters](Clusters.md#plugins-on-clusters).

## Quasar.Agent

Quasar.Agent is a Magnetar plugin (`Quasar.Agent.dll`) that Quasar installs into every managed server. It connects back to Quasar, reports telemetry and runs commands sent from the web UI.

### How Quasar deploys it

On every server start Quasar copies `Quasar.Agent.dll` and `Magnetar.Protocol.dll` from the `Agent` folder of the Quasar install into the server's Magnetar `Local` folder, together with the matching `0Harmony.dll` (.NET 10 or .NET Framework 4.8 build). It only copies a file when its SHA-256 hash differs, and adds `Quasar.Agent.dll` to the `Local` list of `Profiles/Current.xml`. You never select the agent in a profile.

If the `Agent` folder is missing, Quasar logs "Quasar.Agent.dll could not be located on disk; the agent plugin will not be deployed." and the server runs without telemetry or remote commands. A missing `0Harmony.dll` only disables profiler telemetry.

### What it does

The agent connects to Quasar's `/ws/agent` WebSocket. It finds Quasar through `QUASAR_BASE_URL` (Quasar sets it when launching the server), `QUASAR_PUBLIC_BASE_URL`, `MAGNETAR_WEB_BASE_URL`, or the `service-manifest.json` in the Quasar install directory, and checks `/api/health` before connecting.

Quasar accepts the connection only with an agent token in the `X-Quasar-Agent-Token` header. The agent reads it from `QUASAR_AGENT_TOKEN`. For a standalone server, Quasar derives the token from the server's unique name and a key it keeps in `cluster-credentials.json` in the Quasar install directory, and sets it when it launches the server. For a cluster node, the Host executor derives the token from its enrollment credential (see [Cluster hosts](ClusterHosts.md)). The first message on the socket has to be the agent's Hello, and its server name, or its Host, cluster, slot, node, role and launch attempt for a cluster node, has to match the token. A cluster Host is accepted only while it belongs to that cluster's active deployment, and live telemetry must come from the Host the Gateway assigned to the node. Quasar also refuses a second connection for a server whose agent is still connected and sent data in the last 30 seconds. A server that Quasar did not launch has no token, so its agent can't connect.

Messages in both directions must be text WebSocket messages of at most 64 MiB across all fragments; the first Hello may be at most 64 KiB. The agent closes the connection on a binary, mixed-type, or oversized message and reconnects normally. When a command reply, such as a large companion response, would go over the limit, the agent sends a failed result instead ("Agent command response is too large ...") and keeps the connection.

Every 2 seconds it sends:

- a server snapshot: metrics, players, recent chat, deaths, chat commands, loaded and declared plugins, profiler samples and plugin statistics
- the plugin configuration snapshot, when it changed since the last one
- buffered plugin log lines

A cluster node that owns no partitions (a hot spare, or a node still starting) leaves profiler samples and plugin statistics out of its snapshots, and Quasar records no analytics for it.

It runs commands from Quasar: refresh, send chat, whisper and faction chat, run a chat command (a `!` line typed on the **Chat** page), save world, stop server, kick, ban, unban, promote, demote, set promote level, clear kick cooldown, list and delete entities, change profiler mode, apply plugin configuration, and companion requests from UI plugins. Cluster nodes reject the agent-local save and stop commands.

Commands that touch the game run once per game tick from the agent's own queue, several in the same tick, with save and stop always first. Other commands share about 2 ms of each tick and run in the order they arrived. A command Quasar has stopped waiting for, for example after a long save or a physics stall, is dropped instead of running late; save and stop never are. When commands had to wait 5 seconds or more, the server console shows "[Quasar.Agent] The game thread was busy: N Quasar command(s) waited up to S s to run.", at most once a minute. Commands still queued when the connection to Quasar drops are dropped too; Quasar sends a stop again when the agent reconnects.

Plugin statistics appear on **Analytics**; players, chat and entities on their own pages. See [Monitoring](Monitoring.md).

Player death reporting uses the session's native player-death event and per-character fallback callbacks. It filters out bots and wildlife and suppresses duplicate reports. Subscriptions follow the current session and are removed when the session changes or the plugin unloads. The agent does not attach to the global `MyVisualScriptLogicProvider.PlayerDied` delegate, avoiding BuildInfo's warning about the agent's callback. Restart the game server after updating Quasar to load this agent change. See [BuildInfo reports a leaked PlayerDied callback](Troubleshooting.md#buildinfo-reports-a-leaked-playerdied-callback).

### In-game commands

On standalone servers the agent registers three chat commands:

| Command | Effect |
| --- | --- |
| `!stop` | Saves the world and shuts the server down. Quasar sets the server's goal state to Off, so it stays stopped. |
| `!restart [seconds]` | Saves and restarts after the delay (default 10, 0 to 3600), with countdown announcements. Quasar keeps the goal state On. "Restart already scheduled." if one is pending. |
| `!quit` | Quits immediately without saving. |

On standalone servers and cluster nodes it also registers `!authorize` and the UI plugins' player commands, such as `!ask <question>`, for every player; see [Servers](Servers.md#in-game-commands-from-quasaragent).

The agent also takes over the stops and restarts that other plugins request through PluginSdk `ServerControl`, such as `!ess restart` and `!ess stop`, so Quasar restarts the server or keeps it off instead of counting a crash. See [Servers](Servers.md#stops-and-restarts-requested-by-plugins).

### When Quasar is unreachable

The agent keeps the server running and retries the connection. It keeps the chart metrics of the last 30 minutes (one sample every 2 seconds) and sends them with its first snapshot after it reconnects, so the charts have no hole for the time Quasar was restarting or updating. If it had connected at least once and Quasar stays unreachable for the offline window, the agent saves the world and stops the server. Cluster nodes never stop on their own.

| Setting (`Quasar` section of appsettings.json) | Environment variable | Default |
| --- | --- | --- |
| `AgentOfflineShutdownSeconds` | `QUASAR_AGENT_OFFLINE_SHUTDOWN_SECONDS` | `3600` (0 or less stops promptly) |
| `AgentReconnectIntervalSeconds` | `QUASAR_AGENT_RECONNECT_INTERVAL_SECONDS` | `10` |
| `AgentReconnectJitterSeconds` | `QUASAR_AGENT_RECONNECT_JITTER_SECONDS` | `3` |
| `AgentProfilerMode` | `QUASAR_AGENT_PROFILER_MODE` | `SafeContinuous` (also `Off`, `DeepContinuous`) |

Quasar passes these to each server at launch, so changes apply at the next server start. The profiler mode can also be set per server on **Analytics**, which overrides the default. See [Configuration](Configuration.md) and [Monitoring](Monitoring.md).

## Making a server plugin work with Quasar

Quasar integrates with plugins through Magnetar's PluginSdk. The code under `Quasar/Services/PluginSdk` is Quasar's receiving side; it is not a separate SDK.

- **Configuration editor.** A plugin whose public `PluginConfig` property uses PluginSdk config options appears on the **Plugins** page with an editor built from its schema. A `string` or `List<string>` marked `[Lookup("source")]` gets a search box. The agent answers it from the handler the plugin registered with `ConfigLookups.Register`, so the plugin needs no companion handler. A plugin can also implement `IQuasarConfigProvider` from `Magnetar.Protocol` and exchange the config as JSON. Configs the SDK tracks but the plugin does not expose through a public property are read-only: "SDK-tracked configuration is read-only here. Edit its plugin-owned settings directly, or prepare cluster configuration."
- **Logs.** Quasar sets `QUASAR_AGENT` for every managed server, which makes the PluginSdk logger send structured lines to the **Plugin logs** panel.
- **Statistics.** Statistics published through PluginSdk `PluginStats` are forwarded by the agent and charted on **Analytics**. Quasar also stores them per row label (for example per player), per server or per whole cluster, and charts that history on **Plugin statistics history**; see [Monitoring](Monitoring.md#plugin-statistics-history).
- **UI plugin companions.** A server plugin that implements `IQuasarCompanionRequestHandler` can answer requests from a Quasar UI plugin. See [UI plugins](UiPlugins.md#companion-data-channel).

## Registering a new plugin

Quasar's shared catalog is Magnetar Hub. To make a plugin selectable for everyone, open a pull request to https://github.com/CometWorks/magnetar-hub that adds an XML manifest under `Plugins/`. After it is merged, Quasar sees it at the next catalog refresh, or immediately after **Refresh catalog**. Until then you can test the plugin locally through a dev folder, or serve it from your own [plugin hub](#plugin-hubs).

## Common problems

- **A selected plugin does not load.** The server panel shows fewer loaded than selected plugins. Check the server's Magnetar log (`info_*.log` in `Magnetars/{server}/Magnetar`) for build or load errors, then the **Plugin logs** panel. Quasar itself does not compile hub plugins; Magnetar does.
- **"Plugin catalog empty. Refresh to download the plugin hubs."** Quasar has not downloaded the hubs yet or cannot reach GitHub. Click **Refresh catalog** and check the hub list under **Developer** and Quasar's log for "Failed to refresh plugin hub".
- **"The plugin hubs currently expose only hidden or automatic plugins. They are not selectable manually."** Every catalog entry is hidden or a Magnetar core plugin.
- **A server fails to start with "More than one plugin hub lists ..."** Two hubs list the same plugin id. Remove the manifest from one hub, or remove one hub.
- **A hub shows an error in the hub list.** GitHub is unreachable, the repository or branch is wrong, the repository is private and the token can't read it, or the local folder is missing. Its cached plugins stay selectable.
- **"Dev folder already registered."** The same folder and manifest file are already in the list.
- **A server on the Plugins page shows no plugins.** "Start this server once ..." means Quasar has no recorded configuration, because the server has not run since it was added or none of its plugins exposes one. "The server is running but has not connected to Quasar yet" goes away once its agent connects.
- **Settings saved for a stopped server were not applied.** The notice on the **Plugins** page gives the reason. "Waiting for the plugin to load" means the plugin is missing in this run; check the server's Magnetar log.
- **"Search unavailable: This server's Magnetar does not support config lookups yet."** Update Magnetar on the server. **"No node of this cluster is connected."** Start the cluster; its settings can still be typed by hand. **"... has no lookup handler for '...'"** means the plugin has not registered that source, often because the world is still loading.
- **"Fix the invalid JSON values before applying."** A raw JSON field in the config editor does not parse.
- **"Could not reach the server: ..."** The agent connection changed or dropped while applying; reopen the page and try again.
- **Plugin settings changed in the editor have no effect.** Some plugins read a setting only while the server starts; restart the server. If the plugin refuses the values, the page says so and the agent writes "Failed applying plugin config to '...'" to the server's console output. Servers started by a Quasar without this check report success once the values are delivered, until their next restart.
- **Cluster staging fails with "Plugin configs fail the nodes' canonical config check".** A plugin computes a config default or schema differently on a node than in Quasar, often from the node's environment. The lines below the message name the nodes, the config type and the differing fields. The plugin needs a fix; see [Clusters](Clusters.md#plugin-settings).
- **A dev folder plugin builds on a server but cluster staging fails.** Commit or remove local changes in the dev folder's repository and add a `RepoId` to its manifest.

Agent/control traffic additionally requires explicit socket peer and Host restrictions and rejects any Origin header. Cluster node tokens bind Host, cluster, slot and node. Follow the [DIS-0042 save, Host update and cluster re-pin instructions](https://github.com/CometWorks/quasar/blob/main/Docs/SecurityUpgradeDIS0042.md) when upgrading older agents.

## Profile command aliases

Admins can add per-profile shortcuts such as `!grids list` to `!ess grids list`
in **Configs > Command aliases**. Aliases retain the player's permissions. Save
and restart the standalone server, or stage and apply the cluster profile.
See [Command aliases](ConfigProfiles.md#command-aliases) for matching rules,
collisions, limits and the required Magnetar version.

## Sources
- `Quasar.Client/Components/ConfigLookupSearch.razor`
- `Quasar.Client/Clusters/ClusterPluginEditor.razor`
- `Magnetar.Protocol/Model/ConfigLookupRequest.cs`
- `Docs/SecurityUpgradeDIS0042.md`
- `Quasar.Client/Configs/QuasarDefaultPlugins.cs`
- `Quasar/Services/ExistingServerImportService.cs`
- `README.md`
- `Docs/ClusterPlugins.md`
- `Docs/BuildingAndDevelopment.md`
- `Docs/Configuration.md`
- `Docs/QuickStart.md`
- `Docs/WindowsDeploymentAndUpdates.md`
- `Quasar/Services/QuasarPluginCatalogService.cs`
- `Quasar/Services/QuasarPrebuiltPlugin.cs`
- `Quasar/Services/PluginCatalogRefreshService.cs`
- `Quasar/Services/PluginManifestReader.cs`
- `Quasar/Services/QuasarDevFolderCatalog.cs`
- `Quasar/Services/QuasarPluginHubCatalog.cs`
- `Quasar/Services/QuasarConfigProfileCatalog.cs`
- `Quasar/Services/DedicatedServerRuntimePreparer.cs`
- `Quasar/Services/DedicatedServerSupervisor.cs`
- `Quasar/Services/WebServiceOptions.cs`
- `Quasar/Services/AgentSocketHandler.cs`
- `Quasar/Services/AgentSocketAuthenticator.cs`
- `Quasar/Services/ClusterSetupService.cs`
- `Quasar/Services/PluginSdk/PluginConfigService.cs`
- `Quasar.Client/Fleet/PluginConfigDtos.cs`
- `Quasar/Services/PluginSdk/PluginLogStream.cs`
- `Quasar.Client/Configs/QuasarConfigProfile.cs`
- `Quasar/Models/DedicatedServerPathResolver.cs`
- `Quasar.Client/Components/ServerPluginSettings.razor`
- `Quasar.Client/Configs/ConfigEditor.razor`
- `Quasar.Client/UiPlugins/PluginCatalogDescriptionDialog.razor`
- `Quasar.Client/Configs/FolderPickerDialog.razor`
- `Quasar.Client/Configs/PluginManifestPickerDialog.razor`
- `Quasar/Services/FileBrowserService.cs`
- `Quasar.Client/Components/SchemaConfigEditor.razor`
- `Quasar/wwwroot/quasar-ui.css`
- `Quasar.Client/Components/LivePluginLogs.razor`
- `Quasar.Client/Components/FleetLiveDetails.razor`
- `Quasar.Client/Components/AnalyticsView.razor`
- `Quasar.Client/Clusters/ClusterPluginEditor.razor`
- `Quasar/Services/Plugins/QuasarLivePluginDashboardOperations.cs`
- `Quasar/Components/Layout/NavMenu.razor`
- `Quasar.Agent/AdminPlugin.cs`
- `Quasar.Agent/AgentConnection.cs`
- `Quasar.Agent/AgentOptions.cs`
- `Quasar.Agent/GameBridge.cs`
- `Quasar.Agent/MetricsBacklog.cs`
- `Quasar.Agent/GameThreadCommandQueue.cs`
- `Quasar.Agent/PluginLogOutbox.cs`
- `Quasar.Agent/StopCommand.cs`
- `Quasar.Agent/WebServiceLocator.cs`
- `Magnetar.Protocol/Bridge/IQuasarConfigProvider.cs`
- `Magnetar.Protocol/Bridge/IQuasarCompanionRequestHandler.cs`
- `Magnetar.Protocol/Runtime/MagnetarPaths.cs`
- `Magnetar.Protocol/Transport/ServerCommandType.cs`
- `Quasar.Tests/CorePluginManifestTests.cs`
- `Quasar.Tests/DevFolderRuntimePreparationTests.cs`
- `Quasar.Tests/PluginHubTests.cs`
- `Quasar.Tests/PluginConfigSnapshotPersistenceTests.cs`
- `Quasar.Tests/PluginLoadTooltipTests.cs`
- `Quasar/Services/QuasarCommandAliases.cs`
- `Quasar.Agent/CommandAliasConfiguration.cs`
- `Quasar.Agent/SupervisedLifecycle.cs`
- `Quasar/Services/GitHubUpdateCredentialsCatalog.cs`
- `Magnetar.Protocol/Transport/AgentMessageLimits.cs`
- `Quasar.Agent/PlayerCommands.cs`

- `Docs/PlayerAuthentication.md`
