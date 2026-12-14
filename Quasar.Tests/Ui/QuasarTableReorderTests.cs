using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarTableReorderTests
{
    private sealed record Row(string Name, string Region, int Load);

    private static readonly Row[] Rows = [new("Alpha", "West", 30), new("Bravo", "East", 10)];

    private static void OwnedColumns(RenderTreeBuilder builder)
    {
        builder.OpenComponent<QuasarTableColumn<Row>>(0);
        builder.AddAttribute(1, "Title", "Name");
        builder.AddAttribute(2, "CellText", (Func<Row, string?>)(row => row.Name));
        builder.AddAttribute(3, "FilterBy", (Func<Row, string?>)(row => row.Name));
        builder.CloseComponent();
        builder.OpenComponent<QuasarTableColumn<Row>>(4);
        builder.AddAttribute(5, "Title", "Region");
        builder.AddAttribute(6, "CellText", (Func<Row, string?>)(row => row.Region));
        builder.AddAttribute(7, "FilterBy", (Func<Row, string?>)(row => row.Region));
        builder.CloseComponent();
        builder.OpenComponent<QuasarTableColumn<Row>>(8);
        builder.AddAttribute(9, "Title", "Load");
        builder.AddAttribute(10, "CellTemplate", (RenderFragment<Row>)(row => cell => cell.AddContent(0, "<" + row.Load.ToString(System.Globalization.CultureInfo.InvariantCulture) + ">")));
        builder.CloseComponent();
    }

    private static string[] Headings(IRenderedComponent<QuasarDataGrid<Row>> cut) =>
        cut.FindAll("thead th").Select(heading => heading.TextContent.Trim()).Where(text => text.Length > 0).ToArray();

    private static string[] FirstRow(IRenderedComponent<QuasarDataGrid<Row>> cut) =>
        cut.FindAll("tbody tr:first-child td").Select(cell => cell.TextContent).ToArray();

    private static RenderFragment RowTemplate(Row row) => builder =>
    {
        builder.OpenElement(0, "td");
        builder.AddContent(1, row.Name);
        builder.CloseElement();
    };

    [Fact]
    public async Task ColumnsThatOwnTheirCellsNeedNoRowTemplate()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.HeaderContent, OwnedColumns));

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Equal(["Name", "Region", "Load"], Headings(cut), StringComparer.Ordinal);
            Assert.Equal(["Alpha", "West", "<30>"], FirstRow(cut), StringComparer.Ordinal);
        });
    }

    [Fact]
    public async Task MovingAColumnMovesItsHeadingAndItsCells()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.HeaderContent, OwnedColumns));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, Headings(cut).Length));

        await cut.InvokeAsync(() => cut.Instance.MoveColumnAsync("Load", -1));

        Assert.Equal(["Name", "Load", "Region"], Headings(cut), StringComparer.Ordinal);
        Assert.Equal(["Alpha", "<30>", "West"], FirstRow(cut), StringComparer.Ordinal);
    }

    [Fact]
    public async Task AColumnAtAnEndStaysPut()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.HeaderContent, OwnedColumns));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, Headings(cut).Length));

        await cut.InvokeAsync(() => cut.Instance.MoveColumnAsync("Name", -1));
        await cut.InvokeAsync(() => cut.Instance.MoveColumnAsync("Load", 1));

        Assert.Equal(["Name", "Region", "Load"], Headings(cut), StringComparer.Ordinal);
    }

    // Alt and the arrow is raised by quasar-ui.js as a move event on the heading; the heading has no key handler of its own,
    // so a key typed in a filter box inside it never reaches the server.
    [Fact]
    public async Task AltArrowOnAHeadingMovesItsColumn()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.HeaderContent, OwnedColumns));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, Headings(cut).Length));

        await cut.FindAll("thead th")[0].TriggerEventAsync("onquasarmovecolumnright", EventArgs.Empty);

        Assert.Equal(["Region", "Name", "Load"], Headings(cut), StringComparer.Ordinal);
    }

    // An arrow without Alt is not a move: the heading keeps no key handler, and the page script raises the move event only
    // for Alt and an arrow.
    [Fact]
    public async Task ArrowKeysWithoutAltDoNotMoveAnything()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.HeaderContent, OwnedColumns));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, Headings(cut).Length));

        Assert.DoesNotContain("blazor:onkeydown", cut.FindAll("thead th")[0].OuterHtml, StringComparison.Ordinal);

        Assert.Equal(["Name", "Region", "Load"], Headings(cut), StringComparer.Ordinal);
    }

    [Fact]
    public async Task TheColumnMenuHasMoveButtonsForEveryColumn()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.ColumnChooser, true)
            .Add(x => x.HeaderContent, OwnedColumns));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("button[aria-label='Move Region later']")));

        await cut.Find("button[aria-label='Move Region later']").ClickAsync();

        Assert.Equal(["Name", "Load", "Region"], Headings(cut), StringComparer.Ordinal);
    }

    [Fact]
    public async Task TheOrderIsSavedAndRestoredWithTheStateKey()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.StateKey, "owned")
            .Add(x => x.HeaderContent, OwnedColumns));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, Headings(cut).Length));

        await cut.InvokeAsync(() => cut.Instance.MoveColumnAsync("Load", -1));
        await cut.InvokeAsync(() => cut.Instance.MoveColumnAsync("Load", -1));

        var write = context.JSInterop.Invocations.Last(call => call.Identifier == "quasarUi.writeLocal");
        Assert.Contains("\"order\":[\"Load\",\"Name\",\"Region\"]", (string)write.Arguments[1]!, StringComparison.Ordinal);

        await using var second = new BunitContext();
        second.JSInterop.Mode = JSRuntimeMode.Loose;
        using var read = second.JSInterop.Setup<string?>("quasarUi.readLocal", "quasar-table:owned");
        read.SetResult("{\"order\":[\"Region\",\"Load\",\"Name\",\"Unknown\"]}");
        using var restored = second.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.StateKey, "owned")
            .Add(x => x.HeaderContent, OwnedColumns));

        await restored.WaitForAssertionAsync(() =>
            Assert.Equal(["Region", "Load", "Name"], Headings(restored), StringComparer.Ordinal));
    }

    [Fact]
    public async Task ATableThatWritesItsOwnCellsCannotMoveColumns()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.ColumnChooser, true)
            .Add(x => x.RowTemplate, RowTemplate)
            .Add(x => x.HeaderContent, builder =>
            {
                builder.OpenComponent<QuasarTableColumn<Row>>(0);
                builder.AddAttribute(1, "Title", "Name");
                builder.CloseComponent();
                builder.OpenComponent<QuasarTableColumn<Row>>(2);
                builder.AddAttribute(3, "Title", "Region");
                builder.CloseComponent();
            }));

        Assert.False(cut.Instance.OwnsColumns);
        Assert.Empty(cut.FindAll(".quasar-table-move"));

        // Two columns, so a move would change the order if it were allowed.
        await cut.InvokeAsync(() => cut.Instance.MoveColumnAsync("Name", 1));
        Assert.Equal(["Name", "Region"], Headings(cut), StringComparer.Ordinal);
    }

    private static RenderFragment CapturingColumn(string suffix) => builder =>
    {
        builder.OpenComponent<QuasarTableColumn<Row>>(0);
        builder.AddAttribute(1, "Title", "Name");
        builder.AddAttribute(2, "CellText", (Func<Row, string?>)(row => row.Name + suffix));
        builder.CloseComponent();
    };

    [Fact]
    public async Task ACellThatCapturesALocalShowsTheNewValueOnTheSameRedraw()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.HeaderContent, CapturingColumn("-one")));
        await cut.WaitForAssertionAsync(() => Assert.Equal(["Alpha-one"], FirstRow(cut), StringComparer.Ordinal));

        cut.Render(p => p.Add(x => x.HeaderContent, CapturingColumn("-two")));

        Assert.Equal(["Alpha-two"], FirstRow(cut), StringComparer.Ordinal);
    }

    [Fact]
    public async Task ReorderableFalseTurnsMovingOff()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.Reorderable, false)
            .Add(x => x.HeaderContent, OwnedColumns));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, Headings(cut).Length));

        await cut.InvokeAsync(() => cut.Instance.MoveColumnAsync("Load", -1));

        Assert.Equal(["Name", "Region", "Load"], Headings(cut), StringComparer.Ordinal);
    }
}
