using Xunit;

namespace Quasar.Tests.Ui;

// Fixes after the deep review (stage 2) for the page script and stylesheet (fix agent DR-B3). The script and the stylesheet run
// only in a browser: the behaviour is checked by the headless harness (checks-b3.mjs, ids DRB3-*, three engines, each check
// also run against the files before the fix). These tests are the cheap tripwire that keeps each fix in the files: every
// pin reads the file as code (comments dropped, white space collapsed) and, where it can, the block it belongs to.
public sealed class QuasarDRFixB3Tests
{
    private static Task<string> ScriptAsync() => QuasarSourceText.ReadCodeAsync("Quasar", "wwwroot", "quasar-ui.js");

    private static Task<string> StyleAsync() => QuasarSourceText.ReadCodeAsync("Quasar", "wwwroot", "quasar-ui.css");

    private static string Between(string text, string start, string end)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, "not found: " + start);
        var to = text.IndexOf(end, from + start.Length, StringComparison.Ordinal);
        Assert.True(to > from, "not found after the start: " + end);
        return text[from..to];
    }

    // ---- B3-F3: one guarded way to ask whether a popover is open ----

    [Fact]
    public async Task EveryPopoverOpenTestGoesThroughTheGuardedHelper()
    {
        var script = await ScriptAsync();

        Assert.Contains("window.quasarUi.isPopoverOpen = (element) => { try { return element instanceof Element && element.matches(':popover-open'); } catch { return false; } };", script, StringComparison.Ordinal);
        foreach (var unguarded in new[] { "menu.matches(':popover-open')", "target.matches(':popover-open')", "panel.matches(':popover-open') ||", "list && list.matches(':popover-open')" })
            Assert.DoesNotContain(unguarded, script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APopoverWithoutAnIdHasNoOwner()
    {
        var script = await ScriptAsync();

        Assert.Contains("window.quasarUi.popoverOwner = (panel) => panel && panel.id ?", script, StringComparison.Ordinal);
        // The only selector built from a panel id is the helper's: every other place asks the helper.
        Assert.Equal(1, Count(script, "CSS.escape(panel.id)"));
        Assert.Equal(0, Count(script, "CSS.escape(menu.id)"));
    }

    // ---- B3-F2, F5: submenus ----

    [Fact]
    public async Task FocusLeavingASubmenuClosesEveryMenuOfTheChainThatDoesNotHoldTheNextTarget()
    {
        var script = await ScriptAsync();
        var block = Between(script, "document.addEventListener('focusout', (event) => {", "document.addEventListener('toggle'");

        Assert.Contains("for (let menu = target.closest('[data-quasar-menu], [data-quasar-popover]'); menu; menu = menu.parentElement ? menu.parentElement.closest('[data-quasar-menu], [data-quasar-popover]') : null) {", block, StringComparison.Ordinal);
        Assert.Contains("if (menu.contains(next)) break;", block, StringComparison.Ordinal);
        Assert.Contains("menu.hidePopover();", block, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ArrowLeftInATextFieldOfASubmenuIsLeftToTheField()
    {
        var script = await ScriptAsync();

        Assert.Contains("if (event.key === closeKey && !target.closest('input, textarea, select, [contenteditable=\"true\"]')) {", script, StringComparison.Ordinal);
    }

    // ---- B3-F4, B3-F5: Escape ----

    [Fact]
    public async Task EscapeThatDismissesAShownHoverTooltipIsUsedUpByIt()
    {
        var script = await ScriptAsync();
        var block = Between(script, "if (event.key === 'Escape') { let dismissed = false;", "});\n".Trim());

        Assert.Contains(".quasar-tip:not([data-quasar-tip-click]):hover, .quasar-tip:not([data-quasar-tip-click]):focus-within", block, StringComparison.Ordinal);
        Assert.Contains("Number.parseFloat(getComputedStyle(text).opacity) > 0", block, StringComparison.Ordinal);
        Assert.Contains("if (dismissed) event.preventDefault();", script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALockedModalDialogCancelsEscapeWhenFocusFellToTheBody()
    {
        var script = await ScriptAsync();
        var block = Between(script, "state.keydown = event => {", "if (!(event.target instanceof Element) || !dialog.contains(event.target)) return;");

        Assert.Contains("if (modal && options.closeOnEscapeKey === false && (event.target === document.body || event.target === document.documentElement) && openModals[openModals.length - 1] === state) { event.preventDefault(); return; }", block, StringComparison.Ordinal);
        Assert.Contains("openModals.push(state);", script, StringComparison.Ordinal);
        Assert.Contains("openModals.splice(modalIndex, 1);", script, StringComparison.Ordinal);
    }

    // ---- C-F4 (script side): modifier combinations belong to the browser ----

    [Fact]
    public async Task TheTabAndMenuKeysLeaveAltCtrlAndMetaCombinationsAlone()
    {
        var script = await ScriptAsync();

        Assert.Contains("const plainKey = (event) => !event.altKey && !event.ctrlKey && !event.metaKey;", script, StringComparison.Ordinal);
        Assert.Contains("if (tabKeys.has(event.key) && tablist && plainKey(event) &&", script, StringComparison.Ordinal);
        Assert.Contains("if (menu && menuKeys.has(event.key) && plainKey(event) && !inField) {", script, StringComparison.Ordinal);
    }

    // ---- P17-03, P17-12 ----

    [Fact]
    public async Task ShowingAnElementThatCannotBeShownThrowsSoTheHostFinishesTheEntry()
    {
        var script = await ScriptAsync();
        var block = Between(script, "show(element, options, dotNetRef) {", "if (window.quasarUi.drawers)");

        Assert.Contains("if (element && states.has(element)) return;", block, StringComparison.Ordinal);
        Assert.Contains("if (!element || !element.isConnected || element.open) throw new Error(", block, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AKeyPressMeansNoPointerPressIsInProgressForTheContextMenu()
    {
        var script = await ScriptAsync();

        Assert.Contains("document.addEventListener('keydown', () => { pointerIsDown = false; }, true);", script, StringComparison.Ordinal);
        Assert.Contains("window.addEventListener('blur', () => { pointerIsDown = false; });", script, StringComparison.Ordinal);
    }

    // ---- stylesheet ----

    [Fact]
    public async Task ATextNoticeKeepsItsSeverityBarAlsoInForcedColours()
    {
        var css = await StyleAsync();

        Assert.Contains(".quasar-notice-text { padding: 0 0 0 10px; margin-bottom: 8px; border: 0; border-left: 3px solid var(--quasar-notice-accent, var(--quasar-notice-severity));", css, StringComparison.Ordinal);
        var forced = Between(css, "@media (forced-colors: active) { .quasar-button", "@media print {");
        Assert.Contains(".quasar-notice, .quasar-form-summary { border-left-width: 3px; }", forced, StringComparison.Ordinal);
        Assert.Contains(".quasar-notice-text { border-width: 0 0 0 3px; }", forced, StringComparison.Ordinal);
        // The bar rules follow the shorthand that resets them: they win by order at equal weight.
        Assert.True(forced.IndexOf("border: 1px solid CanvasText; box-shadow: none;", StringComparison.Ordinal) < forced.IndexOf(".quasar-notice, .quasar-form-summary { border-left-width: 3px; }", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheStylesheetFollowsTheReadingDirectionWhereItPlacesThingsAtTheStartOrEnd()
    {
        var css = await StyleAsync();

        Assert.Contains(".quasar-input-adornment.is-start { inset-inline-start: 6px; pointer-events: none; }", css, StringComparison.Ordinal);
        Assert.Contains(".quasar-input-action.is-clear { inset-inline-end: 6px; }", css, StringComparison.Ordinal);
        Assert.Contains(".quasar-input-control.has-end-pair .quasar-input-action.is-clear { inset-inline-end: 32px; }", css, StringComparison.Ordinal);
        Assert.Contains("padding-inline-start: 32px;", css, StringComparison.Ordinal);
        Assert.Contains("padding-inline-end: 58px;", css, StringComparison.Ordinal);
        Assert.Contains(".quasar-timeline-item:not(:last-child)::before { content: \"\"; position: absolute; top: 20px; bottom: 0; inset-inline-start: 9px;", css, StringComparison.Ordinal);
        foreach (var rule in new[] { ".quasar-list-item {", ".quasar-menu-item {", ".quasar-step-body, .quasar-step-button {", ".quasar-multiselect-summary {" })
        {
            var start = css.IndexOf(rule, StringComparison.Ordinal);
            Assert.True(start >= 0, rule);
            var end = css.IndexOf('}', start);
            Assert.DoesNotContain("text-align: left", css[start..end], StringComparison.Ordinal);
            Assert.Contains("text-align: start", css[start..end], StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task OnlyALinkOrAButtonListItemLooksClickableAndADisabledCurrentItemKeepsItsTint()
    {
        var css = await StyleAsync();

        Assert.Contains(".quasar-list-item:where(a, button) { cursor: pointer; }", css, StringComparison.Ordinal);
        Assert.Contains(".quasar-list-item:where(a, button):hover {", css, StringComparison.Ordinal);
        Assert.DoesNotContain(".quasar-list-item:hover {", css, StringComparison.Ordinal);
        Assert.Contains(".quasar-list-item:is([aria-disabled=\"true\"], :disabled):not([aria-current=\"page\"]) { background: none; color: inherit; }", css, StringComparison.Ordinal);
        Assert.Contains(".quasar-listbox-option.is-disabled:not(.is-selected) { background: none; }", css, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACarouselDotIsA24PixelTargetThatDrawsATenPixelDot()
    {
        var css = await StyleAsync();

        Assert.Contains(".quasar-carousel-dot { position: relative; width: 24px; height: 24px;", css, StringComparison.Ordinal);
        Assert.Contains(".quasar-carousel-dot::before { content: \"\"; position: absolute; inset: 7px;", css, StringComparison.Ordinal);
        Assert.Contains(".quasar-carousel-dot.is-active::before { background: var(--quasar-palette-primary);", css, StringComparison.Ordinal);
        Assert.Contains(".quasar-carousel-dot.is-active::before { background: Highlight; }", css, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AColumnResizeHandleIsA24PixelTargetOnATouchScreen()
    {
        var css = await StyleAsync();

        Assert.Contains("@media (pointer: coarse) { .quasar-table-resize { width: 24px; inset-inline-end: -8px; } }", css, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APinnedCellFlashesBetweenOpaqueColours()
    {
        var css = await StyleAsync();

        Assert.Contains(".quasar-table-pin-start.quasar-table-changed, .quasar-table-pin-end.quasar-table-changed { animation-name: quasar-cell-flash-pinned; }", css, StringComparison.Ordinal);
        Assert.Contains(".quasar-table-pin-start.quasar-table-changed-b, .quasar-table-pin-end.quasar-table-changed-b { animation-name: quasar-cell-flash-pinned-b; }", css, StringComparison.Ordinal);
        foreach (var name in new[] { "quasar-cell-flash-pinned", "quasar-cell-flash-pinned-b" })
        {
            var block = Between(css, "@keyframes " + name + " {", "} }");
            Assert.Contains("to { background: var(--quasar-palette-surface);", block, StringComparison.Ordinal);
            Assert.DoesNotContain("transparent", block, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TheBreadcrumbSeparatorHasAnEmptyTextAlternative() =>
        Assert.Contains(".quasar-breadcrumbs li + li::before { content: \"/\"; content: \"/\" / \"\";", await StyleAsync(), StringComparison.Ordinal);

    private static int Count(string text, string part)
    {
        var count = 0;
        for (var index = text.IndexOf(part, StringComparison.Ordinal); index >= 0; index = text.IndexOf(part, index + part.Length, StringComparison.Ordinal))
            count++;

        return count;
    }
}
