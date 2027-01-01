------------------------- MODULE PluginConfigEdits -------------------------
(***************************************************************************)
(* Plugin settings edited in Quasar while a standalone server is stopped,  *)
(* and applied by the agent after the next start: one option of one        *)
(* plugin, the pending edit on disk, the connection and its losses, the    *)
(* agent's queue on the game thread, and changes made by others. See       *)
(* README.md in this folder.                                               *)
(***************************************************************************)
EXTENDS Naturals, Sequences, FiniteSets

CONSTANTS
    MaxRuns,        \* server starts
    MaxEdits,       \* edits saved in Quasar while stopped
    MaxChanges,     \* changes made by others: by hand while stopped, in game while running
    MaxDrops,       \* connection losses
    MaxQCrashes,    \* Quasar stops or crashes
    RememberRun,    \* Quasar saves which run an edit was sent to before sending it
    DedupeInAgent   \* the agent applies one request ID once per run

VARIABLES
    \* durable
    file,           \* the plugin's own config file: the option's value
    pend,           \* the pending edit: value, run it was sent to, value it was sent over
    \* the server process
    run,            \* number of the current run, 0 = stopped
    live,           \* the option in the plugin's memory
    queue,          \* updates waiting for the game thread
    seen,           \* request IDs this run has accepted
    \* Quasar and the connection
    qUp, conn,
    inflight,       \* an update of this connection has no result yet
    wire,           \* the update on its way to the agent, 0 = none
    acks,           \* results on their way to Quasar
    \* budgets and the value counter; every edit and change is a new value
    next, runs, edits, changes, drops, qCrashes,
    \* history, never read by an action
    saved,          \* edits Quasar accepted
    applied,        \* edits that reached the plugin
    confirmed,      \* edits Quasar reported as applied
    settled,        \* edits no longer pending, whatever the reported reason
    reapplied       \* an edit replaced a change made after it was applied

srv == <<run, live, queue, seen>>
link == <<conn, inflight, wire, acks>>
budget == <<next, runs, edits, changes, drops, qCrashes>>
hist == <<saved, applied, confirmed, settled, reapplied>>
vars == <<file, pend, srv, qUp, link, budget, hist>>

None == [val |-> 0, sentTo |-> 0, over |-> 0]

Init ==
    /\ file = 0 /\ pend = None
    /\ run = 0 /\ live = 0 /\ queue = <<>> /\ seen = {}
    /\ qUp = TRUE /\ conn = FALSE /\ inflight = FALSE /\ wire = 0 /\ acks = {}
    /\ next = 0 /\ runs = 0 /\ edits = 0 /\ changes = 0 /\ drops = 0 /\ qCrashes = 0
    /\ saved = {} /\ applied = {} /\ confirmed = {} /\ settled = {} /\ reapplied = FALSE

NoLink == conn' = FALSE /\ inflight' = FALSE /\ wire' = 0 /\ acks' = {}

\* SaveEdits: refused unless the server is inactive. A newer edit replaces a pending one.
SaveEdit ==
    /\ qUp /\ run = 0 /\ edits < MaxEdits
    /\ next' = next + 1 /\ edits' = edits + 1
    /\ pend' = [val |-> next + 1, sentTo |-> 0, over |-> 0]
    /\ saved' = saved \union {next + 1}
    /\ settled' = IF pend.val = 0 THEN settled ELSE settled \union {pend.val}
    /\ UNCHANGED <<file, srv, qUp, link, runs, changes, drops, qCrashes, applied, confirmed, reapplied>>

ChangeByHand ==
    /\ run = 0 /\ changes < MaxChanges
    /\ next' = next + 1 /\ changes' = changes + 1
    /\ file' = next + 1
    /\ UNCHANGED <<pend, srv, qUp, link, runs, edits, drops, qCrashes, hist>>

ChangeInGame ==
    /\ run > 0 /\ changes < MaxChanges
    /\ next' = next + 1 /\ changes' = changes + 1
    /\ live' = next + 1 /\ file' = next + 1
    /\ UNCHANGED <<pend, run, queue, seen, qUp, link, runs, edits, drops, qCrashes, hist>>

StartServer ==
    /\ qUp /\ run = 0 /\ runs < MaxRuns
    /\ runs' = runs + 1 /\ run' = runs + 1
    /\ live' = file /\ queue' = <<>> /\ seen' = {}
    /\ UNCHANGED <<file, pend, qUp, link, next, edits, changes, drops, qCrashes, hist>>

\* A clean stop or a crash at any moment.
ServerEnds ==
    /\ run > 0
    /\ run' = 0 /\ live' = 0 /\ queue' = <<>> /\ seen' = {}
    /\ NoLink
    /\ UNCHANGED <<file, pend, qUp, budget, hist>>

Connect ==
    /\ qUp /\ run > 0 /\ ~conn
    /\ conn' = TRUE
    /\ UNCHANGED <<file, pend, srv, qUp, inflight, wire, acks, budget, hist>>

Drop ==
    /\ conn /\ drops < MaxDrops
    /\ drops' = drops + 1
    /\ NoLink
    /\ UNCHANGED <<file, pend, srv, qUp, next, runs, edits, changes, qCrashes, hist>>

QuasarEnds ==
    /\ qUp /\ qCrashes < MaxQCrashes
    /\ qCrashes' = qCrashes + 1 /\ qUp' = FALSE
    /\ NoLink
    /\ UNCHANGED <<file, pend, srv, next, runs, edits, changes, drops, hist>>

QuasarStarts ==
    /\ ~qUp /\ qUp' = TRUE
    /\ UNCHANGED <<file, pend, srv, link, budget, hist>>

Send ==
    /\ inflight' = TRUE /\ wire' = pend.val
    /\ UNCHANGED <<file, srv, qUp, conn, acks, budget, hist>>

Settle(isApplied) ==
    /\ pend' = None
    /\ settled' = settled \union {pend.val}
    /\ confirmed' = IF isApplied THEN confirmed \union {pend.val} ELSE confirmed
    /\ UNCHANGED <<file, srv, qUp, conn, wire, acks, budget, saved, applied, reapplied>>

\* ApplyPendingAsync, on a snapshot of the current connection.
Evaluate ==
    /\ conn /\ pend.val # 0 /\ ~inflight
    /\ IF RememberRun /\ pend.sentTo = run
       THEN Send /\ UNCHANGED pend                          \* same run: ask for the result again
       ELSE IF live = pend.val
       THEN Settle(TRUE) /\ UNCHANGED inflight
       ELSE IF ~RememberRun \/ pend.sentTo = 0 \/ live = pend.over
       THEN Send /\ pend' = [pend EXCEPT !.sentTo = run, !.over = live]
       ELSE Settle(FALSE) /\ UNCHANGED inflight             \* changed after an earlier run got it

AgentReceives ==
    /\ conn /\ wire # 0
    /\ wire' = 0
    /\ seen' = seen \union {wire}
    /\ IF DedupeInAgent /\ wire \in seen
       THEN /\ UNCHANGED queue
            /\ acks' = IF \E i \in 1..Len(queue) : queue[i] = wire THEN acks ELSE acks \union {wire}
       ELSE /\ queue' = Append(queue, wire)
            /\ UNCHANGED acks
    /\ UNCHANGED <<file, pend, run, live, qUp, conn, inflight, budget, hist>>

GameThread ==
    /\ run > 0 /\ queue # <<>>
    /\ LET v == Head(queue) IN
       /\ live' = v /\ file' = v
       /\ applied' = applied \union {v}
       /\ reapplied' = (reapplied \/ (v \in applied /\ live # v))
       /\ acks' = IF conn THEN acks \union {v} ELSE acks
    /\ queue' = Tail(queue)
    /\ UNCHANGED <<pend, run, seen, qUp, conn, inflight, wire, budget, saved, confirmed, settled>>

Result ==
    /\ conn /\ \E v \in acks :
        /\ acks' = acks \ {v}
        /\ IF v = pend.val
           THEN /\ pend' = None /\ inflight' = FALSE
                /\ settled' = settled \union {v} /\ confirmed' = confirmed \union {v}
           ELSE UNCHANGED <<pend, inflight, settled, confirmed>>
    /\ UNCHANGED <<file, srv, qUp, conn, wire, budget, saved, applied, reapplied>>

Next ==
    \/ SaveEdit \/ ChangeByHand \/ ChangeInGame \/ StartServer \/ ServerEnds \/ Connect \/ Drop
    \/ QuasarEnds \/ QuasarStarts \/ Evaluate \/ AgentReceives \/ GameThread \/ Result

Spec == Init /\ [][Next]_vars
FairSpec ==
    /\ Spec
    /\ WF_vars(QuasarStarts) /\ WF_vars(Connect) /\ WF_vars(Evaluate)
    /\ WF_vars(AgentReceives) /\ WF_vars(GameThread) /\ WF_vars(Result)

TypeOK ==
    /\ run \in 0..MaxRuns /\ Len(queue) <= MaxEdits + MaxDrops + MaxQCrashes + 1
    /\ conn => (qUp /\ run > 0)
    /\ pend.sentTo \in 0..MaxRuns

\* P1. An edit never replaces a change that was made after the edit had been applied.
NeverReapplied == ~reapplied

\* P2. Quasar reports an edit as applied only if it reached the plugin.
ConfirmedMeansApplied == confirmed \subseteq applied

\* P3. A saved edit is pending until it is settled: applied, replaced by a newer edit, or reported as not applied.
NotLostSilently == \A v \in saved : v = pend.val \/ v \in settled

\* P4. While the server keeps running and the failures stop, no edit stays pending.
EditsSettle == ~<>[](run > 0 /\ pend.val # 0)

=============================================================================
