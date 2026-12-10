using System.Text.Json.Nodes;
using Quasar.Services;
using Xunit;

namespace Quasar.Tests;

// SE-2631: a region host added to (or removed from) a running cluster's deployment specification.
public sealed class ClusterHostInventoryTests
{
    // One host as guided setup writes it: two regular nodes, a hot spare, the World Authority, nodes from 29100.
    private static JsonObject Spec() => new()
    {
        ["serverName"] = "Octahedron",
        ["memberLimit"] = 32,
        ["gatewayHost"] = "eu1",
        ["gatewayControl"] = "10.8.0.1:28016",
        ["steamListen"] = "0.0.0.0:28000",
        ["internalNetworks"] = new JsonArray("10.8.0.1/32"),
        ["sharedStorageRoot"] = "/run/eu1/plugin-shared",
        ["hosts"] = new JsonArray(new JsonObject { ["id"] = "eu1", ["runRoot"] = "/run/eu1", ["executorTokenEnvironmentVariable"] = "E1" }),
        ["nodes"] = new JsonArray(
            Slot("eu1-node-0", "eu1", 1, "10.8.0.1:29100", "10.8.0.1:29200"),
            Slot("eu1-node-1", "eu1", 2, "10.8.0.1:29101", "10.8.0.1:29201"),
            Spare(Slot("eu1-node-2", "eu1", 3, "10.8.0.1:29102", "10.8.0.1:29202")),
            new JsonObject { ["slotKey"] = "world-authority", ["nodeId"] = "world-authority", ["host"] = "eu1", ["role"] = "WA",
                ["catalogSlot"] = 4, ["backend"] = "10.8.0.1:29164", ["control"] = "10.8.0.1:29264" }),
    };

    private static JsonObject Slot(string key, string host, int catalogSlot, string backend, string control) => new()
    {
        ["slotKey"] = key, ["nodeId"] = key, ["host"] = host, ["role"] = "regular", ["catalogSlot"] = catalogSlot,
        ["backend"] = backend, ["control"] = control,
    };

    private static JsonObject Spare(JsonObject slot) { slot["spare"] = true; return slot; }

    private static readonly ClusterHostInventory.AddedHost Us = new("us1", "10.8.0.2", "/run/us1", "E2", 2);

    private static ClusterRegionPlan Regions() => new(
        [new("eu1", "eu", new(null, "203.0.113.10")), new("us1", "us", new(27016, "198.51.100.7"))],
        new() { ["eu"] = new(8), ["us"] = new(8) }, new(250, 1380, 30));

    private static ClusterHostsSelection Both() => new([new("eu1", 2), new("us1", 2)], Regions());

    [Fact]
    public void ARegionPlanWithAHostTheClusterLacksIsRefusedUntilTheInventoryHasIt()
    {
        // The blocker on main: the region rules compare the plan with the specification's hosts, which setup fixed.
        var error = Assert.Throws<InvalidDataException>(() => ClusterRegions.Apply(Spec(), Regions()));
        Assert.Equal("Give every host machine of the cluster exactly one region.", error.Message);

        var spec = Spec();
        var (added, removed) = ClusterHostInventory.Plan(spec, Both());
        Assert.Equal(["us1"], added);
        Assert.Empty(removed);
        ClusterHostInventory.Apply(spec, [Us], removed);
        ClusterRegions.Apply(spec, Regions());

        Assert.Equal(["eu1", "us1"], ClusterHostInventory.Hosts(spec));
        Assert.Equal("us", spec["hosts"]![1]!["region"]!.GetValue<string>());
        Assert.Equal("/run/us1", spec["hosts"]![1]!["runRoot"]!.GetValue<string>());
        Assert.Equal(2, spec["gateways"]!.AsArray().Count);
    }

