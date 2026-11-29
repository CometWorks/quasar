using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Bunit;
using Bunit.TestDoubles;
using Magnetar.Protocol.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.JSInterop;
using MudBlazor.Services;
using Quasar.Client;
using Quasar.Client.Clusters;
using Quasar.Client.Components;
using Quasar.Client.Ui.Toasts;
using Quasar.Components.Pages;
using Quasar.Components.Shared;
using Quasar.Models;
using Quasar.Services;
using Quasar.Ui;
using Quasar.Ui.Testing;
using Xunit;

namespace Quasar.Tests.Ui;

// Fixes from review round C1 in the host's native UI code: toasts, the testing doubles, the appearance page and the
// cluster page's poll timer.
public sealed class QuasarC1FixHostTests
{
    private static readonly DateTimeOffset FakeStart = new(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);

    // The 48-bit Unix millisecond timestamp at the front of a version 7 id.
    private static long IdMilliseconds(Guid id)
    {
        var bytes = id.ToByteArray(bigEndian: true);
        long milliseconds = 0;
        for (var index = 0; index < 6; index++)
            milliseconds = (milliseconds << 8) | bytes[index];
        return milliseconds;
    }

    [Fact]
    public void AToastIdIsStampedWithTheAppsClock()
    {
        var time = new FakeTimeProvider(FakeStart);
        using var service = new QuasarToastService(time, new QuasarToastHostOptions());

        var id = service.Add("Stamped");

        Assert.Equal(7, id.Version);
        Assert.Equal(FakeStart.ToUnixTimeMilliseconds(), IdMilliseconds(id));
        Assert.Equal(FakeStart, Assert.Single(service.Snapshot).CreatedAt);
    }

    [Fact]
    public void AToastAddedOnATestClockBefore1970StillGetsAnId()
    {
        using var service = new QuasarToastService(new FakeTimeProvider(new DateTimeOffset(1969, 7, 20, 0, 0, 0, TimeSpan.Zero)),
            new QuasarToastHostOptions());

        var id = service.Add("Moon");

        Assert.Equal(0, IdMilliseconds(id));
        Assert.Equal(1969, Assert.Single(service.Snapshot).CreatedAt.Year);
    }

    [Fact]
    public async Task TheRecordingServicesReadTheClockRegisteredInTheTestContext()
    {
        await using var context = new QuasarUiTestContext();
        var time = new FakeTimeProvider(FakeStart);
        // The context's services are built by its constructor, so a test's own services come in as a fallback provider.
        await using var testServices = new ServiceCollection().AddSingleton<TimeProvider>(time).BuildServiceProvider();
        context.Services.AddFallbackServiceProvider(testServices);

        var toastId = context.Toasts.Add("Saved");
        var toast = Assert.Single(context.Toasts.Snapshot);
        Assert.Equal(FakeStart, toast.CreatedAt);
        Assert.Equal(FakeStart.ToUnixTimeMilliseconds(), IdMilliseconds(toastId));

        // The clock is read at each record, so an advanced fake clock shows in the next one.
        time.Advance(TimeSpan.FromMinutes(3));
        context.Toasts.Add("Later");
        Assert.Equal(FakeStart.AddMinutes(3), context.Toasts.Snapshot[1].CreatedAt);

        var dialog = await context.Dialogs.ShowAsync<QuasarC1FixHostDialog>("Title");
        Assert.Equal(FakeStart.AddMinutes(3).ToUnixTimeMilliseconds(), IdMilliseconds(dialog.Id));

        // After a render the clock is still the one read, and components run in an interactive WebAssembly renderer.
        using var cut = context.Render<QuasarC1FixHostDialog>();
        Assert.Equal("WebAssembly True", cut.Markup);
        time.Advance(TimeSpan.FromMinutes(1));
        context.Toasts.Add("Built");
        Assert.Equal(FakeStart.AddMinutes(4), context.Toasts.Snapshot[2].CreatedAt);
    }

    [Fact]
    public void ARecordingToastServiceMadeOnItsOwnUsesTheSystemClock()
    {
        var service = new QuasarRecordingToastService();
        var before = TimeProvider.System.GetUtcNow();
        service.Add("Now");
        var after = TimeProvider.System.GetUtcNow();

        Assert.InRange(Assert.Single(service.Snapshot).CreatedAt, before, after);
    }

