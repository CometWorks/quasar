# QuasarCluster model

`QuasarCluster.tla` models the contract between Quasar and a managed cluster: what Quasar decides
and records (goal, start generation, the shutdown journal, the clean-Down evidence, deployment
activation), what the Host executor on each machine does with it (Gateway spec, fenced stop,
respawn, node launches, the region relay), and what the cluster answers. The cluster is reduced to
the Gateway process, the Registry's phase and shutdown marker, one node per host and the shutdown
operation record. An optional second host is a region host with a node and a Gateway relay; it can
become unreachable at any time. Of the online roll-out the model has the Gateway swap onto a staged
candidate bundle (SE-2104) and the parked standby World Authority (SE-2155). The region host can
also join or leave the cluster through an update (SE-2631).

The inside of the cluster is in the cluster repository's models (CometWorks/cluster, `Models/`):
phases, marker and Gateway restart in ClusterPhases (SE-2319), node leases in NodeLifecycle, a
region's link loss in RegionLinkLoss (SE-2321). A standalone server under Quasar is
[QuasarLifecycle](../QuasarLifecycle/README.md), Quasar's own update is
[QuasarUpdate](../QuasarUpdate/README.md).

On `main` the model finds one defect, in the cluster's standby World Authority (SE-2422); see
[Findings](#findings). On the SE-2631 branch it finds one more, a node left running on a host that
an update removes. SE-2368, SE-2370, SE-2420 and SE-2421 are fixed on `main`, and SE-2369 on the
multi-region branch (SE-2198). Every other property holds, also with a region host that is unreachable
during a start, a stop, an update and a swap.

## The contract as built

Who decides what:

| | Decides | Does not decide |
| --- | --- | --- |
| Quasar (`ClusterReconciler`, `ClusterCatalog`, `ClusterUpdateService`) | The goal On/Off, the start generation, which deployment revision is active, when a Gateway process is stopped | Placement, drain, rotation, recovery of partitions, which node runs where |
| Registry (in the Gateway) | The phase, the NodePlan, admission of a node (revision, hashes), what a start is (respawn, warm, recovery), whether a shutdown was clean | Whether its own process runs |
| Host executor (`Quasar.Host`) | Nothing. It applies the Gateway spec Quasar wrote, respawns the Gateway and relay of a spec with goal On, and runs the NodePlan it gets from the Gateway | It never checks the cluster's phase before a stop; it trusts the fence Quasar sends. It never stops a live Gateway of another bundle than its spec names (`running_spec_mismatch`); it waits for that process to exit |

The durable records:

| Record | Where | Written | Read |
| --- | --- | --- | --- |
| Goal, Gateway spec with `StartGeneration`, `Recover` and the bundle it starts from | Quasar, `cluster.json` | `SetGoalStateAsync`, `RecordUpdateAsync`, `RecordRecoveryAsync`, `RecordActiveDeploymentAsync`, `RecordGatewaySwapAsync` | Every reconcile pass |
| Lifecycle identity | Computed: hash of goal, `UpdatedAtUtc`, Gateway spec and a few settings (`GetLifecycleId`) | Changes with every write above | Binds both proofs |
| Shutdown journal | Quasar, `ClusterOperationStore` (one file per operation) | Before the request is sent (`ExecuteGatewayAsync`) | `HasPendingShutdown`; resumed by key after a lost answer or a Quasar restart |
| Clean-Down evidence (`ShutdownProof`) | Quasar, `cluster.json` | After the Gateway reported Down with an empty dirty list and before the fenced stop | `HasCleanShutdownProof`: valid only for the lifecycle identity it names |
| Activation proof | Quasar, `cluster.json` | With an activation over a proven stop or a first deployment | `HasActivationProof`: the activated Gateway has not run |
| Kept stop (`KeptStop`) | Quasar, `cluster.json`, outside the lifecycle identity | When a goal write (`SetGoalStateAsync`, `RecordUpdateAsync`) or a recovery drops valid evidence: the evidence and the Gateway spec it was for. Any other write that ends without evidence drops it, and so do the halted respawn, the fenced stop and Gateway recovery | Goal Off, Gateway missing, no evidence: a Host that shows that spec and stop binds the evidence again (SE-2368) |
| Pending activation | Quasar, `PendingDeploymentHash`; per Host a receipt | Before the first Host is switched | Blocks start, goal change, recovery and every reconcile pass until the same request finishes |
| Gateway spec, launch record | Host, `state/gateways`, `state/gateway-launch-records` | `PUT /host/v1/gateways/{id}`, activation | Host loop; status with `CompletedStopFence` |
| Phase, marker, deployment generation, operation records | Gateway, `registry.db` | `CompleteShutdown` and a managed start at once, the rest with the 60 s flush | `GET /admin/v1/status`, `snapshots`, `operations/{id}` |
| `GatewayRevision` | Gateway, `registry.db` | `AuthorizeGatewayRevision`, flushed before a swapping Gateway exits; cleared when the Gateway starts from the deployment's own bundle and by a new generation | `InitializeManagedDeployment`: which bundle may start the running generation |
| Roll candidate | Host, staged next to the active bundle | `StageRollCandidateAsync`; dropped by an activation | A Gateway spec may name the active bundle or the candidate |
| Executor lease | Gateway, memory, 60 s | `POST /executor/v1/heartbeat` | Only orders two executors of one host; its lapse changes nothing for nodes |

## Sources

- `clustering-plan/Plan/Quasar.md` §2 (decider and executor, non-dependency), §5 (reconciler), §7
  (updater, no mixed versions); `Plan/Orchestration.md` §9.6; `Plan/MultiRegion.md` §13
- [ClusterLifecycle.md](../../ClusterLifecycle.md), `Docs/ClusterOverview.md`,
  `Docs/ClusterIntegrationVerification.md`
- Quasar: `Quasar/Services/ClusterReconciler.cs`, `ClusterCatalog.cs`, `ClusterOperationStore.cs`,
  `ClusterCommandService.cs`, `ClusterDeploymentService.cs`, `ClusterUpdateService.cs`,
  `ClusterGatewaySwapService.cs`, `Restart/ScheduledRestartService.cs`, `Restart/RestartTargets.cs`,
  `Quasar/Models/ClusterDefinition.cs`
- Host: `Quasar.Host/GatewayActualizer.cs`, `NodeActualizer.cs`, `ExecutorSession.cs`,
  `DeploymentActivation.cs`, `HostShutdown.cs`, `HostCommandServer.cs`, `ProcessIdentity.cs`,
  `Program.cs`
- Host inventory changes (SE-2631, branch `se-2631-region-hosts`):
  `Quasar/Services/ClusterHostInventoryService.cs` (`StageAsync`, `ValidateAsync`, `RequireDrainedAsync`),
  `ClusterDeploymentService.ActivateCoreAsync` (inventory check with `update`),
  `DetachLeftHostsAsync` and `LeftHosts`, the Complete and `CompleteRevertAsync` steps of
  `ClusterUpdateService.AdvanceAllAsync`, `ClusterBackupService.SavedHost`, and the Host's
  `DeploymentActivation.Detach`
- Multi-region: branch `se-2198-region-followups` at `3d1388af` (PRs 500 and 507, not on `main`):
  `Quasar/Services/ClusterRegionService.cs` and the reconciler's `RelaysAsync`
- Cluster (CometWorks/cluster `main` at `4d84a7d`): `ClusterRegistry/GatewayRegistry.cs`
  (`BeginShutdown`, `ShutdownReady`, `CompleteShutdown`, `CompleteStrandedShutdown`,
  `BeginAdminOperation`, `StandbyStops`), `ManagedDeployment.cs` (`InitializeManagedDeployment`,
  `AuthorizeGatewayRevision`, `ValidateManagedReport`), `GatewaySwap.cs`, `ExecutorApi.cs`,
  `Shared/Cluster/PartitionPersistence.cs` (`RegisterNodeAndClaims`),
  `Shared/Cluster/ClusterRuntime.cs` (`WaitAsStandby`); `Docs/Gateway/GatewaySwap.md`,
  `Docs/Gateway/ManagedDeployment.md`
- The reduced cluster actions come from `Models/ClusterPhases/ClusterPhases.tla` on the cluster
  branch `se-2319-models-5` (PR 300): `BeginShutdown`, `CompleteShutdown`, `GatewayKill`,
  `GatewayStart` with `CanStart` and `Boot`, `HostStart`, `HostRecover`. Here they are
  `GwShutdown`, `GwCompleteShutdown`, `GatewayKill`, `HostSpawnGateway` with `ManagedOk`, `OpStart`
  and `OpRecover`. The Registry is kept as flushed state only; the one thing taken from its memory
  is a shutdown accepted inside the flush interval, which a Gateway kill can forget.

Where the documents and the code differ, the model follows the code (quasar `main` at `a9d9ce73`;
the SE-2631 inventory change last compared with the code on branch `se-2631-region-hosts` at
`664c06da`, 2026-12-10):

| Document | Code |
| --- | --- |
| Quasar.md §5.3, §5.5: Quasar polls `plan get`, fans the NodePlan out to the per-host executors and collects their spawn reports | Each Host polls the Gateway itself (`ExecutorSession.PollAsync`, `POST /executor/v1/heartbeat`) and reports there. Quasar is not on the node path at all |
| §5.1: Off stops the Gateway process after phase Down and the marker | The stop is a SIGKILL of the process tree (`KillProcessAsync`), sent only with the stop fence (pid and launch time) of the process Quasar saw Down. The evidence also needs the `CleanShutdown` snapshot with an empty dirty list |
| §5.1: "a pending shutdown must settle before an On goal launches anything" | Also the Start itself is refused: `CanStartAsync` needs the Host to show the stopped Gateway with the evidence's fence. The reconciler's `shutdown_pending` wait and "adopted the existing running generation" are reached only through update and recovery writes |
| §5.6: a Gateway restart or upgrade uses the `gateway restart` verb | The verb exists as an operator command. An upgrade is the stopped-fleet activation, or online: `ClusterRollService` (SE-2095, not modeled) rolls node bundles and `ClusterGatewaySwapService` (SE-2104) swaps the Gateway onto the candidate bundle |
| §7.3: the updater refuses to start the cluster until all versions match its manifest | An activation switches every Host or stays pending, and each Host checks that nothing of the cluster runs before it switches. An ordinary start compares only the Gateway host's bundle (`MatchesSpec`). Nodes of another revision are refused by the Registry (`NodeAdmission.Validate`, `RevisionAdmitted`) |
| SE-2631 (`ClusterHostInventoryService`): a removed host keeps the old bundle attached, stopped, until the update is done | Nothing checks that it is stopped before the activation: the dry run goes to the candidate's hosts only (finding below) |
| [ClusterLifecycle.md](../../ClusterLifecycle.md): Recovery required goes to Stopped by Recover in Maintenance | `RecoverClusterAsync` writes goal On and a recovery start: the cluster starts. It also does not require an unproven cluster. Not corrected on the page yet: its diagram would have to be drawn again |
| MultiRegion.md §13: relays stop once the cluster is Down, before the Gateway | In that order; a relay host that does not answer holds the stop before the evidence (`region_relay_stop_pending`, [SE-2369](https://tasks.cometworks.se/tasks/SE-2369)) |
| MultiRegion.md §13: a relay can be updated on its own | No such path; a relay changes with the stopped-fleet activation, or at the first start after a confirmed roll ([SE-3036](https://tasks.cometworks.se/tasks/SE-3036), `ClusterCatalog.StartNewGeneration`). The model has no confirm step and no relay revision, so it does not check the second |
| cluster GatewaySwap.md: when the new build does not come up, the supervisor starts the old build again | The Host starts what its spec names. It goes back only when Quasar puts the old spec back and no process of the new one lives. A swap that Quasar does not see end is recorded by the next reconcile pass ([SE-2420](https://tasks.cometworks.se/tasks/SE-2420)) |
| GatewaySwap.md: a full-stop update starts a new generation, which clears `GatewayRevision` | So does every Start, machine restart and recovery. That generation starts from the active deployment's bundle and ends the roll ([SE-2421](https://tasks.cometworks.se/tasks/SE-2421), `ClusterCatalog.StartNewGeneration`) |
| cluster ManagedDeployment.md: when the cluster stops, the Gateway answers the standby's next poll with `Stop` | Only a Gateway that still runs answers. A parked standby asks a missing Gateway forever ([SE-2422](https://tasks.cometworks.se/tasks/SE-2422)) |
| cluster `ShutdownRequest.ForceAfterSeconds` | Ignored by the Gateway. The drain deadline is `GraceSeconds`, the request fails 30 s later and the phase stays Draining until `CompleteStrandedShutdown` |

## Actors and state

| Model | Meaning | Document | Code |
| --- | --- | --- | --- |
| `goal`, `gen`, `recover` | Goal, start generation and recovery flag in the catalog | Quasar.md §5.1 | `ClusterDefinition.GoalState`, `Gateway.StartGeneration`, `Gateway.Recover` |
| `lid` | Lifecycle identity, a counter that every goal or spec write raises | §5.1 | `ClusterDefinition.GetLifecycleId` |
| `proof` | Clean-Down evidence: lifecycle identity and stop fence | §5.1 | `ClusterShutdownProof`, `HasCleanShutdownProof` |
| `act`, `actGen` | Activation proof; the generation the active deployment was activated with | | `ClusterActivationProof`, `HostActiveDeployment.Gateway.StartGeneration` |
| `active`, `pending` | Active revision; revision of an activation in progress | §7.2 | `ActiveDeployment.Revision`, `PendingDeploymentHash` |
| `upd`, `updBefore` | Update phase and the goal before it | §7.2 | `ClusterUpdate.Phase`, `GoalBefore` |
| `gRev` | The bundle the catalog's Gateway spec starts from: the active deployment's, or the candidate's after a swap | cluster GatewaySwap.md | `ClusterDefinition.Gateway.ConfigRevision`, `BundleManifestSha256` |
| `kept` | Generation, bundle and fence of the evidence a goal write dropped, 0 = none | | `ClusterDefinition.KeptStop`, `ClusterCatalog.ProvenStop` |
| `op`, `opKey`, `opAck`, `opLid` | Newest journaled shutdown: state, idempotency key, whether the Gateway's operation id is known, the lifecycle its key was made from | §5.1 | `ClusterOperation`, `AttemptKey`, `GatewayOperationId` |
| `sw`, `swTo` | A Gateway swap in flight in Quasar's memory (Host has the target spec; the Gateway accepted it) and its target bundle | GatewaySwap.md | `ClusterGatewaySwapService.SwapCoreAsync` |
| `qUp`, `gate` | Quasar process; the cluster's lifecycle gate and what holds it | §5.1 | `ClusterCatalog._lifecycleGates`, `WithLifecycleAsync`, `TryWithLifecycleAsync` |
| `relIntent` | An operator relay start that passed its goal check | MultiRegion §13 | `ClusterRegionService.RunActionAsync` |
| `hUp`, `hRev` | Host process and its active bundle, per host | Quasar.md §5.5 | `Quasar.Host`, `HostActiveDeployment` |
| `hGoal`, `hGen`, `hFence`, `hRecover` | The Gateway spec on the Gateway host | §5.6 | `GatewaySpecStore`, `GatewaySpec.StopFence`; `CompletedStopFence` is `hFence` while the Gateway is missing |
| `hSpec`, `hCand` | The bundle the Host's Gateway spec names; the roll candidate staged on the Host | ManagedDeployment.md "Roll" | `GatewaySpec.BundleManifestSha256`, `HostAttachmentSpec.CandidateBundleManifestSha256` |
| `hBoot` | The Gateway host's Host started after the last shutdown completed | | `host.StartedAt > LastCleanShutdown` |
| `relGoal`, `relUp` | Relay spec and process on the region host | MultiRegion §13 | `PUT /host/v1/relays/{cluster}`, `GatewayActualizer(Role.Relay)` |
| `gwPid`, `gwRev`, `gopLive` | Gateway process, its bundle, its shutdown wait loop | Orchestration §9.5 | process, `ShutdownCluster` |
| `rPhase`, `rMarker`, `rGen`, `rRev` | Registry phase, marker, deployment generation and revision | Orchestration §3.1, §8.2 | `RegistryState.Phase`, `CleanShutdown`, `ManagedDeployment` |
| `rGw` | The bundle a swap authorized the Gateway to start this generation from | GatewaySwap.md | `RegistryState.GatewayRevision` |
| `gsw` | The Gateway runs a swap (memory) and the revision it will authorize | GatewaySwap.md | `RunGatewaySwap` |
| `gop` | The Gateway's record of the newest shutdown operation | | `RegistryState.AdminOperations` |
| `nUp`, `nRev`, `nSt` | Node process per host, its bundle, its Registry row | Orchestration §3.2 | `NodeActualizer`, `NodeRegistration` |
| `sbUp` | The standby World Authority's process, parked before it registers | ManagedDeployment.md "Standby World Authority" | `ClusterRuntime.WaitAsStandby`, `LaunchRecord.Standby` |
| `cut` | The region host is unreachable from Quasar and from the Gateway | MultiRegion §9 | |
| `inv`, `cInv`, `uInv` | The hosts of the active deployment, of the update's candidate, and of the deployment the update started from (equal to `inv` once it is done) | | `ActiveDeployment.Hosts`, `ClusterUpdate.Deployment.Hosts`, `ClusterUpdate.Previous.Hosts` |
| `gwInv` | The hosts the Gateway host's active bundle names: the slots the Gateway plans and admits | | the deployment specification's `hosts` |
| `toDetach` | Hosts that left, still to be detached by the update's last step (memory) | | `DetachLeftHostsAsync(LeftHosts(...))` |
| `fmt` | The Registry's format on the Gateway host: 1 partitions, 2 world units. A first start creates it in its release's format | cluster GhostGrids.md "Converting a world" | `gateway/registry/registry.db` |
| `hRev[h] = 0` | The cluster is not attached on that host (`Attached`) | | no `HostActiveDeployment`; `DeploymentActivation.Detach` |
| `killedLive`, `launchedPending`, `stoppedRunning`, `activatedUnclean`, `cleanIdle` | History for the properties | | |

## Actions

| Action | Meaning | Code |
| --- | --- | --- |
| `HostSpawnGateway`, `HostSpawnRelay` | The Host starts or respawns the process of a spec with goal On. The Registry decides what a Gateway start is | `GatewayActualizer.ReconcileAsync`, `Spawn`; `InitializeManagedDeployment` |
| `NodeLaunch`, `NodeRegister`, `NodeGiveUp` | A wanted slot is spawned from the Host's bundle; the Registry admits it or refuses it for good; a node that reaches no Gateway gives up | `ExecutorSession.PollAsync`, `NodeActualizer.ReconcileSlotAsync`, `RegisterNode`, `RegisterNodeAndClaims` |
| `ManagedServing` | Every slot's node is ready | `AdvanceManagedReadiness` |
| `NodeDrain`, `NodeCrash`, `RegionExpire`, `NodeFenced` | A Closed node empties and exits; a crash; a cut-off region node is declared Dead and exits at its next heartbeat | `MarkEmpty`, `ExpireLeases`, `FenceForRejection` |
| `GwShutdown`, `GwCompleteShutdown`, `GwShutdownTimeout` | Shutdown by key; Down with a clean or dirty marker; the request fails at its deadline | `AdminShutdown`, `BeginShutdown`, `CompleteShutdown`, `CompleteStrandedShutdown` |
| `GatewayKill` | Crash or SIGKILL; a shutdown accepted inside the flush interval is forgotten | Orchestration §9.5 |
| `RcApplyOn`, `RcAdopt`, `RcWarmStop`, `RcDownUnderOn` | Goal On: apply the spec; adopt a serving generation; stop a cleanly Down older generation; give a cluster stopped outside Quasar its next generation | `ClusterReconciler.ReconcileAsync`, `EnsureGatewayRunningAsync` |
| `RcRelayOn`, `RcRelayOff`, `RelayOffInPass` | Relay On once the Gateway answers; Off while the Gateway is absent or the cluster Down. Before the evidence (`RcRecordProof`) a relay host that does not answer holds the pass | `RelaysAsync`, `ClusterRegionService.EnsureRelaysAsync` |
| `RcJournalShutdown`, `RcOpDeliver`, `RcOpPoll`, `RcOpExpire` | Goal Off: journal the request, send it by key, poll its outcome, give up an unacknowledged one | `ExecuteGatewayAsync`, `ResumeGatewayAsync`, `ReconcileGatewayAsync`, `AttemptKey` |
| `RcRecordProof`, `RcFencedStop`, `RcCompleteStop` | Evidence first, then the fenced stop; a pass that finds the stopped Gateway with the evidence's fence completes it | `RecordShutdownProofAsync`, `ApplyGatewayAsync`, `CompleteShutdownAsync` |
| `RcHaltRespawn` | Goal Off over a Gateway that does not stay up and no node running | `HaltRespawnAsync` |
| `RcRebind` | Goal Off, the Gateway missing and no evidence, but the Host shows the kept stop: the catalog takes its generation, bundle and recovery flag back and the evidence is bound again (SE-2368) | `ClusterReconciler.ReconcileAsync`, `ClusterCatalog.RebindKeptStopAsync` |
| `SwapBegin`, `SwapAsk`, `SwapRecord`, `SwapGiveUp` | Gateway swap on Quasar's side, under the lifecycle gate: stage the candidate and give the Host the target spec; ask the Gateway; record the new spec once the target serves; put the old spec back when it does not | `ClusterGatewaySwapService.SwapCoreAsync`, `StageRollCandidateAsync`, `RecordGatewaySwapAsync` |
| `GwSwapExit`, `GwSwapFail` | The Gateway authorizes the target revision and exits, or fails before the hand-over and thaws. `HostSpawnGateway` then starts the bundle of the Host's spec | `RunGatewaySwap`, `AuthorizeGatewayRevision`, `GatewayActualizer.ReconcileCoreAsync` |
| `SwapLost` | The swap operation ends without settling: a failed Host call or a cancelled request, or `StartLimit` with the target alive, which records the target instead of putting the old spec back | the wait loop of `SwapCoreAsync` (120 s, abstracted as a timeout event) |
| `RcAdoptSwap`, `RcRestoreSpec`, `RcFallback` | A pass records the bundle of a live Gateway the Registry admits (`GatewaySwapStatus.GatewayRevision`, else its deployment's), or puts the catalog's spec back when that is what runs; a candidate that refuses every launch of its generation (exit 3, "A start generation cannot change deployment inputs") falls back to the active bundle. The code restores the spec under either goal; under goal On `RcApplyOn` does the same in the model | `ClusterReconciler.AdoptLiveGatewayAsync`, the fallback in `ReconcileAsync`, `ClusterGatewaySwapService.SpecFor` |
| `StandbyLaunch`, `StandbyStop` | The Host launches the standby slot, which parks; a draining or Down Gateway tells it to end | `NodeActualizer.ReconcileSlotAsync`, `WaitAsStandby`, `StandbyStops` |
| `StandbyGiveUp` | Proposed fix of SE-2422 | |
| `OpStart`, `OpStop`, `OpRecover`, `OpRecoverGateway` | The operator. The daily restart uses `OpStop`, optionally a stopped `UpdBegin` through `ActCommit`, then `OpStart`. Starting its own activated revision resumes `Starting` for the Serving check and rollback protection | `ClusterCommandService.SetGoalAsync`, `CanStartFromHostState`, `RecoverClusterAsync`, `StopFencedAsync`, `RecoverGatewayAsync`, `ClusterUpdateService.StartScheduledAsync`, `RestartTargets.ClusterTarget` |
| `RelayStartCheck`, `RelayStartApply` | Operator relay start or restart: the API reads a snapshot, then the action takes the lifecycle gate and checks goal On, no pending shutdown and no pending activation | `ClusterApi.RunRelayAction`, `ClusterRegionService.RunActionAsync` |
| `UpdBegin`, `UpdStopped`, `UpdActivate`, `HostActivate`, `ActAbort`, `ActCommit`, `UpdStart`, `UpdDone` | The update workflow with the activation on every Host. An explicit manual restart with a queued deployment follows this same workflow from goal On. The dry run and the first activation pass also need the Gateway's Host to show the evidence's stop (SE-2370) | `ClusterUpdateService.BeginCoreAsync`, `AdvanceAllAsync`, `ActivateCoreAsync`, `HostShowsProvenStop`, `DeploymentActivation.Apply`, `RecordActiveDeploymentAsync`, `NotServingAsync` |
| `HostConvert`, `UnitsRefuse` | An update to a release that runs world units only (`UnitsUpdate`): the Gateway host converts the cleanly stopped registry before it switches its Gateway spec. The read-only half may refuse before any Host switched; the update is then abandoned and goal On starts a new generation. The checks made before the goal goes Off (old Host, skipped backup, dirty shutdown, running multi-host cluster, downgrade) and the revert from the backup are not modeled | `UnitConversion.PrepareAsync`, `CheckActivation`, `DeploymentActivation.Apply`, `ClusterUpdateService.PrepareWorldConversionAsync` |
| `UpdBegin` (`Candidates`) | SE-2631: the staged candidate may add `rg` (enrolled, reachable, not attached; bundle installed but not attached) or remove it (the running Gateway shows it drained) | `ClusterHostInventoryService.StageAsync`, `ValidateAsync`, `RequireDrainedAsync` |
| `HostActivate`, `ActCommit` with an inventory change | The dry run and the activation go to the candidate's hosts; a removed host only has to show nothing of the cluster running (`FixLeftStopped`) and keeps its old bundle attached, stopped. The commit makes the candidate's hosts the active inventory. `ActivateCoreAsync` allows the change only with `update` | `ActivateCoreAsync`, `RequireLeftHostsStoppedAsync`, `RecordActiveDeploymentAsync` |
| `DetachLeft` | At Complete (`UpdDone`, or `ActCommit` of a stopped cluster's update) each host that left is detached. The Host refuses unless its specs are Off and nothing of the cluster runs there; a refusal or a lost answer is only logged | `DetachLeftHostsAsync`, Host `DELETE` cluster, `DeploymentActivation.Detach` |
| `QuasarCrash`, `QuasarStart`, `HostCrash`, `HostStart`, `Cut`, `Heal` | Failures and their ends | |
| `ManualStopClusters`, `ManualHostOn` | Host actions outside Quasar's gate | `HostShutdown.StopClustersAsync`, `HostCommandCli` `gateway apply` |

## Simplifications and assumptions

- One Gateway host and at most one region host, one node slot each. No hot spares, no rotation, no
  online roll of nodes (`ClusterRollService`, also for a mod, SE-2154). The World Authority is not
  told apart from the other nodes; of the standby only its parked process is modeled, not its
  promotion by a World Authority swap or a failover.
- A swap's candidate is always the next revision (`active + 1`), staged on the Gateway host. The
  recorded roll (`ClusterDefinition.Roll`) is not a variable. What reads it: an update clears it, a
  swap takes its candidate, and the daily restart stands back while it is set. The freeze, the
  global save, the reconnect of the clients and the compatibility check are inside `GwSwapExit` and
  `SwapAsk`.
- The daily restart's reminders, earliest start time and network check are not modeled; neither is
  that the automatic cluster backup waits for it. QuasarUpdate covers the wait, the queue decision and the combined update attempt.
  The scheduled branch of `OpStart` overapproximates the update ID check by allowing any
  stopped update with valid activation evidence. It leaves out failed startup reverts.
- A recorded process that has exited and is still being torn down counts as gone (SE-2402), as any
  exited process does here.
- The Registry is what was flushed. Its memory, a claim or a handover lost in a Gateway kill and the
  node leases are the cluster models' subjects. A cut-off region node is declared Dead in one step.
- A reconcile pass is one step, except the stop, which keeps the gate between writing the evidence
  and the Host's answer (`gate = "teardown"`), and an activation (`gate = "activating"`).
- A Host request is handled or not; a lost answer is "handled, answer gone". A request that is
  handled long after Quasar gave up on it is not modeled. One such case is in the code: an Off with
  an old fence that arrives while a newer Gateway is between two launches is written to the Host's
  spec, and that Gateway is not respawned until Quasar applies On again.
- The dirty paths are left to the operator and end the liveness properties (`NeedsRecovery`): a
  dirty Down, an absent Gateway without evidence that did run, a Gateway the Registry refuses to
  start. Recovery itself is `OpRecover` and `OpRecoverGateway`.
- Of the update: Stopping, Activating, Starting, Complete. No backup, no timeout, no Reverting, no
  update despite a dirty shutdown, no restore, no world backup holding the gate. So of SE-2631 the
  revert is not modeled: the restore on the backup's inventory (`SavedHost` finds a removed host
  in the backup's deployment, since it was never detached) and the detach of an added host after
  `CompleteRevertAsync`.
- SE-2631: only `rg` joins or leaves; the Gateway host is fixed, as `ActivateCoreAsync` requires.
  Staging is folded into `UpdBegin`: its checks are taken at that step. The drain of a removed
  host (no partition owned by its nodes) has no counterpart here, since partitions are not modeled;
  the model asks only that the Gateway runs. The inventory a Gateway plans and admits is that of
  the Gateway host's active bundle (`gwInv`), and a new generation drops the rows of hosts it does
  not name. On `main` `ActivateCoreAsync` refuses any inventory change ("Host inventory changes
  require explicit migration"), and there is no staging path to ask for one, so there is no `main`
  configuration for it: with `Join` and `Leave` `FALSE` the model is the `main` model.
- The emergency shutdown, the Gateway restart verb, the 503 health kill of a Gateway whose Registry
  cannot write, `PausedClusters` and the spawn backoff are not modeled.
- Manual Host actions are the two that the code names as outside the serialization: `stop-clusters`
  and a `gateway apply` of the recorded spec with goal On. With them the evidence can be false for a
  while (the Gateway of a never started cluster runs while the activation proof still matches), so
  `FixedManual.cfg` leaves out S3 and S5. The Host's own check of running processes still refuses an
  activation then, unless the Gateway has just died.
- A node that was launched and has not registered when a shutdown begins is not waited for by the
  Gateway. It is refused at registration and exits, or gives up at its registration deadline (300 s)
  once the Gateway is gone. S3 therefore speaks of registered nodes.

How it joins the other models: the cluster's lifecycle gate (`gate`, `ClusterCatalog`) is a
different lock from QuasarLifecycle's per-server maintenance slot, and cluster nodes are not under
`DedicatedServerSupervisor`, so the two models share no state. The names are kept alike: `gate`,
`goal`, `qUp`, a Quasar stop that loses the gate and keeps the files. What takes the cluster gate
here: a reconcile pass, the stop's teardown, an activation, a goal change, recovery, a Gateway swap
for up to 120 s. A cluster backup or restore takes the same gate for up to hours and is
the next thing to add.

## Switches

| Constant | `main` | Other value |
| --- | --- | --- |
| `Region` | both | `TRUE`: a region host with a node and a relay (the SE-2198 branch) |
| `Standby` | both | `TRUE`: the deployment has a standby World Authority slot |
| `UnitsUpdate` | | `TRUE`: revisions from 2 on run world units only and cannot read partitions, revision 1 the opposite |
| `FixUnits` | `TRUE` | `FALSE`: before Quasar converted the world itself. The units release's Gateway runs on partitions (`ReadableRegistry`) and never serves |
| `FixSwapAdopt` | `TRUE` | `FALSE`: before the fix of [SE-2420](https://tasks.cometworks.se/tasks/SE-2420). Every configuration sets it `TRUE`. A pass that finds a live Gateway of this generation on another bundle than the catalog names, admitted by the Registry, records that bundle (`RcAdoptSwap`). Under goal Off the catalog's spec is put back on a Host that holds a swap's target spec over the catalog's Gateway (`RcRestoreSpec`). A swapped bundle that the Registry no longer admits falls back to the active one (`RcFallback`). `StartLimit` does not put the old spec back over a live target |
| `FixSwapStart` | `TRUE` | `FALSE`: before the fix of [SE-2421](https://tasks.cometworks.se/tasks/SE-2421), a new start generation kept the bundle in the Gateway spec. With the fix it starts from the active deployment's bundle (`ClusterCatalog.StartNewGeneration`); a prior generation that still runs on the swapped bundle does not match the new spec and is stopped like any other (`PriorMatch`). Every configuration sets it `TRUE` |
| `Join` | `FALSE` | `TRUE`: `rg` starts outside the inventory, not attached, and an update may add it ([SE-2631](https://tasks.cometworks.se/tasks/SE-2631), branch `se-2631-region-hosts`). Needs `Region` |
| `Leave` | `FALSE` | `TRUE`: an update may remove `rg` from the inventory (SE-2631). Needs `Region`. With `Join` too, it may join and leave again |
| `FixLeftStopped` | `FALSE` | `TRUE`: the fix of the SE-2631 finding below, as built (`FALSE` is the branch before it). The dry run and the activation also ask each host the candidate drops to answer and show nothing of the cluster running, as a delete does (`RequireLeftHostsStoppedAsync`) |
| `FixStandbyGiveUp` | `FALSE` | `TRUE`: proposed fix of [SE-2422](https://tasks.cometworks.se/tasks/SE-2422). A parked standby ends when no Gateway answers it |

## Properties

| | Property | Promise |
| --- | --- | --- |
| S1 | `NoKillOfLiveCluster` | The reconciler never stops the Gateway of a cluster that is not Down |
| S2 | `NoLaunchWhilePending` | Nothing is launched under goal Off or while a shutdown is pending |
| S3 | `EvidenceTrue` | Evidence that matches the lifecycle identity is true: the cluster is cleanly Down or has never run, and no registered node is alive |
| S4 | `StoppedMeansStopped` | A stop is declared complete only when no process of the cluster runs on any host |
| S5 | `ActivationOnCleanDown` | A Host switches its deployment only on a cluster that is cleanly Down |
| S6 | `OneRevision` | Every admitted node runs the Registry's revision; the Gateway runs that bundle or the one a swap authorized |
| S7 | `NoMixedProcesses` | Without manual Host actions no node process of another revision than the Gateway host's bundle runs at all |
| S8 | `EvidenceKept` | A proven stopped cluster whose Gateway was not started since is not sent to recovery by an Off goal |
| S9 | `NoStalledActivation` | No activation stays pending with the Gateway running and nothing at work on it. Held only with the fix of [SE-2370](https://tasks.cometworks.se/tasks/SE-2370), and without manual Host actions |
| S10 | `DeploymentOnHostBundle` | A generation the Gateway starts names the revision its Host launches the nodes from. Held only with the fix of [SE-2421](https://tasks.cometworks.se/tasks/SE-2421) |
| S11 | `FleetInInventory` | A process of the cluster, or a relay wanted On, is only on a host of the active inventory or of the one the update in flight started from (SE-2631) |
| S12 | `AdmittedInInventory` | A node the Registry admitted runs on a host of the active inventory: a host joins only through a committed activation (SE-2631) |
| S13 | `DetachedIdle` | A host without the cluster attached, never added or detached after it left, runs nothing of it and wants no relay (SE-2631) |
| S14 | `StartingResumesOn` | A scheduled start that resumes the Serving check runs it with the same On goal as an update of a running cluster. |
| S15 | `ReadableRegistry` | The running Gateway's release reads the registry's format: a units release never starts on partitions, an older one never on units |
| L1 | `OnConverges` | Goal On reaches Serving |
| L2 | `OffConverges` | Goal Off reaches a stopped Gateway with evidence |
| L3 | `UpdateEnds` | An update ends |
| L4 | `ServesWithoutQuasar` | With Quasar gone for good, a cluster wanted on its Host returns to Serving with every node after a Gateway or node crash |
| L5 | `SwapSettles` | A Gateway on another bundle than the catalog names does not stay that way. Held only with the fix of [SE-2420](https://tasks.cometworks.se/tasks/SE-2420) |
| L6 | `StandbyEnds` | A parked standby does not outlive a cluster whose Gateway is stopped. Does not hold, [SE-2422](https://tasks.cometworks.se/tasks/SE-2422) |
| L7 | `LeftDetached` | A host an update removed is detached once the update is done. Holds only while the detach call reaches the Host: a refused or lost one is not tried again (SE-2631) |

That evidence is invalidated by a goal or spec change is how the model is built (`NewLife` in every
such write, `KeepLife` where the code carries the evidence over, `GoalLife` where a goal write keeps
what it drops in `kept`); S3 checks that what is left is true, also after `RcRebind`. S1 to S3 and
S5 to S8 hold on `main`, also with swaps and the standby.

Liveness is checked under `FairSpec`: the Host loops, the nodes, the Gateway's own steps, every
reconcile pass, the update workflow, Quasar and the Hosts starting again and the region host
returning keep happening. The operator, crashes, kills, cuts, lost answers, timeouts and manual
actions carry no fairness. L1 to L3 end at a state an operator has to resolve by design
(`NeedsRecovery`), at a cluster shut down outside Quasar whose Host did not restart
(`OutsideDown`, "cluster_down"), and L3 also at an activation stalled by a manual `gateway apply` (S9). L4 uses `NoQuasarSpec`,
in which Quasar never starts again and none of its actions is fair.

## Runs

2026-12-09, sdx3 (Linux, an 8-core VM), TLC 2.19 (tla2tools v1.7.4), OpenJDK 21, 2 workers,
5 GB heap. The bounds are `MaxOps`, `MaxUpdates`, `MaxQCrashes`, `MaxHostCrashes`, `MaxKills`,
`MaxNodeCrashes`, `MaxCuts`, `MaxLost`, `MaxTimeouts`, `MaxManual`, `MaxSwaps`. The 24 CI runs take
about 3 minutes together there (80 s on msi with 8 workers on 2026-12-06). The rows not marked CI are
the manual runs, from 2026-12-10 on sdx1-3 (the same kind of VM, shared with other test work, so
their times are high), 2 workers and 5 GB heap each. The `Fixed.cfg` row includes scheduled
starts and was measured again on 2026-12-13 with 8 workers and an 8 GB heap.

The unit conversion runs, 2026-12-30, on a 16-core Linux desktop with 4 workers and a 4 GB heap:
`UnitsMain.cfg` (CI, `Main.cfg` with `UnitsUpdate`, two updates, 11 invariants and
`ReadableRegistry`) passes with 27,540,206 states generated (10,353,628 distinct) in 84 s;
`UnitsLive.cfg` (CI, liveness) passes with 228,192 (104,485) in 9 s; `UnitsUnconverted.cfg` (CI,
`FixUnits = FALSE`) violates `ReadableRegistry` as expected (380,512, 150,481) in 2 s.

| Configuration | Variant | Bounds | Checks | Result | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- | --- | --- |
| `Main.cfg` (CI) | one host, `main` | 3, 1, 1, 1, 1, 1, 0, 1, 1, 0, 0 | 10 invariants | pass | 4,016,358, 1,519,555 | 16 s |
| `MainEvidenceLost.cfg` (CI) | one host, `main` | 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 | EvidenceKept | pass (violated before SE-2368) | 144, 85 | 1 s |
| `Fixed.cfg` (CI) | one host, all fixes | 3, 1, 1, 1, 1, 1, 0, 1, 1, 0, 0 | 11 invariants | pass | 4,290,491, 1,622,934 | 5 s |
| `FixedManual.cfg` (CI) | one host, all fixes | 3, 1, 0, 1, 1, 0, 0, 0, 0, 2, 0 | 7 invariants | pass | 3,449,784, 1,545,270 | 16 s |
| `MainOffStuck.cfg` (CI) | one host, `main` | 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 | OffConverges | pass (violated before SE-2368) | 144, 85 | 0 s |
| `FixedLive.cfg` (CI) | one host, all fixes | 3, 1, 1, 0, 1, 0, 0, 1, 0, 0, 0 | OnConverges, OffConverges, UpdateEnds | pass | 168,400, 75,704 | 11 s |
| `FixedLiveFailures.cfg` (CI) | one host, all fixes | 2, 1, 0, 1, 0, 1, 0, 0, 1, 1, 0 | OnConverges, OffConverges, UpdateEnds | pass | 217,925, 94,463 | 16 s |
| `NoQuasar.cfg` (CI) | one host, `main` | 2, 0, 1, 1, 1, 1, 0, 0, 0, 0, 0 | ServesWithoutQuasar | pass | 14,524, 5,546 | 1 s |
| `MainActivationStalled.cfg` (CI) | one host, `main` | 1, 1, 1, 0, 1, 0, 0, 1, 0, 0, 0 | NoStalledActivation | pass (violated before SE-2370) | 12,269, 5,731 | 1 s |
| `RegionMain.cfg` (CI) | region host, `main` | 2, 1, 0, 0, 1, 0, 1, 1, 0, 0, 0 | 8 invariants | pass | 1,022,466, 297,044 | 4 s |
| `RegionRelayLeft.cfg` (CI) | region host, `main` | 2, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0 | StoppedMeansStopped | pass (violated before SE-2369) | 9,750, 3,075 | 1 s |
| `RegionRelayStart.cfg` (CI) | region host, `main` | 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 | NoLaunchWhilePending | pass (violated before SE-2369) | 8,349, 2,834 | 1 s |
| `RegionFixed.cfg` (CI) | region host, all fixes | 3, 1, 1, 0, 1, 0, 1, 1, 0, 0, 0 | 10 invariants | pass | 11,630,337, 3,139,101 | 41 s |
| `RegionFixedLive.cfg` (CI) | region host, all fixes | 2, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0 | OnConverges, OffConverges, UpdateEnds | pass | 62,870, 19,294 | 6 s |
| `RegionNoQuasar.cfg` (CI) | region host, `main` | 1, 0, 1, 0, 1, 1, 1, 0, 0, 0, 0 | ServesWithoutQuasar | pass | 24,349, 6,318 | 1 s |
| `RegionMainLive.cfg` (CI) | region host, `main` | 2, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0 | OnConverges, OffConverges, UpdateEnds | pass | 62,418, 19,294 | 4 s |
| `SwapMain.cfg` (CI) | one host, standby, `main` | 2, 0, 1, 0, 1, 0, 0, 1, 0, 0, 2 | 9 invariants | pass | 161,267, 63,765 | 1 s |
| `MainSwapRestart.cfg` (CI) | one host, `main` | 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1 | DeploymentOnHostBundle | pass (violated before SE-2421) | 1,467, 795 | 1 s |
| `MainSwapLost.cfg` (CI) | one host, `main` | 1, 0, 1, 0, 0, 0, 0, 0, 0, 0, 1 | SwapSettles | pass (violated before SE-2420) | 307, 143 | 1 s |
| `MainStandbyLeft.cfg` (CI) | one host, standby, `main` | 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 | StandbyEnds | violated, as expected | 338, 159 | 1 s |
| `SwapFixed.cfg` (CI) | one host, standby, all fixes | 3, 1, 1, 0, 1, 0, 0, 1, 0, 0, 2 | 10 invariants | pass | 4,234,432, 1,554,754 | 19 s |
| `SwapFixedLive.cfg` (CI) | one host, standby, all fixes | 2, 0, 1, 0, 1, 0, 0, 1, 0, 0, 2 | OnConverges, OffConverges, UpdateEnds, SwapSettles, StandbyEnds | pass | 173,171, 63,765 | 18 s |
| `SwapNoQuasar.cfg` (CI) | one host, standby, `main` | 1, 0, 1, 0, 1, 0, 0, 0, 0, 0, 1 | ServesWithoutQuasar | pass | 1,191, 494 | 1 s |
| `RegionSwapFixed.cfg` (CI) | region host, all fixes | 2, 0, 0, 0, 1, 0, 1, 1, 0, 0, 2 | 10 invariants | pass | 1,119,956, 322,105 | 6 s |
| `RegionJoin.cfg` (CI) | `rg` joins, SE-2631 | 3, 1, 1, 0, 1, 0, 1, 1, 0, 0, 0 | 13 invariants | pass | 4,882,140, 1,444,015 | 22 s |
| `RegionLeave.cfg` (CI) | `rg` leaves, SE-2631 with `FixLeftStopped` | 3, 1, 1, 0, 1, 0, 1, 1, 0, 0, 0 | 13 invariants | pass | 17,375,225, 4,690,652 | 75 s |
| `RegionJoinLeave.cfg` (CI) | `rg` joins and leaves, SE-2631 with `FixLeftStopped` | 3, 2, 0, 0, 1, 0, 1, 1, 0, 0, 0 | 13 invariants | pass | 11,146,575, 3,346,918 | 54 s |
| `RegionJoinLive.cfg` (CI) | `rg` joins, SE-2631 | 2, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0 | OnConverges, OffConverges, UpdateEnds, LeftDetached | pass | 25,221, 8,790 | 5 s |
| `RegionLeaveLive.cfg` (CI) | `rg` leaves, SE-2631 with `FixLeftStopped` | 2, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0 | OnConverges, OffConverges, UpdateEnds, LeftDetached | pass | 22,783, 7,608 | 4 s |
| `RegionLeaveDetachLost.cfg` (CI) | `rg` leaves, SE-2631 with `FixLeftStopped` | 2, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0 | LeftDetached | violated, as expected (a detach while the host is cut off is not tried again) | 95,714, 29,083 | 7 s |
| `RegionLeaveStray.cfg` (CI) | `rg` leaves, SE-2631 without `FixLeftStopped` | 3, 1, 1, 0, 1, 0, 1, 1, 0, 0, 0 | FleetInInventory | violated, as expected (finding) | 2,075,427, 667,209 | 7 s |
| `RegionLeaveStrayLive.cfg` (CI) | `rg` leaves, SE-2631 without `FixLeftStopped` | 2, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0 | LeftDetached | violated, as expected (finding) | 23,246, 7,767 | 3 s |
| `FixedLarge.cfg` | one host, all fixes | 4, 1, 2, 1, 2, 1, 0, 2, 1, 0, 0 | 10 invariants | pass | 123,929,887, 42,748,153 | 477 s |
| `RegionFixedLarge.cfg` | region host, all fixes | 3, 1, 1, 1, 1, 1, 2, 1, 1, 0, 0 | 10 invariants | pass | 847,950,462, 182,277,885 | 2848 s |
| `RegionFixedLiveLarge.cfg` | region host, all fixes | 3, 1, 1, 0, 1, 1, 2, 1, 0, 0, 0 | OnConverges, OffConverges, UpdateEnds | pass | 55,050,746, 13,172,085 | 5520 s |
| `SwapFixedLarge.cfg` | one host, standby, all fixes | 3, 1, 1, 1, 1, 1, 0, 1, 1, 0, 2 | 10 invariants | pass | 194,238,363, 58,389,569 | 677 s |
| `RegionSwapFixedLive.cfg` | region host, standby, all fixes | 2, 0, 1, 0, 0, 0, 1, 1, 0, 0, 2 | OnConverges, OffConverges, UpdateEnds, SwapSettles, StandbyEnds | pass | 1,613,955, 394,655 | 224 s |

The runs that list a number of invariants check these:

- `Main.cfg` and `RegionMain.cfg`: S1 to S10. `SwapMain.cfg`: S1 to S9; `MainSwapRestart.cfg` checks S10 after a swap and a Start.
- `Fixed.cfg`, `RegionFixed.cfg`, `SwapFixed.cfg`, `RegionSwapFixed.cfg` and the three large safety
  runs: S1 to S10. `Fixed.cfg` also checks S14.
- `FixedManual.cfg`: S1, S2, S4, S6, S8, S9, S10 (see the simplifications for S3 and S5 under manual
  actions).
- `RegionJoin.cfg`, `RegionLeave.cfg`, `RegionJoinLeave.cfg`: S1 to S13.

The SE-2631 rows are from 2026-12-10 on sdx3, 2 workers and 5 GB heap each. The same day the whole
CI set (32 runs) passed there with 4 workers in about 4 minutes; the `RegionMain`, `RegionRelayLeft`,
`RegionRelayStart` and `RegionMainLive` rows are from that run (the model before SE-2631 gives the
same counts).

A region host unreachable during a start, a stop and an update is in every run with `MaxCuts` above
0: the cut can fall at any step. `RegionFixedLive.cfg` and `RegionFixedLiveLarge.cfg` check that the
goal and the update still converge once the host is back.

## Findings

All six were checked against the code by reading, none on a rig. Each ticket has its TLC trace.
The first three are from 2026-12-05. The last three are in the code merged on 2026-12-06.

- **[SE-2368](https://tasks.cometworks.se/tasks/SE-2368), fixed.** Start, then Stop before a
  reconcile pass had applied the new spec to the Host (within the 2 s interval, or as long as the
  Host did not answer). The Start cleared both proofs and wrote a new start generation, so the Off
  pass found the Gateway absent, a spec that did not match the Host's and no evidence:
  `shutdown_unverified`, Recovery required, on a cluster in which nothing ran (S8, L2, 3 steps).
  Now the goal write keeps the evidence it drops (`KeptStop`), and the Off pass binds it again when
  the Host still shows that stop (`RcRebind`); `MainEvidenceLost.cfg` and `MainOffStuck.cfg` pass.
- **[SE-2370](https://tasks.cometworks.se/tasks/SE-2370), fixed.** The evidence is written before
  the fenced stop. If that stop did not happen in the same pass and the Gateway died by itself, an
  activation's preview could pass in the gap before the respawn (the Host looks at processes, not at
  the spec's goal). The respawned Gateway then made the Host refuse the activation, and with the
  pending hash set the reconciler no longer stopped it (S9, 17 steps). Now the first activation pass
  and the update's dry run also need the Gateway's Host to show the stop the evidence names
  (`ClusterDeploymentService.HostShowsProvenStop`, `HostShowsStop` here);
  `MainActivationStalled.cfg` passes.

- **[SE-2369](https://tasks.cometworks.se/tasks/SE-2369), fixed on the SE-2198 branch.** A stop
  was recorded as proven and reported as cleanly down while the relay of a region host that did not
  answer kept running and being respawned (S4). An operator's relay start took no lifecycle gate and
  could land after a Stop (S2). Now a relay host that has not confirmed its Off holds the pass before
  the evidence, and the operator's start or restart runs under the lifecycle gate;
  `RegionRelayLeft.cfg` and `RegionRelayStart.cfg` pass, and `RegionMain.cfg` checks S2 and S4.
  Off still converges once the host is back (`RegionMainLive.cfg`, `RegionFixedLive.cfg`).
- **[SE-2420](https://tasks.cometworks.se/tasks/SE-2420), fixed.** The catalog learned of a
  Gateway swap only at its very end. When Quasar stopped during the swap, the request was
  cancelled, a Host call in the wait loop failed, or `StartLimit` ran out with the target alive, the
  Gateway still swapped and the catalog kept the old bundle. The next pass applied the old spec, the
  Host answered `running_spec_mismatch` and left the process, for good: goal On never converged,
  Stop answered `gateway_recovery_required`, recovery refused while nodes ran (L5, 15 steps with
  `FixSwapAdopt = FALSE`). Now the next pass records the bundle that runs; `MainSwapLost.cfg`
  passes.
- **[SE-2421](https://tasks.cometworks.se/tasks/SE-2421), fixed.** A swap left the candidate
  bundle in the Gateway spec, and every new start generation kept it. After a Stop and Start, a
  machine restart or a recovery, the Gateway started the generation from the candidate, the
  deployment revision became the candidate's, and the Hosts launched the nodes from the active
  bundle: the Registry closed every node and refused every executor report, and a recovery start
  was refused outright (S10, 22 steps with `FixSwapStart = FALSE`). Now a new
  generation starts from the active bundle; `MainSwapRestart.cfg` passes.
- **[SE-2422](https://tasks.cometworks.se/tasks/SE-2422), cluster `main`.** A parked standby
  World Authority has no deadline, on the Host or in itself. If the Gateway is stopped before the
  standby asked it during the drain, the standby stays and the Host refuses the next activation
  and the recovery proof until someone kills it (`MainStandbyLeft.cfg`, L6, 14 steps).

- **SE-2631, branch `se-2631-region-hosts`.** A host that an update removes is not looked at
  before the activation: the dry run and the activation go to the candidate's hosts only. A node
  that the region host launched while the cluster was Bootstrapping, and that had not registered
  when the shutdown began, is not waited for by the Gateway (it exits at its registration deadline,
  300 s, once no Gateway answers). Before SE-2631 the dry run on that host refused the activation
  until the node was gone. Now the activation commits over it: an old-revision node runs on a
  host outside the inventory (S7, S11; `RegionLeaveStray.cfg`, 14 steps). It cannot join the new
  generation, but the detach at Complete finds it running, the Host refuses, and the refusal is
  only logged, so the stopped bundle stays attached until an operator detaches it (L7,
  `RegionLeaveStrayLive.cfg`, 21 steps, on an update of a stopped cluster). Fixed
  (`FixLeftStopped`, `RequireLeftHostsStoppedAsync`): the dry run and the activation also ask each
  host the candidate drops to show its Gateway, relay and storage Off and Missing and to pass an
  offline preview of its own bundle, which refuses while a node runs; `RegionLeave.cfg`, `RegionJoinLeave.cfg` and `RegionLeaveLive.cfg` pass with it.
  Not a defect but a limit: a detach that does not reach the Host (cut off, Host down, Quasar
  stopped right after Complete) is not tried again either (`RegionLeaveDetachLost.cfg`).

### Checked and not defects

- SE-2631: a host joins only through the committed activation. Before it the Gateway's spec does
  not name it and nothing is attached there; after a pending activation was aborted halfway the
  added host is attached but no Gateway runs until the same activation completes (S12, S13).
  A removed host's relay was stopped by the strict stop pass before the evidence, and nothing
  turns it On again once the host is out of the active inventory (S11).

- A Gateway swap and a swap back that run to their end: the nodes stay, the Registry admits the
  target bundle for the running generation only, and the evidence of a later stop is bound to the
  swapped spec (`SwapMain.cfg`, `SwapFixed.cfg`).
- A Gateway killed before it authorized the target: the target cannot start, Quasar puts the old
  spec back at its limit, or the next pass does after a Quasar restart.
- A swap refused by the Gateway (the World Authority does not serve, a swap already runs): the old
  spec goes back to the Host at once.
- A region host unreachable during a swap: the candidate cannot be staged there and the swap is
  refused before anything changes; a swap back stages nothing and goes through
  (`RegionSwapFixed.cfg`).
- The daily restart is a Stop and a Start through the goal. It does not start while a roll is
  recorded, so SE-2421 does not reach it; it also does not happen again after a swap until the
  next full-stop update.
- With Quasar gone during a swap the Gateway still swaps and serves from the target bundle
  (`SwapNoQuasar.cfg`).

- A lost Host answer to the fenced stop: the evidence was written first, the next pass finds the
  stopped Gateway with the same fence and completes (`RcFencedStop(TRUE)`, `RcCompleteStop`).
- Quasar stopping between the evidence and the fenced stop: the next pass writes it again for the
  process it sees.
- A Gateway killed while draining: either it forgot the shutdown (the journaled operation gets a
  404, fails and is asked again under a new key), or it kept it and its operation record stays
  Running for good. The Off path does not depend on that record: it completes on phase Down and
  settles the journal itself.
- A cluster shut down by `stop-clusters` at a machine shutdown comes back with the next generation
  once the Host has restarted (`RcDownUnderOn`); without a Host restart it waits for the operator.
- A region host unreachable during a start: Quasar goes on without it. The Registry does not turn
  Serving before every slot's node is ready, so the cluster stays Bootstrapping until the region is
  back. During a stop: its node is declared Dead, the marker is dirty and recovery waits for that
  host's answer. During an update: the preview needs every host, so nothing is switched; cut off
  after the preview, the activation stays pending and is taken up again when the host returns
  (`RegionFixedLive.cfg`).
- With a Host down its Gateway and nodes keep running and Quasar cannot change them; with Quasar
  down the Hosts keep respawning (`NoQuasar.cfg`, `RegionNoQuasar.cfg`).
