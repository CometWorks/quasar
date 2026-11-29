using System.Linq.Expressions;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

// Fixes after the deep review (stage 2) for the table family (fix agent DR-B1).
public sealed class QuasarDRFixB1Tests
{
    private sealed record Row(string Id, string Name, int Load);

    private static readonly Row[] Rows = [new("a", "Alpha", 3), new("b", "Bravo", 1), new("c", "Charlie", 2)];

    private static BunitContext Context()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        return context;
    }

    private static RenderFragment NameAndLoad() => builder =>
    {
        builder.OpenComponent<QuasarTableColumn<Row>>(0);
        builder.AddAttribute(1, "Property", (Expression<Func<Row, object?>>)(r => r.Name));
        builder.CloseComponent();
        builder.OpenComponent<QuasarTableColumn<Row>>(2);
        builder.AddAttribute(3, "Property", (Expression<Func<Row, object?>>)(r => r.Load));
        builder.CloseComponent();
    };

    private static Task<string> TextOfAsync(params string[] parts) => QuasarSourceText.ReadCodeAsync(parts);

    // ---- B1-F1: Alt and an arrow on a heading is taken from the browser; a filter box keeps its own keys ----

    [Fact]
    public void AMovableHeadingIsMarkedSoTheScriptCanTakeAltArrowFromTheBrowser()
    {
        using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p.Add(x => x.Items, Rows).Add(x => x.HeaderContent, NameAndLoad()));

        Assert.All(cut.FindAll("thead th"), heading => Assert.Equal("true", heading.GetAttribute("data-quasar-move-keys")));
    }

    [Fact]
    public void AHeadingThatCannotMoveIsNotMarked()
    {
        using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows).Add(x => x.Reorderable, false).Add(x => x.HeaderContent, NameAndLoad()));

        Assert.All(cut.FindAll("thead th"), heading => Assert.Null(heading.GetAttribute("data-quasar-move-keys")));
    }

    [Fact]
    public async Task TheScriptCancelsTheBrowserKeyOnAMarkedHeadingAndKeepsFilterBoxKeysAway()
    {
        var script = await TextOfAsync("Quasar", "wwwroot", "quasar-ui.js");

        var start = script.IndexOf("installColumnMoveKeys", StringComparison.Ordinal);
        Assert.True(start > 0);
        var block = script[start..Math.Min(script.Length, start + 1500)];
        Assert.Contains("[data-quasar-move-keys]", block, StringComparison.Ordinal);
        Assert.Contains("event.preventDefault()", block, StringComparison.Ordinal);
        Assert.Contains("input, select, textarea", block, StringComparison.Ordinal);
        Assert.Contains("event.stopPropagation()", block, StringComparison.Ordinal);
    }

    // ---- B3-F1: the resized classes survive a render that rewrites the class attribute ----

    [Fact]
    public async Task TheScriptPutsTheResizedClassesBackWhenTheClassAttributeIsRewritten()
    {
        var script = await TextOfAsync("Quasar", "wwwroot", "quasar-ui.js");

        Assert.Contains("data-quasar-resized", script, StringComparison.Ordinal);
        Assert.Contains("new MutationObserver", script[script.IndexOf("keepResizedClasses", StringComparison.Ordinal)..], StringComparison.Ordinal);
        Assert.Contains("attributeFilter: ['class']", script, StringComparison.Ordinal);
    }

    // ---- B1-F3: two columns with one key are logged ----

    [Fact]
    public void TwoColumnsWithTheSameKeyAreLoggedOnce()
    {
        using var capture = new QuasarTraceCapture();
        using var context = Context();
        using var cut = context.Render<QuasarTable<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.HeaderContent, (RenderFragment)(builder =>
            {
                for (var index = 0; index < 2; index++)
                {
                    builder.OpenComponent<QuasarTableColumn<Row>>(index * 3);
                    builder.AddAttribute(index * 3 + 1, "Title", "Max");
                    builder.AddAttribute(index * 3 + 2, "CellText", (Func<Row, string?>)(r => r.Name));
                    builder.CloseComponent();
                }
            })));

        Assert.Single(capture.Messages, message => message.Contains("more than one column has the key 'Max'", StringComparison.Ordinal));
    }

    [Fact]
    public void ColumnsWithOwnKeysAreNotLogged()
    {
        using var capture = new QuasarTraceCapture();
        using var context = Context();
        using var cut = context.Render<QuasarTable<Row>>(p => p.Add(x => x.Items, Rows).Add(x => x.HeaderContent, NameAndLoad()));

        Assert.DoesNotContain(capture.Messages, message => message.Contains("more than one column", StringComparison.Ordinal));
    }

    // ---- B1-F4: OnRowClick on a compare table is logged ----

    [Fact]
    public void OnRowClickOnACompareTableIsLoggedLikeTheOtherRowParameters()
    {
        using var capture = new QuasarTraceCapture();
        using var context = Context();
        using var cut = context.Render<QuasarCompareTable<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.OnRowClick, EventCallback.Factory.Create<Row>(this, _ => { }))
            .Add(x => x.HeaderContent, NameAndLoad()));

        Assert.Contains(capture.Messages, message => message.Contains("does not use RowClass, RowAttributes, OnRowClick", StringComparison.Ordinal));
    }

    // ---- B1-F5: the table's own attributes win over an extra attribute of the same name ----

    [Fact]
    public void ExtraAttributesCannotReplaceTheWrapperAttributesTheTableSets()
    {
        using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.CellNavigation, true)
            .Add(x => x.Caption, "Servers")
            .Add(x => x.HeaderContent, NameAndLoad())
            .AddUnmatched("tabindex", "-1")
            .AddUnmatched("data-quasar-cellnav", "off")
            .AddUnmatched("role", "presentation")
            .AddUnmatched("aria-label", "other")
            .AddUnmatched("data-x", "kept"));

        var wrapper = cut.Find(".quasar-table-wrap");
        Assert.Equal("0", wrapper.GetAttribute("tabindex"));
        Assert.Equal("grid", wrapper.GetAttribute("data-quasar-cellnav"));
        Assert.Equal("group", wrapper.GetAttribute("role"));
        Assert.Equal("Servers", wrapper.GetAttribute("aria-label"));
        Assert.Equal("kept", wrapper.GetAttribute("data-x"));
    }

    [Fact]
    public void ExtraAttributesCannotReplaceTheCompareWrapperAttributes()
    {
        using var context = Context();
        using var cut = context.Render<QuasarCompareTable<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.CellNavigation, true)
            .Add(x => x.HeaderContent, NameAndLoad())
            .AddUnmatched("tabindex", "-1"));

        Assert.Equal("0", cut.Find(".quasar-table-wrap").GetAttribute("tabindex"));
    }

    [Fact]
    public void ExtraAttributesCannotReplaceTheDataLabelOfACell()
    {
        using var context = Context();
        using var cut = context.Render<QuasarTableCell>(p => p
            .Add(x => x.Label, "Name")
            .AddUnmatched("data-label", "other")
            .AddUnmatched("data-x", "kept"));

        var cell = cut.Find("td");
        Assert.Equal("Name", cell.GetAttribute("data-label"));
        Assert.Equal("kept", cell.GetAttribute("data-x"));
    }

    // ---- B1-F6: aria-sort only on a heading that can sort ----

    [Fact]
    public void AHeadingThatCannotSortHasNoAriaSort()
    {
        using var context = Context();
        using var cut = context.Render<QuasarTable<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.HeaderContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<QuasarTableColumn<Row>>(0);
                builder.AddAttribute(1, "Property", (Expression<Func<Row, object?>>)(r => r.Name));
                builder.CloseComponent();
                builder.OpenComponent<QuasarTableColumn<Row>>(2);
                builder.AddAttribute(3, "Property", (Expression<Func<Row, object?>>)(r => r.Load));
                builder.AddAttribute(4, "Sortable", false);
                builder.CloseComponent();
            })));

        var headings = cut.FindAll("thead th");
        Assert.Equal("none", headings[0].GetAttribute("aria-sort"));
        Assert.Null(headings[1].GetAttribute("aria-sort"));
    }

    // ---- B1-F7: no empty heading cells ----

    [Fact]
    public void TheSpacersInAGroupRowAndInACompareCornerAreCellsNotEmptyHeadings()
    {
        using var context = Context();
        using var grouped = context.Render<QuasarTable<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple)
            .Add(x => x.HeaderContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<QuasarTableColumnGroup>(0);
                builder.AddAttribute(1, "Title", "Info");
                builder.AddAttribute(2, "ChildContent", NameAndLoad());
                builder.CloseComponent();
            })));

        Assert.Single(grouped.FindAll("tr.quasar-table-groups > td"));
        Assert.DoesNotContain(grouped.FindAll("tr.quasar-table-groups > th"), heading => heading.TextContent.Trim().Length == 0);

        using var compare = context.Render<QuasarCompareTable<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.HeaderContent, NameAndLoad()));

        Assert.Empty(compare.FindAll("th.quasar-compare-corner"));
        Assert.Single(compare.FindAll("td.quasar-compare-corner"));
    }

    // ---- B1-F9: the end buttons of the pager keep focus ----

    [Fact]
    public async Task TheEndButtonsOfThePagerUseAriaDisabledAndIgnoreTheClick()
    {
        var raised = new List<int>();
        using var context = Context();
        using var cut = context.Render<QuasarTablePager>(p => p
            .Add(x => x.Page, 1)
            .Add(x => x.PageSize, 10)
            .Add(x => x.TotalItems, 25)
            .Add(x => x.PageChanged, EventCallback.Factory.Create<int>(this, raised.Add)));

        var previous = cut.Find("button[aria-label='Previous page']");
        Assert.Equal("true", previous.GetAttribute("aria-disabled"));
        Assert.False(previous.HasAttribute("disabled"));
        Assert.Equal("true", cut.Find("button[aria-label='First page']").GetAttribute("aria-disabled"));
        Assert.Null(cut.Find("button[aria-label='Next page']").GetAttribute("aria-disabled"));

        await previous.ClickAsync();
        await cut.Find("button[aria-label='First page']").ClickAsync();
        Assert.Empty(raised);

        await cut.Find("button[aria-label='Next page']").ClickAsync();
        Assert.Equal([2], raised);
    }

    [Fact]
    public void TheLastPageDisablesTheForwardButtonsWithoutTheDisabledAttribute()
    {
        using var context = Context();
        using var cut = context.Render<QuasarTablePager>(p => p
            .Add(x => x.Page, 3)
            .Add(x => x.PageSize, 10)
            .Add(x => x.TotalItems, 25));

        Assert.Equal("true", cut.Find("button[aria-label='Next page']").GetAttribute("aria-disabled"));
        Assert.Equal("true", cut.Find("button[aria-label='Last page']").GetAttribute("aria-disabled"));
        Assert.Empty(cut.FindAll("button[disabled]"));
    }

    // ---- B1-F11: the tab stop of a navigable table has a role and a name ----

    [Fact]
    public void ACellNavigableTableWithACaptionIsAGroupNamedByIt()
    {
        using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows).Add(x => x.CellNavigation, true).Add(x => x.Caption, "Servers").Add(x => x.HeaderContent, NameAndLoad()));

        var wrapper = cut.Find(".quasar-table-wrap");
        Assert.Equal("group", wrapper.GetAttribute("role"));
        Assert.Equal("Servers", wrapper.GetAttribute("aria-label"));
    }

    [Fact]
    public void ATableWithoutCellNavigationHasNoRoleOnItsWrapper()
    {
        using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p.Add(x => x.Items, Rows).Add(x => x.HeaderContent, NameAndLoad()));

        Assert.Null(cut.Find(".quasar-table-wrap").GetAttribute("role"));
    }

    // ---- B1-F12: a compare table asks RowKey once for each record in a render ----

    [Fact]
    public async Task ACompareTableAsksRowKeyOncePerRecordAndNotOncePerField()
    {
        var calls = 0;
        using var context = Context();
        using var cut = context.Render<QuasarCompareTable<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.RowKey, (Func<Row, string>)(r => { calls++; return r.Id; }))
            .Add(x => x.HighlightChanges, true)
            .Add(x => x.HeaderContent, NameAndLoad()));

        calls = 0;
        await cut.InvokeAsync(() => cut.Instance.ReloadAsync());
        cut.Render();

        // Two fields and three records: before the fix every record was asked for in the heading and in each field.
        Assert.InRange(calls, 1, Rows.Length * 2);
        Assert.Equal(Rows.Length, cut.FindAll("thead th[scope=col]:not(.quasar-compare-corner)").Count);
    }

    // ---- B1-F14, F2: one total order for a column that mixes types ----

    [Fact]
    public void MixedTypesFormATotalOrderNumbersBeforeText()
    {
        object[] values = [9, 10, "9", 5.5, "b", "a", 2m, true, new DateTime(2026, 1, 1), new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new object()];
        var comparer = QuasarNullsLastComparer.Ascending;

        foreach (var x in values)
        {
            foreach (var y in values)
            {
                Assert.Equal(Math.Sign(comparer.Compare(x, y)), -Math.Sign(comparer.Compare(y, x)));
                foreach (var z in values)
                {
                    if (comparer.Compare(x, y) <= 0 && comparer.Compare(y, z) <= 0)
                        Assert.True(comparer.Compare(x, z) <= 0, $"{x} <= {y} <= {z} but not {x} <= {z}");
                }
            }
        }
    }

    [Fact]
    public void NumbersOfDifferentTypesCompareAsNumbers()
    {
        var comparer = QuasarNullsLastComparer.Ascending;

        Assert.True(comparer.Compare(5.5, 9) < 0);
        Assert.True(comparer.Compare(9, 10L) < 0);
        Assert.True(comparer.Compare(10, 5.5m) > 0);
        Assert.True(comparer.Compare(9, "9") < 0);
        Assert.Equal(0, comparer.Compare(2, 2.0));
    }

    [Fact]
    public void ASortOfMixedValuesGivesTheSameOrderForAnyInputOrder()
    {
        object?[] values = [10, "9", 9, 5.5, "b", "a"];
        var comparer = QuasarNullsLastComparer.Ascending;

        var forward = values.Order(comparer).ToArray();
        var backward = values.Reverse().Order(comparer).ToArray();

        Assert.Equal(forward, backward);
        Assert.Equal([5.5, 9, 10], forward.Take(3).Select(Convert.ToDouble).ToArray());
    }

    // ---- B1-F15: a column outside a table draws nothing and logs ----

    [Fact]
    public void AColumnOutsideATableDrawsNothingAndLogsOnce()
    {
        using var capture = new QuasarTraceCapture();
        using var context = Context();
        using var cut = context.Render<QuasarTableColumn<Row>>(p => p.Add(x => x.Title, "Lost"));

        Assert.Empty(cut.FindAll("th"));
        Assert.Contains(capture.Messages, message => message.Contains("outside a QuasarTable", StringComparison.Ordinal));
    }

    // ---- P17B-2: a differing field has a visible mark ----

    [Fact]
    public void ADifferingFieldOfACompareTableHasAVisibleMark()
    {
        using var context = Context();
        using var cut = context.Render<QuasarCompareTable<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.HighlightDifferences, true)
            .Add(x => x.HeaderContent, NameAndLoad()));

        Assert.NotEmpty(cut.FindAll("tr.is-different td .quasar-compare-mark[aria-hidden=true]"));
        Assert.Empty(cut.FindAll("tr:not(.is-different) td .quasar-compare-mark"));
    }

    // ---- P17B-6: "Loading" goes through the live region that is always in the page ----

    [Fact]
    public async Task LoadingIsSaidThroughTheAlwaysPresentLiveRegionNotAnInsertedOne()
    {
        var pending = new TaskCompletionSource<QuasarTableData<Row>>();
        using var context = Context();
        using var cut = context.Render<QuasarTable<Row>>(p => p
            .Add(x => x.LoadData, async (_, _) => await pending.Task.WaitAsync(CancellationToken.None))
            .Add(x => x.HeaderContent, NameAndLoad()));

        Assert.Contains("Loading", cut.Find("div[aria-live=polite]").TextContent, StringComparison.Ordinal);
        Assert.Empty(cut.FindAll(".quasar-table-progress[role=status]"));
        Assert.Equal("true", cut.Find(".quasar-table-progress").GetAttribute("aria-hidden"));

        pending.SetResult(new QuasarTableData<Row>(Rows, Rows.Length));
        await cut.WaitForAssertionAsync(() => Assert.Empty(cut.FindAll(".quasar-table-progress")));
    }

    // ---- P17B-7: the column list is not named twice ----

    [Fact]
    public void TheColumnListInsideTheColumnMenuIsNotNamedAgain()
    {
        using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p
            .Add(x => x.Items, Rows).Add(x => x.ColumnChooser, true).Add(x => x.HeaderContent, NameAndLoad()));

        Assert.DoesNotContain(cut.FindAll(".quasar-multiselect-options"), list => list.HasAttribute("aria-label"));
    }

    // ---- P17B-24: a reload that no window reads leaves nothing behind ----

    [Fact]
    public async Task AReloadOfAnInMemoryGridDoesNotLeaveTheKeepRowsMarkSet()
    {
        using var context = Context();
        using var cut = context.Render<QuasarDataGrid<Row>>(p => p.Add(x => x.Items, Rows).Add(x => x.HeaderContent, NameAndLoad()));

        await cut.InvokeAsync(() => cut.Instance.ReloadAsync());

        Assert.False(cut.Instance._keepRows);
    }

    // ---- P17B-25: a symbol alone is no request ----

    [Theory]
    [InlineData("=")]
    [InlineData("= ")]
    [InlineData("!")]
    [InlineData(">")]
    [InlineData("<=")]
    public void ASymbolWithNothingAfterItFiltersNothing(string rule)
    {
        Assert.True(QuasarTableFilter.Matches("abc", rule));
        Assert.True(QuasarTableFilter.Matches(string.Empty, rule));
    }

    [Fact]
    public void AnExactRuleStillMatchesExactly()
    {
        Assert.True(QuasarTableFilter.Matches("abc", "=abc"));
        Assert.False(QuasarTableFilter.Matches("abcd", "=abc"));
    }

    // ---- P17D2-17: the refusal of an "on" name says why ----

    [Fact]
    public void ARowAttributeThatStartsWithOnIsRefusedWithAMessageThatSaysSo()
    {
        using var capture = new QuasarTraceCapture();
        using var context = Context();
        using var cut = context.Render<QuasarTable<Row>>(p => p
            .Add(x => x.Items, Rows)
            .Add(x => x.RowAttributes, (Func<Row, IReadOnlyDictionary<string, object>?>)(_ => new Dictionary<string, object> { ["online"] = "yes" }))
            .Add(x => x.HeaderContent, NameAndLoad()));

        Assert.Contains(capture.Messages, message => message.Contains("'online'", StringComparison.Ordinal)
            && message.Contains("starts with 'on'", StringComparison.Ordinal));
        Assert.DoesNotContain("online=", cut.Markup, StringComparison.Ordinal);
    }
}
