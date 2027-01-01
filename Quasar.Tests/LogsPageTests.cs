using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Client.Components;
using Quasar.Client.Ui;
using Quasar.Models;
using Quasar.Services;
using Quasar.Services.PluginSdk;
using Xunit;

namespace Quasar.Tests;

[Collection("Exact server creation")]
public sealed class LogsPageTests
{
    [Fact]
    public async Task FollowsPausesFiltersAndLoadsOlderEntries()
    {
        using var directory = new TemporaryQuasarDirectory();
        using var servers = new DedicatedServerCatalog(NullLogger<DedicatedServerCatalog>.Instance);
        await servers.UpsertAsync(new DedicatedServerDefinition { UniqueName = "alpha", DisplayName = "Alpha", WorldSaveName = "World" });
        var folder = DedicatedServerPathResolver.Resolve(servers.GetServer("alpha")!).DedicatedServerAppDataPath;
        Directory.CreateDirectory(folder);
        var log = Path.Combine(folder, "SpaceEngineersDedicated_1.log");
        await File.WriteAllLinesAsync(log, Enumerable.Range(0, 700).Select(i => Line(i, $"<b>entry</b> {i}")));

        await using var context = new OperationsBrowserContext();
        context.Services.AddQuasarUi();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton(servers);
        context.Services.AddSingleton(new PluginLogStream());
        context.Services.AddSingleton<AuthenticationStateProvider>(new Viewer());
        context.Services.AddSingleton<IAuthorizationService>(new Allowed());
        context.Services.AddSingleton<ViewerTimeZone>();
        var page = context.Render<LogsView>();
        await page.WaitForAssertionAsync(() => Assert.Equal(500, page.FindAll(".logs-line").Count));
        Assert.Contains("<b>entry</b> 699", page.FindAll(".logs-text")[^1].TextContent);

        await File.AppendAllLinesAsync(log, [Line(700, "save failed")]);
        await page.WaitForAssertionAsync(() => Assert.Equal(501, page.FindAll(".logs-line").Count), TimeSpan.FromSeconds(15));
        Assert.NotNull(page.FindAll(".logs-level")[^1].ClassList.SingleOrDefault(name => name == "quasar-tone-error"));

        await Button(page, "Load older entries").ClickAsync(new());
        Assert.Equal(701, page.FindAll(".logs-line").Count);
        Assert.Contains("701 entries, paused", page.Markup);
        Assert.DoesNotContain("Load older entries", page.Markup);

        await File.AppendAllLinesAsync(log, [Line(701, "while paused")]);
        await Button(page, "Resume").ClickAsync(new());
        Assert.Contains("while paused", page.FindAll(".logs-text")[^1].TextContent);

        await page.Find("input[type=search]").ChangeAsync(new() { Value = "FAILED" });
        Assert.Contains("save failed", Assert.Single(page.FindAll(".logs-text")).TextContent);
    }

    private static string Line(int second, string text) =>
        $"{new DateTime(2026, 12, 30, 10, 0, 0).AddSeconds(second):yyyy-MM-dd HH:mm:ss.fff} - Thread:   1 ->  {text}";

    private static AngleSharp.Dom.IElement Button(IRenderedComponent<LogsView> page, string text) =>
        page.FindAll("button").Single(button => button.TextContent.Trim() == text);

    private sealed class Viewer : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity("test"))));
    }

    private sealed class Allowed : IAuthorizationService
    {
        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, IEnumerable<IAuthorizationRequirement> requirements) =>
            Task.FromResult(AuthorizationResult.Success());
        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, string policyName) =>
            Task.FromResult(AuthorizationResult.Success());
    }
}
