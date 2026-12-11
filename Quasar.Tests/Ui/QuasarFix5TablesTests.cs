using System.Globalization;
using System.Linq.Expressions;
using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

// The table family: the first-render warning, the heading row of a partly grouped table, a load that returns no list, a sort
// selector that changes, how often RowKey is asked, the grid's copy feedback and row-move focus, and the compare table's texts.
public sealed class QuasarFix5TablesTests
{
    private sealed record Row(string Name, int Load, string Status);

    private static readonly Row[] Rows = [new("Alpha", 3, "z"), new("Bravo", 1, "y"), new("Charlie", 2, "x")];

    private const string NothingDraws = "nothing draws their cells";

    private static BunitContext Loose()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    private static void PropertyColumns(RenderTreeBuilder builder)
    {
        builder.OpenComponent<QuasarTableColumn<Row>>(0);
        builder.AddAttribute(1, "Property", (Expression<Func<Row, object?>>)(row => row.Name));
        builder.CloseComponent();
        builder.OpenComponent<QuasarTableColumn<Row>>(2);
        builder.AddAttribute(3, "Property", (Expression<Func<Row, object?>>)(row => row.Load));
        builder.CloseComponent();
    }

    private static void TextColumns(RenderTreeBuilder builder)
    {
        builder.OpenComponent<QuasarTableColumn<Row>>(0);
        builder.AddAttribute(1, "Title", "Name");
        builder.AddAttribute(2, "CellText", (Func<Row, string?>)(row => row.Name));
        builder.CloseComponent();
    }

    // ---- the warning that nothing draws the cells is written after the columns have registered ----

