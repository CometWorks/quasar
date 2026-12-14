using Bunit;
using Microsoft.AspNetCore.Components;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// The row class and row attributes callbacks, the isolated row click, and the rows-per-page list of the pager.
/// </summary>
public sealed class QuasarTableRowsAndPagingTests
{
    private sealed record Row(string Name, int Port);

    private static IReadOnlyList<Row> Make(int count) =>
        [.. Enumerable.Range(1, count).Select(index => new Row("Row" + index.ToString("D2", System.Globalization.CultureInfo.InvariantCulture), index))];

    private static RenderFragment Header() => builder =>
    {
        builder.OpenComponent<QuasarTableColumn<Row>>(0);
        builder.AddAttribute(1, "Title", "Name");
        builder.CloseComponent();
    };

    private static RenderFragment<Row> RowTemplate() => row => builder =>
    {
        builder.OpenElement(0, "td");
        builder.AddContent(1, row.Name);
        builder.CloseElement();
    };

    private static IRenderedComponent<QuasarTable<Row>> Render(
        BunitContext context,
        IReadOnlyList<Row> rows,
        Action<ComponentParameterCollectionBuilder<QuasarTable<Row>>>? more = null)
    {
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context.Render<QuasarTable<Row>>(parameters =>
        {
            parameters
                .Add(p => p.Items, rows)
                .Add(p => p.HeaderContent, Header())
                .Add(p => p.RowTemplate, RowTemplate());
            more?.Invoke(parameters);
        });
    }

    // ----- RowClass -----

    [Fact]
    public void RowClassIsAddedAfterTheTablesOwnClassesAndOnlyOnTheRowsItNames()
    {
        using var context = new BunitContext();
        using var cut = Render(context, Make(3), p => p
            .Add(x => x.RowClass, (row, _) => row.Name == "Row02" ? "danger extra" : null));

        var rows = cut.FindAll("tbody tr");
        Assert.Equal("quasar-table-row", rows[0].ClassName);
        Assert.Equal("quasar-table-row danger extra", rows[1].ClassName);
        Assert.Equal("quasar-table-row", rows[2].ClassName);
    }

    [Fact]
    public void BuiltInStateClassesComeInAFixedOrderBeforeTheCallersClass()
    {
        using var context = new BunitContext();
        using var cut = Render(context, Make(2), p => p
            .Add(x => x.OnRowClick, EventCallback.Factory.Create<Row>(this, _ => { }))
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple)
            .Add(x => x.SelectedItems, new[] { Make(2)[0] })
            .Add(x => x.RowKey, row => row.Name)
            .Add(x => x.DetailTemplate, row => builder => builder.AddContent(0, "detail"))
            .Add(x => x.IsExpanded, row => row.Name == "Row01")
            .Add(x => x.RowClass, (_, _) => "mine"));

