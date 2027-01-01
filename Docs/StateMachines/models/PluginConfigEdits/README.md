# PluginConfigEdits model

Plugin settings saved in Quasar while a standalone server is stopped, and applied by the agent after
the next start. The model follows one option of one plugin through server runs, lost connections,
Quasar restarts and changes made by others, by hand or in game. Starting and stopping the server
belongs to [QuasarLifecycle](../QuasarLifecycle/README.md).

## Sources

- Design: [PluginConfigWhileStopped.md](../../../Design/PluginConfigWhileStopped.md), "Pending edits",
  "Applying at the next start" (the fallback path, the only one built so far) and "If the file changed meanwhile".
- Quasar: `PluginConfigService.cs`, `PluginConfigEdits.cs` (`Quasar/Services/PluginSdk/`).
- Agent: `PluginConfigUpdates.cs`, `GameBridge.cs`, `AgentConnection.cs` (`Quasar.Agent/`).

## Actors and state

| Model | Meaning | Code |
| --- | --- | --- |
| `file`, `live` | The option in the plugin's file and in its memory | Plugin code |
| `pend` | The pending edit: value, run it was sent to, value it was sent over | `PendingPluginConfig`: `Options`, `SentToRun`, `SentOver` |
| `run` | The server run | `PluginConfigUpdates.RunId`, sent as `PluginConfigSnapshot.RunId` |
| `queue` | Updates waiting for the game thread | `MySandboxGame.Invoke` in `GameBridge.StartPluginConfigUpdate` |
| `seen` | Request IDs this run has accepted | `PluginConfigUpdates._results` |
| `qUp`, `conn`, `wire`, `acks` | Quasar, the agent connection and the messages on it | `AgentConnection`, `AgentSocketHandler` |
| `inflight` | The edit was sent on this connection and has no result | `PluginConfigService._sent` |
| `saved`, `applied`, `confirmed`, `settled`, `reapplied` | History for the properties, never read by an action | none |

## Actions

| Action | Meaning | Code |
| --- | --- | --- |
| `SaveEdit` | An admin saves while the server is inactive; a newer edit replaces a pending one | `PluginConfigService.SavePending` inside `DedicatedServerSupervisor.TryWhileInactive` |
| `ChangeByHand`, `ChangeInGame` | Someone else changes the option | Plugin code, an editor |
| `StartServer`, `ServerEnds` | A start reads the file; a stop or crash at any moment | `DedicatedServerSupervisor` |
| `Connect`, `Drop`, `QuasarEnds`, `QuasarStarts` | The connection and Quasar | `AgentConnection`, `AgentRegistry` |
| `Evaluate` | Quasar compares the edit with the live value and sends, settles or keeps the server's value | `PluginConfigService.PreparePending`, `PluginConfigEdits.Evaluate` |
| `AgentReceives` | The agent queues a new request, or answers a repeated one | `PluginConfigUpdates.Apply` |
| `GameThread` | The plugin takes the value and saves its file | `ConfigProviderAdapter.ApplyConfigJson` |
| `Result` | Quasar clears the edit | `PluginConfigService.IngestUpdateResult` |

## Simplifications and assumptions

- Every edit and change is a new value, so equal values mean the same write.
- The plugin saves its file in the same step as it takes the value. Real plugins may save later, some on
  a timer. A crash in between loses the change, as it does for an edit made on a running server.
- A plugin that refuses the values or is not loaded is not modelled: the edit stays pending and is shown.
- Quasar evaluates only after the agent reports that all plugins are initialized
  (`PluginConfigSnapshot.Complete`). The model starts at that point.
- Discarding an edit is left out. Quasar refuses it between sending and the result.
- Deleting a server, restoring a server backup and converting to a cluster are left out.

## Properties

| | Property | Promise |
| --- | --- | --- |
| P1 | `NeverReapplied` | An edit never replaces a change that was made after the edit had been applied |
| P2 | `ConfirmedMeansApplied` | Quasar reports an edit as applied only if it reached the plugin |
| P3 | `NotLostSilently` | A saved edit stays pending until it is applied, replaced by a newer edit or reported as not applied |
| P4 | `EditsSettle` | While the server keeps running and the failures stop, no edit stays pending |

## Runs

| Configuration | Constants | Expectation | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- |
| `Main.cfg` | 3 runs, 2 edits, 2 changes, 2 drops, 1 Quasar stop | pass: P1 to P3 | 89134, 32066 | 1 s |
| `Live.cfg` | 2 runs, 1 of each event, fairness | pass: P1 to P4 | 2717, 1091 | 1 s |
| `NoRun.cfg` | `RememberRun = FALSE` | violates P1 | about 2660, 1090 | 1 s |
| `NoDedupe.cfg` | `DedupeInAgent = FALSE` | violates P1 | about 2720, 1170 | 1 s |

Generated counts of the two violations vary between runs, because TLC stops at the first one it finds.

## Findings

Both came from writing the model before the code, and neither variant was ever released.

- **Quasar must record the run before it sends an edit** (`NoRun.cfg`). Otherwise an applied edit whose
  answer was lost is sent again in the next run, over a change made in game meanwhile.
- **The agent must apply a request ID once per run** (`NoDedupe.cfg`). Otherwise the repeat after a
  reconnect does the same within one run.
