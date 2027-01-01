# Clusters

A Quasar cluster runs one Space Engineers 1 world across several Magnetar server processes (nodes) on one or more Linux machines, with one public server port for players. This page covers the cluster terms, the cluster pages, start/stop, plugins, mods, updates, backups, conversion to and from a standalone server, storage and the `Quasar cluster` command line. Creating a cluster is in [Guided cluster setup](ClusterSetup.md), the per-machine service in [Cluster hosts](ClusterHosts.md).

Managed clusters are in beta. The setup, conversion and cluster pages show "Managed clusters are still in beta. Review your backups before changing worlds, mods, or plugins." Each signed-in user can dismiss it with the outlined close button at the right edge; Quasar remembers the dismissal per account in `<install root>/cluster-beta-dismissals.json`.

## Terms

| Term in the UI | Meaning |
| --- | --- |
| Host machine | A physical or virtual Linux computer that runs cluster processes. |
| Host executor | The `Quasar.Host` background service on a host machine. It starts and supervises the Cluster Gateway and the nodes. See [Cluster hosts](ClusterHosts.md). |
| Cluster Gateway | Routes player traffic. Players connect to its public server port. |
| Cluster Registry | Runs in the same process as the Cluster Gateway. It owns coordination, placement, drain and administration. Quasar talks to its HTTP admin endpoint (the "Cluster Registry admin URL"). |
| World Authority (WA) | A special node that owns world-wide state. It runs on the Cluster Gateway host machine. |
| Regular node | A Magnetar process that simulates part of the world (a partition). |
| Hot spare | A regular node that runs warm and holds nothing until a node crashes; then it takes over that node's partitions, and the crashed node restarts as the new spare. Shown as **Hot spare** in **Nodes**. |
| Cluster Gateway and World Authority host machine | The placement choice for the machine that runs the Gateway, Registry and World Authority. |
| Public server port | The UDP port players connect to. Separate from the internal node ports and the Registry admin port. |
| Host machine ID / Cluster ID / Server ID | Permanent IDs. Server name and Host machine name are the editable display names. |
| Configured clusters (Hosts page) | Count of configured cluster attachments on a Host executor, not live readiness. |
| Connected agents (Hosts page) | In-process Quasar.Agent telemetry connections, separate from Host executors. |

Older names still appear in JSON fields and the API: `gatewayUrl` and `gatewayAdminTokenEnvironmentVariable` mean the Cluster Registry admin endpoint and its credential, `HostId`/`hostCommandUrl` mean the Host executor, `steamPort`/`playerPort` mean the public server port.

New dialogs prefill names and IDs such as `cluster-a1b2c3d4e5f6`, `host-machine-a1b2c3d4e5f6` or `server-a1b2c3d4e5f6` (prefix plus 12 hex characters). These are real values that you can edit. Clearing a name fills in a new suggestion when the field loses focus.

## Client diagnostics and rotation publication

The optional Pulsar Cluster Diagnostics client opens from F11. Cluster nodes send its
allowlisted snapshot through secure game mod messages. In-game Admin and Owner receive
fleet detail; Moderator and Space Master receive player mode. Quasar roles do not grant
in-game privileges.

