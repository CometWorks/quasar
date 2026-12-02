using Quasar.Client.Ui;
using System.Reflection;
using Bunit;
using Bunit.TestDoubles;
using Magnetar.Protocol.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Client;
using Quasar.Client.Components;
using Quasar.Client.Fleet;
using Quasar.Components.Shared;
using Quasar.Models;
using Quasar.Services;
using Quasar.Services.Auth;
using Quasar.Services.Backup;
using Xunit;

namespace Quasar.Tests;

[Collection("Exact server creation")]
public sealed class WorldImportUiTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "quasar-world-ui-" + Guid.NewGuid().ToString("N"));
    private readonly FieldInfo _cache = typeof(MagnetarPaths).GetField("_cachedQuasarDirectory", BindingFlags.NonPublic | BindingFlags.Static)!;
    private readonly object? _previous;
    public WorldImportUiTests() { _previous = _cache.GetValue(null); _cache.SetValue(null, _root); }

    [Fact]
    public async Task FolderDialogRequiresProfileChoiceThenCommitsAndCleansStaging()
    {
        await using var context = await ContextAsync();
        var servers = context.Services.GetRequiredService<DedicatedServerCatalog>();
        var inventory = await context.Services.GetRequiredService<DashboardSdk>().RequestAsync<WorldInventory>("worlds.inventory");
        var form = context.Render<WorldImportForm>(p => p.Add(c => c.Inventory, inventory).Add(c => c.Server, inventory.Servers.Single()));
        string source = Path.Combine(_root, "source"); Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "Sandbox.sbc"), "<MyObjectBuilder_Checkpoint />");
        await form.Find("input[type=text]").ChangeAsync(new() { Value = source });
        await form.Find("input[type=checkbox]").ChangeAsync(new() { Value = true });
        await form.FindAll("button").Single(button => button.TextContent.Trim() == "Read world").ClickAsync();
        var commit = () => form.FindAll("button").Single(button => button.TextContent.Trim() == "Import and select save");
        Assert.True(commit().HasAttribute("disabled"));
        await form.FindComponent<QuasarTextField>().InvokeAsync(() => form.FindComponent<QuasarTextField>().Instance.ValueChanged.InvokeAsync("New"));
        await form.InvokeAsync(() => form.FindComponent<QuasarSelect<string>>().Instance.ValueChanged.InvokeAsync("keep"));
        await commit().ClickAsync();
        Assert.Equal("New", servers.GetServer("target")!.WorldSaveName);
        await form.WaitForAssertionAsync(() => Assert.Empty(Directory.GetDirectories(DedicatedServerPathResolver.Resolve(servers.GetServer("target")!).SavesPath, ".world-import-*")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorldsActionImportsThroughBothDestinationChoices(bool createServer)
    {
        await using var context = await ContextAsync(seedServer: !createServer);
        var host = context.Render<QuasarDialogHost>();
        var library = context.Render<WorldLibrary>();
        var servers = context.Services.GetRequiredService<DedicatedServerCatalog>();
        var profiles = context.Services.GetRequiredService<QuasarConfigProfileCatalog>();
        var templates = context.Services.GetRequiredService<QuasarWorldTemplateCatalog>();
        string source = Path.Combine(_root, "Imported");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "Sandbox.sbc"), "<MyObjectBuilder_Checkpoint />");

        Task open = library.FindAll("button").Single(button => button.TextContent.Trim() == "Import world to server...").ClickAsync();
        await host.WaitForAssertionAsync(() => Assert.Contains("Step 1 of 3", host.Markup));
        await Button(createServer ? "New server" : "Existing server").ClickAsync();
        if (!createServer) await Select("Target server", "Target server (Stopped)");
        await Button("Next").ClickAsync();
        Assert.Contains("Step 2 of 3", host.Markup);
        await ReadSourceAsync();
        Assert.Contains("Step 3 of 3", host.Markup);
        Assert.Equal(createServer ? 0 : 1, servers.GetServers().Count);
        if (createServer)
        {
            await host.InvokeAsync(() => TextField("Server name").Instance.ValueChanged.InvokeAsync("Kept name"));
            await Select("Configuration", "Create a profile with default settings");
            await Button("Back").ClickAsync();
            Assert.Contains("Step 2 of 3", host.Markup);
            Assert.Empty(Directory.GetDirectories(MagnetarPaths.GetQuasarServersDirectory(), ".world-import-*"));
            // Back to Destination and forward again keeps the source folder.
            await Button("Back").ClickAsync();
            Assert.Contains("Step 1 of 3", host.Markup);
            await Button("Next").ClickAsync();
            Assert.Equal(source, host.Find("input[type=text]").GetAttribute("value"));
            await ReadSourceAsync();
            // Reading the same world again keeps what was entered for it.
            Assert.Equal("Kept name", TextField("Server name").Instance.Value);
            Assert.Equal("default", host.FindComponents<QuasarSelect<string>>().Single(field => field.Instance.Label == "Configuration").Instance.Value);
            await host.InvokeAsync(() => TextField("Server name").Instance.ValueChanged.InvokeAsync("Imported"));
        }
        else await Select("Configuration", "Keep current profile (Current profile)");

        await Button(createServer ? "Create server and import" : "Import and select save").ClickAsync();
        await open;
        var updated = Assert.Single(servers.GetServers());
        Assert.Equal("Imported", updated.WorldSaveName);
        Assert.Equal(DedicatedServerGoalState.Off, updated.GoalState);
        Assert.False(updated.AutoStart);
        Assert.True(File.Exists(Path.Combine(updated.GetWorldSavePath(), "Sandbox.sbc")));
        Assert.True(File.Exists(Path.Combine(source, "Sandbox.sbc")));
        Assert.Equal(createServer ? "Imported Config" : "Current profile", profiles.GetProfile(updated.ConfigProfileId)?.Name);
        Assert.Empty(templates.GetTemplates());
        Assert.Contains("Imported", library.Markup);

        AngleSharp.Dom.IElement Button(string label) => host.FindAll("button").Single(button => button.TextContent.Trim() == label);
        IRenderedComponent<QuasarTextField> TextField(string label) => host.FindComponents<QuasarTextField>().Single(field => field.Instance.Label == label);
        async Task ReadSourceAsync()
        {
            await host.Find("input[type=text]").ChangeAsync(new() { Value = source });
            await host.Find("input[type=checkbox]").ChangeAsync(new() { Value = true });
            await Button("Read world").ClickAsync();
        }

        async Task Select(string label, string choice)
        {
            var select = host.FindComponents<QuasarSelect<string>>().Single(field => field.Instance.Label == label).Find("select");
            string value = select.QuerySelectorAll("option").Single(option => option.TextContent.Trim() == choice).GetAttribute("value")!;
            await select.ChangeAsync(new() { Value = value });
        }
    }

    private async Task<BunitContext> ContextAsync(bool seedServer = true)
    {
        var context = new OperationsBrowserContext();
        context.Services.AddQuasarUi(); context.JSInterop.Mode = JSRuntimeMode.Loose;
        var auth = context.AddAuthorization(); auth.SetAuthorized("editor");
        auth.SetClaims(new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, "editor")); auth.SetPolicies(QuasarPolicyNames.CanView, QuasarPolicyNames.CanEditServers, QuasarPolicyNames.CanEditConfigs);
        context.Services.AddSingleton(new QuasarRoleMapper(new QuasarAuthOptions(), null!));
        var maintenance = new ServerRestoreCoordinator();
        var servers = new DedicatedServerCatalog(NullLogger<DedicatedServerCatalog>.Instance, maintenance);
        var profiles = new QuasarConfigProfileCatalog(NullLogger<QuasarConfigProfileCatalog>.Instance);
        if (seedServer)
        {
            await profiles.UpsertAsync(new() { ConfigProfileId = "profile", Name = "Current profile" });
            await servers.UpsertAsync(new() { UniqueName = "target", DisplayName = "Target server", WorldSaveName = "Old", ConfigProfileId = "profile" });
        }
        var supervisor = new DedicatedServerSupervisor(servers, new AgentRegistry(null!, null!, null!, null!), null!, null!, null!, new(), maintenance, NullLogger<DedicatedServerSupervisor>.Instance);
        context.Services.AddSingleton(servers); context.Services.AddSingleton(profiles); context.Services.AddSingleton(supervisor);
        context.Services.AddSingleton(new WebServiceOptions());
        context.Services.AddSingleton(maintenance); context.Services.AddSingleton<ServerWorldImportService>();
        context.Services.AddSingleton(new WorldTemplateImportLocationService(new()));
        context.Services.AddSingleton(new QuasarWorldTemplateCatalog(NullLogger<QuasarWorldTemplateCatalog>.Instance));
        context.Services.AddSingleton(new QuasarWorkshopModResolver(new(), null!, null!, NullLogger<QuasarWorkshopModResolver>.Instance));
        var options = new ManagedRuntimeOptions();
        var resolver = new ManagedDedicatedServerRuntimeResolver(NullLogger<ManagedDedicatedServerRuntimeResolver>.Instance, null!, options, null!, null!);
        context.Services.AddSingleton(new ManagedRuntimeWarmupService(resolver, NullLogger<ManagedRuntimeWarmupService>.Instance));
        return context;
    }

    [Fact]
    public async Task TemplateWizardRetainsStagedInputAcrossConfigurationStep()
    {
        await using var context = await ContextAsync();
        var inventory = await context.Services.GetRequiredService<DashboardSdk>().RequestAsync<WorldInventory>("worlds.inventory");
        var form = context.Render<WorldImportForm>(p => p.Add(c => c.Inventory, inventory));
        await form.FindAll("button").Single(button => button.TextContent.Trim() == "Server folder").ClickAsync();
        string source = Path.Combine(_root, "source"); Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "Sandbox.sbc"), "<MyObjectBuilder_Checkpoint />");
        await form.Find("input[type=text]").ChangeAsync(new() { Value = source });
        await form.Find("input[type=checkbox]").ChangeAsync(new() { Value = true });
        await form.FindAll("button").Single(button => button.TextContent.Trim() == "Read world").ClickAsync();
        await form.InvokeAsync(() => form.FindComponents<QuasarTextField>().Single(f => f.Instance.Label == "Template name").Instance.ValueChanged.InvokeAsync("Reusable world"));
        Assert.Contains("Configuration", form.Markup);
        await form.FindAll("button").Single(button => button.TextContent.Trim() == "Create world template").ClickAsync();
        var templates = context.Services.GetRequiredService<QuasarWorldTemplateCatalog>();
        Assert.Equal("Reusable world", Assert.Single(templates.GetTemplates()).Name);
    }

    public void Dispose()
    {
        _cache.SetValue(null, _previous);
        TestDirectory.Delete(_root);
    }
}
