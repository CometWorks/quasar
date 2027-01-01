# Building and Development

How to build Quasar from source, the project layout, and local development
utilities. For the runtime design see [Architecture](QuasarArchitecture.md).

Quasar is distributed under `AGPL-3.0-only`. See [Licensing](Licensing.md) for
the MIT archive, source availability, and distribution requirements. Shared
`Directory.Build.props` metadata identifies the license and copies `LICENSE`,
`NOTICE`, and `LICENSING.md` beside build and publish outputs, including
single-file apps. Linux and Windows 1.5 packaging retains these files in application
and symbols archives. Legacy worker bridges are built only by the retained 1.4.1
release line. The GHCR image inherits them from the platform
archive under `/opt/quasar` and declares `AGPL-3.0-only` in its OCI license label.

The platform packagers write `release.json` from the published application's
`--version` output. CI compares both identities before uploading archives.
Current packages also declare `webUi: 1`. A package with that marker must contain
the native dialog/toast and plugin-host assets; a package without it predates
those assets and remains a valid rollback target.
NuGet's build version is separate: a CI release such as `1.4.1.42` may build with
NuGet version `1.4.1-42`, but its package and runtime identities stay `1.4.1.42`.
Source installation follows the same rule so health checks
use the version the application actually reports. The main UI shows only the
three-part base, such as `1.4.1`; Updates, package metadata and health checks keep
the full build identity, including a final `.0` in `1.4.1.0`.

Linux installer fixtures (`python3 Tests/Updates/install_gui.py`) launch desktop
entries through GIO's filename-aware desktop-file API using inert dialog/elevation
commands. The tests need system Python's `gi` module (`python3-gi` and
`gir1.2-glib-2.0` on Ubuntu). Older `gio launch` CLI versions load an anonymous key
file and lose `%k` and `GIO_LAUNCHED_DESKTOP_FILE`, so they do not represent a normal
file-manager launch. These fixtures never open a real installer or install services.

## Projects

- `Quasar`
  ASP.NET Core supervisor host, DS process manager, config/runtime preparation,
  and WebSocket endpoint for agents.
- `Quasar.WebAssembly` and `Quasar.Client`
  Browser entry point, dashboard pages, and browser-compatible Razor plugin outlets.
  Publishing the worker includes the matching browser runtime and static assets.
- `Quasar.Agent`
  Dedicated Server plugin that attaches to Quasar and exposes telemetry,
  commands, and generic companion-plugin request dispatch.
- `Quasar.Updater` (native update owner)
- `Quasar.Bootstrap` (legacy worker recovery)
  Retained ensure-running and worker cutover helper for older installations.
- `Quasar.Plugin.Abstractions`
  Public contract assembly for Quasar UI plugins: plugin entry point, manifest
  model, nav contributions, page/component patch contributions, and the generic
  companion-channel interface.
- `Quasar.Ui.Abstractions`
  Shared native UI contract and primitives for the dashboard and plugin browser
  assemblies: dialog/toast services, dialog options and results, and the
  `QuasarInlineNotice` component.
- `Magnetar.Protocol`
  Shared transport, discovery, and Magnetar bridge contracts currently used by
  Quasar, Quasar.Agent, and companion plugins.
- Quasar UI plugins
  Optional UI extensions are discovered through Quasar Hub and installed into the
  Quasar install directory at runtime. Entity Viewer now lives in the external
  `CometWorks/viewer` repository and is installed as a Quasar UI plugin instead
  of being staged from this repository during the core Quasar build.

The solution file is `Quasar.sln`.

## Build setup

To cut a stable release, raise `<Version>` in `Directory.Build.props` and merge
to `main`. CI compares that three-part version with the highest published stable
version. After the Linux checks pass and the Windows jobs finish, CI creates the
GitHub release, its tag and the GHCR image. If a Windows job fails, the workflow
stays red and the release omits the Windows ZIP. The release notes tell Windows
users which package to download.

On ordinary merges, the release workflow runs only the release-policy tests
and version lookup. A full rerun skips a version that has already shipped,
even if it shipped only on Linux.

