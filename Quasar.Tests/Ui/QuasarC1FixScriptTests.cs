using Bunit;
using Microsoft.AspNetCore.Components;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Review round C1, the host's browser script and stylesheet (quasar-ui.js, quasar-ui.css). No browser runs here, so the
/// script and stylesheet fixes are pinned by their text, and the markup the script and the selectors rely on is pinned by
/// rendering the components. These are text pins (the code is read with its comments removed and its white space collapsed,
/// so a pin in a comment does not count and a reformat does not break one); the browser behaviour itself is proved by the
/// browser harness.
/// </summary>
public sealed class QuasarC1FixScriptTests
{
    private static async Task<string> RepositoryTextAsync(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Quasar.sln")))
            directory = directory.Parent;

        Assert.NotNull(directory);
        return Code(await File.ReadAllTextAsync(Path.Combine([directory.FullName, .. parts])));
    }

    private static string Code(string text) => QuasarSourceText.Code(text);

    private static Task<string> ScriptAsync() => RepositoryTextAsync("Quasar", "wwwroot", "quasar-ui.js");

    private static Task<string> StylesheetAsync() => RepositoryTextAsync("Quasar", "wwwroot", "quasar-ui.css");

    // C1-2: the backdrop rule must match only the drawer's own backdrop, which the component draws right after the drawer.
    [Fact]
    public async Task TheBackdropRuleMatchesOnlyTheDrawersOwnBackdrop()
    {
        var css = await StylesheetAsync();

        Assert.Contains(Code(".quasar-drawer[data-overlay-open] + .quasar-drawer-scrim {"), css, StringComparison.Ordinal);
        Assert.DoesNotContain(Code("~ .quasar-drawer-scrim"), css, StringComparison.Ordinal);
    }

    // The markup contract the adjacent-sibling backdrop rule needs: the backdrop is the drawer's next element.
    [Fact]
    public void TheDrawerDrawsItsBackdropRightAfterIt()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarDrawer>(p => p
            .Add(x => x.Id, "fxjs-nav")
            .Add(x => x.Label, "Navigation")
            .Add(x => x.ChildContent, "body"));

