using System.Collections;
using System.Reflection;
using System.Text.Json;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Quasar.Client;
using Quasar.Client.Components;
using Quasar.Client.Configs;
using Quasar.Client.Fleet;
using Quasar.Client.Operations;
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

// The Simple mode pages, over the real operations and catalogs.
public sealed partial class ControlModeTests
{
    [Fact]
    public async Task OneFormCreatesTheServerItsSettingsAndTheSimpleTarget()
    {
        await using var context = PageContext();
        await context.Services.GetRequiredService<ControlModeService>().SaveAsync(new(ControlModes.Simple));
        bool created = false;
        var page = context.Render<SimpleSetup>(p => p.Add(c => c.Created, () => { created = true; }));
        await Click(page, "Server folder");
        await Text(page, "Server name", "Мой Server");
        await ReadWorldAsync(page, "Moon");
        // Reading the world never replaces the name the admin typed.
        Assert.Equal("Мой Server", Field(page, "Server name").Instance.Value);
        Assert.DoesNotContain("Server ID", page.Markup);
        Assert.DoesNotContain("profile", page.Markup, StringComparison.OrdinalIgnoreCase);
        await Click(page, "Create server");
        await page.WaitForAssertionAsync(() => Assert.True(created));

        var server = Assert.Single(context.Services.GetRequiredService<DedicatedServerCatalog>().GetServers());
        Assert.Equal(("Мой Server", "Moon", DedicatedServerGoalState.Off), (server.DisplayName, server.WorldSaveName, server.GoalState));
        Assert.All(server.UniqueName, c => Assert.True(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
        Assert.Equal("Мой Server settings", Assert.Single(context.Services.GetRequiredService<QuasarConfigProfileCatalog>().GetProfiles()).Name);
        Assert.Empty(context.Services.GetRequiredService<QuasarWorldTemplateCatalog>().GetTemplates());
        Assert.Equal(server.UniqueName, (await Read(context)).Target!.Id);
    }

    [Fact]
    public async Task PreparedClusterSettingsDoNotHideTheServerForm()
    {
        await using var context = PageContext();
        await context.Services.GetRequiredService<ControlModeService>().SaveAsync(new(ControlModes.Simple));
        // Opening the guided setup is enough to save them.
        var drafts = context.Services.GetRequiredService<ClusterSetupDraftStore>();
        drafts.Save(new("io", "Io", "", "", "", 28000, 1, true, []), 0, "admin");
        var page = context.Render<Home>();
        await page.WaitForAssertionAsync(() => Assert.Single(page.FindComponents<SimpleSetup>()));
        Assert.Contains("Continue cluster setup", page.Markup);
    }

    [Fact]
    public async Task ANameUsedByADeletedServerWorksAgain()
    {
        await using var context = PageContext();
        await context.Services.GetRequiredService<ControlModeService>().SaveAsync(new(ControlModes.Simple));
        var servers = context.Services.GetRequiredService<DedicatedServerCatalog>();
        foreach (var expected in new[] { "moon-base", "moon-base-1" })
        {
            var page = context.Render<SimpleSetup>();
            await Click(page, "Server folder");
            await Text(page, "Server name", "Moon Base");
            await ReadWorldAsync(page, "Moon");
            await Click(page, "Create server");
            await page.WaitForAssertionAsync(() => Assert.Equal(expected, Assert.Single(servers.GetServers()).UniqueName));
            // Deleting keeps the folder with its worlds.
            await servers.DeleteAsync(expected);
            Assert.True(Directory.Exists(Magnetar.Protocol.Runtime.MagnetarPaths.GetQuasarServerDirectory(expected)));
        }
    }

    [Fact]
    public async Task TheIdOfARemovedClusterStaysTaken()
    {
        await using var context = Context();
        await AddCluster(context, "io", "a");
        var clusters = context.Services.GetRequiredService<ClusterCatalog>();
        Assert.True(clusters.IsIdTaken("io"));
        await clusters.DeleteDefinitionAsync(clusters.GetCluster("io")!, default, forget: true);
        Assert.True(clusters.IsIdTaken("io"));
        Assert.False(clusters.IsIdTaken("other"));
    }

    [Theory]
    [InlineData("Survival One", "survival-one")]
    [InlineData("Мир", "server")]
    [InlineData("taken", "taken-1")]
    public void AServerIdIsMadeFromItsName(string name, string id) =>
        Assert.Equal(id, IdentifierSlug.CreateFree(name, "server", taken => taken == "taken"));

    [Fact]
    public void AWorldProfileBecomesRunnableOnACluster()
    {
        var profile = new QuasarConfigProfile { Name = "World" };
        profile.RootSettings.ServerPassword = "secret";
        profile.RootSettings.GroupId = 5;
        profile.RootSettings.Banned.Add(7);
        profile.SessionSettings.OnlineMode = 0;
        profile.SessionSettings.MaxPlayers = 1;
        profile.Plugins.Add(new() { PluginId = "cluster-node" });
        Assert.NotEmpty(QuasarClusterProfileRules.Problems(profile));
        QuasarClusterProfileRules.MakeRunnable(profile);
        Assert.Empty(QuasarClusterProfileRules.Problems(profile));
        Assert.True(profile.ClusterProfile);
        Assert.Contains(profile.Mods, mod => mod.WorkshopId == QuasarClusterProfileRules.MagnetarModId);
    }

    [Fact]
    public async Task ARunningServerNeedsARestartOnlyAfterItsSettingsWereSaved()
    {
        await using var context = PageContext();
        var profiles = context.Services.GetRequiredService<QuasarConfigProfileCatalog>();
        await profiles.UpsertAsync(new() { ConfigProfileId = "shared", Name = "Shared" });
        await AddServer(context, "one", "shared");
        await AddServer(context, "two", "shared", 27017);
        SetRunning(context, "one");
        // The private copy holds the settings the server already runs with.
        Assert.True((await Switch(context, ControlModes.Simple, ControlModes.Server, "one")).ProfileCopied);
        Assert.False((await Read(context)).Target!.RestartNeeded);
        var page = context.Render<SimpleChanges>(p => p.Add(c => c.Target, new("server", "one", "one", "p", true, [])));
        Assert.DoesNotContain("Restart now", page.Markup);

        await profiles.UpsertAsync(profiles.GetProfile(context.Services.GetRequiredService<DedicatedServerCatalog>().GetServer("one")!.ConfigProfileId)!);
        var target = (await Read(context)).Target!;
        Assert.True(target.RestartNeeded);
        page = context.Render<SimpleChanges>(p => p.Add(c => c.Target, target));
        Assert.Contains("Saved settings apply after a restart", page.Markup);
        Assert.Contains("Restart now", page.Markup);
    }

    [Fact]
    public async Task SettingsPagesShowTheirOwnPartOfTheTargetsSettings()
    {
        await using var context = PageContext();
        await SeedOwnServerAsync(context);
        var settings = context.Render<ServerSettings>();
        await settings.WaitForAssertionAsync(() => Assert.Contains("Save settings", settings.Markup));
        Assert.Equal("Settings", settings.Find("h1").TextContent);
        Assert.Contains("Common settings", settings.Markup);
        Assert.Contains("Max Players", settings.Markup);
        // Runs only while the server is running.
        Assert.DoesNotContain("Save and restart", settings.Markup);
        Assert.DoesNotContain("profile", string.Join(" ", settings.FindAll("button").Select(b => b.TextContent)), StringComparison.OrdinalIgnoreCase);
        Assert.Single(settings.FindComponents<ServerIdentityForm>());

        var mods = context.Render<ServerMods>();
        await mods.WaitForAssertionAsync(() => Assert.Contains("Own mod", mods.Markup));
        Assert.DoesNotContain("Common settings", mods.Markup);
        Assert.Empty(mods.FindComponents<ServerIdentityForm>());
    }

    [Fact]
    public async Task AClusterDoesNotOfferSettingsItRefuses()
    {
        await using var context = PageContext();
        var profiles = context.Services.GetRequiredService<QuasarConfigProfileCatalog>();
        var profile = new QuasarConfigProfile { ConfigProfileId = "c", Name = "Cluster", ClusterProfile = true };
        profile.SessionSettings.OnlineMode = 1;
        await profiles.UpsertAsync(profile);
        IRenderedComponent<ConfigEditor> Editor() => context.Render<ConfigEditor>(p => p
            .Add(c => c.SingleProfile, true).Add(c => c.Section, ConfigEditor.ConfigSection.World).Add(c => c.InitialProfileId, "c"));
        var editor = Editor();
        Assert.Contains("Max Players", editor.Markup);
        Assert.DoesNotContain("Server Password", editor.Markup);
        // A password that is already set blocks the cluster, so it must stay reachable.
        profile.RootSettings.ServerPassword = "old";
        await profiles.UpsertAsync(profile);
        Assert.Contains("Server Password", Editor().Markup);
    }

    [Fact]
    public async Task TheServerFormSavesOnlyTheServerDefinition()
    {
        await using var context = PageContext();
        await SeedOwnServerAsync(context);
        var servers = context.Services.GetRequiredService<DedicatedServerCatalog>();
        var form = context.Render<ServerIdentityForm>(p => p.Add(c => c.UniqueName, "own"));
        AngleSharp.Dom.IElement Save() => form.FindAll("button").Single(button => button.TextContent.Trim() == "Save server");
        Assert.True(Save().HasAttribute("disabled"));
        await Text(form, "Restart every day at", "25:00");
        Assert.True(Save().HasAttribute("disabled"));
        await Text(form, "Restart every day at", "04:00");
        await Text(form, "Server name", "Renamed");
        await Save().ClickAsync(new());
        Assert.DoesNotContain("role=\"alert\"", form.Markup);
        var saved = servers.GetServer("own")!;
        Assert.Equal(("Renamed", "04:00", "own-settings", "World"), (saved.DisplayName, saved.DailyRestartTimeLocal, saved.ConfigProfileId, saved.WorldSaveName));
        Assert.True(Save().HasAttribute("disabled"));
    }

    [Theory]
    [InlineData("keep", "own-settings")]
    [InlineData("new", null)]
    public async Task ChangingTheWorldKeepsTheOldSaveAndAsksWhichSettingsToUse(string action, string? profile)
    {
        await using var context = PageContext();
        await SeedOwnServerAsync(context);
        var servers = context.Services.GetRequiredService<DedicatedServerCatalog>();
        var old = servers.GetServer("own")!.GetWorldSavePath();
        var page = context.Render<ServerWorld>();
        await page.WaitForAssertionAsync(() => Assert.True(page.Markup.Contains("Current world"), page.Markup));
        await Click(page, "Server folder");
        await ReadWorldAsync(page, "Moon");
        Assert.True(Button(page, "Use this world").HasAttribute("disabled"));
        await page.InvokeAsync(() => page.FindComponents<QuasarSelect<string>>().Single(s => s.Instance.Label == "Settings and mods").Instance.ValueChanged.InvokeAsync(action));
        await Click(page, "Use this world");
        await page.WaitForAssertionAsync(() => Assert.True(servers.GetServer("own")!.WorldSaveName == "Moon", page.Markup));
        Assert.True(File.Exists(Path.Combine(old, "Sandbox.sbc")));
        var used = servers.GetServer("own")!.ConfigProfileId;
        var settings = context.Services.GetRequiredService<QuasarConfigProfileCatalog>().GetProfile(used)!;
        Assert.Equal(profile is not null, used == "own-settings");
        Assert.Equal(profile is null, settings.SessionSettings.MaxPlayers == 9);
        // The Simple pages follow the profile the server uses now.
        Assert.Equal(used, (await Read(context)).Target!.ProfileId);
    }

    [Fact]
    public async Task ARunningServerMustStopBeforeItsWorldChanges()
    {
        await using var context = PageContext();
        await SeedOwnServerAsync(context);
        await context.Services.GetRequiredService<DedicatedServerCatalog>().SetGoalStateAsync("own", DedicatedServerGoalState.On);
        SetRunning(context, "own");
        var page = context.Render<ServerWorld>();
        await page.WaitForAssertionAsync(() => Assert.True(page.Markup.Contains("Stop the server on the Server page"), page.Markup));
        Assert.Empty(page.FindComponents<WorldImportForm>());
    }

    [Fact]
    public async Task SimplePagesExplainThemselvesInAdvancedMode()
    {
        await using var context = PageContext();
        await AddServer(context, "own", "a");
        foreach (var page in new[] { context.Render<ServerWorld>().Markup, context.Render<ServerMods>().Markup })
            Assert.Contains("This page belongs to Simple mode", page);
    }

    [Theory]
    [InlineData(ControlModes.Server, true)]
    [InlineData(ControlModes.Cluster, false)]
    public async Task OnlyAServerHasAWorldPage(string kind, bool world)
    {
        await using var context = PageContext();
        context.Services.AddSingleton(QuasarUiPluginCatalog.Create(new ConfigurationBuilder().Build(),
            new HostingEnvironment { ContentRootPath = _root }, loadPluginAssemblies: false));
        await context.Services.GetRequiredService<ControlModeService>().SaveAsync(new(ControlModes.Simple, kind, "x"));
        var links = context.Render<NavMenu>().FindAll("a").Select(link => link.GetAttribute("href")).ToArray();
        Assert.Contains("server-mods", links);
        Assert.Contains("server-plugins", links);
        Assert.Equal(world, links.Contains("server-world"));
    }

    [Fact]
    public async Task ChatNeverShowsAnotherServer()
    {
        var target = new ControlModeTarget(ControlModes.Server, "own", "Own server", "p", false, []);
        await using var context = new QuasarBunitContext();
        context.Services.AddQuasarUi();
        context.Services.AddScoped<DashboardSdk>();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var auth = context.AddAuthorization();
        auth.SetAuthorized("viewer"); auth.SetPolicies(QuasarPolicyNames.CanView);
        // The server answers with its first connected server when the wanted one is away.
        context.JSInterop.Setup<DashboardChat>(call => call.Arguments.Any(a => Equals(a, "chat.table"))).SetResult(
            new([new("other", "Other server")], 1, "other", true, true, "Other world", 3, 8, false, false, false, false,
                [new(DateTimeOffset.UtcNow, "Someone", "Global", "private to other")], [], []));
        var chat = context.Render<ChatView>(p => p.Add(c => c.Target, target));
        Assert.DoesNotContain("private to other", chat.Markup);
        Assert.DoesNotContain("Other server", chat.Markup);
        Assert.Contains("Chat appears here when the server is running", chat.Markup);
    }

    private static async Task SeedOwnServerAsync(BunitContext context)
    {
        await context.Services.GetRequiredService<QuasarConfigProfileCatalog>().UpsertAsync(new()
        { ConfigProfileId = "own-settings", Name = "Own", Mods = [new() { WorkshopId = 42, DisplayName = "Own mod" }] });
        await AddServer(context, "own", "own-settings");
        var world = context.Services.GetRequiredService<DedicatedServerCatalog>().GetServer("own")!.GetWorldSavePath();
        Directory.CreateDirectory(world);
        await File.WriteAllTextAsync(Path.Combine(world, "Sandbox.sbc"), "<MyObjectBuilder_Checkpoint />");
        await Switch(context, ControlModes.Simple, ControlModes.Server, "own");
    }

    private static void SetRunning(BunitContext context, string id)
    {
        var states = (IDictionary)typeof(DedicatedServerSupervisor).GetField("_states", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(context.Services.GetRequiredService<DedicatedServerSupervisor>())!;
        var type = states.GetType().GetGenericArguments()[1];
        var state = Activator.CreateInstance(type)!;
        void Set(string name, object value) => type.GetProperty(name)!.SetValue(state, value);
        Set("UniqueName", id);
        Set("Definition", context.Services.GetRequiredService<DedicatedServerCatalog>().GetServer(id)!);
        Set("State", DedicatedServerProcessState.Running);
        Set("StartedAtUtc", DateTimeOffset.UtcNow);
        states[id] = state;
    }

    private async Task ReadWorldAsync<T>(IRenderedComponent<T> page, string name) where T : class, IComponent
    {
        string source = Path.Combine(_root, "sources", name);
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "Sandbox.sbc"), "<MyObjectBuilder_Checkpoint />");
        await File.WriteAllTextAsync(Path.Combine(source, "Sandbox_config.sbc"),
            "<MyObjectBuilder_WorldConfiguration><Settings><MaxPlayers>9</MaxPlayers></Settings><Mods /></MyObjectBuilder_WorldConfiguration>");
        await Text(page, "Source folder on Quasar", source);
        await page.InvokeAsync(() => page.FindComponents<QuasarCheckbox>().Single(c => c.Instance.Label?.StartsWith("The source world is stopped") == true).Instance.ValueChanged.InvokeAsync(true));
        await Click(page, "Read world");
        await page.WaitForAssertionAsync(() => Assert.True(page.Markup.Contains("Choose another world"), page.Markup));
    }

    private static AngleSharp.Dom.IElement Button<T>(IRenderedComponent<T> page, string label) where T : class, IComponent =>
        page.FindAll("button").Single(button => button.TextContent.Trim() == label);
    private static Task Click<T>(IRenderedComponent<T> page, string label) where T : class, IComponent => Button(page, label).ClickAsync(new());
    private static IRenderedComponent<QuasarTextField> Field<T>(IRenderedComponent<T> page, string label) where T : class, IComponent =>
        page.FindComponents<QuasarTextField>().Single(field => field.Instance.Label == label);
    private static Task Text<T>(IRenderedComponent<T> page, string label, string value) where T : class, IComponent =>
        page.InvokeAsync(() => Field(page, label).Instance.ValueChanged.InvokeAsync(value));

    private OperationsBrowserContext PageContext()
    {
        var context = Context();
        context.Services.AddSingleton(new FileBrowserService());
        context.Services.AddSingleton(new WorldTemplateImportLocationService(new()));
        context.Services.AddSingleton<Quasar.Services.Plugins.DashboardWorldStaging>();
        var devFolders = new QuasarDevFolderCatalog(NullLogger<QuasarDevFolderCatalog>.Instance);
        var hubs = new QuasarPluginHubCatalog(NullLogger<QuasarPluginHubCatalog>.Instance);
        var steam = new SteamWorkshopCredentialsCatalog(NullLogger<SteamWorkshopCredentialsCatalog>.Instance, new EphemeralDataProtectionProvider());
        context.Services.AddSingleton(devFolders);
        context.Services.AddSingleton(hubs);
        context.Services.AddSingleton(steam);
        context.Services.AddSingleton(new QuasarPluginCatalogService(NullLogger<QuasarPluginCatalogService>.Instance, null!, devFolders, hubs));
        context.Services.AddSingleton(new QuasarWorkshopModResolver(new(), steam, null!, NullLogger<QuasarWorkshopModResolver>.Instance));
        return context;
    }
}
