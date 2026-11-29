using System.Globalization;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>Tests for the problems the independent reviews found in the later controls.</summary>
public sealed class QuasarReviewFixTests
{
    private sealed record TreeNode(string Id, List<TreeNode> Kids);

    private sealed record GridRow(string Name);

    // A row without value equality, so only its key (and not an equal copy) can find it again.
    private sealed class KeyedRow(string name)
    {
        public string Name { get; } = name;
    }

    private sealed class Identity : ComponentBase
    {
        public static int Created;

        private readonly int _id = Interlocked.Increment(ref Created);

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "span");
            builder.AddAttribute(1, "class", "identity");
            builder.AddContent(2, _id.ToString(CultureInfo.InvariantCulture));
            builder.CloseElement();
        }
    }

    [Fact]
    public async Task KeptAliveTabsKeepTheirOwnContentWhateverTheOrderTheyWereVisitedIn()
    {
        QuasarTabItem[] tabs =
        [
            new("a", "A", builder => { builder.OpenComponent<Identity>(0); builder.CloseComponent(); }),
            new("b", "B", builder => { builder.OpenComponent<Identity>(0); builder.CloseComponent(); }),
            new("c", "C", builder => { builder.OpenComponent<Identity>(0); builder.CloseComponent(); }),
        ];
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTabs>(p => p.Add(x => x.Tabs, tabs).Add(x => x.KeepAlive, true));

        var positions = new Dictionary<string, int>(StringComparer.Ordinal) { ["a"] = 0, ["b"] = 1, ["c"] = 2 };
        string IdIn(string tab) => cut.Find("[role=tabpanel][aria-labelledby$='-tab-" + positions[tab].ToString(CultureInfo.InvariantCulture) + "'] .identity").TextContent;

        var first = IdIn("a");
        await cut.FindAll("[role=tab]")[2].ClickAsync();
        var third = IdIn("c");
        await cut.FindAll("[role=tab]")[1].ClickAsync();
        var second = IdIn("b");

        await cut.FindAll("[role=tab]")[0].ClickAsync();
        Assert.Equal(first, IdIn("a"));
        await cut.FindAll("[role=tab]")[2].ClickAsync();
        Assert.Equal(third, IdIn("c"));
        await cut.FindAll("[role=tab]")[1].ClickAsync();
        Assert.Equal(second, IdIn("b"));
        Assert.Equal(3, new[] { first, second, third }.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task ComboboxKeepsTheTextBeingTypedAfterThePauseThatCommitsIt()
    {
        QuasarOption<int?>[] items = [new(1, "Alpha"), new(2, "Beta")];

        // The pause runs on a fake clock, moved past it, so the commit has really happened before the check.
        var committed = new QuasarSyncList<int?>();
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = context.Render<QuasarCombobox<int?>>(p => p
            .Add(x => x.Items, items)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<int?>(this, committed.Add)));

        // The input event waits for the list's search pause, which is on the same fake clock, so its task is kept while the
        // clock moves past both pauses.
        var typing = cut.Find("input").InputAsync("Al");
        await QuasarFieldClock.SettleAsync(cut);
        time.Advance(TimeSpan.FromSeconds(1));
        await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
        await QuasarFieldClock.DrainAsync(cut);

        // "Al" matches no option, so no value is raised, and the text being typed stays.
        Assert.Equal(0, committed.Count);
        Assert.Equal("Al", cut.Find("input").GetAttribute("value"));
        Assert.Contains("Choose one of the options.", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PlayResumesTheSlideshowEvenWhileThePointerIsStillOnTheButton()
    {
        // The slideshow's clock is a fake one that moves only when the test moves it.
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = context.Render<QuasarCarousel<string>>(p => p
            .Add(x => x.Label, "Gallery")
            .Add(x => x.AutoPlayMilliseconds, 600_000)
            .Add(x => x.Items, ["a", "b"]));

        await cut.Find(".quasar-carousel").TriggerEventAsync("onmouseenter", new MouseEventArgs());
        Assert.Equal("polite", cut.Find(".quasar-carousel-viewport").GetAttribute("aria-live"));

        await cut.Find("[aria-label='Pause slideshow']").ClickAsync();

        // Paused: a whole pause of the clock changes no slide (the control for the step below).
        time.Advance(TimeSpan.FromMilliseconds(600_000));
        await QuasarFieldClock.DrainAsync(cut);
        Assert.Contains("is-active", cut.FindAll(".quasar-carousel-dot")[0].ClassName, StringComparison.Ordinal);

        await cut.Find("[aria-label='Start slideshow']").ClickAsync();
        Assert.Equal("off", cut.Find(".quasar-carousel-viewport").GetAttribute("aria-live"));

        // Playing again with the pointer still on the carousel: the next pause of the clock moves to the next slide.
        time.Advance(TimeSpan.FromMilliseconds(600_000));
        await cut.WaitForAssertionAsync(() => Assert.Contains("is-active", cut.FindAll(".quasar-carousel-dot")[1].ClassName, StringComparison.Ordinal));
    }

    [Fact]
    public void LoopingTreeDataCannotGrowWithoutBound()
    {
        var a = new TreeNode("A", []);
        var b = new TreeNode("B", []);
        var c = new TreeNode("C", []);
        a.Kids.AddRange([b, c]);
        b.Kids.AddRange([a, c]);
        c.Kids.AddRange([a, b]);

        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarTreeView<TreeNode>>(p => p
            .Add(x => x.Label, "Loop")
            .Add(x => x.Items, [a])
            .Add(x => x.Key, node => node.Id)
            .Add(x => x.Children, node => node.Kids)
            .Add(x => x.InitiallyExpanded, ["A", "B", "C"]));

        Assert.InRange(cut.FindAll("[role=treeitem]").Count, 1, 20);
    }

    [Fact]
    public async Task NumberInCultureModeTakesWholeNumbersOnlyForWholeNumberTypes()
    {
        var value = 5;
        await using var context = new BunitContext();

        // A refused text is replaced in the same input by the page script, so any script call is accepted.
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarNumberField<int>>(p => p
            .Add(x => x.Value, value)
            .Add(x => x.Culture, QuasarTestCultures.Get("de-DE"))
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<int>(this, next => value = next)));

        await cut.Find("input").ChangeAsync("1,5");
        Assert.Equal(5, value);

        await cut.Find("input").ChangeAsync("1.200");
        Assert.Equal(1200, value);
    }

    [Fact]
    public async Task NumberNeverTakesNotANumberOrInfinity()
    {
        double? value = 1;
        await using var context = new BunitContext();

        // A refused text is replaced in the same input by the page script, so any script call is accepted.
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var plain = context.Render<QuasarNumberField<double?>>(p => p
            .Add(x => x.Value, value)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<double?>(this, next => value = next)));

        // A positive control: a plain number reaches the field and is taken, so the refusals below are the field's own.
        await plain.Find("input").ChangeAsync("2");
        Assert.Equal(2d, value);

        await plain.Find("input").ChangeAsync("NaN");
        await plain.Find("input").ChangeAsync("1e999");

        using var cultured = context.Render<QuasarNumberField<double?>>(p => p
            .Add(x => x.Value, value)
            .Add(x => x.Culture, CultureInfo.InvariantCulture)
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<double?>(this, next => value = next)));
        await cultured.Find("input").ChangeAsync("Infinity");

        Assert.Equal(2d, value);
    }

    [Fact]
    public async Task CalendarStopsAtTheFirstDateInsteadOfThrowing()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarCalendar>(p => p.Add(x => x.Value, DateOnly.MinValue));

        await cut.Find("button[aria-label='Previous month']").ClickAsync();
        await cut.Find("table").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowLeft" });
        await cut.Find("table").KeyDownAsync(new KeyboardEventArgs { Key = "PageUp", ShiftKey = true });

        Assert.NotEmpty(cut.FindAll(".quasar-calendar-day"));
    }

    [Fact]
    public async Task CalendarStopsAtTheLastDateInsteadOfThrowing()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarCalendar>(p => p.Add(x => x.Value, DateOnly.MaxValue));

        await cut.Find("button[aria-label='Next month']").ClickAsync();
        await cut.Find("table").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight" });
        await cut.Find("table").KeyDownAsync(new KeyboardEventArgs { Key = "PageDown", ShiftKey = true });

        Assert.NotEmpty(cut.FindAll(".quasar-calendar-day"));
    }

    [Fact]
    public async Task CalendarFollowsAValueTheParentChanges()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarCalendar>(p => p.Add(x => x.Value, new DateOnly(2026, 3, 15)));

        cut.Render(p => p.Add(x => x.Value, new DateOnly(2026, 8, 2)));

        Assert.Equal(new DateOnly(2026, 8, 1).ToString("MMMM yyyy", CultureInfo.CurrentCulture), cut.Find(".quasar-calendar-title").TextContent);
        Assert.Equal("2", cut.Find(".quasar-calendar-day[tabindex='0']").TextContent);
    }

    [Fact]
    public void AMaliciousPageLabelFormatCannotAskForAHugeString()
    {
        using var context = new BunitContext();

        // Only the literal "{0}" is replaced, so a width in a format item is never applied: the text stays as it is.
        using var cut = context.Render<QuasarPagination>(p => p
            .Add(x => x.PageCount, 3)
            .Add(x => x.PageLabelFormat, "{0,2000000000}"));
        Assert.Equal("{0,2000000000}", PageOneLabel(cut));

        // A format longer than 100 characters is not used at all, whatever it holds.
        using var tooLong = context.Render<QuasarPagination>(p => p
            .Add(x => x.PageCount, 3)
            .Add(x => x.PageLabelFormat, "{0}" + new string('x', 98)));
        Assert.Equal("Page " + 1.ToString(CultureInfo.CurrentCulture), PageOneLabel(tooLong));

        // One of exactly 100 characters is still used.
        using var longest = context.Render<QuasarPagination>(p => p
            .Add(x => x.PageCount, 3)
            .Add(x => x.PageLabelFormat, "{0}" + new string('x', 97)));
        Assert.Equal(1.ToString(CultureInfo.CurrentCulture) + new string('x', 97), PageOneLabel(longest));
    }

    private static string? PageOneLabel(IRenderedComponent<QuasarPagination> cut) =>
        cut.FindAll("button.quasar-pagination-button")
            .Single(button => string.Equals(button.TextContent.Trim(), 1.ToString(CultureInfo.CurrentCulture), StringComparison.Ordinal))
            .GetAttribute("aria-label");

    [Fact]
    public void AnyNamedFrameGetsNoopener()
    {
        using var context = new BunitContext();
        using var named = context.Render<QuasarButton>(p => p.Add(x => x.Href, "https://example.com/").Add(x => x.Target, "docs").AddChildContent("Open"));
        using var own = context.Render<QuasarButton>(p => p.Add(x => x.Href, "https://example.com/").Add(x => x.Target, "_self").AddChildContent("Open"));

        Assert.Equal("noopener noreferrer", named.Find("a").GetAttribute("rel"));
        Assert.Null(own.Find("a").GetAttribute("rel"));
    }

    [Fact]
    public async Task ADisclosureOpenedByItsParentClosesTheOthersInAnAccordion()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarAccordion>(p => p.AddChildContent(builder =>
        {
            builder.OpenComponent<QuasarDisclosure>(0);
            builder.AddComponentParameter(1, nameof(QuasarDisclosure.Summary), "One");
            builder.AddComponentParameter(2, nameof(QuasarDisclosure.Open), true);
            builder.CloseComponent();
            builder.OpenComponent<QuasarDisclosure>(3);
            builder.AddComponentParameter(4, nameof(QuasarDisclosure.Summary), "Two");
            builder.CloseComponent();
        }));

        await cut.FindAll("summary")[1].ClickAsync();

        var details = cut.FindAll("details");
        Assert.False(details[0].HasAttribute("open"));
        Assert.True(details[1].HasAttribute("open"));
    }

    [Fact]
    public async Task TheLastPageIsShownWhenTheServerHasFewerRowsThanThePageNeeds()
    {
        var calls = new List<int>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarDataGrid<GridRow>>(p => p
            .Add(x => x.RowsPerPage, 10)
            .Add(x => x.RowTemplate, row => builder =>
            {
                builder.OpenElement(0, "td");
                builder.AddContent(1, row.Name);
                builder.CloseElement();
            })
            .Add(x => x.LoadData, (state, _) =>
            {
                calls.Add(state.Page);

                // 15 rows for the first two requests, then 10: page 2 has gone away.
                var total = calls.Count <= 2 ? 15 : 10;
                return Task.FromResult(state.Page == 2 && total == 10
                    ? new QuasarTableData<GridRow>([], 10)
                    : new QuasarTableData<GridRow>([new GridRow("Row " + state.Page.ToString(CultureInfo.InvariantCulture))], total));
            }));
        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("tbody tr")));
        await cut.FindAll(".quasar-page-button").First(button => button.GetAttribute("aria-label") == "Page 2").ClickAsync();
        await cut.WaitForAssertionAsync(() => Assert.Equal([1, 2], calls));

        // The server now has only 10 rows, so page 2 is empty. The grid asks again for page 1 and shows it.
        await cut.InvokeAsync(() => cut.Instance.ReloadAsync());

        await cut.WaitForAssertionAsync(() => Assert.Equal("Row 1", Assert.Single(cut.FindAll("tbody td")).TextContent.Trim()));
        Assert.Equal([1, 2, 2, 1], calls);
    }

    [Fact]
    public async Task AnEditedRowIsFoundByItsKeyEvenWhenAReloadReturnsNewObjects()
    {
        var rows = new List<KeyedRow> { new("Alpha"), new("Bravo") };
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarDataGrid<KeyedRow>>(p => p
            .Add(x => x.Items, rows)
            .Add(x => x.RowKey, row => row.Name)
            .Add(x => x.RowTemplate, row => builder =>
            {
                builder.OpenElement(0, "td");
                builder.AddContent(1, row.Name);
                builder.CloseElement();
            })
            .Add(x => x.EditTemplate, row => builder =>
            {
                builder.OpenElement(0, "td");
                builder.AddContent(1, "Editing " + row.Name);
                builder.CloseElement();
            }));

        await cut.InvokeAsync(() => cut.Instance.BeginEditAsync(new KeyedRow("Bravo")));

        Assert.Contains("Editing Bravo", cut.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Editing Alpha", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFooterTurnsColumnReorderOff()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarDataGrid<GridRow>>(p => p
            .Add(x => x.Items, [new GridRow("Alpha")])
            .Add(x => x.FooterContent, builder => builder.AddMarkupContent(0, "<td>Total</td>"))
            .Add(x => x.HeaderContent, builder =>
            {
                builder.OpenComponent<QuasarTableColumn<GridRow>>(0);
                builder.AddAttribute(1, "Title", "Name");
                builder.AddAttribute(2, "CellText", (Func<GridRow, string?>)(row => row.Name));
                builder.CloseComponent();
            }));
        await cut.WaitForAssertionAsync(() => Assert.NotEmpty(cut.FindAll("tbody td")));

        Assert.False(cut.Instance.CanReorder);
    }

    [Fact]
    public async Task ASavedViewCannotHideAColumnOrFilterRowsWhenTheMenuAndFilterBoxesAreOff()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var read = context.JSInterop.Setup<string?>("quasarUi.readLocal", "quasar-table:old");
        // The saved sort shows once the view has been read, so the checks below run after it was applied.
        read.SetResult("{\"sort\":\"Name\",\"desc\":true,\"hidden\":[\"Name\"],\"filters\":{\"Name\":\"zzz\"}}");
        using var cut = context.Render<QuasarDataGrid<GridRow>>(p => p
            .Add(x => x.Items, [new GridRow("Alpha"), new GridRow("Bravo")])
            .Add(x => x.StateKey, "old")
            .Add(x => x.HeaderContent, builder =>
            {
                // The column draws its own cells, so a hidden column would hide its cells as well as its heading.
                builder.OpenComponent<QuasarTableColumn<GridRow>>(0);
                builder.AddAttribute(1, "Title", "Name");
                builder.AddAttribute(2, "CellText", (Func<GridRow, string?>)(row => row.Name));
                builder.AddAttribute(3, "SortBy", (Func<GridRow, object?>)(row => row.Name));
                builder.AddAttribute(4, "FilterBy", (Func<GridRow, string?>)(row => row.Name));
                builder.CloseComponent();
            }));

        await cut.WaitForAssertionAsync(() => Assert.Equal("Bravo", cut.Find("tbody td").TextContent.Trim()));

        // Neither the column menu nor the filter boxes are on, so nothing may be hidden or filtered by a saved view.
        Assert.Equal(2, cut.FindAll("tbody tr").Count);
        Assert.False(cut.Instance.IsHidden("Name"));
        Assert.All(cut.FindAll("tbody td"), cell => Assert.False(cell.HasAttribute("hidden")));
        Assert.False(cut.Find("thead th").HasAttribute("hidden"));
    }
}
