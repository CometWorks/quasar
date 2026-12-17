using System.Globalization;
using System.Text.Json;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Quasar.Components.Pages;
using Quasar.Services;
using Quasar.Services.Analytics;
using Xunit;

namespace Quasar.Tests;

public sealed class ViewerTimeZoneTests
{
    private static readonly DateTimeOffset Sample = new(2026, 11, 8, 13, 55, 7, TimeSpan.Zero);

    [Fact]
    public void PluginsCanResolveTheOriginalWorkerTypeName() =>
        Assert.Equal(typeof(ViewerTimeZone), Type.GetType("Quasar.Services.ViewerTimeZone, Quasar", throwOnError: true));

    // Without browser Intl (no in-process JS runtime) the display falls back to the invariant pattern.
    private static string Invariant(DateTime local) => local.ToString(ViewerTimeZone.Pattern, CultureInfo.InvariantCulture);

    private static string Display(DateTimeOffset value, TimeZoneInfo? zone) => new ViewerTimeZone(zone).Format(value);

    [Fact]
    public void UnknownZoneShowsUtcWithSuffix() =>
        Assert.Equal(
            "2026\u201111\u201108\u00A013:55:07\u00A0UTC",
            Display(Sample, null)
        );

    public static TheoryData<string, DateTime> Zones => new()
    {
        { "Europe/Budapest", new DateTime(2026, 11, 8, 14, 55, 7) },
        { "America/Los_Angeles", new DateTime(2026, 11, 8, 5, 55, 7) },
        { "Asia/Kolkata", new DateTime(2026, 11, 8, 19, 25, 7) },
        { "UTC", new DateTime(2026, 11, 8, 13, 55, 7) },
    };

    [Theory]
    [MemberData(nameof(Zones))]
    public void NamedZoneShowsViewerWallClock(string zone, DateTime expected) =>
        Assert.Equal(Invariant(expected), Display(Sample, ViewerTimeZone.Resolve(zone, null)));

