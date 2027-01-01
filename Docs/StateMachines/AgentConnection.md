# Agent Connection Lifecycle

`Quasar.Agent` runs inside each Space Engineers dedicated server and attaches to
the Quasar supervisor over a raw WebSocket (`/ws/agent`). There are two
perspectives on one connection: the **agent-side** loop that discovers, connects,
streams, and reconnects, and the **supervisor-side** registry that tracks each
agent as attached/active/stale/dropped.

Relevant source:
[`AgentConnection.cs`](../../Quasar.Agent/AgentConnection.cs),
[`WebServiceLocator.cs`](../../Quasar.Agent/WebServiceLocator.cs),
[`AdminPlugin.cs`](../../Quasar.Agent/AdminPlugin.cs),
[`AgentSocketHandler.cs`](../../Quasar/Services/AgentSocketHandler.cs),
`AgentRegistry`.

---

## Agent side (in-DS)

```mermaid
stateDiagram-v2
    [*] --> Locating
    Locating --> Connecting: service URI resolved
    Locating --> Reconnecting: no healthy supervisor
    Connecting --> Handshaking: WebSocket opened
    Connecting --> Reconnecting: connect failed
    Handshaking --> Streaming: Hello and PluginConfigSnapshot sent
    Streaming --> Streaming: Snapshot every 2s, handle Command, Ping, ConfigUpdate
    Streaming --> Reconnecting: socket closed or error
    Reconnecting --> Locating: backoff elapsed (~10s, 3s jitter); always for cluster nodes
    Reconnecting --> AutonomousSaveStop: standalone only, offline past window (default 1h), had connected
    AutonomousSaveStop --> [*]: SaveAndQuit, server exits
```

![Agent-side connection lifecycle](diagrams/agent-connection-client.png)

| State | Behavior |
| --- | --- |
| `Locating` | `WebServiceLocator` probes the explicit supervisor URL from `QUASAR_BASE_URL` (plus compatible public-base-url variables) and the discovery manifest, accepting the first `/api/health` response that succeeds. If no healthy instance is found, the agent does not start Quasar or Bootstrap; it waits for the reconnect loop. |
| `Connecting` | Opens `ws(s)://…/ws/agent` (WebSocket keep-alive 20s) with the `QUASAR_AGENT_TOKEN` value in the `X-Quasar-Agent-Token` header. Quasar answers 401 without the header, or 403 when socket source, Host or Origin policy fails. See [machine endpoint policy and upgrade order](../SecurityUpgradeDIS0042.md). |
| `Handshaking` | Sends the `Hello` identity message and forces an initial `PluginConfigSnapshot`. Cluster hello/snapshot payloads include Host, cluster, node, and role tags from the executor environment. Quasar accepts that Host only when it belongs to the cluster's active deployment. |
| `Streaming` | Sends a `Snapshot` every ~2s, flushes buffered plugin-log batches, and dispatches inbound `Command` / `Ping` / `PluginConfigUpdate` messages. The receive loop never waits for a command: game-thread commands go to `GameThreadCommandQueue`, which `GameBridge.Update()` drains every tick (plugin `Update` runs on the game thread with exclusive Havok access, like `MySandboxGame.ProcessInvoke`). `SaveWorld` and `StopServer` run first and never expire; the rest run in arrival order within a 2 ms budget per tick (at least one per tick), and one queued past the sender's `ServerCommandEnvelope.TimeoutMilliseconds` is answered as not run. Each connection has its own cancellation token, so commands still queued when it drops are cancelled. `PluginRequest` companion dispatch runs beside the queue with at most 4 in flight, so a slow companion can't hold up `SaveWorld` or `StopServer`. A `PluginConfigUpdate` doesn't hold up the loop either: it runs on the game thread after the world has loaded, and the agent then sends the new `PluginConfigSnapshot` and a `PluginConfigUpdateResult` with the request's ID. One ID is applied once per server run; a repeat gets the first result. A companion handler's own exception or cancellation fails that request only; only the connection's cancellation ends the loop. Inbound messages must remain text across every fragment and stay within the 64 MiB protocol limit; violations close the socket. A cluster node that owns no partitions (a hot spare, or a node still starting) marks its snapshot `TelemetryPaused`: it leaves out profiler and plugin stats, and Quasar records no analytics for it. Gateway status also has to assign the node to the same Host before Quasar attaches its telemetry. The World Authority is never paused. Telemetry resumes with the next snapshot after the node gets a partition. |
| `Reconnecting` | On socket error/close, waits `ReconnectIntervalSeconds` (~10s) ± jitter (~3s) then re-locates. |
| `AutonomousSaveStop` | Standalone only: if the agent had connected at least once and Quasar stays unreachable past `OfflineShutdownSeconds` (default 3600s), it performs a `SaveAndQuit`. The "had connected" guard prevents auto-stopping a server that never attached. |

