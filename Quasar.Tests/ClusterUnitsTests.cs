using System.Net;
using Bunit;
using CometWorks.ClusterGateway.AdminContract.V1;
using Microsoft.Extensions.DependencyInjection;
using Quasar.Client.Clusters;
using Quasar.Services;
using Quasar.Services.Auth;
using Xunit;

namespace Quasar.Tests;

/// <summary>SE-2945: the Units view fed by the units=v1 Gateway endpoints.</summary>
public sealed class ClusterUnitsTests
{
    [Fact]
    public async Task UnitsPanelShowsOwnersPlacesLoadPlayersSavesAndTheLobbyUnit()
    {
        using var fixture = new OfflineGatewayFixture { UnitsSupported = true, LobbySupported = true, LobbyPartitionSupported = true };
        await using var context = Context(fixture);
        var panel = Units(context, fixture, counts: new(4, 2, 1, 0, 1, 1));
        panel.WaitForAssertion(() => Assert.Equal(4, panel.FindAll("tbody tr").Count));

        Assert.Contains("4 units · 2 online · 1 flipping · 0 unloading · 1 offline · 1 pinned", panel.Find("[data-unit-counts]").TextContent);
        string Row(long unit) => panel.Find($"#unit-{unit}").TextContent;
        Assert.Contains("node-1 → node-2 (epoch 6)", Row(1002));
        Assert.Contains("850 µs/s", Row(1001));
        Assert.Contains("2.4 ms/s", Row(1002));
        Assert.Contains("fast", Row(1002));
        Assert.Contains("1 · aboard", Row(1001));
        Assert.Equal("Steam IDs: 76561198000000001", panel.Find("#unit-1001 td[title^='Steam IDs']").GetAttribute("title"));
        Assert.Matches(@"\d+ s ago · 7 entities", Row(1001));
        Assert.Contains("3 entities · parked", Row(1003));
        Assert.Contains("Lobby", panel.Find("#unit-1004 th").TextContent);
        Assert.DoesNotContain("Lobby", panel.Find("#unit-1001 th").TextContent);
        // Cluster → Units → Lobby: the lobby names its unit.
        Assert.Contains("Unit 1004", panel.Find("section[aria-label='Lobby anchor']").TextContent);
        Assert.Contains("Dedicated lobby unit", panel.Find("section[aria-label='Lobby anchor']").TextContent);
        Assert.DoesNotContain(fixture.Requests, r => r.Method != "GET");
    }

    [Fact]
    public async Task NodeAndStateFiltersAreAppliedByTheGateway()
    {
        using var fixture = new OfflineGatewayFixture { UnitsSupported = true };
        await using var context = Context(fixture);
        var panel = Units(context, fixture);
        panel.WaitForAssertion(() => Assert.Equal(4, panel.FindAll("tbody tr").Count));
        Assert.Empty(panel.FindAll("section[aria-label='Lobby anchor']"));

        await panel.FindAll("select")[1].ChangeAsync(new() { Value = "Flipping" });
        panel.WaitForAssertion(() => Assert.Single(panel.FindAll("tbody tr")));
        Assert.Contains(fixture.Requests, r => r.Uri.PathAndQuery == "/admin/v1/units?state=Flipping");

        await panel.FindAll("select")[0].ChangeAsync(new() { Value = "node-2" });
        panel.WaitForAssertion(() => Assert.Contains(fixture.Requests, r => r.Uri.PathAndQuery == "/admin/v1/units?node=node-2&state=Flipping"));
        Assert.Contains("1002", panel.Find("tbody tr").TextContent);

        await panel.FindAll("select")[1].ChangeAsync(new() { Value = "" });
        panel.WaitForAssertion(() => Assert.Equal(2, panel.FindAll("tbody tr").Count));
        Assert.Equal("/admin/v1/units?node=node-2", fixture.Requests.Last(r => r.Uri.AbsolutePath == "/admin/v1/units").Uri.PathAndQuery);
    }

