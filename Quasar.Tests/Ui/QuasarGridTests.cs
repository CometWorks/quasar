using System.Globalization;
using System.Text.RegularExpressions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Quasar.Client.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>QuasarGrid, QuasarGridItem, the size callback and the app-wide grid option.</summary>
public sealed partial class QuasarGridTests
{
    private static readonly int[] ExpectedThresholds = [600, 960, 1280, 1920, 2560];

    [GeneratedRegex(@"@container quasar-grid \(min-width: (?<width>\d+)px\)", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 5000)]
    private static partial Regex ContainerBreakpoint { get; }

    [GeneratedRegex(@"@media \(min-width: (?<width>\d+)px\) \{\s*\.quasar-grid-viewport", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 5000)]
    private static partial Regex WindowBreakpoint { get; }

    private static RenderFragment Text(string text) => builder => builder.AddContent(0, text);

    private static DotNetObjectReference<QuasarSizeObserver> TheObserver(BunitContext context) =>
        (DotNetObjectReference<QuasarSizeObserver>)context.JSInterop.Invocations
            .Single(call => call.Identifier == "quasarUi.sizeObserve")
            .Arguments[1]!;

    [Fact]
    public void AGridIsOneDivWithTheGridClassTheExtraClassAndAttributes()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarGrid>(p => p
            .Add(x => x.Class, "mine")
            .AddUnmatched("data-test", "grid")
            .Add(x => x.ChildContent, Text("content")));

