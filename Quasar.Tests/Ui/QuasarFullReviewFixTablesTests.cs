using System.Globalization;
using System.Linq.Expressions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

// Table regression tests. Each test asserts the corrected behaviour.
public sealed class QuasarFullReviewFixTablesTests
{
    private sealed record Row(string Name, string Region, int Count);

    private sealed class LiveRow
    {
        public string Name { get; init; } = string.Empty;

        public int Load { get; set; }
    }

    private readonly record struct StructRow(string? Name);

    private static readonly Row[] Rows = [new("Alpha", "eu", 1), new("Beta", "us", 2), new("Gamma", "eu", 4)];

    private static BunitContext Loose()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    private static void Column<T>(RenderTreeBuilder builder, params (string Name, object? Value)[] parameters)
    {
        builder.OpenComponent<QuasarTableColumn<T>>(0);
        foreach (var (name, value) in parameters)
            builder.AddComponentParameter(1, name, value);
        builder.CloseComponent();
    }

    private static Expression<Func<Row, object?>> NameOf => row => row.Name;

    private static Expression<Func<Row, object?>> CountOf => row => row.Count;

    private static RenderFragment<Row> CellsOf => row => builder =>
    {
        builder.OpenElement(0, "td");
        builder.AddContent(1, row.Name);
        builder.CloseElement();
    };

    private static Task<QuasarTableData<Row>> Page(QuasarTableState state) =>
        Task.FromResult(new QuasarTableData<Row>([.. Rows.Skip((state.Page - 1) * state.PageSize).Take(state.PageSize)], Rows.Length));

    // ---- A heading drawn by a column with only plain parameters ----

