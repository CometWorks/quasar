# Simple mode plan

Status: all four phases are implemented, for a single server and a single cluster.
The [handbook page](../skills/quasar-book/DashboardMode.md) describes the result.
[Differences](#differences-from-the-plan) lists where it departs from this plan.

## Objective

Let an admin with one Magnetar server run it without learning about config
profiles, world templates and fleet pages. Simple mode shows one server with its
own settings, mods, plugins and world. Advanced mode is today's dashboard. An
admin can switch either way at any time without data being converted.

## Decisions

1. **Simple mode is a view, not a second data model.** The server keeps its
   `ConfigProfileId` and save. Simple mode creates and edits the profile behind
   the scenes and never says "profile". Supervisor, runtime preparation, API,
   CLI, backups and UI plugins behave the same in both modes.
2. **Simple mode manages one selected target: a server or a cluster.** The
   target is stored explicitly, not derived from "only one exists". Converting a
   server to a cluster leaves the stopped source server in place, so a count
   would break on the most natural upgrade path.
3. **Both kinds of target work from phase 1.** Phase 3 added staging and applying
   to the Settings pages.
4. **The mode is per installation.** Every admin sees the same dashboard, and
   support can ask "which mode?" once.
5. **Hiding is not security.** Existing permissions still decide what a user may
   do. Direct links to hidden pages keep working.

## Should Simple mode manage a cluster?

Yes. Day-to-day, a cluster is also one world, one address, one mod list and
Start/Stop/Restart, so the same pages fit. The differences to handle:

| Topic | Standalone | Cluster |
| --- | --- | --- |
| Saving settings | Written to the profile, applied on next start | Profile must also be staged on every host, then applied as an update. A later edit invalidates the staged copy, so every save restages |
| Unsupported settings | None | Password, group whitelist, bans, reserved slots, non-public Online Mode |
| Changing the world | Import into the stopped server | No direct import. Hidden |
| Creation | Name, port, world | Also needs Linux, a connected host machine and a compatible release |
| Failure handling | Start/stop errors | Recovery, partial updates, host connectivity |

Simple mode therefore covers a cluster's status, Start/Stop/Restart, settings,
mods, plugins, players, chat and backups. Nodes, partitions, regions, hosts,
releases and recovery stay on the existing cluster page behind **Cluster
details**. Recovery and failed updates must show on the Simple home page with a
link there; they are never hidden.

## What the admin sees

Navigation in Simple mode:

| Item | Content |
| --- | --- |
| Server | Status, Start/Stop/Restart, players, sim speed, join address, latest error, console |
| Settings | Name, port, max players, password, admins and common world options first; all other world options under **More settings** |
| Mods | Existing mod list and Workshop search |
| Plugins | Existing plugin selection and plugin settings |
| World | Current save, import a world, start from a shipped world |
| Players, Chat, Logs | Existing pages, fixed to the target |
| Backups | Existing page |
| System | Updates, Security, Notifications, Appearance, mode switch, and a link for each installed UI plugin |

Hidden: Configs, Worlds, Hosts, server filters, clone, profile and template
pickers, launch paths, CPU affinity and health tuning. Analytics, Entities,
Access, Discord, Listings and Audit move into a collapsed **More** group.

### First setup

The first screen asks **Simple (one server)** or **Advanced (several servers,
shared profiles)**, with Simple preselected. Simple setup is one form:

1. Server name and port. Server ID is generated.
2. World: shipped world, folder, ZIP, or import an existing DS/Torch server.
3. **Create server**, then **Start**.

This replaces today's template, profile, server editor and create-save steps.
`ServerWorldImportService.CreateAsync` already creates the server, its save and
a new profile together without a template. Missing piece: the import form offers
shipped worlds only for templates, so enable them for new servers too.

## Switching

**To Simple** needs server and config editing permission.

- One server or cluster: selected automatically. Several: the admin picks one.
- Others keep running and keep their schedules. The Simple home page always
  shows "N other servers are managed in Advanced mode" with their running count.
- If the server shares its profile, the switch makes a private copy and assigns
  it. Otherwise a Simple settings change would silently alter other servers.
  Cluster setup already makes a private copy; if an older cluster shares one,
  show who shares it and require the change in Advanced.
- Custom paths, CPU affinity or launch arguments stay in force. The settings
  page says "This server has advanced settings" and links to them.

**To Advanced** changes only the mode. The profile appears under Configs as
"<server name> settings".

**Defaults:** existing installations stay in Advanced. One with a single server or
cluster is asked once whether to switch. A fresh installation gets the choice. If the target is deleted, Simple mode shows target selection or
setup. It does not silently switch mode.

## Implementation

### Phase 1: mode and navigation

- `ControlModeService`, stored in `control-mode.json` (`mode`, `targetKind`,
  `targetId`), following `BrandingService`. Add the file to the backup
  allow-list in `QuasarBackupService`.
- SDK operations `control-mode.read` (CanView) and `control-mode.save`
  (CanEditServers and CanEditConfigs), with an audit entry.
- `NavMenu.razor` renders by mode. It is static server markup, so switching
  reloads the page. Plugin nav items must appear in both modes.
- **Dashboard mode** page with target choice, private profile copy and the notice
  for other servers.
- **Settings** page: the config profile editor fixed to the target's profile
  (moved forward from phase 2 so both target kinds are usable).

### Phase 2: Simple standalone server

- `Home.razor` renders a new `SimpleHome` in Simple mode, built from the existing
  fleet status and lifecycle operations.
- Settings combines the short identity form with the fixed-profile editor from
  phase 1. Split Mods and Plugins into menu items.
- **Save** and **Save and restart**, plus "Restart to apply" when the profile
  changed after the process started. Today's editor has no such indicator.
- One-form first setup, with shipped worlds enabled for new servers.
- Players and Chat preselect the target and hide their server filter.

### Phase 3: Simple cluster

- **Save** stores and stages the profile with progress. **Apply and restart** uses
  the existing pending update, including its backup. Failed staging keeps the
  running cluster and shows the reason.
- Hide the unsupported settings using `QuasarClusterProfileRules`.
- **Convert to cluster** from Simple mode. On success, offer the cluster as the
  new target; the stopped source stays available.

### Phase 4: create a cluster from Simple mode

Optional, only if phase 3 shows demand. Reuse guided setup with one-machine
defaults. It needs a world template today, so either create one internally or let
setup accept a staged world.

## Differences from the plan

- `Home.razor` renders both modes. There is no separate `SimpleHome`.
- The restart notice compares the profile's save time with the process start. It
  covers world options, mods and plugins, not the server definition.
- Creating a cluster creates a world template and a cluster profile behind the
  scenes. They stay in Advanced mode, also when the setup is refused.
- Quasar makes the server or cluster ID. It skips the ID of a deleted one, whose
  folder or reservation remains.
- Changing the world with the new world's settings leaves the old profile unused.

## Checks

- Mode service: defaults for fresh and existing installs, missing target, invalid
  file, backup and restore.
- Switching: round trip leaves definitions unchanged except for a needed private
  profile copy; a shared profile never changes for another server; running
  servers keep running.
- Permissions: a viewer cannot switch, and a hidden page still enforces its own
  policy.
- Navigation: every UI plugin item is reachable in both modes.
- Cluster: every save restages; failed staging leaves the active deployment.
- Phases 1 to 3 call existing lifecycle and update operations, so the TLA+ models
  should not change. If stage-and-apply becomes one worker operation, update
  the cluster update model first.
- Update the handbook (`FirstSetup`, `Servers`, `ConfigProfiles`, `Clusters`,
  `Overview`), `README.md` and `Docs/Configuration.md` with each phase.

## Decided

- Fresh installations preselect Simple; existing ones stay in Advanced.
- The mode is per installation, not per user.
