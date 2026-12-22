using Quasar.Client.Ui;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Host.Contract.V1;
using Quasar.Models;
using Quasar.Client.Clusters;
using Quasar.Client.Components;
using System.Net;
using System.Net.Http.Json;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;
using Quasar.Components.Pages;
using Quasar.Components.Shared;
using Quasar.Services;
using Quasar.Services.Auth;
using Quasar.Services.Updates;
using Xunit;

namespace Quasar.Tests;

public sealed class ClusterDetailPageTests
{
    // Real Blazor updates same-page fragments in the browser without a server navigation event.
    private sealed class FragmentNavigation : NavigationManager
    {
        internal FragmentNavigation() => Initialize("http://localhost/", "http://localhost/");
        protected override void NavigateToCore(string uri, NavigationOptions options) => Uri = ToAbsoluteUri(uri).AbsoluteUri;
        internal void BrowserNavigate(string uri) { Uri = ToAbsoluteUri(uri).AbsoluteUri; NotifyLocationChanged(false); }
    }

    private sealed class Gateway : HttpMessageHandler
    {
        internal bool Available;
        internal Dictionary<string, string> Features = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var online = Available && request.RequestUri!.AbsolutePath == "/admin/v1/capabilities";
            var response = new HttpResponseMessage(online ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable)
            {
                Content = online ? JsonContent.Create(new Admin.AdminEnvelope<Admin.AdminCapabilities>(1, DateTimeOffset.UtcNow,
                    new("gateway", Admin.AdminScope.Query, [], Features))) :
                    JsonContent.Create(new Admin.AdminErrorEnvelope(1, DateTimeOffset.UtcNow, new("not_ready","Fixture unavailable"))),
            };
            response.Headers.Add("X-Cluster-Gateway-Protocol", "1");
            return Task.FromResult(response);
        }
    }

    // A typed replacement supports the page's component reference without running command polling.
    public sealed class AdminStub : ClusterAdminPanel
    {
        public override Task SetParametersAsync(ParameterView parameters)
        {
            parameters.SetParameterProperties(this);
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData("", "Overview")]
    [InlineData("#cluster-nodes", "Nodes")]
    [InlineData("#cluster-partitions", "Partitions")]
    [InlineData("#cluster-events", "Events")]
    [InlineData("#cluster-content", "Maintenance")]
    [InlineData("#cluster-configuration", "Maintenance")]
    [InlineData("#cluster-settings", "Settings")]
    public async Task ViewsHonorBookmarksAndKeepOverviewAndControlsMounted(string fragment, string initialView)
    {
        string root = Path.Combine(Path.GetTempPath(), "cluster-views-" + Guid.NewGuid().ToString("N"));
        try
        {
            var handler = new Gateway();
            using var http = new HttpClient(handler);
            var (context, catalog, navigation) = await SetupAsync(root, http);
            await using var _ = context;
            navigation.NavigateTo("/clusters/test" + fragment);
            var page = context.Render<ClusterDetail>(p => p.Add(c => c.UniqueName, "test"));
            Assert.Equal(initialView is "Maintenance" or "Settings" ? initialView : "Overview", page.Find("nav button[aria-pressed=true]").TextContent);
            Assert.All(page.FindAll("nav button"), button => Assert.Equal(
                button.TextContent is "Nodes" or "Partitions" or "Events", button.HasAttribute("disabled")));
            Assert.Empty(page.FindComponents<Bunit.TestDoubles.Stub<ClusterPartitionsPanel>>());
            Assert.All(page.FindAll("nav button"), button => Assert.Single(page.FindAll("#" + button.GetAttribute("aria-controls"))));
            var admin = page.FindComponent<AdminStub>();
            if (fragment == "")
            {
                var deployed = catalog.GetCluster("test")!;
                var now = DateTimeOffset.UtcNow;
                var update = new ClusterUpdate(Guid.NewGuid(), new("revision", "new", []), deployed.ActiveDeployment!, false,
                    ClusterUpdatePhase.Starting, now, now, GoalBefore: DedicatedServerGoalState.On);
                var starting = await catalog.RecordUpdateAsync(deployed, update, default, DedicatedServerGoalState.On);
                await page.InvokeAsync(() => admin.Instance.Changed.InvokeAsync());
                Assert.Contains("Cluster update · Starting", page.Find("#cluster-gateway-connection").TextContent);
                Assert.False(admin.Instance.GatewayAvailable);
                await catalog.RecordUpdateAsync(starting, update with { Phase = ClusterUpdatePhase.Complete }, default);
                handler.Available = true;
                await page.WaitForAssertionAsync(() => Assert.True(admin.Instance.GatewayAvailable), TimeSpan.FromSeconds(10));
                Assert.Empty(page.FindAll("#cluster-gateway-connection"));
                handler.Available = false;
                await page.WaitForAssertionAsync(() => Assert.False(admin.Instance.GatewayAvailable), TimeSpan.FromSeconds(10));
            }
            var overview = page.FindComponent<Bunit.TestDoubles.Stub<ClusterDetailPanel>>();
            async Task Availability(bool online) { handler.Available = online; await admin.Instance.Changed.InvokeAsync(); }
            await page.InvokeAsync(() => Availability(true));
            Assert.Equal(initialView, page.Find("nav button[aria-pressed=true]").TextContent);
            Assert.All(page.FindAll("nav button"), button => Assert.False(button.HasAttribute("disabled")));
            page.FindAll("nav button").Single(b => b.TextContent == "Partitions").Click();
            Assert.EndsWith("#cluster-partitions", navigation.Uri);
            Assert.False(page.Find("#cluster-partitions").HasAttribute("hidden"));
            var partitions = page.FindComponent<Bunit.TestDoubles.Stub<ClusterPartitionsPanel>>();
            page.FindAll("nav button").Single(b => b.TextContent == "Settings").Click();
            Assert.EndsWith("#cluster-settings", navigation.Uri);
            Assert.False(admin.Instance.Compact);
            page.FindAll("nav button").Single(b => b.TextContent == "Nodes").Click();
            Assert.False(page.Find("#cluster-nodes").HasAttribute("hidden"));
            var fleet = page.FindComponents<Bunit.TestDoubles.Stub<ClusterFleetPanel>>().Single(panel => !panel.Instance.Parameters.Get(p => p.ShowEvents));
            page.FindAll("nav button").Single(b => b.TextContent == "Overview").Click();
            Assert.Same(admin.Instance, page.FindComponent<AdminStub>().Instance);
            Assert.Same(overview.Instance, page.FindComponent<Bunit.TestDoubles.Stub<ClusterDetailPanel>>().Instance);
            Assert.Same(partitions.Instance, page.FindComponent<Bunit.TestDoubles.Stub<ClusterPartitionsPanel>>().Instance);
            Assert.True(page.Find("#cluster-partitions").HasAttribute("hidden"));
            Assert.Contains(page.FindComponents<Bunit.TestDoubles.Stub<ClusterFleetPanel>>(), panel => ReferenceEquals(fleet.Instance, panel.Instance));
            Assert.True(page.Find("#cluster-nodes").HasAttribute("hidden"));
            Assert.True(admin.Instance.Compact);

            page.FindAll("nav button").Single(b => b.TextContent == "Events").Click();
            Assert.False(page.Find("#cluster-events").HasAttribute("hidden"));
            Assert.Contains(page.FindComponents<Bunit.TestDoubles.Stub<ClusterFleetPanel>>(), panel => panel.Instance.Parameters.Get(p => p.ShowEvents));

            // Maintenance stays reachable during an outage; live-only views retain their bookmark.
            page.FindAll("nav button").Single(b => b.TextContent == "Maintenance").Click();
            var maintenance = page.FindComponent<Bunit.TestDoubles.Stub<ClusterDeploymentPanel>>();
            await page.InvokeAsync(() => Availability(false));
            Assert.Equal("Maintenance", page.Find("nav button[aria-pressed=true]").TextContent);
            Assert.False(admin.Instance.GatewayAvailable);
            Assert.All(page.FindAll("nav button"), button => Assert.Equal(
                button.TextContent is "Nodes" or "Partitions" or "Events", button.HasAttribute("disabled")));
            Assert.Contains(fragment == "" ? "unavailable" : "The cluster is stopped", page.Find("#cluster-gateway-connection").TextContent);
            Assert.False(page.Find("#cluster-configuration").HasAttribute("hidden"));
            await page.InvokeAsync(() => Availability(true));
            Assert.Equal("Maintenance", page.Find("nav button[aria-pressed=true]").TextContent);
            Assert.Same(admin.Instance, page.FindComponent<AdminStub>().Instance);
            Assert.Same(maintenance.Instance, page.FindComponent<Bunit.TestDoubles.Stub<ClusterDeploymentPanel>>().Instance);
            page.FindAll("nav button").Single(b => b.TextContent == "Nodes").Click();
            await page.InvokeAsync(() => Availability(false));
            Assert.Equal("Overview", page.Find("nav button[aria-pressed=true]").TextContent);
            await page.InvokeAsync(() => Availability(true));
            Assert.Equal("Nodes", page.Find("nav button[aria-pressed=true]").TextContent);
            page.FindAll("nav button").Single(b => b.TextContent == "Partitions").Click();
            await page.InvokeAsync(() => Availability(false));
            Assert.Equal("Overview", page.Find("nav button[aria-pressed=true]").TextContent);
            await page.InvokeAsync(() => Availability(true));
            Assert.Equal("Partitions", page.Find("nav button[aria-pressed=true]").TextContent);
            Assert.Same(partitions.Instance, page.FindComponent<Bunit.TestDoubles.Stub<ClusterPartitionsPanel>>().Instance);
            await page.InvokeAsync(() => navigation.BrowserNavigate("/clusters/test#cluster-nodes"));
            Assert.Equal("Nodes", page.Find("nav button[aria-pressed=true]").TextContent);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static async Task<(OperationsBrowserContext, ClusterCatalog, FragmentNavigation)> SetupAsync(string root, HttpClient http)
    {
        var context = new OperationsBrowserContext();
        context.Services.AddQuasarUi();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var auth = context.AddAuthorization();
        auth.SetAuthorized("operator");
        auth.SetPolicies("ClusterManage", "ClusterQuery");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["Quasar:ClusterCatalogPath"] = root }).Build();
        var catalog = new ClusterCatalog(NullLogger<ClusterCatalog>.Instance, config);
        var created = await catalog.CreateAsync(new("test", "Test cluster", "http://registry.test", ""), default);
        string bundleHash = new('a', 64);
        var gateway = new GatewaySpec("test", GatewayGoal.Off, "/bundle", bundleHash, "revision", [27032], "/run");
        var attachment = new HostAttachmentSpec("test", "http://registry.test", "");
        var host = new ClusterHostRevision("host", "http://host.test", "TEST_HOST_TOKEN", new("test", "revision", bundleHash, attachment, gateway));
        await catalog.RecordActiveDeploymentAsync(created, new("revision", [host], DateTimeOffset.UtcNow), default);
        context.Services.AddSingleton(catalog);
        context.Services.AddSingleton(new QuasarRoleMapper(new(), null!));
        context.Services.AddSingleton(new QuasarConfigProfileCatalog(NullLogger<QuasarConfigProfileCatalog>.Instance));
        context.Services.AddSingleton(new ClusterOperationStore(Path.Combine(root, "operations")));
        context.Services.AddSingleton(new ClusterHostClient(http));
        context.Services.AddSingleton(new ClusterHostCatalog(null!, Path.Combine(root,"hosts")));
        context.Services.AddSingleton(new ClusterReconciler(null!,null!,null!,null!,NullLogger<ClusterReconciler>.Instance));
        context.Services.AddSingleton(new QuasarWorldTemplateCatalog(NullLogger<QuasarWorldTemplateCatalog>.Instance));
        context.Services.AddSingleton(new ClusterGatewayClient(http));
        context.Services.AddSingleton(new ClusterCommandService(null!, null!, null!, null!));
        context.Services.AddSingleton(new ClusterUpdatePreparationService(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!));
        context.Services.AddSingleton(new ClusterReleaseMonitor(catalog, null!, new(), NullLogger<ClusterReleaseMonitor>.Instance));
        context.Services.AddSingleton(new ClusterSetupService(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!));
        context.ComponentFactories.AddStub<BrowserClusterNotice>();
        context.ComponentFactories.AddStub<ClusterConsoleButton>();
        context.ComponentFactories.AddStub<ClusterDeleteButton>();
        context.ComponentFactories.Add<ClusterAdminPanel, AdminStub>();
        context.ComponentFactories.AddStub<ClusterDetailPanel>();
        context.ComponentFactories.AddStub<ClusterFleetPanel>();
        context.ComponentFactories.AddStub<ClusterPartitionsPanel>();
        context.ComponentFactories.AddStub<ClusterContentPanel>();
        context.ComponentFactories.AddStub<ClusterDeploymentPanel>();
        var navigation = new FragmentNavigation();
        context.Services.AddSingleton<NavigationManager>(navigation);
        return (context, catalog, navigation);
    }

    [Fact]
    public async Task UnitsViewAppearsOnlyForAUnitsGatewayAndOpensALinkedUnit()
    {
        string root = Path.Combine(Path.GetTempPath(), "cluster-units-view-" + Guid.NewGuid().ToString("N"));
        try
        {
            var handler = new Gateway { Available = true };
            using var http = new HttpClient(handler);
            var (context, _, navigation) = await SetupAsync(root, http);
            await using var __ = context;
            context.ComponentFactories.AddStub<ClusterUnitsPanel>();
            navigation.NavigateTo("/clusters/test?unit=1001#cluster-units");
            var page = context.Render<ClusterDetail>(p => p.Add(c => c.UniqueName, "test"));
            page.WaitForAssertion(() => Assert.False(page.FindAll("nav button").Single(b => b.TextContent == "Nodes").HasAttribute("disabled")));
            Assert.DoesNotContain(page.FindAll("nav button"), b => b.TextContent == "Units");
            Assert.Empty(page.FindAll("#cluster-units"));
            Assert.Equal("Overview", page.Find("nav button[aria-pressed=true]").TextContent);

            handler.Features["units"] = "v1";
            await page.InvokeAsync(() => page.FindComponent<AdminStub>().Instance.Changed.InvokeAsync());
            page.WaitForAssertion(() => Assert.Equal("Units", page.Find("nav button[aria-pressed=true]").TextContent));
            Assert.False(page.Find("#cluster-units").HasAttribute("hidden"));
            var units = page.FindComponent<Bunit.TestDoubles.Stub<ClusterUnitsPanel>>();
            Assert.Equal(1001, units.Instance.Parameters.Get(p => p.Unit));
            page.FindAll("nav button").Single(b => b.TextContent == "Partitions").Click();
            Assert.True(page.Find("#cluster-units").HasAttribute("hidden"));
            Assert.Null(page.FindComponent<Bunit.TestDoubles.Stub<ClusterUnitsPanel>>().Instance.Parameters.Get(p => p.Unit));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task UnitsPanelSurvivesAMissedPollAndLeavesOnlyWhenTheGatewaySaysSo()
    {
        string root = Path.Combine(Path.GetTempPath(), "cluster-units-sticky-" + Guid.NewGuid().ToString("N"));
        try
        {
            var handler = new Gateway { Available = true, Features = { ["units"] = "v1" } };
            using var http = new HttpClient(handler);
            var (context, _, navigation) = await SetupAsync(root, http);
            await using var __ = context;
            context.ComponentFactories.AddStub<ClusterUnitsPanel>();
            navigation.NavigateTo("/clusters/test#cluster-units");
            var page = context.Render<ClusterDetail>(p => p.Add(c => c.UniqueName, "test"));
            page.WaitForAssertion(() => Assert.Equal("Units", page.Find("nav button[aria-pressed=true]").TextContent));
            var mounted = page.FindComponent<Bunit.TestDoubles.Stub<ClusterUnitsPanel>>().Instance;
            Task PollAsync() => page.InvokeAsync(() => page.FindComponent<AdminStub>().Instance.Changed.InvokeAsync());

            // A Gateway that does not answer one poll keeps the panel mounted, so its filters and selection stay.
            handler.Available = false;
            await PollAsync();
            page.WaitForAssertion(() => Assert.NotEqual("Units", page.Find("nav button[aria-pressed=true]").TextContent));
            Assert.Same(mounted, page.FindComponent<Bunit.TestDoubles.Stub<ClusterUnitsPanel>>().Instance);
            Assert.Contains(page.FindAll("nav button"), b => b.TextContent == "Units");

            handler.Available = true;
            await PollAsync();
            page.WaitForAssertion(() => Assert.Equal("Units", page.Find("nav button[aria-pressed=true]").TextContent));
            Assert.Same(mounted, page.FindComponent<Bunit.TestDoubles.Stub<ClusterUnitsPanel>>().Instance);

            // A cluster rolled back to a package without units answers the poll without the feature: the view goes.
            handler.Features.Remove("units");
            await PollAsync();
            page.WaitForAssertion(() => Assert.Empty(page.FindAll("#cluster-units")));
            Assert.DoesNotContain(page.FindAll("nav button"), b => b.TextContent == "Units");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
