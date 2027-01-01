# Quasar browser SDK

The version 1 SDK provides typed operations, a shared authorized dispatcher,
endpoint authorization settings, binary reads, staged uploads and subscriptions.
All 15 Entity Viewer operations use it. Built-in analytics and log downloads use
the same API. Local sessions use HTTP(S). Hosted sessions use the HTTPS tunnel
until a direct WebRTC peer is confirmed. New operations then use that peer.
See the [transport contract](QuasarSdkTransport.md) for verified session binding,
expiry/logout, resource limits and commit behavior.

## Third-party interfaces

The third-party interfaces are the browser SDK v1 client and the typed
operation, read, upload and subscription contracts documented on this page.

## Register an operation

Use `Quasar.Plugin.Abstractions.Operations` in the plugin's existing
`ConfigureServices` method. The plugin owns request/response types and feature
validation; Quasar owns transport and authorization.

```csharp
services.AddQuasarOperation<StatusRequest, StatusResponse>(
    context.PluginId, "status.read", [QuasarPolicyNames.CanView],
    async (caller, request, token) =>
        await caller.Services.GetRequiredService<PluginStatusService>()
            .ReadAsync(request, token));
```

Plugin and operation IDs are lowercase identifiers of at most 128 characters.
Duplicate IDs fail startup. The default policy list must contain registered
policies; missing, empty or unknown policies deny invocation. Every operation
requires an authenticated principal accepted by Quasar, independently of policy
overrides. A plugin does not need an endpoint-specific auth attribute for this.
Existing machine credentials remain restricted to their existing APIs.

For a read-only legacy URL that must share the operation's settings, use:

```csharp
endpoints.MapQuasarOperationRead(
    "/_quasar/plugins/example.plugin/api/status", context.PluginId, "status.read");
```

This maps to the same dispatcher rather than adding an independent handler or
static policy gate. Preserve any additional feature checks in the registered
handler. Other existing plugin endpoints remain supported.

## Operation metadata, audit and undo

Every registration helper takes an optional `QuasarOperationMetadata`:

```csharp
services.AddQuasarOperation<SetMotdRequest, SetMotdResponse>(
    context.PluginId, "servers.motd.set", [QuasarPolicyNames.CanEditConfigs],
    async (caller, request, token) =>
    {
        var service = caller.Services.GetRequiredService<MotdService>();
        caller.Undo!.SetData(new { request.Server, before = service.Get(request.Server), after = request.Text });
        caller.Undo.Server = request.Server;
        return await service.SetAsync(request.Server, request.Text, token);
    },
    new QuasarOperationMetadata { Reversal = QuasarReversal.Undo, Undo = new MotdUndo() });
```

- `Effect` is `Read` or `Change`. Read and subscription operations default to
  `Read`, JSON and upload operations to `Change`. Declare `Effect = Read` on a
  JSON operation that changes nothing. Quasar writes an audit entry for every
  change operation call, and an assistant can only propose a change. A call
  that throws `QuasarOperationException` with a 4xx status is audited as
  refused with its message as the reason; a 5xx status or any other exception
  is audited as failed.
- `Area` is a lowercase identifier such as `servers` or `config`. It defaults to
  the first `.`-separated segment of the operation ID.
- `Reversal` is `NotReversible` (the default), `NothingToReverse` (a save, a
  kick, a chat message) or `Undo`, which needs an `IQuasarUndoHandler` in `Undo`.
- `Deadline` replaces the 30-second deadline of JSON operations; 1 to 300 seconds.
  An invalid value fails registration.
- `AgentAccess = Denied` closes the operation to both agent principals.
- `Description` is one or two plain sentences for a person or a model: what the
  operation does, what it returns and when it applies. The assistant uses it as
  the tool description, so mention defaults and limits of the request there.

`QuasarOperation.RequestType` is the request type a registration helper
deserializes, so a consumer can build the input schema with
`JsonSchemaExporter.GetJsonSchemaAsNode(options, operation.RequestType)`. Keep
request types plain records of strings, numbers, booleans, lists and nested
records; nullable properties and defaults show up in the schema.

During a change operation, `QuasarOperationContext.Undo` records what an undo
needs: `SetData` for small values kept inline in the audit entry,
`AddBlobAsync` for files, such as a replaced file or a grid blueprint, and
`Server` for the audit page's server filter. An `Undo` operation that records
nothing is audited as not reversible.