    [Fact]
    public async Task InspectAndPointLookupReadOneUnit()
    {
        using var fixture = new OfflineGatewayFixture { UnitsSupported = true };
        await using var context = Context(fixture);
        var panel = Units(context, fixture);
        panel.WaitForAssertion(() => Assert.Equal(4, panel.FindAll("tbody tr").Count));

        await panel.Find("button[aria-label='Inspect unit 1002']").ClickAsync(new());
        panel.WaitForAssertion(() => Assert.Contains("Previous owner", panel.Find("section[aria-label='Selected unit']").TextContent));
        string details = panel.Find("section[aria-label='Selected unit']").TextContent;
        Assert.Contains("Unit 1002", details);
        Assert.Contains("handing over to node-2 at epoch 6", details);
        Assert.Contains("node-3", details);
        Assert.Contains("SHA-256 " + new string('a', 64), details);
        Assert.Equal("true", panel.Find("#unit-1002").GetAttribute("aria-current"));

        await panel.Find("input").InputAsync(new() { Value = "GPS:Base:1500:-20:300:#FF75C9F1:" });
        await panel.FindAll("button").Single(b => b.TextContent == "Find unit").ClickAsync(new());
        panel.WaitForAssertion(() => Assert.Contains("Inside unit 1001", panel.Find("[data-unit-at]").TextContent));
        Assert.Contains(fixture.Requests, r => r.Uri.PathAndQuery == "/admin/v1/units/at?x=1500&y=-20&z=300");
        await panel.Find("[data-unit-at] button").ClickAsync(new());
        panel.WaitForAssertion(() => Assert.Contains("Unit 1001", panel.Find("section[aria-label='Selected unit'] h3").TextContent));
    }

    [Fact]
    public async Task UnitParameterOpensThatUnitAndAMissingUnitShowsTheGatewayReason()
    {
        using var fixture = new OfflineGatewayFixture { UnitsSupported = true };
        await using var context = Context(fixture);
        var panel = Units(context, fixture, unit: 1003);
        panel.WaitForAssertion(() => Assert.Contains("Saved with the unit", panel.Find("section[aria-label='Selected unit']").TextContent));

        panel.Render(p => p.Add(c => c.Unit, 77));
        panel.WaitForAssertion(() => Assert.Contains("unit_not_found", panel.Find("section[aria-label='Selected unit']").TextContent));
    }

    [Fact]
    public async Task GatewayWithoutUnitsFailsClosedAndKeepsTheLobbyUnderPartitions()
    {
        using var fixture = new OfflineGatewayFixture { LobbySupported = true };
        var error = await Assert.ThrowsAsync<ClusterGatewayException>(() => fixture.Gateway.GetUnitsAsync(fixture.Cluster, null, null, default));
        Assert.Equal(("units_unsupported", HttpStatusCode.NotImplemented), (error.Code, error.StatusCode));
        Assert.DoesNotContain(fixture.Requests, r => r.Uri.AbsolutePath.StartsWith("/admin/v1/units"));

        await using var context = Context(fixture);
        var partitions = context.Render<ClusterPartitionsPanel>(p => p.Add(c => c.UniqueName, fixture.Cluster.UniqueName));
        partitions.WaitForAssertion(() => Assert.Single(partitions.FindAll("section[aria-label='Lobby anchor']")));
        Assert.Contains("Partition 7", partitions.Find("section[aria-label='Lobby anchor']").TextContent);

        fixture.UnitsSupported = true;
        var moved = context.Render<ClusterPartitionsPanel>(p => p.Add(c => c.UniqueName, fixture.Cluster.UniqueName));
        moved.WaitForAssertion(() => Assert.Contains("node-1", moved.Markup));
        Assert.Empty(moved.FindAll("section[aria-label='Lobby anchor']"));
    }

