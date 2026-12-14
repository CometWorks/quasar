using Quasar.Client.Ui;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Quasar.Client.Clusters;
using Quasar.Services;
using Quasar.Services.Auth;
using Xunit;

namespace Quasar.Tests;

public sealed class ClusterContentPanelTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ContentReviewShowsObservationsAndRestrictsManualChecks(bool manage)
    {
        using var fixture = new ClusterContentMonitorTests.Fixture();
        using var monitor = fixture.Create();
        fixture.Cluster.GatewayUrl = "http://gateway.test";
        using var cluster = new BrowserClusterFixture(fixture.Cluster);
        await monitor.CheckCoreAsync(default);
        await using var context = new OperationsBrowserContext();
        context.Services.AddQuasarUi();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var auth = context.AddAuthorization();
        auth.SetAuthorized("viewer");
        auth.SetPolicies(manage ? [QuasarPolicyNames.ClusterQuery, QuasarPolicyNames.ClusterManage] : [QuasarPolicyNames.ClusterQuery]);
        context.Services.AddSingleton(monitor);
        context.Services.AddSingleton(cluster.Catalog);
        var panel = context.Render<ClusterContentPanel>(p => p.Add(c => c.UniqueName, fixture.Cluster.UniqueName).Add(c => c.CanManage, manage));
        Assert.False(IsOpen(panel));
        await SetOpenAsync(panel, true);
        Assert.True(IsOpen(panel));
        Assert.DoesNotContain("until cluster and Magnetar support", panel.Markup);
        Assert.Equal(manage, panel.FindAll("button").Any(b => b.TextContent.Contains("Check content updates")));
        await SetOpenAsync(panel, false);
        Assert.Equal(manage, panel.FindAll("button").Any(b => b.TextContent.Contains("Queue mod and plugin updates")));
        fixture.Timestamp++;
        await monitor.CheckCoreAsync(default);
        await panel.WaitForAssertionAsync(() => Assert.Contains("Changed since first check", panel.Markup), TimeSpan.FromSeconds(15));
        Assert.True(IsOpen(panel));
        await SetOpenAsync(panel, false);
        await monitor.CheckCoreAsync(default);
        await panel.InvokeAsync(() => Assert.False(IsOpen(panel)));
        Assert.Contains("https://steamcommunity.com/sharedfiles/filedetails/changelog/123456", panel.Markup);
        var reopened = context.Render<ClusterContentPanel>(p => p.Add(c => c.UniqueName, fixture.Cluster.UniqueName).Add(c => c.CanManage, manage));
        Assert.True(IsOpen(reopened));
        fixture.Timestamp--;
        await monitor.CheckCoreAsync(default);
        await reopened.WaitForAssertionAsync(() => Assert.False(IsOpen(reopened)), TimeSpan.FromSeconds(15));
    }

    private static bool IsOpen(IRenderedComponent<ClusterContentPanel> panel) =>
        panel.Find("details.quasar-disclosure").HasAttribute("open");

    private static async Task SetOpenAsync(IRenderedComponent<ClusterContentPanel> panel, bool open)
    {
        if (IsOpen(panel) != open)
            await panel.Find(".quasar-disclosure-summary").TriggerEventAsync("onquasardisclosuretoggle", EventArgs.Empty);
    }
}
