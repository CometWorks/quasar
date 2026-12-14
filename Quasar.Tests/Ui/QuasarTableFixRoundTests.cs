using System.Linq.Expressions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

// Regression tests for the A4 rebase review findings: the Firefox drag marker, the shown-text filter, the priority filter,
// the null row, the whole sort chain and the group-qualified labels.
public sealed class QuasarTableFixRoundTests
{
    private sealed record Row(string Name, string State, int Load);

    private static readonly Row[] Rows =
    [
        new("Alpha", "up", 30),
        new("Bravo", "down", 10),
    ];

    private static BunitContext Context()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    private static RenderFragment Columns => builder =>
    {
        builder.OpenComponent<QuasarTableColumn<Row>>(0);
        builder.AddAttribute(1, "Title", "Name");
        builder.AddAttribute(2, "Property", (Expression<Func<Row, object?>>)(row => row.Name));
        builder.CloseComponent();

        builder.OpenComponent<QuasarTableColumn<Row>>(3);
        builder.AddAttribute(4, "Title", "State");
        builder.AddAttribute(5, "Property", (Expression<Func<Row, object?>>)(row => row.State));
        builder.AddAttribute(6, "CellText", (Func<Row, string?>)(row => row.State == "up" ? "Ready" : "Down"));
        builder.CloseComponent();

        builder.OpenComponent<QuasarTableColumn<Row>>(7);
        builder.AddAttribute(8, "Title", "Load");
        builder.AddAttribute(9, "Property", (Expression<Func<Row, object?>>)(row => row.Load));
        builder.CloseComponent();
    };

    private static RenderFragment PropertyColumns => builder =>
    {
        builder.OpenComponent<QuasarTableColumn<Row>>(0);
        builder.AddAttribute(1, "Title", "Name");
        builder.AddAttribute(2, "Property", (Expression<Func<Row, object?>>)(row => row.Name));
        builder.CloseComponent();

        builder.OpenComponent<QuasarTableColumn<Row>>(3);
        builder.AddAttribute(4, "Title", "Load");
        builder.AddAttribute(5, "Property", (Expression<Func<Row, object?>>)(row => row.Load));
        builder.CloseComponent();
    };

    private static RenderFragment PriorityColumns => builder =>
    {
        builder.OpenComponent<QuasarTableColumn<Row>>(0);
        builder.AddAttribute(1, "Title", "Name");
        builder.AddAttribute(2, "Property", (Expression<Func<Row, object?>>)(row => row.Name));
        builder.AddAttribute(3, "Priority", 2);
        builder.CloseComponent();
    };

    private static RenderFragment SortColumns => builder =>
    {
        builder.OpenComponent<QuasarTableColumn<Row>>(0);
        builder.AddAttribute(1, "Title", "Name");
        builder.AddAttribute(2, "SortBy", (Func<Row, object?>)(row => row.Name));
        builder.CloseComponent();

        builder.OpenComponent<QuasarTableColumn<Row>>(3);
        builder.AddAttribute(4, "Title", "Load");
        builder.AddAttribute(5, "SortBy", (Func<Row, object?>)(row => row.Load));
        builder.CloseComponent();
    };

    private static RenderFragment GroupedColumns => builder =>
    {
        builder.OpenComponent<QuasarTableColumnGroup>(0);
        builder.AddAttribute(1, "Title", "CPU");
        builder.AddAttribute(2, "ChildContent", (RenderFragment)(inner =>
        {
            inner.OpenComponent<QuasarTableColumn<Row>>(0);
            inner.AddAttribute(1, "Title", "Load");
            inner.AddAttribute(2, "Property", (Expression<Func<Row, object?>>)(row => row.Load));
            inner.AddAttribute(3, "FilterLabel", "Find {0}");
            inner.AddAttribute(4, "ResizeLabel", "Widen {0} column");
            inner.CloseComponent();
        }));
        builder.CloseComponent();
    };

