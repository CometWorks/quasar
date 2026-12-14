using System.Collections.Concurrent;
using SimpleDiscordNet;
using Magnetar.Protocol.Model;
using Magnetar.Protocol.Transport;
using Quasar.Models;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace Quasar.Services.Discord;

/// <summary>Discord's cluster boundary: Registry identity, Gateway lifecycle and fenced SDK chat via Agent.</summary>
public sealed class DiscordClusterBridge(
    ClusterCatalog catalog, ClusterGatewayClient gateway, ClusterCommandService commands,
    AgentRegistry registry, DiscordChatRelayService chat,
    ILogger<DiscordClusterBridge> logger, Restart.ClusterRestartUpdates? restartUpdates = null)
{
    private readonly ConcurrentDictionary<string, Observation> _observations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ChatCursor> _chatCursors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _errors = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _started = DateTimeOffset.UtcNow;

    internal IEnumerable<DiscordPresenceServer> PresenceServers()
    {
        var agents = registry.GetAgents();
        var now = DateTimeOffset.UtcNow;
        foreach (var cluster in catalog.GetClusters())
        {
            _observations.TryGetValue(cluster.UniqueName, out var observation);
            var status = observation != null && now - observation.At <= TimeSpan.FromSeconds(15)
                ? observation.Status : null;
            var stopped = cluster.GoalState == DedicatedServerGoalState.Off && cluster.IsProvenStopped();
            var online = status?.Phase is Admin.ClusterPhase.Serving or Admin.ClusterPhase.Degraded;
            yield return new("cluster:" + cluster.UniqueName, cluster.UniqueName, online,
                status?.Counts.ConnectedClients ?? (stopped ? 0 : (int?)null),
                status?.Phase.ToString() ?? (stopped ? "Stopped" : "Unavailable"),
                status?.Health == Admin.AdminHealth.Unhealthy,
                status?.Health == Admin.AdminHealth.Warning || status == null && !stopped,
                online ? FleetSummary.ClusterSimSpeed(status!, agents, now) : null);
        }
    }

    public void Reset()
    {
        _observations.Clear();
        _chatCursors.Clear();
        _errors.Clear();
        _started = DateTimeOffset.UtcNow;
    }

    public IReadOnlyList<AgentRuntimeState> GetAgents(DiscordServerOptions target)
    {
        if (!target.IsCluster)
            return registry.GetAgents().Where(a => !a.IsCluster && a.IsConnected && a.Snapshot != null
                && string.Equals(a.UniqueNameKey, target.UniqueName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (!_observations.TryGetValue(target.UniqueName, out var observed)
            || DateTimeOffset.UtcNow - observed.At > TimeSpan.FromSeconds(15)) return [];
        return MatchAgents(observed.Status, registry.GetAgents());
    }

    internal static AgentRuntimeState[] MatchAgents(Admin.ClusterStatus status, IReadOnlyList<AgentRuntimeState> agents) =>
        status.Nodes.Where(n => n.State == Admin.NodeState.Active && n.LeaseFresh && n.LeaseExpires > DateTimeOffset.UtcNow)
            .Select(n => ClusterFleetService.MatchAgent(status.ClusterId, n, agents))
            .Where(a => a is { IsConnected: true, Snapshot: not null }
                && DateTimeOffset.UtcNow - a.LastSnapshotReceivedUtc < TimeSpan.FromSeconds(15)).Cast<AgentRuntimeState>().ToArray();

    public async Task PollAsync(DiscordMessenger discord, DiscordOptions options, CancellationToken token)
    {
        // Presence also works before a cluster has chat/channel bindings. Those observations must not enable relays.
        var targets = options.Servers.Where(s => s.IsCluster).Concat(catalog.GetClusters()
            .Where(c => options.Presence.Includes("cluster:" + c.UniqueName))
            .Select(c => new DiscordServerOptions { UniqueName = c.UniqueName, IsCluster = true,
                EnableChatRelay = false, EnablePlayerNotifications = false, EnableServerNotifications = false }));
        foreach (var settings in targets.DistinctBy(s => s.TargetKey, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var cluster = RequireCluster(settings);
                if (cluster.GoalState == DedicatedServerGoalState.Off && cluster.IsProvenStopped())
                {
                    if (_observations.TryRemove(settings.UniqueName, out var stopped) && stopped.Status.Phase != Admin.ClusterPhase.Down
                        && settings.EnableServerNotifications)
                        Queue(discord, settings.StatusChannelId ?? settings.ChatRelayChannelId,
                            $"[{DiscordMessenger.Escape(NameOf(cluster))}] Cluster: Down.");
                    continue;
                }
                var status = (await gateway.GetStatusAsync(cluster, token)).Data;
                var clients = settings.EnablePlayerNotifications || settings.EnableChatRelay
                    ? (await gateway.GetClientsAsync(cluster, token)).Data : Array.Empty<Admin.ClientSummary>();
                _observations.TryGetValue(settings.UniqueName, out var previous);
                var current = new Observation(DateTimeOffset.UtcNow, status, clients);
                _observations[settings.UniqueName] = current;
                if (previous != null)
                    foreach (var text in StatusMessages(settings, NameOf(cluster), previous.Status, previous.Clients, previous.At,
                        status, clients, current.At))
                        Queue(discord, settings.StatusChannelId ?? settings.ChatRelayChannelId, text);
                if (settings.EnableChatRelay)
                {
                    if (!_chatCursors.TryGetValue(settings.UniqueName, out var cursor))
                        _chatCursors[settings.UniqueName] = cursor = new ChatCursor();
                    var history = (await gateway.GetChatAsync(cluster, cursor.Next, 500, token)).Data;
                    // Sequences restart with the WA incarnation. Fetch from zero before advancing again.
                    if (cursor.Epoch != 0 && cursor.Epoch != history.WorldAuthorityEpoch)
                        history = (await gateway.GetChatAsync(cluster, 0, 500, token)).Data;
                    foreach (var message in cursor.Observe(history, _started))
                    {
                        // The history contract has no private recipient/faction metadata. Never treat it as public.
                        if (message.Channel != 0) continue;
                        if (IsPresenceAnnouncement(message, clients)) continue;
                        var author = clients.FirstOrDefault(p => p.ClientId == message.Author)?.PlayerName ?? message.Author.ToString();
                        chat.EnqueueClusterGlobal(discord, settings, author, message.Text, token);
                    }
                    var authority = GetAgents(settings).SingleOrDefault(a => a.ClusterNodeId == status.WorldAuthority.Node
                        && a.ClusterEpoch == status.WorldAuthority.Epoch);
                    if (authority?.Snapshot != null)
                        chat.RelayPrivateClusterChat(discord, settings, authority.Snapshot.RecentChat, authority.ClusterEpoch, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                _observations.TryRemove(settings.UniqueName, out _);
                if (!_errors.TryGetValue(settings.UniqueName, out var last) || DateTimeOffset.UtcNow - last > TimeSpan.FromMinutes(1))
                {
                    _errors[settings.UniqueName] = DateTimeOffset.UtcNow;
                    logger.LogWarning(error, "Discord cluster observation failed for {Cluster}", settings.UniqueName);
                }
            }
        }
    }

    public async Task SendCommandAsync(DiscordServerOptions settings, ServerCommandType type, string text = "",
        long? steamId = null, string payload = "", CancellationToken token = default)
    {
        if (type is not (ServerCommandType.SendChat or ServerCommandType.SendWhisper or ServerCommandType.SendFactionChat
            or ServerCommandType.PromotePlayer or ServerCommandType.DemotePlayer))
            throw new InvalidOperationException("Use the Gateway for cluster lifecycle and admission commands.");
        var cluster = RequireCluster(settings);
        var status = (await gateway.GetStatusAsync(cluster, token)).Data;
        var matched = MatchAgents(status, registry.GetAgents());
        if (type is ServerCommandType.SendChat or ServerCommandType.SendWhisper or ServerCommandType.SendFactionChat
            && (matched.Length != status.Nodes.Count(n => n.State == Admin.NodeState.Active)
                || matched.Any(a => a.Snapshot?.ClusterChatReady != true)))
            throw new InvalidOperationException("Cluster chat requires a connected, current Quasar Agent with SDK chat support on every active node.");
        var agent = matched.SingleOrDefault(a =>
            a.ClusterNodeId == status.WorldAuthority.Node && a.ClusterEpoch == status.WorldAuthority.Epoch)
            ?? throw new InvalidOperationException("The current World Authority Agent is unavailable.");
        var result = await registry.SendCommandAndWaitAsync(new ServerCommandEnvelope
        {
            UniqueName = agent.UniqueNameKey, AgentId = agent.AgentId, ServerId = agent.ServerKey,
            CommandType = type, Text = text, SteamId = steamId, Payload = payload,
        }, TimeSpan.FromSeconds(25), token);
        if (!result.Success) throw new InvalidOperationException(result.Message);
    }

    public async Task<long> ResolvePlayerAsync(DiscordServerOptions settings, string recipient, CancellationToken token)
    {
        var clients = (await gateway.GetClientsAsync(RequireCluster(settings), token)).Data;
        var matches = clients.Where(p => p.ClientId > 0 && (p.ClientId.ToString() == recipient.Trim()
            || string.Equals(p.PlayerName, recipient.Trim(), StringComparison.OrdinalIgnoreCase))).ToArray();
        return matches.Length switch
        {
            1 => checked((long)matches[0].ClientId),
            0 => throw new InvalidOperationException("Online player was not found in the cluster."),
            _ => throw new InvalidOperationException("Player name is ambiguous; use the Steam ID."),
        };
    }

    public async Task<string> ExecuteAsync(DiscordServerOptions settings, string verb, string args, string key,
        string actor, CancellationToken token)
    {
        var cluster = RequireCluster(settings);
        if (verb is "start" or "stop" or "restart")
        {
            if (verb == "restart" && cluster.RestartUpdateQueued == true)
            {
                var updates = restartUpdates ?? throw new InvalidOperationException("Cluster updates are unavailable.");
                var update = await updates.BeginManualAsync(cluster, key + ":update", actor, token);
                if (update.Error is not null) throw new InvalidOperationException(update.Error.Message);
                return "Cluster restart with queued update requested. Follow progress in Maintenance.";
            }
            var goal = await commands.SetGoalAsync(cluster.UniqueName, new ClusterGoalRequest(
                verb == "start" ? DedicatedServerGoalState.On : DedicatedServerGoalState.Off), key + ":goal", actor, token);
            if (goal.Error != null) throw new InvalidOperationException(goal.Error.Message);
            if (verb == "restart")
            {
                var start = await commands.StartAfterStopAsync(cluster.UniqueName, key + ":start", actor, token);
                if (start.Error != null) throw new InvalidOperationException(start.Error.Message);
            }
            return $"Cluster {verb} requested.";
        }
        var action = verb == "save" ? "save-all" : verb;
        if (verb is not ("save" or "kick" or "ban" or "unban")) throw new InvalidOperationException("Unsupported cluster command.");
        var operation = await commands.SubmitAsync(cluster.UniqueName,
            ClusterAdminCommand.Create(action, target: verb == "save" ? null : args.Trim()), key, actor, token);
        if (operation.Error != null) throw new InvalidOperationException(operation.Error.Message);
        return $"Cluster {verb} submitted. Operation: {operation.OperationId}";
    }

    public async Task<EmbedBuilder> BuildStatusAsync(DiscordServerOptions settings, CancellationToken token)
    {
        var cluster = RequireCluster(settings);
        var status = (await gateway.GetStatusAsync(cluster, token)).Data;
        return new EmbedBuilder().WithTitle($"{(string.IsNullOrWhiteSpace(cluster.DisplayName) ? cluster.UniqueName : cluster.DisplayName)} cluster")
            .WithColor(status.Health == Admin.AdminHealth.Healthy ? DiscordColor.Green : DiscordColor.Orange)
            .WithTimestamp(status.ObservedAt)
            .AddField("State", status.Phase.ToString(), true).AddField("Goal", cluster.GoalState.ToString(), true)
            .AddField("Players", status.Counts.ConnectedClients.ToString(), true)
            .AddField("Nodes", status.Nodes.Count(n => n.State == Admin.NodeState.Active).ToString(), true)
            .AddField("Host machines", status.Nodes.Select(n => n.Host).Where(h => h != null).Distinct().Count().ToString(), true)
            .AddField("World Authority", status.WorldAuthority.Node ?? "Unavailable", true);
    }

    private ClusterDefinition RequireCluster(DiscordServerOptions settings) => catalog.GetCluster(settings.UniqueName)
        ?? throw new InvalidOperationException($"Cluster '{settings.UniqueName}' no longer exists.");

    /// <summary>
    /// The cluster's own "X joined the cluster" / "X left the cluster" line. Discord posts its own connect and
    /// disconnect lines, so these are not relayed. Cluster 0.3.63 sends them on the scripted channel, which is never
    /// relayed; older versions sent them as Global chat from the server's own id, which is no player's.
    /// </summary>
    internal static bool IsPresenceAnnouncement(Admin.ChatMessage message, Admin.ClientSummary[] clients) =>
        (message.Text.EndsWith(" joined the cluster", StringComparison.Ordinal)
            || message.Text.EndsWith(" left the cluster", StringComparison.Ordinal))
        && clients.All(p => p.ClientId != message.Author);

    /// <summary>The name Discord shows for a cluster target, or its unique name once the cluster is gone.</summary>
    internal string NameOf(DiscordServerOptions settings) =>
        catalog.GetCluster(settings.UniqueName) is { } cluster ? NameOf(cluster) : settings.UniqueName;

    /// <summary>The name Discord shows for a cluster: its display name, else its unique name.</summary>
    internal static string NameOf(ClusterDefinition cluster) =>
        string.IsNullOrWhiteSpace(cluster.DisplayName) ? cluster.UniqueName : cluster.DisplayName.Trim();

    /// <summary>
    /// How long a connected player may stay nameless before Discord announces them by Steam ID. The Gateway lists a
    /// client as soon as it connects, and learns its name a moment later.
    /// </summary>
    internal static readonly TimeSpan NameWait = TimeSpan.FromSeconds(30);

    /// <summary>A client is announced once its name is known, or once it has waited <see cref="NameWait"/>.</summary>
    internal static bool Announceable(Admin.ClientSummary client, DateTimeOffset at) =>
        !string.IsNullOrWhiteSpace(client.PlayerName) || at - client.ConnectedAt >= NameWait;

    internal static IReadOnlyList<string> StatusMessages(DiscordServerOptions settings, string clusterName,
        Admin.ClusterStatus previous, Admin.ClientSummary[] oldClients, DateTimeOffset previousAt,
        Admin.ClusterStatus current, Admin.ClientSummary[] clients, DateTimeOffset at)
    {
        var messages = new List<string>();
        string prefix = $"[{DiscordMessenger.Escape(clusterName)}] ";
        if (settings.EnableServerNotifications && previous.Phase != current.Phase)
            messages.Add(prefix + (current.Phase == Admin.ClusterPhase.Serving
                ? "Cluster: Serving, players can now join."
                : $"Cluster: {current.Phase}."));
        if (settings.EnablePlayerNotifications)
        {
            var announced = oldClients.Where(p => Announceable(p, previousAt)).ToDictionary(p => p.ClientId);
            var ids = clients.Select(p => p.ClientId).ToHashSet();
            foreach (var player in clients.Where(p => !announced.ContainsKey(p.ClientId) && Announceable(p, at)))
                messages.Add(prefix + $"🚀 **{PlayerName(player)}** connected.");
            foreach (var player in announced.Values.Where(p => !ids.Contains(p.ClientId)))
                messages.Add(prefix + $"☄️ **{PlayerName(player)}** disconnected.");
        }
        return messages;
    }

    private static string PlayerName(Admin.ClientSummary player)
    {
        var name = TextSanitizer.CleanGameText(player.PlayerName);
        return DiscordMessenger.Escape(string.IsNullOrWhiteSpace(name) ? player.ClientId.ToString() : name);
    }

    private static void Queue(DiscordMessenger discord, ulong? channelId, string text)
    {
        if (channelId.HasValue)
            discord.Queue(channelId.Value, text);
    }

    internal sealed class ChatCursor
    {
        public long Epoch { get; private set; }
        public long Next { get; private set; }
        public IReadOnlyList<Admin.ChatMessage> Observe(Admin.ChatHistory history, DateTimeOffset started)
        {
            if (history.WorldAuthorityEpoch <= 0) return [];
            if (Epoch != history.WorldAuthorityEpoch) { Epoch = history.WorldAuthorityEpoch; Next = 0; }
            var fresh = history.Messages.Where(m => m.Seq > Next && m.At > started).OrderBy(m => m.Seq).ToArray();
            Next = Math.Max(Next, history.NextCursor);
            return fresh;
        }
    }
    private sealed record Observation(DateTimeOffset At, Admin.ClusterStatus Status, Admin.ClientSummary[] Clients);
}
