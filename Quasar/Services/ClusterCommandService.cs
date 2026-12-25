using System.Text.Json;
using System.Text.Json.Serialization;
using Quasar.Models;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;
using HostContract = Quasar.Host.Contract.V1;

namespace Quasar.Services;

public sealed class ClusterCommandService
{
    private readonly ClusterCatalog _catalog;
    private readonly ClusterOperationStore _operations;
    private readonly ClusterGatewayClient _client;
    private readonly ClusterHostClient _host;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<PendingRestart, byte> _restarts = new();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public ClusterCommandService(ClusterCatalog catalog, ClusterOperationStore operations, ClusterGatewayClient client,
        ClusterHostClient host)
    {
        _catalog = catalog;
        _operations = operations;
        _client = client;
        _host = host;
    }

    public async Task<bool> CanStartAsync(ClusterDefinition cluster, CancellationToken token = default)
    {
        if (cluster.GoalState != DedicatedServerGoalState.Off || cluster.Gateway is null
            || string.IsNullOrWhiteSpace(cluster.HostCommandUrl)
            || cluster.PendingDeploymentHash is not null || cluster.PendingRestoreHash is not null
            || cluster.Update is { Phase: not ClusterUpdatePhase.Complete }
            || _operations.HasPendingShutdown(cluster.UniqueName))
            return false;
        try
        {
            HostContract.HostStatus host = (await _host.GetStatusAsync(cluster, token)).Data;
            return CanStartFromHostState(cluster, host);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return false;
        }
    }

