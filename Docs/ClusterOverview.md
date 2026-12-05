# Cluster health overview

The **Crash recovery readiness** metric summarizes the Registry's assessment of
saved cluster state for recovery after a crash. It uses **Ready to recover**,
**Recovery at risk**, **Complete recovery unavailable** or **Recovery status
unavailable**. The Registry's assessment remains authoritative. A recovery point
is a complete set of saved world data that can be restored together. If none is
reported, the detail says recovery after a crash is not confirmed. A failed status
query is shown separately from missing saved data. Even with a usable recovery
point, progress since the last save may be lost.

Open a cluster from Dashboard or Servers. **Overview** shows its current state;
use Analytics for history. Status refreshes every five seconds.

In **Analytics**, select the cluster once under **Servers and clusters**. Each
metric has one graph comparing its nodes with named, colored lines, including
World Authority. Newly discovered nodes are included automatically. Replacements
continue their slot's history. Shared player and world counts stay per node;
the UI does not add mirrored readings into a cluster total.

The live map connects players to the Gateway, game nodes and World Authority.
Each game node shows its Registry state, routed player count, partition count,
simulation speed, process RAM and process CPU. Hot spares are marked explicitly.
When the cluster has at least two configured hosts, nodes show their host names.
Configured slots remain visible while no node is registered there.

Regular nodes whose fresh agent reports paused simulation telemetry are labelled
**Idle**, with **Waiting for work**. This includes empty
game nodes as well as hot spares; the spare role remains labelled separately.
Their CPU bars and raw simulation-speed reading are replaced by **CPU chart
paused while idle**. RAM remains visible, and fresh background CPU/RAM usage is
still included in cluster resource totals. The Nodes table uses the same idle
state. Normal readings return when the node resumes its workload.

Idle requires a current registered node, a valid lease and live paused telemetry.
It is not inferred from low simulation speed, zero routed players or the spare
role alone. World Authority is excluded because its workload does not use regular
node partitions. A slow active node retains its sim-speed and CPU diagnostics;
stale or disconnected telemetry does not establish that a node is idle.

**Runtime details** uses these labels, with hover and keyboard-focus explanations:

- **Automatic cluster control**: Quasar checks the requested running/stopped state
  and starts or stops services as needed. **Requested state reached** means that
  check matches the request; **Applying requested state** means work is ongoing.
- **Host management service**: `Quasar.Host` on the host machine starts, stops and
  monitors cluster processes. Its count is the number of configured clusters.
- **Saved coordination state**: the Cluster Registry's snapshot and logged
  updates. This is separate from the world's backup files.

Solid links show player routing. Dashed links show partition
synchronization with World Authority. Internal node links
show whether their Registry lease is current. Player and partition counts come
from the Registry; they are not measurements of transport sockets. The current
admin contract does not expose internal socket counts.

Routed-player counts and link widths follow the `/clients` node assignments and
refresh with the map. If connected players have no reported assignment, the map
explains that routing data is incomplete: a dash means unknown and a `+` count is
a confirmed minimum. It does not infer routes from mirrored node player lists.
If an in-world player stays unassigned, the cluster package must report the live
Registry placement rather than a route cached when the connection joined.

CPU is total process usage: **100% equals one logical CPU**. Four small bars each
hold one core equivalent. They do not identify physical cores or measure each
core separately. Values above 400% retain their numeric total and show the extra
core equivalents. See [CPU units](AnalyticsCpuLoad.md).

The totals show connected players, partitions, reported RAM and reported CPU.
The coverage line states how many processes supply resource readings. Missing,
disconnected or stale readings are excluded, rather than counted as zero.
Unavailable player or partition queries show a dash on the relevant edges.
Registry health remains the authority for overall cluster health; process
telemetry supplies diagnostic detail.

Gateway CPU and RAM come from Quasar.Host. Update the Host together with Quasar
to enable these readings. The Host measures working set and the change in total
processor time between observations, without dividing by processor count. CPU
is unavailable until two observations of the same process exist. Older Hosts
remain compatible and show unavailable Gateway resource readings. Gateway
readings older than 15 seconds are excluded. Node readings use the existing
authenticated, incarnation-matched agent telemetry and its 15-second freshness
limit.

**Service addresses** lists Steam and optional additional player endpoints,
internal cluster connections and management endpoints for nodes and World Authority,
Registry administration, and the Host executor management ports. It uses the
active deployment's recorded specification and current registered nodes; a staged
update cannot replace the displayed active ports. Wildcard player binds display
the enrolled host address where available, with the bind address underneath.
Addresses describe configuration, not proof that a listener is open, a firewall
allows it, or a public address forwards to it. Deployments without a recorded
specification can only show known Registry, node and Host endpoints.

The page groups controls into five views:

| View | Contents |
| --- | --- |
| Overview | Current health, topology, service addresses, expandable runtime details. |
| Nodes | Node operations and detailed process telemetry. |
| Events | Cluster Registry event history. |
| Maintenance | Deployed/latest versions, mod and plugin update checks and queues, release staging, pending updates, backups, recovery and deployment tools. |
| Settings | Name, profile, hot spares, shutdown grace period, advanced controls and cluster removal. Plugin configuration is on the Plugins page, where the cluster is listed once for all its nodes. |