    private static RenderFragment GroupedPriorityColumns => builder =>
    {
        builder.OpenComponent<QuasarTableColumnGroup>(0);
        builder.AddAttribute(1, "Title", "Servers");
        builder.AddAttribute(2, "id", "servers-group");
        builder.AddAttribute(3, "ChildContent", (RenderFragment)(inner =>
        {
            inner.OpenComponent<QuasarTableColumn<Row>>(0);
            inner.AddAttribute(1, "Title", "Name");
            inner.AddAttribute(2, "Property", (Expression<Func<Row, object?>>)(row => row.Name));
            inner.AddAttribute(3, "Priority", 2);
            inner.CloseComponent();

            inner.OpenComponent<QuasarTableColumn<Row>>(4);
            inner.AddAttribute(5, "Title", "State");
            inner.AddAttribute(6, "Property", (Expression<Func<Row, object?>>)(row => row.State));
            inner.AddAttribute(7, "Priority", 3);
            inner.CloseComponent();
        }));
        builder.CloseComponent();
    };

    private static RenderFragment PriorityOneGroupedColumns => builder =>
    {
        builder.OpenComponent<QuasarTableColumnGroup>(0);
        builder.AddAttribute(1, "Title", "Servers");
        builder.AddAttribute(2, "ChildContent", (RenderFragment)(inner =>
        {
            inner.OpenComponent<QuasarTableColumn<Row>>(0);
            inner.AddAttribute(1, "Title", "Name");
            inner.AddAttribute(2, "Property", (Expression<Func<Row, object?>>)(row => row.Name));
            inner.CloseComponent();

            inner.OpenComponent<QuasarTableColumn<Row>>(4);
            inner.AddAttribute(5, "Title", "State");
            inner.AddAttribute(6, "Property", (Expression<Func<Row, object?>>)(row => row.State));
            inner.CloseComponent();
        }));
        builder.CloseComponent();
    };

    private static RenderFragment PriorityOneAndTwoGroupedColumns => builder =>
    {
        builder.OpenComponent<QuasarTableColumnGroup>(0);
        builder.AddAttribute(1, "Title", "Servers");
        builder.AddAttribute(2, "ChildContent", (RenderFragment)(inner =>
        {
            inner.OpenComponent<QuasarTableColumn<Row>>(0);
            inner.AddAttribute(1, "Title", "Name");
            inner.AddAttribute(2, "Property", (Expression<Func<Row, object?>>)(row => row.Name));
            inner.CloseComponent();

            inner.OpenComponent<QuasarTableColumn<Row>>(4);
            inner.AddAttribute(5, "Title", "State");
            inner.AddAttribute(6, "Property", (Expression<Func<Row, object?>>)(row => row.State));
            inner.AddAttribute(7, "Priority", 2);
            inner.CloseComponent();
        }));
        builder.CloseComponent();
    };

    private static RenderFragment MixedGroupedColumns => builder =>
    {
        builder.OpenComponent<QuasarTableColumnGroup>(0);
        builder.AddAttribute(1, "Title", "Servers");
        builder.AddAttribute(2, "ChildContent", (RenderFragment)(inner =>
        {
            inner.OpenComponent<QuasarTableColumn<Row>>(0);
            inner.AddAttribute(1, "Title", "Name");
            inner.AddAttribute(2, "Property", (Expression<Func<Row, object?>>)(row => row.Name));
            inner.CloseComponent();
        }));
        builder.CloseComponent();

        builder.OpenComponent<QuasarTableColumn<Row>>(10);
        builder.AddAttribute(11, "Title", "State");
        builder.AddAttribute(12, "Property", (Expression<Func<Row, object?>>)(row => row.State));
        builder.AddAttribute(13, "Priority", 3);
        builder.CloseComponent();
    };

    private static EventCallback<QuasarReorderEventArgs> Reorder => EventCallback.Factory.Create<QuasarReorderEventArgs>(new object(), _ => { });

