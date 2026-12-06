using System.Text.Json;
using Bunit;
using Bunit.TestDoubles;
using Magnetar.Protocol.Model;
using Magnetar.Protocol.Transport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Quasar.Client.Clusters;
using Quasar.Client.Components;
using Quasar.Client.Fleet;
using Quasar.Client.Ui;
using Quasar.Services;
using Quasar.Services.Analytics;
using Quasar.Services.Auth;
using Quasar.Services.PluginSdk;
using Xunit;

namespace Quasar.Tests;

/// <summary>The cluster plugin editor's search on [Lookup] fields, answered by a connected node of the cluster.</summary>
public sealed class ClusterConfigLookupTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string ConfigType = "Shared.Config.PluginConfig";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cluster-config-lookup-" + Guid.NewGuid().ToString("N"));
    private readonly MetricsStoreService _metrics = new(null!, new AnalyticsStoreOptions(), NullLogger<MetricsStoreService>.Instance);

    private ClusterCatalog? _catalog;

    public void Dispose()
    {
        _catalog?.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    /// <summary>What a node was asked, and how it answers: an error, or the values it found.</summary>
    private sealed record Node(string Id, string? Error, params string[] Values)
    {
        public List<ConfigLookupRequest> Asked { get; } = [];
    }

    private static void Connect(AgentRegistry registry, Node node, string clusterId = "test") =>
        registry.UpsertHello(new AgentHello
        {
            AgentId = node.Id, UniqueName = "slot-" + node.Id, HostId = "host", ClusterMode = true,
            ClusterId = clusterId, ClusterSlot = "slot-" + node.Id, ClusterNodeId = node.Id, ClusterEpoch = 300,
        }, node.Id, (message, _) =>
        {
            var command = message.Command!;
            var request = JsonSerializer.Deserialize<CompanionPluginRequest>(command.Payload, Json)!;
            Assert.Equal(ConfigLookupRequest.Operation, request.Operation);
            Assert.Equal("BlockLimits", request.PluginId);
            node.Asked.Add(JsonSerializer.Deserialize<ConfigLookupRequest>(request.PayloadJson, Json)!);
            var items = new PluginLookupResult(node.Values.Select(v => new PluginLookupItem(v, v + " caption", "from " + node.Id)).ToArray());
            registry.UpdateCommandResult(new()
            {
                AgentId = node.Id, CommandId = command.CommandId, Success = true,
                Payload = JsonSerializer.Serialize(new CompanionPluginResponse
                {
                    CorrelationId = request.CorrelationId, Success = node.Error is null, Error = node.Error,
                    PayloadJson = node.Error is null ? JsonSerializer.Serialize(items, Json) : null,
                }),
            }, node.Id);
            return Task.CompletedTask;
        });

    private async Task<(OperationsBrowserContext Context, BunitAuthorizationContext Auth, Func<string, string, CancellationToken, Task<IReadOnlyList<PluginLookupItem>>> Lookup)>
        OpenAsync(AgentRegistry registry)
    {
        var catalog = _catalog = new ClusterCatalog(NullLogger<ClusterCatalog>.Instance, new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Quasar:ClusterCatalogPath"] = _root }).Build());
        var cluster = await catalog.CreateAsync(new("test", "Test", "http://gateway.test", "TEST_TOKEN"), default);
        await catalog.RecordPreparationAsync(cluster, new ClusterPreparationRequest(new string('a', 64), """
            {"pluginConfigurations":{"BlockLimits":{"configType":"Shared.Config.PluginConfig",
              "configuration":{"schema":{"properties":[{"name":"Default","type":"string","lookup":"blocks"}]},"values":{"default":""}}}}}
            """, "http://gateway.test", []), new(null, "revision", []), default);

        var context = new OperationsBrowserContext();
        context.Services.AddQuasarUi();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var auth = context.AddAuthorization();
        auth.SetAuthorized("admin");
        auth.SetPolicies(QuasarPolicyNames.ClusterQuery, QuasarPolicyNames.ClusterManage);
        context.Services.AddSingleton(catalog);
        context.Services.AddSingleton(registry);
        context.Services.AddSingleton(new QuasarConfigProfileCatalog(NullLogger<QuasarConfigProfileCatalog>.Instance));
        context.ComponentFactories.AddStub<SchemaConfigEditor>();

        var page = context.Render<ClusterPluginEditor>(c => c
            .Add(x => x.UniqueName, "test")
            .Add(x => x.Plugin, new ClusterPlugin("BlockLimits", ConfigType, "Block Limits"))
            .Add(x => x.Revision, "revision"));
        var lookup = page.FindComponent<Stub<SchemaConfigEditor>>().Instance.Parameters.Get(p => p.Lookup)
            ?? throw new InvalidOperationException("The cluster editor offers no search.");
        return (context, auth, lookup);
    }

    private AgentRegistry Registry() => new(null!, _metrics, new ProfilerStoreService(), new PluginStatsStoreService());

    [Fact]
    public async Task SearchesRunOnAConnectedNodeAndMoveOnFromOneThatCannotAnswer()
    {
        var registry = Registry();
        var loading = new Node("node-a", "Block definitions are not loaded yet. Try again once the world has loaded.");
        var ready = new Node("node-b", null, "LargeBlockLargeGenerator", "Reactor");
        var otherCluster = new Node("node-c", null, "Wrong");
        Connect(registry, loading);
        Connect(registry, ready);
        Connect(registry, otherCluster, "other");

        var (context, _, lookup) = await OpenAsync(registry);
        await using var _ = context;
        var items = await lookup("blocks", " reactor ", CancellationToken.None);

        Assert.Equal(["LargeBlockLargeGenerator", "Reactor"], items.Select(i => i.Value));
        Assert.Equal("from node-b", items[0].Detail);
        var asked = Assert.Single(ready.Asked);
        Assert.Equal((ConfigType, "blocks", "reactor", ConfigLookupSearch.Limit), (asked.ConfigType, asked.Source, asked.Query, asked.Limit));
        Assert.Single(loading.Asked);
        Assert.Empty(otherCluster.Asked);
    }

    [Fact]
    public async Task WithoutAConnectedNodeOrWhenEveryNodeFailsTheSearchExplainsWhy()
    {
        var registry = Registry();
        var (context, _, lookup) = await OpenAsync(registry);
        await using var _ = context;

        var offline = await Assert.ThrowsAsync<JSException>(() => lookup("blocks", "reactor", CancellationToken.None));
        Assert.Contains("No node of this cluster is connected", offline.Message);

        Connect(registry, new Node("node-a", "Block definitions are not loaded yet. Try again once the world has loaded."));
        var failed = await Assert.ThrowsAsync<JSException>(() => lookup("blocks", "reactor", CancellationToken.None));
        Assert.Contains("Block definitions are not loaded yet", failed.Message);
    }

    [Fact]
    public async Task SearchingNeedsClusterManagementAccess()
    {
        var registry = Registry();
        var node = new Node("node-a", null, "Reactor");
        Connect(registry, node);
        var (context, auth, lookup) = await OpenAsync(registry);
        await using var _ = context;

        auth.SetPolicies(QuasarPolicyNames.ClusterQuery);
        await Assert.ThrowsAsync<JSException>(() => lookup("blocks", "reactor", CancellationToken.None));
        Assert.Empty(node.Asked);
    }
}
