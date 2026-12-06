------------------------------ MODULE Template ------------------------------
(***************************************************************************)
(* One paragraph: which protocol this is and where its README is.          *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets

CONSTANTS
    Nodes,          \* model values
    MaxCrashes,     \* bound of the failure action
    FixSomething    \* TRUE: the fix of ticket SE-nnnn. FALSE: main.

VARIABLES
    durable,        \* what survives a crash
    memory,         \* what a crash loses
    msgs,           \* requests in flight; never removed
    crashes         \* failure budget used

vars == <<durable, memory, msgs, crashes>>

Init ==
    /\ durable = 0
    /\ memory = [n \in Nodes |-> 0]
    /\ msgs = {}
    /\ crashes = 0

\* Named after the code member it models.
Step(n) ==
    /\ memory[n] = durable
    /\ durable' = durable + 1
    /\ memory' = [memory EXCEPT ![n] = durable + 1]
    /\ durable < 3
    /\ UNCHANGED <<msgs, crashes>>

Crash(n) ==
    /\ crashes < MaxCrashes
    /\ crashes' = crashes + 1
    /\ memory' = [memory EXCEPT ![n] = IF FixSomething THEN durable ELSE 0]
    /\ UNCHANGED <<durable, msgs>>

Next == \E n \in Nodes : Step(n) \/ Crash(n)

Spec == Init /\ [][Next]_vars
FairSpec == Spec /\ \A n \in Nodes : WF_vars(Step(n))

TypeOK == durable \in Nat /\ memory \in [Nodes -> Nat] /\ crashes \in Nat

\* S1. What the invariant promises, in one sentence.
NeverAhead == \A n \in Nodes : memory[n] <= durable

=============================================================================