Cluster mode is active when `CLUSTER_GATEWAY_REGISTRY` is set, matching
ClusterRuntime's own activation rule. In this mode the agent reconnects indefinitely,
does not register its standalone `!stop`, `!restart`, or `!quit` commands, and rejects
save/stop commands arriving through the agent channel. Magnetar's cluster-aware commands
route lifecycle intent through PluginSdk to the Gateway instead.

On standalone servers, an admin-initiated in-game shutdown (not a Quasar-requested stop) sends an
`AdminStop` wire message before exit so the supervisor flips the goal to `Off`
(see [Dedicated Server Lifecycle](DedicatedServerLifecycle.md#goal-state)).

---

## Supervisor side (registry view)

```mermaid
stateDiagram-v2
    [*] --> Untracked
    Untracked --> Attached: first message is a Hello, token valid, no live holder (TryUpsertHello)
    Untracked --> Refused: no token (401), token rejected, not a Hello within 30s, or server already connected
    Refused --> [*]
    Attached --> Active: Snapshot received (UpdateSnapshot)
    Active --> Active: Snapshot every 2s (LastSeenUtc refreshed)
    Active --> Stale: LastSeenUtc older than AgentHeartbeatTimeoutSeconds
    Stale --> Active: snapshot resumes
    Attached --> Disconnected: socket close / error (MarkDisconnected)
    Active --> Disconnected: socket close / error
    Stale --> Disconnected: socket close / error
    Disconnected --> Attached: agent reconnects with new Hello
    Disconnected --> Pruned: PruneDisconnectedByUniqueName
    Pruned --> [*]
```

![Supervisor-side connection view](diagrams/agent-connection-supervisor.png)

| State | Meaning |
| --- | --- |
| `Untracked` | No connection registered yet. |
| `Refused` | Closed with policy violation and never registered. `AgentSocketAuthenticator` checks the token against the Hello: a standalone token is an HMAC of the unique name under Quasar's key, a cluster token an HMAC under the enrollment credential of the Host named by `HostId`. A connection is also refused while another connection for the same `AgentId`, or the same standalone unique name, was seen in the last 30 s; a quieter holder is dropped as a dead socket. |
| `Attached` | `Hello` registered the agent (`IsConnected = true`, sender callback cached). |
| `Active` | Snapshots are flowing; `LastSeenUtc` is fresh. |
| `Stale` | Nothing received for `AgentHeartbeatTimeoutSeconds` while the host was awake (`LastSeenAwake`) — health monitoring marks the server `Unhealthy`, but the socket may still be open. |
| `Disconnected` | Socket closed/error; `MarkDisconnected` clears the sender and fails pending command awaiters. A running server stays `Warning` while the agent reconnects, and turns `Unhealthy` only after `AgentHeartbeatTimeoutSeconds` without telemetry. |
| `Pruned` | Removed from the registry (server definition removed / GC). |

Each `PluginConfigSnapshot` carries the server run's ID and whether every plugin has been
initialized (`Complete`). Until it is complete, Quasar only adds to the configuration it stored for
that server. Afterwards it drops plugins the server's profile no longer selects, and sends the
[settings saved while the server was stopped](../Design/PluginConfigWhileStopped.md). The
[PluginConfigEdits model](models/PluginConfigEdits/README.md) covers that exchange.

The supervisor never reconnects the agent itself — reconnection is entirely
agent-driven. The registry only observes liveness (`LastSeenUtc`) and dispatches
commands via the cached sender, awaiting correlated `CommandResult` replies.
The agent never starts the Quasar supervisor, Bootstrap launcher, or UI; those
remain operator/service-owned processes.

---

## Related

- [Dedicated Server Lifecycle](DedicatedServerLifecycle.md) — health uses the heartbeat tracked here.
- [Architecture › Transport Model](../QuasarArchitecture.md#transport-model)
- Back to the [State Machine Index](Index.md).
