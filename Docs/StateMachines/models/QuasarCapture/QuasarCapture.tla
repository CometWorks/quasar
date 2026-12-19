--------------------------- MODULE QuasarCapture ---------------------------
(***************************************************************************)
(* SE-2873: the incremental capture of a stopped cluster's runtime on one  *)
(* Host and the backup store that keeps it. The Host plans the capture     *)
(* from a cache of file hashes keyed by the file's status, streams the     *)
(* files the store lacks, and the store seals the archive by reading it    *)
(* back. See README.md.                                                    *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets

CONSTANTS
    Files,          \* model values: the runtime's files
    MaxWrites,      \* bound: writes by the running cluster
    MaxTicks,       \* bound: ticks of the kernel's coarse clock
    MaxCaptures,    \* bound: captures planned
    MaxDamage,      \* bound: store objects whose bytes go bad
    MaxCollects,    \* bound: objects pruned from the store
    MaxRestarts,    \* bound: Host restarts
    GuardStrict,    \* TRUE: cache a hash only for a file last changed before the listing's tick (CacheSettle).
                    \* FALSE: also for one changed in that tick, as a settle shorter than the clock's lag does.
    CheckObjects    \* TRUE: the seal checks each object against its name. FALSE: it only hashes the archive.

VARIABLES
    now,            \* the coarse clock's tick, which stamps a write's change time
    running,        \* the cluster's processes run and write the runtime
    content,        \* each file's bytes, as a version; equal versions are equal bytes
    ctime,          \* each file's change time: with size and inode, the key of the capture cache
    writes,         \* writes so far; a write's new version is writes + 1
    cache,          \* capture-cache.bin: per file the key and hash it was taken at; sha 0 is no entry
    objects,        \* the store's objects, by the version they were written from
    damaged,        \* objects whose bytes no longer match their name
    phase,          \* "idle", "planned" (the Host holds a plan), "stored" (skeleton written, not sealed)
    plan,           \* per file: the key at the listing and the hash the plan has for it
    planTick,       \* the tick of the listing
    archive,        \* per file: the version the stored skeleton names
    atPlan,         \* history: the runtime at the listing
    badSeal,        \* history: a sealed backup does not restore the runtime of its listing
    captures, damages, collects, restarts

vars == <<now, running, content, ctime, writes, cache, objects, damaged, phase, plan, planTick,
          archive, atPlan, badSeal, captures, damages, collects, restarts>>

NoEntry == [key |-> 0, sha |-> 0]

Init ==
    /\ now = 0
    /\ running = TRUE
    /\ content = [f \in Files |-> 1]
    /\ ctime = [f \in Files |-> 0]
    /\ writes = 1
    /\ cache = [f \in Files |-> NoEntry]
    /\ objects = {}
    /\ damaged = {}
    /\ phase = "idle"
    /\ plan = [f \in Files |-> NoEntry]
    /\ planTick = 0
    /\ archive = [f \in Files |-> 0]
    /\ atPlan = [f \in Files |-> 0]
    /\ badSeal = FALSE
    /\ captures = 0 /\ damages = 0 /\ collects = 0 /\ restarts = 0

Tick ==
    /\ now < MaxTicks
    /\ now' = now + 1
    /\ UNCHANGED <<running, content, ctime, writes, cache, objects, damaged, phase, plan, planTick,
                   archive, atPlan, badSeal, captures, damages, collects, restarts>>

\* A node or the Gateway writes a file. The change time is the coarse clock's, so two writes in one tick
\* leave the same key behind.
Write(f) ==
    /\ running
    /\ writes < MaxWrites
    /\ writes' = writes + 1
    /\ content' = [content EXCEPT ![f] = writes + 1]
    /\ ctime' = [ctime EXCEPT ![f] = now]
    /\ UNCHANGED <<now, running, cache, objects, damaged, phase, plan, planTick, archive, atPlan,
                   badSeal, captures, damages, collects, restarts>>

\* The update stops the cluster before its backup and starts it once the backup is done or given up.
Stop ==
    /\ running
    /\ running' = FALSE
    /\ UNCHANGED <<now, content, ctime, writes, cache, objects, damaged, phase, plan, planTick, archive,
                   atPlan, badSeal, captures, damages, collects, restarts>>

Start ==
    /\ ~running
    /\ phase = "idle"
    /\ running' = TRUE
    /\ UNCHANGED <<now, content, ctime, writes, cache, objects, damaged, phase, plan, planTick, archive,
                   atPlan, badSeal, captures, damages, collects, restarts>>

\* DeploymentSnapshots.Plan: list the stopped runtime; a file whose key the cache has gets the cached hash,
\* any other is read and hashed.
Plan ==
    /\ ~running
    /\ phase = "idle"
    /\ captures < MaxCaptures
    /\ captures' = captures + 1
    /\ plan' = [f \in Files |->
                  IF cache[f].sha /= 0 /\ cache[f].key = ctime[f]
                  THEN [key |-> ctime[f], sha |-> cache[f].sha]
                  ELSE [key |-> ctime[f], sha |-> content[f]]]
    /\ planTick' = now
    /\ atPlan' = content
    /\ phase' = "planned"
    /\ UNCHANGED <<now, running, content, ctime, writes, cache, objects, damaged, archive, badSeal,
                   damages, collects, restarts>>

\* The plan lives in the Host's memory; a restart loses it and the capture fails, to be taken again.
HostRestart ==
    /\ phase = "planned"
    /\ restarts < MaxRestarts
    /\ restarts' = restarts + 1
    /\ phase' = "idle"
    /\ UNCHANGED <<now, running, content, ctime, writes, cache, objects, damaged, plan, planTick, archive,
                   atPlan, badSeal, captures, damages, collects>>

Cacheable(key) == IF GuardStrict THEN key < planTick ELSE key <= planTick

Omitted(f) == plan[f].sha \in objects

\* DeploymentSnapshots.StreamPlan with ClusterBackupStore.WriteFrames, under the store's lock: a file whose hash
\* names an object the store has is a reference, any other is read and stored. A file whose key changed since the
\* listing fails the capture. Then the Host saves the cache from what it streamed.
Stream ==
    /\ phase = "planned"
    /\ IF \E f \in Files : ctime[f] /= plan[f].key
       THEN /\ phase' = "idle"
            /\ UNCHANGED <<cache, objects, archive>>
       ELSE /\ archive' = [f \in Files |-> IF Omitted(f) THEN plan[f].sha ELSE content[f]]
            /\ objects' = objects \cup {content[f] : f \in {g \in Files : ~Omitted(g)}}
            /\ cache' = [f \in Files |->
                           IF Cacheable(plan[f].key)
                           THEN [key |-> plan[f].key, sha |-> IF Omitted(f) THEN plan[f].sha ELSE content[f]]
                           ELSE NoEntry]
            /\ phase' = "stored"
    /\ UNCHANGED <<now, running, content, ctime, writes, damaged, plan, planTick, atPlan, badSeal,
                   captures, damages, collects, restarts>>

\* ClusterBackupStore.Seal: read the stored archive back. With the object check, a damaged object fails the seal
\* and is deleted, so the next capture stores that file again.
Seal ==
    /\ phase = "stored"
    /\ LET bad == {archive[f] : f \in Files} \cap damaged
       IN IF CheckObjects /\ bad /= {}
          THEN /\ objects' = objects \ bad
               /\ damaged' = damaged \ bad
               /\ UNCHANGED badSeal
          ELSE /\ badSeal' = (badSeal \/ bad /= {} \/ \E f \in Files : archive[f] /= atPlan[f])
               /\ UNCHANGED <<objects, damaged>>
    /\ phase' = "idle"
    /\ UNCHANGED <<now, running, content, ctime, writes, cache, plan, planTick, archive, atPlan,
                   captures, damages, collects, restarts>>

Damage(v) ==
    /\ v \in objects \ damaged
    /\ damages < MaxDamage
    /\ damages' = damages + 1
    /\ damaged' = damaged \cup {v}
    /\ UNCHANGED <<now, running, content, ctime, writes, cache, objects, phase, plan, planTick, archive,
                   atPlan, badSeal, captures, collects, restarts>>

\* ClusterBackupStore.Collect after pruning: it takes the store's lock, so no capture is between its index
\* and its seal.
Collect(v) ==
    /\ phase = "idle"
    /\ v \in objects
    /\ collects < MaxCollects
    /\ collects' = collects + 1
    /\ objects' = objects \ {v}
    /\ damaged' = damaged \ {v}
    /\ UNCHANGED <<now, running, content, ctime, writes, cache, phase, plan, planTick, archive, atPlan,
                   badSeal, captures, damages, restarts>>

Next ==
    \/ Tick \/ Stop \/ Start \/ Plan \/ HostRestart \/ Stream \/ Seal
    \/ \E f \in Files : Write(f)
    \/ \E v \in objects : Damage(v) \/ Collect(v)

Spec == Init /\ [][Next]_vars

TypeOK ==
    /\ now \in 0..MaxTicks
    /\ running \in BOOLEAN
    /\ content \in [Files -> 1..MaxWrites]
    /\ ctime \in [Files -> 0..MaxTicks]
    /\ phase \in {"idle", "planned", "stored"}
    /\ damaged \subseteq objects

\* S1. A hash the cache gives for a file's current key is the hash of the file's current bytes.
CacheHitsAreTrue ==
    \A f \in Files : cache[f].sha /= 0 /\ cache[f].key = ctime[f] => cache[f].sha = content[f]

\* S2. Every sealed backup restores the runtime as the listing found it, from objects that hold their bytes.
SealedRestoresRuntime == ~badSeal

=============================================================================
