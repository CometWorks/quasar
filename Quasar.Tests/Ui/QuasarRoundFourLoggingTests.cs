using System.Collections.Concurrent;
using System.Globalization;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Microsoft.JSInterop;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>Regression tests for the fourth review round: error grouping and limits, per-control warning budgets, the grid's
/// mode switch and the lazy menu's observe failure.</summary>
public sealed class QuasarRoundFourLoggingTests
{
    private static (CaptureProvider Provider, FakeTimeProvider Time, ServiceProvider Services) Logging()
    {
        var provider = new CaptureProvider();
        var time = new FakeTimeProvider();
        var services = new ServiceCollection()
            .AddSingleton<ILoggerFactory>(_ => new LoggerFactory([provider]))
            .AddSingleton<TimeProvider>(time)
            .BuildServiceProvider();
        return (provider, time, services);
    }

    [Fact]
    public void TheSameFailureOfTwoInstancesIsWrittenOnceAndCounted()
    {
        var (provider, time, services) = Logging();
        using var ownedServices = services;
        var first = new QuasarWarnings(services, typeof(QuasarTextField));
        var second = new QuasarWarnings(services, typeof(QuasarTextField));

        first.Error("validation", "fx6 'field-a': its validation rule threw.", new FormatException("a"));
        second.Error("validation", "fx6 'field-b': its validation rule threw.", new FormatException("b"));
        time.Advance(TimeSpan.FromMilliseconds(QuasarWarnings.ErrorSummaryMilliseconds));

        var error = Assert.Single(provider.Entries, line => line.Level == LogLevel.Error && line.Message.Contains("fx6 'field-", StringComparison.Ordinal));
        Assert.Contains("field-a", error.Message, StringComparison.Ordinal);
        // The summary is built from fixed parts only: the repeat came from another instance, so it names none.
        var summary = Assert.Single(provider.Entries, line => line.Level == LogLevel.Warning && line.Message.Contains("validation failure happened", StringComparison.Ordinal));
        Assert.Contains("Quasar QuasarTextField: the validation failure happened 1 more times", summary.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("field-", summary.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ABurstThatStopsIsStillSummarisedWhenTheIntervalEnds()
    {
        var (provider, time, services) = Logging();
        using var ownedServices = services;
        var warnings = new QuasarWarnings(services, typeof(QuasarAutocomplete));

        for (var index = 0; index < 4; index++)
            warnings.Error("search", "fx6 burst: its search threw.", new TimeoutException("slow"));

        Assert.DoesNotContain(provider.Entries, line => line.Level == LogLevel.Warning && line.Message.Contains("search failure happened", StringComparison.Ordinal));
        time.Advance(TimeSpan.FromMilliseconds(QuasarWarnings.ErrorSummaryMilliseconds));

        var summary = Assert.Single(provider.Entries, line => line.Level == LogLevel.Warning && line.Message.Contains("search failure happened", StringComparison.Ordinal));
        Assert.Contains("the search failure happened 3 more times", summary.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheErrorLimitIsLiftedAfterTheInterval()
    {
        var (provider, time, services) = Logging();
        using var ownedServices = services;
        var warnings = new QuasarWarnings(services, typeof(QuasarTable<string>));

        for (var index = 0; index <= QuasarWarnings.MaxErrorKinds; index++)
            warnings.Error("fx6-kind-" + index.ToString(CultureInfo.InvariantCulture), "fx6 limit " + index.ToString(CultureInfo.InvariantCulture), null);

        Assert.Single(provider.Entries, line => line.Message.Contains("different errors were written on this connection", StringComparison.Ordinal));
        warnings.Error("fx6-late", "fx6 limit late, too soon", null);
        Assert.DoesNotContain(provider.Entries, line => line.Message.Contains("fx6 limit late, too soon", StringComparison.Ordinal));

        time.Advance(TimeSpan.FromMilliseconds(QuasarWarnings.ErrorSummaryMilliseconds));
        warnings.Error("fx6-after", "fx6 limit after the interval", null);

        Assert.Single(provider.Entries, line => line.Level == LogLevel.Error && line.Message.Contains("fx6 limit after the interval", StringComparison.Ordinal));
    }

    [Fact]
    public void OneControlUsingItsWarningBudgetDoesNotSilenceTheOthers()
    {
        var (provider, _, services) = Logging();
        using var ownedServices = services;
        var list = new QuasarWarnings(services, typeof(QuasarListbox<string>));
        var grid = new QuasarWarnings(services, typeof(QuasarGrid));

        for (var index = 0; index < QuasarWarnings.MaxKeys + 20; index++)
            list.Claim("duplicate", "fx6-dup-" + index.ToString(CultureInfo.InvariantCulture));

        Assert.True(grid.Claim("fx6", "still-reported"));
        Assert.Single(provider.Entries, line => line.Category == "QuasarListbox" && line.Message.Contains("further warnings of that kind are not written", StringComparison.Ordinal));
    }

    [Fact]
    public void AVeryLongKeyIsRememberedByItsStart()
    {
        var warnings = new QuasarWarnings(services: null, typeof(QuasarRoundFourLoggingTests));
        var start = new string('k', QuasarWarnings.MaxKeyLength);

        Assert.True(warnings.Claim("fx6", start + "one"));
        Assert.False(warnings.Claim("fx6", start + "two"));
    }

    [Fact]
    public async Task SwitchingTheGridToTheWindowReportsTheNewBandWithoutAFirstReport()
    {
        var reports = new List<QuasarViewportSizeChange>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarGrid>(p => p
            .Add(x => x.ReportInitialSize, false)
            .Add(x => x.OnSizeChanged, EventCallback.Factory.Create<QuasarViewportSizeChange>(this, reports.Add)));

        // Without a first report the script calls only for a change (here Sm to Md), as quasar-ui.js does.
        await cut.InvokeAsync(() => LatestSizeObserver(context).Value.OnSizeChanged(2, 1, 1000, 700));
        cut.Render(p => p.Add(x => x.FollowWindow, true));

        // The switch asks the script for its first measurement in the new mode, which arrives with no previous band.
        var restart = context.JSInterop.Invocations.Last(call => call.Identifier == "quasarUi.sizeObserve" && call.Arguments[1] is not null);
        Assert.True(restart.Arguments[2] is true);
        Assert.True(restart.Arguments[4] is true);
        await cut.InvokeAsync(() => LatestSizeObserver(context).Value.OnSizeChanged(3, -1, 1400, 900));

        Assert.Equal(2, reports.Count);
        Assert.Equal(QuasarViewportSize.Md, reports[0].Size);
        Assert.Equal(QuasarViewportSize.Lg, reports[1].Size);
        Assert.Equal(QuasarViewportSize.Md, reports[1].Previous);
        Assert.False(reports[1].IsInitial);
    }

    [Fact]
    public async Task ALazyMenuWhoseObserveFailsLogsAFixedLineWithoutTheBrowsersText()
    {
        using var capture = new QuasarTraceCapture();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var observeCall = context.JSInterop.Setup<bool>("quasarUi.menuObserve", call => call.Arguments[1] is not null)
            .SetException(new JSException("fx6-browser-text\r\nFORGED line"));
        Func<CancellationToken, Task> opening = _ => Task.CompletedTask;

        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "fx6 actions")
            .Add(x => x.Lazy, true)
            .Add(x => x.OnOpening, opening)
            .Add(x => x.ChildContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<QuasarMenuItem>(0);
                builder.AddComponentParameter(1, nameof(QuasarMenuItem.ChildContent), (RenderFragment)(item => item.AddContent(0, "Edit")));
                builder.CloseComponent();
            })));

        // The item is drawn before the failure is written, so the wait is on the log line itself.
        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll(".quasar-menu-item")));
        await cut.WaitForAssertionAsync(() =>
            Assert.Contains(capture.Messages, line => line.Contains("could not start listening for its popover", StringComparison.Ordinal)));
        Assert.DoesNotContain(capture.Messages, line => line.Contains("fx6-browser-text", StringComparison.Ordinal));
    }

    private static DotNetObjectReference<QuasarSizeObserver> LatestSizeObserver(BunitContext context) =>
        (DotNetObjectReference<QuasarSizeObserver>)context.JSInterop.Invocations
            .Last(call => call.Identifier == "quasarUi.sizeObserve" && call.Arguments[1] is not null)
            .Arguments[1]!;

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
