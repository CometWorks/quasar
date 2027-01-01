# Models

Formal models of Quasar's state machines, written in TLA+ and checked with TLC. A model describes
a protocol: goals, processes, connections, locks, jobs. It has no game, files or HTTP. TLC then
walks every reachable state of a small configuration (one server, a few launches, crashes and
operator actions) and reports the shortest sequence of steps that breaks a property. The lifecycle
tests sample such sequences; TLC enumerates them.

The models are documentation and tests. Nothing here changes how Quasar behaves. The toolchain and
the conventions are a copy of the cluster repository's `Models/` (CometWorks/cluster), kept in step
by hand.

| Model | Covers |
| --- | --- |
| [QuasarLifecycle](QuasarLifecycle/README.md) | One dedicated server: goal, reconcile, process, agent connection, the maintenance slot with world backup and restore, automatic restarts, the operator, Quasar stopping and starting |
| [QuasarUpdate](QuasarUpdate/README.md) | Quasar's own update against an online cluster backup and the lock between them (SE-1351, SE-2040); a cluster's daily restart against the backup and a Quasar restart (SE-2377) |
| [QuasarCapture](QuasarCapture/README.md) | The incremental capture of a stopped cluster on a Host: the capture cache, the stream of what the backup store lacks and the store's seal (SE-2873) |
| [QuasarCluster](QuasarCluster/README.md) | Quasar and a managed cluster: reconciler, Host executor, shutdown journal, clean-Down evidence, activation and update, a region host that can be unreachable and can join or leave through an update (SE-2631) |
| [RollPromotion](RollPromotion/README.md) | Confirming an online roll on every Host: the relay and storage specs survive the promotion, a Host that lost its candidate stops the confirm, retries finish it (SE-3036) |
| [PluginConfigEdits](PluginConfigEdits/README.md) | Plugin settings saved while a server is stopped: applied once after the next start, never over a later change, never lost without a report (DIS-0110) |


## Running

Java 17 or newer is the only requirement. The TLA+ tools are downloaded on first use.

```
Docs/StateMachines/models/check.sh                      # every CI run of every model
Docs/StateMachines/models/check.sh --all                # the manual (larger) runs too
Docs/StateMachines/models/check.sh QuasarLifecycle      # one model
Docs/StateMachines/models/check.sh QuasarLifecycle/Main.cfg   # one configuration
```

Each run prints one line: `PASS` or `FAIL`, the configuration, what was expected, the states TLC
generated and the distinct ones, and the run time. The exit code is 0 when every run ended as
expected. A run expects either no error or the violation of one named property. The second kind
keeps a known defect reproducible: it fails when the model stops finding it.

TLC's log of each run, with the counterexample, is at `$MODELS_STATE_DIR/<Model>/<configuration>/tlc.log`.
`Docs/StateMachines/models/trace.py <tlc.log>` prints it as one line per step with the variables that step changed.
`MODELS_STATE_DIR` defaults to `${TMPDIR:-/tmp}/quasar-models`, `MODELS_HEAP` to `4g` and
`MODELS_WORKERS` to `4`. TLC's state files never go into the repository.

`get-tlc.sh` downloads `tla2tools.jar` into `.tools/` in this folder (ignored by git) and checks its SHA-256.
The version and the hash are pinned at the top of that script; change both to upgrade.

CI runs `Docs/StateMachines/models/check.sh` on every pull request that touches this folder (`.github/workflows/models.yml`).

## Keeping the models current