        var next = cut.Find("aside#fxjs-nav").NextElementSibling;
        Assert.NotNull(next);
        Assert.True(next.ClassList.Contains("quasar-drawer-scrim"));
        Assert.Equal("fxjs-nav", next.GetAttribute("data-quasar-drawer-scrim"));
    }

    // C1-2: closing a drawer that was not open does not release the inert marks of the drawer that is; one overlay at a time.
    [Fact]
    public async Task ClosingADrawerThatWasNotOpenReleasesNothing()
    {
        var script = await ScriptAsync();

        Assert.Contains(Code("if (open || wasOpen)\n                    setInert(drawer, open);"), script, StringComparison.Ordinal);
        Assert.Contains(Code("Array.from(document.querySelectorAll('[data-quasar-drawer][data-overlay-open]')).filter((other) => other !== drawer)"), script, StringComparison.Ordinal);
    }

    // C1-4: a drawer whose data-open Blazor changes updates its toggles.
    [Fact]
    public async Task TheDrawerObserverWatchesDataOpen()
    {
        var script = await ScriptAsync();

        Assert.Contains(Code("{ childList: true, subtree: true, attributes: true, attributeFilter: ['data-open'] }"), script, StringComparison.Ordinal);
    }

    // C3-10 (and the C1 note): the closed drawer's offset follows the reading direction.
    [Fact]
    public async Task TheClosedDrawerSitsOffTheEdgeInBothReadingDirections()
    {
        var css = await StylesheetAsync();

        Assert.Contains(Code("transform: translateX(var(--quasar-drawer-shift));"), css, StringComparison.Ordinal);
        Assert.Contains(Code(".quasar-drawer:dir(rtl) { --quasar-drawer-shift: 100%; }"), css, StringComparison.Ordinal);
        Assert.Contains(Code(".quasar-drawer[data-side=\"end\"]:dir(rtl) { --quasar-drawer-shift: -100%; }"), css, StringComparison.Ordinal);
        Assert.DoesNotContain(Code("inset-inline-end: 0; transform: translateX(100%);"), css, StringComparison.Ordinal);
    }

    // C3-7: the open overlay and its backdrop sit above a modeless dialog.
    [Fact]
    public async Task TheOverlayDrawerSitsAboveAModelessDialog()
    {
        var css = await StylesheetAsync();

        Assert.Contains(Code("z-index: calc(var(--quasar-dialog-z, 1500) + 2);"), css, StringComparison.Ordinal);
        Assert.Contains(Code("z-index: calc(var(--quasar-dialog-z, 1500) + 1);"), css, StringComparison.Ordinal);
    }

    // C3-2: the multi-select filter tokens outrank the field's text box rule.
    [Fact]
    public async Task TheMultiSelectFilterRuleOutranksTheFieldInputRule()
    {
        var css = await StylesheetAsync();

        Assert.Contains(Code(".quasar-multiselect-filter,\n.quasar-input input.quasar-multiselect-filter {"), css, StringComparison.Ordinal);
        Assert.True(
            css.IndexOf(".quasar-input input.quasar-multiselect-filter {", StringComparison.Ordinal)
                > css.IndexOf(".quasar-input input:not([type=\"checkbox\"], [type=\"radio\"], [type=\"range\"])", StringComparison.Ordinal),
            "The filter rule has the same weight as the field rule, so it must come later.");
    }

    // C3-3: the hover bridge covers the gap on both sides, for every placement and a flipped tooltip.
    [Fact]
    public async Task TheTooltipHoverBridgeCoversBothSides()
    {
        var css = await StylesheetAsync();

        Assert.Contains(Code(".quasar-tip-text::before { content: \"\"; position: absolute; inset: -8px 0; z-index: -1; }"), css, StringComparison.Ordinal);
        Assert.Contains(Code(".quasar-tip-start > .quasar-tip-text::before,\n.quasar-tip-end > .quasar-tip-text::before { inset: 0 -8px; }"), css, StringComparison.Ordinal);
        Assert.DoesNotContain(Code("top: 100%; height: 8px;"), css, StringComparison.Ordinal);
    }

    // C3-5 and C3-6: dialog Escape is decided on the window after the controls inside, and a locked dialog no longer stops
    // the key from reaching them.
    [Fact]
    public async Task DialogEscapeIsDecidedAfterTheControlsInside()
    {
        var script = await ScriptAsync();

        Assert.Contains(Code("window.addEventListener(\"keydown\", state.keydown);"), script, StringComparison.Ordinal);
        Assert.Contains(Code("window.removeEventListener(\"keydown\", state.keydown);"), script, StringComparison.Ordinal);
        Assert.DoesNotContain(Code("dialog.addEventListener(\"keydown\""), script, StringComparison.Ordinal);
        Assert.Contains(Code("if (modal || event.defaultPrevented)"), script, StringComparison.Ordinal);

        // A locked dialog's key handler does not stop the key: checked on the handler's own text, not on the whole file.
        var start = script.IndexOf("state.keydown = event =>", StringComparison.Ordinal);
        var end = script.IndexOf("window.addEventListener(\"keydown\", state.keydown);", StringComparison.Ordinal);
        Assert.InRange(start, 0, end);
        Assert.DoesNotContain("stopPropagation", script[start..end], StringComparison.Ordinal);
    }

    // C3-11 (script side): Escape that ends a grid row's edit (the row carries data-quasar-editing="true") does not also close
    // a dialog or a drawer around the table.
    [Fact]
    public async Task EscapeThatEndsARowEditKeepsTheDialogAndDrawerOpen()
    {
        var script = await ScriptAsync();

        Assert.Contains(Code("target.closest('[data-quasar-editing=\"true\"]') !== null"), script, StringComparison.Ordinal);
        Assert.Contains(Code("if (options.closeOnEscapeKey === false || inEditingRow(event.target)) {"), script, StringComparison.Ordinal);
        Assert.Contains(Code("!popoverOpen() && !inEditingRow(event.target)) {"), script, StringComparison.Ordinal);
    }

    // C3-4 (a): drawer Escape is decided on the window, after a click-opened tooltip or a cell editor took the key.
    [Fact]
    public async Task DrawerEscapeIsDecidedAfterTheControlsInside()
    {
        var script = await ScriptAsync();

        Assert.Contains(Code("window.addEventListener('keydown', (event) => {\n            if (event.key !== 'Escape' || !narrow.matches)"), script, StringComparison.Ordinal);
        Assert.DoesNotContain(Code("document.addEventListener('keydown', (event) => {\n            if (event.key !== 'Escape' || !narrow.matches)"), script, StringComparison.Ordinal);
    }

    // C3-4 (b): a cell editor does not take Escape that a control or a popup inside the cell already used.
    [Fact]
    public async Task CellEscapeLeavesAKeyThatWasAlreadyUsed()
    {
        var script = await ScriptAsync();

        Assert.Contains(Code("if (event.key === 'Escape' && !event.defaultPrevented && !escapeClosesPopup(target, cell)) {"), script, StringComparison.Ordinal);
    }

    // C3-1: a click on content inside a cell makes the cell active; only a control inside the cell is left alone.
    [Fact]
    public async Task ACellClickIgnoresOnlyAControlInsideTheCell()
    {
        var script = await ScriptAsync();

        Assert.Contains(Code("if (control && control !== cell && cell.contains(control))"), script, StringComparison.Ordinal);
        Assert.DoesNotContain(Code("if (target !== cell && target.closest(inner) !== null)"), script, StringComparison.Ordinal);
    }

    // C3-8: the open key on a submenu item whose submenu is already open moves into it.
    [Fact]
    public async Task TheOpenKeyMovesIntoAnAlreadyOpenSubmenu()
    {
        var script = await ScriptAsync();

        Assert.Contains(Code("if (target.getAttribute('aria-expanded') !== 'true' || !panel || !panel.matches(':popover-open')) {"), script, StringComparison.Ordinal);
    }

    // C3-9: Ctrl+Home and Ctrl+End in a windowed table go to the same row wherever the table is scrolled.
    [Fact]
    public async Task WindowedTableEndsDoNotDependOnTheScrollPosition()
    {
        var script = await ScriptAsync();

        Assert.Contains(Code("if (event.key === 'Home' && isItem(win, ends[0])) {"), script, StringComparison.Ordinal);
        Assert.Contains(Code("const current = placeOf(win, rows, row, cell, cells);"), script, StringComparison.Ordinal);
        Assert.DoesNotContain(Code("case 'Home': if (event.ctrlKey) target = 0; break;"), script, StringComparison.Ordinal);
    }

    // A1-F2: every tooltip with text describes its wrapped control, not only click tooltips.
    [Fact]
    public async Task EveryTooltipDescribesItsWrappedControl()
    {
        var script = await ScriptAsync();

        Assert.Contains(Code("for (const tip of document.querySelectorAll(anyTip))\n            refresh(tip);"), script, StringComparison.Ordinal);
        Assert.Contains(Code("describe(tip, tip.querySelector(':scope > .quasar-tip-text') ? firstFocusable(tip) : null);"), script, StringComparison.Ordinal);
    }

    // The markup contract the tooltip script needs: the text is a direct child with an id, beside the wrapped control.
    [Fact]
    public void ATooltipDrawsItsTextAsADirectChildWithAnId()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTooltip>(p => p
            .Add(x => x.Text, "Restarts the server")
            .Add(x => x.ChildContent, (RenderFragment)(builder =>
            {
                builder.OpenElement(0, "button");
                builder.AddAttribute(1, "type", "button");
                builder.AddContent(2, "Restart");
                builder.CloseElement();
            })));

        var tip = cut.Find(".quasar-tip");
        var text = tip.QuerySelector(":scope > .quasar-tip-text");
        Assert.NotNull(text);
        Assert.False(string.IsNullOrEmpty(text.Id));
        Assert.NotNull(tip.QuerySelector(":scope > button"));
        Assert.Null(tip.GetAttribute("data-quasar-tip-click"));
    }
}
