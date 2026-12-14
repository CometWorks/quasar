using System.Globalization;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

// Property columns, drag and drop, row reorder and the comparison table.
public sealed class QuasarTableGridTests
{
    private sealed record Owner(string Name);

    private sealed record Server(string Name, int Players, DateTime Started, Owner? Owner, bool Online);

    private static readonly Server[] Servers =
    [
        new("Alpha", 12000, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), new Owner("Ann"), true),
        new("Bravo", 7, new DateTime(2026, 3, 4, 0, 0, 0, DateTimeKind.Utc), null, false),
        new("Charlie", 300, new DateTime(2025, 12, 31, 0, 0, 0, DateTimeKind.Utc), new Owner("Cy"), true),
    ];

    private static void PropertyColumns(RenderTreeBuilder builder)
    {
        builder.OpenComponent<QuasarTableColumn<Server>>(0);
        builder.AddAttribute(1, "Property", (System.Linq.Expressions.Expression<Func<Server, object?>>)(s => s.Name));
        builder.CloseComponent();
        builder.OpenComponent<QuasarTableColumn<Server>>(2);
        builder.AddAttribute(3, "Property", (System.Linq.Expressions.Expression<Func<Server, object?>>)(s => s.Players));
        builder.AddAttribute(4, "Format", "N0");
        builder.CloseComponent();
        builder.OpenComponent<QuasarTableColumn<Server>>(5);
        builder.AddAttribute(6, "Property", (System.Linq.Expressions.Expression<Func<Server, object?>>)(s => s.Owner!.Name));
        builder.AddAttribute(7, "Title", "Run by");
        builder.CloseComponent();
    }

    private static string[] Headings(IRenderedComponent<QuasarDataGrid<Server>> cut) =>
        cut.FindAll("thead th").Select(heading => heading.TextContent.Trim()).Where(text => text.Length > 0).ToArray();

    private static string[] Column(IRenderedComponent<QuasarDataGrid<Server>> cut, int index) =>
        cut.FindAll("tbody tr").Select(row => row.QuerySelectorAll("td")[index].TextContent).ToArray();

    [Fact]
    public async Task APropertyColumnNeedsOnlyTheProperty()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.HeaderContent, PropertyColumns));

        await cut.WaitForAssertionAsync(() => Assert.Equal(["Name", "Players", "Run by"], Headings(cut), StringComparer.Ordinal));

        Assert.Equal(["Alpha", "Bravo", "Charlie"], Column(cut, 0), StringComparer.Ordinal);
        Assert.Equal(12000.ToString("N0", CultureInfo.CurrentCulture), Column(cut, 1)[0]);
        Assert.Equal(["Ann", string.Empty, "Cy"], Column(cut, 2), StringComparer.Ordinal);
    }

    [Fact]
    public async Task APropertyColumnSortsByItsProperty()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.HeaderContent, PropertyColumns));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, Headings(cut).Length));

        await cut.FindAll("thead button.quasar-table-sort")[1].ClickAsync();

        // Numbers sort as numbers, not as text: 7, 300, 12,000.
        Assert.Equal(["Bravo", "Charlie", "Alpha"], Column(cut, 0), StringComparer.Ordinal);
    }

    [Fact]
    public async Task AColumnWhosePropertyIsNotAPropertyStillDrawsTheTableAndTheLogSaysWhy()
    {
        using var capture = new QuasarTraceCapture();
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.HeaderContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<QuasarTableColumn<Server>>(0);
                builder.AddAttribute(1, "Title", "Shouted");
                builder.AddAttribute(2, "Property", (System.Linq.Expressions.Expression<Func<Server, object?>>)(s => s.Name.ToUpperInvariant()));
                builder.CloseComponent();
                PropertyColumns(builder);
            })));

        await cut.WaitForAssertionAsync(() => Assert.Equal(Servers.Length, cut.FindAll("tbody tr").Count));
        Assert.Contains(capture.Messages, message => message.Contains("QuasarTableColumn 'Shouted'", StringComparison.Ordinal)
            && message.Contains("is not a property of the row", StringComparison.Ordinal));
    }

    [Fact]
    public void APropertyThatIsNotAPropertyIsRefusedWithAClearMessage()
    {
        var error = Assert.Throws<ArgumentException>(() =>
            QuasarMember.Of<Server>(s => s.Name.ToUpperInvariant()));

        Assert.Contains("CellText", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("RegionName", "Region Name")]
    [InlineData("CPULoad", "CPU Load")]
    [InlineData("Name", "Name")]
    public void TitlesComeFromThePropertyName(string name, string expected)
    {
        Assert.Equal(expected, QuasarMember.Of(ProbeExpression(name)).Title);
    }

    private sealed class Probe
    {
        public string? RegionName => null;

        public int CPULoad => 0;

        public string? Name => null;
    }

    private static System.Linq.Expressions.Expression<Func<Probe, object?>> ProbeExpression(string name) => name switch
    {
        "RegionName" => probe => probe.RegionName,
        "CPULoad" => probe => probe.CPULoad,
        _ => probe => probe.Name,
    };

    [Fact]
    public async Task DroppingAHeadingOnAnotherMovesTheColumn()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.HeaderContent, PropertyColumns));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, Headings(cut).Length));

        await cut.InvokeAsync(() =>
        {
            cut.Instance.BeginColumnDrag("Run by");
            return cut.Instance.DropColumnAsync("Name");
        });

        Assert.Equal(["Run by", "Name", "Players"], Headings(cut), StringComparer.Ordinal);
    }

    [Fact]
    public async Task RowReorderRaisesTheMoveAndTheListFollows()
    {
        var list = new List<Server>(Servers);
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
            .Add(x => x.HeaderContent, PropertyColumns));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, cut.FindAll("tbody tr").Count));

        await cut.FindAll("tbody tr")[0].QuerySelectorAll("button")[1].ClickAsync();

        Assert.Equal([new QuasarReorderEventArgs(0, 1)], moves);
        Assert.Equal(["Bravo", "Alpha", "Charlie"], Column(cut, 1), StringComparer.Ordinal);
    }

    [Fact]
    public async Task RowReorderIsDisabledWhileASortIsActive()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.RowReorder, true)
            .Add(x => x.OnRowReorder, EventCallback.Factory.Create<QuasarReorderEventArgs>(this, _ => { }))
            .Add(x => x.HeaderContent, PropertyColumns));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, cut.FindAll("tbody tr").Count));
        Assert.False(cut.FindAll("tbody .quasar-table-handle button")[1].HasAttribute("disabled"));

        await cut.FindAll("thead button.quasar-table-sort")[0].ClickAsync();

        Assert.All(cut.FindAll("tbody .quasar-table-handle button"), button => Assert.True(button.HasAttribute("disabled")));
    }

    [Fact]
    public async Task RowReorderNeedsAHandler()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.RowReorder, true)
            .Add(x => x.HeaderContent, PropertyColumns));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, cut.FindAll("tbody tr").Count));

        Assert.Empty(cut.FindAll(".quasar-table-handle"));
    }

    [Fact]
    public async Task TheComparisonTableMarksFieldsThatDiffer()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarCompareTable<Server>>(p => p
            .Add(x => x.Items, [Servers[0], Servers[2]])
            .Add(x => x.Caption, "Servers")
            .Add(x => x.RowLabel, (Func<Server, string>)(s => s.Name))
            .Add(x => x.HighlightDifferences, true)
            .Add(x => x.HeaderContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<QuasarTableColumn<Server>>(0);
                builder.AddAttribute(1, "Property", (System.Linq.Expressions.Expression<Func<Server, object?>>)(s => s.Players));
                builder.CloseComponent();
                builder.OpenComponent<QuasarTableColumn<Server>>(2);
                builder.AddAttribute(3, "Property", (System.Linq.Expressions.Expression<Func<Server, object?>>)(s => s.Online));
                builder.CloseComponent();
            })));

        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("tbody tr").Count));

        Assert.Equal(["Alpha", "Charlie"], cut.FindAll("thead th[scope=col]:not(.quasar-compare-corner)").Select(th => th.TextContent.Trim()).ToArray(), StringComparer.Ordinal);
        Assert.True(cut.FindAll("tbody tr")[0].ClassList.Contains("is-different"));
        Assert.False(cut.FindAll("tbody tr")[1].ClassList.Contains("is-different"));
        Assert.Equal("row", cut.FindAll("tbody tr")[0].QuerySelector("th")!.GetAttribute("scope"));
    }

    [Fact]
    public async Task TheComparisonTableSortsItsRecordsByAField()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarCompareTable<Server>>(p => p
            .Add(x => x.Items, Servers)
            .Add(x => x.RowLabel, (Func<Server, string>)(s => s.Name))
            .Add(x => x.HeaderContent, PropertyColumns));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, cut.FindAll("tbody tr").Count));

        await cut.FindAll("tbody th button.quasar-table-sort")[1].ClickAsync();

        Assert.Equal(["Bravo", "Charlie", "Alpha"], cut.FindAll("thead th[scope=col]:not(.quasar-compare-corner)").Select(th => th.TextContent.Trim()).ToArray(), StringComparer.Ordinal);
    }
}
