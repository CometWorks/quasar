using System.Globalization;
using System.Linq.Expressions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

// The table family: what a plain table has and does not have, and the features of the grid and the compare table.
public sealed class QuasarTableFamilyTests
{
    private enum Kind
    {
        Alpha,
        Beta,
    }

    private sealed record Server(string Name, int Load, decimal Price, bool Online, Kind Kind);

    private sealed class Live
    {
        public string Name { get; init; } = string.Empty;

        public int Load { get; set; }
    }

    private static readonly Server[] Servers =
    [
        new("Alpha", 1, 0.1m, true, Kind.Alpha),
        new("Bravo", 2, 0.2m, false, Kind.Beta),
        new("Charlie", 4, 0.3m, true, Kind.Beta),
    ];

    // A column written as a property, with any other parameters it needs.
    private sealed record Col<T>(Expression<Func<T, object?>> Property, params (string Name, object? Value)[] Extra);

    private static RenderFragment Columns<T>(params Col<T>[] columns) => builder =>
    {
        foreach (var column in columns)
        {
            builder.OpenComponent<QuasarTableColumn<T>>(0);
            builder.AddAttribute(1, "Property", column.Property);
            foreach (var (name, value) in column.Extra)
                builder.AddAttribute(2, name, value);
            builder.CloseComponent();
        }
    };

    // What the page says to a screen reader. A zero-width character is added to every other message so that the same words twice are heard twice.
    private static string Said(IRenderedComponent<QuasarTable<Server>> cut) => SaidBy(cut.Find("div[aria-live=polite]").TextContent);

    private static string Said(IRenderedComponent<QuasarDataGrid<Server>> cut) => SaidBy(cut.Find("div[aria-live=polite]").TextContent);

    private static string SaidBy(string text) => text.Replace("\u200B", string.Empty, StringComparison.Ordinal).Trim();

    private static BunitContext Context()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    private static string[] Cells(IRenderedComponent<QuasarDataGrid<Server>> cut, string selector) =>
        cut.FindAll(selector).Select(cell => cell.TextContent.Trim()).ToArray();

    // ---- What a plain table is not ----

    [Fact]
    public void APlainTableHasNoneOfTheRichParameters()
    {
        foreach (var name in new[] { "StateKey", "GroupBy", "FooterContent", "EditTemplate", "Resizable", "Virtualize", "ExportCsv", "RowReorder", "HighlightChanges", "CopyRows", "CellNavigation" })
        {
            Assert.Null(typeof(QuasarTable<Server>).GetProperty(name));
            Assert.NotNull(typeof(QuasarDataGrid<Server>).GetProperty(name));
        }
    }

    [Fact]
    public void TheGridAndTheCompareTableAreTablesToo()
    {
        Assert.True(typeof(QuasarTable<Server>).IsAssignableFrom(typeof(QuasarDataGrid<Server>)));
        Assert.True(typeof(QuasarDataGrid<Server>).IsAssignableFrom(typeof(QuasarCompareTable<Server>)));
        Assert.True(typeof(QuasarTableBase<Server>).IsAssignableFrom(typeof(QuasarTable<Server>)));
    }

