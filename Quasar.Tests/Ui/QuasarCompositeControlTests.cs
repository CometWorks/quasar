using System.Globalization;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarCompositeControlTests
{
    private static readonly string[] StringsBCAD = ["B", "C", "A", "D"];
    private static readonly string[] StringsDBCA = ["D", "B", "C", "A"];
    private static readonly string[] StringsSelectrowalphaSelectrowb = ["Select row Alpha", "Select row Bravo", "Select row Charlie"];
    private static readonly string[] StringsABC = ["A", "B", "C"];
    private static readonly string[] StringsAB = ["A", "B"];
    private static readonly string[] StringsOneTwoThree = ["one", "two", "three"];
    private static readonly string[] StringsOneTwo = ["one", "two"];
    private static readonly string[] StringsOnly = ["only"];
    private static readonly string[] StringsFleetAlpha = ["fleet", "alpha"];

    private sealed record Node(string Id, string Name, params Node[] Children);

    private static readonly Node[] Forest =
    [
        new("fleet", "Fleet",
            new Node("alpha", "Alpha", new Node("a1", "Alpha one")),
            new Node("bravo", "Bravo")),
        new("hosts", "Hosts"),
    ];

    private sealed record Row(int Id, string Name, string Region);

    private static readonly Row[] Rows =
    [
        new(1, "Alpha", "eu"),
        new(2, "Bravo", "us"),
        new(3, "Charlie", "eu"),
    ];

    private static void RenderTable(
        ComponentParameterCollectionBuilder<QuasarTable<Row>> parameters,
        Action<ComponentParameterCollectionBuilder<QuasarTable<Row>>>? extra = null)
    {
        parameters
            .Add(p => p.Items, Rows)
            .Add(p => p.RowKey, row => row.Id.ToString(CultureInfo.InvariantCulture))
            .Add(p => p.HeaderContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<QuasarTableColumn<Row>>(0);
                builder.AddComponentParameter(1, "Title", "Name");
                builder.AddComponentParameter(2, "FilterBy", (Func<Row, string?>)(row => row.Name));
                builder.CloseComponent();
                builder.OpenComponent<QuasarTableColumn<Row>>(3);
                builder.AddComponentParameter(4, "Title", "Region");
                builder.AddComponentParameter(5, "FilterBy", (Func<Row, string?>)(row => row.Region));
                builder.CloseComponent();
            }))
            .Add(p => p.RowTemplate, row => builder =>
            {
                builder.OpenComponent<QuasarTableCell>(0);
                builder.AddComponentParameter(20, "Label", "Name");
                builder.AddComponentParameter(1, "ChildContent", (RenderFragment)(b => b.AddContent(0, row.Name)));
                builder.CloseComponent();
                builder.OpenComponent<QuasarTableCell>(2);
                builder.AddComponentParameter(21, "Label", "Region");
                builder.AddComponentParameter(3, "ChildContent", (RenderFragment)(b => b.AddContent(0, row.Region)));
                builder.CloseComponent();
            });
        extra?.Invoke(parameters);
    }

    [Fact]
    public void ReorderListRendersItemsWithMoveButtonsAndEndsDisabled()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarReorderList<string>>(p => p
            .Add(x => x.Label, "Order")
            .Add(x => x.Items, StringsABC)
            .Add(x => x.ItemTemplate, item => builder => builder.AddContent(0, item)));

        var items = cut.FindAll("li.quasar-reorder-item");
        Assert.Equal(3, items.Count);
        // Only the handle starts a drag; the row itself is not draggable, so text inside it can be selected.
        Assert.Null(items[0].GetAttribute("draggable"));
        Assert.Equal("true", items[0].QuerySelector(".quasar-reorder-handle")!.GetAttribute("draggable"));
        var up = cut.FindAll("button[aria-label^='Move']");
        Assert.True(up[0].HasAttribute("disabled"));
        Assert.True(up[^1].HasAttribute("disabled"));
        Assert.Equal("Move A up", up[0].GetAttribute("aria-label"));
    }

    [Fact]
    public void ReorderMoveButtonRaisesTheMove()
    {
        QuasarReorderEventArgs? moved = null;
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarReorderList<string>>(p => p
            .Add(x => x.Label, "Order")
            .Add(x => x.Items, StringsABC)
            .Add(x => x.ItemTemplate, item => builder => builder.AddContent(0, item))
            .Add(x => x.OnReorder, EventCallback.Factory.Create<QuasarReorderEventArgs>(this, args => moved = args)));

        cut.Find("button[aria-label='Move B down']").Click();

        Assert.Equal(new QuasarReorderEventArgs(1, 2), moved);
        Assert.Contains("B moved to position 3 of 3", cut.Find("[role=status]").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void ReorderDragAndDropRaisesTheMove()
    {
        QuasarReorderEventArgs? moved = null;
        using var context = new BunitContext();
        using var cut = context.Render<QuasarReorderList<string>>(p => p
            .Add(x => x.Label, "Order")
            .Add(x => x.Items, StringsABC)
            .Add(x => x.ItemTemplate, item => builder => builder.AddContent(0, item))
            .Add(x => x.OnReorder, EventCallback.Factory.Create<QuasarReorderEventArgs>(this, args => moved = args)));

        var items = cut.FindAll("li.quasar-reorder-item");
        items[0].QuerySelector(".quasar-reorder-handle")!.TriggerEvent("ondragstart", new DragEventArgs());
        cut.FindAll("li.quasar-reorder-item")[2].TriggerEvent("ondrop", new DragEventArgs());

        Assert.Equal(new QuasarReorderEventArgs(0, 2), moved);
    }

    [Fact]
    public async Task ReorderDisabledListCannotDrag()
    {
        QuasarReorderEventArgs? moved = null;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarReorderList<string>>(p => p
            .Add(x => x.Label, "Order")
            .Add(x => x.Disabled, true)
            .Add(x => x.Items, StringsAB)
            .Add(x => x.ItemTemplate, item => builder => builder.AddContent(0, item))
            .Add(x => x.OnReorder, EventCallback.Factory.Create<QuasarReorderEventArgs>(this, args => moved = args)));

        Assert.Equal("false", cut.FindAll("li.quasar-reorder-item")[0].QuerySelector(".quasar-reorder-handle")!.GetAttribute("draggable"));

        // The drag handlers stay attached while the list is disabled (a forged or late drop still arrives), so the move
        // itself must refuse it.
        await cut.FindAll("li.quasar-reorder-item")[0].QuerySelector(".quasar-reorder-handle")!.TriggerEventAsync("ondragstart", new DragEventArgs());
        await cut.FindAll("li.quasar-reorder-item")[1].TriggerEventAsync("ondrop", new DragEventArgs());

        Assert.Null(moved);
        Assert.Equal(string.Empty, cut.Find("[role=status]").TextContent.Trim());
    }

    [Fact]
    public void ReorderEventAppliesTheMoveToAList()
    {
        var list = new List<string> { "A", "B", "C", "D" };

        new QuasarReorderEventArgs(0, 2).Apply(list);
        Assert.Equal(StringsBCAD, list, StringComparer.Ordinal);

        new QuasarReorderEventArgs(3, 0).Apply(list);
        Assert.Equal(StringsDBCA, list, StringComparer.Ordinal);

        new QuasarReorderEventArgs(9, 0).Apply(list);
        Assert.Equal(StringsDBCA, list, StringComparer.Ordinal);
    }

    [Fact]
    public void CarouselShowsOnlyTheActiveSlide()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarCarousel<string>>(p => p
            .Add(x => x.Label, "Gallery")
            .Add(x => x.Items, StringsOneTwoThree)
            .Add(x => x.ActiveIndex, 1)
            .Add(x => x.ItemTemplate, item => builder => builder.AddContent(0, item)));

        var region = cut.Find("[role=region]");
        Assert.Equal("carousel", region.GetAttribute("aria-roledescription"));
        var slides = cut.FindAll("[aria-roledescription=slide]");
        Assert.Equal(3, slides.Count);
        Assert.Equal("2 of 3", slides[1].GetAttribute("aria-label"));
        Assert.True(slides[0].HasAttribute("hidden"));
        Assert.False(slides[1].HasAttribute("hidden"));
        Assert.Equal("two", slides[1].TextContent);
        Assert.Equal(string.Empty, slides[0].TextContent);
    }

    [Fact]
    public void CarouselButtonsAndKeysMoveAndWrap()
    {
        var active = 0;
        using var context = new BunitContext();
        using var cut = context.Render<QuasarCarousel<string>>(p => p
            .Add(x => x.Label, "Gallery")
            .Add(x => x.Items, StringsOneTwoThree)
            .Add(x => x.ItemTemplate, item => builder => builder.AddContent(0, item))
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, index => active = index)));

        cut.Find("button[aria-label='Previous slide']").Click();
        Assert.Equal(2, active);

        cut.Find("[role=region]").KeyDown(new KeyboardEventArgs { Key = "ArrowRight" });
        Assert.Equal(0, active);

        cut.FindAll("button.quasar-carousel-dot")[1].Click();
        Assert.Equal(1, active);
        Assert.Equal("true", cut.FindAll("button.quasar-carousel-dot")[1].GetAttribute("aria-current"));
    }

    [Fact]
    public void CarouselWithoutLoopStopsAtTheEnds()
    {
        var changed = 0;
        using var context = new BunitContext();
        using var cut = context.Render<QuasarCarousel<string>>(p => p
            .Add(x => x.Label, "Gallery")
            .Add(x => x.Loop, false)
            .Add(x => x.Items, StringsOneTwo)
            .Add(x => x.ItemTemplate, item => builder => builder.AddContent(0, item))
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, _ => changed++)));

        cut.Find("button[aria-label='Previous slide']").Click();

        Assert.Equal(0, changed);
    }

    [Fact]
    public void CarouselWithOneSlideHasNoControls()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarCarousel<string>>(p => p
            .Add(x => x.Label, "Gallery")
            .Add(x => x.Items, StringsOnly)
            .Add(x => x.ItemTemplate, item => builder => builder.AddContent(0, item)));

        Assert.Empty(cut.FindAll("button"));
    }

    [Fact]
    public void TimelineRendersItemsInOrderWithToneAndTime()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTimeline>(p => p
            .Add(x => x.Label, "History")
            .Add(x => x.ChildContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<QuasarTimelineItem>(0);
                builder.AddComponentParameter(1, "Title", "Started");
                builder.AddComponentParameter(2, "Time", "10:00");
                builder.AddComponentParameter(3, "Tone", QuasarTone.Success);
                builder.CloseComponent();
                builder.OpenComponent<QuasarTimelineItem>(4);
                builder.AddComponentParameter(5, "Title", "Stopped");
                builder.AddComponentParameter(6, "ChildContent", (RenderFragment)(b => b.AddContent(0, "Details")));
                builder.CloseComponent();
            })));

        Assert.Equal("History", cut.Find("ol").GetAttribute("aria-label"));
        var items = cut.FindAll("li.quasar-timeline-item");
        Assert.Equal(2, items.Count);
        Assert.Contains("quasar-tone-success", items[0].ClassName, StringComparison.Ordinal);
        Assert.Equal("10:00", items[0].QuerySelector(".quasar-timeline-time")!.TextContent);
        Assert.Contains("Details", items[1].TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void TreeRendersRootsAsATreeWithLevels()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTreeView<Node>>(p => p
            .Add(x => x.Label, "Hosts")
            .Add(x => x.Items, Forest)
            .Add(x => x.Key, node => node.Id)
            .Add(x => x.Children, node => node.Children)
            .Add(x => x.Text, node => node.Name));

        Assert.Equal("tree", cut.Find("ul").GetAttribute("role"));
        var items = cut.FindAll("li[role=treeitem]");
        Assert.Equal(2, items.Count);
        Assert.Equal("1", items[0].GetAttribute("aria-level"));
        Assert.Equal("2", items[0].GetAttribute("aria-setsize"));
        Assert.Equal("false", items[0].GetAttribute("aria-expanded"));
        Assert.Null(items[1].GetAttribute("aria-expanded"));
        Assert.Equal("0", items[0].GetAttribute("tabindex"));
        Assert.Equal("-1", items[1].GetAttribute("tabindex"));
    }

    [Fact]
    public void TreeExpandsWithTheToggleAndKeys()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTreeView<Node>>(p => p
            .Add(x => x.Label, "Hosts")
            .Add(x => x.Items, Forest)
            .Add(x => x.Key, node => node.Id)
            .Add(x => x.Children, node => node.Children)
            .Add(x => x.Text, node => node.Name));

        cut.Find("span.quasar-tree-toggle").Click();
        Assert.Equal(2, cut.FindAll("[role=group] > li[role=treeitem]").Count);
        Assert.Equal("true", cut.FindAll("li[role=treeitem]")[0].GetAttribute("aria-expanded"));

        cut.Find("ul[role=tree]").KeyDown(new KeyboardEventArgs { Key = "ArrowLeft" });
        Assert.Empty(cut.FindAll("[role=group]"));

        cut.Find("ul[role=tree]").KeyDown(new KeyboardEventArgs { Key = "ArrowRight" });
        Assert.NotEmpty(cut.FindAll("[role=group]"));
    }

    [Fact]
    public void TreeArrowKeysMoveTheTabStopThroughVisibleItems()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTreeView<Node>>(p => p
            .Add(x => x.Label, "Hosts")
            .Add(x => x.Items, Forest)
            .Add(x => x.Key, node => node.Id)
            .Add(x => x.Children, node => node.Children)
            .Add(x => x.Text, node => node.Name));

        cut.Find("ul[role=tree]").KeyDown(new KeyboardEventArgs { Key = "ArrowDown" });

        var items = cut.FindAll("li[role=treeitem]");
        Assert.Equal("-1", items[0].GetAttribute("tabindex"));
        Assert.Equal("0", items[1].GetAttribute("tabindex"));
    }

    [Fact]
    public void TreeSelectionIsRaisedAndMarked()
    {
        string? selected = null;
        Node? activated = null;
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTreeView<Node>>(p => p
            .Add(x => x.Label, "Hosts")
            .Add(x => x.Items, Forest)
            .Add(x => x.Key, node => node.Id)
            .Add(x => x.Children, node => node.Children)
            .Add(x => x.Text, node => node.Name)
            .Add(x => x.SelectedKeyChanged, EventCallback.Factory.Create<string?>(this, key => selected = key))
            .Add(x => x.OnItemActivated, EventCallback.Factory.Create<Node>(this, node => activated = node)));

        cut.FindAll("li[role=treeitem]")[1].Click();

        Assert.Equal("hosts", selected);
        Assert.Equal("Hosts", activated!.Name);
        Assert.Equal("true", cut.FindAll("li[role=treeitem]")[1].GetAttribute("aria-selected"));
    }

    [Fact]
    public void TreeCanStartExpanded()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTreeView<Node>>(p => p
            .Add(x => x.Label, "Hosts")
            .Add(x => x.Items, Forest)
            .Add(x => x.Key, node => node.Id)
            .Add(x => x.Children, node => node.Children)
            .Add(x => x.InitiallyExpanded, StringsFleetAlpha));

        Assert.Equal(5, cut.FindAll("li[role=treeitem]").Count);
    }

    [Fact]
    public void TableWithoutSelectionKeepsItsColumns()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTable<Row>>(p => RenderTable(p));

        Assert.Empty(cut.FindAll(".quasar-table-select"));
        Assert.Equal(2, cut.FindAll("th").Count);
    }

    [Fact]
    public void MultipleSelectionAddsACheckboxColumn()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTable<Row>>(p => RenderTable(p, x => x.Add(y => y.SelectionMode, QuasarTableSelectionMode.Multiple)));

        Assert.Equal(3, cut.FindAll("th").Count);
        Assert.Equal(3, cut.FindAll("tbody input[type=checkbox]").Count);
        Assert.Equal("Select all rows on this page", cut.Find("thead input").GetAttribute("aria-label"));
    }

    [Fact]
    public void SingleSelectionUsesRadioButtons()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTable<Row>>(p => RenderTable(p, x => x.Add(y => y.SelectionMode, QuasarTableSelectionMode.Single)));

        Assert.Equal(3, cut.FindAll("tbody input[type=radio]").Count);
        Assert.Empty(cut.FindAll("thead input"));
    }

    [Fact]
    public void SelectingARowRaisesTheSelectionAndMarksTheRow()
    {
        IReadOnlyCollection<Row>? selected = null;
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTable<Row>>(p => RenderTable(p, x => x
            .Add(y => y.SelectionMode, QuasarTableSelectionMode.Multiple)
            .Add(y => y.SelectedItemsChanged, EventCallback.Factory.Create<IReadOnlyCollection<Row>>(this, rows => selected = rows))));

        cut.FindAll("tbody input[type=checkbox]")[1].Change(true);

        Assert.Equal(new[] { Rows[1] }, selected);
        Assert.Null(cut.FindAll("tbody tr")[1].GetAttribute("aria-selected")); // not valid on a plain table row
        Assert.Contains("is-selected", cut.FindAll("tbody tr")[1].ClassName, StringComparison.Ordinal);
    }

    [Fact]
    public void SelectAllSelectsEveryRowOnThePage()
    {
        IReadOnlyCollection<Row>? selected = null;
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTable<Row>>(p => RenderTable(p, x => x
            .Add(y => y.SelectionMode, QuasarTableSelectionMode.Multiple)
            .Add(y => y.SelectedItemsChanged, EventCallback.Factory.Create<IReadOnlyCollection<Row>>(this, rows => selected = rows))));

        cut.Find("thead input[type=checkbox]").Change(true);

        Assert.Equal(3, selected!.Count);
        cut.Find("thead input[type=checkbox]").Change(false);
        Assert.Empty(selected);
    }

    [Fact]
    public void ASingleSelectionReplacesThePreviousOne()
    {
        IReadOnlyCollection<Row>? selected = null;
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTable<Row>>(p => RenderTable(p, x => x
            .Add(y => y.SelectionMode, QuasarTableSelectionMode.Single)
            .Add(y => y.SelectedItemsChanged, EventCallback.Factory.Create<IReadOnlyCollection<Row>>(this, rows => selected = rows))));

        // A browser sends a radio value string ("on"), never a bool.
        cut.FindAll("tbody input[type=radio]")[0].Change("on");
        cut.FindAll("tbody input[type=radio]")[2].Change("on");

        Assert.Equal(new[] { Rows[2] }, selected);
    }

    [Fact]
    public void SelectedItemsParameterPreselectsRows()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTable<Row>>(p => RenderTable(p, x => x
            .Add(y => y.SelectionMode, QuasarTableSelectionMode.Multiple)
            .Add(y => y.SelectedItems, new[] { Rows[0], Rows[2] })));

        var boxes = cut.FindAll("tbody input[type=checkbox]");
        Assert.True(boxes[0].HasAttribute("checked"));
        Assert.False(boxes[1].HasAttribute("checked"));
        Assert.True(boxes[2].HasAttribute("checked"));
        Assert.Null(cut.Find("thead input").GetAttribute("aria-checked")); // a native checkbox reports its own state
    }

    [Fact]
    public void FilterBoxesFilterInMemoryRowsIgnoringCase()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTable<Row>>(p => RenderTable(p, x => x.Add(y => y.ShowFilters, true)));

        var filters = cut.FindAll("input.quasar-table-filter");
        Assert.Equal(2, filters.Count);
        Assert.Equal("Filter Name", filters[0].GetAttribute("aria-label"));

        filters[1].Change("EU");

        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("tbody tr").Count));
    }

    [Fact]
    public void FiltersArePassedToLoadData()
    {
        QuasarTableState? seen = null;
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.ShowFilters, true)
            .Add(p => p.LoadData, (state, _) =>
            {
                seen = state;
                return Task.FromResult(new QuasarTableData<Row>(Rows, Rows.Length));
            })
            .Add(p => p.HeaderContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<QuasarTableColumn<Row>>(0);
                builder.AddComponentParameter(1, "Title", "Name");
                builder.AddComponentParameter(2, "Filterable", true);
                builder.CloseComponent();
            }))
            .Add(p => p.RowTemplate, row => builder => builder.AddContent(0, row.Name)));

        cut.Find("input.quasar-table-filter").Change("alp");

        cut.WaitForAssertion(() =>
        {
            Assert.NotNull(seen?.Filters);
            Assert.Equal("alp", seen!.Value.Filters!["Name"]);
        });
    }

    [Fact]
    public void ColumnChooserHidesTheHeaderAndTheCellsOfAColumn()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTable<Row>>(p => RenderTable(p, x => x.Add(y => y.ColumnChooser, true)));

        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".quasar-table-toolbar input[type=checkbox]").Count));
        cut.FindAll(".quasar-table-toolbar input[type=checkbox]")[1].Change(false);

        Assert.True(cut.FindAll("thead th")[1].HasAttribute("hidden"));
        Assert.False(cut.FindAll("thead th")[0].HasAttribute("hidden"));
        Assert.All(cut.FindAll("tbody tr"), row =>
        {
            var cells = row.QuerySelectorAll("td");
            Assert.False(cells[0].HasAttribute("hidden"));
            Assert.True(cells[1].HasAttribute("hidden"));
        });
    }

    [Fact]
    public void HidingDoesNotDependOnTheSelectionColumnOrOnColumnOrder()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTable<Row>>(p => RenderTable(p, x => x
            .Add(y => y.ColumnChooser, true)
            .Add(y => y.SelectionMode, QuasarTableSelectionMode.Multiple)));

        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".quasar-table-toolbar input[type=checkbox]").Count));
        cut.FindAll(".quasar-table-toolbar input[type=checkbox]")[0].Change(false);

        // The first data column is hidden; the selection column and the second column stay.
        var headers = cut.FindAll("thead th");
        Assert.False(headers[0].HasAttribute("hidden"));
        Assert.True(headers[1].HasAttribute("hidden"));
        Assert.False(headers[2].HasAttribute("hidden"));
    }

    [Fact]
    public void ADetailRowIsNeverHiddenWithAColumn()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTable<Row>>(p => RenderTable(p, x => x
            .Add(y => y.ColumnChooser, true)
            .Add(y => y.IsExpanded, row => row.Id == 1)
            .Add(y => y.DetailTemplate, row => builder => builder.AddContent(0, "Details"))));

        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".quasar-table-toolbar input[type=checkbox]").Count));
        cut.FindAll(".quasar-table-toolbar input[type=checkbox]")[0].Change(false);

        Assert.False(cut.Find("tr.quasar-table-detail td").HasAttribute("hidden"));
    }

    [Fact]
    public void HidingAColumnDropsItsFilter()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTable<Row>>(p => RenderTable(p, x => x
            .Add(y => y.ShowFilters, true)
            .Add(y => y.ColumnChooser, true)));

        cut.FindAll("input.quasar-table-filter")[1].Change("eu");
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("tbody tr").Count));

        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".quasar-table-toolbar input[type=checkbox]").Count));
        cut.FindAll(".quasar-table-toolbar input[type=checkbox]")[1].Change(false);

        cut.WaitForAssertion(() => Assert.Equal(3, cut.FindAll("tbody tr").Count));
    }

    [Fact]
    public void SelectedItemsPassedOnceDoNotUndoTheUsersClicks()
    {
        IReadOnlyCollection<Row>? last = null;
        var start = new[] { Rows[0] };
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTable<Row>>(p => RenderTable(p, x => x
            .Add(y => y.SelectionMode, QuasarTableSelectionMode.Multiple)
            .Add(y => y.SelectedItems, start)
            .Add(y => y.SelectedItemsChanged, EventCallback.Factory.Create<IReadOnlyCollection<Row>>(this, rows => last = rows))));

        cut.FindAll("tbody input[type=checkbox]")[1].Change(true);
        // The parent renders again with the same starting collection.
        cut.Render(p => RenderTable(p, x => x
            .Add(y => y.SelectionMode, QuasarTableSelectionMode.Multiple)
            .Add(y => y.SelectedItems, start)));

        Assert.Equal(2, last!.Count);
        Assert.True(cut.FindAll("tbody input[type=checkbox]")[1].HasAttribute("checked"));
    }

    [Fact]
    public void RowLabelNamesEachSelectControl()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTable<Row>>(p => RenderTable(p, x => x
            .Add(y => y.SelectionMode, QuasarTableSelectionMode.Multiple)
            .Add(y => y.RowLabel, row => row.Name)));

        var labels = cut.FindAll("tbody input[type=checkbox]").Select(box => box.GetAttribute("aria-label")).ToArray();
        Assert.Equal(StringsSelectrowalphaSelectrowb, labels, StringComparer.Ordinal);
    }

    [Fact]
    public async Task CarouselIgnoresKeysTypedInsideASlide()
    {
        var changed = 0;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarCarousel<string>>(p => p
            .Add(x => x.Label, "Gallery")
            .Add(x => x.Items, StringsOneTwo)
            .Add(x => x.ItemTemplate, item => builder =>
            {
                builder.OpenElement(0, "input");
                builder.AddAttribute(1, "type", "text");
                builder.CloseElement();
            })
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, _ => changed++)));

        // The slide stops the key, so it never reaches the carousel handler. bUnit reports a
        // key that nothing handles as an exception.
        await Assert.ThrowsAsync<MissingEventHandlerException>(() =>
            cut.Find(".quasar-carousel-slide input").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight" }));

        Assert.Equal(0, changed);
    }

    [Fact]
    public void TreeUsesItsOwnKeyCaptureMode()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTreeView<Node>>(p => p
            .Add(x => x.Label, "Hosts")
            .Add(x => x.Items, Forest)
            .Add(x => x.Key, node => node.Id)
            .Add(x => x.Children, node => node.Children));

        Assert.Equal("tree", cut.Find("ul[role=tree]").GetAttribute("data-quasar-capture-keys"));
    }

    [Theory]
    [InlineData("24rem", "height:24rem")]
    [InlineData("100px; background:url(//attacker/x)", null)]
    [InlineData("expression(alert(1))", null)]
    public void TableHeightIsAPlainCssLength(string height, string? style)
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTable<Row>>(p => RenderTable(p, x => x.Add(y => y.Height, height)));

        Assert.Equal(style, cut.Find(".quasar-table-viewport").GetAttribute("style"));
    }

    [Fact]
    public void ReorderMoveReturnsFocusToTheButtonOnTheItemsNewRow()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var list = new List<string> { "A", "B", "C" };
        using var cut = context.Render<QuasarReorderList<string>>(p => p
            .Add(x => x.Label, "Order")
            .Add(x => x.Items, list)
            .Add(x => x.ItemTemplate, item => builder => builder.AddContent(0, item))
            .Add(x => x.OnReorder, EventCallback.Factory.Create<QuasarReorderEventArgs>(this, args => args.Apply(list))));

        cut.Find("button[aria-label='Move A down']").Click();

        cut.WaitForAssertion(() => Assert.Contains(context.JSInterop.Invocations,
            call => call.Identifier == "quasarUi.focus" && ((string)call.Arguments[0]!).EndsWith("-down-1", StringComparison.Ordinal)));
    }

    [Fact]
    public void ReorderMoveToAnEndFocusesTheOtherButton()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var list = new List<string> { "A", "B" };
        using var cut = context.Render<QuasarReorderList<string>>(p => p
            .Add(x => x.Label, "Order")
            .Add(x => x.Items, list)
            .Add(x => x.ItemTemplate, item => builder => builder.AddContent(0, item))
            .Add(x => x.OnReorder, EventCallback.Factory.Create<QuasarReorderEventArgs>(this, args => args.Apply(list))));

        cut.Find("button[aria-label='Move A down']").Click();

        // A is now last, so its down button is disabled; focus goes to its up button.
        cut.WaitForAssertion(() => Assert.Contains(context.JSInterop.Invocations,
            call => call.Identifier == "quasarUi.focus" && ((string)call.Arguments[0]!).EndsWith("-up-1", StringComparison.Ordinal)));
    }
}
