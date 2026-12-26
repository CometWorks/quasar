using Bunit;
using Microsoft.AspNetCore.Components;
using Xunit;

namespace Quasar.Tests.Ui;

// The navigation controls' extra attributes, and the script and stylesheet blocks they need in a browser.
public sealed class QuasarNavigationScriptTests
{
    private static ComponentParameterCollectionBuilder<T> Unsafe<T>(ComponentParameterCollectionBuilder<T> p) where T : IComponent =>        p.AddUnmatched("onmouseover", "alert(1)").AddUnmatched("formaction", "/elsewhere")
            .AddUnmatched("ping", "https://example.org/ping")
            .AddUnmatched("attributionsrc", "https://example.org/attr")
            .AddUnmatched("\u0080bad", "c1-dropped")
            .AddUnmatched("data-kept", "yes");

    private static void AssertFiltered<T>(IRenderedComponent<T> cut, string selector) where T : IComponent
    {
        var element = cut.Find(selector);
        Assert.Equal("yes", element.GetAttribute("data-kept"));
        Assert.Null(element.GetAttribute("onmouseover"));
        Assert.Null(element.GetAttribute("formaction"));
        Assert.Null(element.GetAttribute("ping"));
        Assert.Null(element.GetAttribute("attributionsrc"));
        Assert.DoesNotContain("c1-dropped", element.OuterHtml, StringComparison.Ordinal);
    }

    [Fact]
    public void ListItemsDropUnsafeExtras()
    {
        using var context = new BunitContext();
        using var link = context.Render<QuasarListItem>(p => Unsafe(p
            .Add(x => x.Href, "/servers")
            .AddChildContent("Servers")));
        AssertFiltered(link, "a.quasar-list-item");

        using var button = context.Render<QuasarListItem>(p => Unsafe(p
            .AddChildContent("Run")
            .Add(x => x.OnClick, EventCallback.Factory.Create(this, () => { }))));
        var drawn = button.Find("button");
        Assert.Equal("yes", drawn.GetAttribute("data-kept"));
        Assert.Null(drawn.GetAttribute("formaction"));
        Assert.Null(drawn.GetAttribute("ping"));

        using var plain = context.Render<QuasarListItem>(p => Unsafe(p.AddChildContent("Note")));
        var span = plain.Find("span[data-kept]");
        Assert.Null(span.GetAttribute("onmouseover"));
        Assert.Null(span.GetAttribute("ping"));
    }

    [Fact]
    public void MenusPopoversTabsAndDisclosuresDropUnsafeExtras()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;

