--------------------------- MODULE RollPromotion ---------------------------
EXTENDS Naturals
CONSTANT KeepServices
Hosts == {"home", "remote"}
Services == [h \in Hosts |-> IF h = "home" THEN {"relay", "storage"} ELSE {"relay"}]
VARIABLES staged, confirmed, promoted, catalog
vars == <<staged, confirmed, promoted, catalog>>
Init == /\ staged = Hosts /\ confirmed = FALSE /\ promoted = {} /\ catalog = Services
Lose(h) == /\ confirmed = FALSE /\ staged' = staged \ {h}
           /\ UNCHANGED <<confirmed, promoted, catalog>>
Confirm == /\ confirmed = FALSE /\ staged = Hosts /\ confirmed' = TRUE
           /\ UNCHANGED <<staged, promoted, catalog>>
Promote(h) == /\ confirmed /\ h \in staged \cup promoted
              /\ staged' = staged \ {h}
              /\ promoted' = promoted \cup {h}
              /\ catalog' = [catalog EXCEPT ![h] = IF KeepServices THEN Services[h] ELSE {}]
              /\ UNCHANGED confirmed
Next == Confirm \/ (\E h \in Hosts : Lose(h) \/ Promote(h))
Spec == Init /\ [][Next]_vars
Complete == confirmed => staged \cup promoted = Hosts
Retained == catalog = Services
=============================================================================
