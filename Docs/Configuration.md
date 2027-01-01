# Quasar Configuration

This document covers the runtime settings most operators need to change: the web
UI **listening host and port**, and the **browser auto-open** behavior on start.

Other settings (auth, updates, analytics, logging, managed runtime) live in the
same `appsettings.json` under the `Quasar` section; the update settings are
documented in [Windows](WindowsDeploymentAndUpdates.md) and
[Linux](LinuxDeploymentAndUpdates.md) deployment guides.

All .NET configuration keys can also use environment variables with `__` as the
section separator, such as `QUASAR__AUTH__ENABLED=false`. Quasar's shorter
`QUASAR_*` deployment overrides take precedence where documented. Docker users
should also see [Docker Deployment](Docker.md).

## Player authentication

Configure **Access** for player linking, whitelist, promotions and priority joining.
Players run `/authorize` in Discord and authenticate through the shared
`auth.se-servers.net` service. Quasar's bot checks membership and roles. The panel
can stay private. Private `player-access.json` stores policies and server authorizations. See [Player authentication](PlayerAuthentication.md), including
migration from the removed code-based linking flow.

## Dashboard mode

`control-mode.json` in the Quasar directory holds the installation-wide dashboard
mode: `mode` (`simple` or `advanced`), and for Simple mode `targetKind` (`server`
or `cluster`) and `targetId`. Without the file, an installation with servers uses
Advanced mode and a new one asks. With exactly one server or cluster and no file,
the Dashboard offers Simple mode; either answer writes the file. The mode only selects what the dashboard shows;
it is not an access control. The SDK operations are `control-mode.read` and
`control-mode.save`. See the [handbook page](../skills/quasar-book/DashboardMode.md).

## Command aliases per configuration profile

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

## Managed runtime startup check

When Quasar starts, it immediately checks the managed SteamCMD install and the
managed Space Engineers Dedicated Server install. Missing installs are downloaded
in the background and the Dashboard shows a Managed Runtime panel with live
status for both until both are ready. Managed Magnetar server launches are
blocked until those prerequisites are ready; on Linux this also prepares
SteamCMD's `linux64` native runtime directory so Quasar can pass it through
`LD_LIBRARY_PATH`. The Dedicated Server download is attempted up to three times
before it is marked failed; the Dashboard then shows a retry button on the
Dedicated Server row. `quasar.log` gets the exit code and SteamCMD's output for each
failed attempt. Runs of progress lines are reduced to their first and last line, and
output over 16384 characters loses its middle, never its end, where SteamCMD prints
the error. Every cut is marked with `[... <n> lines omitted ...]`.

SteamCMD is needed only to download or update the Dedicated Server (and on Linux
for its `linux64` runtime). When a valid Dedicated Server is already in place and
SteamCMD can't be downloaded or run, warmup still completes: the SteamCMD row is
marked failed with its error and a retry button, Magnetar and the Dedicated
Server become ready, and servers launch without the `linux64` runtime path. On
Linux an exit code of 127 usually means the 32-bit libraries are missing
(`lib32gcc-s1` on Debian and Ubuntu); the error then says so.

On Linux the managed SteamCMD runs with its own `HOME` under
`{Quasar data}/ManagedRuntime/Tools/SteamCmdHome` (override with
`QUASAR_STEAMCMD_HOME_DIR` or `Quasar:ManagedRuntime:SteamCmdHomeDirectory`), so it
never reads or rewrites the desktop Steam client's configuration under `~/.steam`.

## Magnetar data handling consent

Magnetar's anonymous plugin-usage statistics are opt-in. Quasar stores the
operator's decision in `data-handling-consent.json` under the Quasar data
directory and passes that decision to every managed Magnetar start:

- `YES` -> Quasar appends `-consent accept`
- `NO` -> Quasar appends `-consent deny`
- no stored decision -> Quasar appends `-consent deny`

Any `-consent`, `-noconsent`, or `-withdraw-consent` flag typed into a server's
launch arguments is removed before start; only the stored decision reaches
Magnetar.

Magnetar builds older than 2.3.3.0 only understand the bare `-consent` /
`-noconsent` flags, so Quasar sends those when it detects such a build (by the
launcher name on Linux, by the executable version on Windows). This fallback is
temporary and will be removed in the first Quasar release of 2027.

The same detection decides how the core compatibility plugins reach Magnetar.
Magnetar force-loads `dotnet-compat` (plus `linux-compat` on Linux) by id from
any configured source; they never appear in the profile. For 2.3.3.0 and later
Quasar always writes the Magnetar Hub `RemoteHub` source into the server's
`sources.xml`, the same as a standalone Magnetar, because Pulsar keys per-file
`RemotePlugin` sources by repository and two hub manifests would collapse into
one. Older builds ask for the `se-` prefixed ids and still get per-file sources
pointing at the `*LegacyId.xml` manifests.

The Dashboard shows a YES/NO consent prompt until a decision is stored, and asks
again for legacy YES decisions that covered only anonymous statistics. The same
decision can be changed later from **Settings -> Security**. YES now explicitly
allows logging and error reports to CometWorks, including error details, bounded
recent logs, software versions and execution context. Logs can contain private
player or server information. Memory dumps require separate consent and YES does
not enable them. Existing statistics consent never silently grants diagnostics.

The Magnetar flag changes on the next server start or restart. Server directory
publication is independent of data-handling and diagnostic consent. A saved publish
selection sends signed updates directly to se-servers.net; see
[Server directory uplink](ServerList.md) for configuration and migration.
Use **Listings**, below Discord in navigation, to select standalone servers and clusters,
set public join addresses and save changes without a restart.

Magnetar sends only the enabled plugin IDs plus a random local instance ID when
consent is granted. It does not send a Steam ID, account, world, or server
content. This describes the anonymous statistics payload only. Explicitly enabled
directory listings additionally publish their chosen name, public join address
and summary statistics, and privately share current Steam admin subjects to
authorize description edits.

## Plugin hubs

Magnetar Hub (`CometWorks/magnetar-hub`, `main`) is always a plugin source. Operators can
register more hubs in **Configs → Developer → Plugin hubs**: a GitHub repository and
branch, or a local folder of plugin manifests. Their plugins appear in the plugin catalog
of every config profile, marked with the hub's name, and are selected like Magnetar Hub
plugins. The list is stored in `plugin-hubs.json` in the Quasar directory and is part of
the configuration backup.

- Quasar reads every `.xml` manifest with a `PluginData` root in a registered hub, at any
  depth, the same way Magnetar does. Magnetar Hub is still read from `Plugins/` only.
- A GitHub hub is downloaded anonymously, unless a GitHub token is saved in **Updates**.
  With a token, Quasar uses the GitHub API so a private repository works, and Magnetar
  gets the same token in `PULSAR_GITHUB_TOKEN`. Magnetar reads one branch per
  repository, so a repository can be registered once.
- Every server's `Sources/sources.xml` lists all registered hubs, local folders under
  `LocalHubSources` and repositories under `RemoteHubSources`. A plugin from a registered
  hub is selected by id in `Profiles/Current.xml` and needs no per-plugin source.
- Each hub refreshes on its own. A hub that can't be read keeps its cached plugins, shows
  the error in the hub list, and the cluster content monitor reports "Plugin hub ... could
  not be checked" for its plugins instead of a version.
- When two hubs list the same plugin id, Magnetar would load whichever it reads first, so
  Quasar doesn't pick one. The catalog names every hub that lists the id, the profile
  editor won't select it, and server preparation fails with "More than one plugin hub
  lists ..." until only one hub lists it. This covers the compatibility plugins Magnetar
  loads by itself, such as `linux-compat`. A dev folder with the same id is not a
  conflict: it overrides the hub plugin.
- Removing a hub asks for confirmation and names the profiles that use its plugins. A
  regular server then starts without those plugins and Quasar logs their ids. Cluster
  setup and profile staging refuse plugins that no hub, dev folder or prebuilt plugin
  entry lists.

## Prebuilt plugins

A plugin whose source is private, or that Magnetar doesn't build from source, can be
given to Quasar as a built DLL. List its folder in `prebuilt-plugins.json` in the Quasar
directory, with the SHA-256 of every file in it. The UI has no editor for this list yet.
Quasar reads the file whenever it lists the plugin catalog or prepares a server, so a
change needs no restart.

```json
[
  {
    "folder": "/srv/quasar-plugins/example",
    "files": {
      "example.dll": "64 lowercase hexadecimal characters",
      "example.xml": "...",
      "runtimes/linux-x64/native/libexample.so": "..."
    }
  }
]
```

This prints an entry for a folder:

```sh
python3 -c 'import hashlib,json,os,sys; d=sys.argv[1]; print(json.dumps({"folder": d, "files": {os.path.relpath(os.path.join(r, f), d).replace(os.sep, "/"): hashlib.sha256(open(os.path.join(r, f), "rb").read()).hexdigest() for r, _, fs in os.walk(d) for f in fs}}, indent=2))' /srv/quasar-plugins/example
```

Each folder is given by its absolute path and named after the plugin id. The id starts
and ends with a letter or digit, uses only letters, digits, `_`, `.` and `-`, doesn't end
in `.dll`, is not a Windows device name (`CON`, `NUL`, `COM1`, ...), and is not the id of a Magnetar core
plugin (`linux-compat`, `dotnet-compat`, `error-reporting`), of the Quasar Agent, or of a
plugin a cluster supplies itself (`direct-transport`, `cluster-node`, `cluster-wa`,
Concealment). `files` lists every file in the folder by its `/`-separated relative path.
The folder holds what Magnetar expects in `Local/<id>/`: the plugin's `<id>.dll` with the
files it needs, and an `<id>.xml` manifest with the same `Id` that pins the DLL's SHA-256
and names no `RepoId` or `Commit`:

```xml
<PluginData xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xsi:type="GitHubPlugin">
  <Id>example</Id>
  <FriendlyName>Example</FriendlyName>
  <AssemblySha256>the SHA-256 of example.dll, as listed in files</AssemblySha256>
  <Runtimes>CoreCLR</Runtimes>
  <Platforms>Linux</Platforms>
</PluginData>
```

The folder must not hold anything else Magnetar would load or export: a `plugin.dll`,
which Magnetar loads in place of `<id>.dll`, a subfolder's `<dir>/<dir>.dll`, which it
loads as a plugin of its own, a `source-metadata.xml`, or a symbolic link. Assets the
manifest names must be inside the folder too; a cluster export refuses a bundle with an
asset copied from elsewhere.

- If `prebuilt-plugins.json` can't be read or any entry breaks these rules, the catalog
  lists no prebuilt plugin, Quasar logs the error, and preparing any server fails with
  it until the file is fixed or removed. Quasar never stages part of the list.
- The plugin appears in every profile's plugin catalog as "Hub: prebuilt-plugins.json",
  described as "Prebuilt plugin: <folder>" unless its manifest has a `Description`, and
  is selected like a hub plugin.
- When a server starts with a profile that selects it, Quasar checks that the folder
  holds exactly the listed files, copies them to the server's Magnetar `Local/<id>/`,
  replacing an earlier copy, checks the SHA-256 of every copy against the list and the
  manifest's pin against the listed `<id>.dll`, and adds `<id>` to the `Local` list of
  `Profiles/Current.xml`. It logs "Staged prebuilt plugin <id> from <folder>: <n> files,
  <id>.dll SHA-256 <hash>." Any mismatch fails the preparation and removes the copy.
- Quasar records the ids it staged in `prebuilt-plugins-staged.json` in the server's
  Magnetar folder, and removes the copy of every recorded or listed id the profile no
  longer stages, also after the plugin is removed from the list. Magnetar would
  otherwise load a stale copy in place of a hub plugin with the same id. If that record
  is damaged, preparation fails until you remove the folders it names and the record.
- An id that a plugin hub also lists is a conflict, like a plugin two hubs list: the
  catalog names both, the profile editor won't select it, and server preparation fails
  with "More than one plugin hub lists ...". A dev folder with the same id overrides the
  prebuilt plugin, as it overrides a hub plugin.
- What the pins cover: Quasar checks every listed file when it stages the plugin, and
  nothing checks the copies again on a regular server. Magnetar's `AssemblySha256` covers
  only `<id>.dll`. A cluster export must ship exactly the listed files with the listed
  hashes, apart from the manifest Magnetar rewrites and the `source-metadata.xml` it adds,
  and the frozen snapshot then pins every file of the bundle.
- Listing a plugin trusts its code on the Quasar machine too: cluster setup and staging
  run Magnetar's managed preparation there, which loads the plugin to read its
  configuration types.
