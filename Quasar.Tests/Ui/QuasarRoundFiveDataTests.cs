using System.Collections.Concurrent;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>Regression tests for the fifth review round: duplicate and missing keys in drawn data, row data kept out of log
/// lines, null texts, hidden-column filters, stale rows without a RowKey, and the error and warning limits.</summary>
public sealed class QuasarRoundFiveDataTests
{
    private sealed record Row(string Name, int Port);

    // A row type without value equality, as a page that rebuilds its rows from an API would have.
    private sealed class Plain(string name)
    {
        public string Name { get; } = name;
    }

    private sealed record Node(string Id, string Name);

    private static RenderFragment<Row> Cells() => row => builder =>
    {
        builder.OpenElement(0, "td");
        builder.AddContent(1, row.Name);
        builder.CloseElement();
    };

    private static RenderFragment<Plain> PlainCells() => row => builder =>
    {
        builder.OpenElement(0, "td");
        builder.AddContent(1, row.Name);
        builder.CloseElement();
    };

    private static readonly Row[] Same = [new("rf5-same", 1), new("rf5-same", 2), new("rf5-other", 3)];

    [Fact]
    public void RowsWithTheSameRowKeyAreDrawnAndRedrawnInAnotherOrderWithoutThrowing()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTable<Row>>(p => p
            .Add(x => x.Items, Same)
            .Add(x => x.RowKey, row => row.Name)
            .Add(x => x.RowTemplate, Cells()));

        Assert.Equal(3, cut.FindAll("tbody tr").Count);

        // A keyed diff with a changed order is where Blazor checks the keys.
        cut.Render(p => p.Add(x => x.Items, [Same[2], Same[1], Same[0]]));

