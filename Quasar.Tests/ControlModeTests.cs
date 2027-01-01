using System.Reflection;
using System.Security.Claims;
using Bunit;
using Bunit.TestDoubles;
using Magnetar.Protocol.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Quasar.Client;
using Quasar.Client.Components;
using Quasar.Client.Fleet;
using Quasar.Client.Ui;
using Quasar.Components.Layout;
using Quasar.Components.Pages;
using Quasar.Components.Shared;
using Quasar.Models;
using Quasar.Services;
using Quasar.Services.Auth;
using Quasar.Services.Plugins;
using Xunit;

namespace Quasar.Tests;

[Collection("Exact server creation")]
public sealed partial class ControlModeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "control-mode-" + Guid.NewGuid().ToString("N"));
    private readonly FieldInfo _cache = typeof(MagnetarPaths).GetField("_cachedQuasarDirectory", BindingFlags.NonPublic | BindingFlags.Static)!;
    private readonly object? _previous;
    private string ModePath => Path.Combine(_root, "control-mode.json");

    public ControlModeTests()
    {
        _previous = _cache.GetValue(null);
        _cache.SetValue(null, _root);
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public async Task FreshInstallAsksForTheModeBeforeSetupAndPicksUpTheFirstServer()
    {
        await using var context = Context();
        var dialogs = context.Render<QuasarDialogHost>();
        var page = context.Render<Home>();
        await page.WaitForAssertionAsync(() => Assert.Contains("How will you use Quasar?", page.Markup));
        Assert.DoesNotContain("Set up first server", dialogs.Markup);
        await page.FindAll("button").Single(button => button.TextContent.Trim() == "Use Simple mode").ClickAsync(new());
        Assert.True(context.Services.GetRequiredService<ControlModeService>().IsSimple);

        Assert.Null((await Read(context)).Problem);
        await AddServer(context, "first", "own");
        var view = await Read(context);
        Assert.Equal("first", view.Target?.Id);
        // A second one, for example the cluster a conversion creates, is never picked silently.
        await AddCluster(context, "second", "other");
        view = await Read(context);
        Assert.Null(view.Target);
        Assert.NotNull(view.Problem);
    }

    [Fact]
    public async Task ExistingInstallStaysAdvancedAndAViewerCannotSwitch()
    {
        await using var context = Context();
        await AddServer(context, "first", "own");
        Assert.Equal(ControlModes.Advanced, (await Read(context)).Mode);
        context.Services.GetRequiredService<BunitAuthorizationContext>().SetPolicies(QuasarPolicyNames.CanView);
        Assert.False((await Read(context)).CanSwitch);
        await Assert.ThrowsAsync<JSException>(() => Switch(context, ControlModes.Simple, ControlModes.Server, "first"));
        Assert.False(File.Exists(ModePath));
    }

    [Fact]
    public async Task SwitchingSeparatesASharedServerProfileAndChangesNothingElse()
    {
        await using var context = Context();
        var servers = context.Services.GetRequiredService<DedicatedServerCatalog>();
        var profiles = context.Services.GetRequiredService<QuasarConfigProfileCatalog>();
        await profiles.UpsertAsync(new() { ConfigProfileId = "shared", Name = "Shared", Mods = [new() { WorkshopId = 42, DisplayName = "Mod" }] });
        await AddServer(context, "one", "shared", 27016);
        await AddServer(context, "two", "shared", 27017);
        var before = servers.GetServer("one")!;

        Assert.True((await Switch(context, ControlModes.Simple, ControlModes.Server, "one")).ProfileCopied);
        var after = servers.GetServer("one")!;
        Assert.NotEqual("shared", after.ConfigProfileId);
        Assert.Equal("shared", servers.GetServer("two")!.ConfigProfileId);
        Assert.Equal(42, profiles.GetProfile(after.ConfigProfileId)!.Mods.Single().WorkshopId);
        Assert.Equal((before.GoalState, before.ServerPort, before.WorldSaveName, before.DisplayName),
            (after.GoalState, after.ServerPort, after.WorldSaveName, after.DisplayName));

        // A round trip keeps the target and copies nothing again.
        await Switch(context, ControlModes.Advanced);
        Assert.False((await Switch(context, ControlModes.Simple, ControlModes.Server, "one")).ProfileCopied);
        Assert.Equal(2, profiles.GetProfiles().Count);
    }

    [Fact]
    public async Task AClusterCanBeManagedButItsSharedProfileIsNotReassigned()
    {
        await using var context = Context();
        await AddCluster(context, "alpha", "shared");
        await AddCluster(context, "beta", "shared");
        await AddCluster(context, "gamma", "own");
        await AddServer(context, "source", "server");
        await Assert.ThrowsAsync<JSException>(() => Switch(context, ControlModes.Simple, ControlModes.Cluster, "alpha"));
        Assert.False(File.Exists(ModePath));

        await Switch(context, ControlModes.Simple, ControlModes.Cluster, "gamma");
        var view = await Read(context);
        Assert.True(view.Target!.IsCluster);
        Assert.Equal("own", view.Target.ProfileId);

        var page = context.Render<Home>();
        await page.WaitForAssertionAsync(() => Assert.Equal("gamma", page.Find("h1").TextContent));
        Assert.Contains("3 other servers or clusters are not shown here", page.Markup);
        Assert.DoesNotContain("New server", page.Markup);
        var shown = page.FindComponent<Bunit.TestDoubles.Stub<FleetWorkspace>>().Instance.Parameters.Get(workspace => workspace.Dashboard);
        Assert.Equal("gamma", Assert.Single(shown!.Rows).UniqueName);
        Assert.True(shown.Rows[0].IsCluster);
    }

    [Theory]
    [InlineData(ControlModes.Simple, false)]
    [InlineData(ControlModes.Advanced, true)]
    public async Task AnUnfinishedSetupDialogDoesNotCoverTheSimpleServer(string mode, bool reopens)
    {
        await using var context = Context();
        await AddServer(context, "own", "a");
        await context.Services.GetRequiredService<ControlModeService>().SaveAsync(new(mode));
        context.JSInterop.Setup<string?>("quasarConfigs.getLocalStorage", "quasar.dashboard.firstSetup").SetResult("{\"flow\":2}");
        var page = context.Render<Home>();
        bool Called(string name) => context.JSInterop.Invocations.Any(call =>
            call.Identifier == name && Equals(call.Arguments[0], "quasar.dashboard.firstSetup"));
        await page.WaitForAssertionAsync(() => Assert.True(Called("quasarConfigs.getLocalStorage")));
        await page.InvokeAsync(() => { });
        // Opening the dialog saves its flow first.
        Assert.Equal(reopens, Called("quasarConfigs.setLocalStorage"));
    }

    [Fact]
    public async Task AServerAndAClusterWithTheSameIdAreDifferentTargets()
    {
        await using var context = Context();
        await AddServer(context, "same", "a");
        await AddCluster(context, "same", "b");
        await Switch(context, ControlModes.Simple, ControlModes.Server, "same");
        var page = context.Render<Home>();
        await page.WaitForAssertionAsync(() => Assert.Contains("1 other server or cluster is not shown here", page.Markup));
        var shown = page.FindComponent<Bunit.TestDoubles.Stub<FleetWorkspace>>().Instance.Parameters.Get(workspace => workspace.Dashboard);
        Assert.False(Assert.Single(shown!.Rows).IsCluster);
    }

    [Fact]
    public async Task ClusterScopedCallersNeverSeeOtherClusterNames()
    {
        await using var context = Context();
        await AddCluster(context, "allowed", "shared");
        await AddCluster(context, "private", "shared");
        await context.Services.GetRequiredService<ControlModeService>().SaveAsync(new(ControlModes.Simple, ControlModes.Cluster, "private"));
        context.Services.GetRequiredService<BunitAuthorizationContext>().SetClaims(
            new Claim(QuasarClaimTypes.Provider, QuasarAuthSchemes.ServicePrincipal), new Claim(QuasarClaimTypes.Cluster, "allowed"));
        var view = await Read(context);
        Assert.Null(view.Target);
        Assert.Contains("do not have access", view.Problem);
        Assert.Equal("another cluster", Assert.Single(Assert.Single(view.Choices).SharedWith));
    }

    [Fact]
    public async Task SimpleModeShowsItsOwnServersActivityHoweverBusyTheOthersAre()
    {
        await using var context = Context();
        string[] ids = ["mine", .. Enumerable.Range(0, 6).Select(i => $"other-{i}")];
        for (var i = 0; i < ids.Length; i++) await AddServer(context, ids[i], "profile-" + i, 27016 + i);
        var servers = context.Services.GetRequiredService<DedicatedServerCatalog>();
        var mine = servers.GetServer("mine")!;
        mine.DisplayName = "My server"; // Activity names a server by its ID.
        await servers.UpsertAsync(mine);
        foreach (var id in ids) SetRunning(context, id); // The other six started later.
        Task<FleetDashboard> Overview() => context.Services.GetRequiredService<DashboardSdk>().RequestAsync<FleetDashboard>("fleet.overview");

        Assert.DoesNotContain((await Overview()).Activity, activity => activity.DisplayName == "mine");
        await Switch(context, ControlModes.Simple, ControlModes.Server, "mine");
        Assert.Equal("Server started", Assert.Single((await Overview()).ForMode().Activity).Message);
    }

    [Theory]
    [InlineData("Use Simple mode", ControlModes.Simple)]
    [InlineData("Keep Advanced mode", ControlModes.Advanced)]
    public async Task TheOnlyServerIsOfferedSimpleModeOnce(string answer, string mode)
    {
        await using var context = Context();
        await AddServer(context, "only", "a");
        var dialogs = context.Render<QuasarDialogHost>();
        context.Render<Home>();
        await dialogs.WaitForAssertionAsync(() => Assert.Contains("You only have one server to manage, only.", dialogs.Markup));
        await dialogs.FindAll("button").Single(button => button.TextContent.Trim() == answer).ClickAsync(new());
        var settings = context.Services.GetRequiredService<ControlModeService>();
        await dialogs.WaitForAssertionAsync(() => Assert.Equal(mode, settings.Settings?.Mode));
        var view = await Read(context);
        Assert.False(view.Offer);
        Assert.Equal(mode == ControlModes.Simple ? "only" : null, view.Target?.Id);
    }

    [Fact]
    public async Task ClosingTheOfferChangesNothingAndIsRememberedInTheBrowser()
    {
        await using var context = Context();
        await AddServer(context, "only", "a");
        var dialogs = context.Render<QuasarDialogHost>();
        context.Render<Home>();
        await dialogs.WaitForAssertionAsync(() => Assert.Contains("Switch to Simple mode?", dialogs.Markup));
        await dialogs.Find(".quasar-dialog-close").ClickAsync(new());
        await dialogs.WaitForAssertionAsync(() => Assert.Contains(context.JSInterop.Invocations, call =>
            call.Identifier == "quasarConfigs.setLocalStorage" && Equals(call.Arguments[0], "quasar.dashboard.simpleOffer")));
        Assert.Null(context.Services.GetRequiredService<ControlModeService>().Settings);
    }

    [Fact]
    public async Task SimpleModeIsOfferedOnlyForOneServerAndOnlyToThoseWhoMaySwitch()
    {
        await using var context = Context();
        Assert.False((await Read(context)).Offer); // No server yet: setup asks instead.
        await AddServer(context, "only", "a");
        Assert.True((await Read(context)).Offer);
        var auth = context.Services.GetRequiredService<BunitAuthorizationContext>();
        auth.SetPolicies(QuasarPolicyNames.CanView, QuasarPolicyNames.ClusterQuery);
        Assert.False((await Read(context)).Offer);
        auth.SetPolicies(QuasarPolicyNames.CanView, QuasarPolicyNames.CanEditServers, QuasarPolicyNames.CanEditConfigs);
        await AddCluster(context, "hidden", "b"); // The caller may not see it, but it exists.
        Assert.False((await Read(context)).Offer);
    }

    [Fact]
    public async Task SimpleModeShowsOnlyItsOwnLogs()
    {
        await using var context = Context();
        context.Services.AddSingleton(new Quasar.Services.PluginSdk.PluginLogStream());
        context.Services.AddSingleton<ViewerTimeZone>();
        foreach (var (id, port) in new[] { ("mine", 27016), ("other", 27017) })
        {
            await AddServer(context, id, id, port);
            var folder = DedicatedServerPathResolver.Resolve(context.Services.GetRequiredService<DedicatedServerCatalog>().GetServer(id)!).DedicatedServerAppDataPath;
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(Path.Combine(folder, "SpaceEngineersDedicated_1.log"), $"2026-12-30 10:00:00.000 - Thread:   1 ->  line of {id}\n");
        }
        await Switch(context, ControlModes.Simple, ControlModes.Server, "mine");
        var page = context.Render<Logs>();
        await page.WaitForAssertionAsync(() => Assert.Contains("line of mine", page.Markup));
        Assert.DoesNotContain("line of other", page.Markup);
        Assert.DoesNotContain("Server or cluster", page.Markup);

        await context.Services.GetRequiredService<ControlModeService>().SaveAsync(new(ControlModes.Advanced));
        page = context.Render<Logs>();
        await page.WaitForAssertionAsync(() => Assert.Contains("line of other", page.Markup));
    }

    [Fact]
    public async Task TheTargetFollowsARenameAndADeletedOneAsksAgain()
    {
        await using var context = Context();
        await AddServer(context, "old", "a");
        await AddServer(context, "other", "b", 27017);
        await Switch(context, ControlModes.Simple, ControlModes.Server, "old");
        var modes = context.Services.GetRequiredService<ControlModeService>();
        await modes.RenameServerAsync("other", "ignored");
        Assert.Equal("old", modes.Settings!.TargetId);
        await modes.RenameServerAsync("OLD", "other");
        Assert.Equal("other", (await Read(context)).Target!.Id);

        await context.Services.GetRequiredService<DedicatedServerCatalog>().DeleteAsync("other");
        var view = await Read(context);
        Assert.Equal(ControlModes.Simple, view.Mode);
        Assert.Null(view.Target);
        Assert.Contains("no longer exists", view.Problem);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"mode\":\"other\"}")]
    public void AnUnreadableChoiceFallsBackToAdvanced(string content)
    {
        File.WriteAllText(ModePath, content);
        using var modes = new ControlModeService(NullLogger<ControlModeService>.Instance);
        Assert.Null(modes.Settings);
        Assert.False(modes.IsSimple);
    }

    [Fact]
    public async Task SimpleNavigationHidesFleetPagesAndKeepsAWayBack()
    {
        await using var context = Context();
        context.Services.AddSingleton(QuasarUiPluginCatalog.Create(new ConfigurationBuilder().Build(),
            new HostingEnvironment { ContentRootPath = _root }, loadPluginAssemblies: false));
        await context.Services.GetRequiredService<ControlModeService>().SaveAsync(new(ControlModes.Simple));
        var links = context.Render<NavMenu>().FindAll("a").Select(link => link.GetAttribute("href")).ToArray();
        Assert.Contains("server-settings", links);
        Assert.Contains("logs", links);
        Assert.Contains("settings/mode", links);
        foreach (var hidden in new[] { "configs", "world-templates", "hosts" }) Assert.DoesNotContain(hidden, links);
    }

    private static Task<ControlModeView> Read(BunitContext context) =>
        context.Services.GetRequiredService<DashboardSdk>().RequestAsync<ControlModeView>("control-mode.read");
    private static Task<ControlModeSaved> Switch(BunitContext context, string mode, string? kind = null, string? id = null) =>
        context.Services.GetRequiredService<DashboardSdk>().RequestAsync<ControlModeSaved>("control-mode.save", new ControlModeChange(mode, kind, id));
    private static Task AddServer(BunitContext context, string id, string profile, int port = 27016) =>
        context.Services.GetRequiredService<DedicatedServerCatalog>().UpsertAsync(new()
        { UniqueName = id, DisplayName = id, ServerPort = port, WorldSaveName = "World", ConfigProfileId = profile });
    private static async Task AddCluster(BunitContext context, string id, string profile)
    {
        var clusters = context.Services.GetRequiredService<ClusterCatalog>();
        var cluster = await clusters.CreateAsync(new(id, id, "http://gateway.test", ""), default);
        await clusters.RecordConversionProfileAsync(cluster, profile, default);
    }

    private OperationsBrowserContext Context()
    {
        var context = new OperationsBrowserContext();
        context.Services.AddQuasarUi();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var auth = context.AddAuthorization();
        context.Services.AddSingleton(auth);
        auth.SetAuthorized("admin");
        auth.SetClaims(new Claim(ClaimTypes.NameIdentifier, "admin"));
        auth.SetPolicies(QuasarPolicyNames.CanView, QuasarPolicyNames.CanEditServers, QuasarPolicyNames.CanEditConfigs,
            QuasarPolicyNames.CanControlServers, QuasarPolicyNames.ClusterQuery, QuasarPolicyNames.ClusterManage);
        var maintenance = new Quasar.Services.Backup.ServerRestoreCoordinator();
        var servers = new DedicatedServerCatalog(NullLogger<DedicatedServerCatalog>.Instance, maintenance);
        var registry = new AgentRegistry(null!, null!, null!, null!);
        var resolver = new ManagedDedicatedServerRuntimeResolver(NullLogger<ManagedDedicatedServerRuntimeResolver>.Instance, null!, new(), null!, null!);
        var warmup = new ManagedRuntimeWarmupService(resolver, NullLogger<ManagedRuntimeWarmupService>.Instance);
        context.Services.AddSingleton(servers);
        context.Services.AddSingleton(new QuasarWorldTemplateCatalog(NullLogger<QuasarWorldTemplateCatalog>.Instance));
        context.Services.AddSingleton(new QuasarConfigProfileCatalog(NullLogger<QuasarConfigProfileCatalog>.Instance));
        context.Services.AddSingleton(registry);
        context.Services.AddSingleton(warmup);
        context.Services.AddSingleton(new DedicatedServerSupervisor(servers, registry, null!, resolver, warmup, new(), maintenance, NullLogger<DedicatedServerSupervisor>.Instance));
        context.Services.AddSingleton(new ClusterCatalog(NullLogger<ClusterCatalog>.Instance, new ConfigurationBuilder().Build()));
        context.Services.AddSingleton(new ClusterOperationStore(Path.Combine(_root, "operations")));
        context.Services.AddSingleton(new ClusterPlayerService(null!, null!, null!, NullLogger<ClusterPlayerService>.Instance));
        context.Services.AddSingleton(new DataHandlingConsentCatalog(NullLogger<DataHandlingConsentCatalog>.Instance));
        context.Services.AddSingleton(new QuasarRoleMapper(new(), null!));
        context.Services.AddSingleton(new WebServiceOptions());
        context.Services.AddSingleton(maintenance);
        context.Services.AddSingleton<ServerWorldImportService>();
        context.Services.AddSingleton(new ControlModeService(NullLogger<ControlModeService>.Instance));
        context.ComponentFactories.AddStub<FleetWorkspace>();
        context.ComponentFactories.AddStub<BrowserFleetChart>();
        return context;
    }

    public void Dispose()
    {
        _cache.SetValue(null, _previous);
        TestDirectory.Delete(_root);
    }
}
