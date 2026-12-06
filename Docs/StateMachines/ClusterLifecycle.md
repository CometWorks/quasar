# Cluster Lifecycle

Quasar records several values for a cluster:

- the **goal** (`On`/`Off`) in `cluster.json`
- the automatic cluster control state, [`ClusterReconcileState`](../../Quasar/Services/ClusterReconciler.cs)
- the Gateway's reported phase, `ClusterPhase` in the [admin contract](../../Contracts/ClusterGateway.AdminContract/AdminContract.cs)
- an update workflow, [`ClusterUpdatePhase`](../../Quasar/Models/ClusterDefinition.cs)

The **Lifecycle** panel on a cluster's **Overview** tab combines these values into one admin-facing state. The panel's state machine is
[`ClusterLifecycle`](../../Quasar.Client/Lifecycle/ClusterLifecycle.cs). Standalone servers have the same panel under
**Live details → Lifecycle**. It shows the process state from
[Dedicated Server Lifecycle](DedicatedServerLifecycle.md#process-state).

## The Lifecycle panel

- The diagram shows every state. The current one is highlighted.
- Arrows from the current state are highlighted and numbered. The list below the diagram describes each numbered arrow:
  the target state, the event that moves the cluster or server there, the expected wait, and a control when an admin
  can trigger it. Other arrows are labelled **Automatic**.
- Expected durations are fixed defaults (see the table). The cluster stop estimate is the configured
  **Shutdown grace period** plus one minute. Arrows with no predictable timing, such as a crash, show **No fixed time**.
- Controls use the same operations and permissions as the existing buttons. **Start**, **Stop** and **Restart** run
  `cluster.start`, `cluster.stop` and `cluster.restart`, and ask the same questions before stopping. **Recover** and
  **Apply update** open **Maintenance**, where the long recovery and update jobs show their checks and progress.
  **Set up** and **Resume setup** open guided setup.
- Controls appear only for users with cluster management permission, and only on clusters whose lifecycle Quasar
  manages. An observed-only cluster shows its state without controls.
- The panel uses data the cluster page already reads every 5 seconds. It adds no new API.

During a maintenance update the fleet and cluster overview display **Updating**. The Gateway can be offline during the planned stop and restart. Quasar tracks the update from its persisted phase and checks Gateway connectivity separately for live tabs. A successful update on a running cluster completes after Quasar verifies the new deployment is serving. A successful update on a cleanly stopped cluster leaves it stopped.

## States

| State | When | Built from |
| --- | --- | --- |
| Not deployed | Nothing is installed on the host machines yet. | No active deployment |
| Updating | An update workflow is running. | `ClusterUpdatePhase` other than `Complete` |
| Recovery required | Quasar cannot prove a clean shutdown and does not start or stop the cluster by itself. | Reconcile `ConfigurationRequired` |
| Needs attention | The last automatic check failed. Quasar retries every 2 s. | Reconcile `Failed` |
| Stopped | Clean Down is proven and the Gateway process is stopped. | Goal Off, reconcile `Converged`, phase `Down` |
| Stopping | Goal Off; the Gateway saves and drains, then Quasar stops it with a fenced stop. | Goal Off, not yet cleanly stopped |
| Starting | Goal On; the Gateway launches and the nodes load. | Goal On, phase missing, `Bootstrapping` or `Down` |
| Serving | Every wanted node is ready. | Goal On, phase `Serving` |
| Degraded | Running, but some nodes are not ready. | Goal On, phase `Degraded` |

The page checks these rows from top to bottom and uses the first match. A reconcile state of `Pending` (before the first check)
shows **Current state unknown** with the reconcile message. An observed-only cluster maps the Gateway phase directly:
`Bootstrapping` → Starting, `Serving`, `Degraded`, `Draining` → Stopping, `Down` → Stopped.

## Transitions

```mermaid
stateDiagram-v2
    direction LR
    [*] --> NotDeployed
    NotDeployed --> Stopped: guided setup activates the cluster
    Stopped --> Starting: admin Start (goal On)
    Stopped --> Updating: admin applies a prepared update
    Updating --> Stopped: update done, cluster was stopped
    Updating --> Starting: update done, cluster was running
    Starting --> Serving: every wanted node ready
    Starting --> Degraded: some nodes not ready
    Starting --> Stopping: admin Stop
    Starting --> NeedsAttention: Gateway or Host error
    Starting --> RecoveryRequired: Gateway Down after an unproven shutdown
    Serving --> Degraded: node fails
    Serving --> Stopping: admin Stop / Restart
    Serving --> Updating: admin applies a prepared update
    Degraded --> Serving: hot spare takes over / node ready again
    Degraded --> Stopping: admin Stop
    Stopping --> Stopped: clean shutdown proven, Gateway stopped
    Stopping --> RecoveryRequired: unsaved state or unverified shutdown
    RecoveryRequired --> Stopping: admin Stop (goal still On)
    RecoveryRequired --> Stopped: admin Recover in Maintenance
    NeedsAttention --> Starting: cause clears, next check succeeds
    NeedsAttention --> Stopping: admin Stop
```

![Cluster lifecycle](diagrams/cluster-lifecycle.png)

| Transition | Event | Control | Default wait |
| --- | --- | --- | --- |
| Not deployed → Stopped | Guided setup installs and activates the cluster | Set up / Resume setup (link) | 15 min |
| Stopped → Starting | Goal set On | Start (`cluster.start`) | 10 s |
| Stopped → Updating | A prepared update is applied | Open Maintenance (link) | 10 s |
| Updating → Stopped / Starting | Update done; a stopped cluster stays stopped | Automatic | 15 min |
| Starting → Serving | Every wanted node is ready | Automatic | 3 min |
| Starting → Degraded | Some nodes do not become ready | Automatic | No fixed time |
| Starting → Stopping | Goal set Off | Stop (`cluster.stop`) | 10 s |
| Starting → Needs attention | Gateway or Host error | Automatic | No fixed time |
| Starting → Recovery required | Gateway Down after a shutdown Quasar cannot prove clean (`cluster_down`) | Automatic | No fixed time |
| Serving → Degraded | A node fails or its partitions move | Automatic | No fixed time |
| Serving → Stopping | Stop, or Restart (stop, then start once clean) | Stop / Restart (`cluster.restart`) | 10 s |
| Serving → Updating | A prepared update is applied; it stops the cluster first | Open Maintenance (link) | 10 s |
| Degraded → Serving | A hot spare takes over or the node is ready again | Automatic | 2 min |
| Degraded → Stopping | Goal set Off | Stop | 10 s |
| Stopping → Stopped | Clean shutdown proven; fenced Gateway stop confirmed | Automatic | grace period + 1 min |
| Stopping → Recovery required | The shutdown left unsaved state or could not be verified | Automatic | No fixed time |
| Recovery required → Stopping | Goal set Off while it is still On | Stop | 10 s |
| Recovery required → Stopped | Recovery in Maintenance → Recovery, with the goal Off | Open Maintenance (link) | 5 min |
| Needs attention → Starting | The cause clears and the next check succeeds | Automatic | No fixed time |
| Needs attention → Stopping | Goal set Off | Stop | 10 s |

Advanced controls that do not change the lifecycle state, such as **Restart Cluster Gateway** and **Save world**, stay in
the cluster controls.

Expected durations are defaults in `ServerLifecycle` and `ClusterLifecycle`. Measured durations per server and cluster
are planned to replace them.

---

Back to the [State Machine Index](Index.md).
