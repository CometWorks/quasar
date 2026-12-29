# Guided cluster setup

The branch implements machine enrollment and guided creation on top of the
seven-stage deployment work. This is a separate acceptance gate from the historical
live cluster tests. The original package pair was Magnetar 2.4.2.3 and cluster 1.1.7;
the published cluster release is now v0.1.0 (beta). Quasar verifies the cluster
release's PluginSdk pin (contract version, or the exact binary hash as a fallback). If either installed release lacks
the required capability or pin, setup stops and can be resumed. It never starts an older
Magnetar with an unrecognized preparation flag.

The cluster detail page shows the deployed package version and the latest published
version, including the last release check time or its error. The deployed version
comes from the active deployment; staging or selecting an update does not change
it. Older deployments without an unambiguous package record show **Unknown**.
These version details are also visible to users with query-only cluster access.

## Operator flow

Guided deployment reports ten numbered stages from host checks through activation.
The bar advances when a stage finishes. The activity identifies the work in progress,
including download percentages during runtime provisioning. Resuming can skip
verified inputs. Host enrollment shows the stages for the chosen installation method.

UI labels follow the [agreed terminology](ClusterTerminology.md): **Host machine**
for the computer, **Host executor** for its Quasar.Host service, **Cluster Gateway**
for player traffic, and **Cluster Registry** for administration and coordination.
New host enrollment, cluster creation/registration and standalone server creation
prefill editable names and IDs, such as `host-machine-a1b2c3d4e5f6` or
`cluster-a1b2c3d4e5f6`. Clearing a name generates another suggestion when the field
loses focus or the form is submitted; the visible suggestion is saved. An explicit
ID remains independent of the name. Resumed setup keeps its recorded identity and
inputs; removed cluster IDs remain reserved.


1. Choose **New server → Cluster** on the Dashboard (cards or list) or Servers page,
   then open **Create and deploy** at `/clusters/new`. **Register existing cluster** is a
   separate advanced tab for independently installed clusters.
   The Cluster choice is disabled when Quasar runs on Windows; its description
   explains that cluster setup requires Linux. Single Magnetar remains available.
2. The wizard opens on **Host enrollment** and lists available machines with their
   connection state. Continue when a machine shows **Connected**. The UI keeps
   automatic local setup details out of this step and reports errors when action
   is needed.
   Add other Linux x64 host machines inline with **Add host machine**, or use
   **Hosts → Add host machine** outside the wizard. Both use the same enrollment
   form: choose a one-time command, SSH, or a manual package.
   At least one enrolled host must connect before **Continue to cluster configuration**
   is enabled. Existing connected hosts can be reused without another installation.
   The same matching Quasar.Host executable is used by all three methods and by the
   local Host. Enrollment
   requires security-administration permission; SSH uses keys/agent and strict
   `known_hosts` verification. Password login and host-key bypass are not supported.
   Installation also enables a per-machine update timer. It checks the active Quasar
   web release every 15 minutes and updates the Host executor automatically, including when
   Quasar runs a prerelease. The cluster package pin does not select the Host executor binary.
   Commands to the local Host start it when needed and wait for its authenticated
   connection within the 30-second connection deadline. Startup does not wait for
   the Host before opening Quasar's listener, which the Host needs to connect.
   Launch failures and connection timeouts remain operation errors; they do not
   stop Quasar. A running local Host is adopted only when both its binary and
   configuration match. A changed Quasar address or port restarts the Host so it
   reads the new connection settings; its Gateway and nodes keep running.
3. In **Configure and deploy**, select a world template, cluster profile (a
   configuration profile marked **Cluster profile**; only those are listed),
   Cluster Gateway and World Authority host machine, public server port and node counts. **Back to host enrollment** lets you add or repair
   hosts without leaving the wizard; entered cluster settings are preserved.
   Every selected host machine requires 1–32 regular nodes, with at least two in total. **Hot spares**
   is one count for the cluster, 1 by default. Quasar adds that many regular slots marked `spare` to the
   deployment specification, from the Gateway host on, at most 32 nodes per host; the cluster promotes
   and refills them. It needs a cluster release with `managedHotSpares`.
   The Cluster Gateway host machine also runs the Cluster Registry and World Authority. Every selected host machine must be connected before
   creation or resume is enabled. Quasar checks authenticated Host executor identity and
   required capabilities before creating a cluster registration; an offline or
   incompatible Host executor leaves no new cluster registration.
4. Quasar provisions DS/Magnetar, stages the verified latest cluster release whose
   PluginSdk pin the installed Magnetar satisfies, prepares common plugins and Direct
   Transport, and freezes the runtime snapshot.
   Magnetar exports default SDK configuration without starting a game server.