    [Fact]
    public void NamedZoneFollowsDaylightSavingOfTheTimestamp()
    {
        var zone = ViewerTimeZone.Resolve("Europe/Budapest", 60);
        Assert.Equal(
            Invariant(new DateTime(2026, 7, 1, 14, 0, 0)),
            Display(new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero), zone)
        );
    }

    [Fact]
    public void UnknownZoneNameFallsBackToTheBrowserOffset()
    {
        var zone = ViewerTimeZone.Resolve("Not/A_Zone", -300);
        Assert.Equal(Invariant(new DateTime(2026, 11, 8, 8, 55, 7)), Display(Sample, zone));
    }

    [Fact]
    public void DisplayDoesNotFollowTheDotNetCulturePattern()
    {
        // zh-CN "G" can print midnight as 上午12:44:43 (DIS-0207); the display must not use .NET culture patterns.
        var midnight = new DateTimeOffset(2026, 12, 17, 0, 44, 43, TimeSpan.Zero);
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("zh-CN");
            Assert.Equal("2026\u201112\u201117\u00A000:44:43\u00A0UTC", Display(midnight, null));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public async Task BrowserIntlFormatsTheViewerWallClock()
    {
        await using var context = new QuasarBunitContext();
        var calls = context
            .JSInterop.Setup<string?>("quasarConfigs.formatDisplayTime", _ => true)
            .SetResult("browser text");
        var js = (Microsoft.JSInterop.IJSInProcessRuntime)context.JSInterop.JSRuntime;
        var viewer = new ViewerTimeZone(ViewerTimeZone.Resolve("Asia/Kolkata", null), js);

        Assert.Equal("browser text", viewer.Format(Sample));
        Assert.Equal("browser text", viewer.Format(Sample.AddMilliseconds(400)));
        Assert.Equal("browser text", viewer.FormatStacked(Sample));

        var invocations = context.JSInterop.Invocations["quasarConfigs.formatDisplayTime"];
        // The same wall-clock second is formatted once; stacked text is its own entry.
        Assert.Equal(2, invocations.Count);
        // Kolkata wall clock 2026-11-08 19:25:07, sent as milliseconds of that wall clock in UTC.
        var wallClockMs = new DateTimeOffset(2026, 11, 8, 19, 25, 7, TimeSpan.Zero).ToUnixTimeMilliseconds();
        Assert.Equal([wallClockMs, false], invocations[0].Arguments);
        Assert.Equal([wallClockMs, true], invocations[1].Arguments);
    }

    [Fact]
    public async Task UnknownZoneKeepsTheUtcSuffixOnBrowserText()
    {
        await using var context = new QuasarBunitContext();
        context.JSInterop.Setup<string?>("quasarConfigs.formatDisplayTime", _ => true).SetResult("12/17/26, 12:44:43\u202FAM");
        var viewer = new ViewerTimeZone(null, (Microsoft.JSInterop.IJSInProcessRuntime)context.JSInterop.JSRuntime);
        Assert.Equal("12/17/26, 12:44:43\u202FAM\u00A0UTC", viewer.Format(Sample));
    }

    [Fact]
    public async Task BrowserFailureFallsBackToTheInvariantPattern()
    {
        await using var context = new QuasarBunitContext();
        context.JSInterop.Setup<string?>("quasarConfigs.formatDisplayTime", _ => true).SetException(new Microsoft.JSInterop.JSException("no Intl"));
        var viewer = new ViewerTimeZone(ViewerTimeZone.Resolve("UTC", null), (Microsoft.JSInterop.IJSInProcessRuntime)context.JSInterop.JSRuntime);
        Assert.Equal(Invariant(Sample.UtcDateTime), viewer.Format(Sample));
        Assert.Equal("2026\u201111\u201108\n13:55:07", viewer.FormatStacked(Sample));
        // After one failure the viewer stops asking the browser.
        Assert.Single(context.JSInterop.Invocations["quasarConfigs.formatDisplayTime"]);
    }

    [Fact]
    public void StandardPatternStaysInvariantForLogsAndData() =>
        Assert.Equal("2026\u201111\u201108\u00A013:55:07",
            Sample.UtcDateTime.ToString(ViewerTimeZone.Pattern, CultureInfo.InvariantCulture));

    [Fact]
    public void NothingUsableLeavesTheZoneUnknown() =>
        Assert.Null(ViewerTimeZone.Resolve(null, null));

    [Fact]
    public async Task DisplaySettingsSaveAndRestoreTheBrowserDefault()
    {
        await using var context = new QuasarBunitContext();
        var viewer = context.Services.GetRequiredService<ViewerTimeZone>();
        var browser = new ViewerTimeZone.BrowserTimeZone("America/New_York", -300, null);
        context
            .JSInterop.Setup<ViewerTimeZone.BrowserTimeZone>("quasarConfigs.getTimeZone")
            .SetResult(browser);
        context.JSInterop.SetupVoid("quasarConfigs.setLocalStorage", _ => true).SetVoidResult();
        SetupEchoFormatter(context);
        await viewer.InitializeAsync(context.JSInterop.JSRuntime);

        var page = context.Render<DisplaySettings>();
        Assert.Contains("(America/New_York)", page.Find("#quasar-time-zone-help").TextContent);
        Assert.Equal(Echo(new DateTime(2026, 11, 8, 8, 55, 7), false), viewer.Format(Sample));
        page.Find("input").Change("Asia/Kolkata");
        page.Find("form").Submit();
        Assert.Equal("Asia/Kolkata", viewer.PreferredId);
        Assert.Equal(Echo(new DateTime(2026, 11, 8, 19, 25, 7), true), viewer.FormatStacked(Sample));
        Assert.Equal(
            "Asia/Kolkata",
            context.JSInterop.Invocations["quasarConfigs.setLocalStorage"].Single().Arguments[1]
        );
        var utc = viewer.FromViewer(new DateTime(2026, 11, 8, 19, 25, 7));
        Assert.Equal(Sample, utc);
        Assert.Equal(TimeSpan.Zero, utc.Offset);

        page.Find("input").Change("Unknown/Zone");
        page.Find("form").Submit();
        Assert.Equal("Asia/Kolkata", viewer.PreferredId);

        page.Find("button[type=button]").Click();
        Assert.Null(viewer.PreferredId);
        Assert.Equal(Echo(new DateTime(2026, 11, 8, 8, 55, 7), false), viewer.Format(Sample));
    }

    [Fact]
    public async Task NewCircuitAppliesTheSavedZone()
    {
        await using var context = new QuasarBunitContext();
        var viewer = new ViewerTimeZone();
        context
            .JSInterop.Setup<ViewerTimeZone.BrowserTimeZone>("quasarConfigs.getTimeZone")
            .SetResult(new("America/New_York", -300, "Asia/Tokyo"));
        SetupEchoFormatter(context);

        await viewer.InitializeAsync(context.JSInterop.JSRuntime);

        Assert.Equal(Echo(new DateTime(2026, 11, 8, 22, 55, 7), false), viewer.Format(Sample));

        var config = new AnalyticsViewConfig
        {
            CustomFromDate = new DateTime(2026, 11, 8),
            CustomFromTime = new TimeSpan(8, 55, 7),
        };
        Assert.True(config.MigrateCustomRange(viewer, new DateTime(2026, 11, 8)));
        Assert.Equal(Sample, config.CustomFromUtc);
        Assert.Equal(TimeSpan.Zero, config.CustomFromUtc!.Value.Offset);
        Assert.Equal(
            new DateTime(2026, 11, 8, 22, 55, 7),
            viewer.ToViewer(config.CustomFromUtc.Value)
        );
        Assert.DoesNotContain("CustomFromDate", JsonSerializer.Serialize(config));
    }

    [Fact]
    public void OtherTimestampShapesFormatTheSame()
    {
        var viewer = new ViewerTimeZone();
        var expected = Invariant(new DateTime(2026, 11, 8, 13, 55, 7)) + "\u00A0UTC";
        Assert.Equal(expected, viewer.FormatTicks(Sample.UtcTicks));
        Assert.Equal(expected, viewer.Format(Sample.UtcDateTime));
        Assert.Equal(expected, viewer.Format(DateTime.SpecifyKind(Sample.UtcDateTime, DateTimeKind.Unspecified)));
        Assert.Equal("never", viewer.Format((DateTimeOffset?)null, "never"));
    }

    [Fact]
    public void ViewerWallClockRoundTripsToTheSameInstant()
    {
        var viewer = new ViewerTimeZone(ViewerTimeZone.Resolve("America/New_York", null));
        var wallClock = viewer.ToViewer(Sample);
        Assert.Equal(new DateTime(2026, 11, 8, 8, 55, 7), wallClock);
        Assert.Equal(Sample, viewer.FromViewer(wallClock));
    }

    // Stands in for the browser: echoes the wall clock it was given, so tests see which time was asked for.
    private static string Echo(DateTime wallClock, bool stacked) =>
        $"{(stacked ? "stacked" : "full")}:{new DateTimeOffset(wallClock, TimeSpan.Zero).ToUnixTimeMilliseconds()}";

    private static void SetupEchoFormatter(QuasarBunitContext context) =>
        context.JSInterop.AddInvocationHandler(new EchoFormatter());

    private sealed class EchoFormatter()
        : JSRuntimeInvocationHandler<string?>(
            invocation => invocation.Identifier == "quasarConfigs.formatDisplayTime",
            isCatchAllHandler: false
        )
    {
        protected override Task<string?> HandleAsync(JSRuntimeInvocation invocation) =>
            Task.FromResult<string?>(
                $"{((bool)invocation.Arguments[1]! ? "stacked" : "full")}:{invocation.Arguments[0]}"
            );
    }
}
