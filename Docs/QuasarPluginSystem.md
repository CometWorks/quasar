# Quasar Plugin System Plan

Quasar plugins are trusted UI extensions loaded by the Quasar web host. They are
separate from Magnetar Dedicated Server plugins. The first target plugin is the
Entity Viewer: a heavy, mostly independent UI surface that should live outside the
Quasar core repository while still feeling native inside Quasar.

The [browser SDK](QuasarBrowserSdk.md) provides protected typed JSON operations,
binary reads, staged uploads, subscriptions, runtime endpoint authorization
settings and a versioned browser client. All 15 viewer operations and built-in
analytics/server-log consumers share it. Plugins declare policies with
`AddQuasarOperation`/`AddQuasarRead`/`AddQuasarUpload`/`AddQuasarSubscription` and
import the Quasar-owned `MapQuasarSdkClient` bridge. Authentication, CSRF, transfer
limits and cancellation belong to Quasar; feature validation remains in the
plugin. Administrators edit effective endpoint rules in the collapsed **Plugin
endpoint authorization** section on **UI Plugins**; missing or
invalid policies deny by default. Declare `browserSdkVersion: 1` and a matching
minimum Quasar release before publication. Starting with Quasar 1.7.0, Razor
pages and outlets require a declared browser assembly. The service-side
companion channel continues independently of browser views.

For clustered servers, owned companion plugins of UI plugins installed from Quasar Hub
are part of the common pinned plugin set (see below). Joining the cluster config
revision is planned work, and so is the rule that UI extension code uses the cluster
management boundary for shared edits rather than writing to one node Agent; see [Cluster Plugins](ClusterPlugins.md) for the Magnetar PluginSdk
audit and the distinction between server and UI-host APIs.

The **UI Plugins** page places **Restart Quasar** next to **Refresh Hub**. It
stays disabled until an applied package, enabled-state or safe-boot marker change
needs a restart. Available hub updates alone do not enable it. Pending changes
are tracked for the worker lifetime, so navigating away does not clear them.

## Goals

- Keep Quasar core small while allowing large feature surfaces to ship
  independently.
- Let plugins add nav items, routable Razor pages, dialogs, dashboard panels, and
  entity/server actions.
- Let plugins replace, wrap, or inline selected built-in Quasar pages,
  components, and smaller named UI regions through explicit extension targets.
- Give UI plugins a generic request/event channel to companion Magnetar plugins
  running inside managed Dedicated Servers.
- Keep the UI visually consistent by using native controls and shared Quasar
  appearance tokens for plugin UI.

## Repository Roles

- `Quasar`
  - Loads trusted Quasar UI plugins.
  - Owns auth, layout, routing, appearance tokens, and the agent WebSocket.
  - Exposes `Quasar.Plugin.Abstractions`.
- `quasar-hub`
  - Holds reviewed XML manifests, similar to Magnetar Hub.
  - Manifests point to the individual plugin repositories and pinned commits.
  - It does not host plugin source code.
- `quasar-plugin-template`
  - Starting point for new Quasar UI plugin repositories.
  - Shows manifest, project layout, native controls, nav contributions, page
    contributions, and companion-channel usage.
- Plugin repositories
  - Host source for one Quasar UI plugin.
  - May also host shared DTO/contracts used by companion Magnetar plugins.

## Runtime Model

Quasar UI plugins are loaded into the Quasar process during startup. They are
trusted code and have the same process privileges as Quasar. The first version
should require a Quasar restart after install, update, enable, or disable.

Runtime hot-unload is not a first target. Blazor routable components, static
asset mounts, and dependency injection registrations are easier to reason about
when plugin lifetime is tied to the Quasar host lifetime.

Dynamic enable/disable can still be user-friendly because Quasar already has a
bootstrap/launcher flow. The UI can update plugin configuration, ask the worker
to restart, and let Bootstrap bring the worker back with a clean plugin assembly
set.

## Safe Boot

Quasar must have a way to start without loading dynamic UI plugin assemblies.
This prevents one bad plugin from permanently bricking the web UI.

Safe-boot triggers:

- command line: `--safe-mode`
- environment variable: `QUASAR_SAFE_MODE=1`
- environment variable: `QUASAR_DISABLE_UI_PLUGINS=1`
- install-root marker file: `{Quasar install directory}/ui-plugins.safe-mode`
- automatic Bootstrap fallback after repeated worker startup failures or quick
  crashes

Safe-boot behavior:

- do not load plugin assemblies
- do not mount plugin static assets
- do not register plugin endpoints
- ignore plugin route/nav/patch contributions
- keep core Quasar pages available
- show safe-mode status on `/settings/ui-plugins`
- expose recovery controls for the marker-file safe boot path

Plugin activation should be last-known-good:

1. User installs/enables/updates a plugin.
2. Quasar writes enabled/disabled state to
   `{Quasar install directory}/ui-plugins.state.json`.
3. Quasar restarts through Bootstrap.
4. The new worker loads plugins.
5. After startup and health checks pass, Quasar marks the plugin set active.
6. If startup fails repeatedly, Bootstrap creates the safe-mode marker and
   starts Quasar without dynamic UI plugins.

Disabling a plugin is then config-first: mark disabled, restart worker, load a
fresh process without that plugin.

## Package Manifest

Each plugin repository should contain a `quasar-plugin.json` manifest. Quasar
uses this after resolving a plugin from Quasar Hub.

Example:

```json
{
  "id": "cometworks.entityviewer",
  "displayName": "Entity Viewer",
  "version": "0.1.14",
  "entryAssembly": "CometWorks.EntityViewer.Quasar.dll",
  "entryType": "CometWorks.EntityViewer.Quasar.EntityViewerQuasarPlugin",
  "browserAssembly": "CometWorks.EntityViewer.dll",
  "projectPath": "src/CometWorks.EntityViewer.Quasar/CometWorks.EntityViewer.Quasar.csproj",
  "staticAssets": "src/CometWorks.EntityViewer/wwwroot",
  "stylesheets": [
    "quasar-plugin.css"
  ],
  "browserSdkVersion": 1,
  "quasarVersion": ">=1.7.0",
  "companionPlugins": [
    {
      "id": "cometworks.entityviewer",
      "projectPath": "src/CometWorks.EntityViewer.Magnetar/CometWorks.EntityViewer.Magnetar.csproj",
      "entryAssembly": "CometWorks.EntityViewer.Magnetar.dll"
    },
    "GridBackups"
  ]
}
```

The 1.7.0 release line introduces the browser plugin contract. A plugin that
requires this contract sets its Quasar Hub minimum to `>=1.7.0`.

An enabled plugin that contributes Razor UI must set `browserAssembly` to a separate Razor component DLL in
its build output. Its worker adapter continues to declare named contributions
through `GetExtensions()` and registers the component assembly through
`GetRazorAssemblies()`. The entity table loads authorized named columns and
actions on demand. The worker authenticates artifact requests under the current
panel, and the browser verifies the SHA-256 digest before loading the DLL.
Bundle requests for Quasar's shared framework and delivery of these per-panel
plugin assemblies use separate caches. Safe mode suppresses both the adapter
and the artifact. Quasar lists missing or invalid browser assemblies on the UI
Plugins page. Worker services, authenticated SDK operations and game companions
have their own lifecycle and can function without a browser assembly.

A component in that same DLL can also declare a Razor `@page` route. Quasar
includes the signed-in panel's declared page assemblies in its browser router,
and the worker evaluates each plugin page's authorization attributes when the dashboard opens.
The browser resolves route parameters and uses that access snapshot as the operator
navigates. A worker access-change event reloads the dashboard and its navigation.
Direct links and reloads enter the same shell. The route catalog reserves stock routes. If a
plugin assembly duplicates an existing template, Quasar reports the conflict
and excludes that assembly's pages. Plugins can still contribute links to
their own static HTML and authenticated worker endpoints.

`companionPlugins` accepts either a string id or an object. A string names an
external Magnetar plugin that the UI plugin can call through the companion
channel. An object with `projectPath` is owned by the UI plugin package: Quasar
builds that Magnetar companion project during UI plugin install and deploys it
automatically to managed servers while the UI plugin is enabled. `entryAssembly`
is optional; when omitted, Quasar derives `{project file name}.dll`.

The Quasar Hub XML manifest remains the public catalog entry. The package
manifest is the plugin repository's runtime/build descriptor.

## Hub Discovery and Management

