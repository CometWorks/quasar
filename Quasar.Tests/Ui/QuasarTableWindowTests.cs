using System.Globalization;
using System.Linq.Expressions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

// The windows onto long lists, the saved view, row moving across pages and the other things the other table tests do not cover.
public sealed class QuasarTableWindowTests
{
    private enum Kind
    {
        Alpha,
        Beta,
    }

    private sealed record Server(string Name, int Load, decimal Price, Kind Kind);

    private static Server[] Many(int count) =>
        [.. Enumerable.Range(0, count).Select(index => new Server("S" + index.ToString(CultureInfo.InvariantCulture), index, index, Kind.Alpha))];

    private sealed record Col(Expression<Func<Server, object?>> Property, params (string Name, object? Value)[] Extra);

    private static RenderFragment Columns(params Col[] columns) => builder =>
    {
        foreach (var column in columns)
        {
            builder.OpenComponent<QuasarTableColumn<Server>>(0);
            builder.AddAttribute(1, "Property", column.Property);
            foreach (var (name, value) in column.Extra)
                builder.AddAttribute(2, name, value);
            builder.CloseComponent();
        }
    };

    private static BunitContext Context()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    private static readonly Col[] NameAndLoad = [new Col(s => s.Name), new Col(s => s.Load)];

    private static string PxOf(IRenderedComponent<QuasarDataGrid<Server>> cut, int spacer) =>
        cut.FindAll("tbody tr.quasar-window-spacer td")[spacer].GetAttribute("style")!;

    // ---- Windows ----