        using var menu = context.Render<QuasarMenu>(p => Unsafe(p.Add(x => x.Label, "More")));
        AssertFiltered(menu, "button.quasar-menu-trigger");
        using var popover = context.Render<QuasarPopover>(p => Unsafe(p.Add(x => x.Label, "Settings"))
            .AddUnmatched("ARIA-CONTROLS", "another-panel"));
        AssertFiltered(popover, "button[popovertarget]");
        Assert.Equal(popover.Find("[popover]").Id, popover.Find("button[popovertarget]").GetAttribute("aria-controls"));
        // The extra changes on a later render; the trigger's own aria-controls must still point at its panel.
        popover.Render(p => Unsafe(p.Add(x => x.Label, "Settings"))
            .AddUnmatched("ARIA-CONTROLS", "third-panel"));
        Assert.Equal(popover.Find("[popover]").Id, popover.Find("button[popovertarget]").GetAttribute("aria-controls"));
        using var menuItem = context.Render<QuasarMenuItem>(p => Unsafe(p.AddChildContent("Item")));
        AssertFiltered(menuItem, "button[role=menuitem]");
        using var submenu = context.Render<QuasarSubmenu>(p => Unsafe(p.Add(x => x.Label, "More")));
        AssertFiltered(submenu, "button.quasar-submenu-trigger");
        using var disclosure = context.Render<QuasarDisclosure>(p => Unsafe(p.Add(x => x.Summary, "Details")));
        AssertFiltered(disclosure, "details");
        using var accordion = context.Render<QuasarAccordion>(p => Unsafe(p));
        AssertFiltered(accordion, ".quasar-accordion");
        using var contextMenu = context.Render<QuasarContextMenu>(p => Unsafe(p.Add(x => x.Label, "Actions")));
        AssertFiltered(contextMenu, "[data-quasar-context]");
        using var tabs = context.Render<QuasarTabs>(p => Unsafe(p.Add(x => x.Tabs, [new QuasarTabItem("a", "Alpha", static _ => { })])));
        AssertFiltered(tabs, ".quasar-tabs");
    }

    [Fact]
    public void PanelsDropUnsafeExtras()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTabs>(p => p.Add(x => x.ChildContent, builder =>
        {
            builder.OpenComponent<QuasarTabPanel>(0);
            builder.AddAttribute(1, nameof(QuasarTabPanel.Title), "Alpha");
            builder.AddAttribute(2, "onmouseover", "alert(1)");
            builder.AddAttribute(3, "ping", "https://example.org/ping");
            builder.AddAttribute(4, "attributionsrc", "https://example.org/attr");
            builder.AddAttribute(5, "\u0080bad", "c1-dropped");
            builder.AddAttribute(6, "data-kept", "yes");
            builder.CloseComponent();
        }));

        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("[role=tabpanel]")));
        var panel = cut.Find("[role=tabpanel]");
        Assert.Equal("yes", panel.GetAttribute("data-kept"));
        Assert.Null(panel.GetAttribute("onmouseover"));
        Assert.Null(panel.GetAttribute("ping"));
        Assert.Null(panel.GetAttribute("attributionsrc"));
        Assert.DoesNotContain("c1-dropped", panel.OuterHtml, StringComparison.Ordinal);
    }

    private static string Block(string script, string start)
    {
        var at = script.IndexOf(start, StringComparison.Ordinal);
        Assert.True(at >= 0, start + " is missing");
        var end = script.IndexOf("\n(function ", at + 1, StringComparison.Ordinal);
        return end < 0 ? script[at..] : script[at..end];
    }

    [Fact]
    // A form, image or frame hides the member of the document that has its name, so the script reads the members through page.
    public async Task TheScriptReadsNoMemberOfTheDocumentDirectly()
    {
        var script = await QuasarSourceText.ReadCodeAsync("Quasar", "wwwroot", "quasar-ui.js");

        Assert.Contains("const page = membersOf(HTMLDocument, document);", script, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"\bdocument\s*(\?\.|\.|\[)", script);
    }

    [Fact]
    // A removal guard: these blocks run only in a browser, where the headless checks drive them; this only proves they are
    // still in the file.
    public async Task TheScriptHoldsTheSubmenuContextMenuAndKeyMirroringBlocks()
    {
        var script = await QuasarSourceText.ReadCodeAsync("Quasar", "wwwroot", "quasar-ui.js");

        var extras = Block(script, "(function installPopupExtras() {");
        Assert.Contains("closest('[data-quasar-submenu]')", extras, StringComparison.Ordinal);
        Assert.Contains("addEventListener('contextmenu'", extras, StringComparison.Ordinal);
        Assert.Contains("[data-quasar-context]", extras, StringComparison.Ordinal);
        Assert.Contains("is-touch-open", extras, StringComparison.Ordinal);

        var mirror = Block(script, "(function installKeyMirroring() {");
        Assert.Contains("[data-quasar-mirror-keys]", mirror, StringComparison.Ordinal);
        // Alt, Ctrl and Meta with an arrow stay the browser's in a right-to-left page too.
        Assert.Contains("if (event.altKey || event.ctrlKey || event.metaKey)", mirror, StringComparison.Ordinal);

        // A menu's own items leave out a submenu's, and a click on the trigger of an open menu closes it instead of
        // opening it again.
        Assert.Contains(".filter((item) => native(item).closest('[data-quasar-menu]') === menu);", script, StringComparison.Ordinal);
        Assert.Contains("if (invoker && native(invoker).getAttribute('popovertarget') === native(menu).id && triggerPressed)", script, StringComparison.Ordinal);
        // A popover's trigger reports its state too, not only a menu's.
        Assert.Contains("if (!isMenu && !native(menu).hasAttribute('data-quasar-popover'))", script, StringComparison.Ordinal);
        // A menu and a context menu return focus when they close, and the menu-fit observer drops a removed menu.
        Assert.Contains("} else if (!popoverOpen(menu)) {", script, StringComparison.Ordinal);
        Assert.Contains("const hadFocus = native(menu).dataset.quasarHadFocus === '1';", script, StringComparison.Ordinal);
        Assert.Contains("if (trigger && (hadFocus || native(menu).contains(page.activeElement))) {", script, StringComparison.Ordinal);
        Assert.Contains("} else if (!trigger && (hadFocus || native(menu).contains(page.activeElement))) {", script, StringComparison.Ordinal);
        Assert.Contains("native(panel).dataset.quasarHadFocus = '1';", script, StringComparison.Ordinal);
        Assert.Contains("const contextReturnFocus = new WeakMap();", script, StringComparison.Ordinal);
        Assert.Contains("contextReturnFocus.set(menu,", script, StringComparison.Ordinal);
        Assert.Contains("contextReturnFocus.get(menu)", script, StringComparison.Ordinal);
        Assert.Contains("contextReturnFocus.delete(menu)", script, StringComparison.Ordinal);
        Assert.Contains("state.observer?.disconnect();", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheStylesheetHoldsTheNavigationRulesTheControlsDraw()
    {
        var css = await QuasarSourceText.ReadCodeAsync("Quasar", "wwwroot", "quasar-ui.css");

        foreach (var selector in new[]
        {
            ".quasar-accordion > .quasar-disclosure + .quasar-disclosure",
            ".quasar-submenu-trigger",
            ".quasar-context-menu",
            ".quasar-tabs-start > .quasar-tablist",
            ".quasar-tabs-bottom > .quasar-tablist",
            ".quasar-tab-badge",
            ".quasar-tab-close",
            ".quasar-tab.is-disabled",
            ".quasar-list-description",
            ".quasar-list-item-icon-tone-error",
            ".quasar-menu-status",
        })
        {
            Assert.Contains(selector, css, StringComparison.Ordinal);
        }

        // The sort arrows, and one trigger rule placed before the button rules, so a trigger drawn as a button keeps the
        // button's look.
        Assert.Contains("content: \"▲\"", css, StringComparison.Ordinal);
        Assert.Contains("content: \"▼\"", css, StringComparison.Ordinal);
        var trigger = css.IndexOf(".quasar-menu-trigger {", StringComparison.Ordinal);
        Assert.Equal(trigger, css.LastIndexOf(".quasar-menu-trigger {", StringComparison.Ordinal));
        Assert.True(trigger < css.LastIndexOf(".quasar-button {", StringComparison.Ordinal));
    }

    // One list item rule: every item takes the hover colours, only a link or a button gets the pointer, and items and menu
    // items start at the reading side.
    [Fact]
    public async Task OnlyALinkOrButtonListItemGetsThePointerAndItemsFollowTheReadingDirection()
    {
        var css = await QuasarSourceText.ReadCodeAsync("Quasar", "wwwroot", "quasar-ui.css");

        var list = css.IndexOf(".quasar-list-item {", StringComparison.Ordinal);
        Assert.Equal(list, css.LastIndexOf(".quasar-list-item {", StringComparison.Ordinal));
        var listRule = css[list..css.IndexOf('}', list)];
        Assert.DoesNotContain("cursor", listRule, StringComparison.Ordinal);
        Assert.Contains("text-align: start;", listRule, StringComparison.Ordinal);
        Assert.Contains(".quasar-list-item:where(a, button) { cursor: pointer; }", css, StringComparison.Ordinal);
        Assert.Contains(".quasar-list-item:hover { background: var(--quasar-palette-hover-background);", css, StringComparison.Ordinal);
        Assert.DoesNotContain(":where(a, button):hover", css, StringComparison.Ordinal);
        // A selected link says "page" and a selected button/plain row says "true"; both get the kit tint, disabled or not.
        Assert.Contains(".quasar-list-item:is([aria-current=\"page\"], [aria-current=\"true\"])", css, StringComparison.Ordinal);
        Assert.Contains(":not([aria-current=\"page\"]):not([aria-current=\"true\"])", css, StringComparison.Ordinal);

        var menuItem = css.IndexOf(".quasar-menu-item {", StringComparison.Ordinal);
        Assert.Contains("text-align: start;", css[menuItem..css.IndexOf('}', menuItem)], StringComparison.Ordinal);
    }

    // Forced colours: the selected tab is told apart by more than its weight, and menus and popovers keep an edge. Print
    // leaves out closing marks and hidden tab panels.
    [Fact]
    public async Task TheStylesheetHoldsTheNavigationForcedColourAndPrintRules()
    {
        var css = await QuasarSourceText.ReadCodeAsync("Quasar", "wwwroot", "quasar-ui.css");

        Assert.Contains(".quasar-tab[aria-selected=\"true\"] { outline: 2px solid Highlight; outline-offset: -2px; forced-color-adjust: none; background: Highlight; color: HighlightText; }", css, StringComparison.Ordinal);
        Assert.Contains(".quasar-menu, .quasar-popover { border: 1px solid CanvasText; box-shadow: none; }", css, StringComparison.Ordinal);
        Assert.Contains(".quasar-tab-close { display: none !important; }", css, StringComparison.Ordinal);
        Assert.Contains(".quasar-tabpanel[hidden] { display: none; }", css, StringComparison.Ordinal);
    }
}
