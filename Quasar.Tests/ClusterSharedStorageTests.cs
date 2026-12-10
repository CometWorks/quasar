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

// SE-2296: what the cluster page shows while the Gateway host does not run the shared storage service.
public sealed class ClusterStorageStatusTests
{
    private static Quasar.Models.ClusterDefinition Cluster(bool storage)
    {
        var attachment = new Quasar.Host.Contract.V1.HostAttachmentSpec(
            "demo",
            "http://gateway.test",
            "TOKEN"
        );
        Quasar.Host.Contract.V1.GatewaySpec Spec(string role) =>
            new(
                "demo",
                Quasar.Host.Contract.V1.GatewayGoal.On,
                "/bundle.json",
                new string('a', 64),
                "r1",
                [27232],
                "/runs/demo/" + role,
                StartGeneration: Guid.NewGuid()
            );
        return new()
        {
            UniqueName = "demo",
            ActiveDeployment = new(
                "r1",
                [
                    new(
                        "eu1",
                        "http://eu1.test",
                        "TOKEN",
                        new(
                            "demo",
                            "r1",
                            new string('a', 64),
                            attachment,
                            Spec("gateway"),
                            ["eu1", "us1"],
                            Storage: storage ? Spec("storage") : null
                        )
                    ),
                ],
                DateTimeOffset.UnixEpoch
            ),
        };
    }

    private static Quasar.Host.Contract.V1.HostStatus Host(
        params Quasar.Host.Contract.V1.GatewayStatus[]? storages
    ) => new("executor", "eu1", [], Storages: storages);

    private static Quasar.Host.Contract.V1.GatewayStatus Status(
        Quasar.Host.Contract.V1.GatewayObservedState observed,
        string? failure = null
    ) =>
        new(
            "demo",
            Quasar.Host.Contract.V1.GatewayGoal.On,
            observed,
            new string('a', 64),
            "r1",
            [27232],
            "/runs/demo/storage",
            null,
            null,
            failure
        );

    [Fact]
    public void ARunningServiceOrNoServiceIsNoProblem()
    {
        Assert.Equal("", ClusterReconciler.StorageProblem(Cluster(storage: false), Host()));
        Assert.Equal(
            "",
            ClusterReconciler.StorageProblem(
                Cluster(storage: true),
                Host(Status(Quasar.Host.Contract.V1.GatewayObservedState.Running))
            )
        );
    }

    [Fact]
    public void AStoppedServiceIsReportedWithItsFailure()
    {
        string failed = ClusterReconciler.StorageProblem(
            Cluster(storage: true),
            Host(
                Status(
                    Quasar.Host.Contract.V1.GatewayObservedState.Failed,
                    "process_exited:exit_code=1"
                )
            )
        );
        Assert.StartsWith(
            "The shared storage service is not running (process_exited:exit_code=1).",
            failed
        );
        Assert.Contains("shared data", failed);

        // A Host executor from before the service reports none at all.
        string old = ClusterReconciler.StorageProblem(Cluster(storage: true), Host(null));
        Assert.Contains("update Quasar.Host on the Gateway host", old);
    }
}
