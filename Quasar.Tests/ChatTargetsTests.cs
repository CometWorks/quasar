using Magnetar.Protocol.Model;
using Quasar.Services;
using Quasar.Services.Plugins;
using Xunit;

namespace Quasar.Tests;

public sealed class ChatTargetsTests
{
    private static AgentRuntimeState Node(string node, string role = "Regular", params ChatMessageSnapshot[] chat) => new()
    {
        AgentId = node, IsConnected = true,
        Snapshot = new() { AgentId = node, UniqueName = "slot-" + node, ClusterMode = true, ClusterId = "cj", ClusterSlot = node,
            ClusterNodeId = node, ClusterEpoch = 1, ClusterNodeRole = role, RecentChat = [.. chat] },
    };

    private static ChatMessageSnapshot Said(long steam, string text, int second) =>
        new() { SteamId = steam, AuthorName = "p" + steam, Content = text, TimestampTicksUtc = TimeSpan.TicksPerSecond * (1000 + second) };

    [Fact]
    public void AClusterIsOneChatTargetOfItsRegularNodes()
    {
        var standalone = new AgentRuntimeState { AgentId = "solo", IsConnected = true, Hello = new() { UniqueName = "solo" } };
        var sources = QuasarChatOperations.Sources([Node("node-b"), Node("wa", "WA"), standalone, Node("node-a")], null);
        Assert.Equal(2, sources.Length);
        var cluster = Assert.Single(sources, s => s.Key == "cluster:cj");
        Assert.Equal("cj", cluster.DisplayName);
        Assert.Equal(["node-a", "node-b"], cluster.Agents.Select(a => a.ClusterNodeId));
        // Only the World Authority connected: it still stands for the cluster.
        Assert.Equal("wa", Assert.Single(QuasarChatOperations.Sources([Node("wa", "WA")], null)).Agents[0].ClusterNodeId);
    }

    [Fact]
    public void ClusterChatIsMergedWithEachMessageOnce()
    {
        var merged = QuasarChatOperations.MergeChat([
            [Said(1, "hello", 0), Said(2, "on a", 5)],
            [Said(1, "hello", 1), Said(3, "on b", 3), Said(1, "hello", 60)],
        ]);
        Assert.Equal(["hello", "on b", "on a", "hello"], merged.Select(m => m.Content));
    }
}
