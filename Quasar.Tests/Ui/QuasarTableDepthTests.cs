using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarTableDepthTests
{
    private sealed record Row(string Name, string Group, int Load);

    private static readonly Row[] Rows =
    [
        new("Alpha", "West", 30), new("Bravo", "East", 10), new("Charlie", "West", 10), new("Delta", "East", 20),
    ];

    private static void Header(RenderTreeBuilder builder)
    {
        builder.OpenComponent<QuasarTableColumn<Row>>(0);
        builder.AddAttribute(1, "Title", "Name");
        builder.AddAttribute(2, "SortBy", (Func<Row, object?>)(row => row.Name));
        builder.CloseComponent();
        builder.OpenComponent<QuasarTableColumn<Row>>(3);
        builder.AddAttribute(4, "Title", "Load");
        builder.AddAttribute(5, "SortBy", (Func<Row, object?>)(row => row.Load));
        builder.CloseComponent();
    }

    private static RenderFragment RowTemplate(Row row) => builder =>
    {
        builder.OpenElement(0, "td");
        builder.AddContent(1, row.Name);
        builder.CloseElement();
        builder.OpenElement(2, "td");
        builder.AddContent(3, row.Load);
        builder.CloseElement();
    };

    private static IEnumerable<string> Names(IRenderedComponent<QuasarDataGrid<Row>> cut) =>
        cut.FindAll("tbody tr:not(.quasar-table-group) td:first-child").Select(cell => cell.TextContent);

    [Fact]
    public void FooterRowSitsUnderTheBody()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.HeaderContent, Header)
            .Add(x => x.RowTemplate, RowTemplate)
            .Add(x => x.FooterContent, builder => builder.AddMarkupContent(0, "<td>Total</td><td>70</td>")));

        var cells = cut.FindAll("tfoot .quasar-table-foot td").Select(cell => cell.TextContent).ToArray();
        Assert.Equal(["Total", "70"], cells, StringComparer.Ordinal);
    }

    [Fact]
    public void GroupByPutsEachGroupUnderOneHeading()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.GroupBy, row => row.Group)
            .Add(x => x.HeaderContent, Header)
            .Add(x => x.RowTemplate, RowTemplate));

        var headings = cut.FindAll("tr.quasar-table-group th").Select(cell => cell.TextContent).ToArray();
        Assert.Equal(["East", "West"], headings, StringComparer.Ordinal);
        Assert.All(cut.FindAll("tr.quasar-table-group th"), heading => Assert.Equal("true", heading.GetAttribute("data-quasar-span")));
        Assert.Equal(["Bravo", "Delta", "Alpha", "Charlie"], Names(cut).ToArray(), StringComparer.Ordinal);
    }

    [Fact]
    public async Task ShiftClickAddsASecondSortColumn()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.HeaderContent, Header)
            .Add(x => x.RowTemplate, RowTemplate));

        await cut.FindAll("th button.quasar-table-sort")[1].ClickAsync();
        Assert.Equal(["Bravo", "Charlie", "Delta", "Alpha"], Names(cut).ToArray(), StringComparer.Ordinal);

        await cut.FindAll("th button.quasar-table-sort")[0].ClickAsync(new MouseEventArgs { ShiftKey = true });

        // The data already sorts in this order with a name tie-break, so the rank text is what proves the second column.
        Assert.Equal("2▲", cut.FindAll("th")[0].QuerySelector(".quasar-table-rank")!.TextContent);

        await cut.FindAll("th button.quasar-table-sort")[0].ClickAsync(new MouseEventArgs { ShiftKey = true });
        await cut.FindAll("th button.quasar-table-sort")[0].ClickAsync(new MouseEventArgs { ShiftKey = true });

        Assert.Empty(cut.FindAll(".quasar-table-rank"));
    }

    [Fact]
    public async Task ThePrimarySortKeepsItsMeaningWhenAnotherColumnBreaksTies()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.HeaderContent, Header)
            .Add(x => x.RowTemplate, RowTemplate));

        // Sort by load, then by name inside equal loads: Bravo and Charlie both have 10.
        await cut.FindAll("th button.quasar-table-sort")[1].ClickAsync();
        await cut.FindAll("th button.quasar-table-sort")[0].ClickAsync(new MouseEventArgs { ShiftKey = true });
        await cut.FindAll("th button.quasar-table-sort")[0].ClickAsync(new MouseEventArgs { ShiftKey = true });

        Assert.Equal(["Charlie", "Bravo", "Delta", "Alpha"], Names(cut).ToArray(), StringComparer.Ordinal);
    }

    [Fact]
    public async Task EditTemplateReplacesTheRowAndEscapeEndsTheEdit()
    {
        Row? edited = null;
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.HeaderContent, Header)
            .Add(x => x.RowTemplate, RowTemplate)
            .Add(x => x.EditTemplate, row => builder =>
            {
                builder.OpenElement(0, "td");
                builder.AddAttribute(1, "colspan", "2");
                builder.AddContent(2, "Editing " + row.Name);
                builder.CloseElement();
            })
            .Add(x => x.EditedItemChanged, EventCallback.Factory.Create<Row?>(this, next => edited = next)));

        await cut.InvokeAsync(() => cut.Instance.BeginEditAsync(Rows[1]));
        Assert.Contains("Editing Bravo", cut.Markup, StringComparison.Ordinal);
        Assert.Equal(Rows[1], edited);

        await cut.Find("tr:has(td[colspan])").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });

        Assert.DoesNotContain("Editing", cut.Markup, StringComparison.Ordinal);
        Assert.Null(edited);
    }

    [Fact]
    public void OnlyAnEditedRowListensForKeys()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.HeaderContent, Header)
            .Add(x => x.RowTemplate, RowTemplate)
            .Add(x => x.EditTemplate, row => builder => builder.AddContent(0, row.Name)));

        Assert.DoesNotContain("blazor:onkeydown", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void ResizableTablesGetAHandleOnEveryHeading()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.Resizable, true)
            .Add(x => x.HeaderContent, Header)
            .Add(x => x.RowTemplate, RowTemplate));

        var handles = cut.FindAll(".quasar-table-resize");
        Assert.Equal(2, handles.Count);
        Assert.Equal("Resize Name column", handles[0].GetAttribute("aria-label"));
        Assert.Equal("BUTTON", handles[0].TagName);
    }

    [Fact]
    public void TablesWithoutResizeHaveNoHandles()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.HeaderContent, Header)
            .Add(x => x.RowTemplate, RowTemplate));

        Assert.Empty(cut.FindAll(".quasar-table-resize"));
    }

    [Fact]
    public async Task SortStateCarriesTheSecondaryOrderToLoadData()
    {
        QuasarTableState? last = null;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.LoadData, (state, _) =>
            {
                last = state;
                return Task.FromResult(new QuasarTableData<Row>(Rows, Rows.Length));
            })
            .Add(x => x.HeaderContent, Header)
            .Add(x => x.RowTemplate, RowTemplate));
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("thead button.quasar-table-sort").Count));

        // Name first, then Load held with Shift as the tie-breaker.
        await cut.FindAll("thead button.quasar-table-sort")[0].ClickAsync();
        await cut.FindAll("thead button.quasar-table-sort")[1].ClickAsync(new MouseEventArgs { ShiftKey = true });

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Equal("Name", last?.SortKey);
            Assert.Equal(new QuasarSortKey("Load", false), Assert.Single(last!.Value.AlsoSortBy!));
        });
    }
}