Start, Stop, Save and the current operation result stay visible across views.
Save world requires a reachable Gateway with management scope and save support;
it is disabled during another operation or an outage, including on Maintenance.
Its tooltip explains why it is unavailable. The click handler also checks availability.

Use the top-level **Players** page for live and historical players. Each cluster
is one server in its filter, with one row per player regardless of node moves.
Quasar collects Registry clients in the background every five seconds and retains
history in the existing known-player store. Disconnects and restarts keep that
history, subject to the Players page's retention and cleanup settings. Cluster
Kick, Ban and Unban use the Gateway, with cluster management permission. Individual
node role edits and kick-cooldown controls are not cluster actions.
Settings retain the existing staging and maintenance workflow: changing a profile
or hot spare count prepares an update; applying it still requires full downtime.
Removal remains confirmed through the existing removal dialog. All existing
query, management and configuration permissions remain enforced.

Views have bookmarkable fragments: `#cluster-overview`, `#cluster-nodes`,
`#cluster-events`, `#cluster-configuration` (Maintenance) and `#cluster-settings`.
Content notifications and maintenance links open Maintenance; older `#cluster-content`
links open it too. Opened views retain their component state when switching views.

Overview, Maintenance and Settings remain available while Quasar checks the
Gateway admin connection or it is unavailable. Host-based recovery, backups and
local settings remain reachable through their usual tabs. Each action retains its
permissions, confirmations and safety checks.

Nodes, Partitions and Events unlock when the authenticated Gateway capabilities
endpoint responds, regardless of desired On/Off state. A failed check returns a
selected live-only view to Overview. The five-second poll restores the requested
view and its existing state when the connection recovers, including bookmarks.

The map uses native HTML, CSS and SVG, with textual metrics alongside colors and
bars. Large clusters scroll within a labelled, keyboard-focusable map region. On
phones, the node row scrolls while Gateway and World Authority remain visible;
the rest of the page stays within the viewport. No graphing dependency or
generated image template is required.

## Verification

Run the focused component, polling, incarnation and Host metric checks without
launching the Quasar web service:

```bash
dotnet test Quasar.Tests/Quasar.Tests.csproj --filter 'FullyQualifiedName~ClusterHealthOverviewTests|FullyQualifiedName~ClusterDetailPanelTests|FullyQualifiedName~ClusterFleetPanelTests|FullyQualifiedName~ClusterDetailPageTests|FullyQualifiedName~HostGatewayPreparationTests|FullyQualifiedName~ClusterAgentIdentityTests'
```

Set `MagnetarBin` to a current Magnetar SDK directory as described in
[Building and Development](BuildingAndDevelopment.md). Set
`QUASAR_CLUSTER_PREVIEW_OUTPUT` to a temporary path to export the actual map
component with sample data for offline layout inspection. The export runs offline using sample cluster data.

## Lobby anchor

Use **Partitions → Lobby** to choose an existing grid by name or upload a local Space Engineers blueprint (`bp.sbc`). On a Gateway advertising `lobbyPartition=v1`, the cluster places the station alone in a new lobby-mode partition, converts a ship to a station, and picks a clear site unless coordinates are given. Refresh to see the current owner after a node drain or restart. Replacing the binding preserves the previous station. Editing requires a Quasar administrator with access to the cluster and a manage-scoped Gateway credential.

The Quasar HTTP endpoint is `/api/v1/clusters/{uniqueName}/lobby`. Discover
`lobbyAnchor=v1`, `lobbyPartition=v1` and the advertised GET or PUT operation through the cluster
capabilities endpoint. Older packages return HTTP 501 with `lobby_unsupported`.

- **GET** returns the Gateway v1 envelope. Read `data.revision` before editing. An unconfigured lobby has revision zero and a null anchor. `anchor.dedicated` is true when the station has its own lobby partition.
- With `lobbySpawn=v1`, **GET** also returns `spawn`: the respawn block guests land at (`block`), how it was chosen (`selection`: `only`, `marker`, `default` or `none`), the working and marked counts, every respawn block on the station (`blocks`) and an administrator `warning`. Mark the primary block with a `[lobby-spawn]` line in its Custom Data. The `PUT` operation result carries the same choice as `spawn*` keys.
- **GET** `/lobby/site` (with `lobbyPartition=v1`) previews the automatic site as `position`, or returns a null position and a `reason`.
- **PUT** takes JSON and an `Idempotency-Key`. With `lobbyPartition=v1`, send `{"expectedRevision":1,"gridId":12345}` for an existing grid, or `expectedRevision` and the blueprint text in `blueprintXml` to create one. Add `position` with `x`, `y` and `z` in metres to choose the site. The CLI accepts `Quasar cluster lobby-set NAME --grid REVISION GRID [POSITION] --idempotency-key KEY`, where POSITION is a quoted in-game GPS marker or X Y Z in metres. Older Gateways need `partition` to adopt in place, `partition`, `gridId` and `position` to move (`lobbyMove=v1`), and a `position` for every blueprint.
- Poll the Quasar operation URL in the `Location` header while the response is HTTP 202. HTTP 200 returns a terminal operation. Check its state and error before treating the change as applied. On a lost response, repeat the same request with the same key. On a revision conflict, refresh the lobby before submitting a new edit.