    internal static bool CanStartFromHostState(ClusterDefinition cluster, HostContract.HostStatus host)
    {
        HostContract.GatewayStatus[] matches = host.Gateways?.Where(status =>
            status.ClusterId.Equals(cluster.UniqueName, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray() ?? [];
        if (matches is not [{ Goal: HostContract.GatewayGoal.Off,
                Observed: HostContract.GatewayObservedState.Missing, Failure: null } gateway]
            || cluster.Gateway is null || !ClusterReconciler.MatchesSpec(gateway, cluster.Gateway))
            return false;

        // Fresh activation has never run. Every later stop needs the exact fenced proof.
        return gateway.CompletedStopFence is null
            ? cluster.ShutdownProof is null && cluster.Gateway.StartGeneration is { } generation
                && cluster.ActiveDeployment?.Hosts.Any(hostRevision =>
                    hostRevision.Deployment.Gateway?.StartGeneration == generation) == true
            : cluster.HasCleanShutdownProof() && cluster.ShutdownProof!.StopFence == gateway.CompletedStopFence;
    }

    public Task<ClusterOperation> SetGoalAsync(string uniqueName, ClusterGoalRequest request,
        string idempotencyKey, string actor, CancellationToken cancellationToken = default)
    {
        var cluster = _catalog.GetCluster(uniqueName) ?? throw Invalid("unknown_cluster", "Cluster was not found.");
        if (cluster.Gateway is null || string.IsNullOrWhiteSpace(cluster.HostCommandUrl))
            throw Invalid("lifecycle_unconfigured", "This cluster is observed only; configure process lifecycle before changing its goal.");
        if (!Enum.IsDefined(request.Goal)) throw Invalid("invalid_goal", "Cluster goal must be On or Off.");
        return _operations.ExecuteAsync(uniqueName, "cluster.goal.set", idempotencyKey, actor, request,
            async token =>
            {
                if (request.Goal == DedicatedServerGoalState.On
                    && _catalog.GetCluster(uniqueName) is { GoalState: DedicatedServerGoalState.Off } current
                    && !await CanStartAsync(current, token))
                    throw Invalid("cluster_start_unavailable",
                        "Wait for the Gateway to finish stopping and verify a stable stopped state before starting this cluster.");
                ClusterDefinition updated = await _catalog.SetGoalStateAsync(uniqueName, request.Goal, token);
                return new Admin.AdminEnvelope<ClusterGoalResult>(Admin.AdminProtocol.Version,
                    DateTimeOffset.UtcNow,
                    new ClusterGoalResult(updated.UniqueName, updated.GoalState, updated.UpdatedAtUtc));
            }, cancellationToken);
    }

    // How long a restarted cluster may take to serve before it no longer counts as restarting.
    private static readonly TimeSpan RestartStartLimit = TimeSpan.FromMinutes(15);

    /// <summary>A restart by <see cref="StartAfterStopAsync"/>. Started is set once the goal is On again.</summary>
    private sealed class PendingRestart(string uniqueName)
    {
        internal sealed record Start(DateTimeOffset GoalSetAt, DateTimeOffset At);

        internal string UniqueName { get; } = uniqueName;
        internal volatile Start? Started;
    }

    /// <summary>Whether <see cref="StartAfterStopAsync"/> is waiting for the cluster to stop, or has started it and it
    /// has not served since. A later change of its goal or settings ends the restart.</summary>
    internal bool IsRestarting(ClusterDefinition cluster) => _restarts.Keys.Any(restart =>
        restart.UniqueName.Equals(cluster.UniqueName, StringComparison.OrdinalIgnoreCase)
        && (restart.Started is not { } started || cluster.GoalState == DedicatedServerGoalState.On
            && cluster.UpdatedAtUtc == started.GoalSetAt && DateTimeOffset.UtcNow - started.At < RestartStartLimit));

    /// <summary>Ends the restarts that started the cluster, now that it serves.</summary>
    internal void CompleteRestart(string uniqueName)
    {
        foreach (var restart in _restarts.Keys)
            if (restart.Started is not null && restart.UniqueName.Equals(uniqueName, StringComparison.OrdinalIgnoreCase))
                _restarts.TryRemove(restart, out _);
    }

    /// <summary>The start half of a restart: once the goal Off has stopped the cluster cleanly, sets the goal On.
    /// Gives up after ten minutes, or when the cluster's settings change meanwhile.</summary>
    public async Task<ClusterOperation> StartAfterStopAsync(string uniqueName, string idempotencyKey, string actor,
        CancellationToken token = default)
    {
        var stopped = _catalog.GetCluster(uniqueName) ?? throw Invalid("unknown_cluster", "Cluster was not found.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        CompleteRestart(uniqueName);
        var restart = new PendingRestart(uniqueName);
        _restarts.TryAdd(restart, 0);
        try
        {
            while (true)
            {
                var current = _catalog.GetCluster(uniqueName);
                if (current is null || current.GoalState != DedicatedServerGoalState.Off || current.UpdatedAtUtc != stopped.UpdatedAtUtc)
                    throw new InvalidOperationException("Cluster settings changed during restart; automatic start was cancelled.");
                if (await CanStartAsync(current, timeout.Token)) break;
                await timer.WaitForNextTickAsync(timeout.Token);
            }
            var start = await SetGoalAsync(uniqueName, new(DedicatedServerGoalState.On), idempotencyKey, actor, timeout.Token);
            if (start.Error is null && _catalog.GetCluster(uniqueName) is { GoalState: DedicatedServerGoalState.On } running)
                restart.Started = new(running.UpdatedAtUtc, DateTimeOffset.UtcNow);
            return start;
        }
        finally
        {
            if (restart.Started is null) _restarts.TryRemove(restart, out _);
        }
    }

    public Task<ClusterOperation> SubmitAsync(string uniqueName, ClusterAdminCommand command,
        string idempotencyKey, string actor, CancellationToken token = default)
    {
        if (_catalog.GetCluster(uniqueName) is null) throw Invalid("unknown_cluster", "Cluster was not found.");
        return _catalog.WithLifecycleAsync(uniqueName,
            cluster => SubmitCoreAsync(cluster, command, idempotencyKey, actor, token), token);
    }

    private async Task<ClusterOperation> SubmitCoreAsync(ClusterDefinition cluster, ClusterAdminCommand command,
        string idempotencyKey, string actor, CancellationToken token)
    {
        string action = command.Action?.Trim().ToLowerInvariant() ?? "";
        if (cluster.PendingDeploymentHash is not null || cluster.PendingRestoreHash is not null)
            throw Invalid(
                "deployment_pending",
                "Complete the managed update or restore before submitting cluster commands."
            );
        if (cluster.Update is { Phase: not ClusterUpdatePhase.Complete } update)
        {
            // An emergency stop ends the update: no clean shutdown proof can follow it, and the
            // update must not go on to activate or judge a deployment the operator forced down.
            bool emergency;
            try
            {
                emergency = action == "shutdown" && Read(new Admin.ShutdownRequest()).Emergency;
            }
            catch (JsonException error)
            {
                throw Invalid("invalid_arguments", error.Message);
            }
            if (
                !emergency
                || update.Phase is not (ClusterUpdatePhase.Stopping or ClusterUpdatePhase.Starting)
            )
                throw Invalid(
                    "deployment_pending",
                    "Complete the managed update or restore before submitting cluster commands. Only an emergency shutdown may interrupt an update while it stops or starts the cluster."
                );
            cluster = await _catalog.RecordUpdateAsync(
                cluster,
                update with
                {
                    Phase = ClusterUpdatePhase.Complete,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    LastError =
                        $"Abandoned by {actor} for an emergency shutdown while {update.Phase}."
                        + (
                            update.Phase == ClusterUpdatePhase.Starting
                            && update.Backup is { } backup
                                ? $" To return to the previous version and world, restore backup {backup:D} in Maintenance once the cluster is stopped."
                                : ""
                        ),
                },
                token
            );
        }
        string method = "POST";
        string route;
        object body;
        try
        {
            switch (action)
            {
                case "save-all": route = "save-all"; body = Read(new Admin.SaveAllRequest()); break;
                case "shutdown":
                    route = "shutdown";
                    var shutdown = Read(new Admin.ShutdownRequest());
                    if (!double.IsFinite(shutdown.GraceSeconds) || !double.IsFinite(shutdown.ForceAfterSeconds)
                        || shutdown.GraceSeconds is < 0 or > 3600 || shutdown.ForceAfterSeconds is < 0 or > 3600)
                        throw Invalid("invalid_shutdown", "Shutdown timing must be between 0 and 3600 seconds.");
                    body = shutdown; break;
                case "gateway-restart":
                    if (cluster.Gateway is null || cluster.GoalState != DedicatedServerGoalState.On)
                        throw Invalid("gateway_restart_unconfigured", "Gateway restart needs a configured running supervisor.");
                    if (_operations.HasPendingShutdown(cluster.UniqueName))
                        throw Invalid("shutdown_pending", "Wait for the pending shutdown before restarting the Gateway.");
                    route = "gateway/restart"; body = new { }; break;
                case "rotation-set":
                    method = "PUT"; route = "rotation";
                    var rotation = Read<Admin.RotationPublication>();
                    if (rotation.ExpectedRevision < 0 || string.IsNullOrWhiteSpace(rotation.Source) || rotation.Source.Length > 128
                        || rotation.ValidUntil <= DateTimeOffset.UtcNow || rotation.ValidUntil > DateTimeOffset.UtcNow.AddMinutes(5)
                        || rotation.Nodes is null || rotation.Nodes.Length > 4096 || !rotation.Enabled && rotation.Nodes.Length != 0
                        || rotation.Nodes.Any(n => n is null || string.IsNullOrWhiteSpace(n.Node) || n.Epoch <= 0 || n.DueAt < DateTimeOffset.UnixEpoch)
                        || rotation.Nodes.Select(n => n.Node).Distinct(StringComparer.Ordinal).Count() != rotation.Nodes.Length)
                        throw Invalid("invalid_rotation", "Rotation needs a revision, a source, a lease of at most five minutes and unique incarnation-bound assignments.");
                    body = rotation; break;
                case "config-set":
                    method = "PUT"; route = "config";
                    var config = Read<Admin.AdminConfigUpdate>();
                    if (config.ExpectedRevision < 0 || config.Slots is null || config.Slots.Any(slot => slot is null
                        || string.IsNullOrWhiteSpace(slot.SlotKey) || string.IsNullOrWhiteSpace(slot.Host)
                        || !Enum.IsDefined(slot.Role) || !Enum.IsDefined(slot.Goal)))
                        throw Invalid("invalid_config", "Configuration needs a revision and valid node slots.");
                    body = config; break;
                case "node-close": route = "nodes/" + Target() + "/close"; body = Read(new Admin.CloseNodeRequest()); break;
                case "node-kill":
                    route = "nodes/" + Target() + "/kill";
                    var kill = Read<Admin.KillNodeRequest>();
                    if (string.IsNullOrWhiteSpace(kill.Node) || kill.Epoch <= 0)
                        throw Invalid("invalid_incarnation", "Force removal requires an exact node and positive epoch.");
                    body = kill; break;
                case "wa-move": route = "world-authority/move"; body = Read(new Admin.WorldAuthorityMoveRequest()); break;
                // SE-2097: the World Authority swap onto the warm standby (SE-2096), a short global freeze.
                case "wa-swap": route = "world-authority/swap"; body = Read(new Admin.WorldAuthoritySwapRequest()); break;
                case "kick": route = "clients/" + PlayerTarget() + "/kick"; body = Read(new Admin.KickClientRequest()); break;
                case "set-player-promotion":
                    method = "PUT"; route = "players/" + PlayerTarget() + "/promotion";
                    var promotion = Read<Admin.SetPlayerPromotionRequest>();
                    if (!Enum.IsDefined(promotion.Level) || promotion.ExpectedRevision < 0 || promotion.ExpectedRevision == long.MaxValue)
                        throw Invalid("invalid_promotion", "Role must be None, Scripter, Moderator, SpaceMaster or Admin, with a non-negative expected revision.");
                    body = promotion; break;
                case "clear-kick-cooldown": method = "DELETE"; route = "admission/kicks/" + PlayerTarget(); body = new { }; break;
                case "ban": route = "admission/bans"; body = new Admin.BanRequest(PlayerTarget()); break;
                case "unban": method = "DELETE"; route = "admission/bans/" + PlayerTarget(); body = new { }; break;
                case "chat":
                    route = "chat";
                    var chat = Read<Admin.ChatSendRequest>();
                    if (chat.Sender == 0 || string.IsNullOrWhiteSpace(chat.Message) || chat.Message.Length > 4096)
                        throw Invalid("invalid_chat", "Chat requires a sender identity and a message of 1–4096 characters.");
                    body = chat; break;
                case "world-export":
                    var export = Read(new Admin.WorldExportRequest());
                    if (export.TtlHours is { } ttl && (!double.IsFinite(ttl) || ttl <= 0 || ttl > 168))
                        throw Invalid("invalid_export", "Export retention must be between zero and 168 hours.");
                    route = "world-exports"; body = export; break;
                case "artifact-release": method = "DELETE"; route = "artifacts/" + Target(); body = new { }; break;
                case "handover-config-set":
                    var values = Read<Dictionary<string, string?>>();
                    if (values.Count is < 1 or > 256 || values.Any(p => string.IsNullOrWhiteSpace(p.Key) || p.Key.Length > 128 || p.Value?.Length > 512))
                        throw Invalid("invalid_config", "Handover settings exceed supported limits.");
                    method = "PUT"; route = "handover-config"; body = values; break;
                case "trigger":
                    if (command.Target is not ("balance" or "save" or "split-sweep" or "membership-eval" or "conceal-eval" or "compact" or "catalog-gc" or "rotation-check" or "profile"))
                        throw Invalid("invalid_trigger", "Unknown maintenance task.");
                    var scope = Read(new ClusterMaintenanceScope());
                    if (scope.Node?.Length > 200 || scope.Partition == 0) throw Invalid("invalid_scope", "Invalid maintenance scope.");
                    if (command.Target == "profile")
                    {
                        if (string.IsNullOrWhiteSpace(scope.Node) || scope.Partition is null || scope.Unthrottled)
                            throw Invalid("invalid_scope", "Profile requires an exact current owner and partition; unthrottled profiling is unsupported.");
                        await _client.RequireOfflineAsync(cluster, "POST /admin/v1/triggers/{task}", token, manage: true);
                    }
                    route = "triggers/" + command.Target + "?unthrottled=" + (scope.Unthrottled ? "true" : "false")
                        + (scope.Node is null ? "" : "&node=" + Uri.EscapeDataString(scope.Node))
                        + (scope.Partition is null ? "" : "&partition=" + scope.Partition.Value);
                    body = new { }; break;
                case "lobby-set":
                    var lobby = Read<Admin.LobbyUpdate>();
                    if (LobbyError(lobby) is { } invalid) throw Invalid("invalid_lobby", invalid);
                    await _client.RequireLobbyAsync(cluster, token, manage: true,
                        move: lobby.BlueprintXml is null && lobby.Partition is not null && lobby.Position is not null,
                        partition: lobby.BlueprintXml is null ? lobby.Partition is null : lobby.Position is null);
                    method = "PUT"; route = "lobby"; body = lobby; break;
                case "offline-cache-clear":
                    var clear = Read<Admin.OfflineCacheClearRequest>();
                    if (string.IsNullOrWhiteSpace(clear.Key) || clear.Key.Length > 4096 || clear.ExpectedEpoch < 0)
                        throw Invalid("invalid_arguments", "Cache clear requires a key of 1–4096 characters and its current nonnegative epoch.");
                    await _client.RequireOfflineAsync(cluster, "POST /admin/v1/offline/cache/clear", token, manage: true);
                    route = "offline/cache/clear"; body = clear; break;
                default: throw Invalid("unsupported_command", "Unknown cluster command.");
            }
        }
        catch (JsonException error) { throw Invalid("invalid_arguments", error.Message); }
        if (action is "set-player-promotion" or "clear-kick-cooldown")
        {
            await _client.GetStatusAsync(cluster, token); // Verify endpoint identity before granting privileges.
            var capabilities = (await _client.GetCapabilitiesAsync(cluster, token)).Data;
            string operation = action == "set-player-promotion"
                ? "PUT /admin/v1/players/{userId}/promotion" : "DELETE /admin/v1/admission/kicks/{userId}";
            if (capabilities.Scope != Admin.AdminScope.Manage || !capabilities.Operations.Contains(operation, StringComparer.Ordinal))
                throw new ClusterOperationConflictException(403, "player_action_unavailable", "The cluster Gateway does not authorize or support this player action.");
        }
        return await _operations.ExecuteGatewayAsync(cluster, "cluster." + action, method, route, body,
            idempotencyKey, actor, _client, token);

        T Read<T>(T? fallback = default) where T : class
        {
            if (command.Parameters is not { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } json)
                return fallback ?? throw Invalid("invalid_arguments", "Command parameters are required.");
            return json.Deserialize<T>(JsonOptions) ?? throw Invalid("invalid_arguments", "Command parameters are required.");
        }
        string Target() => string.IsNullOrWhiteSpace(command.Target) || command.Target.Length > 256
            ? throw Invalid("invalid_target", "A target is required (maximum 256 characters).") : Uri.EscapeDataString(command.Target);
        ulong PlayerTarget() => ulong.TryParse(command.Target, out ulong id) && id > 0
            ? id : throw Invalid("invalid_target", "A numeric player identifier is required.");
    }

    private static ClusterOperationConflictException Invalid(string code, string message) => new(400, code, message);

    /// <summary>The contract's validation, except that the in-place form still passes: Gateways before
    /// <c>lobbyPartition=v1</c> adopt a station where it stands, and newer ones reject that form themselves.</summary>
    internal static string? LobbyError(Admin.LobbyUpdate lobby) =>
        lobby.ValidationError() is { } error
        && !(error == Admin.LobbyUpdate.InPlaceUnsupported && lobby.Partition > 0 && lobby.GridId is null or > 0
            && lobby.ExpectedRevision >= 0)
            ? error : null;
}

public sealed record ClusterGoalRequest(
    [property: System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<DedicatedServerGoalState>))]
    DedicatedServerGoalState Goal);
public sealed record ClusterGoalResult(string ClusterId,
    [property: System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<DedicatedServerGoalState>))]
    DedicatedServerGoalState Goal, DateTimeOffset UpdatedAt);

public sealed record ClusterAdminCommand(string Action, JsonElement? Parameters = null, string? Target = null)
{
    [JsonIgnore]
    public bool RequiresAdministrator => Action?.Trim().ToLowerInvariant() is "offline-cache-clear" or "lobby-set"
        || Action?.Trim().ToLowerInvariant() == "trigger" && Target == "profile";
    public static ClusterAdminCommand Create(string action, object? parameters = null, string? target = null) =>
        new(action, parameters is null ? null : JsonSerializer.SerializeToElement(parameters,
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } }), target);
}

public sealed record ClusterMaintenanceScope(string? Node = null, ulong? Partition = null, bool Unthrottled = false);