    [Fact]
    public async Task ATableWithPropertyColumnsDoesNotWarnThatNothingDrawsItsCells()
    {
        using var capture = new QuasarTraceCapture();
        await using var context = Loose();
        using var cut = context.Render<QuasarTable<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.HeaderContent, PropertyColumns));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, cut.FindAll("tbody tr").Count));
        await QuasarFieldClock.DrainAsync(cut);

        Assert.DoesNotContain(capture.Messages, message => message.Contains(NothingDraws, StringComparison.Ordinal));

        // Control: a column with no cell leaves the body empty, and the same table then says so.
        using var empty = context.Render<QuasarTable<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.HeaderContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<QuasarTableColumn<Row>>(0);
                builder.AddAttribute(1, "Title", "Name");
                builder.CloseComponent();
            })));
        await empty.WaitForAssertionAsync(() => Assert.Contains(capture.Messages, message => message.Contains(NothingDraws, StringComparison.Ordinal)));
    }

    // ---- columns outside every group have no group heading to draw ----

    [Fact]
    public async Task AColumnOutsideEveryGroupGetsACellAndNotAnEmptyColumnHeading()
    {
        await using var context = Loose();
        using var cut = context.Render<QuasarTable<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.HeaderContent, (RenderFragment)(builder =>
            {
                TextColumns(builder);
                builder.OpenComponent<QuasarTableColumnGroup>(10);
                builder.AddAttribute(11, "Title", "Usage");
                builder.AddAttribute(12, "ChildContent", (RenderFragment)(inner =>
                {
                    inner.OpenComponent<QuasarTableColumn<Row>>(0);
                    inner.AddAttribute(1, "Title", "Load");
                    inner.AddAttribute(2, "CellText", (Func<Row, string?>)(row => row.Load.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                    inner.CloseComponent();
                }));
                builder.CloseComponent();
            })));

        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("tr.quasar-table-groups")));
        var row = cut.Find("tr.quasar-table-groups");

        var heading = Assert.Single(row.QuerySelectorAll("th"));
        Assert.Equal("colgroup", heading.GetAttribute("scope"));
        Assert.Equal("Usage", heading.TextContent.Trim());
        var spacer = Assert.Single(row.QuerySelectorAll("td.quasar-table-groupheading"));
        Assert.Equal("1", spacer.GetAttribute("colspan"));
        Assert.Equal(string.Empty, spacer.TextContent.Trim());
    }

    // ---- a load that returns no list shows no rows and is logged, and the render does not throw ----

    [Fact]
    public async Task ALoadThatReturnsNoListShowsNoRowsAndWritesOneWarning()
    {
        using var capture = new QuasarTraceCapture();
        await using var context = Loose();
        using var cut = context.Render<QuasarTable<Row>>(p => p
            .Add(x => x.HeaderContent, TextColumns)
            .Add(x => x.LoadData, (_, _) => Task.FromResult(
                JsonSerializer.Deserialize<QuasarTableData<Row>>("{\"Items\":null,\"TotalItems\":0}") ?? throw new InvalidOperationException())));

        await cut.WaitForAssertionAsync(() => Assert.Contains(capture.Messages, message => message.Contains("returned no list of rows", StringComparison.Ordinal)));
        await QuasarFieldClock.DrainAsync(cut);

        Assert.Empty(cut.FindAll("tbody tr"));
        Assert.Single(capture.Messages, message => message.Contains("returned no list of rows", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AWindowedLoadThatReturnsNoListShowsNoRowsAndWritesOneWarning()
    {
        using var capture = new QuasarTraceCapture();
        await using var context = Loose();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.HeaderContent, TextColumns)
            .Add(x => x.Virtualize, true)
            .Add(x => x.Height, "400px")
            .Add(x => x.RowHeight, 40)
            .Add(x => x.LoadData, (_, _) => Task.FromResult(
                JsonSerializer.Deserialize<QuasarTableData<Row>>("{\"Items\":null,\"TotalItems\":0}") ?? throw new InvalidOperationException())));

        await cut.WaitForAssertionAsync(() => Assert.Contains(capture.Messages, message => message.Contains("returned no list of rows", StringComparison.Ordinal)));
        await QuasarFieldClock.DrainAsync(cut);

        Assert.Empty(cut.FindAll("tbody tr[data-quasar-win-index]"));
        Assert.Single(capture.Messages, message => message.Contains("returned no list of rows", StringComparison.Ordinal));
    }

    // ---- a sort selector that changes orders the rows in the render that carries it ----

    [Fact]
    public async Task ASortSelectorThatChangesOrdersTheRowsAtOnce()
    {
        // The input order is not the Name order, so the first click below has something to change.
        Row[] unsorted = [new("Charlie", 2, "z"), new("Alpha", 3, "y"), new("Bravo", 1, "x")];
        await using var context = Loose();
        Func<Row, object?> selector = row => row.Name;
        using var cut = context.Render<QuasarTable<Row>>(p => p
            .Add(x => x.Items, unsorted)
            .Add(x => x.HeaderContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<QuasarTableColumn<Row>>(0);
                builder.AddAttribute(1, "Title", "Name");
                builder.AddAttribute(2, "CellText", (Func<Row, string?>)(row => row.Name));
                builder.AddAttribute(3, "SortBy", selector);
                builder.CloseComponent();
            })));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, cut.FindAll("tbody tr").Count));
        Assert.Equal(["Charlie", "Alpha", "Bravo"], Names(cut));
        await cut.Find("thead button.quasar-table-sort").ClickAsync();
        Assert.Equal(["Alpha", "Bravo", "Charlie"], Names(cut));

        selector = row => row.Status;
        cut.Render(p => p.Add(x => x.Class, "again"));

        await cut.WaitForAssertionAsync(() => Assert.Equal(["Bravo", "Alpha", "Charlie"], Names(cut)));
    }

    private static string[] Names(IRenderedComponent<QuasarTable<Row>> cut) =>
        [.. cut.FindAll("tbody tr").Select(row => row.QuerySelector("td")!.TextContent.Trim())];

    // ---- RowKey is asked once for each row to draw it, and once more for the select-all box ----

    [Theory]
    [InlineData(QuasarTableSelectionMode.None, 10)]
    [InlineData(QuasarTableSelectionMode.Single, 10)]
    [InlineData(QuasarTableSelectionMode.Multiple, 20)]
    public async Task ARenderAsksRowKeyOnceForEachRowAndOnceForTheSelectAllBox(QuasarTableSelectionMode mode, int expected)
    {
        var rows = Enumerable.Range(0, 10).Select(i => new Row("r" + i.ToString(CultureInfo.InvariantCulture), i, "s")).ToArray();
        var asked = 0;
        await using var context = Loose();
        using var cut = context.Render<QuasarTable<Row>>(p => p
            .Add(x => x.Items, rows)
            .Add(x => x.SelectionMode, mode)
            .Add(x => x.RowKey, row =>
            {
                Interlocked.Increment(ref asked);
                return row.Name;
            })
            .Add(x => x.HeaderContent, TextColumns));
        await cut.WaitForAssertionAsync(() => Assert.Equal(10, cut.FindAll("tbody tr").Count));
        await QuasarFieldClock.DrainAsync(cut);

        Volatile.Write(ref asked, 0);
        cut.Render(p => p.Add(x => x.Class, "again"));
        await QuasarFieldClock.DrainAsync(cut);

        Assert.Equal(expected, Volatile.Read(ref asked));
    }

    // ---- the grid's copy tells the user when it did not copy ----

    private static string Said(IRenderedComponent<QuasarDataGrid<Row>> cut) => cut.Find("div[role=status]").TextContent;

    [Fact]
    public async Task CopyThatTheBrowserRefusesIsSaidAndCopyThatWorksIsSaid()
    {
        await using var context = Loose();
        using var clipboard = context.JSInterop.Setup<bool>("quasarUi.copyText", _ => true);
        clipboard.SetResult(false);
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.CopyRows, true)
            .Add(x => x.HeaderContent, TextColumns));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, cut.FindAll("tbody tr").Count));

        await cut.FindAll("button").First(button => button.TextContent.Contains("Copy", StringComparison.Ordinal)).ClickAsync();
        Assert.Contains("could not be copied", Said(cut), StringComparison.Ordinal);
        Assert.Contains("could not be copied", cut.Find(".quasar-table-copystatus").TextContent, StringComparison.Ordinal);

        clipboard.SetResult(true);
        await cut.FindAll("button").First(button => button.TextContent.Contains("Copy", StringComparison.Ordinal)).ClickAsync();
        Assert.Contains("Rows copied: 3", Said(cut), StringComparison.Ordinal);
        Assert.Equal("Rows copied: 3", cut.Find(".quasar-table-copystatus").TextContent);
        Assert.Equal("true", cut.Find(".quasar-table-copystatus").GetAttribute("aria-hidden"));
    }

    [Fact]
    public async Task CopyThatThrowsInTheBrowserIsSaid()
    {
        await using var context = Loose();
        using var clipboard = context.JSInterop.Setup<bool>("quasarUi.copyText", _ => true);
        clipboard.SetException(new JSException("denied"));
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.CopyRows, true)
            .Add(x => x.HeaderContent, TextColumns));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, cut.FindAll("tbody tr").Count));

        await cut.FindAll("button").First(button => button.TextContent.Contains("Copy", StringComparison.Ordinal)).ClickAsync();

        Assert.Contains("could not be copied", Said(cut), StringComparison.Ordinal);
    }

    // ---- focus follows a moved row only when the page applied the move ----

    private static IReadOnlyList<string> RowButtonFocuses(BunitContext context) =>
    [
        .. context.JSInterop.Invocations
            .Where(call => call.Identifier == "quasarUi.focus" && call.Arguments.Count > 0 && call.Arguments[0] is string id && id.Contains("quasar-table-rows-", StringComparison.Ordinal))
            .Select(call => (string)call.Arguments[0]!),
    ];

    private static IRenderedComponent<QuasarDataGrid<Row>> RenderMovable(BunitContext context, List<Row> rows, Func<QuasarReorderEventArgs, Task> onMove) =>
        context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, rows)
            .Add(x => x.RowReorder, true)
            .Add(x => x.OnRowReorder, EventCallback.Factory.Create<QuasarReorderEventArgs>(onMove.Target ?? new object(), onMove))
            .Add(x => x.HeaderContent, TextColumns));

    private static Task ClickMoveDownOfFirstRow(IRenderedComponent<QuasarDataGrid<Row>> cut) =>
        cut.FindAll("tbody tr")[0].QuerySelectorAll("button.quasar-table-move")[1].ClickAsync();

    [Fact]
    public async Task AMoveTheHandlerAppliedMovesFocusToTheMovedRowsButton()
    {
        var rows = new List<Row>(Rows);
        await using var context = Loose();
        using var cut = RenderMovable(context, rows, move =>
        {
            move.Apply(rows);
            return Task.CompletedTask;
        });
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, cut.FindAll("tbody tr").Count));

        await ClickMoveDownOfFirstRow(cut);

        await cut.WaitForAssertionAsync(() => Assert.Single(RowButtonFocuses(context)));
        Assert.EndsWith("-down-1", RowButtonFocuses(context)[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMoveTheHandlerDidNotApplyDoesNotMoveFocus()
    {
        var rows = new List<Row>(Rows);
        var raised = 0;
        await using var context = Loose();
        using var cut = RenderMovable(context, rows, _ =>
        {
            Interlocked.Increment(ref raised);
            return Task.CompletedTask;
        });
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, cut.FindAll("tbody tr").Count));

        await ClickMoveDownOfFirstRow(cut);
        cut.Render(p => p.Add(x => x.Class, "again"));
        await QuasarFieldClock.DrainAsync(cut);

        Assert.Equal(1, raised);
        Assert.Empty(RowButtonFocuses(context));
    }

    [Fact]
    public async Task AMoveHandlerThatThrewDoesNotMoveFocusAtTheNextRender()
    {
        var rows = new List<Row>(Rows);
        var raised = 0;
        await using var context = Loose();
        using var cut = RenderMovable(context, rows, _ =>
        {
            Interlocked.Increment(ref raised);
            throw new InvalidOperationException("refused");
        });
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, cut.FindAll("tbody tr").Count));

        await Record.ExceptionAsync(() => ClickMoveDownOfFirstRow(cut));
        cut.Render(p => p.Add(x => x.Class, "again"));
        await QuasarFieldClock.DrainAsync(cut);

        Assert.Equal(1, raised);
        Assert.Empty(RowButtonFocuses(context));
    }

    // ---- the compare table's per-record texts ----

    [Fact]
    public async Task TheCompareTableWarnsForAnIgnoredInheritedMoveLabel()
    {
        await using var context = Loose();
        using var capture = new QuasarLogCapture();
        context.Services.GetRequiredService<ILoggerFactory>().AddProvider(capture);
        using var cut = context.Render<QuasarCompareTable<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.MoveRowUpLabel, "Move {0} earlier"));

        await cut.WaitForAssertionAsync(() =>
            Assert.Contains(capture.Entries, entry => entry.Message.Contains("MoveRowUpLabel", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TheCompareTableNamesEachRecordsSelectionBoxAndMoveButtons()
    {
        var rows = new List<Row>(Rows);
        await using var context = Loose();
        using var cut = context.Render<QuasarCompareTable<Row>>(p => p
            .Add(x => x.Items, rows)
            .Add(x => x.RowLabel, row => row.Name)
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple)
            .Add(x => x.RowReorder, true)
            .Add(x => x.OnRowReorder, EventCallback.Factory.Create<QuasarReorderEventArgs>(this, move => move.Apply(rows)))
            .Add(x => x.HeaderContent, TextColumns));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, cut.FindAll("thead th[scope=col] input[type=checkbox][aria-label^='Select row ']").Count));

        Assert.Equal<IEnumerable<string?>>(["Select row Alpha", "Select row Bravo", "Select row Charlie"],
            cut.FindAll("thead th[scope=col] input[type=checkbox][aria-label^='Select row ']").Select(box => box.GetAttribute("aria-label")));
        var moves = cut.FindAll("thead th button.quasar-table-move").Select(button => button.GetAttribute("aria-label")).ToArray();
        Assert.Equal<IEnumerable<string?>>(["Move Alpha earlier", "Move Alpha later", "Move Bravo earlier", "Move Bravo later", "Move Charlie earlier", "Move Charlie later"], moves);
        Assert.Equal("Move Bravo later", cut.FindAll("thead th button.quasar-table-move")[3].GetAttribute("title"));
    }
}
