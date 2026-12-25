using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Bunit;
using CometWorks.ClusterGateway.AdminContract.V1;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Client.Clusters;
using Quasar.Shared.Lobby;
using Quasar.Models;
using Quasar.Services;
using Quasar.Services.Auth;
using Xunit;

namespace Quasar.Tests;

public sealed class ClusterOfflineTests
{
    [Theory]
    [InlineData(QuasarRoles.Editor)]
    [InlineData(QuasarRoles.Viewer)]
    public async Task AdvancedCommandUiCannotBypassOfflineAdministratorGuard(string role)
    {
        using var fixture = new OfflineGatewayFixture();
        await using var context = Context(fixture, role);
        var sdk = context.Services.GetRequiredService<Microsoft.JSInterop.IJSRuntime>();
        foreach (var command in new[] {
            PanelCommand.Create("trigger", new ClusterMaintenanceScope("node-1", 7), "profile"),
            PanelCommand.Create("offline-cache-clear", new OfflineCacheClearRequest("key", 0)) })
            await Assert.ThrowsAsync<Microsoft.JSInterop.JSException>(async () => await sdk.InvokeAsync<PanelOperation>("quasarSdk.uploadJson",
                ["quasar.core", "cluster.panel.command", new ClusterPanelRequest("demo"), JsonSerializer.Serialize(command)]));
        Assert.Empty(fixture.Requests);
    }

    [Fact]
    public async Task AdminCanAdoptFromLobbyPanelWithAnObservedRevision()
    {
        using var fixture = new OfflineGatewayFixture { LobbySupported = true };
        await using var context = Context(fixture, QuasarRoles.Admin);
        var panel = Partitions(context, fixture, QuasarRoles.Admin);
        var lobby = panel.Find("section[aria-label='Lobby anchor']");
        Assert.Contains("Hall", lobby.TextContent);
        Assert.Null(lobby.QuerySelector("option[value='move']"));
        lobby.QuerySelectorAll("select")[1].Change("7");
        lobby.QuerySelector("input")!.Change("321");
        await panel.FindAll("button").Single(b => b.TextContent.Contains("Set lobby station")).ClickAsync(new());
        var request = Assert.Single(fixture.Requests, r => r.Method == "PUT" && r.Uri.AbsolutePath.EndsWith("/lobby"));
        Assert.False(string.IsNullOrEmpty(request.IdempotencyKey));
        Assert.Equal(new LobbyUpdate(1, 321, 7), JsonSerializer.Deserialize<LobbyUpdate>(request.Body, OfflineGatewayFixture.Json));
    }

    [Fact]
    public async Task AdminCanMoveOnlyAnExplicitStationToACompletePosition()
    {
        using var fixture = new OfflineGatewayFixture { LobbySupported = true, LobbyMoveSupported = true };
        await using var context = Context(fixture, QuasarRoles.Admin);
        var panel = Partitions(context, fixture, QuasarRoles.Admin);
        const string section = "section[aria-label='Lobby anchor']";
        const string position = section + " input[name=lobby-position]";
        const string submit = section + " fieldset button";
        await panel.InvokeAsync(() => panel.Find(section + " select").Change("move"));
        await panel.InvokeAsync(() => panel.FindAll(section + " select")[1].Change("7"));
        await panel.InvokeAsync(() => panel.Find(position).Input("20000000, 0"));
        Assert.True(panel.Find(submit).HasAttribute("disabled"));
        await panel.InvokeAsync(() => panel.Find(position).Input("GPS:Lobby site:20000000:0:-100:#FF75C9F1:"));
        Assert.Contains("Position (m) · 20000000, 0, -100", panel.Find(section).TextContent);
        Assert.True(panel.Find(submit).HasAttribute("disabled"));
        await panel.InvokeAsync(() => panel.Find(section + " input[inputmode=numeric]").Change("9007199254740993"));
        Assert.False(panel.Find(submit).HasAttribute("disabled"));
        await panel.InvokeAsync(() => panel.Find(submit).ClickAsync(new()));
        var request = Assert.Single(fixture.Requests, r => r.Method == "PUT");
        Assert.Equal(new LobbyUpdate(1, 9007199254740993, 7, Position: new(20000000, 0, -100)),
            JsonSerializer.Deserialize<LobbyUpdate>(request.Body, OfflineGatewayFixture.Json));
    }

