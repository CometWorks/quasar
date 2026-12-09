using System.Globalization;
using System.Linq.Expressions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

// Regression tests for the kit tables, patterns and internals.
public sealed class QuasarC1FixTablesTests
{
    [Flags]
    private enum Access
    {
        None = 0,
        Read = 1,
        Write = 2,
    }

    private enum Kind
    {
        Alpha,
        Beta,
    }

    private sealed class Row
    {
        public string Name { get; set; } = string.Empty;

        public string Owner { get; set; } = string.Empty;

        public int CpuMax { get; set; }

        public int RamMax { get; set; }

        public int Load { get; set; }

        public Kind Kind { get; set; }

        public Access Access { get; set; }
    }

    private static BunitContext Context()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    // A column written as a property, with any other parameters it needs.
    private static RenderFragment Column(Expression<Func<Row, object?>> property, params (string Name, object? Value)[] extra) => builder =>
    {
        builder.OpenComponent<QuasarTableColumn<Row>>(0);
        builder.AddAttribute(1, "Property", property);
        foreach (var (name, value) in extra)
            builder.AddAttribute(2, name, value);
        builder.CloseComponent();
    };

    private static RenderFragment Group(string title, params RenderFragment[] columns) => builder =>
    {
        builder.OpenComponent<QuasarTableColumnGroup>(0);
        builder.AddAttribute(1, "Title", title);
        builder.AddAttribute(2, "ChildContent", (RenderFragment)(inner =>
        {
            foreach (var column in columns)
                inner.AddContent(0, column);
        }));
        builder.CloseComponent();
    };

    private static RenderFragment Columns(params RenderFragment[] columns) => builder =>
    {
        foreach (var column in columns)
            builder.AddContent(0, column);
    };

    // ---- A total of float or double values has no binary noise ----

    private static readonly float[] TwoFloats = [0.1f, 0.2f];
    private static readonly double[] TwoDoubles = [0.1d, 0.2d];
    private static readonly float[] ThreeFloats = [0.1f, 0.2f, 0.3f];
    private static readonly double[] TwoHugeDoubles = [1e30d, 1e30d];

    [Fact]
    public void AFloatOrDoubleSumShowsNoBinaryNoise()
    {
        var floats = QuasarAggregates.Compute(TwoFloats, value => value, QuasarAggregate.Sum);
        var doubles = QuasarAggregates.Compute(TwoDoubles, value => value, QuasarAggregate.Sum);
        var average = QuasarAggregates.Compute(ThreeFloats, value => value, QuasarAggregate.Average);

        Assert.Equal(0.3d, Assert.IsType<double>(floats));
        Assert.Equal(0.3d, Assert.IsType<double>(doubles));
        Assert.Equal(0.2d, Assert.IsType<double>(average));
        Assert.Equal("0.3", QuasarMember.Text(floats, null).Replace(',', '.'));
    }

    [Fact]
    public void ATotalDecimalCannotHoldStillComesOutAsADouble()
    {
        var huge = QuasarAggregates.Compute(TwoHugeDoubles, value => value, QuasarAggregate.Sum);
        var notANumber = QuasarAggregates.Compute(new[] { double.NaN, 1d }, value => value, QuasarAggregate.Sum);

        Assert.Equal(2e30d, Assert.IsType<double>(huge));
        Assert.True(double.IsNaN(Assert.IsType<double>(notANumber)));
    }

    // ---- A CSS length may leave out the zero before its point ----

    [Theory]
    [InlineData(".5rem", ".5rem")]
    [InlineData("0.5rem", "0.5rem")]
    [InlineData(".25%", ".25%")]
    [InlineData(".rem", null)]
    [InlineData("5.rem", null)]
    [InlineData("..5rem", null)]
    [InlineData(".5", null)]
    public void ALengthWithoutTheLeadingZeroIsTaken(string value, string? expected)
    {
        Assert.Equal(expected, QuasarCssLength.Sanitize(value));
    }

    // ---- A value is never read for placeholders ----

    [Fact]
    public void TextFillNeverReplacesAPlaceholderInsideAValue()
    {
        Assert.Equal("A / {0}", QuasarText.Fill("{0} / {1}", string.Empty, "A", "{0}"));
        Assert.Equal("{1} and {0}", QuasarText.Fill("{0} and {1}", string.Empty, "{1}", "{0}"));
        Assert.Equal("x {01} {5} {} {", QuasarText.Fill("{0} {01} {5} {} {", string.Empty, "x"));
        Assert.Equal("{x}", QuasarText.Fill("{{0}}", string.Empty, "x"));
    }

