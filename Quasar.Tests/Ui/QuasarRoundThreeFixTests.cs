using System.Collections.Concurrent;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>Regression tests for the third review round: logging limits, the grid's own band tracking, popover and window state.</summary>
public sealed class QuasarRoundThreeFixTests
{
    private static DotNetObjectReference<QuasarSizeObserver> SizeObserver(BunitContext context) =>
        (DotNetObjectReference<QuasarSizeObserver>)context.JSInterop.Invocations
            .Single(call => call.Identifier == "quasarUi.sizeObserve" && call.Arguments[1] is not null)
            .Arguments[1]!;

    private static DotNetObjectReference<QuasarOpenObserver> OpenObserver(BunitContext context) =>
        (DotNetObjectReference<QuasarOpenObserver>)context.JSInterop.Invocations
            .Single(call => call.Identifier == "quasarUi.menuObserve" && call.Arguments[1] is not null)
            .Arguments[1]!;

    [Fact]
    public async Task AMistakeOnAControlDrawnManyTimesIsWrittenOncePerConnection()
    {
        using var capture = new QuasarTraceCapture();
        await using var context = new BunitContext();

        using var first = context.Render<QuasarSkeleton>(p => p.Add(x => x.Width, "fx4-row-wide"));
        using var second = context.Render<QuasarSkeleton>(p => p.Add(x => x.Width, "fx4-row-wide"));
        using var third = context.Render<QuasarSkeleton>(p => p.Add(x => x.Width, "fx4-row-wide"));

        Assert.Single(capture.Messages, line => line.Contains("fx4-row-wide", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnotherConnectionWritesTheSameMistakeAgain()
    {
        using var capture = new QuasarTraceCapture();
        await using var one = new BunitContext();
        await using var two = new BunitContext();

        using var first = one.Render<QuasarSkeleton>(p => p.Add(x => x.Width, "fx4-two-circuits"));
        using var second = two.Render<QuasarSkeleton>(p => p.Add(x => x.Width, "fx4-two-circuits"));

        Assert.Equal(2, capture.Messages.Count(line => line.Contains("fx4-two-circuits", StringComparison.Ordinal)));
    }

    [Fact]
    public void KindsKeepKeysOfDifferentMistakesApart()
    {
        var warnings = new QuasarWarnings(services: null, typeof(QuasarTable<string>));

        Assert.True(warnings.Claim("both"));
        Assert.True(warnings.Claim("attribute", "both"));
        Assert.False(warnings.Claim("attribute", "both"));
    }

    [Fact]
    public void PastTheLimitOneLineSaysFurtherWarningsAreNotWritten()
    {
        using var capture = new QuasarTraceCapture();
        var warnings = new QuasarWarnings(services: null, typeof(QuasarRoundThreeFixTests));

        for (var index = 0; index < QuasarWarnings.MaxKeys + 5; index++)
            warnings.Claim("fx4-cap", index.ToString(System.Globalization.CultureInfo.InvariantCulture));

        Assert.Single(capture.Messages, line => line.Contains("QuasarRoundThreeFixTests: more than", StringComparison.Ordinal)
            && line.Contains("further warnings of that kind are not written", StringComparison.Ordinal));
    }

    [Fact]
    public void TheSameErrorAgainIsCountedAndSummarisedAtMostOnceAMinute()
    {
        using var provider = new CaptureProvider();
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        using var services = new ServiceCollection()
            .AddSingleton<ILoggerFactory>(_ => new LoggerFactory([provider]))
            .AddSingleton<TimeProvider>(time)
            .BuildServiceProvider();
        var warnings = new QuasarWarnings(services, typeof(QuasarAutocomplete));

        warnings.Error("fx4 the search threw", new TimeoutException("slow"));
        warnings.Error("fx4 the search threw", new TimeoutException("slow"));
        warnings.Error("fx4 the search threw", new TimeoutException("slow"));
        time.Advance(TimeSpan.FromMilliseconds(QuasarWarnings.ErrorSummaryMilliseconds));
        warnings.Error("fx4 the search threw", new TimeoutException("slow"));

        Assert.Single(provider.Entries, line => line.Level == LogLevel.Error && line.Message.Contains("fx4 the search threw", StringComparison.Ordinal));
        var summary = Assert.Single(provider.Entries, line => line.Level == LogLevel.Warning && line.Message.Contains("fx4 the search threw", StringComparison.Ordinal));
        Assert.Contains("It happened 2 more times", summary.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CleanReplacesSeparatorsAndDirectionMarks()
    {
        Assert.Equal("a b c d", QuasarWarnings.Clean("a\u2028b\u2029c\u202Ed"));
    }

    [Fact]
    public void CleanDoesNotSplitACharacterMadeOfTwoHalvesAtTheCut()
    {
        var value = new string('x', QuasarWarnings.MaxValueLength - 1) + "\U0001F600tail";

        var clean = QuasarWarnings.Clean(value);

        Assert.Equal(new string('x', QuasarWarnings.MaxValueLength - 1) + "…", clean);
        Assert.False(char.IsHighSurrogate(clean[^2]));
    }

    [Theory]
    [InlineData("50%")]
    [InlineData("calc(10rem + 7%)")]
    public async Task AnIntrinsicWidthWithAPercentageIsLoggedAndIgnored(string value)
    {
        using var capture = new QuasarTraceCapture();
        await using var context = new BunitContext();

        using var cut = context.Render<QuasarGrid>(p => p.Add(x => x.IntrinsicWidth, value).Add(x => x.Class, "fx4-pct"));

        Assert.DoesNotContain("--quasar-grid-own-intrinsic-width", cut.Find("div.quasar-grid").GetAttribute("style") ?? "", StringComparison.Ordinal);
        Assert.Contains(capture.Messages, line => line.Contains("IntrinsicWidth", StringComparison.Ordinal)
            && line.Contains(value, StringComparison.Ordinal) && line.Contains("percentage", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WithoutAFirstReportTheFirstChangeNeedsAnotherBandAndLaterOnesUseTheGridsOwnRecord()
    {
        var reports = new List<QuasarViewportSizeChange>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarGrid>(p => p
            .Add(x => x.ReportInitialSize, false)
            .Add(x => x.OnSizeChanged, EventCallback.Factory.Create<QuasarViewportSizeChange>(this, reports.Add)));

        var observer = SizeObserver(context).Value;
        await cut.InvokeAsync(() => observer.OnSizeChanged(2, 2, 1000, 700));
        await cut.InvokeAsync(() => observer.OnSizeChanged(1, 4, 700, 900));
        await cut.InvokeAsync(() => observer.OnSizeChanged(1, 3, 710, 900));

        // The first call names no other band, so it is only recorded. The second is a change from that record (Md), whatever
        // the browser claims it came from, and the third stays in the same band.
        var only = Assert.Single(reports);
        Assert.Equal(QuasarViewportSize.Sm, only.Size);
        Assert.Equal(QuasarViewportSize.Md, only.Previous);
        Assert.False(only.IsInitial);
    }

    [Fact]
    public async Task ADisabledPopoverDoesNotPassOnAReportedOpen()
    {
        var reported = new List<bool>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarPopover>(p => p
            .Add(x => x.Label, "Details")
            .Add(x => x.Disabled, true)
            .Add(x => x.OpenChanged, EventCallback.Factory.Create<bool>(this, reported.Add)));

        await cut.InvokeAsync(() => OpenObserver(context).Value.OnToggled(true));

        Assert.Empty(reported);
    }

    [Fact]
    public void TheWindowStateCapsAHugeItemSizeAndKeepsItsPlaceForANaNScroll()
    {
        var state = new QuasarWindowState();
        state.Reset(100, 30);
        state.Update(300, 600, 2);

        Assert.True(state.SetSize(0, 1e300));
        Assert.True(double.IsFinite(state.OffsetOf(100)));
        Assert.True(state.OffsetOf(1) <= 100_000);

        state.Update(double.NaN, double.NaN, 2);
        Assert.Equal(300, state.ScrollOffset);
        Assert.Equal(600, state.Viewport);
    }

    private sealed record Entry(string Category, LogLevel Level, string Message, Exception? Exception);

    private sealed class CaptureProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<Entry> _entries = new();

        public IReadOnlyCollection<Entry> Entries => _entries.ToArray();

        public ILogger CreateLogger(string categoryName) => new CaptureLogger(categoryName, _entries);

        public void Dispose()
        {
        }

        private sealed class CaptureLogger(string category, ConcurrentQueue<Entry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                entries.Enqueue(new Entry(category, logLevel, formatter(state, exception), exception));
        }
    }
}