    [Fact]
    public void AnAddedHostGetsSetupSlotsAndTheSparesMoveAfterThem()
    {
        var spec = Spec();
        ClusterHostInventory.Apply(spec, [Us], []);

        var nodes = spec["nodes"]!.AsArray().Select(n => n!.AsObject()).ToArray();
        var us = nodes.Where(n => n["host"]!.GetValue<string>() == "us1").ToArray();
        Assert.Equal(["us1-node-0", "us1-node-1"], us.Select(n => n["slotKey"]!.GetValue<string>()));
        Assert.Equal(["10.8.0.2:29100", "10.8.0.2:29101"], us.Select(n => n["backend"]!.GetValue<string>()));
        Assert.Equal(["10.8.0.2:29200", "10.8.0.2:29201"], us.Select(n => n["control"]!.GetValue<string>()));
        Assert.All(us, n => Assert.Null(n["spare"]));
        // Existing serving slots keep theirs; the spare moves past every serving node, the WA keeps its own.
        int Catalog(string key) => nodes.Single(n => n["slotKey"]!.GetValue<string>() == key)["catalogSlot"]!.GetValue<int>();
        Assert.Equal([1, 2, 5, 6], new[] { "eu1-node-0", "eu1-node-1", "us1-node-0", "us1-node-1" }.Select(Catalog));
        Assert.Equal(7, Catalog("eu1-node-2"));
        Assert.Equal(4, Catalog("world-authority"));
        Assert.Equal(["10.8.0.1/32", "10.8.0.2/32"], spec["internalNetworks"]!.AsArray().Select(n => n!.GetValue<string>()));
        // The one-host local shared root does not reach the new host.
        Assert.Null(spec["sharedStorageRoot"]);
    }

    [Fact]
    public void ARemovedHostTakesItsSlotsAndAddressAndLeavesTheRestAsTheyWere()
    {
        var spec = Spec();
        ClusterHostInventory.Apply(spec, [Us], []);
        var twoHosts = spec.DeepClone().AsObject();

        var (added, removed) = ClusterHostInventory.Plan(spec, new([new("eu1", 2)], null));
        Assert.Empty(added);
        Assert.Equal(["us1"], removed);
        ClusterHostInventory.Apply(spec, [], removed);

        Assert.Equal(["eu1"], ClusterHostInventory.Hosts(spec));
        Assert.DoesNotContain(spec["nodes"]!.AsArray(), n => n!["host"]!.GetValue<string>() == "us1");
        Assert.Equal(["10.8.0.1/32"], spec["internalNetworks"]!.AsArray().Select(n => n!.GetValue<string>()));
        foreach (var node in spec["nodes"]!.AsArray())
            Assert.True(JsonNode.DeepEquals(node, twoHosts["nodes"]!.AsArray().Single(n =>
                n!["slotKey"]!.GetValue<string>() == node!["slotKey"]!.GetValue<string>())));
    }

    [Theory]
    [InlineData("gateway")]
    [InlineData("duplicate")]
    [InlineData("nodes")]
    [InlineData("regions")]
    [InlineData("unchanged")]
    [InlineData("crowded")]
    public void InventoriesSetupWouldNotWriteAreRefused(string broken)
    {
        ClusterHostsSelection selection = broken switch
        {
            "gateway" => new([new("us1", 2)], null),
            "duplicate" => new([new("eu1", 2), new("us1", 2), new("us1", 2)], Regions()),
            "nodes" => new([new("eu1", 3), new("us1", 2)], Regions()),
            "regions" => new([new("eu1", 2), new("us1", 2)], null),
            "unchanged" => new([new("eu1", 2)], null),
            _ => new([new("eu1", 2), new("us1", 33)], Regions()),
        };
        Exception error = broken == "unchanged"
            ? Assert.Throws<InvalidOperationException>(() => ClusterHostInventory.Plan(Spec(), selection))
            : Assert.Throws<InvalidDataException>(() => ClusterHostInventory.Plan(Spec(), selection));
        Assert.Contains(broken switch
        {
            "gateway" => "Gateway host eu1 stays",
            "duplicate" => "Name each host machine once",
            "nodes" => "keeps its 2 regular node(s)",
            "regions" => "needs a region for each of them",
            "unchanged" => "already has these host machines",
            _ => "Give host us1 1 to 32 regular nodes",
        }, error.Message);
    }

    [Fact]
    public void TheGatewayHostCannotBeRemoved() =>
        Assert.Throws<InvalidDataException>(() => ClusterHostInventory.Apply(Spec(), [], ["eu1"]));
}
