using System.Globalization;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Quasar.Client.Ui.Toasts;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Fixes after the complete run C3 (agent HXP): product code items 1-19 and the code side of item 27. A button link and an
/// icon button link that open another page, a skeleton table with a style, a column format the value rejects, a nullable
/// property chain, the tree's null key and in-place keys, the toast clock, the required text size, the reorder list's
/// announcement, the listbox filter, the date field's early years, and the grid's copy. The browser script and stylesheet
/// have no browser here: their fixes are pinned by text and proved by the plugin-check browser run (ui-extras-deep-check.mjs).
/// </summary>
public sealed class QuasarC3FixHXPTests
{
    private sealed record Row(string Name, DateTime? LastSeen, int Load);

    // A clock whose wall time can be stepped without moving its steady timestamp or its timers, as a clock change does.
    private sealed class StepClock : TimeProvider
    {
        private readonly FakeTimeProvider _inner = new();

        /// <summary>How far the wall clock (not the steady timestamp) has been moved.</summary>
        public TimeSpan WallStep { get; set; }

        public override long TimestampFrequency => _inner.TimestampFrequency;

        public void Advance(TimeSpan by) => _inner.Advance(by);

        public override DateTimeOffset GetUtcNow() => _inner.GetUtcNow() + WallStep;

        public override long GetTimestamp() => _inner.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            _inner.CreateTimer(callback, state, dueTime, period);
    }

    private static Task<string> RepositoryTextAsync(params string[] parts) => QuasarSourceText.ReadCodeAsync(parts);

    // ---- 1: the icon button link ----

    [Fact]
    public void AnIconButtonLinkWithATargetGetsTheRelThatKeepsTheOpenedPageAway()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarIconButton>(p => p
            .Add(x => x.Label, "Docs")
            .Add(x => x.Icon, QuasarIcons.Menu)
            .Add(x => x.Href, "https://example.com/docs")
            .AddUnmatched("target", "_blank"));

