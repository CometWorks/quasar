using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Quasar.Services;
using Xunit;

namespace Quasar.Tests;

// SE-2198: the region layout Quasar writes into a deployment specification (clustering-plan MultiRegion.md §3).
public sealed class ClusterRegionsTests
{
    // Two hosts as guided setup writes them: player port 28000, nodes from 29100, admin 28016.
    private static JsonObject Spec(bool direct = false, bool steam = true)
    {
        var spec = new JsonObject
        {
            ["serverName"] = "Octahedron",
            ["memberLimit"] = 32,
            ["gatewayHost"] = "eu1",
            ["gatewayControl"] = "10.8.0.1:28016",
            ["hosts"] = new JsonArray(
                new JsonObject { ["id"] = "eu1", ["runRoot"] = "/run/eu1" },
                new JsonObject { ["id"] = "us1", ["runRoot"] = "/run/us1" }
            ),
            ["nodes"] = new JsonArray(
                Node("eu1", "10.8.0.1", 29100),
                Node("eu1", "10.8.0.1", 29101),
                Node("eu1", "10.8.0.1", 29164),
                Node("us1", "10.8.0.2", 29100),
                Node("us1", "10.8.0.2", 29101)
            ),
        };
        if (steam)
            spec["steamListen"] = "0.0.0.0:28000";
        if (direct)
            spec["directListen"] = "10.8.0.1:28100";
        return spec;
    }

    private static JsonObject Node(string host, string address, int port) =>
        new()
        {
            ["host"] = host,
            ["role"] = "regular",
            ["backend"] = $"{address}:{port}",
            ["control"] = $"{address}:{port + 100}",
        };

    private static ClusterRegionPlan Plan(
        int? usPort = 27016,
        string? euAddress = "203.0.113.10",
        string? usAddress = "198.51.100.7",
        int reserve = 8
    ) =>
        new(
            [new("eu1", "eu", new(null, euAddress)), new("us1", "us", new(usPort, usAddress))],
            new() { ["eu"] = new(reserve), ["us"] = new(reserve) },
            new(250, 1380, 30)
        );

    [Fact]
    public void AppliedLayoutHasTheDesignFieldsAndReadsBack()
    {
        var spec = Spec();
        ClusterRegions.Apply(spec, Plan());

        Assert.Equal("eu", spec["hosts"]![0]!["region"]!.GetValue<string>());
        Assert.Equal("us", spec["hosts"]![1]!["region"]!.GetValue<string>());
        Assert.Equal(8, spec["regions"]!["us"]!["reserve"]!.GetValue<int>());
        var gateways = spec["gateways"]!.AsArray();
        Assert.Equal(2, gateways.Count);
        Assert.Equal("eu1", gateways[0]!["host"]!.GetValue<string>());
        Assert.Equal("0.0.0.0:28000", gateways[0]!["steam"]!.GetValue<string>());
        Assert.Equal("Octahedron", gateways[0]!["serverName"]!.GetValue<string>());
        Assert.Equal("0.0.0.0:27016", gateways[1]!["steam"]!.GetValue<string>());
        Assert.Equal("198.51.100.7", gateways[1]!["publicAddress"]!.GetValue<string>());
        Assert.Equal("Octahedron US", gateways[1]!["serverName"]!.GetValue<string>());
        Assert.Null(gateways[1]!["direct"]);
        Assert.Equal(250, spec["regionLink"]!["rttMs"]!.GetValue<int>());
        Assert.Equal(30, spec["regionLink"]!["holdSeconds"]!.GetValue<int>());
        Assert.Null(gateways[0]!["ipcListen"]);
        Assert.Equal("us", gateways[1]!["region"]!.GetValue<string>());
        Assert.Equal("10.8.0.1:28200", gateways[1]!["ipcListen"]!.GetValue<string>());

        var read = ClusterRegions.Read(spec)!;
        Assert.Equal(["eu", "us"], read.Hosts.Select(h => h.Region));
        Assert.Equal(27016, read.Hosts[1].Relay!.SteamPort);
        Assert.Null(read.Hosts[1].Relay!.ServerName); // the default name is not stored back as an override
        Assert.Equal(new ClusterRegionLink(250, 1380, 30), read.Link);
    }

