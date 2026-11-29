using System.Linq.Expressions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

// The user's decisions of 2026-11-29 for the table family: 1 (table Label, pager Caption), 2 (QuasarTableState), 4 (QuasarTableHeading
// internal), 13 (grouped default key), 14 (hidden rows are deselected, KeepHiddenSelection), 16 (column and group extras, CellClass,
// CellAttributes).
public sealed class QuasarDecisionTablesTests
{
    private sealed record Row(string Id, string Name, int Load);

    private static Row[] Make(int count) => [.. Enumerable.Range(1, count).Select(i => new Row("r" + i, "Row" + i.ToString("00"), i))];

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
            var map = new Dictionary<string, object>();
            extras(map);
            var seq = 10;
            foreach (var (name, value) in map)
                builder.AddAttribute(seq++, name, value);
        }

        builder.CloseComponent();
    };

    private static BunitContext RenderTable(out IRenderedComponent<QuasarTable<Row>> cut, Row[] rows, Action<ComponentParameterCollectionBuilder<QuasarTable<Row>>>? more = null, RenderFragment? header = null, int rowsPerPage = 2)
    {
        var context = Context();
        cut = context.Render<QuasarTable<Row>>(p =>
        {
            p.Add(x => x.Items, rows).Add(x => x.HeaderContent, header ?? NameColumn()).Add(x => x.RowKey, r => r.Id).Add(x => x.RowsPerPage, rowsPerPage);
            more?.Invoke(p);
        });
        return context;
    }

    // ---- 1: Label and Caption ----

    [Fact]
    public void ALabelNamesTheTableAndThePagerNavigation()
    {
        using var context = RenderTable(out var cut, Make(5), p => p.Add(x => x.Label, "Servers"));

        Assert.Equal("Servers", cut.Find("table").GetAttribute("aria-label"));
        Assert.Equal("Table pagination, Servers", cut.Find("nav.quasar-table-pager").GetAttribute("aria-label"));
    }

    [Fact]
    public void ACaptionNamesThePagerWhenThereIsNoLabelAndALabelWinsOverIt()
    {
        using var context = RenderTable(out var cut, Make(5), p => p.Add(x => x.Caption, "Fleet"));
        Assert.Null(cut.Find("table").GetAttribute("aria-label"));
        Assert.Equal("Table pagination, Fleet", cut.Find("nav.quasar-table-pager").GetAttribute("aria-label"));

        cut.Render(p => p.Add(x => x.Label, "Servers"));
        Assert.Equal("Servers", cut.Find("table").GetAttribute("aria-label"));
        Assert.Equal("Table pagination, Servers", cut.Find("nav.quasar-table-pager").GetAttribute("aria-label"));
    }

    [Fact]
    public void WithNeitherTheTableAndPagerKeepTheirPlainNames()
    {
        using var context = RenderTable(out var cut, Make(5));

        Assert.Null(cut.Find("table").GetAttribute("aria-label"));
        Assert.Equal("Table pagination", cut.Find("nav.quasar-table-pager").GetAttribute("aria-label"));
    }

    [Fact]
    public void ABlankLabelDrawsNothing()
    {
        using var context = RenderTable(out var cut, Make(5), p => p.Add(x => x.Label, "   "));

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

    // ---- 2: QuasarTableState ----

    [Fact]
    public void TheFourValueConstructorIsGone()
    {
        Assert.DoesNotContain(typeof(QuasarTableState).GetConstructors(), c => c.GetParameters().Length == 4);
        Assert.Contains(typeof(QuasarTableState).GetConstructors(), c => c.GetParameters().Length == 6);
    }

    [Fact]
    public void TwoStatesWithTheSameFilterAndSortContentAreEqual()
    {
        var left = new QuasarTableState(1, 10, "a", false, new Dictionary<string, string> { ["x"] = "1", ["y"] = "2" }, [new QuasarSortKey("b", true)]);
        var right = new QuasarTableState(1, 10, "a", false, new Dictionary<string, string> { ["y"] = "2", ["x"] = "1" }, [new QuasarSortKey("b", true)]);

        Assert.Equal(left, right);
        Assert.True(left == right);
        Assert.Equal(left.GetHashCode(), right.GetHashCode());
    }

    [Fact]
    public void StatesThatDifferInAFilterATieBreakerOrAPlainValueAreNotEqual()
    {
        var basis = new QuasarTableState(1, 10, "a", false, new Dictionary<string, string> { ["x"] = "1" }, [new QuasarSortKey("b", true)]);

        Assert.NotEqual(basis, basis with { Filters = new Dictionary<string, string> { ["x"] = "2" } });
        Assert.NotEqual(basis, basis with { Filters = new Dictionary<string, string> { ["z"] = "1" } });
        Assert.NotEqual(basis, basis with { AlsoSortBy = [new QuasarSortKey("b", false)] });
        Assert.NotEqual(basis, basis with { AlsoSortBy = [new QuasarSortKey("c", true)] });
        Assert.NotEqual(basis, basis with { AlsoSortBy = null });
        Assert.NotEqual(basis, basis with { Page = 2 });
        Assert.NotEqual(basis, basis with { SortKey = "A" });
    }

    [Fact]
    public void NoFiltersAndAnEmptyFilterListAreEqual()
    {
        var none = new QuasarTableState(1, 10, null, false, null, null);
        var empty = new QuasarTableState(1, 10, null, false, new Dictionary<string, string>(), []);

        Assert.Equal(none, empty);
        Assert.Equal(none.GetHashCode(), empty.GetHashCode());
    }

    // ---- 4: QuasarTableHeading is internal ----

    [Fact]
    public void TheHeadingHolderIsNotPublic()
    {
        var type = typeof(QuasarTable<>).Assembly.GetType("Quasar.Ui.Components.QuasarTableHeading");

        Assert.NotNull(type);
        Assert.False(type!.IsVisible);
    }

    // ---- 13: a grouped column's default key includes the group title ----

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
    public void TwoTitleOnlyColumnsWithOneTitleInDifferentGroupsSortSeparately()
    {
        using var context = RenderTable(out var cut, Make(3), header: TwoGroupsWithTheSameTitle());

        var buttons = cut.FindAll("thead th button.quasar-table-sort");
        Assert.Equal(2, buttons.Count);
        buttons[0].Click();

        var headings = cut.FindAll("thead tr:last-child th");
        Assert.Equal("ascending", headings[0].GetAttribute("aria-sort"));
        Assert.Equal("none", headings[1].GetAttribute("aria-sort"));
    }

    // ---- 14: rows the table no longer shows are deselected ----

    private static IReadOnlyCollection<Row>? _last;

    private EventCallback<IReadOnlyCollection<Row>> Record() => EventCallback.Factory.Create<IReadOnlyCollection<Row>>(this, rows => _last = rows);

    [Fact]
    public void GoingToAnotherPageDeselectsTheRowsLeftBehind()
    {
        _last = null;
        using var context = RenderTable(out var cut, Make(5), p => p
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple).Add(x => x.SelectedItemsChanged, Record()));

        cut.FindAll("tbody input[type=checkbox]")[0].Change(true);
        Assert.Single(_last!);

        cut.Find("button[aria-label='Page 2']").Click();

        cut.WaitForAssertion(() => Assert.Empty(_last!));
        Assert.Empty(cut.FindAll("tr.is-selected"));
        cut.Find("button[aria-label='Page 1']").Click();
        Assert.Empty(cut.FindAll("tr.is-selected"));
    }

    [Fact]
    public void KeepHiddenSelectionKeepsTheRowsOfOtherPages()
    {
        _last = null;
        using var context = RenderTable(out var cut, Make(5), p => p
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple).Add(x => x.KeepHiddenSelection, true).Add(x => x.SelectedItemsChanged, Record()));

        cut.FindAll("tbody input[type=checkbox]")[0].Change(true);
        cut.Find("button[aria-label='Page 2']").Click();
        cut.FindAll("tbody input[type=checkbox]")[0].Change(true);

        Assert.Equal(2, _last!.Count);
        cut.Find("button[aria-label='Page 1']").Click();
        Assert.Single(cut.FindAll("tr.is-selected"));
    }

    [Fact]
    public void AFilterThatHidesASelectedRowDeselectsItWithoutAWarning()
    {
        _last = null;
        using var context = RenderTable(out var cut, Make(4), rowsPerPage: 10, more: p => p
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple).Add(x => x.ShowFilters, true).Add(x => x.SelectedItemsChanged, Record()));

        cut.FindAll("tbody input[type=checkbox]")[0].Change(true);
        cut.FindAll("tbody input[type=checkbox]")[1].Change(true);
        Assert.Equal(2, _last!.Count);

        cut.Find("input.quasar-table-filter").Change("Row02");

        cut.WaitForAssertion(() => Assert.Equal(["Row02"], _last!.Select(r => r.Name)));
    }

    [Fact]
    public void ARowRemovedFromItemsIsDeselected()
    {
        _last = null;
        var rows = Make(3);
        using var context = RenderTable(out var cut, rows, rowsPerPage: 10, more: p => p
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple).Add(x => x.SelectedItemsChanged, Record()));

        cut.FindAll("tbody input[type=checkbox]")[0].Change(true);
        cut.FindAll("tbody input[type=checkbox]")[1].Change(true);
        cut.Render(p => p.Add(x => x.Items, [rows[1], rows[2]]));

        cut.WaitForAssertion(() => Assert.Equal(["Row02"], _last!.Select(r => r.Name)));
    }

    [Fact]
    public void ARowThatIsStillShownStaysSelectedWhenTheTableRedraws()
    {
        _last = null;
        var rows = Make(3);
        using var context = RenderTable(out var cut, rows, rowsPerPage: 10, more: p => p
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple).Add(x => x.SelectedItemsChanged, Record()));

        cut.FindAll("tbody input[type=checkbox]")[1].Change(true);
        cut.Render(p => p.Add(x => x.Items, [rows[2], rows[1], rows[0]]));

        Assert.Single(cut.FindAll("tr.is-selected"));
        Assert.Single(_last!);
    }

    [Fact]
    public void ASelectedItemsListPassedInIsPrunedToTheRowsShown()
    {
        var rows = Make(5);
        using var context = RenderTable(out var cut, rows, p => p
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple).Add(x => x.SelectedItems, new[] { rows[0], rows[4] }));

        Assert.Single(cut.FindAll("tr.is-selected"));
        cut.Find("button[aria-label='Page 3']").Click();
        Assert.Empty(cut.FindAll("tr.is-selected"));
    }

    [Fact]
    public void ALoadDataTableDeselectsRowsTheNextPageDoesNotHold()
    {
        _last = null;
        var all = Make(6);
        using var context = Context();
        using var cut = context.Render<QuasarTable<Row>>((ComponentParameterCollectionBuilder<QuasarTable<Row>> p) => p
            .Add(x => x.HeaderContent, NameColumn()).Add(x => x.RowKey, r => r.Id).Add(x => x.RowsPerPage, 2)
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple).Add(x => x.SelectedItemsChanged, Record())
            .Add(x => x.LoadData, (state, _) => Task.FromResult(new QuasarTableData<Row>(all.Skip((state.Page - 1) * state.PageSize).Take(state.PageSize).ToList(), all.Length))));

        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("tbody tr").Count));
        cut.FindAll("tbody input[type=checkbox]")[0].Change(true);
        cut.Find("button[aria-label='Page 2']").Click();

        cut.WaitForAssertion(() => Assert.Empty(_last!));
    }

    // ---- 16: extras on columns, groups and cells ----

    [Fact]
    public void ExtraAttributesOfAColumnGoOnItsHeadingAndTheTablesOwnWin()
    {
        using var context = RenderTable(out var cut, Make(2), header: NameColumn(map =>
        {
            map["data-help"] = "name";
            map["class"] = "wide";
            map["scope"] = "row";
        }));

        var heading = cut.Find("thead th");
        Assert.Equal("name", heading.GetAttribute("data-help"));
        Assert.Equal("col", heading.GetAttribute("scope"));
        Assert.Contains("wide", heading.ClassList);
        Assert.Contains("quasar-table-heading", heading.ClassList);
    }

    [Fact]
    public void ExtraAttributesOfAGroupGoOnItsGroupHeading()
    {
        using var context = RenderTable(out var cut, Make(2), header: builder =>
        {
            builder.OpenComponent<QuasarTableColumnGroup>(0);
            builder.AddAttribute(1, "Title", "Info");
            builder.AddAttribute(2, "data-help", "info");
            builder.AddAttribute(3, "class", "grp");
            builder.AddAttribute(4, "scope", "col");
            builder.AddAttribute(5, "ChildContent", NameColumn());
            builder.CloseComponent();
        });

        var heading = cut.Find("tr.quasar-table-groups th");
        Assert.Equal("info", heading.GetAttribute("data-help"));
        Assert.Equal("colgroup", heading.GetAttribute("scope"));
        Assert.Contains("grp", heading.ClassList);
        Assert.Contains("quasar-table-groupheading", heading.ClassList);
    }

    [Fact]
    public void CellClassAndCellAttributesStyleTheBodyCellsOfAColumnByRow()
    {
        using var context = RenderTable(out var cut, Make(3), header: builder =>
        {
            builder.OpenComponent<QuasarTableColumn<Row>>(0);
            builder.AddAttribute(1, "Property", (Expression<Func<Row, object?>>)(r => r.Name));
            builder.AddAttribute(2, "CellClass", (Func<Row, string?>)(r => r.Load == 2 ? "late" : null));
            builder.AddAttribute(3, "CellAttributes", (Func<Row, IReadOnlyDictionary<string, object>?>)(r => new Dictionary<string, object>
            {
                ["data-id"] = r.Id,
                ["data-label"] = "forged",
                ["onclick"] = "alert(1)",
                ["style"] = "color:red",
            }));
            builder.CloseComponent();
        }, rowsPerPage: 10);

        var cells = cut.FindAll("tbody td");
        Assert.Equal(3, cells.Count);
        Assert.Contains("late", cells[1].ClassList);
        Assert.DoesNotContain("late", cells[0].ClassList);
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
                builder.AddAttribute(3, "CellAttributes", (Func<Row, IReadOnlyDictionary<string, object>?>)(r => new Dictionary<string, object> { ["data-id"] = r.Id }));
                builder.CloseComponent();
            })));

        var cells = cut.FindAll("tbody td");
        Assert.Contains("c-r1", cells[0].ClassList);
        Assert.Equal("r2", cells[1].GetAttribute("data-id"));
    }
}