    [Fact]
    public async Task AHiddenColumnWithOnlyATitleHidesItsHeading()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarTable<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.ColumnChooser, true)
            .Add(x => x.HeaderContent, (RenderFragment)(b =>
            {
                Column<Row>(b, ("Title", "Name"));
                Column<Row>(b, ("Title", "Region"));
            }))
            .Add(x => x.RowTemplate, row => b =>
            {
                b.OpenComponent<QuasarTableCell>(0);
                b.AddComponentParameter(1, "Label", "Name");
                b.AddComponentParameter(2, "ChildContent", (RenderFragment)(c => c.AddContent(0, row.Name)));
                b.CloseComponent();
                b.OpenComponent<QuasarTableCell>(3);
                b.AddComponentParameter(4, "Label", "Region");
                b.AddComponentParameter(5, "ChildContent", (RenderFragment)(c => c.AddContent(0, row.Region)));
                b.CloseComponent();
            }));

        await cut.InvokeAsync(() => cut.Instance.ToggleColumnAsync("Name", false));

        await cut.WaitForAssertionAsync(() => Assert.True(cut.FindAll("thead th")[0].HasAttribute("hidden"), cut.Find("thead").OuterHtml));
        Assert.All(cut.FindAll("tbody tr"), row => Assert.True(row.QuerySelectorAll("td")[0].HasAttribute("hidden")));
        Assert.False(cut.FindAll("thead th")[1].HasAttribute("hidden"));
    }

    [Fact]
    public async Task ARestoredSortShowsOnAHeadingWithOnlyATitleAndASortKey()
    {
        await using var context = Loose();
        using var read = context.JSInterop.Setup<string?>("quasarUi.readLocal", "quasar-table:fb-sort");
        read.SetResult("{\"sort\":\"name\",\"desc\":true}");
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.LoadData, async (state, _) => await Page(state))
            .Add(x => x.StateKey, "fb-sort")
            .Add(x => x.HeaderContent, (RenderFragment)(b => Column<Row>(b, ("Title", "Name"), ("SortKey", "name"))))
            .Add(x => x.RowTemplate, CellsOf));

        await cut.WaitForAssertionAsync(() => Assert.Equal("descending", cut.Find("thead th").GetAttribute("aria-sort")));
    }

    [Fact]
    public async Task TurningOnShowFiltersAddsTheBoxToAHeadingWithOnlyPlainParameters()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarTable<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.HeaderContent, (RenderFragment)(b => Column<Row>(b, ("Title", "Name"), ("Filterable", true))))
            .Add(x => x.RowTemplate, CellsOf));
        Assert.Empty(cut.FindAll("input.quasar-table-filter"));

        cut.Render(p => p.Add(x => x.ShowFilters, true));

        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("input.quasar-table-filter")));
    }

    // ---- A total with a whole-number format ----

    [Fact]
    public async Task ASumOfAWholeNumberColumnTakesAWholeNumberFormat()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.HeaderContent, (RenderFragment)(b =>
                Column<Row>(b, ("Title", "Count"), ("Property", CountOf), ("Format", "D3"), ("Aggregate", QuasarAggregate.Sum)))));

        await cut.WaitForAssertionAsync(() => Assert.Contains("007", cut.Find("tfoot").TextContent, StringComparison.Ordinal));
        Assert.Contains("001", cut.Find("tbody").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAverageThatAFormatCannotTakeIsShownWithoutItAndTheLogSaysWhy()
    {
        using var capture = new QuasarTraceCapture();
        await using var context = Loose();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.HeaderContent, (RenderFragment)(b =>
                Column<Row>(b, ("Title", "FB-average-count"), ("Property", CountOf), ("Format", "D3"), ("Aggregate", QuasarAggregate.Average)))));

        // (1 + 2 + 4) / 3 with the default average format.
        await cut.WaitForAssertionAsync(() => Assert.Contains(2.33m.ToString(CultureInfo.CurrentCulture), cut.Find("tfoot").TextContent, StringComparison.Ordinal));
        Assert.Contains(capture.Messages, message => message.Contains("FB-average-count", StringComparison.Ordinal) && message.Contains("'D3'", StringComparison.Ordinal));
    }

    // ---- Compare table differences on server pages ----

    [Fact]
    public async Task CompareTableDifferencesFollowTheLoadedPage()
    {
        Row[] page1 = [new("A", "eu", 1), new("B", "eu", 1)];
        Row[] page2 = [new("C", "eu", 1), new("D", "eu", 2)];
        await using var context = Loose();
        using var cut = context.Render<QuasarCompareTable<Row>>(p => p
            .Add(x => x.RowsPerPage, 2)
            .Add(x => x.HighlightDifferences, true)
            .Add(x => x.LoadData, (state, _) => Task.FromResult(new QuasarTableData<Row>(state.Page <= 1 ? page1 : page2, 4)))
            .Add(x => x.HeaderContent, (RenderFragment)(b => Column<Row>(b, ("Title", "Count"), ("Property", CountOf)))));

        await cut.WaitForAssertionAsync(() => Assert.Contains("Name = A", cut.Find("thead").TextContent, StringComparison.Ordinal));
        Assert.Empty(cut.FindAll("tbody tr.is-different"));

        await cut.InvokeAsync(() => cut.Instance.SetPageAsync(2));
        await cut.WaitForAssertionAsync(() => Assert.Contains("Name = D", cut.Find("thead").TextContent, StringComparison.Ordinal));
        Assert.Single(cut.FindAll("tbody tr.is-different"));
    }

    // ---- A failed reload of a server window ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedReloadOfAServerWindowDropsItsOldRowsAndShowsTheRetryButton(bool faultedTask)
    {
        var fail = false;
        var all = Enumerable.Range(0, 200).Select(index => new Row("R" + index.ToString(CultureInfo.InvariantCulture), "eu", index)).ToArray();
        Task<QuasarTableData<Row>> Load(QuasarTableState state, CancellationToken token)
        {
            if (!fail)
                return Task.FromResult(new QuasarTableData<Row>([.. all.Skip((state.Page - 1) * state.PageSize).Take(state.PageSize)], all.Length));

            var failure = new InvalidOperationException("down");
            return faultedTask ? Task.FromException<QuasarTableData<Row>>(failure) : throw failure;
        }

        await using var context = Loose();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.LoadData, (Func<QuasarTableState, CancellationToken, Task<QuasarTableData<Row>>>)Load)
            .Add(x => x.Virtualize, true)
            .Add(x => x.Height, "400px")
            .Add(x => x.HeaderContent, (RenderFragment)(b => Column<Row>(b, ("Property", NameOf)))));
        await cut.WaitForAssertionAsync(() => Assert.Contains("R0", cut.Find("tbody").TextContent, StringComparison.Ordinal));

        fail = true;
        await cut.InvokeAsync(() => cut.Instance.ReloadAsync());

        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("button.quasar-table-retry")));
        Assert.DoesNotContain("R0", cut.Find("tbody").TextContent, StringComparison.Ordinal);
    }

    // ---- Copying a selection that a filter hides ----

    [Fact]
    public async Task CopyingASelectedRowThatAFilterHidesCopiesTheRow()
    {
        await using var context = Loose();
        using var clipboard = context.JSInterop.Setup<bool>("quasarUi.copyText", _ => true);
        clipboard.SetResult(true);
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.RowKey, (Func<Row, string>)(row => row.Name))
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple)
            .Add(x => x.KeepHiddenSelection, true)
            .Add(x => x.ShowFilters, true)
            .Add(x => x.CopyRows, true)
            .Add(x => x.HeaderContent, (RenderFragment)(b => Column<Row>(b, ("Property", NameOf)))));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, cut.FindAll("tbody tr").Count));

        await cut.FindAll("tbody input[type=checkbox]")[1].ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.Find("input.quasar-table-filter").ChangeAsync("alpha");
        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("tbody tr")));
        await cut.FindAll("button").First(button => button.TextContent.Contains("Copy", StringComparison.Ordinal)).ClickAsync();

        var text = (string)context.JSInterop.Invocations.Last(call => call.Identifier == "quasarUi.copyText").Arguments[0]!;
        Assert.Equal("Name\nBeta\n", text);
    }

    // ---- A row moved past the edge of the page ----

    [Fact]
    public async Task AMoveButtonThatTakesARowToTheNextPageFollowsIt()
    {
        var rows = new List<Row> { new("A", "eu", 1), new("B", "eu", 2), new("C", "eu", 3), new("D", "eu", 4) };
        await using var context = Loose();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, rows)
            .Add(x => x.RowsPerPage, 2)
            .Add(x => x.RowReorder, true)
            .Add(x => x.OnRowReorder, EventCallback.Factory.Create<QuasarReorderEventArgs>(this, move => move.Apply(rows)))
            .Add(x => x.HeaderContent, (RenderFragment)(b => Column<Row>(b, ("Property", NameOf)))));
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("tbody tr").Count));

        // B is the last row of page 1; moving it down puts it at position 2, the first row of page 2.
        var id = cut.Instance.RowButtonId(1, "down");
        await cut.Find("#" + id).ClickAsync();

        var target = cut.Instance.RowButtonId(2, "down");
        await cut.WaitForAssertionAsync(() =>
        {
            Assert.NotEmpty(cut.FindAll("#" + target));
            Assert.Contains(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.focus" && Equals(call.Arguments[0], target));
        });
        // The list is now A, C, B, D, so page 2 holds B and D.
        Assert.Equal(["B", "D"], cut.FindAll("tbody tr td:not(.quasar-table-handle)").Select(cell => cell.TextContent.Trim()).ToArray());
        Assert.Contains("Page 2 of 2", cut.Find("[role=status][aria-live=polite]").TextContent, StringComparison.Ordinal);
    }

    // ---- A column's Aggregate changed by the page ----

    [Fact]
    public async Task ATotalTurnedOnByThePageShowsWithoutAnotherRender()
    {
        await using var context = Loose();
        static RenderFragment Header(QuasarAggregate aggregate) => b =>
        {
            Column<Row>(b, ("Property", NameOf));
            Column<Row>(b, ("Title", "Count"), ("Property", CountOf), ("Aggregate", aggregate));
        };

        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.HeaderContent, Header(QuasarAggregate.Count)));
        await cut.WaitForAssertionAsync(() => Assert.Contains("3", cut.Find("tfoot").TextContent, StringComparison.Ordinal));

        cut.Render(p => p.Add(x => x.HeaderContent, Header(QuasarAggregate.Sum)));

        await cut.WaitForAssertionAsync(() => Assert.Contains("7", cut.Find("tfoot").TextContent, StringComparison.Ordinal));
    }

    // ---- Aria-rowindex with a group heading a RowTemplate table does not draw ----

    [Fact]
    public async Task AWindowedRowTemplateTableCountsOnlyTheHeadingRowsItDraws()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.Virtualize, true)
            .Add(x => x.Height, "300px")
            .Add(x => x.HeaderContent, (RenderFragment)(b =>
            {
                b.OpenComponent<QuasarTableColumnGroup>(0);
                b.AddComponentParameter(1, "Title", "Group");
                b.AddComponentParameter(2, "ChildContent", (RenderFragment)(inner => Column<Row>(inner, ("Title", "Name"))));
                b.CloseComponent();
            }))
            .Add(x => x.RowTemplate, CellsOf));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("tbody tr[data-quasar-win-index]")));

        Assert.Single(cut.FindAll("thead tr"));
        Assert.Equal("2", cut.FindAll("tbody tr[data-quasar-win-index]")[0].GetAttribute("aria-rowindex"));
    }

    // ---- A windowed in-memory table does not copy its rows ----

    [Fact]
    public async Task AWindowedInMemoryTableKeepsTheListItWasGiven()
    {
        var rows = Rows.ToList();
        await using var context = Loose();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, rows)
            .Add(x => x.Virtualize, true)
            .Add(x => x.HeaderContent, (RenderFragment)(b => Column<Row>(b, ("Property", NameOf)))));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("tbody tr[data-quasar-win-index]")));

        Assert.Same(rows, cut.Instance._items);
    }

    // ---- QuasarStableRows ----

    private class BaseRow
    {
        public string Id { get; init; } = string.Empty;
    }

    private sealed class DerivedRow : BaseRow
    {
        public int Extra { get; init; }
    }

    private sealed class FieldRow
    {
        public string Id = string.Empty;

        public int Value;
    }

    private sealed class CycleRow
    {
        public string Id { get; init; } = string.Empty;

        public CycleRow? Self { get; set; }
    }

    [Fact]
    public void StableRowsComparesTheMembersOfTheRuntimeTypeAndFields()
    {
        var derived = new QuasarStableRows<BaseRow>(row => row.Id);
        derived.Reuse([new DerivedRow { Id = "a", Extra = 1 }]);
        var changed = new DerivedRow { Id = "a", Extra = 2 };
        Assert.Same(changed, derived.Reuse([changed])[0]);

        var fields = new QuasarStableRows<FieldRow>(row => row.Id);
        fields.Reuse([new FieldRow { Id = "a", Value = 1 }]);
        var changedField = new FieldRow { Id = "a", Value = 2 };
        Assert.Same(changedField, fields.Reuse([changedField])[0]);

        var same = new DerivedRow { Id = "b", Extra = 5 };
        derived.Reuse([same]);
        Assert.Same(same, derived.Reuse([new DerivedRow { Id = "b", Extra = 5 }])[0]);
    }

    [Fact]
    public void StableRowsTakesARowItCannotWriteAsChanged()
    {
        var rows = new QuasarStableRows<CycleRow>(row => row.Id);
        var first = new CycleRow { Id = "a" };
        first.Self = first;
        rows.Reuse([first]);

        var second = new CycleRow { Id = "a" };
        second.Self = second;
        Assert.Same(second, rows.Reuse([second])[0]);
    }

    // ---- A struct row and the edit form ----

    [Fact]
    public async Task AStructRowEqualToTheDefaultIsNotInItsEditForm()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarDataGrid<StructRow>>(p => p
            .Add(x => x.Items, [default, new StructRow("B")])
            .Add(x => x.EditTemplate, _ => b => b.AddMarkupContent(0, "<td>fb-editing</td>"))
            .Add(x => x.HeaderContent, (RenderFragment)(b => Column<StructRow>(b, ("Title", "Name"))))
            .Add(x => x.RowTemplate, row => b =>
            {
                b.OpenElement(0, "td");
                b.AddContent(1, row.Name ?? "(none)");
                b.CloseElement();
            }));

        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("tbody tr").Count));
        Assert.DoesNotContain("fb-editing", cut.Markup, StringComparison.Ordinal);

        // Ending an edit that is not there raises nothing.
        var raised = 0;
        cut.Render(p => p.Add(x => x.EditedItemChanged, EventCallback.Factory.Create<StructRow>(this, _ => raised++)));
        await cut.InvokeAsync(() => cut.Instance.EndEditAsync());
        Assert.Equal(0, raised);
    }

    // ---- Minor: the windowed compare table counts its totals column ----

    [Fact]
    public async Task AWindowedCompareTableCountsItsTotalsColumn()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarCompareTable<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.Virtualize, true)
            .Add(x => x.HeaderContent, (RenderFragment)(b => Column<Row>(b, ("Title", "Count"), ("Property", CountOf), ("Aggregate", QuasarAggregate.Sum)))));

        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("th.quasar-compare-total")));
        Assert.Equal("5", cut.Find("table").GetAttribute("aria-colcount"));
        Assert.Equal("5", cut.Find("th.quasar-compare-total").GetAttribute("aria-colindex"));
    }

    // ---- Minor: HighlightChanges with a RowTemplate says it does nothing ----

    [Fact]
    public async Task HighlightChangesWithARowTemplateWritesWhyNothingIsMarked()
    {
        using var capture = new QuasarTraceCapture();
        await using var context = Loose();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.RowKey, (Func<Row, string>)(row => row.Name))
            .Add(x => x.HighlightChanges, true)
            .Add(x => x.HeaderContent, (RenderFragment)(b => Column<Row>(b, ("Title", "Name"))))
            .Add(x => x.RowTemplate, CellsOf));

        await cut.WaitForAssertionAsync(() => Assert.Equal(3, cut.FindAll("tbody tr").Count));
        Assert.Contains(capture.Messages, message => message.Contains("HighlightChanges marks cells the table draws", StringComparison.Ordinal));
    }

    // ---- Security L1: the pager near int.MaxValue ----

    [Fact]
    public void ThePagerEndsItsPageNumbersAtTheLastPossiblePage()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTablePager>(p => p
            .Add(x => x.TotalItems, int.MaxValue)
            .Add(x => x.PageSize, 1)
            .Add(x => x.Page, int.MaxValue));

        var numbers = cut.FindAll(".quasar-page-button[aria-label^='Page ']").Select(button => button.TextContent.Trim()).ToArray();
        Assert.Equal(["2147483643", "2147483644", "2147483645", "2147483646", "2147483647"], numbers);
        Assert.Contains("2147483647–2147483647 of 2147483647", cut.Find(".quasar-table-pageinfo").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePagerShowsTheRowsOfTheLastPageWithoutOverflow()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTablePager>(p => p
            .Add(x => x.TotalItems, int.MaxValue)
            .Add(x => x.PageSize, 10)
            .Add(x => x.Page, 214748365));

        Assert.Contains("2147483641–2147483647 of 2147483647", cut.Find(".quasar-table-pageinfo").TextContent, StringComparison.Ordinal);
    }

    // ---- Security L3, M1, N2: CSV cells and file names ----

    [Theory]
    [InlineData("a;\"=1+1", "\"a;'\"\"=1+1\"")]
    [InlineData("\"=1+1", "\"'\"\"=1+1\"")]
    [InlineData("a;\"plain", "\"a;\"\"plain\"")]
    public void ACsvPartThatStartsWithAQuoteBeforeAFormulaIsDefused(string value, string expected) =>
        Assert.Equal(expected, QuasarCsv.Cell(value));

    [Theory]
    [InlineData("a\U000E0001b", "a_b.csv")]
    [InlineData("a\U000E0041b", "a_b.csv")]
    [InlineData("a\U0001D173b", "a_b.csv")]
    [InlineData("a\U0001F600b", "a\U0001F600b.csv")]
    public void ACsvFileNameLosesInvisibleCharactersAboveTheBasicPlane(string requested, string expected) =>
        Assert.Equal(expected, QuasarCsv.FileName(requested));

    // Built at run time: a lone half in an attribute argument does not survive compilation as it is.
    [Fact]
    public void ACsvFileNameLosesALoneHalfOfACharacter()
    {
        Assert.Equal("a_b.csv", QuasarCsv.FileName("a" + (char)0xD800 + "b"));
        Assert.Equal("a_b.csv", QuasarCsv.FileName("a" + (char)0xDC00 + "b"));
    }

    [Theory]
    [InlineData("CON.csv", "_CON.csv")]
    [InlineData("COM1", "_COM1.csv")]
    [InlineData("COM\u00B9", "_COM\u00B9.csv")]
    [InlineData("LPT\u00B2", "_LPT\u00B2.csv")]
    [InlineData("CONIN$", "_CONIN$.csv")]
    [InlineData("CONOUT$", "_CONOUT$.csv")]
    public void ACsvFileNamePrefixesEveryWindowsDeviceName(string requested, string expected) =>
        Assert.Equal(expected, QuasarCsv.FileName(requested));

    [Fact]
    public void ACsvFileNameIsNotCutInTheMiddleOfACharacter()
    {
        var name = QuasarCsv.FileName(new string('x', 99) + "\U0001F600tail");

        Assert.Equal(new string('x', 99) + ".csv", name);
        Assert.DoesNotContain(name, char.IsSurrogate);
    }

    [Fact]
    public void ANegativeNumberInTheReadersFormatGetsNoApostrophe()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = QuasarTestCultures.Get("de-DE");
            Assert.Equal("\"-1,5\"", QuasarCsv.Cell("-1,5"));
            Assert.Equal("\"-1.234,50\"", QuasarCsv.Cell("-1.234,50"));
            Assert.Equal("-5%", QuasarCsv.Cell("-5%"));
            Assert.Equal("'-cmd", QuasarCsv.Cell("-cmd"));
            Assert.Equal("'-1+cmd|x", QuasarCsv.Cell("-1+cmd|x"));

            CultureInfo.CurrentCulture = QuasarTestCultures.Get("en-US");
            Assert.Equal("\"-1,234.50\"", QuasarCsv.Cell("-1,234.50"));
            Assert.Equal("'-1+1", QuasarCsv.TsvCell("-1+1"));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    // ---- Security M4: stored filter text after RememberFilters is turned off ----

    [Fact]
    public async Task StoredFilterTextIsClearedWhenRememberFiltersIsOff()
    {
        await using var context = Loose();
        using var read = context.JSInterop.Setup<string?>("quasarUi.readLocal", "quasar-table:fb-private");
        read.SetResult("{\"sort\":\"Name\",\"desc\":true,\"filters\":{\"Name\":\"player-one\"},\"hidden\":[],\"order\":[]}");
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.StateKey, "fb-private")
            .Add(x => x.ShowFilters, true)
            .Add(x => x.HeaderContent, (RenderFragment)(b => Column<Row>(b, ("Property", NameOf)))));

        await cut.WaitForAssertionAsync(() =>
            Assert.Contains(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.writeLocal"));
        var write = context.JSInterop.Invocations.Last(call => call.Identifier == "quasarUi.writeLocal");
        Assert.Equal("quasar-table:fb-private", write.Arguments[0]);
        var json = (string)write.Arguments[1]!;
        Assert.DoesNotContain("player-one", json, StringComparison.Ordinal);
        Assert.Contains("\"filters\":{}", json, StringComparison.Ordinal);
        Assert.Contains("\"sort\":\"Name\"", json, StringComparison.Ordinal);
        Assert.Contains("\"desc\":true", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStoredViewWithoutFilterTextIsNotWrittenBack()
    {
        await using var context = Loose();
        using var read = context.JSInterop.Setup<string?>("quasarUi.readLocal", "quasar-table:fb-clean");
        read.SetResult("{\"sort\":\"Name\",\"desc\":true,\"filters\":{}}");
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.StateKey, "fb-clean")
            .Add(x => x.HeaderContent, (RenderFragment)(b => Column<Row>(b, ("Property", NameOf)))));

        await cut.WaitForAssertionAsync(() => Assert.Equal("Gamma", cut.Find("tbody td").TextContent.Trim()));
        Assert.DoesNotContain(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.writeLocal");
    }

    // ---- Security N5: an in-memory table works its rows out again only when something changed ----

    [Fact]
    public async Task ARenderThatChangesNothingKeepsTheSortedRows()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarTable<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.HeaderContent, (RenderFragment)(b => Column<Row>(b, ("Property", NameOf))))
            .Add(x => x.RowTemplate, CellsOf));
        await cut.Find("thead button.quasar-table-sort").ClickAsync();
        await cut.Find("thead button.quasar-table-sort").ClickAsync();
        Assert.Equal("Gamma", cut.Find("tbody td").TextContent.Trim());
        var before = cut.Instance._items;

        cut.Render(p => p.Add(x => x.Class, "fb-unrelated"));

        Assert.Same(before, cut.Instance._items);
        Assert.Equal("Gamma", cut.Find("tbody td").TextContent.Trim());
    }

    [Fact]
    public async Task ARowChangedInPlaceIsSortedAgainOnTheNextRender()
    {
        var rows = new List<LiveRow> { new() { Name = "A", Load = 1 }, new() { Name = "B", Load = 2 }, new() { Name = "C", Load = 3 } };
        await using var context = Loose();
        using var cut = context.Render<QuasarTable<LiveRow>>(p => p
            .Add(x => x.Items, rows)
            .Add(x => x.HeaderContent, (RenderFragment)(b => Column<LiveRow>(b, ("Title", "Load"), ("SortBy", (Func<LiveRow, object?>)(row => row.Load)))))
            .Add(x => x.RowTemplate, row => b =>
            {
                b.OpenElement(0, "td");
                b.AddContent(1, row.Name);
                b.CloseElement();
            }));
        await cut.Find("thead button.quasar-table-sort").ClickAsync();
        Assert.Equal("A", cut.Find("tbody td").TextContent.Trim());

        rows[2].Load = 0;
        cut.Render(p => p.Add(x => x.Class, "fb-live"));

        Assert.Equal("C", cut.Find("tbody td").TextContent.Trim());
    }

    [Fact]
    public async Task ARowAddedToTheSameListIsShownOnTheNextRender()
    {
        var rows = new List<Row>(Rows);
        await using var context = Loose();
        using var cut = context.Render<QuasarTable<Row>>(p => p
            .Add(x => x.Items, rows)
            .Add(x => x.ShowFilters, true)
            .Add(x => x.HeaderContent, (RenderFragment)(b => Column<Row>(b, ("Property", NameOf))))
            .Add(x => x.RowTemplate, CellsOf));
        await cut.Find("input.quasar-table-filter").ChangeAsync("a");
        Assert.Equal(3, cut.FindAll("tbody tr").Count);

        rows.Add(new Row("Delta", "us", 8));
        cut.Render(p => p.Add(x => x.Class, "fb-added"));

        Assert.Equal(4, cut.FindAll("tbody tr").Count);
    }

    // ---- The flash of a changed cell runs on the app's clock ----

    [Fact]
    public async Task AChangedCellFlashEndsWhenTheAppsClockSaysSo()
    {
        var time = new FakeTimeProvider();
        var rows = new List<LiveRow> { new() { Name = "A", Load = 1 } };
        await using var context = Loose();
        context.Services.AddSingleton<TimeProvider>(time);
        using var cut = context.Render<QuasarDataGrid<LiveRow>>(p => p
            .Add(x => x.Items, rows)
            .Add(x => x.RowKey, (Func<LiveRow, string>)(row => row.Name))
            .Add(x => x.HighlightChanges, true)
            .Add(x => x.HeaderContent, (RenderFragment)(b => Column<LiveRow>(b, ("Title", "Load"), ("CellText", (Func<LiveRow, string?>)(row => row.Load.ToString(CultureInfo.InvariantCulture)))))));
        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("tbody tr")));

        rows[0].Load = 2;
        cut.Render(p => p.Add(x => x.Class, "fb-1"));
        Assert.Single(cut.FindAll("td.quasar-table-changed"));

        time.Advance(TimeSpan.FromMilliseconds(1499));
        cut.Render(p => p.Add(x => x.Class, "fb-2"));
        Assert.Single(cut.FindAll("td.quasar-table-changed"));

        time.Advance(TimeSpan.FromMilliseconds(1));
        cut.Render(p => p.Add(x => x.Class, "fb-3"));
        Assert.Empty(cut.FindAll("td.quasar-table-changed"));
    }
}