Quasar discovers reviewed UI plugin packages from
`https://github.com/CometWorks/quasar-hub` on the `main` branch. The hub follows
the Magnetar Hub pattern: XML files under `Plugins/` point at individual plugin
repositories and pinned commits. Quasar only shows entries whose `PluginKind` is
`QuasarUiPlugin`.

The `/settings/ui-plugins` page now manages the Quasar Hub catalog:

- refreshes and caches the catalog in
  `{Quasar install directory}/Caches/ui-plugin-hub-catalog.json`
- checks Quasar Hub on Quasar startup and every 15 minutes so installed package
  update availability stays current
- automatically installs or updates reviewed hub entries that opt into
  `ImplicitLoading`; disabled installed plugins stay disabled across implicit
  updates, while explicitly removed plugins stay removed
- shows installed, update-available, recommended, hidden, and invalid package
  states
- enables or disables installed packages for the next restart
- downloads the pinned GitHub source archive over HTTPS; Git is not required
- prefers a matching .NET SDK on `PATH`, then Quasar's private managed SDK,
  before building source packages
- builds the declared plugin project with `dotnet build`
- passes `QuasarPluginAbstractionsAssembly` to the build so the plugin compiles
  against the contract DLL loaded by the running Quasar worker
- builds any owned Magnetar companion projects declared in `companionPlugins`
  objects, passing `MagnetarProtocolAssembly` and the resolved `DS64` directory
  so they compile against the protocol and Dedicated Server assemblies used by
  the Quasar-managed host; if Quasar cannot resolve a valid DS64 directory, the
  companion project's own `DS64` fallback remains in effect
- removes local plugin packages and records an opt-out from implicit reinstall
- links back to the plugin repository and Quasar Hub

For admins who enable **Quasar UI plugin updates** on **Notifications**, a
successful revision update with a companion declared in the package or catalog can
add a restart notice in the bell, list and subscribed browser push. The notice
applies while an affected process is online. It clears when all affected managed
standalone processes have restarted since the update or gone offline. Opening
**UI Plugins** shows the applicable restart guidance and clears those notices for
the current account. First installs, failed updates, UI-only plugins and
same-revision reinstalls do not create new reminders. Quasar keeps the update
timestamp in `quasar-ui-plugin-install.json` and deduplicates push per installed
revision and subscription. Load the update in Quasar before restarting affected
standalone servers. Clusters use companions pinned in their deployment.

Catalog summaries wrap across the full description column without truncation.
Rows keep status, author and version compact, leaving the remaining width for
the description. The plugin GUID, repository link and full pinned commit appear
in **Show full description** instead of below the name and version. That action
is available for every catalog entry, even when its long description is empty.
The full-description dialog joins single line breaks with spaces and uses blank
lines to separate paragraphs. Lines starting with `- ` become bullet items.
Bare `http://` and `https://` URLs become links that open in a new tab. HTML and
inline Markdown appear as literal text.

Installed UI plugin source packages live under:

```text
{Quasar install directory}/Plugins/{catalog id}
```

Installer staging lives under:

```text
{Quasar install directory}/Caches/ui-plugin-installer
```

Enabled/disabled state and explicit implicit-install opt-outs live under:

```text
{Quasar install directory}/ui-plugins.state.json
```

The first installer supports root `quasar-plugin.json` package manifests. Build
configuration comes from `QUASAR_UI_PLUGIN_BUILD_CONFIGURATION`,
`Quasar:Plugins:BuildConfiguration`, or `Debug` in development and `Release`
otherwise.
The installer passes the running worker's physical
`Quasar.Plugin.Abstractions.dll` to adapter builds as
`QuasarPluginAbstractionsAssembly`. Release packaging keeps that DLL beside the
single-file worker so Bootstrap-managed installs can build UI plugins from
Quasar Hub without needing a NuGet package.
The ASP.NET Core runtime is enough to run Quasar, but not enough to compile
source-built UI plugins. Quasar checks for a compatible .NET 10 SDK on `PATH`
first. If one is present, Quasar uses it and never downloads a private copy. If
not, Quasar checks its managed SDK directory:

```text
{Quasar data}/ManagedRuntime/Tools/DotNetSdk/{pinned version}
```

When an administrator starts an install or update and neither SDK is available,
the UI offers three outcomes: download the pinned private SDK, install the SDK
manually through the operating system's package manager, or cancel. The private
archive has a platform-specific pinned URL and SHA-512, is verified before
extraction, and is used without changing the process `PATH` or installing system
packages. Downloads are staged below
`{Quasar data}/ManagedRuntime/Cache/DotNetSdk` and only begin after explicit
approval. The pinned SDK is currently `10.0.111` for Windows and Linux on x64 and
Arm64.

Owned companion build output is written under
`{installed package}/.quasar/companions/{companion id}`. Quasar passes
`MagnetarProtocolAssembly` from the running worker or staged `Agent/` directory
and builds companions for `x64`, matching Space Engineers Dedicated Server.
When a managed server is prepared, enabled UI plugin companions are copied into
that server's Magnetar `Local` folder and their entry assemblies are added to
the generated Magnetar `Current.xml` profile. Shared loader/protocol files such
as `Magnetar.Protocol.dll`, `Quasar.Agent.dll`, `0Harmony.dll`, and
`PluginSdk.dll` are not copied from companion output; Quasar deploys its own
agent/protocol files.
Guided cluster setup pins each companion to its UI plugin's Quasar Hub repository
at the installed commit, both recorded in the package's
`quasar-ui-plugin-install.json` at install. The companion goes through Magnetar
`-prepareManaged` in a bundle folder of its own, with copies of
`Magnetar.Protocol.dll` and `0Harmony.dll`, and runs on every cluster node. A
companion of a UI plugin not installed from Quasar Hub has no such record, so
setup leaves it out of the cluster and names it.
At startup, Quasar resolves plugin dependencies from the plugin's shadow-copied
build output and records contribution enumeration failures as plugin load errors
instead of letting one plugin crash the worker during catalog construction.

Install, update, and remove operations change files on disk only. The active
plugin assembly set is still loaded at Quasar worker startup, so each operation
requires a Quasar restart before it takes effect. On the UI Plugins page, the
**Restart Quasar** button gently pulses whenever pending plugin changes can be
applied by restarting. It stops while disabled or after a restart is requested.
Browsers set to reduced motion show a steady highlight instead. When that restart
would also activate a pending native Quasar update, the page warns which version
will be installed and asks for confirmation. Cancel leaves the update unchanged.
Automatic plugin restarts wait for that confirmation instead of activating a
pending Quasar update silently. When a restart is triggered from the UI Plugins
page, the browser shows restart progress and polls
`/api/health` until the replacement worker is ready. The worker writes
`Updates/worker-restart-request.json`; Bootstrap consumes that request, drains
the current worker through `/api/internal/drain`, and starts the same active
release again so the plugin assembly set is rebuilt from disk. The restart
watcher is stored in browser session storage, so refreshing the page resumes the
same progress overlay and health polling. Managed Space Engineers server
processes stay detached during the Quasar worker restart and are adopted as
running by the replacement worker when their process id is still alive.
Removing a hub plugin records its catalog ID in `ui-plugins.state.json`, so an
`ImplicitLoading` entry is not downloaded again. A later manual install clears
that opt-out.

Quasar Hub descriptors can set `<ImplicitLoading>true</ImplicitLoading>` for
reviewed plugins that should be present by default. Quasar installs or updates
those entries during hub refresh, except in safe mode. A first implicit install
is enabled for the next restart; if an already-installed plugin was explicitly
disabled, implicit updates keep it disabled. Explicitly removed entries are
skipped until an operator installs them again.

Descriptors can independently set `<Recommended>true</Recommended>` to feature
an opt-in plugin without installing it automatically. Recommended entries sort
near the top of `/settings/ui-plugins` and display a recommendation badge. The
Entity Viewer uses this state and is no longer implicitly installed for every
Quasar instance.

Plugin compilation and private SDK installation run on the worker. The UI
Plugins page polls their status, and reopening it shows the most recent
installation. Leaving the page during a build allows the worker to finish.

## Browser runtime and plugin verification

Quasar publishes the .NET 10 browser runtime with assembly trimming disabled.
An independently installed Razor component can call framework members absent
from the dashboard's own code, including the source-generated
`JsonSerializerContext` overloads, timestamp formatting and cancellable tasks.
Browser platform restrictions still apply. Keep plugin-specific browser code in
the declared UI DLL and use the SDK for worker services.