    [Fact]
    public async Task LobbyPartitionGatewayOffersOnlyNewPartitionFormsWithAnAutomaticSite()
    {
        const string blueprint = "<Definitions><ShipBlueprints/></Definitions>";
        using var fixture = new OfflineGatewayFixture { LobbySupported = true, LobbyPartitionSupported = true };
        await using var context = Context(fixture, QuasarRoles.Admin, _ => new MemoryStream(System.Text.Encoding.UTF8.GetBytes(blueprint)));
        var panel = Partitions(context, fixture, QuasarRoles.Admin);
        const string section = "section[aria-label='Lobby anchor']";
        var options = panel.FindAll(section + " select option").Select(o => o.GetAttribute("value")).ToArray();
        Assert.Equal(["grid", "file"], options);
        Assert.Contains("Choose grid", panel.Find(section).TextContent);
        Assert.Empty(panel.FindAll(section + " input[name=lobby-position]"));
        Assert.Contains("Automatic site (m) · 30000000, 0, -250", panel.Find(section).TextContent);
        Assert.Contains("shares an ordinary partition", panel.Find(section).TextContent);
        Assert.Contains("Lobby", panel.Find("tr th[scope=row]").TextContent);
        Assert.True(panel.Find(section + " fieldset > button.quasar-button:last-child").HasAttribute("disabled"));

        await panel.InvokeAsync(() => panel.Find(section + " select").Change("file"));
        await panel.InvokeAsync(() => panel.FindComponent<Microsoft.AspNetCore.Components.Forms.InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary(System.Text.Encoding.UTF8.GetBytes(blueprint), "bp.sbc")));
        await panel.InvokeAsync(() => panel.FindAll("button").Single(b => b.TextContent.Contains("Create lobby partition")).ClickAsync(new()));
        var request = Assert.Single(fixture.Requests, r => r.Method == "PUT");
        Assert.Equal(new LobbyUpdate(1, BlueprintXml: blueprint), JsonSerializer.Deserialize<LobbyUpdate>(request.Body, OfflineGatewayFixture.Json));
    }

    [Fact]
    public async Task LobbyShowsTheGuestSpawnBlockAndItsWarning()
    {
        using var fixture = new OfflineGatewayFixture
        {
            LobbySupported = true, LobbyPartitionSupported = true,
            LobbySpawn = new(LobbySpawn.ByDefault, new(11, "Med A", "MedicalRoom", true, false), 2, 0,
                "Mark the primary spawn point with [lobby-spawn] in its Custom Data; otherwise Med A is used.",
                [new(11, "Med A", "MedicalRoom", true, false), new(12, "", "CryoChamber", false, false, "unpowered")]),
        };
        await using var context = Context(fixture, QuasarRoles.Admin);
        var lobby = Partitions(context, fixture, QuasarRoles.Admin).Find("section[aria-label='Lobby anchor']");
        Assert.Equal("Guest spawn · Med A (MedicalRoom) · default choice", lobby.QuerySelector("[data-lobby-spawn]")!.TextContent);
        Assert.Contains("Mark the primary spawn point with [lobby-spawn]", lobby.TextContent);
        var blocks = lobby.QuerySelectorAll("li").Select(li => li.TextContent).ToArray();
        Assert.Equal(["Med A (MedicalRoom) · used", "CryoChamber 12 · unpowered"], blocks);
    }

    [Fact]
    public async Task LobbyWithoutARespawnBlockSaysGuestsHaveNoLanding()
    {
        using var fixture = new OfflineGatewayFixture
        {
            LobbySupported = true, LobbyPartitionSupported = true,
            LobbySpawn = new(LobbySpawn.NoBlock, null, 0, 0, "Build or repair a respawn block; guests wait until one works."),
        };
        await using var context = Context(fixture, QuasarRoles.Admin);
        var lobby = Partitions(context, fixture, QuasarRoles.Admin).Find("section[aria-label='Lobby anchor']");
        Assert.Equal("Guest spawn · No working respawn block", lobby.QuerySelector("[data-lobby-spawn]")!.TextContent);
        Assert.Contains("guests wait until one works", lobby.TextContent);
        Assert.Empty(lobby.QuerySelectorAll("li"));
    }

    [Theory]
    [InlineData("GPS:Lobby:20000000:0:-100.5:#FF75C9F1:", 20000000, 0, -100.5)]
    [InlineData("GPS:Old marker:1e7:-2:3:", 10000000, -2, 3)]
    [InlineData("  20000000, 0, -100.5 ", 20000000, 0, -100.5)]
    [InlineData("1;2;3", 1, 2, 3)]
    [InlineData("Station\nGPS:Hall:4:5:6:#FF000000:\nGPS:Other:7:8:9:", 4, 5, 6)]
    public void LobbyPositionReadsGpsMarkersAndPlainCoordinates(string text, double x, double y, double z) =>
        Assert.Equal(new LobbyPosition(x, y, z), LobbyPositionText.Parse(text));

    [Theory]
    [InlineData("")]
    [InlineData("GPS:Lobby:1:2:")]
    [InlineData("1, 2")]
    [InlineData("1, 2, NaN")]
    [InlineData("1,5 2,5 3,5")]
    public void LobbyPositionRejectsIncompleteOrNonFiniteText(string text) => Assert.Null(LobbyPositionText.Parse(text));

    [Fact]
    public async Task GridOnlyLobbyRequestNeedsALobbyPartitionGateway()
    {
        using var fixture = new OfflineGatewayFixture { LobbySupported = true, LobbyMoveSupported = true };
        var error = await Assert.ThrowsAsync<ClusterGatewayException>(() => fixture.Commands.SubmitAsync("demo",
            ClusterAdminCommand.Create("lobby-set", new LobbyUpdate(1, 321)), "grid-only", "admin"));
        Assert.Equal("lobby_unsupported", error.Code);
        Assert.DoesNotContain(fixture.Requests, r => r.Method == "PUT");

        using var current = new OfflineGatewayFixture { LobbySupported = true, LobbyPartitionSupported = true };
        var operation = await current.Commands.SubmitAsync("demo",
            ClusterAdminCommand.Create("lobby-set", new LobbyUpdate(1, 9007199254740993, Position: new(1, 2, 3))), "grid", "admin");
        Assert.Equal(ClusterOperationState.Succeeded, operation.State);
        var sent = Assert.Single(current.Requests, r => r.Method == "PUT");
        Assert.Equal(new LobbyUpdate(1, 9007199254740993, Position: new(1, 2, 3)), JsonSerializer.Deserialize<LobbyUpdate>(sent.Body, OfflineGatewayFixture.Json));
    }

    [Theory]
    [InlineData("offline", "Partition offline")]
    [InlineData("unavailable", "Owner unavailable")]
    public async Task ReadingUnownedLobbyShowsAvailabilityWithoutWakingIt(string state, string label)
    {
        using var fixture = new OfflineGatewayFixture { LobbySupported = true, LobbyState = state };
        await using var context = Context(fixture, QuasarRoles.Viewer);
        var panel = Partitions(context, fixture, QuasarRoles.Viewer);
        var lobby = panel.Find("section[aria-label='Lobby anchor']");
        Assert.Contains("Hall", lobby.TextContent);
        Assert.Contains(label, lobby.TextContent);
        Assert.All(fixture.Requests, request => Assert.Equal("GET", request.Method));
    }

    [Fact]
    public async Task LobbyFilePickerSubmitsBlueprintAndCoordinates()
    {
        const string blueprint = "<Definitions><ShipBlueprints/></Definitions>";
        using var fixture = new OfflineGatewayFixture { LobbySupported = true };
        await using var context = Context(fixture, QuasarRoles.Admin, name =>
        {
            Assert.Equal("bp.sbc", name);
            return new MemoryStream(System.Text.Encoding.UTF8.GetBytes(blueprint));
        });
        var panel = Partitions(context, fixture, QuasarRoles.Admin);
        panel.Find("section[aria-label='Lobby anchor'] select").Change("file");

        panel.FindComponent<Microsoft.AspNetCore.Components.Forms.InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary(System.Text.Encoding.UTF8.GetBytes(blueprint), "bp.sbc"));
        panel.Find("section[aria-label='Lobby anchor'] input[name=lobby-position]").Input("20000000 0 100");
        await panel.FindAll("button").Single(b => b.TextContent.Contains("Create and set lobby")).ClickAsync(new());
        var request = Assert.Single(fixture.Requests, r => r.Method == "PUT");
        Assert.Equal(new LobbyUpdate(1, BlueprintXml: blueprint, Position: new(20000000, 0, 100)),
            JsonSerializer.Deserialize<LobbyUpdate>(request.Body, OfflineGatewayFixture.Json));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-0.01)]
    [InlineData(168.01)]
    public async Task PredictionRejectsNonfiniteAndOutOfRangeBeforeTransport(double hours)
    {
        using var fixture = new OfflineGatewayFixture();
        var error = await Assert.ThrowsAsync<ClusterGatewayException>(() => fixture.Gateway.GetOfflinePredictionAsync(fixture.Cluster, "holder-1", 17, hours, default));
        Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
        Assert.Empty(fixture.Requests);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(168)]
    public async Task PredictionUsesOnlyAuthenticatedGatewayQueriesAndExactHolder(double hours)
    {
        using var fixture = new OfflineGatewayFixture();
        var prediction = (await fixture.Gateway.GetOfflinePredictionAsync(fixture.Cluster, "holder-1", 17, hours, default)).Data;
        Assert.Equal("17:2:3", prediction.SaveId);
        Assert.All(fixture.Requests, r =>
        {
            Assert.Equal("GET", r.Method);
            Assert.Equal("gateway.test", r.Uri.Host);
            Assert.Equal("Bearer fixture-offline-admin", r.Authorization);
            Assert.DoesNotContain("claim", r.Uri.AbsolutePath);
            Assert.DoesNotContain("save", r.Uri.AbsolutePath);
            Assert.DoesNotContain("wake", r.Uri.AbsolutePath);
        });
        var sent = fixture.Requests.Last();
        Assert.Contains("node=holder-1&partition=17&hours=" + hours, sent.Uri.Query);
        Assert.Equal(string.Empty, sent.Body);
        Assert.Empty(fixture.SavedOperations);
    }

    [Fact]
    public async Task MissingCapabilityAndBadTargetFailClosedWithoutNodeFallback()
    {
        using var fixture = new OfflineGatewayFixture { Supported = false };
        Assert.Equal("offline_unsupported", (await Assert.ThrowsAsync<ClusterGatewayException>(() =>
            fixture.Gateway.GetOfflineCacheAsync(fixture.Cluster, default))).Code);
        Assert.All(fixture.Requests, r => Assert.EndsWith("/capabilities", r.Uri.AbsolutePath));
        Assert.Equal("invalid_arguments", (await Assert.ThrowsAsync<ClusterGatewayException>(() =>
            fixture.Gateway.GetOfflineDetailsAsync(fixture.Cluster, "", 0, default))).Code);
    }

    [Fact]
    public async Task ProfileAndPerKeyClearRetainExactRoutingEpochErrorsAndDurableReplay()
    {
        using var fixture = new OfflineGatewayFixture();
        var profile = await fixture.Commands.SubmitAsync("demo", ClusterAdminCommand.Create("trigger", new ClusterMaintenanceScope("node-1", 7), "profile"), "profile-1", "admin");
        Assert.Equal(ClusterOperationState.Succeeded, profile.State);
        var sent = Assert.Single(fixture.Requests.Where(r => r.Method == "POST"));
        Assert.Equal("/admin/v1/triggers/profile", sent.Uri.AbsolutePath);
        Assert.Contains("node=node-1&partition=7", sent.Uri.Query);
        Assert.False(string.IsNullOrWhiteSpace(sent.IdempotencyKey));
        var clear = ClusterAdminCommand.Create("offline-cache-clear", new OfflineCacheClearRequest("rate/key?x=1", 4));
        var first = await fixture.Commands.SubmitAsync("demo", clear, "clear-1", "admin");
        await fixture.Commands.SubmitAsync("demo", clear, "clear-1", "admin");
        Assert.Equal(ClusterOperationState.Succeeded, first.State);
        var request = Assert.Single(fixture.Requests.Where(r => r.Uri.AbsolutePath.EndsWith("/cache/clear")));
        Assert.Equal("rate/key?x=1", JsonDocument.Parse(request.Body).RootElement.GetProperty("key").GetString());
        Assert.Equal(4, JsonDocument.Parse(request.Body).RootElement.GetProperty("expectedEpoch").GetInt32());
        fixture.MutationError = "epoch_mismatch";
        var stale = await fixture.Commands.SubmitAsync("demo", clear, "clear-2", "admin");
        Assert.Equal("epoch_mismatch", stale.Error?.Code);
        Assert.Equal(ClusterOperationState.Failed, stale.State);
        await Assert.ThrowsAsync<ClusterOperationConflictException>(() => fixture.Commands.SubmitAsync("demo",
            ClusterAdminCommand.Create("trigger", new ClusterMaintenanceScope(), "profile"), "bad", "admin"));
        await Assert.ThrowsAsync<ClusterOperationConflictException>(() => fixture.Commands.SubmitAsync("demo",
            new("offline-cache-clear", JsonSerializer.SerializeToElement(new { key = "missing-epoch" })), "bad-epoch", "admin"));
    }

    [Fact]
    public async Task QueryOnlyGatewayCredentialCannotProfileOrClear()
    {
        using var fixture = new OfflineGatewayFixture { Scope = AdminScope.Query };
        var error = await Assert.ThrowsAsync<ClusterGatewayException>(() => fixture.Commands.SubmitAsync("demo",
            ClusterAdminCommand.Create("offline-cache-clear", new OfflineCacheClearRequest("key", 0)), "clear", "admin"));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.All(fixture.Requests, r => Assert.Equal("GET", r.Method));
    }

    [Theory]
    [InlineData(QuasarRoles.Admin, true)]
    [InlineData(QuasarRoles.Editor, false)]
    [InlineData(QuasarRoles.Viewer, false)]
    public async Task PanelShowsReadinessPresenceAndRestrictsAllDeliberateActions(string role, bool admin)
    {
        using var fixture = new OfflineGatewayFixture();
        await using var context = Context(fixture, role);
        var panel = Partitions(context, fixture, role);
        Assert.Contains("profiling", panel.Markup);
        Assert.Contains("Approximate", panel.Markup);
        Assert.Contains("81", panel.Markup);
        Assert.Equal(admin, panel.FindAll("button").Any(b => b.TextContent.Contains("Clear this key")));
        await panel.Find("button[aria-label='Inspect partition 17']").ClickAsync(new());
        Assert.Equal(admin, panel.FindAll("button").Any(b => b.TextContent.Contains("Dry run")));
        Assert.Contains("Exact Final 17:2:3", panel.Markup);
        if (admin)
        {
            await panel.FindAll("button").Single(b => b.TextContent.Contains("Dry run")).ClickAsync(new());
            Assert.DoesNotContain("Calculating compensation prediction", panel.Markup);
            Assert.False(panel.FindAll("button").Single(b => b.TextContent.Contains("Dry run")).HasAttribute("disabled"));
        }
        Assert.All(fixture.Requests, r => Assert.Equal("GET", r.Method));
        if (Environment.GetEnvironmentVariable("QUASAR_OFFLINE_RENDER_DIR") is { Length: > 0 } path)
        {
            Directory.CreateDirectory(path);
            await File.WriteAllTextAsync(Path.Combine(path, "partitions-" + role + ".html"), panel.Markup);
            await File.WriteAllTextAsync(Path.Combine(path, "palette.css"), ":root{" + QuasarTheme.BuildCss(BrandingSettings.Normalize(null).DarkPalette, true) + "}");
        }
    }

    [Fact]
    public async Task MissingNodeDiagnosticsAndRemoteUseRefusalStayVisibleWithoutMutationByBrowsing()
    {
        using var fixture = new OfflineGatewayFixture { QueryError = "offline_unsupported" };
        await using var context = Context(fixture, QuasarRoles.Admin);
        var panel = Partitions(context, fixture, QuasarRoles.Admin);
        await panel.Find("button[aria-label='Inspect partition 7']").ClickAsync(new());
        Assert.Contains("offline_unsupported", panel.Markup);
        Assert.All(fixture.Requests, r => Assert.Equal("GET", r.Method));
        fixture.QueryError = null;
        fixture.MutationError = "remote-use";
        await panel.FindAll("button").Single(b => b.TextContent == "Profile").ClickAsync(new());
        Assert.Contains("remote-use", panel.Markup);
        Assert.Single(fixture.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task OldBackendAndEmptyStateKeepOrdinaryManagementUsable()
    {
        using var fixture = new OfflineGatewayFixture { Supported = false };
        await using var context = Context(fixture, QuasarRoles.Admin);
        var panel = Partitions(context, fixture, QuasarRoles.Admin);
        Assert.Contains("node-1", panel.Markup);
        Assert.DoesNotContain(fixture.Requests, r => r.Uri.AbsolutePath.Contains("/offline/"));
        fixture.Empty = true;
        await panel.FindAll("button").Single(b => b.TextContent.Contains("Refresh partitions")).ClickAsync(new());
    }

    [Fact]
    public async Task ChangingSelectionCancelsAndDiscardsLateDetailOrPredictionResponse()
    {
        using var fixture = new OfflineGatewayFixture();
        await using var context = Context(fixture, QuasarRoles.Admin);
        var panel = Partitions(context, fixture, QuasarRoles.Admin);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Delay = async request =>
        {
            if (request.Uri.AbsolutePath.EndsWith("/details") && request.Uri.Query.Contains("partition=17"))
            { entered.TrySetResult(); await release.Task; }
        };
        var old = panel.Find("button[aria-label='Inspect partition 17']").ClickAsync(new());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await panel.Find("button[aria-label='Inspect partition 7']").ClickAsync(new());
        release.SetResult();
        await old;
        Assert.Contains("Current owner: node-1", panel.Markup);
        Assert.DoesNotContain("Exact Final 17:2:3", panel.Markup);
        Assert.DoesNotContain("Group 17", panel.Find("section[aria-label='Selected partition']").TextContent);
        fixture.Delay = null;
        await panel.Find("button[aria-label='Inspect partition 17']").ClickAsync(new());
        entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Delay = async request =>
        { if (request.Uri.AbsolutePath.EndsWith("/prediction")) { entered.TrySetResult(); await release.Task; } };
        var prediction = panel.FindAll("button").Single(b => b.TextContent.Contains("Dry run")).ClickAsync(new());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(panel.FindAll("button").Single(b => b.TextContent.Contains("Dry run")).HasAttribute("disabled"));
        await panel.Find("button[aria-label='Inspect partition 7']").ClickAsync(new());
        release.SetResult(); await prediction;
        Assert.DoesNotContain("Prediction only", panel.Markup);
        Assert.DoesNotContain("Calculating compensation prediction", panel.Markup);
    }

    [Fact]
    public async Task PredictionFailureStopsProgressAndAllowsRetry()
    {
        using var fixture = new OfflineGatewayFixture();
        await using var context = Context(fixture, QuasarRoles.Admin);
        var panel = Partitions(context, fixture, QuasarRoles.Admin);
        await panel.Find("button[aria-label='Inspect partition 17']").ClickAsync(new());
        fixture.QueryError = "node_unavailable";
        await panel.FindAll("button").Single(b => b.TextContent.Contains("Dry run")).ClickAsync(new());
        Assert.Contains("node_unavailable", panel.Markup);
        Assert.DoesNotContain("Calculating compensation prediction", panel.Markup);
        Assert.False(panel.FindAll("button").Single(b => b.TextContent.Contains("Dry run")).HasAttribute("disabled"));
        fixture.QueryError = null;
        await panel.FindAll("button").Single(b => b.TextContent.Contains("Dry run")).ClickAsync(new());
        Assert.All(fixture.Requests, r => Assert.Equal("GET", r.Method));
    }

    [Fact]
    public async Task CacheClearShowsEpochConflictAndRefreshesDisplayedEpoch()
    {
        using var fixture = new OfflineGatewayFixture { MutationError = "epoch_mismatch" };
        await using var context = Context(fixture, QuasarRoles.Admin);
        var panel = Partitions(context, fixture, QuasarRoles.Admin);
        fixture.CacheEpoch = 5;
        await panel.FindAll("button").Single(b => b.TextContent.Contains("Clear this key")).ClickAsync(new());
        Assert.Contains("epoch_mismatch", panel.Markup);
        Assert.NotEmpty(panel.FindAll("button[aria-label='Clear rate key rate/key?x=1 at epoch 5']"));
        var sent = Assert.Single(fixture.Requests.Where(r => r.Method == "POST"));
        Assert.Contains("\"expectedEpoch\":4", sent.Body);
    }

    private static IRenderedComponent<ClusterPartitionsPanel> Partitions(BunitContext context, OfflineGatewayFixture fixture, string role) =>
        context.Render<ClusterPartitionsPanel>(p => p.Add(c => c.UniqueName, fixture.Cluster.UniqueName)
            .Add(c => c.CanManage, role == QuasarRoles.Admin).Add(c => c.CanMaintain, role == QuasarRoles.Admin));

    private static BunitContext Context(OfflineGatewayFixture fixture, string role, Func<string, Stream>? openFile = null)
    {
        var context = new OperationsBrowserContext(openFile: openFile);
        var auth = context.AddAuthorization(); auth.SetAuthorized("operator"); auth.SetRoles(role);
        auth.SetPolicies(role == QuasarRoles.Admin ? [QuasarPolicyNames.ClusterQuery, QuasarPolicyNames.ClusterMaintenance, QuasarPolicyNames.ClusterManage] : [QuasarPolicyNames.ClusterQuery]);
        context.Services.AddSingleton(fixture.Catalog);
        context.Services.AddSingleton(fixture.Gateway);
        context.Services.AddSingleton(fixture.Commands);
        context.Services.AddSingleton(fixture.Store);
        return context;
    }
}

internal sealed class OfflineGatewayFixture : HttpMessageHandler
{
    internal sealed record Request(string Method, Uri Uri, string Body, string? Authorization, string? IdempotencyKey);
    private readonly List<Request> _requests = [];
    private readonly string _root = Path.Combine(Environment.GetEnvironmentVariable("QUASAR_OFFLINE_TEST_DIR") ?? Path.GetTempPath(), "offline-ui-" + Guid.NewGuid().ToString("N"));
    private readonly string _credential = "QUASAR_TEST_OFFLINE_" + Guid.NewGuid().ToString("N");
    private readonly HttpClient _http;
    internal ClusterDefinition Cluster { get; }
    internal ClusterCatalog Catalog { get; }
    internal ClusterGatewayClient Gateway { get; }
    internal ClusterCommandService Commands { get; }
    internal ClusterOperationStore Store { get; }
    internal bool Supported = true, Empty, LobbySupported, LobbyMoveSupported, LobbyPartitionSupported, UnitsSupported;
    internal LobbySpawn? LobbySpawn;
    internal string LobbyState = "assigned";
    internal AdminScope Scope = AdminScope.Manage;
    internal int CacheEpoch = 4;
    internal string? MutationError;
    internal string? QueryError;
    /// <summary>Further online units 2001.. of node-3, for a list as long as a live world's.</summary>
    internal int ExtraUnits;
    internal string? UnitAtError;
    internal Func<Request, Task>? Delay;
    internal string[] SavedOperations => Directory.GetFiles(Path.Combine(_root, "operations"), "*.json");
    internal Request[] Requests { get { lock (_requests) return _requests.ToArray(); } }
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    internal OfflineGatewayFixture()
    {
        Environment.SetEnvironmentVariable(_credential, "fixture-offline-admin");
        Directory.CreateDirectory(Path.Combine(_root, "catalog", "demo"));
        Cluster = new() { UniqueName = "demo", GatewayUrl = "http://gateway.test", GatewayAdminTokenEnvironmentVariable = _credential };
        File.WriteAllText(Path.Combine(_root, "catalog", "demo", "cluster.json"), JsonSerializer.Serialize(Cluster, Json));
        Catalog = new(NullLogger<ClusterCatalog>.Instance, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Quasar:ClusterCatalogPath"] = Path.Combine(_root, "catalog") }).Build());
        _http = new(this, disposeHandler: false); Gateway = new(_http); Store = new(Path.Combine(_root, "operations"));
        Commands = new(Catalog, Store, Gateway, new(_http));
    }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken token)
    {
        var request = new Request(message.Method.Method, message.RequestUri!, message.Content is null ? "" : await message.Content.ReadAsStringAsync(token),
            message.Headers.Authorization?.ToString(), message.Headers.TryGetValues("Idempotency-Key", out var keys) ? keys.Single() : null);
        lock (_requests) _requests.Add(request);
        if (Delay is not null) await Delay(request);
        if (QueryError is not null && (request.Uri.AbsolutePath.EndsWith("/details") || request.Uri.AbsolutePath.EndsWith("/prediction")))
        {
            var failure = new HttpResponseMessage(HttpStatusCode.NotImplemented)
            { Content = JsonContent.Create(new AdminErrorEnvelope(1, DateTimeOffset.UtcNow, new(QueryError, "Node diagnostics unavailable.")), options: Json) };
            failure.Headers.Add("X-Cluster-Gateway-Protocol", "1"); return failure;
        }
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.Uri.Query);
        ulong partition = ulong.TryParse(query.GetValueOrDefault("partition"), out var id) ? id : 17;
        if (request.Uri.AbsolutePath.StartsWith("/admin/v1/units", StringComparison.Ordinal))
            return UnitsResponse(request.Uri.AbsolutePath["/admin/v1/units".Length..].Trim('/'), query);
        object data = request.Uri.AbsolutePath switch
        {
            "/admin/v1/capabilities" => new AdminCapabilities("registry", Scope, AdminProtocol.Operations, Features()),
            "/admin/v1/lobby/site" => new LobbySite(new(30000000, 0, -250), null),
            "/admin/v1/lobby" when request.Method == "GET" => new LobbyStatus(1, new(321, 7, "Hall", new(1000000, 0, 0)) { Dedicated = UnitsSupported, Unit = UnitsSupported ? 1004 : 0 }, LobbyState == "assigned" ? "node-1" : null, LobbyState, Spawn: LobbySpawn),
            "/admin/v1/partitions" => Empty ? Array.Empty<PartitionSummary>() : new[]
            {
                new PartitionSummary(7, "node-1", 1, 1, DateTimeOffset.UtcNow.AddMinutes(1), false, false, false, ProfileGroups: [Group(7)], RemoteUsers: [81], Lobby: LobbyPartitionSupported),
                new PartitionSummary(17, null, 1, 2, DateTimeOffset.UtcNow.AddMinutes(1), false, false, false, Offline: true, ProfileGroups: [Group(17)], RemoteUsers: []),
            },
            "/admin/v1/offline/partitions" => new OfflinePartitionCatalog([new(17, "17:2:3", "node-1", DateTimeOffset.UtcNow, 225000, 1024, null, null, ["holder-1"], [Group(17)])]),
            "/admin/v1/offline/details" => new OfflinePartitionDetails(query["node"]!, 1, partition, partition == 17, partition == 17 ? "17:2:3" : null, [Group((long)partition)], [Result((long)partition)]),
            "/admin/v1/offline/cache" => new OfflineCacheView("wa-1", 3, [new("rate/key?x=1", 0.5, 0.48, 3, 0.04, true, CacheEpoch)]),
            "/admin/v1/offline/prediction" => new OfflinePrediction(query["node"]!, 1, partition, "17:2:3", double.Parse(query["hours"]!, System.Globalization.CultureInfo.InvariantCulture), [Result(17)]),
            "/admin/v1/triggers/profile" or "/admin/v1/offline/cache/clear" or "/admin/v1/lobby" => new AdminOperation("op-" + request.IdempotencyKey, "fixture", MutationError is null ? AdminOperationState.Succeeded : AdminOperationState.Failed,
                "admin", request.IdempotencyKey!, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null, MutationError is null ? null : new(MutationError, "State changed; refresh and review before retrying.")),
            _ => throw new InvalidOperationException("Unexpected gateway route: " + request.Uri.AbsolutePath),
        };
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new AdminEnvelope<object>(1, DateTimeOffset.UtcNow, data), options: Json) };
        response.Headers.Add("X-Cluster-Gateway-Protocol", "1"); return response;
    }
    private Dictionary<string, string> Features()
    {
        var features = LobbyPartitionSupported ? new Dictionary<string, string> { ["lobbyAnchor"] = "v1", ["lobbyPartition"] = "v1" } : LobbyMoveSupported ? new Dictionary<string, string> { ["lobbyAnchor"] = "v1", ["lobbyMove"] = "v1" } : LobbySupported ? new Dictionary<string,string>() { ["lobbyAnchor"] = "v1" } : Supported ? new Dictionary<string, string> { ["offlinePartitions"] = "v1" } : new();
        if (UnitsSupported) { features["units"] = "v1"; features["lobbyUnit"] = "v1"; }
        return features;
    }

    // units=v1: an online unit with a player, a flip, a parked unit and the lobby unit.
    private UnitSummary[] AllUnits => [.. Units, .. Enumerable.Range(1, ExtraUnits).Select(i => new UnitSummary(2000 + i, UnitState.Online, "node-3", 1,
        null, null, new(i * 1000, 0, 0, 25), 100 + i, 0, false, false, [], new(i, DateTimeOffset.UtcNow.AddMinutes(-2), "node-3", 1, 1, false), null, false))];

    internal static UnitSummary[] Units =>
    [
        new(1001, UnitState.Online, "node-1", 3, null, null, new(1500, -20, 300, 45), 850, 12.5, false, true, [76561198000000001],
            new(41, DateTimeOffset.UtcNow.AddSeconds(-30), "node-1", 3, 7, false), null, false),
        new(1002, UnitState.Flipping, "node-1", 5, "node-2", 6, new(90000, 0, 0, 120), 2400, 150, true, false, [],
            new(40, DateTimeOffset.UtcNow.AddMinutes(-5), "node-1", 5, 2, false), "node-2", false),
        new(1003, UnitState.Offline, null, 2, null, null, new(-4000, 0, 800, 30), null, null, false, false, [],
            new(12, DateTimeOffset.UtcNow.AddHours(-3), "node-2", 2, 3, true), null, false),
        new(1004, UnitState.Online, "node-2", 1, null, null, new(30000000, 0, -250, 80), 120, 0, false, false, [],
            new(9, DateTimeOffset.UtcNow.AddMinutes(-1), "node-2", 1, 1, false), null, true),
    ];

    private HttpResponseMessage UnitsResponse(string tail, Dictionary<string, Microsoft.Extensions.Primitives.StringValues> query)
    {
        object? data = tail switch
        {
            "" => AllUnits.Where(u => (!query.TryGetValue("node", out var node) || u.Owner == node || u.GrantTarget == node)
                && (!query.TryGetValue("state", out var state) || u.State.ToString() == state)).ToArray(),
            "at" => new UnitAtPosition(true, 1001, UnitState.Online, "node-1", -20, 45),
            _ => AllUnits.FirstOrDefault(u => u.Unit.ToString(System.Globalization.CultureInfo.InvariantCulture) == tail) is { } unit
                ? new UnitDetails(unit, unit.Unit == 1002 ? "node-3" : null, unit.Epoch + 1, false, unit.Unit == 1002 ? 2 : 0, 0, 1,
                    unit.Owner is null ? null : 1.5, new string('a', 64), 4096, unit.State == UnitState.Offline)
                : null,
        };
        var response = tail == "at" && UnitAtError is not null
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = JsonContent.Create(new AdminErrorEnvelope(1, DateTimeOffset.UtcNow, new(UnitAtError, "The point lookup failed.")), options: Json) }
            : data is null
            ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = JsonContent.Create(new AdminErrorEnvelope(1, DateTimeOffset.UtcNow, new("unit_not_found", $"Unit {tail} has no owner row.")), options: Json) }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new AdminEnvelope<object>(1, DateTimeOffset.UtcNow, data), options: Json) };
        response.Headers.Add("X-Cluster-Gateway-Protocol", "1"); return response;
    }

    private static OfflineGroupSummary Group(long group) => new(group, [group], "profiling", "Approximate", ["unknown mod logic"], 225000, 225000, []);
    internal static OfflineCompensationResult Result(long group) => new(group, 225000, 1125000, 225000, 3, true, "Approximate", null, -0.25,
        new Dictionary<string, decimal> { ["MyObjectBuilder_Component/SteelPlate"] = 109 }, new Dictionary<long, double> { [31] = 2.5 }, new Dictionary<long, double> { [32] = 2.25 },
        new Dictionary<long, double>(), new Dictionary<long, Dictionary<string, decimal>> { [31] = new() { ["MyObjectBuilder_Ingot/Uranium"] = 0.08m } },
        new Dictionary<long, double> { [34] = 109 }, new Dictionary<long, decimal> { [32] = 1 }, [new(32, false, false, true, 0, 0)], [32]);
    protected override void Dispose(bool disposing)
    {
        if (disposing) { _http.Dispose(); Catalog.Dispose(); Environment.SetEnvironmentVariable(_credential, null); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
        base.Dispose(disposing);
    }
}
