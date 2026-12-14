using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

// A row with a usable key keeps one handler for as long as it is drawn, and the handler finds the row by its key when the event
// comes; a row without one gets a handler that holds the row.
public sealed class QuasarRowHandlerCacheTests
{
    private sealed record Server(string Name, int Players);

    private static void NameColumn(RenderTreeBuilder builder)
    {
        builder.OpenComponent<QuasarTableColumn<Server>>(0);
        builder.AddAttribute(1, "Property", (System.Linq.Expressions.Expression<Func<Server, object?>>)(s => s.Name));
        builder.CloseComponent();
    }

    private static Server[] Rows(params string[] names) => names.Select((name, index) => new Server(name, index)).ToArray();

    [Fact]
    public async Task ARowWithAKeyGetsTheSameClickHandlerOnEveryRender()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var rows = Rows("alpha", "bravo");
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, rows)
            .Add(x => x.RowKey, (Func<Server, string>)(s => s.Name))
            .Add(x => x.OnRowClick, EventCallback.Factory.Create<Server>(this, _ => { }))
            .Add(x => x.HeaderContent, NameColumn));

        var first = cut.Instance.RowClickHandler(rows[0], "alpha");
        cut.Render(p => p.Add(x => x.Items, Rows("alpha", "bravo")));
        var second = cut.Instance.RowClickHandler(rows[0], "alpha");
        var other = cut.Instance.RowClickHandler(rows[1], "bravo");

        Assert.Equal(first, second);
        Assert.NotEqual(first, other);
    }

    [Fact]
    public async Task AKeyedClickHandlerPassesTheRowTheTableShowsNow()
    {
        Server? clicked = null;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Rows("alpha"))
            .Add(x => x.RowKey, (Func<Server, string>)(s => s.Name))
            .Add(x => x.OnRowClick, EventCallback.Factory.Create<Server>(this, row => clicked = row))
            .Add(x => x.HeaderContent, NameColumn));
        var handler = cut.Instance.RowClickHandler(new Server("alpha", 0), "alpha");

        cut.Render(p => p.Add(x => x.Items, new[] { new Server("alpha", 7) }));
        await cut.InvokeAsync(() => handler.InvokeAsync(EventArgs.Empty));

        Assert.Equal(7, clicked?.Players);
    }

    [Fact]
    public async Task AHandlerOfARowThatIsNoLongerDrawnIsLetGo()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var rows = Rows("alpha", "bravo");
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, rows)
            .Add(x => x.RowKey, (Func<Server, string>)(s => s.Name))
            .Add(x => x.OnRowClick, EventCallback.Factory.Create<Server>(this, _ => { }))
            .Add(x => x.HeaderContent, NameColumn));
        Assert.Equal(2, cut.FindAll("tbody tr").Count);
        var before = cut.Instance.RowClickHandler(rows[1], "bravo");

        cut.Render(p => p.Add(x => x.Items, Rows("alpha")));
        cut.Render(p => p.Add(x => x.Items, Rows("alpha", "bravo")));
        var after = cut.Instance.RowClickHandler(rows[1], "bravo");

        Assert.NotEqual(before, after);
    }

    [Fact]
    public async Task ARowWithoutAKeyGetsAHandlerThatHoldsTheRow()
    {
        Server? clicked = null;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var rows = Rows("alpha", "bravo");
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, rows)
            .Add(x => x.OnRowClick, EventCallback.Factory.Create<Server>(this, row => clicked = row))
            .Add(x => x.HeaderContent, NameColumn));

        var first = cut.Instance.RowClickHandler(rows[0], null);
        var second = cut.Instance.RowClickHandler(rows[0], null);
        await cut.InvokeAsync(() => first.InvokeAsync(EventArgs.Empty));

        Assert.NotEqual(first, second);
        Assert.Equal("alpha", clicked?.Name);
    }

    [Fact]
    public async Task ADragAndDropOnKeyedRowsMovesTheRowThatWasPicked()
    {
        var list = new List<Server>(Rows("alpha", "bravo", "charlie"));
        var moves = new List<QuasarReorderEventArgs>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, list)
            .Add(x => x.RowKey, (Func<Server, string>)(s => s.Name))
            .Add(x => x.RowReorder, true)
            .Add(x => x.OnRowReorder, EventCallback.Factory.Create<QuasarReorderEventArgs>(this, move =>
            {
                moves.Add(move);
                move.Apply(list);
            }))
            .Add(x => x.HeaderContent, NameColumn));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, cut.FindAll("tbody tr").Count));

        await cut.FindAll("tbody tr")[0].QuerySelector(".quasar-table-grip")!.DragStartAsync();
        await cut.FindAll("tbody tr")[2].DropAsync();

        Assert.Equal([new QuasarReorderEventArgs(0, 2)], moves);
        Assert.Equal(["bravo", "charlie", "alpha"], list.Select(row => row.Name).ToArray());
    }

    [Fact]
    public async Task ADragAndDropOnRowsWithoutAKeyStillMovesTheRowThatWasPicked()
    {
        var list = new List<Server>(Rows("alpha", "bravo", "charlie"));
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, list)
            .Add(x => x.RowReorder, true)
            .Add(x => x.OnRowReorder, EventCallback.Factory.Create<QuasarReorderEventArgs>(this, move => move.Apply(list)))
            .Add(x => x.HeaderContent, NameColumn));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, cut.FindAll("tbody tr").Count));

        await cut.FindAll("tbody tr")[2].QuerySelector(".quasar-table-grip")!.DragStartAsync();
        await cut.FindAll("tbody tr")[0].DropAsync();

        Assert.Equal(["charlie", "alpha", "bravo"], list.Select(row => row.Name).ToArray());
    }
}