    // ---- A filter whose box the page took away goes ----

    [Fact]
    public async Task TheFilterOfARemovedColumnIsDroppedAndNoLongerReachesLoadData()
    {
        var states = new List<QuasarTableState>();
        Task<QuasarTableData<Row>> Load(QuasarTableState state, CancellationToken token)
        {
            lock (states)
                states.Add(state);
            return Task.FromResult(new QuasarTableData<Row>([new Row { Name = "a", Owner = "bob" }], 1));
        }

        static RenderFragment Header(bool withOwner) => withOwner
            ? Columns(Column(row => row.Name), Column(row => row.Owner))
            : Columns(Column(row => row.Name));

        await using var context = Context();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(table => table.LoadData, Load)
            .Add(table => table.ShowFilters, true)
            .Add(table => table.HeaderContent, Header(true)));

        await cut.Find("input[aria-label='Filter Owner']").ChangeAsync("bob");
        await cut.WaitForAssertionAsync(() => Assert.Equal("bob", Last(states).Filters?["Owner"]));
        var before = Count(states);

        cut.Render(parameters => parameters.Add(table => table.HeaderContent, Header(false)));

        // The table loads once more, without the filter, and a reload does not bring it back.
        await cut.WaitForAssertionAsync(() =>
        {
            Assert.True(Count(states) > before);
            Assert.Null(Last(states).Filters);
        });
        await cut.InvokeAsync(() => cut.Instance.ReloadAsync());
        Assert.Null(Last(states).Filters);
    }

    [Fact]
    public async Task TurningShowFiltersOffDropsTheFiltersAndShowsTheRowsAgain()
    {
        var rows = new[] { new Row { Name = "Alpha" }, new Row { Name = "Bravo" } };
        await using var context = Context();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(table => table.Items, rows)
            .Add(table => table.ShowFilters, true)
            .Add(table => table.HeaderContent, Column(row => row.Name)));

        await cut.Find("input[aria-label='Filter Name']").ChangeAsync("alp");
        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("tbody tr")));

        cut.Render(parameters => parameters.Add(table => table.ShowFilters, false));

        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("tbody tr").Count));
    }

    [Fact]
    public async Task ARemovedFilteredColumnNoLongerBlocksMovingRows()
    {
        var rows = new List<Row> { new() { Name = "Alpha", Owner = "x" }, new() { Name = "Bravo", Owner = "y" } };
        static RenderFragment Header(bool withOwner) => withOwner
            ? Columns(Column(row => row.Name, ("Sortable", false)), Column(row => row.Owner, ("Sortable", false)))
            : Columns(Column(row => row.Name, ("Sortable", false)));

        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(parameters => parameters
            .Add(grid => grid.Items, rows)
            .Add(grid => grid.ShowFilters, true)
            .Add(grid => grid.RowReorder, true)
            .Add(grid => grid.OnRowReorder, (QuasarReorderEventArgs move) => move.Apply(rows))
            .Add(grid => grid.HeaderContent, Header(true)));

        await cut.Find("input[aria-label='Filter Owner']").ChangeAsync("x");
        await cut.WaitForAssertionAsync(() => Assert.False(cut.Instance.CanMoveRows));

        cut.Render(parameters => parameters.Add(grid => grid.HeaderContent, Header(false)));

        await cut.WaitForAssertionAsync(() => Assert.True(cut.Instance.CanMoveRows));
    }

    // ---- Turning Virtualize off on a LoadData grid loads a page ----

    [Fact]
    public async Task TurningVirtualizeOffOnALoadDataGridLoadsAPage()
    {
        var calls = 0;
        Task<QuasarTableData<Row>> Load(QuasarTableState state, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            var start = (state.Page - 1) * state.PageSize;
            var rows = Enumerable.Range(start, Math.Clamp(100 - start, 0, state.PageSize)).Select(index => new Row { Name = "r" + index.ToString(CultureInfo.InvariantCulture) }).ToList();
            return Task.FromResult(new QuasarTableData<Row>(rows, 100));
        }

        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(parameters => parameters
            .Add(grid => grid.LoadData, Load)
            .Add(grid => grid.Virtualize, true)
            .Add(grid => grid.HeaderContent, Column(row => row.Name)));
        await cut.WaitForAssertionAsync(() => Assert.True(Volatile.Read(ref calls) > 0));
        var before = Volatile.Read(ref calls);

        cut.Render(parameters => parameters.Add(grid => grid.Virtualize, false));

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.True(Volatile.Read(ref calls) > before);
            Assert.Equal(10, cut.FindAll("tbody tr.quasar-table-row").Count);
            Assert.Equal("r0", cut.Find("tbody tr.quasar-table-row td").TextContent);
        });
    }

    // ---- Columns of the same title in different groups are two columns ----

    [Fact]
    public async Task ColumnsOfTheSameTitleInTwoGroupsAreHiddenOneAtATime()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(parameters => parameters
            .Add(grid => grid.Items, new[] { new Row { Name = "a", CpuMax = 1, RamMax = 2 } })
            .Add(grid => grid.ColumnChooser, true)
            .Add(grid => grid.HeaderContent, Columns(
                Column(row => row.Name),
                Group("CPU", Column(row => row.CpuMax, ("Title", "Max"))),
                Group("RAM", Column(row => row.RamMax, ("Title", "Max"))))));

        var labels = cut.FindAll(".quasar-table-chooser-row .quasar-choice-label").Select(label => label.TextContent).ToList();
        Assert.Equal(["Name", "CPU › Max", "RAM › Max"], labels);

        await cut.FindAll(".quasar-table-chooser-row input")[labels.IndexOf("CPU › Max")].ChangeAsync(false);

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Single(cut.FindAll("thead th.quasar-table-heading[hidden]"));
            Assert.Equal(["a", "2"], cut.FindAll("tbody td:not([hidden])").Select(cell => cell.TextContent).ToArray());
        });

        // A page that names the column by its title alone still reaches the first column of that title.
        await cut.InvokeAsync(() => cut.Instance.ToggleColumnAsync("CPU › Max", true));
        await cut.InvokeAsync(() => cut.Instance.MoveColumnAsync("Max", -1));
        await cut.WaitForAssertionAsync(() => Assert.Equal(["1", "a", "2"], cut.FindAll("tbody td").Select(cell => cell.TextContent).ToArray()));
    }

    // ---- A group heading narrows with the columns a narrow screen hides ----

    [Fact]
    public async Task AGroupHeadingIsSplitWhereThePriorityOfItsColumnsChanges()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(parameters => parameters
            .Add(grid => grid.Items, new[] { new Row { Name = "a", CpuMax = 1, RamMax = 2 } })
            .Add(grid => grid.HeaderContent, Columns(
                Column(row => row.Name),
                Group("Use", Column(row => row.CpuMax, ("Priority", 2)), Column(row => row.RamMax)))));

        // The column outside every group gets a plain cell, not an empty column heading.
        var headings = cut.FindAll("tr.quasar-table-groups .quasar-table-groupheading");
        Assert.Equal(3, headings.Count);
        Assert.Equal("TD", headings[0].TagName);
        Assert.Equal("1", headings[0].GetAttribute("colspan"));

        // The part over the priority-2 column carries its class and keeps the title for screen readers only.
        Assert.Contains("quasar-table-p2", headings[1].ClassList, StringComparer.Ordinal);
        Assert.Equal("1", headings[1].GetAttribute("colspan"));
        Assert.Equal("Use", headings[1].QuerySelector(".quasar-sr-only")?.TextContent);

        // The part over the column that is always shown shows the title.
        Assert.DoesNotContain("quasar-table-p2", headings[2].ClassList, StringComparer.Ordinal);
        Assert.Null(headings[2].QuerySelector(".quasar-sr-only"));
        Assert.Equal("Use", headings[2].TextContent);
    }

    // ---- The changed-cell mark ends without another render from the page ----

    [Fact]
    public async Task AChangedCellLosesItsMarkWhenTheFlashIsOver()
    {
        var time = new FakeTimeProvider();
        var row = new Row { Name = "a", Load = 1 };
        await using var context = Context();
        context.Services.AddSingleton<TimeProvider>(time);
        using var cut = context.Render<QuasarDataGrid<Row>>(parameters => parameters
            .Add(grid => grid.Items, new[] { row })
            .Add(grid => grid.RowKey, item => item.Name)
            .Add(grid => grid.HighlightChanges, true)
            .Add(grid => grid.HeaderContent, Column(item => item.Load)));

        row.Load = 2;
        cut.Render(parameters => parameters.Add(grid => grid.Items, new[] { row }));
        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("td.quasar-table-changed, td.quasar-table-changed-b")));

        time.Advance(TimeSpan.FromMilliseconds(1600));

        await cut.WaitForAssertionAsync(() => Assert.Empty(cut.FindAll("td.quasar-table-changed, td.quasar-table-changed-b")));
    }

    // ---- The totals label is not hidden with the first column ----

    private static IRenderedComponent<QuasarDataGrid<Row>> TotalsGrid(BunitContext context, int namePriority) =>
        context.Render<QuasarDataGrid<Row>>(parameters => parameters
            .Add(grid => grid.Items, new[] { new Row { Name = "a", Owner = "o", Load = 2 }, new Row { Name = "b", Owner = "p", Load = 3 } })
            .Add(grid => grid.ColumnChooser, true)
            .Add(grid => grid.HeaderContent, Columns(
                Column(row => row.Name, ("Priority", namePriority)),
                Column(row => row.Owner),
                Column(row => row.Load, ("Aggregate", QuasarAggregate.Sum)))));

    [Fact]
    public async Task TheTotalLabelMovesToTheNextColumnWhenTheFirstIsHidden()
    {
        await using var context = Context();
        using var cut = TotalsGrid(context, namePriority: 1);
        Assert.Equal(["Total", "", "5"], cut.FindAll("tfoot td").Select(cell => cell.TextContent).ToArray());

        await cut.InvokeAsync(() => cut.Instance.ToggleColumnAsync("Name", false));

        await cut.WaitForAssertionAsync(() => Assert.Equal(["", "Total", "5"], cut.FindAll("tfoot td").Select(cell => cell.TextContent).ToArray()));
    }

    [Fact]
    public async Task TheTotalLabelIsNotPutUnderAColumnANarrowScreenHides()
    {
        await using var context = Context();
        using var cut = TotalsGrid(context, namePriority: 2);

        await cut.WaitForAssertionAsync(() => Assert.Equal(["", "Total", "5"], cut.FindAll("tfoot td").Select(cell => cell.TextContent).ToArray()));
    }

    // ---- The Shift hint only where Shift does something ----

    [Fact]
    public async Task OnlyAGridOffersShiftToSortByMoreColumns()
    {
        await using var context = Context();
        var rows = new[] { new Row { Name = "a" } };
        using var table = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(t => t.Items, rows)
            .Add(t => t.HeaderContent, Column(row => row.Name)));
        using var grid = context.Render<QuasarDataGrid<Row>>(parameters => parameters
            .Add(g => g.Items, rows)
            .Add(g => g.HeaderContent, Column(row => row.Name)));

        Assert.DoesNotContain("Shift", table.Find("button.quasar-table-sort").GetAttribute("title"), StringComparison.Ordinal);
        Assert.Contains("Shift", grid.Find("button.quasar-table-sort").GetAttribute("title"), StringComparison.Ordinal);
    }

    // ---- Sortable false wins over SortBy and SortKey ----

    [Fact]
    public async Task SortableFalseStopsSortingEvenWithASortByOrASortKey()
    {
        await using var context = Context();
        using var local = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(t => t.Items, new[] { new Row { Name = "a" } })
            .Add(t => t.HeaderContent, Column(row => row.Name, ("Sortable", false), ("SortBy", (Func<Row, object?>)(row => row.Name)))));
        using var remote = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(t => t.LoadData, (state, token) => Task.FromResult(new QuasarTableData<Row>([new Row { Name = "a" }], 1)))
            .Add(t => t.HeaderContent, Column(row => row.Name, ("Sortable", false), ("SortKey", "name"))));

        Assert.Empty(local.FindAll("button.quasar-table-sort"));
        await remote.WaitForAssertionAsync(() => Assert.Single(remote.FindAll("tbody tr")));
        Assert.Empty(remote.FindAll("button.quasar-table-sort"));
    }

    // ---- An enum the pick list could not match gets a text box ----

    [Fact]
    public async Task AnEnumWithAFormatOrFlagsIsFilteredByText()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(t => t.Items, new[]
            {
                new Row { Name = "a", Kind = Kind.Beta, Access = Access.Read | Access.Write },
                new Row { Name = "b", Kind = Kind.Alpha, Access = Access.Read },
            })
            .Add(t => t.ShowFilters, true)
            .Add(t => t.HeaderContent, Columns(
                Column(row => row.Kind, ("Title", "Plain")),
                Column(row => row.Kind, ("Title", "Number"), ("Format", "D"), ("SortKey", "KindNumber")),
                Column(row => row.Access))));

        Assert.Equal("SELECT", cut.Find("[aria-label='Filter Plain']").TagName);
        Assert.Equal("INPUT", cut.Find("[aria-label='Filter Number']").TagName);
        Assert.Equal("INPUT", cut.Find("[aria-label='Filter Access']").TagName);

        await cut.Find("input[aria-label='Filter Access']").ChangeAsync("write");
        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("tbody tr")));
    }

    // ---- Filter text is capped, and a saved view that cannot be read is replaced ----

    [Fact]
    public async Task FilterTextIsCutToWhatASavedViewKeeps()
    {
        var states = new List<QuasarTableState>();
        Task<QuasarTableData<Row>> Load(QuasarTableState state, CancellationToken token)
        {
            lock (states)
                states.Add(state);
            return Task.FromResult(new QuasarTableData<Row>([], 0));
        }

        await using var context = Context();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(t => t.LoadData, Load)
            .Add(t => t.ShowFilters, true)
            .Add(t => t.HeaderContent, Column(row => row.Name)));

        var box = cut.Find("input[aria-label='Filter Name']");
        Assert.Equal("200", box.GetAttribute("maxlength"));

        await box.ChangeAsync(new string('n', 300));

        await cut.WaitForAssertionAsync(() => Assert.Equal(200, Last(states).Filters?["Name"].Length));
    }

    [Theory]
    [InlineData("{not json, \"filters\":{\"Name\":\"secret-c1fxb\"}")]
    [InlineData("[\"secret-c1fxb\"]")]
    public async Task ASavedViewThatCannotBeReadIsReplacedAtOnce(string stored)
    {
        await using var context = Context();
        using var read = context.JSInterop.Setup<string?>("quasarUi.readLocal", "quasar-table:c1fxb-broken");
        read.SetResult(stored);
        using var cut = context.Render<QuasarDataGrid<Row>>(parameters => parameters
            .Add(grid => grid.Items, new[] { new Row { Name = "a" } })
            .Add(grid => grid.StateKey, "c1fxb-broken")
            .Add(grid => grid.HeaderContent, Column(row => row.Name)));

        await cut.WaitForAssertionAsync(() =>
        {
            var write = Assert.Single(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.writeLocal");
            Assert.Equal("quasar-table:c1fxb-broken", write.Arguments[0]);
            Assert.DoesNotContain("secret-c1fxb", (string)write.Arguments[1]!, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task ASavedViewTooLongToReadIsReplacedAtOnce()
    {
        await using var context = Context();
        using var read = context.JSInterop.Setup<string?>("quasarUi.readLocal", "quasar-table:c1fxb-long");
        read.SetResult("{\"filters\":{\"Name\":\"secret-c1fxb-" + new string('x', 20_000) + "\"}}");
        using var cut = context.Render<QuasarDataGrid<Row>>(parameters => parameters
            .Add(grid => grid.Items, new[] { new Row { Name = "a" } })
            .Add(grid => grid.StateKey, "c1fxb-long")
            .Add(grid => grid.HeaderContent, Column(row => row.Name)));

        await cut.WaitForAssertionAsync(() =>
        {
            var write = Assert.Single(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.writeLocal");
            Assert.DoesNotContain("secret-c1fxb", (string)write.Arguments[1]!, StringComparison.Ordinal);
        });
    }

    // ---- The row in its edit form is marked for a dialog around the table ----

    [Fact]
    public async Task TheRowInItsEditFormIsMarked()
    {
        var rows = new[] { new Row { Name = "a" }, new Row { Name = "b" } };
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(parameters => parameters
            .Add(grid => grid.Items, rows)
            .Add(grid => grid.RowKey, row => row.Name)
            .Add(grid => grid.EditedItem, rows[1])
            .Add(grid => grid.EditTemplate, row => builder =>
            {
                builder.OpenElement(0, "td");
                builder.AddContent(1, "editing " + row.Name);
                builder.CloseElement();
            })
            .Add(grid => grid.HeaderContent, Column(row => row.Name)));

        var marked = Assert.Single(cut.FindAll("tr[data-quasar-editing]"));
        Assert.Equal("true", marked.GetAttribute("data-quasar-editing"));
        Assert.Contains("editing b", marked.TextContent, StringComparison.Ordinal);
    }

    private static QuasarTableState Last(List<QuasarTableState> states)
    {
        lock (states)
            return states[^1];
    }

    private static int Count(List<QuasarTableState> states)
    {
        lock (states)
            return states.Count;
    }
}