        Assert.Equal(["rf5-other", "rf5-same", "rf5-same"], cut.FindAll("tbody td").Select(cell => cell.TextContent).ToArray());
    }

    [Fact]
    public async Task ARowWithoutAKeyCannotBeSelectedAndDoesNotBreakTheTable()
    {
        Row[] rows = [new("rf5-a", 1), new("rf5-nokey", 2)];
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTable<Row>>(p => p
            .Add(x => x.Items, rows)
            .Add(x => x.RowKey, row => row.Name == "rf5-nokey" ? null! : row.Name)
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple)
            .Add(x => x.SelectedItems, rows)
            .Add(x => x.RowTemplate, Cells()));

        Assert.True(cut.Instance.IsSelected(rows[0]));
        Assert.False(cut.Instance.IsSelected(rows[1]));
        Assert.Equal("all", cut.Instance.PageSelectionState);

        await cut.InvokeAsync(() => cut.Instance.SelectRowAsync(rows[1], true));
        Assert.False(cut.Instance.IsSelected(rows[1]));
    }

    [Fact]
    public async Task WithoutRowKeyARowRebuiltAsANewObjectIsStillSelectedFromAnOlderHandler()
    {
        var older = new Plain("rf5-plain");
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTable<Plain>>(p => p
            .Add(x => x.Items, [older])
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple)
            .Add(x => x.RowTemplate, PlainCells()));

        cut.Render(p => p.Add(x => x.Items, [new Plain("rf5-plain")]));
        await cut.InvokeAsync(() => cut.Instance.SelectRowAsync(older, true));

        Assert.Single(cut.Instance._selected);
    }

    [Fact]
    public async Task WithRowKeyARowWhoseKeyIsGoneIsStillRefused()
    {
        var gone = new Row("rf5-gone", 1);
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTable<Row>>(p => p
            .Add(x => x.Items, [gone])
            .Add(x => x.RowKey, row => row.Name)
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple)
            .Add(x => x.RowTemplate, Cells()));

        cut.Render(p => p.Add(x => x.Items, [new Row("rf5-kept", 2)]));
        await cut.InvokeAsync(() => cut.Instance.SelectRowAsync(gone, true));

        Assert.Empty(cut.Instance._selected);
    }

    [Fact]
    public void SiblingTreeItemsWithTheSameKeyAreDrawnAndRedrawnWithoutThrowing()
    {
        Node[] roots = [new("rf5-dup", "First"), new("rf5-dup", "Second"), new("rf5-one", "Third")];
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTreeView<Node>>(p => p
            .Add(x => x.Label, "Nodes")
            .Add(x => x.Items, roots)
            .Add(x => x.Key, node => node.Id)
            .Add(x => x.Text, node => node.Name));

        cut.Render(p => p.Add(x => x.Items, [roots[2], roots[1], roots[0]]));

        Assert.Equal(3, cut.FindAll("li[role=treeitem]").Count);
    }

    [Fact]
    public void KeptTabPanelsWithTheSameIdAreDrawnWithoutThrowing()
    {
        IReadOnlyList<QuasarTabItem> tabs =
        [
            new("rf5-tab", "One", builder => builder.AddContent(0, "first")),
            new("rf5-tab", "Two", builder => builder.AddContent(0, "second")),
        ];
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, tabs)
            .Add(x => x.KeepAlive, true));

        cut.Render(p => p.Add(x => x.Tabs, [tabs[1], tabs[0]]));

        Assert.NotEmpty(cut.FindAll(".quasar-tabpanel"));
    }

    [Fact]
    public void ADuplicateListboxKeyIsLoggedWithItsPositionAndTypeButNotItsValue()
    {
        const string Secret = "rf5-secret-value-7f3a";
        using var capture = new QuasarTraceCapture();
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarListbox<string>>(p => p
            .Add(x => x.Label, "Values")
            .Add(x => x.Items, [Secret, Secret, "rf5-other"]));

        Assert.DoesNotContain(capture.Messages, message => message.Contains(Secret, StringComparison.Ordinal));
        Assert.Contains(capture.Messages, message => message.Contains("String at position 1 has the key of an earlier item", StringComparison.Ordinal));
    }

    [Fact]
    public void NullTextsFallBackToTheirDefaultsInsteadOfThrowing()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var group = context.Render<QuasarAvatarGroup>(p => p
            .Add(x => x.Extra, 3)
            .Add(x => x.ExtraLabel, null!));
        Assert.Equal("3 more", group.Find(".quasar-avatar-more").GetAttribute("aria-label"));

        using var calendar = context.Render<QuasarCalendar>(p => p
            .Add(x => x.ShowWeekNumbers, true)
            .Add(x => x.WeekLabel, null!));

        // Each week row tells a screen reader "Week N" with the default text, N being the number the row shows.
        var weeks = calendar.FindAll("th.quasar-calendar-week");
        Assert.NotEmpty(weeks);
        Assert.All(weeks, week =>
        {
            var number = int.Parse(week.QuerySelector("[aria-hidden=true]")!.TextContent, System.Globalization.CultureInfo.CurrentCulture);
            Assert.Equal(string.Format(System.Globalization.CultureInfo.CurrentCulture, "Week {0}", number), week.QuerySelector(".quasar-sr-only")!.TextContent);
        });
    }

    [Fact]
    public void ADataKeyedMistakeKindDoesNotSilenceTheOtherKindsOfTheSameControl()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var warnings = new QuasarWarnings(services, typeof(QuasarListbox<string>));
        for (var index = 0; index < QuasarWarnings.MaxKeys; index++)
            Assert.True(warnings.Claim("duplicate", "rf5-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        Assert.False(warnings.Claim("duplicate", "rf5-one-more"));
        Assert.True(warnings.Claim("label", "rf5-blank"));
    }

    [Fact]
    public void AnErrorWrittenAnIntervalAgoNoLongerCountsTowardTheLimit()
    {
        using var provider = new CaptureProvider();
        var time = new FakeTimeProvider();
        using var services = new ServiceCollection()
            .AddSingleton<ILoggerFactory>(_ => new LoggerFactory([provider]))
            .AddSingleton<TimeProvider>(time)
            .BuildServiceProvider();
        var warnings = new QuasarWarnings(services, typeof(QuasarTable<Row>));

        for (var index = 0; index < QuasarWarnings.MaxErrorKinds; index++)
            warnings.Error("rf5-kind-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture), "rf5 limit: its load threw.", new InvalidOperationException());

        time.Advance(TimeSpan.FromMilliseconds(QuasarWarnings.ErrorSummaryMilliseconds));
        warnings.Error("rf5-late", "rf5 late: its load threw.", new InvalidOperationException());

        Assert.Contains(provider.Entries, line => line.Level == LogLevel.Error && line.Message.Contains("rf5 late", StringComparison.Ordinal));
        Assert.DoesNotContain(provider.Entries, line => line.Message.Contains("different errors were written", StringComparison.Ordinal));
    }

    [Fact]
    public void ARepeatFromAnotherInstanceKeepsItsDetailsAtDebugLevelOncePerInterval()
    {
        using var provider = new CaptureProvider();
        var time = new FakeTimeProvider();
        using var services = new ServiceCollection()
            .AddSingleton<ILoggerFactory>(_ => new LoggerFactory([provider]))
            .AddSingleton<TimeProvider>(time)
            .BuildServiceProvider();
        var first = new QuasarWarnings(services, typeof(QuasarTextField));
        var second = new QuasarWarnings(services, typeof(QuasarTextField));

        first.Error("validation", "rf5 'field-a': its rule threw.", new FormatException("a"));
        time.Advance(TimeSpan.FromMilliseconds(QuasarWarnings.ErrorSummaryMilliseconds));
        second.Error("validation", "rf5 'field-b': its rule threw.", new FormatException("b"));

        Assert.Single(provider.Entries, line => line.Level == LogLevel.Debug && line.Message.Contains("rf5 'field-b'", StringComparison.Ordinal));

        // Once per interval: a further repeat within the same interval writes no details.
        time.Advance(TimeSpan.FromMilliseconds(QuasarWarnings.ErrorSummaryMilliseconds / 2));
        first.Error("validation", "rf5 'field-c': its rule threw.", new FormatException("c"));
        Assert.DoesNotContain(provider.Entries, line => line.Level == LogLevel.Debug && line.Message.Contains("rf5 'field-c'", StringComparison.Ordinal));

        // After the interval the details of a repeat are written again.
        time.Advance(TimeSpan.FromMilliseconds(QuasarWarnings.ErrorSummaryMilliseconds / 2));
        second.Error("validation", "rf5 'field-d': its rule threw.", new FormatException("d"));
        Assert.Single(provider.Entries, line => line.Level == LogLevel.Debug && line.Message.Contains("rf5 'field-d'", StringComparison.Ordinal));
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
