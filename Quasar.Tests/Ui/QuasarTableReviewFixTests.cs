using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>Regression tests for the table family and the popups.</summary>
public sealed class QuasarTableReviewFixTests
{
    private sealed record Row(string Name, int Port);

    private static Row[] Make(int count) =>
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

    private static IRenderedComponent<TTable> Render<TTable>(
        BunitContext context,
        IReadOnlyList<Row>? rows,
        Action<ComponentParameterCollectionBuilder<TTable>>? more = null)
        where TTable : QuasarTableBase<Row>
    {
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context.Render<TTable>(parameters =>
        {
            if (rows is not null)
                parameters.Add(p => p.Items, rows);

            parameters
                .Add(p => p.HeaderContent, Header())
                .Add(p => p.RowTemplate, RowTemplate());
            more?.Invoke(parameters);
        });
    }

    [Fact]
    public void EveryRowKeepsItsOwnAttributesAndItsOwnClickHandlerWhenTheCallbackReusesOneDictionary()
    {
        var clicked = new List<string>();
        var shared = new Dictionary<string, object>(StringComparer.Ordinal);
        using var context = new BunitContext();
        using var cut = Render<QuasarTable<Row>>(context, Make(3), p => p
            .Add(x => x.OnRowClick, EventCallback.Factory.Create<Row>(this, row => clicked.Add(row.Name)))
            .Add(x => x.RowAttributes, row =>
            {
                shared.Clear();
                shared["data-id"] = "id-" + row.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return shared;
            }));

        var rows = cut.FindAll("tbody tr");
        Assert.Equal("id-1", rows[0].GetAttribute("data-id"));
        Assert.Equal("id-2", rows[1].GetAttribute("data-id"));
        Assert.Equal("id-3", rows[2].GetAttribute("data-id"));

        rows[2].TriggerEvent("onquasarrowclick", EventArgs.Empty);

        // The click re-rendered the table, so the rows are looked up again.
        cut.FindAll("tbody tr")[0].TriggerEvent("onquasarrowclick", EventArgs.Empty);

        Assert.Equal(["Row03", "Row01"], clicked);
    }

    [Fact]
    public void ARowWithAClickHandlerEndsTheEventAtItsOwnRowSoANestedTableDoesNotAlsoClickTheOuterRow()
    {
        using var context = new BunitContext();
        using var cut = Render<QuasarTable<Row>>(context, Make(1), p => p
            .Add(x => x.OnRowClick, EventCallback.Factory.Create<Row>(this, _ => { })));

        // The marker bUnit draws for the stop-propagation attribute that Blazor's browser script reads to end this row's click
        // event there (what @onclick:stopPropagation writes for this event). The markup is what a test here can check; a click in a nested table in a browser is not exercised.
        var row = cut.Find("tbody tr");

        Assert.True(row.HasAttribute("blazor:onquasarrowclick:stoppropagation"), row.OuterHtml);
        Assert.True(row.HasAttribute("blazor:onquasarrowclick"));
    }

    [Theory]
    [InlineData("bad name")]
    [InlineData("a=b")]
    [InlineData("x\"y")]
    [InlineData("a>b")]
    [InlineData("__internal_stopPropagation_onquasarrowclick")]
    [InlineData("")]
    public void ARowAttributeNameThatIsNotAnAttributeNameIsLeftOutAndTheRowKeepsTheOthers(string name)
    {
        using var capture = new QuasarTraceCapture();
        using var context = new BunitContext();

        using var cut = Render<QuasarTable<Row>>(context, Make(1), p => p
            .Add(x => x.RowAttributes, _ => new Dictionary<string, object>(StringComparer.Ordinal) { [name] = "x", ["data-kept"] = "yes" }));

        var row = cut.Find("tbody tr");
        Assert.Equal("yes", row.GetAttribute("data-kept"));
        Assert.Contains(capture.Messages, message => message.Contains($"RowAttributes cannot set '{name}'", StringComparison.Ordinal));

        // The row has exactly the attributes of a row given only the valid one: the refused name was not written in any form.
        using var baseline = Render<QuasarTable<Row>>(context, Make(1), p => p
            .Add(x => x.RowAttributes, _ => new Dictionary<string, object>(StringComparer.Ordinal) { ["data-kept"] = "yes" }));
        Assert.Equal(AttributeNames(baseline.Find("tbody tr")), AttributeNames(row));
    }