In a matched Linux Release publish, the untrimmed browser boot manifest and
bootstrap scripts contained **210 framework resources totaling 10.00 MB Brotli**.
The former trimmed build used **62 resources totaling 4.14 MB**. A cold
Chromium navigation to Display settings fetched an additional generated
framework asset map. Including that gzip response, the browser received
**10.04 MB across 211 distinct framework URLs**, up from **4.15 MB across 63**.
The extra 5.89 MB costs about 2.36 seconds of transfer time at 20 Mbit/s,
before latency and runtime startup. These sizes exclude page HTML, CSS, fonts
and plugin assets. Fingerprinted release assets can be reused across
visits. The worker's own publish settings are independent of this choice.

The standalone browser check publishes the host before building the independent
test plugin. The published dashboard check additionally exercises authorized
plugin artifact delivery, route loading and local and hosted prefixes in
Chromium and Firefox. The optional Viewer check uses its real UI assembly,
named table contributions, consent dialog and installer polling.

Run the check from the repository root with the .NET 10 SDK, Node.js, and
Playwright's Chromium and Firefox installed. The runner accepts
`PLAYWRIGHT_MODULE` for an external Playwright entry point and `CHROME_PATH`
for a system Chromium executable.

```sh
node tests/Quasar.Wasm.PluginChecks/browser.test.mjs
# With the Viewer Release adapter built and PLAYWRIGHT_MODULE set:
python3 tests/Quasar.Wasm.PluginChecks/check-viewer.py /path/to/viewer
```

To test your plugin against the packaged dashboard, build its Release package
and set the following paths. The fixture signs in a test administrator and calls
your JavaScript module's exported `async function checkPlugin(page, base)` in
Chromium and Firefox at the local root and the hosted panel prefix. Resolve
panel URLs relative to `base`.

```sh
QUASAR_DASHBOARD_PUBLISH=/path/to/published-worker \
QUASAR_TEST_PLUGIN_PACKAGE=/path/to/directory-with-quasar-plugin-json \
QUASAR_TEST_PLUGIN_DRIVER=/path/to/tests/dashboard.mjs \
dotnet run -c Release --project tests/Quasar.Wasm.DashboardChecks
```

## Plugin Abstractions

