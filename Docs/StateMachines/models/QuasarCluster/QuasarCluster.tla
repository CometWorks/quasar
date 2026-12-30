---------------------------- MODULE QuasarCluster ----------------------------
(***************************************************************************)
(* The contract between Quasar and a managed cluster: Quasar's cluster     *)
(* reconciler and its durable records (goal, start generation, shutdown    *)
(* journal, clean-Down evidence, activation), the Host executor on each    *)
(* machine (Gateway spec, fenced stop, respawn, node launches, relay), the *)
(* Gateway process with the Registry reduced to its phase and marker, and  *)
(* an optional region host that can be unreachable, the Gateway swap onto  *)
(* a staged candidate bundle and the parked standby World Authority. See   *)
(* README.md here.                                                         *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets

CONSTANTS
    Region,             \* TRUE: a second host "rg" with a node and a Gateway relay
    Standby,            \* TRUE: a second World Authority slot, the warm standby (SE-2155)
    MaxOps,             \* operator actions: Start, Stop, Recover, Recover Gateway, relay start
    MaxUpdates,         \* update workflows (each activates the next revision)
    MaxQCrashes,        \* Quasar stops or crashes
    MaxHostCrashes,     \* Host executor restarts (its processes keep running)
    MaxKills,           \* Gateway process kills or crashes
    MaxNodeCrashes,     \* node process crashes
    MaxCuts,            \* times the region host becomes unreachable
    MaxLost,            \* lost replies and aborted activation passes
    MaxTimeouts,        \* shutdown operations the Gateway fails at its deadline
    MaxManual,          \* Host actions outside Quasar: stop-clusters, gateway apply On
    MaxSwaps,           \* Gateway swaps onto the candidate bundle and back (SE-2104)
    UnitsUpdate,        \* revisions from 2 on run world units only and cannot read partitions
    FixUnits,           \* the Gateway host converts the registry before the Gateway switches
    FixSwapAdopt,       \* SE-2420: the reconciler records a swap that Quasar did not see end
    FixSwapStart,       \* SE-2421: a new start generation starts from the active bundle
    FixStandbyGiveUp,   \* SE-2422: a parked standby ends when no Gateway answers it
    Join,               \* SE-2631: "rg" starts outside the inventory; an update may add it
    Leave,              \* SE-2631: an update may remove "rg" from the inventory
    FixLeftStopped      \* proposed: the dry run also needs a removed host to show nothing running

ASSUME (Join \/ Leave) => Region

VARIABLES
    \* Quasar, durable: cluster.json (ClusterDefinition)
    goal,               \* GoalState: "On" / "Off"
    gen,                \* Gateway.StartGeneration
    recover,            \* Gateway.Recover
    lid,                \* GetLifecycleId(): changes with every goal or specification write
    proof,              \* ShutdownProof: the lifecycle id and the stop fence it was written for
    act,                \* ActivationProof: its lifecycle id, 0 = none
    actGen,             \* start generation the active deployment was activated with
    active,             \* ActiveDeployment.Revision
    pending,            \* PendingDeploymentHash: revision being activated, 0 = none
    upd,                \* Update.Phase: "none" (Complete), "Stopping", "Activating", "Starting"
    updBefore,          \* Update.GoalBefore
    kept,               \* KeptStop: generation, bundle and fence of the evidence a write dropped
    nextGen,            \* Guid.NewGuid()
    gRev,               \* Gateway.ConfigRevision: the bundle the Gateway spec names
    \* Quasar, durable: the operation journal (ClusterOperationStore), newest shutdown request
    op,                 \* "none", "Running", "Succeeded", "Failed"
    opKey,              \* its idempotency key (attempt number)
    opAck,              \* GatewayOperationId is recorded
    opLid,              \* lifecycle id the key was made from
    \* Quasar, memory
    qUp,
    gate,               \* ClusterCatalog lifecycle gate: "free", "teardown", "activating"
    relIntent,          \* an operator relay start passed its goal check and is on its way
    sw, swTo,           \* Gateway swap in flight: "none", "applied", "asked"; its target
    \* Hosts, durable
    hUp,                \* Quasar.Host process, per host
    hRev,               \* active bundle revision, per host
    hGoal, hGen, hFence, hRecover,  \* Gateway spec on the Gateway host (StopFence 0 = none)
    hBoot,              \* the Gateway host's Host started after the last shutdown completed
    relGoal,            \* relay spec goal on the region host
    hSpec,              \* bundle revision of the Gateway spec on the Gateway host
    hCand,              \* roll candidate staged next to the active bundle, 0 = none
    \* processes
    gwPid,              \* running Gateway process, 0 = none
    nextPid,
    gwRev,              \* bundle the running Gateway was launched from
    gopLive,            \* the Gateway's ShutdownCluster wait loop is alive (memory)
    relUp,              \* relay process
    nUp, nRev,          \* node process per host and the bundle it was launched from
    sbUp,               \* the standby World Authority process, parked before it registers
    gsw,                \* the Gateway runs a swap onto this revision (memory), 0 = none
    \* Registry, as flushed (the ClusterPhases model has memory and disk apart)
    rPhase,             \* "None" (never started), "Boot", "Serving", "Draining", "Down"
    rMarker,            \* "none", "clean", "dirty"
    rGen, rRev,         \* ManagedDeployment.StartGeneration and Revision
    gop,                \* AdminOperations: the newest shutdown operation, key and state
    nSt,                \* node row per host: "None", "Active", "Closed", "Empty", "Dead"
    rGw,                \* GatewayRevision: the bundle a swap authorized the Gateway to run
                        \* in this generation, 0 = the deployment's own
    \* network
    cut,                \* the region host is unreachable from Quasar and from the Gateway
    \* host inventory (SE-2631)
    inv,                \* Quasar, durable: the hosts of ActiveDeployment
    cInv,               \* Quasar, durable: the hosts of the update's candidate (Update.Deployment)
    uInv,               \* Quasar, durable: the hosts before the update (Update.Previous); = inv once done
    gwInv,              \* the hosts the Gateway host's active bundle names (the Gateway's spec)
    toDetach,           \* Quasar, memory: hosts DetachLeftHostsAsync still has to detach
    \* the Registry's format on the Gateway host
    fmt,                \* 1 = partitions, 2 = world units
    \* history, never read by an action
    killedLive,         \* the reconciler stopped a Gateway whose cluster was not Down
    launchedPending,    \* something was launched under goal Off or a pending shutdown
    stoppedRunning,     \* a stop was declared complete while a process of the cluster ran
    activatedUnclean,   \* a Host activated a deployment over a cluster not cleanly Down
    cleanIdle,          \* proven stopped and no Gateway was started or stopped by hand since
    cnt

cat == <<goal, gen, recover, lid, proof, act, actGen, active, pending, upd, updBefore, kept,
         nextGen, gRev>>
jrn == <<op, opKey, opAck, opLid>>
qm == <<qUp, gate, relIntent, sw, swTo>>
hst == <<hUp, hRev, hGoal, hGen, hFence, hRecover, hBoot, relGoal, hSpec, hCand>>
prc == <<gwPid, nextPid, gwRev, gopLive, relUp, nUp, nRev, sbUp, gsw>>
reg == <<rPhase, rMarker, rGen, rRev, gop, nSt, rGw>>
hist == <<killedLive, launchedPending, stoppedRunning, activatedUnclean, cleanIdle>>
mem == <<inv, cInv, uInv, gwInv, toDetach, fmt>>
vars == <<cat, jrn, qm, hst, prc, reg, cut, hist, cnt, mem>>

Hosts == IF Region THEN {"gw", "rg"} ELSE {"gw"}
InitInv == IF Join THEN {"gw"} ELSE Hosts
\* The release of revision r runs world units only (UnitsRelease.Is)
Units(r) == UnitsUpdate /\ r >= 2
\* The cluster is attached on a host: it has an active bundle there (0 = none, detached)
Attached(h) == hRev[h] # 0
Reach(h) == h = "gw" \/ ~cut
NoProof == [lid |-> 0, pid |-> 0]
NoGop == [key |-> 0, st |-> "none"]
Budget == [ops |-> MaxOps, updates |-> MaxUpdates, qcrash |-> MaxQCrashes,
           hcrash |-> MaxHostCrashes,
           kills |-> MaxKills, ncrash |-> MaxNodeCrashes, cuts |-> MaxCuts, lost |-> MaxLost,
           timeouts |-> MaxTimeouts, manual |-> MaxManual, swaps |-> MaxSwaps]
Left(k) == cnt[k] < Budget[k]
Use(k) == cnt' = [cnt EXCEPT ![k] = @ + 1]

\* ---- Quasar's evidence ---------------------------------------------------
ProofValid == proof.lid = lid                   \* HasCleanShutdownProof
ActValid == act # 0 /\ act = lid                \* HasActivationProof
Proven == ProofValid \/ ActValid                \* IsProvenStopped
PendingShutdown == op = "Running"               \* HasPendingShutdown
\* ClusterReconciler.MatchesSpec on the Gateway host's status
MatchH == hGen = gen /\ hSpec = gRev
\* The Host reports the Gateway Running: a live process of another bundle than its spec is
\* "running_spec_mismatch" (Failed), and the Host leaves it alone.
HRun == gwPid # 0 /\ gwRev = hSpec
\* HostCommandServer: a Gateway spec names the active bundle or the staged candidate (409)
HostTakes(r) == r = hRev["gw"] \/ (hCand # 0 /\ r = hCand)
\* The bundle a new start generation starts from (SetGoalStateAsync keeps the Gateway spec)
NewGenRev == IF FixSwapStart THEN active ELSE gRev
\* The running Gateway is the catalog's but for its generation (the warm start's MatchesSpec).
\* With FixSwapStart the new generation names the active bundle, so a prior generation on the
\* swapped bundle does not match: it is stopped and the new one starts (ClusterCatalog.StartNewGeneration).
PriorMatch == hSpec = gRev
\* SE-2368: what a goal write that drops valid evidence keeps of it (ClusterCatalog.ProvenStop)
NoKept == [gen |-> 0, rev |-> 0, pid |-> 0]
KeptNow == [gen |-> gen, rev |-> gRev, pid |-> IF ProofValid THEN proof.pid ELSE 0]
\* A lifecycle write that keeps valid evidence (UpdateCoreAsync with preserveProof). One that
\* ends without evidence forgets the kept stop.
KeepLife == /\ lid' = lid + 1
            /\ proof' = IF proof.lid = lid THEN [proof EXCEPT !.lid = lid + 1] ELSE NoProof
            /\ act' = IF act # 0 /\ act = lid THEN lid + 1 ELSE 0
            /\ kept' = IF Proven THEN kept ELSE NoKept
\* The Host still shows the Gateway exactly as the kept evidence found it (the reconciler's check)
KeptValid == kept.gen # 0 /\ hGoal = "Off" /\ gwPid = 0 /\ kept.gen = hGen /\ kept.rev = hSpec
             /\ kept.pid = hFence
\* A write through ClusterCatalog.UpdateCoreAsync: new identity, evidence gone, kept stop gone
NewLife == lid' = lid + 1 /\ proof' = NoProof /\ act' = 0 /\ kept' = NoKept
\* A goal write (SetGoalStateAsync, RecordUpdateAsync): the evidence it drops is kept
GoalLife == /\ lid' = lid + 1 /\ proof' = NoProof /\ act' = 0
            /\ kept' = IF Proven THEN KeptNow ELSE kept

\* ---- the cluster, reduced (cluster repository, Models/ClusterPhases) -----
\* InitializeManagedDeployment: the same generation takes the deployment's bundle or the one
\* a Gateway swap authorized; a recovery start takes the deployment's revision only.
ManagedOk == \/ rPhase = "None"
             \/ hGen = rGen /\ (hSpec = rRev \/ (rGw # 0 /\ hSpec = rGw))
             \/ hGen # rGen /\ IF hRecover THEN hSpec = rRev
                               ELSE rPhase = "Down" /\ rMarker = "clean"
GwApi == gwPid # 0
Serving == gwPid # 0 /\ rPhase = "Serving"
NodeWaited(h) == nSt[h] \in {"Active", "Closed"}
HostStopped(h) == ~nUp[h] /\ (h = "gw" => gwPid = 0 /\ ~sbUp) /\ (h = "rg" => ~relUp)
CleanDown == rPhase = "None" \/ (rPhase = "Down" /\ rMarker = "clean")

Init ==
    /\ goal = "Off" /\ gen = 1 /\ recover = FALSE /\ lid = 1 /\ proof = NoProof /\ act = 1
    /\ actGen = 1 /\ active = 1 /\ pending = 0 /\ upd = "none" /\ updBefore = "Off"
    /\ kept = NoKept /\ nextGen = 2 /\ gRev = 1
    /\ op = "none" /\ opKey = 0 /\ opAck = FALSE /\ opLid = 0
    /\ qUp = TRUE /\ gate = "free" /\ relIntent = FALSE /\ sw = "none" /\ swTo = 0
    /\ hUp = [h \in Hosts |-> TRUE] /\ hRev = [h \in Hosts |-> IF h \in InitInv THEN 1 ELSE 0]
    /\ inv = InitInv /\ cInv = InitInv /\ uInv = InitInv /\ gwInv = InitInv /\ toDetach = {} /\ fmt = 1
    /\ hGoal = "Off" /\ hGen = 1 /\ hFence = 0 /\ hRecover = FALSE /\ hBoot = FALSE
    /\ relGoal = "Off" /\ hSpec = 1 /\ hCand = 0
    /\ sbUp = FALSE /\ gsw = 0 /\ rGw = 0
    /\ gwPid = 0 /\ nextPid = 1 /\ gwRev = 0 /\ gopLive = FALSE /\ relUp = FALSE
    /\ nUp = [h \in Hosts |-> FALSE] /\ nRev = [h \in Hosts |-> 0]
    /\ rPhase = "None" /\ rMarker = "none" /\ rGen = 0 /\ rRev = 0 /\ gop = NoGop
    /\ nSt = [h \in Hosts |-> "None"]
    /\ cut = FALSE
    /\ killedLive = FALSE /\ launchedPending = FALSE /\ stoppedRunning = FALSE
    /\ activatedUnclean = FALSE /\ cleanIdle = TRUE
    /\ cnt = [k \in DOMAIN Budget |-> 0]

-----------------------------------------------------------------------------
\* The Host executor (Quasar.Host)

\* GatewayActualizer.ReconcileOffAsync for an Off with stop fence f. The Host refuses it over
\* another live process (RefuseOffOverLiveProcess); else the process is killed and the spec kept.
OffRefused(f) == gwPid # 0 /\ gwPid # f
HostOff(f) ==
    /\ hGoal' = "Off" /\ hFence' = f
    /\ gwPid' = 0 /\ gopLive' = FALSE /\ gsw' = 0

\* Main loop and Spawn: the Gateway of a spec with goal On is started, also after a crash and
\* after a Host restart. The Registry decides what the start is (InitializeManagedDeployment):
\* a respawn keeps everything, a new generation needs a clean Down, a recovery fences the fleet.
\* A refused start exits with code 3 and is tried again. The bundle is the spec's: after a
\* Gateway swap the candidate's, whose manifest names the candidate revision.
HostSpawnGateway ==
    /\ hUp["gw"] /\ hGoal = "On" /\ gwPid = 0 /\ ManagedOk
    /\ gwPid' = nextPid /\ nextPid' = nextPid + 1 /\ gwRev' = hSpec /\ gopLive' = FALSE
    /\ IF rPhase # "None" /\ hGen = rGen
       THEN /\ rGw' = IF hSpec = rRev THEN 0 ELSE rGw     \* the swap back clears it
            /\ UNCHANGED <<rPhase, rMarker, rGen, rRev, gop, nSt>>
       ELSE /\ rPhase' = "Boot" /\ rMarker' = "none" /\ rGen' = hGen /\ rRev' = hSpec
            /\ rGw' = 0
            /\ gop' = IF hRecover THEN NoGop ELSE gop
            /\ nSt' = [h \in Hosts |->
                        IF h \notin gwInv THEN "None"     \* not in this deployment's spec
                        ELSE IF hRecover THEN (IF nSt[h] = "None" THEN "None" ELSE "Dead")
                        ELSE (IF nSt[h] = "Empty" THEN "None" ELSE nSt[h])]
    /\ cleanIdle' = FALSE
    /\ UNCHANGED <<cat, jrn, qm, hst, relUp, nUp, nRev, cut, cnt,
                   killedLive, launchedPending, stoppedRunning, activatedUnclean>>
    /\ UNCHANGED <<gRev, sw, swTo, hSpec, hCand, sbUp, gsw>>
    /\ fmt' = IF rPhase = "None" THEN (IF Units(hSpec) THEN 2 ELSE 1) ELSE fmt
    /\ UNCHANGED <<inv, cInv, uInv, gwInv, toDetach>>

\* The relay of a spec with goal On is started and respawned like a Gateway (SE-2198 branch).
HostSpawnRelay ==
    /\ Region /\ hUp["rg"] /\ relGoal = "On" /\ ~relUp
    /\ relUp' = TRUE
    /\ UNCHANGED <<cat, jrn, qm, hst, gwPid, nextPid, gwRev, gopLive, nUp, nRev, reg, cut, hist,
                   cnt>>
    /\ UNCHANGED <<sbUp, gsw>>
    /\ UNCHANGED mem

\* ExecutorSession.PollAsync and NodeActualizer: a Wanted slot without a process is spawned
\* from the Host's active bundle. The plan comes from the Gateway, so the Host needs to reach it,
\* and it has slots only for the hosts its specification names, which the Host must have attached.
NodeLaunch(h) ==
    /\ hUp[h] /\ Reach(h) /\ GwApi /\ rPhase \in {"Boot", "Serving"}
    /\ h \in gwInv /\ Attached(h)
    /\ ~nUp[h] /\ nSt[h] \in {"None", "Dead", "Empty"}
    /\ nUp' = [nUp EXCEPT ![h] = TRUE] /\ nRev' = [nRev EXCEPT ![h] = hRev[h]]
    /\ nSt' = [nSt EXCEPT ![h] = "None"]
    /\ UNCHANGED <<cat, jrn, qm, hst, gwPid, nextPid, gwRev, gopLive, relUp,
                   rPhase, rMarker, rGen, rRev, gop, cut, hist, cnt>>
    /\ UNCHANGED <<sbUp, gsw, rGw>>
    /\ UNCHANGED mem

\* GatewayRegistry.RegisterNode with NodeAdmission.Validate: a node of another revision is
\* refused and exits, and so is any node while the cluster drains or is Down (a definitive
\* rejection, ClusterRuntime.IsDefinitiveRejection).
NodeRegister(h) ==
    /\ nUp[h] /\ Reach(h) /\ GwApi /\ nSt[h] \in {"None", "Empty"}
    /\ IF rPhase \in {"Boot", "Serving"} /\ nRev[h] = rRev /\ h \in gwInv
       THEN nSt' = [nSt EXCEPT ![h] = "Active"] /\ UNCHANGED nUp
       ELSE nUp' = [nUp EXCEPT ![h] = FALSE] /\ UNCHANGED nSt
    /\ UNCHANGED <<cat, jrn, qm, hst, gwPid, nextPid, gwRev, gopLive, relUp, nRev,
                   rPhase, rMarker, rGen, rRev, gop, cut, hist, cnt>>
    /\ UNCHANGED <<gRev, sw, swTo, hSpec, hCand, sbUp, gsw, rGw>>
    /\ UNCHANGED mem

\* A node that never registered gives up at its registration deadline when no Gateway answers.
NodeGiveUp(h) ==
    /\ nUp[h] /\ nSt[h] \in {"None", "Empty"} /\ ~(GwApi /\ Reach(h))
    /\ nUp' = [nUp EXCEPT ![h] = FALSE]
    /\ UNCHANGED <<cat, jrn, qm, hst, gwPid, nextPid, gwRev, gopLive, relUp, nRev, reg, cut, hist,
                   cnt>>
    /\ UNCHANGED <<sbUp, gsw>>
    /\ UNCHANGED mem

\* AdvanceManagedReadiness: every slot's node is registered and ready.
ManagedServing ==
    /\ GwApi /\ rPhase = "Boot" /\ \A h \in gwInv : nSt[h] = "Active"
    /\ rPhase' = "Serving"
    /\ UNCHANGED <<cat, jrn, qm, hst, prc, rMarker, rGen, rRev, gop, nSt, cut, hist, cnt>>
    /\ UNCHANGED <<rGw>>
    /\ UNCHANGED mem

\* A Closed node saves its Finals, reports Empty and exits.
NodeDrain(h) ==
    /\ nUp[h] /\ Reach(h) /\ GwApi /\ nSt[h] = "Closed"
    /\ nSt' = [nSt EXCEPT ![h] = "Empty"] /\ nUp' = [nUp EXCEPT ![h] = FALSE]
    /\ UNCHANGED <<cat, jrn, qm, hst, gwPid, nextPid, gwRev, gopLive, relUp, nRev,
                   rPhase, rMarker, rGen, rRev, gop, cut, hist, cnt>>
    /\ UNCHANGED <<sbUp, gsw, rGw>>
    /\ UNCHANGED mem

\* A node process dies; its lease lapses and the Registry declares it Dead.
NodeCrash(h) ==
    /\ nUp[h] /\ Left("ncrash") /\ Use("ncrash")
    /\ nUp' = [nUp EXCEPT ![h] = FALSE]
    /\ nSt' = [nSt EXCEPT ![h] = IF NodeWaited(h) THEN "Dead" ELSE @]
    /\ UNCHANGED <<cat, jrn, qm, hst, gwPid, nextPid, gwRev, gopLive, relUp, nRev,
                   rPhase, rMarker, rGen, rRev, gop, cut, hist>>
    /\ UNCHANGED <<gRev, sw, swTo, hSpec, hCand, sbUp, gsw, rGw>>
    /\ UNCHANGED mem

\* The region host is cut off for longer than the hold: its node is declared Dead while its
\* process runs on (RegionLinkLoss model, SE-2321).
RegionExpire ==
    /\ cut /\ GwApi /\ NodeWaited("rg")
    /\ nSt' = [nSt EXCEPT !["rg"] = "Dead"]
    /\ UNCHANGED <<cat, jrn, qm, hst, prc, rPhase, rMarker, rGen, rRev, gop, cut, hist, cnt>>
    /\ UNCHANGED <<rGw>>
    /\ UNCHANGED mem

\* A node whose row is Dead gets a 409 at its next heartbeat and exits.
NodeFenced(h) ==
    /\ nUp[h] /\ Reach(h) /\ GwApi /\ nSt[h] = "Dead"
    /\ nUp' = [nUp EXCEPT ![h] = FALSE]
    /\ UNCHANGED <<cat, jrn, qm, hst, gwPid, nextPid, gwRev, gopLive, relUp, nRev, reg, cut, hist,
                   cnt>>
    /\ UNCHANGED <<sbUp, gsw>>
    /\ UNCHANGED mem

-----------------------------------------------------------------------------
\* The Gateway

\* POST /admin/v1/shutdown with an idempotency key (AdminShutdown, BeginShutdown). The same
\* key replays the record; a new key on a draining cluster drives its completion again.
GwShutdown(key) ==
    IF gop.key = key THEN UNCHANGED <<reg, gopLive>>
    ELSE IF rPhase \in {"Boot", "Serving"}
    THEN /\ rPhase' = "Draining" /\ gop' = [key |-> key, st |-> "Running"] /\ gopLive' = TRUE
         /\ nSt' = [h \in Hosts |-> IF nSt[h] = "Active" THEN "Closed" ELSE nSt[h]]
         /\ UNCHANGED <<rMarker, rGen, rRev>>
    ELSE IF rPhase = "Draining"
    THEN /\ gop' = [key |-> key, st |-> "Running"] /\ gopLive' = TRUE
         /\ UNCHANGED <<rPhase, rMarker, rGen, rRev, nSt>>
    ELSE /\ gop' = [key |-> key, st |-> "Succeeded"]
         /\ UNCHANGED <<rPhase, rMarker, rGen, rRev, nSt, gopLive>>

\* CompleteShutdown from the wait loop, or CompleteStrandedShutdown from the lease thread after
\* a restart; the second leaves the operation record Running for good.
GwCompleteShutdown ==
    /\ GwApi /\ rPhase = "Draining" /\ \A h \in Hosts : ~NodeWaited(h)
    /\ rPhase' = "Down"
    /\ rMarker' = IF \E h \in Hosts : nSt[h] = "Dead" THEN "dirty" ELSE "clean"
    /\ gop' = IF gop.st = "Running" /\ gopLive THEN [gop EXCEPT !.st = "Succeeded"] ELSE gop
    /\ gopLive' = FALSE /\ hBoot' = FALSE
    /\ UNCHANGED <<cat, jrn, qm, hUp, hRev, hGoal, hGen, hFence, hRecover, relGoal,
                   gwPid, nextPid, gwRev, relUp, nUp, nRev, rGen, rRev, nSt, cut, hist, cnt>>
    /\ UNCHANGED <<gRev, sw, swTo, hSpec, hCand, sbUp, gsw, rGw>>
    /\ UNCHANGED mem

\* The wait loop gives up at grace + 30 s with a node still Closed: the operation fails, the
\* phase stays Draining.
GwShutdownTimeout ==
    /\ GwApi /\ rPhase = "Draining" /\ gop.st = "Running" /\ gopLive
    /\ \E h \in Hosts : nSt[h] = "Closed"
    /\ Left("timeouts") /\ Use("timeouts")
    /\ gop' = [gop EXCEPT !.st = "Failed"] /\ gopLive' = FALSE
    /\ UNCHANGED <<cat, jrn, qm, hst, gwPid, nextPid, gwRev, relUp, nUp, nRev,
                   rPhase, rMarker, rGen, rRev, nSt, cut, hist>>
    /\ UNCHANGED <<sbUp, gsw, rGw>>
    /\ UNCHANGED mem

\* SIGKILL or crash. The Registry flushes every 60 s, so a shutdown accepted inside that window
\* is forgotten (lost = TRUE): operation record gone, phase Serving again.
GatewayKill(lost) ==
    /\ gwPid # 0 /\ Left("kills") /\ Use("kills")
    /\ gwPid' = 0 /\ gopLive' = FALSE /\ gsw' = 0
    /\ IF lost /\ rPhase = "Draining" /\ gop.st = "Running"
       THEN /\ rPhase' = "Serving" /\ gop' = NoGop
            /\ nSt' = [h \in Hosts |-> IF nSt[h] = "Closed" THEN "Active" ELSE nSt[h]]
            /\ UNCHANGED <<rMarker, rGen, rRev>>
       ELSE lost = FALSE /\ UNCHANGED reg
    /\ UNCHANGED <<cat, jrn, qm, hst, nextPid, gwRev, relUp, nUp, nRev, cut, hist>>
    /\ UNCHANGED <<gRev, sw, swTo, hSpec, hCand, sbUp, rGw>>
    /\ UNCHANGED mem

-----------------------------------------------------------------------------
\* Quasar: the reconciler (ClusterReconciler.ReconcileAsync). Every pass needs Quasar up, the
\* lifecycle gate, no half-done activation, and the Gateway host's Host for its status.
Pass == qUp /\ gate = "free" /\ pending = 0 /\ hUp["gw"]

\* A live Gateway of this generation on another bundle than the catalog names, which the
\* Registry admits: a swap ended that Quasar did not record (SE-2420).
Adoptable == gwPid # 0 /\ hGen = gen /\ gwRev # gRev /\ (gwRev = rRev \/ gwRev = rGw)

\* Goal On: EnsureGatewayRunningAsync applies the spec; the Host launches. Waits for a pending
\* shutdown first. Over a live Gateway of another bundle the Host stores the spec, answers
\* "running_spec_mismatch" and leaves the process alone.
RcApplyOn ==
    /\ Pass /\ goal = "On" /\ ~PendingShutdown
    /\ gwPid = 0 \/ hGen = gen
    /\ ~(hGoal = "On" /\ MatchH /\ hRecover = recover)
    /\ HostTakes(gRev)           \* the Host refuses a spec of another bundle (409)
    /\ FixSwapAdopt => ~Adoptable
    /\ hGoal' = "On" /\ hGen' = gen /\ hRecover' = recover /\ hFence' = 0 /\ hSpec' = gRev
    /\ cleanIdle' = FALSE
    /\ UNCHANGED <<cat, jrn, qm, hUp, hRev, hBoot, relGoal, prc, reg, cut, cnt,
                   killedLive, launchedPending, stoppedRunning, activatedUnclean>>
    /\ UNCHANGED <<hCand>>
    /\ UNCHANGED mem

\* Goal On over a Gateway of another generation that serves: "Off was cancelled before
\* shutdown started", the running generation is adopted.
RcAdopt ==
    /\ Pass /\ goal = "On" /\ ~PendingShutdown
    /\ HRun /\ hGen # gen /\ PriorMatch /\ rPhase \in {"Boot", "Serving"}
    /\ gen' = hGen /\ gRev' = hSpec /\ NewLife
    /\ UNCHANGED <<goal, recover, actGen, active, pending, upd, updBefore, nextGen,
                   jrn, qm, hst, prc, reg, cut, hist, cnt>>
    /\ UNCHANGED mem

\* Goal On over a Gateway of another generation that is cleanly Down: its fenced stop, so that
\* the next pass starts the new generation.
RcWarmStop ==
    /\ Pass /\ goal = "On" /\ ~PendingShutdown
    /\ HRun /\ hGoal = "On" /\ hGen # gen /\ PriorMatch
    /\ rPhase = "Down" /\ rMarker = "clean"
    /\ HostOff(gwPid)
    /\ UNCHANGED <<cat, jrn, qm, hUp, hRev, hGen, hRecover, hBoot, relGoal,
                   nextPid, gwRev, relUp, nUp, nRev, reg, cut, hist, cnt>>
    /\ UNCHANGED <<hSpec, hCand, sbUp>>
    /\ UNCHANGED mem

\* Goal On, the Gateway of the wanted generation runs but reports Down: the cluster was shut
\* down outside Quasar (machine shutdown). A clean one after which the Host restarted gets the
\* next generation; anything else waits for the operator ("cluster_down").
RcDownUnderOn ==
    /\ Pass /\ goal = "On" /\ ~PendingShutdown
    /\ HRun /\ hGoal = "On" /\ MatchH /\ rPhase = "Down" /\ rMarker = "clean" /\ hBoot
    /\ gen' = nextGen /\ nextGen' = nextGen + 1 /\ recover' = FALSE /\ NewLife
    /\ gRev' = NewGenRev
    /\ UNCHANGED <<goal, actGen, active, pending, upd, updBefore,
                   jrn, qm, hst, prc, reg, cut, hist, cnt>>
    /\ UNCHANGED mem

\* Goal On: the region relay is turned On once the Gateway answers (EnsureRelaysAsync). An
\* unreachable region host is skipped, the pass goes on.
RcRelayOn ==
    /\ Region /\ Pass /\ goal = "On" /\ ~PendingShutdown
    /\ HRun /\ hGoal = "On" /\ MatchH /\ rPhase # "Down"
    /\ "rg" \in inv /\ hUp["rg"] /\ ~cut /\ relGoal = "Off" /\ hRev["rg"] = active
    /\ relGoal' = "On"
    /\ UNCHANGED <<cat, jrn, qm, hUp, hRev, hGoal, hGen, hFence, hRecover, hBoot, prc, reg, cut,
                   hist, cnt>>
    /\ UNCHANGED <<hSpec, hCand>>
    /\ UNCHANGED mem

\* Goal Off: the relay is turned Off while the Gateway is absent or the cluster is Down.
RcRelayOff ==
    /\ Region /\ Pass /\ goal = "Off"
    /\ gwPid = 0 \/ (hGoal = "On" /\ MatchH /\ rPhase = "Down" /\ rMarker = "clean")
    /\ "rg" \in inv /\ hUp["rg"] /\ ~cut /\ (relGoal = "On" \/ relUp)
    /\ relGoal' = "Off" /\ relUp' = FALSE
    /\ UNCHANGED <<cat, jrn, qm, hUp, hRev, hGoal, hGen, hFence, hRecover, hBoot,
                   gwPid, nextPid, gwRev, gopLive, nUp, nRev, reg, cut, hist, cnt>>
    /\ UNCHANGED <<hSpec, hCand, sbUp, gsw>>
    /\ UNCHANGED mem

\* EnsureRelaysAsync(off) inside a pass: the relay is stopped when its Host answers. Before the
\* evidence (strict) a Host that does not answer holds the pass: the cluster stays Converging with
\* region_relay_stop_pending (SE-2369). Elsewhere it is logged and the pass goes on.
RelayReachable == hUp["rg"] /\ ~cut
RelayOffInPass(strict) ==
    IF Region /\ "rg" \in inv /\ RelayReachable THEN relGoal' = "Off" /\ relUp' = FALSE
    ELSE /\ ~(strict /\ Region /\ "rg" \in inv)
         /\ UNCHANGED <<relGoal, relUp>>

\* Goal Off over a running cluster: the shutdown request is journaled before it is sent
\* (ExecuteGatewayAsync). A failed attempt is tried again under a new key while a node is left.
RcJournalShutdown ==
    /\ Pass /\ goal = "Off" /\ HRun /\ hGoal = "On" /\ MatchH /\ rPhase # "Down"
    /\ \/ opLid # lid
       \/ opLid = lid /\ op = "Failed" /\ \E h \in Hosts : NodeWaited(h)
    /\ op' = "Running" /\ opKey' = opKey + 1 /\ opAck' = FALSE /\ opLid' = lid
    /\ proof' = NoProof
    /\ UNCHANGED <<goal, gen, recover, lid, act, actGen, active, pending, upd, updBefore, kept,
                   nextGen,
                   qm, hst, prc, reg, cut, hist, cnt>>
    /\ UNCHANGED <<gRev>>
    /\ UNCHANGED mem

\* ResumeGatewayAsync, the request not acknowledged yet: it is sent (again) under its key.
\* lostReply: the Gateway handled it and the answer did not arrive.
RcOpDeliver(lostReply) ==
    /\ qUp /\ gate = "free" /\ op = "Running" /\ ~opAck /\ GwApi
    /\ GwShutdown(opKey)
    /\ IF lostReply THEN Left("lost") /\ Use("lost") /\ UNCHANGED jrn
       ELSE /\ opAck' = TRUE /\ UNCHANGED <<opKey, opLid, cnt>>
            /\ op' = IF gop'.st = "Succeeded" THEN "Succeeded" ELSE op
    /\ UNCHANGED <<cat, qm, hst, gwPid, nextPid, gwRev, relUp, nUp, nRev, cut, hist>>
    /\ UNCHANGED <<gRev, sw, swTo, hSpec, hCand, sbUp, gsw, rGw>>
    /\ UNCHANGED mem

\* ResumeGatewayAsync, acknowledged: GET of the operation. A Gateway that forgot it answers 404.
RcOpPoll ==
    /\ qUp /\ gate = "free" /\ op = "Running" /\ opAck /\ GwApi
    /\ IF gop.key # opKey THEN op' = "Failed"
       ELSE gop.st # "Running" /\ op' = gop.st
    /\ UNCHANGED <<cat, opKey, opAck, opLid, qm, hst, prc, reg, cut, hist, cnt>>
    /\ UNCHANGED <<gRev, sw, swTo, hSpec, hCand, sbUp, gsw, rGw>>
    /\ UNCHANGED mem

\* UndeliveredMutationLifetime: a request the Gateway never acknowledged is given up.
RcOpExpire ==
    /\ qUp /\ gate = "free" /\ op = "Running" /\ ~opAck /\ ~GwApi
    /\ op' = "Failed"
    /\ UNCHANGED <<cat, opKey, opAck, opLid, qm, hst, prc, reg, cut, hist, cnt>>
    /\ UNCHANGED mem

\* Goal Off, the Gateway reports a clean Down: the evidence is written before the teardown and
\* the pass keeps the gate for the Host call.
RcRecordProof ==
    /\ Pass /\ goal = "Off" /\ HRun /\ hGoal = "On" /\ MatchH
    /\ rPhase = "Down" /\ rMarker = "clean"
    /\ RelayOffInPass(TRUE)
    /\ proof' = [lid |-> lid, pid |-> gwPid]
    /\ gate' = "teardown"
    /\ UNCHANGED <<goal, gen, recover, lid, act, actGen, active, pending, upd, updBefore, kept,
                   nextGen,
                   jrn, qUp, relIntent, hUp, hRev, hGoal, hGen, hFence, hRecover, hBoot,
                   gwPid, nextPid, gwRev, gopLive, nUp, nRev, reg, cut, hist, cnt>>
    /\ UNCHANGED <<gRev, sw, swTo, hSpec, hCand, sbUp, gsw>>
    /\ UNCHANGED mem

\* CompleteShutdownAsync: the journal's shutdown is settled by the evidence.
Settled == IF op = "Running" THEN "Succeeded" ELSE op
StopDeclared ==
    stoppedRunning' = (stoppedRunning \/ relUp \/ \E h \in Hosts : nUp[h] /\ NodeWaited(h))

\* The fenced stop. The Host confirms it (CompletedStopFence), or the answer is lost and the
\* next pass finds the stopped Gateway with the matching fence.
RcFencedStop(lostReply) ==
    /\ qUp /\ gate = "teardown" /\ hUp["gw"]
    /\ gate' = "free"
    /\ IF OffRefused(proof.pid)
       THEN lostReply = FALSE /\ UNCHANGED <<cat, jrn, hst, prc, hist, cnt>>
       ELSE /\ HostOff(proof.pid)
            /\ killedLive' = (killedLive \/ (gwPid # 0 /\ rPhase # "Down"))
            /\ IF lostReply
               THEN /\ Left("lost") /\ Use("lost")
                    /\ UNCHANGED <<cat, jrn, stoppedRunning, cleanIdle>>
               ELSE /\ op' = Settled /\ StopDeclared /\ cleanIdle' = TRUE
                    /\ UNCHANGED <<goal, gen, recover, lid, proof, act, actGen, active, pending,
                                   upd, updBefore, kept, nextGen, opKey, opAck, opLid, cnt>>
            /\ UNCHANGED <<hUp, hRev, hGen, hRecover, hBoot, relGoal, nextPid, gwRev, relUp, nUp,
                           nRev,
                           launchedPending, activatedUnclean>>
    /\ UNCHANGED <<qUp, relIntent, reg, cut>>
    /\ UNCHANGED <<gRev, sw, swTo, hSpec, hCand, sbUp, rGw>>
    /\ UNCHANGED mem

\* Goal Off, the Gateway is absent, the Host shows the fence of the evidence: clean, done.
RcCompleteStop ==
    /\ Pass /\ goal = "Off" /\ gwPid = 0 /\ hGoal = "Off" /\ MatchH
    /\ ProofValid /\ hFence # 0 /\ hFence = proof.pid
    /\ op = "Running" \/ ~cleanIdle
    /\ RelayOffInPass(FALSE)
    /\ op' = Settled /\ cleanIdle' = TRUE
    /\ stoppedRunning' = (stoppedRunning \/ relUp' \/ \E h \in Hosts : nUp[h] /\ NodeWaited(h))
    /\ UNCHANGED <<goal, gen, recover, lid, proof, act, actGen, active, pending, upd, updBefore,
                   kept, nextGen,
                   opKey, opAck, opLid, qm, hUp, hRev, hGoal, hGen, hFence, hRecover, hBoot,
                   gwPid, nextPid, gwRev, gopLive, nUp, nRev, reg, cut, cnt,
                   killedLive, launchedPending, activatedUnclean>>
    /\ UNCHANGED <<gRev, hSpec, hCand, sbUp, gsw>>
    /\ UNCHANGED mem

\* SE-2368: goal Off, no evidence in the catalog, but the Host still shows the stopped Gateway
\* of the kept evidence: nothing was applied since. The catalog takes that generation, bundle
\* and recovery flag back and the evidence is bound again (ClusterCatalog.RebindKeptStopAsync).
RcRebind ==
    /\ Pass /\ goal = "Off" /\ ~Proven /\ KeptValid
    /\ gen' = kept.gen /\ gRev' = kept.rev /\ recover' = hRecover /\ lid' = lid + 1
    /\ IF kept.pid = 0 THEN act' = lid + 1 /\ proof' = NoProof
       ELSE proof' = [lid |-> lid + 1, pid |-> kept.pid] /\ act' = 0
    /\ UNCHANGED <<goal, actGen, active, pending, upd, updBefore, kept, nextGen,
                   jrn, qm, hst, prc, reg, cut, hist, cnt>>
    /\ UNCHANGED <<sw, swTo, hSpec, hCand, sbUp, gsw, rGw>>
    /\ UNCHANGED mem

\* HaltRespawnAsync: goal Off and the Gateway of the wanted spec does not stay up, with every
\* node stopped. The Host is told Off without a fence; no clean stop is claimed.
RcHaltRespawn ==
    /\ Pass /\ goal = "Off" /\ gwPid = 0 /\ hGoal = "On" /\ MatchH /\ ~ManagedOk
    /\ \A h \in inv : hUp[h] /\ Reach(h) /\ ~nUp[h]
    /\ ~sbUp
    /\ hGoal' = "Off" /\ hFence' = 0
    /\ kept' = NoKept
    /\ UNCHANGED <<goal, gen, recover, lid, proof, act, actGen, active, pending, upd, updBefore,
                   nextGen,
                   jrn, qm, hUp, hRev, hGen, hRecover, hBoot, relGoal, prc, reg, cut, hist, cnt>>
    /\ UNCHANGED <<gRev, hSpec, hCand>>
    /\ UNCHANGED mem

-----------------------------------------------------------------------------
\* The operator

\* ClusterCommandService.CanStartFromHostState
CanStart ==
    /\ hUp["gw"] /\ hGoal = "Off" /\ gwPid = 0 /\ MatchH
    /\ IF hFence = 0 THEN proof = NoProof /\ gen = actGen
       ELSE ProofValid /\ proof.pid = hFence

Idle == qUp /\ gate = "free" /\ pending = 0 /\ upd = "none"

\* cluster.start: SetGoalAsync checks CanStartAsync, SetGoalStateAsync writes goal On and a new
\* start generation, which changes the lifecycle identity.
OpStart ==
    /\ Idle /\ goal = "Off" /\ ~PendingShutdown /\ CanStart
    /\ Left("ops") /\ Use("ops")
    /\ goal' = "On" /\ gen' = nextGen /\ nextGen' = nextGen + 1 /\ recover' = FALSE /\ GoalLife
    /\ gRev' = NewGenRev
    \* A scheduled start of its own newly activated revision also resumes the update's
    \* Serving check. The ordinary start remains possible (including a manual one).
    /\ \/ UNCHANGED <<upd, updBefore>>
       \/ ActValid /\ active > 1 /\ updBefore = "Off" /\ upd' = "Starting" /\ updBefore' = "On"
    /\ UNCHANGED <<actGen, active, pending, jrn, qm, hst, prc, reg, cut, hist>>
    /\ UNCHANGED mem

\* cluster.stop
OpStop ==
    /\ Idle /\ goal = "On"
    /\ Left("ops") /\ Use("ops")
    /\ goal' = "Off" /\ GoalLife
    /\ UNCHANGED <<gen, recover, actGen, active, pending, upd, updBefore, nextGen,
                   jrn, qm, hst, prc, reg, cut, hist>>
    /\ UNCHANGED <<gRev>>
    /\ UNCHANGED mem

\* cluster.recover (RecoverClusterAsync with StopFencedAsync): every Host proves its nodes
\* stopped, the Gateway is stopped with a fence, pending Gateway operations are fenced, and the
\* cluster is started as a recovery start with a new generation.
OpRecover ==
    /\ Idle /\ goal = "Off"
    /\ \A h \in inv : hUp[h] /\ Reach(h) /\ ~nUp[h]
    /\ ~sbUp
    /\ MatchH /\ ("rg" \in inv => relGoal = "Off" /\ ~relUp)
    /\ Left("ops") /\ Use("ops")
    /\ HostOff(gwPid)
    /\ op' = IF op = "Running" THEN "Failed" ELSE op
    /\ goal' = "On" /\ gen' = nextGen /\ nextGen' = nextGen + 1 /\ recover' = TRUE
    /\ lid' = lid + 1 /\ proof' = NoProof /\ act' = 0
    /\ gRev' = NewGenRev
    \* StopFencedAsync forgets the kept stop; RecordRecoveryAsync keeps evidence it drops
    /\ kept' = IF Proven THEN KeptNow ELSE NoKept
    /\ cleanIdle' = FALSE
    /\ UNCHANGED <<actGen, active, pending, upd, updBefore, opKey, opAck, opLid, qm,
                   hUp, hRev, hGen, hRecover, hBoot, relGoal, nextPid, gwRev, relUp, nUp, nRev,
                   reg, cut,
                   killedLive, launchedPending, stoppedRunning, activatedUnclean>>
    /\ UNCHANGED <<sw, swTo, hSpec, hCand, sbUp, rGw>>
    /\ UNCHANGED mem

\* cluster.gateway.recover (RecoverGatewayAsync): the recorded Gateway generation is started
\* again under goal Off, an explicit operator decision on a cluster that is not proven stopped.
OpRecoverGateway ==
    /\ qUp /\ gate = "free" /\ pending = 0 /\ goal = "Off" /\ ~Proven /\ hUp["gw"]
    /\ gwPid = 0 \/ hGen = gen
    /\ hGoal = "Off" /\ HostTakes(gRev)
    /\ Left("ops") /\ Use("ops")
    /\ hGoal' = "On" /\ hGen' = gen /\ hRecover' = recover /\ hFence' = 0 /\ hSpec' = gRev
    /\ kept' = NoKept /\ cleanIdle' = FALSE
    /\ UNCHANGED <<goal, gen, recover, lid, proof, act, actGen, active, pending, upd, updBefore,
                   nextGen,
                   jrn, qm, hUp, hRev, hBoot, relGoal, prc, reg, cut,
                   killedLive, launchedPending, stoppedRunning, activatedUnclean>>
    /\ UNCHANGED <<gRev, hCand>>
    /\ UNCHANGED mem

\* Operator relay start or restart (ClusterRegionService.RunActionAsync, SE-2198 branch): the API
\* reads a snapshot first (RelayStartCheck). SE-2369: the action then takes the lifecycle gate and
\* checks goal On, no pending shutdown and no pending activation on the current record.
RelayStartCheck ==
    /\ Region /\ qUp /\ goal = "On" /\ ~relIntent
    /\ Left("ops") /\ Use("ops")
    /\ relIntent' = TRUE
    /\ UNCHANGED <<cat, jrn, qUp, gate, hst, prc, reg, cut, hist>>
    /\ UNCHANGED <<sw, swTo>>
    /\ UNCHANGED mem

RelayStartApply ==
    /\ Region /\ qUp /\ relIntent
    /\ relIntent' = FALSE
    /\ IF "rg" \in inv /\ hUp["rg"] /\ ~cut /\ hRev["rg"] = active
          /\ goal = "On" /\ ~PendingShutdown /\ gate = "free" /\ pending = 0
       THEN /\ relGoal' = "On"
            /\ launchedPending' = (launchedPending \/ goal = "Off" \/ PendingShutdown)
       ELSE UNCHANGED <<relGoal, launchedPending>>
    /\ UNCHANGED <<cat, jrn, qUp, gate, hUp, hRev, hGoal, hGen, hFence, hRecover, hBoot, prc, reg,
                   cut,
                   killedLive, stoppedRunning, activatedUnclean, cleanIdle, cnt>>
    /\ UNCHANGED <<gRev, sw, swTo, hSpec, hCand, sbUp, gsw, rGw>>
    /\ UNCHANGED mem

-----------------------------------------------------------------------------
\* Update: the cluster is stopped, the next revision activated on every Host, and the cluster
\* started again if it ran before (ClusterUpdateService, ClusterDeploymentService).

\* SE-2631, ClusterHostInventoryService: the staged candidate may add "rg" (enrolled, reachable,
\* the cluster not attached there; the bundle is installed, nothing attached) or remove it
\* (drained: the running Gateway shows its nodes own no partition).
Candidates ==
    {inv}
    \cup (IF Join /\ "rg" \notin inv /\ ~Attached("rg") /\ hUp["rg"] /\ ~cut
          THEN {inv \cup {"rg"}} ELSE {})
    \cup (IF Leave /\ "rg" \in inv /\ GwApi THEN {inv \ {"rg"}} ELSE {})

\* BeginCoreAsync: checkpoint Stopping with goal Off. A goal that was Off keeps its evidence.
UpdBegin ==
    /\ Idle /\ Left("updates") /\ Use("updates")
    /\ \E c \in Candidates : cInv' = c
    /\ uInv' = inv
    /\ UNCHANGED <<inv, gwInv, toDetach, fmt>>
    /\ upd' = "Stopping" /\ updBefore' = goal
    /\ IF goal = "On" THEN goal' = "Off" /\ GoalLife ELSE UNCHANGED <<goal, lid, proof, act, kept>>
    /\ UNCHANGED <<gen, recover, actGen, active, pending, nextGen, jrn, qm, hst, prc, reg,
                   cut, hist>>
    /\ UNCHANGED <<gRev, sw, swTo, hSpec, hCand, sbUp, gsw, rGw>>

\* The dry run and the activation go to the candidate's hosts only (request.Hosts): a removed
\* host is neither previewed nor activated. FixLeftStopped: a host of the active deployment that
\* the candidate drops must also answer and show nothing of the cluster running.
Previewed == IF FixLeftStopped THEN cInv \cup inv ELSE cInv
AllPreview == \A h \in Previewed : hUp[h] /\ Reach(h) /\ HostStopped(h)
\* SE-2370: the Gateway's Host shows the stop the evidence names (HostShowsProvenStop): goal Off,
\* no process, the spec, and the evidence's completed fence (none after an activation)
HostShowsStop == /\ hGoal = "Off" /\ gwPid = 0 /\ MatchH
                 /\ IF hFence = 0 THEN ActValid ELSE ProofValid /\ proof.pid = hFence

\* Stopping: waits for the proof, then the offline dry run on every Host.
UpdStopped ==
    /\ qUp /\ gate = "free" /\ upd = "Stopping" /\ Proven /\ AllPreview /\ HostShowsStop
    /\ upd' = "Activating"
    /\ UNCHANGED <<goal, gen, recover, lid, proof, act, actGen, active, pending, updBefore, kept,
                   nextGen,
                   jrn, qm, hst, prc, reg, cut, hist, cnt>>
    /\ UNCHANGED <<gRev>>
    /\ UNCHANGED mem

\* ActivateCoreAsync: goal Off, no pending shutdown, proven stopped, the Gateway's Host shows that
\* stop, every Host previewed; then the pending hash is recorded. A resumed activation finds its
\* pending hash and goes on.
UpdActivate ==
    /\ qUp /\ gate = "free" /\ upd = "Activating" /\ goal = "Off" /\ ~PendingShutdown
    /\ \/ pending = 0 /\ Proven /\ AllPreview /\ HostShowsStop /\ pending' = active + 1
       \/ pending # 0 /\ UNCHANGED pending
    /\ gate' = "activating"
    /\ UNCHANGED <<goal, gen, recover, lid, proof, act, actGen, active, upd, updBefore, kept,
                   nextGen,
                   jrn, qUp, relIntent, hst, prc, reg, cut, hist, cnt>>
    /\ UNCHANGED <<gRev, sw, swTo>>
    /\ UNCHANGED mem

\* DeploymentActivation.Apply on one Host, under its execution gate: nothing of the cluster
\* runs there (EnsureStopped). The bundle is switched; the Gateway host gets a spec with goal
\* Off and a fresh start generation, the region host a relay spec with goal Off. A staged roll
\* candidate is dropped.
HostActivate(h) ==
    /\ qUp /\ gate = "activating" /\ h \in cInv
    /\ hUp[h] /\ Reach(h) /\ hRev[h] # pending /\ HostStopped(h)
    /\ gwInv' = IF h = "gw" THEN cInv ELSE gwInv
    /\ FixUnits /\ h = "gw" /\ Units(pending) /\ rPhase # "None" => fmt = 2
    /\ UNCHANGED <<inv, cInv, uInv, toDetach, fmt>>
    /\ hRev' = [hRev EXCEPT ![h] = pending]
    /\ IF h = "gw"
       THEN /\ hGoal' = "Off" /\ hGen' = nextGen /\ nextGen' = nextGen + 1
            /\ hFence' = 0 /\ hRecover' = FALSE /\ hSpec' = pending /\ hCand' = 0
            /\ UNCHANGED relGoal
       ELSE relGoal' = "Off" /\ UNCHANGED <<hGoal, hGen, hFence, hRecover, nextGen, hSpec, hCand>>
    /\ activatedUnclean' = (activatedUnclean \/ ~CleanDown)
    /\ UNCHANGED <<goal, gen, recover, lid, proof, act, actGen, active, pending, upd, updBefore,
                   kept,
                   jrn, qm, hUp, hBoot, prc, reg, cut, cnt,
                   killedLive, launchedPending, stoppedRunning, cleanIdle>>
    /\ UNCHANGED <<gRev, sw, swTo, sbUp, gsw, rGw>>

\* UnitConversion.Apply, inside the Gateway host's activation transaction: the converter takes
\* only a cleanly stopped registry, and runs before the new Gateway spec is written. A Host
\* restart between the two replays the activation, which finds the registry converted.
HostConvert ==
    /\ FixUnits /\ qUp /\ gate = "activating" /\ "gw" \in cInv /\ Units(pending) /\ fmt = 1
    /\ rPhase # "None" /\ CleanDown
    /\ hUp["gw"] /\ hRev["gw"] # pending /\ HostStopped("gw")
    /\ fmt' = 2
    /\ UNCHANGED <<inv, cInv, uInv, gwInv, toDetach>>
    /\ UNCHANGED <<cat, jrn, qm, hst, prc, reg, cut, hist, cnt>>

\* The read-only half (PrepareUnitConversionAsync) refuses, for example over a mod the new
\* deployment lacks, before any Host switched: the update is abandoned on the old release. No
\* shutdown is pending by then: the dry run that ends Stopping refuses one (ActivateCoreAsync).
UnitsRefuse ==
    /\ FixUnits /\ qUp /\ gate = "free" /\ upd = "Activating" /\ goal = "Off" /\ pending = 0 /\ fmt = 1
    /\ ~PendingShutdown
    /\ Units(active + 1) /\ rPhase # "None"
    /\ upd' = "none"
    \* RecordUpdateAsync restores goal On with a new start generation (StartNewGeneration)
    /\ IF updBefore = "On"
       THEN goal' = "On" /\ gen' = nextGen /\ nextGen' = nextGen + 1 /\ recover' = FALSE /\ GoalLife
       ELSE UNCHANGED <<goal, gen, recover, nextGen, lid, proof, act, kept>>
    /\ UNCHANGED <<actGen, active, pending, updBefore, gRev, jrn, qm, hst, prc, reg, cut, hist,
                   cnt>>
    /\ UNCHANGED mem

\* An activation pass ends early: a Host did not answer or refused. The pending hash stays.
ActAbort ==
    /\ qUp /\ gate = "activating" /\ Left("lost") /\ Use("lost")
    /\ gate' = "free"
    /\ UNCHANGED <<cat, jrn, qUp, relIntent, hst, prc, reg, cut, hist>>
    /\ UNCHANGED <<sw, swTo>>
    /\ UNCHANGED mem

\* RecordActiveDeploymentAsync once every Host confirmed: the new revision is the active one,
\* and the evidence of the stop is carried over as the activation proof.
ActCommit ==
    /\ qUp /\ gate = "activating" /\ \A h \in cInv : hRev[h] = pending
    /\ inv' = cInv
    \* SE-2631: a stopped cluster's update completes here and detaches the hosts that left
    /\ IF updBefore = "On" THEN UNCHANGED <<uInv, toDetach>>
       ELSE toDetach' = uInv \ cInv /\ uInv' = cInv
    /\ UNCHANGED <<cInv, gwInv, fmt>>
    /\ active' = pending /\ pending' = 0 /\ gen' = hGen /\ actGen' = hGen /\ recover' = FALSE
    /\ gRev' = pending
    /\ lid' = lid + 1 /\ proof' = NoProof /\ act' = IF Proven THEN lid + 1 ELSE 0
    /\ kept' = IF Proven THEN kept ELSE NoKept
    /\ gate' = "free"
    /\ upd' = IF updBefore = "On" THEN "Starting" ELSE "none"
    /\ UNCHANGED <<goal, updBefore, nextGen, jrn, qUp, relIntent, hst, prc, reg, cut, hist,
                   cnt>>
    /\ UNCHANGED <<sw, swTo, hSpec, hCand, sbUp, gsw, rGw>>

\* Checkpoint Starting with goal On and a new start generation.
UpdStart ==
    /\ qUp /\ gate = "free" /\ upd = "Starting" /\ goal = "Off"
    /\ goal' = "On" /\ gen' = nextGen /\ nextGen' = nextGen + 1 /\ recover' = FALSE /\ GoalLife
    /\ UNCHANGED <<actGen, active, pending, upd, updBefore, jrn, qm, hst, prc, reg, cut,
                   hist, cnt>>
    /\ UNCHANGED <<gRev>>
    /\ UNCHANGED mem

\* NotServingAsync: Serving on the new revision and every Host on the activated bundle. Then
\* (SE-2631) DetachLeftHostsAsync for the hosts of Update.Previous the candidate does not have.
UpdDone ==
    /\ qUp /\ gate = "free" /\ upd = "Starting" /\ goal = "On"
    /\ Serving /\ rRev = active /\ \A h \in inv : hUp[h] /\ Reach(h) /\ hRev[h] = active
    /\ toDetach' = uInv \ inv /\ uInv' = inv
    /\ UNCHANGED <<inv, cInv, gwInv, fmt>>
    /\ upd' = "none"
    /\ UNCHANGED <<goal, gen, recover, lid, proof, act, actGen, active, pending, updBefore, kept,
                   nextGen,
                   jrn, qm, hst, prc, reg, cut, hist, cnt>>
    /\ UNCHANGED <<gRev>>

\* SE-2631, DetachLeftHostsAsync: Host route DELETE cluster on a host that left the inventory.
\* The Host refuses unless its Gateway and relay specs are Off and every process of the cluster
\* is verifiably stopped there (DeploymentActivation.Detach). A refused or unanswered detach is
\* only logged and not tried again: the stopped bundle stays attached.
DetachLeft(h) ==
    /\ qUp /\ h \in toDetach
    /\ toDetach' = toDetach \ {h}
    /\ IF /\ hUp[h] /\ Reach(h) /\ HostStopped(h)
          /\ (h = "rg" => relGoal = "Off") /\ (h = "gw" => hGoal = "Off")
       THEN hRev' = [hRev EXCEPT ![h] = 0]
       ELSE UNCHANGED hRev
    /\ UNCHANGED <<cat, jrn, qm, hUp, hGoal, hGen, hFence, hRecover, hBoot, relGoal, hSpec, hCand,
                   prc, reg, cut, hist, cnt>>
    /\ UNCHANGED <<inv, cInv, uInv, gwInv, fmt>>

-----------------------------------------------------------------------------
\* Failures and actions outside the gates

\* Quasar stops or crashes. The gate, a relay action and a Gateway swap in flight are gone;
\* nothing else is: the Host keeps the spec a swap gave it.
QuasarCrash ==
    /\ qUp /\ Left("qcrash") /\ Use("qcrash")
    /\ qUp' = FALSE /\ gate' = "free" /\ relIntent' = FALSE /\ sw' = "none"
    /\ toDetach' = {} /\ UNCHANGED <<inv, cInv, uInv, gwInv, fmt>>
    /\ UNCHANGED <<cat, jrn, hst, prc, reg, cut, hist>>
    /\ UNCHANGED <<swTo>>

QuasarStart ==
    /\ ~qUp /\ qUp' = TRUE
    /\ UNCHANGED <<cat, jrn, gate, relIntent, hst, prc, reg, cut, hist, cnt>>
    /\ UNCHANGED <<sw, swTo>>
    /\ UNCHANGED mem

\* A Host stops (KillMode=process): its Gateway, relay and nodes keep running, unsupervised.
HostCrash(h) ==
    /\ hUp[h] /\ Left("hcrash") /\ Use("hcrash")
    /\ hUp' = [hUp EXCEPT ![h] = FALSE]
    /\ UNCHANGED <<cat, jrn, qm, hRev, hGoal, hGen, hFence, hRecover, hBoot, relGoal, prc, reg,
                   cut, hist>>
    /\ UNCHANGED <<hSpec, hCand>>
    /\ UNCHANGED mem

HostStart(h) ==
    /\ ~hUp[h]
    /\ hUp' = [hUp EXCEPT ![h] = TRUE]
    /\ hBoot' = IF h = "gw" THEN TRUE ELSE hBoot
    /\ UNCHANGED <<cat, jrn, qm, hRev, hGoal, hGen, hFence, hRecover, relGoal, prc, reg, cut, hist,
                   cnt>>
    /\ UNCHANGED <<gRev, sw, swTo, hSpec, hCand, sbUp, gsw, rGw>>
    /\ UNCHANGED mem

\* The region host becomes unreachable, and returns.
Cut ==
    /\ Region /\ ~cut /\ Left("cuts") /\ Use("cuts")
    /\ cut' = TRUE
    /\ UNCHANGED <<cat, jrn, qm, hst, prc, reg, hist>>
    /\ UNCHANGED mem

Heal ==
    /\ cut /\ cut' = FALSE
    /\ UNCHANGED <<cat, jrn, qm, hst, prc, reg, hist, cnt>>
    /\ UNCHANGED mem

\* Quasar.Host stop-clusters at a machine shutdown: a shutdown asked of the Gateway directly.
ManualStopClusters ==
    /\ GwApi /\ hGoal = "On" /\ rPhase \in {"Boot", "Serving"}
    /\ Left("manual") /\ Use("manual")
    /\ rPhase' = "Draining" /\ gopLive' = TRUE /\ gop' = [key |-> 0, st |-> "Running"]
    /\ nSt' = [h \in Hosts |-> IF nSt[h] = "Active" THEN "Closed" ELSE nSt[h]]
    /\ UNCHANGED <<cat, jrn, qm, hst, gwPid, nextPid, gwRev, relUp, nUp, nRev, rMarker, rGen, rRev,
                   cut, hist>>
    /\ UNCHANGED <<gRev, sw, swTo, hSpec, hCand, sbUp, gsw, rGw>>
    /\ UNCHANGED mem

\* "gateway apply" on the Host's command line with the recorded spec and goal On.
ManualHostOn ==
    /\ hUp["gw"] /\ hGoal = "Off" /\ Left("manual") /\ Use("manual")
    /\ hGoal' = "On" /\ hFence' = 0
    /\ cleanIdle' = FALSE
    /\ UNCHANGED <<cat, jrn, qm, hUp, hRev, hGen, hRecover, hBoot, relGoal, prc, reg, cut,
                   killedLive, launchedPending, stoppedRunning, activatedUnclean>>
    /\ UNCHANGED <<hSpec, hCand>>
    /\ UNCHANGED mem

-----------------------------------------------------------------------------
\* Gateway swap (SE-2104): the Gateway of a running cluster moves onto the staged candidate
\* bundle, or back onto the active one, by a quick reconnect. The nodes keep running.
\* ClusterGatewaySwapService.SwapCoreAsync on Quasar, GatewaySwap.cs on the Gateway.

\* The request, under the lifecycle gate: goal On, no update. The candidate is staged on every
\* Host (a swap back stages nothing), then the Gateway host gets the spec on the target bundle.
\* Its Host keeps the old process (running_spec_mismatch) and verifies the new bundle.
SwapBegin(back) ==
    /\ qUp /\ gate = "free" /\ pending = 0 /\ upd = "none" /\ goal = "On" /\ GwApi
    /\ Left("swaps") /\ Use("swaps")
    /\ LET to == IF back THEN active ELSE active + 1 IN
        /\ gRev # to
        /\ IF back THEN hUp["gw"] /\ UNCHANGED hCand
           ELSE (\A h \in inv : hUp[h] /\ Reach(h)) /\ hCand' = to
        /\ hSpec' = to /\ swTo' = to
    /\ hGoal' = "On" /\ hGen' = gen /\ hRecover' = recover /\ hFence' = 0
    /\ gate' = "swap" /\ sw' = "applied"
    /\ UNCHANGED <<cat, jrn, qUp, relIntent, hUp, hRev, hBoot, relGoal, prc, reg, cut, hist>>
    /\ UNCHANGED mem

\* POST /admin/v1/gateway/swap. The Gateway refuses unless the World Authority serves; then
\* Quasar puts the old spec back on the Host and the request fails.
SwapAsk ==
    /\ qUp /\ gate = "swap" /\ sw = "applied"
    /\ IF GwApi /\ rPhase = "Serving" /\ gsw = 0
       THEN gsw' = swTo /\ sw' = "asked" /\ UNCHANGED <<gate, hSpec>>
       ELSE /\ gate' = "free" /\ sw' = "none" /\ UNCHANGED gsw
            /\ hSpec' = IF hUp["gw"] THEN gRev ELSE hSpec
    /\ UNCHANGED <<cat, jrn, qUp, relIntent, swTo, hUp, hRev, hGoal, hGen, hFence, hRecover,
                   hBoot, relGoal, hCand, gwPid, nextPid, gwRev, gopLive, relUp, nUp, nRev, sbUp,
                   reg, cut, hist, cnt>>
    /\ UNCHANGED mem

\* RunGatewaySwap: acknowledged pause, freeze, global save, AuthorizeGatewayRevision, marker, checkpoint, exit 0.
\* The Host then starts the Gateway of its spec at once (HostSpawnGateway).
GwSwapExit ==
    /\ gwPid # 0 /\ gsw # 0
    /\ rGw' = IF gsw # rRev THEN gsw ELSE rGw
    /\ gwPid' = 0 /\ gsw' = 0 /\ gopLive' = FALSE
    /\ UNCHANGED <<cat, jrn, qm, hst, nextPid, gwRev, relUp, nUp, nRev, sbUp,
                   rPhase, rMarker, rGen, rRev, gop, nSt, cut, hist, cnt>>
    /\ UNCHANGED mem

\* The swap fails before the hand-over (the save does not come in the freeze limit): the Gateway
\* thaws and keeps running.
GwSwapFail ==
    /\ gwPid # 0 /\ gsw # 0 /\ Left("lost") /\ Use("lost")
    /\ gsw' = 0
    /\ UNCHANGED <<cat, jrn, qm, hst, gwPid, nextPid, gwRev, gopLive, relUp, nUp, nRev, sbUp, reg,
                   cut, hist>>
    /\ UNCHANGED mem

\* The Gateway of the target bundle serves: RecordGatewaySwapAsync writes the new Gateway spec.
\* That changes the lifecycle identity; valid evidence is carried over.
SwapRecord ==
    /\ qUp /\ gate = "swap" /\ sw = "asked" /\ hUp["gw"]
    /\ gwPid # 0 /\ gwRev = swTo /\ gsw = 0 /\ hSpec = swTo
    /\ gRev' = swTo /\ KeepLife
    /\ gate' = "free" /\ sw' = "none"
    /\ UNCHANGED <<goal, gen, recover, actGen, active, pending, upd, updBefore, nextGen,
                   jrn, qUp, relIntent, swTo, hst, prc, reg, cut, hist, cnt>>
    /\ UNCHANGED mem

\* The Gateway's operation failed, or the target did not serve within StartLimit (120 s): the old
\* spec goes back to the Host, which starts the old bundle again once nothing runs.
SwapGiveUp ==
    /\ qUp /\ gate = "swap" /\ sw = "asked" /\ hUp["gw"]
    /\ ~(gwPid # 0 /\ gwRev = swTo)
    /\ hSpec' = gRev /\ gate' = "free" /\ sw' = "none"
    /\ UNCHANGED <<cat, jrn, qUp, relIntent, swTo, hUp, hRev, hGoal, hGen, hFence, hRecover,
                   hBoot, relGoal, hCand, prc, reg, cut, hist, cnt>>
    /\ UNCHANGED mem

\* The swap operation ends without settling. restore = FALSE: a Host call failed in the wait
\* loop or the request was cancelled, the Host keeps the target spec. restore = TRUE: StartLimit
\* ran out with the target process alive but not yet thawed, and the old spec is put back over
\* it (not with FixSwapAdopt).
SwapLost(restore) ==
    /\ qUp /\ gate = "swap" /\ sw \in {"applied", "asked"}
    /\ Left("lost") /\ Use("lost")
    /\ IF restore
       THEN /\ hUp["gw"] /\ gwPid # 0 /\ gwRev = swTo /\ ~FixSwapAdopt
            /\ hSpec' = gRev
       ELSE UNCHANGED hSpec
    /\ gate' = "free" /\ sw' = "none"
    /\ UNCHANGED <<cat, jrn, qUp, relIntent, swTo, hUp, hRev, hGoal, hGen, hFence, hRecover,
                   hBoot, relGoal, hCand, prc, reg, cut, hist>>
    /\ UNCHANGED mem

\* FixSwapAdopt: a pass that finds the Gateway of this generation on another bundle than the
\* catalog names, admitted by the Registry, records that bundle instead of applying over it.
RcAdoptSwap ==
    /\ FixSwapAdopt /\ Pass /\ Adoptable /\ HostTakes(gwRev)
    /\ gRev' = gwRev /\ hSpec' = gwRev /\ KeepLife
    /\ UNCHANGED <<goal, gen, recover, actGen, active, pending, upd, updBefore, nextGen,
                   jrn, qm, hUp, hRev, hGoal, hGen, hFence, hRecover, hBoot, relGoal, hCand,
                   prc, reg, cut, hist, cnt>>
    /\ UNCHANGED mem

\* FixSwapAdopt: the Gateway of a swapped bundle that the Registry no longer admits (a Gateway
\* that restarted on the deployment's own bundle cleared GatewayRevision) cannot start. The
\* catalog goes back to the active deployment's bundle, which every generation admits.
RcFallback ==
    /\ FixSwapAdopt /\ Pass
    /\ gwPid = 0 /\ hGoal = "On" /\ MatchH /\ hGen = rGen /\ ~ManagedOk /\ gRev # active
    /\ gRev' = active /\ hSpec' = active /\ KeepLife
    /\ UNCHANGED <<goal, gen, recover, actGen, active, pending, upd, updBefore, nextGen,
                   jrn, qm, hUp, hRev, hGoal, hGen, hFence, hRecover, hBoot, relGoal, hCand,
                   prc, reg, cut, hist, cnt>>
    /\ UNCHANGED mem

\* FixSwapAdopt, under goal Off: a swap that ended before the Gateway took it up left the
\* target spec on the Host over the catalog's Gateway. The catalog's spec is put back, which
\* launches nothing. Under goal On RcApplyOn does this already; the code's Off pass answers
\* "gateway_recovery_required".
RcRestoreSpec ==
    /\ FixSwapAdopt /\ Pass /\ goal = "Off"
    /\ gwPid # 0 /\ gwRev = gRev /\ hGen = gen /\ hSpec # gRev /\ HostTakes(gRev)
    /\ hSpec' = gRev
    /\ UNCHANGED <<cat, jrn, qm, hUp, hRev, hGoal, hGen, hFence, hRecover, hBoot, relGoal, hCand,
                   prc, reg, cut, hist, cnt>>
    /\ UNCHANGED mem

-----------------------------------------------------------------------------
\* The standby World Authority (SE-2155): a second World Authority slot whose process parks
\* before it registers and asks the Gateway every 250 ms (ClusterRuntime.WaitAsStandby). Its
\* promotion by a World Authority swap is not modeled.

\* The Host launches the slot like any Wanted slot. Parked, it has no startup deadline.
StandbyLaunch ==
    /\ Standby /\ hUp["gw"] /\ GwApi /\ rPhase \in {"Boot", "Serving"} /\ ~sbUp
    /\ sbUp' = TRUE
    /\ UNCHANGED <<cat, jrn, qm, hst, gwPid, nextPid, gwRev, gopLive, relUp, nUp, nRev, gsw, reg,
                   cut, hist, cnt>>
    /\ UNCHANGED mem

\* GatewayRegistry.StandbyStops: a Gateway that drains or is Down answers Stop, and the standby
\* exits with 0.
StandbyStop ==
    /\ sbUp /\ GwApi /\ rPhase \in {"Draining", "Down"}
    /\ sbUp' = FALSE
    /\ UNCHANGED <<cat, jrn, qm, hst, gwPid, nextPid, gwRev, gopLive, relUp, nUp, nRev, gsw, reg,
                   cut, hist, cnt>>
    /\ UNCHANGED mem

\* FixStandbyGiveUp: with no Gateway answering, the standby ends like a node that never
\* registered. In the code it asks again forever.
StandbyGiveUp ==
    /\ FixStandbyGiveUp /\ sbUp /\ ~GwApi
    /\ sbUp' = FALSE
    /\ UNCHANGED <<cat, jrn, qm, hst, gwPid, nextPid, gwRev, gopLive, relUp, nUp, nRev, gsw, reg,
                   cut, hist, cnt>>
    /\ UNCHANGED mem

-----------------------------------------------------------------------------
Launch == \E h \in Hosts : NodeLaunch(h)
Register == \E h \in Hosts : NodeRegister(h)
Drain == \E h \in Hosts : NodeDrain(h)
Fenced == \E h \in Hosts : NodeFenced(h)
GiveUp == \E h \in Hosts : NodeGiveUp(h)
NodeCrashes == \E h \in Hosts : NodeCrash(h)
Activate == \E h \in Hosts : HostActivate(h)
HostCrashes == \E h \in Hosts : HostCrash(h)
HostStarts == \E h \in Hosts : HostStart(h)
DetachLefts == \E h \in Hosts : DetachLeft(h)
OpDeliver == RcOpDeliver(FALSE)
OpDeliverLost == RcOpDeliver(TRUE)
FencedStop == RcFencedStop(FALSE)
FencedStopLost == RcFencedStop(TRUE)
Kill == \E lost \in BOOLEAN : GatewayKill(lost)
Swap == \E back \in BOOLEAN : SwapBegin(back)
SwapLoses == \E restore \in BOOLEAN : SwapLost(restore)

SystemCore ==
    \/ HostSpawnGateway \/ HostSpawnRelay \/ Launch \/ Register \/ ManagedServing \/ Drain
    \/ RegionExpire \/ Fenced \/ GiveUp \/ GwCompleteShutdown
    \/ RcApplyOn \/ RcAdopt \/ RcWarmStop \/ RcDownUnderOn \/ RcRelayOn \/ RcRelayOff
    \/ RcJournalShutdown \/ OpDeliver \/ RcOpPoll \/ RcRecordProof \/ FencedStop
    \/ RcCompleteStop \/ RcRebind \/ RcHaltRespawn \/ RelayStartApply
    \/ UpdStopped \/ UpdActivate \/ HostConvert \/ Activate \/ ActCommit \/ UpdStart \/ UpdDone \/ DetachLefts
    \/ HostStarts \/ Heal
    \/ SwapAsk \/ GwSwapExit \/ SwapRecord \/ SwapGiveUp
    \/ RcAdoptSwap \/ RcRestoreSpec \/ RcFallback
    \/ StandbyLaunch \/ StandbyStop \/ StandbyGiveUp
System == SystemCore \/ QuasarStart

Environment ==
    \/ OpStart \/ OpStop \/ OpRecover \/ OpRecoverGateway \/ RelayStartCheck \/ UpdBegin
    \/ NodeCrashes \/ GwShutdownTimeout \/ Kill \/ OpDeliverLost \/ FencedStopLost \/ RcOpExpire
    \/ ActAbort \/ UnitsRefuse \/ QuasarCrash \/ HostCrashes \/ Cut \/ ManualStopClusters \/ ManualHostOn
    \/ Swap \/ GwSwapFail \/ SwapLoses

Next == System \/ Environment

Spec == Init /\ [][Next]_vars

\* What the system keeps doing by itself. Failures, the operator and manual actions carry none.
FairSpec ==
    /\ Spec
    /\ WF_vars(HostSpawnGateway) /\ WF_vars(HostSpawnRelay) /\ WF_vars(Launch) /\ WF_vars(Register)
    /\ WF_vars(ManagedServing) /\ WF_vars(Drain) /\ WF_vars(RegionExpire) /\ WF_vars(Fenced)
    /\ WF_vars(GiveUp) /\ WF_vars(GwCompleteShutdown)
    /\ WF_vars(RcApplyOn) /\ WF_vars(RcAdopt) /\ WF_vars(RcWarmStop) /\ WF_vars(RcDownUnderOn)
    /\ WF_vars(RcRelayOn) /\ WF_vars(RcRelayOff) /\ WF_vars(RcJournalShutdown) /\ WF_vars(OpDeliver)
    /\ WF_vars(RcOpPoll) /\ WF_vars(RcRecordProof) /\ WF_vars(FencedStop) /\ WF_vars(RcCompleteStop)
    /\ WF_vars(RcRebind) /\ WF_vars(RcHaltRespawn) /\ WF_vars(RelayStartApply)
    /\ WF_vars(UpdStopped) /\ WF_vars(UpdActivate) /\ WF_vars(HostConvert) /\ WF_vars(Activate) /\ WF_vars(ActCommit)
    /\ WF_vars(UpdStart) /\ WF_vars(UpdDone) /\ WF_vars(DetachLefts)
    /\ WF_vars(QuasarStart) /\ WF_vars(HostStarts) /\ WF_vars(Heal)
    /\ WF_vars(SwapAsk) /\ WF_vars(GwSwapExit) /\ WF_vars(SwapRecord) /\ WF_vars(SwapGiveUp)
    /\ WF_vars(RcAdoptSwap) /\ WF_vars(RcRestoreSpec) /\ WF_vars(RcFallback)
    /\ WF_vars(StandbyLaunch) /\ WF_vars(StandbyStop) /\ WF_vars(StandbyGiveUp)

\* The same without Quasar coming back: what the cluster and its Hosts do alone.
NoQuasarSpec ==
    /\ Init /\ [][SystemCore \/ Environment]_vars
    /\ WF_vars(HostSpawnGateway) /\ WF_vars(HostSpawnRelay) /\ WF_vars(Launch) /\ WF_vars(Register)
    /\ WF_vars(ManagedServing) /\ WF_vars(Drain) /\ WF_vars(RegionExpire) /\ WF_vars(Fenced)
    /\ WF_vars(GiveUp) /\ WF_vars(GwCompleteShutdown) /\ WF_vars(HostStarts) /\ WF_vars(Heal)
    /\ WF_vars(GwSwapExit)
    /\ WF_vars(StandbyLaunch) /\ WF_vars(StandbyStop) /\ WF_vars(StandbyGiveUp)

-----------------------------------------------------------------------------
NodeStates == {"None", "Active", "Closed", "Empty", "Dead"}
TypeOK ==
    /\ goal \in {"On", "Off"} /\ gen \in Nat /\ recover \in BOOLEAN /\ lid \in Nat
    /\ proof \in [lid : Nat, pid : Nat] /\ act \in Nat /\ actGen \in Nat /\ active \in Nat
    /\ fmt \in {1, 2} /\ pending \in Nat /\ upd \in {"none", "Stopping", "Activating", "Starting"}
    /\ gRev \in Nat /\ sw \in {"none", "applied", "asked"} /\ swTo \in Nat
    /\ hSpec \in Nat /\ hCand \in Nat /\ sbUp \in BOOLEAN /\ gsw \in Nat /\ rGw \in Nat
    /\ updBefore \in {"On", "Off"} /\ kept \in [gen : Nat, rev : Nat, pid : Nat] /\ nextGen \in Nat
    /\ op \in {"none", "Running", "Succeeded", "Failed"} /\ opKey \in Nat /\ opAck \in BOOLEAN
    /\ opLid \in Nat /\ qUp \in BOOLEAN /\ gate \in {"free", "teardown", "activating", "swap"}
    /\ relIntent \in BOOLEAN
    /\ hUp \in [Hosts -> BOOLEAN] /\ hRev \in [Hosts -> Nat] /\ hGoal \in {"On", "Off"}
    /\ hGen \in Nat /\ hFence \in Nat /\ hRecover \in BOOLEAN /\ hBoot \in BOOLEAN
    /\ relGoal \in {"On", "Off"}
    /\ gwPid \in Nat /\ nextPid \in Nat /\ gwRev \in Nat /\ gopLive \in BOOLEAN /\ relUp \in BOOLEAN
    /\ nUp \in [Hosts -> BOOLEAN] /\ nRev \in [Hosts -> Nat]
    /\ rPhase \in {"None", "Boot", "Serving", "Draining", "Down"}
    /\ rMarker \in {"none", "clean", "dirty"} /\ rGen \in Nat /\ rRev \in Nat
    /\ gop \in [key : Nat, st : {"none", "Running", "Succeeded", "Failed"}]
    /\ nSt \in [Hosts -> NodeStates] /\ cut \in BOOLEAN
    /\ killedLive \in BOOLEAN /\ launchedPending \in BOOLEAN /\ stoppedRunning \in BOOLEAN
    /\ activatedUnclean \in BOOLEAN /\ cleanIdle \in BOOLEAN
    /\ cnt \in [DOMAIN Budget -> Nat]
    /\ inv \subseteq Hosts /\ cInv \subseteq Hosts /\ uInv \subseteq Hosts /\ gwInv \subseteq Hosts
    /\ toDetach \subseteq Hosts /\ "gw" \in inv \cap cInv \cap gwInv

\* A scheduled start hands the deployment to the same Serving check as a running update.
StartingResumesOn == upd = "Starting" => updBefore = "On"

\* S1. The reconciler never stops the Gateway of a cluster that is not Down.
NoKillOfLiveCluster == ~killedLive

\* S2. Nothing is launched under goal Off or while a shutdown is pending.
NoLaunchWhilePending == ~launchedPending

\* S3. Evidence that matches the lifecycle identity is true: the cluster is cleanly Down (or has
\* never run) and no registered node is alive.
EvidenceTrue == Proven => CleanDown /\ \A h \in Hosts : ~NodeWaited(h)

\* S4. A stop is declared complete only when no process of the cluster runs on any host.
StoppedMeansStopped == ~stoppedRunning

\* S5. A Host switches its deployment only on a cluster that is cleanly Down.
ActivationOnCleanDown == ~activatedUnclean

\* S6. Every node the Registry admitted runs the deployment's revision, and the Gateway runs
\* that bundle or the one a Gateway swap authorized.
OneRevision ==
    /\ gwPid # 0 => gwRev = rRev \/ (rGw # 0 /\ gwRev = rGw)
    /\ \A h \in Hosts : NodeWaited(h) /\ nUp[h] => nRev[h] = rRev

\* S7. Without a manual Host action no node process of another revision than the Gateway
\* host's bundle runs at all: Quasar's own gate, before the Registry's join check.
NoMixedProcesses == \A h \in Hosts : nUp[h] => nRev[h] = hRev["gw"]

\* S8. A cluster that was proven stopped and whose Gateway has not been started since is not
\* sent to recovery by an Off goal: Quasar still has, or can get back, its evidence.
EvidenceKept ==
    cleanIdle /\ goal = "Off" /\ upd = "none" => Proven \/ KeptValid

\* A pending activation that a Host refuses because the Gateway runs again: the reconciler
\* stands back for the pending hash, so nothing stops that Gateway (SE-2370).
Stalled == pending # 0 /\ gwPid # 0

\* S9. No activation is left pending with the Gateway running and no pass at work on it.
NoStalledActivation == ~(Stalled /\ gate = "free" /\ qUp)

\* S10. A generation the Gateway starts names the revision its Host launches the nodes from.
\* Otherwise the Registry refuses every node of that generation (SE-2421).
DeploymentOnHostBundle ==
    gwPid # 0 /\ rPhase \in {"Boot", "Serving"} => rRev = hRev["gw"]

\* The Gateway's release reads the registry it runs on: a units release refuses partitions (it
\* exits with code 3 and the update never serves), and an older one would show an empty world.
ReadableRegistry == gwPid # 0 => (fmt = 2) = Units(gwRev)

\* S11 (SE-2631). A process or a relay wanted On of the cluster is only on a host of the active
\* inventory, or of the inventory the update in flight started from (a removed host until that
\* update is done).
FleetInInventory ==
    \A h \in Hosts : nUp[h] \/ (h = "rg" /\ (relUp \/ relGoal = "On")) => h \in inv \cup uInv

\* S12 (SE-2631). A host joins the fleet only through a committed activation: a node the Registry
\* admitted runs on a host of the active inventory.
AdmittedInInventory == \A h \in Hosts : nUp[h] /\ NodeWaited(h) => h \in inv

\* S13 (SE-2631). A host without the cluster attached (never added, or detached after it left)
\* runs nothing of it and has no relay wanted On.
DetachedIdle ==
    \A h \in Hosts : ~Attached(h) => ~nUp[h] /\ (h = "rg" => ~relUp /\ relGoal = "Off")
                                     /\ (h = "gw" => gwPid = 0)

\* What an operator has to resolve by hand, by design: a dirty Down, and a Gateway that is
\* absent or does not start without evidence of a clean stop (explicit recovery).
NeedsRecovery ==
    \/ rPhase = "Down" /\ rMarker = "dirty"
    \/ gwPid = 0 /\ hGoal = "Off" /\ ~Proven /\ ~KeptValid /\ ~cleanIdle
    \/ gwPid = 0 /\ hGoal = "On" /\ ~ManagedOk
    \/ ~HostTakes(gRev)
    \/ goal = "Off" /\ gwPid # 0 /\ hGen # gen
    \/ gwPid = 0 /\ sbUp /\ ~FixStandbyGiveUp
OutsideDown == goal = "On" /\ gwPid # 0 /\ rPhase = "Down" /\ ~hBoot /\ hGen = gen
Stopped == goal = "Off" /\ gwPid = 0 /\ Proven /\ ~PendingShutdown

\* L1. Goal On converges to Serving.
OnConverges ==
    (goal = "On" /\ upd = "none") ~>
        (Serving \/ goal = "Off" \/ upd # "none" \/ NeedsRecovery \/ OutsideDown)

\* L2. Goal Off converges to a stopped cluster with evidence.
OffConverges ==
    (goal = "Off" /\ upd = "none") ~> (Stopped \/ goal = "On" \/ upd # "none" \/ NeedsRecovery)

\* L3. An update ends: the new revision is active and the goal is what it was before.
\* A stalled activation is left only to a manual Host action that starts the Gateway while it
\* runs (FixedLiveFailures.cfg); Quasar's own steps no longer get there (S9, SE-2370).
UpdateEnds == (upd # "none") ~> (upd = "none" \/ NeedsRecovery \/ OutsideDown \/ Stalled)

\* L4. Non-dependency: with Quasar gone for good, a cluster that is wanted on its Host comes
\* back to Serving after a Gateway or node crash.
ServesWithoutQuasar ==
    (hGoal = "On" /\ rPhase \in {"Boot", "Serving"}) ~>
        ((Serving /\ \A h \in Hosts : nSt[h] = "Active")
            \/ rPhase \in {"Draining", "Down"} \/ hGoal = "Off" \/ ~ManagedOk)

\* L5. A Gateway on another bundle than the catalog names does not stay that way: the swap is
\* recorded, or the Gateway of the recorded bundle runs again (SE-2420).
SwapSettles == (gwPid # 0 /\ gwRev # gRev) ~> (gwPid # 0 /\ gwRev = gRev)

\* L7 (SE-2631). A host that an update removed is detached once the update is done.
LeftDetached ==
    \A h \in Hosts :
        (Attached(h) /\ h \notin inv /\ upd = "none") ~> (~Attached(h) \/ h \in inv)

\* L6. A parked standby does not outlive a cluster whose Gateway is stopped (SE-2422).
StandbyEnds == (sbUp /\ gwPid = 0 /\ hGoal = "Off") ~> (~sbUp \/ hGoal = "On")

=============================================================================
