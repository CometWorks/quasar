using System.Globalization;
using System.Linq.Expressions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

// Tests of the table family: the table Label and pager Caption, QuasarTableState, the internal QuasarTableHeading, the
// default key of a grouped column, deselecting hidden rows (KeepHiddenSelection), and extras on columns, groups and cells.
public sealed class QuasarDecisionTablesTests
{
    private sealed record Row(string Id, string Name, int Load);

    private static Row[] Make(int count) => [.. Enumerable.Range(1, count).Select(i => new Row("r" + i.ToString(CultureInfo.InvariantCulture), "Row" + i.ToString("00", CultureInfo.InvariantCulture), i))];

    private static BunitContext Context()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    private static RenderFragment NameColumn(Action<Dictionary<string, object>>? extras = null) => builder =>
    {
        builder.OpenComponent<QuasarTableColumn<Row>>(0);
        builder.AddAttribute(1, "Property", (Expression<Func<Row, object?>>)(r => r.Name));
        builder.AddAttribute(2, "Filterable", true);
        if (extras is not null)
        {
            var map = new Dictionary<string, object>(StringComparer.Ordinal);
            extras(map);
            builder.AddMultipleAttributes(10, map);
        }

        builder.CloseComponent();
    };

    private sealed class TableHarness : IDisposable
    {
        private readonly BunitContext _context = Context();

        public TableHarness(Row[] rows, Action<ComponentParameterCollectionBuilder<QuasarTable<Row>>>? more, RenderFragment? header, int rowsPerPage)
        {
            Cut = _context.Render<QuasarTable<Row>>(p =>
            {
                p.Add(x => x.Items, rows).Add(x => x.HeaderContent, header ?? NameColumn()).Add(x => x.RowKey, r => r.Id).Add(x => x.RowsPerPage, rowsPerPage);
                more?.Invoke(p);
            });
        }

        public IRenderedComponent<QuasarTable<Row>> Cut { get; }

        public void Dispose()
        {
            Cut.Dispose();
            _context.Dispose();
        }
    }

    private static TableHarness RenderTable(Row[] rows, Action<ComponentParameterCollectionBuilder<QuasarTable<Row>>>? more = null, RenderFragment? header = null, int rowsPerPage = 2)
        => new(rows, more, header, rowsPerPage);

    // ---- Label and Caption ----

    [Fact]
    public void ALabelNamesTheTableAndThePagerNavigation()
    {
        using var table = RenderTable(Make(5), p => p.Add(x => x.Label, "Servers"));
        var cut = table.Cut;

        Assert.Equal("Servers", cut.Find("table").GetAttribute("aria-label"));
        Assert.Equal("Table pagination, Servers", cut.Find("nav.quasar-table-pager").GetAttribute("aria-label"));
    }

    [Fact]
    public void ACaptionNamesThePagerWhenThereIsNoLabelAndALabelWinsOverIt()
    {
        using var table = RenderTable(Make(5), p => p.Add(x => x.Caption, "Fleet"));
        var cut = table.Cut;
        Assert.Null(cut.Find("table").GetAttribute("aria-label"));
        Assert.Equal("Table pagination, Fleet", cut.Find("nav.quasar-table-pager").GetAttribute("aria-label"));

        cut.Render(p => p.Add(x => x.Label, "Servers"));
        Assert.Equal("Servers", cut.Find("table").GetAttribute("aria-label"));
        Assert.Equal("Table pagination, Servers", cut.Find("nav.quasar-table-pager").GetAttribute("aria-label"));
    }

    [Fact]
    public void WithNeitherTheTableAndPagerKeepTheirPlainNames()
    {
        using var table = RenderTable(Make(5));
        var cut = table.Cut;

        Assert.Null(cut.Find("table").GetAttribute("aria-label"));
        Assert.Equal("Table pagination", cut.Find("nav.quasar-table-pager").GetAttribute("aria-label"));
    }

    [Fact]
    public void ABlankLabelDrawsNothing()
    {
        using var table = RenderTable(Make(5), p => p.Add(x => x.Label, "   "));
        var cut = table.Cut;

        Assert.Null(cut.Find("table").GetAttribute("aria-label"));
        Assert.Equal("Table pagination", cut.Find("nav.quasar-table-pager").GetAttribute("aria-label"));
    }