5. Quasar converts a copy of the world, generates credentials, transfers verified
   inputs to every Host executor, prepares one revision and activates it stopped. Setup checks
   each host's configured deployment before reporting success, including when a
   previously completed setup is submitted again. Successful creation or import
   returns to Dashboard. Choose **Start** on the cluster controls when ready.

On cluster details, the main controls are Start, Stop, Save world (while running)
and the guided cluster update. A managed cluster can be told to stop even when its
Cluster Registry admin endpoint is temporarily unreachable. Live node and player information
appears while a cluster is running
or its managed cluster services is still running during shutdown. When a managed cluster is
stopped, Cluster Registry connection failures are expected and are not shown as warnings.
Recovery requirements, credential errors and other actionable failures remain visible.
Backups and recovery have their own sections; manual JSON deployment requests and
Gateway maintenance controls, including Gateway restart, are under advanced sections.

Automatic installation needs a working systemd user session. It installs missing
Python 3 and util-linux through the native package manager when root or passwordless
sudo is available; otherwise it reports the prerequisites without enabling deployment.
Local installation uses the .NET 10 toolchain already installed for Quasar.
It does not provision a separate SDK. Remote host machines need .NET 10 installed.
Quasar itself also needs .NET 10 for the shipped world converter. Remote enrollment requires a
Quasar HTTPS origin reachable from the target; loopback HTTP is allowed locally.
Machines use private IPv4 LAN/VPN addresses or IPv6 ULA addresses for cluster traffic.
Loopback placement is allowed only for a single-machine cluster. Installation enables
user lingering (`loginctl enable-linger`) when the account or passwordless sudo allows
it, so the Host keeps running after logout. The Host reports lingering that is still
off as a warning on the enrollment page.

**Manual installation** downloads a ZIP containing the matching Host binary,
`host.json`, a private enrollment credential file and run instructions. Extract it
into a private directory on the registered machine and run
`./Quasar.Host run --config host.json` under your preferred service manager. Have the
service manager run `./Quasar.Host stop-clusters --config host.json` before shutdown,
while the Host still runs, and allow it 110 seconds; otherwise a shutdown kills the
clusters without a save. This
path does not require systemd; the administrator supplies Python 3, util-linux and
.NET 10 and maintains the Host executor binary. The download requires security-administration
permission and is not cached. Enrollment alone never makes a host deployable: its
authenticated connection and setup capability checks must succeed.

Single-Host setup automatically gives `PluginStorage.GetSharedDirectory` a path
under that Host's runtime root. The path is included in stopped Host snapshots.
For several Hosts, setup keeps that directory on the Gateway host and adds the
cluster's storage service (`storageListen`, TCP port +216 on the Gateway host),
which serves it to the nodes of every Host. Quasar.Host on the Gateway host runs
the service with the Gateway. An advanced imported deployment specification may
instead supply its own `sharedStorageRoot`. That path must be one filesystem
mounted identically on every Host; matching local path strings are insufficient.
Quasar does not provision that mount or include external storage in its per-Host
snapshots.

The chosen player port is UDP. Setup reserves that port through port +16 and ports
+1100 to +1264 for Cluster Registry administration and node communication: admin control is
port +16; regular node backends start at +1100, their controls at +1200, and WA uses
+1164/+1264. Port +100 stays free, so Steam 27016 and the Direct Transport default 27116 fit
together (nodes on 28116+, controls on 28216+, WA on 28180/28280). Keep these ports
free on the selected machines and allow internal traffic over the LAN/VPN.
Known cluster assignments are checked; external services and firewall rules still
need verification on the target machines. Only the player port should be public.

## Durable preparation and plugin contract

`ClusterSetup/<id>` records the immutable request, copied profile/world, verified
plugin export, conversion receipts, activation receipt and progress. Retrying uses
the same inputs; changing a bound request requires a new cluster ID. An interrupted
setup exposes **Resume guided setup** on its cluster page. API retries use a new
idempotency key after a failed attempt; reusing a key returns that attempt's result.
Source templates and profiles are preserved. The cluster receives its own profile
copy, and remains stopped after activation.

Once the runtime snapshot and Workshop payload are frozen, `prepared-inputs.json`
records the approved deployment inventory, exact mod versions and files, resolved
mod profile, canonical plugin settings and copied profile hash. Resume verifies
this checkpoint and the selected release/dependencies, then continues with local
installation verification, world conversion and distribution. It does not update
the runtime, query Workshop, rebuild plugins or freeze dependencies again. The
world conversion and activation receipts still skip their completed steps. The
checkpoint and temporary mod payload are removed after successful activation.

