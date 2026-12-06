---------------------------- MODULE QuasarCluster ----------------------------
(***************************************************************************)
(* The contract between Quasar and a managed cluster: Quasar's cluster     *)
(* reconciler and its durable records (goal, start generation, shutdown    *)
(* journal, clean-Down evidence, activation), the Host executor on each    *)
(* machine (Gateway spec, fenced stop, respawn, node launches, relay), the *)
(* Gateway process with the Registry reduced to its phase and marker, and  *)
(* an optional region host that can be unreachable. See README.md here.    *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets

CONSTANTS
    Region,             \* TRUE: a second host "rg" with a node and a Gateway relay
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
    FixKeepEvidence,    \* SE-2368: Start then Stop before the Host apply keeps the evidence
    FixRelayStop,       \* SE-2369: a stop completes only with the region relays stopped
    FixRelayGate        \* SE-2369: an operator relay start checks goal and journal when it lands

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
    kept,               \* FixKeepEvidence only: generation and fence of the last proven stop
    nextGen,            \* Guid.NewGuid()
    \* Quasar, durable: the operation journal (ClusterOperationStore), newest shutdown request
    op,                 \* "none", "Running", "Succeeded", "Failed"
    opKey,              \* its idempotency key (attempt number)
    opAck,              \* GatewayOperationId is recorded
    opLid,              \* lifecycle id the key was made from
    \* Quasar, memory
    qUp,
    gate,               \* ClusterCatalog lifecycle gate: "free", "teardown", "activating"
    relIntent,          \* an operator relay start passed its goal check and is on its way
    \* Hosts, durable
    hUp,                \* Quasar.Host process, per host
    hRev,               \* active bundle revision, per host
    hGoal, hGen, hFence, hRecover,  \* Gateway spec on the Gateway host (StopFence 0 = none)
    hBoot,              \* the Gateway host's Host started after the last shutdown completed
    relGoal,            \* relay spec goal on the region host
    \* processes
    gwPid,              \* running Gateway process, 0 = none
    nextPid,
    gwRev,              \* bundle the running Gateway was launched from
    gopLive,            \* the Gateway's ShutdownCluster wait loop is alive (memory)
    relUp,              \* relay process
    nUp, nRev,          \* node process per host and the bundle it was launched from
    \* Registry, as flushed (the ClusterPhases model has memory and disk apart)
    rPhase,             \* "None" (never started), "Boot", "Serving", "Draining", "Down"
    rMarker,            \* "none", "clean", "dirty"
    rGen, rRev,         \* ManagedDeployment.StartGeneration and Revision
    gop,                \* AdminOperations: the newest shutdown operation, key and state
    nSt,                \* node row per host: "None", "Active", "Closed", "Empty", "Dead"
    \* network
    cut,                \* the region host is unreachable from Quasar and from the Gateway
    \* history, never read by an action
    killedLive,         \* the reconciler stopped a Gateway whose cluster was not Down
    launchedPending,    \* something was launched under goal Off or a pending shutdown
    stoppedRunning,     \* a stop was declared complete while a process of the cluster ran
    activatedUnclean,   \* a Host activated a deployment over a cluster not cleanly Down
    cleanIdle,          \* proven stopped and no Gateway was started or stopped by hand since
    cnt

cat == <<goal, gen, recover, lid, proof, act, actGen, active, pending, upd, updBefore, kept,
         nextGen>>
jrn == <<op, opKey, opAck, opLid>>
qm == <<qUp, gate, relIntent>>
hst == <<hUp, hRev, hGoal, hGen, hFence, hRecover, hBoot, relGoal>>
prc == <<gwPid, nextPid, gwRev, gopLive, relUp, nUp, nRev>>
reg == <<rPhase, rMarker, rGen, rRev, gop, nSt>>
hist == <<killedLive, launchedPending, stoppedRunning, activatedUnclean, cleanIdle>>
vars == <<cat, jrn, qm, hst, prc, reg, cut, hist, cnt>>

Hosts == IF Region THEN {"gw", "rg"} ELSE {"gw"}
Reach(h) == h = "gw" \/ ~cut
NoProof == [lid |-> 0, pid |-> 0]
NoGop == [key |-> 0, st |-> "none"]
Budget == [ops |-> MaxOps, updates |-> MaxUpdates, qcrash |-> MaxQCrashes,
           hcrash |-> MaxHostCrashes,
           kills |-> MaxKills, ncrash |-> MaxNodeCrashes, cuts |-> MaxCuts, lost |-> MaxLost,
           timeouts |-> MaxTimeouts, manual |-> MaxManual]
Left(k) == cnt[k] < Budget[k]
Use(k) == cnt' = [cnt EXCEPT ![k] = @ + 1]

\* ---- Quasar's evidence ---------------------------------------------------
ProofValid == proof.lid = lid                   \* HasCleanShutdownProof
ActValid == act # 0 /\ act = lid                \* HasActivationProof
Proven == ProofValid \/ ActValid                \* IsProvenStopped
PendingShutdown == op = "Running"               \* HasPendingShutdown
\* ClusterReconciler.MatchesSpec on the Gateway host's status
MatchH == hGen = gen /\ hRev["gw"] = active
\* What the Host still shows of the last proven stop (FixKeepEvidence)
KeptValid == hGoal = "Off" /\ gwPid = 0 /\ kept.gen = hGen /\ kept.pid = hFence
\* A write through ClusterCatalog.UpdateCoreAsync: new identity, evidence gone
NewLife == lid' = lid + 1 /\ proof' = NoProof /\ act' = 0

\* ---- the cluster, reduced (cluster repository, Models/ClusterPhases) -----
ManagedOk == rPhase = "None" \/ (hGen = rGen /\ hRev["gw"] = rRev)
             \/ (hGen # rGen /\ (hRecover \/ (rPhase = "Down" /\ rMarker = "clean")))
GwApi == gwPid # 0
Serving == gwPid # 0 /\ rPhase = "Serving"
NodeWaited(h) == nSt[h] \in {"Active", "Closed"}
HostStopped(h) == ~nUp[h] /\ (h = "gw" => gwPid = 0) /\ (h = "rg" => ~relUp)
CleanDown == rPhase = "None" \/ (rPhase = "Down" /\ rMarker = "clean")

Init ==
    /\ goal = "Off" /\ gen = 1 /\ recover = FALSE /\ lid = 1 /\ proof = NoProof /\ act = 1
    /\ actGen = 1 /\ active = 1 /\ pending = 0 /\ upd = "none" /\ updBefore = "Off"
    /\ kept = [gen |-> 1, pid |-> 0] /\ nextGen = 2
    /\ op = "none" /\ opKey = 0 /\ opAck = FALSE /\ opLid = 0
    /\ qUp = TRUE /\ gate = "free" /\ relIntent = FALSE
    /\ hUp = [h \in Hosts |-> TRUE] /\ hRev = [h \in Hosts |-> 1]
    /\ hGoal = "Off" /\ hGen = 1 /\ hFence = 0 /\ hRecover = FALSE /\ hBoot = FALSE
    /\ relGoal = "Off"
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
    /\ gwPid' = 0 /\ gopLive' = FALSE

\* Main loop and Spawn: the Gateway of a spec with goal On is started, also after a crash and
\* after a Host restart. The Registry decides what the start is (InitializeManagedDeployment):
\* a respawn keeps everything, a new generation needs a clean Down, a recovery fences the fleet.
\* A refused start exits with code 3 and is tried again.
HostSpawnGateway ==
    /\ hUp["gw"] /\ hGoal = "On" /\ gwPid = 0 /\ ManagedOk
    /\ gwPid' = nextPid /\ nextPid' = nextPid + 1 /\ gwRev' = hRev["gw"] /\ gopLive' = FALSE
    /\ IF rPhase # "None" /\ hGen = rGen
       THEN UNCHANGED reg
       ELSE /\ rPhase' = "Boot" /\ rMarker' = "none" /\ rGen' = hGen /\ rRev' = hRev["gw"]
            /\ gop' = IF hRecover THEN NoGop ELSE gop
            /\ nSt' = [h \in Hosts |->
                        IF hRecover THEN (IF nSt[h] = "None" THEN "None" ELSE "Dead")
                        ELSE (IF nSt[h] = "Empty" THEN "None" ELSE nSt[h])]
    /\ cleanIdle' = FALSE
    /\ UNCHANGED <<cat, jrn, qm, hst, relUp, nUp, nRev, cut, cnt,
                   killedLive, launchedPending, stoppedRunning, activatedUnclean>>

\* The relay of a spec with goal On is started and respawned like a Gateway (SE-2198 branch).
HostSpawnRelay ==
    /\ Region /\ hUp["rg"] /\ relGoal = "On" /\ ~relUp
    /\ relUp' = TRUE
    /\ UNCHANGED <<cat, jrn, qm, hst, gwPid, nextPid, gwRev, gopLive, nUp, nRev, reg, cut, hist,
                   cnt>>

\* ExecutorSession.PollAsync and NodeActualizer: a Wanted slot without a process is spawned
\* from the Host's active bundle. The plan comes from the Gateway, so the Host needs to reach it.
NodeLaunch(h) ==
    /\ hUp[h] /\ Reach(h) /\ GwApi /\ rPhase \in {"Boot", "Serving"}
    /\ ~nUp[h] /\ nSt[h] \in {"None", "Dead", "Empty"}
    /\ nUp' = [nUp EXCEPT ![h] = TRUE] /\ nRev' = [nRev EXCEPT ![h] = hRev[h]]
    /\ nSt' = [nSt EXCEPT ![h] = "None"]
    /\ UNCHANGED <<cat, jrn, qm, hst, gwPid, nextPid, gwRev, gopLive, relUp,
                   rPhase, rMarker, rGen, rRev, gop, cut, hist, cnt>>

\* GatewayRegistry.RegisterNode with NodeAdmission.Validate: a node of another revision is
\* refused and exits, and so is any node while the cluster drains or is Down (a definitive
\* rejection, ClusterRuntime.IsDefinitiveRejection).
NodeRegister(h) ==
    /\ nUp[h] /\ Reach(h) /\ GwApi /\ nSt[h] \in {"None", "Empty"}
    /\ IF rPhase \in {"Boot", "Serving"} /\ nRev[h] = rRev
       THEN nSt' = [nSt EXCEPT ![h] = "Active"] /\ UNCHANGED nUp
       ELSE nUp' = [nUp EXCEPT ![h] = FALSE] /\ UNCHANGED nSt
    /\ UNCHANGED <<cat, jrn, qm, hst, gwPid, nextPid, gwRev, gopLive, relUp, nRev,
                   rPhase, rMarker, rGen, rRev, gop, cut, hist, cnt>>

\* A node that never registered gives up at its registration deadline when no Gateway answers.
NodeGiveUp(h) ==
    /\ nUp[h] /\ nSt[h] \in {"None", "Empty"} /\ ~(GwApi /\ Reach(h))
    /\ nUp' = [nUp EXCEPT ![h] = FALSE]
    /\ UNCHANGED <<cat, jrn, qm, hst, gwPid, nextPid, gwRev, gopLive, relUp, nRev, reg, cut, hist,
                   cnt>>

\* AdvanceManagedReadiness: every slot's node is registered and ready.
ManagedServing ==
    /\ GwApi /\ rPhase = "Boot" /\ \A h \in Hosts : nSt[h] = "Active"
    /\ rPhase' = "Serving"
    /\ UNCHANGED <<cat, jrn, qm, hst, prc, rMarker, rGen, rRev, gop, nSt, cut, hist, cnt>>

\* A Closed node saves its Finals, reports Empty and exits.
NodeDrain(h) ==
    /\ nUp[h] /\ Reach(h) /\ GwApi /\ nSt[h] = "Closed"
    /\ nSt' = [nSt EXCEPT ![h] = "Empty"] /\ nUp' = [nUp EXCEPT ![h] = FALSE]
    /\ UNCHANGED <<cat, jrn, qm, hst, gwPid, nextPid, gwRev, gopLive, relUp, nRev,
                   rPhase, rMarker, rGen, rRev, gop, cut, hist, cnt>>

\* A node process dies; its lease lapses and the Registry declares it Dead.
NodeCrash(h) ==
    /\ nUp[h] /\ Left("ncrash") /\ Use("ncrash")
    /\ nUp' = [nUp EXCEPT ![h] = FALSE]
    /\ nSt' = [nSt EXCEPT ![h] = IF NodeWaited(h) THEN "Dead" ELSE @]
    /\ UNCHANGED <<cat, jrn, qm, hst, gwPid, nextPid, gwRev, gopLive, relUp, nRev,
                   rPhase, rMarker, rGen, rRev, gop, cut, hist>>

\* The region host is cut off for longer than the hold: its node is declared Dead while its
\* process runs on (RegionLinkLoss model, SE-2321).
RegionExpire ==
    /\ cut /\ GwApi /\ NodeWaited("rg")
    /\ nSt' = [nSt EXCEPT !["rg"] = "Dead"]
    /\ UNCHANGED <<cat, jrn, qm, hst, prc, rPhase, rMarker, rGen, rRev, gop, cut, hist, cnt>>

\* A node whose row is Dead gets a 409 at its next heartbeat and exits.
NodeFenced(h) ==
    /\ nUp[h] /\ Reach(h) /\ GwApi /\ nSt[h] = "Dead"
    /\ nUp' = [nUp EXCEPT ![h] = FALSE]
    /\ UNCHANGED <<cat, jrn, qm, hst, gwPid, nextPid, gwRev, gopLive, relUp, nRev, reg, cut, hist,
                   cnt>>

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

\* The wait loop gives up at grace + 30 s with a node still Closed: the operation fails, the
\* phase stays Draining.
GwShutdownTimeout ==
    /\ GwApi /\ rPhase = "Draining" /\ gop.st = "Running" /\ gopLive
    /\ \E h \in Hosts : nSt[h] = "Closed"
    /\ Left("timeouts") /\ Use("timeouts")
    /\ gop' = [gop EXCEPT !.st = "Failed"] /\ gopLive' = FALSE
    /\ UNCHANGED <<cat, jrn, qm, hst, gwPid, nextPid, gwRev, relUp, nUp, nRev,
                   rPhase, rMarker, rGen, rRev, nSt, cut, hist>>

\* SIGKILL or crash. The Registry flushes every 60 s, so a shutdown accepted inside that window
\* is forgotten (lost = TRUE): operation record gone, phase Serving again.
GatewayKill(lost) ==
    /\ gwPid # 0 /\ Left("kills") /\ Use("kills")
    /\ gwPid' = 0 /\ gopLive' = FALSE
    /\ IF lost /\ rPhase = "Draining" /\ gop.st = "Running"
       THEN /\ rPhase' = "Serving" /\ gop' = NoGop
            /\ nSt' = [h \in Hosts |-> IF nSt[h] = "Closed" THEN "Active" ELSE nSt[h]]
            /\ UNCHANGED <<rMarker, rGen, rRev>>
       ELSE lost = FALSE /\ UNCHANGED reg
    /\ UNCHANGED <<cat, jrn, qm, hst, nextPid, gwRev, relUp, nUp, nRev, cut, hist>>

-----------------------------------------------------------------------------
\* Quasar: the reconciler (ClusterReconciler.ReconcileAsync). Every pass needs Quasar up, the
\* lifecycle gate, no half-done activation, and the Gateway host's Host for its status.
Pass == qUp /\ gate = "free" /\ pending = 0 /\ hUp["gw"]

\* Goal On: EnsureGatewayRunningAsync applies the spec; the Host launches. Waits for a pending
\* shutdown first.
RcApplyOn ==
    /\ Pass /\ goal = "On" /\ ~PendingShutdown
    /\ gwPid = 0 \/ hGen = gen
    /\ ~(hGoal = "On" /\ hGen = gen /\ hRecover = recover)
    /\ hRev["gw"] = active      \* the Host refuses a spec of another bundle (409)
    /\ hGoal' = "On" /\ hGen' = gen /\ hRecover' = recover /\ hFence' = 0
    /\ cleanIdle' = FALSE
    /\ UNCHANGED <<cat, jrn, qm, hUp, hRev, hBoot, relGoal, prc, reg, cut, cnt,
                   killedLive, launchedPending, stoppedRunning, activatedUnclean>>

\* Goal On over a Gateway of another generation that serves: "Off was cancelled before
\* shutdown started", the running generation is adopted.
RcAdopt ==
    /\ Pass /\ goal = "On" /\ ~PendingShutdown
    /\ gwPid # 0 /\ hGen # gen /\ hRev["gw"] = active /\ rPhase \in {"Boot", "Serving"}
    /\ gen' = hGen /\ NewLife
    /\ UNCHANGED <<goal, recover, actGen, active, pending, upd, updBefore, kept, nextGen,
                   jrn, qm, hst, prc, reg, cut, hist, cnt>>

\* Goal On over a Gateway of another generation that is cleanly Down: its fenced stop, so that
\* the next pass starts the new generation.
RcWarmStop ==
    /\ Pass /\ goal = "On" /\ ~PendingShutdown
    /\ gwPid # 0 /\ hGoal = "On" /\ hGen # gen /\ hRev["gw"] = active
    /\ rPhase = "Down" /\ rMarker = "clean"
    /\ HostOff(gwPid)
    /\ UNCHANGED <<cat, jrn, qm, hUp, hRev, hGen, hRecover, hBoot, relGoal,
                   nextPid, gwRev, relUp, nUp, nRev, reg, cut, hist, cnt>>

\* Goal On, the Gateway of the wanted generation runs but reports Down: the cluster was shut
\* down outside Quasar (machine shutdown). A clean one after which the Host restarted gets the
\* next generation; anything else waits for the operator ("cluster_down").
RcDownUnderOn ==
    /\ Pass /\ goal = "On" /\ ~PendingShutdown
    /\ gwPid # 0 /\ hGoal = "On" /\ MatchH /\ rPhase = "Down" /\ rMarker = "clean" /\ hBoot
    /\ gen' = nextGen /\ nextGen' = nextGen + 1 /\ recover' = FALSE /\ NewLife
    /\ UNCHANGED <<goal, actGen, active, pending, upd, updBefore, kept,
                   jrn, qm, hst, prc, reg, cut, hist, cnt>>

\* Goal On: the region relay is turned On once the Gateway answers (EnsureRelaysAsync). An
\* unreachable region host is skipped, the pass goes on.
RcRelayOn ==
    /\ Region /\ Pass /\ goal = "On" /\ ~PendingShutdown
    /\ gwPid # 0 /\ hGoal = "On" /\ MatchH /\ rPhase # "Down"
    /\ hUp["rg"] /\ ~cut /\ relGoal = "Off" /\ hRev["rg"] = active
    /\ relGoal' = "On"
    /\ UNCHANGED <<cat, jrn, qm, hUp, hRev, hGoal, hGen, hFence, hRecover, hBoot, prc, reg, cut,
                   hist, cnt>>

\* Goal Off: the relay is turned Off while the Gateway is absent or the cluster is Down.
RcRelayOff ==
    /\ Region /\ Pass /\ goal = "Off"
    /\ gwPid = 0 \/ (hGoal = "On" /\ MatchH /\ rPhase = "Down" /\ rMarker = "clean")
    /\ hUp["rg"] /\ ~cut /\ (relGoal = "On" \/ relUp)
    /\ relGoal' = "Off" /\ relUp' = FALSE
    /\ UNCHANGED <<cat, jrn, qm, hUp, hRev, hGoal, hGen, hFence, hRecover, hBoot,
                   gwPid, nextPid, gwRev, gopLive, nUp, nRev, reg, cut, hist, cnt>>

\* EnsureRelaysAsync(off) inside a pass: the relay is stopped when its Host answers. A Host that
\* does not answer is logged and the pass goes on; with FixRelayStop the pass waits for it.
RelayReachable == hUp["rg"] /\ ~cut
RelayOffInPass ==
    IF Region /\ RelayReachable THEN relGoal' = "Off" /\ relUp' = FALSE
    ELSE /\ FixRelayStop /\ Region => relGoal = "Off" /\ ~relUp
         /\ UNCHANGED <<relGoal, relUp>>

\* Goal Off over a running cluster: the shutdown request is journaled before it is sent
\* (ExecuteGatewayAsync). A failed attempt is tried again under a new key while a node is left.
RcJournalShutdown ==
    /\ Pass /\ goal = "Off" /\ gwPid # 0 /\ hGoal = "On" /\ MatchH /\ rPhase # "Down"
    /\ \/ opLid # lid
       \/ opLid = lid /\ op = "Failed" /\ \E h \in Hosts : NodeWaited(h)
    /\ op' = "Running" /\ opKey' = opKey + 1 /\ opAck' = FALSE /\ opLid' = lid
    /\ proof' = NoProof
    /\ UNCHANGED <<goal, gen, recover, lid, act, actGen, active, pending, upd, updBefore, kept,
                   nextGen,
                   qm, hst, prc, reg, cut, hist, cnt>>

\* ResumeGatewayAsync, the request not acknowledged yet: it is sent (again) under its key.
\* lostReply: the Gateway handled it and the answer did not arrive.
RcOpDeliver(lostReply) ==
    /\ qUp /\ gate = "free" /\ op = "Running" /\ ~opAck /\ GwApi
    /\ GwShutdown(opKey)
    /\ IF lostReply THEN Left("lost") /\ Use("lost") /\ UNCHANGED jrn
       ELSE /\ opAck' = TRUE /\ UNCHANGED <<opKey, opLid, cnt>>
            /\ op' = IF gop'.st = "Succeeded" THEN "Succeeded" ELSE op
    /\ UNCHANGED <<cat, qm, hst, gwPid, nextPid, gwRev, relUp, nUp, nRev, cut, hist>>

\* ResumeGatewayAsync, acknowledged: GET of the operation. A Gateway that forgot it answers 404.
RcOpPoll ==
    /\ qUp /\ gate = "free" /\ op = "Running" /\ opAck /\ GwApi
    /\ IF gop.key # opKey THEN op' = "Failed"
       ELSE gop.st # "Running" /\ op' = gop.st
    /\ UNCHANGED <<cat, opKey, opAck, opLid, qm, hst, prc, reg, cut, hist, cnt>>

\* UndeliveredMutationLifetime: a request the Gateway never acknowledged is given up.
RcOpExpire ==
    /\ qUp /\ gate = "free" /\ op = "Running" /\ ~opAck /\ ~GwApi
    /\ op' = "Failed"
    /\ UNCHANGED <<cat, opKey, opAck, opLid, qm, hst, prc, reg, cut, hist, cnt>>

\* Goal Off, the Gateway reports a clean Down: the evidence is written before the teardown and
\* the pass keeps the gate for the Host call.
RcRecordProof ==
    /\ Pass /\ goal = "Off" /\ gwPid # 0 /\ hGoal = "On" /\ MatchH
    /\ rPhase = "Down" /\ rMarker = "clean"
    /\ RelayOffInPass
    /\ proof' = [lid |-> lid, pid |-> gwPid]
    /\ gate' = "teardown"
    /\ UNCHANGED <<goal, gen, recover, lid, act, actGen, active, pending, upd, updBefore, kept,
                   nextGen,
                   jrn, qUp, relIntent, hUp, hRev, hGoal, hGen, hFence, hRecover, hBoot,
                   gwPid, nextPid, gwRev, gopLive, nUp, nRev, reg, cut, hist, cnt>>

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
                    /\ kept' = [gen |-> hGen, pid |-> proof.pid]
                    /\ UNCHANGED <<goal, gen, recover, lid, proof, act, actGen, active, pending,
                                   upd, updBefore, nextGen, opKey, opAck, opLid, cnt>>
            /\ UNCHANGED <<hUp, hRev, hGen, hRecover, hBoot, relGoal, nextPid, gwRev, relUp, nUp,
                           nRev,
                           launchedPending, activatedUnclean>>
    /\ UNCHANGED <<qUp, relIntent, reg, cut>>

\* Goal Off, the Gateway is absent, the Host shows the fence of the evidence: clean, done.
RcCompleteStop ==
    /\ Pass /\ goal = "Off" /\ gwPid = 0 /\ hGoal = "Off" /\ MatchH
    /\ ProofValid /\ hFence # 0 /\ hFence = proof.pid
    /\ op = "Running" \/ ~cleanIdle
    /\ RelayOffInPass
    /\ op' = Settled /\ cleanIdle' = TRUE
    /\ stoppedRunning' = (stoppedRunning \/ relUp' \/ \E h \in Hosts : nUp[h] /\ NodeWaited(h))
    /\ kept' = [gen |-> hGen, pid |-> proof.pid]
    /\ UNCHANGED <<goal, gen, recover, lid, proof, act, actGen, active, pending, upd, updBefore,
                   nextGen,
                   opKey, opAck, opLid, qm, hUp, hRev, hGoal, hGen, hFence, hRecover, hBoot,
                   gwPid, nextPid, gwRev, gopLive, nUp, nRev, reg, cut, cnt,
                   killedLive, launchedPending, activatedUnclean>>

\* FixKeepEvidence: goal Off, no evidence in the catalog, but the Host still shows the stopped
\* Gateway of the last proven stop and nothing was applied since. The evidence is bound again.
RcRebind ==
    /\ FixKeepEvidence /\ Pass /\ goal = "Off" /\ ~Proven /\ KeptValid
    /\ gen' = hGen /\ lid' = lid + 1
    /\ IF kept.pid = 0 THEN act' = lid + 1 /\ proof' = NoProof
       ELSE proof' = [lid |-> lid + 1, pid |-> kept.pid] /\ act' = 0
    /\ UNCHANGED <<goal, recover, actGen, active, pending, upd, updBefore, kept, nextGen,
                   jrn, qm, hst, prc, reg, cut, hist, cnt>>

\* HaltRespawnAsync: goal Off and the Gateway of the wanted spec does not stay up, with every
\* node stopped. The Host is told Off without a fence; no clean stop is claimed.
RcHaltRespawn ==
    /\ Pass /\ goal = "Off" /\ gwPid = 0 /\ hGoal = "On" /\ MatchH /\ ~ManagedOk
    /\ \A h \in Hosts : hUp[h] /\ Reach(h) /\ ~nUp[h]
    /\ hGoal' = "Off" /\ hFence' = 0
    /\ kept' = [gen |-> 0, pid |-> 0]
    /\ UNCHANGED <<goal, gen, recover, lid, proof, act, actGen, active, pending, upd, updBefore,
                   nextGen,
                   jrn, qm, hUp, hRev, hGen, hRecover, hBoot, relGoal, prc, reg, cut, hist, cnt>>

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
    /\ goal' = "On" /\ gen' = nextGen /\ nextGen' = nextGen + 1 /\ recover' = FALSE /\ NewLife
    /\ UNCHANGED <<actGen, active, pending, upd, updBefore, kept, jrn, qm, hst, prc, reg, cut,
                   hist>>

\* cluster.stop
OpStop ==
    /\ Idle /\ goal = "On"
    /\ Left("ops") /\ Use("ops")
    /\ goal' = "Off" /\ NewLife
    /\ UNCHANGED <<gen, recover, actGen, active, pending, upd, updBefore, kept, nextGen,
                   jrn, qm, hst, prc, reg, cut, hist>>

\* cluster.recover (RecoverClusterAsync with StopFencedAsync): every Host proves its nodes
\* stopped, the Gateway is stopped with a fence, pending Gateway operations are fenced, and the
\* cluster is started as a recovery start with a new generation.
OpRecover ==
    /\ Idle /\ goal = "Off"
    /\ \A h \in Hosts : hUp[h] /\ Reach(h) /\ ~nUp[h]
    /\ MatchH /\ (Region => relGoal = "Off" /\ ~relUp)
    /\ Left("ops") /\ Use("ops")
    /\ HostOff(gwPid)
    /\ op' = IF op = "Running" THEN "Failed" ELSE op
    /\ goal' = "On" /\ gen' = nextGen /\ nextGen' = nextGen + 1 /\ recover' = TRUE /\ NewLife
    /\ kept' = [gen |-> 0, pid |-> 0] /\ cleanIdle' = FALSE
    /\ UNCHANGED <<actGen, active, pending, upd, updBefore, opKey, opAck, opLid, qm,
                   hUp, hRev, hGen, hRecover, hBoot, relGoal, nextPid, gwRev, relUp, nUp, nRev,
                   reg, cut,
                   killedLive, launchedPending, stoppedRunning, activatedUnclean>>

\* cluster.gateway.recover (RecoverGatewayAsync): the recorded Gateway generation is started
\* again under goal Off, an explicit operator decision on a cluster that is not proven stopped.
OpRecoverGateway ==
    /\ qUp /\ gate = "free" /\ pending = 0 /\ goal = "Off" /\ ~Proven /\ hUp["gw"]
    /\ gwPid = 0 \/ hGen = gen
    /\ hGoal = "Off" /\ hRev["gw"] = active
    /\ Left("ops") /\ Use("ops")
    /\ hGoal' = "On" /\ hGen' = gen /\ hRecover' = recover /\ hFence' = 0
    /\ kept' = [gen |-> 0, pid |-> 0] /\ cleanIdle' = FALSE
    /\ UNCHANGED <<goal, gen, recover, lid, proof, act, actGen, active, pending, upd, updBefore,
                   nextGen,
                   jrn, qm, hUp, hRev, hBoot, relGoal, prc, reg, cut,
                   killedLive, launchedPending, stoppedRunning, activatedUnclean>>

\* Operator relay start (ClusterRegionService.RunActionAsync, SE-2198 branch): refused unless
\* the goal is On in the snapshot it read. It takes no lifecycle gate, so it lands later.
RelayStartCheck ==
    /\ Region /\ qUp /\ goal = "On" /\ ~relIntent
    /\ Left("ops") /\ Use("ops")
    /\ relIntent' = TRUE
    /\ UNCHANGED <<cat, jrn, qUp, gate, hst, prc, reg, cut, hist>>

RelayStartApply ==
    /\ Region /\ qUp /\ relIntent
    /\ relIntent' = FALSE
    /\ IF hUp["rg"] /\ ~cut /\ hRev["rg"] = active
          /\ (FixRelayGate => goal = "On" /\ ~PendingShutdown /\ gate = "free" /\ pending = 0)
       THEN /\ relGoal' = "On"
            /\ launchedPending' = (launchedPending \/ goal = "Off" \/ PendingShutdown)
       ELSE UNCHANGED <<relGoal, launchedPending>>
    /\ UNCHANGED <<cat, jrn, qUp, gate, hUp, hRev, hGoal, hGen, hFence, hRecover, hBoot, prc, reg,
                   cut,
                   killedLive, stoppedRunning, activatedUnclean, cleanIdle, cnt>>

-----------------------------------------------------------------------------
\* Update: the cluster is stopped, the next revision activated on every Host, and the cluster
\* started again if it ran before (ClusterUpdateService, ClusterDeploymentService).

\* BeginCoreAsync: checkpoint Stopping with goal Off. A goal that was Off keeps its evidence.
UpdBegin ==
    /\ Idle /\ Left("updates") /\ Use("updates")
    /\ upd' = "Stopping" /\ updBefore' = goal
    /\ IF goal = "On" THEN goal' = "Off" /\ NewLife ELSE UNCHANGED <<goal, lid, proof, act>>
    /\ UNCHANGED <<gen, recover, actGen, active, pending, kept, nextGen, jrn, qm, hst, prc, reg,
                   cut, hist>>

AllPreview == \A h \in Hosts : hUp[h] /\ Reach(h) /\ HostStopped(h)

\* Stopping: waits for the proof, then the offline dry run on every Host.
UpdStopped ==
    /\ qUp /\ gate = "free" /\ upd = "Stopping" /\ Proven /\ AllPreview
    /\ upd' = "Activating"
    /\ UNCHANGED <<goal, gen, recover, lid, proof, act, actGen, active, pending, updBefore, kept,
                   nextGen,
                   jrn, qm, hst, prc, reg, cut, hist, cnt>>

\* ActivateCoreAsync: goal Off, no pending shutdown, proven stopped, every Host previewed; then
\* the pending hash is recorded. A resumed activation finds its pending hash and goes on.
UpdActivate ==
    /\ qUp /\ gate = "free" /\ upd = "Activating" /\ goal = "Off" /\ ~PendingShutdown
    /\ \/ pending = 0 /\ Proven /\ AllPreview /\ pending' = active + 1
       \/ pending # 0 /\ UNCHANGED pending
    /\ gate' = "activating"
    /\ UNCHANGED <<goal, gen, recover, lid, proof, act, actGen, active, upd, updBefore, kept,
                   nextGen,
                   jrn, qUp, relIntent, hst, prc, reg, cut, hist, cnt>>

\* DeploymentActivation.Apply on one Host, under its execution gate: nothing of the cluster
\* runs there (EnsureStopped). The bundle is switched; the Gateway host gets a spec with goal
\* Off and a fresh start generation, the region host a relay spec with goal Off.
HostActivate(h) ==
    /\ qUp /\ gate = "activating" /\ hUp[h] /\ Reach(h) /\ hRev[h] # pending /\ HostStopped(h)
    /\ hRev' = [hRev EXCEPT ![h] = pending]
    /\ IF h = "gw"
       THEN /\ hGoal' = "Off" /\ hGen' = nextGen /\ nextGen' = nextGen + 1
            /\ hFence' = 0 /\ hRecover' = FALSE /\ UNCHANGED relGoal
       ELSE relGoal' = "Off" /\ UNCHANGED <<hGoal, hGen, hFence, hRecover, nextGen>>
    /\ activatedUnclean' = (activatedUnclean \/ ~CleanDown)
    /\ UNCHANGED <<goal, gen, recover, lid, proof, act, actGen, active, pending, upd, updBefore,
                   kept,
                   jrn, qm, hUp, hBoot, prc, reg, cut, cnt,
                   killedLive, launchedPending, stoppedRunning, cleanIdle>>

\* An activation pass ends early: a Host did not answer or refused. The pending hash stays.
ActAbort ==
    /\ qUp /\ gate = "activating" /\ Left("lost") /\ Use("lost")
    /\ gate' = "free"
    /\ UNCHANGED <<cat, jrn, qUp, relIntent, hst, prc, reg, cut, hist>>

\* RecordActiveDeploymentAsync once every Host confirmed: the new revision is the active one,
\* and the evidence of the stop is carried over as the activation proof.
ActCommit ==
    /\ qUp /\ gate = "activating" /\ \A h \in Hosts : hRev[h] = pending
    /\ active' = pending /\ pending' = 0 /\ gen' = hGen /\ actGen' = hGen /\ recover' = FALSE
    /\ lid' = lid + 1 /\ proof' = NoProof /\ act' = IF Proven THEN lid + 1 ELSE 0
    /\ kept' = [gen |-> hGen, pid |-> 0]
    /\ gate' = "free"
    /\ upd' = IF updBefore = "On" THEN "Starting" ELSE "none"
    /\ UNCHANGED <<goal, updBefore, nextGen, jrn, qUp, relIntent, hst, prc, reg, cut, hist, cnt>>

\* Checkpoint Starting with goal On and a new start generation.
UpdStart ==
    /\ qUp /\ gate = "free" /\ upd = "Starting" /\ goal = "Off"
    /\ goal' = "On" /\ gen' = nextGen /\ nextGen' = nextGen + 1 /\ recover' = FALSE /\ NewLife
    /\ UNCHANGED <<actGen, active, pending, upd, updBefore, kept, jrn, qm, hst, prc, reg, cut,
                   hist, cnt>>

\* NotServingAsync: Serving on the new revision and every Host on the activated bundle.
UpdDone ==
    /\ qUp /\ gate = "free" /\ upd = "Starting" /\ goal = "On"
    /\ Serving /\ rRev = active /\ \A h \in Hosts : hUp[h] /\ Reach(h) /\ hRev[h] = active
    /\ upd' = "none"
    /\ UNCHANGED <<goal, gen, recover, lid, proof, act, actGen, active, pending, updBefore, kept,
                   nextGen,
                   jrn, qm, hst, prc, reg, cut, hist, cnt>>

-----------------------------------------------------------------------------
\* Failures and actions outside the gates

\* Quasar stops or crashes. The gate and a relay action in flight are gone; nothing else is.
QuasarCrash ==
    /\ qUp /\ Left("qcrash") /\ Use("qcrash")
    /\ qUp' = FALSE /\ gate' = "free" /\ relIntent' = FALSE
    /\ UNCHANGED <<cat, jrn, hst, prc, reg, cut, hist>>

QuasarStart ==
    /\ ~qUp /\ qUp' = TRUE
    /\ UNCHANGED <<cat, jrn, gate, relIntent, hst, prc, reg, cut, hist, cnt>>

\* A Host stops (KillMode=process): its Gateway, relay and nodes keep running, unsupervised.
HostCrash(h) ==
    /\ hUp[h] /\ Left("hcrash") /\ Use("hcrash")
    /\ hUp' = [hUp EXCEPT ![h] = FALSE]
    /\ UNCHANGED <<cat, jrn, qm, hRev, hGoal, hGen, hFence, hRecover, hBoot, relGoal, prc, reg,
                   cut, hist>>

HostStart(h) ==
    /\ ~hUp[h]
    /\ hUp' = [hUp EXCEPT ![h] = TRUE]
    /\ hBoot' = IF h = "gw" THEN TRUE ELSE hBoot
    /\ UNCHANGED <<cat, jrn, qm, hRev, hGoal, hGen, hFence, hRecover, relGoal, prc, reg, cut, hist,
                   cnt>>

\* The region host becomes unreachable, and returns.
Cut ==
    /\ Region /\ ~cut /\ Left("cuts") /\ Use("cuts")
    /\ cut' = TRUE
    /\ UNCHANGED <<cat, jrn, qm, hst, prc, reg, hist>>

Heal ==
    /\ cut /\ cut' = FALSE
    /\ UNCHANGED <<cat, jrn, qm, hst, prc, reg, hist, cnt>>

\* Quasar.Host stop-clusters at a machine shutdown: a shutdown asked of the Gateway directly.
ManualStopClusters ==
    /\ GwApi /\ hGoal = "On" /\ rPhase \in {"Boot", "Serving"}
    /\ Left("manual") /\ Use("manual")
    /\ rPhase' = "Draining" /\ gopLive' = TRUE /\ gop' = [key |-> 0, st |-> "Running"]
    /\ nSt' = [h \in Hosts |-> IF nSt[h] = "Active" THEN "Closed" ELSE nSt[h]]
    /\ UNCHANGED <<cat, jrn, qm, hst, gwPid, nextPid, gwRev, relUp, nUp, nRev, rMarker, rGen, rRev,
                   cut, hist>>

\* "gateway apply" on the Host's command line with the recorded spec and goal On.
ManualHostOn ==
    /\ hUp["gw"] /\ hGoal = "Off" /\ Left("manual") /\ Use("manual")
    /\ hGoal' = "On" /\ hFence' = 0
    /\ cleanIdle' = FALSE
    /\ UNCHANGED <<cat, jrn, qm, hUp, hRev, hGen, hRecover, hBoot, relGoal, prc, reg, cut,
                   killedLive, launchedPending, stoppedRunning, activatedUnclean>>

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
OpDeliver == RcOpDeliver(FALSE)
OpDeliverLost == RcOpDeliver(TRUE)
FencedStop == RcFencedStop(FALSE)
FencedStopLost == RcFencedStop(TRUE)
Kill == \E lost \in BOOLEAN : GatewayKill(lost)

SystemCore ==
    \/ HostSpawnGateway \/ HostSpawnRelay \/ Launch \/ Register \/ ManagedServing \/ Drain
    \/ RegionExpire \/ Fenced \/ GiveUp \/ GwCompleteShutdown
    \/ RcApplyOn \/ RcAdopt \/ RcWarmStop \/ RcDownUnderOn \/ RcRelayOn \/ RcRelayOff
    \/ RcJournalShutdown \/ OpDeliver \/ RcOpPoll \/ RcRecordProof \/ FencedStop
    \/ RcCompleteStop \/ RcRebind \/ RcHaltRespawn \/ RelayStartApply
    \/ UpdStopped \/ UpdActivate \/ Activate \/ ActCommit \/ UpdStart \/ UpdDone
    \/ HostStarts \/ Heal
System == SystemCore \/ QuasarStart

Environment ==
    \/ OpStart \/ OpStop \/ OpRecover \/ OpRecoverGateway \/ RelayStartCheck \/ UpdBegin
    \/ NodeCrashes \/ GwShutdownTimeout \/ Kill \/ OpDeliverLost \/ FencedStopLost \/ RcOpExpire
    \/ ActAbort \/ QuasarCrash \/ HostCrashes \/ Cut \/ ManualStopClusters \/ ManualHostOn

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
    /\ WF_vars(UpdStopped) /\ WF_vars(UpdActivate) /\ WF_vars(Activate) /\ WF_vars(ActCommit)
    /\ WF_vars(UpdStart) /\ WF_vars(UpdDone)
    /\ WF_vars(QuasarStart) /\ WF_vars(HostStarts) /\ WF_vars(Heal)

\* The same without Quasar coming back: what the cluster and its Hosts do alone.
NoQuasarSpec ==
    /\ Init /\ [][SystemCore \/ Environment]_vars
    /\ WF_vars(HostSpawnGateway) /\ WF_vars(HostSpawnRelay) /\ WF_vars(Launch) /\ WF_vars(Register)
    /\ WF_vars(ManagedServing) /\ WF_vars(Drain) /\ WF_vars(RegionExpire) /\ WF_vars(Fenced)
    /\ WF_vars(GiveUp) /\ WF_vars(GwCompleteShutdown) /\ WF_vars(HostStarts) /\ WF_vars(Heal)

-----------------------------------------------------------------------------
NodeStates == {"None", "Active", "Closed", "Empty", "Dead"}
TypeOK ==
    /\ goal \in {"On", "Off"} /\ gen \in Nat /\ recover \in BOOLEAN /\ lid \in Nat
    /\ proof \in [lid : Nat, pid : Nat] /\ act \in Nat /\ actGen \in Nat /\ active \in Nat
    /\ pending \in Nat /\ upd \in {"none", "Stopping", "Activating", "Starting"}
    /\ updBefore \in {"On", "Off"} /\ kept \in [gen : Nat, pid : Nat] /\ nextGen \in Nat
    /\ op \in {"none", "Running", "Succeeded", "Failed"} /\ opKey \in Nat /\ opAck \in BOOLEAN
    /\ opLid \in Nat /\ qUp \in BOOLEAN /\ gate \in {"free", "teardown", "activating"}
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

\* S6. Every node the Registry admitted runs the revision of the Registry and of the Gateway.
OneRevision ==
    /\ gwPid # 0 => gwRev = rRev
    /\ \A h \in Hosts : NodeWaited(h) /\ nUp[h] => nRev[h] = rRev

\* S7. Without a manual Host action no node process of another revision than the Gateway
\* host's bundle runs at all: Quasar's own gate, before the Registry's join check.
NoMixedProcesses == \A h \in Hosts : nUp[h] => nRev[h] = hRev["gw"]

\* S8. A cluster that was proven stopped and whose Gateway has not been started since is not
\* sent to recovery by an Off goal: Quasar still has, or can get back, its evidence.
EvidenceKept ==
    cleanIdle /\ goal = "Off" /\ upd = "none" => Proven \/ (FixKeepEvidence /\ KeptValid)

\* A pending activation that a Host refuses because the Gateway runs again: the reconciler
\* stands back for the pending hash, so nothing stops that Gateway (SE-2370).
Stalled == pending # 0 /\ gwPid # 0

\* S9. No activation is left pending with the Gateway running and no pass at work on it.
NoStalledActivation == ~(Stalled /\ gate = "free" /\ qUp)

\* What an operator has to resolve by hand, by design: a dirty Down, and a Gateway that is
\* absent or does not start without evidence of a clean stop (explicit recovery).
NeedsRecovery ==
    \/ rPhase = "Down" /\ rMarker = "dirty"
    \/ gwPid = 0 /\ hGoal = "Off" /\ ~Proven /\ ~(FixKeepEvidence /\ KeptValid) /\ ~cleanIdle
    \/ gwPid = 0 /\ hGoal = "On" /\ ~ManagedOk
    \/ hRev["gw"] # active
    \/ goal = "Off" /\ gwPid # 0 /\ hGen # gen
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
UpdateEnds == (upd # "none") ~> (upd = "none" \/ NeedsRecovery \/ OutsideDown \/ Stalled)

\* L4. Non-dependency: with Quasar gone for good, a cluster that is wanted on its Host comes
\* back to Serving after a Gateway or node crash.
ServesWithoutQuasar ==
    (hGoal = "On" /\ rPhase \in {"Boot", "Serving"}) ~>
        ((Serving /\ \A h \in Hosts : nSt[h] = "Active")
            \/ rPhase \in {"Draining", "Down"} \/ hGoal = "Off" \/ ~ManagedOk)

=============================================================================