Settings, under Advanced cluster controls, has **Client diagnostics and rotation
publication**. Load the publication to inspect source, revision and expiry. Publishing
requires cluster-manage permission and the Registry capability. It replaces the full
fleet assignment list with `{node, epoch, dueAt}` rows and a lease of at most five minutes.
The Manager renews every 30 seconds. An expired or changed incarnation loses its countdown.
Publication reports rotation eligibility and does not rotate a node. See
[Client diagnostics](https://github.com/CometWorks/quasar/blob/main/Docs/ClientDiagnostics.md).

## Requirements and permissions

- Cluster package staging, dependency provisioning and guided setup need Quasar on Linux x64. On other platforms Quasar reports "Cluster release staging requires Linux." or "Guided cluster setup currently requires Linux x64."
- Cluster packages come from GitHub releases of `CometWorks/cluster` (asset `ClusterForLinux-<version>.tar.gz` plus `SHA256SUMS`). Only published, non-prerelease releases can be staged. Public releases are checked without a token. An optional token in **Updates → GitHub token** raises rate limits; private releases require repository read access.
- Roles: Viewer can open cluster pages and the console (cluster query). Editor and Admin can start, stop and change clusters (cluster manage). Guided setup, profile staging and conversion also need configuration editing (Editor or Admin). Enrolling host machines needs security administration (Admin only). See [Access control](AccessControl.md).
- Service principals with the `cluster.query` or `cluster.manage` scope can use the cluster API and CLI, limited to the cluster IDs in their `Clusters` list. See [Access control](AccessControl.md).

## Cluster pages

- **New server → Cluster** on the Dashboard and Servers pages opens `/clusters/new` (page title "Set up cluster"). See [Guided cluster setup](ClusterSetup.md).
- Clusters appear next to standalone servers on the Dashboard, in cards and list view. A cluster card shows the Server name, Cluster ID, Gateway URL, **Desired state**, Start/Stop and Save buttons, the console button and **Manage cluster**.
- **Hosts** (nav group "Infrastructure & tools", `/hosts`, page title "Host machines") lists Host executors and their reachability. See [Cluster hosts](ClusterHosts.md).

The cluster page is `/clusters/<Cluster ID>`. It opens on **Overview** and groups controls into six views. Start / Stop, **Save world** (while running), the console and the current operation result stay available across views.

| View | What it holds |
| --- | --- |
| Overview | Status, Capacity, Players, Crash recovery readiness and a live map of Gateway, game nodes, hot spares and World Authority. Service addresses and expandable world/configuration/runtime details, including the last failed Gateway output. |
| Nodes | Slots, registered nodes and performance. The **Drain** action, plugin statistics and recent plugin logs. |
| Events | Cluster Registry event history, with sequence, time, actor and target. |
| Maintenance | Deployed/latest versions, **Mod and plugin updates** (with an active deployment), **Configuration profile** (with an active deployment and configuration editing), release staging, pending updates, **Backups**, **Recovery**, **Convert to a standalone server**, **Advanced deployment tools**. |
| Regions | Multi-region clusters only. Players, cross-region players, region moves per hour and reserved slots per region, each relay's process, Registry link and Steam listing, RTT and state of the links between host machines, alerts, relay **Start**, **Stop** and **Restart**, the firewall rules and **Change regions**. See [Regions](#regions). |
| Settings | Server name, profile, hot spares, regular nodes, shutdown grace period, advanced controls and cluster removal. A link points to the cluster on the **Plugins** page for plugin configuration. Existing confirmations and permissions still apply. |

Live and historical cluster players appear in the top-level [Players page](Monitoring.md#players), grouped under one server per cluster. Node moves do not create duplicate player entries. Kick, Ban and Unban apply to the cluster through the Gateway.

A resume banner appears when there is no active deployment: **Resume guided setup** if a setup exists, otherwise **Set up a new cluster**. Views have bookmarkable fragments. `#cluster-nodes` opens Nodes; `#cluster-partitions` opens Partitions; `#cluster-events` opens Events; `#cluster-configuration` opens Maintenance, and so do older `#cluster-content` links; `#cluster-settings` opens Settings; `#cluster-regions` opens Regions.

The map shows connected players, routed players per node, hosted partitions, simulation speed, RAM in GB and process CPU. Hot spares are marked. Nodes show their host name when the cluster has at least two configured hosts. Configured empty slots remain visible. Solid links show player routing; dashed links show partition synchronization. Internal node links show Registry lease status. Counts describe player routing and partition ownership, not transport socket counts, which the current Registry contract does not expose.

Empty regular nodes and hot spares show **Idle** and **Waiting for work** when their live agent reports paused simulation telemetry.
Their CPU bars and raw sim-speed reading are hidden, with **CPU chart paused
while idle** in their place. RAM stays visible, and fresh background CPU/RAM
usage still contributes to resource totals. The **Nodes** table also marks them
idle. Readings return when work resumes. Low sim speed alone does not mean idle;
active slow nodes and World Authority keep their normal diagnostics. Missing or
stale telemetry does not establish an idle state.

CPU 100% means one logical CPU. Four bars each hold one core equivalent; they do not measure individual cores. The numeric total can exceed 400%. Totals sum available resource readings and state their coverage. Missing or stale readings are excluded and unavailable player/partition counts show a dash. Gateway resources need an updated Quasar.Host; older Hosts remain compatible but cannot supply them. Gateway CPU needs two samples of the same process, and Gateway readings older than 15 seconds are excluded. Node resources use the existing incarnation-matched agent telemetry and freshness checks.

Connected players and per-node routes come from separate Registry observations.
When assignments are missing, the map says routing data is incomplete. A dash is
unknown; `1+` means at least one confirmed routed player. Counts and link widths
update when assignments appear or change, and clear on disconnect. A player who
is already in-world but stays unassigned can indicate an older cluster package
that exports the connection's cached join route instead of its current placement.
That needs a cluster package fix; a Quasar UI update cannot manufacture the route.

**Service addresses** lists Steam and optional additional player ports, internal cluster connections and node management ports, Registry administration and Host executor management. It uses the active deployment's specification, not a staged update, plus current registered endpoints. Wildcard player binds use the enrolled host address when known and also show the original bind. These are configured addresses, not proof that a port is listening or reachable through a firewall. Older deployments without a recorded specification show the known endpoints only. See [Cluster health overview](https://github.com/CometWorks/Quasar/blob/main/Docs/ClusterOverview.md).

The cluster page refreshes status every five seconds. When a managed cluster is stopped, Quasar does not show Cluster Registry connection failures as warnings.

For history, open **Analytics** and select the cluster once under **Servers and
clusters**. Each metric has one graph with colored, named node series, including
World Authority. New slots join the selection automatically, and replacements
continue the same slot history. Shared player and world readings stay per node
instead of being added into a cluster total. See [Analytics](Monitoring.md#analytics).

**Entities** also selects the whole cluster by name. It combines live entities
from every responding active node, merges shared copies and routes viewer
buttons to the entity's node. Partial coverage is marked. Deletion and the
entity actions (Stop, Depower, Power on, Remove owner) need updated agents and
one verified owner. They go to the node that owns the entity; shared or moving
entities are refused rather than sent to an arbitrary node. See
[Entities](Monitoring.md#entities).

Overview, Maintenance and Settings stay available while the Gateway admin connection is being checked or is unavailable. Recovery, backups and local settings use the same tabs online and offline. Nodes, Partitions and Events are grayed out until the authenticated capabilities endpoint responds, regardless of desired On/Off state. A selected live-only view falls back to Overview during an outage; reconnect restores its requested view and bookmark. Opened panels retain their state. The five-second poll checks availability again. Every action retains its permissions, confirmations and safety checks.

The **Crash recovery readiness** metric reports whether the Registry can reconstruct
saved cluster state after a crash. Its status comes from the recovery-readiness
endpoint. The labels are **Ready to recover**, **Recovery at risk**, **Complete
recovery unavailable** and **Recovery status unavailable**. A recovery point is a
complete set of saved world data that can be restored together. With no reported
point, the panel explains that recovery after a crash is not confirmed; this does
not mean no files have been saved. A failed check says recovery information is
unavailable. Progress since the last save can be lost even when recovery is ready.

### Configure the lobby station

Open **Cluster → Partitions → Lobby**. On a Gateway with `lobbyPartition=v1`, every lobby station gets its own new partition in lobby mode. The partitions table marks it with a **Lobby** badge.

1. Under **Station source**, choose **Existing grid** or **Upload grid blueprint**.
2. For an existing grid, select **Choose grid…**. The dialog lists the cluster's loaded grids, like the **Entities** page filtered to grids. Search by name, ID or owner, filter stations or ships, then select a row and **Use this grid**. Ships are converted to stations automatically. Grids in offline partitions or on nodes that do not respond are not listed.
3. For a blueprint, pick a `bp.sbc` with one grid, up to 1 MiB.
4. Leave **Choose a site automatically** on to let the cluster pick a clear site more than 101 km from every partition. The panel shows the site it would currently use. To choose the site yourself, clear the box and paste a GPS marker copied in game (for example `GPS:Lobby:20000000:0:-100:#FF75C9F1:`), or type X, Y and Z in metres separated by commas or spaces. The panel shows the coordinates it read.
5. Select **Create lobby partition**.

Before moving an existing grid, detach other grids, unlock landing gear, empty seats and move characters at least 250 m away. The station keeps its grid ID and blocks. If a station was adopted in place before this change, the panel says it shares an ordinary partition. Set the lobby again to move it into a dedicated partition.

The CLI equivalent is `Quasar cluster lobby-set NAME --grid REVISION GRID [POSITION] --idempotency-key KEY`. POSITION is a quoted GPS marker, such as `"GPS:Lobby:20000000:0:-100:#FF75C9F1:"`, or X Y Z in metres. Leave it out for an automatic site. `Quasar cluster lobby-site NAME` previews the automatic site.

If the operation fails, the panel shows the cluster's reason, for example a grid in an offline partition, connected grids, or no clear site. If placement is unconfirmed, check where the grid is before retrying. A successful replacement leaves the former station in the world.

Older Gateways that advertise `lobbyAnchor=v1` but not `lobbyPartition=v1` keep the earlier form. It offers **Use station in place** with a partition and an optional grid entity ID. With `lobbyMove=v1`, it also offers **Move existing station** with explicit coordinates (`lobby-set NAME --move REVISION PARTITION GRID POSITION`). **Upload grid blueprint** needs a position on these Gateways. Positions take a GPS marker or X, Y and Z, as above. Update the Gateway and game nodes together to get the dedicated lobby partition.

With the cluster whitelist enabled, this station receives players waiting for authorization. Guests can walk, chat and interact inside the safe zone. They gain access to pads and travel outside the zone when authorized. If the station is unavailable, the Gateway uses the delay configured under **Access → Server access**. See [Access control](AccessControl.md).

#### Guest spawn point

Guests always spawn at a working respawn block on the lobby station, such as a medical room, cryo chamber or survival kit. This includes their first join, every death and `/suicide`, and they never see the respawn screen. Approved players keep the world's normal respawn screen or auto-respawn, and reconnect into their living body.

If the station has more than one working respawn block, put a line `[lobby-spawn]` in the Custom Data of the one guests should use. Without a marker, or with several, the block with the lowest entity ID is used. The block's owner, share setting and faction do not matter. With no working respawn block, guests wait until one works.

On a Gateway advertising `lobbySpawn=v1`, the Lobby panel shows **Guest spawn** with the block in use and why it was chosen. It warns when several blocks are unmarked, several are marked, the marked block is damaged, off or unpowered, or there is no working block. When the station has several respawn blocks, the panel lists them with their state. The game node reports changes to Custom Data, power and blocks within about a second; select **Refresh lobby** to see them. Setting the lobby never fails because of the spawn point. `Quasar cluster lobby NAME` returns the same details as `spawn`.

Use **Refresh lobby** to see the operation and owning node. **Partition offline** means the station is saved and waiting for an ordinary wake trigger. Refreshing the lobby does not wake it. CLI commands are `Quasar cluster lobby NAME` and `Quasar cluster lobby-set NAME request.json --idempotency-key KEY`.

### Offline partitions and compensation

Open the cluster’s **Partitions** view to inspect Registry placement, offline Final holders, profile readiness, confidence, unknown reasons and remote users. Bookmark it with `#cluster-partitions`. It becomes available when the Gateway responds, and switching views preserves the selection. Profile reads and predictions show progress and elapsed time. Refresh and Inspect only read state. Remote users pin ordinary offlining and clientless movement; a `remote-use` conflict means another node is using the partition remotely.

The authenticated Administrator role is required for **Profile**, **Dry run (prediction only)** and per-key cache clear. Viewer and Editor can inspect. Profile deliberately advances profiling on the selected online owner. Dry run reads the exact offline Final from an advertised holder for a finite interval of 0-168 game hours. It does not wake, claim or save the partition. A changed Final or unavailable holder needs refresh; a legacy Final may have no profile.

Results keep source confidence (**Exact**, **Approximate**, **Frozen**, **Creative**), skipped/content-mismatch reasons, modeled interval and cap. Confidence does not claim native game verification. Tables show stored energy and per-block electricity in MWh, fuel and net inventory definition quantities, production recipe units and zone-chip counts. Production and player safe zones share the source model's power budget and producer costs. Zone rows report bubble presence, activation, chip exhaustion and paid-credit timers. Power loss pauses paid credit; recovery requires vanilla activation; chip exhaustion removes the bubble and preserves the block switch/settings. Admin-created zones follow separate rules.

Expand **Shared production rate cache** for measured/formula rates per second, samples, spread, scripted status and key epochs. **Clear this key** submits the displayed epoch. `epoch_mismatch` means the key changed; review the refreshed cache before another deliberate clear. Running operations remain visible. A clear does not measure the group again.

Older cluster packages without the `offlinePartitions=v1` capability keep ordinary cluster controls but show offline administration as unsupported. Missing diagnostics show unavailable, never invented zero costs. Quasar uses the existing authenticated Gateway transport and never exposes node credentials. See [Offline partitions and compensation](https://github.com/CometWorks/quasar/blob/main/Docs/ClusterOfflineCompensation.md) for units, API routes and test limits.

### Cluster console

On wide screens, Registry event details and their JSON payload share a row to use
the console width. On narrow screens they stack; payloads wrap without clipping.

The terminal icon on the card or page opens the cluster console. It has two tabs, **Cluster Registry events** and **Node plugin logs** (up to 1000 most recent entries), and refreshes every five seconds. If the Registry cannot be reached it keeps the shown entries and says "Live feed unavailable. Retained entries may be stale." The [Logs page](Monitoring.md#logs) has the same entries with filters, older entries and downloads. For a cluster on the Quasar machine it also has the Gateway log and the nodes' log files. Other machines keep those logs; see [Cluster hosts](ClusterHosts.md#logs).

Plugins and their AI agents read the same entries with `cluster.events.tail` and `cluster.logs.tail` (optionally one node, by the name `cluster.status` reports), with the line count, head or tail and filter options of `logs.magnetar.tail`.

### Regions

The Regions view reads the region layout from the active deployment and the live state from the Cluster Registry every 10 seconds. A single-region cluster shows "This cluster runs in one region." A cluster release whose Registry does not report regions shows the layout and the relay processes without player counts or links.

The home region's relay runs on the Gateway machine, inside the Gateway or, with a release that runs it separately, as a process beside it. Each region relay is a process that the Host on its machine runs like the Gateway: Quasar starts the relays after the Gateway runs and stops them before the Gateway at a stop, an update, a backup that stops the cluster and a delete. A relay that does not start does not stop the cluster; the status line on the cluster page names it. A stop waits for every relay's machine to confirm the relay stopped: while one does not answer, the cluster stays Down with its Gateway running and the status `region_relay_stop_pending` names the relay, and the stop completes once that machine answers.

**Stop** and **Restart** on a region relay disconnect the players connected through it. When players are connected, Quasar asks for confirmation and names their number; a different number at the time of the action asks again. A stopped relay stays stopped until **Start** or the next cluster stop and start. **Start** and **Restart** need the cluster's goal On and are refused while it stops or a deployment or restore is being activated.

Quasar checks the alerts below every 30 seconds, also with the view closed. Each one is logged once when it appears and sent as a [notification](Monitoring.md#notification-preferences) to accounts with **Servers and clusters that need an admin** on.

Alerts in the view:

| Alert | Meaning |
| --- | --- |
| Relay down | A relay's goal is On but its process does not run. |
| Link loss (hold) | A region machine lost its link to the Gateway machine and holds its partitions for the rest of the hold window. Balancing pauses meanwhile. |
| Link lost | The hold window ran out; the Gateway machine took over that machine's partitions from the last saves. |
| RTT high | A link's p99 RTT stayed above twice the configured RTT for 5 minutes. |
| Steam | A relay with a Steam entry is not logged on to Steam, so its region is missing from the server list. A relay without a Steam port, and every relay of a cluster without Steam, shows "No Steam entry" in the Steam column and raises no alert. |
| Relay held or lost | The Registry lost its connection to a region relay. |

While the Registry reports link-loss windows, a second table lists each region machine's node link: up, held (the machine keeps its partitions, with the seconds of the hold window left) or lost (the Gateway machine took them over), and when the last window opened and ended. Balancing stays paused during a window; the reason shows above the tables.

**Change regions** stages a new layout like other deployment changes. It applies with the next cluster update, which stops the cluster and updates every relay with it.

### Adding and removing region hosts

**Add or remove host machines** at the bottom of the Regions view changes which host machines a running cluster has. The host the cluster was set up with is its main host: it holds the World Authority, the main Gateway and the registry database, and it always stays. Quasar refuses a change that removes it or replaces it with another host. Only region hosts come and go: a region host runs its region's relay and some regular nodes.

- **Add a host**: enroll it first (see [Guided cluster setup](ClusterSetup.md#enroll-host-machines)) with a Host executor from this release. Choose it, set its regular nodes (1 to 32) and give it a region in the region layout below the table. Quasar copies the cluster's installation, world seed and mods to it while staging.
- **Remove a host**: clear **Keep**. Drain it first: close its nodes on the Nodes tab and wait until they own no partitions. Quasar refuses to stage the removal while a node on it still owns one.
- A host that stays keeps its regular nodes; change them with the node settings.

**Check** runs the same checks without staging anything. **Stage host change** stages the new inventory like other deployment changes, with a new set of cluster credentials for every host. It applies with the next cluster update in Maintenance, which stops the cluster, backs it up, activates the new inventory and starts it with the world kept. If the new inventory does not start, the update reverts to the backup on the old hosts. The update also checks that a removed host runs nothing of the cluster any more: its relay and storage service must be stopped and no node of the cluster may still run there, or the update refuses and reverts. Every node starts with the World Authority's mod Storage (mod configuration and what the mods saved in the world). A region host has no World Authority, so each activation of a cluster with several hosts, while the cluster is stopped, copies the World Authority's Storage to the other hosts, and their nodes start from that copy. Between updates, a region node that restarts gets the copy from the last update, while a node on the main host gets the World Authority's current one. A removed host is detached once the cluster serves without it. If that detach does not reach the host (it is offline, or Quasar stops right then), Quasar logs a warning and does not try again; detach it on that host with `Quasar.Host cluster detach`. An online roll cannot change the host machines.

The same through the API: `POST /api/v1/clusters/{id}/hosts-check` and `/hosts-preparation` with `{"machines": [{"hostId", "regularNodes"}], "regions": <region layout>}`, the full list of host machines the cluster should have, then `POST /api/v1/clusters/{id}/update` with the staged deployment.

## Starting and stopping

**Start** sets the cluster goal to On. **Stop** asks "Shut down cluster?" ("Players will disconnect while the cluster saves and drains."), then sets the goal to Off. A background reconciler in Quasar does the work every 2 seconds:

- Goal On: it asks the Host executor on the Gateway host machine to start the Cluster Gateway; the Gateway then starts the nodes. Status reads "Gateway reports Serving." when the cluster is up.
- Goal Off: it asks the Gateway for a graceful shutdown. The Gateway saves and drains for the **Shutdown grace period** (default 60 seconds, range 0 to 3600, set in **Cluster settings**). Quasar then records clean-shutdown proof in `cluster.json` and tells the Host executor to stop the exact Gateway process.

Start stays disabled ("Wait for stable stopped cluster services before starting") until Quasar has verified a stable stopped state: no pending deployment, restore, update or shutdown, the Host executor reachable, the Gateway process gone and matching clean-shutdown proof. A freshly activated deployment can start without proof because it has never run. The API returns `cluster_start_unavailable` in the same case.

Other controls:

- **Save world** runs the cluster-wide `save-all` command. It is disabled during another operation, when the Gateway admin connection is unavailable, or when the Gateway credential lacks management scope or save support. The tooltip explains why. The same checks apply to both button styles on every tab, including Maintenance, and the click handler checks again before submitting.
- **Restart Cluster Gateway** (Advanced cluster controls, while running) restarts only the Gateway: "Clients will reconnect; nodes keep simulating."
- **Drain** asks the Registry to move a node's work to another node. The web UI has no force-remove action. If a process needs to be killed manually, use operating-system tools on its host machine.
- Running clusters do not depend on Quasar. If Quasar stops, the Host executors keep the Gateway and nodes running.
- Plugins and their AI agents use operations with the same checks: `cluster.start`, `cluster.stop`, `cluster.save` and `cluster.gateway.restart`, `cluster.services.recover` and `cluster.recover` (the two Recovery buttons in Maintenance), and `cluster.restart`, which stops the cluster and starts it again once it has stopped cleanly, giving up after ten minutes. They need `ClusterManage` and access to the cluster. The Assistant proposes changes like these for an admin to approve, unless its settings let it apply them at once. They return the cluster operation without waiting for the Gateway; `cluster.operation` and `cluster.status` show how it went. An admin can undo a start or stop from the audit log while the cluster's goal is still what it left.

Set up a [Daily restart](DailyRestart.md) to warn players, stop cleanly and wait for a time of day and the network before starting. The schedule checks for cluster, mod and plugin updates by default.

The admin power dialog's **Save and stop all servers** includes managed clusters.
It sets their goals to Off and shows a loader with elapsed time and per-target
progress. It waits for the regular save/drain shutdown and the Host's fenced
Gateway stop confirmation. A failed or dirty cluster is reported, not
force-killed; Quasar remains running. Observed-only clusters are excluded.

### Lifecycle diagram

The **Lifecycle** panel on a cluster's **Overview** tab shows one state for the cluster. It combines the goal, the automatic cluster control status, the Gateway phase and any running update. The states are **Not deployed**, **Stopped**, **Updating**, **Starting**, **Serving**, **Degraded**, **Stopping**, **Recovery required** (automatic cluster control status `ConfigurationRequired`) and **Needs attention** (status `Failed`). The current state is highlighted. If Quasar cannot read the cluster status yet, the panel shows "Current state unknown" with the reason.

Arrows to the possible next states are numbered. The list under the diagram shows each arrow's event, its expected wait and a control when you can trigger it:

- **Start**, **Stop** and **Restart** run the same operations as the cluster buttons and ask the same questions.
- **Recover** (from Recovery required, once the goal is Off) and **Apply update** open **Maintenance**, where those jobs run with their checks and progress.
- **Set up** or **Resume setup** opens guided setup for a cluster that is not deployed.
- Other arrows, such as node failures or a hot spare taking over, say **Automatic**.

Expected waits are fixed defaults, not measurements of this cluster: about 3 minutes from Starting to Serving, the **Shutdown grace period** plus one minute from Stopping to Stopped, about 15 minutes for an update. Controls need cluster management permission. A cluster that Quasar only observes shows its state without controls.

### Machine reboot and logout

At machine shutdown or user logout, the Host executor shuts its clusters down with a save (see [Cluster hosts](ClusterHosts.md#shutdown-and-logout)). After the machine is back, the Gateway comes up in the Down phase. If the goal is still On, the shutdown was clean and the Host executor has restarted since, Quasar starts the cluster again ("The cluster was stopped cleanly outside Quasar, such as at a machine shutdown; starting it again."). Otherwise the status is `cluster_down` and the cluster waits for you.

### Recovery after an unclean shutdown

If the Gateway did not prove a clean shutdown, the cluster needs explicit recovery. With the goal Off, open **Maintenance → Recovery**, which remains available if the Gateway is unreachable:

- **Recover missing cluster services** resumes the recorded Gateway and any pending shutdown. It does not erase world state or mark a dirty shutdown as clean.
- **Recover stopped cluster after an unclean shutdown** requires every node to be stopped. It starts a new recovery generation from retained saves and plugin data. Unsaved game changes may be lost.

CLI equivalents: `cluster gateway-recover NAME` and `cluster recover NAME REQUEST.json` with `{"generation":"NEW-UUID"}`.

#### Update despite the recorded dirty shutdown

Recovery restarts the same build. If every stop of that build ends dirty, for example because a node crashes while it drains, the cluster could never take the update that fixes it. For that case, with a pending update prepared from the selected release, use **Maintenance → Pending update → Update despite the recorded dirty shutdown**:

1. Quasar asks the stopped Gateway what its last shutdown left unsaved (the Dirty list of its CleanShutdown snapshot: `node:<id>`, `partition:<id>`, `global` or voxel entries) and shows it. Accept it to continue.
2. Stopping proves every node stopped and stops the Gateway fenced, as Recovery does, then takes the pre-update backup. That backup is crash-consistent.
3. Quasar activates the update and starts it as a recovery start that may also change the revision and the node list (`CLUSTER_START_RECOVERY=update`). The listed parts come back from their newest saves; their unsaved changes are lost. Everything else had been saved.

It needs the stopped Gateway to still answer in phase Down, and a cluster release that declares `managedRecoveryUpdate: 1`. It refuses a rollback (restore a backup instead) and refuses when the Gateway lists something else than what was accepted. API callers send the list in `acceptDirtyShutdown` of the update request.

### Automatic cluster control

In **Runtime details**, **Automatic cluster control** means Quasar's background
check that the cluster is running or stopped as requested. It shows **Waiting for
first check**, **Monitoring only**, **Setup needed**, **Applying requested state**,
**Requested state reached** or **Needs attention**, followed by the current reason.
The API calls this component the reconciler.

**Host management service** means `Quasar.Host`, which starts, stops and monitors
processes on the host machine. Its count shows configured clusters, not nodes.
**Saved coordination state** shows the Cluster Registry snapshot and logged
updates, separate from world backups. Hover or focus these labels for explanations.

### Automatic cluster control status codes

| Code | Meaning and action |
| --- | --- |
| `shutdown_pending` | A shutdown is still running. "Waiting for clean Down before starting the next generation." Wait. |
| `region_relay_stop_pending` | The cluster is Down, but a region relay's machine has not confirmed that its relay stopped. The Gateway keeps running until it does. Check that machine and its Host. |
| `shutdown_unverified` | The Gateway is gone but Quasar has no matching clean-shutdown proof, also after goal Off stopped the respawn of a Gateway that did not stay up (three launches in a row, no node running), and after restoring a running cluster's (crash-consistent) backup. Use Recovery. |
| `gateway_recovery_required` | Gateway process identity does not match the record. Use Recovery. |
| `shutdown_recovery_required` | The shutdown left something dirty or failed with no active nodes. "In Maintenance → Recovery, recover the stopped cluster after an unclean shutdown." |
| `cluster_down` | Goal On but the cluster is Down and Quasar cannot prove a clean restart. Stop and start it, or recover it. |
| `gateway_start_failed` | The Host executor could not start the Gateway. See **Last Cluster Registry process output** on the cluster page. |
| `gateway_api_starting` | "Gateway process is running; waiting for its admin API." |
| `gateway_stop_fencing_unavailable` | The Host executor is too old. Update it ([Cluster hosts](ClusterHosts.md#automatic-updates)). |
| `deployment_pending` | An activation or restore is incomplete. "Complete the managed update or restore before submitting cluster commands." |

## Cluster settings and configuration profile

In [Simple mode](DashboardMode.md#applying-settings-to-a-cluster), saving stages the profile, and one button applies it.

**Settings → Cluster settings** (needs configuration editing) has:

- **Server name**: the name in Quasar lists.
- **Configuration profile** and **Stage profile changes**: prepares a new deployment on every host machine with the selected profile. The list shows [cluster profiles](ConfigProfiles.md#cluster-profiles) and the cluster's current profile; staging another profile that is not a cluster profile is refused. Allowed changes are session settings, administrators, mods and plugin selections. Network and dedicated-server root settings cannot change this way ("Cluster network and dedicated-server root settings cannot change through a preserved-world profile update."). If managed Magnetar was updated since the cluster's runtime snapshot was frozen, staging freezes the installed Magnetar together with the plugins it exported, as long as its PluginSdk contract satisfies the cluster release's. The change applies during a [restart update](#queue-a-deployment-for-restart) or when you **Apply pending update** in Maintenance. Quasar refuses to apply if the staged profile was edited or deleted after staging. **Pending update** then says so and disables **Apply pending update**; stage the profile again. Staging a profile and a release works in either order, see [Staging a release and a profile together](#staging-a-release-and-a-profile-together).
- **Hot spares** and **Stage hot spare change**: changes how many hot spares the cluster has. A spare is an extra node, so this prepares a new deployment on every host machine that adds or removes spare nodes; nothing else changes. New spares go where guided setup would put them, from the Gateway host machine on, at most 32 nodes per machine, and a removed spare is the last node of its machine. The change applies during a [restart update](#queue-a-deployment-for-restart) or when you **Apply pending update** in Maintenance, which stops the cluster cleanly, activates the new node list and starts it again. Adding spares needs a cluster release that supports them ("This cluster release does not support hot spares..."). A cluster whose nodes Quasar's setup did not lay out cannot change its spares here ("This cluster's nodes were not laid out by Quasar's setup...").
- **Regular nodes** and **Stage regular node change**: changes how many nodes serve partitions on one host machine (a **Host machine** list appears when the cluster has more than one), keeping the world. The host's hot spares stay: its first nodes serve and the spares come after them, so adding nodes turns the first spare into a serving node and adds a new spare after it, and removing nodes turns the last serving node into the spare and removes the nodes after it. Existing nodes keep their ids and ports. It applies through **Apply pending update** like a hot spare change: every node ends cleanly, the new node list starts, and the cluster spreads the partitions over it. The saves of a removed node are served by a live node of the same host machine. At most 32 nodes per machine, spares included. API: `POST /api/v1/clusters/{name}/regular-nodes-preparation` with `{"regularNodes":6}` (and `"hostId"` on a multi-host cluster); CLI: `./Quasar cluster regular-nodes-prepare NAME COUNT [HOST] --idempotency-key KEY --timeout 600` (the staging prepares every host machine before it answers; at the default 30 s timeout it is cancelled and stages nothing).
- **Shutdown grace period (seconds)**: used on the next managed shutdown.
- **Save cluster settings**.

### Steam login token of a cluster

**Settings → Steam login** (needs configuration editing) takes an optional Steam game server login token for the cluster. The cluster's public Steam server is its Cluster Gateway, so only the Gateway uses the token, as `CLUSTER_STEAM_LOGIN_TOKEN`; game nodes, the World Authority, region relays and the storage service never get it. With a token the Gateway keeps its Steam ID across Gateway processes and Gateway swaps, so players' favorites and server-list sites keep finding the cluster. Without one it logs in anonymously and gets a new Steam ID per Gateway process.

Create the token for app ID 244850 at `https://steamcommunity.com/dev/managegameservers`, and use a token no other server or cluster uses: Steam disconnects a server when another one logs in with the same token, and Quasar refuses a token that another server or cluster on this Quasar has. The section shows **Set** (last four characters) or **Not set**, with **Replace** and **Clear**; the token itself is never shown.

Saving hands the token to the Gateway's Host executor, and Quasar sends it again whenever it starts the Gateway. The running Gateway keeps its Steam login until its process next starts: **Restart Cluster Gateway**, a Gateway swap during a deployment or update, or a cluster restart. A Host executor from an older Quasar release cannot take the token; the section then says "The Gateway Host runs a Quasar.Host that cannot pass a Steam login token to the Gateway. Update the Host executor; until then the Gateway logs in to Steam anonymously." Converting a standalone server to a cluster moves the server's token to the cluster, and converting back moves it to the new server, unless the destination already has a token. Deleting the cluster deletes its token.

Cluster profiles must list administrators as numeric SteamID64 values and have max players of at least 2. Otherwise staging, setup and conversion fail with "Administrator '…' is not a SteamID64; a cluster accepts only numeric Steam IDs." or "Max players is N; a cluster needs at least 2."

Guided setup copies the chosen profile to a new profile named "<Server name> (cluster)", so later edits to the original profile do not affect the cluster.

### In-game names and Message of the Day

**Server name** in Cluster settings only renames the cluster in Quasar. The names players see live in the deployment: the in-game world name comes from guided setup (`inGameWorldName`, else the Server name) or, for a converted server, from its In-game world name. The Message of the Day comes from the profile, and **Stage profile changes** picks up a changed one.

The web UI has no field to change the in-game names. Use the API: `POST /api/v1/clusters/{name}/names-preparation` with `{"serverName":"...","worldName":"..."}` (needs cluster manage and configuration editing; a blank or missing name stays as it is). It prepares a new deployment and also writes the world name into the world's `SessionName`, without bringing along unstaged profile edits. The names stay staged until the next activation, even when you select a cluster package or stage the profile afterwards, also after a failed staging. Apply them with **Apply pending update**. A cluster deployed before profile patches existed needs one profile staging for `SessionName` to change.

### Bugfixes and Performance by default

These defaults protect against known game crashes and reduce CPU overhead and
simulation pauses. Node crashes or prolonged stalls can interrupt players, trigger
partition recovery and lose unsaved progress. Guided setup explains the risks and
asks for confirmation before skipping missing defaults. Existing profile plugins
stay selected. Keep both plugins enabled for production clusters.

New clusters get the Magnetar Hub server plugins Bugfixes and Performance with their default settings, unless the operator unticks **Enable the Bugfixes and Performance server plugins** in guided setup (see [Guided cluster setup](ClusterSetup.md#create-the-cluster)). Quasar records in the profile that it offered them (`offeredDefaultPlugins` in `profile.json`), whether they were taken or not, and never adds them to that profile again: removing either one from the cluster's profile sticks.

Quasar does not add them to existing clusters by itself. When the profile selected under **Cluster settings** lacks one of them and was never offered them, a notice offers **Add to profile**, which saves the profile with the missing plugins (then stage the profile changes and apply the update as usual), and **Don't offer again**. Other servers and clusters that use the same profile get the added plugins at their next restart or profile update.

## Plugins on clusters

Every node (regular nodes, the World Authority, spares and replacements) runs the same common plugin files with the same settings. Quasar builds them once, freezes them with their source commits and copies the frozen set to every host machine. Nodes do not download from the plugin hub or compile on their own.

- The cluster package ships the role plugins `cluster-node` (regular nodes) and `cluster-wa` (World Authority). Quasar does not let you choose them.
- Magnetar's exporter always adds `direct-transport`, pinned to its Magnetar Hub entry. A `direct-transport` dev folder is left out of cluster preparation.
- Quasar adds the Quasar Agent (`quasar-agent`) pinned to Quasar's own source commit. This needs a published Quasar build; a build without commit information fails with "The Quasar build has no source commit provenance."
- A server-side companion of a Quasar UI plugin is included only when that UI plugin was installed from Quasar Hub. Other local plugins without source metadata are left out, and setup reports "left out, no provenance metadata: <names>".
- Dev folder plugins are compiled from the checkout during preparation, always as a Release build, whatever their **Debug build** setting. A dev folder is identified by its manifest `Id`, or its folder name when the manifest has none.
- A dev folder with the id of a hub plugin is a dev override and replaces the hub build, also for the core plugins Magnetar loads by itself (`linux-compat`, `dotnet-compat`). Setup and staging progress show "dev overrides, not the hub pins: <id> <commit> from <folder>", and Quasar logs the same as a warning. See [Dev overrides](Plugins.md#dev-overrides-of-hub-plugins).
- Plugins from a registered [plugin hub](Plugins.md#plugin-hubs) are frozen like Magnetar Hub plugins, at their manifest's `Commit`. Setup and staging stop with "No plugin hub or dev folder lists the selected plugins ..." when the profile selects an id no hub lists, and with "More than one plugin hub lists ..." when two hubs list it.
- [Prebuilt plugins](Plugins.md#prebuilt-plugins) are frozen by their DLL's SHA-256 instead of a commit. Magnetar checks the manifest's `AssemblySha256` again during preparation and exports it in the bundle's metadata; this needs a Magnetar release that includes CometWorks/magnetar#134, and older releases stop with "Plugin provenance requires its exact ID, repository and 40-character commit". Setup and staging stop with "Magnetar's plugin export does not match the prebuilt plugins Quasar staged: ..." when the export reports another build, a prebuilt plugin Quasar did not stage, or a bundle whose files differ from the staged ones ("{id} (its exported files differ from the ones staged)").

### Plugin settings

A cluster has one plugin configuration for all its nodes, like a single server. The [Plugins page](Plugins.md#plugin-configuration) lists each deployed cluster once, as "<name> (cluster)", next to the standalone servers; nodes are not listed one by one. **Settings** on the cluster page links to it. Selecting the cluster shows the normal plugin settings editor for each plugin in the saved preparation. **Save and stage update** prepares a new deployment for all nodes; it does not change running nodes. Apply it from **Maintenance → Pending update → Apply pending update** (full downtime). Editing needs the `ClusterManage` permission; without it the page says "Cluster plugin configuration requires cluster management access because it may contain credentials." If a cluster has no editors, the page says "No editable plugin configurations are available in the saved preparation. Complete guided setup or prepare an imported deployment first."

Every staging ends with a check on each Host: for each node, the Host loads the staged settings of every plugin the way that node will, in a process with the node's own environment, and compares them with what Quasar recorded. A node does the same check when it starts serving and closes if anything differs. So a plugin whose default depends on the node, for example on `CLUSTER_NODE_ID`, would close every node after the stop. The check fails the staging instead, before anything stops, with "Plugin configs fail the nodes' canonical config check, so every node would close at Serving." followed by the nodes, the config type and each differing field, for example `/defaults/havokThreadCount: canonical 6, plugin 2`. Nodes with the same differences share one entry. The running cluster and its staged changes stay as they were. Update the plugin to a build whose defaults don't depend on the node, then stage again.

New clusters start with each plugin's SDK default values. A converted server keeps the plugin settings the Agent recorded before you stopped it.

The same staging without the web UI is `POST /api/v1/clusters/{name}/plugin-configuration-preparation` with `{"pluginId":"...","configType":"...","values":{...}}` (needs cluster manage and configuration editing). `values` replaces all values of that configuration, so read the others from the saved preparation first. An unknown plugin or configuration type returns 409 `plugin_configuration_preparation_conflict`. A cluster that has not run since guided setup can get its values before its first start: its update takes no backup, because there is no world yet, and starts the cluster.

### Shared plugin storage

With one host machine, Quasar sets the plugin shared directory (`PluginStorage.GetSharedDirectory`) to `<run root>/plugin-shared` on that Host, and Host backups include it. With several host machines Quasar leaves it unset. A multi-host cluster needs a filesystem mounted at the same path on every Host and an imported deployment specification with `sharedStorageRoot`; Quasar does not create that mount and does not back it up.

## Mods and content updates

The **Configuration profile** panel under **Maintenance**, below **Mod and plugin updates**, chooses and stages the cluster's profile (the same **Configuration profile** and **Stage profile changes** as above). Like **Mod and plugin updates**, it is collapsible and opens by itself when the profile changed since the running deployment and isn't staged, when Quasar has no record of the deployed profile, or when the profile lacks the default plugins.

An enabled [daily restart](DailyRestart.md#automatic-updates) can update mods and plugins even when the cluster package is current. Newer verified versions take precedence over staged and queued versions, including explicit plugin selections for the restart. To review changes yourself, turn off **Update the cluster, mods and plugins during restart** in **Settings → Daily restart**.

For manual updates, open **Maintenance → Mod and plugin updates** on the cluster page.

1. **Check content updates** reads the Steam Workshop `time_updated` timestamp of each mod in the cluster profile and compares the deployed plugin commits with the hub that lists each plugin. Scheduled checks follow the Quasar update check setting (every 15 minutes by default). Repeated manual checks share one run and are limited to one per minute.
2. **Queue mod and plugin updates** saves the observed changes as a pending request.
3. **Stage queued content updates**, further down in Maintenance, (needs configuration editing) restages the whole profile: the staged one if you staged a switch to another profile, else the active one. Quasar downloads each changed mod with its managed SteamCMD, checks the Workshop timestamp before and after the download, checks each queued plugin commit against Magnetar's export, and prepares every host machine. It clears the queue only when every Host prepared successfully.
4. **Apply pending update** stops the cluster, backs it up, activates the new deployment on every host machine and starts it again if it was running.

Workshop downloads try anonymous SteamCMD first. Private items need a Steam account in the Steam Workshop settings, otherwise staging fails with "SteamCMD could not download Workshop item <id> anonymously." When a download fails or runs out of time (15 minutes, for example while SteamCMD waits for a Steam Guard code), `quasar.log` has SteamCMD's output under `steamcmd failed downloading Workshop item <id>` or `steamcmd timed out downloading Workshop item <id>`, with the Steam account name and password replaced by `***`. An anonymous failure that Quasar retries with the Steam account is logged at Info only. Cluster profiles include MagnetarMod (Workshop ID 3750200326) in the mod list. It is required for guest lobby access and teleporter permissions. Quasar keeps it when clearing mods and restores it if an edit to the profile JSON removes it. Managed nodes load the staged profile. After applying an update, check content again to compare Steam's timestamps with the newly deployed versions. Older deployments without recorded mod versions use the first observed timestamp.

A plugin that a registered dev folder overrides shows "Not checked against a hub" with the note "Dev override: staging builds this plugin from the dev folder <folder>, not from its hub, so hub commits are not observed." in this panel, and its hub commits are never offered as an update. New commits in a dev folder reach the cluster only when you stage the profile again; removing the dev folder and staging again returns the cluster to the hub build.

The Magnetar companion of a UI plugin, such as Entity Viewer's, isn't on a Magnetar plugin hub either. It shows "Not checked against a hub" with a note: staging pins it to the UI plugin installed in Quasar, so update that plugin on **UI Plugins** and stage the profile again.

A [prebuilt plugin](Plugins.md#prebuilt-plugins) shows its pin as `sha256:{hash}`, "Not checked against a hub" and the note "Prebuilt plugin: pinned by its assembly hash, so no hub commit is observed.", and is never offered as an update. Replace its files, update the hashes in `prebuilt-plugins.json` and the manifest, and stage the profile again to deploy a new build.

None of these notes counts as a failed check, so a daily restart with nothing else to update reports "No updates found.".

Observations live in `<install root>/ClusterContentUpdates.json`. If that file is damaged, checks pause with "Saved content observations are unavailable. Restore ClusterContentUpdates.json and restart Quasar; checks are paused to preserve baselines."

### Mod configuration files (world Storage)

Some mods read their settings from the world's `Storage` folder, for example Modular Encounters Systems from `Storage/1521905890.sbm_ModularEncountersSystems/Config-General.xml`. Do not edit those files in Quasar's state folders: every node, the World Authority and the spare have their own copy of the world. Stage them instead:

1. Put the files in a folder laid out like the world's `Storage` folder, one subfolder per mod (`<folder>/1521905890.sbm_ModularEncountersSystems/Config-General.xml`).
2. Run `./Quasar cluster world-files-prepare NAME <folder> --idempotency-key KEY` (API `POST /api/v1/clusters/{name}/world-files-preparation`, needs cluster manage and configuration editing). Quasar adds or replaces those files in the cluster's world seed, sends each host machine only the changed files and prepares a new deployment. The cluster keeps running.
3. **Apply pending update** (or `cluster update`) stops the cluster cleanly, backs it up, activates the deployment and starts it again if it was running. On activation each host machine copies the changed files into the World Authority's and every node's world, spares included.

Later updates (profile, release, hot spares, plugin settings) keep the new world seed, so they keep the files and copy nothing again. Files a mod rewrites on the World Authority stay as the mod wrote them until you stage that file again. `./Quasar cluster world-files NAME` lists the `Storage/` files of the seed with their SHA-256. Only files under `Storage/<mod folder>/` are accepted, at most 1000 files and 16 MiB per staging; files are added or replaced, never deleted. Every host machine needs a Host executor with this feature; an older one is refused with "Host … cannot update world files: update its Host executor first."

The World Authority's copy of the mod Storage is the cluster's copy. Every time a node process starts, its host machine replaces the node's world `Storage` folder (in `premade-world` and `Saves/<world>`) with the World Authority's (on a node's first start too, so a new node or spare reads the World Authority's mod configuration from its first session on), and the node's own `Storage` folder (the mods' local and global storage) with the World Authority's. What a mod writes on a regular node therefore lasts only until that node restarts. The World Authority's world `Storage` is its `premade-world` copy with the files it saved while running on top, so its own writes survive its restart too. Only a host machine that runs the World Authority can do this; nodes on the other host machines keep the prepared seed and the files their mods write.

## Cluster release updates

Quasar checks the latest cluster release on the update interval (15 minutes by default) when at least one cluster has a package selected. A different release lights the update bell, appears on the cluster page and under **Updates → Cluster packages**. These periodic checks only notify. A [daily restart](DailyRestart.md#automatic-updates) also checks during its clean stop and can apply a higher version along with content updates. Quasar includes completed staging and queued content in the same update.

Maintenance shows **Stage N of M** while it stages releases, transfers files, backs up a cluster or restores it. Applying an update has its own bar. It follows the host checks, shutdown, backup and activation checks, deployment activation, and startup when required. Reopen Maintenance to see the current stage. If Quasar starts recovery, the bar follows the restore instead.

During an update, the fleet and cluster overview show **Updating** even while the Gateway is offline. Maintenance follows the update automatically and displays its outcome. Live tabs and lifecycle controls become available again as their prerequisites are met. An update that cannot proceed shows the reason in Maintenance.

### World conversion to world units

Cluster releases from 0.4 store the world as units instead of partitions and cannot run a partition world. The managed update from an older release converts the world itself; there is nothing to run by hand. It needs Quasar.Host from the same Quasar release on the Gateway machine.

What happens during such an update:

1. Before anything stops, Quasar checks that the Gateway Host can convert. The update cannot skip its backup.
2. The cluster stops cleanly and is backed up.
3. **Converting the world to units** shows in Maintenance. The Gateway Host reads the registry and every partition save with the new release's own tools and does a trial run first. Nothing of the world changes yet. This takes seconds to several minutes.
4. The Host copies the registry, converts it and activates the new release. The cluster starts, and Maintenance shows how many units and grids were converted and which objects were dropped. Loose floating objects far from every unit, meteors and missiles are dropped by design.

If the conversion cannot be done without loss, nothing changes: the update is abandoned with the reason, and the cluster starts again on its old release. A Quasar or Host restart during the update is safe; the update carries on.

To go back afterwards, stop the cluster and restore the backup the update took **with the backup's dependencies**: `Quasar cluster restore <Cluster ID> <backup ID> --dependencies backup --idempotency-key <key> --wait`. The restore in Maintenance uses the current dependencies and cannot do this. An older release cannot read a converted world, so **rollback** and a restore of that backup onto the new release are refused. A failed start after the conversion reverts this way by itself.

A cluster on several host machines must be stopped before this update, and the Gateway machine must be able to read every partition save. Saves kept on other machines are not copied there; the update then refuses, and the world has to be converted by hand (see the cluster release's documentation).

### Queue a deployment for restart

In **Maintenance → Pending update**, choose **Queue for next restart** beside **Apply pending update**. The cluster keeps running. The queue survives a Quasar restart and applies once on the next scheduled restart or full cluster **Restart** from the dashboard, API or Discord. Restarting only the Gateway, crash recovery and a separate **Stop** and **Start** leave it queued.

With [automatic updates](DailyRestart.md#automatic-updates) enabled, the daily restart already includes changes staged in Quasar. Queuing also covers a manual restart or a schedule with automatic updates off. With checks off, Quasar applies the prepared deployment as it stands. A manual restart checks the deployment before stopping. A failed check leaves it queued for review.

**Cancel queued update** keeps the deployment staged and holds automatic updates for that revision. Queue it again, apply it now or stage a replacement to resume. Staging a replacement clears the previous queue choice. If you queued observed mod or plugin versions, stage those first to use this button. Automatic daily updates can stage those observations themselves.

The SDK operations `cluster.maintenance.queue-restart` and `cluster.maintenance.cancel-restart-update` take `uniqueName` and the prepared `revision` and require cluster management. In `cluster.maintenance.status`, `restartUpdateQueued` is true for queued, false for held and null for the schedule's default behavior.

### Stage the latest release

1. **Maintenance → Release update → Stage latest release** selects the release, freezes matching dependencies and prepares every host machine from the saved world seed and topology. Queued mod and plugin changes and a staged profile are staged together with it, see [Staging a release and a profile together](#staging-a-release-and-a-profile-together). The cluster keeps running. The same step without the web UI is `./Quasar cluster release-update-prepare NAME --idempotency-key KEY` (API `POST /api/v1/clusters/{name}/release-update-preparation`, needs cluster manage and configuration editing). Like the button, it reuses the current dependency snapshot's DS, Magnetar, Direct Transport and common plugins when they fit the new release (its PluginSdk and its Space Engineers version), so a cluster from guided setup needs no configured dependency sources. Otherwise it freezes the installed ones. `package-select` on its own clears the dependency snapshot.

### Staging a release and a profile together

A release update and profile changes (mods, plugins, plugin settings, session settings) can go out in one **Apply pending update**, staged in either order:

- Profile first, then **Stage latest release**: the release staging stages the staged profile again on the new release. Quasar rebuilds the profile's plugins with the release's Magnetar and keeps the other staged changes (hot spares, names, world files, plugin settings). This needs configuration editing; without it Quasar refuses with "Configuration editing permission is required to stage a release together with staged profile changes or queued content."
- Release first, then **Stage profile changes**: the profile is staged on the staged release.

**Pending update** lists what the update carries: **Cluster release** with the new version and **Configuration profile** with the staged profile's name. Earlier Quasar versions dropped a staged profile when a release was selected. The update then ran plugins built for the staged profile with the old profile's mods and settings, and the Configuration profile panel reported that the profile changed since the running deployment was staged. Stage the profile again and apply it to fix a cluster in that state.

A cluster release that names the game version it was built for (`spaceEngineersVersion` in `cli/deployment-capabilities.json`) runs only on that DS version. Staging, deploying and restoring check it against the DS in the frozen dependencies and stop with "Cluster release <v> cannot run on the frozen Dedicated Server: it is built for Space Engineers <x>, but the Dedicated Server is <y>. …". Update the DS on the Updates page and use **Freeze selected dependencies**, or select a cluster release built for that DS. A release without the field is accepted.
2. **Maintenance → Pending update → Apply pending update** starts the full-downtime update: Stopping, Activating, Starting, Complete. Quasar checks every Host first, then stops the cluster, takes a backup under the update ID, activates the new deployment on every Host and starts it.

### Online roll

A Gateway swap replaces the Registry process. The Steam relays and shared storage service keep running. A new build of them takes effect at the next start of the cluster; the Gateway refuses the swap if the new build cannot talk to the running relays. Changes to their ports or launch settings need a stopped update. Every Host checks these settings and the required Host list before staging the candidate. Upgrade all Host executors before rolling. Quasar verifies the active and staged bundle hashes on every Host before asking the Registry to confirm. If a Host goes offline after that decision, bring it back and repeat the confirmation to finish promotion.

A staged change that touches one plugin, or one plugin's settings, or the cluster's own node plugins, or one world mod, can roll onto the running cluster instead (SE-2095, SE-2154). `./Quasar cluster roll-start NAME --idempotency-key KEY` (API `POST /api/v1/clusters/{name}/roll` with `{"id": "<new UUID>"}`, needs cluster manage) checks that every Host can carry the prepared deployment next to the running one, stages it there and hands the round to the Gateway. The Gateway restarts the hot spare on the new build first, then drains the oldest node into it, restarts that node's slot on the new build as the next spare, and so on until every regular node runs it. Players keep playing; each moves with its partition like in any node rotation. After each step the Gateway checks aborted handovers, simulation speed, failed recovery loads and node start failures, and stops the round on the first problem.

`./Quasar cluster roll NAME` shows the round, `./Quasar cluster roll-abort NAME REASON` stops it where it is. Stopping rolls nothing back: the nodes that already moved keep the new build. A roll needs a running cluster with a hot spare and a release whose Gateway offers `roll=v1`. It refuses changes it cannot carry and names them: an added, removed or reordered mod, the world seed and settings, the Dedicated Server, Magnetar, Direct Transport, slot or Host changes, and changes to more than one component at a time. A change to the Gateway alone is refused too, because it is swapped instead (below). Apply those with **Apply pending update**.

A new version of a world mod rolls when it changes only scripts (`Data/Scripts`) and client assets (textures, audio, video, fonts, localization, Workshop metadata). Each slot that restarts on the new build gets that build's copy of the mods; its world and storage stay. Nodes on both builds must agree on what they simulate, so a mod version that changes definitions (any `.sbc`), models (the server builds collision shapes from them) or other files, like planet maps or voxel files, is refused with the mod, the file and the reason, for example `mod 123: Data/Blocks.sbc changes definitions, ...`. The World Authority keeps the old mod build until it restarts or a standby takes over. Once a round has started, the Gateway refuses a roll onto any other build until the cluster is updated with a stop, which also ends the roll.

### Gateway update by quick reconnect

A staged change to the cluster Gateway alone (the cluster package without its node plugins) does not need a stop either (SE-2104). Warn players 5, 3 and 1 minutes beforehand and again at the start. Explain that play pauses and reconnecting takes about a minute. Allow two minutes for maintenance. Then run `./Quasar cluster gateway-swap NAME --idempotency-key KEY` (API `POST /api/v1/clusters/{name}/gateway/swap` with `{"id": "<new UUID>"}`, needs cluster manage). Quasar stages the change on every Host and checks that the new Gateway build is compatible with every running node; a refusal changes nothing. On builds with maintenance pause support, the Gateway waits until the nodes and World Authority have paused simulation. It freezes global commands and saves the global state before the Host replaces it. Play resumes once the new Gateway has confirmed the links and pause acknowledgments. Every player is sent back to the main menu and joins again by itself, within a minute on a test host; characters stay where they were. A Steam player's game rejoins the same address; with a game server login token (`CLUSTER_STEAM_LOGIN_TOKEN`) the server also keeps its Steam ID, so favorites keep pointing at it. `./Quasar cluster gateway-swap-status NAME` shows the last swap and how long the commands were frozen. `./Quasar cluster gateway-swap-back NAME` goes back to the running deployment's Gateway the same way. If the new Gateway fails to start within 120 seconds, Quasar restores the old build. A live replacement still waiting for nodes stays paused and Quasar reports the timeout. The swap needs a release whose Gateway offers `gatewaySwap=v1` and nodes of a build that keeps their commands during the swap.

For a manual update, a cluster that is stopped when the update begins stays stopped: the update ends with Complete right after activation, without Starting, and the next **Start** runs the new deployment. Nothing in it needs the Gateway or the game, only the Host executors. The same holds for `./Quasar cluster update NAME request.json --wait` and `POST /api/v1/clusters/{name}/update`; `--wait` returns at Complete. The one exception is [Update despite the recorded dirty shutdown](#update-despite-the-recorded-dirty-shutdown), which must start the new deployment once as a recovery start.

For a daily restart, the schedule starts its own newly activated deployment once the time and network checks pass. The update then watches startup and can revert if the new deployment fails.

For routine deployments through `cluster update NAME FILE` or the API, you can set `"skipBackup": true` in the request. First check that the lifecycle response includes `Quasar-Update-Skip-Backup: 1`. Omit the field for risky changes such as save migrations or moving the cluster to different Hosts. A dirty shutdown requires a backup. A change to profile settings or mod files can skip it when the lifecycle response also includes `Quasar-Update-Skip-Migration-Backup: 1`; older versions refuse that skip with HTTP 409 `profile_backup_required`. To check a staged revision before the stop, append `?skipBackupFor=` and the revision to the lifecycle URL. Keep scheduled backups paused through the post-deploy checks if you pause them for the update. Check `backup` in `cluster update-status` for the snapshot ID. Skipping the backup leaves no automatic way to restore the previous world if startup fails. Scheduled updates and the dashboard still take or reuse a backup.

While an update runs, goal changes, commands, backups, restores, deletion and staging are locked. The only command allowed is an emergency shutdown while the update stops or starts the cluster; it closes the update.

If an update gets stuck, **Abandon update** (`./Quasar cluster update-abandon NAME --idempotency-key KEY`) closes it without rolling anything back. A refused staging (`profile_preparation_conflict`, or the same for hot spares, names and other stagings) names the update, what it waits for and this way out. Quasar gives up by itself after 60 minutes in Stopping, 30 minutes of failed attempts in Activating or 60 minutes in Starting, and writes the reason to the update's last error.

If nodes keep failing at startup, for example because a plugin throws in its preload hook, the update's last error says so as soon as the Gateway stops respawning them: which nodes, the exception they reported and where the node log is on the Host. When all of them fail, Quasar gives up 12 minutes after Starting began, once the Gateway's retry has failed too, and reverts if it has a pre-update backup. Then stage the fixed build and apply it as usual.

To stage a fixed build sooner, abandon the update, then stage and apply the fixed build as usual. The world comes from its newest cataloged saves, since the failed deployment never ran.

When Quasar gives up:

- Before any Host switched, the previous version carries on, and Quasar restores the On goal if the cluster was On before.
- After activation without a backup, Quasar keeps the new deployment. A rollback keeps the current world and plugin data.
- With a backup, Quasar reverts from the pre-update backup (phase Reverting) and starts the previous version again if it was On. A revert that cannot finish in 3 hours is given up, with the backup named in the error.

**Advanced deployment tools → Roll back binaries and configuration** reuses the update workflow with the previous installation and keeps the current world and plugin data.

Every staging step (release update, hot spares, plugin settings, profile) builds on the saved preparation only while it belongs to the running deployment or to the change Quasar staged on top of it. A restore that was prepared but failed, a rollback, or a package selection that discarded a staged change leaves an older saved preparation. Staging then builds on the running deployment's own preparation instead and says so, naming any Steam or Direct Transport address that would otherwise have changed back. A package selection also discards a staged profile: the cluster keeps its active profile until you stage the other one again. A profile staging that failed or was refused ("The selected profile changed during preparation") discards nothing: stage again and the earlier staged changes are still there. A candidate from a refused staging can't be applied until then.

## Backups and restore

Cluster backups are native snapshots taken by every Host executor.

- **Back up stopped cluster** makes a clean (`Quiescent`) backup. It needs clean-shutdown proof.
- **Back up running cluster** makes an online (`CrashConsistent`) backup without downtime. Quasar runs `save-all`, the Gateway copies its registry database, then each Host writes its snapshot archive, including metadata, at up to the **Running cluster copy rate** (Backups page, default 32 MiB/s, range 1 to 4096). The cluster package must support online registry copies, otherwise "This cluster's Gateway cannot copy its registry while it runs. Update the cluster to get online backups." A backup refuses to start while Quasar restarts for an update ("Quasar is restarting for an update. Take the backup once it is back."); a scheduled one simply waits. A Quasar update waits up to 30 minutes for a running backup before it restarts Quasar.
- [Back up during restart](DailyRestart.md#restart-backups) moves automatic backups to the daily clean stop and skips online catch-up. With **Also back up running clusters whose daily restart takes a backup** on [Backups](Backups.md), the timed online backup runs as well.
- The default server backup schedule on the **Backups** page covers clusters too: a cleanly stopped cluster gets a `Quiescent` backup, a running one a `CrashConsistent` backup. Retention keeps the newest **Keep last N backups** automatic backups plus the newest `Quiescent` one. A running cluster that is still starting or stopping is not backed up yet: the scheduler waits until its Gateway serves, and records no failure. A failed scheduled capture is retried after an hour. Manual backups are kept while the cluster exists. While an online backup copies a cluster, the Host refuses content collection ("Cluster storage is in use (an online backup or a preparation); collection is deferred." in the Quasar log); Quasar collects again after the copy. Other causes repeat the "collection deferred" warning about once a minute until they are fixed, and nothing unreferenced is pruned in the meantime. A dependency snapshot path that collection refuses is named in the warning ("Dependency snapshot <hash> lists an invalid path: <path>"). Up to Quasar 1.8.3, a `:` in a file name of the DS install, such as a Wine-style `DedicatedServer64/C:/users/...` folder, deferred every pass with "Invalid archive path." (SE-2423).
- Quasar keeps the newest 3 backups made specifically for managed updates and the newest 3 made for conversions. When an update reuses a restart backup, the **Servers** rule controls its retention. Older backups that don't record a purpose are kept.
- A backup leaves out each node's mods (activating the restored deployment writes them again from the profile) and the cluster plugin's handover diagnostic dumps (`data/cluster/handover-diff`). Restoring it needs a deployment whose profile pins the mods; otherwise the restore stops with "The snapshot left out node mods that the candidate deployment does not pin".

To restore, stop the cluster, open **Maintenance → Backups**, pick **Backup to restore**, choose **Prepare restore with fresh credentials**, review the generated request under **Restore prepared backup**, then choose **Restore backup**. From the command line, `Quasar cluster restore <Cluster ID> <backup ID> --idempotency-key <key> --wait` does both in one background operation; stopping the wait doesn't stop the restore. Restore always rotates the cluster's runtime credentials. The restored world runs on the cluster's current package and game (dependency) version, not the ones saved with the backup; add `--dependencies backup` to bring those back too. Use `--dependencies backup` for the way back from a failed update: the backup's plugin configuration belongs to the plugin builds it ran, and a plugin build that added or changed options refuses it, so every node would restart in a loop. Quasar refuses a restore onto the current version when it sees that the plugin configuration of the current builds differs from the backup's, and names the plugins. Either way the restore stops if the release was built for another Space Engineers version than the DS it would run on (see [Cluster release updates](#cluster-release-updates)). After a restore of a cleanly stopped backup the cluster shows Down and can be started or updated right away. After one of a running cluster's backup it shows `shutdown_unverified`: use Recovery. Each Host keeps the replaced runtime data beside the restored one. If the saved profile changed after the backup's deployment, the cluster's profile stays unset and the Cluster settings panel asks you to choose and stage one.

Cluster backups live in `<backup directory>/Clusters/<hash of the Cluster ID>/`. See [Backups](Backups.md) for the backup directory.

## Convert a standalone server to a cluster

Use **Convert to cluster** in the server's **More server actions** menu (page `/servers/<Server ID>/convert-to-cluster`). It needs cluster manage, server editing and configuration editing permissions, plus access to the destination cluster.

1. Choose **Create a new cluster** or an empty existing cluster in **Destination cluster**.
2. Click **Convert to cluster**. These are the only setup controls.

Quasar checks access restrictions and recorded plugin settings, reserves the source against other offline operations and supervised starts, saves and stops it if needed, and disables its automatic startup. It waits up to five minutes for a graceful stop without force-killing it. The source data remains intact and the converted cluster stays stopped for review and manual player cutover.

If the review finds a blocker (see the list below), the page shows it and **Convert to cluster** stays disabled.

Quasar generates a new cluster ID (`cluster-` plus 32 hex characters) when needed and keeps the source's server/world names. It chooses an enrolled host matching the destination address, otherwise the local Linux Host, otherwise the first enrolled host. Quasar starts the local Host when supported and waits for the selected Host to connect. Windows and container installs need an enrolled Linux host when local hosting is unavailable.

Quasar chooses free managed ports, downloads a compatible release, prepares the source's plugins, freezes runtime dependencies, detects the game build, and generates and installs credentials. Existing empty clusters receive these managed settings automatically. Conversion uses two regular nodes, one hot spare and World Authority on one host, so plugin shared storage works without a manual shared mount. Capacity can be changed later.

Quasar then takes server and world backups, converts a world copy with MagnetarWorld, stages the profile's Workshop mods (a profile with mods needs the Steam Web API key), transfers verified inputs, and prepares and activates the stopped cluster. The cluster gets a copy of the source's profile named "<cluster name> (converted)"; the Bugfixes and Performance defaults are not added. Keep its public UDP port open through the firewall. The conversion URL and generated placement allow the same attempt to resume after an interruption.

Conversion is blocked when:

- The profile has a server password, group whitelist, bans or reserved slots: "This cluster package cannot transfer password, group whitelist, bans or reserved slots. Conversion is blocked to preserve access restrictions."
- The online mode is not public: "This cluster package does not transfer non-public online modes."
- The profile has plugins but no recorded settings: "No recorded plugin settings. Connect the source Agent once before stopping the server, then review again."
- A plugin configuration has no clear SDK type (custom providers or conflicting live copies).
- Plugin settings were saved while the server was stopped: "Plugin settings saved while the server was stopped are still pending. Start the server once to apply them, or discard them on the Plugins page."
- The frozen plugin set does not match the source: "Frozen dependency snapshot does not contain every selected source plugin. Missing: …", "Frozen dependency snapshot contains additional common plugins; align it with the reviewed source selection." or, for a plugin pinned to a 40-character commit, "Frozen plugin commit differs from an explicitly pinned source plugin." `linux-compat`, `dotnet-compat`, `error-reporting` and `quasar-agent` may be present without being selected.
- The destination already has a deployment, or the source cannot stop cleanly. Conversion never overwrites a deployed cluster.
- A selected plugin has no source provenance: "Conversion cannot preserve plugins without source provenance: <names>".
- No host machine is available: "No cluster host is available. Install Quasar on Linux x64 or enroll a Linux host on Hosts, then retry."

Automatic ports start with a player port P of at least 28000, avoiding other managed port ranges. Registry administration uses P+16, regular node backends P+1100 onward, controls P+1200 onward and World Authority P+1164/P+1264. The converter may reject worlds it does not support. Advanced manual API/CLI conversion retains explicit topology and frozen input fields; see [Cluster conversion](https://github.com/CometWorks/Quasar/blob/main/Docs/ClusterConversion.md).

## Convert a cluster to a standalone server

On the cluster page, open **Maintenance → Convert to a standalone server → Open conversion wizard** (page `/clusters/<Cluster ID>/convert-to-server`).

1. Stop the cluster cleanly. A cluster that has never run since setup cannot be converted: "The cluster has not run since setup, so it has no saved state to convert. Start the cluster once first."
2. Enter **Server ID**, **Server name**, **Public server port** and a base configuration profile.
3. Confirm. Quasar backs up every Host, reassembles the world from those copies (no shared filesystem needed) and creates the standalone server with Goal Off and autostart disabled.

Session settings and mods come from the converted world. Quasar copies the base profile to "<Server name> (converted)" and removes `cluster-node`, `cluster-wa` and `direct-transport`. The cluster's plugin settings are written to `cluster-plugin-configurations.json` in the new server's folder for you to review and reapply; Quasar does not write them into plugin-owned files. Shared plugin records and per-node private files stay in the backup.

### Progress and resume

The cluster-to-standalone wizard asks you to confirm that you reviewed the source,
destination, frozen plugin versions and plugin settings. Standalone-to-cluster
conversion needs only a destination choice and **Convert to cluster**.

Clicking **Convert to cluster**, **Back up and convert** or **Resume conversion** immediately replaces
the button with a loader, including while Quasar checks permissions and validates
the request. Repeated clicks cannot start another attempt. Errors appear beside
the conversion controls, and the button returns after a failed attempt.
Conversion shows the current activity, stage number and elapsed time. Conversion
to a cluster has eight stages. Conversion to a standalone server has four. An
interrupted conversion shows the stage it reached and the error.

The conversion page shows the phase and a **Conversion ID**, also in the page URL (`?conversion=<uuid>`). Reopen that URL to resume an unfinished conversion. Completed conversions offer **Review destination** and no longer show **Resume conversion**, including when reopened. **Edit as a new conversion** starts over with a new ID. Work files are in `<backup directory>/Conversions/<uuid>/`. The world converter and large transfers have a 2-hour limit; ordinary Host executor requests time out after 30 seconds.

## Delete or forget a cluster

The delete icon on the card or page opens a dialog:

- **Delete definition** archives the cluster definition. Nodes must be stopped and all operations complete; Quasar checks each Host executor first. A Gateway still running or being respawned, such as after an unclean shutdown, is stopped once every Host proves its nodes stopped; nothing is saved. Delete refuses while a node runs or the Gateway's process state is unknown. API: `DELETE /api/v1/clusters/{name}` (204, or 409 when blocked).
- **Forget registration without checking remote processes** needs the Cluster ID typed exactly. Running processes keep running. API: `DELETE /api/v1/clusters/{name}/registration?confirmation={name}`.

After a delete, Quasar asks each host machine's Host executor to detach the cluster, so the Host stops polling and supervising it. Detaching is refused while a node or the Gateway still runs, the Gateway goal is On, an activation or restore is unfinished, or the deployment changed. The Host moves the cluster's attachment, Gateway specification and activation journal to `state/detached/<timestamp>-<Cluster ID>/`. Worlds, run roots and snapshots stay where they are until the retention below ends. When a Host is too old or refuses, the deletion still stands and Quasar logs a warning with the `Quasar.Host cluster detach` command to run on that machine (see [Host command line](ClusterHosts.md#host-command-line)). Forget does not detach: run that command once the processes are stopped.

Both keep worlds, Host data and backups for the **Keep deleted clusters (days)** set on the Backup page (default 7, 0 keeps them forever). Then Quasar removes them, manual backups included; see [Cluster storage](https://github.com/CometWorks/quasar/blob/main/Docs/ClusterStorage.md#deleted-clusters). A run root you chose outside the Host's `state/conversions` stays, and after a forget a Host keeps the cluster's data until you detach it. The definition moves to `Clusters/<Cluster ID>/History/<timestamp>-<guid>-deleted.json`. A removed Cluster ID, in any letter case, cannot be reused: "This cluster ID was removed. Choose a new ID to avoid reusing retained Host state or operation history." Purge the deleted cluster to use the ID again.

### Purge a deleted cluster

Purging ends a deleted cluster's retention now and frees its Cluster ID, so a new cluster with that ID is set up from scratch instead of resuming or replaying the old setup. There is no button for it. API: `DELETE /api/v1/clusters/{name}/retained-data?confirmation={name}`; command line: `./Quasar cluster purge NAME`. Delete the cluster first: the purge refuses a cluster that still has a definition, and one with an operation in progress.

- Removed, as at the end of the retention: the cluster's backups, `ClusterSetup/<Cluster ID>/`, and on each Host its preparation workspaces with the runtime in them, its snapshots, detached records and launch records. Each Host is asked first; when one refuses or can't be reached, nothing in Quasar changes and the purge can run again.
- Moved to `Clusters/.purged/<timestamp>-<Cluster ID>/`: the deleted definitions, the cluster's operation records, its own configuration profile (`cluster-…` or `converted-…`), and a world template or configuration profile whose ID is the Cluster ID. A template or profile that another cluster or server uses stays.
- The cluster's entries in Players go. Discord channel bindings and server list listings stay, so a new cluster with the same ID takes them over. Generated Host and cluster credentials also stay, and the new cluster gets the same ones.

The answer lists what was archived and removed and the archive folder. Nothing reads the archive; delete it when you no longer need it.

## Register an existing cluster

**Register existing cluster (advanced)** on `/clusters/new` connects an already installed Cluster Registry for monitoring and administration. It does not install anything. Fields: Cluster ID, Server name, **Cluster Registry admin URL** (the Registry's HTTP admin endpoint, for example `http://10.0.0.10:28016`) and **Admin token environment variable name**. Set that variable on the Quasar service to the Registry's admin token, then restart Quasar.

## Files and storage

| Path (under the Quasar install root unless noted) | Content |
| --- | --- |
| `Clusters/<Cluster ID>/cluster.json` | Cluster definition, goal, package and dependency selection, shutdown proof. `Quasar:ClusterCatalogPath` overrides the `Clusters` directory. Do not hand-edit the proof fields. |
| `Clusters/.removed/` | Reserved IDs of removed clusters. |
| `ClusterSetup/<Cluster ID>/` | Guided setup request, status, copied profile and world, plugin export. |
| `Hosts/<Host machine ID>/host.json` | Host machine enrollments. |
| `cluster-credentials.json` | Generated Host and cluster credentials, encrypted with Quasar's Data Protection keys. Back up both together. |
| `ClusterContentUpdates.json` | Mod and plugin observations and queues. |
| `ManagedRuntime/Tools/Cluster/<version>/` | Staged cluster packages. |
| `ManagedRuntime/Tools/ClusterDependencies/<hash>/` | Frozen DS, Content, Magnetar, Direct Transport and common plugin snapshots. |
| `ManagedRuntime/Tools/ClusterModVersions/` | Verified Workshop mod versions. |
| `ManagedRuntime/Tools/.objects` | Shared content store. Identical files across packages, snapshots and mods are stored once and hard-linked. Each node's `Mods` folder hard-links the Host's read-only copies too, instead of copying them per node. |
| `<backup directory>/Clusters/`, `<backup directory>/Conversions/` | Cluster backups and conversion work folders. |

Quasar removes unused package, dependency and mod content once no cluster, prepared update or retained backup refers to it. Cached cluster releases keep the newest two as well. Live clusters have no age-based retention; a deleted cluster's data has the limit above. Completed setup and conversion delete their temporary installation trees and transfer archives.

## Command line

The `Quasar` application has a `cluster` command that calls the Quasar API and prints one JSON envelope on stdout:

```bash
export QUASAR_API_TOKEN='<service-principal token>'
./Quasar cluster list --url https://quasar.example.com
./Quasar cluster goal production off --url https://quasar.example.com --idempotency-key stop-1 --wait
```

Options: `--url` (or `QUASAR_URL`, or local discovery), `--token-env NAME` (default `QUASAR_API_TOKEN`), `--idempotency-key KEY` (required for every change except `purge`), `--wait`, `--timeout SECONDS` (1 to 3600, default 30), `--wait-timeout SECONDS` (default 900), `--cursor`, `--limit` (1 to 500). Commands that take a JSON file accept `-` for standard input.

| Area | Commands |
| --- | --- |
| Read | `list`, `health`, `status`, `lifecycle`, `plan`, `recovery-readiness`, `config`, `rotation`, `client-diagnostics NAME NODE`, `capabilities`, `fleet`, `nodes`, `world-authority`, `snapshots`, `partitions`, `clients`, `bans`, `events`, `chat-history`, `gateway-operations`, `operation NAME ID`, `diagnostics`, `handover-config`, `artifacts`, `artifact NAME ID` |
| Lifecycle | `goal NAME on|off`, `gateway-restart`, `gateway-recover`, `recover NAME REQUEST.json`, `command NAME REQUEST.json`, `rotation-set NAME FILE`, `purge NAME` |
| Packages | `package-release`, `package-stage NAME VERSION SHA256`, `package-selection`, `package-select NAME VERSION SHA256 EXPECTED_REVISION`, `dependency-candidate`, `dependencies`, `dependencies-stage NAME FILE`, `deployment-inputs` |
| Deployment | `create FILE`, `deployment-prepare NAME FILE`, `release-update-prepare NAME`, `world-files NAME`, `world-files-prepare NAME FOLDER`, `regular-nodes-prepare NAME COUNT [HOST]`, `deployment`, `deployment-activate NAME FILE`, `update NAME FILE`, `update-status`, `update-abandon`, `roll NAME`, `roll-start NAME`, `roll-abort NAME REASON` |
| Backups | `backups`, `backup NAME FILE`, `restore NAME FILE`, `artifact-backup NAME ID` |
| Conversion | `conversion-review NAME SERVER`, `conversion-plugins NAME`, `convert-to-cluster NAME FILE`, `convert-to-server NAME FILE`, `conversion-status NAME UUID` |

`command` accepts `{"action": "..."}` with `save-all`, `shutdown`, `gateway-restart`, `config-set`, `node-close`, `node-kill`, `wa-move`, `kick`, `ban`, `unban`, `chat` or `trigger`. An online backup request is `{"snapshotId":"NEW-UUID","allowCrashConsistent":true,"online":true}`. A rollback is `cluster update NAME` with `{"id":"<new UUID>","rollback":true}`.

Exit codes: `0` success, `2` usage, `3` local configuration, `4` connection or timeout, `5` authentication or authorization, `6` API rejection, `7` the operation completed as failed, `8` incompatible protocol. An HTTP timeout does not mean the operation failed; check it with `cluster operation` or `conversion-status`.

Guided setup has no CLI command; use the UI or `POST /api/v1/clusters/setup`. Profile, hot spare, name and plugin configuration staging have no CLI command either; their API routes are listed below. Regular node staging has one: `regular-nodes-prepare`.

## API

Cluster routes are under `/api/v1/clusters`. Changes need an `Idempotency-Key` header and return a durable operation; repeating the same key and body returns the same operation, a different body returns `idempotency_key_conflict`. Operations are stored under `<install root>/Operations/Clusters`. An operation still running when Quasar stopped is reported as Failed with `interrupted_by_restart`; resubmit with a new key.

The stagings behind the Settings panel are `POST /api/v1/clusters/{name}/config-profile-preparation` (`{"configProfileId"}`), `hot-spares-preparation` (`{"hotSpares"}`), `standby-world-authority-preparation` (`{"standbyWorldAuthority"}`, a second World Authority slot that waits as the warm standby for a swap, SE-2155), `regular-nodes-preparation` (`{"regularNodes", "hostId"?}`), `names-preparation`, `plugin-configuration-preparation`, `world-files-preparation` and `changes-preparation` (world files and plugin configurations in one preparation, SE-2868). All need cluster manage and configuration editing, and apply with `cluster update` or **Apply pending update**.

## Common problems

- **Start stays gray.** Quasar has not verified a stable stopped state. Check the cluster overview status code (see the table above), make sure every Host executor is connected on the Hosts page, and finish any pending update or restore.
- **"Cannot reach the Cluster Registry at …"** The Gateway is not running or its admin port is not reachable from Quasar. While the cluster is stopped this is expected.
- **"Cluster Registry credential environment variable '…' is not set."** For a registered cluster, set that variable on the Quasar service and restart Quasar.
- **"… converts the world to units, which the Quasar Host on <host> cannot do."** Update that Quasar.Host, then apply the update again. See [World conversion to world units](#world-conversion-to-world-units).
- **"… partition saves hold blocks or items of mods that the new deployment does not include"** The world uses a mod the staged profile no longer has. Add the mod to the profile, stage again and apply.
- **"This cluster release runs world units only, and the world has not been converted."** The deployment was activated outside a managed update. Apply it with **Apply pending update**.
- **"Converting the world needs about … MiB free"** Free disk space on the Gateway machine.
- **"Queued mod/plugin updates must be staged before applying."** Stage the queued content or remove the queue.
- **"This stopped cluster has no clean shutdown proof."** Use **Recover stopped cluster after an unclean shutdown** before updating. If every stop ends dirty and only the prepared update can fix that, use [Update despite the recorded dirty shutdown](#update-despite-the-recorded-dirty-shutdown).
- **"This cluster release cannot start an update after a dirty shutdown."** The selected cluster release has no `managedRecoveryUpdate` capability. Recover the stopped cluster, or select a newer release.
- **"The recorded dirty shutdown is not the one that was accepted."** The Gateway's Dirty list changed since it was shown. Review it and try again.
- **"Resolve Workshop dependencies before staging: …"** A mod dependency could not be resolved; fix the profile's mod list.
- **"Magnetar's plugin exporter and the selected dependency snapshot use different PluginSdk builds."** Managed Magnetar was updated after the snapshot was frozen, and the cluster release or the new Magnetar declares no PluginSdk contract, or the new Magnetar's contract doesn't fit the release. In the last case the error names both contracts and says whether a newer Magnetar or another cluster release is needed. Otherwise stage a matching cluster release.
- **"Provisioned dependency files changed in snapshot <hash>: …"** A file in a frozen dependency snapshot no longer matches its pin. As a warning, Quasar restores the pinned files from intact copies, and staging and the content check go on. As an error, ending "No verified copy is left of …", no intact copy is left; see [Setup errors](ClusterSetup.md#setup-errors).
- **"Select the release and dependencies used by the active deployment before conversion."** Reselect the active package and dependencies before converting a cluster back.
- **`cluster-credentials.json` damaged.** Quasar moves an unreadable `cluster-credentials.json` to `cluster-credentials.json.corrupt-<timestamp>` and starts without it. Restore it from a backup together with the Data Protection keys, or re-create the clusters and Host enrollments.

## Profile command aliases

Admins can add per-profile shortcuts such as `!grids list` to `!ess grids list`
in **Configs > Command aliases**. Aliases retain the player's permissions. Save
and restart the standalone server, or stage and apply the cluster profile.
See [Command aliases](ConfigProfiles.md#command-aliases) for matching rules,
collisions, limits and the required Magnetar version.

## Sources
- `Docs/StateMachines/ClusterLifecycle.md`
- `Quasar.Client/Lifecycle/ClusterLifecycle.cs`
- `Quasar.Client/Lifecycle/LifecycleView.razor`
- `Quasar.Client/Pages/NewServerDialog.razor`
- `Quasar/Services/Plugins/QuasarFleetDashboardOperations.Editor.cs`

- `Docs/ClusterOfflineCompensation.md`
- `Quasar.Client/Clusters/ClusterPartitionsPanel.razor`
- `Quasar.Client/Clusters/ClusterLobbyPanel.razor`
- `Quasar.Client/Clusters/ClusterGridPickerDialog.razor`
- `Contracts/ClusterGateway.AdminContract/LobbyContract.cs`
- `Quasar.Client/Clusters/ClusterOfflineResults.razor`
- `Contracts/ClusterGateway.AdminContract/OfflineContract.cs`
- `Docs/ClusterOverview.md`
- `Quasar.Client/Clusters/ClusterHealthOverview.razor`
- `Quasar.Client/Clusters/ClusterResourceUsage.razor`
- `Quasar/Services/ClusterOverview.cs`
- `Quasar/Services/ClusterFleetService.cs`
- `Quasar/Services/ClusterPlayerService.cs`
- `Quasar/Services/KnownPlayerCatalog.cs`
- `Quasar.Client/Components/PlayersView.razor`
- `Quasar.Host.Contract/HostContract.cs`
- `Quasar.Host/GatewayActualizer.cs`
- `Quasar.Host/HostCredentials.cs`
- `Quasar.Host/UnitConversion.cs`
- `Quasar/Services/ClusterHostClient.cs`
- `Quasar/Services/SteamLoginTokenStore.cs`
- `Quasar/Services/Plugins/QuasarClusterSettingsOperations.cs`
- `Quasar.Client/Clusters/ClusterAdminPanel.razor`
- `Quasar.Host/CanonicalConfigCheck.cs`
- `Docs/ClusterTerminology.md`
- `Docs/ClusterConversion.md`
- `Docs/ClusterPlugins.md`
- `Docs/ClusterStorage.md`
- `Docs/Configuration.md`
- `Docs/Phase4IntegrationPlan.md`
- `Quasar.Client/Components/SetupCluster.razor`
- `Quasar.Client/Pages/ClusterDetail.razor`
- `Quasar/Services/ClusterRegionService.cs`
- `Quasar.Client/Clusters/ClusterRegionsPanel.razor`
- `Quasar.Client/Fleet/ClusterRegions.cs`
- `Quasar.Client/Clusters/ClusterConsoleDialog.razor`
- `Quasar.Client/Components/ConvertCluster.razor`
- `Quasar.Client/Clusters/ClusterRemoveDialog.razor`
- `Quasar.Client/Components/FleetWorkspace.razor`
- `Quasar.Client/Pages/Home.razor`
- `Quasar.Client/Administration/Backups.razor`
- `Quasar.Client/Clusters/ClusterAdminPanel.razor`
- `Quasar.Client/Clusters/ClusterContentPanel.razor`
- `Quasar.Client/Clusters/ClusterDeleteButton.razor`
- `Quasar.Client/Clusters/ClusterDeploymentPanel.razor`
- `Quasar.Client/Clusters/ClusterDetailPanel.razor`
- `Quasar.Client/Clusters/ClusterFleetPanel.razor`
- `Quasar.Client/Clusters/ClusterPluginEditor.razor`
- `Quasar.Client/Components/ServerPluginSettings.razor`
- `Quasar.Client/Pages/ClusterDetail.razor`
- `Quasar/Components/Layout/NavMenu.razor`
- `Quasar/Models/ClusterDefinition.cs`
- `Quasar.Client/Administration/QuasarBackupSettings.cs`
- `Quasar/Program.cs`
- `Quasar/Services/ClusterApi.cs`
- `Quasar/Services/ClusterBackupService.cs`
- `Quasar/Services/ClusterBetaNoticeCatalog.cs`
- `Quasar/Services/ClusterCatalog.cs`
- `Quasar/Services/ClusterCommandService.cs`
- `Quasar/Services/Plugins/QuasarClusterControlOperations.cs`
- `Quasar/Services/ClusterUpdatePreparationService.cs`
- `Quasar.Host/WorldFilesMigration.cs`
- `Quasar.Host/ModStorageSeed.cs`
- `Quasar.Host/DeploymentSnapshots.cs`
- `Quasar.Host/ProfileContentMigration.cs`
- `Quasar.Host/DeploymentActivation.cs`
- `Quasar/Services/ClusterDeploymentService.cs`
- `Quasar/Services/ClusterContentMonitor.cs`
- `Quasar/Services/ClusterConversionService.cs`
- `Quasar/Services/ClusterCredentialStore.cs`
- `Quasar/Services/ClusterDependencyService.cs`
- `Shared/ClusterDeployment/ClusterDeploymentFiles.cs`
- `Shared/ClusterDeployment/SpaceEngineersGameVersion.cs`
- `Quasar/Services/ClusterGatewayClient.cs`
- `Docs/ClientDiagnostics.md`
- `Contracts/ClusterGateway.AdminContract/RotationContract.cs`
- `Contracts/ClusterGateway.AdminContract/DiagnosticsModels.cs`
- `Quasar/Services/ClusterPackageService.cs`
- `Quasar/Services/ClusterReconciler.cs`
- `Quasar/Services/ClusterReleaseMonitor.cs`
- `Quasar/Services/ClusterSetupService.cs`
- `Quasar.Client/Configs/QuasarDefaultPlugins.cs`
- `Quasar/Services/ClusterStorageMaintenance.cs`
- `Quasar/Services/ClusterUpdateService.cs`
- `Quasar/Services/ClusterWorkshopModStager.cs`
- `Quasar/Services/ClusterWorldConverter.cs`
- `Quasar/Services/QuasarDevFolderCatalog.cs`
- `Quasar/Services/Updates/QuasarUpdateOptions.cs`
- `Quasar.Bootstrap/ClusterCli.cs`
- `scripts/package-cluster-direct-transport.sh`
- `scripts/package-cluster-plugins.py`
- `Shared/ClusterDeployment/ClusterContentStore.cs`
- `Magnetar.Protocol/Runtime/MagnetarPaths.cs`
- `Quasar/Services/QuasarCommandAliases.cs`
- `Quasar.Agent/CommandAliasConfiguration.cs`
- `Quasar.Ui.Abstractions/Components/Feedback/QuasarOperationLoader.razor`
- `Quasar/wwwroot/quasar-ui.css`