    // A clock that records the timers it is asked for.
    private sealed class TimerRecordingClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        public System.Collections.Concurrent.ConcurrentQueue<TimeSpan> Periods { get; } = new();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Periods.Enqueue(period);
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    // Answers the cluster page's two reads; every other browser call returns nothing.
    private sealed class ClusterReads : IJSRuntime
    {
        private int _dashboardReads;
        public int DashboardReads => Volatile.Read(ref _dashboardReads);

        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => InvokeAsync<T>(identifier, default, args);

        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier != "quasarSdk.readText" || args is not [_, string operation, ..])
                return ValueTask.FromResult(default(T)!);

            object value = operation == "cluster.dashboard"
                ? Dashboard(Interlocked.Increment(ref _dashboardReads))
                : new ClusterRuntime(null, null, null, [], null, [], [], [], false, null, null, "", null, null, null, false, "", "", null, null, null);
            return ValueTask.FromResult((T)(object)JsonSerializer.Serialize(value));
        }

        private static ClusterDashboard Dashboard(int read) =>
            new("alpha", "Alpha cluster " + read.ToString(CultureInfo.InvariantCulture), false, false, false, false, null, null, false, null, null, null, null,
                false, false, false, "", null, 0, 0, [], [], "", "");
    }

    [Fact]
    public async Task TheClusterPagePollsOnTheAppsClock()
    {
        await using var context = new QuasarBunitContext();
        context.Services.AddMudServices();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var time = new TimerRecordingClock(FakeStart);
        context.Services.AddSingleton<TimeProvider>(time);
        var reads = new ClusterReads();
        context.Services.AddSingleton(new DashboardSdk(reads));
        context.ComponentFactories.AddStub<BrowserClusterNotice>();
        context.ComponentFactories.AddStub<ClusterConsoleButton>();
        context.ComponentFactories.AddStub<ClusterDeleteButton>();
        context.ComponentFactories.Add<ClusterAdminPanel, ClusterDetailPageTests.AdminStub>();
        context.ComponentFactories.AddStub<ClusterDetailPanel>();
        context.ComponentFactories.AddStub<ClusterFleetPanel>();
        context.ComponentFactories.AddStub<ClusterPartitionsPanel>();
        context.ComponentFactories.AddStub<ClusterContentPanel>();
        context.ComponentFactories.AddStub<ClusterDeploymentPanel>();

        using var page = context.Render<ClusterDetail>(p => p.Add(c => c.UniqueName, "alpha"));
        await page.WaitForAssertionAsync(() => Assert.Contains("Alpha cluster 1", page.Markup, StringComparison.Ordinal), QuasarUiTestDefaults.WaitTimeout);

        // The 5 second poll is a timer of the app's clock, so advancing that clock runs the next read.
        await page.WaitForAssertionAsync(() => Assert.Contains(TimeSpan.FromSeconds(5), time.Periods), QuasarUiTestDefaults.WaitTimeout);
        time.Advance(TimeSpan.FromSeconds(5));
        await page.WaitForAssertionAsync(() => Assert.Contains("Alpha cluster 2", page.Markup, StringComparison.Ordinal), QuasarUiTestDefaults.WaitTimeout);
        Assert.Equal(2, reads.DashboardReads);
    }
}

// A component for the recording dialog service to record; it writes the renderer it runs in.
public sealed class QuasarC1FixHostDialog : Microsoft.AspNetCore.Components.ComponentBase
{
    protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder) =>
        builder.AddContent(0, $"{RendererInfo.Name} {RendererInfo.IsInteractive}");
}

