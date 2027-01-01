# Windows Deployment and Updates

**Security upgrade DIS-0042:** save and stop worlds before activation, back up the credential store and Data Protection keyring together, update Quasar before Hosts, re-pin cluster agents and restart servers. Read [the complete migration instructions](SecurityUpgradeDIS0042.md).


Windows runs the unified Quasar application directly under native SCM, alongside
a small updater service. Dedicated virtual service accounts require no passwords.
Scheduled Tasks remain only as an explicit migration source.

See [the unified application update and migration guide](QuasarUpdates.md) for
native main/updater services, CLI commands, durable progress and recovery.

Install the current complete package directly; no intermediate Quasar release is required. Preserve existing paths, accounts, settings, credentials and Data Protection keys when migrating to native services.

## Release Assets

`scripts/package-windows-release.ps1` produces the same logical assets as the
Linux packager, under `artifacts/windows/`:

- `quasar-win-x64.zip`
  - top-level `Quasar\` directory
  - unified `Quasar.exe` application, `Updater/Quasar.Updater.exe`, Host and UI assets
  - `install.ps1`
  - `uninstall.ps1`
  - default `appsettings.json`
- `SHA256SUMS`

Quasar 1.5 does not build a separate web-worker archive. Legacy `quasar-web-*`
assets belong to the retained 1.4.1 migration release. The complete package includes
`Quasar.Plugin.Abstractions.dll`, deployable `Agent/` assemblies and static UI assets.
Symbols remain CI artifacts. The release's `SHA256SUMS` covers each published
archive. Each archive has one top-level `Quasar/` directory.

Version normalization is identical to `scripts/package-linux-release.sh`: the same
input yields the same `AssemblyVersion`/`FileVersion` (`major.minor.build`) and
the same `AssemblyInformationalVersion` (which keeps prerelease labels such as
`1.8.1-pr.45.123` and drives update comparisons). The bundled `Quasar.Agent.dll`
is not release-version stamped, because SHA-256 drift detection should only warn
when the deployable agent bytes actually differ. After a worker update, the
supervisor compares bundled-vs-deployed agent DLL hashes during reconnect
reconciliation. Hash drift only warns; Quasar does not auto-schedule a Magnetar
restart. A manual full stop/start loads the new plugin because launch preparation
injects the bundled deployable DLL before relaunch.

The `build-windows` job in the unified `.github/workflows/release.yml` builds these
assets on `windows-latest`. It caches `DedicatedServer64/` from the native
Windows depot by public build ID and uses the pinned `MagnetarForWindows-*.7z`
release. See [build setup](BuildingAndDevelopment.md#build-setup) for the shared
dependency caches.
Linux builds in parallel. If a Windows job fails, the stable release can ship
with Linux assets alone. The Windows ZIP requires all Windows jobs to pass.

## Release Tags

Windows and Linux share one release tag when the release workflow publishes. See
[Release Tags](LinuxDeploymentAndUpdates.md#release-tags) for the tag scheme.
The Windows updater skips releases without `quasar-win-x64.zip`. For a manual
install, choose the newest stable release with that file. Cleanup keeps the two
latest stable Windows packages even when newer releases ship only on Linux.

## Guided installation

Double-click **Install.cmd** in the extracted package, choose **Install**, and
approve Windows UAC. New guided installs default to `%ProgramFiles%\Quasar` with
data under `%ProgramData%\Quasar`; both paths can be changed before installing.
The main and updater services use the selected passwordless virtual accounts.
Existing default-service installations keep their paths and names after elevation.
Choose **Manual install** for custom service names, named accounts or legacy tasks.
See [installation](Installation.md) for the complete flow and limitations.

## First Start

Extract `quasar-win-x64.zip` and run `.\Quasar.exe serve --foreground` for a manual
session. The complete application and UI are bundled; no initial UI download is
needed. Game/runtime downloads still need network access. For unattended use, run
`.\install.ps1 -Start` from an elevated shell. It registers native Quasar and
QuasarUpdater services with their own virtual accounts. Existing task installs
must follow [migration](QuasarUpdates.md#migrating-existing-installations).

The installer grants the updater query, start, stop and interrogate rights on its
main service. It preserves existing service audit rules; repeated supervision
repair merges the same grant without adding duplicates. Service-permission failures
include the Windows command output so an administrator can identify the cause.

File permissions are set on the data folder and the application folder themselves,
not on every file in them. Each of these roots is owned by Administrators, gets a
protected DACL with rules for new and existing descendants, and passes them on by
inheritance. SYSTEM and Administrators retain full recovery access to application and
data files. Both service accounts can modify data; the main account reads/executes
application files and the updater can replace them. When data is co-located with the
application, the main account retains Modify there. A nested data folder is a root of
its own and does not inherit from the application folder. Unrelated explicit rules on
a root and on files below it, including denies, are retained, and a grant an
administrator adds to a root reaches existing descendants and survives reinstalls and
`-RepairSupervision`. The installer only writes a root's DACL when it changes, so a
repair does not rewrite the descendants.
Before it writes a root, it rewrites, unchanged, the DACL of each descendant that
lacks the auto-inherited flag, as items created under `%TEMP%` and other profile
folders do. Windows would otherwise turn such an item's inherited grants into explicit
ones when the root changes, and they would stay after the parent's grants are gone.

Installers up to 1.8.19 gave every existing item its own protected copy of the root
grants and redid it on every run. The next run returns each such item to inheritance
once, removing those per-item grants and keeping its other explicit rules. A protected
item that lacks one of the root grants was restricted on purpose and is left alone.

The application tree drops inherited permissions, like the data tree. A custom folder
directly under a drive root (for example `C:\Quasar`) otherwise inherits Modify for
Authenticated Users from the drive, which would let any local account change the
service binaries. When data is in a separate folder, local Users get Read and Execute
on the application tree, matching what Program Files grants; co-located data gives
them nothing. Reinstalling or `-RepairSupervision` applies this to existing installs.

The installer refuses an existing application or data folder whose owner is not
Administrators, SYSTEM, TrustedInstaller or the account running the installer, before
it stops or copies anything. A standard user can create such a folder in advance (for
example `C:\ProgramData\Quasar`), keep the right to rewrite its permissions as its
owner, and leave files or links in it for the services to load. Resetting the owner
would not remove those files, so the installer stops and names the owner instead.
Inspect the folder, then delete it or take it over with
`icacls "<folder>" /setowner *S-1-5-32-544 /T /C` and `icacls "<folder>" /reset /T /C`,
and run the installer again. This also applies when another administrator account
extracted the package; the installer sets the owner to Administrators once it accepts
a folder.

The updater executable tree remains private and read/execute-only for its service
account. The private `Updates\Package` tree (the updater's package copies) grants only the
updater Modify access, also when the data folder is the application folder. These need
tighter permissions than their folder, so every item in them keeps its own protected
DACL, owned by Administrators, rebuilt on every run. The installer
deletes the legacy hidden `.update-cache` tree that older updaters used, with both services
stopped, and removes its `%TEMP%` copy of the previous application after a successful run.
Both trees retain SYSTEM/Administrators full control; both metadata files stay
read-only for the two service identities. Metadata ACLs are rebuilt with only
SYSTEM/Administrators full control and those two read grants, removing leftover
explicit grants from file creation or an older installation. The installer secures these
protected paths before the roots, so root grants never reach them, including when
detached game processes still run as the main account. ACL setup rejects reparse points
anywhere in a root's tree rather than following them.
The existing narrowly scoped service-control grant and service audit rules remain.

For an install that fails with access denied to `release.json` or an incomplete
administrator restore, use the current complete package's `-RepairSupervision`
with the original paths and service names. Keep any reported recovery copy until
the services pass their health checks. Native fixture failures print service
identity/path information and owner/protection/SDDL for relevant paths; they do
not print installation credentials. Real Windows effective access and SCM behavior
must be verified on Windows, not inferred from a Linux PowerShell parse.

Reinstallation and failed-install recovery merge each package directory into its
existing location. They replace files under `Agent`, `Host`, `Updater` and
`wwwroot` without creating nested copies such as `Host\Host`. Existing settings
and unrelated data remain in place. The portable copy fixture is
`pwsh -NoProfile -File Tests/Updates/install-copy.ps1`.

For the historical `v1.4.1.1` identity/permission failure, use the current complete package with the [recovery guidance](QuasarUpdates.md#broken-1411-package). No intermediate release or receipt is required.

## Service command verification

The installer preserves quotes around executable paths and the updater's
installation-record argument in both Windows PowerShell 5.1 and PowerShell 7.
PowerShell 5.1's legacy native argument passing otherwise consumes embedded quotes
before `sc.exe` receives the `binPath` value.

Verification accepts an existing service command without quotes when each unquoted
path has no whitespace. For example, `C:\Quasar\Quasar.exe serve --service` is
equivalent to `"C:\Quasar\Quasar.exe" serve --service`. Paths containing spaces
must remain quoted. The complete executable path, arguments in their original
order, service accounts, process ownership and recovery policies still have to
match the protected installation record.

If an older release stays at **Ready** with `Service executable/action or execution
account differs from the installation metadata` and **Restart Quasar** is disabled,
install the current complete package with the existing application/data paths and
service names. This updates both Quasar and the separate updater, which normal
application updates do not replace. Do not delete data or the installation record.
If the current binaries are already in place, `install.ps1 -RepairSupervision`
rewrites quoted commands. An unquoted executable path containing spaces needs
repair before automatic updates or restarts are allowed. Recheck Updates after
both services start; a real command or account mismatch still needs correction.

## Command-line UI rollback

Current `Quasar --rollback` restores the retained complete application through the updater. The following worker-only behavior applies to legacy Bootstrap installations.


From the install directory, run `.\Quasar.exe --rollback` (or
`.\Quasar.exe rollback`). Bootstrap selects the previous healthy UI release
retained locally and ensures Quasar is running. A running launcher applies the
request asynchronously through the normal health-checked cutover; managed game
servers stay running. No download is required. Bootstrap itself, current settings,
worlds and plugin data are unchanged. Retention starts after the first successful
cutover with this Bootstrap version. A missing or unusable rollback target fails
without changing the active selection. See [rollback details](LinuxDeploymentAndUpdates.md#command-line-ui-rollback).

## UI Worker Updates

Current packages run the UI and supervisor in one Quasar application. Use
**Update Quasar** on Updates or `Quasar update --version <release>`. The full
application is staged, verified and activated by the native updater service.
Component-specific worker activation applies only to legacy Bootstrap recovery.
See [normal updates, appsettings handling and recovery](QuasarUpdates.md).

## Managed Runtime Update Checks

The Updates page shows the currently installed Quasar, legacy Bootstrap when present,
Magnetar, and Space Engineers Dedicated Server versions when Quasar can resolve
them from release metadata, Dedicated Server `SE_VERSION` assembly metadata, or
non-placeholder executable file versions. It also shows the managed runtime
install paths and the most recent managed-runtime check time.

Quasar application release checks use the Quasar release checker interval
(15 minutes by default) and the page's **Check Quasar** button. Managed Magnetar
checks run during startup readiness and then every hour while Quasar is running;
the page's **Check Magnetar** button runs the same check immediately. A new Magnetar
is prepared beside the install and swapped in once no server runs from it; until
then the Updates page says which servers it waits for. Managed DS
checks run during startup readiness; **Check Dedicated Server** runs SteamCMD
`app_update 298740 validate` immediately so an operator does not need to wait
for a restart to verify or refresh the DS install.

## Bootstrap Updates

Bootstrap is a legacy recovery path. Current packages contain a unified Quasar
application and a separate native updater. Migrate an existing installation using
the [file replacement and installer repair procedure](QuasarUpdates.md#migrating-existing-installations).
The updater retains the complete previous application until the replacement is
healthy; it does not rewrite its own service binaries during an application update.

## Install

Packaged Quasar and its updater are self-contained. Installation requires an
elevated PowerShell; source installation requires the **.NET 10 SDK**. Quasar Hub UI plugin install/update
compiles source with `dotnet build` and requires the **.NET 10 SDK**. Quasar
prefers a compatible SDK already on `PATH`, then a previously downloaded private
SDK. If neither exists, the UI asks whether to download the pinned SDK into
Quasar's managed data directory. The administrator can instead cancel, install
the SDK through a package manager such as WinGet, and retry. The private SDK does
not alter `PATH` or the system package database. Plugin sources are downloaded
as pinned GitHub archives, so Git is not an installation prerequisite.

```powershell
# From an extracted quasar-win-x64.zip, in an elevated PowerShell:
.\install.ps1            # install in place and register both native services
.\install.ps1 -Start     # also start and health-check the services
```

`install.ps1` registers native **Quasar** and **QuasarUpdater** services with
dedicated virtual service accounts and restart-on-failure policies. No account
password is required. The updater can stop/start only the main service and replaces
its files while that process is stopped. Pass `-InstallDir`, `-DataDir`,
`-ServiceName` and `-UpdaterServiceName` for custom installations. Existing Scheduled
Tasks require the explicit migration procedure linked above.

```powershell
.\uninstall.ps1          # stop and remove both native services
.\uninstall.ps1 -Purge   # also delete the install directory
```

The installer grants access to the configured application and data directories.
Grant the main virtual account access to any external worlds, runtime folders,
backup paths or network resources before starting migrated servers. Existing task
credentials cannot be transferred to a service without supplying credentials;
this migration instead uses the selected passwordless virtual accounts.

## Relocating the install root

Stop both native services and their managed servers, copy the complete
application and data directories, then rerun `install.ps1 -RepairSupervision
-InstallDir <new-root> -DataDir <data-root>` with the existing service names. Blank managed server paths and relative overrides
follow the new root automatically. Absolute overrides remain at their configured
external locations.

Older `server.json` files may contain materialized absolute defaults. Opening
and saving the server canonicalizes defaults under the current root. If both old
and new server-data trees exist, first copy the authoritative tree manually;
then use **Edit server -> Paths -> Use managed defaults**. Quasar deliberately
does not choose between, merge, move, or delete two existing trees.

Installer failures report the original error before attempting recovery. A recovery
failure is reported separately and leaves the complete backup available; it does
not claim the old installation was restored or re-enable its legacy task. Keep both
native services and the legacy task stopped until recovery is complete. The native
Windows CI fixture also prints its isolated service event logs on failure.

## Configuration

For the web UI host/port (including how to change the listening port, default
`8080`) and browser auto-open behavior, see [Configuration](Configuration.md).

Update defaults live in `Quasar:Updates`:

```json
{
  "Enabled": true,
  "Owner": "CometWorks",
  "Repository": "quasar",
  "IncludePrerelease": false,
  "AutoStageWebUpdates": true,
  "CheckIntervalSeconds": 900,
  "LinuxWebAssetName": "quasar-web-linux-x64.tar.gz",
  "LinuxPackageAssetName": "quasar-linux-x64.tar.gz",
  "WindowsWebAssetName": "quasar-web-win-x64.zip",
  "WindowsPackageAssetName": "quasar-win-x64.zip"
}
```

The updater resolves the Windows asset names on Windows and the Linux names
elsewhere. Environment overrides:

- `QUASAR_UPDATES_ENABLED`
- `QUASAR_UPDATES_OWNER`
- `QUASAR_UPDATES_REPOSITORY`
- `QUASAR_UPDATES_INCLUDE_PRERELEASE`
- `QUASAR_UPDATES_AUTO_STAGE_WEB`
- `QUASAR_UPDATES_CHECK_INTERVAL_SECONDS`
- `QUASAR_UPDATES_LINUX_WEB_ASSET`
- `QUASAR_UPDATES_LINUX_PACKAGE_ASSET`
- `QUASAR_UPDATES_WINDOWS_WEB_ASSET`
- `QUASAR_UPDATES_WINDOWS_PACKAGE_ASSET`

## GitHub Token for Update Checks

Quasar can check GitHub releases without a token, but hosts on shared servers,
NAT gateways, and public cloud IP ranges can hit GitHub's unauthenticated rate
limit. The Updates page lets an admin save a GitHub token for release checks.
It is stored in `github-updates.json` under the Quasar install directory with the
same Data Protection encryption model used for the Steam Workshop API key.

The UI is bundled and needs no first-start GitHub download. Save a token on
Updates so both native roles can read it and the shared Data Protection keyring.
Token precedence is `QUASAR_GITHUB_TOKEN`, the saved token, then `GITHUB_TOKEN`.
An interactive user's `setx` environment is not the virtual service accounts'
environment. If using service environment overrides, configure both roles and
restart both services. Quasar uses the same order for release checks, plugin hubs
and Magnetar starts. The Updates page says when the
token in use comes from one of these variables; a `QUASAR_GITHUB_TOKEN` hides a
token saved there.

**Clear** removes only the saved token; environment tokens still apply. Saving or
clearing a token does not dismiss expiry or rejection warnings for an overriding
`QUASAR_GITHUB_TOKEN`. Replace that variable and restart Quasar.

The same token is handed to every managed Magnetar start through the
`PULSAR_GITHUB_TOKEN` environment variable so Pulsar's plugin-hub downloads are
authenticated too. It is never placed on the server command line, and a
`-github-token` flag typed into a server's launch arguments is removed before
start. The token is masked in the launch-environment log that
`LogLaunchEnvironment` prints. Magnetar builds older than 2.3.3.0 still receive
the token as `-github-token` on the command line; this fallback is temporary and
will be removed in the first Quasar release of 2027.

All GitHub update, runtime, and plugin-catalog GET requests retry transient
network failures and HTTP `408`, `429`, or `5xx` responses up to four times.
Backoff starts at one second, honors `Retry-After`, and is capped at 30 seconds.
A persistent outage is reported without stopping Quasar; scheduled checks can
recover when connectivity returns.

Use a classic personal access token without any permissions:

1. Open GitHub's classic token creation page:
   <https://github.com/settings/tokens/new>.
2. Set Note to something recognizable, such as `Quasar update checks`.
3. Set Expiration to a date you can renew before it ends.
4. Do not select any scopes or permissions. Quasar reads public release metadata
   and public release assets; the token is only needed so GitHub treats the
   requests as authenticated for rate limiting.
5. Generate the token, copy it once, paste it into Settings, Updates, GitHub
   token, then press Save token.
6. Press Check Quasar to verify the token and update status.

GitHub documents that unauthenticated REST API requests are rate limited by IP,
while authenticated requests use the authenticated user's primary rate limit:
<https://docs.github.com/rest/using-the-rest-api/rate-limits-for-the-rest-api>.

When GitHub reports a token expiration, Quasar records it in memory. If the
token is expired, expiring soon, or rejected during an update check, the Updates
page shows a warning and the notification icon in the app bar gets a warning
badge. Save a fresh token before the old one expires to keep automatic checks
working.

## Restart Quasar safely

The power dialog and UI Plugins use the same restart capability. Restart is enabled only
after native service verification succeeds for the current Quasar process. If
verification is missing, stale, unreadable or denied, the button stays disabled and
shows repair guidance. An unsupported restart request leaves Quasar running. Wait for
the next verification on Updates or repair supervision with the current installer,
preserving paths, service names, account and scope. A pending update must finish before
a manual restart can be queued. Native restarts are durable restart-only operations
handled by the updater; it verifies the services again before stopping and starting the
main service. Legacy Bootstrap keeps its worker-restart request path. Failed request
writes leave Quasar running. Running game servers keep their PIDs for adoption after
restart.

## Post-install access setup

After starting Quasar, open `/setup` at its configured web address. Choose
**Self-deploy** to open Security, or **Use hosted panel** to enroll with Nebula.
Completed setup is saved; pending, cancelled or failed enrollment stays resumable.
Reopen it from **Security → Manage access setup**. See
[post-install instructions](Installation.md#post-install-access-setup).
