# Quasar application updates

Quasar now runs its web UI and server supervision in one application process.
Bootstrap is retained in the source tree for older-installation recovery, but is
not the entry point in current platform packages. Each normal platform package
contains Quasar, a small updater, the matching Host, install scripts and defaults.
Legacy `quasar-web-*` assets remain on the retained 1.4.1 migration release only.
Quasar 1.5 builds and publishes only complete platform packages. Old
`quasar-installer-*` launcher assets are deliberately absent so legacy Bootstrap cannot self-activate
the incompatible layout; debug symbols remain CI
artifacts rather than another normal installation package.

The same complete package includes the [guided installer](Installation.md).
Opening `Install.cmd` or `Install.desktop` installs the main and updater together;
manual installer commands remain available. Upgrading the updater uses this full
package with both services stopped.

## Changes in 1.6.1

- The UI Plugins **Restart Quasar** button pulses when plugin changes can be
  applied. Reduced-motion users see a steady highlight.
- Restart controls warn when a pending Quasar release will also be installed and
  offer **Update and Restart Quasar**. Automatic plugin restarts wait for approval
  rather than silently activating a pending application update.
- **Update Quasar** and **Retry update** check release availability again. If the
  selected release disappeared, an **OK / Cancel** dialog offers the newest later
  eligible release. Cancel keeps the existing operation unchanged.

## Direct installation and upgrades

Install the current complete platform package directly, including on a fresh
machine. There is no mandatory intermediate release, migration receipt or
`check-upgrade-path` command. Existing `Updates/migration-1.4.1.json` files are
historical records and are no longer read or written. Do not create one to install
or update Quasar.

