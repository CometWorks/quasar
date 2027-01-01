# Dashboard mode: Simple and Advanced

This page covers the two dashboard modes, how to switch between them, and what Simple mode shows for one server or one cluster.

## What the modes are

- **Simple** shows one server or one cluster with its own settings. It leaves out config profiles, world templates, hosts and the other servers.
- **Advanced** shows everything: several servers and clusters, shared [config profiles](ConfigProfiles.md), world templates and hosts.

The mode applies to everyone who uses the Quasar installation. It changes only what the dashboard shows. Servers, schedules, the API, the command line, backups and permissions work the same in both modes. Links to pages that Simple mode leaves out of the menu keep working.

## Choosing and switching

A new installation asks **How will you use Quasar?** on the Dashboard before the [first-server dialog](FirstSetup.md#the-first-server-dialog), with **Simple** preselected. Simple mode then manages the first server or cluster you create. An installation that already has servers stays in Advanced mode until you switch.

If such an installation has only one server or cluster, the Dashboard asks **Switch to Simple mode?** when you open it:

- **Use Simple mode** switches and manages that server or cluster.
- **Keep Advanced mode** keeps everything as it is. Quasar does not ask anyone again.
- Closing the question changes nothing. It is not shown again in this browser, but other admins are still asked.

Only someone who may switch the mode sees the question. It waits while a first setup, a cluster setup or the administrator access setup is unfinished.

To switch later, open **Dashboard mode** in the menu:

1. Choose **Simple** or **Advanced**.
2. For Simple mode, choose the **Server or cluster to manage**.
3. Click **Use Simple mode** or **Use Advanced mode**. The dashboard reloads.

Switching needs the `CanEditServers` and `CanEditConfigs` permissions (roles `editor` or `admin`). It never starts, stops or converts anything. To manage a different server in Simple mode, choose it on the same page.

### Shared config profiles

Settings edited in Simple mode must not change other servers:

- A standalone server that shares its profile gets its own copy, named "<server name> settings". The other servers keep the original.
- A cluster that shares its profile is refused, because a cluster takes another profile only through a staged deployment. Stage a separate cluster profile in its [cluster settings](Clusters.md#cluster-settings-and-configuration-profile) first.

### Other servers

Servers and clusters outside Simple mode keep running and keep their restart schedules. The Server page says how many are not shown and how many of them run.

## First setup in Simple mode

While no server or cluster exists, the Server page shows one form:

1. Choose **Server** or, on Linux, **Cluster**.
2. Enter the name and the public UDP port. Quasar makes the ID from the name.
3. Choose a world: a predefined world of the Dedicated Server, a folder on the Quasar machine, or a ZIP.
4. Click **Create server** or **Create cluster**.

A new server is stopped. Its settings come from the world, or are the defaults when the world has none. **Import it** below the form moves an existing Dedicated Server or Torch installation instead.

A new cluster gets two regular nodes and one hot spare on one connected [host](ClusterHosts.md), and then continues on the page of the [guided cluster setup](ClusterSetup.md). Use the guided setup directly to choose hosts, nodes or regions. If the setup is refused after the world was prepared, guided setup opens with the same choices. Creating a cluster here replaces unfinished settings of the guided setup, and the form says so first. The world template and config profile it created stay visible in Advanced mode.

## What Simple mode shows

- **Server**: status, players, start, stop, restart and console. For a server, the menu on the card has **Edit server**, **Import world...** and **Convert to cluster**. For a cluster, **Manage cluster** opens the full [cluster page](Clusters.md#cluster-pages).
- **Settings**: for a server its name, port and restart times first. Then the world options, with the ones most servers change under **Common settings** and the rest under **More settings**, access lists and command aliases. **All server settings** opens the full server editor.
- **Mods** and **Plugins**: the mod list and plugin selection. Plugins also shows the plugins' own settings, and their logs while the server runs.
- **World** (servers only): the current save, and changing it to another world.
- **Players**, **Chat** and [**Logs**](Monitoring.md#logs): only the managed server or cluster.
- **Backups**: the same page as in Advanced mode. It still lists every server.
- **System**: updates, security, display, notifications, appearance, dashboard mode and pages from [UI plugins](UiPlugins.md).
- **More**: Analytics, Access, Entities, Discord, Listings, Audit log and UI Plugins.

These pages are the config profile editor without the profile list. For a cluster they leave out settings a cluster refuses, unless one still has a value to clear.

### Applying settings to a server

Settings apply the next time the server starts. While it runs, **Save and restart** does both. After a plain save, the pages show **Saved settings apply after a restart** with **Restart now**. The notice covers world options, mods and plugins, not the name, port or restart times.

### Applying settings to a cluster

1. Save. Quasar prepares the changes on the cluster's hosts. The cluster keeps running with its current settings.
2. When the page says **Changes are ready**, click **Apply and restart**, or **Apply** while the cluster is stopped. Quasar runs the same [pending update](Clusters.md#cluster-release-updates) as in Advanced mode, including its backup and its return to the previous deployment after a failure.

Every later save prepares again. When preparing fails, the page shows the reason and the running cluster is unchanged. Correct the setting and save, or click **Prepare changes**. A release staged in Advanced mode is applied together with the settings, and the page names it. Recovery after an unclean stop stays on the cluster page.

### Changing the world

Stop the server, open **World** and choose another world. Then choose whether to keep the server's settings and mods or take those of the new world. The old save stays on disk. Taking the new world's settings creates a new config profile, and the old one stays under Configs in Advanced mode.

## After a conversion, rename or delete

- [Converting a server to a cluster](Clusters.md#convert-a-standalone-server-to-a-cluster) leaves the stopped server in place, and Simple mode keeps showing it. When the conversion finishes, click **Manage the new cluster in Simple mode**, or choose the cluster later under **Dashboard mode**. Converting a cluster to a server offers the new server the same way.
- Renaming a Server ID in the server editor keeps it selected.
- If the managed server is deleted, the Server page asks you to choose another one. Quasar does not switch the mode by itself.

## Where the choice is stored

`<quasar-root>/control-mode.json`, included in [Quasar config backups](Backups.md#quasar-config-backup-contents):

```json
{ "mode": "simple", "targetKind": "server", "targetId": "my-server" }
```

`mode` is `simple` or `advanced`, and `targetKind` is `server` or `cluster`. Quasar picks up edits to the file; reload the browser afterwards. An unreadable file is ignored with a warning in the log, and the dashboard uses Advanced mode.

## Common problems

| Problem | Fix |
| --- | --- |
| Configs, Worlds or Hosts are missing from the menu | The dashboard is in Simple mode. Switch under **Dashboard mode**. |
| A server is missing from the Server page | Simple mode shows one server. Switch to Advanced mode, or choose the other server under **Dashboard mode**. |
| "Choose the server or cluster this dashboard manages." | More than one exists and none was chosen. Choose it under **Dashboard mode**. |
| "You do not have access to the cluster this dashboard manages." | Your account cannot view that cluster. See [Access control](AccessControl.md). |
| **World** is missing from the menu | Simple mode manages a cluster. A save cannot be imported into a cluster. |
| "Stop the server on the Server page before you change its world." | The world changes only while the server is stopped. |
| The dashboard no longer asks to switch to Simple mode | Someone already chose a mode, or you closed the question in this browser. Switch under **Dashboard mode**. |
| **Use Simple mode** is disabled | Choose a server or cluster. A cluster that shares its profile cannot be chosen until it has its own. |

## Sources

- `Quasar.Client/Fleet/ControlMode.cs`
- `Quasar.Client/Components/ControlModeEditor.razor`
- `Quasar.Client/Pages/DashboardMode.razor`
- `Quasar.Client/Pages/ServerSettings.razor`
- `Quasar.Client/Pages/ServerWorld.razor`
- `Quasar.Client/Components/SimpleSetup.razor`
- `Quasar.Client/Components/SimpleSettings.razor`
- `Quasar.Client/Components/SimpleChanges.razor`
- `Quasar.Client/Components/ServerIdentityForm.razor`
- `Quasar.Client/Components/WorldImportForm.razor`
- `Quasar.Client/Clusters/ClusterChanges.razor`
- `Quasar.Client/Pages/Home.razor`
- `Quasar.Client/Pages/Logs.razor`
- `Quasar/Components/Layout/NavMenu.razor`
- `Quasar/Services/ControlModeService.cs`
- `Quasar/Services/Plugins/QuasarControlModeOperations.cs`