Undo is for admins only, from the **Audit log** page. Quasar first calls the
handler's `CheckAsync`: null means the current state is still what the change
left; otherwise it returns a short description of the difference, which the
admin sees before choosing **Undo anyway**. Then it calls `ReverseAsync` and
writes a new entry that points at the reversed one. The handler gets the
recorded data and the entry's blob folder in `QuasarUndoContext`. The admin
needs `CanManageSecurity` and the operation's current policies, checked like an
approver's (see Proposals): no person satisfies `CanActAsPlayer`, so
`CanControlServers` stands in for it. Undo data and blobs expire with the
entry, after `Quasar:Audit:RetentionDays` (default 30).

The audit log is `audit/<yyyy-MM>.jsonl` in the Quasar data folder, one JSON
object per line, with blobs in `audit/blobs/<entry id>/`. Argument values whose
names look like a password, token, secret or key are stored as `<redacted>`.
`IQuasarAuditLog` lets a plugin record an agent's proposal, decide it and
query entries. Only changes made through the operation registry are audited.

### Proposals

`RecordProposalAsync` writes a `proposed` entry from the agent principal. Core
records who the agent acts for from the real principal: the asker's sign-in
provider and subject for the assistant, the Steam ID, player name, Discord
user ID and the server the player asked from for the player agent. A plugin never rebuilds an agent principal itself:

- `ApproveAsync(approver, proposalId)` rebuilds the agent from the proposal
  entry and dispatches the recorded operation and arguments with
  `ApprovedBy = approver`, so the agent's role, the asker's policies and the
  approver's policies are all checked at approval time. The approver needs
  the operation's current policies with `CanControlServers` in place of
  `CanActAsPlayer`, so a player agent's proposal needs server control. Undo
  and `RejectAsync` use the same rule. The `approved` entry names the proposal in `proposal`.
- `RejectAsync(approver, proposalId, reason)` writes a `rejected` entry linked
  to the proposal, after checking that the approver could have approved it.
  Pass a null approver when the plugin lets a proposal expire; the reason is
  then `expired`.

Both refuse an entry that is not a proposal or was already approved or
rejected; approval also refuses one past the retention period. A refused
approval (the approver or asker lacks a policy) leaves the proposal open.
Proposals whose arguments had redacted values cannot be approved.

### Agent principals

Quasar core builds two agent principals in process: the admin assistant, which
acts for a person, and the player agent, which acts for one player. Nothing
read from a cookie, token, header or the SDK wire can be one. A plugin creates
the assistant with `IQuasarAgentPrincipals.CreateAssistantAsync`, which needs a
person allowed `CanUseAssistant` (editor and admin by default). Test for an agent
with `principal.IsQuasarAgent(out var agent)`.

For an agent call the dispatcher also:

- refuses operations declared `AgentAccess = Denied`, operations whose
  effective rule requires `CanManageSecurity` or `CanShutdownQuasar`, and
  operation IDs starting with `security.`, `rbac.`, `auth.`,
  `service-principals.`, `update.`, `updates.`, `workshop.credentials`,
  `discord.token`, `assistant.settings` or `llm.`, under any plugin ID;
- checks the agent's own roles from `agentRoles` in `rbac.json` (assistant
  `editor`, player none by default; never `admin`);
- checks the assistant's asker too, so it never does more than the asker could
  do by hand, and the approver of a proposal (`QuasarOperationContext.ApprovedBy`).

`IQuasarAgentOperations.IsAvailableToAgentsAsync(pluginId, operationId)` tells
a plugin whether to offer an operation to an agent at all: false when it is
unknown, disabled, has an invalid rule, or the deny list above refuses it under
its current effective rule, RBAC overrides included. It does not check any
caller's roles; the dispatcher still does that at call time.

Player-scoped operations use the `CanActAsPlayer` policy. No role grants it and
a role override cannot; only the player agent satisfies it.

### Chat commands

A UI plugin adds chat commands by registering `IQuasarChatCommand`
implementations in DI (`Quasar.Plugin.Abstractions.Commands`). `Info` names the
command and its one text argument:

- `Name`: 1 to 32 lowercase letters, digits or hyphens. Core's own commands
  (`link`, `whisper`, `faction-channel`, `help`, `stop`, `restart`, `quit`) can't
  be taken, and when two plugins pick the same name the first one wins. Core
  logs the commands it leaves out.
- `Scope`: `Player` commands are `!name <argument>` in game on every server and
  cluster node, and `/name` on Discord with private answers. `Admin` commands
  are `/name` on Discord only, answered in the channel.
- `Description`, `ArgumentName`, `ArgumentDescription`: shown in `!help` and in
  the Discord command list (at most 100 characters each).
