# Guided cluster setup

How to create a managed cluster with the **Set up cluster** wizard: the local Host on the Quasar machine, enrolling other host machines and installing the Host executor there (enrollment command, SSH or manual package), the prerequisites, what the wizard checks and what its error messages mean. For cluster operation after setup see [Clusters](Clusters.md); for the Host executor itself see [Cluster hosts](ClusterHosts.md).

Only one cluster setup runs at a time, and all admins share it. The settings entered before deployment are stored on the Quasar server, so every admin who opens **Set up cluster** sees and edits the same setup, and leaving or reloading the page keeps them. Once deployed, the setup stays open on that page for every admin until it finishes or someone discards it. Until then, the Dashboard of every admin who may manage it shows a **Cluster setup in progress** panel that links to it. During a guided deployment, the dashboard adds a resume link to the browser address. Quasar continues the operation when the browser disconnects. Reopening the page or the link restores the selected placement, runtime progress and any reported failure.

## Before you start

Quasar side:

- Quasar runs on Linux x64 from a published release. The release package ships the Host executor as `Host/Quasar.Host` next to the Quasar executable; a plain development build has none and enrollment fails with "This Quasar build does not include the Host installer (…)". For a development build, set `QUASAR_HOST_BINARY` to a published single-file `Quasar.Host`.
- Internet access to GitHub for cluster releases. Public `CometWorks/cluster` releases need no token. An optional token in **Updates → GitHub token** raises rate limits; private releases require repository read access.
- The managed Dedicated Server, Magnetar and SteamCMD (Quasar installs and updates them; see [Updates](Updates.md)). The installed Magnetar must support managed plugin preparation (`-prepareManaged`).
- A published cluster release that runs on the installed Magnetar's PluginSdk: same PluginSdk contract major and an equal or higher minor on the Magnetar side. For a release or Magnetar without a contract version, the exact PluginSdk build has to match.
- `dotnet` with the .NET 10 runtime on the Quasar machine, because Quasar runs the release's world converter (`MagnetarWorld.dll`) with `dotnet`. The Linux installer's [private .NET runtime](InstallLinux.md#private-net-10-runtime) works too.
- A world template and a [cluster profile](ConfigProfiles.md#cluster-profiles): a configuration profile with **Cluster profile** turned on. The profile's administrators must be numeric SteamID64 values and max players must be at least 2.
- If the profile has Workshop mods: a Steam Web API key in the Steam Workshop settings (**Configs → Mods → Add API Key**), because setup resolves the mods' dependencies. Without mods no key is needed.
- Roles: cluster manage and configuration editing (Editor or Admin) to run setup; security administration (Admin) to enroll host machines. Without Admin the wizard says "A security administrator must enroll host machines. You can continue with an existing connected host machine."

Host machine side (each machine that runs cluster processes):

- Linux x64.
- The .NET 10 runtime (`dotnet --list-runtimes` must list `Microsoft.NETCore.App 10.x`). The Gateway and world tools need it.
- Python 3 and util-linux (`flock`). The automatic installer installs them with `apt-get`, `dnf`, `yum` or `pacman` when it runs as root or has passwordless sudo.
- A working systemd user session for automatic installation. The manual package works without systemd.
- A private LAN/VPN IP address that the other host machines and Quasar can reach.
- An HTTPS address of Quasar that the machine can reach. Only an installation on the Quasar machine itself may use plain HTTP on loopback.

## Enroll host machines

Open **Hosts** (nav group "Infrastructure & tools") and choose **Add host machine** (`/hosts/enroll`), or expand **Add host machine** inside the wizard's **Host enrollment** step. Both use the same form:

| Field | Rules |
| --- | --- |
| Registration | **New host machine**, or an existing one to resume or update its Host executor. |
| Host machine ID | Lowercase letter first, then lowercase letters, digits and hyphens, up to 63 characters. Permanent. |
| Host machine name | Display name. A blank name gets a generated suggestion. |
| Cluster network IP address | A private IP: `10.x`, `172.16.x` to `172.31.x`, `192.168.x`, an IPv6 ULA (`fc00::/7`), or loopback. Use `127.0.0.1` only for a cluster entirely on the Quasar machine. |
| Quasar address reachable by this host machine | The Quasar origin, for example `https://quasar.example.com`, with no path or query. HTTP is allowed only on loopback. The one exception to "no path" is the exact enrolled Nebula panel URL, `https://dash.se-servers.net/<panel>/` with the trailing slash (see [Hosted access](HostedPanel.md)). |
| Installation method | **Run an enrollment command on the host machine** (default), **Install over SSH**, **Download package for manual installation**. |

A Host on another machine connects to Quasar's [machine endpoints](AccessControl.md#machine-endpoints), which by default accept only the Quasar machine itself. Before you enroll it, add the host machine's address (or its private subnet) to `Quasar:MachineEndpoints:AllowedSources` and the Quasar address it uses to `AllowedHosts`. Otherwise the enrollment download and the Host connection get 403. The local Host needs no entry.

Registration validation errors:

- "Use a lowercase Host machine ID, a private IP address and a control port from 1024 to 65535."
- "A host machine with this ID is already registered."
- "This host machine address and Host executor control port are already registered. Resume the existing enrollment."
- "Use an HTTPS Quasar control address. HTTP is permitted only for loopback setup."
- "Use a root Quasar control address or its exact enrolled Nebula panel URL, including the trailing slash."

Each enrollment gets a Host executor control port (default 18400, loopback only on the host machine) and a generated credential. The Host executor connects out to Quasar; you do not open any inbound port for it.

To cancel an unfinished enrollment, select its registration and choose **Remove enrollment**, or use that action on its **Hosts** row. This revokes access and frees the ID/address without deleting remote files or stopping processes. Quasar refuses removal of the local executor or hosts used by setup or cluster definitions. See [Remove an enrollment](ClusterHosts.md#remove-an-enrollment).

### The local Host on this PC

The Quasar machine needs no enrollment. On Linux x64 every Quasar install has a local Host executor with ID `local` and the name "<host name> (this PC)". Quasar registers it at its first start, with a private LAN/VPN address of the machine (or `127.0.0.1` if it has none) and a free loopback control port from 18401 up. The registration doesn't appear in the **Registration** list of the enrollment form.

Quasar runs `Quasar.Host` from its own release and keeps the Host's files in `<install root>/LocalHost/`. Nothing goes into the home folder and no systemd unit is installed for it. Quasar starts the Host when the Hosts page or cluster setup is opened, when Quasar needs it for a cluster, and at Quasar start when a cluster is deployed on this PC. Details are in [Cluster hosts](ClusterHosts.md#the-local-host).

The wizard lists available machines as **Connected** or **Offline** and enables
continuation when one is connected. The Hosts page shows machine connections and
configured clusters. Both show actionable errors; automatic local setup needs no
admin action.

### Run an enrollment command

**Generate enrollment command** shows a one-line shell command. Run it on the host machine as the account that will own the cluster processes. The command downloads the installer script with a one-time bearer secret and runs it with `bash`. It expires after 15 minutes, works once, and generating a new one cancels the previous one. Treat it as a password.

### Install over SSH

Fields: **SSH address**, **SSH username**, **SSH port** (default 22) and an optional **SSH private key file** path on the Quasar machine. Quasar runs `ssh -T -o BatchMode=yes -o StrictHostKeyChecking=yes -o ConnectTimeout=20` as the Quasar service user and pipes the installer into `bash -s`. Requirements:

- Key or SSH agent login. Password login is not supported.
- The remote host key must already be in the Quasar user's `known_hosts`. Quasar never disables host key checking.
- The Quasar address must not be loopback: "An SSH-installed Host needs a Quasar HTTPS address reachable from that machine; localhost points to the remote machine itself."
- A bad username, address or port gives "SSH requires a valid machine address, login name and port."; a missing key file gives "SSH identity file must exist on the Quasar machine."

### Download package for manual installation

**Prepare manual enrollment**, then **Download manual host package** gives `quasar-host-<id>.zip` with `Quasar.Host`, `host.json`, `state/credentials.json` and `README.txt`. The package holds the machine's credential; keep it private. On the host machine:

```bash
chmod 700 Quasar.Host
chmod 600 host.json state/credentials.json
./Quasar.Host run --config host.json
```

Keep it running with your own service manager. Before shutdown, have the service manager run `./Quasar.Host stop-clusters --config host.json` while `Quasar.Host` still runs, and allow it 110 seconds; otherwise the clusters are killed without a save. You install Python 3, util-linux and .NET 10 yourself and you update the binary yourself.

### What the automatic installer does

The command and SSH methods run the same script. It:

1. Checks Linux x64, a working systemd user session, Python 3, `flock` and the .NET 10 runtime.
2. Installs into `~/.local/share/Quasar/Hosts/<id>/` with `Quasar.Host`, `host.json`, `state/credentials.json` and `bin/host-update.py`.
3. Writes systemd user units `quasar-host-<id>.service`, `quasar-host-<id>-update.service`, `quasar-host-<id>-update.timer` and `quasar-host-<id>-stop.service`, and enables them.
4. Enables user lingering (`loginctl enable-linger`) when allowed, so the Host keeps running after logout. Otherwise it prints "Could not enable user lingering; run: sudo loginctl enable-linger <user>".
5. Prints "Quasar Host installed or updated."

Running it again for the same enrollment keeps `host.json`, credentials and state, replaces the binary only if it differs, and restarts only the Host unit (cluster processes keep running). A failed restart restores the previous binary. Details in [Cluster hosts](ClusterHosts.md).

### Check the connection

During enrollment the bar advances through registration, the selected installation or ticket request, and the connection check. A registered host skips registration.

The form shows "Host executor connected. It is ready for cluster placement." once the Host connects, or "Waiting for this Host executor to connect. Check its service log if installation has finished." Enrollment alone does not make a machine usable; the Host must connect. The form also lists warnings the Host reports, such as lingering being off, a missing stop unit, or a too short systemd stop timeout. See [Cluster hosts](ClusterHosts.md#shutdown-and-logout).

## Create the cluster

Open **New server → Cluster** on the Dashboard or Servers page (`/clusters/new`, tab **Create and deploy**). The Cluster choice requires cluster-management permission and Quasar running on Linux; elsewhere it is disabled with "Cluster setup requires Quasar running on Linux. Use Single Magnetar on Windows."

Each step header shows its position, **Step 1/2** and **Step 2/2**.

**Step 1, Host enrollment.** Lists enrolled host machines with **Connected** or **Offline**. **Continue to cluster configuration** is enabled once at least one host machine is connected ("Waiting for a host machine to connect. You can continue when a machine shows Connected.").

**Step 2, Configure and deploy.**

| Field | Rules |
| --- | --- |
| Cluster ID | 1 to 64 letters, digits, hyphens or underscores. Permanent. A removed ID cannot be reused. |
| Server name | Shown to players and in Quasar. |
| World template | Quasar converts a copy; the template is not changed. |
| Configuration profile | Game settings, mods and plugin selection. Only cluster profiles are listed. Quasar copies it to a new cluster profile "<Server name> (cluster)". Plugins the cluster ships itself (Direct Transport, Concealment, Cluster Node, World Authority) are left out of the cluster's plugin set. |
| Enable the Bugfixes and Performance server plugins (recommended) | On by default. Adds the Magnetar Hub plugins Bugfixes (`bugfixes`) and Performance (`454B0F55-C727-4DAB-B1A9-5AE6050A0932`) at their current hub commit and with their default settings to the cluster's copy of the profile, when the profile lacks them. The selected profile is not changed. The caption names what will be added, or says the profile already has them or had them turned off before. Unticking asks for confirmation before skipping missing additions. **Keep enabled** or dismissing keeps the option on; **Skip recommended plugins** confirms the opt-out. Plugins already in the profile remain selected. To keep only one, leave it ticked and remove the other from the cluster's profile later. |
| Host machines | Tick each machine and set **Regular nodes**, 1 to 32 per machine, at least 2 and at most 254 in total. |
| Hot spares | How many hot spares the cluster has, 1 by default. A hot spare runs warm and holds nothing; when a node crashes the cluster moves that node's partitions to a spare at once, and the crashed node restarts as the new spare. Quasar only sets the count: it adds that many spare nodes, from the Gateway host machine on, at most 32 nodes per machine. With 0 the page warns that a crashed node's partitions reload on the remaining nodes. Hot spares need a cluster release that supports them; with an older release setup stops with "This cluster release does not support hot spares". |
| Cluster Gateway and World Authority host machine | One of the selected machines. Players connect to it. It also runs the Cluster Registry and the World Authority. |
| Public server port | UDP, 1024 to 64000, default 28000. |

**Create and deploy cluster** stays disabled until every selected host machine is connected and the fields are valid. Below the disabled button, "Create and deploy cluster is unavailable until:" lists each missing item, for example a world template or cluster profile to create first, a host machine to select or connect, too few regular nodes, or an unfinished setup to resume or discard. On success the page returns to the Dashboard and the cluster stays stopped; choose **Start** on its card or page.

The settings in this step are a shared draft. The caption above the fields says "These settings are shared: every admin who opens this page sees and edits the same setup." and who changed them last. Changes appear on other admins' pages within a few seconds. If two admins change the setup at the same moment, the later change is not saved and that page shows "Another admin changed this setup at the same time. Their settings are shown; make your change again if it is still needed." **Discard draft** clears the entered settings for everyone, after confirmation.

Several host machines need distinct addresses that can reach each other, and none may be loopback. Quasar must also reach the Cluster Registry admin port on the Gateway machine.

### Ports

Setup reserves P through P+16, P+200 through P+215 and P+1100 through P+1264 on the selected machines. P+100 stays free for an optional Direct Transport frontend. Allow only P (UDP) through the public firewall; keep the rest on the LAN/VPN.

| Port | Use |
| --- | --- |
| P | Public server port (UDP, players) |
| P+16 | Cluster Registry admin endpoint (`http://<gateway address>:P+16`) |
| P+200 and up | Multi-region clusters only: one TCP port per region relay on the Gateway machine, where that relay connects to the Registry over the VPN |
| P+1100 and up | Regular node backends, one per node on each machine |
| P+1200 and up | Regular node controls |
| P+1164 | World Authority backend |
| P+1264 | World Authority control |

Setup refuses a port range that overlaps a local standalone server, another Cluster Gateway, another cluster's nodes or a range reserved by an automatic conversion on the same machines. It cannot see other software or firewall rules on the machines.

### Multi-region clusters

With more than one host machine selected, step 2 shows **Run host machines in more than one region (multi-region cluster)**. Use it when the machines are far apart, for example one in Europe and one in the US, joined by a VPN. Each region gets its own relay, so its players connect to a machine near them and list the cluster under their own server list entry. The cluster's design is in `Plan/MultiRegion.md` of the clustering plan.

| Field | Rules |
| --- | --- |
| Region | Per host machine. 1 to 16 lowercase letters, digits or hyphens, starting with a letter, like `eu` or `us-east`. The Gateway machine's region is the home region. |
| Relay | Every region outside the home region needs exactly one machine that runs its relay. The Gateway machine runs the home region's relay (the Gateway itself); no other machine there runs one. |
| Steam port | Of a region relay, 1024 to 65535, default 27016. Not a node port of that machine. Empty for a relay without a Steam entry, which players reach over Direct Transport only. The Gateway keeps the public server port P. |
| Public address | Optional. The relay's public IP address, used for the duplicate check below. |
| Server name | Optional. Defaults to the server name for the Gateway and to "<Server name> <REGION>" for a region relay. Two relays cannot use the same name. |
| Reserved for <REGION> | Player slots kept free for players who join through that region's relay. All reserves together must fit the player cap. |
| RTT between regions (ms) | 0 to 2000. The cluster sizes its cross-host timeouts on at least this. 0 for a LAN. |
| VPN MTU | 576 to 9000, or 0 for the cluster's default. |
| Link-loss hold (s) | 10 to 3600, default 180. How long a region machine keeps its partitions while its link to the Gateway machine is down. After that the Gateway machine takes them over from the last saves. |
| Region notice | Optional. **Send region notices to players** (on by default), the notice delay (30 s), the repeat interval (600 s), the reconnect grace (120 s) and the away, back, paused and resumed chat texts. The away text may name the region with `{region}`. An empty field keeps the cluster's default and stays out of the specification's `regionNotice`. |

Two Steam entries on the same public address and port drop each other from the server browser (SE-2088). Setup refuses two relays with the same Steam port unless both have different public addresses. **Check regions** also asks each relay's public address and Steam port for server info. If a server already answers there, it shows a warning; setup can still continue, for example when that server is the one being replaced.

**Check regions** also lists the firewall rules the layout needs. Quasar does not change firewall rules. Each relay's Steam port must be open for UDP from anywhere. The relay ports from P+200 on the Gateway machine and the node ports of every machine must be reachable from the other machines over the VPN only.

A running cluster gains or loses region hosts later without a new setup: see [Adding and removing region hosts](Clusters.md#adding-and-removing-region-hosts). The Gateway machine chosen here is the cluster's main host for good. It holds the World Authority, the main Gateway and the registry database, and it can't be removed or replaced.

A multi-region layout needs a cluster release that supports regions (`"regions": 1` in `cli/deployment-capabilities.json`) and an updated Quasar.Host on every relay machine. Otherwise setup stops with a message naming what is missing. Setup copies `steamclient.so` to every machine that runs a Steam relay, not only the Gateway machine.

## What setup does

Keep Bugfixes and Performance enabled for production clusters. Bugfixes fixes known
game crashes, including a Havok physics crash. Performance reduces CPU overhead
and simulation pauses on each node. A node crash or prolonged stall can interrupt
players and force partition recovery; unsaved progress may be lost. Setup explains
these risks beside the option and in its opt-out confirmation. Skip additions only
for deliberate compatibility testing or troubleshooting. Skipped defaults are not
added automatically later; add them manually to the cluster's profile if needed.

The deployment panel shows **Stage N of 10**, the current activity and elapsed time. The bar advances as stages finish. During provisioning, a download can also report its own percentage. Resuming verifies saved work and can skip stages. If setup is interrupted, the panel identifies the stage that needs attention.

1. "Checking cluster hosts": each selected Host executor must answer with its enrolled identity and the required capabilities.
2. "Provisioning Dedicated Server and Magnetar": installs or updates the managed runtime. An installed DS gets `app_update` as the **Dedicated Server update on launch** mode says (see [Updates](Updates.md#dedicated-server-updates)), and a failed update stops setup. Quasar also checks for a compatible cluster release during this stage. It downloads and selects the latest cluster release if the selected one cannot run on the installed PluginSdk. A release that names the game version it was built for (`spaceEngineersVersion` in `cli/deployment-capabilities.json`) must match the installed DS, or setup stops.
3. Quasar prepares the source world, then stages the profile's Workshop mods. It resolves the mods' dependencies and downloads the current version of each mod with the managed SteamCMD, the same way **Stage profile changes** does (see [Mods and content updates](Clusters.md#mods-and-content-updates)). Every cluster profile includes MagnetarMod. Quasar pins its Workshop version during staging, including when it is the only mod.
4. "Preparing identical plugins and canonical configuration": runs Magnetar's managed exporter on a disposable copy, without starting a game server. Plugins start with their SDK default settings.
5. "Freezing the common runtime snapshot": copies DS, Content, Magnetar, Direct Transport and the common plugins into a pinned dependency snapshot. It leaves out what a server running from the installed DS writes itself: `DedicatedServer64/ProfileOptimization` (the .NET runtime's JIT profile) and `Content/Workshop`. A snapshot is named by the hash of its files, so every cluster set up from the same runtime and plugins uses the same one. When that snapshot already exists, setup verifies it instead of copying again. A resume that finds the snapshot already selected shows "Verifying the frozen runtime snapshot" here.
6. "Verifying the pinned deployment installation", then "Converting a copy of the world": splits the world with the release's converter.
7. "Packaging verified setup inputs": packs the split world, the installation and the staged mods for transfer.
8. "Distributing verified files and generated credentials": generates the admin, join and per-Host executor credentials, installs them on each Host, sends `steamclient.so` to the Gateway Host and to every region relay Host with a Steam port, and transfers the installation, the world and the staged mods.
9. Each host prepares the stopped cluster and returns its deployment revision. The revisions must agree.
10. Quasar activates the deployment and checks the host attachments. **Ready to start** confirms that the activated Gateway is stopped.

Quasar generates all credentials. You do not set any environment variable for a guided cluster.

### steamclient.so

The Gateway's Steam frontend needs Valve's `steamclient.so`. Setup copies it from Quasar's managed SteamCMD (`linux64/steamclient.so`) or from the Quasar user's `~/.steam/sdk64/` to the Host's `state/steamclient/` folder, and the Host hands that folder to the Gateway through `LD_LIBRARY_PATH`. A Steam client on the Host account keeps its own `~/.steam/sdk64/steamclient.so`; the Host doesn't touch it. If Quasar has neither, setup continues and logs "steamclient.so was not found in Quasar's managed SteamCMD (linux64/steamclient.so). The Gateway's Steam frontend starts only if the Host account already has ~/.steam/sdk64/steamclient.so." Without it the Gateway exits at start with "Steam GameServer.Init failed".

## Resume and retry

Setup is durable. Its files live in `<install root>/ClusterSetup/<Cluster ID>/` (`request.json`, `status.json`, copied profile and world, plugin export, prepared-inputs checkpoint, activation receipt).

- After a failure the status shows "Setup interrupted during: <phase>" and the error details. The inputs stay locked. Keep the cluster, fix the cause (for example reconnect a Host) and choose **Resume setup**. Deleting the cluster is not needed for a retry. Older saved failures without a phase still show their error.
- "Deployment files do not match approved inputs" lists the inspected locations and the numbers of missing, unexpected and changed files. It names up to ten files and shows each file's expected and actual SHA-256, byte count and executable flag. Further differences are counted. Check the named files and anything writing into those folders; restore the approved files before resuming. The full exception and failed phase are also logged. Quasar does not accept changed files as new approved inputs.
- Once `prepared-inputs.json` exists, resume shows "Verifying prepared setup inputs" and verifies the selected release, dependency snapshot, copied profile and staged mod files. It reuses the exact runtime, plugin settings and mod versions without repeating runtime updates, Workshop requests, plugin builds or the freeze. World conversion and activation also reuse their completion receipts. Successful setup removes this checkpoint and its temporary mod payload.
- "A file changed while it was copied into content storage, nothing was stored: <path> ..." means something rewrote that file during the freeze, for example a DS or Magnetar update. Storage is not damaged. **Resume setup** pins the file again.
- "Content object does not match its verified pin: <path> ..." means a file already in content storage changed, which Quasar never does. Check the disk and anything else that writes there before you resume.
- When a file in a frozen dependency snapshot no longer matches its pin, Quasar repairs the snapshot. A file can be changed, missing or not listed in the snapshot. Quasar logs a warning that starts with "Provisioned dependency files changed in snapshot <hash>:" and names up to ten files with their pinned and found SHA-256, byte count and executable flag. It then restores each pinned file from a copy that still has the pinned bytes and removes the files the snapshot does not list. The copy can come from the snapshot's own file when only its mode changed, from content storage, from another snapshot or from the installed DS, Magnetar and plugins. Setup, resume, profile staging and the content check go on after the repair. Earlier Quasar versions refused the snapshot instead, and every later setup that used the same snapshot failed the same way.
- The cluster page of an unfinished setup shows **Resume guided setup**, which opens `/clusters/new?resume=<Cluster ID>`. Opening `/clusters/new` without a link also opens the unfinished setup, so every admin sees the same one.
- A new setup cannot start while another one is running, interrupted or failed. **Create and deploy cluster** lists "the unfinished setup of <name> is resumed and finished, or discarded" as the reason, and the server refuses it with "Cluster setup '<name>' (<ID>) has not finished. Resume or discard it before starting another." This also applies to the setup API.
- **Unfinished cluster setups** at the top of the tab lists any other unfinished setup (for example from before this rule) with its phase, error and **Running**, **Interrupted** or **Failed**. **Resume** or **Follow progress** opens it; **Discard** ends it.
- **Discard setup** ends the open setup after confirmation; it is not offered while setup is running. If setup had not registered the cluster yet, nothing reached a host machine: Quasar removes the setup files and the page says "The cluster ID <ID> can be used again." If the cluster is already registered, the setup is marked "Setup discarded" and can no longer be resumed; the registration stays in the cluster list until you delete it, and its ID stays reserved. To change the inputs of a setup, discard it and create a new one.
- Submitting a finished setup again only re-checks the Hosts.

Before the prepared-inputs checkpoint exists, resume also re-checks the PluginSdk: if Magnetar was updated in between and the selected cluster release no longer fits it, setup selects a newer compatible release. If Magnetar changed at all, it prepares the plugins again. After the checkpoint exists, setup uses the frozen runtime even if the live Magnetar installation updates.

## Setup errors

| Message | Cause and fix |
| --- | --- |
| "Host executor '<name>' lacks a required cluster capability. Update the Host executor (Quasar.Host) on that host machine, then resume setup." | The Host binary is older than this Quasar. Wait for its update timer (every 15 minutes) or reinstall it, then resume. |
| "Gateway Host cannot receive steamclient.so yet. …" | Same cause, on the Gateway Host. Older remote enrollments without the update timer need one reinstall from **Hosts → Add host machine**. |
| "Host executor '<name>' does not match its enrollment or has no executor identity." | Another Host answered on that registration. Check the machine and reinstall. |
| "Host executor '<name>' has not configured this cluster deployment. Resume setup after the Host executor is ready." | The Host has not applied the deployment yet. Resume. |
| "Cannot reach Host executor '<id>'. Start the Host executor (Quasar.Host) on that host machine and wait for it to reconnect before retrying." | The Host is offline. See [Cluster hosts](ClusterHosts.md#troubleshooting-connection-problems). |
| "Cluster release <v> cannot run on the installed Magnetar: it needs PluginSdk contract <x.y>, but Magnetar has <x.y>. …" | The cluster release and Magnetar have incompatible PluginSdk contracts. The message says whether a newer Magnetar or a cluster release built for the newer contract is needed. Update, or wait for that release, then resume. |
| "Cluster release <v> cannot run on the installed Magnetar: it was built against PluginSdk <hash>, but Magnetar has <hash> …" | The release or Magnetar declares no PluginSdk contract, so the exact PluginSdk build has to match, and no published cluster release matches the installed Magnetar yet. Wait for a matching release, then resume. |
| "Updating the Dedicated Server failed: SteamCMD failed updating the Dedicated Server (exit code <n>, 3 attempts). …" | SteamCMD could not update the managed DS, and setup would have frozen the old build. Quasar's log has SteamCMD's output. Fix the cause (network, disk space, missing 32-bit libraries) and resume, or set **Dedicated Server update on launch** to Skip to set up with the installed build. |
| "Cluster release <v> cannot run on the installed Dedicated Server: it is built for Space Engineers <x>, but the Dedicated Server is <y>. …" | The cluster release was built for another game version. Update the DS (**Check Dedicated Server** on the Updates page) or wait for a release built for it, then resume. |
| "The installed Magnetar release does not support managed plugin preparation. …" | Update Magnetar, then resume. No game server was started. |
| "Provisioned dependency files changed in snapshot <hash>: changed <path> (pinned SHA-256 …, found SHA-256 …); missing <path> …; unexpected <path> … No verified copy is left of <paths>. …" | A file in the frozen dependency snapshot under `ManagedRuntime/Tools/ClusterDependencies/<hash>/payload` changed, and no file with its pinned bytes is left to restore it from (see [Resume and retry](#resume-and-retry)). Quasar never writes into a frozen snapshot. Check the disk and anything else that writes under `ManagedRuntime`, for example a process running from those folders or a backup tool that restores files in place. Restore the named files, or make the installed DS and Magnetar match the snapshot again, then retry. For setup, Quasar compares the snapshot with the installed runtime that hashed to it, so this happens only when the named file changed on both sides. |
| "Magnetar preparation failed: …" | Magnetar's exporter failed, often a plugin that cannot build or has unsupported configuration. Read the message, fix the profile, resume. |
| "Could not … from GitHub repository CometWorks/cluster (HTTP 404). …" | Missing release or no access. Check the token in **Updates → GitHub token**. 401, 403 and 429 have their own guidance in the message. |
| "This cluster ID already belongs to an existing registration. Choose a new ID." | Pick another Cluster ID. |
| "This cluster ID was removed. …" | Removed IDs are reserved. Pick another, or [purge the deleted cluster](Clusters.md#purge-a-deleted-cluster). |
| "This setup is already bound to another request. Resume its original settings or choose a new cluster ID." | You changed inputs of an existing setup. Use **Discard setup**, then create a new one. |
| "Cluster setup '<name>' (<ID>) has not finished. Resume or discard it before starting another." | Only one setup runs at a time. Resume that setup, or discard it. Without access to that cluster the message is "Another cluster setup has not finished. An admin who can manage it must resume or discard it first." |
| "This setup was discarded. Choose a new cluster ID." | The registered cluster's setup was discarded. Delete the cluster if it is not needed and use a new ID. |
| "Setup is still running for this cluster. Wait for it to stop before discarding it." | A running setup cannot be discarded. Wait for it to finish or fail. |
| "Configuration profile cannot be used for a cluster: …" | Administrators must be SteamID64 numbers and max players at least 2. |
| "Profile <name> is not a cluster profile. Mark it as a cluster profile under Configs, or choose another." | Turn on **Cluster profile** for it under Configs. A setup that started earlier keeps its profile. |
| "Packaged preparation failed: … extra plugins cannot replace required infrastructure" | Earlier Quasar releases exported a profile's Concealment plugin next to the cluster's own. Update Quasar and choose **Resume setup**: it notices the old plugin export, prepares the plugins again without Concealment and freezes a new snapshot. Keep the cluster; do not discard the setup. |
| "Choose the Cluster Gateway host machine and distinct LAN/VPN addresses. Remote placements cannot use loopback addresses." | Two machines share an address, or a multi-machine cluster uses loopback. |
| "This port range overlaps …" | Choose another public server port. |
| "Install the .NET 10 runtime before enrolling this machine. Gateway and world tools require it." | Installer check on the host machine. |
| "A working systemd user session is required." | Use the manual package, or log in through a session with a systemd user manager. |
| "Install Python 3 and util-linux manually, or allow passwordless sudo for automatic tool installation." | Installer check on the host machine. |
| "Host installation failed: …" | The installer script failed; the rest of the message is its error output. Installer runs time out after 10 minutes. |

## API

- `POST /api/v1/clusters/setup` with an `Idempotency-Key` header and `{ "uniqueName", "displayName", "worldTemplateId", "configProfileId", "gatewayHost", "playerPort", "machines": [ { "hostId", "regularNodes" } ], "hotSpares", "defaultPlugins", "inGameWorldName" }`. `inGameWorldName` is the world name players see, `displayName` when left out. `hotSpares` defaults to 0 here; `defaultPlugins` defaults to `true` (Bugfixes and Performance, as the checkbox above). Needs cluster manage and configuration editing. After a failure, retry with a new key; reusing a key returns the earlier result.
- `GET` and `PUT /api/v1/config-profiles/{profileId}/plugins` read and replace a profile's plugin selection, `[ { "pluginId", "displayName", "selectedVersion" } ]`, where an empty `selectedVersion` means the hub's current commit. Reading needs view access, changing needs configuration editing. A cluster runs the new selection only after **Stage profile changes** (`config-profile-preparation`) and **Apply pending update**.
- `GET /api/v1/clusters/{id}/setup` returns the stored request and status.
- `GET /api/v1/host-enrollment` lists enrollments with `connected`. `POST /api/v1/host-enrollment` registers `{ "id", "name", "address", "commandPort" }` (default 18400).
- `DELETE /api/v1/host-enrollment/{host}` removes an unused remote enrollment and revokes its credential and outstanding commands. It requires security administration.
- `POST /api/v1/host-enrollment/{host}/ticket` with `{ "quasarUrl" }` returns the enrollment command; `/ssh` takes `{ "quasarUrl", "ssh": { "address", "user", "port", "identityFile" } }`; `GET /api/v1/host-enrollment/{host}/manual?quasarUrl=…` downloads the manual package. All need security administration.

## Sources
- `Quasar/Services/ClusterDependencyService.cs`
- `Shared/ClusterDeployment/ClusterContentStore.cs`
- `Quasar.Client/Pages/NewServerDialog.razor`
- `Quasar/Services/Plugins/QuasarFleetDashboardOperations.Editor.cs`
- `Quasar/Services/Plugins/QuasarFleetDashboardOperations.cs`
- `Quasar.Client/Pages/Home.razor`
- `Docs/ClusterGuidedSetupPlan.md`
- `Docs/ClusterTerminology.md`
- `Docs/Configuration.md`
- `Docs/BuildingAndDevelopment.md`
- `Quasar.Client/Components/SetupCluster.razor`
- `Quasar.Client/Fleet/SetupDashboard.cs`
- `Quasar/Services/ClusterRegions.cs`
- `Quasar.Client/Clusters/ClusterRegionEditor.razor`
- `Quasar/Services/ClusterSetupService.cs`
- `Quasar/Services/ClusterSetupDraftStore.cs`
- `Quasar/Services/Plugins/QuasarClusterSetupDashboardOperations.cs`
- `Quasar.Client/Pages/ClusterDetail.razor`
- `Quasar.Client/Components/HostEnrollmentForm.razor`
- `Quasar.Client/Components/HostMachines.razor`
- `Quasar.Client/Components/RemoveHostEnrollment.razor`
- `Quasar/Components/Layout/NavMenu.razor`
- `Quasar/Services/ClusterApi.cs`
- `Quasar/Services/ClusterSetupService.cs`
- `Quasar.Client/Configs/QuasarDefaultPlugins.cs`
- `Quasar/Services/ClusterConversionService.cs`
- `Quasar/Services/ClusterWorldConverter.cs`
- `Shared/ClusterDeployment/ClusterDeploymentFiles.cs`
- `Quasar/Services/ClusterHostCatalog.cs`
- `Quasar/Services/ClusterHostClient.cs`
- `Quasar/Services/ClusterHostEnrollmentApi.cs`
- `Quasar/Services/ClusterHostInstaller.cs`
- `Shared/Networking/QuasarControlAddress.cs`
- `scripts/package-linux-release.sh`
- `Quasar/Services/ClusterLocalHost.cs`
- `Quasar/Services/ClusterPackageService.cs`
- `Quasar/Services/ClusterReleaseMonitor.cs`
- `Quasar/Services/ClusterSteamClientLibrary.cs`
- `Quasar/Services/ClusterWorkshopModStager.cs`
- `Quasar/Program.cs`
- `Quasar.Ui.Abstractions/Components/Feedback/QuasarOperationLoader.razor`
- `Quasar/wwwroot/quasar-ui.css`