Existing Bootstrap and Scheduled Task installations still need the
[native-service migration procedure](#migrating-existing-installations), using the
current package with the existing paths, account, service names and Linux scope.
A worker-only update cannot install native supervision. Package checksums,
manifest and protocol validation, stopped-process checks, service ownership,
authenticated health, configuration merging and rollback remain required.

Legacy `quasar-web-*` assets stay on the retained 1.4.1 bridge for compatibility
with old Bootstrap discovery. Cleanup keeps the newest complete bridge available;
publication of a current release does not require that bridge. PR packages remain
draft prereleases; publish a draft as a prerelease before testing in-app discovery.

### Broken 1.4.1.1 package

The historical `v1.4.1.1` package has mismatched package/runtime identities and
unsafe Windows file grants. Do not rerun that installer. Stop both services and
any legacy task, back up application/data/credentials/Data Protection keys
together, and use the current complete package with the original paths and service
names. If necessary restore administrator access to the dedicated Quasar folders
first; never reset a drive root or shared system folder. No migration receipt is
needed. Retain the old application and backups until the replacement passes health
checks. Corrected 1.4.1.2 bridge packages remain available for older deployments
that specifically need the legacy worker channel.

## Normal operation

On **Updates**, select a version and press **Update Quasar**. The button is disabled
when the selected release is already installed. Select a different release to
upgrade or roll back. **Retry update** remains available for failed or staged
operations. Both buttons check GitHub again before submitting. If the selected or
retried release no longer has the complete platform package and checksums, Quasar
offers the newest later eligible release, respecting the prerelease setting.
A warning names both versions: **OK** queues the replacement; **Cancel** leaves
the existing operation and selection unchanged. An available selected release,
including a rollback, is kept. If no later release exists or GitHub cannot be
checked, nothing is queued. Accepting a replacement starts a new operation, with
a fresh package and configuration merge rather than reusing the old resolution.
The updater still verifies GitHub provenance before stopping Quasar; a release
removed after confirmation can still fail safely and be retried.
The same operation is
available locally as:

```sh
./Quasar update --version 1.5.0
./Quasar update --status
./Quasar update --retry
```

Use `Quasar.exe` on Windows. Use an elevated Windows shell or the configured Linux installation account. The executable discovers `service-installation.json`; the installer metadata
resolves its data directory, service names and health endpoint. No SSH connection,
remote deployment or API authorization bypass is involved. UI administration keeps
its existing security policy; the CLI uses local filesystem permissions.

The application selects and downloads the complete release, verifies `SHA256SUMS`,
validates its layout, and performs the existing appsettings merge. A separate updater
service independently obtains the checksum from the installed trusted repository,
checks a private archive copy, and extracts that copy before changing application
files. A staged directory or a request token alone is not proof of release provenance.
The updater service's own files and protected installation metadata are excluded
from running application replacement. Upgrade those through the installer.

The updater verifies both native services, stops only Quasar, retains the complete
previous application, replaces the application, starts it, and checks the exact
requested version and service PID through an authenticated loopback health endpoint.
Writing a pointer, installing files, or obtaining a running PID does not count as
success. Application updates and restarts preserve detached game-server processes
and persist their adoption state, including when ordinary shutdown is configured to
stop them. Machine reboot cannot preserve processes; normal persisted goals apply.

### Browser during the cutover

While an update runs, the operation notice on Updates lists its steps and marks
the current one: download package, verify package, hand over to the updater,
stop current Quasar, replace application, start new release, confirm health.
The bar advances with the numbered stages and reaches 100% when the updater confirms the new release is healthy.
**Update Quasar** stays disabled and **Retry update** is hidden until the operation
ends. A `Ready` operation counts as running when it waits for activation and the
native updater is verified. A stage-only release, or `Ready` without a verified
updater, keeps **Retry update**.

Updates opens an **Updating Quasar to <version>** popup when the operation reaches
`Restarting`. It waits for Quasar to stop (up to 180 seconds, past systemd's
120-second stop deadline) and then for `/api/health`, and reloads Updates. It
accepts any healthy release, so a rolled-back update reloads into the previous
release and shows its `Failed` reason. The page polls every 5 seconds and often
misses the short `Restarting` stage before Quasar stops. So while an update runs,
Updates arms `quasar-sdk.js`: the first call that fails during the outage opens
the same update popup, not the generic reconnect popup. A single failed poll
during an update is not shown as a page error.

After the reload, the page runs the target release. While the updater still
confirms health it shows "Quasar <version> is up" with **Confirm health** as the
current step and no popup. When the operation becomes `Healthy` the notice turns
green and a toast says the new version is up. If the restart falls between two
polls, so that no call fails, the page sees Quasar report a different version and
reloads itself into the new release.

Every first-party dashboard call goes through `quasar-sdk.js`. When a call fails
and `/api/health` also fails, the page opens the **Quasar connection interrupted**
popup and reloads when Quasar is healthy. The failed call never settles, so pages
show no transport error. It is not replayed either. This covers automatic updates,
restarts started elsewhere and hosted-relay outages. The public SDK client retries
`GET session` up to three times on network errors and HTTP 502/503/504, because
session setup runs no feature work. Operations are never retried. A generic failure
message includes the HTTP status.

When permissions change, the dashboard reloads to fetch the new access rules.
Firefox can cancel a pending health check during that reload. The SDK skips
reconnect handling in that case so the next page loads only once.

## Durable status and recovery

`<data directory>/Updates/operation.json` records the operation ID, target version,
last message and stages `Queued`, `Downloading`, `Verified`, `Ready`, `Restarting`,
`Healthy`, `Failed` and `Abandoned`. The existing cross-process maintenance lease
serializes publication and replacement. Native stop/start runs outside that lease
so the application can finish shutdown and persist state.

Reopening Updates or restarting processes reads this journal. Duplicate requests
reuse the active operation. Retry creates a new identity for the same target;
periodic checks do not replay completed or failed operations. An interrupted
preparation requires retry. An interrupted replacement is recovered by the updater
before it accepts another activation. The complete previous application and config
remain available in `Updates/LauncherTransaction` under the application installation
until replacement passes health checks. Partial replacement and failed launches
restore that complete snapshot, rather than only an old executable.

A failed operation remains failed after the old service is restored. Correct its
reported cause, then use **Retry update** or `update --retry`. Do not delete the
journal, maintenance marker or retained transaction to force another activation.
During replacement, the journal names the failed step. On Linux, the updater
waits for systemd's result through the installed unit's 120-second shutdown
deadline. If systemd reports a failed stop, the updater restarts the current
release without replacing its files. Check the main and updater journals around
the operation timestamp for the reason.
Quasar stops startup if it cannot read the update journal. On Linux, run
`Quasar update --status` as the configured service account. If a system installer
left a root-owned journal, stop both services and run the current installer with
`--repair-supervision`, the original paths and service name, and
`--system --user <account>`. Repair restores the service account's ownership of
the journal while preserving its contents and permissions. If access is still
denied, check the journal's permissions and the account's access to the data
directory and its parents. Keep the journal private.

### Package cleanup

Each operation stages its package as `<data directory>/Updates/Staged/Package-<id>/`
and the updater copies it to `<application>/Updates/Package/<id>/` before replacement
(`<application>/.update-cache/<id>/` before #3249). `LauncherReplacement.Apply` copies
the current application to `Updates/LauncherTransaction/previous/` and moves each
replaced or removed file to `LauncherTransaction/<guid>.retired`, because Windows cannot
delete an image that is still mapped. Recovery, `Quasar rollback` and
`Quasar.Updater recover` restore only from `LauncherTransaction/previous/` (with
`files`, `previous-version` and the settings backup), never from a package or a
retired file. `Shared/Updates/UpdatePackageCleanup.cs` therefore removes, once an
operation has settled:

- `Staged/Package-<id>` (main service, at startup and whenever the journal settles in a
  new state): every package except the journal's `Ready` operation, which the updater
  still copies and whose `Settings/appsettings.json` it applies. For a `Failed` (or
  `Ready`) journal, the packages holding `ResolvedSettings` and `WebStageDirectory`
  keep only their `Settings` folder: `update --retry` reuses the resolution and
  Updates resolves conflicts there. `Healthy` and `Abandoned` keep nothing.
- `Updates/Package/<id>` (updater, at startup and after each activation): every copy
  except the `Ready` operation's. Other entries, such as the fixture ACL probe, stay.
- `.update-cache` (updater): the whole legacy folder, unless a release pointer refers
  into it. The installers delete it as well, while both services are stopped.
- `LauncherTransaction/<32 hex>.retired` (updater; the main service when there is no
  native installation): only while the phase is `committed` or `rolled-back`. Locked
  files are skipped with one warning and retried at the next start or settled state.
  `previous/` and the transaction metadata stay: rollback and recover read them after a
  healthy commit, so at most one previous application is retained, replaced by the
  next `Apply`.

Each process removes only what it writes: the privileged updater never deletes the
application-writable `Staged` tree, so a staged package lives until the restarted main
service sees the settled journal. Application updates do not replace `Updater/`, so the
updater-side parts start only after the installer from a release with this cleanup has
been run; `Staged` cleanup arrives with the application update itself. On Windows the
installer gives `Updates\Package` the protected updater-only ACL that `.update-cache`
had; on Linux both services run as the same account.

Cleanup runs under the maintenance lease. It keeps every folder that a legacy
`WebRelease` or an `active-release.json`, `.previous` or `.rollback` pointer refers to.
It does nothing while the journal is `Queued`, `Downloading`, `Verified` or
`Restarting`, while `application-maintenance` or a Bootstrap update request exists,
while an application replacement awaits recovery (`installing`, `ready`, `attempted`),
or when the journal or a pointer cannot be read. Only `Package-<32 hex>` and
`<32 hex>` directories are candidates; symbolic links are skipped. A folder that cannot
be deleted is logged as a warning and retried at the next start or settled state; it
never fails the update.

Outside the application folder, a Windows installation still keeps its installation
record in `%ProgramData%\Quasar-ServiceInstallations` and, on older or migrated
installations, its data folder in `%ProgramData%\Quasar`. Moving that data is a
separate migration. A failed `install.ps1` run keeps its `%TEMP%` recovery copy.

Internal recovery is available through `Updater/Quasar.Updater recover
--installation <protected service-installation.json>` with both services stopped.
It restores files; start Quasar afterward and check status. Older Bootstrap
installations retain their original `activate-release` recovery behavior.

CLI exit codes:

| Code | Meaning |
| --- | --- |
| 0 | Status read, or the requested release is verified healthy and running |
| 2 | Invalid command/version |
| 3 | Service unavailable, access denied or recovery needs operator action |
| 4 | Safely staged; manual application restart is required |
| 5 | Update failed |
| 6 | Still pending after the CLI wait; inspect status |
| 130 | Waiting was cancelled; the durable operation may continue |

## Native supervision

Updates persistently shows detected restart capability and repair instructions.

On Linux, the actual main PID must belong to the configured systemd unit. Its
executable/action and account must match; it needs `Restart=on-failure`,
`KillMode=process`, and must not treat failure exit 75 as success. The updater unit
must also run the installed updater with its configured account and recovery
policy. User units remain user units. System installs keep the configured main
account and use a narrowly scoped polkit rule permitting that account to start,
stop and restart only its Quasar unit; the updater does not run as root.

On Windows, native SCM service PID, executable paths, accounts and restart actions
are checked. New installs use `NT SERVICE\<service name>` virtual accounts, so no
password is needed. The main service owns its data; the updater has application
replacement access and query/start/stop rights for the main service. Updater files
and installation metadata have separate permissions. The updater remains outside
the main process and stops it before replacing Windows-locked files. Scheduled
Tasks are a legacy migration source, not the current supervision mechanism.
Automatic application updates retain the installed updater executable. To
upgrade the updater itself, use the full package installer in a maintenance window.

Intentional shutdown exits successfully and stays stopped. A ready update does not
start an intentionally stopped main service. Foreground/source launches can stage
without native services. Stop Quasar, run `update --retry`, then start the installed
Quasar manually; its startup confirms the requested version. If an executable cannot
load, use the retained updater/recovery tooling rather than repeatedly launching it.

## Migrating existing installations

Do not overlay files onto a running installation. Keep a copy of the complete old
installation and back up appsettings, credentials and Data Protection keys together.
Preserve the install path, data path and Linux service account/scope. Migration from
a Windows Scheduled Task can require one planned game-server restart because
existing processes may still belong to that task's job object; save worlds first.
Later native-service application updates preserve running servers.

Extract the complete new platform package to a temporary directory. Run its
installer targeting the existing installation. It preserves an existing root
`appsettings.json` and data; it does not reset worlds or credentials. The old package
must remain available for manual restoration until migration succeeds.

Linux user service, using the existing names and path:

```sh
./install.sh --no-build --install-dir /path/to/Quasar --service-name quasar --start
```

For a system unit, use `sudo`, `--system`, and the existing `--user <account>`.
For files already replaced while stopped, use `--repair-supervision` with the same
path, name and user/system flags. It repairs service registration and metadata
without rebuilding or copying application files. Both application and updater must
come from the new complete package.
If a legacy Bootstrap request is present alongside an interrupted application
replacement, finish recovery before migrating. The installer archives the
legacy request without replacing an unrelated update journal.

Windows, from an elevated PowerShell:

```powershell
.\install.ps1 -InstallDir 'C:\Quasar' -ServiceName Quasar -MigrateScheduledTask -TaskName Quasar -Start
```

Stop the old task and its game servers first. The installer refuses a running
legacy task. It disables the old task before native activation, retains a complete backup,
and confirms the new main service with authenticated health/PID checks. On failure
it restores the old application and the task's prior enabled state. Existing named service accounts require an
explicit account migration; the virtual-account installer does not silently change
them. `-DataDir`, `-ServiceName` and `-UpdaterServiceName` support custom locations
and names. `-RepairSupervision` repairs an already copied installation. Do not enable
the old task and the new services together. Check Updates and `update --status`
before removing the retained old installation or task.

The installer grants access to the configured application and data directories.
Grant the main virtual account access to any external worlds, runtime folders,
backup paths or network resources before starting migrated servers. Existing task
credentials cannot be transferred to a service without supplying credentials;
this migration instead uses the selected passwordless virtual accounts.

## Verification scope

`Tests/Updates/systemd.py` installs isolated real systemd units through the production
installer and runs the production updater operation with a fixture application and
sealed local package provider. It covers wrong native ownership/action/account/policy,
saved-token sharing, reported background failures, launch failure, full restoration, duplicate
requests, exact-version health, updater crash/restart, permissions, intentional
shutdown and a detached game-server-process sentinel. It starts no Quasar web host
or actual Space Engineers server.

Windows native-service integration is in `Tests/Updates/windows-services.ps1` and
is configured to run in Windows CI. Shared fixtures test Windows file sharing/locking on Windows;
Linux skips those semantics. Linux execution is not evidence of Windows execution.
GitHub provenance and application preparation have separate deterministic tests;
the native fixture replaces the network package provider, not service control or
replacement/recovery. The CI workflow is `.github/workflows/update-integration.yml`.
Before it runs `Quasar.exe update --version`, the Windows fixture stages the release
with `request --stage-only` and waits for the main service. The CLI then selects
the staged release for activation itself. A request that was already activated let
the updater stop the main service before the CLI found it running.

New package configuration uses `LinuxPackageAssetName` and
`WindowsPackageAssetName` (`QUASAR_UPDATES_LINUX_PACKAGE_ASSET` /
`QUASAR_UPDATES_WINDOWS_PACKAGE_ASSET`). Legacy Bootstrap asset keys remain only
for recovery. The installer records the trusted repository and package name from
configuration; repair the installation after intentionally changing that trust
source. The updater reuses the existing saved GitHub token/keyring and token
precedence. Keep credentials and Data Protection keys backed up together.

## Restart Quasar safely

The power dialog and UI Plugins use the same restart capability. Restart is enabled only
after native service verification succeeds for the current Quasar process. If
verification is missing, stale, unreadable or denied, the button stays disabled and
shows repair guidance. An unsupported restart request leaves Quasar running. Wait for
the next verification on Updates or repair supervision with the current installer,
preserving paths, service names, account and scope. When a native update is pending
or staged, both restart controls warn that Quasar will install that version during
the restart. **Update and Restart Quasar** confirms the combined operation; cancel
leaves the update staged and Quasar running. This requires permission to manage
security and updates. The existing update operation handles preparation, validation
and one restart, keeping its staged package and configuration resolution. If the
pending operation changes after confirmation, Quasar asks you to review it again.
Active preparation, cutover, recovery or another queued restart still prevents a
second restart. Automatic UI plugin restarts wait for an admin to confirm a pending
Quasar update rather than activating it silently.
Without a pending update, native restarts are durable restart-only operations
handled by the updater; it verifies the services again before stopping and starting the
main service. Legacy Bootstrap keeps its worker-restart request path. Failed request
writes leave Quasar running. Running game servers keep their PIDs for adoption after
restart.
