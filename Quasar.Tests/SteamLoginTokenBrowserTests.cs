using Quasar.Client.Ui;
using System.Reflection;
using Bunit;
using Magnetar.Protocol.Runtime;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Quasar.Client.Components;
using Quasar.Services;
using Quasar.Services.Auth;
using Quasar.Services.Backup;
using Xunit;

namespace Quasar.Tests;

// SE-4087: the server editor's Steam login section, rendered in bUnit against the real worker operations.
[Collection("Exact server creation")]
public sealed class SteamLoginTokenBrowserTests : IDisposable
{
    private const string Token = "0123456789ABCDEF0123456789ABCDEF";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "steam-login-browser-" + Guid.NewGuid().ToString("N"));
    private readonly FieldInfo _cache = typeof(MagnetarPaths).GetField("_cachedQuasarDirectory", BindingFlags.NonPublic | BindingFlags.Static)!;
    private readonly object? _previous;

    public SteamLoginTokenBrowserTests() { _previous = _cache.GetValue(null); _cache.SetValue(null, _root); }

    public void Dispose() { _cache.SetValue(null, _previous); TestDirectory.Delete(_root); }

    [Fact]
    public async Task OperatorSetsReplacesAndClearsATokenThatThePageNeverShows()
    {
        await using var context = await ContextAsync();
        var store = context.Services.GetRequiredService<SteamLoginTokenStore>();
        var alpha = context.Render<SteamLoginTokenSettings>(p => p.Add(c => c.UniqueName, "alpha"));
        alpha.WaitForAssertion(() => Assert.Contains("Not set", alpha.Find("[data-testid=steam-login-token-state]").TextContent));
        Assert.Contains("244850", alpha.Markup);
        Assert.Contains("https://steamcommunity.com/dev/managegameservers", alpha.Markup);
        Assert.Contains("Needs Magnetar 2.4.3.17 or newer", alpha.Markup);

        alpha.Find("[data-testid=steam-login-token-input]").Input(Token);
        await alpha.Find("[data-testid=steam-login-token-save]").ClickAsync(new());
        alpha.WaitForAssertion(() => Assert.Contains("Set", alpha.Find("[data-testid=steam-login-token-state]").TextContent));
        Assert.Contains("CDEF", alpha.Markup);
        Assert.DoesNotContain(Token, alpha.Markup);
        Assert.Contains("next time the server starts", alpha.Find("[data-testid=steam-login-token-notice]").TextContent);
        Assert.Equal(Token, store.Get(SteamLoginTokenOwner.Server("alpha")));

        // Another server cannot use the same token.
        var beta = context.Render<SteamLoginTokenSettings>(p => p.Add(c => c.UniqueName, "beta"));
        beta.WaitForAssertion(() => beta.Find("[data-testid=steam-login-token-input]"));
        beta.Find("[data-testid=steam-login-token-input]").Input(Token);
        await beta.Find("[data-testid=steam-login-token-save]").ClickAsync(new());
        beta.WaitForAssertion(() => Assert.Contains("already used by server alpha", beta.Find("[data-testid=steam-login-token-error]").TextContent));
        Assert.Null(store.Get(SteamLoginTokenOwner.Server("beta")));
        Assert.Equal("", beta.Find("[data-testid=steam-login-token-input]").GetAttribute("value") ?? "");

        await alpha.Find("[data-testid=steam-login-token-clear]").ClickAsync(new());
        alpha.WaitForAssertion(() => Assert.Contains("Not set", alpha.Find("[data-testid=steam-login-token-state]").TextContent));
        Assert.Null(store.Get(SteamLoginTokenOwner.Server("alpha")));
    }

    [Fact]
    public async Task UnsavedServersAskToSaveFirstAndClustersExplainTheGateway()
    {
        await using var context = await ContextAsync();
        var unsaved = context.Render<SteamLoginTokenSettings>(p => p.Add(c => c.UniqueName, ""));
        Assert.NotNull(unsaved.Find("[data-testid=steam-login-token-unsaved]"));
        var cluster = context.Render<SteamLoginTokenSettings>(p => p.Add(c => c.UniqueName, "").Add(c => c.Cluster, true));
        Assert.Contains("Cluster Gateway", cluster.Markup);
        Assert.Contains("game nodes never use the token", cluster.Markup);
        Assert.DoesNotContain("Needs Magnetar", cluster.Markup);
    }

    [Fact]
    public async Task LaunchArgumentsWithALoginTokenAreRefusedOnSave()
    {
        await using var context = await ContextAsync();
        var catalog = context.Services.GetRequiredService<DedicatedServerCatalog>();
        var draft = catalog.GetServer("alpha")!;
        draft.LaunchArguments = "-verbose -loginToken " + Token;
        var refused = Assert.Throws<Quasar.Plugin.Abstractions.Operations.QuasarOperationException>(() =>
            Quasar.Services.Plugins.QuasarFleetDashboardOperations.ValidateEditor(context.Services, draft));
        Assert.Contains("-loginToken", refused.Message);
        Assert.DoesNotContain(Token, refused.Message);
    }

    private async Task<OperationsBrowserContext> ContextAsync()
    {
        var context = new OperationsBrowserContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddQuasarUi();
        var auth = context.AddAuthorization();
        auth.SetAuthorized("editor");
        auth.SetPolicies(QuasarPolicyNames.CanEditServers, QuasarPolicyNames.CanEditConfigs);
        var maintenance = new ServerRestoreCoordinator();
        var catalog = new DedicatedServerCatalog(NullLogger<DedicatedServerCatalog>.Instance, maintenance);
        var profiles = new QuasarConfigProfileCatalog(NullLogger<QuasarConfigProfileCatalog>.Instance);
        context.Services.AddSingleton(maintenance).AddSingleton(catalog).AddSingleton(profiles)
            .AddSingleton(new SteamLoginTokenStore(new EphemeralDataProtectionProvider(), Path.Combine(_root, "steam-login-tokens.json")));
        await profiles.UpsertAsync(new() { ConfigProfileId = "profile", Name = "Profile" });
        await catalog.UpsertAsync(new() { UniqueName = "alpha", DisplayName = "Alpha", ConfigProfileId = "profile", WorldSaveName = "Main", ServerPort = 27016 });
        await catalog.UpsertAsync(new() { UniqueName = "beta", DisplayName = "Beta", ConfigProfileId = "profile", WorldSaveName = "Main", ServerPort = 27017 });
        return context;
    }
}
