using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>Regression tests for the problems the deep review found in the table family and the popups.</summary>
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

        var html = cut.Find("tbody tr").OuterHtml;

        Assert.Contains("stopPropagation", html, StringComparison.OrdinalIgnoreCase);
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
    }

    [Fact]
    public void AGridWithASavedViewAsksTheServerOnceAtStartUp()
    {
        var loads = 0;
        using var context = new BunitContext();
        using var cut = Render<QuasarDataGrid<Row>>(context, null, p => p
            .Add(x => x.StateKey, "servers")
            .Add(x => x.LoadData, (_, _) =>
            {
                Interlocked.Increment(ref loads);
                return Task.FromResult(new QuasarTableData<Row>(Make(3), 3));
            }));

        cut.WaitForAssertion(() => Assert.Equal(3, cut.FindAll("tbody tr").Count));

        Assert.Equal(1, loads);
    }

    [Fact]
    public void ASavedPageSizeIsUsedWhileThePageStillAsksForTheRowsPerPageItWasChosenAgainst()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var readCall = context.JSInterop.Setup<string?>("quasarUi.readLocal", _ => true).SetResult("{\"size\":25,\"rows\":10}");
        using var cut = Render<QuasarDataGrid<Row>>(context, Make(40), p => p
            .Add(x => x.StateKey, "servers")
            .Add(x => x.RowsPerPage, 10)
            .Add(x => x.PageSizeOptions, [10, 25, 50]));

        cut.WaitForAssertion(() => Assert.Equal(25, cut.FindAll("tbody tr").Count));
    }

    [Fact]
    public void ASavedPageSizeIsDroppedWhenThePageNowAsksForAnotherRowsPerPage()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var readCall = context.JSInterop.Setup<string?>("quasarUi.readLocal", _ => true).SetResult("{\"size\":25,\"rows\":10}");
        using var cut = Render<QuasarDataGrid<Row>>(context, Make(40), p => p
            .Add(x => x.StateKey, "servers")
            .Add(x => x.RowsPerPage, 20)
            .Add(x => x.PageSizeOptions, [10, 20, 25, 50]));

        cut.WaitForAssertion(() => Assert.Equal(20, cut.FindAll("tbody tr").Count));
    }

    [Fact]
    public void ThePagerKeepsTheTextsOfItsOptionsAcrossRenders()
    {
        using var context = new BunitContext();
        using var cut = Render<QuasarTable<Row>>(context, Make(40), p => p
            .Add(x => x.RowsPerPage, 10)
            .Add(x => x.PageSizeOptions, [10, 25])
            .Add(x => x.RowsPerPageChanged, EventCallback.Factory.Create<int>(this, _ => { })));

        var options = cut.FindAll("select.quasar-table-pagesize-select option");

        Assert.Equal(["10", "25"], options.Select(option => option.GetAttribute("value") ?? string.Empty).ToArray());
        Assert.Equal("10", cut.Find("select.quasar-table-pagesize-select").GetAttribute("value"));
    }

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