The third-party interfaces are `IQuasarPlugin` and the
`Quasar.Plugin.Abstractions` contracts named below, including
`IQuasarCompanionChannel`, and the
[implemented navigation zones and component outlets](../skills/quasar-book/UiPlugins.md#documented-plans-versus-the-current-code).

You can use these interfaces to build your own UI, including a full replacement
for the built-in UI. Patches to Quasar's internal business logic fall outside
the plugin exception.

Quasar exposes the initial contract project as `Quasar.Plugin.Abstractions`.
The core entry point is:

```csharp
public interface IQuasarPlugin
{
    string Id { get; }
    string DisplayName { get; }

    void ConfigureServices(IServiceCollection services, QuasarPluginContext context);
    void ConfigureEndpoints(IEndpointRouteBuilder endpoints, QuasarPluginContext context);

    IEnumerable<Assembly> GetRazorAssemblies();
    IEnumerable<QuasarNavItem> GetNavItems();
    IEnumerable<QuasarExtensionContribution> GetExtensions();
}
```

The first contract surface includes:

- `IQuasarPlugin`
- `QuasarPluginContext`
- `QuasarPluginManifest`
- `QuasarNavItem`
- `QuasarNavZones`
- `QuasarExtensionContribution`
- `QuasarExtensionTargets`
- `QuasarPatchMode`
- `QuasarPolicyNames`
- `IQuasarCompanionChannel`
- companion request/response envelopes

Service registration happens before `WebApplication.Build()`. Endpoint
registration happens after the app is built. Razor assemblies are passed to the
Blazor router and Razor component endpoint builder so plugin pages can be routed
normally.

`QuasarPluginContext.InstallDirectory` is the resolved Quasar install root. It
honors `QUASAR_INSTALL_DIR`, `QUASAR_INSTALL_DIR_FILE`, and development
`.quasar-install-dir` files through Quasar's normal path resolver. Plugins that
need durable Quasar-owned files should base them from this property instead of
reading those environment variables directly. `PluginDirectory` remains the
package manifest directory, and `CacheDirectory` remains the shadow-copy load
directory.

The Quasar host has an initial no-op catalog at
`Quasar.Services.Plugins.QuasarUiPluginCatalog`. It provides the stable
integration seam for:

- safe-mode detection
- plugin DI registration
- plugin endpoint registration
- plugin static asset mounting
- sidebar navigation rendering
- router `AdditionalAssemblies`
- Razor component endpoint `AddAdditionalAssemblies`

The catalog also performs first-pass local package discovery and shadow-copy
loading. It scans plugin package roots for `quasar-plugin.json`, loads the
declared entry assembly from a cache folder, and exposes any load failures in
startup logs and the `/settings/ui-plugins` page.

The `/settings/ui-plugins` page also shows loaded plugin entry and static asset
summaries. Full entry, directory, and static asset diagnostics live behind each
row's paths menu; hover reveals full values and file or directory metadata, while
copy buttons still copy the full value. The page also shows declared stylesheet
paths, nav contributions, extension contributions, and startup load errors. It
can create or clear the safe-boot marker, disable a loaded package for the next
restart, and manage packages installed from Quasar Hub.

Configuration/environment knobs:

- `Quasar:Plugins:Directory`
- `Quasar:Plugins:BuildConfiguration`
- `QUASAR_UI_PLUGIN_DIR`
- `QUASAR_UI_PLUGIN_DIRS`
- `QUASAR_UI_PLUGIN_BUILD_CONFIGURATION`

Default plugin root:

```text
{Quasar install directory}/Plugins
```

Shadow-copy root:

```text
{Quasar install directory}/Caches/ui-plugins/{pluginId}/{entryAssemblyHash}
```

Plugin navigation items are rendered by the main Quasar sidebar. Supported zones:

- `QuasarNavZones.Main`
- `QuasarNavZones.Settings`
- `QuasarNavZones.Admin`

`QuasarNavZones.Admin` inherits `QuasarPolicyNames.CanManageSecurity` when the
plugin item does not specify its own policy. Navigation policy checks only hide
links; plugin pages and endpoints must still enforce their own authorization.
All built-in Control Plane pages now allow `CanView`. Contributions on these pages
must enforce write permissions in their action handlers. The Entities action
outlet defaults to `CanControlServers`; viewing outlets remain available to Viewers.
The Plugins page exposes inventory and logs to Viewers, but configuration values
require `CanEditConfigs`, or `ClusterManage` in cluster details, because plugin
schemas do not reliably identify credentials.

Extension contributions are rendered through named outlets. The first active
hosted targets are:

- `QuasarExtensionTargets.EntitiesPage`
- `QuasarExtensionTargets.EntityActions`
- `QuasarExtensionTargets.EntityViewerColumnHeader`
- `QuasarExtensionTargets.EntityViewerColumnCell`
- `QuasarExtensionTargets.PluginsPage`

`EntitiesPage` wraps the body of the `/entities` page, so a plugin can render
before/after it, wrap it with a component that accepts `ChildContent`, or replace
it entirely. `Wrap` contributions receive `ChildContent`; when a wrapper is not
authorized, Quasar renders the original child content. `EntityActions` renders
inside each entity row action cell. `EntityViewerColumnHeader` and
`EntityViewerColumnCell` expose the dedicated viewer button column so a viewer
plugin can add the viewer header/button and fullscreen dialog without replacing
the whole entities page. Their component parameters are intentionally primitive:

- `AgentId`
- `ServerName`
- `EntityId`
- `EntityType`
- `EntitySubType`
- `EntityDisplayName`
- `OwnerSteamId`
- `CanViewEntity`

For a whole-cluster entity list, `AgentId` is resolved per row to a current node
that supplied the entity, preferring its unique reported owner. `ServerName` is
the logical cluster's display name. `EntityType` and `EntitySubType` retain their
transport identifiers. Plugins should use the supplied agent ID rather than
interpreting the selected server name as a node address.

This lets viewer plugins render a button and open their own dialog/static asset
route without taking a dependency on Quasar page internals. Quasar core does not
ship a fallback browser viewer route.

`PluginsPage` renders at the bottom of `/settings/ui-plugins`. A browser contribution can
append diagnostics or management controls there. It takes no required component
parameters and uses authenticated SDK operations to load and change worker state.

## Dependency Injection and Plugin State

Plugins must be able to register their own services during Quasar startup.
`ConfigureServices()` is the intended hook for this.

Allowed registrations:

- singleton state owned by the plugin
- scoped UI/session services
- transient helpers
- typed HTTP clients
- hosted/background services, when clearly bounded and cancellable
- companion-channel clients wrapping `IQuasarCompanionChannel`

Rules:

- Plugin DI registration happens only during startup, before
  `WebApplication.Build()`.
- Enabling, disabling, installing, or updating a plugin requires a worker
  restart so DI returns to a clean state.
- Plugin singletons live for one Quasar worker process lifetime.
- Safe boot skips plugin `ConfigureServices()`, so plugin services are not loaded
  when recovering from a bad plugin.
- Plugins should namespace their service types and options to avoid collisions.
- Plugins should not replace Quasar core services unless Quasar exposes an
  explicit replacement/decoration target.
- Plugins should prefer `TryAdd*` or plugin-specific wrapper services when
  sharing infrastructure.

Recommended plugin layout:

```text
Plugin.Ui/
  Components, pages, UI services, singleton state
Plugin.Quasar/
  Thin adapter implementing IQuasarPlugin and calling AddPluginUi()
PreviewHost/
  Local native Blazor app that calls the same AddPluginUi()
```

This keeps component previews honest: the preview host and Quasar adapter use the
same plugin services.

## Routing

Quasar currently uses one Blazor `Router` in `Components/Routes.razor`. The
plugin loader should collect plugin Razor assemblies and expose them to the
router:

```razor
<Router AppAssembly="typeof(Program).Assembly"
        AdditionalAssemblies="@PluginCatalog.RazorAssemblies"
        NotFoundPage="typeof(Pages.NotFound)">
```

Quasar should also pass plugin assemblies to Razor component endpoint mapping in
`Program.cs`.

Plugins can then provide normal routable Razor components:

```razor
@page "/entity-viewer"
```

## Navigation

Replace hardcoded nav markup with a contribution model. Core Quasar pages should
also become built-in contributions so plugin and core nav use the same path.

```csharp
public sealed record QuasarNavItem(
    string Text,
    string Href,
    string Icon,
    string Zone,
    int Order,
    string? Policy);
```

Suggested zones:

- `nav.main`
- `nav.settings`
- `nav.admin`
- `nav.hidden`

The native nav renderer applies auth policies, sort order, and Quasar link
styling. `Icon` accepts a standard SVG drawing fragment or an existing font icon
name. The catalog validates SVG fragments once at load; script elements, event
attributes, and external references are rejected and replaced with a built-in
icon. Navigation icons are trusted plugin metadata, not administrator- or
user-supplied data. Retain established Material SVG paths instead of taking a
dependency on MudBlazor's icon constants. The native plugin template demonstrates
this with `TemplateIcons.Extension`.

## Page and Component Replacement

Quasar should support explicit patch targets instead of unsafe global monkey
patching. Built-in pages/components that can be replaced get stable target keys.

```csharp
public sealed record QuasarComponentPatch(
    string TargetKey,
    Type ComponentType,
    QuasarPatchMode Mode,
    int Priority,
    string PluginId,
    string? Policy);

public enum QuasarPatchMode
{
    Replace,
    Before,
    After,
    Wrap
}
```

Route-level replacement should use route hosts. For example, the current
`/entities` route becomes a thin wrapper:

```razor
@page "/entities"
<QuasarPageHost PageKey="quasar.page.entities"
                DefaultComponent="typeof(EntitiesPage)" />
```

The existing page body moves into `EntitiesPage.razor` without an `@page`
directive. A plugin can replace `quasar.page.entities` without competing for the
same route.

Interior extension targets use a component host:

```razor
<QuasarComponentHost TargetKey="quasar.component.entity-actions"
                     DefaultComponent="typeof(EntityActions)" />
```

Fine-grained inline regions are also feasible, but only where Quasar core places
a named outlet. Razor components are compiled, so Quasar should not try to patch
arbitrary markup or component declarations after compilation. Instead, core
components can expose stable region keys around small declarations that plugins
are allowed to extend or replace:

```razor
<QuasarExtensionOutlet TargetKey="quasar.entities.toolbar-actions"
                       Parameters="@ToolbarParameters">
    <QuasarButton StartIcon="@QuasarIcons.Refresh"
                  OnClick="LoadAsync">
        Refresh
    </QuasarButton>
</QuasarExtensionOutlet>
```

Useful inline region shapes:

- toolbar button groups
- filter controls
- summary chips
- row action buttons
- table columns or cell fragments
- details tabs
- empty/error/loading states
- dialog footers

Each region must document its parameter contract. Small region parameters should
prefer primitives, immutable DTOs, callbacks, and `RenderFragment` values over
page-private model types. This keeps plugins decoupled from the internal shape of
the Razor component.

For declaration replacement, the default declaration becomes the outlet's child
content. A plugin can use `Before`/`After` to inline adjacent UI, `Wrap` to
decorate the declaration through `ChildContent`, or `Replace` to suppress the
default declaration and render its own component. This gives most of the power of
specific Razor declaration replacement while keeping the patch surface explicit,
reviewable, and testable.

Conflict rules:

- One `Replace` winner per target.
- Highest priority wins.
- Same priority replacement conflict is a startup error or disables both
  replacements with a clear diagnostic.
- `Before` and `After` contributions are ordered by priority.
- The plugin manager must show which plugin patches which target.
- Fine-grained targets follow the same conflict rules as page/component targets.

The first useful targets:

- `quasar.page.entities`
- `quasar.page.plugins`
- `quasar.page.analytics`
- `quasar.dashboard.panels`
- `quasar.component.entity-actions`
- `quasar.component.entity-details-tabs`
- `quasar.component.server-detail-actions`
- `quasar.entities.toolbar-actions`
- `quasar.entities.summary-chips`
- `quasar.entities.table-columns`
- `quasar.entities.viewer-column-header`
- `quasar.entities.viewer-column-cell`
- `quasar.entities.empty-state`
- `quasar.layout.drawer` (`QuasarExtensionTargets.LayoutDrawer`): rendered once
  in the main layout, on every page, for a drawer such as the assistant chat. The
  component must accept the `PageUri` (string) and `ServerName` (string or null)
  parameters. `ServerName` is the unique name on `servers/{name}` and
  `clusters/{name}` pages. Set the contribution's policy; the target has no default.

A plugin can also register DI services that core calls: `IQuasarChatCommand`
(a `!name` game command and `/name` Discord command, see
[QuasarBrowserSdk.md](QuasarBrowserSdk.md#chat-commands)) and
`IQuasarNoticeSource` (web push notices). Core provides `IQuasarDiscordChannels`
for posting to the guild's channels and editing those posts (see
[Discord channels](QuasarBrowserSdk.md#discord-channels)), and `IQuasarServerQueries` for where
players, grids and nodes are.

## Discord commands and interactions

UI plugins can use Quasar's existing Discord bot to add slash commands, user
and message context-menu commands, and handlers for buttons, select menus and
modal submissions. Reference `Quasar.Plugin.Abstractions` and use the
contracts in `Quasar.Plugin.Abstractions.Discord`. The SDK uses
[SimpleDiscordDotNet](https://github.com/Simple-DotNet/SimpleDiscordDotNet), and the
worker ships `SimpleDiscordDotNet.dll` beside `Quasar.Plugin.Abstractions.dll`. If
your plugin references the Quasar SDK DLL directly, reference that DLL from the
same folder so your plugin builds against the worker's copy:

```xml
<Reference Include="SimpleDiscordDotNet">
  <HintPath>$([System.IO.Path]::GetDirectoryName('$(QuasarPluginAbstractionsAssembly)'))/SimpleDiscordDotNet.dll</HintPath>
  <Private>false</Private>
</Reference>
```

In `IQuasarPlugin.ConfigureServices`, register each command or handler as a
singleton under its interface.

```csharp
services.AddSingleton<IQuasarDiscordCommand, DemoDiscordCommand>();
services.AddSingleton<IQuasarDiscordInteractionHandler, DemoDiscordButtons>();
```

```csharp
using Quasar.Plugin.Abstractions.Discord;
using SimpleDiscordNet;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Models;

public sealed class DemoDiscordCommand : IQuasarDiscordCommand
{
    public ApplicationCommandDefinition BuildCommand() => new()
    {
        name = "demo-status",
        type = 1,
        description = "Check whether the demo plugin is responding.",
    };

    public Task HandleAsync(InteractionContext interaction, CancellationToken token) =>
        interaction.RespondAsync(new MessageBuilder()
            .WithContent("The demo plugin is running.")
            .WithButton("Refresh", "example.demo:refresh")
            .WithNoMentions(), ephemeral: true, token);
}

public sealed class DemoDiscordButtons : IQuasarDiscordInteractionHandler
{
    public string CustomIdPrefix => "example.demo";

    public Task HandleAsync(InteractionContext interaction, CancellationToken token)
    {
        var reply = interaction.CustomId == "example.demo:refresh"
            ? "The demo plugin is running."
            : "This action is unavailable.";
        return interaction.RespondAsync(new MessageBuilder().WithContent(reply).WithNoMentions(), ephemeral: true, token);
    }
}
```

`BuildCommand` returns the definition Discord receives. Set `type` to 1 for a
slash command, 2 for a user context-menu command or 3 for a message
context-menu command. Context-menu commands use an empty description. Add
options, subcommands (option type 1), subcommand groups (option type 2) and
`default_member_permissions` as Discord's API describes them. Quasar routes
every subcommand to the same `HandleAsync`; read
`interaction.Command.SubcommandGroup` and `interaction.Command.Subcommand` to
tell them apart, and `interaction.GetOption` for option values. To provide autocomplete, set
`autocomplete = true` on an option and implement `AutocompleteAsync`. Use IDs
like `example.demo:action` for components and modals. Quasar matches the
case-sensitive prefix up to the first colon and passes the full interaction to
your handler. Use your plugin ID as the prefix to avoid collisions. Plain text
replies resolve mentions, so add `WithNoMentions()` to messages that echo user
or game text.

Quasar dispatches interactions from the configured guild. Your handlers check
the caller's authorization and validate any targets, options and custom ID
payloads. Discord's default command permissions control initial visibility.
Check the permission required by the action at execution time, including for
each button click and modal submission. The automatic player and admin
identity mapping described in [Chat commands](QuasarBrowserSdk.md#chat-commands)
applies to `IQuasarChatCommand`.

Handlers can run concurrently. Respond within Discord's three-second window,
or defer a command or component before doing slow work. Autocomplete and
opening a modal require an immediate response. The cancellation token signals
Quasar shutdown. Quasar logs handler exceptions and attempts a generic error
reply, or empty choices for an autocomplete request awaiting a response.

Quasar syncs one guild command list when the bot is ready. Built-in and
`IQuasarChatCommand` slash names are reserved. Command names are unique across
all three command types, and the first registration wins. The first
handler registered for a custom ID prefix also wins. Quasar logs skipped
registrations and guild command sync failures. After disabling or removing a
plugin, restart Quasar. Its application commands disappear on the next
successful sync, and existing buttons and modals lose their handlers. Safe
boot and headless mode skip UI plugin contributions.

## Static Assets

Plugins can ship static assets under their own package. Quasar should mount each
plugin's static asset root under a deterministic path:

```text
/_quasar/plugins/{pluginId}/
```

The Entity Viewer can keep its JavaScript/Three.js-heavy surface in its own
repository and serve it from that plugin path. Quasar core no longer copies
viewer assets into `Quasar/wwwroot`; the Quasar Hub installer downloads the pinned
viewer repository archive, builds the adapter project, and loads the package from
the Quasar install directory.

Runtime plugin files use `Cache-Control: no-store` because a plugin update can
replace their contents without changing their URLs. Reverse proxies must honor
that header. In Nginx Proxy Manager, disable **Cache Assets** for the Quasar proxy
host. In Cloudflare, configure a cache rule to **Bypass cache** for paths starting
with `/_quasar/plugins/`; for legacy Entity Viewer assets, also bypass
`/_content/CometWorks.EntityViewer/`. Purge existing cached files once after
changing those rules, since previously cached responses may still be served.
Also clear the browser's cached files or reload the entire Quasar page with
DevTools **Disable cache** enabled; purging Cloudflare does not clear copies
already stored in a browser. A response such as `Cache-Control: max-age=14400`
allows the browser to reuse old JavaScript for four hours even after an update.
If the viewer works on localhost but an external URL logs warnings removed in
the installed version, compare the JavaScript served by both URLs before
changing streaming consent or asset roots.

Plugins can also ask Quasar to inject package stylesheets into the host page by
declaring manifest-relative paths:

```json
"stylesheets": [
  "styles.css"
]
```

Relative stylesheet paths resolve under `staticAssets` and are emitted as:

```text
/_quasar/plugins/{pluginId}/{stylesheet}
```

Absolute `http://`, `https://`, or root-relative paths are allowed for trusted
plugins. Injected stylesheets load after Quasar core CSS, so plugin CSS must use
narrow selectors and Quasar palette variables instead of global resets.

## Companion Data Channel

UI plugins often need live server data from companion Magnetar plugins. Quasar
exposes a generic channel instead of feature-specific Quasar endpoints.

```csharp
public interface IQuasarCompanionChannel
{
    IReadOnlyList<QuasarCompanionServer> GetConnectedServers();

    Task<TResponse> SendAsync<TRequest, TResponse>(
        string serverId,
        string companionPluginId,
        string operation,
        TRequest request,
        CancellationToken cancellationToken);
}
```

Discovery entries retain per-node `ServerId` and `AgentId` request targets and add
`ClusterId`, `ClusterDisplayName` and `ClusterSlot` metadata. Standalone entries
leave these fields empty. Consumers can group by explicit cluster ID and preserve
stable slots across node replacements without parsing display names or weakening
exact-agent routing. A logical cluster ID is not a companion request target.

The channel rides on the existing Quasar.Agent WebSocket transport. Quasar sends
`ServerCommandType.PluginRequest` to the selected agent; the command payload is a
generic `CompanionPluginRequest` with JSON owned by the caller and target
plugin. The agent dispatches the request to a loaded Magnetar plugin that
implements `Magnetar.Protocol.Bridge.IQuasarCompanionRequestHandler` and returns
a `CompanionPluginResponse`.

Magnetar compiles hub plugins without Magnetar.Protocol, so such a plugin can't
implement the interface. The agent then looks for two public members on the
plugin instance, by name and exact signature:

```csharp
public string QuasarCompanionPluginId { get; }

public Task<string> HandleQuasarCompanionRequestAsync(
    string operation, string payloadJson, CancellationToken cancellationToken);
```

`QuasarCompanionPluginId` is matched like the interface's `PluginId`; when it is
empty, the plugin's loaded id is used. The method returns the response payload
JSON. A thrown exception becomes a failed response with the exception's message
(unwrapped from `TargetInvocationException` and `AggregateException`), and a
null result fails with "Companion plugin returned no response." A plugin with a
different signature is not a handler. When a plugin implements the interface,
the interface is used and the two members are ignored.

Pass the `ServerId` returned by `GetConnectedServers()` back into `SendAsync`.
For standalone servers this is the stable server name; for cluster nodes it is
an incarnation telemetry key. Cluster replacements therefore have distinct IDs.
An explicit live `AgentId` is also accepted. Legacy server-key/name aliases are
accepted only for standalone agents. Disconnected or ambiguous matches fail;
requests never silently fall through to another cluster incarnation. Discovery
describes connected processes, not Registry-verified serving membership or a
cluster-wide aggregate.

Envelope fields:

- `pluginId`
- `operation`
- `schemaVersion`
- `correlationId`
- `payloadJson`

The operation `quasar.config.lookup` (`ConfigLookupRequest.Operation` in
`Magnetar.Protocol`) is reserved. The agent answers it itself: it runs one
search on a PluginSdk `[Lookup]` config field through the SDK's `ConfigLookups`
registry and returns `{"items":[{"value","caption","detail"}]}`. The plugin
config editor sends it through the `liveplugins.lookup` operation, and the
cluster plugin editor through `cluster.settings.plugin.lookup`, which asks a
connected node of the cluster and moves on to the next one (up to three) when a
node cannot answer. Companion plugins never receive it.

Quasar performs web auth at the UI/plugin endpoint layer and binds requests to a
connected managed server. Companion plugins handle only their own operation
names and own the typed request/response DTOs for those operations.

UI-plugin-owned companions are local plugins from Quasar's perspective, not
Magnetar Hub selections. Enabling a UI plugin enables its owned companion for all
managed servers prepared after the next Quasar restart. Disabling the UI plugin
removes that companion from subsequently generated Magnetar profiles, although
old copied DLLs can remain inert in the server's `Local` folder.

## Entity Viewer and GridBackups

Entity Viewer is the first Quasar UI plugin.

Entity Viewer owns:

- entity-list viewer button contribution
- fullscreen viewer shell
- static viewer assets
- audit/timeline UI
- typed request DTOs for viewer-specific operations
- companion Magnetar plugin handlers for viewer scene capture

GridBackups owns:

- backup files
- backup retention
- backup/restore events
- grid state serialization
- companion-channel handlers for grid audit, backup list, snapshot metadata, and
  future snapshot content

Entity Viewer should call its Magnetar companion plugin and GridBackups through
the companion channel. Quasar core does not ship a viewer scene API or
viewer-specific scene DTOs. GridBackups should not reference the Entity Viewer UI
assembly. If shared DTOs are useful, put them in a small contracts assembly that
both can reference.

## Native UI only: MudBlazor is gone

Quasar no longer ships MudBlazor. Its package, theme, dialog, popover and snackbar
providers, CSS and JavaScript have been removed from the dashboard. A UI plugin that
references MudBlazor, uses `<Mud*>` components, `ISnackbar` or `IDialogService`, or
relies on `.mud-*` classes no longer loads or renders correctly. Plugins in the
Quasar Hub catalog were checked before the cutover. Plugins installed from outside the
catalog must move to the native component library described below.

| MudBlazor | Native replacement in `Quasar.Ui.Abstractions` |
| --- | --- |
| `ISnackbar.Add` | `IQuasarToastService.Add` with `QuasarSeverity` |
| `IDialogService.ShowAsync<T>`, `ShowMessageBoxAsync` | `IQuasarDialogService.ShowAsync<T>`, `ShowMessageBoxAsync` |
| `IMudDialogInstance`, `MudDialog` | `IQuasarDialogInstance` and the `QuasarDialogFrame` layout |
| `DialogParameters`, `DialogOptions`, `DialogResult` | `QuasarDialogParameters<T>`, `QuasarDialogOptions`, `QuasarDialogResult` |
| `MudButton`, `MudIconButton`, `MudChip`, `MudAlert` | `QuasarButton`, `QuasarIconButton`, `QuasarChip`, `QuasarInlineNotice` |
| `MudTextField`, `MudNumericField`, `MudSelect`, `MudCheckBox`, `MudSwitch`, `MudRadioGroup` | `QuasarTextField`, `QuasarNumberField<T>`, `QuasarSelect<T>` with `QuasarSelectItem<T>`, `QuasarCheckbox`, `QuasarSwitch`, `QuasarRadioGroup<T>` |
| `MudDatePicker`, `MudTimePicker` | `QuasarDateField`, `QuasarTimeField` |
| `MudTable`, `MudTh`, `MudTd` | `QuasarTable<T>`, `QuasarTableColumn<T>`, `QuasarTableCell`; `QuasarDataGrid<T>` adds totals, grouping, editing, moves and windowing, and `QuasarCompareTable<T>` is the side-by-side form |
| `MudTabs`, `MudTabPanel` | `QuasarTabs` with `QuasarTabPanel` |
| `MudExpansionPanel`, `MudMenu`, `MudList`, `MudTooltip` | `QuasarDisclosure`, `QuasarMenu`, `QuasarList`, `QuasarTooltip` |
| `Color`, `Variant`, `Size`, `Severity` | `QuasarTone`, `QuasarVariant`, `QuasarSize`, `QuasarSeverity` |
| `Icons.Material.Filled.X` | `QuasarIcons.X` (`Outlined` icons end in `Outlined`) |

Native content inside the shell can use `--quasar-palette-*` CSS tokens, such as
`--quasar-palette-primary`, `--quasar-palette-surface`, and
`--quasar-palette-text-primary`. These follow the current stored light/dark
branding palette. Tokens are scoped to the shell. Native browser dialogs inherit
them through their DOM ancestry even when displayed in the top layer. Installed
plugin asset URLs use `/_quasar/plugins/<id>/`, rather than preview-host
`/_content/` URLs. The `ThemePalette.ToMudPaletteLight/Dark` accessors were
removed with MudBlazor.

The viewer and UI plugin template use the native controls. New plugins should
follow the template's
[native UI guidance](https://github.com/CometWorks/quasar-plugin-template/blob/main/docs/NativeUi.md),
inherit Quasar's current theme, and avoid competing CSS frameworks, hard-coded
palettes, and standalone app shells. Domain-specific surfaces such as Three.js
viewers remain appropriate uses of custom HTML/CSS.

### Native dialogs and toasts

Quasar 1.7.1 adds a native dialog and toast host with a public contract in
`Quasar.Ui.Abstractions.dll`. Plugins can opt in without referencing
`Quasar.Client` or MudBlazor:

- The browser plugin project references `Quasar.Ui.Abstractions.dll` with the
  worker's published DLL. Quasar Hub passes it as
  `-p:QuasarUiAbstractionsAssembly=<worker>/Quasar.Ui.Abstractions.dll`; a source
  checkout can use a project reference instead. The assembly is a Razor class
  library. A raw DLL reference does not import static web assets or implicit
  framework references; the notice component currently has no static assets, but
  a future `wwwroot` or scoped CSS would need a project reference or an explicit
  import.
- Inject `IQuasarDialogService` or `IQuasarToastService` in a browser component.
  `Show<TComponent>` returns the dialog reference immediately;
  `ShowAsync<TComponent>` returns the same reference as an awaitable task.
  Await `reference.Result` for the dialog result. Both render the
  plugin component in a native modal `<dialog>`; the component can inject
  `IQuasarDialogInstance` to close with a `QuasarDialogResult`. A supplied
  cancellation token is observed for the dialog's lifetime: canceling before it
  opens returns a canceled result, and canceling while it is open closes it with
  a canceled result. Toasts support severity, duration, actions, icons, and
  interaction-required mode. When a toast closes while it holds focus, whether the user or
  the page closed it, `quasar-ui.js` returns focus to the control that was focused last
  outside a toast, without scrolling the page, even if nothing had focus when the toast
  got it. If that is not possible, focus goes to that control's nearest ancestor that can
  take it, and after that the same way to the controls focused before it, up to ten in
  all. This also works when a script takes focus from the toast and it is lost afterwards,
  for example when the toast action opens a dialog and the dialog closes. Once the user
  has moved focus elsewhere, closing the toast does not move it. Anything inside
  `aria-hidden="true"` is skipped. After a touch or pen press, and until the next key or
  mouse press, editable elements, labels, frames, custom elements without an open shadow
  root and elements whose open shadow root delegates focus are skipped as well, so the
  on-screen keyboard does not open. The same goes for other elements that had focus only
  through a closed shadow root, unless they have a `tabindex`. An Enter or Space key that
  is still held down when focus returns does nothing until it is pressed again, except
  inside a frame, where the page cannot see the keys. The rule follows the public
  `.quasar-toast` class, so plugin markup that uses the class gets it too, except inside a
  shadow root. The page cannot see focus go straight from one frame to another by keyboard
  or script; it then returns to the first frame.
- `ShowMessageBoxAsync(title, message, yesText, noText, cancelText, options)`
  returns `Task<bool?>`: `true` for Yes, `false` for No, and `null` for
  Cancel, the header close button, Escape, a backdrop click, navigation, or a
  canceled token. Omit `noText` or `cancelText` to hide that footer button; the
  header close button is always shown. It renders the built-in native message
  box and does not reference MudBlazor. Keep `Modal` and `CloseOnNavigation`
  enabled for a blocking confirmation; the primary button is always shown. Line
  breaks in `message` are preserved. With no `noText` or `cancelText`, the box
  has one primary footer button and a header close button; it is a confirmation,
  not a notification. A canceled token also closes a box that is already open.
  Use `ShowAsync<TComponent>` for rich content or more than three choices.
- A cancellation closes the dialog only while it is still open. If a button was
  already pressed, that choice wins.
- A dialog or message box asked for before a dialog host is mounted is queued and
  opens when a host mounts. If no host mounts within 10 seconds, it completes as
  canceled (`null` for a message box) and a warning is logged. Canceling the token
  ends the wait earlier.
- At most `MaxVisibleToasts` toasts are kept, five by default. A new toast removes the
  oldest one that does not require interaction, or the oldest one when all of them do.
- The host supplies focus trapping, focus return, Escape/backdrop policy, top-layer
  stacking, scroll locking, accessible roles, and the active palette. Opening
  and closing a modal preserves the dashboard's scroll position.
- Set `QuasarDialogOptions.Modal = false` for a modeless dialog. It uses the
  native `show()` behavior: no backdrop, no focus trap, no scroll lock, and the
  page stays interactive. Modeless dialogs show a small drag handle by default;
  set `Draggable = false` to turn it off. They also show a standard bottom-right
  resize grip by default; set `Resizable = false` for a fixed-size panel. The
  dialog keeps its top-left corner while resizing and is clamped to a minimum
  size and to the viewport. `BackdropClick` and `LockScroll` are ignored while
  modeless. Both handles are keyboard-operable with the arrow keys.
- A modeless dialog closes on navigation by default. Set
  `CloseOnNavigation = false` to keep it open across page changes. The dialog
  component survives because the host lives in the shell, but the page that
  opened it is disposed; pass IDs or data, not page-local objects.
- `IQuasarDialogService` is implemented by the Quasar host. New members are a
  breaking change only for third-party implementations; plugins should consume
  the interface, not implement it.
- `QuasarInlineNotice` is also in `Quasar.Ui.Abstractions.dll`, so dashboard and
  plugin browser pages can use the same native notice component. It supports
  `Severity`, `Role`, `Variant` (Outlined/Filled/Text), `Dense`, `Class`, `Style`,
  `AdditionalAttributes` (for `id`, `data-*`, and extra `aria-*`), and automatic
  `status`/`alert` roles. `Role` overrides the severity default; use
  `Role="status"` for a static warning that should not interrupt, or
  `Role="alert"` for an immediate one. The component renders its live region
  before the content, so a notice inserted dynamically can be announced. Add
  `@using Quasar.Ui.Components` for the component and `@using Quasar.Ui` for
  `QuasarSeverity`.

### Native controls

The same assembly ships the native control kit used by the dashboard. Controls
live in `Quasar.Ui.Abstractions.dll` under `Quasar.Ui.Components`; shared
vocabulary (`QuasarTone`, `QuasarVariant`, `QuasarSize`) is in `Quasar.Ui`.
`QuasarClasses` maps that vocabulary to the dashboard's CSS classes, so a plugin
can give its own controls the same tone, variant and size treatment.

**Page-parity slices.** The display slice replaces the display controls with the native kit:
`QuasarButton`, `QuasarIconButton`, `QuasarChip`, `QuasarTooltip`,
`QuasarInlineNotice`, `QuasarProgress` and `QuasarOperationLoader`. The form slice
replaces `QuasarForm`, `QuasarTextField`, `QuasarNumberField<T>`, `QuasarSelect<T>`
(with `Items` or child `QuasarSelectItem<T>`), `QuasarCheckbox`, `QuasarSwitch`,
`QuasarRadioGroup<T>`, `QuasarDateField` and `QuasarTimeField`; the last two now bind
`DateTime?`/`TimeSpan?` as the #477 pages expect, and the new `QuasarDateOnlyField` /
`QuasarTimeOnlyField` bind `DateOnly`/`TimeOnly`. The navigation slice replaces
`QuasarMenu`, `QuasarMenuItem`, `QuasarSubmenu`, `QuasarContextMenu`, `QuasarPopover`,
`QuasarTabs` with `QuasarTabItem` or `QuasarTabPanel`, `QuasarDisclosure`,
`QuasarAccordion`, `QuasarList` and `QuasarListItem`. The table slice replaces
`QuasarTable<T>`, `QuasarTableColumn<T>`, `QuasarTableCell`, `QuasarTablePager` and
`QuasarTableState`/`QuasarTableData<T>`, and adds the whole table family:
`QuasarDataGrid<T>`, `QuasarCompareTable<T>`, `QuasarTableColumnGroup`,
`QuasarAggregate`, `QuasarColumnPin`, `QuasarTableSelectionMode` and the row, selection,
aggregate and export helpers. The old
`Quasar.Components.Shared` copies of `QuasarProgress` and `QuasarOperationLoader` are
gone; rebuild a plugin that used them. See [Native controls](QuasarNativeControls.md) for
the new parameters and examples.

- Form controls: `QuasarForm`, `QuasarTextField`, `QuasarNumberField<T>`,
  `QuasarSelect<T>` with `QuasarSelectItem<T>`, `QuasarCheckbox`, `QuasarSwitch`,
  `QuasarRadioGroup<T>`, `QuasarDateField`/`QuasarTimeField` (`DateTime?`/`TimeSpan?`),
  `QuasarDateOnlyField`/`QuasarTimeOnlyField` (`DateOnly`/`TimeOnly`), `QuasarButton`,
  and `QuasarValidators.From`, which wraps a synchronous check that returns an
  error message.
- Display and navigation: `QuasarChip`, `QuasarTooltip`, `QuasarMenu` and
  `QuasarMenuItem`, `QuasarSubmenu`, `QuasarContextMenu`, `QuasarPopover`,
  `QuasarTabs` with `QuasarTabItem` or `QuasarTabPanel`, `QuasarDisclosure` and
  `QuasarAccordion`, `QuasarList` and `QuasarListItem`, `QuasarTable<T>`,
  `QuasarTableColumn<T>`, `QuasarTableCell`, `QuasarTablePager`,
  `QuasarCopyablePath`, `QuasarIcon`, `QuasarIconButton`, and `QuasarIcons`.
  `QuasarCopyablePath` shows a path with a copy button and reports the result
  through `IQuasarToastService`.
- Tables: `QuasarDataGrid<T>` adds totals, grouping, editing, row and column moves,
  windowing, changed-cell highlights, copy, CSV export and saved views. `QuasarCompareTable<T>`
  shows records side by side. `QuasarTableColumnGroup` groups headings, `QuasarAggregate`
  and `QuasarColumnPin` are column options, and `QuasarTableSelectionMode` chooses the
  selection model. See "Tables" in `QuasarNativeControls.md`.
- Each control has its own CSS classes and its own section in the host's
  `quasar-ui.css`, so a control can be restyled or replaced without touching
  another. Shared vocabulary is the exception: the tone, variant and size
  classes from `QuasarClasses`.
- Fields do not use Blazor `EditForm`, `InputBase<T>`, or `EditContext`. Bind
  with `@bind-Value`. A field commits its value when the user finishes an edit:
  on change (blur or Enter) for text and number fields, and on selection for
  the other controls. Set `Immediate` on a text or number field to commit while
  the user types, after a 300 ms pause in typing, and on blur. Use it for
  search and filter boxes.
- Validation is asynchronous: `QuasarValidator<T>` returns
  `QuasarValidationResult`, which carries zero or more messages. `Required` runs
  first, and a required checkbox or switch must be checked. Validation runs
  after each commit, on the first blur of an untouched field, and on
  `QuasarForm.ValidateAsync()`. A newer run cancels the previous one, and stale
  completions are discarded. A field with neither `Required` nor `Validation`
  never validates. `ReadOnly` renders native selects, checkboxes, switches and
  radio buttons as disabled, because they have no read-only state.
- `QuasarNumberField<T>` supports the built-in integer and floating-point types
  and their nullable forms. A change commit clamps to `Min` and `Max`. An empty
  field is `null` for a nullable type and restores the last value otherwise.
  With `Immediate`, a half-typed value is never written back and typed values
  are not clamped until the field loses focus. A whole-number field steps by one
  unless `Step` is set and shows a numeric keyboard. `quasar-ui.js` ignores the
  keys `.`, `,`, `e`, `E` and `+` in it, and `-` when the type is unsigned or
  `Min` is zero or more, so a decimal cannot be typed. A pasted decimal is
  rejected and the last value is restored.
- Every field takes `ErrorText`, an error the owner reports, such as a server
  rejection. It shows at once and makes the field invalid. `OnBlur` runs after a
  blur commits. `QuasarTextField` adds `OnKeyDown` (an `Immediate` field commits
  what was typed before Enter is reported) and a decorative `StartIcon`.
- `QuasarSelect<T>` takes options from `Items`, from `QuasarSelectItem<T>`
  children declared in markup, or both; markup items follow `Items`.
- `QuasarTabs` takes tabs from `Tabs`, from `QuasarTabPanel` children, or both.
  A panel renders its own content when active; with `KeepAlive` (on the tab bar
  or the panel) a panel stays rendered, hidden, once it has been shown. Bind the
  active tab by id with `ActiveTab` or by position with `ActiveIndex`. Panels
  take `Disabled`, `Icon` and `Tooltip`; arrow keys move focus onto a disabled
  tab, which is announced as disabled, but do not open it. See "Navigation and
  popups" in `QuasarNativeControls.md` for the rest.
- `QuasarTable<T>` shows every row when `ShowPager` is false. `RowClass` adds
  classes per row (the item and its page index), `OnRowMouseClick` reports modifier keys for
  multi-selection (it is the raw row click, so stop propagation on controls in such rows),
  `SortedItems` lists the rows in display order (with `LoadData`, the rows the loader returned), and
  `InitialSortKey` with `InitialSortDescending` sorts the first render.
  `QuasarTableColumn<T>` takes custom heading content and a `Class`, and infers
  its row type from the table.
- `QuasarIconButton` takes `Target` for links, adding `rel="noopener noreferrer"`
  for `_blank`.
- `QuasarForm` exposes `IsValid`, `IsValidating`, `IsDirty`,
  `ValidateAsync()`, `CaptureBaseline()`, and form-level `AddError`/`ClearErrors`.
  `CaptureBaseline()` also reports the form as clean through `IsDirtyChanged`;
  call it after a save and after asynchronous data loads into the form.
  A field with `Required` or a `Validation` rule checks its value when it first
  appears and whenever the parent changes `Value`, so `IsValid` and
  `IsValidChanged` are accurate from the first render, including for a new empty
  required field and for a value loaded from a stored configuration. A value
  that fails shows its message and red outline at once. An empty field the user
  has not touched shows nothing until it is edited, left, or checked with
  `ValidateAsync()`, so a new form does not open full of errors. The `Validation`
  delegate therefore also runs once at load. A disabled field is not validated,
  because the user cannot fix it, and a change to `Required` or `Disabled` checks
  the value again. While validators run at load, `IsValidChanged` can report
  false and then true, so treat `IsValid` as final only when `IsValidating` is
  false. A field's `Errors` holds only the messages to show, so read `IsValid`,
  not `Errors`, to decide whether a value is acceptable.
- Tables take either `Items` or `LoadData`, never both. `LoadData` receives a
  `QuasarTableState` (one-based page, page size, sort key, direction, filters and
  tie-breakers) and returns `QuasarTableData<T>`; it is called again on a page, sort or
  `RowsPerPage` change and on `ReloadAsync()`. The old four-value `QuasarTableState`
  constructor is gone; rebuild a plugin that constructed the state directly. `QuasarTable<T>` now
  derives from `QuasarTableBase<T>`, and `QuasarTableColumn<T>.Table` is a cascading parameter of
  that base type; a component that declared the old `QuasarTable<T>` cascading parameter must change. Rows are matched by position
  unless `RowKey` is set; set it, with a unique value per row, when rows contain
  popovers, inputs or other stateful content. `Hover`, `Dense`, `FixedHeader`
  and `Height` style the table. `OnRowClick` raises for a click on a row; it has
  no keyboard equivalent, so give keyboard users a button or link in the row for
  the same action. `DetailTemplate` with `IsExpanded` renders an expanded row.
  `QuasarTableColumn<T>` provides `aria-sort` and the sort button, which needs a
  `SortBy` selector for in-memory rows or a `SortKey` for a `LoadData` table;
  `QuasarTablePager` is the built-in pager.
- Table cells align to the top of each row. A table
  scrolls sideways on a narrow screen by default. Set
  `NarrowLayout="QuasarTableNarrowLayout.Stack"` to turn each row into a card
  below `Breakpoint` (`Small` 600 px, `Medium` 960 px, `Large` 1280 px) and use
  `QuasarTableCell` with a `Label` for each cell so every value is labelled.
- Styles are in the dashboard's `quasar-ui.css`; the controls add no scoped CSS
  or static assets. A plugin built against the DLL alone still receives the host
  stylesheet at runtime. `quasar-ui.js` adds keyboard refinements: tab keys that
  do not scroll the page, arrow-key navigation and focus handling in menus,
  Escape to dismiss a tooltip, and the return of focus when a toast closes.
  Without the script the controls still work.
- `QuasarMenu` positions itself against its trigger with CSS anchor positioning.
  A browser without it opens the menu centred in the viewport.

A native modal uses `showModal()`, which makes everything outside the dialog
inert. The native controls render their popups inside their own subtree or the
top layer (native `<select>`, the Popover API for menus, CSS tooltips), so they
work inside native modal dialogs. A third-party control that renders its popup at
shell level cannot appear above a native modal; use a modeless dialog for it.

See the [Quasar plugin template](https://github.com/CometWorks/quasar-plugin-template)
for a complete two-half plugin: a worker adapter, a browser Razor page, a
reusable dialog component, and a modeless panel that reads a worker operation
across page navigation. Prefer an `AddQuasarSubscription` stream over polling
when the core can push changes.

Customization is a documented contract, not a fixed look:

- `QuasarDialogOptions.Class`/`Style` and `QuasarToastOptions.Class`/`Style` apply
  per invocation. Use a plugin-specific class and scope plugin CSS under it.
- Public CSS variables include `--quasar-dialog-surface`, `--quasar-dialog-text`,
  `--quasar-dialog-border`, `--quasar-dialog-divider`,
  `--quasar-dialog-actions-surface`, `--quasar-dialog-backdrop`,
  `--quasar-dialog-radius`, `--quasar-dialog-shadow`,
  `--quasar-dialog-max-width`, `--quasar-dialog-drag-handle-height`,
  `--quasar-dialog-resize-handle-size`, `--quasar-toast-surface`,
  `--quasar-toast-text`, `--quasar-toast-border`, `--quasar-toast-radius`,
  `--quasar-toast-shadow`, `--quasar-toast-width`, `--quasar-toast-z`, and
  `--quasar-notice-accent`.
- `--quasar-notice-accent` overrides the accent for every notice, including
  severity variants; when it is unset, each severity uses its palette colour.
  Set it on an ancestor container, on the notice, or through `Style`.
- `--quasar-dialog-backdrop` styles the modal backdrop, which covers the whole
  viewport while that dialog is open. It is not scoped to the dialog surface;
  use the neutral default unless the plugin intentionally tints the page for
  that dialog's lifetime.
- Public classes include `.quasar-dialog`, `.quasar-dialog-header`,
  `.quasar-dialog-title`, `.quasar-dialog-content`, `.quasar-dialog-actions`,
  `.quasar-dialog-modeless`, `.quasar-dialog-resizable`,
  `.quasar-dialog-drag-handle`, `.quasar-dialog-resize-handle`, `.quasar-toast`,
  `.quasar-toast-icon`, `.quasar-toast-content`, `.quasar-toast-close`,
  `.quasar-notice`, `.quasar-notice-info`, `.quasar-notice-success`,
  `.quasar-notice-warning`, `.quasar-notice-error`, `.quasar-notice-filled`,
  `.quasar-notice-text`, and `.quasar-notice-dense`.
  Plugins that prefer complete control can render native `<dialog>` markup with
  these classes and inherit the same tokens.
- A dialog body element marked `data-quasar-dialog-description` becomes the
  dialog's `aria-describedby` target. The host observes the dialog body, so a
  description rendered or replaced after the dialog opens is picked up. A
  caller-supplied `aria-describedby` is left alone. The host-owned `<dialog>`
  does not expose an attribute pass-through, so a normal page or plugin
  component cannot set it before the dialog opens; a plugin that renders its own
  native `<dialog>` and calls the JS helper can. The built-in message box uses
  the hook for its message body.
- The contract is additive-only within a major host version. Quasar Hub builds a
  plugin against the exact DLL from the running worker, so a hub-installed
  plugin matches the host that built it. A plugin installed manually can still
  be built against a different contract; the loader does not inspect its
  assembly versions.

Plugins that do not need the shared hosts keep the existing CSS/native-markup
path and do not need the `Quasar.Ui.Abstractions` reference.

## Security and Trust

Quasar UI plugins are not sandboxed. They can execute arbitrary .NET code inside
the Quasar process. Therefore:

- load only reviewed plugins from Quasar Hub by default
- pin plugin commits
- record package hashes after build/download
- show requested nav, endpoint, static asset, and patch contributions before
  enabling a plugin
- require admin approval for plugins that replace built-in pages
- make update diffs visible before applying them

The dialog and toast services are shared by the browser application. A plugin
can read the toast snapshot, remove another plugin's toast, change the global
toast host options, and open any concrete `IComponent` with arbitrary
parameters. This is consistent with the trusted-plugin model; Quasar does not
isolate plugins from one another.

## Implementation Phases

1. Add `Quasar.Plugin.Abstractions`.
2. Add plugin manifest loader and local plugin catalog.
3. Add plugin Razor assembly registration.
4. Convert nav to contribution-driven rendering.
5. Add static asset mounting.
6. Add page/component extension hosts.
7. Add fine-grained inline region outlets for stable declarations.
8. Add first patch targets on Entities and Dashboard.
9. Add generic companion data channel through Quasar.Agent.
10. Use Entity Viewer from its external Quasar UI plugin repository.
11. Add GridBackups companion handlers for audit/grid/snapshot requests.