The setup form keeps a bound request read-only while it can be resumed. After a
failed attempt, inputs remain bound and visible so an administrator can reconnect
the hosts and resume. **Discard setup** ends an unfinished setup so the operator can
revise inputs under a new ID: without a registration its workspace is removed and the
ID is free again; a registered cluster keeps its registration and the setup is marked
"Setup discarded" and cannot be resumed. Failures do not clear the form.

Only one setup runs at a time. While one is running, interrupted or failed, the
dashboard and `ClusterSetupService` refuse a setup with another ID, and `/clusters/new`
opens the unfinished setup for every admin. Settings entered before deployment are a
single shared draft on the server (`ClusterSetup/draft.json`, `ClusterSetupDraftStore`)
with a revision: every admin edits the same draft, a save based on an older revision is
not applied, and deployment clears it.
The fleet overview (`fleet.overview`, `FleetDashboard.ClusterSetup`) reports this shared
setup to every admin with cluster-management and config-editing permission who may manage
its cluster ID: an unfinished deployment first, otherwise the draft. The dashboard shows it
as **Cluster setup in progress** with a resume link, independent of the per-browser
first-setup state, and it cannot be skipped there; it ends when the setup finishes or is
discarded.
A resumed setup opens **Configure and deploy**, including when a selected host is
offline. The enrollment step remains available to repair connections; placement
stays bound to the original request.
Removed IDs remain reserved while their Host state and operation history exist.

Interrupted status retains `failedPhase` as well as the error. The UI shows the
failed phase and preserves line breaks in verification details; the service log
includes the exception. A deployment inventory mismatch reports the inspected
locations, counts of missing/unexpected/changed files, and up to ten named files
with expected and actual SHA-256, byte count and executable flag. Remaining
mismatches are counted. Fix the reported cause and resume the same cluster;
deleting its registration is not a recovery step. Verification never accepts
changed bytes or silently changes the approved pins.

Before the preparation checkpoint exists, guided setup updates managed Magnetar and checks its
PluginSdk against the selected cluster release. A cluster release records the
`pluginSdkContract` (`major.minor`) of the SDK it was built against, and Magnetar's
`PluginSdk.dll` declares its own in the `PluginSdkContract` assembly metadata. The
release runs on a Magnetar with the same major and an equal or higher minor, so a
Magnetar release without a public SDK API change needs no new cluster release. When
either side declares no contract, the exact `pluginSdkSha256` pin has to match
instead. `ClusterDeploymentFiles.PluginSdkMismatch` makes this decision for guided
setup, the update panel and deployment verification on every Host. When the selected
release doesn't fit, setup downloads the latest cluster release and selects it if
the installed Magnetar satisfies its pin.
Selection clears the previous dependency snapshot; a plugin export made with an older
SDK is prepared again. If no compatible release is published, setup stops with both
contracts or hashes in the error and can be resumed after publication. Activated deployments keep
their frozen runtime and use the separate cluster update workflow.
Profile and content staging on an activated cluster exports the plugins with the installed
Magnetar too. When that Magnetar is no longer the snapshot's, staging freezes it into the new
snapshot in place of the old one if both it and the selected release declare a PluginSdk
contract and its contract satisfies the release's. Otherwise staging stops and asks for a
matching cluster release. Either way the exported plugins and the frozen Magnetar must have the
same PluginSdk hash.

Preparation reuses Magnetar's existing loader profile: Quasar writes
`Profiles/Current.xml` in its isolated preparation configuration directory and passes
its absolute path explicitly through `-profile <file>`. That
profile selects plugins and source versions; the separate preparation command
exports their compiled bundles and SDK configuration schemas/defaults. Selecting
a profile alone does not produce the canonical values required by managed readiness.
World configuration edits during preparation use a disposable copy, preserving the
pinned source world and its receipt across retries.

Magnetar's exporter always includes `direct-transport`. Guided setup resolves its
commit-pinned Magnetar Hub entry, even when the selected standalone profile or the
global developer-folder catalog also contains a `direct-transport` checkout. Quasar
leaves that developer source out of the disposable preparation configuration so it
cannot shadow the hub entry. The resulting compiled Direct Transport bundle is then
frozen with the other cluster dependencies. Standalone developer-folder settings are
left intact. A failed setup can be resumed with a new idempotency key.

