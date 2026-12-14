using System.Text.Json;
using Magnetar.Protocol.Model;
using Magnetar.Protocol.Transport;
using Microsoft.AspNetCore.Authorization;
using Quasar.Models;
using Quasar.Plugin.Abstractions.Operations;
using Quasar.Services.Auth;
using Browser = Quasar.Client.Operations;
using static Quasar.Services.Plugins.QuasarCoreOperations;

namespace Quasar.Services.Plugins;

public static partial class QuasarChatOperations
{
    public sealed record ChatNodeRequest(string UniqueName = "", string Text = "");
    private static async Task<bool> Has(QuasarOperationContext caller, string policy) =>
        (await caller.Services.GetRequiredService<IAuthorizationService>().AuthorizeAsync(caller.User, null, policy)).Succeeded;

    private static async Task Require(QuasarOperationContext caller, string policy)
    {
        if (!await Has(caller, policy)) throw new QuasarOperationException(403, "Permission denied.");
    }

    /// <summary>What the Chat page lists: a standalone server, or a cluster as one entry keyed cluster:&lt;id&gt;. A
    /// cluster's chat is shared across its nodes, so its regular nodes (ordered, the first one sends) stand for it;
    /// the World Authority only when no regular node is connected.</summary>
    internal sealed record ChatSource(string Key, string DisplayName, AgentRuntimeState[] Agents);

