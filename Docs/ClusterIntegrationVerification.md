# Cluster integration verification — 2026-09-20

## Queued content staging hookup — 2026-10-11

The current cluster capability contract advertises `managedProfileMigration: 1`, and
Magnetar's managed exporter supplies exact plugin commits and hashed bundles. Quasar
now connects queued observations to that existing profile-preparation path. Maintenance
offers **Stage queued content updates**, checks requested Workshop timestamps before
and after downloading, checks exported plugin commits, and clears the matching queue
only when all Hosts have prepared the candidate. Failed or changed targets remain blocked;
successful candidates use the existing backed-up full-downtime update workflow.

Focused regression coverage checks unavailable/changed/removed mod targets, missing or
different exported plugin commits, queue comparison after catalog reload, atomic queue
consumption, preserved active state during staging, and update acceptance after preparation.
The web service and a live game cluster were not launched for this change.

Implementation covers remaining stage 3 through stage 7 on Quasar's
`phase4/quasar-integration` branch. Baseline `8edd33a` is pushed in Quasar #137;
subsequent review fixes remain local on that branch. Upstream reviews:

- [Magnetar #57](https://github.com/CometWorks/magnetar/pull/57), `8f8d44f`.
- [cluster #12](https://github.com/CometWorks/cluster/pull/12), `b0a8427`.
- [generic plan #4](https://git.cometworks.se/CometWorks/clustering-plan/pulls/4), `06a5e71`.

## Passing implementation checks

| Check | Evidence |
| --- | --- |
| Quasar services/API/CLI | Full suite, 338 tests; includes update restart/partial activation, rejected preflight without downtime, rollback, exact workflow wait, snapshot cleanup replay/lifecycle fence and six artifact inventory/corruption cases. |
| Magnetar PluginSdk | 139 tests; CAS/conflict/tombstone/restore, durable standalone store, missing-provider lifecycle, queued dispatch and observer isolation. |
| Magnetar launcher/example | Build succeeds; example uses the public consumer API. |
| Gateway/node/WA | Build succeeds; Gateway self-tests include lifecycle restart replay and old-owner CAS replay/new-write fencing. |
| Release package | Fresh complete build from committed sources; packaged Gateway/admin CLI self-tests pass. |
| Python CLI/generator | 30 tests pass; includes scoped Gateway bearer and SDK rejection/preparation checks. |
| Quasar Host | Inert-process self-test passes, plus portable preparation/import/tamper script. |
| Plugin bundle exporter | 2 tests pass. |
| Source/binary pins | SDK/protocol hash checks and byte-for-byte vendored admin contracts match. |

Existing game reference/NuGet advisory warnings remain in Quasar test builds. No
Quasar web service or live game cluster was launched by this implementation run.
The Linux durability path was exercised; Windows power-failure behavior was not tested.

## Review artifact

Complete archive: `cluster-quasar-feedback-package/ClusterForLinux-1.1.0.tar.gz`
(sibling to the Quasar checkout). SHA-256:
`b69d42caaaaff081cd653c1f73f0d889908b371099213091be4c3aa5e0fc24fd`.

Compiled PluginSdk SHA-256: `a24d6245b362b90bdfe15ed5442c7f32ddb26bff324406627c2213aecea525e3`.
The review archive is locally built, not a published upstream release. Never modify
it to satisfy deployment capability checks; build a new coordinated package instead.

Detailed logs are retained in the sibling `quasar-integration-evidence/2026-09-19/`
directory, with review-fix logs in `quasar-integration-evidence/2026-09-20/`. The current [integration plan](Phase4IntegrationPlan.md) records authority,
workflow semantics and acceptance gates.

## Live acceptance prerequisites

The upstream suite's read-only doctor ran against the review package. It reports
missing Pulsar launcher/compiler/profile, Remote API Python module and `httpx` in the
selected interpreter. Node compatibility caches are not prewarmed, the server build
has no recorded live log, and the planet fixture is absent. No configured second Host
or retail Steam-client Host is available to that suite.

Complete those test-host prerequisites before the full packaged P4/SDK/outage/upgrade
and phase 1–3 regression run. These tests were deliberately separated from implementation
checks. Actual provider startup, end-to-end game behavior and Quasar/Agent outage
acceptance are **not proven** by the passing checks above. Coordinated upstream
merge/releases and live acceptance remain required before first post-beta release.

## PR #12 review fixes

Commit `5d2541c` adds explicit stopped-fleet recovery for dirty Down and persisted
Serving. Gateway tests prove old node fencing, retained character/plugin records and
store versions, unchanged revision/inventory, and replay preserving subsequent drains.
Quasar tests prove refusal before Gateway stop when a Host is not ready, a second fleet
check after stopping, successful retry with a new operation key, retained deployment,
no fabricated clean proof and replay without reversing a later Off goal. Host self-tests
reject unknown in-flight launches and wrong attachment hashes.

Other regressions cover steady-state executor polls leaving unrelated WAL mutations
coalesced, managed legacy executor refusal, and actual SDK metadata version/capability
rejection. Release, CLI and managed preparation enforce compatible SDK inputs. The
complete package built from this commit; its Gateway and admin CLI self-tests pass.
Both role plugins build without errors. Vendored DTOs match upstream byte-for-byte.

Persistence failure intentionally stays fail-closed (503, paused relay, process alive).
Control-health supervision and storage repair/restart are operational requirements.
Compatible Magnetar release and full live acceptance remain mandatory; these changes
were not tested with running Space Engineers nodes or the Quasar web service.

## Guided conversion checks

The standalone/cluster conversion UI, API and CLI are implemented on this branch;
see [Cluster Conversion](ClusterConversion.md) for supported behavior and limits.
The full Quasar suite passes 333 tests. New checks cover historical SDK configuration
persistence, exact stopped-server publication/rollback, forward stop/review/reservation
fences, immutable conversion IDs and failed-operation replay, reverse clean-lifecycle
requirements, source commit/inventory matching, regular seed-slot placement, conversion
route permissions and CLI mutations. World-transfer checks reject traversal, links,
duplicate entries and corrupted payloads while preserving source files. Native snapshot
checks assemble verified copies from multiple Hosts and reject a wrong lifecycle or
corrupted retained archive; unused spare-node stores are skipped.

Quasar and Quasar.Host build successfully; the offline Host portable
preparation/import/tamper script passes. Evidence logs are in
`quasar-integration-evidence/2026-09-20/conversion/` beside the checkout.
No browser interaction, running game conversion, or live player cutover was tested.
The passing implementation checks do not establish end-to-end conversion parity.
Reverse plugin settings are preserved as a reviewable export; arbitrary plugin-owned
configuration files and shared/private storage need explicit reapplication/migration.

Generic plan PR #4 was rebased onto `c1c35b9` after #3 merged. New head `bcc46c9`
preserves the `HotSpareNodes.md` link correction and retired checkout-sync test notice;
the rebased patch matches the original by `git range-diff`.

## Runtime feedback fixes — 2026-09-20

Upstream Magnetar `8f8d44f` and cluster `b0a8427` are pushed to their existing PRs.
The current complete package was built from those commits and passed its packaged
Gateway and admin CLI self-tests. Cross-repository protocol equality and SDK metadata
validation pass; the PR-only SDK build uses an exact public source pin. Public release
packaging still requires the compatible released Magnetar SDK.

WA readiness now waits for checkpoint/ledger restore and game-session readiness.
An offline test exercises 48 transition combinations; no live WA startup was rerun.
Authenticated plugin rejection, admission-versus-relay behavior and held config-drift
slots have regression coverage. SDK tests cover lazy/nonfatal standalone storage,
loader names with spaces, per-plugin quotas, numeric equivalence and SDK-loaded
private/static/multiple config types. Quasar's 338 tests include per-type conversion,
editor sibling preservation and immutable historical configuration snapshots.

Plugin WAL tests cover bounded journal records, payload recovery, torn tails, corrupt
CRC rejection, replay without rate-budget consumption, full state following a delta,
and published snapshots with an old WAL. Forty 32 KiB mutations produce bounded
individual records below 48 KiB; a subsequent small mutation stays below 2 KiB despite
unrelated pending Registry changes. This proves bounded serialization size, not a live
latency target: fsync still holds the Registry lock and rollover still checkpoints.

Registry storage declares v2 for CGR3 records. Old readers cannot consume them; managed
format-map gates prevent silent activation/restore/downgrade. No in-place managed
v1-to-v2 migrator is provided. Unmanaged adoption uses stopped world conversion into a
fresh managed deployment with explicit plugin-data migration, never Registry deletion.

Quasar Host build, inert-process self-test and preparation/import/tamper script pass.
Logs are retained under `quasar-integration-evidence/2026-09-20/feedback-fixes/` beside
this checkout. Magnetar's Linux/Windows PR builds and cluster's contract, package-build and release
workflow jobs pass. Packaged game behavior, live
conversion, drift observation and storage latency remain live acceptance gates.

## Published dependencies and local candidate — 2026-09-20

Cluster v1.1.0 (`1c0fab1`) and Magnetar v2.4.2.1 (`877dc14`) are published.
Their Linux archives were downloaded and verified against GitHub asset SHA-256
metadata; cluster's checksum file also matches. The released cluster capability pins
PluginSdk `63f8d88fb3acbca0062953630168c5f1fd24d6ab926de8dd714a6bed90d32eae`,
which exactly matches the published Magnetar binary. Vendored Gateway DTO sources
match the released tag byte-for-byte. The upstream merge/release prerequisite is met.

Local Quasar `1.1.0-phase4.rc.1` uses `29044d4` plus the recorded packaging patch.
Packaging now includes independently deployable Host archives on Linux/Windows and
checksums them alongside the installer/web archives. Host/shared/contract changes
also trigger release builds. The local Linux candidate builds against the published
SDK; 338 tests and the extracted Host self-test pass. Published Gateway/admin CLI
self-tests and packaged Bootstrap dispatch pass. Windows packaging syntax passes;
Windows execution has not been tested on this PC.

The sibling `quasar-phase4-candidate/` directory contains the archives, extracted
candidate, published dependencies, evidence logs, source patch and `candidate.json`
provenance. Extracted settings use loopback port 18080 with auto-updates disabled;
original archives remain unchanged. This candidate is local, not a published GitHub
release. The incomplete initial CI build was cancelled when missing Host archives
were found. The initial candidate was staged without starting services; the authorized
live run below supersedes that initial state.

## Local managed run — 2026-09-20

Quasar `1.1.0-phase4.rc.2` runs on loopback port 18080 against published cluster
1.1.0 and Magnetar 2.4.2.1. A copied Dedicated Server installation and converted
Cluster-Simple seed live under the sibling candidate directory. Two regular nodes
and one World Authority use a single Host, pinned compatibility/native bundles,
Quasar.Agent, and Direct Transport `144a6e3c4217e239f4bbcd8a7fa675a4de81e17a`.

Verified so far:

- Browser cluster creation, detail page, configuration links and header controls.
- Authenticated release staging, checksum selection, dependency snapshots, Host
  installation, managed preparation and activation through Quasar.
- All three runtimes active, managed readiness true, admission open and Agent
  telemetry correlated with Registry identities.
- Cluster-wide Save and Gateway restart submitted from the card and completed.
- Graceful Off reached clean Down; warm On returned to Serving with fresh node epochs.
- An 88-second Quasar outage preserved Serving and node epochs.
- Card observations update without page reload. Compact controls and outlined chips
  match the standalone style; the bright dark-theme success colour is restored.
- 340 Quasar tests, including timer-driven rendering and native-library ownership,
  plus the corrected Host self-test pass.

Live verification found and fixed duplicate sibling Blazor keys, a missing render
notification in the card's polling loop, and a dependency check that incorrectly
required Magnetar's `libsteam_api.so` inside LinuxCompat. Host now invokes packaged
Python with `-B` so helper imports cannot change a verified installation. Missing
GitHub credentials and the initial missing test Gateway token were environment setup
failures; authenticated staging and runtime access subsequently passed.

Published 1.1.0 also omits the join credential when requesting partition-save transfer
grants. The cluster reaches Serving but replica downloads repeatedly return 401;
recovery remains AtRisk. [Cluster PR #13](https://github.com/CometWorks/cluster/pull/13)
fixes this and prevents the packaged preparer's own imports from writing bytecode.
Both plugin builds and 31 upstream Python tests pass. The fixes are merged;
[PR #14](https://github.com/CometWorks/cluster/pull/14) bumps the release to 1.1.1.
Verification must consume that published package before accepting replica durability.

## Published 1.1.1 verification and plugin discovery blocker

The verified 1.1.1 archive (`46ea61a2cafbea18e89a57e7477164ac82eea84e716d17168b6bdf22f0765e59`,
commit `ca1a349`) was staged and activated through the managed update workflow.
The workflow reached Complete, with two regular nodes and WA Active, managed readiness
true and admission open. Partition and global-save replication now succeeds without
the earlier transfer-grant 401 failures. This does not prove cross-Host durability.

The run exposed two Quasar workflow defects, fixed locally in rc.3: pending shutdown
records could survive a verified clean fenced stop, and update checkpoint comparisons
treated file-watcher reconstruction of nested arrays as a concurrent edit. Shutdown
completion now records its verified proof; update comparisons use persisted content.
342 Quasar tests pass, including lost-stop-response, mismatched-fence and reconstructed
workflow checks. A subsequent warm-start attempt halted with `globalSpawnFailure` and
`process_exited`; it is not a passing restart check. Its evidence is retained.

Regular-node plugin discovery also fails in published 1.1.1 because LiteNetLib is
missing beside the local plugin. The preloader can still start the runtime, so Serving
does not establish successful plugin discovery; the regular plugin is absent from the
Agent's loaded-plugin list. [Cluster PR #15](https://github.com/CometWorks/cluster/pull/15)
ships that dependency, adds a release-time type-discovery check and bumps to 1.1.2.
The new check rejects published 1.1.1 and passes both corrected role plugins. A loader
probe confirms the corrected node and pinned Direct Transport share the same LiteNetLib
assembly. The complete local package and its existing self-tests pass. This local build
has not replaced the published package in the live deployment; release consumption and
live plugin discovery remain required.

Reverse conversion also exposed sensitivity to JSON serialization of approved deployment
inputs: equivalent Python and .NET JSON bytes produce different input hashes. The 1.1.1
preparation used the exact served bytes; support for other valid serializations still
needs reconciliation. Full conversion acceptance remains open.

Evidence is under `quasar-phase4-candidate/live/evidence/`, including lifecycle and
fleet JSON, logs, tests, and screenshots. Full acceptance remains open: end-to-end
conversions, deployment update/restore, plugin service fault scenarios, real clients
and multiple Hosts are not all verified by this single-host run. The suite doctor
finds the installed client and Earth fixture, but the test Pulsar Interim profile
with Remote/Direct Transport is not configured; no second Host/Steam client is provided.

## Cluster UI audit — local rc.4

The local `1.1.0-phase4.rc.4` candidate restores the cluster card console and an edit
shortcut to deployment configuration. The console shows Gateway events and correlated
node plugin logs; full process logs remain on each Host. Duplicate component summaries
are removed while status, capacity, recovery and world/configuration information remain.
Administration, fleet and deployment use rounded MudCards. Advanced details and
expanded forms have consistent spacing; recovery and conversion sit under deployment.

After this audit, the redundant cluster-card edit shortcut was removed. Deployment
configuration remains on the cluster details page; standalone edit controls are unchanged.
The three shortcuts to configuration profiles, world templates and node plugin
configuration were also removed from both the cluster card and control page; these
destinations remain in the navigation bar.

Cluster deletion was subsequently added to the card and detail header, with a matching
manage-protected DELETE API. The focused deployment/API suite passes 45 tests, including
definition archival and retained data, stopped-fleet verification, rejection of running
or unreachable Hosts, pending operations and incomplete deployment checks. These are
automated checks; the removed verification deployment was not relaunched for this change.

Playwright verified the installed candidate at 1600px desktop and 390px mobile widths:

- Console opens from the card and detail page; event data is on separate lines.
- Console observations advance after five seconds, tabs switch, Refresh works, and
  both Escape and Close dismiss the dialog. Node plugin logs correctly show an empty
  state for the currently unmatched/stopped nodes; live log delivery was not proved.
- The edit shortcut opens the configuration anchor. Card status timestamps advance
  without reloading the page.
- Administration, fleet and deployment have 6px corner radii and 16px section gaps.
  Advanced labels remain readable on mobile; long revisions wrap.
- Diagnostics, capacity, preparation, backup/restore, activation, recovery and
  conversion expansions fit the mobile viewport without document horizontal overflow.
  No lifecycle, restore or conversion mutations were submitted during this UI audit.

All 344 Quasar tests pass, including console scope enforcement, HTML encoding and
retained-event behavior during a Gateway outage. Linux release packaging passes.
Screenshots and test output are retained in the candidate's `live/evidence/ui-audit/`
and `live/evidence/ui-audit-tests.log`. This verifies UI behavior, not full integration
acceptance: the 1.1.1 Gateway remains Draining after the failed warm-start/shutdown
sequence described above, and the published LiteNetLib correction still needs a live run.

## Drain and shutdown recovery

Fleet → Drain addresses a **slot** in the Gateway admin API. The confirmation names its
currently observed node and epoch; Gateway chooses an active regular replacement when it
executes the request. Drain is available only for active regular nodes with a slot.

For a managed cluster, Stop sets goal Off. Quasar waits for Gateway Down with a clean
shutdown marker before stopping its process with a Host fence. A forced or emergency stop
sets the same marker, so Quasar also reads the CleanShutdown snapshot recorded with it: if
that snapshot is missing or lists unsaved partitions, global save or nodes, the Gateway
keeps running, no shutdown proof is recorded and the status is `shutdown_recovery_required`. A failed graceful shutdown
may be retried while nodes remain live. Once no active nodes remain, a failed request
cannot produce missing final saves, so Quasar retains the failed operation for that
lifecycle and reports `shutdown_recovery_required` instead of submitting it forever.
That running Gateway is what names the Dirty list for an update despite the dirty
shutdown, so it keeps its ports until Recovery, such an update or a delete. A delete stops
it with a fence once every Host proves its nodes stopped.
The cluster detail status becomes **Recovery required** with a visible error; the cluster
is not marked cleanly stopped. The error includes Gateway's reason and points
to Maintenance → Recovery → **Recover stopped cluster after an unclean shutdown**. That
explicit recovery checks Host process state and may lose unsaved game changes.

The 2026-09-26 `test` instance had all nodes Empty, including world authority, before
its new Stop request. Gateway repeatedly failed with `dirty: global`: no final global
save from the current world authority generation existed after shutdown started. Its
admin shutdown implementation currently waits `GraceSeconds + 30` and ignores
`ForceAfterSeconds`; changing that field in Quasar cannot repair the missing save.
Gateway pauses admission when shutdown begins, so the UI can show `Draining · paused`
while this failure remains unresolved.

## Guided provisioning and machine enrollment — 2026-09-20

The branch adds guided setup with local, one-time-command and SSH Host installation,
authenticated outbound Host control tunnels, generated credentials, verified plugin
preparation and stopped deployment activation. Stale registrations can be explicitly
forgotten without contacting unreachable Hosts. See [Guided cluster setup](ClusterGuidedSetupPlan.md)
for the contract, prerequisites and remaining acceptance work.

After the final preparation-world isolation and Host Agent environment changes:

- The focused Quasar suite passed **88 tests**, covering enrollment, streaming tunnels,
  setup validation, preparation capability detection, Agent provenance, deletion,
  conversion, dependency handling and API authorization.
- A Linux x64 self-contained, single-file Host publish succeeded with native libraries
  embedded. Its `--self-test` passed, including immutable credential replay and child
  secret isolation.
- The release packaging script passed `bash -n`; `git diff --check` passed. A complete
  Quasar release package was not rebuilt for this change.

Evidence is retained under `artifacts/guided-setup-verification/` in this checkout.
Magnetar PR #58's implementation commit `af4c6674bfe7ab4d8cdd89927f19ba3db54d8f2d`
passed Linux and Windows CI builds. The subsequent argument-parser revision uses
Pulsar's existing command-line library for Magnetar's server options as well. Its
local launcher build passed with no warnings or errors, and all **157 Magnetar tests**
passed, including 15 parser cases. A real preparation run selected an external profile
whose path contained spaces while the isolated `Current.xml` selected a nonexistent
plugin. Export succeeded with the external profile; a missing profile file failed
without publishing an export. Quasar now passes its isolated profile path explicitly;
all **14 focused setup tests** passed after that change. Parser/build/export evidence
is in the Magnetar worktree's `artifacts/server-arguments-*.log` and
`artifacts/profile-cli-check/`; Quasar's focused log is retained with its evidence above.

These checks do not prove full fresh-cluster provisioning. Released-package acceptance
requires Magnetar 2.4.2.2 with the preparation command and a cluster package pinned to
that released SDK binary, followed by fresh-world Serving and real remote-machine
checks. No Quasar web service, temporary game server or live cluster was launched.
The user's installed deployment and removed verification deployment remain untouched.

# 2026-09-26 release integration update

Cluster 1.1.7 (`98f1e7c5a714c768fef2a428b0f108f09e727260`) and Magnetar
2.4.2.3 are published. The 1.1.7 archive SHA-256 is
`ec7118491482e90137e50ae02fc9a7bdd4df246a8695abf0118dfa129409889f`;
it matches the published `SHA256SUMS`. Quasar's required package paths match all
24 files in that archive, including `registry/ClusterRegistry`, its admin CLI and
`gateway-rs`. The copied admin and executor DTO files still match upstream byte for
byte. Quasar generated single-Host specifications now provide a Host runtime path
for `PluginStorage`; multi-Host shared storage is not provisioned automatically.
The release-backed package/dependency/conversion checks passed (52 tests), the
broader runnable cluster suite passed (265 total), and `Quasar.Host` built successfully.
One separate guided-setup metadata test needs published Quasar source-commit
provenance and cannot pass from this unstamped local build.
These checks did not launch Quasar or game processes. Live startup, managed update,
and multi-Host shared filesystem behavior remain unverified.


## Shared content storage and combined staging (2026-10-11)

Focused regression coverage exercises immutable object sharing, last-reference pruning,
multiple-cluster mod ownership, corrupt/missing bases, sparse installation and mod transfer,
removed files, mutable-copy isolation, nested workflow leases, retained revision roots and
mod version receipt verification. Existing dependency, deployment, content UI, Host client,
setup and conversion tests also run. The Host self-test includes configuration retention
and protection of runtime data; `scripts/test_host_deployment.py` checks portable imports
and deliberate tampering of read-only objects.

The complete cluster test selection passed: 364 tests, zero failures. The Host build,
inert-process self-test and portable preparation/import/tamper script also passed.

These checks validate the source changes. They do not claim that the running Quasar/Host
services have been upgraded or that a live combined release/content update has completed.
The deployed storage audit and retained recovery roots are recorded separately under the
installation's `Backups` directory. See [cluster storage](ClusterStorage.md).

# Cluster agent ownership and endpoint routing

The Servers page associates a cluster Agent with its registered `ClusterId`, including
before its incarnation receipt arrives. A slot's process name is not a standalone
server definition. Unknown cluster IDs remain visible as unmanaged; matching a
standalone name does not authorize standalone controls. Live fleet telemetry still
requires the Registry's exact cluster/slot/node/epoch match.

| Surface | Cluster path and ownership |
| --- | --- |
| Agents and plugin observations | `GET /api/v1/clusters/{id}/fleet` joins Registry membership with Agent telemetry. Missing or ambiguous incarnations stay unknown. |
| Analytics, profiler and plugin statistics | `/api/analytics/series` and `/api/analytics/plugin-stats/catalog` use the incarnation telemetry key from fleet/discovery. Analytics shows a separate, labelled option for each incarnation. |
| Plugin configuration | The Plugins page lists the cluster once and stages common PluginSdk settings through `ClusterUpdatePreparationService`; deployment preparation/activation applies the immutable revision to all Hosts. Direct per-Agent config updates remain rejected. |
| Companion plugins | `GetConnectedServers().ServerId` round-trips through `SendAsync`. A cluster node's discovery ID identifies one incarnation; process-name aliases cannot silently route to replacements. |
| Registry diagnostics | `GET /api/v1/clusters/{id}/diagnostics` uses the existing cluster query policy and credential allow-list. |
| Crash diagnostics and dumps | Authenticated `/host/v1/diagnostics/policy` and `/host/v1/diagnostics/reports` cover enrolled Hosts. Consent, encryption, verified durable handover and acknowledgement are independent of Agent ownership. |
| Discord | One logical cluster target; current Registry membership and unexpired leases select node telemetry. Lifecycle/admission use Gateway operations; SDK chat uses the current World Authority. Standalone status never selects a cluster process with a colliding name. |
| Public listings | One cluster entry from Registry status/counts. Status identity must match the registered cluster; failures publish unknown availability. Private node/Host IDs remain excluded. |
| Players and chat | Cluster clients, moderation and chat history use cluster API routes. Known Players excludes cluster processes. Chat node views use incarnation keys and keep standalone save/restart controls disabled. |

The shared Gateway status client rejects a foreign cluster identity before UI, fleet,
Discord, listings or lifecycle consumers can use it. Catalog ownership is display
classification, not proof that a process is the currently serving incarnation.

Regression coverage: `ClusterAgentIdentityTests`, `ClusterGatewayClientTests`,
`ClusterApiRouteTests`, `NativeAppearanceTests`, `DiscordClusterBridgeTests`,
`ServerListClusterTests` and `DiagnosticsUplinkTests`. These use fake transports,
temporary storage and rendered components without starting Quasar. Live multi-Host
acceptance remains separate.