The exporter owns plugin compilation, source provenance, dependency/native-asset
capture and canonical SDK defaults. Quasar does not inspect Magnetar's private
compiler caches. The exporter supports concrete public SDK configuration properties
with public parameterless constructors. Private-only, ambiguous, or game-dependent
configuration declarations fail explicitly; existing-server conversion can instead
use its reviewed live Agent snapshot. Fresh setup uses SDK defaults, not settings
from an unrelated running server. All regular/WA/replacement nodes receive the same
common bundles and canonical values; shipped cluster role plugins remain untouched.

Quasar verifies both the exporter SDK hash and the cluster package's SDK pin. Release
order: merge/release Magnetar's exporter, produce the matching verified cluster
package, then test the Quasar prerelease. A newer Magnetar release can change SDK
bytes even without an API change, so package publication must follow it. No release
binaries are patched to bypass this check.

## Ownership, credentials and transport

Hosts listen on loopback. An authenticated outbound WebSocket connects each Host to
Quasar, and each HTTP command connection gets a separate streaming tunnel. Host
identity and pending tunnel IDs are checked independently; disconnects close pending
commands, and reconnects restore control. Long file transfers retain streaming and
existing content verification. Gateway control remains a direct LAN/VPN connection
from Quasar; the tunnel is for Host control only.

The Linux worker archive includes its matching Host executable. Host publishing
embeds native runtime libraries so the installer can deploy that executable alone.
Enrollment downloads expire after 15 minutes and are single-use; issuing a replacement
invalidates the previous ticket. Installation stages files before publication.
Reinstalling the same registration verifies its identity and credentials, keeps its
configuration and state, and atomically replaces a different Host binary. It restarts
only the Host systemd unit; a failed restart restores the previous binary. New
enrollments install a separate systemd update timer. It uses the enrollment credential
over the configured HTTPS Quasar origin (loopback HTTP is also allowed), verifies the
downloaded binary's size and SHA-256, and rolls back if the Host cannot stay active.
Quasar installs this timer automatically for older local enrollments on startup.
Older remote enrollments need one final reinstall because their existing Host has no
updater and Quasar does not retain SSH credentials. A page reload can select an
existing registration and generate a new ticket or retry SSH for that migration.

Machine and cluster credentials are generated automatically, encrypted with Quasar
Data Protection centrally, and stored in private Host files. Preserve Quasar's Data
Protection keys with its encrypted credentials when backing up or moving the control
plane. Host credential installation is idempotent and rejects changed secrets or a
changed executor roster for this setup. Child processes receive only their explicitly
referenced secrets, not inherited Host enrollment or unrelated cluster credentials.

The systemd unit uses `KillMode=process`: restarting the Host preserves its managed
Gateway/node processes for adoption. Quasar outages do not stop them. Stop clusters
through their lifecycle controls before intentionally removing a Host installation.

At logout or machine shutdown systemd tears down the user manager and kills whatever
the Host unit left running. To save first, installation adds
`quasar-host-<id>-stop.service`. It is ordered after the Host unit, so systemd stops it
first, and its `ExecStop` runs `Quasar.Host stop-clusters`. That asks every local
Gateway to shut its cluster down (30 s drain grace) and waits up to 105 s. A Host
restart or update does not touch this unit, and installation only ever starts it,
because stopping it shuts the clusters down.

systemd gives `user@.service` 120 s to stop by default, enough for this. Ubuntu ships
`/usr/lib/systemd/system/user@.service.d/timeout.conf` with `TimeoutStopSec=5`, which
kills the clusters before the save. Drop-ins apply in file name order, so override it
with a file of the same name, `/etc/systemd/system/user@.service.d/timeout.conf`,
holding `[Service]` and `TimeoutStopSec=150`, then run `systemctl daemon-reload`. The
Host checks lingering, the stop unit and this timeout, and the enrollment page shows
what is wrong.

After the machine is back, the Gateway restarts in the Down phase, because a process
restart never undoes a shutdown. When the cluster's goal is On, the reconciler starts
the next generation, as Stop and Start would, but only after a clean shutdown and once
the Host has restarted. A Down cluster that does not meet both conditions waits for an
operator.

## API

Cluster setup retains cluster scope checks and requires cluster-manage plus
configuration-edit permission:

- `POST /api/v1/clusters/setup` with `Idempotency-Key` and a `ClusterSetupRequest`.
- `GET /api/v1/clusters/{id}/setup` for persisted progress and the original request.

Machine enrollment requires security-administration permission:

- `GET /api/v1/host-enrollment` lists registrations and connection state.
- `POST /api/v1/host-enrollment` registers ID, display name, private address and
  optional loopback command port (default 18400).
- `DELETE /api/v1/host-enrollment/{host}` removes an unused remote enrollment,
  revokes its credential and outstanding enrollment commands, and closes its
  live control/data tunnels. It returns 204, 404 for an unknown host, or 409 if
  the local executor, an in-progress setup or a cluster reference prevents removal.
