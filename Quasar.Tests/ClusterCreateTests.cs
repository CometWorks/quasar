using Quasar.Client.Ui;
using Quasar.Ui;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Bunit;
using Bunit.TestDoubles;
using Magnetar.Protocol.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Components.Pages;
using Quasar.Components.Shared;
using Quasar.Models;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.JSInterop;
using Quasar.Client;
using Quasar.Client.Components;
using Quasar.Client.Fleet;
using Quasar.Plugin.Abstractions.Operations;
using Quasar.Services.Plugins;
using Quasar.Services;
using Quasar.Services.Auth;
using Quasar.Services.Backup;
using Quasar.Services.PluginSdk;
using Xunit;

namespace Quasar.Tests;

[Collection("Exact server creation")]
public sealed class ClusterCreateTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cluster-create-" + Guid.NewGuid());
    private readonly FieldInfo _cache = typeof(MagnetarPaths).GetField("_cachedQuasarDirectory", BindingFlags.NonPublic | BindingFlags.Static)!;
    private readonly object? _previousRoot;

    public ClusterCreateTests()
    {
        _previousRoot = _cache.GetValue(null);
        _cache.SetValue(null, _root);
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public async Task InlineEnrollmentWaitsForConnectionAndPreservesClusterSettings()
    {
        await using var context = CreateContext();
        var page = context.Render<SetupCluster>();
        Assert.Equal(0, ActiveStep(page));
        Assert.True(Button(page, "Continue to cluster configuration").Instance.Disabled);
        Assert.True(page.FindAll(".quasar-step-header")[1].HasAttribute("disabled"));
        Assert.Equal(new[] { "Step 1/2", "Step 2/2" }, page.FindAll(".quasar-step-count").Select(count => count.TextContent));
        var enrollment = page.FindComponent<HostEnrollmentForm>();
        var methods = enrollment.FindComponents<QuasarSelect<string>>().Single(c => c.Instance.Label == "Installation method");
        await page.InvokeAsync(() => methods.Instance.ValueChanged.InvokeAsync("command"));
        await Button(page, "Generate enrollment command").Find("button").ClickAsync();
        var host = Assert.Single(context.Services.GetRequiredService<ClusterHostCatalog>().GetAll());
        Assert.Matches("^host-machine-[a-f0-9]{12}$", host.Name);
        Assert.Equal(host.Name, host.Id);
        Assert.True(Button(page, "Continue to cluster configuration").Instance.Disabled);

        // Exercise the authenticated enrollment channel without starting the Quasar worker.
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(context.Services.GetRequiredService<ClusterHostCatalog>());
        builder.Services.AddSingleton(context.Services.GetRequiredService<ClusterHostTunnels>());
        builder.Services.AddSingleton(context.Services.GetRequiredService<ClusterHostInstaller>());
        await using var app = builder.Build();
        app.UseWebSockets();
        app.MapClusterHostEnrollmentApi();
        await app.StartAsync();
        using var control = new ClientWebSocket();
        control.Options.SetRequestHeader("Authorization", "Bearer " + context.Services.GetRequiredService<ClusterCredentialStore>().Resolve(host.CredentialReference));
        await control.ConnectAsync(new UriBuilder(new Uri(new Uri(app.Urls.Single()), $"/api/v1/hosts/{host.Id}/connect")) { Scheme = "ws" }.Uri, default);
        await page.WaitForAssertionAsync(() => Assert.False(Button(page, "Continue to cluster configuration").Instance.Disabled), TimeSpan.FromSeconds(6));
        Assert.True(page.FindComponents<QuasarDisclosure>().Single(c => c.Instance.Summary == "Add host machine").Instance.Open);
        await Button(page, "Continue to cluster configuration").Find("button").ClickAsync();
        Assert.Equal(1, ActiveStep(page));
        Assert.True(Button(page, "Create and deploy cluster").Instance.Disabled);
        var id = page.FindComponents<QuasarTextField>().Single(c => c.Instance.Label == "Cluster ID" && c.Instance.Hint?.Contains("Removed IDs") == true);
        await page.InvokeAsync(() => id.Instance.ValueChanged.InvokeAsync("my-cluster"));
        await Button(page, "Back to host enrollment").Find("button").ClickAsync();
        Assert.Same(enrollment.Instance, page.FindComponent<HostEnrollmentForm>().Instance);
        await Button(page, "Continue to cluster configuration").Find("button").ClickAsync();
        Assert.Equal("my-cluster", page.FindComponents<QuasarTextField>().Single(c => c.Instance.Label == "Cluster ID" && c.Instance.Hint?.Contains("Removed IDs") == true).Instance.Value);
        Assert.Equal("http://localhost/clusters/new", context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri);
        await control.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", default);
        await app.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task SetupSettingsAreOneSharedDraftForEveryAdmin()
    {
        await using var context = CreateContext();
        await context.Services.GetRequiredService<QuasarConfigProfileCatalog>().UpsertAsync(new() { ConfigProfileId = "kept", Name = "Kept", ClusterProfile = true });
        var drafts = context.Services.GetRequiredService<ClusterSetupDraftStore>();
        Assert.True(drafts.Save(new("drafted", "Drafted cluster", "", "kept", "", 29000, 3, false, []), 0, "Jack").Saved);
        var page = context.Render<SetupCluster>();
        Assert.Equal("drafted", ClusterIdField(page).Instance.Value);
        Assert.Equal("Drafted cluster", ServerNameField(page).Instance.Value);
        Assert.Equal("kept", page.FindComponents<QuasarSelect<string>>().Single(c => c.Instance.Label == "Configuration profile").Instance.Value);
        Assert.Equal(29000, page.FindComponents<QuasarNumberField<int>>().Single(c => c.Instance.Label == "Public server port").Instance.Value);
        Assert.Equal(3, page.FindComponents<QuasarNumberField<int>>().Single(c => c.Instance.Label == "Hot spares").Instance.Value);
        Assert.Contains("Last changed by Jack", page.Markup);

        // This admin's change reaches the server, and another admin's later change reaches this page.
        await page.InvokeAsync(() => ServerNameField(page).Instance.ValueChanged.InvokeAsync("Renamed cluster"));
        await page.WaitForAssertionAsync(() => Assert.Equal("Renamed cluster", drafts.Get()!.Name));
        var current = drafts.Get()!;
        Assert.True(drafts.Save(current with { Name = "Other admin's name" }, current.Revision, "Jill").Saved);
        await page.WaitForAssertionAsync(() =>
        {
            Assert.Equal("Other admin's name", ServerNameField(page).Instance.Value);
            Assert.Contains("Last changed by Jill", page.Markup);
        }, TimeSpan.FromSeconds(6));

        // A save based on an older revision does not overwrite the newer one.
        var stale = drafts.Save(current with { Name = "Stale" }, current.Revision, "Jack");
        Assert.False(stale.Saved);
        Assert.Equal("Other admin's name", stale.Draft!.Name);
    }

    [Fact]
    public async Task UnfinishedSetupOpensForEveryAdminAndBlocksANewOneUntilDiscarded()
    {
        await using var context = CreateContext();
        var dialogs = context.Render<QuasarDialogHost>();
        var hosts = context.Services.GetRequiredService<ClusterHostCatalog>();
        await hosts.RegisterAsync("host-1", "One", "127.0.0.1", 18400, default);
        var request = new ClusterSetupRequest("first", "First", "world", "profile", "host-1", 28000, [new("host-1", 2)]);
        string work = Path.Combine(_root, "ClusterSetup/first");
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(work, "request.json"), JsonSerializer.Serialize(request, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        File.WriteAllText(Path.Combine(work, "status.json"), JsonSerializer.Serialize(new ClusterSetupStatus(request, "Setup interrupted",
            "Host machine One is offline.", DateTimeOffset.UtcNow, "Checking cluster hosts"), new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        // Without a resume link the page opens the unfinished setup instead of a new one.
        var page = context.Render<SetupCluster>();
        Assert.Equal("first", ClusterIdField(page).Instance.Value);
        Assert.True(ClusterIdField(page).Instance.Disabled);
        Assert.Contains("Host machine One is offline.", page.Markup);

        // The server refuses a second setup, whichever page sends it.
        var other = request with { UniqueName = "second", DisplayName = "Second" };
        var refused = await Assert.ThrowsAsync<JSException>(() => context.Services.GetRequiredService<DashboardSdk>()
            .RequestAsync<bool>("cluster.setup.deploy", new SetupSubmission(other, Guid.NewGuid()), default));
        Assert.Contains("'First' (first) has not finished", refused.Message);

        var discarding = Button(page, "Discard setup").Find("button").ClickAsync();
        await dialogs.WaitForAssertionAsync(() => Assert.Contains("Discard cluster setup?", dialogs.Markup));
        await dialogs.FindAll("button").Single(b => b.TextContent.Trim() == "Discard setup").ClickAsync();
        await discarding;
        // Never registered, so nothing reached a host machine: the workspace goes and the ID is free again.
        Assert.False(Directory.Exists(work));
        await page.WaitForAssertionAsync(() => Assert.Contains("The cluster ID first can be used again.", page.Markup));
        Assert.False(ClusterIdField(page).Instance.Disabled);
        Assert.NotEqual("first", ClusterIdField(page).Instance.Value);
    }

    [Fact]
    public async Task DiscardingARegisteredSetupKeepsTheRegistrationAndCannotBeResumed()
    {
        await using var context = CreateContext();
        var request = new ClusterSetupRequest("registered", "Registered", "world", "profile", "host-1", 28000, [new("host-1", 2)]);
        string work = Path.Combine(_root, "ClusterSetup/registered");
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(work, "status.json"), JsonSerializer.Serialize(new ClusterSetupStatus(request, "Setup interrupted",
            "Transfer failed.", DateTimeOffset.UtcNow), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        await context.Services.GetRequiredService<ClusterCatalog>().CreateAsync(new("registered", "Registered", "http://127.0.0.1:28016", "ADMIN"), default);
        var sdk = context.Services.GetRequiredService<DashboardSdk>();

        Assert.False(await sdk.RequestAsync<bool>("cluster.setup.discard", new SetupLookup("registered"), default));
        var setup = context.Services.GetRequiredService<ClusterSetupService>();
        Assert.Equal(ClusterSetupService.DiscardedPhase, setup.GetStatus("registered")!.Phase);
        Assert.Empty(setup.GetUnfinished());
        Assert.NotNull(context.Services.GetRequiredService<ClusterCatalog>().GetCluster("registered"));
        // A finished or missing setup has nothing to discard.
        var missing = await Assert.ThrowsAsync<JSException>(() => sdk.RequestAsync<bool>("cluster.setup.discard", new SetupLookup("missing"), default));
        Assert.Contains("no unfinished setup", missing.Message);
    }

    [Fact]
    public async Task DefaultPluginsAreOnForANewClusterAndNameWhatTheProfileLacks()
    {
        await using var context = CreateContext();
        var dialogs = context.Render<QuasarDialogHost>();
        await context.Services.GetRequiredService<QuasarConfigProfileCatalog>().UpsertAsync(new() { ConfigProfileId = "half", Name = "Half",
            Plugins = [new() { PluginId = QuasarDefaultPlugins.BugfixesPluginId, DisplayName = "Bugfixes" }] });
        var page = context.Render<SetupCluster>();
        var option = page.FindComponents<QuasarCheckbox>().Single(c => c.Instance.Label?.Contains("Bugfixes and Performance") == true);
        Assert.True(option.Instance.Value);
        await page.InvokeAsync(() => page.FindComponents<QuasarSelect<string>>().Single(c => c.Instance.Label == "Configuration profile").Instance.ValueChanged.InvokeAsync("half"));
        var disabling = option.Find("input").ChangeAsync(new ChangeEventArgs { Value = false });
        await dialogs.WaitForAssertionAsync(() => Assert.Contains("Skip recommended server plugins?", dialogs.Markup));
        await dialogs.FindAll("button").Single(b => b.TextContent.Trim() == "Keep enabled").ClickAsync();
        await disabling;
        Assert.True(option.Instance.Value);
        Assert.True(option.Find("input").HasAttribute("checked"));

        disabling = option.Find("input").ChangeAsync(new ChangeEventArgs { Value = false });
        await dialogs.WaitForAssertionAsync(() => Assert.Contains("Skip recommended server plugins?", dialogs.Markup));
        await dialogs.FindAll("button").Single(b => b.TextContent.Trim() == "Skip recommended plugins").ClickAsync();
        await disabling;
        Assert.False(option.Instance.Value);
        Assert.Single(context.Services.GetRequiredService<QuasarConfigProfileCatalog>().GetProfile("half")!.Plugins);
        await option.Find("input").ChangeAsync(new ChangeEventArgs { Value = true });
        Assert.True(option.Instance.Value);
    }

    [Fact]
    public async Task SkippingDefaultAdditionsDoesNotWarnWhenBothPluginsAreAlreadySelected()
    {
        await using var context = CreateContext();
        var dialogs = context.Render<QuasarDialogHost>();
        var profile = new QuasarConfigProfile { ConfigProfileId = "full", Name = "Full", ClusterProfile = true };
        QuasarDefaultPlugins.Apply(profile, true);
        await context.Services.GetRequiredService<QuasarConfigProfileCatalog>().UpsertAsync(profile);
        var page = context.Render<SetupCluster>();
        await page.InvokeAsync(() => page.FindComponents<QuasarSelect<string>>().Single(c => c.Instance.Label == "Configuration profile").Instance.ValueChanged.InvokeAsync("full"));
        var option = page.FindComponents<QuasarCheckbox>().Single(c => c.Instance.Label?.Contains("Bugfixes and Performance") == true);
        await option.Find("input").ChangeAsync(new ChangeEventArgs { Value = false });
        Assert.False(option.Instance.Value);
        Assert.DoesNotContain("Skip recommended server plugins?", dialogs.Markup);
        Assert.Equal(2, context.Services.GetRequiredService<QuasarConfigProfileCatalog>().GetProfile("full")!.Plugins.Count);
    }

    [Fact]
    public async Task EnrollmentRequiresSecurityPermissionAndStandaloneFormIssuesCommand()
    {
        await using var context = CreateContext(securityAdmin: false);
        var page = context.Render<SetupCluster>();
        Assert.Empty(page.FindComponents<HostEnrollmentForm>());

        context.Services.GetRequiredService<BunitAuthorizationContext>().SetPolicies(QuasarPolicyNames.ClusterManage, QuasarPolicyNames.CanManageSecurity);
        var standalone = context.Render<HostEnrollmentForm>();
        await standalone.FindComponents<QuasarButton>().Single(b => b.Markup.Contains("Generate enrollment command")).Find("button").ClickAsync();
        Assert.Single(context.Services.GetRequiredService<ClusterHostCatalog>().GetAll());
    }

    [Fact]
    public async Task ResumeOpensBoundConfigurationEvenWhenHostIsOffline()
    {
        await using var context = CreateContext();
        var hosts = context.Services.GetRequiredService<ClusterHostCatalog>();
        await hosts.RegisterAsync("host-1", "One", "127.0.0.1", 18400, default);
        var request = new ClusterSetupRequest("resume", "Resume", "world", "profile", "host-1", 28000, [new("host-1", 2)]);
        string work = Path.Combine(_root, "ClusterSetup/resume");
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(work, "status.json"), JsonSerializer.Serialize(new ClusterSetupStatus(request, "Setup interrupted",
            "Changed: Package/cli/cluster.py\n  Expected: SHA-256 approved\n  Actual: SHA-256 changed", DateTimeOffset.UtcNow,
            "Verifying the pinned deployment installation"), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("/clusters/new?resume=resume");
        var page = context.Render<SetupCluster>(p => p.Add(c => c.Resume, "resume"));
        Assert.Equal(1, ActiveStep(page));
        Assert.True(Button(page, "Resume setup").Instance.Disabled);
        Assert.Contains("Changed: Package/cli/cluster.py", page.Markup);
        Assert.Contains("Expected: SHA-256 approved", page.Markup);
        Assert.True(page.FindComponents<QuasarTextField>().Single(c => c.Instance.Label == "Cluster ID" && c.Instance.Hint?.Contains("Removed IDs") == true).Instance.Disabled);
        await Button(page, "Back to host enrollment").Find("button").ClickAsync();
        Assert.Single(page.FindComponents<HostEnrollmentForm>());
    }

    [Fact]
    public async Task BlankNamesRefillAndAreSavedWithoutChangingChosenIds()
    {
        await using var context = CreateContext();
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("/clusters/new?register=true");
        var page = context.Render<SetupCluster>(p => p.Add(c => c.Register, true));
        Assert.Equal(1, ActiveTab(page));
        var registration = page.FindComponents<QuasarTabPanel>().Single(c => c.Instance.Title == "Register existing cluster (advanced)");
        var name = registration.FindComponents<QuasarTextField>().Single(c => c.Instance.Label == "Server name");
        Assert.Matches("^cluster-[a-f0-9]{12}$", name.Instance.Value);
        await page.FindAll("[role=tab]")[0].ClickAsync();
        await page.InvokeAsync(() => registration.FindComponents<QuasarTextField>().Single(c => c.Instance.Label == "Cluster ID").Instance.ValueChanged.InvokeAsync("chosen-id"));
        Assert.Equal(0, ActiveTab(page));
        await page.FindAll("[role=tab]")[1].ClickAsync();
        await page.InvokeAsync(() => name.Instance.ValueChanged.InvokeAsync(""));
        await page.InvokeAsync(() => name.Instance.OnBlur.InvokeAsync(new()));
        string suggested = name.Instance.Value!;
        Assert.Matches("^cluster-[a-f0-9]{12}$", suggested);
        await page.InvokeAsync(() => registration.FindComponents<QuasarTextField>().Single(c => c.Instance.Label == "Cluster Registry admin URL").Instance.ValueChanged.InvokeAsync("http://10.1.0.1:28016"));
        await page.InvokeAsync(() => registration.FindComponents<QuasarTextField>().Single(c => c.Instance.Label == "Admin token environment variable name").Instance.ValueChanged.InvokeAsync("ADMIN"));
        await Button(page, "Register existing cluster").Find("button").ClickAsync();
        Assert.Equal(suggested, context.Services.GetRequiredService<ClusterCatalog>().GetCluster("chosen-id")!.DisplayName);
    }

    [Fact]
    public async Task ClearingHostMachineNameSavesGeneratedSuggestionAndKeepsId()
    {
        await using var context = CreateContext();
        var page = context.Render<SetupCluster>();
        var enrollment = page.FindComponent<HostEnrollmentForm>();
        var fields = enrollment.FindComponents<QuasarTextField>();
        var name = fields.Single(c => c.Instance.Label == "Host machine name");
        await page.InvokeAsync(() => fields.Single(c => c.Instance.Label == "Host machine ID").Instance.ValueChanged.InvokeAsync("chosen-host"));
        await page.InvokeAsync(() => name.Instance.ValueChanged.InvokeAsync(""));
        await page.InvokeAsync(() => name.Instance.OnBlur.InvokeAsync(new()));
        string suggested = name.Instance.Value!;
        Assert.Matches("^host-machine-[a-f0-9]{12}$", suggested);
        await page.InvokeAsync(() => enrollment.FindComponents<QuasarSelect<string>>().Single(c => c.Instance.Label == "Installation method").Instance.ValueChanged.InvokeAsync("command"));
        await Button(page, "Generate enrollment command").Find("button").ClickAsync();
        Assert.Equal(suggested, context.Services.GetRequiredService<ClusterHostCatalog>().Get("chosen-host")!.Name);
    }

    [Fact]
    public async Task StandaloneConversionHasOnlyDestinationChoiceAndOneAction()
    {
        await using var context = CreateContext();
        var clusters = context.Services.GetRequiredService<ClusterCatalog>();
        await clusters.CreateAsync(new("empty", "Empty", "http://10.1.0.1:28016", "ADMIN"), default);
        await clusters.CreateAsync(new("busy", "Busy", "http://10.1.0.2:28016", "ADMIN"), default);
        await clusters.SetGoalStateAsync("busy", DedicatedServerGoalState.On);
        var page = context.Render<ConvertCluster>(p => p.Add(c => c.ServerName, "source"));
        Assert.Equal("Destination cluster", Assert.Single(page.FindComponents<QuasarSelect<string>>()).Instance.Label);
        var destinations = page.FindComponents<QuasarSelectItem<string>>();
        Assert.Contains(destinations, d => d.Instance.Value == "");
        Assert.Contains(destinations, d => d.Instance.Value == "empty");
        Assert.DoesNotContain(destinations, d => d.Instance.Value == "busy");
        Assert.Empty(page.FindComponents<QuasarTextField>());
        Assert.Empty(page.FindComponents<QuasarNumberField<int>>());
        Assert.Empty(page.FindComponents<QuasarCheckbox>());
        Assert.Equal("Convert to cluster", Assert.Single(page.FindComponents<QuasarButton>()).Find("button").TextContent.Trim());
    }

    [Fact]
    public async Task ConversionKeepsSourceNameUntilClearedAndPreservesDestinationId()
    {
        await using var context = CreateContext();
        await context.Services.GetRequiredService<ClusterCatalog>().CreateAsync(new("source", "Source server", "http://10.1.0.1:28016", "ADMIN"), default);
        var page = context.Render<ConvertCluster>(p => p.Add(c => c.ClusterName, "source"));
        var name = page.FindComponents<QuasarTextField>().Single(c => c.Instance.Label == "Server name");
        var id = page.FindComponents<QuasarTextField>().Single(c => c.Instance.Label == "Server ID");
        Assert.Equal("Source server", name.Instance.Value);
        Assert.Equal("source-standalone", id.Instance.Value);
        await page.InvokeAsync(() => name.Instance.ValueChanged.InvokeAsync(""));
        await page.InvokeAsync(() => name.Instance.OnBlur.InvokeAsync(new()));
        Assert.Matches("^server-[a-f0-9]{12}$", name.Instance.Value);
        Assert.Equal("source-standalone", id.Instance.Value);
    }

    [Theory]
    [InlineData(false, "Complete — destination remains stopped", "/")]
    [InlineData(true, "Complete — destination remains stopped", "/clusters/destination")]
    [InlineData(false, "Failed", null)]
    [InlineData(true, "Failed", null)]
    [InlineData(false, "Copying world", null)]
    [InlineData(true, "Copying world", null)]
    public async Task SavedConversionOffersResumeOnlyWhileUnfinished(bool toCluster, string phase, string? destination)
    {
        await using var context = CreateContext();
        var id = Guid.NewGuid();
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        string cluster = toCluster ? "destination" : "source";
        object request = toCluster
            ? new ServerToClusterRequest(id, "source", "revision", "1.208", "host", 27016, "JOIN", "TOKENS", [], [])
            : new ClusterToServerRequest(id, "destination", "Destination", 27017, "profile", "lifecycle");
        string work = Path.Combine(_root, "backups", "Conversions", id.ToString("N"));
        Directory.CreateDirectory(work);
        await File.WriteAllTextAsync(Path.Combine(work, "request.json"), JsonSerializer.Serialize(new
        {
            cluster, direction = toCluster ? "to-cluster" : "to-server", request
        }, json));
        await File.WriteAllTextAsync(Path.Combine(work, "progress.json"), JsonSerializer.Serialize(
            new ClusterConversionStatus(id, cluster, toCluster ? "to-cluster" : "to-server", phase,
                destination, phase == "Failed" ? "Interrupted" : null, DateTimeOffset.UtcNow), json));
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(
            $"/{(toCluster ? "servers" : "clusters")}/source/{(toCluster ? "convert-to-cluster" : "convert-to-server")}?conversion={id}");
        var page = context.Render<ConvertCluster>(p => p
            .Add(c => c.ServerName, toCluster ? "source" : null)
            .Add(c => c.ClusterName, toCluster ? null : "source")
            .Add(c => c.ConversionId, id));

        Assert.Contains(id.ToString(), page.Markup);
        var sdk = context.Services.GetRequiredService<DashboardSdk>();
        await Assert.ThrowsAsync<JSException>(() => sdk.RequestAsync<ConversionProgress>("conversion.progress",
            toCluster ? new ConversionSource("other", null, id) : new ConversionSource(null, "other", id)));
        var projection = await sdk.RequestAsync<ConversionPageState>("conversion.page",
            toCluster ? new ConversionSource("source", null, id) : new ConversionSource(null, "source", id));
        var projected = JsonSerializer.Serialize(projection);
        Assert.DoesNotContain("TOKENS", projected);
        Assert.DoesNotContain("lifecycle", projected);
        Assert.Contains(phase, page.Markup);
        var buttons = page.FindComponents<QuasarButton>();
        Assert.Equal(destination is null, buttons.Any(b => b.Markup.Contains("Resume conversion")));
        Assert.DoesNotContain(buttons, b => b.Markup.Contains("Back up and convert"));
        Assert.Contains(buttons, b => b.Markup.Contains("Edit as a new conversion"));
        Assert.DoesNotContain("in Simple mode", page.Markup);
        Assert.Equal(destination is not null, buttons.Any(b => destination is not null && b.Instance.Href == (destination.TrimStart('/') is { Length: > 0 } relative ? relative : "./") && b.Markup.Contains("Review destination")));

        // Simple mode keeps managing the source, so a finished conversion offers the destination.
        await context.Services.GetRequiredService<ControlModeService>().SaveAsync(new(ControlModes.Simple));
        page = context.Render<ConvertCluster>(p => p
            .Add(c => c.ServerName, toCluster ? "source" : null)
            .Add(c => c.ClusterName, toCluster ? null : "source")
            .Add(c => c.ConversionId, id));
        Assert.Equal(destination is not null, page.Markup.Contains($"Manage the new {(toCluster ? "cluster" : "server")} in Simple mode"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConversionShowsProgressDuringPermissionChecksAndReportsFailureAtTheAction(bool permitted)
    {
        var authorization = new DelayedConversionAuthorization();
        await using var context = CreateContext(conversionAuthorization: authorization);
        var page = context.Render<ConvertCluster>(p => p.Add(c => c.ServerName, "source"));
        Assert.Empty(page.FindComponents<QuasarCheckbox>());
        var button = page.FindComponents<QuasarButton>().Single(c => c.Markup.Contains("Convert to cluster"));
        authorization.Delay = true;
        var queuedClick = button.Instance.OnClick;
        var clicking = button.Find("button").ClickAsync();

        await page.WaitForAssertionAsync(() => Assert.Single(page.FindAll("[aria-busy=true]")));
        Assert.Equal("true", page.Find("[aria-busy]").GetAttribute("aria-busy"));
        Assert.DoesNotContain(page.FindComponents<QuasarButton>(), b => b.Markup.Contains("Convert to cluster"));
        Assert.DoesNotContain(page.FindComponents<QuasarInlineNotice>(), a => a.Instance.Severity == QuasarSeverity.Warning);
        Assert.False(clicking.IsCompleted);

        // A queued second click must not enter authorization or start another attempt.
        await page.InvokeAsync(() => queuedClick.InvokeAsync(new()));
        Assert.Equal(1, authorization.Checks);
        authorization.Result.SetResult(permitted ? AuthorizationResult.Success() : AuthorizationResult.Failed());
        await clicking;

        Assert.Empty(page.FindAll("[aria-busy=true]"));
        Assert.Contains(permitted ? "Source server was not found" : "You do not have permission",
            page.Find("[role=alert]").TextContent);
        Assert.False(page.FindComponents<QuasarButton>().Single(b => b.Markup.Contains("Resume conversion")).Instance.Disabled);
        string work = Path.Combine(_root, "backups", "Conversions");
        Assert.Equal(permitted, Directory.Exists(work));
        if (permitted)
        {
            string requestFile = Assert.Single(Directory.GetFiles(work, "request.json", SearchOption.AllDirectories));
            using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(requestFile));
            var request = saved.RootElement.GetProperty("request");
            Assert.True(request.GetProperty("automatic").GetBoolean());
            Assert.True(request.GetProperty("createCluster").GetBoolean());
            Assert.Equal("cluster-" + request.GetProperty("id").GetGuid().ToString("N"),
                saved.RootElement.GetProperty("cluster").GetString());
        }
    }

    private sealed class Lifetime : Microsoft.Extensions.Hosting.IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => default;
        public CancellationToken ApplicationStopping => default;
        public CancellationToken ApplicationStopped => default;
        public void StopApplication() { }
    }

    [Fact]
    public async Task HostManagementOperationsDenyViewersAndReserveLocalRegistration()
    {
        await using var context = CreateContext(securityAdmin: false);
        var sdk = context.Services.GetRequiredService<DashboardSdk>();
        var request = new { id = "local", name = "Local", address = "127.0.0.1", origin = "http://localhost" };
        foreach (var operation in new[] { "enrollments", "register", "ticket", "install", "remove" })
            await Assert.ThrowsAsync<JSException>(() => sdk.RequestAsync<object>("hosts." + operation, request));
        context.Services.GetRequiredService<BunitAuthorizationContext>().SetPolicies(QuasarPolicyNames.CanManageSecurity);
        var error = await Assert.ThrowsAsync<JSException>(() => sdk.RequestAsync<HostRegistration>("hosts.register", request));
        Assert.Contains("local Host executor", error.Message);
        Assert.Empty(context.Services.GetRequiredService<ClusterHostCatalog>().GetAll());
    }

    private sealed class DelayedConversionAuthorization : IAuthorizationService
    {
        public TaskCompletionSource<AuthorizationResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Delay { get; set; }
        public int Checks { get; private set; }
        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, string policyName)
        {
            if (!Delay) return Task.FromResult(AuthorizationResult.Success());
            Checks++;
            return Result.Task;
        }
        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, IEnumerable<IAuthorizationRequirement> requirements) =>
            Task.FromResult(AuthorizationResult.Success());
    }

    private BunitContext CreateContext(bool securityAdmin = true, IAuthorizationService? conversionAuthorization = null, bool hostPage = false)
    {
        var context = new QuasarBunitContext();
        context.Services.AddQuasarUi();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var auth = context.AddAuthorization();
        auth.SetAuthorized("admin");
        auth.SetPolicies(securityAdmin
            ? [QuasarPolicyNames.CanView, QuasarPolicyNames.ClusterManage, QuasarPolicyNames.CanEditServers, QuasarPolicyNames.CanEditConfigs, QuasarPolicyNames.CanManageSecurity]
            : [QuasarPolicyNames.CanView, QuasarPolicyNames.ClusterManage]);
        context.Services.AddSingleton(auth);
        context.ComponentFactories.AddStub<BrowserClusterNotice>();
        context.Services.AddSingleton<Microsoft.Extensions.Hosting.IHostApplicationLifetime, Lifetime>();
        context.Services.AddQuasarHostDashboardOperations();
        context.Services.AddQuasarConversionDashboardOperations();
        context.Services.AddQuasarControlMode();
        context.Services.AddSingleton(new ControlModeService(NullLogger<ControlModeService>.Instance));
        context.Services.AddSingleton(sp => new DedicatedServerSupervisor(sp.GetRequiredService<DedicatedServerCatalog>(),
            new AgentRegistry(null!, null!, null!, null!), null!, null!, null!, new(), null!, NullLogger<DedicatedServerSupervisor>.Instance));
        context.Services.AddQuasarClusterSetupDashboardOperations();
        context.Services.AddSingleton(new ClusterOperationStore(Path.Combine(_root, "operations")));
        context.Services.AddSingleton(sp => new DashboardSdk(new FleetDashboardTestTransport(sp)));
        if (conversionAuthorization is not null)
            context.Services.AddSingleton(conversionAuthorization);
        var credentials = new ClusterCredentialStore(new EphemeralDataProtectionProvider(), Path.Combine(_root, "credentials.json"));
        var hosts = new ClusterHostCatalog(credentials, Path.Combine(_root, "Hosts"));
        string binary = Path.Combine(_root, "Quasar.Host");
        File.WriteAllText(binary, "test Host binary");
        var installer = new ClusterHostInstaller(hosts, credentials, binary, TimeProvider.System);
        var tunnels = new ClusterHostTunnels();
        context.Services.AddSingleton(credentials);
        context.Services.AddSingleton(hosts);
        context.Services.AddSingleton(installer);
        context.Services.AddSingleton(tunnels);
        context.Services.AddSingleton(new ClusterHostClient(hostPage
            ? new HttpClient(new SocketsHttpHandler { ConnectCallback = tunnels.OpenAsync, UseProxy = false })
            : new HttpClient(), credentials));
        if (hostPage) context.Services.AddSingleton(new AgentRegistry(null!, null!, null!, null!));
        context.Services.AddSingleton(new ClusterLocalHost(hosts, credentials, installer, tunnels, new WebServiceOptions(), NullLogger<ClusterLocalHost>.Instance, Path.Combine(_root, "LocalHost"), supported: false));
        context.Services.AddSingleton(new ClusterCatalog(NullLogger<ClusterCatalog>.Instance, new ConfigurationBuilder().Build()));
        context.Services.AddSingleton(new QuasarWorldTemplateCatalog(NullLogger<QuasarWorldTemplateCatalog>.Instance));
        context.Services.AddSingleton(new QuasarConfigProfileCatalog(NullLogger<QuasarConfigProfileCatalog>.Instance));
        context.Services.AddSingleton(new DedicatedServerCatalog(NullLogger<DedicatedServerCatalog>.Instance));
        context.Services.AddSingleton(new QuasarWorkshopModResolver(new QuasarAuthOptions(), null!, null!, NullLogger<QuasarWorkshopModResolver>.Instance));
        context.Services.AddSingleton(sp => new ClusterSetupService(sp.GetRequiredService<ClusterCatalog>(), null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!));
        context.Services.AddSingleton(sp => new ClusterConversionService(sp.GetRequiredService<ClusterCatalog>(),
            sp.GetRequiredService<DedicatedServerCatalog>(), null!, new ServerRestoreCoordinator(),
            sp.GetRequiredService<QuasarConfigProfileCatalog>(),
            new PluginConfigService(null!, NullLogger<PluginConfigService>.Instance, Path.Combine(_root, "configs")),
            null!, null!, null!, null!, null!, new ClusterOperationStore(Path.Combine(_root, "operations")),
            new WebServiceOptions { BackupDirectory = Path.Combine(_root, "backups") }, null!));
        context.Services.AddSingleton(new QuasarRoleMapper(new QuasarAuthOptions(), null!));
        context.ComponentFactories.AddStub<BrowserClusterNotice>();
        context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("/clusters/new");
        return context;
    }

    [Fact]
    public async Task UnfinishedEnrollmentCanBeCancelledInTheWizard()
    {
        await using var context = CreateContext();
        var dialogs = context.Render<QuasarDialogHost>();
        var page = context.Render<SetupCluster>();
        await Button(page, "Generate enrollment command").Find("button").ClickAsync();
        var hosts = context.Services.GetRequiredService<ClusterHostCatalog>();
        var host = Assert.Single(hosts.GetAll());

        var removal = Button(page, "Remove enrollment").Find("button").ClickAsync();
        dialogs.WaitForAssertion(() => Assert.Contains("Installed Host files and remote data remain", dialogs.Markup));
        await dialogs.FindAll("button").Single(b => b.TextContent.Trim() == "Cancel").ClickAsync();
        await removal;
        Assert.Equal(host, Assert.Single(hosts.GetAll()));

        removal = Button(page, "Remove enrollment").Find("button").ClickAsync();
        dialogs.WaitForAssertion(() => Assert.Contains("Remove enrollment", dialogs.Markup));
        await dialogs.FindAll("button").Single(b => b.TextContent.Trim() == "Remove enrollment").ClickAsync();
        await removal;
        page.WaitForAssertion(() => Assert.Empty(hosts.GetAll()));
        Assert.DoesNotContain("Enrollment command", page.Markup);
        Assert.DoesNotContain("Waiting for this Host executor", page.Markup);
        Assert.False(Button(page, "Generate enrollment command").Instance.Disabled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HostsPageOffersRemovalForUnusedRemoteEnrollmentOnly(bool securityAdmin)
    {
        await using var context = CreateContext(securityAdmin, hostPage: true);
        var hosts = context.Services.GetRequiredService<ClusterHostCatalog>();
        var remote = await hosts.RegisterAsync("remote", "Abandoned machine", "10.1.0.1", 18400, default);
        await hosts.RegisterAsync("local", "Local machine", "127.0.0.1", 18401, default);
        var dialogs = context.Render<QuasarDialogHost>();
        var page = context.Render<HostMachines>();
        page.WaitForAssertion(() => Assert.Contains("Abandoned machine", page.Markup));
        var removals = page.FindComponents<QuasarButton>().Where(c => c.Markup.Contains("Remove enrollment")).ToArray();
        Assert.Equal(securityAdmin ? 1 : 0, removals.Length);
        if (!securityAdmin) return;

        var removal = removals[0].Find("button").ClickAsync();
        dialogs.WaitForAssertion(() => Assert.Contains("Abandoned machine", dialogs.Markup));
        await dialogs.FindAll("button").Single(b => b.TextContent.Trim() == "Remove enrollment").ClickAsync();
        await removal;
        page.WaitForAssertion(() => Assert.DoesNotContain("Abandoned machine", page.Markup));
        Assert.Null(hosts.Get(remote.Id));
        Assert.Equal("local", Assert.Single(hosts.GetAll()).Id);
    }

    private static IRenderedComponent<QuasarTextField> ClusterIdField(IRenderedComponent<SetupCluster> page) =>
        page.FindComponents<QuasarTextField>().Single(c => c.Instance.Label == "Cluster ID" && c.Instance.Hint?.Contains("Removed IDs") == true);

    private static IRenderedComponent<QuasarTextField> ServerNameField(IRenderedComponent<SetupCluster> page) =>
        page.FindComponents<QuasarTextField>().Single(c => c.Instance.Label == "Server name" && c.Instance.Hint?.Contains("shown to players") == true);

    private static IRenderedComponent<QuasarButton> Button(IRenderedComponent<SetupCluster> page, string text) =>
        page.FindComponents<QuasarButton>().Single(c => c.Markup.Contains(text, StringComparison.Ordinal));

    public void Dispose()
    {
        _cache.SetValue(null, _previousRoot);
        TestDirectory.Delete(_root);
    }

    // The setup stepper and tabs expose their state through ARIA, as the browser does.
    private static int ActiveStep(IRenderedComponent<SetupCluster> page) =>
        page.FindAll(".quasar-step-header").ToList().FindIndex(header => header.GetAttribute("aria-current") == "step");

    private static int ActiveTab(IRenderedComponent<SetupCluster> page) =>
        page.FindAll("[role=tab]").ToList().FindIndex(tab => tab.GetAttribute("aria-selected") == "true");
}