    [Fact]
    public void NullRemovesTheLayoutAndLeavesTheSpecificationAsBefore()
    {
        var spec = Spec();
        string before = spec.ToJsonString();
        ClusterRegions.Apply(spec, Plan());
        ClusterRegions.Apply(spec, null);
        Assert.Equal(before, spec.ToJsonString());
        Assert.Null(ClusterRegions.Read(spec));
    }

    [Fact]
    public void TestClustersGiveEveryRelayDirectTransportAndNoSteam()
    {
        var spec = Spec(direct: true, steam: false);
        ClusterRegions.Apply(spec, Plan(euAddress: null, usAddress: null));
        var gateways = spec["gateways"]!.AsArray();
        Assert.Null(gateways[0]!["steam"]);
        Assert.Equal("10.8.0.1:28100", gateways[0]!["direct"]!.GetValue<string>());
        Assert.Null(gateways[1]!["steam"]);
        Assert.Equal("10.8.0.2:28100", gateways[1]!["direct"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("no-relay", "needs a relay")]
    [InlineData("home-relay", "home region")]
    [InlineData("two-relays", "more than one relay")]
    [InlineData("same-address", "SE-2088")]
    [InlineData("no-addresses", "no public address")]
    [InlineData("reserve", "player cap")]
    [InlineData("node-port", "node port")]
    [InlineData("unknown-region", "not defined")]
    [InlineData("bad-name", "Region names")]
    [InlineData("missing-host", "exactly one region")]
    [InlineData("hold", "hold window")]
    public void TheDesignRulesRefuseBrokenLayouts(string broken, string message)
    {
        var spec = Spec();
        ClusterRegionPlan plan = broken switch
        {
            "no-relay" => Plan() with { Hosts = [new("eu1", "eu"), new("us1", "us")] },
            "home-relay" => Plan() with
            {
                Hosts = [new("eu1", "eu"), new("us1", "eu", new(27016))],
                Regions = new() { ["eu"] = new() },
            },
            "two-relays" => TwoUsHosts(spec),
            "same-address" => Plan(usPort: 28000, usAddress: "203.0.113.10"),
            "no-addresses" => Plan(usPort: 28000, euAddress: null, usAddress: null),
            "reserve" => Plan(reserve: 17),
            "node-port" => Plan(usPort: 29101),
            "unknown-region" => Plan() with { Regions = new() { ["eu"] = new() } },
            "bad-name" => Plan() with
            {
                Hosts = [new("eu1", "EU"), new("us1", "us", new(27016))],
                Regions = new() { ["EU"] = new(), ["us"] = new() },
            },
            "missing-host" => Plan() with { Hosts = [new("eu1", "eu")] },
            _ => Plan() with { Link = new(250, 1380, 5) },
        };
        var error = Assert.Throws<InvalidDataException>(() => ClusterRegions.Apply(spec, plan));
        Assert.Contains(message, error.Message);
    }

    private static ClusterRegionPlan TwoUsHosts(JsonObject spec)
    {
        spec["hosts"]!.AsArray().Add(new JsonObject { ["id"] = "us2", ["runRoot"] = "/run/us2" });
        spec["nodes"]!.AsArray().Add(Node("us2", "10.8.0.3", 29100));
        return Plan() with
        {
            Hosts =
            [
                new("eu1", "eu"),
                new("us1", "us", new(27016, "198.51.100.7")),
                new("us2", "us", new(27017, "198.51.100.8")),
            ],
        };
    }

    [Fact]
    public void DifferentPortsOnOnePublicAddressListApart()
    {
        // Two entries on one public IP with different query ports list apart (SE-2088), so this passes.
        var spec = Spec();
        ClusterRegions.Apply(spec, Plan(usPort: 28001, usAddress: "203.0.113.10"));
        Assert.Equal("0.0.0.0:28001", spec["gateways"]![1]!["steam"]!.GetValue<string>());
    }

    [Fact]
    public void ReservesThatFillTheCapWarnForTheRegionLeftWithoutASlot()
    {
        // mr-rig's three-region run: 8 + 8 of 16 reserved leaves the home region's first player no slot.
        var spec = Spec();
        Assert.Empty(ClusterRegions.ReserveWarnings(spec, Plan()));
        spec["memberLimit"] = 16;
        var plan = Plan() with
        {
            Regions = new() { ["eu"] = new(0), ["us"] = new(8), ["ap"] = new(8) },
        };
        string warning = Assert.Single(ClusterRegions.ReserveWarnings(spec, plan));
        Assert.Contains("region 'eu'", warning);
        spec["memberLimit"] = 17;
        Assert.Empty(ClusterRegions.ReserveWarnings(spec, plan));
    }

    [Fact]
    public async Task TheSteamProbeWarnsAboutAServerAnsweringOnARelayAddress()
    {
        var spec = Spec();
        var plan = Plan();
        ClusterRegions.Apply(spec, plan);
        var asked = new List<IPEndPoint>();
        byte[] info =
        [
            0xFF,
            0xFF,
            0xFF,
            0xFF,
            0x49,
            0x11,
            .. Encoding.UTF8.GetBytes("Octahedron"),
            0,
            .. Encoding.UTF8.GetBytes("map"),
            0,
        ];
        string[] warnings = await ClusterRegions.ProbeSteamAsync(
            plan,
            spec,
            CancellationToken.None,
            (endpoint, _) =>
            {
                asked.Add(endpoint);
                return Task.FromResult<byte[]?>(endpoint.Port == 28000 ? info : null);
            }
        );
        Assert.Equal(["203.0.113.10:28000", "198.51.100.7:27016"], asked.Select(e => e.ToString()));
        string warning = Assert.Single(warnings);
        Assert.Contains("203.0.113.10:28000 ('Octahedron')", warning);
        Assert.Contains("SE-2088", warning);
    }

    [Fact]
    public void ServerNameIsReadFromAnInfoAnswerOnly()
    {
        Assert.Equal(
            "Live",
            ClusterRegions.ServerName([
                0xFF,
                0xFF,
                0xFF,
                0xFF,
                0x49,
                0x11,
                (byte)'L',
                (byte)'i',
                (byte)'v',
                (byte)'e',
                0,
            ])
        );
        Assert.Null(ClusterRegions.ServerName([0xFF, 0xFF, 0xFF, 0xFF, 0x41, 1, 2, 3, 4]));
    }

    [Fact]
    public void FirewallRulesNameThePublicPortsAndKeepTheRestOnTheVpn()
    {
        var spec = Spec();
        var plan = Plan();
        ClusterRegions.Apply(spec, plan);
        string[] rules = ClusterRegions.FirewallRules(spec, plan);
        Assert.Contains(rules, r => r.StartsWith("eu1: allow UDP 28000 from anywhere"));
        Assert.Contains(rules, r => r.StartsWith("us1: allow UDP 27016 from anywhere"));
        Assert.Contains(
            rules,
            r => r.StartsWith("eu1: allow TCP 28200 from the region hosts over the VPN only")
        );
        Assert.Contains(rules, r => r.StartsWith("us1: allow UDP and TCP 29100–29201"));
        // SE-2296: the shared storage service on the Gateway host, on the port Quasar will choose or the one given.
        Assert.Contains(
            rules,
            r => r.StartsWith("eu1: allow TCP 28216 from the other hosts over the VPN only")
        );
        spec["storageListen"] = "10.8.0.1:27316";
        Assert.Contains(
            ClusterRegions.FirewallRules(spec, plan),
            r => r.StartsWith("eu1: allow TCP 27316 from the other hosts over the VPN only")
        );
        // An operator's shared mount needs no service and no port.
        spec.Remove("storageListen");
        spec["sharedStorageRoot"] = "/mnt/cluster-shared";
        Assert.DoesNotContain(ClusterRegions.FirewallRules(spec, plan), r => r.Contains("shared storage"));
    }

    // SE-2213: the keys ClusterRegistry's RegionPolicy reads from regionNotice, as the cluster's managed deployment
    // (Cli/managed_deployment.py REGION_NOTICE_KEYS) allows them in a specification.
    private static readonly string[] ClusterNoticeKeys =
    [
        "enabled",
        "delaySeconds",
        "repeatSeconds",
        "awayText",
        "backText",
        "pausedText",
        "resumedText",
        "reconnectGraceSeconds",
    ];

    [Fact]
    public void TheRegionNoticeGoesIntoTheSpecificationAsTheClusterReadsIt()
    {
        var spec = Spec();
        var notice = new ClusterRegionNotice(
            false,
            5,
            null,
            " Your area runs in {region} now. ",
            "",
            "Paused for a moment.",
            null,
            60
        );
        ClusterRegions.Apply(spec, Plan() with { Notice = notice });

        var written = spec["regionNotice"]!.AsObject();
        Assert.Equal(
            ["enabled", "delaySeconds", "awayText", "pausedText", "reconnectGraceSeconds"],
            written.Select(p => p.Key)
        );
        Assert.All(written, p => Assert.Contains(p.Key, ClusterNoticeKeys));
        Assert.False(written["enabled"]!.GetValue<bool>());
        Assert.Equal(5, written["delaySeconds"]!.GetValue<int>());
        Assert.Equal("Your area runs in {region} now.", written["awayText"]!.GetValue<string>());
        Assert.Equal("Paused for a moment.", written["pausedText"]!.GetValue<string>());
        Assert.Equal(60, written["reconnectGraceSeconds"]!.GetValue<int>());

        Assert.Equal(
            notice with
            {
                AwayText = "Your area runs in {region} now.",
                BackText = null,
            },
            ClusterRegions.Read(spec)!.Notice
        );

        var all = new ClusterRegionNotice(true, 1, 2, "a", "b", "c", "d", 3);
        ClusterRegions.Apply(spec, Plan() with { Notice = all });
        Assert.Equal(ClusterNoticeKeys.Order(), spec["regionNotice"]!.AsObject().Select(p => p.Key).Order());
        Assert.Equal(all, ClusterRegions.Read(spec)!.Notice);
    }

    [Fact]
    public void AnUnsetRegionNoticeStaysOutOfTheSpecification()
    {
        var spec = Spec();
        ClusterRegions.Apply(spec, Plan() with { Notice = new(DelaySeconds: 10) });
        Assert.NotNull(spec["regionNotice"]);

        ClusterRegions.Apply(spec, Plan() with { Notice = new(null, null, null, "", "  ", null, "") });
        Assert.Null(spec["regionNotice"]);
        Assert.Null(ClusterRegions.Read(spec)!.Notice);

        ClusterRegions.Apply(spec, Plan() with { Notice = new(DelaySeconds: 10) });
        ClusterRegions.Apply(spec, Plan());
        Assert.Null(spec["regionNotice"]);
        ClusterRegions.Apply(spec, Plan() with { Notice = new(DelaySeconds: 10) });
        ClusterRegions.Apply(spec, null);
        Assert.Null(spec["regionNotice"]);
    }

    [Theory]
    [InlineData(-1, null, null)]
    [InlineData(null, 86401, null)]
    [InlineData(null, null, -5)]
    public void RegionNoticeSecondsMustBeInRange(int? delay, int? repeat, int? grace)
    {
        var error = Assert.Throws<InvalidDataException>(() =>
            ClusterRegions.Apply(
                Spec(),
                Plan() with
                {
                    Notice = new(DelaySeconds: delay, RepeatSeconds: repeat, ReconnectGraceSeconds: grace),
                }
            )
        );
        Assert.Contains("0–86400 seconds", error.Message);
    }
}
