using System.Globalization;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Quasar.Ui.Components;
using Quasar.Ui.Testing;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Regression tests for the navigation, layout, feedback and internals findings of the full code and security review
/// (review-full-code.md and review-full-security.md, 2026-11-28).
/// </summary>
public sealed class QuasarFullReviewFixNavigationTests
{
    private const string FocusCall = "Blazor._internal.domWrapper.focus";

    private static QuasarTabItem[] Tabs(params string[] ids) =>
        [.. ids.Select(id => new QuasarTabItem(id, id.ToUpperInvariant(), b => b.AddContent(0, id + " body")))];

    private static RenderFragment Text(string text) => builder => builder.AddContent(0, text);

    // The element reference ids that FocusAsync was called with, in order.
    private static List<string?> FocusedReferences(BunitContext context) =>
        [.. context.JSInterop.Invocations.Where(call => call.Identifier == FocusCall).Select(call => ((ElementReference)call.Arguments[0]!).Id)];

    // H1: the arrow keys throw after the number of tabs changes.
    [Fact]
    public async Task ArrowKeyAfterATabIsAddedMovesToTheNextTabAndFocusesItsButton()
    {
        string? active = "a";
        await using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, Tabs("a", "b"))
            .Add(x => x.ActiveTab, active)
            .Add(x => x.ActiveTabChanged, EventCallback.Factory.Create<string?>(this, id => active = id)));

        // The markup names a button's reference only when the button is inserted, so it is read before the change.
        var second = cut.FindAll("[role=tab]")[1].GetAttribute("blazor:elementReference");
        Assert.False(string.IsNullOrEmpty(second));

        cut.Render(p => p.Add(x => x.Tabs, Tabs("a", "b", "c")));

        await cut.FindAll("[role=tab]")[0].KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight" });

        Assert.Equal("b", active);
        Assert.Equal([second], FocusedReferences(context));
    }

    // H1: after a tab closes, focus goes to the tab that took its place.
    [Fact]
    public async Task DeleteFocusesTheTabThatTookTheClosedTabsPlace()
    {
        await using var context = new QuasarUiTestContext();
        IRenderedComponent<QuasarTabs>? cut = null;
        var tabs = Tabs("a", "b", "c");
        cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, tabs)
            .Add(x => x.ActiveTab, "a")
            .Add(x => x.OnClose, EventCallback.Factory.Create<string>(this, id =>
            {
                tabs = [.. tabs.Where(tab => tab.Id != id)];
                cut!.Render(p => p.Add(x => x.Tabs, tabs));
            })));

        // The first button is kept by the diff and shows the tab that takes the closed one's place.
        var first = cut.FindAll("[role=tab]")[0].GetAttribute("blazor:elementReference");
        Assert.False(string.IsNullOrEmpty(first));

        await cut.Find("[role=tablist]").KeyDownAsync(new KeyboardEventArgs { Key = "Delete" });

        var buttons = cut.FindAll("[role=tab]");
        Assert.Equal(2, buttons.Count);
        Assert.Equal("B", buttons[0].TextContent.Trim());
        Assert.Equal([first], FocusedReferences(context));
        cut.Dispose();
    }

    // L9: moving focus between the carousel's own buttons sends focusout then focusin; a chosen Play survives it.
    [Fact]
    public async Task ChosenPlaySurvivesFocusMovingBetweenTheCarouselButtonsAndEndsWhenFocusLeaves()
    {
        var clock = new QuasarCountingClock();
        await using var context = new BunitContext();
        context.Services.AddSingleton<TimeProvider>(clock);
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var seen = new List<int>();
        using var cut = context.Render<QuasarCarousel<string>>(p => p
            .Add(x => x.Label, "Gallery")
            .Add(x => x.AutoPlayMilliseconds, 2000)
            .Add(x => x.Items, ["a", "b", "c"])
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, seen.Add)));

        var root = cut.Find(".quasar-carousel");
        await root.TriggerEventAsync("onfocusin", new FocusEventArgs());
        await cut.Find("[aria-label='Pause slideshow']").ClickAsync();
        await cut.Find("[aria-label='Start slideshow']").ClickAsync();
        Assert.Equal("off", cut.Find(".quasar-carousel-viewport").GetAttribute("aria-live"));

        // Tab from the Play button to the next one: focusout, then focusin.
        await cut.Find(".quasar-carousel").TriggerEventAsync("onfocusout", new FocusEventArgs());
        await cut.Find(".quasar-carousel").TriggerEventAsync("onfocusin", new FocusEventArgs());
        Assert.Equal("off", cut.Find(".quasar-carousel-viewport").GetAttribute("aria-live"));
        Assert.Equal("Pause slideshow", cut.Find(".quasar-carousel-controls button").GetAttribute("aria-label"));

        // Still playing: the next step moves the slide although focus is inside. The clock moves only once the loop waits on it.
        await cut.WaitForAssertionAsync(() => Assert.True(clock.Timers > 0));
        var timers = clock.Timers;
        clock.Advance(TimeSpan.FromMilliseconds(2000));
        await cut.WaitForAssertionAsync(() => Assert.Equal([1], seen));
        await cut.WaitForAssertionAsync(() => Assert.True(clock.Timers > timers));

        // Focus leaves; the next step forgets the choice, so coming back with the pointer pauses again.
        await cut.Find(".quasar-carousel").TriggerEventAsync("onfocusout", new FocusEventArgs());
        clock.Advance(TimeSpan.FromMilliseconds(2000));
        await cut.WaitForAssertionAsync(() => Assert.Equal([1, 2], seen));
        await cut.Find(".quasar-carousel").TriggerEventAsync("onmouseenter", new MouseEventArgs());
        Assert.Equal("polite", cut.Find(".quasar-carousel-viewport").GetAttribute("aria-live"));
    }

    // L11: a handler that throws for the clamped slide is reported, not lost.
    [Fact]
    public void AThrowingHandlerForTheClampedSlideReachesTheRenderer()
    {
        using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarCarousel<string>>(p => p
            .Add(x => x.Label, "Gallery")
            .Add(x => x.Items, ["a", "b", "c"])
            .Add(x => x.ActiveIndex, 2)
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, _ => throw new InvalidOperationException("clamp handler failed"))));

        // The renderer catches the handler's exception, and bUnit raises what the renderer caught from the render call.
        var error = Record.Exception(() => cut.Render(p => p.Add(x => x.Items, ["a"])));

        Assert.Equal("clamp handler failed", error?.Message);
    }

    // L11: the same for the pager.
    [Fact]
    public void AThrowingHandlerForTheClampedPageReachesTheRenderer()
    {
        using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarPagination>(p => p
            .Add(x => x.PageCount, 5)
            .Add(x => x.Page, 5)
            .Add(x => x.PageChanged, EventCallback.Factory.Create<int>(this, _ => throw new InvalidOperationException("page handler failed"))));

        var error = Record.Exception(() => cut.Render(p => p.Add(x => x.PageCount, 2)));

        Assert.Equal("page handler failed", error?.Message);
    }

    // L10: a details element the browser opened itself (find in page) is followed by the component and its accordion.
    [Fact]
    public async Task ADisclosureTheBrowserOpenedFollowsAndClosesItsAccordionSibling()
    {
        var opened = new List<bool>();
        await using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarAccordion>(p => p.Add(x => x.ChildContent, builder =>
        {
            builder.OpenComponent<QuasarDisclosure>(0);
            builder.AddAttribute(1, nameof(QuasarDisclosure.Summary), "First");
            builder.AddAttribute(2, nameof(QuasarDisclosure.Open), true);
            builder.CloseComponent();
            builder.OpenComponent<QuasarDisclosure>(3);
            builder.AddAttribute(4, nameof(QuasarDisclosure.Summary), "Second");
            builder.AddAttribute(5, nameof(QuasarDisclosure.OpenChanged), EventCallback.Factory.Create<bool>(this, opened.Add));
            builder.CloseComponent();
        }));

        var details = cut.FindAll("details");
        Assert.Equal("true", details[0].GetAttribute("data-quasar-open"));
        Assert.Equal("false", details[1].GetAttribute("data-quasar-open"));

        await details[1].TriggerEventAsync("onquasardisclosureopen", EventArgs.Empty);

        Assert.Equal([true], opened);
        details = cut.FindAll("details");
        Assert.True(details[1].HasAttribute("open"));
        Assert.Equal("true", details[1].GetAttribute("data-quasar-open"));
        Assert.False(details[0].HasAttribute("open"));

        // The next click on the summary closes it instead of looking dead.
        await cut.FindAll("summary")[1].ClickAsync();
        Assert.Equal([true, false], opened);
    }

    // L12: an OnReorder that awaits lets the list draw once in the old order; focus waits for the item to arrive.
    [Fact]
    public async Task AnAwaitingReorderFocusesTheMovedItemsButtonOnlyAfterItArrives()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        List<string> order = ["A", "B", "C"];
        await using var context = new QuasarUiTestContext();
        IRenderedComponent<QuasarReorderList<string>>? cut = null;
        cut = context.Render<QuasarReorderList<string>>(p => p
            .Add(x => x.Label, "Order")
            .Add(x => x.Items, order)
            .Add(x => x.ItemKey, item => item)
            .Add(x => x.ItemTemplate, item => b => b.AddContent(0, item))
            .Add(x => x.OnReorder, EventCallback.Factory.Create<QuasarReorderEventArgs>(this, async args =>
            {
                await gate.Task.WaitAsync(QuasarTestWait.Gate);
                List<string> next = [.. order];
                args.Apply(next);
                order = next;
                cut!.Render(p => p.Add(x => x.Items, order));
            })));

        var click = cut.Find("button[aria-label='Move A down']").ClickAsync();
        Assert.DoesNotContain(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.focus");

        gate.SetResult();
        await click.WaitAsync(QuasarTestWait.Gate);

        var focus = Assert.Single(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.focus");
        var row = cut.FindAll("li")[1];
        Assert.Contains("A", row.TextContent, StringComparison.Ordinal);
        Assert.Equal(row.QuerySelector("button[aria-label='Move A down']")!.Id, (string)focus.Arguments[0]!);
        cut.Dispose();
    }

    private static RenderFragment EmptyForm() => builder =>
    {
        builder.OpenComponent<QuasarForm>(0);
        builder.CloseComponent();
    };

    private static QuasarStepItem[] ThreeSteps(string prefix) =>
    [
        new(prefix + " one") { Content = EmptyForm() },
        new(prefix + " two") { Content = EmptyForm() },
        new(prefix + " three"),
    ];

    // L13: a page that resets the stepper to the first step does not keep the steps' passes.
    [Fact]
    public async Task APageResetToTheFirstStepForgetsThePassesFromThere()
    {
        await using var context = new QuasarUiTestContext();
        var steps = ThreeSteps("reset");
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, steps)
            .Add(x => x.ShowButtons, true)
            .Add(x => x.ValidateSteps, true)
            .Add(x => x.ActiveIndex, 0)
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, _ => { })));

        await cut.FindAll(".quasar-step-actions button")[1].ClickAsync();
        Assert.Equal("quasar-step is-current is-done", cut.FindAll("li.quasar-step")[0].ClassName);

        // The stepper's own move to step 2, then the page starts over.
        cut.Render(p => p.Add(x => x.ActiveIndex, 1));
        cut.Render(p => p.Add(x => x.ActiveIndex, 0));

        Assert.Equal("quasar-step is-current", cut.FindAll("li.quasar-step")[0].ClassName);
    }

    // L13: the stepper's own Back keeps the pass of the step it goes back to.
    [Fact]
    public async Task TheSteppersOwnBackKeepsThePassOfTheStepItReturnsTo()
    {
        await using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, ThreeSteps("back"))
            .Add(x => x.ShowButtons, true)
            .Add(x => x.ValidateSteps, true)
            .Add(x => x.ActiveIndex, 0)
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, _ => { })));

        await cut.FindAll(".quasar-step-actions button")[1].ClickAsync();
        cut.Render(p => p.Add(x => x.ActiveIndex, 1));
        await cut.FindAll(".quasar-step-actions button")[0].ClickAsync();
        cut.Render(p => p.Add(x => x.ActiveIndex, 0));

        Assert.Equal("quasar-step is-current is-done", cut.FindAll("li.quasar-step")[0].ClassName);
    }

    // L13: new steps with the same count but other titles start without passes.
    [Fact]
    public async Task NewStepsOfTheSameCountStartWithoutPasses()
    {
        await using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarStepper>(p => p
            .Add(x => x.Items, ThreeSteps("old"))
            .Add(x => x.ShowButtons, true)
            .Add(x => x.ValidateSteps, true)
            .Add(x => x.ActiveIndex, 0)
            .Add(x => x.ActiveIndexChanged, EventCallback.Factory.Create<int>(this, _ => { })));

        await cut.FindAll(".quasar-step-actions button")[1].ClickAsync();
        Assert.Equal("quasar-step is-current is-done", cut.FindAll("li.quasar-step")[0].ClassName);

        // The same titles built again keep the pass; other titles do not.
        cut.Render(p => p.Add(x => x.Items, ThreeSteps("old")));
        Assert.Equal("quasar-step is-current is-done", cut.FindAll("li.quasar-step")[0].ClassName);
        cut.Render(p => p.Add(x => x.Items, ThreeSteps("new")));
        Assert.Equal("quasar-step is-current", cut.FindAll("li.quasar-step")[0].ClassName);
    }

    // L20: an avatar whose Name is bound to missing data draws "?" and logs, instead of throwing.
    [Fact]
    public void AnAvatarWithANullNameDrawsAQuestionMarkAndLogs()
    {
        using var capture = new QuasarTraceCapture();
        using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarAvatar>(p => p.Add(x => x.Name, (string)null!));

        Assert.Equal("?", cut.Find(".quasar-avatar span").TextContent);
        Assert.Contains(capture.Messages, message => message.Contains("QuasarAvatar: Name is empty", StringComparison.Ordinal));
    }

    // Security M2: a list item link that opens elsewhere gets rel="noopener noreferrer", like QuasarButton.
    [Theory]
    [InlineData("_blank", null, null, "noopener noreferrer")]
    [InlineData(null, "panel-window", null, "noopener noreferrer")]
    [InlineData("_blank", null, "external", "external noopener noreferrer")]
    [InlineData("_self", null, null, null)]
    [InlineData(null, null, null, null)]
    public void AListItemLinkThatOpensElsewhereGetsNoOpener(string? target, string? attributeTarget, string? rel, string? expected)
    {
        using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarListItem>(p =>
        {
            p.Add(x => x.Href, "https://example.org/server");
            p.Add(x => x.Target, target);
            p.Add(x => x.ChildContent, Text("Site"));
            if (attributeTarget is not null)
                p.AddUnmatched("target", attributeTarget);
            if (rel is not null)
                p.AddUnmatched("rel", rel);
        });

        var link = cut.Find("a");
        Assert.Equal(expected, link.GetAttribute("rel"));
        Assert.Equal(target ?? attributeTarget, link.GetAttribute("target"));
    }

    // Security M6: turning Virtualize off releases the scroll watcher.
    [Fact]
    public void TurningVirtualizeOffDetachesTheScrollWatcher()
    {
        using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarListbox<string>>(p => p
            .Add(x => x.Label, "Items")
            .Add(x => x.Items, ["Apple", "Banana"])
            .Add(x => x.Virtualize, true));

        Assert.Contains(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.windows.attach");
        Assert.DoesNotContain(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.windows.detach");

        cut.Render(p => p.Add(x => x.Virtualize, false));

        cut.WaitForAssertion(() => Assert.Single(context.JSInterop.Invocations, call => call.Identifier == "quasarUi.windows.detach"));
    }

    // Security M5: a full budget of one kind of mistake is lifted once an interval has passed since it filled.
    [Fact]
    public void AFullBudgetOfOneKindIsLiftedAfterAnInterval()
    {
        var clock = new FakeTimeProvider();
        using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock).BuildServiceProvider();
        var warnings = new QuasarWarnings(services, typeof(QuasarFullReviewFixNavigationTests));

        for (var index = 0; index < QuasarWarnings.MaxKeys; index++)
            Assert.True(warnings.Claim("fr-kind", "key-" + index.ToString(CultureInfo.InvariantCulture)));

        Assert.False(warnings.Claim("fr-kind", "one-too-many"));

        // Other kinds are not affected while it is full.
        Assert.True(warnings.Claim("fr-other", "key"));

        clock.Advance(TimeSpan.FromMilliseconds(QuasarWarnings.ErrorSummaryMilliseconds - 1));
        Assert.False(warnings.Claim("fr-kind", "still-full"));

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(warnings.Claim("fr-kind", "after-the-interval"));
        Assert.True(warnings.Claim("fr-kind", "key-0"));

        // The other kind kept what it remembered.
        Assert.False(warnings.Claim("fr-other", "key"));
    }

    // Security M1 (logging half): invisible characters above U+FFFF and a lone half of a pair are not written to a log line.
    [Fact]
    public void CleanReplacesInvisibleCharactersOutsideTheBasicPlane()
    {
        var tag = char.ConvertFromUtf32(0xE0001);
        var musical = char.ConvertFromUtf32(0x1D173);
        var smile = char.ConvertFromUtf32(0x1F600);

        Assert.Equal("a  b  c", QuasarWarnings.Clean("a" + tag + "b" + musical + "c"));
        Assert.Equal("ok " + smile, QuasarWarnings.Clean("ok " + smile));
        Assert.Equal("x y", QuasarWarnings.Clean("x\uD83Dy"));

        // The cut still lands on a character boundary.
        var cut = QuasarWarnings.Clean(new string('x', QuasarWarnings.MaxValueLength - 1) + smile);
        Assert.Equal(new string('x', QuasarWarnings.MaxValueLength - 1) + "…", cut);
        Assert.True(QuasarWarnings.IsUnsafe(new System.Text.Rune(0xE0041)));
        Assert.False(QuasarWarnings.IsUnsafe(new System.Text.Rune(0x1F600)));
    }

    // Minor: MaxItems 1 or 2 used to be ignored; the first item and the current page are always kept.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void BreadcrumbsWithAVerySmallMaxItemsKeepTheFirstItemAndTheCurrentPage(int maxItems)
    {
        using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarBreadcrumbs>(p => p
            .Add(x => x.Trail, [new QuasarBreadcrumbItem("Home", "/"), new QuasarBreadcrumbItem("Servers", "/servers"), new QuasarBreadcrumbItem("Alpha", "/servers/alpha"), new QuasarBreadcrumbItem("Console")])
            .Add(x => x.MaxItems, maxItems));

        var top = cut.FindAll("nav > ol > li");
        Assert.Equal(3, top.Count);
        Assert.Contains("Home", top[0].TextContent, StringComparison.Ordinal);
        Assert.NotNull(top[1].QuerySelector("details"));
        Assert.Contains("Console", top[2].TextContent, StringComparison.Ordinal);
        Assert.Equal(2, top[1].QuerySelectorAll("details li").Length);
    }

    private static async Task<string> RepositoryTextAsync(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Quasar.sln")))
            directory = directory.Parent;

        Assert.NotNull(directory);
        return QuasarSourceText.Code(await File.ReadAllTextAsync(Path.Combine([directory.FullName, .. parts])));
    }

    // M10, M11, L27, L28, L29, L37: the stylesheet rules the browser harness checks (FC1 to FC5) are in the file. The
    // harness proves what they do; this catches one being removed without a browser.
    [Fact]
    public async Task TheStylesheetHoldsTheRulesTheReviewFixesAdded()
    {
        var css = await RepositoryTextAsync("Quasar", "wwwroot", "quasar-ui.css");

        Assert.Contains(QuasarSourceText.Code(".quasar-table th:is(.quasar-table-pin-start, .quasar-table-pin-end) { position: sticky; }"), css, StringComparison.Ordinal);
        Assert.Contains(QuasarSourceText.Code(".quasar-table-fixed thead th:is(.quasar-table-pin-start, .quasar-table-pin-end) { z-index: 3; }"), css, StringComparison.Ordinal);
        Assert.Contains(QuasarSourceText.Code(":is(.quasar-button, .quasar-chip)[class*=\"quasar-tone-\"]:not(.quasar-tone-default, .quasar-variant-filled, .quasar-button-fill, .quasar-button-primary)"), css, StringComparison.Ordinal);
        Assert.Contains(QuasarSourceText.Code(".quasar-table-changed-b { animation: quasar-cell-flash-b 1.4s ease-out; }"), css, StringComparison.Ordinal);
        Assert.Contains(QuasarSourceText.Code(".quasar-input input:not([type=\"checkbox\"], [type=\"radio\"], [type=\"range\"])"), css, StringComparison.Ordinal);
        Assert.Contains(QuasarSourceText.Code(".quasar-muted { color: var(--quasar-palette-text-muted); }"), css, StringComparison.Ordinal);
        Assert.Contains(QuasarSourceText.Code(".quasar-chip-group-items {"), css, StringComparison.Ordinal);
        Assert.DoesNotContain(QuasarSourceText.Code("--quasar-palette-primary-text"), css, StringComparison.Ordinal);
        Assert.DoesNotContain(QuasarSourceText.Code("--quasar-palette-action-hover"), css, StringComparison.Ordinal);
    }

    // L31, L30, security M3, Minor dialog reason: the script fixes the harness checks (FC6 to FC9), plus the dashboard's
    // first status check, which only a hosted page runs.
    [Fact]
    public async Task TheScriptsHoldTheReviewFixes()
    {
        var script = await RepositoryTextAsync("Quasar", "wwwroot", "quasar-ui.js");
        var dashboard = await RepositoryTextAsync("Quasar", "wwwroot", "_quasar", "sdk", "v1", "dashboard.js");

        Assert.Contains(QuasarSourceText.Code("refresh().catch(() => {});\n            const timer"), dashboard, StringComparison.Ordinal);
        Assert.DoesNotContain(QuasarSourceText.Code("\n            refresh();\n"), dashboard, StringComparison.Ordinal);
        Assert.Contains(QuasarSourceText.Code("copy.quasarMirrored = true;"), script, StringComparison.Ordinal);
        Assert.Contains(QuasarSourceText.Code("if (document.activeElement !== area)"), script, StringComparison.Ordinal);
        Assert.Contains(QuasarSourceText.Code("copyHost().appendChild(area);"), script, StringComparison.Ordinal);
        Assert.Contains(QuasarSourceText.Code("state.closing && !state.dismissed ? \"close\" : \"dismissed\""), script, StringComparison.Ordinal);
        Assert.Contains(QuasarSourceText.Code("'quasardisclosureopen'"), script, StringComparison.Ordinal);
    }

    // A probe that takes any unnamed string cascading value.
    private sealed class StringProbe : ComponentBase
    {
        [CascadingParameter] public string? Value { get; set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder) => builder.AddContent(0, "probe:" + (Value ?? "none"));
    }

    // Minor: the menu's popover id cascades under a name, so a page's own unnamed string cascading parameter does not get it.
    [Fact]
    public void TheMenusPopoverIdDoesNotReachAnUnnamedStringCascadingParameter()
    {
        using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.ChildContent, builder =>
            {
                builder.OpenComponent<QuasarMenuItem>(0);
                builder.AddAttribute(1, nameof(QuasarMenuItem.ChildContent), Text("Edit"));
                builder.CloseComponent();
                builder.OpenComponent<StringProbe>(2);
                builder.CloseComponent();
            }));

        Assert.Contains("probe:none", cut.Find("[popover]").TextContent, StringComparison.Ordinal);
        Assert.Equal(cut.Find("[popover]").Id, cut.Find(".quasar-menu-item").GetAttribute("popovertarget"));
    }

    // Minor: a tree item listed as its own child is reached by the keyboard and has nothing to open.
    [Fact]
    public async Task ATreeItemListedAsItsOwnChildCannotBeOpenedByTheKeyboard()
    {
        var expanded = new List<string>();
        await using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarTreeView<string>>(p => p
            .Add(x => x.Label, "Tree")
            .Add(x => x.Items, ["self"])
            .Add(x => x.Key, item => item)
            .Add(x => x.Children, item => item == "self" ? ["self"] : null)
            .Add(x => x.OnExpand, EventCallback.Factory.Create<string>(this, expanded.Add)));

        await cut.Find("[role=tree]").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight" });

        Assert.Empty(expanded);
        var item = Assert.Single(cut.FindAll("[role=treeitem]"));
        Assert.Null(item.GetAttribute("aria-expanded"));
    }
}