- `POST /api/v1/host-enrollment/{host}/ticket` with `quasarUrl` returns an enrollment command.
- `POST /api/v1/host-enrollment/{host}/ssh` accepts `quasarUrl` and
  `ssh: { address, user, port, identityFile }`. The optional key path is on Quasar.

The ticket download and Host WebSocket endpoints use their own bearer credentials;
normal browser/API authentication is insufficient for these machine channels.
`GET /api/v1/hosts/{host}/update` and `/update/binary` use that same Host credential
to advertise and stream the active Quasar release's Host executable.

## Existing and stale registrations

Security administrators can choose **Remove enrollment** on the **Hosts** row or
select an existing registration under **Add host machine** and remove it there.
The setup wizard uses the same enrollment controls. Removal works while a Host
is offline, so an abandoned installation does not reserve its ID or address.
The confirmation explains that installed Host files, systemd units and remote
data remain. No remote process is stopped or uninstalled. The local executor
cannot be removed this way. A remote host referenced by a cluster's gateway,
preparation, active/previous deployment or update must have those references
removed first; in-progress guided setup also blocks removal.

Reusing the ID generates a new credential. Previously downloaded packages and
commands cannot authenticate it. An existing remote installation keeps its old
credential and the installer refuses to overwrite it; preserve its data and use
a fresh Host ID/directory for a new installation, or remove the old installation
after stopping its clusters safely.

Release-fetch failures identify the GitHub repository (`CometWorks/cluster`), the
resource being fetched (release metadata, checksums or package archive), and the HTTP
status. A 404 can mean a missing release or insufficient access to a private repository;
check **Updates → GitHub token** and its repository access before retrying setup.
The no-scope token recommended for public update checks cannot read private releases.
Authentication, rate-limit, connectivity and timeout errors provide their own recovery
guidance. These errors occur during package retrieval, before world preparation or
cluster activation. Existing saved failure messages change on the next setup attempt
after installing a build containing this diagnostic improvement.

Registration explains the Cluster Registry admin HTTP URL and environment-variable credential
reference; it does not provision cluster services. Unreachable errors identify the endpoint.
The Delete dialog also offers explicitly confirmed **Forget registration**, requiring
the exact cluster ID. This archives the registration and stops Quasar managing it;
remote processes and data remain untouched. Removed IDs are reserved, including
case variants, to prevent accidental adoption of retained Host/operation state.
Normal deletion still requires verified stopped managed processes.

The local `dev` registration was inspected on 2026-09-20: legacy Gateway bundle,
goal On, no active managed deployment, and a local Host endpoint with no running Host.
It has not been edited or removed. The previous verification deployment remains removed.

## Acceptance still required

Focused tests cover enrollment auth, expiry/replay, private-address placement,
streamed HTTP tunnels, disconnection, deletion/forget, deployment identity and route
permissions. Host self-tests cover immutable credentials and child-secret isolation.
Magnetar's exporter was exercised with fresh hub downloads and the actual Quasar Agent;
Quasar's bundle validator accepted those outputs. This does not establish full
provisioning acceptance. After matching releases exist, verify a fresh world and
selected configurable plugins through managed Serving, both remote installation
methods on real machines, reconnect/adoption, setup resume, and firewall diagnostics.
No Quasar service or live cluster was launched for this implementation.

## Cluster profiles and cluster-supplied plugins

`QuasarConfigProfile.ClusterProfile` marks a profile for clusters
(`QuasarClusterProfileRules`). Profile choices filter by kind on the server:
cluster setup and the cluster profile setting list cluster profiles; the server
editor, first-setup guide, world import and the standalone side of a conversion
list the others. The profile a server or cluster already uses stays listed.
`ClusterSetupService` refuses a new setup with an unmarked profile, staging refuses
another unmarked profile, and server saves refuse a newly chosen cluster profile.

The cluster package ships Direct Transport, Concealment (`C88741F0-…`), Cluster
Node and World Authority. `ExportProfilePluginsAsync` leaves them out of the
Magnetar export, because `magnetar_config.write_config` refuses common plugins
with those IDs ("extra plugins cannot replace required infrastructure"). Earlier
releases exported a profile's Concealment; on resume, `PrepareInputsAsync` sees a
supplied plugin under `plugins/CommonPlugins`, deletes the unpublished
`prepared-inputs.json` and `plugin-export.json` receipts, exports again and
refreezes the dependency snapshot. An automatic conversion plan with such an
export is planned again the same way.