    [Fact]
    public async Task DragGripsCarryTheFirefoxDragMarker()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.RowKey, (Func<Row, string>)(row => row.Name))
            .Add(x => x.HeaderContent, Columns)
            .Add(x => x.RowReorder, true)
            .Add(x => x.OnRowReorder, Reorder));

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Equal(3, cut.FindAll("thead .quasar-table-grip[data-quasar-drag]").Count);
            Assert.Equal(2, cut.FindAll("tbody .quasar-table-grip[data-quasar-drag]").Count);
        });

        using var compare = context.Render<QuasarCompareTable<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.RowKey, (Func<Row, string>)(row => row.Name))
            .Add(x => x.RowLabel, (Func<Row, string>)(row => row.Name))
            .Add(x => x.HeaderContent, Columns)
            .Add(x => x.RowReorder, true)
            .Add(x => x.OnRowReorder, Reorder));

        await compare.WaitForAssertionAsync(() =>
            Assert.Equal(2, compare.FindAll("thead .quasar-table-grip[data-quasar-drag]").Count));
    }

    [Fact]
    public async Task APropertyColumnWithCellTextFiltersByTheShownText()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.ShowFilters, true)
            .Add(x => x.HeaderContent, Columns));

        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("tbody tr").Count));

        var filter = cut.FindAll("input.quasar-table-filter")
            .First(input => input.GetAttribute("aria-label") == "Filter State");
        await filter.ChangeAsync(new ChangeEventArgs { Value = "Ready" });

        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("tbody tr")));
        Assert.Contains("Alpha", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnActiveFilterKeepsAPriorityColumnVisible()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.ShowFilters, true)
            .Add(x => x.HeaderContent, PriorityColumns));

        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("input.quasar-table-filter")));
        await cut.Find("input.quasar-table-filter").ChangeAsync(new ChangeEventArgs { Value = "Alpha" });

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.NotEmpty(cut.FindAll("th.quasar-table-filtered"));
            Assert.NotEmpty(cut.FindAll("td.quasar-table-filtered"));
        });
    }

    [Fact]
    public async Task ANullRowWithAPropertyColumnDrawsAnEmptyCell()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, new Row[] { null!, Rows[0] })
            .Add(x => x.HeaderContent, PropertyColumns));

        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("tbody tr").Count));
        Assert.Contains("Alpha", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheWholeSortChainIsAnnounced()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.HeaderContent, SortColumns));

        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("thead button.quasar-table-sort").Count));
        await cut.FindAll("thead button.quasar-table-sort")[0].ClickAsync();
        await cut.FindAll("thead button.quasar-table-sort")[1].ClickAsync(new MouseEventArgs { ShiftKey = true });

        await cut.WaitForAssertionAsync(() =>
        {
            var said = cut.Find(".quasar-sr-only[role=status]").TextContent;
            Assert.Contains("Name ascending", said, StringComparison.Ordinal);
            Assert.Contains("Load ascending", said, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task GroupedFilterAndResizeLabelsUseTheViewNameAndCustomText()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.ShowFilters, true)
            .Add(x => x.Resizable, true)
            .Add(x => x.HeaderContent, GroupedColumns));

        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("input.quasar-table-filter")));
        Assert.Equal("Find CPU › Load", cut.Find("input.quasar-table-filter").GetAttribute("aria-label"));
        Assert.Equal("Widen CPU › Load column", cut.Find("button.quasar-table-resize").GetAttribute("aria-label"));
    }

    [Fact]
    public async Task ColumnMenuTextComesFromTheTable()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.ColumnChooser, true)
            .Add(x => x.ColumnsLabel, "Spalten")
            .Add(x => x.VisibleColumnsLabel, "Sichtbare Spalten")
            .Add(x => x.MoveEarlierLabel, "{0} nach links")
            .Add(x => x.MoveLaterLabel, "{0} nach rechts")
            .Add(x => x.HeaderContent, Columns));

        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll(".quasar-table-columns-trigger")));
        Assert.Contains("Spalten", cut.Find(".quasar-table-columns-trigger").TextContent, StringComparison.Ordinal);
        Assert.NotEmpty(cut.FindAll("[data-quasar-popover][aria-label='Sichtbare Spalten']"));
        Assert.NotEmpty(cut.FindAll("button[aria-label='Name nach links']"));
        Assert.NotEmpty(cut.FindAll("button[aria-label='Name nach rechts']"));

        using var fallback = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.ColumnChooser, true)
            .Add(x => x.ColumnsLabel, "")
            .Add(x => x.VisibleColumnsLabel, "")
            .Add(x => x.HeaderContent, Columns));
        await fallback.WaitForAssertionAsync(() => Assert.NotEmpty(fallback.FindAll(".quasar-table-columns-trigger")));
        Assert.Contains("Columns", fallback.Find(".quasar-table-columns-trigger").TextContent, StringComparison.Ordinal);
        Assert.NotEmpty(fallback.FindAll("[data-quasar-popover][aria-label='Visible columns']"));
    }

    [Fact]
    public async Task CompareTableColumnMenuTextComesFromTheTable()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarCompareTable<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.RowKey, (Func<Row, string>)(row => row.Name))
            .Add(x => x.RowLabel, (Func<Row, string>)(row => row.Name))
            .Add(x => x.ColumnChooser, true)
            .Add(x => x.ColumnsLabel, "Spalten")
            .Add(x => x.VisibleColumnsLabel, "Sichtbare Spalten")
            .Add(x => x.HeaderContent, Columns));

        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll(".quasar-table-columns-trigger")));
        Assert.Contains("Spalten", cut.Find(".quasar-table-columns-trigger").TextContent, StringComparison.Ordinal);
        Assert.NotEmpty(cut.FindAll("[data-quasar-popover][aria-label='Sichtbare Spalten']"));
    }

    [Fact]
    public async Task AUserHiddenFilteredColumnDoesNotKeepTheFilteredClass()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.ShowFilters, true)
            .Add(x => x.ColumnChooser, true)
            .Add(x => x.HeaderContent, PriorityColumns));

        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("input.quasar-table-filter")));
        await cut.Find("input.quasar-table-filter").ChangeAsync(new ChangeEventArgs { Value = "Alpha" });
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("th.quasar-table-filtered")));

        await cut.InvokeAsync(() => cut.Instance.ToggleColumnAsync("Name", false));

        await cut.WaitForAssertionAsync(() =>
        {
            var heading = cut.Find("thead th.quasar-table-heading");
            Assert.True(heading.HasAttribute("hidden"));
            Assert.False(heading.ClassList.Contains("quasar-table-filtered"));
            Assert.DoesNotContain(cut.FindAll("td"), cell => cell.ClassList.Contains("quasar-table-filtered"));
        });
    }

    [Fact]
    public async Task AGroupHeadingStaysVisibleForAFilteredPriorityColumn()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.ShowFilters, true)
            .Add(x => x.HeaderContent, GroupedPriorityColumns));

        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("thead tr.quasar-table-groups th")));
        var stateFilter = cut.FindAll("input.quasar-table-filter")
            .Single(input => input.GetAttribute("aria-label") == "Filter Servers › State");
        await stateFilter.ChangeAsync(new ChangeEventArgs { Value = "up" });

        await cut.WaitForAssertionAsync(() =>
        {
            var headings = cut.FindAll("thead tr.quasar-table-groups th");
            Assert.Equal(2, headings.Count);

            var filtered = Assert.Single(headings, heading => heading.ClassList.Contains("quasar-table-filtered"));
            Assert.Equal("1", filtered.GetAttribute("colspan"));
            Assert.Contains("Servers", filtered.TextContent, StringComparison.Ordinal);
            Assert.DoesNotContain("quasar-sr-only", filtered.InnerHtml, StringComparison.Ordinal);

            var other = Assert.Single(headings, heading => !heading.ClassList.Contains("quasar-table-filtered"));
            Assert.Contains("quasar-sr-only", other.InnerHtml, StringComparison.Ordinal);
            Assert.Contains("Servers", other.TextContent, StringComparison.Ordinal);

            // The group's own attributes belong to one run only; a duplicate id is invalid HTML.
            Assert.Single(cut.FindAll("#servers-group"));
        });
    }

    [Fact]
    public async Task FilteringAPriorityOneColumnKeepsItsGroupHeadingWhole()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.ShowFilters, true)
            .Add(x => x.HeaderContent, PriorityOneGroupedColumns));

        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("thead tr.quasar-table-groups th")));
        var stateFilter = cut.FindAll("input.quasar-table-filter")
            .Single(input => input.GetAttribute("aria-label") == "Filter Servers › State");
        await stateFilter.ChangeAsync(new ChangeEventArgs { Value = "up" });

        await cut.WaitForAssertionAsync(() =>
        {
            var heading = Assert.Single(cut.FindAll("thead tr.quasar-table-groups th"));
            Assert.Equal("2", heading.GetAttribute("colspan"));
            Assert.Contains("Servers", heading.TextContent, StringComparison.Ordinal);
            Assert.DoesNotContain("quasar-sr-only", heading.InnerHtml, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task AUserHiddenFilteredColumnLosesTheFilteredClassWhenBothStatesAreForced()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.ShowFilters, true)
            .Add(x => x.ColumnChooser, true)
            .Add(x => x.HeaderContent, PriorityColumns));

        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("input.quasar-table-filter")));

        var grid = cut.Instance;
        grid._filters["Name"] = "Alpha";
        grid._hidden.Add("Name");
        grid.RefreshHiddenView();
        cut.Render();

        var heading = cut.Find("thead th.quasar-table-heading");
        Assert.True(heading.HasAttribute("hidden"));
        Assert.False(heading.ClassList.Contains("quasar-table-filtered"));
        Assert.DoesNotContain(cut.FindAll("td"), cell => cell.ClassList.Contains("quasar-table-filtered"));
    }

    [Fact]
    public async Task AMixedPriorityGroupKeepsItsTitleOnThePriorityOneColumn()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.ShowFilters, true)
            .Add(x => x.HeaderContent, PriorityOneAndTwoGroupedColumns));

        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("thead tr.quasar-table-groups th")));
        var stateFilter = cut.FindAll("input.quasar-table-filter")
            .Single(input => input.GetAttribute("aria-label") == "Filter Servers › State");
        await stateFilter.ChangeAsync(new ChangeEventArgs { Value = "up" });

        await cut.WaitForAssertionAsync(() =>
        {
            var headings = cut.FindAll("thead tr.quasar-table-groups th");
            Assert.Equal(2, headings.Count);
            Assert.DoesNotContain("quasar-sr-only", headings[0].InnerHtml, StringComparison.Ordinal);
            Assert.Contains("quasar-sr-only", headings[1].InnerHtml, StringComparison.Ordinal);
            Assert.True(headings[1].ClassList.Contains("quasar-table-filtered"));
        });
    }

    [Fact]
    public async Task AnUngroupedFilteredPriorityRunKeepsItsGroupCellSpan()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.ShowFilters, true)
            .Add(x => x.HeaderContent, MixedGroupedColumns));

        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("input.quasar-table-filter")));
        var stateFilter = cut.FindAll("input.quasar-table-filter")
            .Single(input => input.GetAttribute("aria-label") == "Filter State");
        await stateFilter.ChangeAsync(new ChangeEventArgs { Value = "up" });

        await cut.WaitForAssertionAsync(() =>
        {
            var spacer = cut.Find("thead tr.quasar-table-groups td.quasar-table-filtered");
            Assert.Equal("1", spacer.GetAttribute("colspan"));
        });
    }
}
