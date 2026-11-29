using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

// A table whose rows come back as new objects with the same sort and filter values keeps the order the last pass found and shows the
// new objects; whatever else changes, it gives the rows the full pass would give.
public sealed class QuasarLocalPassTests
{
    private sealed record Row(string Name, int Players, string Note);

    private static void Columns(RenderTreeBuilder builder)
    {
        builder.OpenComponent<QuasarTableColumn<Row>>(0);
        builder.AddAttribute(1, "Property", (System.Linq.Expressions.Expression<Func<Row, object?>>)(row => row.Name));
        builder.CloseComponent();
        builder.OpenComponent<QuasarTableColumn<Row>>(2);
        builder.AddAttribute(3, "Property", (System.Linq.Expressions.Expression<Func<Row, object?>>)(row => row.Players));
        builder.CloseComponent();
        builder.OpenComponent<QuasarTableColumn<Row>>(4);
        builder.AddAttribute(5, "CellText", (Func<Row, string?>)(row => row.Note));
        builder.AddAttribute(6, "Title", "Note");
        builder.CloseComponent();
    }

    private const int PageSize = 8;

    private static string[][] Cells(IRenderedComponent<QuasarDataGrid<Row>> cut) =>
        cut.FindAll("tbody tr").Select(row => row.QuerySelectorAll("td").Select(cell => cell.TextContent.Trim()).ToArray()).ToArray();

    private static async Task<IRenderedComponent<QuasarDataGrid<Row>>> SortedByPlayersAsync(BunitContext context, IReadOnlyList<Row> rows)
    {
        var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, rows)
            .Add(x => x.RowsPerPage, PageSize)
            .Add(x => x.HeaderContent, Columns));
        await cut.WaitForAssertionAsync(() => Assert.Equal(Math.Min(rows.Count, PageSize), cut.FindAll("tbody tr").Count));
        await cut.FindAll("thead button.quasar-table-sort")[1].ClickAsync();
        return cut;
    }

    [Fact]
    public async Task NewObjectsWithTheSameSortValuesShowTheirOwnOtherValuesInTheSameOrder()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = await SortedByPlayersAsync(context, [new("a", 30, "old-a"), new("b", 10, "old-b"), new("c", 20, "old-c")]);
        var before = Cells(cut);

        cut.Render(p => p.Add(x => x.Items, new Row[] { new("a", 30, "new-a"), new("b", 10, "new-b"), new("c", 20, "new-c") }));

        var after = Cells(cut);
        Assert.Equal(before.Select(row => row[0]), after.Select(row => row[0]));
        Assert.Equal(["new-b", "new-c", "new-a"], after.Select(row => row[2]));
    }

    [Fact]
    public async Task AChangedSortValueMovesTheRow()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = await SortedByPlayersAsync(context, [new("a", 30, ""), new("b", 10, ""), new("c", 20, "")]);

        cut.Render(p => p.Add(x => x.Items, new Row[] { new("a", 5, ""), new("b", 10, ""), new("c", 20, "") }));

        Assert.Equal(["a", "b", "c"], Cells(cut).Select(row => row[0]));
    }

    [Fact]
    public async Task ANewListWithOtherRowsGivesWhatAFreshTableGives()
    {
        var random = new Random(20261129);
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var rows = Enumerable.Range(0, 12).Select(i => new Row("r" + i, random.Next(0, 6), "n" + i)).ToList();
        using var running = await SortedByPlayersAsync(context, rows.ToArray());

        for (var step = 0; step < 40; step++)
        {
            // Every step gives new objects; some steps also change a sort value, drop, add or reorder rows.
            switch (random.Next(5))
            {
                case 0 when rows.Count > 2:
                    rows.RemoveAt(random.Next(rows.Count));
                    break;
                case 1:
                    rows.Add(new Row("x" + step, random.Next(0, 6), "added"));
                    break;
                case 2:
                    var at = random.Next(rows.Count);
                    rows[at] = rows[at] with { Players = random.Next(0, 6) };
                    break;
                case 3:
                    var first = random.Next(rows.Count);
                    var second = random.Next(rows.Count);
                    (rows[first], rows[second]) = (rows[second], rows[first]);
                    break;
            }

            rows = rows.Select(row => row with { Note = "step" + step }).ToList();
            running.Render(p => p.Add(x => x.Items, rows.ToArray()));

            using var fresh = await SortedByPlayersAsync(context, rows.ToArray());
            Assert.Equal(Cells(fresh), Cells(running));
        }
    }
}