// These change the shared Quasar data folder, so they run with the other appearance tests, one at a time.
[Collection("Native appearance")]
public sealed class QuasarC1FixHostAppearanceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "quasar-c1-host-" + Guid.NewGuid().ToString("N"));
    private readonly FieldInfo _cache = typeof(MagnetarPaths).GetField("_cachedQuasarDirectory", BindingFlags.NonPublic | BindingFlags.Static)!;
    private readonly object? _previousRoot;
    private readonly List<IDisposable> _handlers = [];

    public QuasarC1FixHostAppearanceTests()
    {
        _previousRoot = _cache.GetValue(null);
        Directory.CreateDirectory(_root);
        _cache.SetValue(null, _root);
    }

    private IRenderedComponent<Quasar.Client.Administration.AppearancePage> RenderPage(QuasarBunitContext context, BrandingService branding,
        Action<BunitJSInterop>? darkMode = null)
    {
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.AddAuthorization().SetAuthorized("admin");
        context.Services.AddDirectCoreOperations();
        context.Services.AddSingleton(provider => new DashboardSdk(new DashboardTestTransport(provider)));
        if (darkMode is null)
        {
            // The handler stays registered until the test ends.
            var dark = context.JSInterop.Setup<bool>("quasarSdk.darkMode");
            _handlers.Add(dark);
            dark.SetResult(true);
        }
        else
            darkMode(context.JSInterop);
        context.Services.AddSingleton(branding);
        return context.Render<Quasar.Client.Administration.AppearancePage>();
    }

    private static Task WaitForLoadAsync(IRenderedComponent<Quasar.Client.Administration.AppearancePage> page) =>
        page.WaitForAssertionAsync(() => Assert.False(page.Find("fieldset").HasAttribute("disabled")), QuasarUiTestDefaults.WaitTimeout);

    [Theory]
    [InlineData("Midnight", "midnight")]
    [InlineData(" HIGH-contrast ", "high-contrast")]
    [InlineData("midnight", "midnight")]
    public void ABuiltInPresetIdIsStoredInItsOwnForm(string stored, string expected)
    {
        Assert.Equal(expected, BrandingSettings.Normalize(new BrandingSettings { PresetId = stored }).PresetId);
    }

    [Fact]
    public void AnUnknownPresetIdIsKeptAndTheOldDefaultPairStillUpgradesInAnyCase()
    {
        Assert.Equal("retired", BrandingSettings.Normalize(new BrandingSettings { PresetId = " retired " }).PresetId);
        var old = new BrandingSettings { PresetId = " Quasar ", LightPalette = ThemePalette.LegacyQuasarLight(), DarkPalette = ThemePalette.LegacyQuasarDark() };
        var upgraded = BrandingSettings.Normalize(old);
        Assert.Equal(BrandingPresets.QuasarId, upgraded.PresetId);
        Assert.Equal("#00c0fd", upgraded.DarkPalette.Primary);
    }

    [Theory]
    [InlineData("Midnight", "midnight")]
    [InlineData("retired", "__custom")]
    public async Task ThePresetListShowsTheStoredPreset(string stored, string selected)
    {
        await File.WriteAllTextAsync(MagnetarPaths.GetQuasarBrandingPath(), $$"""{ "presetId": "{{stored}}", "appName": "Preset fleet" }""");
        using var branding = new BrandingService(NullLogger<BrandingService>.Instance);
        await using var context = new QuasarBunitContext();

        using var page = RenderPage(context, branding);
        await WaitForLoadAsync(page);

        Assert.Equal(selected, page.Find("select").GetAttribute("value"));
    }

    [Fact]
    public async Task ThePageShowsTheLoadedSettingsNotItsStartingDefaults()
    {
        using var branding = new BrandingService(NullLogger<BrandingService>.Instance);
        var seeded = BrandingSettings.Normalize(null);
        seeded.AppName = "Seeded fleet";
        await branding.SaveAsync(seeded);
        foreach (bool dark in new[] { true, false })
        {
            await using var logo = new MemoryStream([1]);
            await branding.SaveLogoAsync(dark, logo, ".png");
        }
        await using var context = new QuasarBunitContext();

        using var page = RenderPage(context, branding);
        await WaitForLoadAsync(page);

        Assert.Equal("Seeded fleet", page.FindAll("input[type=text]")[0].GetAttribute("value"));
        Assert.Contains("/branding/", page.Find("img[alt='Dark-mode logo preview']").GetAttribute("src"), StringComparison.Ordinal);
        Assert.Contains("/branding/", page.Find("img[alt='Light-mode logo preview']").GetAttribute("src"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailedLoadIsShownAndLeavesNothingToSave()
    {
        using var branding = new BrandingService(NullLogger<BrandingService>.Instance);
        var saves = 0;
        branding.Changed += () => Interlocked.Increment(ref saves);
        await using var context = new QuasarBunitContext();

        // Not a browser call error: the page still shows it and stays disabled.
        using var page = RenderPage(context, branding,
            js => js.Setup<bool>("quasarSdk.darkMode").SetException(new InvalidOperationException("Theme mode unavailable.")));
        await page.WaitForAssertionAsync(() => Assert.Contains("Theme mode unavailable.", page.Find("[role=alert]").TextContent, StringComparison.Ordinal),
            QuasarUiTestDefaults.WaitTimeout);
        Assert.True(page.Find("fieldset").HasAttribute("disabled"));

        // A submit or a reset that reaches the handlers anyway saves nothing.
        await page.Find("form").SubmitAsync();
        await page.FindAll("button").Single(button => button.TextContent.Contains("Reset to Quasar default", StringComparison.Ordinal)).ClickAsync();
        Assert.Equal(0, Volatile.Read(ref saves));
        Assert.Contains("Theme mode unavailable.", page.Find("[role=alert]").TextContent, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        foreach (var handler in _handlers)
            handler.Dispose();

        _cache.SetValue(null, _previousRoot);
        TestDirectories.Delete(_root);
    }
}