        var first = cut.FindAll("tbody tr")[0];
        Assert.Equal("quasar-table-row quasar-table-row-clickable is-selected is-expanded mine", first.ClassName);
    }

    [Fact]
    public void ExpandedRowsGetIsExpandedAndCollapsedRowsDoNot()
    {
        using var context = new BunitContext();
        using var cut = Render(context, Make(3), p => p
            .Add(x => x.DetailTemplate, row => builder => builder.AddContent(0, "detail " + row.Name))
            .Add(x => x.IsExpanded, row => row.Name == "Row02"));

        var rows = cut.FindAll("tbody tr");
        Assert.DoesNotContain("is-expanded", rows[0].ClassList, StringComparer.Ordinal);
        Assert.Contains("is-expanded", rows[1].ClassList, StringComparer.Ordinal);
        Assert.Contains("quasar-table-detail", rows[2].ClassList, StringComparer.Ordinal);
        Assert.Equal("true", rows[2].QuerySelector("td")!.GetAttribute("data-quasar-span"));
    }

    [Fact]
    public void WithoutAnExpansionCallbackNoRowIsMarkedExpanded()
    {
        using var context = new BunitContext();
        using var cut = Render(context, Make(2), p => p
            .Add(x => x.IsExpanded, _ => true));

        Assert.DoesNotContain("is-expanded", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void RowClassFollowsTheItemWhenTheOrderChanges()
    {
        using var context = new BunitContext();
        var rows = Make(3);
        using var cut = Render(context, rows, p => p.Add(x => x.RowClass, (row, _) => row.Name == "Row01" ? "first" : null));
        Assert.Contains("first", cut.FindAll("tbody tr")[0].ClassList, StringComparer.Ordinal);

        cut.Render(p => p.Add(x => x.Items, (IReadOnlyList<Row>)[.. rows.Reverse()]));

        var reordered = cut.FindAll("tbody tr");
        Assert.DoesNotContain("first", reordered[0].ClassList, StringComparer.Ordinal);
        Assert.Contains("first", reordered[2].ClassList, StringComparer.Ordinal);
    }

    // ----- RowAttributes -----

    [Fact]
    public void RowAttributesAreAddedToTheRowsThatReturnThem()
    {
        using var context = new BunitContext();
        using var cut = Render(context, Make(2), p => p
            .Add(x => x.RowAttributes, row => row.Port == 2
                ? new Dictionary<string, object>(StringComparer.Ordinal) { ["data-id"] = "r2", ["title"] = "Second" }
                : null));

        var rows = cut.FindAll("tbody tr");
        Assert.Null(rows[0].GetAttribute("data-id"));
        Assert.Equal("r2", rows[1].GetAttribute("data-id"));
        Assert.Equal("Second", rows[1].GetAttribute("title"));
    }

    [Theory]
    [InlineData("role")]
    [InlineData("tabindex")]
    [InlineData("class")]
    [InlineData("style")]
    [InlineData("aria-selected")]
    [InlineData("aria-rowindex")]
    [InlineData("aria-expanded")]
    [InlineData("data-quasar-win-index")]
    [InlineData("DATA-QUASAR-ROW-CLICK")]
    [InlineData("onclick")]
    [InlineData("OnKeyDown")]
    [InlineData("onmouseover")]
    [InlineData("online")]
    [InlineData("onquasarrowclick")]
    public void RowAttributesLeaveOutWhatTheTableOwnsAndKeepTheRest(string name)
    {
        using var capture = new QuasarTraceCapture();
        using var context = new BunitContext();

        using var cut = Render(context, Make(1), p => p
            .Add(x => x.RowAttributes, _ => new Dictionary<string, object>(StringComparer.Ordinal) { [name] = "x", ["data-kept"] = "yes" }));

        var row = cut.Find("tbody tr");
        Assert.Equal("yes", row.GetAttribute("data-kept"));
        Assert.NotEqual("x", row.GetAttribute(name), StringComparer.Ordinal);
        Assert.Contains(capture.Messages, message => message.Contains($"RowAttributes cannot set '{name}'", StringComparison.Ordinal));
    }

    [Fact]
    public void RowAttributesTakeOtherNamesStartingLikeReservedOnes()
    {
        using var context = new BunitContext();
        using var cut = Render(context, Make(1), p => p
            .Add(x => x.RowAttributes, _ => new Dictionary<string, object>(StringComparer.Ordinal) { ["data-quasar"] = "ok", ["aria-label"] = "A row" }));

        var row = cut.Find("tbody tr");
        Assert.Equal("ok", row.GetAttribute("data-quasar"));
        Assert.Equal("A row", row.GetAttribute("aria-label"));
    }

    // ----- Row click -----

    [Fact]
    public void ARowWithAHandlerCarriesTheMarkerAndListensForTheIsolatedEvent()
    {
        Row? clicked = null;
        using var context = new BunitContext();
        using var cut = Render(context, Make(2), p => p
            .Add(x => x.OnRowClick, EventCallback.Factory.Create<Row>(this, row => clicked = row)));

        var rows = cut.FindAll("tbody tr");
        Assert.Equal("true", rows[1].GetAttribute("data-quasar-row-click"));
        Assert.Contains("blazor:onquasarrowclick", rows[1].OuterHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("blazor:onclick", rows[1].OuterHtml, StringComparison.Ordinal);

        rows[1].TriggerEvent("onquasarrowclick", EventArgs.Empty);

        Assert.Equal(Make(2)[1], clicked);
    }

    [Fact]
    public void RowsWithoutAHandlerHaveNoMarkerAndNoListener()
    {
        using var context = new BunitContext();
        using var cut = Render(context, Make(2));

        var row = cut.Find("tbody tr");
        Assert.Null(row.GetAttribute("data-quasar-row-click"));
        Assert.DoesNotContain("blazor:onquasarrowclick", cut.Find("tbody").InnerHtml, StringComparison.Ordinal);
    }

    // ----- Rows per page -----

    [Fact]
    public void ThePagerOffersTheDefaultSizesAndTheCurrentOne()
    {
        using var context = new BunitContext();
        using var cut = Render(context, Make(30), p => p.Add(x => x.RowsPerPage, 7));

        var options = cut.FindAll("select.quasar-table-pagesize-select option").Select(option => option.TextContent.Trim()).ToArray();
        Assert.Equal(["7", "10", "25", "50", "100"], options);
        Assert.Equal("7", cut.Find("select.quasar-table-pagesize-select").GetAttribute("value"));
        Assert.Contains("Rows per page", cut.Find("label.quasar-table-pagesize").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePageSizeListIsHiddenWhenEveryRowFitsTheSmallestSize()
    {
        using var context = new BunitContext();
        using var cut = Render(context, Make(8), p => p.Add(x => x.RowsPerPage, 10));

        Assert.Empty(cut.FindAll("select.quasar-table-pagesize-select"));
    }

    [Fact]
    public void ThePageSizeListIsHiddenWithASingleOption()
    {
        using var context = new BunitContext();
        using var cut = Render(context, Make(30), p => p
            .Add(x => x.RowsPerPage, 10)
            .Add(x => x.PageSizeOptions, (IReadOnlyList<int>)[10]));

        Assert.Empty(cut.FindAll("select.quasar-table-pagesize-select"));
    }

    [Fact]
    public void OptionsThatAreNotPositiveOrRepeatedAreLeftOut()
    {
        using var context = new BunitContext();
        using var cut = Render(context, Make(30), p => p
            .Add(x => x.RowsPerPage, 10)
            .Add(x => x.PageSizeOptions, (IReadOnlyList<int>)[20, 0, -5, 20, 10]));

        var options = cut.FindAll("select.quasar-table-pagesize-select option").Select(option => option.TextContent.Trim()).ToArray();
        Assert.Equal(["10", "20"], options);
    }

    [Fact]
    public async Task PickingASizeChangesThePageAndRaisesTheCallback()
    {
        var picked = 0;
        await using var context = new BunitContext();
        using var cut = Render(context, Make(60), p => p
            .Add(x => x.RowsPerPage, 10)
            .Add(x => x.RowsPerPageChanged, EventCallback.Factory.Create<int>(this, size => picked = size)));
        Assert.Equal(10, cut.FindAll("tbody tr").Count);

        await cut.Find("select.quasar-table-pagesize-select").ChangeAsync("25");

        Assert.Equal(25, picked);
        Assert.Equal(25, cut.FindAll("tbody tr").Count);
        Assert.Contains("25 of 60", cut.Find(".quasar-table-pageinfo").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChangingTheSizeKeepsTheFirstVisibleRowOnScreen()
    {
        await using var context = new BunitContext();
        using var cut = Render(context, Make(60), p => p
            .Add(x => x.RowsPerPage, 10)
            .Add(x => x.PageSizeOptions, (IReadOnlyList<int>)[5, 10, 25]));

        await cut.Find("button[aria-label='Page 3']").ClickAsync();
        Assert.Equal("Row21", cut.FindAll("tbody tr")[0].TextContent.Trim());

        await cut.Find("select.quasar-table-pagesize-select").ChangeAsync("5");

        // Row 21 was the first row on screen; with five rows per page it is the first row of page five.
        Assert.Equal("Row21", cut.FindAll("tbody tr")[0].TextContent.Trim());
        Assert.Equal(5, cut.FindAll("tbody tr").Count);
    }

    [Fact]
    public async Task ASizeThatIsNotOfferedIsIgnored()
    {
        await using var context = new BunitContext();
        using var cut = Render(context, Make(60), p => p.Add(x => x.RowsPerPage, 10));

        await cut.Find("select.quasar-table-pagesize-select").ChangeAsync("33");

        Assert.Equal(10, cut.FindAll("tbody tr").Count);
    }

    [Fact]
    public async Task ANewRowsPerPageFromThePageReplacesTheUsersChoice()
    {
        await using var context = new BunitContext();
        using var cut = Render(context, Make(60), p => p.Add(x => x.RowsPerPage, 10));
        await cut.Find("select.quasar-table-pagesize-select").ChangeAsync("25");
        Assert.Equal(25, cut.FindAll("tbody tr").Count);

        cut.Render(p => p.Add(x => x.RowsPerPage, 5));

        Assert.Equal(5, cut.FindAll("tbody tr").Count);
    }

    [Fact]
    public async Task AServerTableIsAskedOnceForTheNewSize()
    {
        var calls = new QuasarSyncList<QuasarTableState>();
        await using var context = new BunitContext();
        var rows = Make(60);
        using var cut = context.Render<QuasarTable<Row>>(parameters => parameters
            .Add(p => p.LoadData, (state, _) =>
            {
                calls.Add(state);
                return Task.FromResult(new QuasarTableData<Row>(
                    [.. rows.Skip((state.Page - 1) * state.PageSize).Take(state.PageSize)], rows.Count));
            })
            .Add(p => p.RowsPerPage, 10)
            .Add(p => p.HeaderContent, Header())
            .Add(p => p.RowTemplate, RowTemplate()));
        await cut.WaitForAssertionAsync(() => Assert.Equal(10, cut.FindAll("tbody tr").Count));
        var before = calls.Count;

        await cut.Find("select.quasar-table-pagesize-select").ChangeAsync("50");

        await cut.WaitForAssertionAsync(() => Assert.Equal(50, cut.FindAll("tbody tr").Count));
        await QuasarFieldClock.DrainAsync(cut);
        Assert.Equal(before + 1, calls.Count);
        Assert.Equal(50, calls[^1].PageSize);
        Assert.Equal(1, calls[^1].Page);
    }

    [Fact]
    public async Task AGridWithAStateKeyRemembersTheSizeAndRestoresIt()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Make(60))
            .Add(x => x.StateKey, "sizes")
            .Add(x => x.RowsPerPage, 10)
            .Add(x => x.HeaderContent, Header())
            .Add(x => x.RowTemplate, RowTemplate()));

        await cut.Find("select.quasar-table-pagesize-select").ChangeAsync("25");

        var write = context.JSInterop.Invocations.Last(call => call.Identifier == "quasarUi.writeLocal");
        Assert.Equal("quasar-table:sizes", write.Arguments[0]);
        Assert.Contains("\"size\":25", (string)write.Arguments[1]!, StringComparison.Ordinal);

        await using var second = new BunitContext();
        second.JSInterop.Mode = JSRuntimeMode.Loose;
        using var read = second.JSInterop.Setup<string?>("quasarUi.readLocal", "quasar-table:sizes");
        read.SetResult("{\"size\":50}");
        using var restored = second.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Make(60))
            .Add(x => x.StateKey, "sizes")
            .Add(x => x.RowsPerPage, 10)
            .Add(x => x.HeaderContent, Header())
            .Add(x => x.RowTemplate, RowTemplate()));

        await restored.WaitForAssertionAsync(() => Assert.Equal(50, restored.FindAll("tbody tr").Count));
    }

    [Fact]
    public async Task AStoredSizeThatThePagerDoesNotOfferIsIgnored()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var read = context.JSInterop.Setup<string?>("quasarUi.readLocal", "quasar-table:odd");
        // The saved sort shows when the view has been read, so the row count below is checked after the size was looked at.
        read.SetResult("{\"size\":7777,\"sort\":\"Name\",\"desc\":true}");
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Make(60))
            .Add(x => x.StateKey, "odd")
            .Add(x => x.RowsPerPage, 10)
            .Add(x => x.HeaderContent, builder =>
            {
                builder.OpenComponent<QuasarTableColumn<Row>>(0);
                builder.AddAttribute(1, "Title", "Name");
                builder.AddAttribute(2, "SortBy", (Func<Row, object?>)(row => row.Name));
                builder.CloseComponent();
            })
            .Add(x => x.RowTemplate, RowTemplate()));

        await cut.WaitForAssertionAsync(() => Assert.Equal("Row60", cut.Find("tbody td").TextContent));
        Assert.Equal(10, cut.FindAll("tbody tr").Count);
    }

    [Fact]
    public void ThePagerAloneDrawsTheListOnlyWithOptionsAndAHandler()
    {
        using var context = new BunitContext();

        using var without = context.Render<QuasarTablePager>(p => p
            .Add(x => x.TotalItems, 100)
            .Add(x => x.PageSizeOptions, (IReadOnlyList<int>)[10, 25]));
        Assert.Empty(without.FindAll("select"));

        using var with = context.Render<QuasarTablePager>(p => p
            .Add(x => x.TotalItems, 100)
            .Add(x => x.PageSizeOptions, (IReadOnlyList<int>)[10, 25])
            .Add(x => x.PageSizeChanged, EventCallback.Factory.Create<int>(this, _ => { }))
            .Add(x => x.PageSizeLabel, "Zeilen pro Seite"));
        Assert.Equal(2, with.FindAll("select option").Count);
        Assert.Contains("Zeilen pro Seite", with.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePagerIgnoresAPageSizeItDidNotOffer()
    {
        var raised = new List<int>();
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTablePager>(p => p
            .Add(x => x.TotalItems, 100)
            .Add(x => x.PageSizeOptions, (IReadOnlyList<int>)[10, 25])
            .Add(x => x.PageSizeChanged, EventCallback.Factory.Create<int>(this, raised.Add)));

        var select = cut.Find("select");
        select.Change("999999");
        Assert.Empty(raised);

        select.Change("25");
        Assert.Equal([25], raised);
    }
}