    private static string[] AttributeNames(AngleSharp.Dom.IElement element) =>
        [.. element.Attributes.Select(attribute => attribute.Name).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task AGridWithASavedViewAsksTheServerOnceAtStartUp()
    {
        var requests = new QuasarSyncList<QuasarTableState>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;

        // The saved view sorts by the server's "name" key, descending. Without the deferred first load the grid asks once
        // unsorted at start-up and again once the saved view is read.
        using var read = context.JSInterop.Setup<string?>("quasarUi.readLocal", "quasar-table:servers");
        read.SetResult("{\"sort\":\"name\",\"desc\":true}");
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.StateKey, "servers")
            .Add(x => x.RowTemplate, RowTemplate())
            .Add(x => x.HeaderContent, builder =>
            {
                builder.OpenComponent<QuasarTableColumn<Row>>(0);
                builder.AddAttribute(1, "Title", "Name");
                builder.AddAttribute(2, "SortKey", "name");
                builder.CloseComponent();
            })
            .Add(x => x.LoadData, (state, _) =>
            {
                requests.Add(state);
                return Task.FromResult(new QuasarTableData<Row>(Make(3), 3));
            }));

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.Equal(3, cut.FindAll("tbody tr").Count);
            Assert.Contains(requests.Snapshot(), request => request.SortKey == "name");
        });

        // A second request would follow the first through a few continuations; the drain lets it arrive before the count is read.
        await QuasarFieldClock.DrainAsync(cut);
        var only = Assert.Single(requests.Snapshot());
        Assert.Equal("name", only.SortKey);
        Assert.True(only.Descending);
    }

    [Fact]
    public async Task ASavedPageSizeIsUsedWhileThePageStillAsksForTheRowsPerPageItWasChosenAgainst()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var readCall = context.JSInterop.Setup<string?>("quasarUi.readLocal", _ => true).SetResult("{\"size\":25,\"rows\":10}");
        using var cut = Render<QuasarDataGrid<Row>>(context, Make(40), p => p
            .Add(x => x.StateKey, "servers")
            .Add(x => x.RowsPerPage, 10)
            .Add(x => x.PageSizeOptions, [10, 25, 50]));

        await cut.WaitForAssertionAsync(() => Assert.Equal(25, cut.FindAll("tbody tr").Count));
    }

    [Fact]
    public async Task ASavedPageSizeIsDroppedWhenThePageNowAsksForAnotherRowsPerPage()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var readCall = context.JSInterop.Setup<string?>("quasarUi.readLocal", _ => true).SetResult("{\"size\":25,\"rows\":10}");
        using var cut = Render<QuasarDataGrid<Row>>(context, Make(40), p => p
            .Add(x => x.StateKey, "servers")
            .Add(x => x.RowsPerPage, 20)
            .Add(x => x.PageSizeOptions, [10, 20, 25, 50]));

        // 20 rows are drawn before the saved view is read, so waiting for the read and draining the turns it takes to apply
        // is what makes the 20 below a statement about the dropped stored size.
        await cut.WaitForAssertionAsync(() => Assert.Contains(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.readLocal"));
        await QuasarFieldClock.DrainAsync(cut);

        Assert.Equal(20, cut.FindAll("tbody tr").Count);
    }

    [Fact]
    public async Task ThePagerKeepsTheTextsOfItsOptionsAcrossRenders()
    {
        await using var context = new BunitContext();
        using var cut = Render<QuasarTable<Row>>(context, Make(40), p => p
            .Add(x => x.RowsPerPage, 10)
            .Add(x => x.PageSizeOptions, [10, 25])
            .Add(x => x.RowsPerPageChanged, EventCallback.Factory.Create<int>(this, _ => { })));

        Assert.Equal(["10", "25"], OptionTexts(cut));
        Assert.Equal("10", SizeShown(cut));

        // A pick draws the pager again: the select shows the new size and the options keep their texts.
        await cut.Find("select.quasar-table-pagesize-select").ChangeAsync(new ChangeEventArgs { Value = "25" });
        Assert.Equal("25", SizeShown(cut));
        Assert.Equal(["10", "25"], OptionTexts(cut));

        // A new list of the same length gets its own texts.
        cut.Render(p => p.Add(x => x.PageSizeOptions, [25, 50]));
        Assert.Equal(["25", "50"], OptionTexts(cut));
        Assert.Equal("25", SizeShown(cut));
    }

    // The value and the shown text of every option, which must agree.
    private static string[] OptionTexts(IRenderedComponent<QuasarTable<Row>> cut)
    {
        var options = cut.FindAll("select.quasar-table-pagesize-select option");
        Assert.All(options, option => Assert.Equal(option.GetAttribute("value"), option.TextContent.Trim()));
        return [.. options.Select(option => option.TextContent.Trim())];
    }

    private static string? SizeShown(IRenderedComponent<QuasarTable<Row>> cut) =>
        cut.Find("select.quasar-table-pagesize-select").GetAttribute("value");

    [Fact]
    public async Task ABoundPickIsSavedWithTheSizeAndThePagesOwnRowsPerPage()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<BoundSizeHost>();

        await cut.Find("select.quasar-table-pagesize-select").ChangeAsync(new ChangeEventArgs { Value = "25" });

        await cut.WaitForAssertionAsync(() =>
        {
            var write = context.JSInterop.Invocations.Last(invocation => invocation.Identifier == "quasarUi.writeLocal");
            var json = Assert.IsType<string>(write.Arguments[1]);
            Assert.Contains("\"size\":25", json, StringComparison.Ordinal);
            Assert.Contains("\"rows\":10", json, StringComparison.Ordinal);
        });
    }

    // A page that binds RowsPerPage both ways, the way @bind-RowsPerPage does: it keeps the size the table raises and
    // passes it back on its next render.
    private sealed class BoundSizeHost : ComponentBase
    {
        private static readonly Row[] Rows = Make(40);
        private static readonly int[] Sizes = [10, 25, 50];
        private int _rowsPerPage = 10;

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<QuasarDataGrid<Row>>(0);
            builder.AddComponentParameter(1, nameof(QuasarDataGrid<Row>.Items), Rows);
            builder.AddComponentParameter(2, nameof(QuasarDataGrid<Row>.HeaderContent), Header());
            builder.AddComponentParameter(3, nameof(QuasarDataGrid<Row>.RowTemplate), RowTemplate());
            builder.AddComponentParameter(4, nameof(QuasarDataGrid<Row>.StateKey), "bound-size-view");
            builder.AddComponentParameter(5, nameof(QuasarDataGrid<Row>.RowsPerPage), _rowsPerPage);
            builder.AddComponentParameter(6, nameof(QuasarDataGrid<Row>.PageSizeOptions), Sizes);
            builder.AddComponentParameter(7, nameof(QuasarDataGrid<Row>.RowsPerPageChanged), EventCallback.Factory.Create<int>(this, size => _rowsPerPage = size));
            builder.CloseComponent();
        }
    }
}
