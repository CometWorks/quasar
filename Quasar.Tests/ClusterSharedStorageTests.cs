using System.Text.Json.Nodes;
using Quasar.Services;
using Xunit;

namespace Quasar.Tests;

// SE-2296: where the deployment specification puts the plugins' shared data, for one Host and for several.
public sealed class ClusterSharedStorageTests
{
    private static JsonObject Spec(params string[] hosts) =>
        new()
        {
            ["gatewayHost"] = "eu",
            ["gatewayControl"] = "10.8.0.1:27032",
            ["hosts"] = new JsonArray(
                hosts
                    .Select(h =>
                        (JsonNode)new JsonObject { ["id"] = h, ["runRoot"] = "/runs/" + h }
                    )
                    .ToArray()
            ),
            ["nodes"] = new JsonArray(
                hosts
                    .Select(h =>
                        (JsonNode)
                            new JsonObject
                            {
                                ["host"] = h,
                                ["backend"] = (h == "eu" ? "10.8.0.1" : "10.8.0.2") + ":28116",
                            }
                    )
                    .ToArray()
            ),
        };

    [Fact]
    public void OneHostKeepsItsDirectoryAndGetsNoService()
    {
        JsonObject spec = Spec("eu");
        ClusterConversionService.AddSharedStorage(spec);
        Assert.Equal("/runs/eu/plugin-shared", spec["sharedStorageRoot"]!.GetValue<string>());
        Assert.Null(spec["storageListen"]);
    }

    [Fact]
    public void SeveralHostsGetTheServiceOnTheGatewayHost()
    {
        // The Gateway host is not the first in the list: its own address and runtime root count.
        JsonObject spec = Spec("us", "eu");
        ClusterConversionService.AddSharedStorage(spec);
        Assert.Equal("/runs/eu/plugin-shared", spec["sharedStorageRoot"]!.GetValue<string>());
        Assert.Equal("10.8.0.1:27232", spec["storageListen"]!.GetValue<string>());
    }

    [Fact]
    public void AClusterThatGainsAHostKeepsItsDataAndGetsTheService()
    {
        JsonObject spec = Spec("eu");
        ClusterConversionService.AddSharedStorage(spec);
        spec["hosts"]!.AsArray().Add(new JsonObject { ["id"] = "us", ["runRoot"] = "/runs/us" });
        ClusterConversionService.AddSharedStorage(spec);
        Assert.Equal("/runs/eu/plugin-shared", spec["sharedStorageRoot"]!.GetValue<string>());
        Assert.Equal("10.8.0.1:27232", spec["storageListen"]!.GetValue<string>());

        // And back to one Host: the directory stays, the service goes.
        spec["hosts"]!.AsArray().RemoveAt(1);
        ClusterConversionService.AddSharedStorage(spec);
        Assert.Equal("/runs/eu/plugin-shared", spec["sharedStorageRoot"]!.GetValue<string>());
        Assert.Null(spec["storageListen"]);
    }

    [Fact]
    public void AnOperatorsMountOrEndpointIsLeftAlone()
    {
        JsonObject mount = Spec("eu", "us");
        mount["sharedStorageRoot"] = "/mnt/cluster-shared";
        ClusterConversionService.AddSharedStorage(mount);
        Assert.Equal("/mnt/cluster-shared", mount["sharedStorageRoot"]!.GetValue<string>());
        Assert.Null(mount["storageListen"]);

        JsonObject endpoint = Spec("eu", "us");
        endpoint["storageListen"] = "10.8.0.1:27316";
        ClusterConversionService.AddSharedStorage(endpoint);
        Assert.Equal("10.8.0.1:27316", endpoint["storageListen"]!.GetValue<string>());
        Assert.Null(endpoint["sharedStorageRoot"]);

        JsonObject single = Spec("eu");
        single["storageListen"] = "127.0.0.1:27316";
        ClusterConversionService.AddSharedStorage(single);
        Assert.Equal("127.0.0.1:27316", single["storageListen"]!.GetValue<string>());
    }
}
