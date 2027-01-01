# Quick Start

## Download

Grab the latest release from GitHub. Each release contains platform archives:

- **Linux** — `quasar-linux-x64.tar.gz`
- **Windows** — `quasar-win-x64.zip`

For cluster machines, extract `Host/` from the complete platform package into a
dedicated directory. Host has its own configuration and lifecycle. See
[Host packaging](BuildingAndDevelopment.md#cluster-host-release-package).

Quasar on Linux needs glibc 2.38 or newer (Debian 13, Ubuntu 24.04), the .NET 10
runtime (`install.sh` offers to install it), the CA certificates and the 32-bit
libraries of SteamCMD. On Debian and Ubuntu:

```bash
sudo apt update && sudo apt install ca-certificates lib32gcc-s1
```

See [Prerequisites](LinuxDeploymentAndUpdates.md#prerequisites).

Install the current complete package directly; no intermediate Quasar release is required. Preserve existing paths, accounts, settings, credentials and Data Protection keys when migrating to native services.

## Guided service installation

Extract the complete package, then open **Install.cmd** on Windows or
**Install.desktop** on Linux. Choose **Install** and approve UAC (Windows) or
polkit (Linux). Choose **Manual install** for terminal commands and custom settings.
The main application and updater are installed together. See
[installation](Installation.md) for defaults, prerequisites and migration.

## Run from the terminal (foreground)

**Linux**

```bash
tar -xzf quasar-linux-x64.tar.gz
cd Quasar
./Quasar serve
```

**Windows** (PowerShell or cmd)

```cmd
Expand-Archive quasar-win-x64.zip -DestinationPath C:\quasar
cd C:\quasar\Quasar
Quasar.exe serve
```

Quasar starts, opens `http://localhost:8080` in your browser, and prints log
output to the console. Press `Ctrl+C` to stop the launcher; on Linux a SIGTERM
(`kill <pid>`) stops it the same way. The UI **Shutdown
Quasar** action preserves game servers and stops Quasar, returning to
the terminal. Run `./Quasar serve` or `Quasar.exe serve` again when you want
the UI back. The web UI port is configurable — see
[Configuration](Configuration.md).

For an API-only automation worker, add `--headless`:

```bash
./Quasar serve --headless
curl http://127.0.0.1:8080/api/ready
./Quasar cluster list
```

This keeps the supervisor, APIs, background jobs, and agent socket active while
skipping Razor, UI plugins, branding, and static-file hosting.

## Run with Docker Compose

Quasar publishes `ghcr.io/cometworks/quasar` for Linux AMD64. Copy
`.env.example` to `.env`, set `QUASAR_ADMIN_STEAM_ID` to the first
administrator's SteamID64, then run:

```bash
docker compose pull
docker compose up -d
```

The manifest keeps all state in `./quasar-data` and passes additional `.env`
settings into the container. See [Docker Deployment](Docker.md) for networking,
configuration, version pinning, backup, and upgrade details.

## Set the first RBAC administrator from the CLI

Before signing in with Steam, create `rbac.json` in the Quasar install directory,
next to `appsettings.json`. Replace `YOUR_17_DIGIT_STEAM_ID` with the
administrator's SteamID64.

**Linux**

```bash
cd "$QUASAR_INSTALL_DIR"
cat > rbac.json <<'EOF'
{
  "subjectRoleMappings": [
    {
      "provider": "Steam",
      "subject": "YOUR_17_DIGIT_STEAM_ID",
      "roles": ["admin"]
    }
  ],
  "claimRoleMappings": [],
  "policyOverrides": {}
}
EOF
```

For the default user-service installation, the install directory is
`~/.local/share/Quasar`. If `QUASAR_INSTALL_DIR` is not set in the current
shell, `cd` to the directory where Quasar was extracted or installed instead.

**Windows** (PowerShell, run from the Quasar install directory)

```powershell
@'
{
  "subjectRoleMappings": [
    {
      "provider": "Steam",
      "subject": "YOUR_17_DIGIT_STEAM_ID",
      "roles": ["admin"]
    }
  ],
  "claimRoleMappings": [],
  "policyOverrides": {}
}
'@ | Set-Content -Encoding UTF8 .\rbac.json
```

Quasar watches `rbac.json`, so an already-running instance applies the mapping
without a restart. This RBAC administrator controls access to Quasar; it is
separate from the Space Engineers server's `Administrators` list.

Container deployments can instead set `QUASAR_ADMIN_STEAM_ID`. Quasar writes the
same mapping only when persistent `rbac.json` does not exist.

## First server setup

When no server is configured, the dashboard automatically opens first-server
setup. Choose **Single Magnetar** for the normal setup flow, **Cluster** on Linux
for guided cluster setup (requires cluster-management permission), or **Import
Existing Server** for the vanilla/Torch importer. Refresh resumes the chosen
flow; creating a server does not dismiss setup. Use **Skip setup**, **Cancel**, or
the close button to dismiss it explicitly, and **Close** or **Done** to finish.
Escape and clicks outside the dialog do not dismiss it. **Setup guide** can reopen
the choices later. Import refreshes return to source selection for fresh analysis
and confirmation; after a successful import, refresh resumes the server setup guide.

The create-new setup flow starts from a world shipped with Space Engineers
Dedicated Server:

1. Choose a predefined Dedicated Server world. Quasar copies it into managed
   world-template storage. The chooser stays disabled until the managed
   Dedicated Server download is installed and validated. Preparation feedback beside
   the button explains each stage and shows live download/validation progress.
   The first run can take several minutes; failed steps include retry guidance.
   Choose **Use this world** in the chooser. It searches in the background,
   rechecks automatically when server files become ready, and shows file-copy
   progress. **Where Quasar looked** lists the searched locations if worlds are
   missing. World selection can proceed while Magnetar is still preparing.
2. Create a matching config profile from that template's
   `Sandbox_config.sbc`. This carries the world's session settings and mods
   forward instead of applying an unrelated profile on first start. Online Mode
   is the exception: generated profiles start Public even when the template is
   Offline, Friends, or Private.
3. Create the server. The wizard preselects the matching world template and
   config profile; create the server's save from that template in the editor.
4. Start the server and wait for Quasar.Agent to connect.

Both template and matching profile are required. If a profile was already
created from the selected template, the wizard recognizes that relationship
and skips the profile-creation step.

## Import an existing server

Choose **Import existing server** from the automatic first-server dialog, or use
the matching button beside **First setup Wizard** later, to migrate a stopped
vanilla Dedicated Server or Torch instance:

1. Choose **Vanilla Dedicated Server** or **Torch**. For vanilla, select the
   app-data folder containing `SpaceEngineers-Dedicated.cfg` (or a parent up to
   two levels above it). For Torch, select the folder containing `Torch.cfg`;
   Quasar follows its instance path and also recognizes the usual `Instance`
   subfolder.
2. Choose **Server folder** to read a folder on the Quasar machine, or **Upload
   ZIP** to choose a `.zip` from your PC. Include one server instance with its
   config and `Saves` folder; Torch archives also need `Torch.cfg`. The files can
   be at the ZIP root or inside an enclosing folder. ZIP uploads always copy;
   the file on your PC stays unchanged. For server folders, choose **Copy** to
   leave source worlds intact, or **Move** to remove only selected source world
   folders after the managed import commits. Move keeps the old install,
   DS/Torch config, plugins, and logs for recovery. Click **Analyze**.
3. Review detected worlds. The primary selection becomes the new managed
   server save; other selected worlds become reusable world templates.
4. Choose transfer categories with the checkboxes: server/world names,
   network and online mode, server options and MOTD, DS `GroupID` whitelist,
   administrators, reserved players, banned players, gameplay settings, mods,
   and Torch crash-restart behavior. For **Server folder**, confirm that the source
   server is stopped so its world files stay consistent during import. **Upload
   ZIP** imports the uploaded snapshot and does not show or require this checkbox.

Quasar reads the ZIP index from your browser, validates the server configuration,
then transfers only `Torch.cfg` when needed, the instance's
`SpaceEngineers-Dedicated.cfg`, and the detected worlds. It validates world
checkpoints before transferring terrain and mod storage. All detected worlds are
read for review; you choose which to keep in Quasar on the next step. Runtime
binaries, plugins, logs, caches, unrelated worlds and each world's `Backup`
folder stay on your PC. Quasar requests ZIP metadata and needed file ranges without storing a complete
copy of the ZIP. Index and header reads can include a small amount of neighboring
data.

Transfers show progress and offer **Cancel upload**. Required data is limited to
10 GiB transferred (including ZIP metadata) and 50 GiB extracted; the original
ZIP can be larger. Archives can have up to 100,000 entries, and each server
configuration can be at most 16 MiB. Unsafe paths, links, case-conflicting names
and ambiguous server configs are rejected before file contents transfer.
Uploaded configs can only refer to files inside the extracted server folder.
Temporary files are removed after success, cancellation or closing the importer.

Imported servers remain stopped for review. Existing DS password hashes cannot
be reversed, so set a new password in the imported config profile. Torch
plugins and Torch's independent player whitelist are not compatible with
Magnetar; the wizard reports them but does not mis-map them. Vanilla DS
`GroupID`, administrator, reserved, and ban lists are transferred when their
access-list checkbox is selected.

## Install as a background service

If .NET 10 is missing, the Linux installer detects the available package manager
(`apt`, `dnf`, `yum`, `pacman`, or `zypper`), prints the exact commands it would
run to install the required .NET 10 SDK/runtime, includes the conditional
`/usr/local/bin/dotnet` PATH-link command, and asks before running anything.
Declining the prompt exits before files or services are changed.
When the package manager has no .NET 10 package, the installer says so and offers to
download a private .NET 10 runtime for Quasar; `--managed-runtime` selects that
directly. See [.NET 10](LinuxDeploymentAndUpdates.md#net-10).
On Debian 13, the prompt also includes the Microsoft package feed bootstrap
commands needed before installing the .NET packages.

Packaged installs need only the runtime to run Quasar. The installer does not
proactively add an SDK for Quasar Hub plugins. When an administrator first
installs a source-built UI plugin, Quasar uses a compatible .NET 10 SDK already
on `PATH`. If none is available, the UI offers to download the pinned SDK into
Quasar's managed data directory, lets the administrator install it manually
through the system package manager, or cancels the plugin installation. The
private SDK does not modify `PATH` or the system package database.

**Linux — systemd**

```bash
mkdir -p ~/.local/share/Quasar
tar -xzf quasar-linux-x64.tar.gz -C ~/.local/share/Quasar --strip-components=1
~/.local/share/Quasar/install.sh --start        # installs in place and starts quasar.service
```

The Linux installer defaults to a user systemd service, uses the extracted
folder as the install root, and writes that path to the unit as
`QUASAR_INSTALL_DIR`. Pass `--system` with `sudo` for a machine-wide service or
`--install-dir <dir>` to install Quasar elsewhere. It also enables
`quasar-clusters.service`, which saves the clusters on this PC at logout or
shutdown.
When Quasar is running from the installed user service, the UI **Shutdown
Quasar** action preserves game servers and stops the unified application successfully.
The installed `Restart=on-failure` policy leaves the service inactive. Managed
servers stay detached. Start the service to bring the UI and supervisor back.

Manage the service with the usual systemd commands:

```bash
systemctl --user status  quasar.service
systemctl --user stop    quasar.service
systemctl --user restart quasar.service
```

To remove:

```bash
~/.local/share/Quasar/uninstall.sh          # stop and remove the user service
~/.local/share/Quasar/uninstall.sh --purge  # also delete the install folder
```

The uninstall script saves and stops the clusters on this PC, then stops
`quasar.service` and the local Host executor before removing them.

For release assets, auto-update behaviour, and advanced configuration see
[Linux Deployment & Updates](LinuxDeploymentAndUpdates.md).

**Windows native services**

Extract **`quasar-win-x64.zip`**. It contains the complete Quasar application,
UI assets, Host, installer and a small updater under `Updater\`.

### Run in the foreground

```powershell
.\Quasar.exe serve --foreground
```

The UI is bundled and available at <http://localhost:8080>. A separate UI download
is unnecessary. Foreground updates stage safely and need explicit manual restart.
Use **Shutdown Quasar** to preserve running game servers before manual activation.

### Install native services

From an elevated PowerShell:

```powershell
.\install.ps1 -Start
Get-Service Quasar, QuasarUpdater
```

The installer uses dedicated `NT SERVICE\Quasar` and `NT SERVICE\QuasarUpdater`
virtual accounts, with no password. It grants data permissions and narrowly scoped
main-service control to the updater. `-InstallDir`, `-DataDir`, `-ServiceName` and
`-UpdaterServiceName` support custom installations.

For an old Scheduled Task installation, save worlds and stop the old task and
servers first. Then run the new package's installer with `-MigrateScheduledTask
-TaskName <old name> -Start`. A complete application backup is retained; migration
failure restores it and the old task's enabled state. Do not run old/new supervision
together. See [migration](QuasarUpdates.md#migrating-existing-installations).

### Updates and uninstall

Use an elevated shell or an account with installation/data access:

```powershell
.\Quasar.exe update --version <release>
.\Quasar.exe update --status
.\Quasar.exe update --retry
.\uninstall.ps1
```

`-RepairSupervision` repairs services after files have already been replaced while
stopped. The updater does not replace its own files during an application update.
Uninstall preserves data unless `-Purge` is supplied. See
[Windows deployment](WindowsDeploymentAndUpdates.md).

## Post-install access setup

After starting Quasar, open `/setup` at its configured web address. Choose
**Self-deploy** to open Security, or **Use hosted panel** to enroll with Nebula.
Completed setup is saved; pending, cancelled or failed enrollment stays resumable.
Reopen it from **Security → Manage access setup**. See
[post-install instructions](Installation.md#post-install-access-setup).