    [Fact]
    public async Task AShiftClickOnAPlainTableReplacesTheSortInsteadOfAddingATieBreaker()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarTable<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.HeaderContent, Columns(new Col<Server>(s => s.Name), new Col<Server>(s => s.Load))));
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("thead button.quasar-table-sort").Count));

        await cut.FindAll("thead button.quasar-table-sort")[0].ClickAsync();
        await cut.FindAll("thead button.quasar-table-sort")[1].ClickAsync(new MouseEventArgs { ShiftKey = true });

        Assert.Empty(cut.FindAll("th[data-sort-rank]:not([data-sort-rank=''])"));
        Assert.Equal("ascending", cut.FindAll("thead th")[1].GetAttribute("aria-sort"));
    }

    // ---- Footer totals ----

    [Fact]
    public async Task ASumColumnDrawsATotalUnderItAndTheFirstCellSaysTotal()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.HeaderContent, Columns(
                new Col<Server>(s => s.Name),
                new Col<Server>(s => s.Load, ("Aggregate", QuasarAggregate.Sum)))));

        await cut.WaitForAssertionAsync(() => Assert.Equal(["Total", "7"], Cells(cut, "tfoot td"), StringComparer.Ordinal));
    }

    [Fact]
    public async Task AnAverageShowsTwoDecimalsAndADecimalSumIsExact()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.HeaderContent, Columns(
                new Col<Server>(s => s.Load, ("Aggregate", QuasarAggregate.Average)),
                new Col<Server>(s => s.Price, ("Aggregate", QuasarAggregate.Sum)))));

        await cut.WaitForAssertionAsync(() => Assert.Equal(
            [(7m / 3m).ToString("0.##", CultureInfo.CurrentCulture), 0.6m.ToString(CultureInfo.CurrentCulture)],
            Cells(cut, "tfoot td"),
            StringComparer.Ordinal));
    }

    [Fact]
    public async Task TheTotalsFollowTheFilters()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.ShowFilters, true)
            .Add(x => x.HeaderContent, Columns(
                new Col<Server>(s => s.Name),
                new Col<Server>(s => s.Load, ("Aggregate", QuasarAggregate.Sum)))));
        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("tfoot")));

        await cut.Find("input.quasar-table-filter").ChangeAsync("=Bravo");
        await cut.WaitForAssertionAsync(() => Assert.Equal(["Total", "2"], Cells(cut, "tfoot td"), StringComparer.Ordinal));
    }

    [Fact]
    public async Task CountMinAndMaxTotalWithoutNumbers()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.HeaderContent, Columns(
                new Col<Server>(s => s.Name, ("Aggregate", QuasarAggregate.Count)),
                new Col<Server>(s => s.Load, ("Aggregate", QuasarAggregate.Max)),
                new Col<Server>(s => s.Kind, ("Aggregate", QuasarAggregate.Min)))));

        await cut.WaitForAssertionAsync(() => Assert.Equal(["3", "4", "Alpha"], Cells(cut, "tfoot td"), StringComparer.Ordinal));
    }

    [Fact]
    public void TheTotalMathIgnoresEnumsAndStaysExactForDecimals()
    {
        var rows = new object?[] { 0.1m, 0.2m, null, Kind.Beta, "text" };

        var sum = QuasarAggregates.Compute(rows, value => value, QuasarAggregate.Sum);
        var count = QuasarAggregates.Compute(rows, value => value, QuasarAggregate.Count);

        Assert.Equal(0.3m, sum);
        Assert.Equal(4, count);
        Assert.Null(QuasarAggregates.Compute(Array.Empty<object?>(), value => value, QuasarAggregate.Sum));
    }

    [Fact]
    public void DoublesSumAsDoubles()
    {
        var sum = QuasarAggregates.Compute(new object?[] { 1.5d, 2, 3L }, value => value, QuasarAggregate.Sum);

        Assert.Equal(6.5d, sum);
    }

    // ---- Pinned and priority columns, group headings ----

    [Fact]
    public async Task PinAndPriorityTravelAsClassesOnTheHeadingAndTheCells()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarTable<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.HeaderContent, Columns(
                new Col<Server>(s => s.Name, ("Pin", QuasarColumnPin.Start)),
                new Col<Server>(s => s.Load, ("Priority", 3)),
                new Col<Server>(s => s.Price, ("Priority", 2)))));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, cut.FindAll("thead th").Count));

        Assert.True(cut.FindAll("thead th")[0].ClassList.Contains("quasar-table-pin-start"));
        Assert.True(cut.FindAll("thead th")[1].ClassList.Contains("quasar-table-p3"));
        Assert.True(cut.FindAll("thead th")[2].ClassList.Contains("quasar-table-p2"));
        Assert.True(cut.FindAll("tbody tr")[0].QuerySelectorAll("td")[0].ClassList.Contains("quasar-table-pin-start"));
        Assert.True(cut.FindAll("tbody tr")[0].QuerySelectorAll("td")[1].ClassList.Contains("quasar-table-p3"));
    }

    [Fact]
    public async Task AColumnGroupPutsOneHeadingAcrossItsColumns()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarTable<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.HeaderContent, (RenderFragment)(builder =>
            {
                Columns(new Col<Server>(s => s.Name))(builder);
                builder.OpenComponent<QuasarTableColumnGroup>(10);
                builder.AddAttribute(11, "Title", "Stats");
                builder.AddAttribute(12, "ChildContent", Columns(new Col<Server>(s => s.Load), new Col<Server>(s => s.Price)));
                builder.CloseComponent();
            })));

        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("thead tr.quasar-table-groups")));

        var heading = cut.Find("tr.quasar-table-groups th[colspan='2']");
        Assert.Equal("Stats", heading.TextContent.Trim());
        Assert.Single(cut.FindAll("tr.quasar-table-groups th"));
        Assert.Single(cut.FindAll("tr.quasar-table-groups td.quasar-table-groupheading"));
        Assert.Equal(3, cut.FindAll("thead tr")[1].QuerySelectorAll("th").Length);
    }

    // ---- Filters, announcements ----

    [Fact]
    public async Task AYesNoColumnIsFilteredByPickingAValue()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarTable<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.ShowFilters, true)
            .Add(x => x.HeaderContent, Columns(new Col<Server>(s => s.Name), new Col<Server>(s => s.Online))));
        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("select.quasar-table-filter")));

        await cut.Find("select.quasar-table-filter").ChangeAsync("=True");

        Assert.Equal(["Alpha", "Charlie"], cut.FindAll("tbody tr").Select(row => row.QuerySelectorAll("td")[0].TextContent.Trim()).ToArray(), StringComparer.Ordinal);
    }

    [Fact]
    public async Task AnEnumColumnOffersItsNamesAndAllClearsTheFilter()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarTable<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.ShowFilters, true)
            .Add(x => x.HeaderContent, Columns(new Col<Server>(s => s.Name), new Col<Server>(s => s.Kind))));
        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("select.quasar-table-filter")));

        Assert.Equal(["All", "Alpha", "Beta"], cut.FindAll("select.quasar-table-filter option").Select(option => option.TextContent.Trim()).ToArray(), StringComparer.Ordinal);

        await cut.Find("select.quasar-table-filter").ChangeAsync("=Beta");
        Assert.Equal(2, cut.FindAll("tbody tr").Count);

        await cut.Find("select.quasar-table-filter").ChangeAsync(string.Empty);
        Assert.Equal(3, cut.FindAll("tbody tr").Count);
    }

    [Fact]
    public async Task ACustomFilterTextKeepsTheTextBoxEvenForAYesNoProperty()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarTable<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.ShowFilters, true)
            .Add(x => x.HeaderContent, Columns(new Col<Server>(s => s.Online, ("FilterBy", (Func<Server, string?>)(s => s.Online ? "yes" : "no"))))));
        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("input.quasar-table-filter")));

        Assert.Empty(cut.FindAll("select.quasar-table-filter"));
    }

    [Fact]
    public async Task ASortIsAnnouncedToScreenReaders()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarTable<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.HeaderContent, Columns(new Col<Server>(s => s.Name))));
        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("thead button.quasar-table-sort")));

        await cut.Find("thead button.quasar-table-sort").ClickAsync();

        Assert.Equal("Sorted by Name, ascending", Said(cut));
    }

    [Fact]
    public async Task SelectingAndPagingAreAnnounced()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarTable<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.RowsPerPage, 2)
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple)
            .Add(x => x.RowKey, (Func<Server, string>)(s => s.Name))
            .Add(x => x.HeaderContent, Columns(new Col<Server>(s => s.Name))));
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("tbody tr").Count));

        await cut.FindAll("tbody input[type=checkbox]")[0].ChangeAsync(new ChangeEventArgs { Value = true });
        Assert.Equal("1 selected", Said(cut));

        await cut.FindAll(".quasar-page-button").First(button => button.GetAttribute("aria-label") == "Page 2").ClickAsync();
        Assert.Equal("Page 2 of 2", Said(cut));
    }

    // ---- Changed cells, copy, keyboard ----

    [Fact]
    public async Task HighlightChangesWithoutARowKeyHighlightsNothingAndTheLogSaysWhy()
    {
        using var capture = new QuasarTraceCapture();
        var rows = new List<Live> { new() { Name = "A", Load = 1 }, new() { Name = "B", Load = 2 } };
        await using var context = Context();

        // The same frozen clock as the test with a RowKey, so a mark could not end on its own before the check.
        context.Services.AddSingleton<TimeProvider>(new FakeTimeProvider());
        using var cut = context.Render<QuasarDataGrid<Live>>(p => p
            .Add(x => x.Items, rows)
            .Add(x => x.HighlightChanges, true)
            .Add(x => x.HeaderContent, Columns(new Col<Live>(row => row.Name), new Col<Live>(row => row.Load))));

        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("tbody tr").Count));
        Assert.Contains(capture.Messages, message => message.Contains("HighlightChanges needs a RowKey", StringComparison.Ordinal));

        // A value changes and the grid draws again: with no key to match rows by, no cell is marked.
        rows[1].Load = 99;
        cut.Render(p => p.Add(x => x.Class, "again"));
        Assert.Equal("99", cut.FindAll("tbody tr")[1].QuerySelectorAll("td")[1].TextContent.Trim());
        Assert.Empty(cut.FindAll("td.quasar-table-changed, td.quasar-table-changed-b"));
    }

    [Fact]
    public async Task AChangedCellStaysMarkedForAMomentAndFlashesAgainWhenItChangesAgain()
    {
        var rows = new List<Live> { new() { Name = "A", Load = 1 }, new() { Name = "B", Load = 2 } };
        await using var context = Context();

        // The flash runs on the app's clock; a fake one that never moves keeps the moment from ending while the test runs.
        context.Services.AddSingleton<TimeProvider>(new FakeTimeProvider());
        using var cut = context.Render<QuasarDataGrid<Live>>(p => p
            .Add(x => x.Items, rows)
            .Add(x => x.RowKey, (Func<Live, string>)(row => row.Name))
            .Add(x => x.HighlightChanges, true)
            .Add(x => x.HeaderContent, Columns(new Col<Live>(row => row.Name), new Col<Live>(row => row.Load))));
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("tbody tr").Count));
        Assert.Empty(cut.FindAll("td.quasar-table-changed"));

        rows[1].Load = 99;
        cut.Render(p => p.Add(x => x.Class, "again"));
        var changed = Assert.Single(cut.FindAll("td.quasar-table-changed"));
        Assert.Equal("99", changed.TextContent.Trim());

        // Another draw for another reason does not cut the flash short.
        cut.Render(p => p.Add(x => x.Class, "and again"));
        Assert.Single(cut.FindAll("td.quasar-table-changed"));

        // A new change takes the other class, so the animation starts again.
        rows[1].Load = 100;
        cut.Render(p => p.Add(x => x.Class, "and once more"));
        Assert.Equal("100", Assert.Single(cut.FindAll("td.quasar-table-changed-b")).TextContent.Trim());
        Assert.Empty(cut.FindAll("td.quasar-table-changed"));
    }

    [Fact]
    public async Task CopyRowsCopiesTheSelectedRowsAsTabSeparatedText()
    {
        await using var context = Context();
        using var clipboard = context.JSInterop.Setup<bool>("quasarUi.copyText", _ => true);
        clipboard.SetResult(true);
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.RowKey, (Func<Server, string>)(s => s.Name))
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple)
            .Add(x => x.CopyRows, true)
            .Add(x => x.HeaderContent, Columns(new Col<Server>(s => s.Name), new Col<Server>(s => s.Load))));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, cut.FindAll("tbody tr").Count));

        await cut.FindAll("tbody input[type=checkbox]")[1].ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.FindAll("button").First(button => button.TextContent.Contains("Copy", StringComparison.Ordinal)).ClickAsync();

        var text = (string)context.JSInterop.Invocations.Single(call => call.Identifier == "quasarUi.copyText").Arguments[0]!;
        Assert.Equal("Name\tLoad\nBravo\t2\n", text);
        Assert.Equal("Rows copied: 1", Said(cut));
    }

    [Fact]
    public async Task CopyRowsWithNothingSelectedCopiesEveryRowThatPassesTheFilters()
    {
        await using var context = Context();
        using var clipboard = context.JSInterop.Setup<bool>("quasarUi.copyText", _ => true);
        clipboard.SetResult(true);
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.CopyRows, true)
            .Add(x => x.HeaderContent, Columns(new Col<Server>(s => s.Name))));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, cut.FindAll("tbody tr").Count));

        await cut.FindAll("button").First(button => button.TextContent.Contains("Copy", StringComparison.Ordinal)).ClickAsync();

        var text = (string)context.JSInterop.Invocations.Single(call => call.Identifier == "quasarUi.copyText").Arguments[0]!;
        Assert.Equal("Name\nAlpha\nBravo\nCharlie\n", text);
    }

    [Fact]
    public void ACopiedCellCannotRunAsAFormula()
    {
        Assert.Equal("'=SUM(A1)", QuasarCsv.TsvCell("=SUM(A1)"));
        Assert.Equal("'@SUM(A1)", QuasarCsv.TsvCell("@SUM(A1)"));
        Assert.Equal("'+cmd", QuasarCsv.TsvCell("+cmd"));
        Assert.Equal("'-1+1", QuasarCsv.TsvCell("-1+1"));

        // A quote in front does not stop a formula; the defused cell has a quote in it, so it is quoted for the paste.
        Assert.Equal("\"'\"\"=1+1\"", QuasarCsv.TsvCell("\"=1+1"));

        // A signed number is data and stays as it is.
        Assert.Equal("-5", QuasarCsv.TsvCell("-5"));
        Assert.Equal("a b c", QuasarCsv.TsvCell("a\tb\nc"));

        // A part after a semicolon is defused too, for a spreadsheet that splits pasted text at its list separator.
        Assert.Equal("x;'=1+1", QuasarCsv.TsvCell("x;=1+1"));
        Assert.Equal("x;+1", QuasarCsv.TsvCell("x;+1"));
        Assert.Equal(string.Empty, QuasarCsv.TsvCell(null));
    }

    [Fact]
    public async Task CellNavigationMarksTheWrapperForTheScript()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.CellNavigation, true)
            .Add(x => x.HeaderContent, Columns(new Col<Server>(s => s.Name))));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, cut.FindAll("tbody tr").Count));

        var wrapper = cut.Find("div.quasar-table-wrap");
        Assert.Equal("grid", wrapper.GetAttribute("data-quasar-cellnav"));
        Assert.Equal("0", wrapper.GetAttribute("tabindex"));
    }

    [Fact]
    public async Task APlainGridHasNoKeyboardMarksOnItsWrapper()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.HeaderContent, Columns(new Col<Server>(s => s.Name))));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, cut.FindAll("tbody tr").Count));

        var wrapper = cut.Find("div.quasar-table-wrap");
        Assert.False(wrapper.HasAttribute("data-quasar-cellnav"));
        Assert.False(wrapper.HasAttribute("tabindex"));
    }

    // ---- Windows onto long lists ----

    private static Server[] Many(int count) =>
        [.. Enumerable.Range(0, count).Select(index => new Server("S" + index.ToString(CultureInfo.InvariantCulture), index, index, index % 2 == 0, Kind.Alpha))];

    [Fact]
    public async Task AWindowedGridDrawsOnlyTheRowsInView()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Many(500))
            .Add(x => x.Virtualize, true)
            .Add(x => x.Height, "400px")
            .Add(x => x.RowHeight, 40)
            .Add(x => x.RowKey, (Func<Server, string>)(s => s.Name))
            .Add(x => x.HeaderContent, Columns(new Col<Server>(s => s.Name))));

        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("tbody tr[data-quasar-win-index]")));

        var drawn = cut.FindAll("tbody tr[data-quasar-win-index]").Count;
        Assert.InRange(drawn, 15, 25);
        Assert.Equal("501", cut.Find("table").GetAttribute("aria-rowcount"));
        Assert.Equal("2", cut.FindAll("tbody tr[data-quasar-win-index]")[0].GetAttribute("aria-rowindex"));
        Assert.Empty(cut.FindAll(".quasar-table-pager"));
    }

    [Fact]
    public async Task TheSpacersStandInForTheRowsThatAreNotDrawn()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Many(500))
            .Add(x => x.Virtualize, true)
            .Add(x => x.Height, "400px")
            .Add(x => x.RowHeight, 40)
            .Add(x => x.HeaderContent, Columns(new Col<Server>(s => s.Name))));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("tbody tr[data-quasar-win-index]")));

        var drawn = cut.FindAll("tbody tr[data-quasar-win-index]").Count;
        var spacers = cut.FindAll("tbody tr.quasar-window-spacer td");

        Assert.Equal(2, spacers.Count);
        Assert.Contains("height:0px", spacers[0].GetAttribute("style"), StringComparison.Ordinal);
        Assert.Contains("height:" + ((500 - drawn) * 40).ToString(CultureInfo.InvariantCulture) + "px", spacers[1].GetAttribute("style"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWindowedGridWithNoRowsShowsTheEmptyMessage()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Array.Empty<Server>())
            .Add(x => x.Virtualize, true)
            .Add(x => x.EmptyContent, (RenderFragment)(builder => builder.AddContent(0, "Nothing here")))
            .Add(x => x.HeaderContent, Columns(new Col<Server>(s => s.Name))));

        await cut.WaitForAssertionAsync(() => Assert.Contains("Nothing here", cut.Markup, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AWindowOntoAServerAsksForABlockOfRowsNotAPage()
    {
        var requested = new QuasarSyncList<(int Page, int Size)>();
        var all = Many(500);
        Task<QuasarTableData<Server>> Load(QuasarTableState state, CancellationToken token)
        {
            requested.Add((state.Page, state.PageSize));
            var block = all.Skip((state.Page - 1) * state.PageSize).Take(state.PageSize).ToArray();
            return Task.FromResult(new QuasarTableData<Server>(block, all.Length));
        }

        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.LoadData, (Func<QuasarTableState, CancellationToken, Task<QuasarTableData<Server>>>)Load)
            .Add(x => x.Virtualize, true)
            .Add(x => x.Height, "400px")
            .Add(x => x.RowKey, (Func<Server, string>)(s => s.Name))
            .Add(x => x.HeaderContent, Columns(new Col<Server>(s => s.Name))));

        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("tbody tr[data-quasar-win-index]:not(.quasar-table-placeholder)")));

        Assert.Equal((1, 50), requested[0]);
        Assert.Equal(1, requested.Snapshot().Count(request => request.Page == 1));
        Assert.Equal("S0", cut.FindAll("tbody tr[data-quasar-win-index]")[0].QuerySelector("td")!.TextContent.Trim());
        Assert.Equal("501", cut.Find("table").GetAttribute("aria-rowcount"));
    }

    [Fact]
    public async Task AWindowOntoAServerDoesNotReloadWhenTheParentDrawsAgain()
    {
        var calls = 0;
        Task<QuasarTableData<Server>> Load(QuasarTableState state, CancellationToken token)
        {
            calls++;
            return Task.FromResult(new QuasarTableData<Server>(Many(50), 50));
        }

        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.LoadData, (Func<QuasarTableState, CancellationToken, Task<QuasarTableData<Server>>>)Load)
            .Add(x => x.Virtualize, true)
            .Add(x => x.HeaderContent, Columns(new Col<Server>(s => s.Name))));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("tbody tr[data-quasar-win-index]")));
        var before = calls;

        cut.Render(p => p.Add(x => x.Class, "one"));
        cut.Render(p => p.Add(x => x.Class, "two"));
        await QuasarFieldClock.SettleAsync(cut);

        Assert.Equal(before, calls);
    }

    [Fact]
    public async Task AFailedServerLoadShowsTheMessageAndReportsTheException()
    {
        Exception? reported = null;
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.LoadData, (Func<QuasarTableState, CancellationToken, Task<QuasarTableData<Server>>>)((_, _) => throw new InvalidOperationException("down")))
            .Add(x => x.Virtualize, true)
            .Add(x => x.OnLoadError, EventCallback.Factory.Create<Exception>(this, error => reported = error))
            .Add(x => x.HeaderContent, Columns(new Col<Server>(s => s.Name))));

        await cut.WaitForAssertionAsync(() => Assert.Contains("Could not load the table.", cut.Markup, StringComparison.Ordinal));
        Assert.IsType<InvalidOperationException>(reported);

        // The exception text ("down") is for the page's own handler and the log, not for the markup.
        Assert.DoesNotContain("InvalidOperationException", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain(">down<", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACompareTableWithAWindowDrawsOnlyTheRecordColumnsInView()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarCompareTable<Server>>(p => p
            .Add(x => x.Items, Many(100))
            .Add(x => x.Virtualize, true)
            .Add(x => x.ColumnWidth, 160)
            .Add(x => x.RowLabel, (Func<Server, string>)(s => s.Name))
            .Add(x => x.HeaderContent, Columns(new Col<Server>(s => s.Load), new Col<Server>(s => s.Price))));

        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("thead th[data-quasar-win-index]")));

        Assert.InRange(cut.FindAll("thead th[data-quasar-win-index]").Count, 4, 20);
        Assert.Equal(2, cut.FindAll("tbody tr").Count);
        Assert.Equal(2, cut.FindAll("tbody tr")[0].QuerySelectorAll(".quasar-window-spacer").Length);
    }

    [Fact]
    public async Task ACompareTableWithAWindowAndAServerLoaderIsDrawnWithoutWindowingAndTheLogSaysWhy()
    {
        await using var context = Context();

        using var capture = new QuasarTraceCapture();
        using var cut = context.Render<QuasarCompareTable<Server>>(p => p
            .Add(x => x.LoadData, (Func<QuasarTableState, CancellationToken, Task<QuasarTableData<Server>>>)((_, _) => Task.FromResult(new QuasarTableData<Server>(Servers, Servers.Length))))
            .Add(x => x.Virtualize, true)
            .Add(x => x.HeaderContent, Columns(new Col<Server>(s => s.Name))));

        // Drawn without windowing: every record heads a column, with no window marks and no spacers.
        await cut.WaitForAssertionAsync(() => Assert.Contains(Servers[^1].Name, cut.Markup, StringComparison.Ordinal));
        Assert.Equal(Servers.Length, cut.FindAll("thead th[scope=col]:not(.quasar-compare-corner):not(.quasar-compare-total)").Count);
        Assert.Empty(cut.FindAll("thead th[data-quasar-win-index]"));
        Assert.Empty(cut.FindAll(".quasar-window-spacer"));
        Assert.Contains(capture.Messages, message => message.Contains("Virtualize needs Items", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACompareTableIgnoresATemplateRowAndTheLogSaysWhy()
    {
        await using var context = Context();

        using var capture = new QuasarTraceCapture();
        using var cut = context.Render<QuasarCompareTable<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.RowTemplate, (RenderFragment<Server>)(_ => builder => builder.AddContent(0, "template-text")))
            .Add(x => x.HeaderContent, Columns(new Col<Server>(s => s.Name))));

        await cut.WaitForAssertionAsync(() => Assert.Contains(Servers[0].Name, cut.Markup, StringComparison.Ordinal));
        Assert.DoesNotContain("template-text", cut.Markup, StringComparison.Ordinal);
        Assert.Contains(capture.Messages, message => message.Contains("a RowTemplate cannot be used", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACompareTableTotalsColumnAddsUpEachField()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarCompareTable<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.RowLabel, (Func<Server, string>)(s => s.Name))
            .Add(x => x.HeaderContent, Columns(new Col<Server>(s => s.Load, ("Aggregate", QuasarAggregate.Sum)))));

        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("tbody tr")));

        Assert.Equal("7", cut.Find("tbody td.quasar-compare-total").TextContent.Trim());
        Assert.Equal("Total", cut.Find("thead th.quasar-compare-total").TextContent.Trim());
    }
}