- `Acknowledgement`: the reply the player sees in game right after sending,
  such as "Asking the assistant...". The answer comes later.

Core builds the caller; a plugin never does. `HandleAsync` gets a
`QuasarChatCommandRequest`:

- `Caller`: for a player command, the player-agent principal, or null for a
  Discord user who has not linked a Steam account. For an admin command, Quasar resolves the verified link,
  builds the Steam principal with its current runtime roles, and calls the plugin
  only if the principal has the Quasar `admin` role. The Security page shows the
  linked Discord account on the Steam subject's row.
- `ConversationKey`: `steam:<SteamID64>` for a player, which follows them
  across cluster nodes and to Discord once linked; `discord:<user id>`
  otherwise.
- `Text`: trimmed, at most 2000 characters, never empty.
- `Source`: `Game` with the standalone server's or cluster's unique name and,
  on a cluster, the node; or `Discord` with the user and channel IDs.
- `ReplyAsync`: whispers in game, split into messages of at most 500
  characters and 12 per answer (the last one reads `…(cut)`), or the Discord
  reply, split at 2000 characters.

When Quasar.Agent connects, Quasar sends it the player commands in a
`chat-commands` wire message, and the agent registers each one as a Magnetar
chat command the next game tick. A use comes back as a `player-request` wire
message with the command name as its kind; Quasar takes the server from the
authenticated connection and the Steam ID and name from the game session.
Plugin commands need Magnetar 2.4.3.6 or later, the first to pass
arguments to a command root's default command. Magnetar can't drop a
registered command, so a command whose plugin is gone stays until the server
restarts and answers that it is not available.

`!authorize` directs players to run `/authorize` in the server's Discord. The `!link` and Discord `/link` code exchange is
removed. Only browser-authenticated pairs identify player callers; old links need
reauthentication. Conflicting pairs are rejected. See
[Player authentication](PlayerAuthentication.md) for server authorization,
whitelist, promotions and priority access. Admins can remove links on **Access → Linked accounts**;
these identity links do not grant dashboard roles.

### Notice sources

An `IQuasarNoticeSource` (`Quasar.Plugin.Abstractions.Notifications`) registered in DI adds `QuasarNotice` entries (key,
title, body, URL, time, severity) to web push notifications and the
notification list of a signed-in account. `GetNoticesAsync` gets that account
as a `ClaimsPrincipal` with its current roles (the push sweep rebuilds it from
the role mapping each time), so a source can check a policy on it with
`IAuthorizationService`, for example to tell only the admins who could approve
a proposal. A browser gets each key once.
Keys must be 1 to 256 characters and not start with the announcement prefix,
the URL must be a path inside Quasar (`/...`), and severity is `info`,
`warning` or `critical`. A source that throws is skipped.

### Discord channels