A model is only worth its runs while it describes the code on `main`. A PR that changes code a model
covers (each model's README maps its variables and actions to code locations) updates the model, its
configurations and that map in the same PR. Use the model to validate the change too: model the new
behavior first, run `check.sh <Model> --all`, and treat an unexpected violation as a defect in the
change. CI only runs the models when this folder changes, so a code-only PR gets no model check.

## Conventions

Layout:

- One folder per model: `<Name>/<Name>.tla`, its configurations (`*.cfg`), `runs.txt` and `README.md`.
- `runs.txt` lists the runs, one per line: `<configuration> <module> <pass|violates:Property> <ci|manual>`.
  All `ci` runs of a model together finish in a few minutes on a CI runner. Larger runs are `manual`,
  and their results are recorded in the model's README with the date and the machine.

Sources:

- A model follows the state machine pages one folder up and the code. Where they disagree, the
  model follows the code and its README lists the difference; the page is corrected when the code
  is right.
- The README maps every variable and every action to a document section and a code location
  (file and member, no line numbers: they go stale).

What a model contains:

- The durable state, and separately what a process holds in memory and loses in a crash.
- Messages as a set that is never emptied. A request in the set can be handled at any later time and
  any number of times, which covers delay, duplication and reordering. A request that is never
  handled is a lost one.
- The failure actions of its area: process crash and restart, timeouts, and for multi-region a link
  cut and delay. Each kind of failure has a constant that bounds how often it happens, so the state
  space stays finite and liveness can be checked ("failures stop eventually").
- History variables (`...Ever`) where a property talks about the past. They are never read by an action.

Variants:

- A constant of type BOOLEAN switches each fix or design alternative on and off: `FALSE` is `main`,
  `TRUE` is the fix. The README says which pull request or ticket the constant stands for.
- For every defect a model finds or reproduces there is a configuration that expects its violation on
  the unfixed variant, and the configuration with all fixes on must pass every property.
- When a fix is merged, its constant and the configuration of the unfixed variant are removed.

Properties:

- `TypeOK` in every configuration.
- Safety as invariants, named after what they promise (`OneProcess`), numbered S1, S2, ... in the
  README. Liveness as temporal properties under `FairSpec`, numbered L1, L2, ...
- Fairness only on what the system keeps doing by itself (its loops and handlers). Failures and
  operator actions carry none.
- Deadlock checking is off (`CHECK_DEADLOCK FALSE`): a behavior that has run out of failures and
  work ends, and that is not an error.

A violation:

- First check it against the code. If the code prevents the step TLC took, the model is wrong: fix
  the model and note the guard in the README.
- If the code allows it, file a ticket with the counterexample attached, add the constant for its
  fix and the configuration that expects the violation, and where feasible a rig scenario that
  replays the trace.

Style:

- Plain TLA+. PlusCal only where a sequential algorithm reads better that way; the translation is
  committed with it.
- Each action is named after the code member or protocol step it models, with a one-line comment
  when the name does not say it.
- Lines up to 100 characters.

## Idioms that worked

- Read the code before the pages and write the differences into the model's README.
- Give each handler and each protocol step its own named action (`RcStart`, `HandleProcessExited`).
  TLC names the steps of a counterexample after them. A quantifier over a set goes into a named
  definition (`Connect == \E p \in Pids : AgentConnect(p)`), or TLC calls the step `Next`.
- A locked block of the code that several callers enter (`StartServerAsync`, `StopServerAsync`) is
  one definition that sets the primed variables (`Claim`, `Stop`), used inside each caller's action.
- What a process keeps in memory is reset by its crash action; what is on disk is not.
- Bound every failure and every job with a constant and count it in a variable. Liveness then means
  "after the failures and the operator stop".
- A property about the past gets a history variable that no action reads (`misdelivered`).
- A liveness counterexample is not the shortest one. Where a stuck state can be written as an
  invariant (`RestartHasOwner`), add it: its trace is the one to attach to a ticket.
- While exploring, check one invariant per run: TLC stops at the first violation it meets. A run
  with a single switch off shows which properties that fix carries.
- Name configurations after the variant and what they show: `Fixed.cfg`, `FixedLive.cfg`,
  `Main.cfg`, `Main<Defect>.cfg` for a run that expects a violation.

## Run times

On sirius (8 workers, 8 GB heap), 2026-12-05:

| Model, bounds | Distinct states | Safety | Liveness |
| --- | --- | --- | --- |
| QuasarLifecycle, 3 launches, 2 operator actions, 1 of each failure and job | 146,000 | 1 s | 5 s |
| QuasarLifecycle, 4 launches, 3 operator actions, 2 Quasar stops, 2 process crashes | 1,590,000 | 4 s | |
| QuasarLifecycle, 4 launches, 3 operator actions, 2 Quasar stops | 650,000 | | 16 s |
| QuasarUpdate, 2 backups, 2 updates, 1 daily restart, 1 cluster update, 1 of each failure | 74,000 | 1 s | 4 s |
| QuasarCluster, one host, 3 operator actions, 1 update, 1 of each failure | 1,420,000 | 4 s | |
| QuasarCluster, region host, 3 operator actions, 1 update, 1 cut, 1 kill, 1 Quasar stop | 2,750,000 | 8 s | |
| QuasarCluster, region host, 2 operator actions, 1 update, 1 cut | 18,000 | | 2 s |

The whole CI set (43 runs on 2026-12-07) takes about two minutes there. On a 4-core CI runner expect two to three times
that.

## A new model

Copy `Template/` to `<Name>/`, rename the files and the module, fill in the README sections, write
`runs.txt` and add the model to the table at the top. `check.sh` finds every `*/runs.txt` here by
itself; the lines marked `ci` are the CI set.
Start with the smallest configuration that shows the protocol's normal run, add the failure actions
one at a time, and keep an eye on the state count after each: a constant raised by one usually
multiplies it by ten or more.