- Clusters freeze a prebuilt plugin like any other. Managed preparation checks the pin
  again and reports the plugin with `source: "prebuilt"`; see
  [cluster plugins](ClusterPlugins.md#staged-profile-changes-cluster-010-beta). This needs
  a Magnetar release that includes CometWorks/magnetar#134. Older releases stop with
  "Plugin provenance requires its exact ID, repository and 40-character commit".
- `prebuilt-plugins.json` is part of the configuration backup; the plugin folders are not.
  Server backups leave out the staged copies and `prebuilt-plugins-staged.json`: staging
  copies the plugins from their listed folders again.

## Implicit Magnetar mod

Each server definition defaults **Disable implicit Magnetar mod load** to off.
With the default setting, Quasar omits Magnetar's `-noimplicitmod` launch flag
so Magnetar loads `MagnetarMod` normally.

Turn this on only from the server editor's **Runtime** section. The UI asks for
confirmation because enabling it passes `-noimplicitmod` on the next server
start, which disables `MagnetarMod` and breaks the mission screen popup used by
server-side plugins. Magnetar already does this automatically when cross-play is
enabled. Turning it back off removes the flag from future starts.

The server editor does not report `MagnetarMod` as missing from the selected
config profile while Magnetar's implicit mod loading is active. It still warns
when implicit loading is disabled explicitly or by cross-play.

`MagnetarMod` is the client-side receiver for those popups; clients download it
with the world. Magnetar keeps its Workshop copy with the server's other
Workshop mods, in the server's dedicated server data folder:
`Magnetars/<server>/DedicatedServer/content/244850/3750200326` by default.
Magnetar 2.4.3.6 and older also put a copy into the managed dedicated server
install, `ManagedRuntime/Tools/SpaceEngineersDedicatedServer/Content/Workshop`.
Newer versions don't write into the install, and that folder can be deleted.
If the download fails, newer Magnetar versions start the server without the mod
and log a warning instead of failing the world load.

## Server storage paths

Server path fields under **Edit server -> Paths** use three forms:

- blank: Quasar's managed per-server location under the current install root
- relative: an override resolved from the current Quasar install root
- absolute: an external location that does not move with Quasar

Managed defaults stay blank in `server.json`; Quasar resolves them only when it
accesses the filesystem. Paths inside the Quasar root are stored with portable
forward-slash separators. Changing the DS app-data path immediately refreshes
the world-save list when the saves path is blank and therefore derived from the
DS location.

**Use managed defaults** clears the DS, Magnetar, saves, and rendered-config
overrides. It changes only the pending server definition; it does not copy or
delete files. Copy the authoritative server data into the current Quasar root
before resetting paths, especially when both the old and new roots still exist.

## Server and world names

The server editor's **Identity** section keeps **Server name** separate
from the names advertised by Space Engineers. **In-game server name** controls
the server-list title. **In-game world name** controls the world name shown in
the server browser. Blank values fall back to the Server name and Server ID respectively.

Quasar writes the selected world name into both the generated Dedicated Server
configuration and the selected save's `Sandbox_config.sbc` before each start.
The latter is required for existing saves because Space Engineers loads and
advertises that file's `SessionName`. Name changes therefore take effect on the
next server start or restart.

A cluster gets the same names through its deployment specification: `serverName`,
`worldName` (the world name players and the Steam server browser see; the cluster
id stays the world's identity) and the profile's `messageOfTheDay` and
`messageOfTheDayUrl`. Guided setup takes `inGameWorldName`, else the display name.
A converted server keeps its In-game world name, else its Server name. Clusters
set up before these fields existed show the cluster id until they are renamed or
their profile is staged again (below).

## Online mode defaults and Offline safety

New config profiles default **Online Mode** to **Public**. Profiles created from
a world template also use Public rather than importing the template world's
saved Online Mode.

## Default plugins of new profiles

A config profile Quasar creates for single servers selects the default server
plugins Bugfixes (`bugfixes`) and Performance (`454B0F55-C727-4DAB-B1A9-5AE6050A0932`)
from Magnetar Hub, with their default settings and the hub's current commit. That
covers **Create profile** on the Configs page, **Create profile** in the server
editor, the profile the setup guide and the world template dialogs create from a
world, and the profile an existing-server import creates. They use the same list
as guided cluster setup (`Quasar/Services/QuasarDefaultPlugins.cs`) and record it
in `offeredDefaultPlugins`, so a default removed from the profile stays removed.
Clones and converted profiles keep their source's plugin list, and existing
profiles are never changed: a new server that picks an existing profile runs that
profile's plugins.

Offline mode is unsafe on an ordinary Space Engineers dedicated server because
every connected user receives Owner-level permissions. Quasar shows a warning
whenever a profile is set to Offline. At launch it overrides that server's
rendered listen IP to `127.0.0.1`, and Quasar.Agent accepts only direct peers
whose reported address is loopback. Relay peers and network transports that do
not expose a verifiable loopback address are rejected. This restriction applies
only while Online Mode is Offline; Public, Friends, and Private retain the
server definition's configured Listen IP.

`0.0.0.0` means “listen on every local interface”; it is not a valid remote
client address and is not treated as localhost by the join guard.

**New server** on the Dashboard and Servers pages offers **Single Magnetar** or
**Cluster**, using the same choice-button layout as the Torch/vanilla import wizard.
Single Magnetar opens the server editor; Cluster opens guided cluster setup at
`/clusters/new`. Each choice requires its existing server-edit or cluster-management
permission. The first-setup wizard keeps its world/profile selections when opening
the standalone server editor.

New server dialogs fill **Server name** and **Server ID** with editable generated
suggestions. Clearing Server name fills a new suggestion when the field loses focus
or the form is saved. The suggestion is a saved value, not a placeholder. Existing
servers and explicit Server IDs keep their identity. The separate **In-game server
name** field continues to control the advertised name when supplied.

## Config profile access IDs

In **Config profiles → World → Access**, the admin, reserved slot, and banned
user ID lists accept comma, semicolon, space, or newline separated SteamID64
values. Each entry must contain exactly 17 ASCII digits. Invalid entries stay
in the field with an error, and the profile cannot be saved until they are
corrected or removed. Reset discards unsaved edits.

At every start Quasar writes the profile's admin and reserved lists over the
server's `SpaceEngineers-Dedicated.cfg`. The ban list is merged instead: bans the
dedicated server saved itself (in game, from the Players page or by the Discord
`ban` command) stay, next to the profile's bans. Quasar stores the profile bans it
last wrote in `Quasar-ProfileBans.txt` beside that file, so a ban removed from the
profile is lifted at the next start while bans made on the server are kept. An
unban made on the server lasts only until the next start when the profile still
lists the player.

## Steam Workshop mod dependencies

Managed cluster profile staging, and guided setup or conversion with a profile that has
mods, requires the Web API key to resolve the complete dependency set. Quasar then downloads exact mod payloads with its managed SteamCMD in
private staging, trying anonymous access first. If an item needs an account, save its
Steam username and password with the **SteamCMD account** control on the config
profile's Workshop panel. Quasar encrypts these values with its local Data Protection
keyring and keeps the temporary SteamCMD login script private. Steam Guard may require
an interactive SteamCMD login before the account can fetch protected items. A failed
download logs SteamCMD's output to `quasar.log` with the account name and password
replaced by `***`. The
profile update is prepared offline and applied during a full cluster downtime after
a verified backup, unless the update skips it; a failed download never changes active nodes.
For rollback, stop the cluster and select the pre-migration backup under Maintenance.
Quasar records the active deployment's package, dependencies and preparation in each
backup, even when a newer candidate was already staged. It prepares a restore revision
with fresh Host credentials, then the Restore action verifies and replaces saved world
and plugin data. The previous runtime is retained by each Host. A profile edited since
its saved deployment is left unbound after restore; choose a matching profile before
staging another update. For existing managed clusters, profile staging records the
verified active inputs before replacing them with candidate inputs.

Opening a config profile with Workshop mods checks declared Steam Workshop
child/dependency metadata and shows an outline and warnings without changing the
profile or creating unsaved changes. Saving a profile or importing mods adds
missing dependency mods, and marks dependency rows in the profile JSON and the
world's generated `Sandbox_config.sbc`. It does not reorder the profile
automatically during this check; the Mods tab provides an **Auto Sort
Dependencies** action that applies a topological dependency order when the
operator wants it, then saves the profile, including other pending edits. Normal
profile validation still applies; invalid values or a failed save leave edits
pending. If Quasar finds a dependency listed after its dependent, or
Steam reports a circular dependency chain that prevents a clean topological
order, the UI shows a warning. The Steam Workshop API key configured from the
Mods tab is required for this automatic dependency check. If the key is missing
or Steam cannot be reached, Quasar keeps the current mod list and shows a
warning instead of blocking the save.

Opening the Mods tab also refreshes each selected mod's display name from Steam
Workshop. This public lookup does not require the Workshop API key and preserves
Workshop IDs, load order, and dependency flags. Refreshed names remain pending
editor changes until the profile is saved; a failed lookup leaves existing names
unchanged.

Space Engineers Dedicated Server also has its own **Autodetect Dependencies**
setting. Quasar manages that setting in the profile instead of showing it as a
manual world option: it is disabled when applying a clean dependency check or a
successful auto-sort, so DS receives the exact generated `Sandbox_config.sbc`
mod list and load order. Quasar enables it as a fallback when the mod list is
manually changed, the Workshop API key is missing, dependency checks fail, or
dependency warnings remain after sorting. Auto-sort reorder notices do not keep
the fallback enabled when the final sorted order is otherwise valid.
The read-only check on opening a profile leaves this setting unchanged.

After a dependency check or auto-sort, the Mods tab also shows a collapsed,
flattened dependency outline. Rows are tagged as root mods, dependency mods,
already-listed repeats, or circular references so operators can inspect why a
dependency warning was raised without changing the saved mod list.

### Excluded dependencies

A mod can declare a Workshop dependency that the profile must not load, for
example when another selected mod is a patched re-upload or a maintained fork of
it and the two conflict. Removing a row marked **Dependency** from the Mods tab
(or with `config.mods.remove`) puts its Workshop ID on the profile's
`ExcludedDependencies` list. Each profile has its own list. Every dependency
check skips listed IDs: saving, **Auto sort dependencies**, cloning,
`config.mods.add`, merging world or template mods, and cluster staging. An
excluded mod is not added back, its own dependencies are not followed, and it
does not count as an unresolved dependency, so a clean check still turns the
DS **Autodetect Dependencies** fallback off. Merges skip excluded IDs that the
world's mod list still contains, and the stored profile drops an excluded ID
from its mod list.

The Mods tab lists excluded IDs under **Excluded dependencies**. **Restore
dependency** removes an ID from the list, and the next save or auto sort adds it
back where the dependency check places it. Adding the mod by hand (Workshop
search, **Resolve and Add Workshop Mods**, **Add mod** or `config.mods.add`)
also lifts its exclusion. A cluster profile's required MagnetarMod cannot be
excluded.

Quasar can only keep the dependency out while the DS **Autodetect
Dependencies** setting stays off. When another warning (a missing API key, a
failed check, an unresolved dependency) turns the fallback on, the Dedicated
Server expands dependencies itself and can load the excluded mod again. Fix
those warnings so the check comes back clean.

## Dedicated Server log retention

Each server has a **Space Engineers DS logs to keep** setting in the server
editor's **Runtime** section. It defaults to `5`.

Quasar prunes `SpaceEngineersDedicated*.log` files from that server's Dedicated
Server app-data directory on server start and stop, keeping the newest files and
deleting older ones. Magnetar diagnostics are written in the server's Magnetar
app-data directory as timestamped `info_*.log` files, with `info.current`
pointing at the active file. PluginSdk stdout sink lines captured by
Quasar.Agent are also appended to that active Magnetar log as normal text log
lines for the specific instance.

Before a connected instance shuts down for a Quasar health-policy restart,
Quasar.Agent writes the restart reason through the same PluginSdk path. This
writes the reason to the active Magnetar `info_*.log` and queues it for Quasar's
Recent plugin logs. When the health failure itself prevents agent communication,
only Quasar's own log and persisted Dashboard restart status can record the
reason; Quasar emits an explicit warning for that delivery limitation.

The server console dialog can view **Most recent** or a specific older DS /
Magnetar log file. Auto-refresh and the Refresh button are active only for
**Most recent**; selecting an older file keeps that snapshot fixed for review.
Text and regex search and **Go to time** cover the whole selected file.

The **Logs** page (`/logs`) merges the logs of all servers and clusters, with
filters for source, severity and text, older entries and a download of the
selection. It reads the same files, plus the Gateway, relay and node logs of
clusters on the local Host. Nodes on other machines provide plugin logs only.
In Simple mode it shows only the managed server or cluster.
It has no settings of its own; how far back it goes depends on the files that
still exist. An export holds at most 50,000 entries or 16 MB of text.

## Steam game server login token (GSLT)

A standalone server and a cluster can each have a Steam game server login token.
It is a server option, not part of the configuration profile. Set it in the server
editor under **Steam login**, or for a cluster under **Administration → Steam login**
on the cluster page. The field is optional.

Without a token the server logs in to Steam anonymously and gets a new Steam ID every
time it starts. With a token it logs in as a game server registered to your Steam
account and keeps the same Steam ID across restarts, updates and IP changes, so
players' favorites, Steam's server history and server-list sites keep finding it.
Hosting providers often require one. A token does not make the Steam login faster,
and has no effect on servers that use EOS networking.

Create the token for app ID **244850** (Space Engineers Dedicated Server) at
[steamcommunity.com/dev/managegameservers](https://steamcommunity.com/dev/managegameservers).
Use a different token for every server that runs at the same time: Steam disconnects
a server when another one logs in with the same token. Quasar refuses to save a token
that another standalone server or cluster on the same Quasar already uses. Keep the
token secret: anyone who has it can run a server under your account, and Valve can
revoke tokens that are abused.

**Standalone servers.** Quasar passes the token to Magnetar in the
`MAGNETAR_STEAM_LOGIN_TOKEN` environment variable, never on the command line, where
every local user could read it. Magnetar logs the Dedicated Server's Steam game
server in with it instead of anonymously. This needs Magnetar 2.4.3.17 or newer;
older builds ignore the variable and log in anonymously (Quasar logs a warning at
start). A change takes effect the next time the server starts. Quasar removes
`-loginToken` from the server's launch arguments, and the editor refuses to save
launch arguments that contain it.

**Clusters.** The cluster's public Steam server is its Cluster Gateway, so the token
goes to the Gateway only, as `CLUSTER_STEAM_LOGIN_TOKEN`. Game nodes, the World
Authority, region relays and the storage service never get it. With the token the
Gateway keeps its Steam ID across Gateway processes and Gateway swaps. Quasar hands
the token to the Gateway's Host executor when you save it and again every time it
starts the Gateway. The running Gateway keeps its current Steam login until its
process next starts: **Restart Cluster Gateway**, a Gateway swap during a deployment
or update, or a cluster restart. The Host executor must be from this Quasar release
or newer; with an older one the Gateway logs in anonymously and the cluster's Steam
login section says why.

**Storage.** Tokens are kept in `steam-login-tokens.json` in the Quasar data folder,
encrypted with ASP.NET Data Protection and readable only by the service account,
never in `server.json`, the cluster definition, exports or Quasar's config backups.
The web UI and API never return a token: they tell only whether one is set, and its
last four characters. The audit log records each change with the value redacted.
The Host executor keeps the cluster's token beside its other managed credentials in
its `credentials.json` (owner-only), because it must start the Gateway on its own.
Renaming a server keeps its token; cloning one does not copy it; deleting a server or
cluster deletes its token. Converting a standalone server into a cluster moves its
token to the cluster's Gateway, and converting a cluster back moves the token to the
new standalone server, unless the destination already has a token of its own. The
source keeps none.

API operations (`quasar.core`): `fleet.editor.steam-login-token` and
`fleet.editor.steam-login-token.set` (`{ uniqueName, token }`, empty token clears)
need permission to edit servers; `cluster.settings.steam-login-token` and
`cluster.settings.steam-login-token.set` need the permission to edit the cluster's
settings.

## Audit log retention

`Quasar:Audit:RetentionDays` in `appsettings.json` (default `30`) sets how long
the audit log keeps its entries and their undo files under `audit/` in the data
directory. A daily pass deletes undo files of older entries and each monthly
`audit/<yyyy-MM>.jsonl` file once all of its entries are past the retention.
See [Operation metadata, audit and undo](QuasarBrowserSdk.md#operation-metadata-audit-and-undo).

## Agent startup timeouts

Each server has two agent-startup limits under **Edit server -> Runtime**:

- **Agent startup log inactivity timeout** (`AgentStartupGraceSeconds`) defaults
  to `60`. While Quasar is waiting for Quasar.Agent to attach and send its first
  telemetry snapshot, a newer write to a `SpaceEngineersDedicated*.log` or
  Magnetar `info*.log` file restarts this soft inactivity timer.
- **Agent startup hard limit** (`AgentStartupHardLimitSeconds`) defaults to
  `600`. It is measured from process launch, or from adoption when a replacement
  Quasar worker discovers an existing process, and log activity never extends it.

Log files last written before the startup/adoption watch began do not count as
progress. Reaching either limit makes the server unhealthy and follows the
existing agent-attach retry and automatic-recovery policy. Time the host spent
asleep counts toward neither limit, nor toward the heartbeat timeout and the
simulation frame window.

Legacy server definitions that still contain the former default
`AgentStartupGraceSeconds = 180` and do not contain the hard-limit field are
normalized to `60` and `600` when loaded. This intentionally overrides that old
persisted default. Definitions that already contain a hard limit keep an
operator-configured `180`-second inactivity timeout.

## Where configuration is read from

The unified **Quasar application** reads JSON configuration from its configured
data directory. Native installation metadata records application/data paths and
the updater's health endpoint and trusted release source. Application updates
merge settings before activation and restore the prior settings on failure.
Set `QUASAR_INSTALL_DIR`, or use the development profile's ignored
`.quasar-install-dir`, for a manual/development run targeting a specific data root.
Legacy Bootstrap installations still use their shared install-root configuration.

The shipped defaults are defined in [`Quasar/appsettings.json`](../Quasar/appsettings.json).

During application staging, Quasar performs a three-way merge for `appsettings.json`:
the previous release base stored under the install root is the merge base, the
current install-root `appsettings.json` supplies local values, and the new
release file supplies new defaults. Clean local changes are carried into the
staged version automatically. If both the local file and the release changed the
same setting differently, the Updates page shows the current and incoming files
side-by-side with an editable final file below them. Use **Take current** or
**Take incoming** as a starting point, make any needed edits, then choose **Save
resolution** before activation. The take actions only copy into the final
editor; saving remains a separate action.

## Per-server launch diagnostics

To capture the exact Magnetar launch command and environment, edit the server in
the web UI, open **Runtime**, and enable **Log launch environment**. The setting is
saved on that server definition (`server.json`) and is applied on the next start
of that server only.

The diagnostic entry is written to the normal Quasar logs at warning level and
includes the executable path, arguments, working directory, and environment
variables such as `LD_LIBRARY_PATH`. Use it only while troubleshooting because
environment variables can contain secrets.

## Backup storage folder

Stored Quasar, server, and world backups are written to `Quasar:BackupDirectory`.
Change it from **Backup → Stored backups**, or edit `appsettings.json` directly.
Quasar config backups contain Quasar-managed configuration/catalog files only;
server backups include the selected world, server definition and non-cache
Dedicated Server and Magnetar app data. World-only backups contain the save
without its configuration. In **Automatic backups**, select a server to
override both schedules and retention counts. Quasar stores these overrides
by unique name in `serverOverrides` in `backup-settings.json`. The top-level
`server` and `world` rules remain the defaults. See the [restore choices](../skills/quasar-book/Backups.md#choosing-a-world-during-server-restore). Restored server
definitions are written with `Off` goal state so they do not auto-start before
matching world files are restored.
Leave it empty to use the default `Backups` folder under the Quasar data
directory. Set it to an absolute path to place backups on another disk or a
mounted network share:

```json
{
  "Quasar": {
    "BackupDirectory": "/mnt/quasar-backups"
  }
}
```

Relative paths are resolved under the Quasar install directory. If the folder is on
a network share, make sure it is mounted before Quasar starts and that the
Quasar service account can create, list, read, and delete files in it. Changes
from the Backup page apply to new stored-backup operations immediately; direct
file edits need a Quasar restart. Existing backup ZIPs are not moved
automatically; move them manually if they should appear in the new folder. When
`QUASAR_BACKUP_DIR` is set, it takes precedence and the Backup page shows the
active folder as read-only.

## Agent cluster mode

`Quasar.Agent` enters cluster mode when `CLUSTER_GATEWAY_REGISTRY` is non-empty,
the same activation condition used by the cluster release. Legacy `SE_CLUSTER_*`
variables are not supported. The host executor also supplies
`CLUSTER_ID`, `CLUSTER_NODE_ID`, and `CLUSTER_NODE_ROLE`; the agent includes
those values in hello and snapshot telemetry.

Cluster mode changes lifecycle safety, not the telemetry transport: the agent keeps
reconnecting when Quasar is unavailable, never performs the standalone offline
save-and-stop policy, does not register its standalone lifecycle chat commands, and
rejects save/stop commands received over the agent WebSocket. Cluster lifecycle
requests must use Magnetar's PluginSdk route to the Gateway, while OS/executor process
termination remains outside the agent.

## Agent profiler mode

Managed Space Engineers servers receive the profiler mode through
`QUASAR_AGENT_PROFILER_MODE`. For managed servers this comes from the server's
saved `AgentProfilerMode`; the global `Quasar:AgentProfilerMode` is only a
fallback for servers that do not have a per-server value yet.

Default:

```json
{
  "Quasar": {
    "AgentProfilerMode": "SafeContinuous"
  }
}
```

Supported values:

- `SafeContinuous` - default; shown as "Simple, low overhead" in Analytics.
  Continuous low-overhead Harmony timing for named high-level server paths,
  without deep IL call-site transpilers or broad entity update patching.
- `DeepContinuous` - shown as "Extensive, deep detail" in Analytics.
  Continuous profiler with Harmony IL call-site wrapping for session components,
  entity update dispatch, physics internals, replication/network paths, scripts,
  and game-loop timing. Detailed samples appear in the Profiler: Top Grids and
  Profiler: Entity Types panels when the deep patch groups produce data.
- `Off` - disables Quasar profiler patches and profiler snapshots.

The Analytics page exposes this per server/agent. Changing it there saves the
server definition and sends a live command to the connected agent when present.
Use `SafeContinuous` or `Off` if a Space Engineers update changes IL shapes and a
deep patch becomes suspect. Deep patch groups log failures and continue with the
remaining profiler surface; entity call-site misses fall back to high-level
timing only.

## Discord bot: CometWorks bot or your own

**Discord → Bot settings → Bot** chooses how Quasar reaches Discord. Both run the
same bot code; the CometWorks bot only logs in to CometWorks' Nebula service at
`https://bot.se-servers.net` with this panel's credential instead of to Discord
with a bot token.

- **CometWorks bot.** No Discord application, token or privileged intents to set
  up. Choose **Connect a server**: Quasar opens a verification page where you sign
  in with Discord and pick a server you own, or have Administrator or Manage
  Server in. If the bot isn't in that server yet, the page links to adding it.
  The bot checks your roles at that moment, connects the server and posts a
  notice in the server's system channel. Quasar receives its credential and the
  server within a few seconds. The credential is stored protected in
  `discord-options.json`, like a bot token.
- **Your own bot.** Create a Discord application, paste its bot token, turn on
  its privileged intents and enter the server (guild) ID, as before.

With the CometWorks bot:

- A panel serves **one** Discord server. **Connect another server** moves it;
  **Disconnect server** releases it. Removing the bot from the server also ends
  the connection.
- Connecting a server that another panel uses needs the server's owner or an
  Administrator, and moves it: the other panel loses access at once.
- The bot's name, avatar and status are shared by every panel. Choose a custom
  bio or an automatic server summary for Aegis in your connected server (see
  [Discord bot presence](#discord-bot-presence)). The bot can't send direct
  messages, and it can act only in the connected server.
- Plugins' slash commands, context menus, buttons and modals work as with your
  own bot. A command with the same name as one of the CometWorks bot's own
  commands is left out.

## Discord outbound proxy

**Discord → Bot settings → Use system/environment proxy** is enabled by default,
including for existing configurations. Both Discord API requests and the gateway
WebSocket connection use .NET's default proxy settings. Clear the checkbox to
connect directly. **Save bot settings** persists `useProxy` in
`discord-options.json` and reconnects the bot.

To reuse an existing proxy, make its settings available to the **Quasar worker
process**. .NET reads `HTTP_PROXY`, `HTTPS_PROXY`, `ALL_PROXY`, and `NO_PROXY`
(lowercase variants are also supported), with platform-specific system settings
as a fallback. For example, set `HTTPS_PROXY=http://proxy.example:3128` for Discord's
HTTPS API and secure WebSocket connections. `NO_PROXY` bypass rules still apply.
Proxy credentials can be supplied through the environment proxy URL, for example
`http://user:password@proxy.example:3128`; percent-encode special characters.

For systemd, set the environment in the service configuration; for Docker, pass it
to the Quasar container; on Windows, configure the native service environment. Restart Quasar after changing environment or system proxy
settings. The proxy must allow HTTPS tunneling (CONNECT) and long-lived Discord
gateway connections. This setting controls outbound Discord traffic; the Security
page's trusted reverse proxies control inbound web requests separately.

## Discord message limits

Discord limits how fast a bot may call it: about 50 requests a second for the
whole bot, and about 5 messages every 5 seconds in one channel. A bot that keeps
going over them is slowed down, and one that collects too many refused requests
is blocked for a while. Quasar stays well inside these limits:

- **Relayed lines are batched.** Chat, death messages, player and server
  notifications, and cluster status lines go into a queue per channel. Lines
  that arrive within 2 seconds of each other share one message, up to 20 lines
  or 2,000 characters. A burst of 100 chat lines costs a handful of messages.
- **A backlog is capped.** If more than 500 lines are waiting for one channel,
  the oldest are dropped, so a flood can't delay newer lines without end.
- **Logs are one message per export.** The log export sends what is new since
  the last export once per interval. When it doesn't fit in one message, it is
  attached as a text file instead of being split over many messages.
- **Commands always get an answer.** Replies to slash commands and buttons don't
  wait behind relayed lines.
- **Mentions never ping.** Relayed text can't ping `@everyone`, roles or users.

When Discord refuses the messages for a channel (the bot lacks permission, or
the channel was deleted), Quasar stops relaying to it, drops its waiting lines
and shows a problem under **Discord → Bot settings**. Fix the channel, then save
the Discord settings to retry.

## Discord chat privacy and slash commands

Quasar keeps Space Engineers chat channels separate when relaying them to Discord:

- global game chat goes only to the server's **Chat relay channel ID**
- whispers go only to the server's **Admin whisper channel ID**
- faction chat is dropped unless that faction has a channel binding created with
  `/faction-channel`
- scripted, chatbot, broadcast-controller, and unknown chat types never fall
  through to the global relay

The Agent captures one chat entry per accepted server receive operation, after
anti-spam/faction validation and recipient fan-out. Delivery callbacks cannot
create extra entries. Player identity comes from the original network sender,
with the multiplayer member name used when the session identity name is missing.
Web UI broadcasts retain their server identity and appear once in the configured
global Discord relay as **Server**. The Agent marks accepted `SendChat` broadcasts
explicitly; ordinary server/system messages stay excluded. Discord-origin
broadcasts use the same game-send path, but their tracked echo matches keep them
from being posted back to Discord. The broadcast marker never enables private
or unsupported chat channels. Commands run from the Chat page (`RunChatCommand`)
and their replies are `Console` lines, which the relay never posts.
After updating Quasar, restart affected game servers to load the updated Agent.
If the Agent cannot install its receive hook, it logs the failure and disables
chat capture instead of falling back to unscoped delivery callbacks.

Repeated Agent snapshots relay each game chat entry only once. Discord bot and
webhook messages are ignored on the inbound path. When Quasar forwards Discord
chat into the game, matching game echoes are suppressed for two minutes, including
multiple captures with different timestamps. The suppression is scoped to that
server and matches the exact forwarded text after trimming. Ordinary player chat
is deduplicated by timestamp, so repeating text remains eligible for relay.

The admin whisper channel and generated faction channels must deny **View Channel**
to the guild's Everyone role. Quasar checks this before sending private traffic and
also rejects any non-administrator role or non-bot user overwrite that explicitly
allows viewing. A bad or public binding is therefore logged and the message is
dropped instead of leaked.

Invite the bot with both the `bot` and `applications.commands` OAuth scopes. It needs
View Channel, Send Messages, Read Message History, Attach Files, and Embed Links in
relay channels. It also needs Manage Channels to create faction channels, and Manage
Roles to re-secure an existing faction channel's permission overwrites. The CometWorks
bot's verification page adds the bot with exactly these permissions.

Available guild slash commands:

- `/whisper server:<unique-name> user:<online name or Steam ID> message:<text>` sends
  an ephemeral-confirmed private message to an online game player. Run it from a
  command, global relay, admin, or faction channel bound to that server.
- `/faction-channel server:<unique-name> faction:<tag>` requires Discord
  Administrator permission. It creates a text channel in the invoking channel's
  category, denies View Channel to Everyone, explicitly grants the bot its relay
  permissions, and saves the faction/channel binding in `discord-options.json`.
  Discord administrators can see the channel because Discord's Administrator
  permission bypasses channel overwrites. Running the command again reapplies the
  private permission overwrites to the existing bound channel.

Messages posted by Discord administrators in a bound faction channel are delivered
to every online member of that in-game faction as server-authored private chat,
labeled `Discord [TAG]`. There is no global fallback. The dedicated server's normal
faction-send path requires its sender to be a faction member, so Quasar uses the
server's supported per-player private delivery rather than impersonating a player.

Slash commands are guild-scoped and refresh when the bot connects. Enter the
server's stable unique name in the `server` option. Enabled UI plugins can
contribute [Discord commands and interactions](QuasarPluginSystem.md#discord-commands-and-interactions)
through the same bot.

## Discord status embed

Quasar can keep one message per standalone server or cluster that shows its current
status, and edit that message in place instead of posting new ones. Set **Status embed
channel ID** under **Status embed** in the server's Discord settings to turn it on.

The card shows, from top to bottom: the name, the state (online, starting, restarting,
stopping, offline, crashed, down or unknown, and "online, degraded" for a cluster) with
uptime and health, the player count with the names below it, sim speed, the connection
address, and the server load in small text. The color on the card's edge follows the state,
and is orange for an online server in poor health while health is shown. Each live reading
has its own checkbox and shows only while the server is online. Player names, CPU, memory,
PCU, grids and entities are off by default.

The settings are in `statusEmbed` of the server's entry in `discord.json`:

```json
"statusEmbed": {
  "channelId": 123456789012345678,
  "refreshSeconds": 60,
  "address": "play.example.org:27016",
  "showPlayerCount": true,
  "showPlayerNames": false,
  "showSimSpeed": true,
  "showUptime": true,
  "showHealth": true,
  "showCpu": false,
  "showMemory": false,
  "showPcu": false,
  "showGrids": false,
  "showEntities": false
}
```

- `refreshSeconds` can be 15 to 3600.
- An empty `address` uses the address of the server's enabled entry under **Listings**,
  when listings are on. Without either, the card has no address.
- Clusters show no uptime, PCU, grids or entities.
- Quasar saves the message IDs in `discord-status-messages.json` in its data directory,
  so it edits the same messages after a restart. Config backups leave this file out.
- While Quasar can't open that file, it posts and edits nothing, tries again every 15 seconds and shows the
  problem on the Discord page. If the file's contents are damaged, it posts new messages. Delete the old ones
  by hand.
- A message that someone deletes is posted again on the next refresh. After three reposts
  without a successful edit in between, Quasar stops and shows a problem.
- Clearing the channel deletes the message, and so does deleting the server or cluster.
  Changing the channel moves the message once Quasar finds the new channel.
- A server's card leaves out health when health monitoring is off for that server.
- If you stop a server while it restarts and start it again, the card shows that start
  as the restart for up to an hour after the restart was requested.
- While Quasar or the bot is stopped, the message stays as it was. **Updated** at the
  bottom shows how old it is.
- If Discord does not confirm a new message, for example because its answer comes too late,
  Quasar posts it again on the next refresh. Each such post can leave an extra copy in the
  channel, which you delete by hand. After three in a row, Quasar shows a problem and tries
  once an hour.
- When Quasar can't update the message, the reason shows under **Discord → Bot settings**.
  If Discord does not let the bot delete an old message, Quasar logs its ID and channel so
  you can delete it by hand.
- Use a regular channel instead of a thread.

## Discord clusters and multiple Hosts

The Discord page lists each cluster once, alongside standalone servers. Configure
channels and rules on that cluster entry; individual nodes need no Discord settings
or bot tokens. Entries in `discord-options.json` use `isCluster: true` with the
cluster's `uniqueName`. Slash commands address these entries as `cluster:<name>`
(for example `/whisper server:cluster:survival user:7656119... message:Hello`).
A standalone server and a cluster with the same name remain separate targets.

Cluster chat requires the current Quasar Agent on **every active node, including
the World Authority**, and the PluginSdk cluster facilities shipped in Magnetar
**v2.4.2.4** (or newer). Each Agent advertises chat readiness. Quasar refuses to
fall back to local chat if an Agent is old, disconnected, ambiguous, or stale.

- **Game → Discord:** Quasar polls the Gateway's accepted global chat history and
  tracks its sequence cursor and World Authority epoch. Private/faction chat uses
  only the current authority's Agent snapshot, retaining the admin-only channel
  checks above. Private history entries never fall through to the global channel.
- **Discord → game:** the authority determines recipients, including faction
  membership. The Agent uses the SDK's authenticated, fenced broadcast to reach
  nodes across Hosts. Each node sends server-authored private messages only to its
  assigned local recipients. This avoids impersonating a Steam player and prevents
  messages looping back through the global player-chat admission path.
- **Whispers and faction messages:** recipient lookup spans the cluster. A player
  moving or disconnecting during delivery can produce a partial-delivery error;
  Quasar does not claim success or automatically resend the entire message.
- **Lifecycle and moderation:** `start`, `stop`, `restart`, `save`, `kick`, `ban`,
  and `unban` use the cluster control services/Gateway. Restart performs a clean
  stop and waits up to ten minutes for safe start eligibility. Failure leaves the
  cluster stopped rather than starting it in an unstable state. Promotion commands
  run on the current authority and await the Agent's result. Management commands
  require Discord Administrator permission; chat, help, and status remain available
  through their configured channels.
- **Status and presence:** cluster phase and connected clients come from the
  Gateway. Moving a player between nodes or Hosts produces no leave/join pair.
  A failed observation resets the player baseline instead of announcing everyone
  disconnected. Presence counts a cluster once, without summing replicated players.
- **Monitoring:** death events, simspeed alerts, and analytics cover current node
  incarnations across Hosts. Metrics/alerts identify their node. Cluster log export
  uses the Agent's bounded plugin-log stream, not local Dedicated Server log files;
  remote filesystem mounts are unnecessary.

Delivery remains best effort: SDK acknowledgements confirm node-side sending,
not that a game client displayed the message. Chat queues, Gateway history and
Agent histories are bounded; prolonged outages can lose messages. Old chat from
before bot startup is not replayed. Private snapshots and death notifications can
miss events during Agent outages. No durable Discord message archive is created.

## Browser push notifications

The Tools section lists Hosts, Security, UI Plugins, and Backups (subject to permissions).
Listings appears directly below Discord in the main navigation and opens public listing settings.
Notifications appears in the section below Tools, alongside Appearance and Updates.

**Notifications** (`/notifications`) in the lower navigation section lists outstanding update notices and
optional instance health alerts with links to their details. It updates as checks finish and respects cluster access.
Clicking the bell opens the current notice's destination directly (Updates or the
affected cluster or dashboard), with Notifications as its default destination. Hovering shows the current
notice's details. Update notices remain visible while outstanding; instance alerts are retained for
up to 24 hours, with the most recent 100 per account. The page also provides browser push controls,
a **Refresh status** button, and **Notification preferences**.

Preferences apply to the signed-in account across browsers and control the Notifications panel,
bell, and browser push together. Choose categories and select **Save preferences**. Quasar and cluster
update notices remain enabled by default; instance alerts and recovery notices are opt-in. Preferences
can be saved without enabling browser push. Trusted-network sessions share the trusted-network account.

| Optional alert | Trigger / default threshold |
| --- | --- |
| Instance crashes and failures | A new supervised crash/fault or crash-recovery restart, including instances that restart automatically before push delivery. |
| Health restarts | A new restart caused by health policy or agent attach recovery; manual and scheduled restarts are excluded. |
| Low simulation speed | Simulation speed below `0.8`. |
| High process CPU usage | Process CPU above `200%`; `100%` equals one logical CPU. |
| High memory usage | Process working set above `8192 MB`. |
| World has unsaved changes | Unsaved **game time** above `15 minutes`, using Agent world-save telemetry. Unknown save age does not trigger an alert. |
| Metric recovery | An alerted metric returns to its threshold or better. |

Each metric must stay beyond its threshold for the **Metric alert duration** (default `30 seconds`,
range `5–3600`). Continuing problems repeat no more frequently than the **Metric alert cooldown**
(default `300 seconds`, range `30–86400`), independently for each instance and metric. Cooldown also
spans brief recoveries. Metrics use fresh samples from connected, running instances; missing values,
disconnections, telemetry gaps over 30 seconds, and process reconnections reset the duration without
reporting a recovery. Duplicate samples do not advance the duration. Startup/load-only telemetry is excluded.

Metric alerts include authenticated cluster nodes and link to their cluster page. Crash and health-restart
alerts cover locally supervised standalone instances and open the dashboard; cluster process lifecycle
is owned by its Gateway/Host, so an Agent disconnect is not classified as a cluster crash. Existing lifecycle
state is baselined when monitoring starts, avoiding replay of old crashes. Recent instance alerts and rule
timers are in memory: restarting Quasar or saving preferences clears them for that account. Preferences
persist across Quasar restarts. Update notices continue to reflect current update availability.

The top-bar bell is outlined until the current browser has a push subscription
registered with this Quasar account. On **Notifications**, select **Enable push
notifications** to grant browser permission or **Disable push notifications** to
unsubscribe this browser. The bell becomes filled while push is enabled and updates
when these controls change the subscription. Browser push requires HTTPS (or localhost) and browser support for
service workers and Push API. It does not require installing Quasar as a PWA.
The browser must also reach its own push provider to create a subscription.
If enabling push reports that the browser push service is unavailable, check
network access to that provider. Quasar cannot register a subscription when the
browser's push provider is disabled or unreachable. In Brave, enable **Use Google
services for push messaging** under **Settings → Privacy and security**
(`brave://settings/privacy`), then retry enabling push in Quasar.

Enabling push waits for Quasar's own `/push-worker.js` registration to reach the
activated state. Another worker's readiness does not satisfy this check. Push-worker
updates activate without requiring all tabs to close. Installation failures or a
15-second activation timeout produce a service-worker error; refresh the page and
retry. This is separate from a browser push-provider registration failure.

Quasar sends enabled update notices for GitHub update credential warnings, Quasar UI and
launcher releases, newer cluster packages, and observed cluster mod/plugin changes.
It also sends the selected instance alerts, whether or not a Notifications page is open.
It checks for pending notices every 30 seconds and retains successful delivery receipts
per browser while each notice remains outstanding or retained. Multiple notices coexist; a Quasar
release does not hide a content update. Each sweep sends up to ten pending notices per
browser. Failed deliveries remain pending until the notice expires or is cleared. The notification click opens the matching Quasar Updates,
dashboard, or cluster page on the same origin; no callback URL needs configuring. Browser
permission and subscriptions belong to each browser profile. Only enable push
on a device where notifications for your Quasar account are appropriate.
Each browser profile has its own subscription. Quasar can notify multiple
browsers for the same account and browsers belonging to different accounts;
disabling push in one browser leaves the others subscribed. A browser profile
can subscribe to one Quasar account at a time; enabling push after switching
accounts transfers that browser's subscription. An account can register up
to 16 browser subscriptions.

VAPID keys, subscriptions, and account preferences are kept in the Quasar data directory as
`PushNotifications.json`, protected with Quasar's persisted ASP.NET Data
Protection key ring. Keep that key ring with the data directory during
migration or restore; losing it makes existing subscriptions unreadable.
Browser announcement push has a fixed lifetime cap of 4,096 IDs per subscription;
accepted IDs are never evicted to admit new ones. Whole push state has fixed
receipt-count and 8 MiB byte bounds. See
[browser delivery limits and legacy recovery](Announcements.md#browser-delivery)
for admission, retained history and ordinary-notification behavior at capacity.

Headless mode does not run browser push delivery. With current-policy YES and
diagnostic-report consent, it still polls CometWorks announcements and writes
eligible notices to the existing service logs with durable per-ID deduplication.
See [announcement delivery and retention](Announcements.md#headless-service-log-delivery).

### Workshop dependency update alerts

Under **Notifications > Notification preferences > Workshop dependency updates**, enable each
standalone server you want to watch, set its **Check interval (seconds)** and click **Save preferences**.
Checks are off by default. Each interval defaults to 15 seconds and accepts 15 to 86,400 seconds.
Quasar checks Workshop metadata for dependencies in the server's assigned config profile, including
while the server is stopped. Public items require no Steam Web API key. A key from an account that can
see a restricted item can make its metadata available.

The first successful lookup records a baseline silently. A later Workshop publish timestamp creates
one notice for that dependency and version, even if several watched servers use it. Failed or older
responses preserve the last successful observation. Quasar retains recent notices for up to 24 hours
and sends them to enabled browsers on the normal push sweep. Observations and browser receipts
survive Quasar restarts. Polling reads metadata and leaves any update or restart to the operator.

## Discord bot presence

With **Your own bot** selected, use **Discord → Bot settings → Bot presence** to choose which servers
contribute to the bot's public status and activity. **Per-server bindings** lists
each cluster once and counts it as one server, including clusters spanning Hosts.

- **Include all servers** includes registered standalone servers and clusters,
  including future additions. Turn it off to select one, two, or any other subset.
  An empty selection hides activity; removed selections never fall back to all.
- **Status indicator** can be Automatic, Online, Idle, Do not disturb, or Invisible.
  Automatic considers only selected servers: issues produce Do not disturb, an
  online server produces Online, and otherwise the indicator is Idle.
- **Show activity text** can be disabled independently of the indicator. Choose
  Watching, Playing, Listening to, or Competing in, then select online server count,
  player count, issues/warnings, server names, names with lifecycle states, or
  **Sim speed (SS)**.
- **Sim speed (SS)** shows the latest speed for a standalone Magnetar server and
  the mean of the fresh readings from a cluster's active regular nodes that are
  serving partitions. The option is off by default. A single target can show
  `SS 0.98`. With several targets, each available reading includes its server
  name, for example `Survival SS 0.98`. Targets without fresh simulation telemetry
  omit the reading.
- The preview reflects unsaved choices using currently available observations.
  **Save bot settings** applies them. Presence settings do not change chat relays,
  lifecycle notifications, logs, or alert subscriptions.

Cluster presence uses Gateway counts once per cluster; node replicas do not add
extra servers or players. Stale/unavailable observations are shown as unavailable,
with partial player totals labelled explicitly. Discord limits activity text to
128 characters; Quasar shortens longer text and limits changed presence updates
to once every five seconds.

With **CometWorks bot (Aegis)** selected, **Aegis server bio** controls the
profile shown in the connected Discord server. Turn on **Use a custom bio**,
enter up to 190 characters and click **Save bot settings**. Save an empty
custom bio to clear it. Turn the option off to restore the automatic summary,
which uses the saved presence settings to show a status dot and activity text.
Existing panels keep their automatic summary. Quasar updates the bio at most
once every five minutes.

In `discord-options.json`, `managedBio` holds the custom text. An empty string
clears the bio. An omitted or null value selects the automatic summary.
The `presence` settings configure the status and activity. For example:

```json
"presence": {
  "allServers": false,
  "selectedTargets": ["survival", "cluster:production"],
  "status": "Automatic",
  "activityType": "Watching",
  "showActivity": true,
  "showServerCount": true,
  "showPlayerCount": true,
  "showHealth": false,
  "showServerNames": true,
  "showServerStates": false,
  "showSimSpeed": true
}
```

Existing configurations default to all servers, automatic status, and the server,
player, and health summary. Cluster selection keys use `cluster:<unique-name>`;
standalone keys use their unique name, keeping equal names distinct.

## Discord player and server notifications

The Discord page includes two independent per-server switches, both enabled by
default: **Enable player connection notifications** and **Enable server lifecycle
notifications**. Set **Status channel ID** to choose their destination; when empty,
Quasar uses **Chat relay channel ID**. Without either channel, no notifications are
sent. These switches work independently of **Enable chat relay**.

Messages include the server's unique name so several servers can share a channel:

- `[survival] 🚀 **artur** connected to the server!`
- `[survival] ☄️ **artur** disconnected from server!`
- `[survival] ✅ Server Started!`
- `[survival] 🔄 Server is going to Restart!`
- `[survival] ❌ Server Closed!`

Start notifications follow the supervisor's transition to Running, once the agent
reports the game running. Restart notifications follow each new pending supervisor
restart request, including manual, scheduled, policy, and in-game requests. Closure
notifications follow a transition to Stopped, Crashed, or Faulted. A restart can
produce a closure message if the supervisor observes the stopped/crashed process.
An agent transport disconnect alone does not mean the server closed.

Player changes are detected between consecutive connected, running agent snapshots.
The first snapshot after bot startup, reconnect, or server startup establishes a
baseline without announcing existing players. Agent reconnection and shutdown do
not generate a wave of player disconnect/join messages. Connections that begin and
end between snapshots cannot be reported. Notifications missed while the bot is
offline are not replayed. Player names are escaped and notifications cannot ping
Discord users or roles.

These settings are stored in `discord-options.json` as `statusChannelId`,
`enablePlayerNotifications`, and `enableServerNotifications`. Existing configurations
default to both notification types enabled, using their existing chat relay channel.

## Discord simspeed alerts

The Discord page stores per-server alert rules in `discord-options.json`.
Baseline rules are enabled for each server:

- sharp drop: previous simspeed at least `0.980`, current simspeed at most
  `0.800`, and drop delta at least `0.150`; cooldown `120` seconds
- sustained loss: average simspeed at most `0.900` over `60` seconds; cooldown
  `300` seconds

Each server can override the alert channel, enable/disable either rule, and tune
the thresholds, windows, and cooldowns. If the simspeed alert channel is empty,
Quasar uses that server's analytics channel.

## Web UI host and port

The browser connects to the web UI on the host and port configured here. Defaults:

```json
{
  "Quasar": {
    "Host": "0.0.0.0",
    "Port": 8080
  }
}
```

- `Host` — the interface Kestrel binds to. `0.0.0.0` (the default) listens on all
  interfaces so the UI is reachable from other machines on the network; use
  `127.0.0.1` to restrict it to the local machine only.
- `Port` — the TCP port the UI listens on. Default `8080`.

When `Host` is `0.0.0.0` (or `*`/`+`/`[::]`), the URL printed at startup and used
for health checks advertises `127.0.0.1` instead, since `0.0.0.0` is not a
connectable address.

### How to change the port

Edit `Quasar:Port` (and optionally `Quasar:Host`) in `appsettings.json`, then
restart Quasar:

```json
{
  "Quasar": {
    "Host": "0.0.0.0",
    "Port": 9000
  }
}
```

Restart the deployment:

- Windows: stop both native services, run `install.ps1 -RepairSupervision -Start` with the existing paths and service names.
- Linux: stop both units and run `install.sh --repair-supervision --start`, retaining the existing name and user/system scope/account.
- Foreground run: stop the process (Ctrl+C) and start it again.

**Edit `appsettings.json` and repair installation metadata.** Quasar and the
native updater must agree on the health endpoint. Run installer repair with both
services stopped after changing the host/port, then start them. Manual runs can
use `QUASAR_WEB_PORT` / `QUASAR_WEB_HOST`; service-only environment overrides must
also be reflected in updater metadata. Do not change one role's endpoint alone.

> **Port 8080 and Space Engineers:** `8080` is also the Space Engineers Dedicated
> Server **Remote API** default port. Quasar assigns each managed server a derived,
> non-default Remote API port (`ServerPort + 2000`), so managed servers do not
> collide with the UI by default. If you run other software on `8080`, or point a
> server's Remote API at `8080` manually, pick a different `Quasar:Port`.

## Outbound proxies

The native updater's authenticated local health checks and CLI health requests
bypass HTTP proxies. Release queries, checksum downloads and archives use the
configured outbound proxy. Configure proxy settings for both native roles.
Legacy Bootstrap also bypasses proxies for local worker discovery and drain.

## Reverse proxy auth

Quasar starts in private LAN mode: it grants trusted-network sessions to
loopback and private LAN clients by default and permits HTTP. This assumes the
Quasar port stays behind a firewall and is not forwarded from the router.
The LAN exception accepts all RFC 1918 IPv4 ranges (`10.0.0.0/8`,
`172.16.0.0/12`, `192.168.0.0/16`), IPv6 unique-local addresses (`fc00::/7`),
and directly attached IPv4 subnets. A client at `192.168.1.10` can therefore
use `http://192.168.1.80:8080` without HTTPS or sign-in at an accepted destination.
Turn off **Skip Steam sign-in for private LAN clients** on Security
(`Quasar:Auth:TrustedNetworkBypass:BypassSignInForPrivateLan: false`) to opt out.
Browser push notifications still require HTTPS or localhost.
When Quasar sits behind NGINX Proxy Manager, Caddy, Traefik, or another reverse
proxy, the TCP peer seen by Quasar is the proxy, not the browser. Without proxy
handling this can make every proxied browser look like a local or LAN client.

Configure trusted clients and proxies under **Settings → Security**.

Quasar now accepts `X-Forwarded-For`, `X-Forwarded-Proto`, and
`X-Forwarded-Host` only from trusted proxies:

- loopback proxies (`127.0.0.1` and `::1`) are trusted by default
- additional proxy IP addresses or CIDR ranges must be listed in
  `Quasar:Auth:TrustedNetworkBypass:TrustedProxies`
- if a request has forwarding headers but they were not accepted from a trusted
  proxy, trusted-network bypass is refused and the user must sign in

Public clients always require HTTPS, including for probes, SDK calls and machine
endpoints. Quasar checks the effective client address and scheme after trusted
proxy forwarding. Loopback and LAN clients may use HTTP or HTTPS. Disabling
the LAN bypass requires Steam sign-in and applies normal RBAC over either scheme.
Auth and Steam correlation cookies are Secure on HTTPS. Machine endpoints also
apply their own source, host and credential policies.

The old `RequireHttpsForPublicAccess` setting is ignored. The deprecated
`AllowSameSubnet` key remains an alias for `BypassSignInForPrivateLan`, including
in environment variables. The usual configuration source precedence applies.
Within one source the new key wins. Saving Security settings writes the new name.
The release defaults retain the legacy spelling so older updaters can merge an
existing LAN sign-in requirement into the new release.

Setting `Quasar:Auth:Enabled=false` is allowed only when every effective listener
is loopback (`localhost`, `127.0.0.1`, or `::1`). Quasar checks `Quasar:Host`,
`QUASAR_WEB_HOST`, and every binding in `ASPNETCORE_URLS` before Kestrel starts
and fails startup if any binding is public. There is no public no-auth override.

Trusted-network roles also require an intended browser destination and same-origin
context. This check applies to every browser API, including Entity Viewer, before
issuing a trusted-network principal. It does not replace cookies, service
principal authentication or the separate machine endpoint policy.

- Both the original destination (before forwarding) and effective destination must
  match the authority and scheme of the configured public BaseUrl
  (`QUASAR_PUBLIC_BASE_URL`, legacy `MAGNETAR_WEB_BASE_URL`), a concrete configured
  listener URL, or localhost/loopback/the actual socket destination IP at the
  socket's local port. Wildcard listeners do not trust arbitrary DNS names.
- A browser `Origin` must match the effective request's scheme, host and port.
  A supplied `Sec-Fetch-Site` must be `same-origin` or `none`; without Origin, a
  supplied Referer must be same-origin. Normal same-origin iframe requests and
  direct navigation/bootstrap clients without these headers remain supported.
- Forwarded bypass requires a known original socket peer, one valid
  `X-Forwarded-For` client IP (an optional port is supported) and fully consumed `X-Forwarded-*` headers. The proxy
  must replace incoming forwarding values with its own single-hop values.
  `Forwarded`, `X-Real-IP`, leftover/ambiguous forwarded values and client-supplied
  `X-Original-*` do not establish proxy trust. Proxying without an effective
  client address cannot turn the proxy's loopback address into browser admin.

To keep passwordless trusted access through a public DNS name, set the public
BaseUrl to that intended URL and give the proxy an accepted backend Host too.
Unconfigured DNS aliases, cross-site browser contexts and invalid forwarding no
longer get automatic roles; use the configured URL or sign in. Signed-in users
and service principals retain their existing authentication and permissions.
For NGINX Proxy Manager running on the same host, no proxy entry is usually
needed because loopback is trusted. For a Docker bridge or a separate reverse
proxy host, add the proxy container/host address or bridge CIDR:

```json
{
  "Quasar": {
    "Auth": {
      "TrustedNetworkBypass": {
        "AllowLoopback": true,
        "BypassSignInForPrivateLan": true,
        "TrustedProxies": [ "172.18.0.0/16" ],
        "Roles": [ "admin" ]
      }
    }
  }
}
```

Forwarded public clients are evaluated by their forwarded address, so they still
use Steam/RBAC while direct LAN clients remain trusted. To opt out of the direct
LAN exception manually:

```json
{
  "Quasar": {
    "Auth": {
      "TrustedNetworkBypass": {
        "AllowLoopback": true,
        "BypassSignInForPrivateLan": false,
        "TrustedProxies": [ "172.18.0.0/16" ]
      }
    }
  }
}
```

Keep Quasar's port private to the proxy when exposing it to the internet. Do not
trust broad networks unless every host in that range is under your control.

### RBAC enforcement

The top bar and sign-out tooltip show the Steam profile name fetched from the
public Steam Community profile at sign-in. No API key is required. Failed or
timed-out lookups fall back to `Steam <SteamID64>` and do not prevent sign-in.
Names are stored in the session cookie; sign out and back in to refresh a name
or pick up this behavior after upgrading. Permissions and audit records continue
to use SteamID64.

On **Security → Runtime subject role mappings** and in first-administrator setup,
enter either a 17-digit SteamID64 or a Steam Community profile URL. Numeric
`/profiles/<SteamID64>` URLs are read locally. Vanity URLs such as
`https://steamcommunity.com/id/rex00991/` are looked up automatically when added
or saved, using Steam Community without an API key. Quasar stores only the
resolved SteamID64. Invalid input and failed lookups show an error and do not
save a mapping; retry or enter the numeric ID if Steam is unavailable. Runtime
RBAC saves reject new Steam subjects that are not 17-digit IDs. Existing invalid
mappings remain editable so you can add a corrected mapping before removing
them. OIDC subjects are unchanged. Hand-edited `rbac.json` and
`QUASAR_ADMIN_STEAM_ID` still require
numeric IDs.

The WASM panel reloads the saved mappings. Quasar evaluates subsequent dashboard
operations with the current roles on both HTTPS and WebRTC.

Steam users receive roles from the runtime `rbac.json` catalog. Quasar supports
three roles: `viewer`, `editor`, and `admin`. Viewers can open every built-in page
in the **Control plane** navigation: Dashboard, Configs, Worlds, Plugins, Players,
Chat, Entities, Analytics, Discord, and Listings. They can also view host and
cluster status, notifications, and protected read APIs. Plugin-provided navigation
continues to follow each plugin's declared policy.

Viewing uses `CanView`; it does not grant the corresponding write policy:

| Page | Viewer access | Write permission |
| --- | --- | --- |
| Configs | Search profile settings, mods, plugins, assignments, and access lists; passwords hidden | `CanEditConfigs` |
| Worlds | Browse managed and installed world templates | `CanEditConfigs` |
| Plugins | Plugin inventory and logs; arbitrary configuration values hidden because they may contain credentials | `CanEditConfigs` (standalone), `ClusterManage` (cluster details) |
| Players | Search/filter known players and their status | `CanControlServers` |
| Chat | Read recent chat and request refreshed snapshots | `CanControlServers` for sending chat/commands, saves, and restarts |
| Entities | Query and inspect entities | `CanControlServers` for deletion |
| Logs | Read and download server logs, and cluster logs within the cluster scope (`ClusterQuery`) | read-only |
| Analytics | Read charts and profiler status | `CanControlServers` for changing profiler mode |
| Discord | Read bot status and channel bindings; token and console logs hidden | `CanManageDiscord` |
| Listings | Read publication settings and destinations | `CanManageSecurity` |

Workshop credentials and raw plugin settings are never included in Viewer page
markup. Chat and logs can contain player or operational information;
assign Viewer only to users allowed to read that information. Appearance, backups,
updates, and security retain their existing editor/admin page restrictions.

Role changes take effect immediately. Quasar re-evaluates cookie roles on each
HTTP request, reloads active Blazor sessions when `rbac.json` changes, and checks
the current role again in Control Plane write handlers, including after confirmation
dialogs, and at sensitive dashboard and security actions. Runtime RBAC
saves that remove the last `admin` mapping are rejected to prevent accidental
lockout. Direct filesystem edits remain an operator-controlled recovery path.

On first startup, `QUASAR_ADMIN_STEAM_ID` can seed the initial Steam administrator.
Quasar accepts only a 17-digit SteamID64 and writes the mapping to `rbac.json`
only when that file is absent. Existing RBAC state is never replaced by the
environment value. This is primarily intended for container manifests and other
unattended provisioning.

Default policy grants are:

| Policy | Roles |
| --- | --- |
| `CanView` | viewer, editor, admin |
| `CanEditConfigs` | editor, admin |
| `CanEditServers` | editor, admin |
| `CanControlServers` | editor, admin |
| `CanManageDiscord` | editor, admin |
| `CanManageAppearance` | editor, admin |
| `CanManageSecurity` | admin |
| `CanShutdownQuasar` | admin |

Trusted-network access uses the roles configured under
`Quasar:Auth:TrustedNetworkBypass:Roles`; it defaults to `admin`. Treat every
trusted address as a full operator unless that role list is reduced explicitly.

**UI Plugins > Plugin endpoint authorization** is collapsed by default and controls registered SDK operations:
disable an operation or change its required policies while retaining mandatory
authentication. **Shared policy role grants** edits runtime `rbac.json` policy
overrides and affects every endpoint using the policy. These overrides now take
effect during authorization; review existing values before upgrading. Invalid
SDK rules deny access, and scope/resource restrictions remain enforced. See
[the SDK settings and recovery behavior](QuasarBrowserSdk.md#administrator-authorization-settings).
An explicit list replaces the default role: `["viewer"]` grants read-only access
without retaining `admin`. Restart Quasar after changing this list.

### Development port

Running the worker directly with `dotnet run --project Quasar/Quasar.csproj` uses
[`Quasar/Properties/launchSettings.json`](../Quasar/Properties/launchSettings.json)
only for development environment variables. It does not set `applicationUrl`, so
the worker still reads `Quasar:Host` / `Quasar:Port` from normal configuration.
Set those values in `QUASAR_INSTALL_DIR/appsettings.json`, or in the root named
by `.quasar-install-dir`, when running the worker from Rider against an
installed Quasar root. Use `QUASAR_WEB_HOST` / `QUASAR_WEB_PORT` for a one-off
direct-worker override.

## Browser auto-open on start

Quasar prints the UI URL on startup. Native services never open a browser;
interactive console runs can open one according to the setting below.

The guided installer opens the configured Quasar address from your desktop session
after a successful installation, once Quasar is ready. If the browser cannot open,
the installer provides the address for manual access. This is separate from the
service startup setting.

- The installed **Windows native services** and **Linux systemd** services run in
  service mode with `QUASAR_OPEN_BROWSER_ON_START=false` — they never open a
  browser, and they run quietly in the background.
- A foreground run (`Quasar serve --foreground`) follows the interactive browser
  setting.

The URL is always printed regardless of the auto-open setting. To restrict the web
UI to the local machine, set `Quasar:Host` to `127.0.0.1` as described above.

### Auto-open setting (interactive use)

`Quasar:OpenBrowserOnStart` (env `QUASAR_OPEN_BROWSER_ON_START`, default `true`)
controls whether an **interactive console** worker auto-opens the browser. It has
no effect in service mode (services force it off). The developer launch profile
(`Quasar.Bootstrap/Properties/launchSettings.json`) still requests auto-open via
`ensure-running --open-browser` for convenience when running from an IDE.

## API-only headless mode

Use `Quasar serve --headless` for dark-factory and other unattended automation.
The launcher propagates the mode across worker launches and self-updates. The same
mode can be configured with `Quasar:Headless=true` or `QUASAR_HEADLESS=true`.

Headless mode runs the normal supervisor, catalogs, background jobs, HTTP APIs,
and `/ws/agent`, but does not load Razor components, UI plugins, branding assets,
or static web assets. It does not open a browser. Existing configuration profiles,
world templates, server definitions, and data paths are unchanged, so switching
between UI and headless operation does not convert or duplicate state.
Enabled UI-plugin package manifests are still read as data so their owned server
companions remain deployable; their UI assemblies are not loaded.

- `GET /api/health` is process liveness and returns only `{"status":"ok"}`.
- `GET /api/ready` confirms that the API worker, durable catalogs, and cluster
  operation store are ready, returning only `status` with HTTP 200 or 503.
- `GET /api/discovery` contains worker identity used by the local Bootstrap
  stale-process guard and is restricted by the machine endpoint policy.
- `GET /api/version` returns only the running worker's `version` for the update
  overlay. It requires dashboard read access when authentication is enabled and
  is never cached; public health probes remain status-only.
- `GET /` returns a small JSON discovery document instead of the UI.

Authentication and authorization remain enabled exactly as configured; headless
mode is not an authentication bypass.

## Guided cluster creation and machine enrollment

Use **Create and deploy** at `/clusters/new` to select a world/profile, machines and
node placement. Quasar generates credentials and provisions the verified deployment;
no Gateway URL, token environment variable or hand-written specification is needed.
The separate **Connect existing Gateway** tab is for an already installed Gateway.
Its control URL is the HTTP admin endpoint, not the player UDP port. Its credential
field names an environment variable on the Quasar service, not the secret value.

**Hosts → Add cluster machine** supports local installation, a one-time command, and
SSH installation with strict host-key checking. Machines need Linux x64, Python 3,
.NET 10 and a systemd user session; remote Hosts connect back over HTTPS while their
command listeners stay on loopback. See [Guided cluster setup](ClusterGuidedSetupPlan.md)
for topology, ports, API, resume behavior and release prerequisites. Guided creation
requires Magnetar's new preparation/export command and a matching cluster SDK pin;
older released packages fail explicitly before game startup.

## Machine agent and control endpoint security

Agent/control routes require credentials, explicit socket peer IP/CIDR restrictions,
no Origin header, and an exact configured Host authority. These rules are separate
from browser authentication and trusted-network bypass. The restrictive source
default allows only loopback. For `Quasar:MachineEndpoints:AllowedSources`,
`AllowedHosts`, environment overrides, proxy behavior, multiple LAN/VPN Hosts and
mandatory save/restart migration, see [DIS-0042 security upgrade](SecurityUpgradeDIS0042.md).

## Cluster query catalog

Quasar discovers clusters from `<quasar-root>/Clusters/<unique-name>/cluster.json`.
Set `Quasar:ClusterCatalogPath` to override that directory for development or an
external configuration deployment. A definition contains management metadata;
Gateway credentials stay outside the file and are read from the named environment
variable at query time.

```json
{
  "uniqueName": "production",
  "displayName": "Production cluster",
  "gatewayUrl": "https://cluster-gateway.internal:8443",
  "gatewayAdminTokenEnvironmentVariable": "PRODUCTION_GATEWAY_ADMIN_TOKEN",
  "hostCommandUrl": "http://127.0.0.1:28400",
  "hostCommandTokenEnvironmentVariable": "PRODUCTION_HOST_COMMAND_TOKEN",
  "configProfileId": "survival",
  "worldTemplateId": "main-world",
  "goalState": "Off",
  "shutdownGracePeriodSeconds": 60,
  "gateway": {
    "clusterId": "production",
    "goal": "On",
    "bundleManifestPath": "/srv/quasar/bundles/cluster/manifest.json",
    "bundleManifestSha256": "<64 lowercase hex characters>",
    "configRevision": "production-r1",
    "ports": [ 27016, 28016 ],
    "runRoot": "/srv/quasar/clusters/production/gateway"
  }
}
```

`gateway.goal` is stored as `On` because it is the launch template; the cluster
`goalState` is authoritative. The reconciler overrides the Host goal as it converges.

The Phase 4 API uses Gateway admin contract version 1 and is available in normal
and headless operation:

- `GET /api/v1/clusters`
- `GET /api/v1/clusters/{uniqueName}/health`
- `GET /api/v1/clusters/{uniqueName}/status`
- `GET /api/v1/clusters/{uniqueName}/plan`
- `GET /api/v1/clusters/{uniqueName}/recovery-readiness`
- `GET /api/v1/clusters/{uniqueName}/config`
- `PUT /api/v1/clusters/{uniqueName}/config`
- `GET /api/v1/clusters/{uniqueName}/lifecycle`
- `PUT /api/v1/clusters/{uniqueName}/goal`
- `PUT /api/v1/clusters/{uniqueName}/gateway-spec`
- `POST /api/v1/clusters/{uniqueName}/gateway/restart`
- `GET /api/v1/clusters/{uniqueName}/host`
- `PUT /api/v1/clusters/{uniqueName}/host/attachment`
- `PUT /api/v1/clusters/{uniqueName}/host/gateway`
- `GET /api/v1/clusters/{uniqueName}/operations/{operationId}`
- `DELETE /api/v1/clusters/{uniqueName}/operations/{operationId}`

`DELETE` withdraws a Gateway request (shutdown, Gateway restart, kick, ...) that was submitted
while the Gateway was unreachable and has not been acknowledged yet. A request the Gateway
already accepted cannot be withdrawn and answers `operation_already_accepted`. Without a
cancel, an unacknowledged request is retried for ten minutes and then fails with
`gateway_delivery_expired` instead of being delivered whenever connectivity returns.
A local operation that was still running when Quasar stopped is reported as Failed with
`interrupted_by_restart` after the restart; submit it again with a new `Idempotency-Key`.

Responses preserve the Gateway envelope, capture time, string enum values, and
stable error codes. When Quasar authentication is enabled, these routes require
a human `CanView` role or the scoped service-principal permission described below.
`/api/health` and `/api/ready` expose only their `status`; they do not contact
Gateway and remain usable if a Gateway is down. Readiness is based on the durable
operation store. Recovery
readiness is calculated by Gateway from its durable Registry,
Save Catalog, snapshot, WAL, and artifact-holder records; Quasar does not infer it
from node liveness.

Configured clusters appear beside standalone servers in both dashboard views. Their
detail page reports Gateway, World Authority, node capacity, and reconstructibility
from the query contracts above. The **Tools → Hosts** page shows Host executor
reachability and persisted attachments. Cluster rows keep the familiar start/stop
controls. Start stays grey and disabled while the Gateway is draining, running,
unreachable, or otherwise not verified as stopped. A newly activated deployment can
start from its initial stopped Host state; later starts require the matching clean
shutdown proof and fenced Host stop. The goal API enforces the same start check.
If the Gateway reports a failed drain that needs explicit recovery, the server row
shows **recovery required** and its status tooltip gives the recovery path.
Stop changes the durable cluster goal and the reconciler performs Gateway
graceful shutdown, verifies `Down` plus the clean marker, then asks Host to stop the
exact Gateway process. Clean-Down evidence is persisted in `cluster.json` as
`shutdownProof` before teardown and bound to the exact lifecycle identity. It survives
Quasar restart and a lost Host response. Repeating the same goal preserves that identity;
changing the goal or Gateway spec clears the proof. Candidate package staging does not.
Deployment activation after a clean Down, and the first deployment, write
`activationProof` instead: the activated Gateway has not run, and every way of starting
it changes the lifecycle identity, which clears the record. While it matches, the cluster
counts as cleanly stopped for another activation, an update, a rollback and backups, and
the status reads "Deployment activated; the Gateway has not run since". A restore of a
`Quiescent` backup writes the same record with the backup's clean-Down time: the restored
Registry holds that clean Down and nothing has run since, so the cluster is Down and an
update can follow at once. Before the Gateway first runs, every activation moves the restore
authorization (`gateway/registry/managed-restore.json`) to its own revision. A restore of a
crash-consistent backup writes no record and needs recovery. Do not hand-edit this evidence. An absent Gateway without matching evidence reports
`shutdown_unverified`; a mismatched or uncertain process reports
`gateway_recovery_required`. An Off goal never starts a Gateway for recovery. It does
stop a respawn loop: when the Host reports the Gateway Failed after three launches in a
row that did not stay up, and every Host proves no node runs, Quasar sends the same spec
with goal Off and no stop fence. That launches and stops nothing and the status stays
`shutdown_unverified`. A Host refuses an Off goal over a live process its fence does not
name before persisting it, so a respawn racing the write changes nothing. One crash does
not qualify: that Gateway comes back for the graceful shutdown.
A Gateway whose process lives but whose control endpoint answers 503
`registry_persistence_failed` (it fails closed after a persistence failure) is restarted by
the Host itself: `GatewayActualizer` asks `GET <--control>/registry/status` on every
reconcile, and once that answer has lasted `QUASAR_HOST_GATEWAY_UNHEALTHY_RESTART_SECONDS`
(default 60, `0` = off) it writes a `gateway_control_unhealthy` diagnostics report, stops
the process and records `Failed` with `control_unhealthy:registry_persistence_failed_for_seconds=N`.
The respawn then starts the same spec and start generation, as after an exit. Other 503s
(a busy registry) and no answer at all do not count.
The reconciler is a hosted service in normal and headless mode.

Every mutation requires an `Idempotency-Key` header. Quasar writes the operation
under `<quasar-root>/Operations/Clusters` before calling Gateway, returns `202` with
the durable operation ID, and exposes the completed result or structured failure at
the operation route. Replaying the same key and request returns the same operation;
reusing a key with different content returns `idempotency_key_conflict`.

### Packaged cluster CLI

The packaged `Quasar` launcher is also the thin dark-factory API client. It writes
one compact JSON envelope to stdout and diagnostics to stderr. `--url` overrides
`QUASAR_URL`; without either, the CLI uses the local Quasar discovery manifest.
Bearer tokens are read only from the environment (default `QUASAR_API_TOKEN`) so
they do not appear in process arguments or shell history.

```bash
export QUASAR_API_TOKEN='<service-principal token>'

./Quasar cluster list --url https://quasar.internal
./Quasar cluster lifecycle production --url https://quasar.internal
./Quasar cluster goal production off --url https://quasar.internal \
  --idempotency-key deploy-2026-08-09-stop --wait --wait-timeout 1800
./Quasar cluster operation production <operation-id> --url https://quasar.internal --wait
./Quasar cluster gateway-restart production --url https://quasar.internal \
  --idempotency-key deploy-2026-08-09-gateway --wait
```

Read commands are `list`, `health`, `status`, `lifecycle`, `plan`,
`recovery-readiness`, `config`, and `operation`. Mutations require a caller-owned
idempotency key. `--wait` polls the durable operation route and is safe to repeat
after either caller or Quasar restarts. Request timeout defaults to 30 seconds and
is controlled by `--timeout`; operation wait timeout defaults to 900 seconds.

Exit codes are stable: `0` success/accepted, `2` usage, `3` local configuration,
`4` connection or timeout, `5` authentication/authorization, `6` API rejection,
`7` completed operation failure, and `8` incompatible or invalid protocol JSON.

### Query-only service principals

Dark-factory callers can use a scoped bearer credential without a browser, cookie,
or device-login flow. Store only the environment-variable name in configuration:

```json
{
  "Quasar": {
    "Auth": {
      "ServicePrincipals": [
        {
          "Name": "factory-reader",
          "TokenEnvironmentVariable": "QUASAR_FACTORY_READER_TOKEN",
          "Scopes": [ "cluster.query" ],
          "Clusters": [ "production" ]
        }
      ]
    }
  }
}
```

Set `QUASAR_FACTORY_READER_TOKEN` to a random value of at least 32 characters in
the Quasar service environment. Use `Clusters: [ "*" ]` only when the principal
must query every configured cluster. The `cluster.query` scope can call only the
versioned cluster query and operation-status routes; it grants no server logs or
mutation permission. Use `cluster.manage` for an automation principal that may also
change cluster policy; both scopes remain limited by the principal's `Clusters`
allow-list. Invalid credentials and forbidden cluster access return
versioned JSON errors instead of redirects. Identical token values assigned to
multiple principals fail closed.

## Host executor attachments

Current Gateway node execution is gated by `executor_contract_unavailable` until
the public versioned reporting contract is available. The attachment and local
actualizer described here are retained for integration development.

`Quasar.Host` is packaged under the release's `Host` directory. Its persisted
attachment file contains stable executor/host IDs, Gateway URLs, and credential
environment-variable names; raw executor tokens remain in the host service
environment. One process may attach to multiple clusters:

```json
{
  "executorId": "executor-a",
  "hostId": "host-a",
  "pollIntervalSeconds": 2,
  "stateDirectory": "/var/lib/quasar-host",
  "command": {
    "url": "http://127.0.0.1:28400",
    "tokenEnvironmentVariable": "PRODUCTION_HOST_COMMAND_TOKEN"
  },
  "attachments": [
    {
      "clusterId": "production",
      "gatewayUrl": "https://gateway.internal:8443",
      "tokenEnvironmentVariable": "PRODUCTION_EXECUTOR_TOKEN",
      "bundleManifestPath": "/srv/quasar-clusters/production/manifest.json",
      "bundleManifestSha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
      "runRoot": "/var/lib/quasar-clusters/production"
    }
  ]
}
```

Run `Quasar.Host run --config host.json`; `--once` performs one deterministic
plan read for deployment checks and then reports `executor_contract_unavailable`.
No heartbeat or node actualization occurs, including for attachments without bundle
configuration.

A snapshot (an update, offline or online backup) of a runtime with more than
1,000,000 files is refused before its archive is written. That many files means
something in the runtime is writing too many of them; find and fix that first.
The default is 1,000,000 only until SE-2054 is fixed; it goes back to 500,000 then.
`"maxSnapshotFiles"` in `host.json` sets the cap, up to 2,000,000; the manifest
size limit is about 1 KB per file, at least 512 MiB. A Host that restores
such a snapshot needs the same setting, and reading its manifest takes about 1 KB
of memory per file. Quasar rewrites its local Host's `host.json` whenever it
prepares that Host, so a value set there by hand does not last.

Each state directory supports one running executor. If its lock is held, both
`run` and `run --once` print the conflict and exit with code 5. For the local Host,
Quasar adopts an identifiable executor or waits for the lock to become available
before launching a replacement.

`Quasar.Host stop-clusters --config host.json` asks the Gateway of every cluster whose
Gateway this Host runs to shut down with a save, and waits for it. The systemd stop unit
runs it at logout and machine shutdown.

The optional `command` listener is the Quasar-to-Host control seam. It accepts only an
HTTP loopback origin and bearer authentication from the named environment variable; the
raw token is never stored in either JSON file. Quasar uses it for Host status and durable,
idempotent attachment updates. Operators can inspect the same contract directly with
`Quasar.Host status --url URL --token-env ENV` or apply an attachment file with
`Quasar.Host attachment apply --url URL --token-env ENV --file FILE`. Apply the designated
Gateway's desired state with
`Quasar.Host gateway apply --url URL --token-env ENV --file gateway.json` or the durable
Quasar API route above. The versioned `GatewaySpec` binds the cluster and On/Off goal to an
immutable bundle-manifest hash, config revision, reserved ports, and provenance-marked run root.
Host persists the level-triggered spec before reconciling it, re-adopts an exact matching process
after restart, and refuses to stop or replace a process whose recorded identity does not match.
The Quasar API accepts `goal: Off` only after Gateway reports phase `Down` and a clean-shutdown
marker; emergency recovery uses a separate audited path rather than weakening this gate.
The marker must not predate the current shutdown start. Before it records shutdown proof
or stops the Gateway, the reconciler also requires the CleanShutdown snapshot recorded with
that marker to list nothing dirty, because a forced or emergency stop sets the same marker. Host also refuses an Off spec
that differs from its running deployment, an executable hash mismatch, or a launch
whose process identity was never committed. Direct Host actions through Quasar clear
previous shutdown proof. Calling Host directly is an operator action outside Quasar's
lifecycle gate and requires independently establishing shutdown safety.
Host must advertise `gatewayStopFencing: true` before Quasar initiates shutdown.
Quasar binds teardown to the PID and launch timestamp observed before checking Gateway
clean Down. Host echoes that identity as `completedStopFence` only after confirming
the process is gone. A replacement process is never stopped by the earlier request.
For direct Host CLI/API Off requests, include `stopFence` with `processId` and
`launchedAt` from Host status; a live process cannot be stopped without a matching
fence. Old Hosts are refused with `gateway_stop_fencing_unavailable`.

The retained, currently disabled node actualizer verifies the pinned manifest SHA-256 and every file hash,
then uses its per-slot immutable spawn specifications. Host remembers each file that matched its pin and
hashes it again only when its size or modification time changes, or after a Host restart; Gateway
spawns share the same check. Each specification declares the
slot, node ID, role, bundle-relative executable, arguments/environment, reserved ports,
and ready timeout. Host writes the launch intent before starting the process and records
PID, process start time, executable identity, attempt, and bundle revision afterward.
Those records let a restarted Host re-adopt an exact process without parenting it.
The ready timeout runs on the system uptime clock recorded at launch, so a wall-clock
step neither cuts a loading node short nor extends its deadline.

PID existence is not readiness. Host passes `QUASAR_CLUSTER_READY_PATH` and the stable
cluster/slot/attempt identity to the node. After Gateway registration and plugin readiness,
the planned integration requires the node to atomically write a versioned receipt at
that path with the same identity plus
its node ID, registry epoch, endpoint, and PID. Host reports `Spawning` until the receipt
matches. Automatic kill requires the exact launch record and, for a ready node, the
Gateway-requested node ID and epoch. A slot goal of Kill that names no incumbent (the
Registry's emergency shutdown) stops whatever runs in that slot. The released node plugins do not yet write this
receipt. A mismatched process identity or occupied reserved
port is reported as `unmanaged_conflict`; Host leaves the process untouched.

When a recorded node process is gone, Host reports the slot `Gone` if the node wrote exit
code 0 into its receipt right before exiting (a finished drain) or if the machine has
rebooted since the launch (Linux boot ID; Windows uptime). Any other exit is `Failed` with
`process_exited:<code>`, or a bare `process_exited` when the node recorded no code. Only
failures count toward the Gateway's spawn backoff and its `globalSpawnFailure` halt, so a
reboot of the whole fleet no longer blocks respawns for 10 minutes.

## Current Gateway commands and operation recovery

`POST /api/v1/clusters/{name}/commands` accepts `{ "action": "save-all" }` and
requires cluster-manage access and an `Idempotency-Key`. GUI actions use the same
command service. Supported actions are `save-all`, `shutdown`, `gateway-restart`,
`config-set`, `node-close`, `node-kill`, `wa-move`, `wa-swap` (SE-2097: the swap onto the warm
standby World Authority, `{"maxFreezeSeconds":30}`), `kick`, `ban`, `unban`, `chat`
and `trigger`. `parameters` contains the current pinned Gateway request DTO;
`target` identifies a slot, player or maintenance task as appropriate.

For example, write `{ "action": "config-set", "parameters": { "expectedRevision": 4,
"slots": [] } }` to a JSON file, then invoke Bootstrap's `cluster command NAME FILE`
with the usual connection/auth options and `--idempotency-key KEY --wait`.
Slots are upserted; load current config before editing.
`cluster events NAME --cursor N --limit 100` and `cluster chat-history NAME` expose
cursor-based observation. JSON command input also accepts `-` for standard input.

Gateway operations remain Running on HTTP 202. Quasar persists the remote ID and a
stable forwarded key before sending, resumes after restart, and records the remote
terminal result. A transport outage leaves the outcome pending. Keep the original
Gateway URL while an operation is pending. Local `goal` success means the desired
state was saved; query `lifecycle` separately for actual convergence.
Reconciler-initiated shutdown uses this same journal. A new On goal waits with
`shutdown_pending` until an outstanding shutdown finishes.
When Quasar has verified clean Down and the Host's matching fenced process stop,
it also completes pending shutdown records for that Gateway with
`confirmation: clean-shutdown-proof`. This handles a lost final remote acknowledgement,
including recovery after a Quasar restart; missing or mismatched stop proof leaves the
operation pending. Other operations still require their remote terminal result.
Per-cluster gates serialize
worker lifecycle effects, catalog goal/spec edits, command submissions and remote
operation polling. They do not replace future fenced execution or distributed leases;
avoid out-of-band Host actions and manual lifecycle-file edits during an operation.

The host's local process adoption and exact-incarnation execution remain available
for development tests. Automatic node actualization is disabled with
`executor_contract_unavailable`: cluster v1.0.3 publishes NodePlan but no public
versioned executor report contract. The legacy registry heartbeat is not used.
Packaged lifecycle integration and live executor acceptance remain pending.

## Cluster Agent identity and node observations

`GET /api/v1/clusters/{name}/fleet` (CLI: `cluster fleet NAME`) joins a single
Registry status snapshot with Agent telemetry. Matching requires the exact cluster ID,
slot, node ID and positive 64-bit epoch. Missing identity or multiple claimants yields
no matched Agent. Registry player/admission, node state and leases remain authoritative.
Disconnected telemetry never changes the cluster's desired state.

The Agent publishes `clusterSlot` and `clusterEpoch` in hello/snapshot messages. Cluster
processes use a random lifetime Agent ID, preventing PID reuse from reusing Agent state.
The retained development launcher supplies `QUASAR_CLUSTER_SLOT`,
`QUASAR_CLUSTER_ATTEMPT` and `QUASAR_CLUSTER_READY_PATH`. If the runtime writes the
existing readiness receipt, the Agent checks schema, cluster, slot, attempt and PID
before reading its Registry-issued node ID and epoch. Epoch zero means unknown; it is
never derived from entity IDs. The v1.0.3 package does not publish this receipt; runtime identity integration
remains pending. `CLUSTER_NODE_EPOCH` must not be used as the Registry incarnation. Agent observation alone is not a prerequisite
for cluster operation.

Profiler samples, live plugin statistics and logs use a filesystem-safe hash of
cluster/slot/node/epoch. Plugin statistics history is kept per cluster
(`Magnetars/cluster-stats-<hash>/plugin-stats/`), so a label's rows from all nodes
form one history. Unknown incarnations additionally include the process Agent ID.
Chart metrics are kept per slot instead, under a hash of cluster/slot
(`Magnetars/cluster-slot-<hash>/analytics.jsonl`), so node replacements and Quasar
restarts keep one slot history. The Discord analytics export reports one entry per slot.
Existing standalone history retains its original server key. Plugin configuration
snapshots and edits are bound to a connection; reconnecting clears prior snapshots,
and an editor from the old connection cannot apply to its replacement. The Plugins page
lists each deployed cluster once instead of once per node; the log selector displays
cluster/slot/node/epoch labels.

The cluster page opens on **Overview**, with current health, a Gateway/node/World
Authority map, resource totals, service addresses and expandable runtime details.
Separate views group **Nodes & players**, **Partitions**, **Events**, **Maintenance** and
**Settings**; lifecycle controls remain available across views. See
[Cluster health overview](ClusterOverview.md) for sources, freshness and CPU units.
Tabs beyond Overview unlock after a successful Gateway admin capabilities check,
independently of the desired cluster state, and are greyed out while that connection
is unavailable. A stopped deployed cluster retains **Offline maintenance and
recovery** beneath Overview so its Host-based recovery tools remain accessible.
The **Nodes & players** view shows planned slots (host, role, goal and
observed state), registered nodes, performance and players.
Slots without a registered node remain visible. Process telemetry, plugin runtime
state, statistics/profiler snapshots,
recent logs and a capped event history remain available in the node details and tabs.
Drain and force removal use the shared command service; force removal is in the
node's More menu and includes the displayed epoch. Clusters with goal Off
do not show Gateway connection warnings when the Gateway is offline; recovery and
other actionable errors remain visible.
Profile and world-template links reuse the existing catalogs. Applying those references,
generating boot images and converting worlds remain part of packaged provisioning.

## Cluster plugin configuration status

**Settings → Cluster settings** edits **Server name** and shutdown grace
period (0–3600 seconds). The Server name is used in Quasar; the grace period
is used on the next managed shutdown. Save these with
`PUT /api/v1/clusters/{uniqueName}/administration`. Clean shutdown and
activation proofs remain valid after these settings change.

**Stage selected profile** prepares every Host and records the selected profile
for the pending deployment. Apply it from **Maintenance → Pending update**
during full downtime. Until activation finishes, the active profile and content
checks remain unchanged. Quasar records a hash of the selected profile at
preparation time and refuses to begin activation if that profile is changed or deleted;
stage the selection again after editing it. A staging that fails or is refused because
the profile changed during it keeps the changes staged before it (hot spares, plugin
configuration, world files, names), and the next staging builds on them. Only selecting
a cluster package discards them. The API equivalent is
`POST /api/v1/clusters/{uniqueName}/config-profile-preparation` with
`{"configProfileId":"..."}`. Both endpoints require cluster management and
config editing permissions. A profile's plugin selection can be read and replaced with
`GET` and `PUT /api/v1/config-profiles/{profileId}/plugins`
(`[{"pluginId":"...","displayName":"...","selectedVersion":""}]`; an empty version is
the hub's current commit). Reading needs view access, changing needs config editing.

Guided setup (`POST /api/v1/clusters/setup`, `"defaultPlugins"` defaults to `true`)
adds the default server plugins Bugfixes (`bugfixes`) and Performance
(`454B0F55-C727-4DAB-B1A9-5AE6050A0932`) from Magnetar Hub, with their default
settings, to the cluster's copy of the profile. The list lives in
`Quasar/Services/QuasarDefaultPlugins.cs`. A profile records the defaults it was
offered in `offeredDefaultPlugins` and is never offered them again, so a removed
default stays removed. For an existing cluster whose selected profile lacks them,
**Cluster settings** offers **Add to profile** and **Don't offer again**.

**Hot spares** with **Stage hot spare change** prepares a deployment with a
different number of hot spares. A spare is an extra regular slot of the approved
node inventory, so Quasar adds or removes spare slots in the saved specification
(placed like guided setup places them) and prepares it on every Host. Apply it
from **Maintenance → Pending update**: the update stops the fleet cleanly,
activates the new inventory and starts the cluster again. The API equivalent is
`POST /api/v1/clusters/{uniqueName}/hot-spares-preparation` with
`{"hotSpares":2}`, with the same permissions.

A **standby World Authority** (SE-2155) is a second World Authority slot,
`world-authority-standby`, on the World Authority's host: the next free backend
port above the World Authority's and the next free control port below its own,
and the next catalog slot. Both World Authority slots start parked and the first
one is promoted; the other one waits, booted, until the Gateway swaps the World
Authority onto it or the World Authority dies. A roll restarts the parked standby
on the candidate, so a swap after the roll moves the World Authority onto the new
build, and the old slot comes back as the standby on the old one. Stage it with
`POST /api/v1/clusters/{uniqueName}/standby-world-authority-preparation` and
`{"standbyWorldAuthority":true}` (`false` removes it), with the permissions of a
hot spare change, and apply it with the stopped-fleet update. It needs a cluster
release with `managedStandbyWorldAuthority`. The Host keeps a parked standby past
its ready deadline and starts the deadline when it is promoted. A spawning node
copies its mod Storage from the World Authority slot that serves, or else served
last. Removing the standby slot after it served last drops its mod Storage.

**Regular nodes** with **Stage regular node change** prepares a deployment with
a different number of regular nodes on one host machine, keeping the world. The
host's hot spares stay as they are: its first slots serve and the spares follow
them, so a growing host turns its first spare into a regular node and adds the
spare after it, and a shrinking host turns its last regular slot into the spare
and removes the slots after it. Existing slots keep their node ids, ports and
catalog slots. Apply it from **Maintenance → Pending update** like a hot spare
change. The stopped-fleet update ends every node cleanly first, so the world's
partitions are all saved; the cluster then loads them on the new set of nodes,
and a live node of the same host serves the saves of a removed slot. The API
equivalent is `POST /api/v1/clusters/{uniqueName}/regular-nodes-preparation` with
`{"regularNodes":6}`, plus `"hostId"` on a cluster with more than one host
machine; the CLI is `Quasar cluster regular-nodes-prepare NAME COUNT [HOST]
--idempotency-key KEY --timeout 600`. The staging prepares every Host before it
answers, which takes longer than the CLI's default 30 s timeout; a request that
times out is cancelled and stages nothing.

`POST /api/v1/clusters/{uniqueName}/names-preparation` with
`{"serverName":"...","worldName":"..."}` prepares a deployment with new in-game
names; a blank or missing name stays as it is. The update writes the world name
into the world's `SessionName` as well, and the cluster's profile patch keeps its
settings and mods, so unstaged profile edits don't come along. The names stay
staged until the next activation: selecting a cluster package or staging the
profile afterwards keeps them, also after a failed staging. Only a cluster from
before profile patches needs a profile staging for `SessionName`. Staging the
profile again (`config-profile-preparation`) picks up its Message of the Day. Both
apply from **Maintenance → Pending update** like hot spares.

**World files** stage mod configuration that lives in the world's `Storage` folder
(for example Modular Encounters Systems' `Storage/1521905890.sbm_ModularEncountersSystems/Config-*.xml`)
as a new revision of the cluster's world seed. `POST /api/v1/clusters/{uniqueName}/world-files-preparation`
with `{"files":[{"path":"Storage/<mod folder>/<file>","content":"<base64>"}]}`, or
`./Quasar cluster world-files-prepare NAME FOLDER --idempotency-key KEY` where `FOLDER` is laid out like
the world's `Storage` folder. Paths must be under `Storage/<mod folder>/`; at most 1000 files and 16 MiB.
Quasar reads each Host's copy of the active seed (`GET /host/v1/deployment-worlds/{sha256}`, Host
executors from this release on), sends only the added or changed files as a sparse world input, pins the
new seed in the specification's `worldFiles` and prepares every Host. Apply it from **Maintenance → Pending
update**. Activation copies the seed's `Storage/` files whose pins differ from the installed bundle's into
the Gateway's `runtime/world` and every node's `premade-world` and `Saves/<world>` (World Authority, regular
nodes and spares). Storage files the seed did not change are left as the mods wrote them, so later updates,
which keep the seed, neither revert nor reapply the files. `GET /api/v1/clusters/{uniqueName}/world-files`
lists the seed's `Storage/` files and their SHA-256.

`POST /api/v1/clusters/{uniqueName}/changes-preparation` with
`{"files":[…],"pluginConfigurations":[{"pluginId","configType","values"}]}` stages world files and plugin
configurations in one preparation instead of one each (SE-2868); either list may be empty. It answers 400
`invalid_world_files`, `invalid_plugin_configurations` or `invalid_changes`, and 409
`changes_preparation_conflict`.

The World Authority's mod Storage is canonical (#1281). Before each node process starts, the Host
(`ModStorageSeed`) builds the World Authority's world `Storage` from its `premade-world/Storage` with its
`Saves/<world>/Storage` files on top, and makes the starting node's `premade-world/Storage` and
`Saves/<world>/Storage` exact copies of it. `Saves/<world>/Storage` is created on a node's first start too,
because mods read world storage there from their first `LoadData` on (#1349). For a regular node it also makes
`data/Storage` (local and global mod storage) a copy of the World Authority's. A node's own writes do not
survive its restart. A Host whose bundle has no World Authority slot leaves its nodes' Storage alone.

The current deployment format preserves existing mutable worlds when activating
a new revision. Consequently, this control accepts profiles that differ from the
active profile only in max players, which the prepared Gateway admission
configuration applies. Changes to world settings, administrators, mods, or plugin selections are rejected with an
explanation. Profile staging does not replace the cluster world.

The one-server plugin-management requirement is specified in
[Cluster Plugins](ClusterPlugins.md). Common plugin artifacts and effective config
must be identical across the cluster, with centrally managed role-specific infrastructure.
The **Plugins** page lists a deployed cluster once, as "<name> (cluster)", next to the
standalone servers. Individual nodes are not listed and cannot be edited one by one.
Selecting the cluster edits the plugin schemas in the saved deployment preparation;
**Settings** on the cluster page links there (`plugins?cluster=<uniqueName>`). **Save and stage update** prepares the configuration
for all nodes; it does not apply settings to running Agents. Use **Maintenance → Pending
update → Apply pending update** for the full-downtime activation. Pending configuration
changes remain visible even when the cluster package is already current. Deployment
tools pick up the newly saved preparation and activation request automatically.
If no editable schemas are available, complete guided setup or prepare an imported
deployment first. Unsaved imported requests remain in the advanced deployment tools
until prepared. Cluster management permission and cluster access are required to save.
The API equivalent is `POST /api/v1/clusters/{uniqueName}/plugin-configuration-preparation` with
`{"pluginId":"...","configType":"...","values":{...}}`, which also needs configuration editing. `values`
replaces all of that configuration's values, so read the rest from the saved preparation first. A cluster that
has not run since guided setup can get its values before its first start: apply the update as usual. It takes no
backup, because there is no world yet, and it starts the cluster.

## Automatic updates during a daily cluster restart

Under **Cluster → Settings → Daily restart**, **Update the cluster, mods and plugins
during restart** defaults to on for new and existing schedules. The schedule itself
must be enabled. Turn the switch off to skip automatic checks. Saving an enabled
schedule with updates on requires cluster management and configuration editing.
The SDK operation `restart.schedule.save` accepts `schedule.autoUpdate`, defaulting
to `true`. Disabling global update checks also disables this automatic step.

After a clean stop and any configured network stability check, Quasar checks for a
higher release version, updated Workshop items and changed plugin commits. It can
update content independently of the release. Automatic daily updates combine the
verified staged deployment, queued content and available updates. A staged profile
switch uses the new profile's inventory. Newer Workshop versions and verified plugin
hub commits take precedence over older queued, staged or explicitly selected versions
for this deployment. The saved profile stays unchanged. An edited or missing staged
profile needs staging again. If a new plugin schema cannot carry over custom staged
values, preparation fails and the pending settings stay available for review.
Incomplete selections and raw imports need manual review.

**Maintenance → Pending update → Queue for next restart** also includes the prepared
deployment on a full manual cluster restart, or on a daily restart with checks off.
When checks are off it applies the prepared revision directly. A Gateway restart or
a separate stop and start does not consume the queue. **Cancel queued update** keeps
the deployment staged and holds automatic updates until it is queued again, applied
or replaced. The choice is stored with its revision in the cluster catalog. The SDK
operations `cluster.maintenance.queue-restart` and `cluster.maintenance.cancel-restart-update`
require cluster management, `uniqueName` and the prepared `revision`.

Quasar verifies the candidate on every Host, takes the update backup and activates
the deployment while stopped. The start still waits for **Start no earlier than**
and a stable network. The usual startup checks and automatic revert apply. Allow
extra time for downloads, preparation, backup and activation in your restart window.

Quasar records one attempt per run. Failed or interrupted preparation leaves the
current deployment selected for the normal start. An accepted update resumes from
the cluster catalog after a Quasar restart. See **Last run** for the outcome and
**Maintenance** for progress and any recovery steps.

## Cluster content update observations

The cluster page's **Maintenance** view includes a **Mod and plugin updates** expansion
panel, independently of whether its cluster package is current. It defaults to collapsed and opens automatically
when mod or plugin changes are available. You can expand or collapse it manually.
**Check content updates** refreshes observations; scheduled
checks use the existing `Quasar:Updates` enable/interval settings (15 minutes by default).
Repeated manual/API checks share a sweep and are limited to one per minute.

- Quasar checks the Workshop IDs in the cluster profile against the versions recorded in the
  active deployment. Each mod links to its Workshop changelog. When a deployment has no
  recorded version for a mod, Quasar compares against its first successful observation.
  Cluster profiles require MagnetarMod for guest lobby admission and teleporter permissions.
  Quasar restores its Workshop entry when a profile is saved or reloaded from disk.
- **Plugins:** Quasar reads exact `<Commit>` values from verified dependency metadata only
  after binding that snapshot and preparation to the active deployment revision. It retains
  those pins independently of candidate selection and compares them to Magnetar Hub's
  declared source commits. Repository changes or missing provenance show an explicit warning.
  The hub manifest file's Git SHA, description and displayed version are not plugin versions.
  Commit comparison links show source changes. Packaged cluster role plugins remain covered
  by cluster package updates, not the common-plugin monitor. The Quasar Agent and UI-plugin
  companions are pinned to Quasar's and Quasar Hub's sources, which this check does not look
  up, so they show an unavailable plugin manifest.
- **Failures:** partial Workshop/hub failures retain last successful observations and display
  errors with their observation times. They do not mark content current. A selected candidate
  cannot become the active comparison baseline. Imported deployments without verifiable local
  preparation provenance show their plugin inventory as unknown.

Observations and verified plugin inventories persist in `ClusterContentUpdates.json` under
the Quasar data directory. Keep it with normal Quasar backups. A damaged file pauses content
checks and shows an error; restoring the file and restarting preserves the original baselines.
Applying a deployment updates the comparison to its recorded Workshop versions on the next content check.

API: `GET /api/v1/clusters/{name}/content-updates` requires cluster-query access;
`POST /api/v1/clusters/{name}/content-updates/check` requires cluster-manage access.
Both enforce the credential's cluster allow-list. `GET`, `POST`, and `DELETE`
`/api/v1/clusters/{name}/content-updates/queue` read, replace, or clear queued observations;
mutations require cluster-manage access. The check batches all managed clusters
but returns only the requested cluster's observations. Results use the normal admin envelope.

**Queue mod and plugin updates** copies successfully checked changes into a persistent
pending request: Workshop timestamps for mods and source manifest commits for plugins.
Periodic checks leave those targets intact. Automatic restart staging prefers newer verified versions. Queuing again replaces the request
with the currently observed changes. The targets appear under **Maintenance → Pending
update**. Select **Stage queued content updates** to run the existing managed profile
preparation against the active profile. This requires configuration-edit permission
as well as cluster-manage access. It restages the whole profile, including its settings,
complete resolved mod list and plugin selection; review profile edits before staging.
Unchanged root settings may retain nondefault values. Profile staging rejects changes
to network/dedicated-server root settings other than administrators; it does not require
existing root settings to match factory defaults.
Manual staging checks queued Workshop timestamps before and after downloading and checks each
queued plugin commit against Magnetar's export. An unavailable item, moved timestamp,
removed selection or different exported commit fails staging and keeps the queue.
Refresh observations and queue again when upstream targets change; historical Workshop
downloads are not supported. Successful preparation on every Host atomically clears
the matching queue and records the candidate. Then select **Apply pending update** for
the existing backed-up, full-downtime activation workflow. Staging the active profile
through the profile selector or `config-profile-preparation` API performs the same checks.
Unprepared targets remain blocked. Remove queued content changes to apply a prepared
configuration/release update on its own. Queuing
and removing content preserve clean-shutdown proof and never contact Hosts. Stale
observations from another active deployment cannot be queued.

Changes appear in the bell and reach each authorized browser push subscription, with a link
to the affected cluster's content panel. Checks do not download mod/plugin payloads, change
deployment pins, restart nodes, block player admission or apply updates. Managed profile
preparation freezes downloaded byte inventories and plugin bundles using the released
Magnetar export and cluster profile-migration contracts. Rolling replacement and a pooled
versioned content cache remain outside this full-downtime workflow; see the
[content update plan](https://git.cometworks.se/CometWorks/clustering-plan/src/branch/main/Plan/ClusterContentUpdatesPlan.md).

## Cluster release staging and selection (Linux)

Quasar checks the latest published cluster release on the configured update interval
(15 minutes by default) when update checks
are enabled and at least one cluster has a selected package. A different release
identity from that selected pin lights the top-bar update bell, opens the affected cluster page,
and appears under **Settings → Updates → Cluster packages** for users with access
to that page. Public `CometWorks/cluster` releases are checked without a token.
When configured, the shared GitHub update token is used for higher rate limits
and access to private releases. The Updates page also has a manual
**Check cluster release** button with the same refresh icon as **Check Magnetar**. These interval and button checks only notify. The [daily restart](#automatic-updates-during-a-daily-cluster-restart) can apply updates during its stop. The comparison is against the
selected package, which may differ from the active deployment.

For an already registered cluster, discover the latest published package and explicitly
stage its version and archive SHA-256 on the Quasar worker host:

```bash
./Quasar cluster package-release production --url https://quasar.internal
./Quasar cluster package-stage production 0.1.0 <sha256-from-release> \
  --url https://quasar.internal --idempotency-key stage-production-0.1.0 --timeout 900
```

Equivalent API: `GET /api/v1/clusters/{name}/package-release`, then
`PUT /api/v1/clusters/{name}/package` with `{ "version": "1.0.3", "sha256": "..." }`
and `Idempotency-Key`. Discovery needs cluster-query access; staging needs
cluster-manage access. Both enforce the principal's cluster allow-list. The existing
GitHub update credential is optional for public `CometWorks/cluster` releases;
private releases require repository read access. Asset downloads use GitHub's
release-asset API, with authentication when a token is configured.

Staging waits for verification and returns a durable operation record, including the
installation receipt on success. Allow a longer HTTP timeout for cold downloads.
Retry an interrupted request with the same key and identical body; a completed
request replays its recorded outcome. Use a new key to retry a recorded failure or
revalidate staged files. Cancellation leaves the operation resumable by resubmission;
it is not automatically retried by the Gateway-operation background reconciler.

Packages are staged under `<quasar-root>/ManagedRuntime/Tools/Cluster/<version>/` using
Quasar's managed-runtime directory convention, with `installation.json` and the
original `cluster-<version>/` directory. The receipt records release/asset IDs,
archive SHA-256, source commit, package path and every extracted file hash. A repeat
stage with a new key revalidates the installation. Corrupt, changed or incomplete
versions fail closed and are never overwritten. Failed/cancelled extractions are
removed; a process crash may leave an unused `.stage-*` directory that can be removed
while staging is idle. Staging serializes within the worker without holding up unrelated admin operations; installations are
promoted by a same-filesystem rename without overwriting an existing destination.

After staging, select the package for future provisioning of this cluster:

```bash
./Quasar cluster package-selection production --url https://quasar.internal
./Quasar cluster package-select production 1.0.3 <sha256-from-release> 0 \
  --url https://quasar.internal --idempotency-key select-production-1.0.3
```

`GET /api/v1/clusters/{name}/package-selection` returns the current `revision`,
`selection`, `verified` and `errorCode`. With no selection, revision is `0`, selection
is null and verified is false. `PUT` on the same route accepts
`{ "version": "1.0.3", "sha256": "...", "expectedRevision": 0 }` and requires an
`Idempotency-Key`. Use the revision returned by GET, not a guessed revision. Reads
require cluster-query access; writes require cluster-manage access, with the same
cluster allow-list enforcement as staging.

Selection revalidates the local receipt, manifest identity and every package file
without contacting GitHub. Only verified staged packages can be selected. The catalog
persists version, archive SHA-256, source commit, selection revision and retry key in
`cluster.json`; no client-supplied filesystem path is accepted. Concurrent changes use
compare-and-swap. A stale revision produces a durable Failed operation with
`package_selection_conflict`; read the current selection and submit a new request/key.
Missing or invalid files also fail without changing the selection. Selection survives
worker restart, and a retry after an interrupted catalog write does not increment the
revision twice or overwrite a newer selection.

GET verifies the current files again and reports `cluster_package_missing` or
`cluster_package_invalid` when verification fails. Replaying a completed mutation
returns its historical result; it does not prove the files remain valid. Query selection
for current verification. Both selection and verification work offline after staging.

The selected package is a candidate for future provisioning, not an active deployment.
Selection preserves the current goal, Gateway specification and lifecycle request
identity. These operations do not activate a package, alter a running cluster,
provision a remote Host, or install the external DS/Magnetar/Direct Transport
requirements. Cluster plugins are included in v1.0.3. The release manifest is not
compatible with the retained executor bundle manifest described above. See the
[continuation plan](Phase4IntegrationPlan.md) for lifecycle and upstream requirements.

## Cluster dependency provisioning (Linux)

Quasar can now pin and copy the installed DS, its Content tree, Magnetar, a compiled
Direct Transport bundle and common plugins with their resolved native assets into a separate dependency installation. This prepares inputs
for a future deployment. It does not start the cluster or modify the shared runtime.
The input directories are configured on the worker; API callers supply hashes and
revisions, never arbitrary filesystem paths.

Install DS and Magnetar using the existing managed-runtime workflow first. The snapshot
uses the runtime resolver's installed DS64 path plus its sibling `Content` directory,
and the configured Magnetar install root. This path requires the current Linux layout
(`MagnetarInterim.bin` and `Libraries/MagnetarInterim/PluginSdk.dll`). Provisioning does
not invoke the standalone updater or silently download a newer dependency. Copying the
full DS/Content tree requires sufficient additional disk space.

Build Direct Transport once from an explicit source commit, using the repository helper:

```bash
bash scripts/package-cluster-direct-transport.sh /path/to/direct-transport \
  <exact-40-character-commit> /path/to/DedicatedServer64 /path/to/Magnetar \
  /path/to/artifacts/DirectTransport
```

The helper requires Git, the .NET 10 SDK, Python 3 and standard Linux tools. It builds
committed source in a temporary directory, disables post-build deployment and refuses
to overwrite an existing output. The artifact contains `DirectTransport.dll`, its
`LiteNetLib.dll` dependency, and both `DirectTransport.xml` and `DirectTransport.dll.xml`
with the exact source commit and `CoreCLR`/`Linux` runtime metadata for the net10.0 Linux
build. Current Magnetar reads the first manifest, with the second naming convention as
a fallback. Provisioning rejects unsupported runtime metadata such as `NETCoreApp`.
Rebuild and stage a new candidate for older bundles; do not edit an immutable snapshot.
No node builds this artifact independently.

Export compatibility and common plugins from already resolved Magnetar caches for the
selected runtime. Supply the exact, commit-pinned hub descriptor and its matching cache
directory (containing `manifest.xml`, `Bin/plugin.dll` and resolved assets):

```bash
python3 scripts/package-cluster-plugins.py \
  --plugin /path/to/pinned/DotNetCompat.xml /path/to/cache/DotNetCompat \
  --plugin /path/to/pinned/LinuxCompat.xml /path/to/cache/LinuxCompat \
  --output /path/to/artifacts/CommonPlugins
```

Repeat `--plugin` for every common plugin. The exporter performs no downloads, builds
or server starts. It copies the compiled DLLs and resolved assets, rewrites runtime asset
paths to stay inside each bundle, and retains the source/cache metadata for provenance.
It rejects unpinned descriptors and links; publication is atomic and never replaces an
existing output. The operator must supply a matching cache built for the selected game
and Magnetar; content hashes alone cannot establish binary compatibility or source provenance.
Do not use `NativeWrapperCache` as the native dependency input: generated wrappers are
not the downloaded runtime payload.

Configure both artifact directories in worker `appsettings.json`:

```json
{
  "Quasar": {
    "ClusterDependencies": {
      "DirectTransportDirectory": "/path/to/artifacts/DirectTransport",
      "CommonPluginsDirectory": "/path/to/artifacts/CommonPlugins"
    }
  }
}
```

After selecting a cluster package, inspect the dependency candidate and current selection:

```bash
./Quasar cluster dependency-candidate production --url https://quasar.internal --timeout 900
./Quasar cluster dependencies production --url https://quasar.internal --timeout 900
```

Candidate inspection hashes all input files and executable flags. It returns a
`manifestSha256`, `packageSelectionRevision`, Direct Transport commit, file count and
byte count. Create `dependencies.json` from those results; use the current dependency
hash from `dependencies` for `expectedDependencySha256`, or null for the first selection:

```json
{
  "manifestSha256": "<candidate hash>",
  "expectedPackageRevision": 1,
  "expectedDependencySha256": null
}
```

```bash
./Quasar cluster dependencies-stage production dependencies.json \
  --url https://quasar.internal --idempotency-key dependencies-production-1 --timeout 900
```

API equivalents are `GET /api/v1/clusters/{name}/dependency-candidate`, and GET/PUT
`/api/v1/clusters/{name}/dependencies`. Query/manage policies and cluster allow-lists
apply as for package selection. PUT returns a durable operation. It rechecks the approved
hash, copies and verifies the bytes, then checks both catalog selections before attaching
the result to the cluster. Changed inputs fail without replacing the previous selection.
Package/dependency selection conflicts are durable failed operations; read the current
state and use a new request/key. Replaying a completed operation returns historical results.

Installations live under `<quasar-root>/ManagedRuntime/Tools/ClusterDependencies/<hash>/`:
`manifest.json` binds the selected cluster package and every dependency file, and
`payload/` contains `DedicatedServer/{DedicatedServer64,Content}`, `Magnetar` and
`DirectTransport` and `CommonPlugins`. Schema 2 requires both compatibility plugins,
their native libraries, pinned source metadata, contained local asset paths and complete
common-plugin dependency IDs. Old schema-1 snapshots remain on disk but must be replaced
by a newly approved schema-2 candidate before use. Promotion is atomic. Copies share no writable files with the inputs.
Symbolic links and incomplete payloads are refused; inputs are limited to 200,000 files
and 100 GiB. Cancellation cleans up staging; a process crash can leave an unreferenced
`.stage-*` directory. Remove those only while provisioning is idle.

The cluster catalog stores `dependencyManifestSha256`. Changing package selection clears
that candidate dependency selection while retaining the old installation on disk. GET
`dependencies` revalidates the selected package, manifest and copied files offline; a
bad or missing installation reports `verified: false` and `cluster_dependencies_invalid`.
Existing snapshots can be reused after source directories change or disappear. Provisioning
preserves the cluster goal, Gateway spec and lifecycle request identity.

These content pins prove which bytes were prepared, not runtime compatibility. The released
v1.0.3 launcher still selects Direct Transport from source/hub and warms compatibility plugins.
An upstream source follow-up adds `DIRECT_TRANSPORT_BINARIES`, pointing at the selected
snapshot's `payload/DirectTransport` folder, with `DIRECT_TRANSPORT_SOURCE` unset. It copies
the compiled bundle into each node's local plugins and refuses invalid metadata or conflicting
transport inputs. Managed Host generation wires these paths into launches; v1.0.3 does not support them.
Consume a verified future package containing that CLI change; do not patch a staged package.
The follow-up also accepts `CLUSTER_COMMON_PLUGINS`: copies the frozen common bundles,
disables hub/dev/mod sources, leaves compatibility selection to Magnetar's core loader,
and uses `-noupdate` even for the warm-up node. Portable Host transfer and runtime
admission are implemented by the managed deployment flow below. Do not point a running cluster at the shared input directories or count this receipt as readiness.

## Host deployment preparation (Linux)

Export the selected verified package and schema-2 dependency snapshot through the
cluster-manage-authorized `GET /api/v1/clusters/{name}/deployment-inputs`, or:

```bash
./Quasar cluster deployment-inputs production --url https://quasar.internal --timeout 900 \
  | jq '.data' > deployment-inputs.json
sha256sum deployment-inputs.json
dotnet Quasar.Host/bin/Debug/net10.0/Quasar.Host.dll deployment prepare \
  --file deployment-inputs.json --sha256 <the-file-hash> --directory /path/to/host-deployments
```

This is a local preparation command, not a service start. The source directories must
be present at the exported absolute paths on the Host. It verifies the approved input
document, the complete file lists/hashes/executable flags, package/dependency identities
and plugin assets, then copies into `<directory>/<input-file-hash>/` atomically. It never
overwrites an existing deployment. Repeating the command verifies existing copies and
works even after the source directories disappear. Changed bytes or unexpected files
fail verification; interrupted copies are not promoted. Transfers between hosts are not
implemented by this command.

The result contains `Package/`, `Dependencies/`, `inputs.json` and
`launch-environment.json`. The environment binds DS/Magnetar, compiled transport,
common plugins and Gateway/tool/plugin paths to the prepared copies and clears source,
extra-plugin and hub overrides. This prepares deployment inputs; it does not change the
catalog's active revision, attach an executor, start any process or prove readiness.
Managed configuration/activation below supplies writable runtime directories, synchronized
plugin configuration and fenced admission.

Export and Host preparation require a package containing the verified
`cli/deployment-capabilities.json` marker (`schemaVersion: 1`, `frozenPluginBundles: true`).
The upstream build scripts now package that marker with the supporting CLI. Published
v1.0.3 lacks it and is refused for this deployment path; a future verified upstream
release is required. Existing release artifacts are never patched in place.

### Managed cluster preparation and activation

`Quasar.Host deployment configure --installation DIR --file SPEC --sha256 SHA256
--host HOST --world SEED --directory CONFIG` invokes the verified package's
nonlaunching preparation command. All Hosts use the same approved specification and
world-file hashes; each gets its own manifest and writable run root. The package's
`docs/ManagedDeployment.md` describes the specification. Conversion uses its shipped
`cli/managed_deployment.py --installation DIR convert --source WORLD --destination NEW`.
Existing worlds are never automatically wiped or refreshed.

Activate a prepared local manifest with `Quasar.Host deployment activate --url URL
--token-env ENV --file ACTIVATION.json`. The authenticated Host endpoint is
`PUT /host/v1/deployments/{clusterId}`. Activation requires every recorded local process
to be stopped, checks the expected prior manifest hash, verifies files and journals the
attachment/Gateway transition for restart recovery. It does not start a process.

`DELETE /host/v1/clusters/{clusterId}?sha256=BUNDLE_SHA256` (CLI `Quasar.Host cluster detach
--url URL --token-env ENV --cluster ID [--sha256 BUNDLE_SHA256]`) detaches a deleted cluster: under
the execution gate it checks the active bundle hash, Gateway goal Off, no unfinished activation,
restore or online backup, and every node and Gateway process verifiably stopped, then moves the
attachment, Gateway spec and activation journal to `state/detached/<timestamp>-<clusterId>/`, so
the Host loop no longer polls it. Runtime data, launch records and snapshots stay; `ClusterStorage.md`
says what the deleted cluster's retention removes later. Attachments from
`host.json` are refused; remove them there. Repeating it is a no-op. Hosts report the route with
`clusterDetach: true` in their status; Quasar's cluster deletion calls it on each Host after the
definition is archived and logs a warning when a Host cannot detach.

Quasar's `GET/PUT /api/v1/clusters/{uniqueName}/deployment` inspect/activate a revision
across Hosts. CLI equivalents are `cluster deployment NAME` and
`cluster deployment-activate NAME REQUEST.json --idempotency-key KEY`.
Activation requires goal Off and clean-Down proof for an existing deployment, or an
activation proof when the Gateway has not run since the last activation. The
request includes `expectedRevision`, `revision`, and `hosts`; each host names `hostId`,
`commandUrl`, `tokenEnvironmentVariable` and its Host `activation` request. Each local
activation names `clusterId`, `expectedBundleManifestSha256`, `bundleManifestPath`,
`bundleManifestSha256`, `gatewayUrl`, and `executorTokenEnvironmentVariable`.
Exactly one returned Host manifest must own the Gateway. Quasar commits active identity
after all Hosts acknowledge; retries reuse their durable activation receipts.

The Gateway's Steam frontend needs Valve's `steamclient.so`. The cluster release cannot ship that
file and a cluster machine usually has neither Steam nor SteamCMD. Guided setup and conversion
therefore send the copy from Quasar's managed SteamCMD (`linux64/steamclient.so`) to the Gateway Host,
which verifies its SHA-256 and stages it with an atomic rename at `<state>/steamclient/steamclient.so`.
The Host puts that folder first on the `LD_LIBRARY_PATH` of the Gateway and relays it starts. The
Steam API tries that path before `~/.steam/sdk64`, which the Host leaves alone: on an account with a
Steam client it links to the client's own build, and the account's games load whatever is there.
Hosts before SE-2926 staged the copy in `~/.steam/sdk64` and left it there. If Quasar has no copy,
setup continues and logs that the Gateway only starts when the Host account already has
`~/.steam/sdk64/steamclient.so`. An older Host without this capability is refused
until its per-machine update timer installs the Host binary bundled with the active
Quasar web release. The timer checks every 15 minutes. Existing remote enrollments
without a timer need one final reinstall through **Hosts → Add cluster machine**.
The local Host on the Quasar machine has no timer: Quasar restarts it from the
active web release. The cluster package pin does not select the Host binary.

The Host reads the Gateway's stdout and stderr, prefixes each line with `[gateway CLUSTER]`
and writes it to its own output. It keeps the last 20 lines, each cut to 300 characters.
When the Gateway exits, the Host reports `process_exited:exit_code=N` and those lines.
The cluster detail panel shows them under **Last Cluster Registry process output**, below
the `gateway_start_failed` reconciler status, so a failure like a missing `steamclient.so`
is visible without the Host's log.

On Linux the Gateway appends both streams to `gateway.log` in its run root, and the Host
follows that file. The Gateway keeps running through a Host restart, and the new Host
follows its `gateway.log` from where the file ends, so its lines keep reaching the Host's
output. Lines written while no Host ran are only in `gateway.log`. The Host rotates
`gateway.log` the same way as `host.log`: at 64 MB, keeping `gateway.log.1` to `gateway.log.3`.
The exit of a Gateway started by an earlier Host is reported as plain `process_exited`,
with its last lines. A Gateway started by the Host of Quasar 1.6.0.25 or older wrote into that
Host's pipes, and its output is lost until it restarts; the new Host says so once, in a
`[gateway CLUSTER]` line. On Windows the Host still reads the Gateway through pipes, and
after a Host restart a still running Gateway's output is lost until it restarts.

Executor credentials are separate from Query/Manage credentials. The scoped Gateway
token file gives each credential scope `Executor` and name equal to the Host ID.
Host polls every 1–15 seconds, within the 60-second executor lease. Gateway credentials
are enforced on loopback when configured. Hosts resolve secret environment references
only at launch; generated manifests never contain credential values.

These contracts require coordinated upstream releases. Portable transfer, cluster config
editing and backup/update workflows are implemented; full live acceptance remains a
release gate. Verified preparation alone does not establish a working cluster.

Cluster deployment commands now include `cluster create REQUEST.json`,
`cluster deployment-prepare NAME REQUEST.json`, `cluster deployment-activate NAME REQUEST.json`,
`cluster gateway-recover NAME`, `cluster recover NAME REQUEST.json`, `cluster backups NAME`, `cluster backup NAME REQUEST.json`,
`cluster restore NAME REQUEST.json` and `cluster restore NAME SNAPSHOT_ID [--dependencies current|backup] --wait`.
The last one (`POST /api/v1/clusters/{id}/restore/run`) prepares fresh credentials and restores in one
operation that runs apart from the request: the call answers at once with the Running operation,
`--wait` follows it for up to 4 hours by default (`--wait-timeout`), and a client that stops waiting
does not cancel it. Run again after a Quasar restart, it resumes an interrupted restore of the same
backup with its original preparation. With the current dependencies (the default), the
restore is refused when the preparation made for them carries another plugin configuration schema
or defaults than the backup's: those plugin builds would refuse the backup's configuration and
every node would restart in a loop (SE-2031). `--dependencies backup` brings back the builds the
backup ran. Mutations except catalog creation require an
idempotency key. Inspect the operation and lifecycle status separately from command acceptance.

For cross-host preparation, `Quasar.Host deployment export --installation DIR --file PACKAGE.tar`
produces a portable verified installation. Transfer it with the normal authenticated host
transport, then run `Quasar.Host deployment import --file PACKAGE.tar --sha256 INPUTS_SHA256 --directory DIR`.
The hash identifies `inputs.json`, including every expected payload hash, rather than the tar
container. Source absolute paths remain provenance; imported launch paths point to the new
installation. Transfer world seeds separately; packaged preparation verifies them against the
common specification's `worldFiles` checksums before producing an execution bundle.

Cluster backups use `Quasar:BackupDirectory` under `Clusters`. Automatic-marked backups use
existing server-backup retention settings. The Server rule's interval runs from the cluster's newest backup of
any kind, so an update's own backup defers the next scheduled one by an hour (SE-2157). Manual backups are retained. Snapshot and restore
require stopped managed processes on every Host. A restore requires rotated node, admin and
executor credentials using new environment references; old accepted-token hashes, including
previous-token slots, must not remain in the candidate scoped-token file. Host command
credentials can remain unchanged. The previous runtime directory remains beside the restored
one for explicit recovery and is not removed by backup retention.

Under **Maintenance → Backups**, select the backup and choose **Prepare restore with fresh
credentials**. Quasar verifies the saved package and dependencies, provisions fresh join,
admin and executor tokens on each Host, and stages a candidate using the saved deployment
inputs. Review the generated restore request, then choose **Restore backup**. The new
credential references produce a new revision; replacing values behind existing references
cannot satisfy Host's reuse checks. A failed restore can be retried with the same restore ID
and identical request. Backups created before active deployment provenance was recorded
cannot use this generated restore flow.

## Managed cluster workflows

Managed clusters are in beta. The setup, conversion and cluster detail pages show each
signed-in user a warning until they close it. Quasar stores that acknowledgement per
account, so it stays dismissed across browsers and restarts.

Cluster cards use compact header controls. Configuration profiles, world templates
are accessible through the navigation bar rather than
duplicated as shortcuts on cluster cards or the cluster control page. Start changes
the managed goal to On; Stop confirms a graceful
cluster shutdown and changes the goal to Off. Restart Gateway only restarts the
Gateway, with a reconnect warning. Save uses the cluster-wide save command. These
actions retain cluster permissions and Gateway capability checks. Statistics and
status refresh every five seconds without reloading the page; stale observations do
not show nodes as healthy. A proven clean shutdown is displayed as Stopped.
The dark theme uses the original bright success green (`#86efac`) for both server
types, with dark text on filled success buttons.

The terminal icon opens the cluster console: recent Gateway events and node plugin
logs, refreshed every five seconds. It preserves displayed entries during an outage
and marks them stale. Full process logs remain on their Hosts; the Logs page reads
those of clusters on the local Host. Console
access requires cluster query permission and the caller's cluster scope. Deployment
configuration is available from the cluster details page. The card's **Cluster details**
icon is a regular page link and supports opening in a new tab from the browser.

The delete icon on the cluster card and detail page removes its Quasar definition
after confirmation. It requires cluster-manage permission and the caller's cluster
scope. Stop managed clusters first: Quasar checks every Host for stopped node and
Gateway processes, and refuses deletion while operations, deployment or restore work
remain pending, or a Host cannot be verified. Observation-only entries can be removed
without stopping their independently managed processes. The definition is archived
under `Clusters/<name>/History/*-deleted.json`; world files, Host deployments, plugin
data and backups remain on disk. The API equivalent is
`DELETE /api/v1/clusters/{name}` (204 on success, 409 when deletion is blocked).

For an unreachable or stale registration, the same dialog provides **Forget
registration without checking remote processes**, with exact cluster-ID confirmation.
This leaves any remote processes running and retains all data. Its API is
`DELETE /api/v1/clusters/{name}/registration?confirmation={name}` with the same manage
and scope checks. Removed IDs, including case variants, cannot be reused. This avoids
silently attaching a new registration to retained runtime or operation state.

The control page places administration first, followed by status, node observations
and deployment. Sections use consistent cards and spacing; recovery and conversion
are grouped under deployment. Gateway and World Authority appear in the status tile,
while node readiness appears in capacity, avoiding the repeated component summary.
Advanced details retain reconciliation, executor, Registry and slot information.
Cluster actions use outlined buttons against the card surface, while the update action
uses a filled button. Disabled controls keep a visible muted border and label.

The cluster deployment panel persists one preparation specification for all Hosts.
The **Release update** section is hidden when the active deployment's recorded
version and SHA-256 match the latest known cluster release. **Stage latest release** automatically selects
that release, freezes matching dependencies, and prepares every Host from the saved
world seed and topology. The API equivalent is
`POST /api/v1/clusters/{uniqueName}/release-update-preparation` (no body, cluster
management and config editing permissions, because queued content and a staged profile are staged with it),
or `./Quasar cluster release-update-prepare NAME --idempotency-key KEY`. It returns the
preparation operation; 502 `cluster_package_unavailable` means the release could not be
read or staged, 409 `release_preparation_conflict` names any other refusal.
Re-preparing steps (release update, hot spares, plugin configuration and profile staging)
build on the saved preparation only while it describes the active deployment or the change
Quasar staged on top of it (`stagedRevision`, which a package or dependency selection keeps).
A release staging with a staged profile (`preparedProfile`, also kept by a package selection)
or queued content stages that profile again on the selected release, so its plugins are
exported by the release's Magnetar; the status read reports the staged release and profile
(`stagedRelease`, `stagedProfile`, `stagedProfileStale`). A failed restore preparation or a
rollback leaves an older saved preparation; those steps then build on the active deployment's recorded
preparation, log a warning and report it, naming any `steamListen` or `directListen` that
differs. **Pending update** remains visible for any staged configuration
or deployment change, including changes on the current package version. **Apply pending
update** starts the durable full-downtime workflow without requiring JSON input.
A pending update that changes one component (one plugin's code or configuration, or the cluster's node plugins) can
instead roll online (SE-2095): `POST /api/v1/clusters/{uniqueName}/roll` with `{"id"}` (cluster manage, an
`Idempotency-Key`), or `./Quasar cluster roll-start NAME`. `ClusterRollService` asks every Host to classify the prepared
bundle against the active one (`POST /host/v1/roll-candidates/{cluster}`), refuses unless no Host reports a refusal
and all of them report the same single component, stages the candidate on every Host (`PUT`), records it as the
cluster's `roll` and starts the Gateway's roll (`POST /admin/v1/roll`, feature `roll=v1`). Hosts keep both bundles
staged and start each slot from the revision the Gateway's plan names. `GET .../roll` returns the Gateway's round
state; `POST .../roll/abort` with `{"reason"}` stops it. Applying an update clears the recorded roll.
A pending update whose only change is the cluster package without its node plugins is the `gateway` component: it
does not roll the nodes (the roll refuses it) but swaps the Gateway by a quick reconnect (SE-2104):
`POST /api/v1/clusters/{uniqueName}/gateway/swap` with `{"id"}` (`{"id", "back": true}` for the swap back), or
`./Quasar cluster gateway-swap NAME` / `gateway-swap-back NAME`. A cluster package change that does carry the node
plugins can swap the Gateway the same way, onto the candidate a roll already moved the nodes to.
`ClusterGatewaySwapService` stages the candidate on every Host as a roll does and reads its compatibility contract
from the candidate package's `cli/deployment-capabilities.json`. It gives the Gateway's Host the Gateway spec on the
candidate bundle (the Host accepts the staged candidate's sha, keeps the old process and verifies the new bundle), then
calls the Gateway's `POST /admin/v1/gateway/swap` (feature `gatewaySwap=v1`) with the candidate revision and contract.
The old Gateway waits for the simulation nodes and World Authority to acknowledge the pause, freezes global commands,
has the World Authority save, tells clients to reconnect and exits.
The Host starts the candidate in the same reconcile pass. Once the new process serves unfrozen
(`GET /admin/v1/gateway/swap`), Quasar records the cluster's Gateway spec and its `roll`. After 120 seconds without a new process, Quasar restores
the old spec. A live replacement still waiting for healthy nodes stays paused and Quasar reports the timeout. `GET .../gateway/swap` returns the Gateway's swap state with the last swap's `freezeMs`.

SE-2097 ends a roll one of two ways, both with cluster manage and an `Idempotency-Key`, and both needing the Gateway
feature `rollBack=v1`. Before it asks the Gateway, Quasar checks that every Host still holds the active and the staged
bundle by their hashes; a Host of an older version does not report the staged one and is refused. `POST .../roll/confirm` (`./Quasar cluster roll-confirm NAME`) asks the Gateway to confirm the
Rolled candidate, which it refuses until the World Authority runs it (swap it onto the standby first), then has every
Host promote the candidate to its active bundle (`PUT /host/v1/roll-promotions/{cluster}`; nothing restarts, and the
Gateway, the relays and the shared storage service keep their own bundle) and records it as the active deployment, the
staging it came from done. The Host still takes their running specs on that old bundle, so the cluster can stop; the
next start runs all of them on the confirmed bundle. `POST
.../roll/rollback` with `{"reason"}` (`./Quasar cluster roll-rollback NAME REASON`) starts the round in reverse, which
the Gateway refuses while the World Authority runs the candidate (swap it back first); once the Gateway reports it
RolledBack, the same call drops the candidate from every Host and the roll record. A Host refuses to drop it while a
process still runs from it, such as the parked standby restarting, and the next call does it. Every step can be
retried. A Gateway swapped onto the candidate (SE-2104) has to swap back before the rollback drops it. A roll that the
Gateway swap recorded for a change that is the Gateway's alone (component `gateway`) rolled no nodes: confirm needs the
Gateway on the candidate and asks the Gateway to take its revision without a round, and `gateway-swap-back` undoes it. A roll ends with its start generation: after a Stop, a restart of the Host machine or a
recovery, the cluster starts on the active deployment, the Gateway included, and the unconfirmed roll is dropped
(SE-2421). `scripts/deploy-octahedron/deploy.py --online` in the workspace drives a whole online release with them.
Fine-grained package, dependency, import and activation overrides share one flat
**Advanced deployment tools** expansion panel.
Staging checks the release's PluginSdk pin against a verified existing dependency
snapshot or installed Magnetar before changing the package selection: the Magnetar
`PluginSdkContract` must have the release's `pluginSdkContract` major and at least its
minor, or, when either side declares no contract, the `PluginSdk.dll` SHA-256 must equal
the release's `pluginSdkSha256`. The normal action can reuse the existing frozen DS,
Magnetar, Direct Transport and common plugins when their SDK satisfies the new release. Otherwise freezing uses the configured dependency
sources described above; missing Direct Transport or common plugin inputs must be
configured before that step.
Preparation copies the selected verified installation to each enrolled Host, reuses the
saved world seed and topology specification, and records the prepared candidate in the
cluster catalog so it survives a page reload. Host preparation validates the retained
world seed and package specification. Changing the selected package or dependency
snapshot clears that candidate. The final action starts the existing durable shutdown,
activation, and readiness workflow; release checks and earlier steps do not interrupt
the running cluster. A stopped cluster without clean shutdown proof must use the
**Recover stopped cluster after an unclean shutdown** control first, or
**Update despite the recorded dirty shutdown** (below).
The panel shows a short summary of the saved request instead of binding its large,
nested JSON string to a browser text field. Download the request to inspect or edit
advanced installation and topology inputs, then import the JSON file before selecting
**Stage imported preparation**. Importing only loads the request in the page; preparation runs
when selected. Checking the release from this panel only refreshes the notification.
PluginSdk configuration schemas reuse the ordinary editor. Each configuration type has
its own editor when a plugin owns multiple types. The editor labels selected plugins
with names from the assigned cluster profile instead of their GUIDs. Conversion keeps the existing primary
configuration and includes additional public or SDK-tracked types, including loaded private
and static configurations. Older Agent snapshots containing only a primary type remain
readable. SDK-tracked-only configurations are captured for conversion; the standalone
editor still needs an exposed public configuration property to apply changes safely.
Conflicting private-only live copies of the same type block automatic conversion
until their source of truth is resolved. Saving changes prepares
immutable candidate configuration on every Host; use a full-downtime update to apply it.
The individual Agent editor cannot change cluster-owned configuration.

`cluster update NAME REQUEST.json --wait` submits a durable workflow and waits for its
exact ID to reach Complete. A request contains `id` (UUID) and `deployment` (the result
of preparation). For rollback use `{"id":"<new UUID>","rollback":true}`.

A manual update can skip the full backup by setting `"skipBackup": true` in the request.
Check for the `Quasar-Update-Skip-Backup: 1` response header on
`GET /api/v1/clusters/{name}/lifecycle` first. Older versions can ignore the field.
Quasar records the choice with the update ID. Use a new ID to change it.
The dashboard and scheduled updates keep their usual backup behavior. Quasar rejects
a skip after a dirty shutdown. An update whose staged profile changes saved settings or mod
files can skip the backup too, when the lifecycle response carries
`Quasar-Update-Skip-Migration-Backup: 1`; older versions refuse it with HTTP 409
`profile_backup_required`. Without the backup, the way back from a failed start is the newest
scheduled or restart backup, so check that one is recent before you skip.

Before warning players of the stop, query the lifecycle endpoint with `?skipBackupFor=`
followed by the staged deployment revision. A stale revision returns HTTP 409 with
`update_conflict`. Quasar checks again when the update begins.

**Update despite the recorded dirty shutdown** (Maintenance → Pending update; API field
`acceptDirtyShutdown`) is for a cluster whose every graceful stop ends dirty, for example a node
that crashes in its drain, so that Recovery only restarts the build whose next stop is dirty again.
It needs goal Off, no clean shutdown proof, the stopped Gateway still answering in phase Down
with a CleanShutdown snapshot for its last shutdown, and a deployment prepared from the selected
cluster release whose package declares `managedRecoveryUpdate: 1`. The panel shows that snapshot's
Dirty list (`node:<id>`, `partition:<id>`, `global`, voxel entries) and asks to accept it; the API
caller sends the same list, read from `GET .../snapshots`, in `acceptDirtyShutdown`. Quasar refuses
the update when the Gateway lists anything else by then, and refuses a rollback this way (restore a
backup instead). Stopping then does what Recovery does: every Host proves its nodes stopped and the
Gateway stops fenced, checkpointed in the update as `fencedStop`. The pre-update backup is
CrashConsistent. Activation needs no clean-Down proof, and the new deployment starts with
`CLUSTER_START_RECOVERY=update`: a recovery start that may also change the revision and the slots
(so a hot spare or node count change applies the same way). The listed parts come back from their
newest catalogued saves; their unsaved changes are lost, as with Recovery. Everything else had been
saved. The workflow logs the accepting actor and the list. A failed start reverts from the backup as
any update does. Inspect with
`cluster update-status NAME`. API equivalents are POST/GET `/api/v1/clusters/{name}/update`.
An update that cannot finish locks goal changes, commands, backup, restore, deletion and staging.
It records what it waits for in `lastError` once Stopping exceeds 20 minutes or Starting exceeds
30 minutes. If nodes keep failing at startup, for example because a plugin throws in its preload
hook, `lastError` says so as soon as the Gateway stops respawning them: the slots, the failure, the
exception the node reported and the path of its log on the Host. A shutdown that ended dirty is
named at once in Stopping, because no clean proof can follow it.
`cluster update-abandon NAME --idempotency-key KEY` (API
`POST /api/v1/clusters/{name}/update/abandon`, the **Abandon update** button on the deployment
panel) closes such an update and unlocks those tools. Nothing is rolled back: before activation
the cluster stays stopped on its current deployment, afterwards it keeps the new one and a
rollback is an ordinary new update. After abandoning a start where no node ever ran, apply the
next update as usual. Abandon is refused while a deployment activation is half applied on the
Hosts; resume that activation or recover the cluster instead.
The one command an update accepts is an emergency shutdown (`cluster command NAME REQUEST.json`
with `{"action":"shutdown","parameters":{"emergency":true}}`) while it stops or starts the cluster.
It closes the update first, with the actor in `lastError`, because no clean shutdown proof can follow
it. While Hosts switch deployments the Gateway is already down and the command is refused.
By default, Quasar backs up a previously running cluster after a clean stop and before activation.
Check `backup` in `cluster update-status` for the snapshot ID. Without a backup, a failed start
leaves the new deployment in place. A binary rollback keeps the current world and plugin data.
Keep the backup for risky changes such as a save migration or a change of Hosts.

If nobody abandons a stuck update, Quasar gives it up
itself after 60 minutes in Stopping, 30 minutes of failed attempts in Activating or 60 minutes in
Starting, and says why in `lastError`. When every wanted node keeps failing at startup it gives up
12 minutes after reaching Starting, once the Gateway's retry has failed as well:
- Before any Host switched, the previous version carries on. If the cluster was On before the update,
  its goal returns to On when its Gateway still runs or stopped with clean proof; otherwise it stays
  stopped and `lastError` says what to recover.
- After activation, an update with a backup reverts the previous version and world
  from that backup (phase Reverting, the reason in `failure`). It sets goal Off and lets the
  reconciler stop the failed deployment cleanly; after 10 minutes, or as soon as the Gateway is Down,
  it stops the Gateway with a fence instead, once every Host reports its nodes stopped, because the
  backup replaces that data anyway.
  It then runs the same restore as Maintenance (a fresh preparation with rotated credentials, then
  the snapshot restore; each Host keeps the replaced data beside the runtime folder) and starts the
  previous version again if the cluster was On before the update and the normal start check
  passes. A revert that cannot finish within 3 hours is given up with the backup named in
  `lastError`, but never while its restore is half applied.
- A half-applied activation keeps retrying the same request for 30 minutes, then reverts from the
  backup the same way. It skips the stop, because no process ran while the Hosts switched, and
  each Host is restored from the bundle it runs. Without a backup it keeps retrying.
Preflight checks every Host before goal Off. Stopping, Activating, Starting and Reverting are
persistent checkpoints. Errors remain visible/retryable; completion requires matching
Gateway revision, managed readiness and Host attachments. Previous installations remain
available. Binary/config rollback preserves current world and plugin state. Direct Host
attachment/Gateway mutation endpoints reject managed clusters; use deployment, goal or
explicit recovery operations to preserve the recorded revision.

Host activation and restore compare the complete nonempty `storageFormats` map
(`world`, `registry`, `plugins`). Different formats require explicit migration. The
frozen Magnetar dependency must satisfy the prepared package's PluginSdk pin, the same
check as staging. When the package names the game version it was built for
(`spaceEngineersVersion` in `cli/deployment-capabilities.json`), the frozen DS
(`SE_VERSION` of `SpaceEngineers.Game.dll`) must be that version: staging, Host
preparation and restore refuse another one. A package without the field is accepted.
Guided setup provisions current managed Magnetar before choosing a cluster package.
If a stopped, incomplete setup has an older package whose PluginSdk pin the installed
Magnetar no longer satisfies, **Resume guided setup** downloads and selects the latest
package only when the installed SDK satisfies its pin. It clears the prior dependency
selection and rebuilds an export made with an older SDK. Until a compatible release
exists, setup remains interrupted with both contracts or hashes in its error.

Use `cluster command NAME REQUEST.json` for `world-export` (bounded TTL), scoped
`trigger`, `handover-config-set`, or `artifact-release`; inspect with `diagnostics`,
`handover-config`, `artifacts`, and `artifact`. `cluster artifact-backup NAME ID`
retrieves and verifies a vanilla world export into cluster backup storage, then releases
the Gateway artifact. Checks include manifest, exact inventory, file hashes and size.
For multiple Hosts, `exportDataRoots` must name paths readable by the Gateway Host.
Native stopped snapshots capture every Host independently without shared storage.

Automatic native cluster backups follow the server backup schedule. A cleanly stopped
cluster gets an offline backup (`Quiescent`). A running cluster gets an online backup
(`CrashConsistent`) without downtime: Quasar runs `save-all`, which pins the newest saves
against retention, has the Gateway copy its registry database (`POST
/admin/v1/registry-backups`, a cluster release that has it is required), then each Host
streams its runtime into the snapshot, the Gateway Host first, with the registry copy in
place of the live database. Temporary files of writes in flight, sockets and the Gateway
export area stay out. The copy runs at most at **Running cluster copy rate** on the Backup
page (32 MiB/s by default). A restored online backup is the cluster as it would be after
a crash at the registry copy time. Like every restore, its first start is a recovery start
that fences all earlier nodes. Saves are write-once and catalogued only once complete, so
every save the registry copy names is whole, and newer files are ignored by recovery.

Retention keeps the newest **Keep last N per server** automatic backups of a cluster,
plus its newest `Quiescent` one. An online backup holds no lifecycle lock, so stopping
the cluster, even by emergency shutdown, never waits for it; Hosts refuse to activate or
restore a cluster while they copy it. A failed scheduled capture is logged and retried
after an hour. Backups and planned Quasar restarts (updates, restart-only operations) take
turns through `cluster-backup.lock` in the Quasar directory: the updater waits up to 30
minutes for a running backup before it stops Quasar, and backups that fall due during the
restart wait until the new release is healthy. A capture a Quasar stop interrupts anyway
is recorded as `operation_cancelled` and retried as soon as Quasar is back. Only a stored
and verified online backup releases the Gateway's registry copy with `?backup=stored`,
which sets the time the nodes' bot ship cleanup runs against; a failed or interrupted one
only ends the copy's retention hold. A manual online backup is `cluster backup NAME REQUEST.json` with
`{"snapshotId":"NEW-UUID","allowCrashConsistent":true,"online":true}`, or **Back up running
cluster** in the deployment panel. Manual
native backups and archived vanilla exports are retained. Snapshot capture IDs bind
the lifecycle. Restore rotates runtime credentials, retains the prior runtime,
changes plugin store identity and fences old operations before startup is allowed.

### Explicit recovery after unclean cluster shutdown

Use `POST /api/v1/clusters/{uniqueName}/recover` with `{"generation":"NEW-UUID"}` and
an `Idempotency-Key`, or `cluster recover NAME REQUEST.json --idempotency-key KEY`.
The deployment panel exposes the same operation. Requires Manage authorization, goal
Off, a complete active deployment and no incomplete deployment/restore/update workflow.
Stop every node first; this operation refuses running or unknown node process states.

Quasar checks every Host's attachment identity and stopped-node state, fences/stops the
recorded Gateway process, then rechecks every Host under its execution gate. Only then
it commits the new generation with `Recover=true` and goal On. Host passes
`CLUSTER_START_RECOVERY=true`; Registry accepts only the unchanged revision/inventory,
fences stale authority and recovers retained saves and plugin records. Unsaved changes
can be lost. No world wipe, plugin-store reset or clean-shutdown proof is manufactured.

A lost acknowledgement can replay the same generation without undoing a later drain.
A terminal failed operation is immutable; after correcting the cause, retry with a new
idempotency key. The original generation may be reused if it was never committed.
Normal starts clear the recovery flag. `gateway-recover` remains the separate action
for resuming the recorded generation to finish a shutdown; ordinary Gateway restarts
also reuse their recorded generation.

Persistence failure returns 503 and pauses Gateway relay while the process stays alive.
Monitor control health as well as process state, correct the storage fault and restart.
Do not turn that failure into an automatic fresh start or data reset.

Release build and nonlaunching Host preparation check actual PluginSdk assembly metadata
for Magnetar 2.4.2.1 plus managed configuration/plugin services. The package's exact SDK
hash must still match the frozen dependency snapshot. This applies to unmanaged launches
as well; the cluster release must wait for the compatible Magnetar release.

### Guided standalone/cluster conversion

Use **Convert to cluster** on a standalone server or **Convert to standalone server**
on cluster details. Both workflows preserve sources/backups and create a stopped
destination. [Cluster Conversion](ClusterConversion.md) covers prerequisites, placement,
plugin settings, UUID-based resume and matching API/CLI routes. Reverse conversion
uses native snapshots from all Hosts and needs no shared filesystem. Canonical plugin
settings are exported for review/reapplication; private/shared plugin storage remains
in the backup.

## Automatic Quasar and UI plugin updates

On **Updates**, enable **Automatically update Quasar UI and Bootstrap together**
to apply a matching release after a successful check. This is independent of the
existing stage-only option. On **UI Plugins**, enable **Automatically update
installed UI plugins and restart Quasar** for enabled catalog plugins. Both
application policies default to off. Native application updates require the installed main/updater services; UI plugin automatic updates require verified native restart capability for the current process or the legacy Bootstrap launcher. They are stored under
`Quasar:Updates` as `AutoApplyUpdates` and `AutoUpdateUiPlugins`; environment
variables `QUASAR_UPDATES_AUTO_APPLY` and `QUASAR_UPDATES_AUTO_UPDATE_UI_PLUGINS`
provide startup overrides. UI saves update the install-root `appsettings.json`.

Quasar selects a complete platform package and never automatically downgrades the
application. It stages the package and appsettings merge through the same durable
operation as the UI and CLI. The native updater independently verifies provenance,
stops Quasar, replaces its files and confirms the requested version and service
identity. Conflicts and failures require explicit recovery/retry; checks do not
replay them. See [native services and migration](QuasarUpdates.md).

Plugin checks reuse the 15-minute catalog refresh. Only already-installed, enabled
plugins with a different catalog commit are automatically updated; unknown version
constraints, incompatible requirements, invalid installs, and safe boot pause that
path. Exact numeric versions and `>=` minimums are supported for unattended
compatibility checks. Builds finish before installed files are replaced; build
failures retain the old package. Successful automatic updates request a worker
restart through the verified native updater service or legacy Bootstrap. Missing
or denied restart capability pauses automatic plugin updates and keeps a pending
restart queued until verification succeeds again. Quasar updates and plugin builds
share a maintenance lock. Running game servers are preserved by the existing state-persistence and drain protocol.
Local/source-only plugins remain manual. Implicit catalog entries can still install
initially; updating an installed revision follows this policy. The launcher also
shares an OS-owned file lease with plugin publication, so a downloaded update
cannot interrupt a build. A process exit releases that lease automatically.

On **Notifications**, administrators can opt into **Quasar UI plugin updates**.
This account preference controls the notification list, bell, and subscribed browser
push independently of Quasar/cluster notices. Available-update notices disappear
after installation. Successful manual or automatic updates to plugins with a
Magnetar companion can produce a restart notice in the bell, list and subscribed
browser push. Open **UI Plugins** to review and clear the current reminders for
your account. The page shows any restart guidance that still applies. Quasar
also clears a reminder when no affected server is online or all affected managed
standalone servers have restarted since the update. First installs,
same-revision reinstalls, failed updates and UI-only plugins do not create a new
reminder. Review status survives a Quasar restart, and push is deduplicated per
installed revision and subscription.
Automatic application does not require notifications to be enabled.

## Hosted public panel

On the RTC development branch, Nebula-hosted sessions automatically use WebRTC
for SDK operations, streaming and downloads. There is no separate user toggle.
Local HTTP remains independent. Direct failure is reported without silently
relaying bulk data. Packaging and installed acceptance are still required; see
[direct transport status and security](QuasarWebRtc.md).

The hosted setup step stores the direct connection UDP port in
`HostedPanel/direct-port.json`. For development, `Quasar:WebRtc:UdpPort` overrides
it, `Quasar:WebRtc:StunUrls` (at most two `stun:` URLs, default
`stun:rtc.se-servers.net:3478`) selects discovery and the port check, and
`Quasar:WebRtc:PeerExecutable` points to a built peer. See
[fixed direct connection port](QuasarWebRtc.md#fixed-direct-connection-port).

Use **Security → Manage access setup** to choose self-deployment or Nebula hosted
access. See [Hosted panel](HostedPanel.md) for enrollment, Steam requirements,
private state, connector lifetime and current launch gates. Stripe checkout is implemented in Nebula and remains disabled pending provider
and live integration acceptance.