        var link = cut.Find("a");
        Assert.Equal("_blank", link.GetAttribute("target"));
        Assert.Equal("noopener noreferrer", link.GetAttribute("rel"));
        Assert.Equal("https://example.com/docs", link.GetAttribute("href"));
    }

    [Fact]
    public void AnIconButtonLinkKeepsTheWordsOfARelItIsGivenAndAddsTheMissingOnes()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarIconButton>(p => p
            .Add(x => x.Label, "Docs")
            .Add(x => x.Icon, QuasarIcons.Menu)
            .Add(x => x.Href, "/docs")
            .AddUnmatched("target", "_blank")
            .AddUnmatched("rel", "author"));

        Assert.Equal("author noopener noreferrer", cut.Find("a").GetAttribute("rel"));
    }

    [Fact]
    public void AnIconButtonLinkWithoutATargetGetsNoRel()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarIconButton>(p => p
            .Add(x => x.Label, "Docs")
            .Add(x => x.Icon, QuasarIcons.Menu)
            .Add(x => x.Href, "/docs"));

        Assert.Null(cut.Find("a").GetAttribute("rel"));
        Assert.Null(cut.Find("a").GetAttribute("target"));
    }

    // ---- 2: the skeleton table's style ----

    [Fact]
    public void ASkeletonTableKeepsItsColumnCountWhenTheCallerGivesAStyle()
    {
        using var context = new BunitContext();
        context.Renderer.SetRendererInfo(new RendererInfo("WebAssembly", true));
        using var cut = context.Render<QuasarSkeletonTable>(p => p
            .Add(x => x.Columns, 7)
            .AddUnmatched("style", "width:50%")
            .AddUnmatched("data-probe", "x"));

        var root = cut.Find("div.quasar-skeleton-table");
        Assert.Equal("--quasar-skeleton-columns:7;width:50%", root.GetAttribute("style"));
        Assert.Equal("x", root.GetAttribute("data-probe"));
    }

    [Fact]
    public void ASkeletonTableWithoutAStyleDrawsOnlyTheColumnCount()
    {
        using var context = new BunitContext();
        context.Renderer.SetRendererInfo(new RendererInfo("WebAssembly", true));
        using var cut = context.Render<QuasarSkeletonTable>(p => p.Add(x => x.Columns, 3));

        Assert.Equal("--quasar-skeleton-columns:3", cut.Find("div.quasar-skeleton-table").GetAttribute("style"));
    }

    // ---- 3: a column format the type rejects ----

    [Fact]
    public void AFormatTheValueTypeRejectsShowsThePlainValueAndDoesNotThrow()
    {
        var when = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc);

        var text = QuasarMember.CellText(when, "Q");

        Assert.Equal(when.ToString(null, CultureInfo.CurrentCulture), text);
        Assert.Equal("1.50", QuasarMember.CellText(1.5m, "0.00").Replace(',', '.'));
    }

    [Fact]
    public void ATableColumnWithAFormatTheValueRejectsStillDrawsItsCells()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var rows = new[] { new Row("Alpha", new DateTime(2026, 3, 4, 0, 0, 0, DateTimeKind.Utc), 5) };
        using var cut = context.Render<QuasarTable<Row>>(p => p
            .Add(x => x.Items, rows)
            .Add(x => x.HeaderContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<QuasarTableColumn<Row>>(0);
                builder.AddAttribute(1, "Property", (System.Linq.Expressions.Expression<Func<Row, object?>>)(r => r.LastSeen));
                builder.AddAttribute(2, "Format", "Q");
                builder.CloseComponent();
            })));

        Assert.Contains("2026", cut.Find("tbody td").TextContent, StringComparison.Ordinal);
    }

    // ---- 4: a property through a nullable value type with nothing in it ----

    [Fact]
    public void APropertyThroughAnEmptyNullableGivesNullInsteadOfThrowing()
    {
        var access = QuasarMember.Of<Row>(r => r.LastSeen!.Value.Year);

        Assert.Null(access.Get(new Row("Alpha", null, 1)));
        Assert.Equal(2026, access.Get(new Row("Beta", new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), 1)));
    }

    // ---- 8, 9: the tree ----

    private sealed record Node(string Id, string? Key, List<Node> Kids);

    private static IRenderedComponent<QuasarTreeView<Node>> RenderTree(BunitContext context, IReadOnlyList<Node> nodes, Action<ComponentParameterCollectionBuilder<QuasarTreeView<Node>>>? extra = null) =>
        context.Render<QuasarTreeView<Node>>(p =>
        {
            p.Add(x => x.Label, "Hosts")
                .Add(x => x.Items, nodes)
                .Add(x => x.Children, n => n.Kids)
                .Add(x => x.Text, n => n.Id)
                .Add(x => x.Key, n => n.Key!);
            extra?.Invoke(p);
        });

    [Fact]
    public void AnItemWhoseKeyIsNullIsDrawnAndDoesNotThrow()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var nodes = new[] { new Node("first", null, []), new Node("second", null, []), new Node("third", "c", []) };

        using var cut = RenderTree(context, nodes);

        Assert.Equal(3, cut.FindAll("li[role=treeitem]").Count);
    }

    [Fact]
    public void KeysTheCallerChangedInPlaceAreNoticedWhenTheTreeIsRenderedAgain()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var nodes = new[] { new Node("first", "a", []), new Node("second", "b", []) };
        var keys = new List<string> { "a" };
        using var cut = RenderTree(context, nodes, p => p.Add(x => x.ShowCheckboxes, true).Add(x => x.CheckedKeys, keys));
        Assert.Equal([true, false], cut.FindAll("input.quasar-tree-check").Select(box => box.HasAttribute("checked")).ToArray());

        keys.Add("b");
        cut.Render(p => p.Add(x => x.CheckedKeys, keys));

        Assert.Equal([true, true], cut.FindAll("input.quasar-tree-check").Select(box => box.HasAttribute("checked")).ToArray());
    }

    // ---- 10: the toast clock ----

    [Fact]
    public void AStepOfTheWallClockWhileAToastIsHeldDoesNotChangeItsRemainingTime()
    {
        var clock = new StepClock();
        using var service = new QuasarToastService(clock, new QuasarToastHostOptions());
        var id = service.Add("Held", configure: options => options.Duration = TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(3));

        // An hour forward on the wall clock, as a clock change would do, while the toast is held.
        clock.WallStep = TimeSpan.FromHours(1);
        service.Pause(id);
        Assert.Single(service.Snapshot);

        clock.WallStep = TimeSpan.FromHours(-1);
        service.Resume(id);
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.Single(service.Snapshot);

        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Empty(service.Snapshot);
    }

    // ---- 11: the required text's size ----

    [Fact]
    public void ATemplateWithVeryManyMarkersDoesNotOverflowTheTextSize()
    {
        var template = string.Concat(Enumerable.Repeat("{0}", 60_000)) + " is required";
        var label = new string('x', 5_000);

        var text = QuasarRequiredText.ApplyLabel(template, label);

        Assert.True(text.Length <= 100_000);
        Assert.DoesNotContain("x", text, StringComparison.Ordinal);
        Assert.Equal("Name is required", QuasarRequiredText.ApplyLabel("{0} is required", "Name"));
    }

    // ---- 12: the reorder list ----

    [Fact]
    public async Task AMoveTheHandlerRefusedByThrowingIsNotAnnounced()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarReorderList<string>>(p => p
            .Add(x => x.Label, "Order")
            .Add(x => x.Items, ["A", "B", "C"])
            .Add(x => x.ItemTemplate, item => builder => builder.AddContent(0, item))
            .Add(x => x.OnReorder, EventCallback.Factory.Create<QuasarReorderEventArgs>(this, _ => throw new InvalidOperationException("refused"))));

        var refused = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => cut.Find("button[aria-label='Move B down']").ClickAsync());

        Assert.Equal("refused", refused.Message);
        Assert.Equal(string.Empty, cut.Find("[role=status]").TextContent.Trim());
    }

    [Fact]
    public async Task AMoveTheHandlerAcceptedIsAnnounced()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarReorderList<string>>(p => p
            .Add(x => x.Label, "Order")
            .Add(x => x.Items, ["A", "B", "C"])
            .Add(x => x.ItemTemplate, item => builder => builder.AddContent(0, item))
            .Add(x => x.OnReorder, EventCallback.Factory.Create<QuasarReorderEventArgs>(this, _ => { })));

        await cut.Find("button[aria-label='Move B down']").ClickAsync();

        Assert.Contains("B moved to position 3 of 3", cut.Find("[role=status]").TextContent, StringComparison.Ordinal);
    }

    // ---- 13: the listbox filter ----

    [Fact]
    public async Task ATypedFilterIsDroppedWhenFilterableIsTurnedOff()
    {
        await using var context = QuasarFieldClock.Context(out var time);
        using var cut = context.Render<QuasarListbox<string>>(p => p
            .Add(x => x.Label, "Fruit")
            .Add(x => x.Items, ["Apple", "Banana", "Cherry"])
            .Add(x => x.Filterable, true));
        var typing = cut.Find("input[type=search]").InputAsync("an");
        await QuasarFieldClock.SettleAsync(cut);
        time.Advance(TimeSpan.FromMilliseconds(150));
        await typing.WaitAsync(QuasarTestWait.Gate, TimeProvider.System);
        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("li[role=option]")));

        cut.Render(p => p.Add(x => x.Filterable, false));

        Assert.Equal(3, cut.FindAll("li[role=option]").Count);
        Assert.Empty(cut.FindAll("input[type=search]"));
    }

    // ---- 14: key handlers without a key ----

    [Fact]
    public async Task TheScriptTextPinsTheGuardsThatKeepItFromReadingAKeyThatIsNotThere()
    {
        var script = await RepositoryTextAsync("Quasar", "wwwroot", "quasar-ui.js");

        Assert.Contains("typeof event.key !== 'string' || event.key.length !== 1", script, StringComparison.Ordinal);
        Assert.Contains("typeof event.key === 'string' && event.key.toLowerCase() === 'a'", script, StringComparison.Ordinal);
        Assert.DoesNotContain("event.altKey || event.key.length !== 1", script, StringComparison.Ordinal);
    }

    // ---- 15: the button's own state ----

    [Fact]
    public void ABusyButtonKeepsItsOwnBusyStateWhateverTheCallerPasses()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarButton>(p => p
            .Add(x => x.Loading, true)
            .AddUnmatched("aria-busy", "false")
            .AddChildContent("Save"));

        Assert.Equal("true", cut.Find("button").GetAttribute("aria-busy"));
    }

    [Fact]
    public void ALinkThatCannotBeFollowedKeepsItsRoleAndDisabledState()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarButton>(p => p
            .Add(x => x.Href, "/somewhere")
            .Add(x => x.Disabled, true)
            .AddUnmatched("role", "button")
            .AddUnmatched("aria-disabled", "false")
            .AddChildContent("Go"));

        var link = cut.Find("a");
        Assert.Equal("link", link.GetAttribute("role"));
        Assert.Equal("true", link.GetAttribute("aria-disabled"));
    }

    // ---- 18: the date field's early years ----

    [Fact]
    public async Task ADateInAYearBelow1000IsHeldWhileTypingAndKeptWhenTheEditEnds()
    {
        var values = new List<DateOnly?>();
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarDateField>(p => p
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<DateOnly?>(this, values.Add)));

        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = "0002-03-04" });
        Assert.Empty(values);

        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = "0500-03-04" });
        Assert.Empty(values);

        await cut.Find("input").BlurAsync(new FocusEventArgs());

        Assert.Equal(new DateOnly?[] { new DateOnly(500, 3, 4) }, values);
    }

    [Fact]
    public async Task ATypedYearThatBecomesCompleteIsCommittedAtOnce()
    {
        var values = new List<DateOnly?>();
        await using var context = QuasarFieldClock.Context(out _);
        using var cut = context.Render<QuasarDateField>(p => p
            .Add(x => x.ValueChanged, EventCallback.Factory.Create<DateOnly?>(this, values.Add)));

        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = "0202-03-04" });
        await cut.Find("input").ChangeAsync(new ChangeEventArgs { Value = "2026-03-04" });

        Assert.Equal(new DateOnly?[] { new DateOnly(2026, 3, 4) }, values);
    }

    // ---- 5, 6, 7: the table script (no browser here; the plugin-check browser run proves the behaviour) ----

    [Fact]
    public async Task TheResizeScriptAndStylesheetTextPinTheDrawnHeadingsAndTheAutomaticLayoutUnderGroupHeadings()
    {
        var script = await RepositoryTextAsync("Quasar", "wwwroot", "quasar-ui.js");
        var css = await RepositoryTextAsync("Quasar", "wwwroot", "quasar-ui.css");

        Assert.Contains("cell.getClientRects().length > 0", script, StringComparison.Ordinal);
        Assert.Contains("'thead tr:not(.quasar-table-groups) th'", script, StringComparison.Ordinal);
        Assert.Contains("classList.toggle('is-resized-auto', grouped)", script, StringComparison.Ordinal);
        Assert.Contains(".quasar-table.is-resized.is-resized-auto { table-layout: auto; }", css, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSavedTableViewScriptTextPinsTheSamePerPanelPrefixAsTheHostsOwnKeys()
    {
        var script = await RepositoryTextAsync("Quasar", "wwwroot", "quasar-ui.js");
        var configs = await RepositoryTextAsync("Quasar", "wwwroot", "quasar-configs.js");

        Assert.Contains("function panelStorageKey(key) { return new URL(document.baseURI).pathname === \"/\" ? key : document.baseURI + key; }", configs, StringComparison.Ordinal);
        Assert.Contains("const panelKey = (key) => new URL(document.baseURI).pathname === '/' ? key : document.baseURI + key;", script, StringComparison.Ordinal);
        Assert.Contains("window.localStorage.getItem(panelKey(key))", script, StringComparison.Ordinal);
        Assert.Contains("window.localStorage.setItem(panelKey(key), value)", script, StringComparison.Ordinal);
        Assert.DoesNotContain("window.localStorage.getItem(key)", script, StringComparison.Ordinal);
    }

    // ---- 27 (code): copy uses only rows Items still holds, as export does ----

    private sealed record Server(string Name, int Load);

    // With the default (decision 14) the table deselects Bravo itself when the page takes it out of Items. With
    // KeepHiddenSelection Bravo stays selected, so only the copy's own filter by Items keeps it out of the clipboard: the
    // second case is the one that tests that filter.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyDoesNotCopyASelectedRowThePageHasTakenOutOfItems(bool keepHiddenSelection)
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var clipboard = context.JSInterop.Setup<bool>("quasarUi.copyText", _ => true);
        clipboard.SetResult(true);
        Server[] all = [new("Alpha", 1), new("Bravo", 2), new("Charlie", 4)];
        using var cut = context.Render<QuasarDataGrid<Server>>(p => p
            .Add(x => x.Items, all)
            .Add(x => x.RowKey, (Func<Server, string>)(s => s.Name))
            .Add(x => x.SelectionMode, QuasarTableSelectionMode.Multiple)
            .Add(x => x.CopyRows, true)
            .Add(x => x.KeepHiddenSelection, keepHiddenSelection)
            .Add(x => x.HeaderContent, (RenderFragment)(builder =>
            {
                builder.OpenComponent<QuasarTableColumn<Server>>(0);
                builder.AddAttribute(1, "Property", (System.Linq.Expressions.Expression<Func<Server, object?>>)(s => s.Name));
                builder.CloseComponent();
            })));
        await cut.WaitForAssertionAsync(() => Assert.Equal(3, cut.FindAll("tbody tr").Count));
        await cut.FindAll("tbody input[type=checkbox]")[0].ChangeAsync(new ChangeEventArgs { Value = true });
        await cut.FindAll("tbody input[type=checkbox]")[1].ChangeAsync(new ChangeEventArgs { Value = true });

        // The positive control: both rows really are selected before the page takes Bravo out.
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("tbody tr.is-selected").Count));

        // The page takes Bravo out of the list; with KeepHiddenSelection it is still in the table's selection.
        cut.Render(p => p.Add(x => x.Items, all.Where(server => server.Name != "Bravo").ToArray()));
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, cut.FindAll("tbody tr").Count));
        await cut.FindAll("button").First(button => button.TextContent.Contains("Copy", StringComparison.Ordinal)).ClickAsync();

        var text = (string)context.JSInterop.Invocations.Last(call => call.Identifier == "quasarUi.copyText").Arguments[0]!;
        Assert.Equal("Name\nAlpha\n", text);
    }
}
