# Editing plugin configuration while the server is stopped

Status: ticket 1 is implemented, see [What ticket 1 built](#what-ticket-1-built). The rest is a proposal.
Ticket: DIS-0110.
Checked against Quasar 1.8.32 (`22397c45`) and Magnetar 2.4.3.20 (`60a8665`).

## Goal

- A stopped standalone server can be selected on the **Plugins** page, and its plugin settings can
  be edited with the same editor as a running one, including lists, dictionaries and structs.
- Changes made while stopped are in effect after the next start, or Quasar says why not.
- A server that never ran can be configured before its first start.
- Clusters keep working exactly as they do now.

## Recommendation

**Use the configuration stored from the last run.** `PluginConfigSnapshots/` already holds schema,
defaults and values for every standalone server, and nothing else can supply the current values.

Where no stored configuration exists (a server that never ran, a newly added plugin), fill the same
store from Magnetar's export, which reads the plugin assembly without starting the server.
Clusters already use that export. It is a later, separate step.

Edits are kept as a list of changed options, not as a whole document, and applied during the next
start. An edit made in Quasar wins for the options it changed; the file wins for all others.

## How it worked before

| Part | Behavior |
| --- | --- |
| Agent, `GameBridge.GetPluginConfigs` | Finds the config through `IQuasarConfigProvider`, a public `PluginConfig` property, or `ConfigStorage.GetLoadedConfigurations`. Sends the `ConfigStorage.SaveJson` envelope: `schema`, `defaults`, `values`. Checks for changes every 2 seconds. |
| Quasar, `PluginConfigService.IngestSnapshot` | Keeps live envelopes in memory and writes the last one per standalone server to `PluginConfigSnapshots/`, for cluster conversion. |
| Plugins page, `liveplugins.*` | Lists and edits connected servers only. `FindPlugin` refuses a lost connection. |
| Live apply, `GameBridge.ApplyPluginConfigAsync` | Loads the values into a new config object and copies each option onto the live one, on the game thread. The plugin saves its own file in reaction. |
| Cluster page, `ClusterPluginEditor` | Edits the envelope in the saved preparation with the same `SchemaConfigEditor`, without a running node. |

`SchemaConfigEditor` only needs an envelope and a save callback. The cluster page proves it works
without a live plugin, so no new editor is needed.

Four facts limit the design:

1. **Only the plugin knows its file.** Name, folder and format are plugin code. Essentials, for
   example, now uses `Essentials/Essentials.cfg` in the DS app-data folder and treats an
   `Essentials.cfg` in the root as an old file to import. Quasar must not write these files itself.
2. **A live update arrives late.** Magnetar loads the world at the end of plugin initialization
   (`PluginLoader.Init`, `Patch_DeferInitialWorld`). An update queued to the game thread by the agent
   runs after that, too late for settings read during startup.
3. **An update has no result.** `PluginConfigUpdateRequest` carries a plugin ID and values. If the
   plugin rejects them, only the server's console shows it.
4. **A snapshot can be incomplete.** The agent connects from its own `Init`, possibly before other
   plugins have created their config, and each snapshot replaces the stored one. A server that fails
   during startup can lose stored configurations this way.

## Where the schema can come from

| | 1. Shipped with the plugin or hub manifest | 2. Stored from the last run | 3. Read from the assembly |
| --- | --- | --- | --- |
| Server that never ran | Yes | No | Yes, defaults only |
| Current values | No | Yes | No |
| Matches the installed build | Only if the author regenerates it for every commit | Until the plugin is updated | Yes |
| Plugins covered | Only those that ship the file | All that can be edited live | SDK configs exposed as a public property |
| Work for plugin authors | Every plugin, every release | None | None |
| Cost at edit time | None | None | A separate process that compiles the plugins; slow without a cache |
| Exists today | No | Yes, missing only the use | Yes, Linux and cluster rules only |

**1. Shipped file.** Hub plugins are published as source and compiled by Magnetar, so there is no
build step that could produce the schema. Each author would have to generate and commit it, and a
forgotten update shows a wrong editor without any error. Defaults can also depend on the machine,
which a shipped file can't express. Generating it in the hub's CI would need the game's assemblies
there. Dev folders and private plugins would still need another solution. Rejected.

**2. Last run.** Covers the case from the ticket, a server that has been running and is stopped now,
with no change to Magnetar or any plugin. Its gaps are the first run and plugin updates.

**3. Assembly.** Reading metadata alone is not enough: attributes give the schema, but defaults are
set by constructor code. Magnetar's `-prepareManaged` solves that. It compiles the profile's
plugins, constructs only the config classes and calls `SaveJson`. It never constructs the plugin or
starts the game. As it stands it is too strict for this purpose:

- It runs only on Linux/CoreCLR.
- One unsuitable plugin fails the whole export, for example one with a config class that no public
  property exposes, or a dev folder with uncommitted changes.
- It also adds `direct-transport` and copies all binaries.

It can't replace option 2, because it knows neither current values nor `IQuasarConfigProvider`
configs. It fits as a second producer for the same store.

## Design

### Stored configuration

Extend `PluginConfigSnapshots/`; keep the format readable for cluster conversion.

- **Merge per plugin** instead of replacing the whole snapshot. Remove a plugin only when it is no
  longer in the server's profile.
- Record the **source** (`last run` or `export`), capture time, and the plugin version Quasar
  prepared for that start: selected version and, when known, hub commit or assembly hash.
- Delete a server's stored configuration and pending edits with the server. Nothing does this today,
  so a new server with the same unique name would inherit them.
- Conversion must keep accepting only `last run` entries. Exported defaults are not evidence of a
  server's settings.

### Pending edits

Saving for a stopped server writes one file per server, separate from the snapshot:

```json
{
  "schemaVersion": 1,
  "server": "my-server",
  "revision": "b7c1…",
  "savedAtUtc": "2027-01-01T12:00:00Z",
  "savedBy": "admin",
  "plugins": [
    {
      "pluginId": "example",
      "configType": "Example.Configuration",
      "options": {
        "tickRate": { "baseline": 60, "value": 30 }
      }
    }
  ]
}
```

- The browser sends all values, as now. Quasar compares them with the stored ones and keeps only
  changed top-level options, each with the value the admin started from (`baseline`).
- A list, dictionary or struct is one option and is replaced as a whole.
- Saving again updates the same file and keeps the original baselines. An option set back to its
  baseline is no longer pending. A save based on an older
  revision is refused, so two admins can't overwrite each other unnoticed.
- Saving is allowed only while `DedicatedServerSupervisor.IsServerProcessActive` is false. This
  includes crashed and faulted servers, where fixing a setting is most useful. The check and the
  write must not overlap with a start claiming the server.
- `Quasar.Agent.CommandAliasConfiguration` is left out: the config profile owns it and every start
  overwrites it.

On the Plugins page a stopped server shows "Stopped", when its configuration was captured, and the
number of pending changes with a **Discard** action. The button reads **Save for next start**. The
lookup search reports that it needs a running server; values can still be typed.

### Applying at the next start

**Main path: the SDK, while the plugin loads its config.** Clusters already do this:
`ConfigStorage.LoadXml` and `LoadJson` return the cluster's values instead of the file's. For a
standalone server the SDK would change individual options:

1. `DedicatedServerRuntimePreparer.PrepareAsync` writes the pending edits into the server's Magnetar
   folder, as it does with `CommandAliases.json`, and removes an old copy when there are none. The
   launch passes the path in an environment variable.
2. Magnetar assigns each plugin assembly to its plugin ID before plugins load. `BindOwner` does this
   today for clusters only.
3. On the first `LoadXml<T>` of a matching type, the SDK loads the file, applies the edits, saves
   the file, and returns the result. The plugin never sees the old values. `LoadJson` has no file
   to save to, so its edits take the fallback path.
4. The SDK writes a receipt after the save. A crash or a restart inside Magnetar then doesn't apply
   the edits again over a later change.
5. The agent reports the result for each option, and Quasar clears what was applied.

**Fallback: the agent, after connecting.** Plugins that read their file with their own
`XmlSerializer` never call `LoadXml` on a standalone server. Essentials and the server plugin
template do this. `IQuasarConfigProvider` plugins don't either. For edits without a receipt, Quasar
takes the live values from the new connection, adds the edited options and sends them as a normal
live update. All options must be included, since the agent resets missing ones to their defaults.

This path needs no new Magnetar, so it can ship first. Its limit is fact 2 above: an Essentials auto
command that runs on server start may still use the old settings. The result must say "applied after
startup; restart once more if this setting is only read at startup". Plugins move to the main path
by calling `ConfigStorage.LoadXml`.

An edit is cleared only after a confirmed result. If the server crashes first, the plugin doesn't
load, or Quasar is restarted, it stays pending with the reason shown.

Hooking the SDK's XML reader instead would also catch plugins with their own serializer. It would
equally change files a plugin only imports, such as old Essentials configs, so it is ruled out.

### If the file changed meanwhile

The file can differ from the stored values after a hand edit, a restored backup, or a save during
shutdown. The rule applies to each option:

| Option | Result |
| --- | --- |
| Not edited in Quasar | The file wins |
| Edited, file still has the baseline | The edit is applied |
| Edited, file already has the new value | Nothing to do |
| Edited, file has a third value | **The edit wins**, and Quasar reports a conflict |

The edit wins because an admin saved it explicitly and expects it after the start; keeping the file
would look like a lost change. Nothing is lost for good: the SDK keeps one copy of the replaced file
next to it, and on the fallback path Quasar keeps the replaced value with the result.

Restoring a **server** backup also restores the plugin files, so it discards pending edits, and the
restore dialog says so. A world restore keeps them.

### A server that never ran

Until the export exists, the page says "Start this server once to edit its plugin settings." With
the export, it offers **Load plugin settings**:

- It runs a new, tolerant Magnetar mode (working name `-exportConfig`) for the server's profile, in a
  private folder outside the server's own. It reports each plugin separately, skips binaries and
  cluster rules, and works on Windows too.
- It runs only when an admin asks, never on page load. It needs an installed runtime, compiles
  plugins and runs their config constructors. That is the same plugin code the server would run,
  but now it runs earlier.
- The result is reused until the plugin versions or the Magnetar version change.
- Values start as the defaults. If the folder already holds a config file, the table above still
  protects every option the admin didn't touch. The page must say that the values are defaults.

### After a plugin update

- If the plugin version differs from the recorded one, the editor shows that the settings may be
  outdated. Editing stays possible. With the export, **Load plugin settings** refreshes the schema
  and keeps values of options that still exist with the same type.
- Edits are matched against the config class that is really loaded. An option that was removed or
  whose value no longer fits is skipped and reported; the others are applied. One bad option must
  never stop the plugin or the server from starting.
- Clusters keep their stricter rule: `PreservePluginValues` requires an identical schema.

### Secrets

The SDK has no way to mark an option as secret, so all values are treated as secret, as today:

- Reading and saving need `CanEditConfigs`. Others see only that changes are pending.
- Pending edits, the copy in the Magnetar folder, receipts and replaced values are readable only by
  the Quasar user on Linux, like the snapshots. Windows relies on the folder's permissions.
- Logs, results and conflict messages name plugins and options, never values.
- The copy in the Magnetar folder and its receipt are left out of server backups. They would
  otherwise store secrets twice and bring old edits back on a restore.
- Quasar deletes the copy and its stored baselines once the edits are applied.

### Clusters

No change to editing, staging or node startup:

- Pending edits exist only for standalone servers. Quasar refuses them for cluster nodes, as
  `AgentRegistry` and the agent already do for live updates.
- The SDK ignores pending edits when `ManagedPluginConfiguration.Required` is set, and Quasar never
  passes them to a node.
- `-prepareManaged` stays as strict as it is. The new export is a separate mode that shares code.

One point of contact: converting a server with pending edits would drop them, because conversion
reads the snapshot. Conversion should refuse and ask the admin to apply or discard them first.

## What ticket 1 built

Where this differs from the design above, this section is right.

- A stored plugin is dropped when a complete snapshot lacks it and the profile no longer selects it.
  The agent marks a snapshot complete once the world is loading, which is after every plugin's `Init`.
  Edits are applied only from then on. Source and plugin version are not recorded yet (tickets 5 and 6).
- Edits are in `PluginConfigSnapshots/Edits/`, one file per server. It also keeps the last result per
  plugin, with replaced values, until someone dismisses it. There is no `schemaVersion`.
- The revision is per plugin: the capture time of the stored configuration and the ID of the pending edit.
- Saving again starts from the stored configuration, so the baseline is the stored value, not the first one.
- Before sending, Quasar records the server run and the values it is about to replace. The agent applies
  a request ID once per run. Both are needed so that a lost answer never causes a second apply over a
  later change; the model shows it.
- This adds one case to the file-change table. An edit that reached an earlier run without an answer,
  and whose option has changed since, is **not** applied again. The server's value stays and is reported.
- The pending edit has its own model, [PluginConfigEdits](../StateMachines/models/PluginConfigEdits/README.md),
  instead of a part of `QuasarLifecycle`. The lifecycle only contributes "saved while inactive".

## Proposed tickets

In this order. Ticket 1 already meets the request for servers that have run before.

**1. Quasar: edit a stopped server from its last run (Quasar and agent)** (implemented)
- Stopped servers with a stored configuration are listed and editable, including list, dictionary
  and struct options.
- Snapshots merge per plugin; an incomplete one at startup doesn't remove other plugins.
- Edits survive a Quasar restart, are applied once after the next start, and are cleared only after
  a confirmed result. A failure or missing plugin is shown.
- The file-change table, concurrent saves and a save racing a start are covered by tests.
- Live edits also report whether the plugin accepted them. An agent without results still accepts
  live edits. Pending edits always meet the matching agent, since every start deploys it.
- Deleting a server, restoring a server backup and converting to a cluster behave as above.
- A model covers pending edits: never lost without a report, never applied over
  a later change. `AgentConnection.md` and the handbook pages are updated.

**2. Magnetar: apply pending edits in `ConfigStorage` (PluginSdk and loader)**
- A plugin using `LoadXml` sees the edited values on its first load, and its file contains them.
- A crash between save and receipt, and a restart inside Magnetar, cause no wrong second apply.
- Unknown or invalid options are skipped and reported. Cluster processes ignore the edits.
- The PluginSdk contract version is raised and the SDK documentation updated.

**3. Quasar: use the SDK path when available** (needs 1 and 2)
- Quasar checks the contract version, as it does for command aliases, and falls back to ticket 1.
- No edit is applied by both paths. Server backups contain neither the copy nor the receipt.
- The model covers the receipt.

**4. Essentials and the plugin template: load through `ConfigStorage.LoadXml`** (independent of 3)
- Settings read at startup, including auto commands on server start, use the edited values.
- Essentials still moves an unreadable config aside instead of losing it.

**5. Magnetar: tolerant config export**
- Exports envelopes for a profile without starting the server, on Linux and Windows.
- One failing plugin doesn't affect the others; its reason is in the result.
- `-prepareManaged` output is unchanged.

**6. Quasar: configure a server before its first start** (needs 1 and 5)
- A new server with selected plugins can be configured, and its first start uses the values.
- The outdated notice and the refresh after a plugin update work.
- Progress, cancel and per-plugin errors are shown; server files are untouched.

## Decisions for the maintainers

1. **Should the edit win a conflict?** Recommended: yes, with a copy of the replaced file. The
   alternative is to keep the file and leave the edit pending for review.
2. **May ticket 1 ship before 2 and 3?** Recommended: yes. It solves most of the request, with the
   startup limit stated in the UI.
3. **Is running config constructors before the first start acceptable?** Recommended: yes, on an
   explicit click. If not, drop tickets 5 and 6; a new server then has to start once.