For Discord-specific commands, autocomplete, buttons, select menus and modals,
see [Discord commands and interactions](QuasarPluginSystem.md#discord-commands-and-interactions).

`IQuasarDiscordChannels.PostAsync(channelId, text)`
(`Quasar.Plugin.Abstractions.Discord`) posts through Quasar's bot
to a text channel of the configured guild, for example a proposal with a link
to the approvals page. Text over 2000 characters is split into up to 5
messages. Mentions are never resolved, so a model-written `@everyone` or role
mention pings nobody. It returns false when the bot isn't connected, the text
is empty, or the channel isn't in the guild.

`PostMessageAsync` posts one `MessageBuilder` message, such as an embed, and returns
its ID. `EditMessageAsync` and `DeleteMessageAsync` change that message later. Use them
for a message that stays current, such as a leaderboard:

```csharp
using Quasar.Plugin.Abstractions.Discord;
using SimpleDiscordNet;

var message = new MessageBuilder().WithEmbed(new EmbedBuilder()
    .WithTitle("Leaderboard")
    .WithDescription(text)
    .WithTimestamp(DateTimeOffset.UtcNow));

var result = savedId is null
    ? QuasarDiscordMessageResult.Gone
    : await discord.EditMessageAsync(channelId, savedId, message, token);
if (result == QuasarDiscordMessageResult.Gone)
{
    var deleted = savedId is null
        ? QuasarDiscordMessageResult.Gone
        : await discord.DeleteMessageAsync(channelId, savedId, token);
    if (deleted != QuasarDiscordMessageResult.Unavailable
        && await discord.PostMessageAsync(channelId, message, token) is { } newId)
        await SaveIdAsync(newId);
}
```

- Save the ID on disk, so your plugin edits the same message after a Quasar restart.
- `Gone` means the bot can't change that message: someone deleted it, another bot posted
  it, or the bot lost its access to the channel. The CometWorks bot can also answer `Gone`
  for a message of its own. The message may still be there, so delete the old one first,
  as above, then post a new one. If the deletion returns `Unavailable` or posting returns
  null, keep the old ID and try again later.
- `Unavailable` means nothing is known to have changed: the bot isn't connected, an ID
  isn't valid, the channel isn't in the guild, or Discord didn't answer or refused the
  request for another reason than those of `Gone`. Keep the ID and try again later. Posting
  a new message here leaves two.
- A failed post returns null. If Discord did not answer, the message may have been posted
  all the same, and posting again leaves two.
- An edit replaces the text, embeds and components your builder has. A part it doesn't have
  stays as it was, so give every edit the same parts. To drop an embed or buttons, delete
  the message and post a new one. Empty text removes the text. Files you add replace the
  old files. Polls and replies can't be changed.
- A message Discord finds invalid, such as one that is too long, gives `Unavailable` every
  time. Quasar's log says why.
- `DeleteMessageAsync` deletes any message the bot may delete, including other people's
  where it can manage messages. Pass only IDs that `PostMessageAsync` returned.
- Don't use `WithForumPost`. It isn't supported, and Quasar can't check for it.
- Use a regular channel instead of a thread for a message that stays current.
- Mentions are never resolved: the calls turn them off on your builder. Escape game and player text
  yourself, because Discord still applies markdown and links.
- A builder with parts that can't go in one message, such as an embed and a layout, throws
  `InvalidOperationException`.
- If you cancel the token during a post, the message can appear without its ID reaching
  you. Pass a token that lasts until the call returns.
- Edit no more often than you need. Your calls count toward the
  [limits](Configuration.md#discord-message-limits) of the bot Quasar uses for its own
  messages.

### Player operations

Core registers two player agent operations under `quasar.core`, with the
default policy `CanActAsPlayer` and area `my`. UI plugins can add more under
the same policy; the assistant plugin adds its Grid Backups ones (`my.grids`,
`my.grid.backups`, `my.grid.losses`, `my.grid.restore`). None takes a player:
the Steam ID comes from the calling player agent, and a `steamId` in the
request is ignored. A request may name a server with `uniqueName` (a standalone
server or a cluster unique name). Without it, the server the player asked from
is used; a Discord request with more than one server online gets 400 with the
list. Each one has a `Description` for an agent's tool list.

| Operation | Kind | Request | Result |
| --- | --- | --- | --- |
| `my.server.info` | read | `uniqueName?` | name, cluster, status, players online, server description and message of the day of its config profile |
| `my.grid.locate` | read | `gridId`, `uniqueName?` | `gps` (`GPS:name:x:y:z:`) of a grid in the world; 403 unless the player is among its big owners, 404 when it isn't there |

### Server queries

`IQuasarServerQueries` (`Quasar.Plugin.Abstractions.Servers`) answers what a
companion plugin can't answer alone, mostly where things are on a cluster:

- `GetServers()`: the online standalone servers and clusters, each cluster with
  its regular nodes (never the World Authority), each node with its agent ID,
  cluster node ID and loaded Magnetar plugins.
- `FindPlayer(server, steamId)`: the agent ID of the node the player is on.
- `FindGridsAsync(server, gridIds)`: the node that has each grid now; on a
  cluster the node that owns it wins over one with a copy.
- `FindPositionOwnerAsync(server, x, y, z, radius)`: the node that owns the
  grid or character nearest the position within the radius, through the
  agent's `ResolvePositionOwner` command.

The agent IDs are companion request targets. For slow companion operations,
`IQuasarCompanionChannel.SendAsync` has an overload with its own timeout
instead of the 30 s default.

## Browser requests

In `ConfigureEndpoints`, expose a Quasar-owned discovery module at each plugin
asset prefix, for example:

```csharp
endpoints.MapQuasarSdkClient("/_quasar/plugins/example.plugin/_sdk/client.js");
```

The browser feature imports the bridge relative to its own asset URL. Quasar
initializes it with the correct local or hosted panel base:

```javascript
import { client } from "./_sdk/client.js";

const stop = new AbortController();
try {
    const status = await client.request("example.plugin", "status.read", {}, { signal: stop.signal });
    renderStatus(status);
} catch (error) {
    if (error.name !== "AbortError") showError(error.message);
}
// On feature teardown: stop.abort(). Shared clients remain available to other features.
// A client owned solely by this view can instead be disposed with client.dispose().
```

Use `createClient({ baseUrl })` from `/_quasar/sdk/v1/client.js` only when the host
already supplies an explicit same-origin panel URL ending in `/`. Plugin code
must not guess a panel ID or discover a private network address. A standalone
preview must explicitly supply an adapter; importing the module grants no session.

The client obtains a request-verification token from the authenticated
`/_quasar/sdk/v1/session` endpoint and posts JSON to
`/_quasar/sdk/v1/operations/<plugin-id>/<operation-id>`. It preserves the panel
prefix, sends same-origin credentials, propagates cancellation and refuses
redirects. It does not retry operations. `QuasarSdkError.status` distinguishes
HTTP errors; aborted requests retain the browser's cancellation error.

Control JSON is limited to 64 KiB and depth 32, with a 30-second handler deadline.
The handler must honor cancellation before side effects. A timed-out write can
have an unknown result, so callers must not blindly replay it. Responses are
private no-store. Use the streaming API for large binary data rather than
base64-encoding bytes into control JSON.

The client renews its request-verification token when the last one is a minute
old. Responses from the SDK endpoint group therefore also carry `no-cache`:
ASP.NET Core sets `no-cache, no-store` when it issues a token and logs a warning
if the response already has a `Cache-Control` without `no-cache`. An endpoint
that issues tokens must include `no-cache` when it sets the header itself.

For a Razor plugin that opens a modeless dialog and polls an operation across
page navigation, see the
[Quasar plugin template](https://github.com/CometWorks/quasar-plugin-template).

## Reads, uploads and subscriptions

Register feature-owned resource definitions, never browser-supplied filesystem
paths or machine credentials. The dispatcher checks the declared/effective policy
before the handler runs. Features retain consent, ownership and target validation.
All code below belongs in the plugin's existing service registration method.

```csharp
services.AddQuasarRead<ReportRequest>(context.PluginId, "report.read", [QuasarPolicyNames.CanView],
    async (caller, request, token) =>
    {
        var reports = caller.Services.GetRequiredService<ReportService>();
        var report = await reports.FindOwnedAsync(caller.User, request.Id, token);
        return new QuasarRead(open => reports.OpenAsync(report, open), "application/octet-stream",
            FileName: report.Name, Length: report.Length, EnableRanges: true,
            ValidateAsync: check => reports.VerifyOwnershipAsync(caller.User, report, check));
    });

services.AddQuasarUpload<ImportRequest, ImportResult>(context.PluginId, "report.import",
    [QuasarPolicyNames.CanEditConfigs], maximumBytes: 8 * 1024 * 1024,
    async (caller, request, staged, token) =>
    {
        var reports = caller.Services.GetRequiredService<ReportService>();
        // staged is complete, private, bounded and rewound. No feature write yet.
        var validated = await reports.ParseAndValidateAsync(staged, token);
        return new QuasarUpload<ImportResult>(async commit =>
        {
            await reports.VerifyImportTargetAsync(caller.User, request, commit);
            return await reports.ApplyAtomicallyAsync(request, validated, commit);
        });
    });

services.AddQuasarSubscription<WatchRequest, StatusResponse>(context.PluginId, "status.watch",
    [QuasarPolicyNames.CanView], (caller, request, token) =>
        caller.Services.GetRequiredService<PluginStatusService>().ObserveAsync(request, token));
```

These example feature types/services are plugin-defined. The SDK rechecks current
authorization immediately before upload commit. It deletes partial staging on
failure/cancellation and removes successful staging on disposal. A feature must
apply atomically and honor cancellation; once committed, a disconnect does not
imply rollback. `caller.EnsureAuthorizedAsync(token)` is also available for a fresh
check before JSON-handler side effects. Ongoing reads use `ValidateAsync` for
feature checks; subscriptions must honor cancellation during enumeration.

```javascript
const report = await client.openRead("example.plugin", "report.read", { id }, { signal });
try { await report.body.pipeTo(destination, { signal }); }
finally { await report.dispose(); }

const upload = await client.openWrite("example.plugin", "report.import", { targetId }, { signal });
try { const result = await upload.write(file); showResult(result); }
finally { await upload.dispose(); }

for await (const item of client.subscribe("example.plugin", "status.watch", {}, { signal })) {
    renderStatus(item);
}
// Breaking the loop, aborting or disposing cancels the owned subscription.
await client.download("example.plugin", "report.read", { id }, { fileName: "report.bin", signal });
```

Reads use native Web Streams; uploads accept native Blob/File or supported request
streams. Downloads use an SDK-owned native browser URL, avoiding a full JS buffer.
HTTP resources are single-use and bound to the verified browser session. Four
resources per session, 16 per user and 64 per worker limit concurrency; unclaimed
leases expire after one minute and active resources after ten minutes. Queues and
buffers stay bounded. A policy/role change, session expiry, logout, feature
revocation or cancellation ends active work. The owner must dispose its handle.
The client skips the cleanup request after a clean read or upload completes.
HTTP DELETE is idempotent and returns 204 if the current session has no matching
resource.

`QuasarSdkError.status` includes 400 invalid input/CSRF, 401 unauthenticated/expired,
403 denied/disabled, 404 missing or foreign resource, 409 already claimed,
413 input/upload too large, 416 unsupported range, 426 browser protocol mismatch,
429 capacity and 504 cooperative JSON deadline. Features can supply other explicit
statuses through `QuasarOperationException`. After a write timeout/disconnect,
check feature state before retrying; mutations have no automatic replay.

The 64 KiB limit applies to request control JSON and individual subscription
items. JSON responses such as scenes/analytics may be larger; HTTP serializes
them as response bodies. A peer adapter must frame/chunk large responses while
bounding outstanding bytes, rather than rejecting existing feature responses.

## Administrator authorization settings

On **UI Plugins**, expand **Plugin endpoint authorization** to list registered operations,
their declared policies, effective policies and installation overrides. The section
is collapsed by default.
Administrators with current `CanManageSecurity` permission can disable an
operation or replace its required policies. All selected policies must pass.
**Restore declared policies** removes the operation binding override; shared
policy role overrides remain in effect.

**Shared policy role grants** changes which Quasar roles satisfy a role-based
policy. It affects every endpoint using that policy, including ordinary Quasar
routes. Empty role grants deny that policy. The editor rejects unknown policies
and roles and prevents removing `admin` from `CanManageSecurity`. Scope, ownership
and other non-role policy requirements are retained. Policies consisting only
of scope/resource assertions cannot be turned into role grants through this UI.

Settings use the existing `rbac.json`. For example:

```json
{
  "policyOverrides": {
    "CanView": ["viewer", "editor", "admin"]
  },
  "operationOverrides": {
    "cometworks.entityviewer/assets.roots.read": {
      "enabled": true,
      "requiredPolicies": ["CanManageSecurity"]
    }
  }
}
```

These fields belong alongside existing subject/claim mappings; replacing the
whole file with this example would remove those mappings. Normal application
edits use the catalog's atomic update gate and retain its last-administrator
safeguard. Successful edits are logged with the actor and changed rule.

Runtime policy evaluation now reads `policyOverrides`; earlier builds stored
that field without applying it. Review any existing overrides before upgrading,
especially `CanManageSecurity`. Authorization policies are not cached across
changes. Current caller roles are refreshed before dispatch and settings writes,
so stale UI state cannot grant a forbidden change.

Invalid saved operation bindings deny access with a diagnostic. A malformed RBAC
file disables SDK invocation and SDK rule editing until an operator restores a
valid file. The SDK never repairs corruption by silently resetting its rules to
more permissive defaults. Existing local trust is provided only by Quasar's core
auth pipeline, and hosted requests do not receive a local-trust bypass.

## Compatibility and validation

Protocol version 1 is checked by the browser session exchange. New plugins using
these APIs require a matching Quasar contract assembly and runtime; the updated
viewer 0.1.13 requires Quasar 1.6.0 or later. Existing plugins retain their current registration and HTTP routes.
The viewer uses SDK v1 for all 15 feature operations.

`Quasar.Tests/QuasarSdkTests.cs` exercises the real HTTP dispatcher, authorization,
antiforgery, limits, settings and legacy aliases in an isolated TestServer.
`node --test Quasar.Tests/browser-sdk.test.mjs` checks browser URL, credential,
version, cancellation and error behavior. The viewer's isolated streaming/replay
fixtures use the real core SDK runtime and verify plugin handlers; real Quasar/Steam
and hosted browser acceptance still require matching packages in an authorized
isolated environment. Do not launch a user's Quasar service for these checks.

## Plugin capability and discovery

Declare `"browserSdkVersion": 1` in `quasar-plugin.json`. Omitted/zero preserves
legacy plugins; a future unsupported version is rejected before assembly load.
Also set `quasarVersion` to the first compatible released Quasar build before
publication. An old host cannot enforce a field it does not know.

`endpoints.MapQuasarSdkClient(pluginPrefix + "/_sdk/client.js")` supplies a
protected module exporting `client`, initialized with the actual panel base.
A plugin module can import `./_sdk/client.js` without owning URL-prefix discovery,
authentication or transport selection. Validate `client.version === 1` and show
an explicit update error if discovery/capabilities fail; never silently fall back
to legacy fetch/auth code. Apply this mapping to each supported plugin prefix.

Quasar coordinates four active transfers and at most 128 queued reservations per
panel across same-origin frames. Control operations do not wait behind transfers.
Only an explicit HTTP 429 during resource reservation is retried, at most 40 times
250 ms apart; no feature handler has run at that point. Upload/JSON mutations are
never automatically replayed. Browser-native downloads have no completion event,
so server limits remain authoritative. Session cookie initialization is coalesced
across concurrent clients; cancellation releases queued and active work.

The viewer is the complete plugin example: all 15 operations share registrations,
legacy aliases, authorization settings and the same browser SDK. Its standalone
PreviewHost explicitly supplies a UI-only adapter; it grants no live credentials.

## Built-in adoption and remaining consumers

`QuasarCoreOperations` registers `quasar.core/analytics.series.read` and
`logs.server.read`/`logs.magnetar.read` with `CanView`, plus `logs.discord.read`
with `CanManageDiscord`. Analytics/Fleet charts and server-console downloads use
the same browser client. Existing analytics and log URLs are dispatcher aliases;
log selection keeps its existing server lookup, safe-filename and log-pattern
rules. Security lists these core operations alongside plugin operations.

### Core admin operations

`quasar.core` also registers the admin actions the assistant uses as tools.
The Razor pages of these areas call the same operations through
`QuasarCoreOperationCaller`, so a person's change in the web UI is authorized
and audited like an SDK or assistant call. Requests name their target
explicitly with `uniqueName` (a standalone server or cluster) or `profileId`.

| Operation | Policy | Effect and reversal |
|---|---|---|
| `servers.list`, `servers.status` | `CanView` | read |
| `servers.start`, `servers.stop` | `CanControlServers` | undo restores the goal while it is unchanged; 120 s deadline |
| `servers.restart`, `servers.save` | `CanControlServers` | nothing to reverse; 300 s deadline |
| `logs.server.tail`, `logs.magnetar.tail` | `CanView` | read: `lines` (200, at most 2000) from the `tail` or `head`, an optional case-insensitive `filter`, at most `maxBytes` (16 KiB, at most 64 KiB) |
| `logs.sources`, `logs.query` | `CanView` | read, denied to agents: the logs of all standalone servers and, with `ClusterQuery` and the cluster's scope, of clusters. A query filters by `owner`, `node`, `kind`, `file`, `level`, `text` and `until`, and continues from the `newer` or `older` cursor of the previous page. At most 500 entries per page, or 2,000 when it follows `newer` |
| `logs.export` | `CanView` | download of a query as text, denied to agents: at most 50,000 entries or 16 MB |
| `servers.definition.get` | `CanView` | read, without paths or executables |
| `servers.definition.set` | `CanEditServers` | one allow-listed field per call; undo |
| `servers.definition.save` | `CanEditServers` | whole definition, no rename, denied to agents; undo |
| `config.profiles.list`, `config.settings.get`, `config.plugins.list`, `config.mods.list` | `CanView` | read; passwords are never returned |
| `config.settings.set` | `CanEditConfigs` | one option per call, checked against its kind, limits and choices, no passwords; undo |
| `config.plugins.set`, `config.mods.add`, `config.mods.remove` | `CanEditConfigs` | undo; removing a dependency row excludes it from later dependency checks, and adding the mod lifts the exclusion. `config.mods.list` returns the excluded dependencies |
| `config.profile.save` | `CanEditConfigs` | whole profile, denied to agents; undo |
| `players.list` | `CanView` | read |
| `players.ban`, `players.unban`, `players.promote`, `players.demote`, `players.promotion.set` | `CanControlServers` | undo sends the inverse command while the known-player state is unchanged |
| `players.kick`, `players.kick-cooldown.clear` | `CanControlServers` | nothing to reverse |
| `backups.list` | `CanControlServers` | Lists world and server archives. `hasWorld` identifies archives containing a save. |
| `backups.world.create`, `backups.server.create` | `CanControlServers` | Queued without stopping the server. Server archives include the selected world. |
| `backups.settings.read` | `CanManageSecurity` | Returns the automatic backup defaults, `serverOverrides` by server unique name and backup folder. |
| `backups.restore` | `CanManageSecurity` | Restores a stored world or server archive for a stopped server. Irreversible, with a 300 s deadline. Server restores keep the current world by default. Set `choice.world` to 1 for the included save or 2 with `choice.worldBackupName` for another same-server ZIP. |
| `cluster.list`, `cluster.status`, `cluster.operation` | `ClusterQuery` | read |
| `cluster.players` | `CanView`, `ClusterQuery` | read |
| `cluster.logs.tail`, `cluster.events.tail` | `ClusterQuery` | read: node plugin logs (one `node` or all) and Cluster Registry events, with the options of `logs.magnetar.tail` |
| `cluster.start`, `cluster.stop` | `ClusterManage` | undo restores the goal while it is unchanged; 120 s deadline |
| `cluster.restart`, `cluster.save`, `cluster.gateway.restart` | `ClusterManage` | nothing to reverse; return the cluster operation to follow with `cluster.operation` |
| `cluster.services.recover`, `cluster.recover` | `ClusterManage` | not reversible; 300 s deadline |
| `cluster.players.ban`, `cluster.players.unban`, `cluster.players.promotion.set` | `ClusterManage` | undo sends the inverse command while the Gateway still reports what the action left |
| `cluster.players.kick`, `cluster.players.kick-cooldown.clear` | `ClusterManage` | nothing to reverse |
| `chat.messages`, `chat.commands` | `CanView` | read: a server's recent chat or a cluster's global chat (`limit` 50, at most 100); a standalone server's ! commands |
| `chat.send`, `chat.command.run` | `CanControlServers` | global chat on a server or cluster; a ! command as a standalone server's console; not reversible |
| `activity.recent` | `CanView` | read: the dashboard's recent activity, optionally of one server or cluster |
| `audit.list` | `CanManageSecurity` | read: the Audit page's filters with paging; arguments redacted, no undo |
| `entities.list` | `CanView` | read: `type`, `search`, `ownerSteamId`, `sort` (Size, Pcu, Blocks) and `limit` (25, at most 200) |
| `entities.delete` | `CanControlServers` | looks the entity up again by ID; not reversible |
| `entities.action` | `CanControlServers` | `action`: Stop, Depower, PowerOn or RemoveOwner (Alt-F10 Entity List semantics; RemoveOwner gives the grid's blocks to nobody); looks the entity up again by ID; not reversible |
| `cluster.entities.list` | `CanView`, `ClusterQuery` | read, every responding node; 150 s deadline |
| `cluster.entities.delete` | `CanControlServers`, `ClusterManage` | only through the one owning node; not reversible; 150 s deadline |
| `cluster.entities.action` | `CanControlServers`, `ClusterManage` | like `entities.action`, only through the one owning node; not reversible; 150 s deadline |

Config profile settings act on the shared profile; a change result lists every
server that uses the profile and applies at their next start. Player operations
cover standalone servers; the `cluster.players.*` operations moderate cluster
players. Cluster operations run the cluster page's checks and services, and a
deadline only ends the wait, never the cluster operation. Deleting anything but
an entity, cloning, importing, killing, restoring a configuration backup, stop
and back up, cluster setup, conversion and updates are not operations.

Quasar checks an agent's call with the agent's own roles, and an assistant's
call also with the roles of the person who asked; an approved call is checked
for the approver too. Operations that need `CanManageSecurity` (`audit.list`,
`backups.settings.read`, `backups.restore`) are refused to every agent. Quasar
does not hold change operations for approval itself: the assistant creates a
proposal for a change while the tool's mode is `propose`, the default for
changes, and runs it at once in `apply` mode, except for requests from Discord.

Normal local authentication/trusted-network behavior continues through Quasar's
existing principal pipeline, without Nebula services or a hosting entitlement.
SDK endpoints always require an accepted authenticated principal, including when
other legacy routes have authentication explicitly disabled. Disabling hosting
has no effect on the local SDK. No operation adds a Nebula endpoint allowlist.

Machine clients and adopted HTTP aliases keep their existing endpoints. Dashboard
and browser plugin operations use the browser SDK. The WASM dashboard renders
locally and does not open a SignalR circuit.

Validation uses isolated core HTTP fixtures, real viewer SDK integration and
browser-module checks. Production Steam login, installed matching packages and
hosted browser acceptance remain release gates. No live service is started by
these checks, and no release version is invented here.


Quasar 1.6.0 is the first compatible release for the SDK v1 viewer candidate.
The current viewer integrates the server-bound asset-session security fix:
`scene.read`/`replay.query` return `{ data, assetSession }`, issued only from
verified feature data; browser-selected session creation is removed. See
[rollout and rollback](BrowserSdkRollout.md) before publishing the catalog pin.
