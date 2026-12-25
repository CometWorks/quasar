using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using Quasar.Ui;
using Quasar.Ui.Testing;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// The fixes of the fifth review round of the navigation controls: the list's extra attributes, a disabled popover that stays
/// closed while the page script is loaded, the tab bar's keys that no longer vanish for other listeners, the forced-colours
/// border of an unselected tab, and the script and stylesheet text the browser checks depend on.
/// </summary>
public sealed class QuasarA3FixRound5Tests
{
    private static readonly bool[] OnlyFalse = [false];

    // ---- 1: the list draws its extra attributes through the same filter as every other navigation control
    // (QuasarNavigationScriptTests holds the other controls) ----

    [Fact]
    public void AListDropsEventHandlerNamesAndFormOverridesFromItsExtraAttributes()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarList>(p => p
            .AddChildContent("<li>One</li>")
            .AddUnmatched("onmouseover", "alert(1)")
            .AddUnmatched("formaction", "/elsewhere")
            .AddUnmatched("srcdoc", "<b>x</b>")
            .AddUnmatched("data-kept", "yes")
            .AddUnmatched("aria-label", "Things"));

        var list = cut.Find("ul.quasar-list");
        Assert.Equal("yes", list.GetAttribute("data-kept"));
        Assert.Equal("Things", list.GetAttribute("aria-label"));
        Assert.Null(list.GetAttribute("onmouseover"));
        Assert.Null(list.GetAttribute("formaction"));
        Assert.Null(list.GetAttribute("srcdoc"));
    }

    [Fact]
    public void AListKeepsItsOwnClassWhenAnExtraClassIsPassed()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarList>(p => p
            .Add(x => x.Class, "own")
            .Add(x => x.AdditionalAttributes, new Dictionary<string, object>(StringComparer.Ordinal) { ["CLASS"] = "extra" })
            .AddChildContent("<li>One</li>"));

        var classes = cut.Find("ul").ClassList;
        Assert.Contains("quasar-list", classes, StringComparer.Ordinal);
        Assert.Contains("own", classes, StringComparer.Ordinal);
        Assert.DoesNotContain("extra", classes, StringComparer.Ordinal);
    }

    // ---- 3: a disabled popover stays closed while the script is loaded ----

    private static bool AskedTo(BunitContext context, bool open) =>
        context.JSInterop.Invocations.Any(call => call.Identifier == "quasarUi.setPopoverOpen" && Equals(call.Arguments[1], open));

    private static DotNetObjectReference<QuasarOpenObserver> TheObserver(BunitContext context) =>
        (DotNetObjectReference<QuasarOpenObserver>)context.JSInterop.Invocations
            .Single(call => call.Identifier == "quasarUi.menuObserve" && call.Arguments[1] is not null)
            .Arguments[1]!;

    [Fact]
    public void ADisabledPopoverWithOpenSetAndNoHandlerIsNeverAskedToOpen()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarPopover>(p => p
            .Add(x => x.Label, "Filters")
            .Add(x => x.Disabled, true)
            .Add(x => x.Open, true));

        Assert.False(AskedTo(context, true));
        Assert.Equal("false", cut.Find("button.quasar-popover-trigger").GetAttribute("aria-expanded"));
    }

    [Fact]
    public async Task ADisabledPopoverWithOpenSetAndAHandlerIsNeverAskedToOpenAndTheHandlerHearsItIsClosed()
    {
        var events = new List<bool>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarPopover>(p => p
            .Add(x => x.Label, "Filters")
            .Add(x => x.Disabled, true)
            .Add(x => x.Open, true)
            .Add(x => x.OpenChanged, EventCallback.Factory.Create<bool>(this, events.Add)));

        await cut.WaitForAssertionAsync(() => Assert.Equal(OnlyFalse, events));
        Assert.False(AskedTo(context, true));
        Assert.Equal("false", cut.Find("button.quasar-popover-trigger").GetAttribute("aria-expanded"));
    }

    [Fact]
    public async Task TurningDisabledOnClosesAnOpenPopoverAndTellsTheHandler()
    {
        var events = new List<bool>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var openCall = context.JSInterop.Setup<bool?>("quasarUi.setPopoverOpen", call => call.Arguments[1] is true).SetResult(true);
        var changed = EventCallback.Factory.Create<bool>(this, events.Add);
        using var cut = context.Render<QuasarPopover>(p => p
            .Add(x => x.Label, "Filters")
            .Add(x => x.Open, true)
            .Add(x => x.OpenChanged, changed));
        Assert.True(AskedTo(context, true));
        Assert.Empty(events);

        cut.Render(p => p
            .Add(x => x.Label, "Filters")
            .Add(x => x.Open, true)
            .Add(x => x.Disabled, true)
            .Add(x => x.OpenChanged, changed));

        await cut.WaitForAssertionAsync(() => Assert.Equal(OnlyFalse, events));
        Assert.True(AskedTo(context, false));
        Assert.Equal("false", cut.Find("button.quasar-popover-trigger").GetAttribute("aria-expanded"));
    }

    [Fact]
    public void TurningDisabledOnClosesAPanelThatNobodyObservesToo()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarPopover>(p => p.Add(x => x.Label, "Filters"));

        // The user opened it with the trigger; the component was never told, because nothing listens.
        Assert.Empty(context.JSInterop.Invocations);

        cut.Render(p => p.Add(x => x.Label, "Filters").Add(x => x.Disabled, true));

        Assert.True(AskedTo(context, false));
    }

    [Fact]
    public async Task AReportThatOpensADisabledPopoverClosesItAgainAndIsNotPassedOn()
    {
        var events = new List<bool>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarPopover>(p => p
            .Add(x => x.Label, "Filters")
            .Add(x => x.Disabled, true)
            .Add(x => x.OpenChanged, EventCallback.Factory.Create<bool>(this, events.Add)));

        var observer = TheObserver(context).Value;
        await cut.InvokeAsync(() => observer.OnToggled(true));

        Assert.True(AskedTo(context, false));
        Assert.Empty(events);
        Assert.Equal("false", cut.Find("button.quasar-popover-trigger").GetAttribute("aria-expanded"));
    }

    [Fact]
    public void AnEnabledPopoverWhoseOpenWasRefusedWhileDisabledOpensWhenItIsEnabledAgain()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarPopover>(p => p
            .Add(x => x.Label, "Filters")
            .Add(x => x.Disabled, true)
            .Add(x => x.Open, true));
        Assert.False(AskedTo(context, true));

        cut.Render(p => p
            .Add(x => x.Label, "Filters")
            .Add(x => x.Disabled, false)
            .Add(x => x.Open, true));

        Assert.True(AskedTo(context, true));
    }

    // ---- 5: a key the tab bar does not act on does not draw the tabs again ----

    private static QuasarTabItem[] ThreeTabs() =>
    [
        new("a", "A", static builder => builder.AddContent(0, "A content")),
        new("b", "B", static builder => builder.AddContent(0, "B content")),
        new("c", "C", static builder => builder.AddContent(0, "C content")),
    ];

    [Fact]
    public async Task AKeyTheTabBarDoesNotActOnDrawsNothingAgain()
    {
        await using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarTabs>(p => p.Add(x => x.Tabs, ThreeTabs()));
        var drawn = cut.RenderCount;

        foreach (var key in new[] { "a", "Enter", " ", "Tab", "Escape", "F5" })
            await cut.Find("[role=tablist]").KeyDownAsync(new KeyboardEventArgs { Key = key });

        // A chord with Ctrl, Alt or Meta belongs to the browser, and Delete does nothing without OnClose.
        await cut.Find("[role=tablist]").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight", CtrlKey = true });
        await cut.Find("[role=tablist]").KeyDownAsync(new KeyboardEventArgs { Key = "Home", AltKey = true });
        await cut.Find("[role=tablist]").KeyDownAsync(new KeyboardEventArgs { Key = "Delete" });

        Assert.Equal(drawn, cut.RenderCount);
        Assert.Equal("true", cut.FindAll("[role=tab]")[0].GetAttribute("aria-selected"));
    }

    [Fact]
    public async Task TheKeysTheTabBarActsOnStillMoveAndDrawTheTabs()
    {
        await using var context = new QuasarUiTestContext();
        using var cut = context.Render<QuasarTabs>(p => p.Add(x => x.Tabs, ThreeTabs()));

        await cut.Find("[role=tablist]").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight" });
        Assert.Equal("true", cut.FindAll("[role=tab]")[1].GetAttribute("aria-selected"));

        await cut.Find("[role=tablist]").KeyDownAsync(new KeyboardEventArgs { Key = "End" });
        Assert.Equal("true", cut.FindAll("[role=tab]")[2].GetAttribute("aria-selected"));

        await cut.Find("[role=tablist]").KeyDownAsync(new KeyboardEventArgs { Key = "Home" });
        Assert.Equal("true", cut.FindAll("[role=tab]")[0].GetAttribute("aria-selected"));

        // The arrow along a vertical bar is up and down, and the others are not the bar's.
        using var vertical = context.Render<QuasarTabs>(p => p.Add(x => x.Tabs, ThreeTabs()).Add(x => x.Position, QuasarPlacement.Start));
        var drawn = vertical.RenderCount;
        await vertical.Find("[role=tablist]").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowRight" });
        Assert.Equal(drawn, vertical.RenderCount);
        await vertical.Find("[role=tablist]").KeyDownAsync(new KeyboardEventArgs { Key = "ArrowDown" });
        Assert.Equal("true", vertical.FindAll("[role=tab]")[1].GetAttribute("aria-selected"));
    }

    [Fact]
    public async Task DeleteClosesTheFocusedTabOnlyWhenThePageHandlesClosing()
    {
        await using var context = new QuasarUiTestContext();
        var closed = new List<string?>();
        using var cut = context.Render<QuasarTabs>(p => p
            .Add(x => x.Tabs, ThreeTabs())
            .Add(x => x.OnClose, EventCallback.Factory.Create<string>(this, id => closed.Add(id))));

        await cut.Find("[role=tablist]").KeyDownAsync(new KeyboardEventArgs { Key = "Delete" });

        Assert.Equal(["a"], closed);
    }

    // ---- the script and the stylesheet: text guards, the browsers check what they do ----

    [Fact]
    public async Task TheScriptStopsNoKeyTypedInTheTabBarFromOtherListeners()
    {
        var script = await QuasarSourceText.ReadCodeAsync("Quasar", "wwwroot", "quasar-ui.js");

        Assert.DoesNotContain("tabOwnKeys", script, StringComparison.Ordinal);

        // The one plain stopPropagation left is the dialog's locked Escape; none belongs to a keydown on the tab bar.
        // A4 adds the column-move guard's stopPropagation for a filter box inside a heading; it is not on the tab bar either.
        var stops = 0;
        for (var at = script.IndexOf(".stopPropagation()", StringComparison.Ordinal); at >= 0;
            at = script.IndexOf(".stopPropagation()", at + 1, StringComparison.Ordinal))
        {
            stops++;
            var before = script[Math.Max(0, at - 400)..at];
            Assert.DoesNotContain("quasar-tablist", before, StringComparison.Ordinal);
        }

        Assert.Equal(2, stops);
    }

    // The text pins read the code without its comments and with white space collapsed (QuasarSourceText.Code).
    [Fact]
    public async Task TheScriptRefusesToOpenAPopoverOrMenuWhoseTriggerIsDisabled()
    {
        var script = await QuasarSourceText.ReadCodeAsync("Quasar", "wwwroot", "quasar-ui.js");

        const string Guard = "page.addEventListener('beforetoggle', (event) => { const panel = event.target; "
            + "if (!(panel instanceof HTMLElement) "
            + "|| !(native(panel).hasAttribute('data-quasar-menu') || native(panel).hasAttribute('data-quasar-popover'))) return; "
            + "if (event.newState === 'closed') { if (native(panel).contains(page.activeElement)) native(panel).dataset.quasarHadFocus = '1'; return; } "
            + "if (event.newState !== 'open') return; delete native(panel).dataset.quasarHadFocus; "
            + "const trigger = triggerOf(panel); "
            + "if (trigger && native(trigger).matches(':disabled, [aria-disabled=\"true\"]')) event.preventDefault(); }, true);";
        var guard = script.IndexOf(Guard, StringComparison.Ordinal);
        Assert.True(guard >= 0, "the guard for a disabled trigger is missing");
        Assert.Equal(guard, script.LastIndexOf(Guard, StringComparison.Ordinal));

        // The measuring that runs before a menu shows is registered after it and does not start for an open that was refused.
        const string Fit = "page.addEventListener('beforetoggle', (event) => { const menu = event.target; if (event.defaultPrevented || ";
        var fit = script.IndexOf(Fit, StringComparison.Ordinal);
        Assert.True(fit > guard, "the measuring has to be registered after the guard and skip a refused open");
    }

    [Fact]
    public async Task AnUnselectedTabKeepsItsBoxBorderInForcedColoursAfterTheRelocatedTabRule()
    {
        var css = await QuasarSourceText.ReadCodeAsync("Quasar", "wwwroot", "quasar-ui.css");

        // The tab rule sits after the first forced-colours block, which gives the other controls their border, so the last
        // forced-colours block gives the tab its own again, before the selected tab's outline.
        var tabRule = css.LastIndexOf(".quasar-tab { padding: 8px 12px; border: 0; border-bottom: 2px solid transparent;", StringComparison.Ordinal);
        Assert.True(tabRule >= 0, "the tab rule is missing");
        var block = css.LastIndexOf("@media (forced-colors: active) {", StringComparison.Ordinal);
        Assert.True(block > tabRule, "the last forced-colours block has to come after the tab rule");
        const string Border = "@media (forced-colors: active) { .quasar-tab { border: 1px solid ButtonText; } .quasar-tab[aria-selected=\"true\"] { outline";
        Assert.Equal(block, css.LastIndexOf(Border, StringComparison.Ordinal));
    }

    // A popover or menu around a right-to-left tab bar is not a field of the bar: the bar's arrow keys are still swapped.
    [Fact]
    public async Task ARightToLeftTabBarInsideAPopoverStillHasItsArrowKeysSwapped()
    {
        var script = await QuasarSourceText.ReadCodeAsync("Quasar", "wwwroot", "quasar-ui.js");

        const string Skip = "const host = native(event.target).closest('[data-quasar-mirror-keys]'); const inner = native(event.target).closest(own); "
            + "if (!host || (inner && native(host).contains(inner)) || getComputedStyle(host).direction !== 'rtl') return;";
        var skip = script.IndexOf(Skip, StringComparison.Ordinal);
        Assert.True(skip >= 0, "only a field, menu or slide inside the tab bar may keep its own keys");
        Assert.Equal(skip, script.LastIndexOf(Skip, StringComparison.Ordinal));
        Assert.DoesNotContain("native(event.target).closest(own) ||", script, StringComparison.Ordinal);
        Assert.DoesNotContain("event.target.closest(own) ||", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOpenWithNoScriptIsReportedClosedAndNotExpanded()
    {
        var changes = new List<bool>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "Actions")
            .Add(x => x.Open, true)
            .Add(x => x.OpenChanged, EventCallback.Factory.Create<bool>(this, changes.Add))
            .AddChildContent("Item"));

        await cut.WaitForAssertionAsync(() => Assert.Contains(false, changes));
        Assert.Equal("false", cut.Find("button[aria-haspopup=menu]").GetAttribute("aria-expanded"));
    }

    [Fact]
    public void APopoverWithoutTriggerContentUsesItsLabelForTheTrigger()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarPopover>(p => p.Add(x => x.Label, "Filters"));

        Assert.Equal("Filters", cut.Find("button[popovertarget]").GetAttribute("aria-label"));
    }

    [Fact]
    public void ADisabledPopoverIsHiddenByMarkup()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarPopover>(p => p
            .Add(x => x.Label, "Filters")
            .Add(x => x.Disabled, true));
        Assert.True(cut.Find("[popover]").HasAttribute("hidden"));

        cut.Render(p => p
            .Add(x => x.Label, "Filters")
            .Add(x => x.Disabled, false));
        Assert.False(cut.Find("[popover]").HasAttribute("hidden"));
    }

    [Fact]
    public async Task APopoverOpenWithNoScriptIsReportedClosed()
    {
        var changes = new List<bool>();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarPopover>(p => p
            .Add(x => x.Label, "Filters")
            .Add(x => x.Open, true)
            .Add(x => x.OpenChanged, EventCallback.Factory.Create<bool>(this, changes.Add)));

        await cut.WaitForAssertionAsync(() => Assert.Contains(false, changes));
        Assert.Equal("false", cut.Find("button[popovertarget]").GetAttribute("aria-expanded"));
    }

    [Fact]
    public void AReEnabledPopoverWithNoScriptIsUsableAgain()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var changed = EventCallback.Factory.Create<bool>(this, _ => { });
        using var cut = context.Render<QuasarPopover>(p => p
            .Add(x => x.Label, "Filters")
            .Add(x => x.OpenChanged, changed));
        Assert.False(cut.Find("[popover]").HasAttribute("hidden"));

        cut.Render(p => p
            .Add(x => x.Label, "Filters")
            .Add(x => x.Disabled, true)
            .Add(x => x.OpenChanged, changed));
        Assert.True(cut.Find("[popover]").HasAttribute("hidden"));

        cut.Render(p => p
            .Add(x => x.Label, "Filters")
            .Add(x => x.Disabled, false)
            .Add(x => x.OpenChanged, changed));
        Assert.False(cut.Find("[popover]").HasAttribute("hidden"));
    }

    [Fact]
    public void AReEnabledPopoverShowsAgainAfterAConfirmedClose()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var openCall = context.JSInterop.Setup<bool?>("quasarUi.setPopoverOpen", call => call.Arguments[1] is true).SetResult(true);
        using var closeCall = context.JSInterop.Setup<bool?>("quasarUi.setPopoverOpen", call => call.Arguments[1] is false).SetResult(false);
        var changed = EventCallback.Factory.Create<bool>(this, _ => { });
        using var cut = context.Render<QuasarPopover>(p => p
            .Add(x => x.Label, "Filters")
            .Add(x => x.Open, true)
            .Add(x => x.OpenChanged, changed));
        cut.Render(p => p
            .Add(x => x.Label, "Filters")
            .Add(x => x.Open, true)
            .Add(x => x.Disabled, true)
            .Add(x => x.OpenChanged, changed));
        Assert.True(cut.Find("[popover]").HasAttribute("hidden"));

        cut.Render(p => p
            .Add(x => x.Label, "Filters")
            .Add(x => x.Open, false)
            .Add(x => x.Disabled, false)
            .Add(x => x.OpenChanged, changed));
        Assert.False(cut.Find("[popover]").HasAttribute("hidden"));
    }

    [Fact]
    public void AReEnabledPopoverStaysHiddenWhenTheCloseIsRefused()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var openCall = context.JSInterop.Setup<bool?>("quasarUi.setPopoverOpen", call => call.Arguments[1] is true).SetResult(true);
        using var closeCall = context.JSInterop.Setup<bool?>("quasarUi.setPopoverOpen", call => call.Arguments[1] is false).SetResult(true);
        var changed = EventCallback.Factory.Create<bool>(this, _ => { });
        using var cut = context.Render<QuasarPopover>(p => p
            .Add(x => x.Label, "Filters")
            .Add(x => x.Open, true)
            .Add(x => x.OpenChanged, changed));
        cut.Render(p => p
            .Add(x => x.Label, "Filters")
            .Add(x => x.Open, true)
            .Add(x => x.Disabled, true)
            .Add(x => x.OpenChanged, changed));
        Assert.True(cut.Find("[popover]").HasAttribute("hidden"));

        cut.Render(p => p
            .Add(x => x.Label, "Filters")
            .Add(x => x.Open, false)
            .Add(x => x.Disabled, false)
            .Add(x => x.OpenChanged, changed));
        Assert.True(cut.Find("[popover]").HasAttribute("hidden"));
    }

    [Fact]
    public void AReEnabledPopoverShowsAgainWhenTheScriptConfirms()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var openCall = context.JSInterop.Setup<bool?>("quasarUi.setPopoverOpen", call => call.Arguments[1] is true).SetResult(true);
        var changed = EventCallback.Factory.Create<bool>(this, _ => { });
        using var cut = context.Render<QuasarPopover>(p => p
            .Add(x => x.Label, "Filters")
            .Add(x => x.Open, true)
            .Add(x => x.OpenChanged, changed));
        cut.Render(p => p
            .Add(x => x.Label, "Filters")
            .Add(x => x.Open, true)
            .Add(x => x.Disabled, true)
            .Add(x => x.OpenChanged, changed));
        Assert.True(cut.Find("[popover]").HasAttribute("hidden"));

        cut.Render(p => p
            .Add(x => x.Label, "Filters")
            .Add(x => x.Open, true)
            .Add(x => x.Disabled, false)
            .Add(x => x.OpenChanged, changed));
        cut.WaitForAssertion(() => Assert.False(cut.Find("[popover]").HasAttribute("hidden")));
    }

    [Fact]
    public void AMenuItemOwnsAriaDisabled()
    {
        using var context = new BunitContext();
        using var enabled = context.Render<QuasarMenuItem>(p => p
            .AddChildContent("Item")
            .AddUnmatched("aria-disabled", "true"));
        Assert.Null(enabled.Find("button").GetAttribute("aria-disabled"));

        using var disabled = context.Render<QuasarMenuItem>(p => p
            .AddChildContent("Item")
            .Add(x => x.Disabled, true));
        Assert.Equal("true", disabled.Find("button").GetAttribute("aria-disabled"));
    }

    [Fact]
    public void TheComponentTriggersCarryThePopoverOwnerMarker()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;

        using var menu = context.Render<QuasarMenu>(p => p.Add(x => x.Label, "More"));
        Assert.True(menu.Find("button.quasar-menu-trigger").HasAttribute("data-quasar-popover-trigger"));

        using var submenu = context.Render<QuasarSubmenu>(p => p.Add(x => x.Label, "More"));
        Assert.True(submenu.Find("button.quasar-submenu-trigger").HasAttribute("data-quasar-popover-trigger"));

        using var popover = context.Render<QuasarPopover>(p => p.Add(x => x.Label, "Details"));
        Assert.True(popover.Find("button.quasar-popover-trigger").HasAttribute("data-quasar-popover-trigger"));

        using var icon = context.Render<QuasarIconButton>(p => p
            .Add(x => x.Label, "Close")
            .Add(x => x.Icon, QuasarIcons.Close)
            .Add(x => x.ClosePopover, "panel"));
        Assert.True(icon.Find("button.quasar-icon-button").HasAttribute("data-quasar-popover-trigger"));

        using var opener = context.Render<QuasarIconButton>(p => p
            .Add(x => x.Label, "Open")
            .Add(x => x.Icon, QuasarIcons.OpenInNew)
            .AddUnmatched("popovertarget", "panel"));
        Assert.True(opener.Find("button.quasar-icon-button").HasAttribute("data-quasar-popover-trigger"));
    }

    [Fact]
    public void ASubmenuFiltersAnAttributeAddedInPlace()
    {
        using var context = new BunitContext();
        var extras = new Dictionary<string, object>(StringComparer.Ordinal) { ["data-kept"] = "yes" };
        using var cut = context.Render<QuasarSubmenu>(p => p
            .Add(x => x.Label, "More")
            .Add(x => x.AdditionalAttributes, extras));
        Assert.Equal("yes", cut.Find("button.quasar-submenu-trigger").GetAttribute("data-kept"));

        extras["onmouseover"] = "alert(1)";
        cut.Render(p => p
            .Add(x => x.Label, "More")
            .Add(x => x.AdditionalAttributes, extras));

        Assert.Null(cut.Find("button.quasar-submenu-trigger").GetAttribute("onmouseover"));
    }

    [Fact]
    public void ACallerStyleJoinsTheAnchorBeforeANormalDeclaration()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;

        using var popover = context.Render<QuasarPopover>(p => p
            .Add(x => x.Label, "Filters")
            .AddUnmatched("style", "anchor-name:--other"));
        Assert.Matches("anchor-name:--quasar-popover-[0-9a-f]+$", popover.Find("button[popovertarget]").GetAttribute("style"));

        using var menu = context.Render<QuasarMenu>(p => p
            .Add(x => x.Label, "More")
            .AddUnmatched("style", "anchor-name:--other"));
        Assert.Matches("anchor-name:--quasar-menu-[0-9a-f]+$", menu.Find("button.quasar-menu-trigger").GetAttribute("style"));

        using var submenu = context.Render<QuasarSubmenu>(p => p
            .Add(x => x.Label, "More")
            .AddUnmatched("style", "anchor-name:--other"));
        Assert.Matches("anchor-name:--quasar-submenu-[0-9a-f]+$", submenu.Find("button.quasar-submenu-trigger").GetAttribute("style"));
    }
}