The first version after `1.8.0.20` can be `1.8.1`. The updater compares all
numeric components of existing four-part versions. See the [tag and preview
formats](LinuxDeploymentAndUpdates.md#release-tags).

Quasar, Bootstrap and Quasar.Host compile the exact current Registry admin contract source pinned under
`Contracts/ClusterGateway.AdminContract`. `SOURCE.md` records its upstream revision and
checksum. No neighboring Gateway checkout or private contract package is needed.

- `Quasar.Agent` depends on a local `DS64` path for Space Engineers Dedicated
  Server assemblies.
- `Quasar.Agent` must not use Magnetar or Quasar release version stamping.
  Release-specific assembly/file/informational version attributes are disabled
  for the agent because they would change `Quasar.Agent.dll` bytes even when the
  agent code did not change. `Magnetar.Protocol` is also version-neutral because
  its assembly identity is recorded in the agent DLL reference metadata. Agent
  deploy drift is detected by comparing the bundled deployable
  `Agent/Quasar.Agent.dll` SHA-256 hash with the deployed Magnetar local-agent
  DLL hash. Running servers are not restarted
  automatically; reconciliation warns when a manual restart is needed to load a
  newly bundled agent.
- On Windows the solution builds out-of-the-box: `Directory.Build.props`
  auto-resolves `DS64` from the Steam registry `InstallLocation` (falling back to
  the default `C:\Program Files (x86)\Steam\...\DedicatedServer64` library) and
  `MagnetarBin` to `$(Magnetar)\Libraries\MagnetarLegacy`. On Linux `MagnetarBin`
  resolves to `$(Magnetar)/Libraries/MagnetarInterim`, falling back to
  `$(Magnetar)/Bin` only while an older Magnetar install with that layout is
  still present.
- Both release matrices use [build-inputs](../.github/actions/build-inputs/action.yml).
  NuGet packages are cached by OS, architecture, .NET SDK and dependency files.
  The `package` leg restores other packages than the `test` and `verify` legs,
  so it keeps its own entry. A miss starts from the other entry. Each job still
  restores the packages its projects need, and a miss uses the usual package
  sources. Quasar rebuilds from source on every runner.
- The diagnostics package can keep the same NuGet version across source changes.
  CI keeps it out of the NuGet cache, deletes any restored copy, and caches its local feed separately
  by the reviewed commit, platform, SDK and packaging inputs. Change
  `DIAGNOSTICS_SOURCE_REF` to update it.
- CI caches the extracted Magnetar SDK by platform and `MAGNETAR_SDK_TAG`.
  It finds `PluginSdk.dll` recursively after a download or a cache hit and sets
  `MagnetarBin` to its directory. For local builds, set `DS64` and `MagnetarBin`
  in the environment or pass `-p:DS64=...` and `-p:MagnetarBin=...` to MSBuild.
- Both platforms probe the public Dedicated Server build ID and cache
  `DedicatedServer64/` under that ID. A miss downloads the Windows depot with
  SteamCMD. Linux skips apt setup if the runner has the required packages and 7-Zip.
- Routine ready PRs run the Linux and Windows test suites and Linux Chromium
  verification. Raising `<Version>` above the PR target version adds both platform
  packages and the full browser checks. For an installable preview of another
  branch, select that branch in the manual release workflow.
- Each platform build for a release candidate has three parallel legs:
  `package` builds the archives, `verify` runs the browser SDK, RTC and
  published-dashboard checks, and `test` runs the whole `Quasar.Tests` suite.
  The Linux `test` leg also runs the `scripts/test_*.py` checks. A change to
  `Quasar.Tests/**` alone starts the workflow. Draft releases require all six
  jobs to pass. Each `test` leg uploads its TRX results as `tests-linux` or
  `tests-windows`.
- Test classes delete their temp roots with `TestDirectory.Delete`, not
  `Directory.Delete`. Work left running by an earlier test (for example a
  debounced `KnownPlayerCatalog` save) can write into a root while it is deleted,
  and something can remove a whole root while `Directory.Delete` empties it
  (SE-2912). Either made `Directory.Delete` fail a test that passed. The helper
  retries briefly and then leaves the temp folder.
- Other test classes point `MagnetarPaths._cachedQuasarDirectory` at their own
  temp roots while they run, so code under test that defaults to a path in the
  Quasar folder, such as the cluster backup lease, gets a path under the test's
  own root instead.
- Building `Quasar/Quasar.csproj` no longer requires the Entity Viewer source tree
  or its npm packages. The viewer plugin is installed from Quasar Hub, where the
  catalog pins a commit in `https://github.com/CometWorks/viewer`. The plugin
  installer downloads that commit's GitHub archive, builds the adapter project
  against the running Quasar worker's `Quasar.Plugin.Abstractions.dll` and the
  worker's `Quasar.Ui.Abstractions.dll` (passed as
  `QuasarUiAbstractionsAssembly`), and serves
  the viewer static assets from `/_quasar/plugins/{pluginId}/`. Single-file release
  packaging leaves both contract DLLs beside the worker executable so packaged
  installs have the same physical contract path as source builds.
  When the UI plugin manifest owns a Magnetar companion project, the installer
  also builds that project with `MagnetarProtocolAssembly` pointing at Quasar's
  active protocol assembly and stages the output under
  `.quasar/companions/{companionId}`. On server prepare, enabled UI plugin
  companions are copied to the server Magnetar `Local` folder and added to the
  generated profile beside `Quasar.Agent.dll`. Viewer scene data is requested
  through `IQuasarCompanionChannel` from the viewer's Magnetar companion plugin;
  Quasar core does not carry viewer scene DTOs or a viewer-specific HTTP API.
  Runtime-only packaged installs can run Quasar. When a Quasar Hub source-built
  UI plugin is installed or updated, Quasar first uses a matching .NET SDK on
  `PATH`, then a previously downloaded private SDK. If neither is available, the
  admin can approve an on-demand download of the pinned SDK into Quasar's
  managed data directory, choose to install it with the system package manager,
  or cancel the plugin operation.

## Release cleanup

After publishing, the release workflow retains the two highest versions in each
managed release stream (full releases, each PR, manual builds, and other
prereleases). It also keeps the current release and the two newest stable
releases with a Windows ZIP and checksums. Older releases and their
existing tags are deleted. Only published, non-prerelease version tags without a
PR prefix or prerelease suffix count as full releases. Publishing a PR or manual
build without the prerelease flag does not let it displace a full rollback release.

Closing a PR removes its draft releases and existing tags. Each publish also
checks the state of PRs with remaining drafts and removes drafts of closed PRs,
including the current build if its PR closed during publication. This catches
missed close events and drafts left by earlier cleanup runs. Published PR builds
remain in their own review stream; the closed-PR sweep only deletes drafts.

Both jobs use `scripts/cleanup-releases.py`. Release-list and PR-state API errors
fail cleanup before any deletion. The workflow token needs `contents: write` and
`pull-requests: read`. To inspect the cleanup plan without changing GitHub, set
`GH_TOKEN` and `GITHUB_REPOSITORY`, then run:

```sh
python3 scripts/cleanup-releases.py --current-tag v1.3.1.75 --dry-run
python3 -m unittest discover -s scripts -p test_cleanup_releases.py
```

Use the tag of the build to preserve in place of the example. For a single closed
PR, use `--closed-pr <number>` instead of `--current-tag`.

GitHub's tag API uses `GET /repos/{owner}/{repo}/git/ref/tags/{tag}` to check
whether a tag exists and `DELETE /repos/{owner}/{repo}/git/refs/tags/{tag}` to
delete it. Cleanup skips missing tags (HTTP 404 from the check); other API
failures still fail the job.

## Local development plugins

Register a plugin manifest under Configs → Dev folders, then select that local
plugin in a config profile. On server preparation, Quasar writes the manifest's
relative path to `Sources/sources.xml` as `LocalPlugin/File`. Magnetar 2.4.x uses
that manifest for source directory filtering, NuGet dependencies and metadata.
The generated `Profiles/Current.xml` uses the manifest's `Id` for
`LocalFolderConfig/Id`, falling back to the folder name when the ID is absent.
`DebugBuild` remains in the profile; the obsolete profile `DataFile` field is
not generated. Quasar selects a dev folder by the same id: the manifest's `Id`, or
the folder name without one. Older releases used the folder name even when the
manifest had an `Id`. Such profile selections are mapped to the manifest `Id` when
Quasar loads them and saved that way with the next profile edit.

