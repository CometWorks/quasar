# State Machine & Object-State Diagrams

This section documents the object states and state machines across the Quasar
stack. Each page contains a Mermaid `stateDiagram-v2` (rendered inline on GitHub)
**and** a pre-rendered PNG, plus a transition table and source references.

The dashboard shows the server process state machine and the cluster lifecycle live, with the current state
highlighted and controls on the transitions an admin can trigger. See [Cluster Lifecycle](ClusterLifecycle.md#the-lifecycle-panel).

Diagram sources live in [`diagrams/`](diagrams) as `.mmd` files alongside their
rendered `.png` (regenerate with the [command below](#regenerating-the-pngs)).

## Diagrams

| Page | State machines | Backing type(s) |
| --- | --- | --- |
| [Dedicated Server Lifecycle](DedicatedServerLifecycle.md) | Goal state · Process state · Health state | `DedicatedServerGoalState`, `DedicatedServerProcessState`, `DedicatedServerHealthState` |
| [Cluster Lifecycle](ClusterLifecycle.md) | Admin-facing cluster state shown in the Lifecycle panel | `ClusterLifecycle`, `ClusterReconcileState`, `ClusterPhase`, `ClusterUpdatePhase` |
| [Agent Connection Lifecycle](AgentConnection.md) | Agent-side connection · Supervisor-side registry view | `AgentConnection`, `AgentRegistry` |
| [Self-Update and Release Cutover](SelfUpdateAndRelease.md) | Update status · Bootstrap worker cutover | `QuasarUpdateStatus`, `LauncherCoordinator` |
| [Managed Runtime Provisioning](ManagedRuntimeProvisioning.md) | Warmup state · Component install phase | `ManagedRuntimeWarmupState`, `ManagedRuntimeInstallPhase` |
| [Backup Jobs](BackupJobs.md) | Queued backup-job lifecycle | `QueuedBackupJobKind`, `QuasarBackupKind` |
| [Agent Profiler Mode](ProfilerMode.md) | Live profiler patch-depth switching | `AgentProfilerMode` |
| [Config Profile Changes](ConfigProfileChanges.md) | Edit / pending-decision / save lifecycle | `QuasarConfigProfileCatalog` |
| [Theme Mode](ThemeMode.md) | System / Light / Dark preference | Browser shell |

## Checked models

[`models/`](models/README.md) holds TLA+ models of the dedicated server lifecycle with its
backup and restore jobs, of Quasar's own update against a cluster backup, and of the cluster
lifecycle between Quasar, the Host executors and the Gateway. TLC checks them in CI; each model's README maps its states and actions to these pages and to the code.

## How these relate

```mermaid
flowchart TD
    Goal[Goal state] -->|reconciliation| Process[Process state]
    Process --> Health[Health state]
    Health -->|Unhealthy + auto-restart| Process
    Agent[Agent connection] -->|heartbeat / snapshot| Health
    Runtime[Runtime provisioning] -->|must be Complete| Process
    Update[Update status] -->|active-release pointer| Cutover[Bootstrap cutover]
    Cutover -->|worker ready| Reload[Dashboard reload]
    Config[Config profile changes] -->|restart-required| Process
```

## Regenerating the PNGs

The PNGs are rendered from the `.mmd` sources with
[`@mermaid-js/mermaid-cli`](https://github.com/mermaid-js/mermaid-cli):

```bash
cd Docs/StateMachines/diagrams
for f in *.mmd; do
  npx -y @mermaid-js/mermaid-cli -i "$f" -o "${f%.mmd}.png" \
    -c mermaid-config.json -b white -s 2
done
```

---

Back to the [Architecture overview](../QuasarArchitecture.md).