    internal static ChatSource[] Sources(IEnumerable<AgentRuntimeState> agents, ClusterCatalog? clusters)
    {
        var connected = agents.ToArray();
        return connected.Where(a => !a.IsCluster).Select(a => new ChatSource(a.TelemetryKey, a.ServerDisplayName, [a]))
            .Concat(connected.Where(a => a.IsCluster && a.ClusterId.Length > 0)
                .GroupBy(a => a.ClusterId, StringComparer.OrdinalIgnoreCase)
                .Select(cluster =>
                {
                    var nodes = cluster.Where(a => !Players.QuasarServerQueries.IsWorldAuthority(a)).ToArray();
                    return new ChatSource("cluster:" + cluster.Key, clusters?.GetCluster(cluster.Key)?.DisplayName ?? cluster.Key,
                        (nodes.Length != 0 ? nodes : cluster.ToArray()).OrderBy(a => a.ClusterNodeId, StringComparer.Ordinal).ToArray());
                }))
            .DistinctBy(s => s.Key, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>The nodes' recent chat as one history: a message several nodes recorded (cluster-wide chat) once.</summary>
    internal static List<ChatMessageSnapshot> MergeChat(IEnumerable<IEnumerable<ChatMessageSnapshot>> nodes)
    {
        var merged = new List<ChatMessageSnapshot>();
        foreach (var message in nodes.SelectMany(n => n).OrderBy(m => m.TimestampTicksUtc))
            if (!merged.Any(m => m.SteamId == message.SteamId && m.Channel == message.Channel && m.Content == message.Content
                    && m.FactionTag == message.FactionTag && Math.Abs(m.TimestampTicksUtc - message.TimestampTicksUtc) <= TimeSpan.TicksPerSecond * 10))
                merged.Add(message);
        return merged;
    }

    private static void AddDashboardChat(IServiceCollection services)
    {
        services.AddQuasarRead<ChatNodeRequest>(PluginId, "chat.table", [QuasarPolicyNames.CanView], async (caller, input, _) =>
        {
            await Require(caller, QuasarPolicyNames.CanView);
            var canControl = await Has(caller, QuasarPolicyNames.CanControlServers);
            var canQueryClusters = await Has(caller, QuasarPolicyNames.ClusterQuery);
            var agents = caller.Services.GetRequiredService<AgentRegistry>().GetAgents().Where(a => a.IsConnected && a.TelemetryKey.Length > 0
                && (!a.IsCluster || canQueryClusters && caller.User.CanQueryCluster(a.ClusterId))).OrderByDescending(a => a.LastSeenUtc).ToArray();
            var sources = Sources(agents, caller.Services.GetService<ClusterCatalog>());
            var definitions = caller.Services.GetRequiredService<DedicatedServerCatalog>().GetServers();
            var targets = definitions.Select(d => new Browser.ChatTarget(d.UniqueName, string.IsNullOrWhiteSpace(d.DisplayName) ? d.UniqueName : d.DisplayName))
                .Concat(sources.Select(source => new Browser.ChatTarget(source.Key, source.DisplayName)))
                .DistinctBy(t => t.UniqueName, StringComparer.OrdinalIgnoreCase).OrderByDescending(t => sources.Any(source => t.UniqueName.Equals(source.Key, StringComparison.OrdinalIgnoreCase)))
                .ThenBy(t => t.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();
            var selected = targets.FirstOrDefault(t => t.UniqueName.Equals(input.UniqueName, StringComparison.OrdinalIgnoreCase)) ?? targets.FirstOrDefault();
            var source = sources.FirstOrDefault(s => s.Key.Equals(selected?.UniqueName, StringComparison.OrdinalIgnoreCase));
            var agent = source?.Agents[0];
            var state = caller.Services.GetRequiredService<DedicatedServerSupervisor>().GetSnapshots()
                .FirstOrDefault(s => s.UniqueName.Equals(selected?.UniqueName, StringComparison.OrdinalIgnoreCase))?.State;
            var stable = state is not (DedicatedServerProcessState.Starting or DedicatedServerProcessState.Stopping or DedicatedServerProcessState.Restarting);
            var canSend = canControl && agent is not null && (!agent.IsCluster || await Has(caller, QuasarPolicyNames.ClusterManage));
            var snapshots = source?.Agents.Select(a => a.Snapshot).OfType<AgentSnapshot>().ToArray() ?? [];
            var table = new Browser.DashboardChat(targets, sources.Length, selected?.UniqueName ?? "", agent is not null, snapshots.Length != 0, agent?.WorldDisplayName,
                snapshots.Sum(s => s.Metrics.PlayersOnline), snapshots.Select(s => s.Metrics.MaxPlayers).DefaultIfEmpty(0).Max(),
                canControl, canSend, canControl && stable && agent is { IsCluster: false },
                canControl && stable && definitions.Any(d => d.UniqueName.Equals(selected?.UniqueName, StringComparison.OrdinalIgnoreCase)),
                MergeChat(snapshots.Select(s => s.RecentChat ?? [])).Select(Line).Select(m => new Browser.ChatLine(m.Time, m.Author, m.Channel, m.Text)).ToArray(),
                snapshots.SelectMany(s => s.ChatCommands ?? []).DistinctBy(c => c.Text, StringComparer.OrdinalIgnoreCase)
                    .Select(c => new Browser.ChatSuggestion(c.Text, c.Syntax, c.Description)).ToArray(),
                (source?.Agents.SelectMany(a => a.CommandResults) ?? []).Take(6).Select(c => new Browser.ChatCommandResult(c.Success, c.Message)).ToArray());
            var bytes = JsonSerializer.SerializeToUtf8Bytes(table, JsonSerializerOptions.Web);
            return new(_ => Task.FromResult<Stream>(new MemoryStream(bytes, false)), "application/json", Length: bytes.Length);
        }, new() { RequireDefaultPolicies = true, Effect = QuasarOperationEffect.Read, AgentAccess = QuasarAgentAccess.Denied, Description = "Streams the authorized node's current chat console." });

        RegisterNodeCommand("chat.node.refresh", ServerCommandType.Refresh);
        RegisterNodeCommand("chat.node.send", ServerCommandType.SendChat);
        RegisterNodeCommand("chat.node.command", ServerCommandType.RunChatCommand);

        void RegisterNodeCommand(string operation, ServerCommandType command)
        {
            var policy = command == ServerCommandType.Refresh ? QuasarPolicyNames.CanView : QuasarPolicyNames.CanControlServers;
            services.AddQuasarOperation<ChatNodeRequest, bool>(PluginId, operation, [policy], async (caller, input, _) =>
            {
                await Require(caller, policy);
                var registry = caller.Services.GetRequiredService<AgentRegistry>();
                var source = Sources(registry.GetAgents().Where(a => a.IsConnected && a.TelemetryKey.Length > 0), caller.Services.GetService<ClusterCatalog>())
                    .FirstOrDefault(s => s.Key == input.UniqueName);
                var agent = source?.Agents[0];
                if (agent is null || agent.IsCluster && (!caller.User.CanQueryCluster(agent.ClusterId) || !await Has(caller, QuasarPolicyNames.ClusterQuery)))
                    throw new QuasarOperationException(404, "Selected server is not connected.");
                if (agent.IsCluster && command != ServerCommandType.Refresh) await Require(caller, QuasarPolicyNames.ClusterManage);
                var text = input.Text?.Trim() ?? "";
                if (command != ServerCommandType.Refresh && (text.Length == 0 || command == ServerCommandType.RunChatCommand != text.StartsWith('!')))
                    throw new QuasarOperationException(400, "Enter a message or a command starting with !.");
                // A cluster's chat reaches every node through one node's Agent, and a command runs once; a refresh asks every node.
                foreach (var node in command == ServerCommandType.Refresh ? source!.Agents : [agent])
                    await registry.SendCommandAsync(new ServerCommandEnvelope { UniqueName = node.UniqueNameKey, AgentId = node.AgentId, ServerId = node.ServerKey,
                        CommandType = command, Text = text, IssuedAtUtc = DateTimeOffset.UtcNow });
                return true;
            }, new() { RequireDefaultPolicies = true, AgentAccess = QuasarAgentAccess.Denied, Effect = command == ServerCommandType.Refresh ? QuasarOperationEffect.Read : QuasarOperationEffect.Change,
                Description = $"Requests {command} on the selected connected chat node." });
        }
    }
}