A cluster can use a dev folder too, but it doesn't follow the checkout. Cluster setup
and every profile staging run Magnetar's managed preparation (`-prepareManaged`),
which compiles the dev folder once and pins the result to the checkout's HEAD commit
and the manifest's `RepoId`. Nodes run that frozen build. Preparation fails if the
git repository holding the folder has modified, staged or untracked files, or if the
manifest has no `RepoId`. The cluster always gets a release build; the dev folder's
**Debug build** setting applies to regular servers only. To deploy a newer commit,
commit it, choose **Stage profile changes** for the cluster, then apply the pending
update from Maintenance. This needs a Magnetar release with dev folder support in
managed preparation; older releases refuse dev folders and fail the setup.

A dev folder whose id a plugin hub also lists overrides the hub build (a dev override),
also for the core plugins Magnetar loads by itself such as `linux-compat`: Quasar then adds
a release `LocalFolderConfig` for it to the exported profile, since Magnetar builds an
unlisted dev folder as debug, and names every dev-built plugin from `preparation.json`
(`source: "dev-folder"`) in the staging progress and log. When the manifest sits in a
subfolder of its repository, Quasar registers the folder that holds its
`SourceDirectories` (up to the repository root). Native assets come from the manifest's
`Asset Path` entries; `scripts/dev-override-assets.py` puts a hub manifest's pinned
downloads there (SHA-256 checked) so a branch build runs with the hub pin's native files.
See the admin handbook, `skills/quasar-book/Plugins.md`.