    [Fact]
    public void ALabelNamesTheCellNavigationWrapperToo()
    {
        using var context = Context();
        using var gridCut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Make(3)).Add(x => x.HeaderContent, NameColumn()).Add(x => x.CellNavigation, true).Add(x => x.Label, "Servers"));

        var wrapper = gridCut.Find("div.quasar-table-wrap");
        Assert.Equal("group", wrapper.GetAttribute("role"));
        Assert.Equal("Servers", wrapper.GetAttribute("aria-label"));
    }

    [Fact]
    public void ACompareTableTakesALabelToo()
    {
        using var context = Context();
        using var cut = context.Render<QuasarCompareTable<Row>>(p => p
            .Add(x => x.Items, Make(4)).Add(x => x.HeaderContent, NameColumn()).Add(x => x.RowsPerPage, 2).Add(x => x.Label, "Compare"));

        Assert.Equal("Compare", cut.Find("table").GetAttribute("aria-label"));
        Assert.Equal("Table pagination, Compare", cut.Find("nav.quasar-table-pager").GetAttribute("aria-label"));
    }

    [Fact]
    public void APagerTakesACaptionOfItsOwn()
    {
        using var context = Context();
        using var cut = context.Render<QuasarTablePager>(p => p.Add(x => x.TotalItems, 30).Add(x => x.Caption, " Logs "));

        Assert.Equal("Table pagination, Logs", cut.Find("nav").GetAttribute("aria-label"));
    }

    // ---- QuasarTableState ----

    [Fact]
    public void TheFourValueConstructorIsGone()
    {
        Assert.DoesNotContain(typeof(QuasarTableState).GetConstructors(), c => c.GetParameters().Length == 4);
        Assert.Contains(typeof(QuasarTableState).GetConstructors(), c => c.GetParameters().Length == 6);
    }

    [Fact]
    public void TwoStatesWithTheSameFilterAndSortContentAreEqual()
    {
        var left = new QuasarTableState(1, 10, "a", false, new Dictionary<string, string>(StringComparer.Ordinal) { ["x"] = "1", ["y"] = "2" }, [new QuasarSortKey("b", true)]);
        var right = new QuasarTableState(1, 10, "a", false, new Dictionary<string, string>(StringComparer.Ordinal) { ["y"] = "2", ["x"] = "1" }, [new QuasarSortKey("b", true)]);

        Assert.Equal(left, right);
        Assert.True(left == right);
        Assert.Equal(left.GetHashCode(), right.GetHashCode());
    }

    [Fact]
    public void StatesThatDifferInAFilterATieBreakerOrAPlainValueAreNotEqual()
    {
        var basis = new QuasarTableState(1, 10, "a", false, new Dictionary<string, string>(StringComparer.Ordinal) { ["x"] = "1" }, [new QuasarSortKey("b", true)]);

        Assert.NotEqual(basis, basis with { Filters = new Dictionary<string, string>(StringComparer.Ordinal) { ["x"] = "2" } });
        Assert.NotEqual(basis, basis with { Filters = new Dictionary<string, string>(StringComparer.Ordinal) { ["z"] = "1" } });
        Assert.NotEqual(basis, basis with { AlsoSortBy = [new QuasarSortKey("b", false)] });
        Assert.NotEqual(basis, basis with { AlsoSortBy = [new QuasarSortKey("c", true)] });
        Assert.NotEqual(basis, basis with { AlsoSortBy = null });
        Assert.NotEqual(basis, basis with { Page = 2 });
        Assert.NotEqual(basis, basis with { SortKey = "A" });
    }

    [Fact]
    public void FilterKeysCompareOrdinalEvenWhenADictionaryIgnoresCase()
    {
        var ignoringCase = new QuasarTableState(1, 10, "a", false, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["x"] = "1" }, null);
        var ordinal = new QuasarTableState(1, 10, "a", false, new Dictionary<string, string>(StringComparer.Ordinal) { ["X"] = "1" }, null);

        Assert.NotEqual(ignoringCase, ordinal);
        Assert.NotEqual(ignoringCase.GetHashCode(), ordinal.GetHashCode());
    }

    [Fact]
    public void NoFiltersAndAnEmptyFilterListAreEqual()
    {
        var none = new QuasarTableState(1, 10, null, false, null, null);
        var empty = new QuasarTableState(1, 10, null, false, new Dictionary<string, string>(StringComparer.Ordinal), []);

        Assert.Equal(none, empty);
        Assert.Equal(none.GetHashCode(), empty.GetHashCode());
    }

    // ---- QuasarTableHeading is internal ----

    [Fact]
    public void TheHeadingHolderIsNotPublic()
    {
        var type = typeof(QuasarTable<>).Assembly.GetType("Quasar.Ui.Components.QuasarTableHeading");

        Assert.NotNull(type);
        Assert.False(type!.IsVisible);
    }

    // ---- A grouped column's default key includes the group title ----

    private static RenderFragment TwoGroupsWithTheSameTitle() => builder =>
    {
        foreach (var group in new[] { "CPU", "RAM" })
        {
            builder.OpenComponent<QuasarTableColumnGroup>(0);
            builder.AddAttribute(1, "Title", group);
            builder.AddAttribute(2, "ChildContent", (RenderFragment)(inner =>
            {
                inner.OpenComponent<QuasarTableColumn<Row>>(0);
                inner.AddAttribute(1, "Title", "Max");
                inner.AddAttribute(2, "SortBy", (Func<Row, object?>)(r => r.Load));
                inner.CloseComponent();
            }));
            builder.CloseComponent();
        }
    };

    [Fact]
    public async Task TwoTitleOnlyColumnsWithOneTitleInDifferentGroupsSortSeparately()
    {
        using var table = RenderTable(Make(3), header: TwoGroupsWithTheSameTitle());
        var cut = table.Cut;

        var buttons = cut.FindAll("thead th button.quasar-table-sort");
        Assert.Equal(2, buttons.Count);
        await buttons[0].ClickAsync();

        var headings = cut.FindAll("thead tr:last-child th");
        Assert.Equal("ascending", headings[0].GetAttribute("aria-sort"));
        Assert.Equal("none", headings[1].GetAttribute("aria-sort"));
    }

    // ---- Rows the table no longer shows are deselected ----

    private EventCallback<IReadOnlyCollection<Row>> Record(Action<IReadOnlyCollection<Row>> set) =>
        EventCallback.Factory.Create<IReadOnlyCollection<Row>>(this, set);

    [Fact]
    public async Task GoingToAnotherPageDeselectsTheRowsLeftBehind()
    {
        IReadOnlyCollection<Row>? last = null;
        using var table = RenderTable(Make(5), p => p
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple).Add(x => x.SelectedItemsChanged, Record(rows => last = rows)));
        var cut = table.Cut;

        await cut.FindAll("tbody input[type=checkbox]")[0].ChangeAsync(new ChangeEventArgs { Value = true });
        Assert.Single(last!);

        await cut.Find("button[aria-label='Page 2']").ClickAsync();

        await cut.WaitForAssertionAsync(() => Assert.Empty(last!));
        Assert.Empty(cut.FindAll("tr.is-selected"));
        await cut.Find("button[aria-label='Page 1']").ClickAsync();
        Assert.Empty(cut.FindAll("tr.is-selected"));
    }

    [Fact]
    public async Task KeepHiddenSelectionKeepsTheRowsOfOtherPages()
    {
        IReadOnlyCollection<Row>? last = null;
        using var table = RenderTable(Make(5), p => p
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple).Add(x => x.KeepHiddenSelection, true).Add(x => x.SelectedItemsChanged, Record(rows => last = rows)));
        var cut = table.Cut;

        await cut.FindAll("tbody input[type=checkbox]")[0].ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.Find("button[aria-label='Page 2']").ClickAsync();
        await cut.FindAll("tbody input[type=checkbox]")[0].ChangeAsync(new ChangeEventArgs { Value = true });

        Assert.Equal(2, last!.Count);
        await cut.Find("button[aria-label='Page 1']").ClickAsync();
        Assert.Single(cut.FindAll("tr.is-selected"));
    }

    [Fact]
    public async Task TurningTheColumnChooserOffBringsHiddenColumnsBack()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Make(3))
            .Add(x => x.ColumnChooser, true)
            .Add(x => x.HeaderContent, NameColumn()));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("thead th")));

        await cut.InvokeAsync(() => cut.Instance.ToggleColumnAsync("Name", false));
        Assert.All(cut.FindAll("thead th"), heading => Assert.True(heading.HasAttribute("hidden")));

        cut.Render(p => p.Add(x => x.ColumnChooser, false));
        await cut.WaitForAssertionAsync(() => Assert.All(cut.FindAll("thead th"), heading => Assert.False(heading.HasAttribute("hidden"))));
    }

    [Fact]
    public async Task ASelectedRowNotOnTheLoadedServerPageIsDeselectedWithoutANewLoad()
    {
        IReadOnlyCollection<Row>? last = null;
        var rows = Make(2);
        await using var context = Context();
        using var cut = context.Render<QuasarTable<Row>>(p => p
            .Add(x => x.HeaderContent, NameColumn())
            .Add(x => x.RowKey, r => r.Id)
            .Add(x => x.LoadData, (_, _) => Task.FromResult(new QuasarTableData<Row>(rows, rows.Length)))
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple)
            .Add(x => x.SelectedItemsChanged, Record(selected => last = selected)));

        cut.Render(p => p.Add(x => x.SelectedItems, new[] { new Row("r99", "Outside", 99) }));

        await cut.WaitForAssertionAsync(() => Assert.Empty(last!));
        Assert.Empty(cut.FindAll("tr.is-selected"));
    }

    [Fact]
    public async Task AFilterThatHidesASelectedRowDeselectsItWithoutAWarning()
    {
        using var capture = new QuasarTraceCapture();
        IReadOnlyCollection<Row>? last = null;
        using var table = RenderTable(Make(4), more: p => p
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple).Add(x => x.ShowFilters, true).Add(x => x.SelectedItemsChanged, Record(rows => last = rows)), rowsPerPage: 10);
        var cut = table.Cut;

        await cut.FindAll("tbody input[type=checkbox]")[0].ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.FindAll("tbody input[type=checkbox]")[1].ChangeAsync(new ChangeEventArgs { Value = true });
        Assert.Equal(2, last!.Count);

        await cut.Find("input.quasar-table-filter").ChangeAsync(new ChangeEventArgs { Value = "Row02" });

        await cut.WaitForAssertionAsync(() => Assert.Equal("Row02", Assert.Single(last!).Name));
        Assert.Empty(capture.Messages);
    }

    [Fact]
    public async Task ARowRemovedFromItemsIsDeselected()
    {
        IReadOnlyCollection<Row>? last = null;
        var rows = Make(3);
        using var table = RenderTable(rows, more: p => p
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple).Add(x => x.SelectedItemsChanged, Record(rows => last = rows)), rowsPerPage: 10);
        var cut = table.Cut;

        await cut.FindAll("tbody input[type=checkbox]")[0].ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.FindAll("tbody input[type=checkbox]")[1].ChangeAsync(new ChangeEventArgs { Value = true });
        cut.Render(p => p.Add(x => x.Items, [rows[1], rows[2]]));

        await cut.WaitForAssertionAsync(() => Assert.Equal("Row02", Assert.Single(last!).Name));
    }

    [Fact]
    public async Task ARowThatIsStillShownStaysSelectedWhenTheTableRedraws()
    {
        IReadOnlyCollection<Row>? last = null;
        var rows = Make(3);
        using var table = RenderTable(rows, more: p => p
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple).Add(x => x.SelectedItemsChanged, Record(rows => last = rows)), rowsPerPage: 10);
        var cut = table.Cut;

        await cut.FindAll("tbody input[type=checkbox]")[1].ChangeAsync(new ChangeEventArgs { Value = true });
        cut.Render(p => p.Add(x => x.Items, [rows[2], rows[1], rows[0]]));

        Assert.Single(cut.FindAll("tr.is-selected"));
    }

    [Fact]
    public async Task ASelectedItemsListPassedInIsPrunedToTheRowsShown()
    {
        var rows = Make(5);
        using var table = RenderTable(rows, p => p
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple).Add(x => x.SelectedItems, new[] { rows[0], rows[4] }));
        var cut = table.Cut;

        Assert.Single(cut.FindAll("tr.is-selected"));
        await cut.Find("button[aria-label='Page 3']").ClickAsync();
        Assert.Empty(cut.FindAll("tr.is-selected"));
    }

    [Fact]
    public async Task ALoadDataTableDeselectsRowsTheNextPageDoesNotHold()
    {
        IReadOnlyCollection<Row>? last = null;
        var all = Make(6);
        await using var context = Context();
        using var cut = context.Render<QuasarTable<Row>>((ComponentParameterCollectionBuilder<QuasarTable<Row>> p) => p
            .Add(x => x.HeaderContent, NameColumn()).Add(x => x.RowKey, r => r.Id).Add(x => x.RowsPerPage, 2)
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple).Add(x => x.SelectedItemsChanged, Record(rows => last = rows))
            .Add(x => x.LoadData, (state, _) => Task.FromResult(new QuasarTableData<Row>(all.Skip((state.Page - 1) * state.PageSize).Take(state.PageSize).ToList(), all.Length))));

        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("tbody tr").Count));
        await cut.FindAll("tbody input[type=checkbox]")[0].ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.Find("button[aria-label='Page 2']").ClickAsync();

        await cut.WaitForAssertionAsync(() => Assert.Empty(last!));
    }

    // ---- Extras on columns, groups and cells ----

    [Fact]
    public void ExtraAttributesOfAColumnGoOnItsHeadingAndTheTablesOwnWin()
    {
        using var table = RenderTable(Make(2), header: NameColumn(map =>
        {
            map["data-help"] = "name";
            map["class"] = "wide";
            map["scope"] = "row";
        }));
        var cut = table.Cut;

        var heading = cut.Find("thead th");
        Assert.Equal("name", heading.GetAttribute("data-help"));
        Assert.Equal("col", heading.GetAttribute("scope"));
        Assert.Contains("wide", heading.ClassList, StringComparer.Ordinal);
        Assert.Contains("quasar-table-heading", heading.ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void ExtraAttributesOfAGroupGoOnItsGroupHeading()
    {
        using var table = RenderTable(Make(2), header: builder =>
        {
            builder.OpenComponent<QuasarTableColumnGroup>(0);
            builder.AddAttribute(1, "Title", "Info");
            builder.AddAttribute(2, "data-help", "info");
            builder.AddAttribute(3, "class", "grp");
            builder.AddAttribute(4, "scope", "col");
            builder.AddAttribute(5, "ChildContent", NameColumn());
            builder.CloseComponent();
        });
        var cut = table.Cut;

        var heading = cut.Find("tr.quasar-table-groups th");
        Assert.Equal("info", heading.GetAttribute("data-help"));
        Assert.Equal("colgroup", heading.GetAttribute("scope"));
        Assert.Contains("grp", heading.ClassList, StringComparer.Ordinal);
        Assert.Contains("quasar-table-groupheading", heading.ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void CellClassAndCellAttributesStyleTheBodyCellsOfAColumnByRow()
    {
        using var table = RenderTable(Make(3), header: builder =>
        {
            builder.OpenComponent<QuasarTableColumn<Row>>(0);
            builder.AddAttribute(1, "Property", (Expression<Func<Row, object?>>)(r => r.Name));
            builder.AddAttribute(2, "CellClass", (Func<Row, string?>)(r => r.Load == 2 ? "late" : null));
            builder.AddAttribute(3, "CellAttributes", (Func<Row, IReadOnlyDictionary<string, object>?>)(r => new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["data-id"] = r.Id,
                ["data-label"] = "forged",
                ["onclick"] = "alert(1)",
                ["style"] = "color:red",
            }));
            builder.CloseComponent();
        }, rowsPerPage: 10);
        var cut = table.Cut;

        var cells = cut.FindAll("tbody td");
        Assert.Equal(3, cells.Count);
        Assert.Contains("late", cells[1].ClassList, StringComparer.Ordinal);
        Assert.DoesNotContain("late", cells[0].ClassList, StringComparer.Ordinal);
        Assert.Equal("r1", cells[0].GetAttribute("data-id"));
        Assert.Equal("Name", cells[0].GetAttribute("data-label"));
        Assert.Null(cells[0].GetAttribute("onclick"));
        Assert.Null(cells[0].GetAttribute("style"));
    }

    [Fact]
    public void CellClassAndCellAttributesWorkInACompareTable()
    {
        using var context = Context();
        using var cut = context.Render<QuasarCompareTable<Row>>(p => p
            .Add(x => x.Items, Make(2)).Add(x => x.HeaderContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<QuasarTableColumn<Row>>(0);
                builder.AddAttribute(1, "Property", (Expression<Func<Row, object?>>)(r => r.Name));
                builder.AddAttribute(2, "CellClass", (Func<Row, string?>)(r => "c-" + r.Id));
                builder.AddAttribute(3, "CellAttributes", (Func<Row, IReadOnlyDictionary<string, object>?>)(r => new Dictionary<string, object>(StringComparer.Ordinal) { ["data-id"] = r.Id }));
                builder.CloseComponent();
            })));

        var cells = cut.FindAll("tbody td");
        Assert.Contains("c-r1", cells[0].ClassList, StringComparer.Ordinal);
        Assert.Equal("r2", cells[1].GetAttribute("data-id"));
    }
}
