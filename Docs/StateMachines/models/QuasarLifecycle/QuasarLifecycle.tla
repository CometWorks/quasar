--------------------------- MODULE QuasarLifecycle ---------------------------
(***************************************************************************)
(* One standalone Dedicated Server under Quasar's supervisor: the goal     *)
(* state, the reconcile tick, the server process, the agent connection,    *)
(* the per-server maintenance slot ("gate") and the jobs that take it      *)
(* (world backup, restore), automatic restarts, the operator, and Quasar   *)
(* itself stopping and starting again. See README.md in this folder.       *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets

CONSTANTS
    MaxStarts,          \* process launches (pids are 1..MaxStarts)
    MaxOps,             \* operator actions: goal changes, Kill, Clear error
    MaxQCrashes,        \* Quasar stops or crashes (servers keep running)
    MaxProcCrashes,     \* server process crashes
    MaxDrops,           \* agent connection losses
    MaxAutoRestarts,    \* restarts decided by reconcile (health, uptime, schedule)
    MaxBackups,         \* world backup jobs
    MaxRestores,        \* world restore jobs
    RestartOnCrash,     \* the server definition's RestartOnCrash
    HasSnapshot,        \* the world has a game-made Backup snapshot to archive
    OtherServerRuns     \* another server runs from the shared Dedicated Server and Magnetar installs

VARIABLES
    \* durable (files)
    goal,               \* catalog: "On" / "Off"
    pidFile,            \* supervisor-state.json: pid of the launched process, 0 = none
    world,              \* "ok", or "torn" while a restore has rewritten only part of it
    marker,             \* restore-in-progress marker next to the server (ServerRestoreMarker)
    intent,             \* LaunchingSinceUtc on disk: a launch whose pid is not saved yet (SE-2359)
    \* operating system
    alive,              \* running server processes
    crashed,            \* processes that exited with a non-zero code
    nextPid,
    \* Quasar process
    qUp,
    \* supervisor memory, lost when Quasar stops (ManagedServerState)
    st,                 \* DedicatedServerProcessState; Faulted is folded into Crashed
    proc,               \* state.Process, 0 = null
    stopReq,            \* StopRequested
    restartPending,     \* IsRestartPending
    startInProgress,    \* StartInProgress
    persistDue,         \* the pid of the last launch is not on disk yet
    orphanWait,         \* OrphanWatchUntilUtc: waiting for the agent of a launch without a pid
    relaunch,           \* the exit handler's delayed StartServerAsync is waiting
    queuedRestart,      \* reconcile queued ReconcileAction.Restart, not run yet
    restartRec,         \* LastRestart.Outcome == Pending
    restartOf,          \* the process that restart asked to exit, 0 = none
    restartStage,       \* "stopping": RestartServerAsync is inside its StopServerAsync
    watch,              \* process WatchStopAsync waits on, 0 = none
    delivered,          \* the watch sent save+stop to the current agent connection
    gate,               \* ServerRestoreCoordinator slot and the phase of its job
    \* agent
    conn,               \* process whose agent holds the registry's connection, 0 = none
    stopSent,           \* a StopServer command is queued on that connection
    \* history, never read by an action
    wanted,             \* the goal the operator asked for last
    misdelivered,       \* a stop went to another process than the one being stopped
    updatedWhileUp,     \* a launch-time update ran while another server was up
    \* failure and job budgets used
    ops, qCrashes, procCrashes, drops, autoRestarts, backups, restores

dur == <<goal, pidFile, world, marker>>
os == <<alive, crashed, nextPid>>
sup == <<st, proc, stopReq, restartPending, startInProgress>>
rst == <<relaunch, queuedRestart, restartRec, restartOf, restartStage>>
agt == <<conn, stopSent, delivered, watch>>
hist == <<wanted, misdelivered, updatedWhileUp>>
cnt == <<ops, qCrashes, procCrashes, drops, autoRestarts, backups, restores>>
lw == <<intent, orphanWait>>
vars == <<dur, os, sup, rst, agt, hist, cnt, qUp, gate, persistDue, lw>>

Pids == 1..MaxStarts
States == {"Stopped", "Starting", "Running", "Stopping", "Restarting", "Crashed"}
Gates == {"none", "bkSnap", "bkLive", "bkSave", "bkStopping", "rsClaimed", "rsKeep", "rsWrite"}

\* ---- the interface SE-2324 builds on -------------------------------------
GateFree == gate = "none"
BackupHeld == gate \in {"bkSnap", "bkLive", "bkSave", "bkStopping"}   \* IsBackupInProgress
RestoreHeld == gate \in {"rsClaimed", "rsKeep", "rsWrite"}                      \* IsRestoreInProgress
Jobs == {"start", "stop", "restart", "backup", "restore"}
\* IsProcessActive(state.Process)
Active == proc # 0 /\ proc \in alive
\* DedicatedServerSupervisor.IsServerProcessActive; counts a claimed start (SE-2361)
\* and a process launched before Quasar stopped that may run (SE-2359)
ServerActive ==
    \/ Active \/ startInProgress \/ orphanWait
    \/ st \in {"Starting", "Running", "Restarting", "Stopping"}
\* IsAwaitingRestartExit: the current process is the one a pending restart asked to exit
Awaiting == restartRec /\ restartOf # 0 /\ restartOf = proc
\* ---------------------------------------------------------------------------

Init ==
    /\ goal = "Off" /\ pidFile = 0 /\ world = "ok" /\ marker = FALSE
    /\ alive = {} /\ crashed = {} /\ nextPid = 1
    /\ qUp = TRUE
    /\ st = "Stopped" /\ proc = 0 /\ stopReq = FALSE /\ restartPending = FALSE
    /\ startInProgress = FALSE /\ persistDue = FALSE /\ intent = FALSE /\ orphanWait = FALSE
    /\ relaunch = FALSE /\ queuedRestart = FALSE /\ restartRec = FALSE /\ restartOf = 0
    /\ restartStage = "none" /\ watch = 0 /\ delivered = FALSE /\ gate = "none"
    /\ conn = 0 /\ stopSent = FALSE
    /\ wanted = "Off" /\ misdelivered = FALSE /\ updatedWhileUp = FALSE
    /\ ops = 0 /\ qCrashes = 0 /\ procCrashes = 0 /\ drops = 0
    /\ autoRestarts = 0 /\ backups = 0 /\ restores = 0

\* The locked block of StartServerAsync, entered with state s, IsRestartPending rp and
\* StopRequested sr. Sets st, restartPending, stopReq and startInProgress.
Claim(s, rp, sr) ==
    IF s # "Stopping" /\ ~Active /\ ~startInProgress
    THEN IF GateFree
         THEN /\ startInProgress' = TRUE
              /\ stopReq' = FALSE
              /\ st' = IF rp THEN "Restarting" ELSE "Starting"
              /\ restartPending' = rp
         ELSE \* "Start deferred": nothing is claimed. A deferred relaunch falls back to
              \* Stopped, where reconcile starts it once the slot is free (SE-2355).
              /\ startInProgress' = startInProgress
              /\ stopReq' = sr
              /\ IF s = "Restarting"
                 THEN st' = "Stopped" /\ restartPending' = FALSE
                 ELSE st' = s /\ restartPending' = rp
    ELSE st' = s /\ restartPending' = rp /\ stopReq' = sr /\ UNCHANGED startInProgress

\* The locked block of StopServerAsync. Sets st, stopReq, restartPending, watch, delivered.
Stop ==
    IF st = "Stopping"
    THEN UNCHANGED <<st, stopReq, restartPending, watch, delivered>>
    ELSE /\ stopReq' = TRUE
         /\ restartPending' = FALSE
         /\ IF Active
            THEN st' = "Stopping" /\ watch' = proc /\ delivered' = FALSE
            ELSE /\ st' = IF startInProgress THEN "Stopping" ELSE "Stopped"
                 /\ UNCHANGED <<watch, delivered>>

\* ---- start ----------------------------------------------------------------

\* The end of StartProcessAsync: launch, or give up a start that was cancelled meanwhile.
StartLaunch ==
    /\ qUp /\ startInProgress
    /\ startInProgress' = FALSE
    /\ IF stopReq
       THEN \* "Killing cancelled start", SetStopped
            /\ st' = "Stopped" /\ restartPending' = FALSE
            /\ restartRec' = FALSE /\ restartOf' = 0
            /\ UNCHANGED <<proc, stopReq, os, persistDue, updatedWhileUp, intent>>
       ELSE IF marker \/ nextPid > MaxStarts
       THEN \* SetFaulted: an interrupted restore (checked first), or launch preparation refused
            /\ st' = "Crashed" /\ restartPending' = FALSE
            /\ restartRec' = FALSE /\ restartOf' = 0
            /\ UNCHANGED <<proc, stopReq, os, persistDue, updatedWhileUp, intent>>
       ELSE \* the launch is saved first (LaunchingSinceUtc), then the process starts (SE-2359)
            /\ intent' = TRUE
            /\ alive' = alive \cup {nextPid} /\ nextPid' = nextPid + 1
            /\ proc' = nextPid /\ st' = "Starting"
            /\ restartPending' = FALSE /\ stopReq' = FALSE
            /\ persistDue' = TRUE
            \* ResolveDedicatedServer64PathAsync runs app_update on the shared install, and
            \* EnsureManagedMagnetarInstallAsync swaps in a new Magnetar (DIS-0171), only
            \* while no other server runs from it or is starting (GetServersUsingInstall)
            /\ LET updates == ~OtherServerRuns
               IN updatedWhileUp' = (updatedWhileUp \/ (updates /\ OtherServerRuns))
            /\ UNCHANGED <<crashed, restartRec, restartOf>>
    /\ UNCHANGED <<dur, relaunch, queuedRestart, restartStage, agt, wanted, misdelivered,
                   cnt, qUp, gate, orphanWait>>

\* The hourly and the manual Magnetar check swap a downloaded release into the shared install,
\* seen from this server alone (another one blocks it the same way). Quasar's own view misses
\* the process of a launch it has not adopted after a restart; FindProcessesRunningFrom sees it
\* (DIS-0171). A swap refused is tried again, so it changes nothing here.
MagnetarCheck ==
    /\ qUp
    /\ LET quasarsView == Active \/ startInProgress
           running == alive # {}
       IN /\ ~quasarsView /\ ~running
          /\ updatedWhileUp' = (updatedWhileUp \/ alive # {})
    /\ UNCHANGED <<dur, os, sup, rst, agt, wanted, misdelivered, cnt, qUp, gate, persistDue, lw>>

\* PersistStateSnapshotAsync right after the launch or an adoption; the launch's intent goes
PersistPid ==
    /\ qUp /\ persistDue
    /\ pidFile' = proc /\ persistDue' = FALSE /\ intent' = FALSE
    /\ UNCHANGED <<goal, world, marker, os, sup, rst, agt, hist, cnt, qUp, gate, orphanWait>>

\* ---- agent ----------------------------------------------------------------

\* TryUpsertHello: refused while another connection of this server is live
AgentConnect(p) ==
    /\ qUp /\ p \in alive /\ conn = 0
    /\ conn' = p /\ stopSent' = FALSE /\ delivered' = FALSE
    /\ UNCHANGED <<dur, os, sup, rst, watch, hist, cnt, qUp, gate, persistDue>>
    /\ UNCHANGED lw

\* MarkDisconnected: commands queued on the connection are cancelled with it
AgentDrop ==
    /\ conn # 0 /\ drops < MaxDrops
    /\ drops' = drops + 1
    /\ conn' = 0 /\ stopSent' = FALSE /\ delivered' = FALSE
    /\ UNCHANGED <<dur, os, sup, rst, watch, hist, qUp, gate, persistDue,
                   ops, qCrashes, procCrashes, autoRestarts, backups, restores>>
    /\ UNCHANGED lw

\* WatchStopAsync: save and stop go to the agent FindConnectedAgent returns by name, only when
\* its hello names the process being stopped (SE-2359)
WatchDeliver ==
    /\ qUp /\ watch # 0 /\ watch = proc /\ Active /\ conn = watch /\ ~delivered
    /\ stopSent' = TRUE /\ delivered' = TRUE
    /\ misdelivered' = (misdelivered \/ conn # watch)
    /\ UNCHANGED <<dur, os, sup, rst, conn, watch, wanted, updatedWhileUp, cnt, qUp, gate,
                   persistDue>>
    /\ UNCHANGED lw

\* The agent runs StopServer: the process saves and exits with code 0
AgentStop ==
    /\ conn # 0 /\ stopSent
    /\ alive' = alive \ {conn}
    /\ conn' = 0 /\ stopSent' = FALSE /\ delivered' = FALSE
    /\ UNCHANGED <<dur, crashed, nextPid, sup, rst, watch, hist, cnt, qUp, gate, persistDue>>
    /\ UNCHANGED lw

ProcCrash(p) ==
    /\ p \in alive /\ procCrashes < MaxProcCrashes
    /\ procCrashes' = procCrashes + 1
    /\ alive' = alive \ {p} /\ crashed' = crashed \cup {p}
    /\ IF conn = p
       THEN conn' = 0 /\ stopSent' = FALSE /\ delivered' = FALSE
       ELSE UNCHANGED <<conn, stopSent, delivered>>
    /\ UNCHANGED <<dur, nextPid, sup, rst, watch, hist, qUp, gate, persistDue,
                   ops, qCrashes, drops, autoRestarts, backups, restores>>
    /\ UNCHANGED lw

\* ---- exit handling --------------------------------------------------------

HandleProcessExited ==
    /\ qUp /\ proc # 0 /\ proc \notin alive
    /\ LET restartExit == restartPending /\ st = "Restarting" /\ Awaiting
           startFailed == ~stopReq /\ ~restartExit /\ goal = "On"
                          /\ (st = "Starting" \/ (st = "Restarting" /\ ~Awaiting))
           clean == proc \notin crashed
       IN  /\ proc' = 0
           /\ watch' = IF watch = proc THEN 0 ELSE watch
           /\ IF startInProgress
              THEN \* a start is claimed: the old exit must not touch its state (SE-2361)
                   UNCHANGED <<st, restartPending, relaunch, restartRec, restartOf>>
              ELSE IF ~stopReq /\ restartExit /\ goal = "On"
              THEN /\ st' = "Restarting" /\ restartPending' = TRUE /\ relaunch' = TRUE
                   /\ UNCHANGED <<restartRec, restartOf>>
              ELSE IF ~stopReq /\ goal = "On" /\ RestartOnCrash
              THEN /\ st' = "Restarting" /\ restartPending' = TRUE /\ relaunch' = TRUE
                   /\ restartRec' = TRUE /\ restartOf' = 0
              ELSE /\ st' = IF stopReq \/ (clean /\ ~startFailed) THEN "Stopped" ELSE "Crashed"
                   /\ restartPending' = FALSE
                   /\ UNCHANGED <<relaunch, restartRec, restartOf>>
    /\ UNCHANGED <<dur, os, stopReq, startInProgress, queuedRestart, restartStage,
                   conn, stopSent, delivered, hist, cnt, qUp, gate, persistDue>>
    /\ UNCHANGED lw

\* The exit handler's StartServerAsync after RestartDelaySeconds
Relaunch ==
    /\ qUp /\ relaunch
    /\ relaunch' = FALSE
    /\ IF stopReq \/ st # "Restarting"
       THEN UNCHANGED <<st, restartPending, stopReq, startInProgress>>
       ELSE Claim(st, restartPending, stopReq)
    /\ UNCHANGED <<dur, os, proc, queuedRestart, restartRec, restartOf, restartStage,
                   agt, hist, cnt, qUp, gate, persistDue>>
    /\ UNCHANGED lw

\* ---- reconcile (ReconcileAsync); skipped for a server whose world backup runs ----

Reconciling == qUp /\ ~BackupHeld

RcStoppingDone ==
    /\ Reconciling /\ ~Active /\ ~startInProgress /\ st = "Stopping"
    /\ st' = "Stopped" /\ stopReq' = FALSE /\ restartPending' = FALSE
    /\ UNCHANGED <<dur, os, proc, startInProgress, rst, agt, hist, cnt, qUp, gate, persistDue>>
    /\ UNCHANGED lw

\* Not while a relaunch prepares its launch; RcStop cancels that one (SE-2361)
RcRestartCancelled ==
    /\ Reconciling /\ ~Active /\ goal = "Off" /\ st = "Restarting" /\ ~startInProgress
    /\ st' = "Stopped" /\ stopReq' = FALSE /\ restartPending' = FALSE
    /\ UNCHANGED <<dur, os, proc, startInProgress, rst, agt, hist, cnt, qUp, gate, persistDue>>
    /\ UNCHANGED lw

RcOnline ==
    /\ Reconciling /\ Active /\ st \in {"Starting", "Restarting"} /\ conn = proc /\ ~Awaiting
    /\ st' = "Running" /\ restartRec' = FALSE /\ restartOf' = 0
    /\ UNCHANGED <<dur, os, proc, stopReq, restartPending, startInProgress, relaunch,
                   queuedRestart, restartStage, agt, hist, cnt, qUp, gate, persistDue>>
    /\ UNCHANGED lw

RcStart ==
    /\ Reconciling /\ goal = "On" /\ ~Active /\ st = "Stopped" /\ ~orphanWait
    /\ Claim(st, restartPending, stopReq)
    /\ UNCHANGED <<dur, os, proc, rst, agt, hist, cnt, qUp, gate, persistDue>>
    /\ UNCHANGED lw

\* Stops a process, or cancels a start that is still preparing its launch (SE-2361)
RcStop ==
    /\ Reconciling /\ goal = "Off" /\ (Active \/ startInProgress) /\ st # "Stopping"
    /\ Stop
    /\ UNCHANGED <<dur, os, proc, startInProgress, rst, conn, stopSent, hist, cnt, qUp, gate,
                   persistDue>>
    /\ UNCHANGED lw

\* Unhealthy with AutoRestartOnUnhealthy, MaximumUptime or DailyRestartTimeLocal
RcDecideRestart ==
    /\ Reconciling /\ goal = "On" /\ Active /\ st = "Running"
    /\ ~queuedRestart /\ autoRestarts < MaxAutoRestarts
    /\ autoRestarts' = autoRestarts + 1
    /\ queuedRestart' = TRUE
    /\ UNCHANGED <<dur, os, sup, relaunch, restartRec, restartOf, restartStage, agt, hist,
                   qUp, gate, persistDue, ops, qCrashes, procCrashes, drops, backups, restores>>
    /\ UNCHANGED lw

\* ---- automatic restart (RestartServerAsync) --------------------------------

\* An automatic restart re-reads the goal under the lock and never writes it (SE-2356)
RestartExec ==
    /\ qUp /\ queuedRestart
    /\ queuedRestart' = FALSE
    /\ IF st \in {"Starting", "Stopping", "Restarting"} \/ goal = "Off"
       THEN UNCHANGED <<st, stopReq, restartPending, watch, delivered, restartRec,
                        restartOf, restartStage>>
       ELSE /\ restartRec' = TRUE /\ restartOf' = proc
            /\ Stop
            /\ restartStage' = "stopping"
    /\ UNCHANGED <<dur, os, proc, startInProgress, relaunch, conn, stopSent, hist, cnt, qUp, gate,
                   persistDue>>
    /\ UNCHANGED lw

\* After StopServerAsync returned: the process exited, or StopWaitBeforeReturn passed.
\* A goal set Off during the stop wins.
RestartAfterStop ==
    /\ qUp /\ restartStage = "stopping"
    /\ restartStage' = "none"
    /\ IF ~restartRec \/ goal = "Off"
       THEN UNCHANGED <<st, restartPending, stopReq, startInProgress>>
       ELSE IF proc # 0
       THEN \* old process still there: its exit handler relaunches
            /\ st' = "Restarting" /\ restartPending' = TRUE /\ stopReq' = FALSE
            /\ UNCHANGED startInProgress
       ELSE Claim("Restarting", TRUE, FALSE)
    /\ UNCHANGED <<dur, os, proc, relaunch, queuedRestart, restartRec, restartOf, agt, hist,
                   cnt, qUp, gate, persistDue>>
    /\ UNCHANGED lw

\* ---- operator -------------------------------------------------------------

Op == qUp /\ ops < MaxOps /\ ops' = ops + 1
OpCntRest == <<qCrashes, procCrashes, drops, autoRestarts, backups, restores>>

\* SetGoalStateAsync; its own reconcile pass is the Rc actions
SetGoal(g) ==
    /\ Op /\ g # goal
    /\ goal' = g /\ wanted' = g
    /\ UNCHANGED <<pidFile, world, marker, os, sup, rst, agt, misdelivered, updatedWhileUp,
                   OpCntRest, qUp, gate, persistDue>>
    /\ UNCHANGED lw

\* KillServerAsync, with the exit handling of the killed process
Kill ==
    /\ Op /\ st \in {"Starting", "Restarting", "Stopping"}
    /\ goal' = "Off" /\ wanted' = "Off"
    /\ stopReq' = TRUE /\ restartPending' = FALSE
    /\ restartRec' = FALSE /\ restartOf' = 0
    /\ IF Active
       THEN /\ alive' = alive \ {proc}
            /\ proc' = 0 /\ st' = "Stopped"
            /\ watch' = IF watch = proc THEN 0 ELSE watch
            /\ IF conn = proc
               THEN conn' = 0 /\ stopSent' = FALSE /\ delivered' = FALSE
               ELSE UNCHANGED <<conn, stopSent, delivered>>
       ELSE /\ st' = IF startInProgress THEN "Stopping" ELSE "Stopped"
            /\ UNCHANGED <<alive, proc, agt>>
    /\ UNCHANGED <<pidFile, world, marker, crashed, nextPid, startInProgress, relaunch,
                   queuedRestart, restartStage, misdelivered, updatedWhileUp, OpCntRest,
                   qUp, gate, persistDue>>
    /\ UNCHANGED lw

ClearErrorStatus ==
    /\ Op /\ st = "Crashed" /\ ~Active
    /\ goal' = "Off" /\ wanted' = "Off"
    /\ st' = "Stopped" /\ proc' = 0 /\ stopReq' = FALSE /\ restartPending' = FALSE
    /\ UNCHANGED <<pidFile, world, marker, os, startInProgress, rst, agt, misdelivered,
                   updatedWhileUp, OpCntRest, qUp, gate, persistDue>>
    /\ UNCHANGED lw

\* ---- world backup (WriteWorldBackupFileAsync) -------------------------------

NewBackup == qUp /\ backups < MaxBackups /\ GateFree /\ backups' = backups + 1
BkCntRest == <<ops, qCrashes, procCrashes, drops, autoRestarts, restores>>

\* Full server and world backups share the slot. Stopped servers read the selected save.
\* Active servers can only read a game snapshot.
\* Without a snapshot the slot is claimed and IsServerProcessActive re-checked; an active
\* server fails the job (LiveWorldBackupRefusedException), which is no step here.
BackupLatest ==
    /\ NewBackup
    /\ HasSnapshot \/ ~ServerActive
    /\ gate' = IF ServerActive THEN "bkSnap" ELSE "bkLive"
    /\ UNCHANGED <<dur, os, sup, rst, agt, hist, BkCntRest, qUp, persistDue>>
    /\ UNCHANGED lw

\* StopAndBackUp: the dashboard offers it for a Running server
BackupStopBegin ==
    /\ NewBackup /\ st = "Running"
    /\ gate' = "bkSave"
    /\ UNCHANGED <<dur, os, sup, rst, agt, hist, BkCntRest, qUp, persistDue>>
    /\ UNCHANGED lw

\* SaveWorldAsync answered (or failed: no agent), then goal Off and StopServerAsync
BackupSaved ==
    /\ qUp /\ gate = "bkSave"
    /\ IF Active /\ conn = proc
       THEN /\ goal' = "Off" /\ wanted' = "Off"
            /\ Stop
            /\ gate' = "bkStopping"
       ELSE /\ gate' = "none"
            /\ UNCHANGED <<goal, wanted, st, stopReq, restartPending, watch, delivered>>
    /\ UNCHANGED <<pidFile, world, marker, os, proc, startInProgress, rst, conn, stopSent,
                   misdelivered, updatedWhileUp, cnt, qUp, persistDue>>
    /\ UNCHANGED lw

\* The stop watch ended; "The server has not stopped" releases the slot without an archive
BackupStopWaitDone ==
    /\ qUp /\ gate = "bkStopping" /\ ~Active /\ proc = 0
    /\ gate' = IF ServerActive THEN "none" ELSE "bkLive"
    /\ UNCHANGED <<dur, os, sup, rst, agt, hist, cnt, qUp, persistDue>>
    /\ UNCHANGED lw

\* The 6 minute limit of the stop
BackupStopTimeout ==
    /\ qUp /\ gate = "bkStopping"
    /\ gate' = "none"
    /\ UNCHANGED <<dur, os, sup, rst, agt, hist, cnt, qUp, persistDue>>
    /\ UNCHANGED lw

BackupDone ==
    /\ qUp /\ gate \in {"bkSnap", "bkLive"}
    /\ gate' = "none"
    /\ UNCHANGED <<dur, os, sup, rst, agt, hist, cnt, qUp, persistDue>>
    /\ UNCHANGED lw

\* ---- world restore (TryBeginServerRestore, RestoreWorldEntries) --------------

RestoreClaim ==
    /\ qUp /\ restores < MaxRestores /\ ~ServerActive /\ GateFree
    /\ restores' = restores + 1
    /\ gate' = "rsClaimed"
    /\ UNCHANGED <<dur, os, sup, rst, agt, hist, qUp, persistDue,
                   ops, qCrashes, procCrashes, drops, autoRestarts, backups>>
    /\ UNCHANGED lw

\* The re-check after the slot is held, then files are overwritten in place
RestoreRecheck ==
    /\ qUp /\ gate = "rsClaimed"
    /\ IF ServerActive
       THEN gate' = "none" /\ UNCHANGED <<world, marker>>
       ELSE \/ /\ gate' = "rsWrite" /\ world' = "torn" /\ marker' = TRUE
            \/ /\ ~marker /\ gate' = "rsKeep" /\ marker' = TRUE /\ UNCHANGED world
    /\ UNCHANGED <<goal, pidFile, os, sup, rst, agt, hist, cnt, qUp, persistDue>>
    /\ UNCHANGED lw

RestoreDone ==
    /\ qUp /\ gate \in {"rsKeep", "rsWrite"}
    /\ gate' = "none" /\ world' = (IF gate = "rsKeep" THEN world ELSE "ok") /\ marker' = FALSE
    /\ UNCHANGED <<goal, pidFile, os, sup, rst, agt, hist, cnt, qUp, persistDue>>
    /\ UNCHANGED lw

\* ---- Quasar stops (update, restart, crash) and starts again ------------------

\* Servers are preserved; everything in memory is gone, a running job with it
QuasarCrash ==
    /\ qUp /\ qCrashes < MaxQCrashes
    /\ qCrashes' = qCrashes + 1
    /\ qUp' = FALSE
    /\ st' = "Stopped" /\ proc' = 0 /\ stopReq' = FALSE /\ restartPending' = FALSE
    /\ startInProgress' = FALSE /\ persistDue' = FALSE
    /\ relaunch' = FALSE /\ queuedRestart' = FALSE /\ restartRec' = FALSE /\ restartOf' = 0
    /\ restartStage' = "none" /\ watch' = 0 /\ delivered' = FALSE /\ gate' = "none"
    /\ conn' = 0 /\ stopSent' = FALSE /\ orphanWait' = FALSE
    /\ UNCHANGED <<dur, os, hist, ops, procCrashes, drops, autoRestarts, backups, restores,
                   intent>>

\* RestorePersistedRuntimeState: adopt the process of the saved pid if it still runs
QuasarStart ==
    /\ ~qUp
    /\ qUp' = TRUE
    /\ IF pidFile \in alive
       THEN proc' = pidFile /\ st' = "Running" /\ orphanWait' = FALSE
       ELSE \* a saved launch without a pid: its process may run (SE-2359)
            proc' = 0 /\ st' = "Stopped" /\ orphanWait' = intent
    /\ UNCHANGED <<dur, os, stopReq, restartPending, startInProgress, rst, agt, hist, cnt,
                   gate, persistDue, intent>>

\* Reconcile adopts the process whose agent said hello while it waits (SE-2359)
RcAdopt ==
    /\ Reconciling /\ orphanWait /\ ~Active /\ ~startInProgress /\ conn # 0 /\ conn \in alive
    /\ proc' = conn /\ st' = "Starting" /\ orphanWait' = FALSE /\ persistDue' = TRUE
    /\ UNCHANGED <<dur, os, stopReq, restartPending, startInProgress, rst, agt, hist, cnt, qUp,
                   gate, intent>>

\* The window ends: OrphanWatchSeconds, at least the startup hard limit. Assumption: a process
\* that runs has connected by then (its agent connects at plugin init, before the world loads).
OrphanTimeout ==
    /\ Reconciling /\ orphanWait /\ conn = 0 /\ alive = {}
    /\ orphanWait' = FALSE /\ intent' = FALSE
    /\ UNCHANGED <<dur, os, sup, rst, agt, hist, cnt, qUp, gate, persistDue>>

\* ---------------------------------------------------------------------------

Connect == \E p \in Pids : AgentConnect(p)
Crash == \E p \in Pids : ProcCrash(p)
Goal == \E g \in {"On", "Off"} : SetGoal(g)

Next ==
    \/ StartLaunch \/ PersistPid \/ MagnetarCheck
    \/ Connect \/ AgentDrop \/ WatchDeliver \/ AgentStop \/ Crash
    \/ HandleProcessExited \/ Relaunch
    \/ RcStoppingDone \/ RcRestartCancelled \/ RcOnline \/ RcStart \/ RcStop \/ RcDecideRestart
    \/ RestartExec \/ RestartAfterStop
    \/ Goal \/ Kill \/ ClearErrorStatus
    \/ BackupLatest \/ BackupStopBegin \/ BackupSaved \/ BackupStopWaitDone
    \/ BackupStopTimeout \/ BackupDone
    \/ RestoreClaim \/ RestoreRecheck \/ RestoreDone
    \/ QuasarCrash \/ QuasarStart \/ RcAdopt \/ OrphanTimeout

Spec == Init /\ [][Next]_vars

\* Fair: what Quasar, the agent and a running job keep doing by themselves.
\* Not fair: the operator, new jobs, restart decisions, crashes, connection losses.
FairSpec ==
    /\ Spec
    /\ WF_vars(StartLaunch) /\ WF_vars(PersistPid)
    /\ WF_vars(Connect) /\ WF_vars(WatchDeliver) /\ WF_vars(AgentStop)
    /\ WF_vars(HandleProcessExited) /\ WF_vars(Relaunch)
    /\ WF_vars(RcStoppingDone) /\ WF_vars(RcRestartCancelled) /\ WF_vars(RcOnline)
    /\ WF_vars(RcStart) /\ WF_vars(RcStop)
    /\ WF_vars(RestartExec) /\ WF_vars(RestartAfterStop)
    /\ WF_vars(BackupSaved) /\ WF_vars(BackupStopWaitDone \/ BackupStopTimeout)
    /\ WF_vars(BackupDone) /\ WF_vars(RestoreRecheck) /\ WF_vars(RestoreDone)
    /\ WF_vars(QuasarStart) /\ WF_vars(RcAdopt) /\ WF_vars(OrphanTimeout)

\* ---- properties -----------------------------------------------------------

TypeOK ==
    /\ goal \in {"On", "Off"} /\ wanted \in {"On", "Off"}
    /\ pidFile \in 0..MaxStarts /\ world \in {"ok", "torn"} /\ marker \in BOOLEAN
    /\ alive \subseteq Pids /\ crashed \subseteq Pids /\ nextPid \in 1..(MaxStarts + 1)
    /\ qUp \in BOOLEAN /\ st \in States /\ proc \in 0..MaxStarts
    /\ stopReq \in BOOLEAN /\ restartPending \in BOOLEAN /\ startInProgress \in BOOLEAN
    /\ persistDue \in BOOLEAN /\ intent \in BOOLEAN /\ orphanWait \in BOOLEAN
    /\ relaunch \in BOOLEAN /\ queuedRestart \in BOOLEAN
    /\ restartRec \in BOOLEAN /\ restartOf \in 0..MaxStarts
    /\ restartStage \in {"none", "stopping"}
    /\ watch \in 0..MaxStarts /\ delivered \in BOOLEAN /\ gate \in Gates
    /\ conn \in 0..MaxStarts /\ stopSent \in BOOLEAN
    /\ misdelivered \in BOOLEAN /\ updatedWhileUp \in BOOLEAN
    /\ ops \in 0..MaxOps /\ qCrashes \in 0..MaxQCrashes /\ procCrashes \in 0..MaxProcCrashes
    /\ drops \in 0..MaxDrops /\ autoRestarts \in 0..MaxAutoRestarts
    /\ backups \in 0..MaxBackups /\ restores \in 0..MaxRestores

\* S1. One server never has two processes.
OneProcess == Cardinality(alive) <= 1

\* S2. A stop reaches only the process it was requested for (stop fencing).
StopFenced == ~misdelivered

\* S3. A backup archives the live world folder only while nothing can write it.
BackupReadsQuiet == gate = "bkLive" => (alive = {} /\ ~startInProgress)

\* S4. While a restore rewrites the world, no start is claimed and no process runs.
KeepWorldSafe == gate = "rsKeep" => (world = "ok" /\ marker)
RestoreExclusive == gate \in {"rsKeep", "rsWrite"} => (alive = {} /\ ~startInProgress)

\* S5. No server process runs on a world a restore left half written.
NoRunOnTornWorld == world = "torn" => alive = {}

\* S6. The shared Dedicated Server and Magnetar installs are not updated under a running server.
NoUpdateWhileUp == ~updatedWhileUp

\* S7. The goal on disk is the one the operator asked for last.
GoalKept == goal = wanted

\* S8. A server that waits in Restarting without a process has something that will start it.
RestartHasOwner ==
    (qUp /\ st = "Restarting" /\ proc = 0 /\ goal = "On" /\ GateFree)
        => (startInProgress \/ relaunch \/ restartStage = "stopping")

\* L1. Once failures and operator actions stop, the server reaches its goal: no process
\* for Off; for On a running one, or an error state that waits for the operator.
Converges ==
    /\ <>[](goal = "Off" => alive = {})
    /\ <>[](goal = "On" => ((st = "Running" /\ Active) \/ st = "Crashed"))

\* L2. No job holds the gate forever.
GateReleased == ~GateFree ~> GateFree

=============================================================================