    [Fact]
    public async Task AWindowFollowsAScrollTheBrowserReports()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Many(2000))
            .Add(x => x.Virtualize, true)
            .Add(x => x.Height, "400px")
            .Add(x => x.RowHeight, 40)
            .Add(x => x.HeaderContent, Columns(NameAndLoad)));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("tbody tr[data-quasar-win-index]")));

        await cut.InvokeAsync(() => cut.Instance.HandleScrollAsync(40000, 400));

        // 40,000 pixels of 40-pixel rows is row 1,000, with six more drawn on each side.
        Assert.Equal(994, cut.Instance.Window.First);
        var rows = cut.FindAll("tbody tr[data-quasar-win-index]");
        Assert.InRange(rows.Count, 15, 30);
        Assert.Equal("994", rows[0].GetAttribute("data-quasar-win-index"));
        Assert.Equal("S994", rows[0].QuerySelector("td")!.TextContent.Trim());
        Assert.Contains("height:39760px", PxOf(cut, 0), StringComparison.Ordinal);
        Assert.Equal("true", cut.FindAll("tbody tr.quasar-window-spacer td")[0].GetAttribute("data-quasar-span"));
    }

    [Fact]
    public async Task AContainerThatReportsTheSizeOfTheWholeListCannotMakeEveryRowDraw()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Many(5000))
            .Add(x => x.Virtualize, true)
            .Add(x => x.HeaderContent, Columns(NameAndLoad)));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("tbody tr[data-quasar-win-index]")));

        await cut.InvokeAsync(() => cut.Instance.HandleScrollAsync(0, 5_000_000));

        Assert.InRange(cut.FindAll("tbody tr[data-quasar-win-index]").Count, 100, 500);
    }

    [Fact]
    public async Task AWindowWithoutAHeightGetsABoxToScrollIn()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Many(100))
            .Add(x => x.Virtualize, true)
            .Add(x => x.HeaderContent, Columns(NameAndLoad)));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("tbody tr[data-quasar-win-index]")));

        Assert.Contains("max-height", cut.Find(".quasar-table-viewport").GetAttribute("style"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWindowedGridHasNoSelectAll()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Many(100))
            .Add(x => x.Virtualize, true)
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple)
            .Add(x => x.HeaderContent, Columns(NameAndLoad)));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("tbody tr[data-quasar-win-index]")));

        Assert.Empty(cut.FindAll("thead input[type=checkbox]"));
        Assert.NotEmpty(cut.FindAll("tbody input[type=checkbox]"));
    }

    [Fact]
    public async Task ASortOnAServerWindowStartsAgainFromTheFirstBlock()
    {
        var requests = new List<(int Page, string? Sort)>();
        var all = Many(500);
        Task<QuasarTableData<Server>> Load(QuasarTableState state, CancellationToken token)
        {
            lock (requests)
                requests.Add((state.Page, state.SortKey));
            return Task.FromResult(new QuasarTableData<Server>(all.Skip((state.Page - 1) * state.PageSize).Take(state.PageSize).ToArray(), all.Length));
        }

        (int Page, string? Sort)[] Requests()
        {
            lock (requests)
                return [.. requests];
        }

        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.LoadData, (Func<QuasarTableState, CancellationToken, Task<QuasarTableData<Server>>>)Load)
            .Add(x => x.Virtualize, true)
            .Add(x => x.Height, "400px")
            .Add(x => x.HeaderContent, Columns(NameAndLoad)));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("tbody tr[data-quasar-win-index]:not(.quasar-table-placeholder)")));
        Assert.Equal((1, (string?)null), Requests()[0]);

        // Scrolled to rows 69 to 91, so the window shows the second block, not the first.
        await cut.InvokeAsync(() => cut.Instance.HandleScrollAsync(3000, 400));
        await cut.WaitForAssertionAsync(() => Assert.Contains((2, (string?)null), Requests()));
        var before = Requests().Length;

        await cut.Find("thead button.quasar-table-sort").ClickAsync();

        // The first request after the sort is the first block, which also tells the new total, not the block in view.
        await cut.WaitForAssertionAsync(() => Assert.True(Requests().Length > before));
        Assert.Equal((1, "Name"), Requests()[before]);
    }

    [Fact]
    public async Task AKeyedRowMouseClickInAServerWindowReportsTheDrawnIndex()
    {
        Server? clicked = null;
        var clickedIndex = -1;
        var all = Many(500);
        Task<QuasarTableData<Server>> Load(QuasarTableState state, CancellationToken token) =>
            Task.FromResult(new QuasarTableData<Server>(all.Skip((state.Page - 1) * state.PageSize).Take(state.PageSize).ToArray(), all.Length));

        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.LoadData, (Func<QuasarTableState, CancellationToken, Task<QuasarTableData<Server>>>)Load)
            .Add(x => x.Virtualize, true)
            .Add(x => x.Height, "400px")
            .Add(x => x.RowKey, row => row.Name)
            .Add(x => x.OnRowMouseClick, args => { clicked = args.Item; clickedIndex = args.Index; })
            .Add(x => x.HeaderContent, Columns(NameAndLoad)));

        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("tbody tr[data-quasar-win-index]:not(.quasar-table-placeholder)")));
        var row = cut.Find("tbody tr[data-quasar-win-index]:not(.quasar-table-placeholder)");
        var drawnIndex = int.Parse(row.GetAttribute("data-quasar-win-index")!, CultureInfo.InvariantCulture);

        await row.ClickAsync(new MouseEventArgs { ShiftKey = true });

        Assert.NotNull(clicked);
        Assert.Equal(drawnIndex, clickedIndex);
    }

    [Fact]
    public async Task AFailedFirstBlockClearsTheErrorWhenItsRetrySucceeds()
    {
        var fail = true;
        var all = Many(500);
        Task<QuasarTableData<Server>> Load(QuasarTableState state, CancellationToken token)
        {
            if (state.Page == 1 && fail)
                throw new InvalidOperationException("down");

            return Task.FromResult(new QuasarTableData<Server>(all.Skip((state.Page - 1) * state.PageSize).Take(state.PageSize).ToArray(), all.Length));
        }

        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.LoadData, (Func<QuasarTableState, CancellationToken, Task<QuasarTableData<Server>>>)Load)
            .Add(x => x.Virtualize, true)
            .Add(x => x.Height, "400px")
            .Add(x => x.HeaderContent, Columns(NameAndLoad)));

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.NotEmpty(cut.FindAll(".quasar-table-error"));
            Assert.NotEmpty(cut.FindAll("button.quasar-table-retry"));
        });

        fail = false;
        await cut.Find("button.quasar-table-retry").ClickAsync();

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Empty(cut.FindAll(".quasar-table-error"));
            Assert.Contains("S0", cut.Markup, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task SortedItemsListsTheLoadedBlocksOfAServerWindow()
    {
        var all = Many(500);
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.LoadData, (Func<QuasarTableState, CancellationToken, Task<QuasarTableData<Server>>>)((state, _) =>
                Task.FromResult(new QuasarTableData<Server>(all.Skip((state.Page - 1) * state.PageSize).Take(state.PageSize).ToArray(), all.Length))))
            .Add(x => x.Virtualize, true)
            .Add(x => x.Height, "400px")
            .Add(x => x.HeaderContent, Columns(NameAndLoad)));

        await cut.WaitForAssertionAsync(() => Assert.Equal(50, cut.Instance.SortedItems.Count));

        await cut.InvokeAsync(() => cut.Instance.HandleScrollAsync(3000, 400));

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Equal(100, cut.Instance.SortedItems.Count);
            Assert.Equal("S0", cut.Instance.SortedItems[0].Name);
            Assert.Equal("S99", cut.Instance.SortedItems[99].Name);
        });
    }

    [Fact]
    public async Task AFailedBlockShowsARetryButtonAndTheRestOfTheListKeepsWorking()
    {
        var failBlock = true;
        var all = Many(500);
        Task<QuasarTableData<Server>> Load(QuasarTableState state, CancellationToken token)
        {
            if (state.Page == 2 && failBlock)
                throw new InvalidOperationException("down");

            return Task.FromResult(new QuasarTableData<Server>(all.Skip((state.Page - 1) * state.PageSize).Take(state.PageSize).ToArray(), all.Length));
        }

        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.LoadData, (Func<QuasarTableState, CancellationToken, Task<QuasarTableData<Server>>>)Load)
            .Add(x => x.Virtualize, true)
            .Add(x => x.Height, "400px")
            .Add(x => x.HeaderContent, Columns(NameAndLoad)));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("tbody tr[data-quasar-win-index]:not(.quasar-table-placeholder)")));

        // Rows 69 to 91 are drawn: the first block is not among them, and the second block fails.
        await cut.InvokeAsync(() => cut.Instance.HandleScrollAsync(3000, 400));
        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("button.quasar-table-retry")));
        Assert.Empty(cut.FindAll(".quasar-table-error"));

        failBlock = false;
        await cut.FindAll("button.quasar-table-retry")[0].ClickAsync();

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Empty(cut.FindAll("button.quasar-table-retry"));
            Assert.Contains("S75", cut.Markup, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task AReloadKeepsTheRowsOnScreenUntilTheNewOnesArrive()
    {
        var all = Many(500);
        using var started = new SemaphoreSlim(0);
        using var release = new SemaphoreSlim(0);
        var holding = false;
        async Task<QuasarTableData<Server>> Load(QuasarTableState state, CancellationToken token)
        {
            if (holding)
            {
                started.Release();
                await release.WaitAsync(token);
            }

            return new QuasarTableData<Server>(all.Skip((state.Page - 1) * state.PageSize).Take(state.PageSize).ToArray(), all.Length);
        }

        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.LoadData, (Func<QuasarTableState, CancellationToken, Task<QuasarTableData<Server>>>)Load)
            .Add(x => x.Virtualize, true)
            .Add(x => x.Height, "400px")
            .Add(x => x.HeaderContent, Columns(NameAndLoad)));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("tbody tr[data-quasar-win-index]:not(.quasar-table-placeholder)")));

        // The reload is held at the server until the rows on screen have been checked.
        holding = true;
        await Task.WhenAll(cut.InvokeAsync(() => cut.Instance.ReloadAsync()), CheckWhileLoading()).WaitAsync(QuasarTestWait.Gate);

        // The gate is released whatever happens, so a failed check (or a load that never starts) fails the test instead of
        // leaving the reload waiting for ever.
        async Task CheckWhileLoading()
        {
            try
            {
                Assert.True(await started.WaitAsync(QuasarTestWait.Gate), "The reload did not reach LoadData.");
                Assert.Empty(cut.FindAll("tr.quasar-table-placeholder"));
                Assert.NotEmpty(cut.FindAll("tbody tr[data-quasar-win-index]"));
            }
            finally
            {
                release.Release();
            }
        }
    }

    [Fact]
    public async Task AReloadDropsASelectedRowTheServerNoLongerReturns()
    {
        var all = Many(500);
        var dropped = false;
        Task<QuasarTableData<Server>> Load(QuasarTableState state, CancellationToken token)
        {
            var rows = all.Skip((state.Page - 1) * state.PageSize).Take(state.PageSize).ToArray();
            if (dropped && state.Page == 1)
                rows = rows.Skip(1).ToArray();
            return Task.FromResult(new QuasarTableData<Server>(rows, all.Length));
        }

        IReadOnlyCollection<Server> selected = [];
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.LoadData, (Func<QuasarTableState, CancellationToken, Task<QuasarTableData<Server>>>)Load)
            .Add(x => x.Virtualize, true)
            .Add(x => x.Height, "400px")
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple)
            .Add(x => x.RowKey, row => row.Name)
            .Add(x => x.SelectedItemsChanged, EventCallback.Factory.Create<IReadOnlyCollection<Server>>(this, items => selected = items))
            .Add(x => x.HeaderContent, Columns(NameAndLoad)));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("tbody input[type=checkbox]")));

        await cut.Find("tbody input[type=checkbox]").ChangeAsync(true);
        await cut.WaitForAssertionAsync(() => Assert.Single(selected));

        dropped = true;
        await cut.InvokeAsync(() => cut.Instance.ReloadAsync());

        await cut.WaitForAssertionAsync(() => Assert.Empty(selected));
    }

    [Fact]
    public async Task AFailedReloadKeepsTheSelectedRow()
    {
        var all = Many(500);
        var fail = false;
        var drop = false;
        Task<QuasarTableData<Server>> Load(QuasarTableState state, CancellationToken token)
        {
            if (fail)
                throw new InvalidOperationException("The fixture server is offline.");
            var rows = all.Skip((state.Page - 1) * state.PageSize).Take(state.PageSize).ToArray();
            if (drop && state.Page == 1)
                rows = rows.Skip(1).ToArray();
            return Task.FromResult(new QuasarTableData<Server>(rows, all.Length));
        }

        IReadOnlyCollection<Server> selected = [];
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.LoadData, (Func<QuasarTableState, CancellationToken, Task<QuasarTableData<Server>>>)Load)
            .Add(x => x.Virtualize, true)
            .Add(x => x.Height, "400px")
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple)
            .Add(x => x.RowKey, row => row.Name)
            .Add(x => x.SelectedItemsChanged, EventCallback.Factory.Create<IReadOnlyCollection<Server>>(this, items => selected = items))
            .Add(x => x.HeaderContent, Columns(NameAndLoad)));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("tbody input[type=checkbox]")));

        await cut.Find("tbody input[type=checkbox]").ChangeAsync(true);
        await cut.WaitForAssertionAsync(() => Assert.Single(selected));

        fail = true;
        await cut.InvokeAsync(() => cut.Instance.ReloadAsync());

        await cut.WaitForAssertionAsync(() => Assert.Single(selected));

        // A successful retry after the failed reload re-checks the selection.
        fail = false;
        drop = true;
        await cut.Find("button.quasar-table-retry").ClickAsync();

        await cut.WaitForAssertionAsync(() => Assert.Empty(selected));
    }

    [Fact]
    public async Task AServerThatReportsAnEnormousTotalIsCutToWhatAWindowCanHold()
    {
        static Task<QuasarTableData<Server>> Load(QuasarTableState state, CancellationToken token) =>
            Task.FromResult(new QuasarTableData<Server>(Many(50), int.MaxValue));

        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.LoadData, (Func<QuasarTableState, CancellationToken, Task<QuasarTableData<Server>>>)Load)
            .Add(x => x.Virtualize, true)
            .Add(x => x.HeaderContent, Columns(NameAndLoad)));

        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("tbody tr[data-quasar-win-index]")));
        Assert.Equal(QuasarWindowState.MaxCount, cut.Instance.Window.Count);
    }

    [Fact]
    public void AWindowNeverTracksMoreThanItsLimitAndNeverDrawsMoreThanFiveHundred()
    {
        var state = new QuasarWindowState();
        state.Reset(int.MaxValue, 40);
        Assert.Equal(QuasarWindowState.MaxCount, state.Count);

        state.Update(0, 10_000_000, 6);

        Assert.InRange(state.Last - state.First + 1, 100, 500);
    }

    // ---- Moving rows ----

    [Fact]
    public async Task ARowOnALaterPageIsMovedByItsPlaceInTheWholeList()
    {
        var moves = new QuasarSyncList<QuasarReorderEventArgs>();
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Many(5))
            .Add(x => x.RowsPerPage, 2)
            .Add(x => x.RowKey, (Func<Server, string>)(s => s.Name))
            .Add(x => x.RowReorder, true)
            .Add(x => x.OnRowReorder, EventCallback.Factory.Create<QuasarReorderEventArgs>(this, moves.Add))
            .Add(x => x.HeaderContent, Columns(NameAndLoad)));
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("tbody tr").Count));
        await cut.FindAll(".quasar-page-button").First(button => button.GetAttribute("aria-label") == "Page 2").ClickAsync();

        await cut.FindAll("tbody tr")[0].QuerySelectorAll("button")[0].ClickAsync();

        Assert.Equal([new QuasarReorderEventArgs(2, 1)], moves.Snapshot());
    }

    [Fact]
    public async Task TurningThePagerOffKeepsRowPositionsOnTheOnePage()
    {
        var moves = new QuasarSyncList<QuasarReorderEventArgs>();
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Many(5))
            .Add(x => x.RowsPerPage, 2)
            .Add(x => x.RowKey, (Func<Server, string>)(s => s.Name))
            .Add(x => x.RowReorder, true)
            .Add(x => x.OnRowReorder, EventCallback.Factory.Create<QuasarReorderEventArgs>(this, moves.Add))
            .Add(x => x.HeaderContent, Columns(NameAndLoad)));
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("tbody tr").Count));
        await cut.FindAll(".quasar-page-button").First(button => button.GetAttribute("aria-label") == "Page 2").ClickAsync();

        cut.Render(p => p.Add(x => x.ShowPager, false));
        await cut.WaitForAssertionAsync(() => Assert.Equal(5, cut.FindAll("tbody tr").Count));

        await cut.FindAll("tbody tr")[1].QuerySelectorAll("button")[0].ClickAsync();

        Assert.Equal([new QuasarReorderEventArgs(1, 0)], moves.Snapshot());
    }

    [Fact]
    public async Task AFilterAndGroupingStopRowsFromBeingMoved()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Many(4))
            .Add(x => x.RowKey, (Func<Server, string>)(s => s.Name))
            .Add(x => x.RowReorder, true)
            .Add(x => x.ShowFilters, true)
            .Add(x => x.OnRowReorder, EventCallback.Factory.Create<QuasarReorderEventArgs>(this, _ => { }))
            .Add(x => x.HeaderContent, Columns(NameAndLoad)));
        await cut.WaitForAssertionAsync(() => Assert.Equal(4, cut.FindAll("tbody tr").Count));
        Assert.False(cut.FindAll("tbody .quasar-table-handle button")[1].HasAttribute("disabled"));

        await cut.Find("input.quasar-table-filter").ChangeAsync("S");

        Assert.All(cut.FindAll("tbody .quasar-table-handle button"), button => Assert.True(button.HasAttribute("disabled")));
        Assert.Contains("Clear the sort", cut.FindAll("tbody .quasar-table-handle button")[0].GetAttribute("title"), StringComparison.Ordinal);

        // Grouping alone, with no filter, stops rows from being moved too.
        await using var groupedContext = Context();
        using var grouped = groupedContext.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Many(4))
            .Add(x => x.RowKey, (Func<Server, string>)(s => s.Name))
            .Add(x => x.RowReorder, true)
            .Add(x => x.GroupBy, (Func<Server, string>)(s => s.Kind.ToString()))
            .Add(x => x.OnRowReorder, EventCallback.Factory.Create<QuasarReorderEventArgs>(this, _ => { }))
            .Add(x => x.HeaderContent, Columns(NameAndLoad)));
        await grouped.WaitForAssertionAsync(() => Assert.NotEmpty(grouped.FindAll("tbody .quasar-table-handle button")));

        Assert.All(grouped.FindAll("tbody .quasar-table-handle button"), button => Assert.True(button.HasAttribute("disabled")));
        Assert.Contains("grouping", grouped.FindAll("tbody .quasar-table-handle button")[0].GetAttribute("title"), StringComparison.Ordinal);
    }

    // ---- The saved view ----

    // The grid and the stored text it reads, kept together so the stored text is still there when the grid asks for it.
    private sealed class Saved : IDisposable
    {
        private readonly JSRuntimeInvocationHandler<string?> _read;
        private readonly BunitContext _context;

        public Saved(BunitContext context, string json, Action<ComponentParameterCollectionBuilder<QuasarDataGrid<Server>>>? more, string key = "saved")
        {
            _context = context;
            var read = context.JSInterop.Setup<string?>("quasarUi.readLocal", "quasar-table:" + key);
            read.SetResult(json);
            _read = read;
            Cut = context.Render<QuasarDataGrid<Server>>(p =>
            {
                p.Add(x => x.Items, Many(3))
                 .Add(x => x.StateKey, key)
                 .Add(x => x.HeaderContent, Columns(NameAndLoad));
                more?.Invoke(p);
            });
        }

        public IRenderedComponent<QuasarDataGrid<Server>> Cut { get; }

        // The view is read after the first draw. Once it has been asked for and the dispatcher has been drained several times
        // (applying it takes more than one hop), it has been applied.
        public async Task ReadyAsync()
        {
            await Cut.WaitForAssertionAsync(() => Assert.Contains(_context.JSInterop.Invocations, call => call.Identifier == "quasarUi.readLocal"));
            await QuasarFieldClock.DrainAsync(Cut);
        }

        public void Dispose()
        {
            Cut.Dispose();
            _read.Dispose();
        }
    }

    private static async Task<Saved> RenderSaved(BunitContext context, string json, Action<ComponentParameterCollectionBuilder<QuasarDataGrid<Server>>>? more = null, string key = "saved")
    {
        var saved = new Saved(context, json, more, key);
        try
        {
            await saved.ReadyAsync();
        }
        catch
        {
            saved.Dispose();
            throw;
        }

        return saved;
    }

    private static string[] FirstColumn(IRenderedComponent<QuasarDataGrid<Server>> cut) =>
        cut.FindAll("tbody tr").Select(row => row.QuerySelectorAll("td")[0].TextContent.Trim()).ToArray();

    [Fact]
    public async Task SavedFiltersAreIgnoredUnlessRememberFiltersIsOn()
    {
        await using var context = Context();
        using var saved = await RenderSaved(context, "{\"filters\":{\"Name\":\"=S1\"}}", p => p.Add(x => x.ShowFilters, true));
        var cut = saved.Cut;

        Assert.Equal(["S0", "S1", "S2"], FirstColumn(cut), StringComparer.Ordinal);

        // Positive control with the same drain: the same view with RememberFilters on IS applied, so "ignored" above is not "not
        // yet processed".
        using var control = await RenderSaved(
            context,
            "{\"filters\":{\"Name\":\"=S1\"}}",
            p => p.Add(x => x.ShowFilters, true).Add(x => x.RememberFilters, true),
            "control");
        Assert.Equal(["S1"], FirstColumn(control.Cut), StringComparer.Ordinal);
    }

    // A twin grid with a valid saved sort, drained the same way as the grid under test: its rows are in the saved order, which
    // tells "the saved view was ignored" apart from "the saved view was not processed yet".
    private static async Task AssertAValidViewIsAppliedAfterTheSameDrainAsync(BunitContext context)
    {
        using var control = await RenderSaved(context, "{\"sort\":\"Name\",\"desc\":true}", key: "control");
        Assert.Equal(["S2", "S1", "S0"], FirstColumn(control.Cut), StringComparer.Ordinal);
    }

    [Fact]
    public async Task SavedFiltersAreRestoredWhenRememberFiltersIsOn()
    {
        await using var context = Context();
        using var saved = await RenderSaved(context, "{\"filters\":{\"Name\":\"=S1\"}}", p => p.Add(x => x.ShowFilters, true).Add(x => x.RememberFilters, true));
        var cut = saved.Cut;

        await cut.WaitForAssertionAsync(() => Assert.Equal(["S1"], FirstColumn(cut), StringComparer.Ordinal));
    }

    [Fact]
    public async Task AFilterOnAHiddenColumnIsDroppedWhenTheViewIsRestored()
    {
        await using var context = Context();
        using var saved = await RenderSaved(
            context,
            "{\"filters\":{\"Name\":\"zzz\"},\"hidden\":[\"Name\"]}",
            p => p.Add(x => x.ShowFilters, true).Add(x => x.RememberFilters, true).Add(x => x.ColumnChooser, true));
        var cut = saved.Cut;

        // The view was applied (the control: the column it names is hidden), and the filter of the hidden column was dropped
        // with it, so every row still shows.
        await cut.WaitForAssertionAsync(() => Assert.True(cut.Instance.IsHidden("Name")));
        Assert.Equal(3, cut.FindAll("tbody tr").Count);
    }

    [Fact]
    public async Task ASavedViewThatIsTooLargeOrNotAnObjectIsIgnored()
    {
        await using var context = Context();
        using var large = await RenderSaved(context, "{\"sort\":\"Name\",\"desc\":true,\"pad\":\"" + new string('x', 21_000) + "\"}");
        Assert.Equal(["S0", "S1", "S2"], FirstColumn(large.Cut), StringComparer.Ordinal);
        await AssertAValidViewIsAppliedAfterTheSameDrainAsync(context);

        await using var other = Context();
        using var array = await RenderSaved(other, "[1,2,3]");
        Assert.Equal(["S0", "S1", "S2"], FirstColumn(array.Cut), StringComparer.Ordinal);
        await AssertAValidViewIsAppliedAfterTheSameDrainAsync(other);
    }

    [Fact]
    public async Task SavedTieBreakersAreRestoredAndCheckedAgainstTheColumns()
    {
        await using var context = Context();
        using var saved = await RenderSaved(context, "{\"sort\":\"Name\",\"desc\":false,\"also\":[{\"k\":\"Load\",\"d\":true},{\"k\":\"Nope\",\"d\":false}]}");
        var cut = saved.Cut;

        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("th[data-sort-rank='2']")));

        // The restored tie-breaker keeps its direction (descending, as saved) and sits on the Load column; the unknown column is
        // not kept as a third rank.
        var tieBreaker = cut.Find("th[data-sort-rank='2']");
        Assert.Contains("Load", tieBreaker.TextContent, StringComparison.Ordinal);
        Assert.Equal("2▼", tieBreaker.QuerySelector(".quasar-table-rank")!.TextContent);
        Assert.Empty(cut.FindAll("th[data-sort-rank='3']"));
    }

    // ---- Announcements, labels, columns ----

    [Fact]
    public async Task ADescendingSortIsAnnouncedAndCustomWordsAreUsed()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarTable<Server>>(p => p
            .Add(x => x.Items, Many(3))
            .Add(x => x.SortAnnouncement, "Sortiert nach {0}, {1}")
            .Add(x => x.DescendingText, "absteigend")
            .Add(x => x.HeaderContent, Columns(NameAndLoad)));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("thead button.quasar-table-sort")));

        await cut.Find("thead button.quasar-table-sort").ClickAsync();
        await cut.Find("thead button.quasar-table-sort").ClickAsync();

        Assert.Equal("Sortiert nach Name, absteigend", cut.Find("div[aria-live=polite]").TextContent.Replace("\u200B", string.Empty, StringComparison.Ordinal).Trim());
    }

    [Fact]
    public async Task APickFilterUsesTheTranslatedAllLabel()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarTable<Server>>(p => p
            .Add(x => x.Items, Many(3))
            .Add(x => x.ShowFilters, true)
            .Add(x => x.FilterAllLabel, "Alle")
            .Add(x => x.HeaderContent, Columns(new Col(s => s.Kind))));

        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("select.quasar-table-filter option")));
        Assert.Equal("Alle", cut.FindAll("select.quasar-table-filter option")[0].TextContent.Trim());
    }

    [Fact]
    public async Task PinAndPriorityDoNothingWhenTheTableWritesItsOwnCells()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarTable<Server>>(p => p
            .Add(x => x.Items, Many(2))
            .Add(x => x.RowTemplate, (RenderFragment<Server>)(row => builder =>
            {
                builder.OpenElement(0, "td");
                builder.AddContent(1, row.Name);
                builder.CloseElement();
            }))
            .Add(x => x.HeaderContent, Columns(new Col(s => s.Name, ("Priority", 3), ("Pin", QuasarColumnPin.Start)))));

        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("thead th")));

        var heading = cut.Find("thead th");
        Assert.False(heading.ClassList.Contains("quasar-table-p3"));
        Assert.False(heading.ClassList.Contains("quasar-table-pin-start"));
    }

    [Fact]
    public async Task AGroupHeadingShrinksWhenAColumnOfTheGroupIsHidden()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarTable<Server>>(p => p
            .Add(x => x.Items, Many(2))
            .Add(x => x.ColumnChooser, true)
            .Add(x => x.HeaderContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<QuasarTableColumnGroup>(10);
                builder.AddAttribute(11, "Title", "Stats");
                builder.AddAttribute(12, "ChildContent", Columns(new Col(s => s.Load), new Col(s => s.Price)));
                builder.CloseComponent();
            })));
        await cut.WaitForAssertionAsync(() => Assert.Equal("2", cut.Find("th.quasar-table-groupheading").GetAttribute("colspan")));

        await cut.InvokeAsync(() => cut.Instance.ToggleColumnAsync("Price", false));

        Assert.Equal("1", cut.Find("th.quasar-table-groupheading").GetAttribute("colspan"));
    }

    // ---- The compare table ----

    [Fact]
    public async Task AFieldOfTheCompareTableMovesWithAltAndTheDownArrow()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarCompareTable<Server>>(p => p
            .Add(x => x.Items, Many(3))
            .Add(x => x.RowLabel, (Func<Server, string>)(s => s.Name))
            .Add(x => x.HeaderContent, Columns(new Col(s => s.Load), new Col(s => s.Price))));
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("tbody th[scope=row]").Count));
        Assert.Contains("Load", cut.FindAll("tbody th[scope=row]")[0].TextContent, StringComparison.Ordinal);

        await cut.FindAll("tbody th[scope=row]")[0].TriggerEventAsync("onquasarmovecolumndown", EventArgs.Empty);

        Assert.Contains("Price", cut.FindAll("tbody th[scope=row]")[0].TextContent, StringComparison.Ordinal);
        Assert.Contains("Load", cut.FindAll("tbody th[scope=row]")[1].TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWindowedCompareTableNumbersItsColumnsForAssistiveTechnology()
    {
        await using var context = Context();
        using var cut = context.Render<QuasarCompareTable<Server>>(p => p
            .Add(x => x.Items, Many(100))
            .Add(x => x.Virtualize, true)
            .Add(x => x.RowLabel, (Func<Server, string>)(s => s.Name))
            .Add(x => x.HeaderContent, Columns(new Col(s => s.Load))));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("thead th[data-quasar-win-index]")));

        Assert.Equal("101", cut.Find("table").GetAttribute("aria-colcount"));
        Assert.Equal("2", cut.FindAll("thead th[data-quasar-win-index]")[0].GetAttribute("aria-colindex"));
    }

    // ---- Small pieces ----

    [Fact]
    public void AMinimumOrMaximumSkipsValuesOfAnotherType()
    {
        var max = QuasarAggregates.Compute(new object?[] { 1, "a", 3, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc) }, value => value, QuasarAggregate.Max);

        Assert.Equal(3, max);
    }

    [Fact]
    public void ACopiedCellWithAQuoteIsQuoted()
    {
        Assert.Equal("\"say \"\"hi\"\"\"", QuasarCsv.TsvCell("say \"hi\""));
        Assert.Equal("\"\"\"quoted\"\"\"", QuasarCsv.TsvCell("\"quoted\""));
    }
}