A dev folder builds one plugin from a checkout. To serve several plugins, or to share
unpublished plugins between Quasar installs, register a
[plugin hub](Configuration.md#plugin-hubs) instead: a folder or repository of manifests
that pin a `RepoId` and `Commit` each, like Magnetar Hub. A plugin that exists only as a
built DLL is a [prebuilt plugin](Configuration.md#prebuilt-plugins).

## Managed runtime selection

- On Windows, managed servers can run on either Magnetar build — .NET 10 (the
  "Interim" build, default) or .NET Framework 4.8 (the "Legacy" build). Pick the
  build per server with the `.NET runtime` field in the server editor; Quasar
  downloads both builds together from the latest full GitHub Magnetar release
  asset matching `MagnetarForWindows-*.7z` so switching never re-downloads.
- On Linux only the .NET 10 (Interim) build ships, from the latest full GitHub
  Magnetar release asset matching `MagnetarForLinux-*.7z`; a `NetFramework48`
  selection carried over from a Windows `server.json` is silently downgraded to
  .NET 10.
- Managed Magnetar installs record the GitHub release tag, asset name, and
  download URL in `.quasar-magnetar-release.json` under the install directory.
  Quasar compares the stable release identity (release tag + asset name) with
  the latest full Magnetar release at startup and whenever a managed instance
  needs a launcher, so an unchanged release is reused instead of downloaded
  again. A successful GitHub release check is cached in memory for five minutes,
  so multiple managed instance starts in that window reuse the same version
  result instead of calling GitHub again. Direct archive URL overrides are cached
  by exact URL because they do not expose a separate release tag. If the latest
  check or replacement fails while a launcher already exists, Quasar logs the
  failure and continues using the installed launcher. The background Magnetar
  update check runs once per hour after startup warmup.
- At Quasar startup, the managed runtime warmup immediately checks the managed
  SteamCMD install and the managed Space Engineers Dedicated Server install. If
  either is missing, Quasar downloads it before managed Magnetar servers can be
  launched. The dashboard shows live SteamCMD and Dedicated Server preparation
  status while this happens and hides the installer panel once both are ready.
  The Dedicated Server SteamCMD download is tried up to three times before Quasar
  reports failure, and the dashboard exposes a retry action for that row.
- On Linux, Quasar prepares its managed SteamCMD `linux64` native runtime
  directory and exposes it to the Magnetar child process through
  `LD_LIBRARY_PATH` when that directory contains `steamclient.so`,
  `libtier0_s.so`, and `libvstdlib_s.so`. This lets Steam GameServer
  initialization work on fresh headless hosts that do not have a desktop Steam
  install under `~/.local/share/Steam`. If SteamCMD can't be downloaded or run
  (exit 127 without the 32-bit libraries) while a valid Dedicated Server is
  already in place, only the SteamCMD component fails; warmup completes and
  servers launch without this path.
- On Linux, Quasar runs its managed SteamCMD with a private `HOME` (and XDG base
  directories) under `{Quasar data}/ManagedRuntime/Tools/SteamCmdHome`, overridable
  with `QUASAR_STEAMCMD_HOME_DIR` or `Quasar:ManagedRuntime:SteamCmdHomeDirectory`.
  SteamCMD resolves its Steam root through `~/.steam`, and with the desktop Steam
  client installed it would otherwise log into the client's directory and rewrite
  the client's `libraryfolders.vdf` files on every run, dropping every app it did
  not touch itself. The Dedicated Server install location is still passed with
  `+force_install_dir`, so the isolated home only holds SteamCMD's own state.

## Docker image

Full releases publish `ghcr.io/cometworks/quasar` with `latest`, numeric version,
and `v`-prefixed version tags. The Dockerfile consumes the already-packaged Linux
worker archive and verifies `SHA256SUMS`, keeping release packaging as the single
source of truth. Container publishing follows each successful stable release from `main`. Build provenance
is disabled because GHCR otherwise lists the single-platform image, attestation,
and their index as three separate package versions:

```bash
docker build --build-arg QUASAR_VERSION=1.1.0.31 -t quasar:1.1.0.31 .
```

See [Docker Deployment](Docker.md) for runtime use. The Dockerfile is not the
local source-build path; use `dotnet` commands below when testing code changes.

GitHub creates a new GHCR package as private even when its source repository is
public. After the first workflow publish, a CometWorks organization owner must
change the `quasar` container package visibility to **Public** once. The workflow
logs out of GHCR and verifies an anonymous pull, so it fails visibly until this
one-time package setting is correct.

## Utilities

For local web UI development, run the worker directly:

```bash
dotnet run --project Quasar/Quasar.csproj
```

This uses the development launch profile. Without `QUASAR_INSTALL_DIR`, the
direct worker uses its app base directory as the install root. The Bootstrap
launcher and release/update cutover paths are covered by the packaged installer
and release workflows rather than a local deploy helper.

To check Bootstrap shutdown without starting the Quasar web service or any
dedicated servers:

```bash
dotnet build Quasar.Bootstrap/Quasar.Bootstrap.csproj
python3 scripts/test-bootstrap-shutdown.py
```

This dependency-free Python check runs an isolated Bootstrap build with a fake
HTTP worker in foreground and service modes. It verifies stale-request cleanup,
worker crash recovery, and that a shutdown request, SIGINT and SIGTERM each stop
both processes with Bootstrap exit code `0`. Windows Task Scheduler and Linux systemd policy still need native
deployment validation; the installed restart-on-failure policies must remain in
place for intentional shutdown to stay stopped.

The worker-side regression checks run without a web service as well:

```bash
dotnet test Quasar.Tests/Quasar.Tests.csproj --filter 'FullyQualifiedName~QuasarShutdownTests|FullyQualifiedName~QuasarControlDialogTests'
```

bUnit exercises the power dialog's confirmation buttons. The shutdown tests run
the real state-save and shutdown methods on a Blazor dispatcher, check that state
is saved before host shutdown, and verify that a failed Bootstrap request leaves
the worker running. The dispatcher test catches the synchronous-wait deadlock
that a fake-worker Bootstrap test cannot exercise.

To run the UI worker from Rider against an installed service/deployed tree,
write that root path into `.quasar-install-dir` at the repository root. The file
is ignored by git and is read through `QUASAR_INSTALL_DIR_FILE` from the worker
launch profile:

```bash
printf '%s\n' "$HOME/.local/share/Quasar" > .quasar-install-dir
```

`QUASAR_INSTALL_DIR` still works and wins when set directly. The worker launch
profile deliberately does not set `applicationUrl`, so host/port come from that
install root's `appsettings.json`. Packaged assets and helper scripts are also
probed from the same install root.

Generate synthetic analytics data for local testing, including separate process CPU
(`Cpu`, potentially above 100%) and simulation CPU (`Scpu`) values:

```bash
python3 scripts/generate-analytics-data.py
```

Optional `--server <name>` to target one server, `--days <n>`, `--seed <n>`,
`--raw-hours <hours>`, `--raw-interval <seconds>`. Uses `QUASAR_INSTALL_DIR`
automatically if set, otherwise defaults to the local Quasar install root.

When refreshing the local graphify graph, prune generic framework plumbing after
`.graphify_extract.json` is produced and before graph build/report generation:

```bash
python3 scripts/graphify-prune-plumbing.py
```

This removes low-signal C#/.NET primitives such as `Task`,
`CancellationToken`, `string`, and collection types from the graph extraction,
so clustering and god-node reports focus on Quasar concepts instead of async and
framework plumbing.

Managed agents collect continuous profiler telemetry for Analytics. The default
agent profiler mode is `SafeContinuous` ("Simple, low overhead" in the UI),
which keeps low-overhead high-level timing for frame/update, scripts, physics,
network/replication/session, and game-loop buckets without patching every entity
update method. Set the per-server mode in the Analytics page to
`DeepContinuous` ("Extensive, deep detail") for Harmony IL call-site
attribution. Deep profiler snapshots surface top grid and entity type timing in
the Profiler: Top Grids and Profiler: Entity Types panels when those patch
groups produce samples. Set it to `Off` when troubleshooting profiler
compatibility. See
[Architecture](QuasarArchitecture.md) for how this telemetry flows through the
supervisor.

## Cluster release consumer checks

Offline partition/admin UI checks use fixture Gateway responses, bUnit and in-memory
TestServer, without launching the Quasar worker or any cluster process. See
[offline compensation checks and units](ClusterOfflineCompensation.md).

`dotnet test Quasar.Tests/Quasar.Tests.csproj` covers cluster package staging with
small generated archives and fixture HTTP responses. Package staging tests are Linux
only. To run the positive staging/tamper check against a downloaded release archive:

```bash
QUASAR_TEST_CLUSTER_ARCHIVE=/path/to/ClusterForLinux-1.0.3.tar.gz \
  dotnet test Quasar.Tests/Quasar.Tests.csproj
```

The optional fixture is currently v1.0.3. Tests extract into temporary directories,
verify the installation and exercise replay/tamper detection; they do not start
Gateway, game nodes or the Quasar web service. GitHub requests remain fixtures.
Package selection tests disable fixture network access after staging and verify local
receipt/manifest/file checks, persisted selection, revision conflicts, restart/replay,
missing/tampered packages, cluster allow-list enforcement and API/CLI parity. Catalog
tests also verify that selection preserves lifecycle identity and concurrent selections
cannot overwrite each other.
Dependency tests use small file trees to verify isolated copies, offline reuse after
input deletion, changed-input rejection, missing/linked/unpinned inputs, manifest/file
tampering, selection conflicts and unchanged lifecycle state. The Direct Transport
packaging helper can be exercised against a pinned source checkout without launching
any server; see [dependency provisioning](Configuration.md#cluster-dependency-provisioning-linux).
Provisioning also rejects transport metadata with the obsolete `NETCoreApp` runtime name;
the helper emits `CoreCLR`/`Linux` for its net10.0 Linux build.

The upstream CLI follow-up lives in the sibling `cluster-quasar-integration` checkout.
Run its offline profile/wrapper/registration tests with:

```bash
python3 -m unittest discover -s ../cluster-quasar-integration/Cli -p 'test_packaged_plugins.py' -v
python3 -m unittest discover -s scripts -p 'test_package_cluster_plugins.py' -v
dotnet build Quasar.Host/Quasar.Host.csproj
python3 -m unittest discover -s scripts -p 'test_host_deployment.py' -v
```

These checks create temporary configs, resolved-cache fixtures and inert Host deployment
payloads. Host preparation verifies and copies files only; they start no Gateway,
Magnetar or game process. The modified upstream CLI needs a future verified package before
managed use; never copy modified CLI files into a previously verified release installation.
See [Phase 4 Integration](Phase4IntegrationPlan.md) for remaining live acceptance.

## Host enrollment from a development build

Host enrollment serves the single-file `Quasar.Host` executable that a release ships as
`Host/Quasar.Host` next to the web worker. Plain build output (`dotnet run --project Quasar`)
does not contain it, so enrollment answers "does not include the Host installer". Publish the
Host once and point the web worker at it with `QUASAR_HOST_BINARY`:

```bash
dotnet publish Quasar.Host/Quasar.Host.csproj -c Release -r linux-x64 -p:SelfContained=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o artifacts/dev-host
```

```bash
export QUASAR_HOST_BINARY="$PWD/artifacts/dev-host/Quasar.Host"
```

The variable is a development aid only; releases keep using the packaged `Host/Quasar.Host`,
which always matches the web worker.

## Testing against local cluster and Magnetar builds

A test Quasar instance normally downloads the cluster package and Magnetar from their GitHub
releases. Two overrides replace those downloads with a local file (`file://`) or a file served
from any HTTP(S) URL, so a change in `cluster` or Magnetar can be tried in Quasar before a
release exists, without a GitHub token and without network access to GitHub. Both are for
development and test installs; leave them empty in production.

| Environment variable | Setting under `Quasar:ManagedRuntime` | Value |
| --- | --- | --- |
| `QUASAR_CLUSTER_ARCHIVE_URL` | `ClusterArchiveUrl` | `file://`, `http://` or `https://` URL of a `ClusterForLinux-<version>.tar.gz`; its `SHA256SUMS` must be in the same directory |
| `QUASAR_MAGNETAR_ARCHIVE_URL` | `MagnetarArchiveUrl` | `file://`, `http://` or `https://` URL of a `MagnetarForLinux-<version>.7z` (or the Windows archive) |

The environment variable wins over the setting. The simplest form points straight at the output
of a local build, for example the cluster `Build/dist` folder written by `Build/release.sh`. A
`file://` URL needs an absolute path:

```bash
export QUASAR_CLUSTER_ARCHIVE_URL="file://$(realpath ../cluster/Build/dist)/ClusterForLinux-1.1.3.tar.gz"
```

```bash
export QUASAR_MAGNETAR_ARCHIVE_URL="file://$HOME/builds/MagnetarForLinux-2.4.2.2.7z"
```

To feed several test machines from one build, serve the same directory over HTTP instead:

```bash
python3 -m http.server 18999 --bind 127.0.0.1 --directory ../cluster/Build/dist
```

```bash
export QUASAR_CLUSTER_ARCHIVE_URL=http://127.0.0.1:18999/ClusterForLinux-1.1.3.tar.gz
```

Cluster archive rules:

- The version comes from the file name and is the only version offered; asking for another one
  fails with a message naming the override.
- Quasar does not look for published releases while it is set, so a daily restart never installs
  one. The restart result and the Updates page say so.
- Verification is unchanged: the archive must match the SHA-256 in `SHA256SUMS`, carry a valid
  `manifest.json` for that version and contain every required file. An HTTP server must answer
  `HEAD` with a `Content-Length` (`python3 -m http.server` does).
- The GitHub token saved under Updates is never sent to this URL.
- A package staged this way records release and asset ID 0. It is accepted only while the
  override is set; without it Quasar requires a package staged from a published release.
- Staged packages live in `ManagedRuntime/Tools/Cluster/<version>`. A rebuilt archive with the
  same version but other content is refused; give the local build a new version or remove that
  directory.

The Magnetar archive is installed when the managed runtime is prepared (at start-up warm-up or
before a server launch). A `file://` archive is identified by its size and modification time, so
a rebuilt file is installed again on the next preparation. An HTTP(S) archive is downloaded again
only when the URL changes; rename the file or change the URL after rebuilding the same version.

## Joining a managed test cluster with a headless client

A Quasar-managed Gateway publishes the Steam frontend only, so a headless Pulsar client (the
cluster bench's `Test/clients.py`) cannot join it. Two environment variables of the Quasar process
change the specification that guided setup and conversion generate. They are for test clusters
only and need a cluster release that knows `directListen`:

| Environment variable | Effect |
| --- | --- |
| `QUASAR_CLUSTER_TEST_DIRECT_LISTEN=IP:PORT` | Adds `directListen`: the Gateway also starts its Direct Transport frontend there. That frontend admits every client, so only loopback or a private address is accepted, and the Gateway itself refuses a public bind. Guided setup refuses a port inside the cluster's reserved ports (player port to +16 and +1100 to +1264); player port +100, such as 27116 next to Steam 27016, is free. |
| `QUASAR_CLUSTER_TEST_DISABLE_STEAM=true` | Omits `steamListen`: Direct Transport only, exactly like the cluster bench. The Gateway Host then needs no Steam client library. Requires the variable above. |

The variables are read when a specification is generated; an existing deployment keeps its
frontends until it is prepared again. A headless client joins with `--connect IP:PORT` of the
Direct Transport address. Gateway control routes of a managed cluster need its admin token.

## Cluster integration verification

The seven-stage [integration plan](Phase4IntegrationPlan.md) separates focused checks
from full local acceptance. Build/test Quasar services and `Quasar.Host --self-test`
without launching the web service. Upstream cluster `Build/release.sh` builds the entire
package, runs shipped Gateway/CLI self-tests and records the PluginSdk contract version
and exact build hash.
Use the coordinated Magnetar build through `MAGNETAR_SDK`; old published dependencies
cannot provide the new provider contract. Check protocol parity with upstream
`python3 Build/verify-plugin-protocol.py /path/to/magnetar`.

Magnetar's `Examples/ClusterState` compiles an opt-in shared-state plugin. SDK tests
exercise durable standalone writes, CAS/restore and dispatch fences. Cluster self-tests
exercise Registry replay and lifecycle outcomes. These do not replace packaged live
provider, ownership, conversion, outage and upgrade acceptance.

## Cluster Host release package

Each complete platform package includes the self-contained `Host/` publish tree
with `Quasar.Host` (or `.exe`). Extract that folder into a dedicated directory on
each cluster machine. Host has its own configuration and process lifecycle.
Enrollment continues to serve the bundled Host executable from Quasar; it does
not download a separate Host release archive.

For offline package validation, run the extracted `Quasar.Host --self-test`. This uses
inert child processes and temporary state, without launching Space Engineers or Quasar's
web service. Host source, shared deployment code and contract changes trigger release
builds alongside the web/launcher projects.

### Discord cluster SDK requirement

Quasar.Agent's cluster Discord bridge compiles against the PluginSdk cluster
broadcast and player-view contracts shipped in Magnetar v2.4.2.4 or newer. Set
`MagnetarBin` to the directory containing that release's `PluginSdk.dll`; when
building the worker locally, export `MagnetarBin` in the environment so its nested
Agent build receives the same reference. The SDK remains supplied by Magnetar at
runtime. Release CI uses the Magnetar version pinned by `MAGNETAR_SDK_TAG`.

### Game chat capture regression tests

Run `dotnet test Quasar.Tests/Quasar.Tests.csproj --filter 'FullyQualifiedName~AgentChatCaptureTests|FullyQualifiedName~Discord'`
with the current `MagnetarBin` reference configured as above. The tests execute
the Harmony receive hook against a fixture with recipient fan-out, rejected
messages, repeated player text, nested sends, and exceptions. They also cover
Discord snapshot deduplication and echo suppression, plus accepted Web UI
broadcast origin tracking through the protocol snapshot and global relay. No
running Quasar or game server is required.

The Agent hook preserves the authenticated sender in a thread-local scope, opens
capture immediately before the receive handler's final `OnChatMessage(ref ChatMsg)`
call, and restores the previous scope in a Harmony finalizer. An unexpected method
shape disables capture and is logged. This avoids relaying rejected messages or
assigning fresh chat timestamps to recipient delivery callbacks. Actual Windows
server/Discord acceptance still requires a live check after updating and restarting
the affected server.

### ZIP import range checks

The server import dialog keeps the selected ZIP on the operator’s device. Quasar reads the archive
directory, validates the configuration and checkpoints, and asks the browser for numbered byte ranges.
The SDK pins those range uploads to the HTTPS or WebRTC connection selected at the start. A broken
transfer requires another explicit import attempt. The worker discards abandoned staging.

Run `node --test Quasar.Tests/server-import-file.test.mjs` to check file selection, range bounds and
central-directory hints. Run `dotnet test Quasar.Tests/Quasar.Tests.csproj --filter 'FullyQualifiedName~BrowserZipFileStreamTests|FullyQualifiedName~DashboardZipRangesTests|FullyQualifiedName~ExistingServerZipImportTests|FullyQualifiedName~ExistingServerImportAnalyzerTests|FullyQualifiedName~FirstSetupTests'`
to check worker validation, source selection, cancellation and import through the browser components.

For packaged browser acceptance, set `QUASAR_DASHBOARD_PUBLISH` to a published worker directory
and `QUASAR_FLEET_CHECKS=1`. Run `dotnet run -c Release --project tests/Quasar.Wasm.DashboardChecks`.
The fixture opens the file picker in Chromium and Firefox, selects a server ZIP containing terrain,
a backup and a server binary, and counts the bytes read from the selected file. Set
`QUASAR_RTC_TEST_PEER` to the matching peer executable to check direct uploads at the hosted panel
prefix. With the variable unset, the fixture exercises the HTTPS fallback.

### Table row identity regression tests

A table fed fresh copies on every render must not recreate every row and its
tooltip and menu popovers; Firefox froze under that churn with the old Mud table
(QSR-16). `QuasarTable<T>` matches rows by position unless `RowKey` is set, so set
`RowKey` when rows can reorder. Keep feeding tables stable instances:
`StableRows<T>` for catalog copies that rarely change, or key-based equality on a
page's own row type when rows change on most updates, like the Players page's
`KnownPlayerView`.

Run `dotnet test Quasar.Tests/Quasar.Tests.csproj --filter 'FullyQualifiedName~StableRowsTests|FullyQualifiedName~WorldTemplateRowsSurviveRerenders|FullyQualifiedName~LiveUpdatesKeepPlayerRowsAndTheirPopovers'`
to check that unchanged rows keep their components across re-renders and live
updates.

### Browser push readiness regression tests

Run `node --test Quasar.Tests/Browser/push-worker.test.mjs` with a current Node.js
release. These dependency-free tests exercise worker identity, activation races,
registration/installation failure, timeouts, and update activation. Browser APIs
are simulated; no push subscription or running Quasar service is required.

### Worker restart and update regression tests

Run `node --test Quasar.Tests/Browser/connection-boot.test.mjs Quasar.Tests/Browser/restart-reload.test.mjs`
for loading errors, update polling, worker changes and manual reload. Release CI
runs `tests/Quasar.Wasm.DashboardChecks` against a framework-dependent published
dashboard, including panel-prefixed routes. The fixture uses fallback fonts so
Playwright can leave the browser cache enabled. Chromium trusts the temporary
certificate by its public key for this run. The fleet checks open two read-only
routes at a time in separate tabs. Setup, permission changes and logout run
serially. Routine pull requests run this browser/RTC
verify leg on Linux with Chromium. Version-bump PRs, stable releases and manual
previews use Chromium and Firefox on Linux and Windows. Locally, `QUASAR_BROWSER` (default
`chromium,firefox`) selects browsers for these checks and
`Quasar.Tests/browser-rtc-data.test.mjs`. Run
`dotnet test Quasar.Tests/Quasar.Tests.csproj --filter FullyQualifiedName~PublicEndpointSecurityTests`
to check status-only public probes and the version endpoint's read permission.
These checks do not start the Quasar web service.

## Native UI migration checks

The core UI is being migrated in stages; keep Mud compatibility providers and
assets until remaining pages and external plugins no longer require them.
See [the migration record](Design/QuasarUiRewrite.md) for completed surfaces.
Focused checks, without launching the web service:

```bash
dotnet test Quasar.Tests/Quasar.Tests.csproj --filter 'FullyQualifiedName~NativeUiThemeTests|FullyQualifiedName~NativeAppearanceTests|FullyQualifiedName~QuasarControlDialogTests|FullyQualifiedName~ServerListingPageTests|FullyQualifiedName~InstanceNotificationTests|FullyQualifiedName~ClusterContentPanelTests|FullyQualifiedName~ClusterConsoleDialogTests|FullyQualifiedName~ClusterPluginEditorTests'
node --test Quasar.Tests/Browser/*.test.mjs
```

Use a Magnetar `PluginSdk.dll` that includes the clustering broadcast/view APIs
already required by Quasar.Agent. Set `MagnetarBin` to that SDK directory when
needed; the environment variable is also inherited by the nested agent build.
Do not launch Quasar for a UI migration check unless a smoketest was requested.

Set `QUASAR_UI_PREVIEW_OUTPUT` to a temporary file path when running the focused
tests to export actual appearance, fleet, server/detail, and console markup with
sample data. These exports need the current production CSS and a static shell
for offline browser layout checks; they do not exercise an interactive circuit.
The fleet chart uses `/api/analytics/series` in production; browser fixtures must
be labeled sample data and must not be added to production endpoints.

The sibling viewer and UI plugin template have separate native preview hosts.
Build their adapters and preview hosts without launching Quasar. Viewer checks
include `dotnet test tests/UiChecks/UiChecks.csproj`, `npm test`, and
`npm run check` from the viewer checkout. The renderer and companion plugin are
unchanged; native UI tests do not establish real asset-streaming acceptance.

### Culture and number formatting

Number formatting follows three rules:

- **Display uses the viewer's culture.** A German viewer sees `0,98x`; an
  English viewer sees `0.98x`. Use `NumberText.Display` in Razor components.
- **Configs, game data, API payloads and persisted values use invariant
  formatting.** They always use `0.98`, never the server's or viewer's decimal
  separator. Use `NumberText.Invariant`.
- **User input accepts local and invariant formats.** `NumberText.TryParseUser`
  tries the current culture first, then invariant, so a user can type their
  local decimal separator or paste a value from a config or log.
- **Display timestamps use the browser's `Intl.DateTimeFormat`.**
  `ViewerTimeZone.Format` and `FormatStacked` convert to the selected time zone
  in .NET, then ask `quasarConfigs.formatDisplayTime` to print that wall clock
  with `dateStyle: "short"` and `timeStyle: "medium"`, so each locale gets its
  usual CLDR pattern (zh-CN `00:44:43`, en-US `12:44:43 AM`). Do not set
  `hourCycle`, and do not format display timestamps with .NET culture patterns
  (`"G"`, `"T"`): .NET maps CLDR day periods to `tt` and prints zh-CN midnight
  as `上午12:44:43` (DIS-0207). The call uses synchronous WebAssembly interop and
  caches each second's text; without a browser (bUnit, server code) the
  formatter falls back to `ViewerTimeZone.Pattern`.
- **Logs, configs, API payloads and `datetime` attributes keep ISO 8601.**
  `ViewerTimeZone.Pattern` remains the invariant standard; do not use the
  display formatter for saved or machine-readable timestamps. The NLog
  `quasar.log` and `discord.log` layouts use the fixed
  `yyyy-MM-dd HH:mm:ss.ffff` shape, and audit JSON uses `DateTimeOffset` ISO
  with an offset.

Do not format display numbers on the worker: the worker's culture is not the
viewer's culture. Server-side models should send numbers and formats, and the
browser should render them with `NumberText.Display`. CSS and HTML attribute
values remain invariant. Display tests build expected values with the current
culture, so they pass in every locale without enumerating cultures.

### Profile command alias regression tests

Build Magnetar's PluginSdk with contract 1.1 and set `MagnetarBin` to its output
when running `dotnet test Quasar.Tests/Quasar.Tests.csproj --filter 'FullyQualifiedName~CommandAliasProfileTests|FullyQualifiedName~AgentCommandAliasTests|FullyQualifiedName~QuasarConfigProfileTests|FullyQualifiedName~DevFolderRuntimePreparationTests'`.
Tests cover profile save/reload/clone/isolation, validation, actual standalone
preparation/removal, SDK configuration serialization, canonical cluster overlay,
editor interaction, and the Agent-to-dispatcher handoff with player identity and
permission checks. Test output includes game reference DLLs for the SDK serializer;
no Quasar or game process starts. The Agent still builds against older SDKs using
reflection, and empty profiles remain supported. Configured aliases require
contract 1.1 at runtime. Windows live player/cluster acceptance is a separate check.

### Native restart and Linux journal regression checks

Without starting Quasar or installing any services:

```sh
python3 Tests/Updates/service_unit_config.py
bash -n install.sh
node --test Quasar.Tests/Browser/restart-reload.test.mjs
dotnet test Quasar.Tests/Quasar.Tests.csproj --filter 'FullyQualifiedName~QuasarShutdownTests&FullyQualifiedName!~ShutdownFinishesWhileABrowserTabHoldsAConnection|FullyQualifiedName~QuasarControlDialogTests|FullyQualifiedName~QuasarLoggingConfiguratorTests'
dotnet run --project Tests/Updates/UpdateIntegration.csproj -- self-test
```

Use a current Magnetar PluginSdk reference (`MagnetarBin`) and the DS assemblies
as described above. The filter excludes the existing loopback WebSocket host test;
these restart tests use a fake application lifetime and temporary state only.
The service-unit check renders the installer's real heredocs in a temporary folder
and uses `systemd-analyze verify` when available. Logging tests check one console
copy plus the retained file sink, including disabled and enabled console logging.
The updater self-test starts no service or web host.

Live acceptance remains a separate, explicitly authorized smoketest. On isolated
current installations, including fresh data directories with no intermediate-release receipt:

1. On Linux, cover both user and system units, keeping custom service names,
   execution accounts, scope and paths. On Windows, use the native main/updater
   services and their configured accounts and permissions. Keep production services
   untouched. Repair existing supervision using the matching installer.
2. After Updates reports native verification for the current process, use Restart
   from both the power dialog and UI Plugins. Confirm Quasar gets a new PID, the
   updater records a healthy restart-only operation, the browser reconnects and
   game-server PIDs remain unchanged and are adopted again. Check automatic plugin
   restart after a successful build too.
3. Stop the isolated updater or invalidate its action/account/permissions, wait for
   verification, and confirm restart is disabled with repair guidance. An attempted
   unsupported restart must leave Quasar and game servers running. Confirm a pending
   update prevents a competing manual restart. Restore supervision and recheck.
4. On Linux, generate one identifiable application warning. Confirm exactly one
   copy in `journalctl [--user] -u <main>.service` and one in `Logs/quasar.log`.
   Check the configured minimum level and JSON/text format, separate Discord file,
   and updater journal. Repair an older unit and repeat after its main-service
   restart. Windows application file logging and the updater's Application event
   log need a Windows check; main-service Event Log mirroring is still an open
   question, not provided by this change.
5. Confirm Shutdown Quasar still stops cleanly and stays stopped under native
   recovery policies, with game servers detached. Check legacy Bootstrap restart
   and failed request-file writes separately; foreground restart stays unavailable.

Do not run the live service fixtures or launch Quasar under these checks without
separate authorization and coordination of service names, ports and shared resources.

### Windows native ACL fixtures

`Tests/Updates/windows-services.ps1` uses isolated test-only main/updater binaries
and real SCM virtual accounts, never the Quasar application or a game server.
The fixture CLI starts with `QUASAR_INSTALL_DIR` pointing to the application root
so it can locate service metadata. Loading that metadata selects the configured
data directory inside each fixture process.

The Windows native recovery CI job covers Windows PowerShell 5.1 (`powershell`)
and PowerShell 7 (`pwsh`), spaced and space-free application paths, and co-located
and nested data layouts. The matrix selects the job's default shell for the
native service fixture. Both installer checks explicitly use `pwsh`. Use
`-SpaceFreePath` for a dedicated folder at the system drive root, and `-NestedData`
for a separate data subfolder. All runs need elevation and the .NET 10 SDK.
Each runs the actual installer and repeats supervision repair
before exercising replacement/recovery. It checks that SCM retains the exact
quoted commands and that wrong accounts and process ownership fail verification.
Space-free runs then set equivalent legacy unquoted commands and use those through
the update/recovery checks. The portable `self-test` also checks safe quoted and
unquoted commands, spaced paths, malformed quotes, executable mismatches and
extra or reordered arguments.
The detached server sentinel uses a system sleep process with a separate executable,
as Magnetar does, so it does not keep old Quasar application images locked. The CLI
still runs from the application being replaced to exercise its real image mapping.

The service processes probe application reads, data read/write/create/delete,
metadata read-only access, and denied writes to the updater tree. The updater also
probes its private package cache; the main account must not access it. Unmapped
probe files distinguish permission denial from Windows image-lock sharing errors.
Receipts include actual account, SID, process ID and data layout, so the fixture
checks the currently running identities rather than a synthetic ACL calculation.
The administrator opens application and protected probe files for recovery access.
The fixture checks effective leaf grants, exact protected DACLs, retained unrelated
explicit denies, and the existing service-control grant/audit/idempotence rules.
On failure it emits service identity/path and ACL owner/protection/SDDL diagnostics,
without credential contents.

On Linux, build `Tests/Updates/UpdateIntegration.csproj`, run its `self-test`, parse
the PowerShell scripts, and run `Tests/Updates/install-gui.ps1` for portable
validation. These checks do not prove Windows effective rights. Native SCM/ACL
results must come from the Windows job or a coordinated Windows fixture run.

## Post-install access checks

Run focused setup, hosted security and direct-update checks with:

```sh
dotnet test Quasar.Tests/Quasar.Tests.csproj --filter 'FullyQualifiedName~AccessSetupDialogTests|FullyQualifiedName~HostedPanelTests|FullyQualifiedName~ReliableUpdateTests|FullyQualifiedName~PublicEndpointSecurityTests|FullyQualifiedName~BootstrapUpdateTests'
python3 Tests/Updates/install_gui.py
pwsh -NoProfile -File Tests/Updates/install-gui.ps1
python3 -m unittest discover -s scripts -p test_cleanup_releases.py
dotnet run --project Tests/Updates/UpdateIntegration.csproj -- self-test
```

These fixtures do not start the Quasar web service. The installer process checks
use inert runtime/service commands and temporary directories. They cover fresh
installation without a bridge receipt, repeated copy and supervision repair,
private state/settings preservation, stopped-process rejection, post-install URL
routing and cancellation. bUnit covers completion persistence, pending/failure
retry, explicit reopening and authorization. Native Windows service/UAC and real
Steam/billing/tunnel acceptance remain platform deployment checks.

## Player authentication checks

Player authentication is built into Quasar and Quasar.Agent. See
[the operator guide](PlayerAuthentication.md) for Access, Discord-initiated linking,
policy semantics and deployment gates. No standalone GameServerAuth plugin is
needed. Keep its control messages outside the browser's generic command surface.

With a current Magnetar PluginSdk reference (including the existing clustering,
view, broadcast and alias contracts), run:

```sh
MagnetarBin=/path/to/current-sdk dotnet test Quasar.Tests/Quasar.Tests.csproj --filter 'FullyQualifiedName~PlayerAccessTests|FullyQualifiedName~PlayerAccessPageTests|FullyQualifiedName~QuasarPlayerLinksTests|FullyQualifiedName~PlayerCommandTests|FullyQualifiedName~QuasarPlayerServicesTests|FullyQualifiedName~PlayerRequestSocketTests|FullyQualifiedName~HostGateway|FullyQualifiedName~ClusterHostClient'
```

These checks do not start Quasar or a game server. The admission IL check reads
methods from the installed DS reference assemblies and fails if the expected
reserved-slot check or admission entry point changed. The server handbook may
lag those assemblies; verify runtime-facing assumptions against current code.

Matching upstream checks are `ClusterRegistry --self-test player-access`,
`ClusterRegistry --self-test player-moderation`, the Cluster CLI `--self-test`,
and `dotnet run --project Test/PlayerModeration/PlayerModeration.csproj` in the
Cluster source. For the shared auth service, run
`dotnet run --project tests/Nebula.Checks/Nebula.Checks.csproj -- --player-discord-only`.
Live OAuth callbacks and player joins remain operator acceptance work; source
checks do not publish or deploy matching Nebula/Cluster builds.