        var grid = cut.Find("div.quasar-grid");
        Assert.Equal("quasar-grid mine", grid.ClassName);
        Assert.Equal("grid", grid.GetAttribute("data-test"));
        Assert.Null(grid.GetAttribute("style"));
        Assert.Equal("content", grid.TextContent);
    }

    [Fact]
    public void SpacingWritesOnlyAStepCountSoTheThemeKeepsTheGap()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarGrid>(p => p.Add(x => x.Spacing, 6));

        var grid = cut.Find("div.quasar-grid");
        Assert.Equal("quasar-grid", grid.ClassName);
        Assert.Equal("--quasar-grid-spacing:6", grid.GetAttribute("style"));
        Assert.DoesNotContain("gap", grid.GetAttribute("style"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(21)]
    public void ASpacingOutsideTheRangeIsIgnoredNotThrown(int spacing)
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarGrid>(p => p.Add(x => x.Spacing, spacing));

        var grid = cut.Find("div.quasar-grid");
        Assert.Null(grid.GetAttribute("style"));
    }

    [Fact]
    public void FollowWindowAddsTheWindowClass()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarGrid>(p => p.Add(x => x.FollowWindow, true));

        Assert.Contains("quasar-grid-viewport", cut.Find("div.quasar-grid").ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void TheAppOptionDecidesWhenTheGridDoesNotSay()
    {
        using var context = new BunitContext();
        context.Services.AddSingleton(new QuasarGridOptions { FollowWindow = true });

        using var unset = context.Render<QuasarGrid>();
        using var off = context.Render<QuasarGrid>(p => p.Add(x => x.FollowWindow, false));

        Assert.Contains("quasar-grid-viewport", unset.Find("div.quasar-grid").ClassList, StringComparer.Ordinal);
        Assert.DoesNotContain("quasar-grid-viewport", off.Find("div.quasar-grid").ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void WithoutAnAppOptionAGridFollowsItsOwnBox()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarGrid>();

        Assert.DoesNotContain("quasar-grid-viewport", cut.Find("div.quasar-grid").ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void MinColumnWidthTurnsOnAutoFitAndIntrinsicWidthSetsItsToken()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarGrid>(p => p
            .Add(x => x.MinColumnWidth, "16rem")
            .Add(x => x.IntrinsicWidth, "30rem")
            .Add(x => x.Spacing, 2));

        var grid = cut.Find("div.quasar-grid");
        Assert.Contains("quasar-grid-auto", grid.ClassList, StringComparer.Ordinal);
        Assert.Equal("--quasar-grid-spacing:2;--quasar-grid-own-min:16rem;--quasar-grid-own-intrinsic-width:30rem", grid.GetAttribute("style"));
    }

    [Fact]
    public void AStyleThePagePassesJoinsTheGridsOwnInsteadOfReplacingIt()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarGrid>(p => p
            .Add(x => x.Spacing, 2)
            .AddUnmatched("style", "margin-top:8px;")
            .AddUnmatched("data-test", "grid"));

        var grid = cut.Find("div.quasar-grid");
        Assert.Equal("--quasar-grid-spacing:2;margin-top:8px", grid.GetAttribute("style"));
        Assert.Equal("grid", grid.GetAttribute("data-test"));
    }

    [Fact]
    public async Task ThePlainGridClassFollowsTheThemeStepSizeAndResetsItsOwnValuesForNestedGrids()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Quasar.sln")))
            directory = directory.Parent;

        var root = directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
        var css = QuasarSourceText.Code(await File.ReadAllTextAsync(Path.Combine(root, "Quasar", "wwwroot", "quasar-ui.css")));
        var start = css.IndexOf(".quasar-grid {", StringComparison.Ordinal);
        var rule = css[start..css.IndexOf('}', start)];

        Assert.Contains("--quasar-grid-spacing: 3;", rule, StringComparison.Ordinal);
        Assert.Contains("gap: var(--quasar-grid-gap, calc(var(--quasar-grid-spacing) * var(--quasar-grid-unit, 4px)));", rule, StringComparison.Ordinal);
        Assert.Contains("--quasar-grid-own-min: initial;", rule, StringComparison.Ordinal);
        Assert.Contains("--quasar-grid-own-intrinsic-width: initial;", rule, StringComparison.Ordinal);
    }

    [Fact]
    public void ALengthThatIsNotPlainIsIgnoredNotThrown()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarGrid>(p => p
            .Add(x => x.MinColumnWidth, "big")
            .Add(x => x.IntrinsicWidth, "url(x)"));

        var grid = cut.Find("div.quasar-grid");
        Assert.DoesNotContain("quasar-grid-auto", grid.ClassList, StringComparer.Ordinal);
        Assert.Null(grid.GetAttribute("style"));
    }

    [Theory]
    [InlineData(12, 0, 6, 0, "quasar-col-12 quasar-col-md-6")]
    [InlineData(12, 6, 3, 0, "quasar-col-12 quasar-col-sm-6 quasar-col-md-3")]
    [InlineData(0, 0, 0, 4, "quasar-col-12 quasar-col-lg-4")]
    [InlineData(4, 0, 0, 0, "quasar-col-4")]
    public void AnItemTurnsItsColumnCountsIntoTheGridClasses(int xs, int sm, int md, int lg, string expected)
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarGridItem>(p => p
            .Add(x => x.Xs, xs)
            .Add(x => x.Sm, sm)
            .Add(x => x.Md, md)
            .Add(x => x.Lg, lg));

        Assert.Equal(expected, cut.Find("div").ClassName);
    }

    [Fact]
    public void AnItemWithAllBandsAndAnExtraClass()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarGridItem>(p => p
            .Add(x => x.Xs, 12).Add(x => x.Sm, 6).Add(x => x.Md, 4).Add(x => x.Lg, 3).Add(x => x.Xl, 2).Add(x => x.Xxl, 1)
            .Add(x => x.Class, "mine"));

        Assert.Equal(
            "quasar-col-12 quasar-col-sm-6 quasar-col-md-4 quasar-col-lg-3 quasar-col-xl-2 quasar-col-xxl-1 mine",
            cut.Find("div").ClassName);
    }

    [Fact]
    public void AColumnCountOutsideOneToTwelveIsIgnoredNotThrown()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarGridItem>(p => p.Add(x => x.Xs, 13).Add(x => x.Md, -2).Add(x => x.Lg, 6));

        Assert.Equal("quasar-col-12 quasar-col-lg-6", cut.Find("div").ClassName);
    }

    [Fact]
    public void AnItemFollowsAChangedValue()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarGridItem>(p => p.Add(x => x.Xs, 12).Add(x => x.Md, 6));

        cut.Render(p => p.Add(x => x.Xs, 12).Add(x => x.Md, 4));

        Assert.Equal("quasar-col-12 quasar-col-md-4", cut.Find("div").ClassName);
    }

    [Fact]
    public void AGridWithoutASizeHandlerMakesNoScriptCalls()
    {
        // Strict mode: an unplanned script call would throw, so this also proves there is none.
        using var context = new BunitContext();
        using var cut = context.Render<QuasarGrid>(p => p.Add(x => x.Spacing, 3));

        Assert.Empty(context.JSInterop.Invocations);
    }

    [Fact]
    public async Task AHandlerStartsMeasuringTheBoxWithTheSharedThresholds()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarGrid>(p => p
            .Add(x => x.OnSizeChanged, EventCallback.Factory.Create<QuasarViewportSizeChange>(this, _ => { })));

        var call = Assert.Single(context.JSInterop.Invocations, invocation => invocation.Identifier == "quasarUi.sizeObserve");
        Assert.False((bool)call.Arguments[2]!);
        Assert.Equal(QuasarViewportSizes.Thresholds, (int[])call.Arguments[3]!);
        Assert.True((bool)call.Arguments[4]!);
    }

    [Fact]
    public async Task TheCallbackReportsTheFirstSizeThenOnlyBandChanges()
    {
        var reports = new List<QuasarViewportSizeChange>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarGrid>(p => p
            .Add(x => x.OnSizeChanged, EventCallback.Factory.Create<QuasarViewportSizeChange>(this, reports.Add)));

        var observer = TheObserver(context).Value;
        await cut.InvokeAsync(() => observer.OnSizeChanged(2, -1, 1000, 700));
        await cut.InvokeAsync(() => observer.OnSizeChanged(1, 2, 700, 900));

        Assert.Equal(2, reports.Count);
        Assert.Equal(new QuasarViewportSizeChange(QuasarViewportSize.Md, QuasarViewportSize.Md, 1000, 700, QuasarViewportOrientation.Landscape, true), reports[0]);
        Assert.Equal(new QuasarViewportSizeChange(QuasarViewportSize.Sm, QuasarViewportSize.Md, 700, 900, QuasarViewportOrientation.Portrait, false), reports[1]);
    }

    [Fact]
    public async Task AReportForTheSameBandOrWithOddNumbersIsCleanedUp()
    {
        var reports = new List<QuasarViewportSizeChange>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarGrid>(p => p
            .Add(x => x.OnSizeChanged, EventCallback.Factory.Create<QuasarViewportSizeChange>(this, reports.Add)));

        var observer = TheObserver(context).Value;
        await cut.InvokeAsync(() => observer.OnSizeChanged(3, 3, 1300, 800));
        await cut.InvokeAsync(() => observer.OnSizeChanged(3, -1, 1310, 800));
        await cut.InvokeAsync(() => observer.OnSizeChanged(99, -1, double.NaN, double.PositiveInfinity));

        // The grid decides what is a first report and what is a change: the browser's "previous" is not trusted, so a
        // second "first" report for the same band is dropped, and an odd index or odd numbers are cleaned up.
        Assert.Equal(2, reports.Count);
        Assert.True(reports[0].IsInitial);
        Assert.Equal(QuasarViewportSize.Lg, reports[0].Size);
        Assert.False(reports[1].IsInitial);
        Assert.Equal(QuasarViewportSize.Xxl, reports[1].Size);
        Assert.Equal(QuasarViewportSize.Lg, reports[1].Previous);
        Assert.Equal(0, reports[1].Width);
        Assert.Equal(0, reports[1].Height);
    }

    [Fact]
    public async Task ReportInitialSizeOffAndFollowWindowReachTheScript()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarGrid>(p => p
            .Add(x => x.ReportInitialSize, false)
            .Add(x => x.FollowWindow, true)
            .Add(x => x.OnSizeChanged, EventCallback.Factory.Create<QuasarViewportSizeChange>(this, _ => { })));

        var call = Assert.Single(context.JSInterop.Invocations, invocation => invocation.Identifier == "quasarUi.sizeObserve");
        Assert.True((bool)call.Arguments[2]!);
        Assert.False((bool)call.Arguments[4]!);
    }

    [Fact]
    public async Task ChangingWhatIsMeasuredStartsOver()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var handler = EventCallback.Factory.Create<QuasarViewportSizeChange>(this, _ => { });
        using var cut = context.Render<QuasarGrid>(p => p.Add(x => x.OnSizeChanged, handler));

        cut.Render(p => p.Add(x => x.OnSizeChanged, handler).Add(x => x.FollowWindow, true));

        Assert.Single(context.JSInterop.Invocations, invocation => invocation.Identifier == "quasarUi.sizeStop");
        var calls = context.JSInterop.Invocations.Where(invocation => invocation.Identifier == "quasarUi.sizeObserve").ToList();
        Assert.Equal(2, calls.Count);
        Assert.True((bool)calls[1].Arguments[2]!);
    }

    [Fact]
    public async Task RemovingTheGridStopsTheScript()
    {
        // Disposed in the test as the step under test; the using also disposes it when an earlier line fails.
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var interop = context.JSInterop;
        using var cut = context.Render<QuasarGrid>(p => p
            .Add(x => x.OnSizeChanged, EventCallback.Factory.Create<QuasarViewportSizeChange>(this, _ => { })));

        await context.DisposeAsync();

        Assert.Single(interop.Invocations, invocation => invocation.Identifier == "quasarUi.sizeStop");
    }

    [Fact]
    public async Task RemovingTheGridWhileTheScriptIsStillStartingStopsItAndNoLaterReportArrives()
    {
        var reports = new List<QuasarViewportSizeChange>();
        await using var context = new BunitContext();
        var interop = context.JSInterop;
        using var observeCall = context.JSInterop.SetupVoid("quasarUi.sizeObserve", _ => true);
        using var stopCall = context.JSInterop.SetupVoid("quasarUi.sizeStop", _ => true).SetVoidResult();
        using var cut = context.Render<QuasarGrid>(p => p
            .Add(x => x.OnSizeChanged, EventCallback.Factory.Create<QuasarViewportSizeChange>(this, reports.Add)));
        var observer = TheObserver(context).Value;

        // The start call is still pending, so the awaits are bounded: a disposal that waited for it fails here instead of
        // hanging the run.
        await context.DisposeAsync().AsTask().WaitAsync(QuasarTestWait.Gate);
        await observer.OnSizeChanged(2, -1, 1000, 700).WaitAsync(QuasarTestWait.Gate);

        Assert.Single(interop.Invocations, invocation => invocation.Identifier == "quasarUi.sizeStop");
        Assert.Empty(reports);
    }

    [Fact]
    public async Task AnExceptionFromTheSizeHandlerReachesTheRenderer()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarGrid>(p => p
            .Add(x => x.OnSizeChanged, EventCallback.Factory.Create<QuasarViewportSizeChange>(this, _ => throw new InvalidOperationException("size handler failed"))));
        var observer = TheObserver(context).Value;

        var error = await Record.ExceptionAsync(() => cut.InvokeAsync(() => observer.OnSizeChanged(2, -1, 1000, 700)));

        Assert.Null(error);
        // bUnit's UnhandledException is a task that completes with the exception the renderer caught.
        var unhandled = context.Renderer.UnhandledException;
        Assert.True(unhandled.IsCompleted, "The handler's exception was swallowed.");
        Assert.Equal("size handler failed", (await unhandled).Message);
    }

    [Fact]
    public async Task RemovingTheHandlerStopsTheScript()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarGrid>(p => p
            .Add(x => x.OnSizeChanged, EventCallback.Factory.Create<QuasarViewportSizeChange>(this, _ => { })));

        cut.Render(p => p.Add(x => x.OnSizeChanged, default(EventCallback<QuasarViewportSizeChange>)));

        Assert.Single(context.JSInterop.Invocations, invocation => invocation.Identifier == "quasarUi.sizeStop");
    }

    [Fact]
    public async Task ChangingReportInitialSizeStartsOver()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var handler = EventCallback.Factory.Create<QuasarViewportSizeChange>(this, _ => { });
        using var cut = context.Render<QuasarGrid>(p => p.Add(x => x.OnSizeChanged, handler));

        cut.Render(p => p.Add(x => x.OnSizeChanged, handler).Add(x => x.ReportInitialSize, false));

        Assert.Single(context.JSInterop.Invocations, invocation => invocation.Identifier == "quasarUi.sizeStop");
        var calls = context.JSInterop.Invocations.Where(invocation => invocation.Identifier == "quasarUi.sizeObserve").ToList();
        Assert.Equal(2, calls.Count);
        Assert.False((bool)calls[1].Arguments[4]!);
    }

    [Fact]
    public async Task AHugeReportedSizeIsCapped()
    {
        var reports = new List<QuasarViewportSizeChange>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarGrid>(p => p
            .Add(x => x.OnSizeChanged, EventCallback.Factory.Create<QuasarViewportSizeChange>(this, reports.Add)));
        var observer = TheObserver(context).Value;

        await cut.InvokeAsync(() => observer.OnSizeChanged(5, -1, 1e300, 1e12));

        var only = Assert.Single(reports);
        Assert.Equal(100_000, only.Width);
        Assert.Equal(100_000, only.Height);
    }

    [Fact]
    public async Task AMissingScriptIsNotAskedAgainOnEveryRender()
    {
        await using var context = new BunitContext();
        using var observeCall = context.JSInterop.SetupVoid("quasarUi.sizeObserve", _ => true).SetException(new JSException("missing"));
        var handler = EventCallback.Factory.Create<QuasarViewportSizeChange>(this, _ => { });
        using var cut = context.Render<QuasarGrid>(p => p.Add(x => x.OnSizeChanged, handler));

        cut.Render(p => p.Add(x => x.OnSizeChanged, handler).Add(x => x.Spacing, 2));

        Assert.Single(context.JSInterop.Invocations, invocation => invocation.Identifier == "quasarUi.sizeObserve");
    }

    [Fact]
    public void TheHostRegistersTheGridOptionAndAConfiguredCallReplacesIt()
    {
        var services = new ServiceCollection();
        services.AddQuasarUi();
        services.AddQuasarUi(configureToasts: null, configureGrid: grid => grid.FollowWindow = true);

        using var provider = services.BuildServiceProvider();

        Assert.True(provider.GetRequiredService<QuasarGridOptions>().FollowWindow);
    }

    [Fact]
    public void ARefusedToastSettingRegistersNothing()
    {
        var services = new ServiceCollection();

        Assert.Throws<InvalidOperationException>(() =>
            services.AddQuasarUi(toasts => toasts.MaxVisibleToasts = 0, grid => grid.FollowWindow = true));

        Assert.Empty(services);
    }

    [Fact]
    public void AnUnconfiguredHostGetsTheDefaultGridOption()
    {
        var services = new ServiceCollection();
        services.AddQuasarUi();

        using var provider = services.BuildServiceProvider();

        Assert.False(provider.GetRequiredService<QuasarGridOptions>().FollowWindow);
    }

    [Theory]
    [InlineData(0, QuasarViewportSize.Xs)]
    [InlineData(599.5, QuasarViewportSize.Xs)]
    [InlineData(600, QuasarViewportSize.Sm)]
    [InlineData(1279, QuasarViewportSize.Md)]
    [InlineData(1280, QuasarViewportSize.Lg)]
    [InlineData(2560, QuasarViewportSize.Xxl)]
    [InlineData(double.NaN, QuasarViewportSize.Xs)]
    public void AWidthFallsInTheBandWhereItStarts(double width, QuasarViewportSize expected)
    {
        Assert.Equal(expected, QuasarViewportSizes.FromWidth(width));
    }

    [Fact]
    public async Task TheStylesheetBreakpointsAreTheSameAsTheCodeThresholds()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Quasar.sln")))
            directory = directory.Parent;

        var root = directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
        var css = (await File.ReadAllTextAsync(Path.Combine(root, "Quasar", "wwwroot", "quasar-ui.css"))).ReplaceLineEndings("\n");

        var container = ContainerBreakpoint.Matches(css).Select(match => int.Parse(match.Groups["width"].Value, CultureInfo.InvariantCulture)).ToArray();
        var window = WindowBreakpoint.Matches(css).Select(match => int.Parse(match.Groups["width"].Value, CultureInfo.InvariantCulture)).ToArray();
        var code = QuasarViewportSizes.Thresholds.Skip(1).ToArray();

        Assert.Equal(ExpectedThresholds, code);
        Assert.Equal(code, container);
        Assert.Equal(code, window);
    }
}
