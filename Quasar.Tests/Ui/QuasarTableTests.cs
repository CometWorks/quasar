using Bunit;
using Microsoft.AspNetCore.Components;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarTableTests
{
    private sealed record Row(string Name, int Port);

    private static readonly IReadOnlyList<Row> Rows =
    [
        new("Alpha", 27016),
        new("Bravo", 27017),
        new("Charlie", 27018),
    ];

    [Fact]
    public void RendersRowsAndPages()
    {
        using var context = new BunitContext();
        using var cut = RenderTable(context, Rows, rowsPerPage: 2);

        Assert.Equal(2, cut.FindAll("tbody tr").Count);
        Assert.Contains("of 3", cut.Markup, StringComparison.Ordinal);

        cut.Find("button[aria-label='Next page']").Click();

        var rows = cut.FindAll("tbody tr");
        Assert.Single(rows);
        Assert.Contains("Charlie", rows[0].TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void HeaderCellsSitInsideAHeaderRow()
    {
        using var context = new BunitContext();
        using var cut = RenderTable(context, Rows, rowsPerPage: 10);

        Assert.Single(cut.FindAll("thead > tr > th"));
    }

    [Fact]
    public void SortsByColumn()
    {
        using var context = new BunitContext();
        using var cut = RenderTable(context, Rows, rowsPerPage: 10);

        var sort = cut.Find("th[aria-sort='none'] .quasar-table-sort");
        sort.Click();

        Assert.Equal("ascending", cut.Find("th").GetAttribute("aria-sort"));
        Assert.Contains("Alpha", cut.FindAll("tbody tr")[0].TextContent, StringComparison.Ordinal);

        cut.Find("th .quasar-table-sort").Click();

        Assert.Equal("descending", cut.Find("th").GetAttribute("aria-sort"));
        Assert.Contains("Charlie", cut.FindAll("tbody tr")[0].TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void SortingNeverThrowsForValuesWithoutAnOrder()
    {
        var rows = new[] { new Row("b", 1), new Row("a", 2) };

        using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, rows)
            .Add(p => p.HeaderContent, builder =>
            {
                builder.OpenComponent<QuasarTableColumn<Row>>(0);
                builder.AddAttribute(1, "Title", "Mixed");
                // Rows return an object that is not comparable, then a number.
                builder.AddAttribute(2, "SortBy", (Func<Row, object?>)(row => row.Port == 1 ? new object() : row.Port));
                builder.CloseComponent();
            })
            .Add(p => p.RowTemplate, RowTemplate()));

        cut.Find("th .quasar-table-sort").Click();

        Assert.Equal(2, cut.FindAll("tbody tr").Count);
    }

    [Fact]
    public void NullsSortLastInBothDirections()
    {
        var rows = new[] { new Row("b", 2), new Row(null!, 0), new Row("a", 1) };

        using var context = new BunitContext();
        using var cut = RenderTable(context, rows, rowsPerPage: 10);

        cut.Find("th .quasar-table-sort").Click();
        Assert.Contains("a", cut.FindAll("tbody tr")[0].TextContent, StringComparison.Ordinal);
        Assert.Equal("0", cut.FindAll("tbody tr")[2].QuerySelectorAll("td")[1].TextContent);

        cut.Find("th .quasar-table-sort").Click();
        Assert.Equal("0", cut.FindAll("tbody tr")[2].QuerySelectorAll("td")[1].TextContent);
    }

    [Fact]
    public void HoverClassFollowsTheParameter()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, Rows)
            .Add(p => p.RowTemplate, RowTemplate()));

        Assert.DoesNotContain("quasar-table-hover", cut.Find("table").ClassList, StringComparer.Ordinal);

        cut.Render(parameters => parameters
            .Add(p => p.Items, Rows)
            .Add(p => p.Hover, true)
            .Add(p => p.RowTemplate, RowTemplate()));

        Assert.Contains("quasar-table-hover", cut.Find("table").ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void RowsThatCompareEqualDoNotShareAKey()
    {
        var rows = new[] { new Row("Same", 1), new Row("Same", 1) };

        using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, rows)
            .Add(p => p.RowTemplate, RowTemplate()));

        Assert.Equal(2, cut.FindAll("tbody tr").Count);

        // Without a RowKey rows are matched by position, so equal rows are drawn again and again without a clash.
        cut.Render(p => p.Add(x => x.Items, [new Row("Other", 2), rows[1], rows[0]]));
        Assert.Equal(3, cut.FindAll("tbody tr").Count);
        cut.Render(p => p.Add(x => x.Items, [rows[1], rows[0]]));
        Assert.Equal(2, cut.FindAll("tbody tr").Count);
    }

    [Fact]
    public void RowKeyKeepsRowStateWithTheRowAcrossASort()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, Rows)
            .Add(p => p.RowKey, row => row.Name)
            .Add(p => p.HeaderContent, Header())
            .Add(p => p.RowTemplate, row => builder =>
            {
                builder.OpenElement(0, "td");
                builder.OpenComponent<InstanceCell>(1);
                builder.AddComponentParameter(2, nameof(InstanceCell.Name), row.Name);
                builder.CloseComponent();
                builder.CloseElement();
            }));

        // Each row's cell is a component with its own instance number; the number must move with the row when the order changes.
        var before = cut.FindAll("tbody td").Select(cell => cell.TextContent).ToDictionary(text => text.Split('#')[0], StringComparer.Ordinal);

        cut.Find("th .quasar-table-sort").Click();
        cut.Find("th .quasar-table-sort").Click();

        var after = cut.FindAll("tbody td").Select(cell => cell.TextContent).ToArray();
        Assert.StartsWith("Charlie#", after[0], StringComparison.Ordinal);
        Assert.All(after, text => Assert.Equal(before[text.Split('#')[0]], text));
    }

    // A cell with state of its own: the number of the component instance that draws it.
    private sealed class InstanceCell : ComponentBase
    {
        private static int _created;
        private readonly int _instance = Interlocked.Increment(ref _created);

        [Parameter] public string Name { get; set; } = string.Empty;

        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder) =>
            builder.AddContent(0, $"{Name}#{_instance.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
    }

    [Fact]
    public void NarrowLayoutDefaultsToScrollAndStackIsOptIn()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, Rows)
            .Add(p => p.RowTemplate, RowTemplate()));

        Assert.DoesNotContain("quasar-table-stack", cut.Find("table").ClassName, StringComparison.Ordinal);

        cut.Render(parameters => parameters
            .Add(p => p.Items, Rows)
            .Add(p => p.NarrowLayout, QuasarTableNarrowLayout.Stack)
            .Add(p => p.Breakpoint, QuasarBreakpoint.Medium)
            .Add(p => p.RowTemplate, RowTemplate()));

        var table = cut.Find("table");
        Assert.Contains("quasar-table-stack", table.ClassList, StringComparer.Ordinal);
        Assert.Contains("quasar-table-stack-md", table.ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void CellsCarryTheirLabelForTheStackedLayout()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, Rows)
            .Add(p => p.RowTemplate, row => builder =>
            {
                builder.OpenComponent<QuasarTableCell>(0);
                builder.AddAttribute(1, "Label", "Name");
                builder.AddAttribute(2, "ChildContent", (RenderFragment)(inner => inner.AddContent(0, row.Name)));
                builder.CloseComponent();
            }));

        Assert.Equal("Name", cut.FindAll("tbody td")[0].GetAttribute("data-label"));
    }

    [Fact]
    public void RowClickRaisesOnRowClickWithTheRow()
    {
        Row? clicked = null;

        using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, Rows)
            .Add(p => p.OnRowClick, EventCallback.Factory.Create<Row>(this, row => clicked = row))
            .Add(p => p.RowTemplate, RowTemplate()));

        cut.FindAll("tbody tr")[1].TriggerEvent("onquasarrowclick", EventArgs.Empty);

        Assert.Equal(Rows[1], clicked);
        Assert.Contains("quasar-table-row-clickable", cut.FindAll("tbody tr")[0].ClassList, StringComparer.Ordinal);
    }

    [Fact]
    public void RowsWithoutAClickHandlerRegisterNoEvent()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, Rows)
            .Add(p => p.RowTemplate, RowTemplate()));

        Assert.DoesNotContain("blazor:onclick", cut.Find("tbody").InnerHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("blazor:onquasarrowclick", cut.Find("tbody").InnerHtml, StringComparison.Ordinal);
    }

    [Fact]
    public void ExpandedRowsRenderTheirDetailBelowTheRow()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, Rows)
            .Add(p => p.HeaderContent, Header())
            .Add(p => p.IsExpanded, row => row.Name == "Bravo")
            .Add(p => p.DetailTemplate, row => builder => builder.AddContent(0, "Detail for " + row.Name))
            .Add(p => p.RowTemplate, RowTemplate()));

        var rows = cut.FindAll("tbody tr");
        Assert.Equal(4, rows.Count);
        Assert.Contains("quasar-table-detail", rows[2].ClassList, StringComparer.Ordinal);
        Assert.Contains("Detail for Bravo", rows[2].TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ItemsAndLoadDataTogetherUseLoadDataAndTheLogSaysSo()
    {
        using var capture = new QuasarTraceCapture();
        await using var context = new BunitContext();
        var served = new[] { new Row("Served", 1) };

        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, Rows)
            .Add(p => p.LoadData, (_, _) => Task.FromResult(new QuasarTableData<Row>(served, served.Length)))
            .Add(p => p.HeaderContent, Header())
            .Add(p => p.RowTemplate, RowTemplate()));

        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("tbody tr")));
        Assert.Contains("Served", cut.Find("tbody tr").TextContent, StringComparison.Ordinal);
        Assert.Contains(capture.Messages, message => message.Contains("Items and LoadData are both set", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ServerSortedColumnNeedsOnlyASortKey()
    {
        var states = new QuasarSyncList<QuasarTableState>();

        using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.RowsPerPage, 5)
            .Add(p => p.LoadData, (state, _) =>
            {
                states.Add(state);
                return Task.FromResult(new QuasarTableData<Row>(Rows, Rows.Count));
            })
            .Add(p => p.HeaderContent, builder =>
            {
                builder.OpenComponent<QuasarTableColumn<Row>>(0);
                builder.AddAttribute(1, "Title", "Name");
                builder.AddAttribute(2, "SortKey", "name");
                builder.CloseComponent();
            })
            .Add(p => p.RowTemplate, RowTemplate()));

        await cut.WaitForAssertionAsync(() => Assert.Single(states.Snapshot()));

        cut.Find("th .quasar-table-sort").Click();

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Equal(2, states.Count);
            Assert.Equal("name", states[1].SortKey);
            Assert.False(states[1].Descending);
        });
    }

    [Fact]
    public void ColumnWithoutASelectorOrServerSortingHasNoSortButton()
    {
        // In-memory rows need a selector to sort, so a SortKey alone adds no button.
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, Rows)
            .Add(p => p.HeaderContent, builder =>
            {
                builder.OpenComponent<QuasarTableColumn<Row>>(0);
                builder.AddAttribute(1, "Title", "Name");
                builder.AddAttribute(2, "SortKey", "name");
                builder.CloseComponent();
            })
            .Add(p => p.RowTemplate, RowTemplate()));

        Assert.Empty(cut.FindAll("th .quasar-table-sort"));
    }

    [Fact]
    public async Task RemovingTheSelectorStopsSortingByIt()
    {
        var rows = new[] { new Row("b", 1), new Row("a", 2) };

        static RenderFragment Header(bool sortable) => builder =>
        {
            builder.OpenComponent<QuasarTableColumn<Row>>(0);
            builder.AddAttribute(1, "Title", "Name");
            // Passed as null, not left out: a parameter that is no longer supplied
            // keeps its previous value.
            builder.AddAttribute(2, "SortBy", sortable ? (Func<Row, object?>)(row => row.Name) : null);
            builder.CloseComponent();
        };

        using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, rows)
            .Add(p => p.HeaderContent, Header(sortable: true))
            .Add(p => p.RowTemplate, RowTemplate()));

        cut.Find("th .quasar-table-sort").Click();
        Assert.StartsWith("a", cut.FindAll("tbody tr")[0].TextContent, StringComparison.Ordinal);

        // The column loses its selector. The table drops the sort at once, without
        // waiting for another render.
        cut.Render(parameters => parameters
            .Add(p => p.Items, rows)
            .Add(p => p.HeaderContent, Header(sortable: false))
            .Add(p => p.RowTemplate, RowTemplate()));

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.StartsWith("b", cut.FindAll("tbody tr")[0].TextContent, StringComparison.Ordinal);
            // The column cannot sort any more, so its heading says nothing about a sort.
            Assert.Null(cut.Find("th").GetAttribute("aria-sort"));
        });
    }

    [Fact]
    public async Task RemovingTheSortedColumnClearsTheSort()
    {
        var rows = new[] { new Row("b", 1), new Row("a", 2) };

        static RenderFragment Header(bool withNameColumn) => builder =>
        {
            if (withNameColumn)
            {
                builder.OpenComponent<QuasarTableColumn<Row>>(0);
                builder.AddAttribute(1, "Title", "Name");
                builder.AddAttribute(2, "SortBy", (Func<Row, object?>)(row => row.Name));
                builder.CloseComponent();
            }

            builder.OpenComponent<QuasarTableColumn<Row>>(10);
            builder.AddAttribute(11, "Title", "Port");
            builder.AddAttribute(12, "SortBy", (Func<Row, object?>)(row => row.Port));
            builder.CloseComponent();
        };

        using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, rows)
            .Add(p => p.HeaderContent, Header(withNameColumn: true))
            .Add(p => p.RowTemplate, RowTemplate()));

        cut.FindAll("th .quasar-table-sort")[0].Click();
        Assert.StartsWith("a", cut.FindAll("tbody tr")[0].TextContent, StringComparison.Ordinal);

        cut.Render(parameters => parameters
            .Add(p => p.Items, rows)
            .Add(p => p.HeaderContent, Header(withNameColumn: false))
            .Add(p => p.RowTemplate, RowTemplate()));

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.StartsWith("b", cut.FindAll("tbody tr")[0].TextContent, StringComparison.Ordinal);
            Assert.Equal("none", cut.Find("th").GetAttribute("aria-sort"));
        });
    }

    [Fact]
    public async Task LoadDataIsNotAskedToSortByAColumnThatStoppedBeingSortable()
    {
        var states = new QuasarSyncList<QuasarTableState>();

        static RenderFragment Header(string? sortKey) => builder =>
        {
            builder.OpenComponent<QuasarTableColumn<Row>>(0);
            builder.AddAttribute(1, "Title", "Name");
            // Passed as null, not left out: a parameter that is no longer supplied
            // keeps its previous value.
            builder.AddAttribute(2, "SortKey", sortKey);
            builder.CloseComponent();
        };

        using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.RowsPerPage, 5)
            .Add(p => p.LoadData, (state, _) =>
            {
                states.Add(state);
                return Task.FromResult(new QuasarTableData<Row>(Rows, Rows.Count));
            })
            .Add(p => p.HeaderContent, Header("name"))
            .Add(p => p.RowTemplate, RowTemplate()));

        await cut.WaitForAssertionAsync(() => Assert.Single(states.Snapshot()));
        cut.Find("th .quasar-table-sort").Click();
        await cut.WaitForAssertionAsync(() => Assert.Equal("name", states[^1].SortKey));

        var loadsBefore = states.Count;
        cut.Render(parameters => parameters
            .Add(p => p.RowsPerPage, 5)
            .Add(p => p.LoadData, (state, _) =>
            {
                states.Add(state);
                return Task.FromResult(new QuasarTableData<Row>(Rows, Rows.Count));
            })
            .Add(p => p.HeaderContent, Header(null))
            .Add(p => p.RowTemplate, RowTemplate()));

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.True(states.Count > loadsBefore);
            Assert.Null(states[^1].SortKey);
            Assert.Equal(1, states[^1].Page);
        });
    }

    [Fact]
    public async Task SortedStateOfServerSortedColumnsFollowsTheActiveSort()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.RowsPerPage, 5)
            .Add(p => p.LoadData, (_, _) => Task.FromResult(new QuasarTableData<Row>(Rows, Rows.Count)))
            .Add(p => p.HeaderContent, builder =>
            {
                builder.OpenComponent<QuasarTableColumn<Row>>(0);
                builder.AddAttribute(1, "Title", "Name");
                builder.AddAttribute(2, "SortKey", "name");
                builder.CloseComponent();
                builder.OpenComponent<QuasarTableColumn<Row>>(10);
                builder.AddAttribute(11, "Title", "Port");
                builder.AddAttribute(12, "SortKey", "port");
                builder.CloseComponent();
            })
            .Add(p => p.RowTemplate, RowTemplate()));

        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("th .quasar-table-sort").Count));

        cut.FindAll("th .quasar-table-sort")[0].Click();
        await cut.WaitForAssertionAsync(() => Assert.Equal("ascending", cut.FindAll("th")[0].GetAttribute("aria-sort")));

        // Only the second column's button was clicked, yet the first column must no longer claim the sort.
        cut.FindAll("th .quasar-table-sort")[1].Click();
        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Equal("none", cut.FindAll("th")[0].GetAttribute("aria-sort"));
            Assert.Equal("ascending", cut.FindAll("th")[1].GetAttribute("aria-sort"));
        });
    }

    [Fact]
    public async Task ReplacingASortedColumnWithOneThatHasTheSameKeyKeepsTheSort()
    {
        var rows = new[] { new Row("b", 1), new Row("a", 2) };

        // A different sequence number makes the table create a new column and dispose the old one.
        static RenderFragment Header(bool second, string title) => builder =>
        {
            if (second)
            {
                builder.OpenComponent<QuasarTableColumn<Row>>(10);
                builder.AddAttribute(11, "Title", title);
                builder.AddAttribute(12, "SortBy", (Func<Row, object?>)(row => row.Name));
            }
            else
            {
                builder.OpenComponent<QuasarTableColumn<Row>>(0);
                builder.AddAttribute(1, "Title", "Name");
                builder.AddAttribute(2, "SortBy", (Func<Row, object?>)(row => row.Name));
            }

            builder.CloseComponent();
        };

        // Sorts the table, swaps its column for a new one titled <paramref name="newTitle"/>, and drains the dispatcher.
        async Task<IRenderedComponent<QuasarTable<Row>>> ReplaceAsync(BunitContext context, string newTitle)
        {
            var table = context.Render<QuasarTable<Row>>(parameters => parameters
                .Add(p => p.Items, rows)
                .Add(p => p.HeaderContent, Header(false, "Name"))
                .Add(p => p.RowTemplate, RowTemplate()));

            await table.Find("th .quasar-table-sort").ClickAsync();
            Assert.StartsWith("a", table.FindAll("tbody tr")[0].TextContent, StringComparison.Ordinal);

            table.Render(parameters => parameters
                .Add(p => p.Items, rows)
                .Add(p => p.HeaderContent, Header(true, newTitle))
                .Add(p => p.RowTemplate, RowTemplate()));
            table.Render(parameters => parameters
                .Add(p => p.Items, rows)
                .Add(p => p.HeaderContent, Header(true, newTitle))
                .Add(p => p.RowTemplate, RowTemplate()));

            // The table decides whether to drop the sort a few dispatcher hops after the render that removed the old column
            // (a yield, then a dispatch). The shared drain covers that step, and the positive control below is drained the same.
            await QuasarFieldClock.DrainAsync(table);

            return table;
        }

        await using var context = new BunitContext();
        using var cut = await ReplaceAsync(context, "Name");

        Assert.StartsWith("a", cut.FindAll("tbody tr")[0].TextContent, StringComparison.Ordinal);
        Assert.Equal("ascending", cut.Find("th").GetAttribute("aria-sort"));

        // Positive control with the same drain: a replacement column with a different key does lose the sort, so the drain is
        // long enough for the table to have made its decision, and "kept" above is not "not yet decided".
        using var control = await ReplaceAsync(context, "Other");
        Assert.StartsWith("b", control.FindAll("tbody tr")[0].TextContent, StringComparison.Ordinal);
        Assert.Equal("none", control.Find("th").GetAttribute("aria-sort"));
    }

    [Fact]
    public async Task LoadDataReceivesPageState()
    {
        QuasarTableState? received = null;

        using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.RowsPerPage, 5)
            .Add(p => p.LoadData, (state, _) =>
            {
                received = state;
                return Task.FromResult(new QuasarTableData<Row>(Rows, Rows.Count));
            })
            .Add(p => p.HeaderContent, Header())
            .Add(p => p.RowTemplate, RowTemplate()));

        await cut.WaitForAssertionAsync(() => Assert.Equal(3, cut.FindAll("tbody tr").Count));
        Assert.NotNull(received);
        Assert.Equal(1, received!.Value.Page);
        Assert.Equal(5, received.Value.PageSize);
    }

    [Fact]
    public async Task LoadDataShowsALoadingStateInsteadOfTheEmptyMessage()
    {
        var pending = new TaskCompletionSource<QuasarTableData<Row>>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.LoadData, async (_, _) => await pending.Task.WaitAsync(CancellationToken.None))
            .Add(p => p.EmptyContent, builder => builder.AddContent(0, "Nothing here."))
            .Add(p => p.RowTemplate, RowTemplate()));

        Assert.Equal("true", cut.Find(".quasar-table-wrap").GetAttribute("aria-busy"));
        Assert.NotNull(cut.Find(".quasar-table-progress"));
        Assert.DoesNotContain("Nothing here.", cut.Markup, StringComparison.Ordinal);

        pending.SetResult(new QuasarTableData<Row>([], 0));

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Contains("Nothing here.", cut.Markup, StringComparison.Ordinal);
            Assert.Null(cut.Find(".quasar-table-wrap").GetAttribute("aria-busy"));
        });
    }

    [Fact]
    public async Task LoadFailureShowsAnAlertAndNoRows()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.LoadData, (_, _) => throw new InvalidOperationException("boom"))
            .Add(p => p.RowTemplate, RowTemplate()));

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Contains("Could not load the table.", cut.Find("[role=alert]").TextContent, StringComparison.Ordinal);
            Assert.Empty(cut.FindAll("tbody tr"));
        });
    }

    [Fact]
    public async Task StaleLoadIsDiscarded()
    {
        var first = new TaskCompletionSource<QuasarTableData<Row>>(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<QuasarTableData<Row>>? current = null;
        var calls = 0;

        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.RowsPerPage, 1)
            .Add(p => p.HeaderContent, Header())
            .Add(p => p.RowTemplate, RowTemplate())
            .Add(p => p.LoadData, async (state, _) =>
            {
                var call = ++calls;
                if (call == 1)
                    return await first.Task.WaitAsync(CancellationToken.None);
                if (call == 2)
                    return new QuasarTableData<Row>([Rows[2]], Rows.Count);
                return await (current ?? first).Task.WaitAsync(CancellationToken.None);
            }));

        await cut.InvokeAsync(() => cut.Instance.ReloadAsync());
        await cut.WaitForAssertionAsync(() => Assert.Contains("Charlie", cut.Markup, StringComparison.Ordinal));

        first.SetResult(new QuasarTableData<Row>([Rows[0]], Rows.Count));

        // The stale load finishes within the drain, so a table that took it would show Alpha by now.
        await QuasarFieldClock.DrainAsync(cut);
        Assert.Contains("Charlie", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Alpha", cut.Markup, StringComparison.Ordinal);

        // Control: a load that is current and finishes in the same way is shown within the same drain.
        var third = new TaskCompletionSource<QuasarTableData<Row>>(TaskCreationOptions.RunContinuationsAsynchronously);
        current = third;
        var reload = cut.InvokeAsync(async () => await cut.Instance.ReloadAsync());
        third.SetResult(new QuasarTableData<Row>([Rows[1]], Rows.Count));
        await reload;
        await QuasarFieldClock.DrainAsync(cut);
        Assert.Contains("Bravo", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SwitchingFromLoadDataToItemsDropsTheServerLoadStillInFlight()
    {
        using var gate = new SemaphoreSlim(0);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = new BunitContext();
        try
        {
            var cut = context.Render<QuasarTable<Row>>(parameters => parameters
                .Add(p => p.RowTemplate, RowTemplate())
                .Add(p => p.LoadData, async (_, token) =>
                {
                    started.TrySetResult();
                    await gate.WaitAsync(token);
                    return new QuasarTableData<Row>([new Row("Server", 2)], 1);
                }));
            try
            {
                await cut.WaitForAssertionAsync(() => Assert.True(started.Task.IsCompleted));
                cut.Render(parameters => parameters
                    .Add(p => p.Items, [new Row("Local", 1)])
                    .Add(p => p.LoadData, (Func<QuasarTableState, CancellationToken, Task<QuasarTableData<Row>>>?)null)
                    .Add(p => p.RowTemplate, RowTemplate()));

                gate.Release();

                await cut.WaitForAssertionAsync(() => Assert.Contains("Local", cut.Markup, StringComparison.Ordinal));
                Assert.DoesNotContain("Server", cut.Markup, StringComparison.Ordinal);
            }
            finally
            {
                cut.Dispose();
            }
        }
        finally
        {
            await context.DisposeAsync();
        }
    }

    [Fact]
    public async Task ChangingRowsPerPageReloadsFromTheFirstPage()
    {
        var states = new QuasarSyncList<QuasarTableState>();

        using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.RowsPerPage, 2)
            .Add(p => p.RowTemplate, RowTemplate())
            .Add(p => p.LoadData, (state, _) =>
            {
                states.Add(state);
                return Task.FromResult(new QuasarTableData<Row>(Rows, Rows.Count));
            }));

        await cut.WaitForAssertionAsync(() => Assert.Single(states.Snapshot()));

        cut.Render(parameters => parameters
            .Add(p => p.RowsPerPage, 3)
            .Add(p => p.RowTemplate, RowTemplate())
            .Add(p => p.LoadData, (state, _) =>
            {
                states.Add(state);
                return Task.FromResult(new QuasarTableData<Row>(Rows, Rows.Count));
            }));

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Equal(2, states.Count);
            Assert.Equal(3, states[1].PageSize);
            Assert.Equal(1, states[1].Page);
        });
    }

    [Fact]
    public async Task LoadDataDoesNotReloadOnAnUnrelatedParentRender()
    {
        var calls = 0;

        using var context = new BunitContext();
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.RowTemplate, RowTemplate())
            .Add(p => p.LoadData, (_, _) =>
            {
                calls++;
                return Task.FromResult(new QuasarTableData<Row>(Rows, Rows.Count));
            }));

        await cut.WaitForAssertionAsync(() => Assert.Equal(1, calls));

        cut.Render(parameters => parameters
            .Add(p => p.Dense, true)
            .Add(p => p.RowTemplate, RowTemplate())
            .Add(p => p.LoadData, (_, _) =>
            {
                calls++;
                return Task.FromResult(new QuasarTableData<Row>(Rows, Rows.Count));
            }));
        await QuasarFieldClock.DrainAsync(cut);

        Assert.Equal(1, calls);

        // Control: a reload the page asks for runs the callback, and is counted within the same drain.
        await cut.InvokeAsync(() => cut.Instance.ReloadAsync());
        await QuasarFieldClock.DrainAsync(cut);
        Assert.Equal(2, calls);
    }

    private static IRenderedComponent<QuasarTable<Row>> RenderTable(
        BunitContext context,
        IReadOnlyList<Row> rows,
        int rowsPerPage) =>
        context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.Items, rows)
            .Add(p => p.RowsPerPage, rowsPerPage)
            .Add(p => p.HeaderContent, Header())
            .Add(p => p.RowTemplate, RowTemplate()));

    private static RenderFragment Header() => builder =>
    {
        builder.OpenComponent<QuasarTableColumn<Row>>(0);
        builder.AddAttribute(1, "Title", "Name");
        builder.AddAttribute(2, "SortBy", (Func<Row, object?>)(row => row.Name));
        builder.CloseComponent();
    };

    private static RenderFragment<Row> RowTemplate() => row => builder =>
    {
        builder.OpenElement(0, "td");
        builder.AddContent(1, row.Name);
        builder.CloseElement();
        builder.OpenElement(2, "td");
        builder.AddContent(3, row.Port);
        builder.CloseElement();
    };
}
