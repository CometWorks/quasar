using Bunit;
using Microsoft.AspNetCore.Components;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarTableExtrasTests
{
    private sealed record Row(string Name, int Port);

    private static readonly Row[] Rows = [new("Alpha", 8080), new("Bravo", 25565), new("Charlie", 27015)];

    [Theory]
    [InlineData("Alpha", "alp", true)]
    [InlineData("Alpha", "ALPHA", true)]
    [InlineData("Alpha", "beta", false)]
    [InlineData("Alpha", "=alpha", true)]
    [InlineData("Alpha", "=alp", false)]
    [InlineData("Alpha", "!alp", false)]
    [InlineData("Alpha", "!beta", true)]
    [InlineData("100", ">20", true)]
    [InlineData("100", "<20", false)]
    [InlineData("20", ">=20", true)]
    [InlineData("20", "<=19", false)]
    [InlineData("apple", ">banana", false)]
    [InlineData("cherry", ">banana", true)]
    [InlineData("anything", "", true)]
    [InlineData("anything", ">", true)]
    public void FilterRulesMatchTheWayTheHintSays(string cell, string filter, bool expected) =>
        Assert.Equal(expected, QuasarTableFilter.Matches(cell, filter));

    [Fact]
    public void FilterTreatsAMissingCellAsEmptyText() =>
        Assert.False(QuasarTableFilter.Matches(null, "x"));

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("two\nlines", "\"two\nlines\"")]
    [InlineData("=SUM(A1:A2)", "'=SUM(A1:A2)")]
    [InlineData("@cmd", "'@cmd")]
    [InlineData("-cmd", "'-cmd")]
    [InlineData("-5", "-5")]
    [InlineData("+7.5", "+7.5")]
    [InlineData("+cmd", "'+cmd")]
    [InlineData("a;=cmd", "\"a;'=cmd\"")]
    [InlineData("a\n@x", "\"a\n'@x\"")]
    [InlineData("1;2", "\"1;2\"")]
    [InlineData("\t=cmd", "\"'\t'=cmd\"")]
    [InlineData("\r@x", "\"'\r'@x\"")]
    [InlineData("\"=1+1", "\"'\"\"=1+1\"")]
    [InlineData("-5%", "-5%")]
    [InlineData("-1,5", "\"-1,5\"")]
    [InlineData("-1+cmd", "'-1+cmd")]
    [InlineData("", "")]
    public void CsvCellsAreQuotedAndCannotRunAsFormulas(string value, string expected) =>
        Assert.Equal(expected, QuasarCsv.Cell(value));

    [Theory]
    [InlineData("servers", "servers.csv")]
    [InlineData("servers.CSV", "servers.CSV")]
    [InlineData("", "export.csv")]
    [InlineData("..\\..\\evil", "evil.csv")]
    [InlineData("a/b/c.csv", "c.csv")]
    [InlineData("bad:name?", "bad_name_.csv")]
    public void CsvFileNamesAreSafe(string requested, string expected) =>
        Assert.Equal(expected, QuasarCsv.FileName(requested));

    [Fact]
    public async Task ExportButtonSavesTheFilteredRowsOfTheVisibleColumns()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.ExportCsv, true)
            .Add(x => x.ExportFileName, "ports.csv")
            .Add(x => x.ShowFilters, true)
            .Add(x => x.ColumnChooser, true)
            .Add(x => x.HeaderContent, HeaderWithPort)
            .Add(x => x.RowTemplate, RowTemplate));

        // Bravo is filtered out, and the Port column is hidden by the user.
        await cut.Find("input.quasar-table-filter").ChangeAsync("!bravo");
        await cut.InvokeAsync(() => cut.Instance.ToggleColumnAsync("Port", visible: false));
        Assert.True(cut.Instance.IsHidden("Port"));
        await cut.FindAll(".quasar-table-toolbar button").First(button => button.TextContent.Contains("Export CSV", StringComparison.Ordinal)).ClickAsync();

        var call = Assert.Single(context.JSInterop.Invocations, invocation => invocation.Identifier == "quasarUi.downloadText");
        Assert.Equal("ports.csv", call.Arguments[0]);
        Assert.Equal("\uFEFFName\r\nAlpha\r\nCharlie\r\n", (string)call.Arguments[1]!);
    }

    [Fact]
    public async Task ExportWritesTheCellTextWhenPropertyAndCellTextDiffer()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.ExportCsv, true)
            .Add(x => x.HeaderContent, HeaderWithCellText));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("tbody tr")));

        await cut.FindAll(".quasar-table-toolbar button").First(button => button.TextContent.Contains("Export CSV", StringComparison.Ordinal)).ClickAsync();

        var call = Assert.Single(context.JSInterop.Invocations, invocation => invocation.Identifier == "quasarUi.downloadText");
        Assert.Contains("Name\r\nAlpha\r\nBravo\r\nCharlie\r\n", (string)call.Arguments[1]!, StringComparison.Ordinal);
    }

    [Fact]
    public void ExportButtonNeedsInMemoryRows()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.LoadData, (_, _) => Task.FromResult(new QuasarTableData<Row>(Rows, Rows.Length)))
            .Add(x => x.ExportCsv, true)
            .Add(x => x.HeaderContent, Header)
            .Add(x => x.RowTemplate, RowTemplate));

        Assert.Empty(cut.FindAll(".quasar-table-toolbar"));
    }

    [Fact]
    public async Task SavedViewIsRestoredAndOnlyKnownThingsAreTaken()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var read = context.JSInterop.Setup<string?>("quasarUi.readLocal", "quasar-table:ports");
        // "r" keeps Charlie and Bravo and drops Alpha, so the restored filter shows in the rows; "Nope" and "Nothing" name no column.
        read.SetResult("{\"sort\":\"Name\",\"desc\":true,\"filters\":{\"Name\":\"r\",\"Nope\":\"x\"},\"hidden\":[\"Nothing\"]}");
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.StateKey, "ports")
            .Add(x => x.ShowFilters, true)
            .Add(x => x.RememberFilters, true)
            .Add(x => x.ColumnChooser, true)
            .Add(x => x.HeaderContent, Header)
            .Add(x => x.RowTemplate, RowTemplate));

        await cut.WaitForAssertionAsync(() =>
        {
            var names = cut.FindAll("tbody tr td:first-child").Select(cell => cell.TextContent).ToArray();
            Assert.Equal(["Charlie", "Bravo"], names, StringComparer.Ordinal);
        });
        Assert.Equal("r", cut.Find("input.quasar-table-filter").GetAttribute("value"));

        // The next save writes back only what was taken: the known filter, and no hidden column.
        await cut.Find("th button.quasar-table-sort").ClickAsync();
        var saved = (string)context.JSInterop.Invocations.Last(invocation => invocation.Identifier == "quasarUi.writeLocal").Arguments[1]!;
        Assert.Contains("\"filters\":{\"Name\":\"r\"}", saved, StringComparison.Ordinal);
        Assert.Contains("\"hidden\":[]", saved, StringComparison.Ordinal);
        Assert.DoesNotContain("Nope", saved, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BrokenSavedViewIsIgnored()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var read = context.JSInterop.Setup<string?>("quasarUi.readLocal", "quasar-table:ports");
        read.SetResult("{not json");
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.StateKey, "ports")
            .Add(x => x.HeaderContent, Header)
            .Add(x => x.RowTemplate, RowTemplate));

        // The view is read after the first draw; once it was asked for and the dispatcher has been drained, it was applied.
        await cut.WaitForAssertionAsync(() => Assert.Contains(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.readLocal"));
        await QuasarFieldClock.DrainAsync(cut);

        Assert.Equal(3, cut.FindAll("tbody tr").Count);
        Assert.DoesNotContain("aria-sort=\"ascending\"", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("aria-sort=\"descending\"", cut.Markup, StringComparison.Ordinal);

        // Positive control with the same wait and drain: a valid saved view in a twin grid IS applied, so "ignored" above is not
        // "not yet processed".
        using var goodRead = context.JSInterop.Setup<string?>("quasarUi.readLocal", "quasar-table:control");
        goodRead.SetResult("{\"sort\":\"Name\",\"desc\":true}");
        using var control = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.StateKey, "control")
            .Add(x => x.HeaderContent, Header)
            .Add(x => x.RowTemplate, RowTemplate));
        await control.WaitForAssertionAsync(() => Assert.Contains(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.readLocal" && Equals(call.Arguments[0], "quasar-table:control")));
        await QuasarFieldClock.DrainAsync(control);

        Assert.Contains("aria-sort=\"descending\"", control.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SortingSavesTheViewUnderTheStateKey()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.StateKey, "ports")
            .Add(x => x.HeaderContent, Header)
            .Add(x => x.RowTemplate, RowTemplate));

        await cut.Find("th button.quasar-table-sort").ClickAsync();

        var write = context.JSInterop.Invocations.Last(invocation => invocation.Identifier == "quasarUi.writeLocal");
        Assert.Equal("quasar-table:ports", write.Arguments[0]);
        Assert.Contains("\"sort\":\"Name\"", (string)write.Arguments[1]!, StringComparison.Ordinal);
    }

    [Fact]
    public void VirtualTableKeepsOnePageAndNoPager()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.RowsPerPage, 1)
            .Add(x => x.Virtualize, true)
            .Add(x => x.Height, "300px")
            .Add(x => x.HeaderContent, Header)
            .Add(x => x.RowTemplate, RowTemplate));

        Assert.Empty(cut.FindAll(".quasar-table-pager"));
        Assert.Equal(Rows.Length, cut.FindAll("tbody tr[data-quasar-win-index]").Count);
    }

    private static void Header(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
    {
        builder.OpenComponent<QuasarTableColumn<Row>>(0);
        builder.AddAttribute(1, "Title", "Name");
        builder.AddAttribute(2, "SortBy", (Func<Row, object?>)(row => row.Name));
        builder.AddAttribute(3, "FilterBy", (Func<Row, string?>)(row => row.Name));
        builder.CloseComponent();
    }

    // Name as in Header, and a Port column that can be filtered (so it would be exported) and hidden.
    private static void HeaderWithPort(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
    {
        Header(builder);
        builder.OpenComponent<QuasarTableColumn<Row>>(4);
        builder.AddAttribute(5, "Title", "Port");
        builder.AddAttribute(6, "FilterBy", (Func<Row, string?>)(row => row.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        builder.CloseComponent();
    }

    private static void HeaderWithCellText(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
    {
        builder.OpenComponent<QuasarTableColumn<Row>>(0);
        builder.AddAttribute(1, "Title", "Name");
        builder.AddAttribute(2, "Property", (System.Linq.Expressions.Expression<Func<Row, object?>>)(row => row.Port));
        builder.AddAttribute(3, "CellText", (Func<Row, string?>)(row => row.Name));
        builder.CloseComponent();
    }

    private static RenderFragment RowTemplate(Row row) => builder =>
    {
        builder.OpenElement(0, "td");
        builder.AddContent(1, row.Name);
        builder.CloseElement();
    };
}
