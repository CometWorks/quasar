using Quasar.Components.Shared;
using Quasar.Client.Ui;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Bunit;
using Bunit.TestDoubles;
using Magnetar.Protocol.Model;
using Magnetar.Protocol.Runtime;
using Magnetar.Protocol.Transport;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Components;
using Quasar.Components.Layout;
using Quasar.Components.Pages;
using Quasar.Models;
using Quasar.Services;
using Quasar.Services.Auth;
using Quasar.Services.Discord;
using Quasar.Services.Plugins;
using Quasar.Services.PluginSdk;
using Xunit;
using DiscordPage = Quasar.Components.Pages.Discord;

namespace Quasar.Tests;

[Collection("Exact server creation")]
public sealed class ControlPlaneViewerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "viewer-pages-" + Guid.NewGuid().ToString("N"));
    private readonly FieldInfo _cache = typeof(MagnetarPaths).GetField("_cachedQuasarDirectory", BindingFlags.NonPublic | BindingFlags.Static)!;
    private readonly object? _previous;

    public ControlPlaneViewerTests()
    {
        _previous = _cache.GetValue(null);
        _cache.SetValue(null, _root);
    }

    private BunitContext Context(bool editor = false, bool browser = false)
    {
        QuasarBunitContext context = browser ? new OperationsBrowserContext() : new QuasarBunitContext();
        context.Services.AddQuasarUi();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var auth = context.AddAuthorization();
        auth.SetAuthorized(editor ? "editor" : "viewer");
        auth.SetPolicies(editor
            ? [QuasarPolicyNames.CanView, QuasarPolicyNames.CanEditConfigs, QuasarPolicyNames.CanControlServers, QuasarPolicyNames.CanManageDiscord]
            : [QuasarPolicyNames.CanView]);
        context.Services.AddSingleton(auth);
        context.Services.AddSingleton(new QuasarRoleMapper(new QuasarAuthOptions(), null!));
        context.Services.AddSingleton(new DedicatedServerCatalog(NullLogger<DedicatedServerCatalog>.Instance));
        context.Services.AddSingleton(new AgentRegistry(null!, null!, null!, null!));
        return context;
    }

    private static T Registered<T>(BunitContext context) where T : class =>
        (T)context.Services.Last(service => service.ServiceType == typeof(T)).ImplementationInstance!;

    [Theory]
    [InlineData("/")]
    [InlineData("/my-server-panel/")]
    public void ViewerNavigationIncludesEveryBuiltInControlPlanePage(string prefix)
    {
        using var context = Context();
        context.Services.AddSingleton(QuasarUiPluginCatalog.Create(new ConfigurationBuilder().Build(),
            new HostingEnvironment { ContentRootPath = _root }, loadPluginAssemblies: false));
        context.Services.AddSingleton(new ControlModeService(NullLogger<ControlModeService>.Instance));
        var navigation = new PrefixNavigation("https://dash.test" + prefix);
        context.Services.AddSingleton<Microsoft.AspNetCore.Components.NavigationManager>(navigation);
        var page = context.Render<NavMenu>();
        var links = page.FindAll("a").Select(a => new Uri(new Uri(navigation.BaseUri), a.GetAttribute("href")!).AbsolutePath).ToArray();
        foreach (var route in new[] { "/", "/configs", "/world-templates", "/plugins", "/players", "/access", "/chat", "/entities", "/analytics", "/discord", "/settings/server-list", "/settings/display", "/hosts", "/notifications", "/settings/mode" })
            Assert.Contains(prefix + route.TrimStart('/'), links);
        foreach (var route in new[] { "/settings/security", "/settings/ui-plugins", "/backup", "/settings/updates", "/settings/appearance" })
            Assert.DoesNotContain(prefix + route.TrimStart('/'), links);
    }

    private sealed class PrefixNavigation : Microsoft.AspNetCore.Components.NavigationManager
    {
        public PrefixNavigation(string origin) => Initialize(origin, origin);
        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfigProfilesRemainBrowsableAndOnlyEditorsReceiveTheEditor(bool editor)
    {
        await using var context = Context(editor, browser: true);
        var profiles = new QuasarConfigProfileCatalog(NullLogger<QuasarConfigProfileCatalog>.Instance);
        var profile = new QuasarConfigProfile { Name = "Survival", Description = "Visible description", RootSettings = new() { ServerPassword = "secret-game-password", GroupId = 76561198000000001, Reserved = [76561198000000003] },
            Plugins = [new() { PluginId = "example", DisplayName = "Example plugin" }],
            Mods = [new() { WorkshopId = 123, DisplayName = "Example mod" }] };
        await profiles.UpsertAsync(profile);
        var credentials = ConfigureConfigServices(context, profiles);
        await credentials.SaveAsync(new() { WebApiKey = "secret-workshop-key", SteamPassword = "secret-steam-password" });
        var page = context.Render<Quasar.Client.Configs.ConfigEditor>(p => p.Add(x => x.InitialProfileId, profile.ConfigProfileId));
        var wire = await context.Services.GetRequiredService<Microsoft.JSInterop.IJSRuntime>().InvokeAsync<JsonElement>(
            "quasarSdk.readJson", new object?[] { "quasar.core", "configs.snapshot", new {} });
        Assert.DoesNotContain("secret-workshop-key", wire.GetRawText());
        Assert.DoesNotContain("secret-steam-password", wire.GetRawText());
        Assert.Equal(editor, wire.GetRawText().Contains("secret-game-password", StringComparison.Ordinal));
        var root = wire.GetProperty("profiles")[0].GetProperty("rootSettings");
        Assert.Equal("76561198000000001", root.GetProperty("groupId").GetString());
        Assert.Equal("76561198000000003", root.GetProperty("reserved")[0].GetString());
        Assert.Contains("Survival", page.Markup);
        Assert.Equal(editor, page.FindAll("button").Any(b => b.TextContent.Trim() == "Save profile"));
        Assert.Equal(editor, page.FindAll("button").Any(b => b.TextContent.Trim() == "Create profile"));
        if (!editor)
        {
            Assert.DoesNotContain("secret-", page.Markup);
            Assert.Contains("Configured (hidden)", page.Markup);
            page.Find("input[type=search]").Input("max players");
        }
    }

    [Fact]
    public async Task SingleProfileEditorNeverShowsOrFallsBackToAnotherProfile()
    {
        await using var context = Context(editor: true, browser: true);
        using var profiles = new QuasarConfigProfileCatalog(NullLogger<QuasarConfigProfileCatalog>.Instance);
        var own = new QuasarConfigProfile { Name = "Own profile" };
        await profiles.UpsertAsync(own);
        await profiles.UpsertAsync(new QuasarConfigProfile { Name = "Another server" });
        ConfigureConfigServices(context, profiles);
        var page = context.Render<Quasar.Client.Configs.ConfigEditor>(p => p.Add(x => x.SingleProfile, true).Add(x => x.InitialProfileId, own.ConfigProfileId));
        Assert.Contains(page.FindAll("button"), b => b.TextContent.Trim() == "Save settings");
        Assert.DoesNotContain("Another server", page.Markup);
        Assert.DoesNotContain("Clone for Crossplay", page.Markup);
        var missing = context.Render<Quasar.Client.Configs.ConfigEditor>(p => p.Add(x => x.SingleProfile, true).Add(x => x.InitialProfileId, "missing"));
        Assert.Contains("no longer exist", missing.Markup);
        Assert.DoesNotContain(missing.FindAll("button"), b => b.TextContent.Trim() == "Save settings");
    }

    [Fact]
    public async Task ClusterModListExplainsAndLocksTheRequiredCompanion()
    {
        await using var context = Context(editor: true, browser: true);
        using var profiles = new QuasarConfigProfileCatalog(NullLogger<QuasarConfigProfileCatalog>.Instance);
        var profile = new QuasarConfigProfile { Name = "Cluster", ClusterProfile = true, RootSettings = new() { CrossPlatform = true },
            Mods = [new() { WorkshopId = 123456, DisplayName = "Optional mod" }] };
        await profiles.UpsertAsync(profile);
        ConfigureConfigServices(context, profiles);
        var page = context.Render<Quasar.Client.Configs.ConfigEditor>(p => p.Add(x => x.InitialProfileId, profile.ConfigProfileId));
        page.FindAll("[role=tab]").Single(tab => tab.TextContent.Trim() == "Mods").Click();
        var rows = page.FindAll(".mod-load-order-row");
        var required = Assert.Single(rows, row => row.TextContent.Contains("MagnetarMod"));
        Assert.Contains(QuasarClusterProfileRules.RequiredModReason, required.TextContent);
        Assert.True(required.QuerySelector("button[aria-label='Remove mod']")!.HasAttribute("disabled"));
        var optional = Assert.Single(rows, row => row.TextContent.Contains("Optional mod"));
        Assert.False(optional.QuerySelector("button[aria-label='Remove mod']")!.HasAttribute("disabled"));
    }

    private static SteamWorkshopCredentialsCatalog ConfigureConfigServices(BunitContext context, QuasarConfigProfileCatalog profiles,
        IHttpClientFactory? workshopHttp = null)
    {
        context.Services.AddSingleton(profiles);

        var devFolders = new QuasarDevFolderCatalog(NullLogger<QuasarDevFolderCatalog>.Instance);
        context.Services.AddSingleton(devFolders);
        var pluginHubs = new QuasarPluginHubCatalog(NullLogger<QuasarPluginHubCatalog>.Instance);
        context.Services.AddSingleton(pluginHubs);
        context.Services.AddSingleton(new QuasarPluginCatalogService(NullLogger<QuasarPluginCatalogService>.Instance, null!, devFolders, pluginHubs));
        var credentials = new SteamWorkshopCredentialsCatalog(NullLogger<SteamWorkshopCredentialsCatalog>.Instance, new EphemeralDataProtectionProvider());
        context.Services.AddSingleton(credentials);
        context.Services.AddSingleton(new QuasarWorkshopModResolver(new(), credentials, workshopHttp!, NullLogger<QuasarWorkshopModResolver>.Instance));
        return credentials;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OpeningConfigWithModsDoesNotCreatePendingChanges(bool hasKey, bool apiFails)
    {
        await using var context = Context(editor: true, browser: true);
        using var profiles = new QuasarConfigProfileCatalog(NullLogger<QuasarConfigProfileCatalog>.Instance);
        var profile = new QuasarConfigProfile { Name = "Survival", RootSettings = new() { AutodetectDependencies = false },
            Mods = [new() { WorkshopId = 123456, DisplayName = "Root mod" }] };
        await profiles.UpsertAsync(profile);
        using var http = new DependencyWorkshopHttp(apiFails);
        var credentials = ConfigureConfigServices(context, profiles, http);
        if (hasKey) await credentials.SaveAsync(new() { WebApiKey = "test-key" });
        var navigation = context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        navigation.NavigateTo("/configs");
        var dialogs = context.Render<QuasarDialogHost>();
        var page = context.Render<Quasar.Client.Configs.ConfigEditor>();

        Assert.False(page.FindComponent<Microsoft.AspNetCore.Components.Routing.NavigationLock>().Instance.ConfirmExternalNavigation);
        Assert.Single(profiles.GetProfile(profile.ConfigProfileId)!.Mods);
        var editor = (QuasarConfigProfile)typeof(Quasar.Client.Configs.ConfigEditor).GetField("_editor", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page.Instance)!;
        Assert.Single(editor.Mods);
        Assert.False(editor.RootSettings.AutodetectDependencies);
        if (hasKey && !apiFails)
            Assert.NotEmpty((IReadOnlyList<QuasarModDependencyTreeRow>)typeof(Quasar.Client.Configs.ConfigEditor)
                .GetField("_modDependencyTreeRows", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page.Instance)!);
        await page.InvokeAsync(() => navigation.NavigateTo("/"));
        Assert.EndsWith("/", navigation.Uri);
        Assert.Empty(dialogs.FindComponents<ConfigProfilePendingChangesDialog>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutoSortSavesProfileAndDoesNotPromptWhenLeaving(bool invalid)
    {
        await using var context = Context(editor: true, browser: true);
        using var profiles = new QuasarConfigProfileCatalog(NullLogger<QuasarConfigProfileCatalog>.Instance);
        var profile = new QuasarConfigProfile { Name = "Survival", Description = "Original",
            RootSettings = new() { AutodetectDependencies = true },
            Mods = [new() { WorkshopId = 123456, DisplayName = "Root mod" }, new() { WorkshopId = 654321, DisplayName = "Dependency" }] };
        await profiles.UpsertAsync(profile);
        using var http = new DependencyWorkshopHttp();
        var credentials = ConfigureConfigServices(context, profiles, http);
        await credentials.SaveAsync(new() { WebApiKey = "test-key" });
        var page = context.Render<Quasar.Client.Configs.ConfigEditor>();
        var field = page.FindComponents<QuasarTextField>().Single(c => c.Instance.Label == (invalid ? "Profile name" : "Description"));
        await page.InvokeAsync(() => field.Instance.ValueChanged.InvokeAsync(invalid ? "" : "Edited"));
        await page.InvokeAsync(() => (Task)typeof(Quasar.Client.Configs.ConfigEditor).GetMethod("AutoSortModDependenciesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(page.Instance, null)!);

        using var reloaded = new QuasarConfigProfileCatalog(NullLogger<QuasarConfigProfileCatalog>.Instance);
        var saved = reloaded.GetProfile(profile.ConfigProfileId)!;
        Assert.Equal(invalid ? new long[] { 123456, 654321 } : [654321, 123456], saved.Mods.Select(m => m.WorkshopId));
        Assert.Equal(invalid ? "Original" : "Edited", saved.Description);
        Assert.Equal(invalid, saved.RootSettings.AutodetectDependencies);
        Assert.Equal(invalid, page.FindComponent<Microsoft.AspNetCore.Components.Routing.NavigationLock>().Instance.ConfirmExternalNavigation);
        if (!invalid)
        {
            Assert.True(saved.Mods[0].IsDependency);
            Assert.True(await page.InvokeAsync(() => page.Instance.ConfirmPendingChangesBeforeLeavingAsync()));
        }
    }

    private sealed class DependencyWorkshopHttp(bool fails = false) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(fails ? System.Net.HttpStatusCode.ServiceUnavailable : System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"response":{"publishedfiledetails":[
                        {"publishedfileid":"123456","result":1,"consumer_app_id":244850,"title":"Root mod","children":[{"publishedfileid":"654321"}]},
                        {"publishedfileid":"654321","result":1,"consumer_app_id":244850,"title":"Dependency"}
                    ]}}
                    """)
            });
    }

    [Theory]
    [InlineData("Cancel", false, false)]
    [InlineData("Discard", true, false)]
    [InlineData("Save", true, true)]
    public async Task LeavingConfigsRequiresAChoiceBeforeNavigation(string choice, bool leaves, bool saves)
    {
        await using var context = Context(editor: true, browser: true);
        var profiles = new QuasarConfigProfileCatalog(NullLogger<QuasarConfigProfileCatalog>.Instance);
        var profile = new QuasarConfigProfile { Name = "Survival", Description = "Original" };
        await profiles.UpsertAsync(profile);
        ConfigureConfigServices(context, profiles);
        var navigation = context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        navigation.NavigateTo("/configs");
        var dialogs = context.Render<QuasarDialogHost>();
        var page = context.Render<Quasar.Client.Configs.ConfigEditor>();
        var description = page.FindComponents<QuasarTextField>().Single(c => c.Instance.Label == "Description");
        await page.InvokeAsync(() => description.Instance.ValueChanged.InvokeAsync("Edited"));
        Assert.True(page.FindComponent<Microsoft.AspNetCore.Components.Routing.NavigationLock>().Instance.ConfirmExternalNavigation);

        bool allowed = false;
        var leaving = page.InvokeAsync(async () => allowed = await page.Instance.ConfirmPendingChangesBeforeLeavingAsync());
        await dialogs.WaitForAssertionAsync(() => Assert.Contains("Unsaved config changes", dialogs.Markup));
        Assert.False(leaving.IsCompleted);
        await dialogs.FindAll("button").Single(b => b.TextContent.Trim() == choice).ClickAsync();
        await leaving;

        Assert.Equal(leaves, allowed);
        Assert.Equal(saves ? "Edited" : "Original", profiles.GetProfile(profile.ConfigProfileId)!.Description);
        if (!leaves)
            Assert.Equal("Edited", description.Instance.Value);
        if (saves)
            Assert.False(page.FindComponent<Microsoft.AspNetCore.Components.Routing.NavigationLock>().Instance.ConfirmExternalNavigation);
    }

    [Fact]
    public async Task InvalidProfileCannotLeaveThroughSaveAndRepeatedNavigationSharesOnePrompt()
    {
        await using var context = Context(editor: true, browser: true);
        var profiles = new QuasarConfigProfileCatalog(NullLogger<QuasarConfigProfileCatalog>.Instance);
        var profile = new QuasarConfigProfile { Name = "Survival" };
        await profiles.UpsertAsync(profile);
        ConfigureConfigServices(context, profiles);
        var navigation = context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        navigation.NavigateTo("/configs");
        var dialogs = context.Render<QuasarDialogHost>();
        var page = context.Render<Quasar.Client.Configs.ConfigEditor>();
        var name = page.FindComponents<QuasarTextField>().Single(c => c.Instance.Label == "Profile name");
        await page.InvokeAsync(() => name.Instance.ValueChanged.InvokeAsync(""));
        await page.InvokeAsync(() => navigation.NavigateTo("/servers"));
        await dialogs.WaitForAssertionAsync(() => Assert.Single(dialogs.FindComponents<ConfigProfilePendingChangesDialog>()));
        await page.InvokeAsync(() => navigation.NavigateTo("/plugins"));
        Assert.Single(dialogs.FindComponents<ConfigProfilePendingChangesDialog>());
        await dialogs.FindAll("button").Single(b => b.TextContent.Trim() == "Save").ClickAsync();
        await dialogs.WaitForAssertionAsync(() => Assert.Empty(dialogs.FindComponents<ConfigProfilePendingChangesDialog>()));
        Assert.EndsWith("/configs", navigation.Uri);
        Assert.Equal("", name.Instance.Value);
        Assert.Equal("Survival", profiles.GetProfile(profile.ConfigProfileId)!.Name);

        // A canceled navigation must not retain the completed confirmation task.
        await page.InvokeAsync(() => navigation.NavigateTo("/servers"));
        await dialogs.WaitForAssertionAsync(() => Assert.Single(dialogs.FindComponents<ConfigProfilePendingChangesDialog>()));
        await dialogs.FindAll("button").Single(b => b.TextContent.Trim() == "Cancel").ClickAsync();
        Assert.EndsWith("/configs", navigation.Uri);
    }

    [Fact]
    public async Task UnchangedConfigCanLeaveWithoutPrompting()
    {
        await using var context = Context(editor: true, browser: true);
        var profiles = new QuasarConfigProfileCatalog(NullLogger<QuasarConfigProfileCatalog>.Instance);
        await profiles.UpsertAsync(new() { Name = "Survival" });
        ConfigureConfigServices(context, profiles);
        var navigation = context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        navigation.NavigateTo("/configs");
        var dialogs = context.Render<QuasarDialogHost>();
        var page = context.Render<Quasar.Client.Configs.ConfigEditor>();
        Assert.False(page.FindComponent<Microsoft.AspNetCore.Components.Routing.NavigationLock>().Instance.ConfirmExternalNavigation);
        await page.InvokeAsync(() => navigation.NavigateTo("/servers"));
        await page.WaitForAssertionAsync(() => Assert.EndsWith("/servers", navigation.Uri));
        Assert.Empty(dialogs.FindComponents<ConfigProfilePendingChangesDialog>());
    }

    [Theory]
    [InlineData(false, DiscordBotMode.OwnBot)]
    [InlineData(true, DiscordBotMode.OwnBot)]
    [InlineData(false, DiscordBotMode.Managed)]
    [InlineData(true, DiscordBotMode.Managed)]
    public async Task DiscordViewerGetsStatusAndBindingsWithoutCredentialsOrActions(bool editor, DiscordBotMode mode)
    {
        await using var context = Context(editor, browser: true);
        // Both catalogs watch their files. Dispose them before the folder goes, or a late reload
        // rewrites the file under whichever folder MagnetarPaths points at by then (the next test's).
        using var options = new DiscordOptionsCatalog(
            NullLogger<DiscordOptionsCatalog>.Instance,
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
        await options.SaveAsync(new() { BotToken = "secret-discord-token", Enabled = true, GuildId = 12345,
            Mode = mode, ManagedGuildId = 12345, ManagedBio = "Welcome aboard!" });
        using var managed = new DiscordManagedConnection(options, NullLogger<DiscordManagedConnection>.Instance);
        context.Services.AddSingleton(managed);
        context.Services.AddSingleton(options);
        using var deathMessages = new DeathMessagesCatalog(NullLogger<DeathMessagesCatalog>.Instance);
        context.Services.AddSingleton(deathMessages);
        context.Services.AddSingleton(new ClusterCatalog(NullLogger<ClusterCatalog>.Instance, new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Quasar:ClusterCatalogPath"] = Path.Combine(_root, "clusters") }).Build()));
        var registry = Registered<AgentRegistry>(context);
        var supervisor = new DedicatedServerSupervisor(Registered<DedicatedServerCatalog>(context), registry, null!, null!, null!, new(), null!, NullLogger<DedicatedServerSupervisor>.Instance);
        context.Services.AddSingleton(supervisor);
        var bridge = new DiscordClusterBridge(Registered<ClusterCatalog>(context), null!, null!, registry, null!, NullLogger<DiscordClusterBridge>.Instance);
        context.Services.AddSingleton(new DiscordBotService(options, registry, supervisor, null!, null!, null!, null!, null!, null!, null!, NullLogger<DiscordBotService>.Instance, bridge));
        var page = context.Render<Quasar.Client.Components.DiscordView>();
        Assert.Contains("12345", page.Markup);
        Assert.Equal(editor, page.FindAll("button").Any(b => b.TextContent.Trim() == "Save bot settings"));
        Assert.Equal(editor, page.FindAll("button").Any(b => b.TextContent.Trim() == "Console logs"));
        if (!editor) Assert.DoesNotContain("secret-discord-token", page.Markup);
        Assert.Equal(mode == DiscordBotMode.Managed, page.Markup.Contains("Aegis server bio"));
        Assert.Equal(mode == DiscordBotMode.OwnBot, page.Markup.Contains(editor ? "Status indicator" : "Presence targets"));
        if (mode == DiscordBotMode.Managed)
        {
            Assert.DoesNotContain("Developer Portal", page.Markup);
            if (editor)
            {
                var field = page.FindComponents<QuasarTextField>().Single(f => f.Instance.Label == "Custom bio");
                await field.Find("textarea").ChangeAsync("Event tonight!");
                await page.FindAll("button").Single(b => b.TextContent.Trim() == "Save bot settings").ClickAsync();
                Assert.Equal("Event tonight!", options.GetOptions().ManagedBio);
            }
            else Assert.Contains("Welcome aboard!", page.Markup);
        }
    }

    [Fact]
    public async Task SavingOneServersDiscordSettingsLeavesTheOtherServersAsSaved()
    {
        await using var context = Context(editor: true, browser: true);
        using var options = new DiscordOptionsCatalog(
            NullLogger<DiscordOptionsCatalog>.Instance,
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
        await options.SaveAsync(new() { Enabled = true, GuildId = 12345, Mode = DiscordBotMode.OwnBot });
        using var managed = new DiscordManagedConnection(options, NullLogger<DiscordManagedConnection>.Instance);
        context.Services.AddSingleton(managed);
        context.Services.AddSingleton(options);
        using var deathMessages = new DeathMessagesCatalog(NullLogger<DeathMessagesCatalog>.Instance);
        context.Services.AddSingleton(deathMessages);
        context.Services.AddSingleton(new ClusterCatalog(NullLogger<ClusterCatalog>.Instance, new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Quasar:ClusterCatalogPath"] = Path.Combine(_root, "clusters") }).Build()));
        var servers = Registered<DedicatedServerCatalog>(context);
        foreach (var name in new[] { "alpha", "recorder" })
            await servers.UpsertAsync(new DedicatedServerDefinition { UniqueName = name, WorldSaveName = "World" });
        var registry = Registered<AgentRegistry>(context);
        var supervisor = new DedicatedServerSupervisor(servers, registry, null!, null!, null!, new(), null!, NullLogger<DedicatedServerSupervisor>.Instance);
        context.Services.AddSingleton(supervisor);
        var bridge = new DiscordClusterBridge(Registered<ClusterCatalog>(context), null!, null!, registry, null!, NullLogger<DiscordClusterBridge>.Instance);
        context.Services.AddSingleton(new DiscordBotService(options, registry, supervisor, null!, null!, null!, null!, null!, null!, null!, NullLogger<DiscordBotService>.Instance, bridge));
        var page = context.Render<Quasar.Client.Components.DiscordView>();

        // Both panels open, a log channel typed into each, only alpha's Save pressed.
        foreach (var name in new[] { "alpha", "recorder" })
            await page.FindAll("summary").Single(s => s.TextContent.Trim() == name).TriggerEventAsync("onquasardisclosuretoggle", EventArgs.Empty);
        page.WaitForAssertion(() => Assert.Equal(2, page.FindAll("button").Count(b => b.TextContent.Trim() == "Save settings")));
        var logFields = page.FindComponents<QuasarNumberField<ulong?>>().Where(f => f.Instance.Label == "Log channel ID").ToArray();
        Assert.Equal(2, logFields.Length);
        await logFields[0].Find("input").ChangeAsync("111");
        await logFields[1].Find("input").ChangeAsync("222");
        await page.FindAll("button").Where(b => b.TextContent.Trim() == "Save settings").First().ClickAsync();

        var saved = options.GetOptions().Servers.ToDictionary(s => s.UniqueName);
        Assert.Equal(111UL, saved["alpha"].LogChannelId);
        Assert.Null(saved.GetValueOrDefault("recorder")?.LogChannelId);
        // The unsaved edit stays on screen.
        Assert.Contains(page.FindComponents<QuasarNumberField<ulong?>>(), f => f.Instance.Label == "Log channel ID" && f.Instance.Value == 222UL);
    }

    [Fact]
    public async Task ViewerCanRefreshChatButCannotSendCommandsEvenAfterAnEditorSessionIsDemoted()
    {
        await using var context = Context(editor: true, browser: true);
        var registry = Registered<AgentRegistry>(context);
        var sent = new List<ServerCommandEnvelope>();
        registry.UpsertHello(new() { AgentId = "agent", UniqueName = "server" }, "connection", (message, _) =>
        { sent.Add(message.Command!); return Task.CompletedTask; });
        context.Services.AddSingleton(new DedicatedServerSupervisor(Registered<DedicatedServerCatalog>(context), registry, null!, null!, null!, new(), null!, NullLogger<DedicatedServerSupervisor>.Instance));
        var page = context.Render<Quasar.Client.Components.ChatView>();
        Assert.Contains(page.FindAll("button"), b => b.TextContent.Trim() == "Send");
        var auth = context.Services.GetRequiredService<BunitAuthorizationContext>();
        auth.SetPolicies(QuasarPolicyNames.CanView);
        auth.SetAuthorized("viewer");
        await page.InvokeAsync(page.Instance.LoadAsync);
        await page.WaitForAssertionAsync(() => Assert.DoesNotContain(page.FindAll("button"), b => b.TextContent.Trim() is "Send" or "Save" or "Restart"));
        await page.FindAll("button").Single(b => b.TextContent.Trim() == "Refresh").ClickAsync();
        Assert.Equal(ServerCommandType.Refresh, Assert.Single(sent).CommandType);
        await page.InvokeAsync(() => (Task)typeof(Quasar.Client.Components.ChatView).GetMethod("SendAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(page.Instance, ["chat.node.command", "!dangerous command", "Sent."])!);
        Assert.Single(sent);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PluginInventoryDoesNotExposeUnclassifiedConfigurationValues(bool cluster, bool manage)
    {
        await using var context = Context(editor: true);
        if (manage)
            Registered<BunitAuthorizationContext>(context).SetPolicies(QuasarPolicyNames.CanView, QuasarPolicyNames.CanEditConfigs,
                QuasarPolicyNames.ClusterQuery, QuasarPolicyNames.ClusterManage);
        var registry = Registered<AgentRegistry>(context);
        registry.UpsertHello(new() { AgentId = "agent", UniqueName = "server", ClusterMode = cluster, ClusterId = cluster ? "fleet" : "" }, "connection", (_, _) => Task.CompletedTask);
        var configs = new PluginConfigService(registry, NullLogger<PluginConfigService>.Instance);
        configs.IngestSnapshot(new() { AgentId = "agent", Plugins = [new() { PluginId = "plugin", DisplayName = "Example plugin", ConfigJson = "{\"token\":\"secret-plugin-token\"}" }] }, "connection");
        var clusters = new ClusterCatalog(NullLogger<ClusterCatalog>.Instance, new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Quasar:ClusterCatalogPath"] = Path.Combine(_root, "clusters") }).Build());
        if (cluster)
        {
            var created = await clusters.CreateAsync(new("fleet", "Fleet", "http://registry.test", ""), default);
            var gateway = new Quasar.Host.Contract.V1.GatewaySpec("fleet", Quasar.Host.Contract.V1.GatewayGoal.Off, "/bundle", new string('a', 64), "revision", [27032], "/run");
            var host = new ClusterHostRevision("host", "http://host.test", "TEST_HOST_TOKEN", new("fleet", "revision", new string('a', 64),
                new("fleet", "http://registry.test", ""), gateway));
            await clusters.RecordActiveDeploymentAsync(created, new("revision", [host], DateTimeOffset.UtcNow), default);
            await clusters.RecordPreparationAsync(clusters.GetCluster("fleet")!, new(new string('a', 64), """
                {"pluginConfigurations":{"plugin":{"configType":"Primary","configuration":{"schema":{},"values":{"token":"secret-cluster-token"}}}}}
                """, "http://registry.test", []), new(null, "revision", []), default);
        }
        context.Services.AddSingleton(clusters);
        context.Services.AddSingleton(new QuasarConfigProfileCatalog(NullLogger<QuasarConfigProfileCatalog>.Instance));
        context.Services.AddSingleton(configs);
        context.Services.AddSingleton(new PluginLogStream());
        context.Services.AddSingleton(new DedicatedServerSupervisor(Registered<DedicatedServerCatalog>(context), registry, null!, null!, null!, new(), null!, NullLogger<DedicatedServerSupervisor>.Instance));
        Quasar.Services.Plugins.QuasarLivePluginDashboardOperations.AddQuasarLivePluginDashboardOperations(context.Services);
        context.Services.AddSingleton(sp => new Quasar.Client.DashboardSdk(new FleetDashboardTestTransport(sp)));
        context.ComponentFactories.AddStub<Quasar.Client.Components.LivePluginLogs>();
        context.ComponentFactories.AddStub<Quasar.Client.Components.LivePluginEditor>();
        context.ComponentFactories.AddStub<Quasar.Client.Clusters.ClusterPluginEditor>();
        var page = context.Render<Quasar.Client.Components.ServerPluginSettings>();
        await page.InvokeAsync(() => page.FindComponent<Quasar.Ui.Components.QuasarDisclosure>().Instance.OpenChanged.InvokeAsync(true));
        var inventory = await context.Services.GetRequiredService<Quasar.Client.DashboardSdk>()
            .RequestAsync<Quasar.Client.Fleet.LivePlugins>("liveplugins.list");
        if (cluster)
        {
            // The cluster node is folded into one cluster entry that edits the staged configuration.
            Assert.Empty(inventory.Agents);
            var entry = Assert.Single(inventory.Clusters);
            Assert.Equal(("fleet", 1, manage), (entry.UniqueName, entry.ConnectedNodes, entry.CanEdit));
            Assert.Equal(new Quasar.Client.Fleet.ClusterPlugin("plugin", "Primary", "plugin"), Assert.Single(entry.Plugins));
            Assert.Empty(page.FindComponents<Stub<Quasar.Client.Components.LivePluginEditor>>());
            Assert.Equal(manage ? 1 : 0, page.FindComponents<Stub<Quasar.Client.Clusters.ClusterPluginEditor>>().Count);
            if (!manage) Assert.Contains("requires cluster management access", page.Markup);
        }
        else
        {
            Assert.Empty(inventory.Clusters);
            Assert.Single(page.FindComponents<Stub<Quasar.Client.Components.LivePluginEditor>>());
        }
        Assert.DoesNotContain("secret-", page.Markup);
        Assert.Empty(page.FindAll("pre"));
        Assert.DoesNotContain("secret-", System.Text.Json.JsonSerializer.Serialize(inventory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppedServerKeepsItsPluginSettingsEditable(bool editor)
    {
        await using var context = Context(editor: editor);
        var registry = Registered<AgentRegistry>(context);
        var servers = Registered<DedicatedServerCatalog>(context);
        await servers.UpsertAsync(new() { UniqueName = "server", DisplayName = "My server", WorldSaveName = "World" });
        await servers.UpsertAsync(new() { UniqueName = "fresh", DisplayName = "Fresh", WorldSaveName = "World" });
        var configs = new PluginConfigService(registry, NullLogger<PluginConfigService>.Instance);
        registry.UpsertHello(new() { AgentId = "agent", UniqueName = "server" }, "connection", (_, _) => Task.CompletedTask);
        configs.IngestSnapshot(new() { AgentId = "agent", Plugins = [new() { PluginId = "plugin", DisplayName = "Example plugin",
            ConfigJson = """{"schema":{"properties":[{"name":"Token","type":"string"}]},"values":{"token":"secret-old"}}""" }] }, "connection");
        registry.MarkDisconnected("connection");
        configs.SavePending("server", "plugin", configs.GetStoppedConfig("server", "plugin").Revision, new() { ["token"] = "secret-new" }, "admin");
        context.Services.AddSingleton(new ClusterCatalog(NullLogger<ClusterCatalog>.Instance, new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Quasar:ClusterCatalogPath"] = Path.Combine(_root, "clusters") }).Build()));
        context.Services.AddSingleton(new QuasarConfigProfileCatalog(NullLogger<QuasarConfigProfileCatalog>.Instance));
        context.Services.AddSingleton(configs);
        context.Services.AddSingleton(new PluginLogStream());
        context.Services.AddSingleton(new DedicatedServerSupervisor(servers, registry, null!, null!, null!, new(), null!, NullLogger<DedicatedServerSupervisor>.Instance));
        Quasar.Services.Plugins.QuasarLivePluginDashboardOperations.AddQuasarLivePluginDashboardOperations(context.Services);
        context.Services.AddSingleton(sp => new Quasar.Client.DashboardSdk(new FleetDashboardTestTransport(sp)));
        context.ComponentFactories.AddStub<Quasar.Client.Components.LivePluginLogs>();
        context.ComponentFactories.AddStub<Quasar.Client.Components.StoppedPluginEditor>();

        var page = context.Render<Quasar.Client.Components.ServerPluginSettings>();
        Assert.Contains("These are the settings of its last run", page.Markup);
        Assert.Contains("changes are saved for the next start", page.Markup);
        Assert.Equal(editor, page.Markup.Contains("Changed: token"));
        Assert.Equal(editor, page.Markup.Contains("Discard changes"));
        await page.InvokeAsync(() => page.FindComponent<Quasar.Ui.Components.QuasarDisclosure>().Instance.OpenChanged.InvokeAsync(true));
        Assert.Equal(editor ? 1 : 0, page.FindComponents<Stub<Quasar.Client.Components.StoppedPluginEditor>>().Count);
        Assert.DoesNotContain("secret-", page.Markup);

        var sdk = context.Services.GetRequiredService<Quasar.Client.DashboardSdk>();
        var inventory = await sdk.RequestAsync<Quasar.Client.Fleet.LivePlugins>("liveplugins.list");
        Assert.Equal(["fresh", "server"], inventory.Stopped.Select(s => s.UniqueName).Order());
        Assert.Empty(inventory.Stopped.Single(s => s.UniqueName == "fresh").Plugins);
        Assert.DoesNotContain("secret-", System.Text.Json.JsonSerializer.Serialize(inventory));
        var selection = new Quasar.Client.Fleet.StoppedPluginSelection("server", "plugin");
        if (!editor)
        {
            await Assert.ThrowsAsync<Microsoft.JSInterop.JSException>(() => sdk.RequestAsync<bool>("liveplugins.stopped.discard", selection));
            Assert.Single(configs.GetEdits("server").Pending);
            return;
        }
        await page.FindAll("button").Single(b => b.TextContent.Trim() == "Discard changes").ClickAsync();
        Assert.Empty(configs.GetEdits("server").Pending);
        Assert.DoesNotContain("saved for the next start", page.Markup);
    }

    [Fact]
    public async Task StoppedEditorSavesForTheNextStartAndReloadsAfterAConflict()
    {
        await using var context = Context(editor: true, browser: true);
        var registry = Registered<AgentRegistry>(context);
        var servers = Registered<DedicatedServerCatalog>(context);
        await servers.UpsertAsync(new() { UniqueName = "server", WorldSaveName = "World" });
        var configs = new PluginConfigService(registry, NullLogger<PluginConfigService>.Instance);
        registry.UpsertHello(new() { AgentId = "agent", UniqueName = "server" }, "connection", (_, _) => Task.CompletedTask);
        configs.IngestSnapshot(new() { AgentId = "agent", Plugins = [new() { PluginId = "plugin", DisplayName = "Example",
            ConfigJson = """{"schema":{"properties":[{"name":"Motd","type":"string"}]},"defaults":{},"values":{"motd":"old"}}""" }] }, "connection");
        registry.MarkDisconnected("connection");
        context.Services.AddSingleton(configs);
        context.Services.AddSingleton(new DedicatedServerSupervisor(servers, registry, null!, null!, null!, new(), null!, NullLogger<DedicatedServerSupervisor>.Instance));
        string? Motd() => configs.GetEdits("server").Pending.SingleOrDefault()?.Options["motd"].Value!.GetValue<string>();

        var page = context.Render<Quasar.Client.Components.StoppedPluginEditor>(p => p
            .Add(x => x.Selection, new("server", "plugin")).Add(x => x.DisplayName, "Example"));
        async Task TypeAndSave(string value)
        {
            await page.InvokeAsync(() => page.FindComponent<Quasar.Ui.Components.QuasarTextField>().Instance.ValueChanged.InvokeAsync(value));
            await page.FindAll("button").Single(b => b.TextContent.Trim() == "Save for next start").ClickAsync();
        }
        await page.WaitForAssertionAsync(() => Assert.Contains("Save for next start", page.Markup));
        await TypeAndSave("first");
        Assert.Equal("first", Motd());
        // Its own save moved the revision, so the next one is accepted too.
        await TypeAndSave("second");
        Assert.Equal("second", Motd());

        configs.SavePending("server", "plugin", configs.GetStoppedConfig("server", "plugin").Revision, new() { ["motd"] = "other admin" }, "other");
        await TypeAndSave("third");
        Assert.Equal("other admin", Motd());
        await page.FindAll("button").Single(b => b.TextContent.Trim() == "Reload and drop my changes").ClickAsync();
        Assert.DoesNotContain("Unsaved changes", page.Markup);
        Assert.Equal("other admin", page.FindComponent<Quasar.Ui.Components.QuasarTextField>().Instance.Value);
        await TypeAndSave("old");
        Assert.Null(Motd());
    }

    [Fact]
    public async Task ViewerCanBrowseWorldsWithoutImportOrDeleteControls()
    {
        await using var context = Context(browser: true);
        var worlds = new QuasarWorldTemplateCatalog(NullLogger<QuasarWorldTemplateCatalog>.Instance);
        var source = Path.Combine(_root, "source");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "Sandbox.sbc"), "<MyObjectBuilder_Checkpoint />");
        await worlds.ImportAsync("Viewer world", "World description", source);
        context.Services.AddSingleton(worlds);
        context.Services.AddSingleton(new QuasarConfigProfileCatalog(NullLogger<QuasarConfigProfileCatalog>.Instance));
        context.Services.AddSingleton(new QuasarWorkshopModResolver(new(), null!, null!, NullLogger<QuasarWorkshopModResolver>.Instance));
        context.Services.AddSingleton(new WorldTemplateImportLocationService(new()));
        var maintenance = new Quasar.Services.Backup.ServerRestoreCoordinator();
        var supervisor = new DedicatedServerSupervisor(Registered<DedicatedServerCatalog>(context), Registered<AgentRegistry>(context),
            null!, null!, null!, new(), maintenance, NullLogger<DedicatedServerSupervisor>.Instance);
        context.Services.AddSingleton(supervisor);
        context.Services.AddSingleton(maintenance);
        context.Services.AddSingleton(new WebServiceOptions());
        context.Services.AddSingleton<ServerWorldImportService>();
        var page = context.Render<WorldTemplates>();
        Assert.DoesNotContain("Import world to server...", page.Markup);
        await page.FindAll("[role=tab]")[1].ClickAsync();
        Assert.DoesNotContain("Custom import", page.Markup);
        Assert.DoesNotContain("Delete template", page.Markup);
        Assert.DoesNotContain("Clone template", page.Markup);
    }

    [Fact]
    public async Task WorldTemplateRowsSurviveRerenders()
    {
        // QSR-16: rows rebuilt from fresh catalog copies were recreated on every render, popovers included.
        await using var context = Context(browser: true);
        var worlds = new QuasarWorldTemplateCatalog(NullLogger<QuasarWorldTemplateCatalog>.Instance);
        var source = Path.Combine(_root, "source");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "Sandbox.sbc"), "<MyObjectBuilder_Checkpoint />");
        await worlds.ImportAsync("First world", "", source);
        await worlds.ImportAsync("Second world", "", source);
        context.Services.AddSingleton(worlds);
        context.Services.AddSingleton(new QuasarConfigProfileCatalog(NullLogger<QuasarConfigProfileCatalog>.Instance));
        context.Services.AddSingleton(new QuasarWorkshopModResolver(new(), null!, null!, NullLogger<QuasarWorkshopModResolver>.Instance));
        context.Services.AddSingleton(new WorldTemplateImportLocationService(new()));
        var maintenance = new Quasar.Services.Backup.ServerRestoreCoordinator();
        var supervisor = new DedicatedServerSupervisor(Registered<DedicatedServerCatalog>(context), Registered<AgentRegistry>(context),
            null!, null!, null!, new(), maintenance, NullLogger<DedicatedServerSupervisor>.Instance);
        context.Services.AddSingleton(supervisor);
        context.Services.AddSingleton(maintenance);
        context.Services.AddSingleton(new WebServiceOptions());
        context.Services.AddSingleton<ServerWorldImportService>();
        var page = context.Render<WorldTemplates>();
        await page.FindAll("[role=tab]")[1].ClickAsync();
        Assert.Equal(2, page.FindAll("tbody tr.quasar-table-row").Count);
        // Rows that kept their components were not recreated.
        var cells = page.FindComponents<QuasarTableCell>().Select(cell => cell.Instance).ToArray();
        Assert.NotEmpty(cells);

        page.Render();

        Assert.Equal(cells, page.FindComponents<QuasarTableCell>().Select(cell => cell.Instance));
    }

    [Fact]
    public async Task ViewerCanBrowsePlayersWithoutCleanupOrModerationControls()
    {
        await using var context = Context(browser: true);
        var path = MagnetarPaths.GetQuasarKnownPlayersPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new[] { new KnownPlayerRecord { PlayerKey = "server:76561198000000000", UniqueName = "server", SteamId = 76561198000000000, DisplayName = "Test player", LastSeenUtc = DateTimeOffset.UtcNow } }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var players = new KnownPlayerCatalog(NullLogger<KnownPlayerCatalog>.Instance);
        context.Services.AddSingleton(players);
        context.Services.AddSingleton(new ClusterCatalog(NullLogger<ClusterCatalog>.Instance, new ConfigurationBuilder().Build()));
        context.Services.AddSingleton(new ClusterPlayerService(null!, null!, players, NullLogger<ClusterPlayerService>.Instance));
        context.Services.AddSingleton(new ClusterCommandService(null!, null!, null!, null!));
        var page = context.Render<Quasar.Client.Components.PlayersView>();
        Assert.DoesNotContain("Player actions", page.Markup);
        Assert.DoesNotContain(page.FindAll("button"), b => b.TextContent.Trim() is "Clean selected server" or "Clean all" or "Save");
    }

    [Fact]
    public async Task ViewerCanQueryLiveEntitiesWithoutReceivingDeleteControls()
    {
        await using var context = Context(browser: true);
        using var clusters = new ClusterCatalog(NullLogger<ClusterCatalog>.Instance, new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Quasar:ClusterCatalogPath"] = Path.Combine(_root, "entity-clusters") }).Build());
        context.Services.AddSingleton(clusters);
        var registry = new AgentRegistry(new KnownPlayerCatalog(NullLogger<KnownPlayerCatalog>.Instance), null!, null!, null!);
        var commands = new List<ServerCommandEnvelope>();
        registry.UpsertHello(new() { AgentId = "agent", UniqueName = "server" }, "connection", (message, _) =>
        {
            var command = message.Command!;
            commands.Add(command);
            registry.UpdateCommandResult(new() { CommandId = command.CommandId, AgentId = "agent", Success = true,
                Payload = JsonSerializer.Serialize(new EntityListResult { TotalCount = 1, TotalEntityCount = 1,
                    Entities = [new() { EntityId = 42, DisplayName = "Test grid", TypeTag = "Grid" }] }, new JsonSerializerOptions(JsonSerializerDefaults.Web)) }, "connection");
            return Task.CompletedTask;
        });
        context.Services.AddSingleton(registry);
        context.Services.AddSingleton(new EntityService(registry));
        context.Services.AddSingleton(QuasarUiPluginCatalog.Create(new ConfigurationBuilder().Build(),
            new HostingEnvironment { ContentRootPath = _root }, loadPluginAssemblies: false));
        var page = context.Render<Quasar.Client.Components.EntitiesView>();
        await page.WaitForAssertionAsync(() => Assert.Contains("Test grid", page.Markup));
        Assert.Equal(ServerCommandType.ListEntities, Assert.Single(commands).CommandType);
        Assert.DoesNotContain("Delete entity", page.Markup);
        Assert.DoesNotContain("Delete selected", page.Markup);
    }

    [Theory]
    [InlineData(QuasarRoles.Viewer, false, false)]
    [InlineData(QuasarRoles.Editor, true, false)]
    [InlineData(QuasarRoles.Admin, true, true)]
    public async Task DefaultPoliciesKeepViewingSeparateFromEditing(string role, bool canEdit, bool canAdmin)
    {
        using var services = new ServiceCollection().AddLogging().AddAuthorization(Program.ConfigureAuthorizationPolicies).BuildServiceProvider();
        var auth = services.GetRequiredService<IAuthorizationService>();
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, role)], "test"));
        foreach (var policy in new[] { QuasarPolicyNames.CanView, QuasarPolicyNames.ClusterQuery })
            Assert.True((await auth.AuthorizeAsync(user, null, policy)).Succeeded);
        foreach (var policy in new[] { QuasarPolicyNames.CanEditConfigs, QuasarPolicyNames.CanEditServers, QuasarPolicyNames.CanControlServers, QuasarPolicyNames.CanManageDiscord, QuasarPolicyNames.CanManageAppearance, QuasarPolicyNames.ClusterManage })
            Assert.Equal(canEdit, (await auth.AuthorizeAsync(user, null, policy)).Succeeded);
        foreach (var policy in new[] { QuasarPolicyNames.CanManageSecurity, QuasarPolicyNames.CanShutdownQuasar })
            Assert.Equal(canAdmin, (await auth.AuthorizeAsync(user, null, policy)).Succeeded);
        Assert.False((await auth.AuthorizeAsync(new ClaimsPrincipal(new ClaimsIdentity()), null, QuasarPolicyNames.CanView)).Succeeded);
    }

    [Fact]
    public async Task ViewerCannotSubmitPluginChangesThroughTheBrowserOperation()
    {
        await using var context = new OperationsBrowserContext();
        var auth = context.AddAuthorization();
        auth.SetAuthorized("viewer"); auth.SetPolicies(QuasarPolicyNames.CanView);
        var js = context.Services.GetRequiredService<Microsoft.JSInterop.IJSRuntime>();
        var denied = await Assert.ThrowsAsync<Microsoft.JSInterop.JSException>(async () =>
            await js.InvokeAsync<bool>("quasarSdk.uploadJson", ["quasar.core", "liveplugins.apply", new { }, "{}"]));
        Assert.Contains("Permission denied", denied.Message);
    }

    public void Dispose()
    {
        _cache.SetValue(null, _previous);
        TestDirectory.Delete(_root);
    }
}