    [Theory]
    [InlineData(double.NaN, 0, 0)]
    [InlineData(0, double.PositiveInfinity, 0)]
    [InlineData(0, 0, 2e12)]
    public async Task PointLookupRejectsBadCoordinatesBeforeTransport(double x, double y, double z)
    {
        using var fixture = new OfflineGatewayFixture { UnitsSupported = true };
        var error = await Assert.ThrowsAsync<ClusterGatewayException>(() => fixture.Gateway.GetUnitAtAsync(fixture.Cluster, x, y, z, default));
        Assert.Equal("invalid_arguments", error.Code);
        Assert.Empty(fixture.Requests);
    }

    [Fact]
    public async Task UnitReadsValidateTheirArgumentsAndPassTheGatewayErrorThrough()
    {
        using var fixture = new OfflineGatewayFixture { UnitsSupported = true };
        Assert.Equal("invalid_arguments", (await Assert.ThrowsAsync<ClusterGatewayException>(() => fixture.Gateway.GetUnitAsync(fixture.Cluster, 0, default))).Code);
        Assert.Equal("invalid_arguments", (await Assert.ThrowsAsync<ClusterGatewayException>(() =>
            fixture.Gateway.GetUnitsAsync(fixture.Cluster, new string('n', 201), null, default))).Code);
        Assert.Empty(fixture.Requests);
        var missing = await Assert.ThrowsAsync<ClusterGatewayException>(() => fixture.Gateway.GetUnitAsync(fixture.Cluster, 77, default));
        Assert.Equal(("unit_not_found", HttpStatusCode.NotFound), (missing.Code, missing.StatusCode));
        var details = await fixture.Gateway.GetUnitAsync(fixture.Cluster, 1001, default);
        Assert.Equal([76561198000000001UL], details.Data.Summary.Players);
        Assert.Equal("Bearer fixture-offline-admin", fixture.Requests.Last().Authorization);
    }

    [Fact]
    public void LoadAndAgeReadAsAdminsExpect()
    {
        Assert.Equal("—", ClusterUnitsPanel.Load(null));
        Assert.Equal("999 µs/s", ClusterUnitsPanel.Load(999));
        Assert.Equal("1.5 ms/s", ClusterUnitsPanel.Load(1500));
        Assert.Equal("59 s ago", ClusterUnitsPanel.Age(TimeSpan.FromSeconds(59)));
        Assert.Equal("2 min ago", ClusterUnitsPanel.Age(TimeSpan.FromSeconds(150)));
        Assert.Equal("3 h ago", ClusterUnitsPanel.Age(TimeSpan.FromHours(3.5)));
        Assert.Equal("2 d ago", ClusterUnitsPanel.Age(TimeSpan.FromDays(2.2)));
    }

    private static IRenderedComponent<ClusterUnitsPanel> Units(BunitContext context, OfflineGatewayFixture fixture, UnitCounts? counts = null, long? unit = null) =>
        context.Render<ClusterUnitsPanel>(p => p.Add(c => c.UniqueName, fixture.Cluster.UniqueName).Add(c => c.Counts, counts).Add(c => c.Unit, unit)
            .Add(c => c.CanManage, true).Add(c => c.CanMaintain, true));

    private static BunitContext Context(OfflineGatewayFixture fixture)
    {
        var context = new OperationsBrowserContext();
        var auth = context.AddAuthorization(); auth.SetAuthorized("operator"); auth.SetRoles(QuasarRoles.Admin);
        auth.SetPolicies([QuasarPolicyNames.ClusterQuery, QuasarPolicyNames.ClusterMaintenance, QuasarPolicyNames.ClusterManage]);
        context.Services.AddSingleton(fixture.Catalog);
        context.Services.AddSingleton(fixture.Gateway);
        context.Services.AddSingleton(fixture.Commands);
        context.Services.AddSingleton(fixture.Store);
        return context;
    }
}
