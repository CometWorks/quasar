// Publishes the host before building the plugin. No Quasar worker or game server is started.
import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { mkdtemp, readFile, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

const fixture = path.dirname(fileURLToPath(import.meta.url));
const playwright = await import(process.env.PLAYWRIGHT_MODULE
    ? pathToFileURL(process.env.PLAYWRIGHT_MODULE).href : "playwright");
const { chromium, firefox, webkit } = playwright.default ?? playwright;
const output = await mkdtemp(path.join(tmpdir(), "quasar-wasm-plugin-"));
const host = path.join(output, "host", "wwwroot");
const plugin = path.join(output, "plugin", "ViewerFixture.dll");
const mime = { ".js": "text/javascript", ".html": "text/html", ".wasm": "application/wasm",
    ".json": "application/json", ".dll": "application/octet-stream", ".css": "text/css" };

// Exercises Quasar.Ui.Components from a plugin that references only
// Quasar.Ui.Abstractions, including popup controls inside a native modal dialog.
async function checkUiKit(page, prefix) {
    // A tooltip is shown when a hit test at its centre lands on it. That is what a
    // user can see and point at, and it does not depend on getComputedStyle, which
    // Firefox reports late for anchor-positioned elements.
    const isShown = locator => locator.evaluate(element => {
        const box = element.getBoundingClientRect();
        const hit = document.elementFromPoint(box.x + box.width / 2, box.y + box.height / 2);
        return hit !== null && element.contains(hit);
    });
    const waitForTooltip = async (locator, shown) => {
        for (let attempt = 0; attempt < 40 && await isShown(locator) !== shown; attempt++)
            await page.waitForTimeout(50);
        assert.equal(await isShown(locator), shown, shown ? "The tooltip must be shown" : "The tooltip must be hidden");
    };
    const scrollTop = () => page.evaluate(() => document.scrollingElement.scrollTop);

    await page.goto("https://panel.invalid" + prefix + "?ui=kit");
    await page.getByRole("heading", { name: "Native UI kit (test plugin)" }).waitFor({ timeout: 15000 });

    // A second copy of the script must return before installing a second set of listeners. The disclosure, menu and
    // tab checks below would toggle twice or move two items per key if it did.
    const pageErrors = [];
    page.on("pageerror", error => pageErrors.push(error.message));
    const scriptSrc = await page.locator('script[src*="quasar-ui"]').first().getAttribute("src");
    assert.ok(scriptSrc, "quasar-ui.js must be loaded from a script element");
    await page.evaluate(async src => {
        await new Promise((resolve, reject) => {
            const script = document.createElement("script");
            script.src = src;
            script.onload = resolve;
            script.onerror = () => reject(new Error("the second quasar-ui.js did not load"));
            document.head.append(script);
        });
    }, scriptSrc);
    assert.deepEqual(pageErrors, [], "A second quasar-ui.js must not throw");
    assert.equal(await page.evaluate(() => typeof window.quasarUi.isPopoverOpen), "function");
    assert.equal(await page.evaluate(() => typeof window.__quasarRowClickInstalled), "undefined",
        "the row-click guard must not be a page-global string");
    assert.equal(await page.evaluate(() => Object.prototype.hasOwnProperty.call(window, Symbol.for("quasar.ui.rowClick.installed"))), true,
        "the row-click guard must use its own symbol");

    const formState = page.getByTestId("form-state");
    assert.equal((await formState.textContent()).trim(), "valid / clean");

    // Fields commit on change, so a fill is followed by a blur.
    const name = page.getByLabel("Server name");
    await name.fill("Alpha");
    await name.blur();
    await page.getByText("valid / dirty").waitFor();

    await name.fill("not valid");
    await name.blur();
    await page.getByText("Use a name without spaces.").waitFor();
    assert.equal(await name.getAttribute("aria-invalid"), "true");
    await name.fill("Alpha");
    await name.blur();
    await page.getByText("Use a name without spaces.").waitFor({ state: "hidden" });

    const port = page.getByLabel("Port");
    await port.fill("70000");
    await port.blur();
    await page.waitForFunction(() => document.getElementById(
        [...document.querySelectorAll("label")].find(label => label.textContent.trim().startsWith("Port")).htmlFor).value === "65535");

    // A whole-number field ignores the keys that can only make a decimal, an
    // exponent or a minus sign (the minimum is 1, so negatives are out too).
    await port.fill("");
    await port.pressSequentially("7.5e+-1,2");
    assert.equal(await port.inputValue(), "7512");
    assert.equal(await port.getAttribute("step"), "1");
    await port.blur();
    await page.waitForFunction(() => document.getElementById(
        [...document.querySelectorAll("label")].find(label => label.textContent.trim().startsWith("Port")).htmlFor).value === "7512");

    await page.getByLabel("Region").first().selectOption({ label: "North America" });
    await page.getByLabel("Balanced").check();
    await page.getByLabel("Auto restart").check();
    await page.getByRole("button", { name: "Validate and save" }).click();
    await page.getByText("Saved.", { exact: true }).waitFor();
    await page.getByText("valid / clean").waitFor();
    assert.equal(await page.getByLabel("Region").first().inputValue(), "1");

    // A link with an unsafe address is a disabled link, not a followable one.
    const unsafe = page.locator("a", { hasText: "Unsafe link" });
    assert.equal(await unsafe.getAttribute("aria-disabled"), "true");
    assert.equal(await unsafe.getAttribute("href"), null);
    assert.equal(await page.locator('a[href^="javascript"]').count(), 0);

    // The menu opens beside its trigger, takes focus, and follows the keyboard.
    const trigger = page.getByRole("button", { name: "Row actions" });
    await trigger.click();
    const menu = page.locator('[role="menu"][aria-label="Row actions"]');
    await menu.waitFor({ state: "visible" });
    const triggerBox = await trigger.boundingBox();
    const menuBox = await menu.boundingBox();
    const gap = Math.min(
        Math.abs(menuBox.y - (triggerBox.y + triggerBox.height)),
        Math.abs(menuBox.y + menuBox.height - triggerBox.y));
    assert.ok(gap < 24, `Menu must open beside its trigger; gap ${gap}`);
    assert.ok(menuBox.x < triggerBox.x + 300 && menuBox.x + menuBox.width > triggerBox.x - 300,
        "Menu must open horizontally near its trigger");
    // The browser raises the toggle event shortly after the popover changes.
    const settle = async (read, expected, message) => {
        for (let attempt = 0; attempt < 40 && await read() !== expected; attempt++)
            await page.waitForTimeout(50);
        assert.equal(await read(), expected, message);
    };
    const expanded = () => trigger.getAttribute("aria-expanded");
    await settle(expanded, "true", "Opening the menu must set aria-expanded");

    // popoverOwner: a HIDE close control and a disabled decoy must not shadow the marked, disabled real trigger.
    await page.evaluate(() => {
        const panel = document.createElement("div");
        panel.id = "owner-test-panel";
        panel.setAttribute("popover", "");
        panel.hidden = true;
        document.body.append(panel);
        const hide = document.createElement("button");
        hide.setAttribute("popovertarget", panel.id);
        hide.setAttribute("popovertargetaction", "HIDE");
        hide.setAttribute("aria-controls", panel.id);
        document.body.prepend(hide);
        const decoy = document.createElement("button");
        decoy.disabled = true;
        decoy.setAttribute("popovertarget", panel.id);
        decoy.setAttribute("aria-controls", panel.id);
        decoy.setAttribute("aria-haspopup", "dialog");
        document.body.prepend(decoy);
        const real = document.createElement("button");
        real.disabled = true;
        real.setAttribute("data-quasar-popover-trigger", "");
        real.setAttribute("popovertarget", panel.id);
        real.setAttribute("aria-controls", panel.id);
        real.setAttribute("aria-haspopup", "dialog");
        document.body.append(real);
    });
    assert.equal(await page.evaluate(() => {
        const owner = window.quasarUi.popoverOwner(document.getElementById("owner-test-panel"));
        return owner ? owner.hasAttribute("data-quasar-popover-trigger") : false;
    }), true, "popoverOwner must skip a HIDE close and a disabled decoy and keep the marked real trigger");

    const menuId = await menu.getAttribute("id");
    await page.evaluate(id => {
        const close = document.createElement("button");
        close.setAttribute("popovertarget", id);
        close.setAttribute("popovertargetaction", "HIDE");
        close.setAttribute("aria-controls", id);
        document.body.prepend(close);
    }, menuId);
    assert.equal(await page.evaluate(id => {
        const owner = window.quasarUi.popoverOwner(document.getElementById(id));
        return owner ? owner.hasAttribute("data-quasar-popover-trigger") : false;
    }, menuId), true, "popoverOwner must skip a HIDE close control and keep the marked menu trigger");
    const activeText = () => page.evaluate(() => document.activeElement?.textContent?.trim());
    await settle(activeText, "Edit", "Opening the menu must focus its first item");
    await page.keyboard.press("c");
    assert.equal(await activeText(), "Copy", "Type-ahead must move to the item starting with the key");
    await page.keyboard.press("ArrowDown");
    assert.equal(await activeText(), "Edit", "Arrow keys must skip the disabled item and wrap");
    await page.keyboard.press("Escape");
    await menu.waitFor({ state: "hidden" });
    await settle(expanded, "false", "Closing the menu must clear aria-expanded");
    assert.equal(await page.evaluate(() => document.activeElement?.getAttribute("aria-label")), "Row actions");

    // A submenu opens with the right arrow and closes with the left arrow, returning focus to its item.
    const submenuTrigger = page.getByRole("button", { name: "Submenu actions" });
    const submenuPanel = page.locator('[role="menu"][aria-label="Submenu actions"]');
    await submenuTrigger.click();
    await submenuPanel.waitFor({ state: "visible" });
    await settle(activeText, "First", "A submenu menu must focus its first item");
    await page.keyboard.press("ArrowDown");
    assert.equal(await activeText(), "More");
    await page.keyboard.press("ArrowRight");
    const submenu = page.locator('[role="menu"][aria-label="More"]');
    await submenu.waitFor({ state: "visible" });
    await settle(activeText, "Archive", "The right arrow must open a submenu and focus its first item");
    await page.keyboard.press("ArrowLeft");
    await submenu.waitFor({ state: "hidden" });
    assert.equal(await activeText(), "More", "The left arrow must close the submenu and return focus");
    await page.keyboard.press("Escape");
    await submenuPanel.waitFor({ state: "hidden" });

    // A keyboard Tab back to the trigger is not a pointer click: the menu closes and focus stays on the trigger.
    await trigger.click();
    await menu.waitFor({ state: "visible" });
    await settle(activeText, "Edit", "Opening the menu must focus its first item");
    await page.keyboard.press("Shift+Tab");
    await menu.waitFor({ state: "hidden" });
    await settle(expanded, "false", "Tabbing to the trigger must close the menu");
    assert.equal(await page.evaluate(() => document.activeElement?.getAttribute("aria-label")), "Row actions");

    await trigger.click();
    await page.getByRole("menuitem", { name: "Copy" }).click();
    await page.getByText("Copy chosen.").waitFor();

    // A context menu returns focus to the element that opened it. Setting aria-controls on the region, as a page can,
    // must not make the region look like the trigger: it cannot take focus.
    const contextRegion = page.getByTestId("context-region");
    const contextMenu = page.locator('[role="menu"][aria-label="Context actions"]');
    await contextRegion.scrollIntoViewIfNeeded();
    await contextRegion.click({ button: "right" });
    await contextMenu.waitFor({ state: "visible" });
    await settle(activeText, "Context edit", "A context menu must focus its first item");
    const contextId = await contextMenu.getAttribute("id");
    await page.locator("[data-quasar-context]").evaluate((element, id) => element.setAttribute("aria-controls", id), contextId);
    await page.keyboard.press("Escape");
    await contextMenu.waitFor({ state: "hidden" });
    await settle(() => page.evaluate(() => document.activeElement?.getAttribute("data-testid")), "context-region",
        "A context menu must return focus to its opener");

    await contextRegion.click({ button: "right" });
    await contextMenu.waitFor({ state: "visible" });
    await page.keyboard.press("Escape");
    await contextMenu.waitFor({ state: "hidden" });
    await settle(() => page.evaluate(() => document.activeElement?.getAttribute("data-testid")), "context-region",
        "A region with aria-controls must still get focus back");

    // A trigger disabled while its panel is open hands focus to its nearest usable ancestor.
    const popoverTrigger = page.getByRole("button", { name: "Open popover" });
    const popoverPanel = page.locator('[role="dialog"][aria-label="Popover panel"]');
    const popoverId = await popoverPanel.getAttribute("id");
    await page.evaluate(id => {
        const decoy = document.createElement("div");
        decoy.setAttribute("aria-controls", id);
        decoy.setAttribute("aria-disabled", "true");
        document.body.prepend(decoy);
    }, popoverId);
    await page.evaluate(id => {
        const decoy = document.createElement("button");
        decoy.disabled = true;
        decoy.setAttribute("data-testid", "disabled-decoy");
        decoy.setAttribute("popovertarget", id);
        decoy.setAttribute("aria-controls", id);
        decoy.setAttribute("aria-haspopup", "dialog");
        document.body.prepend(decoy);
    }, popoverId);
    assert.equal(await page.evaluate(id => window.quasarUi.popoverOwner(document.getElementById(id))?.getAttribute("popovertarget"), popoverId),
        popoverId, "popoverOwner must prefer the real trigger over an aria-controls decoy");
    assert.notEqual(await page.evaluate(id => {
        const owner = window.quasarUi.popoverOwner(document.getElementById(id));
        return owner ? (owner.getAttribute("data-testid") ?? owner.textContent.trim()) : null;
    }, popoverId), "disabled-decoy", "popoverOwner must skip a disabled decoy trigger");
    await popoverTrigger.scrollIntoViewIfNeeded();
    await popoverTrigger.focus();
    await popoverTrigger.click();
    await popoverPanel.waitFor({ state: "visible" });
    await settle(activeText, "Inside popover", "A popover must focus its first control");
    await page.getByTestId("disable-popover").evaluate(button => button.click());
    assert.notEqual(await page.evaluate(id => {
        const owner = window.quasarUi.popoverOwner(document.getElementById(id));
        return owner ? (owner.getAttribute("data-testid") ?? owner.textContent.trim()) : null;
    }, popoverId), "disabled-decoy", "A disabled real trigger must beat a disabled decoy");
    await popoverPanel.waitFor({ state: "hidden" });
    await settle(() => page.evaluate(() => document.activeElement?.getAttribute("data-testid")), "disabled-trigger-fallback",
        "A disabled trigger must hand focus to its focusable ancestor");

    // Tabs move with the arrow, Home and End keys and do not scroll the page.
    const overview = page.getByRole("tab", { name: "Overview" });
    await overview.scrollIntoViewIfNeeded();
    await page.evaluate(() => document.scrollingElement.scrollBy(0, 120));
    await overview.focus();
    const before = await scrollTop();
    assert.ok(before > 0, "The page must be scrolled for the key check");
    await page.keyboard.press("ArrowRight");
    await page.getByText("Activity panel.").waitFor();
    await page.keyboard.press("End");
    await page.getByText("Settings panel.").waitFor();
    await page.keyboard.press("Home");
    await page.getByText("Overview panel.").waitFor();
    assert.ok(Math.abs(await scrollTop() - before) < 4, "Tab keys must not scroll the page");
    assert.equal(await page.getByRole("tab", { name: "Overview" }).getAttribute("aria-selected"), "true");

    await page.getByText("Advanced settings").click();
    await page.getByText("Disclosure content is hidden until the summary is activated.").waitFor();

    // A tooltip first seen inside a closed disclosure must adopt its control when the disclosure opens.
    await page.getByText("Tooltip in hidden content").click();
    const hiddenTipText = page.locator(".quasar-tip-text", { hasText: "Hidden panel hint" });
    const hiddenTipId = await hiddenTipText.getAttribute("id");
    await page.getByRole("button", { name: "Hidden panel target", exact: true }).waitFor();
    const describedBy = await page.getByRole("button", { name: "Hidden panel target", exact: true })
        .getAttribute("aria-describedby");
    assert.ok(describedBy?.split(/\s+/).includes(hiddenTipId),
        "opening a disclosure must add the hidden tooltip text to the control's description");
    const hiddenClickTip = page.locator(".quasar-tip", { has: page.getByRole("button", { name: "Hidden click target", exact: true }) });
    assert.equal(await hiddenClickTip.getAttribute("tabindex"), null,
        "a click tooltip that adopts a visible control must not stay a tab stop");
    assert.equal(await hiddenClickTip.getAttribute("role"), null,
        "a click tooltip that adopts a visible control must not stay a button");

    // A tooltip inside an inline style-hidden wrapper must adopt when the wrapper is shown.
    await page.getByTestId("toggle-tip-panel").click();
    const styleTipText = page.locator(".quasar-tip-text", { hasText: "Style hidden hint" });
    const styleTipId = await styleTipText.getAttribute("id");
    const styleTarget = page.getByRole("button", { name: "Style hidden target", exact: true });
    await styleTarget.waitFor();
    assert.ok((await styleTarget.getAttribute("aria-describedby"))?.split(/\s+/).includes(styleTipId),
        "showing a style-hidden wrapper must describe its control");
    const classTipText = page.locator(".quasar-tip-text", { hasText: "Class hidden hint" });
    const classTipId = await classTipText.getAttribute("id");
    const classTarget = page.getByRole("button", { name: "Class hidden target", exact: true });
    await classTarget.waitFor();
    assert.ok((await classTarget.getAttribute("aria-describedby"))?.split(/\s+/).includes(classTipId),
        "showing a class-hidden wrapper must describe its control");

    // The tooltip shows on hover, is dismissed by Escape, and shows again on a new hover.
    const tooltipTarget = page.getByRole("button", { name: "Hover me" });
    const tooltip = page.locator('[role="tooltip"]', { hasText: "Copies the value to the clipboard" });
    // Earlier steps leave the pointer wherever the last click was; a tooltip that
    // Escape dismissed while hovered stays dismissed until the pointer leaves.
    await page.mouse.move(0, 0);
    await waitForTooltip(tooltip, false);
    await tooltipTarget.hover();
    await waitForTooltip(tooltip, true);
    await page.keyboard.press("Escape");
    await waitForTooltip(tooltip, false);
    await page.mouse.move(0, 0);
    await tooltipTarget.hover();
    await waitForTooltip(tooltip, true);
    await page.mouse.move(0, 0);

    // An Immediate field commits after a pause and filters the table.
    const search = page.getByLabel("Search servers");
    await search.fill("Delta");
    const sampleTable = page.getByRole("table", { name: "Sample servers" });
    await sampleTable.getByText("Delta").waitFor();
    await sampleTable.getByText("Bravo").waitFor({ state: "hidden" });
    await search.fill("");
    await sampleTable.getByText("Bravo").waitFor();

    // Sorting and paging.
    await sampleTable.getByRole("button", { name: "Port" }).click();
    assert.equal(await sampleTable.locator("th", { hasText: "Port" }).getAttribute("aria-sort"), "ascending");
    await page.getByRole("navigation", { name: "Table pagination" }).first()
        .getByRole("button", { name: "Next page" }).click();
    await sampleTable.getByText("Hotel").waitFor();

    // The stacked table turns into labelled cards below its breakpoint. The
    // default table keeps its columns and scrolls instead.
    const stacked = page.getByRole("table", { name: "Stacked servers" });
    const cellDisplay = locator => locator.locator("tbody td").first().evaluate(
        element => getComputedStyle(element).display);
    const cellLabel = locator => locator.locator("tbody td").first().evaluate(
        element => getComputedStyle(element, "::before").content);
    const viewport = page.viewportSize();
    await page.setViewportSize({ width: 390, height: 900 });
    assert.equal(await cellDisplay(stacked), "flex");
    assert.equal(await cellLabel(stacked), '"Name"');
    assert.equal(await cellDisplay(sampleTable), "table-cell");
    await page.setViewportSize({ width: 1440, height: 900 });
    assert.equal(await cellDisplay(stacked), "table-cell");

    // A filtered Priority column in a stacked grid keeps the stack's flex cell layout and stays visible.
    const stackPriority = page.getByTestId("stack-priority");
    const groupedPriority = page.getByTestId("grouped-priority");
    await stackPriority.waitFor();
    await groupedPriority.waitFor();
    const stackStateFilter = stackPriority.getByLabel("Filter State", { exact: true });
    await stackStateFilter.fill("Run");
    await stackStateFilter.blur();
    await page.setViewportSize({ width: 390, height: 900 });
    const stackStateCell = stackPriority.locator("tbody td", { hasText: "Running" }).first();
    assert.equal(await stackStateCell.evaluate(element => getComputedStyle(element).display), "flex",
        "a filtered priority cell must keep the stacked flex layout");
    assert.ok(await stackStateCell.isVisible(), "a filtered priority column must stay visible below its breakpoint");

    // A user-hidden filtered column stays hidden and loses the filtered class.
    await page.setViewportSize({ width: 1440, height: 900 });
    await stackPriority.getByRole("button", { name: "Columns" }).click();
    await stackPriority.getByRole("checkbox", { name: "State" }).uncheck();
    await page.keyboard.press("Escape");
    await stackPriority.locator("td.quasar-table-filtered").first().waitFor({ state: "detached", timeout: 5000 });
    await page.setViewportSize({ width: 390, height: 900 });
    assert.equal(await stackStateCell.isVisible(), false, "a user-hidden filtered column must stay hidden");
    assert.equal(await stackPriority.locator("td.quasar-table-filtered").count(), 0);

    // A filtered Priority column keeps its group heading; the visible title moves to the filtered run.
    await page.setViewportSize({ width: 1440, height: 900 });
    const groupedStateFilter = groupedPriority.getByLabel("Filter Servers › State", { exact: true });
    await groupedStateFilter.fill("Run");
    await groupedStateFilter.blur();
    await page.setViewportSize({ width: 390, height: 900 });
    const groupHeading = groupedPriority.locator("thead tr.quasar-table-groups th.quasar-table-filtered");
    await groupHeading.waitFor({ state: "visible" });
    assert.equal((await groupHeading.textContent()).trim(), "Servers");
    assert.equal(await groupHeading.getAttribute("colspan"), "1");
    await page.setViewportSize({ width: 1440, height: 900 });

    // The first resize keeps the other columns where they are instead of pinning every column to the equal widths of a
    // fixed layout. The grid is a data grid with Resizable on, so the heading has a resize handle.
    const resizable = page.getByTestId("resizable-grid");
    await resizable.waitFor();
    const resizableHeadings = resizable.locator("thead th");
    const headingWidths = () => resizableHeadings.evaluateAll(cells => cells.map(cell => cell.getBoundingClientRect().width));
    const widthsBefore = await headingWidths();
    const resizeHandle = resizable.locator(".quasar-table-resize").first();
    await resizeHandle.scrollIntoViewIfNeeded();
    const handleBox = await resizeHandle.boundingBox();
    assert.ok(handleBox, "the resizable grid must draw a resize handle");
    await page.mouse.move(handleBox.x + handleBox.width / 2, handleBox.y + handleBox.height / 2);
    await page.mouse.down();
    await page.mouse.move(handleBox.x + handleBox.width / 2 + 40, handleBox.y + handleBox.height / 2, { steps: 5 });
    await page.mouse.up();
    const widthsAfter = await headingWidths();
    assert.ok(widthsAfter[0] > widthsBefore[0] + 10, "the dragged column must get wider");
    assert.ok(Math.abs(widthsAfter[1] - widthsBefore[1]) < 2, "the second column must keep its width on the first resize");
    assert.ok(Math.abs(widthsAfter[2] - widthsBefore[2]) < 2, "the third column must keep its width on the first resize");

    // Cell navigation: the wrapper is the tab stop and the first arrow key enters the cells.
    await resizable.focus();
    await page.keyboard.press("ArrowRight");
    await resizable.locator("[data-quasar-cell-active]").waitFor();
    assert.equal(await resizable.locator("[data-quasar-cell-active]").count(), 1);

    // Firefox starts a drag only when the dragstart carries data. The grips carry data-quasar-drag, so the document helper
    // sets the empty text/plain payload. A synthetic dragstart checks the marker and the helper; the drop path is covered by
    // the bUnit reorder tests.
    const dragMarker = await resizable.locator("thead .quasar-table-grip").first().evaluate((grip) => {
        const data = new DataTransfer();
        grip.dispatchEvent(new DragEvent("dragstart", { bubbles: true, cancelable: true, dataTransfer: data }));
        return { marker: grip.hasAttribute("data-quasar-drag"), types: [...data.types] };
    });
    assert.equal(dragMarker.marker, true, "the column grip must carry data-quasar-drag");
    assert.ok(dragMarker.types.includes("text/plain"), "the dragstart helper must set a payload for Firefox");

    // Firefox starts a drag only when dragstart carries data. Drag a column heading and a row grip with the
    // mouse in the engines that run HTML5 drag, so the real drop path is exercised, not only the marker.
    const dragGrid = page.getByTestId("drag-grid");
    await dragGrid.waitFor();
    await dragGrid.scrollIntoViewIfNeeded();
    const engine = page.context().browser().browserType().name();
    if (engine === "chromium" || engine === "firefox") {
        if (process.env.QUASAR_A5_DEBUG === "1") {
            await page.evaluate(() => {
                window.__a5Drag = [];
                for (const type of ["dragstart", "dragover", "drop", "dragend"])
                    document.addEventListener(type, event =>
                        window.__a5Drag.push(type + ":" + (event.target?.className || event.target?.tagName)), true);
            });
        }
        const stateHeading = dragGrid.locator("thead th", { hasText: "State" }).first();
        await dragGrid.locator("thead .quasar-table-grip").first().dragTo(stateHeading);
        try {
            await page.waitForFunction(() => {
                const grid = document.querySelector('[data-testid="drag-grid"]');
                const order = [...(grid?.querySelectorAll("thead th") ?? [])]
                    .map(cell => cell.textContent.trim())
                    .filter(text => ["Name", "Players", "State"].includes(text));
                return order.join(",") === "Players,State,Name";
            });
        } catch (error) {
            if (process.env.QUASAR_A5_DEBUG === "1") {
                console.log("A5 drag debug", JSON.stringify(await page.evaluate(() => ({
                    events: window.__a5Drag,
                    order: [...document.querySelectorAll('[data-testid="drag-grid"] thead th')]
                        .map(cell => cell.textContent.trim()),
                    grips: [...document.querySelectorAll('[data-testid="drag-grid"] thead .quasar-table-grip')]
                        .map(grip => ({draggable: grip.draggable, marker: grip.hasAttribute("data-quasar-drag")}))
                }))));
            }
            throw error;
        }

        await dragGrid.locator("tbody tr.quasar-table-row").first().locator(".quasar-table-grip")
            .dragTo(dragGrid.locator("tbody tr.quasar-table-row").nth(1));
        await dragGrid.locator("tbody tr.quasar-table-row").first().getByText("Bravo", { exact: true }).waitFor();
    }

    // A group row's colspan follows the priority-hidden columns at a narrow width.
    const groupedRows = page.getByTestId("grouped-rows-priority");
    await groupedRows.waitFor();
    await page.setViewportSize({ width: 390, height: 900 });
    await page.waitForFunction(() => {
        const table = document.querySelector('[data-testid="grouped-rows-priority"] table.quasar-table');
        const row = table?.querySelector("tbody tr.quasar-table-row");
        const group = table?.querySelector("tbody tr.quasar-table-group [data-quasar-span]");
        if (!row || !group)
            return false;
        const visible = [...row.children].filter(cell => cell.getClientRects().length > 0).length;
        return visible > 0 && Number(group.getAttribute("colspan")) === visible;
    });
    const visibleCells = await groupedRows.locator("tbody tr.quasar-table-row").first().locator("td")
        .evaluateAll(cells => cells.filter(cell => cell.getClientRects().length > 0).length);
    assert.equal(visibleCells, 1, "the Priority 3 column must be hidden at 390 px");
    assert.equal(await groupedRows.locator("tbody tr.quasar-table-row").first().locator("td.quasar-table-p3").first().isVisible(),
        false, "the Priority 3 cell must be hidden at 390 px");
    assert.equal(await groupedRows.locator("tbody tr.quasar-table-group [data-quasar-span]").first().getAttribute("colspan"),
        String(visibleCells), "a group row must span only the visible columns");
    await page.setViewportSize({ width: 1440, height: 900 });

    if (process.env.QUASAR_SHOTS) {
        const engine = page.context().browser().browserType().name();
        const shot = (width) => path.join(process.env.QUASAR_SHOTS,
            `ui-kit-${engine}-${prefix === "/" ? "root" : "prefixed"}-${width}.png`);
        await page.screenshot({ path: shot(1440), fullPage: true });
        await page.setViewportSize({ width: 390, height: 900 });
        await page.screenshot({ path: shot(390), fullPage: true });
    }
    await page.setViewportSize(viewport);

    // Each control owns its classes; the older hand-written markup keeps its own.
    // A span with the legacy tooltip class must still be layout-neutral.
    assert.equal(await page.evaluate(() => {
        const span = document.createElement("span");
        span.className = "quasar-tooltip";
        document.body.append(span);
        const display = getComputedStyle(span).display;
        span.remove();
        return display;
    }), "contents");

    // Popup controls work inside a native modal dialog.
    await page.getByRole("button", { name: "Open kit dialog" }).click();
    const dialog = page.locator('dialog.quasar-dialog[aria-label="Kit dialog"]');
    await dialog.waitFor({ state: "visible" });
    await dialog.getByLabel("Dialog region").selectOption({ label: "North America" });
    assert.equal(await dialog.getByLabel("Dialog region").inputValue(), "1");

    await dialog.getByRole("button", { name: "Dialog actions" }).click();
    const dialogMenu = dialog.getByRole("menuitem", { name: "Edit" });
    await dialogMenu.waitFor({ state: "visible" });
    await dialogMenu.click();
    await dialog.getByText("Dialog edit chosen.").waitFor();

    const dialogTooltip = page.locator('[role="tooltip"]', { hasText: "Tooltip inside a dialog" });
    await dialog.getByRole("button", { name: "Dialog tooltip" }).hover();
    await waitForTooltip(dialogTooltip, true);
    await page.mouse.move(0, 0);

    // Escape inside an inline row edit ends the edit, not the dialog. The second Escape closes the dialog.
    await dialog.getByTestId("dialog-edit-first").click();
    const editInput = dialog.getByTestId("dialog-edit-name");
    await editInput.waitFor();
    await editInput.click();
    await page.keyboard.press("Escape");
    await editInput.waitFor({ state: "detached" });
    assert.ok(await dialog.isVisible(), "the dialog must stay open after ending an inline edit");
    await page.keyboard.press("Escape");
    await dialog.waitFor({ state: "hidden" });

    // The footer Close button still closes through the dialog contract.
    await page.getByRole("button", { name: "Open kit dialog" }).click();
    await dialog.waitFor({ state: "visible" });
    await dialog.getByRole("button", { name: "Close" }).click();
    await dialog.waitFor({ state: "hidden" });
    console.log("UI kit checks passed at " + prefix);
}

async function check(browser, prefix) {
    const context = await browser.newContext();
    try {
        const page = await context.newPage();
        const errors = [];
        page.on("pageerror", error => errors.push(error.message));
        page.on("console", message => {
            if (message.type() === "error") errors.push(message.text());
        });
        let pluginRequests = 0;
        await page.route("**/*", async route => {
            const url = new URL(route.request().url());
            if (url.origin !== "https://panel.invalid" || !url.pathname.startsWith(prefix)) {
                return route.abort();
            }
            const relative = url.pathname.slice(prefix.length) || "index.html";
            const isPlugin = relative === "plugins/ViewerFixture.dll";
            if (isPlugin) pluginRequests++;
            try {
                const body = await readFile(isPlugin ? plugin : path.join(host, relative));
                await route.fulfill({ body, contentType: mime[path.extname(relative)] || "application/octet-stream" });
            } catch {
                await route.fulfill({ status: 404, body: "Missing fixture asset" });
            }
        });
        await page.goto("https://panel.invalid" + prefix);
        try {
            await page.getByRole("button", { name: "View Test grid" }).click({ timeout: 15000 });
            await page.getByText("Viewing Test grid", { exact: true }).waitFor({ timeout: 5000 });
        } catch (error) {
            throw new Error([error.message, ...errors].join("\n"), { cause: error });
        }
        assert.equal(pluginRequests, 1);
        const timeZone = page.getByRole("combobox", { name: "Time zone" });
        await timeZone.fill("Asia/Kolkata");
        await page.getByRole("button", { name: "Save", exact: true }).click();
        await page.getByText("Time zone saved.").waitFor({ timeout: 5000 });
        await page.reload();
        await timeZone.waitFor();
        assert.equal(await timeZone.inputValue(), "Asia/Kolkata");
        await timeZone.fill("Invalid/Zone");
        await page.getByRole("button", { name: "Save", exact: true }).click();
        await page.getByRole("alert").filter({ hasText: "Choose a valid time zone." }).waitFor();
        await page.getByRole("button", { name: "Use browser time" }).click();
        await page.getByText("Time zone saved.").waitFor();
        assert.equal(await timeZone.inputValue(), "");

        // Native dialog and toast host through the public UI contract.
        await page.goto("https://panel.invalid" + prefix + "?ui=1");
        await page.getByText("UI fixture (test plugin)").waitFor({ timeout: 15000 });
        await page.getByText("Native inline notice rendered by the fixture plugin.").waitFor({ timeout: 10000 });
        const filledNotice = page.locator(".quasar-notice-filled", {
            hasText: "Filled warning notice rendered by the fixture plugin.",
        });
        await filledNotice.waitFor({ state: "visible", timeout: 10000 });
        const filledColors = await filledNotice.evaluate(element => ({
            left: getComputedStyle(element).borderLeftColor,
            top: getComputedStyle(element).borderTopColor,
        }));
        assert.notEqual(filledColors.left, filledColors.top,
            "Filled notices must keep the severity accent on the left border");
        const accentNotice = page.locator(".quasar-notice", { hasText: "Accent override notice." });
        await accentNotice.waitFor({ state: "visible", timeout: 10000 });
        assert.equal(await accentNotice.evaluate(element => getComputedStyle(element).borderLeftColor),
            "rgb(1, 2, 3)", "An ancestor --quasar-notice-accent must override the severity accent");
        await page.getByRole("button", { name: "Open basic dialog" }).click();
        const basic = page.locator('dialog.quasar-dialog[aria-label="UI fixture dialog"]');
        await basic.waitFor({ state: "visible", timeout: 10000 });
        assert.equal(await basic.evaluate(element => element.open), true);
        const surfaceColors = await basic.evaluate(element => {
            const probe = document.createElement("span");
            probe.style.display = "none";
            probe.style.background = "var(--quasar-dialog-surface)";
            element.append(probe);
            const expected = getComputedStyle(probe).backgroundColor;
            const actual = getComputedStyle(element).backgroundColor;
            probe.remove();
            return { expected, actual };
        });
        assert.equal(surfaceColors.actual, surfaceColors.expected,
            `Dialog must use the resolved surface token; got ${surfaceColors.actual}`);
        assert.notEqual(surfaceColors.actual, "rgba(0, 0, 0, 0)");
        await page.keyboard.press("Escape");
        await basic.waitFor({ state: "hidden", timeout: 10000 });

        await page.getByRole("button", { name: "Open message box" }).click();
        const messageBox = page.locator('dialog.quasar-dialog[aria-label="Delete backup?"]');
        await messageBox.waitFor({ state: "visible", timeout: 10000 });
        await messageBox.getByRole("button", { name: "Close dialog" }).waitFor({ timeout: 10000 });
        const messageText = messageBox.locator("[data-quasar-dialog-description]");
        assert.equal(await messageText.evaluate(element => getComputedStyle(element).whiteSpace),
            "pre-line", "Message box text must preserve line breaks");
        const description = await messageBox.evaluate(element => {
            const id = element.getAttribute("aria-describedby");
            const target = id ? document.getElementById(id) : null;
            return {
                id,
                owned: target?.hasAttribute("data-quasar-dialog-description") ?? false,
                text: target?.textContent ?? null,
            };
        });
        assert.ok(description.id);
        assert.equal(description.owned, true);
        assert.equal(description.text, "Permanently delete it?");
        await messageBox.getByRole("button", { name: "Delete", exact: true }).click();
        await page.getByText("Message box: True").waitFor({ timeout: 5000 });

        await page.getByRole("button", { name: "Open sync dialog" }).click();
        const sync = page.locator('dialog.quasar-dialog[aria-label="Sync dialog"]');
        await sync.waitFor({ state: "visible", timeout: 10000 });
        assert.equal(await sync.evaluate(element => element.open), true);
        await page.keyboard.press("Escape");
        await sync.waitFor({ state: "hidden", timeout: 10000 });

        // A description rendered after the dialog opens must still become the
        // accessible description.
        await page.getByRole("button", { name: "Open late description" }).click();
        const late = page.locator('dialog.quasar-dialog[aria-label="Late description dialog"]');
        await late.waitFor({ state: "visible", timeout: 10000 });
        assert.equal(await late.getAttribute("aria-describedby"), null);
        await late.getByRole("button", { name: "Add description" }).click();
        await page.waitForFunction(() => {
            const dialog = [...document.querySelectorAll("dialog.quasar-dialog")]
                .find(element => element.getAttribute("aria-label") === "Late description dialog");
            const id = dialog?.getAttribute("aria-describedby");
            return (id ? document.getElementById(id)?.textContent : null)
                ?.includes("Late description added after open.") ?? false;
        }, null, { timeout: 10000 });
        const lateDescription = await late.evaluate(element => {
            const id = element.getAttribute("aria-describedby");
            return id ? document.getElementById(id)?.textContent ?? null : null;
        });
        assert.equal(lateDescription, "Late description added after open.");
        await page.keyboard.press("Escape");
        await late.waitFor({ state: "hidden", timeout: 10000 });

        // A locked modal must swallow Escape on every press and remain open
        // until a control closes it.
        await page.getByRole("button", { name: "Open locked dialog" }).click();
        const locked = page.locator('dialog.quasar-dialog[aria-label="Locked dialog"]');
        await locked.waitFor({ state: "visible", timeout: 10000 });
        await page.keyboard.press("Escape");
        await page.keyboard.press("Escape");
        assert.equal(await locked.evaluate(element => element.open), true,
            "Escape must not close a locked dialog");
        await locked.getByRole("button", { name: "Cancel", exact: true }).click();
        await locked.waitFor({ state: "hidden", timeout: 10000 });

        // The per-invocation surface override must resolve exactly.
        await page.getByRole("button", { name: "Open custom dialog" }).click();
        const custom = page.locator("dialog.ui-fixture-dialog-accent").first();
        await custom.waitFor({ state: "visible", timeout: 10000 });
        assert.equal(
            await custom.evaluate(element => getComputedStyle(element).backgroundColor),
            "rgb(58, 47, 92)");
        await page.keyboard.press("Escape");
        await custom.waitFor({ state: "hidden", timeout: 10000 });

        await page.getByRole("button", { name: "Open modeless dialog" }).click();
        const modeless = page.locator(".quasar-dialog-modeless").first();
        await modeless.waitFor({ state: "visible", timeout: 10000 });
        await page.getByRole("button", { name: "Toast: Normal" }).click();
        await page.locator(".quasar-toast", { hasText: "Native Normal toast from the fixture plugin." })
            .waitFor({ state: "visible", timeout: 10000 });
        const beforeDrag = await modeless.boundingBox();
        const dragHandle = page.locator(".quasar-dialog-drag-handle").first();
        const handleBox = await dragHandle.boundingBox();
        await page.mouse.move(handleBox.x + handleBox.width / 2, handleBox.y + handleBox.height / 2);
        await page.mouse.down();
        await page.mouse.move(handleBox.x + handleBox.width / 2 + 60, handleBox.y + handleBox.height / 2 + 30);
        await page.mouse.up();
        const afterDrag = await modeless.boundingBox();
        assert.notEqual(beforeDrag.x, afterDrag.x);
        assert.notEqual(beforeDrag.y, afterDrag.y);
        await page.getByRole("button", { name: "Cancel", exact: true }).click();
        await modeless.waitFor({ state: "hidden", timeout: 10000 });

        await page.getByRole("button", { name: "Toast: Success" }).click();
        const toast = page.locator(".quasar-toast", { hasText: "Native Success toast from the fixture plugin." });
        await toast.waitFor({ state: "visible", timeout: 10000 });
        assert.equal(await toast.getAttribute("role"), "status");

        // The dialog must size to its content by default, and FullWidth must
        // still respect MaxWidth instead of filling the viewport.
        const widths = await page.evaluate(() => {
            const measure = extraClass => {
                const dialog = document.createElement("dialog");
                dialog.className = "quasar-dialog quasar-dialog-width-sm " + extraClass;
                dialog.style.setProperty("--quasar-dialog-max-width", "600px");
                dialog.innerHTML = "<p>size</p>";
                document.body.append(dialog);
                dialog.show();
                const width = dialog.getBoundingClientRect().width;
                dialog.close();
                dialog.remove();
                return width;
            };
            return { content: measure(""), full: measure("quasar-dialog-full-width") };
        });
        assert.ok(widths.content < 600, "Default dialog must size to content; got " + widths.content);
        assert.ok(widths.full <= 601, "FullWidth must respect MaxWidth; got " + widths.full);

        // Newest-on-top must remain reachable when the stack overflows, and the
        // top-anchored host must not extend below the viewport.
        const oldViewport = page.viewportSize() ?? { width: 1280, height: 720 };
        await page.setViewportSize({ width: 360, height: 640 });
        const toastLayout = await page.evaluate(() => {
            const shell = document.querySelector(".quasar-shell") || document.body;
            const host = document.createElement("div");
            host.className = "quasar-toast-host quasar-toast-host-topright";
            for (let index = 0; index < 5; index++) {
                const item = document.createElement("div");
                item.className = "quasar-toast";
                item.style.order = String(-index);
                item.style.animation = "none";
                const message = document.createElement("div");
                message.className = "quasar-toast-message";
                message.textContent = "Long toast " + index + " " + "x".repeat(1000);
                item.append(message);
                host.append(item);
            }
            shell.append(host);
            const hostRect = host.getBoundingClientRect();
            const newestRect = host.children[4].getBoundingClientRect();
            const result = {
                hostTop: hostRect.top,
                hostBottom: hostRect.bottom,
                hostClientHeight: host.clientHeight,
                hostScrollHeight: host.scrollHeight,
                scrollTop: host.scrollTop,
                newestTop: newestRect.top,
                newestBottom: newestRect.bottom,
                viewportHeight: innerHeight,
            };
            host.remove();
            return result;
        });
        await page.setViewportSize(oldViewport);
        assert.ok(toastLayout.hostScrollHeight > toastLayout.hostClientHeight,
            "toast stack must overflow for this check");
        assert.ok(toastLayout.newestTop >= toastLayout.hostTop - 1,
            "newest toast must be inside the host");
        assert.ok(toastLayout.newestBottom <= toastLayout.viewportHeight,
            "newest toast must fit in the viewport");
        assert.ok(toastLayout.hostBottom <= toastLayout.viewportHeight,
            "top toast host must not extend below the viewport");

        await checkUiKit(page, prefix);

        assert.deepEqual(errors, []);
        console.log(browser.browserType().name() + ": independent Razor plugin and Display settings passed at " + prefix);
    } finally {
        await context.close();
    }
}

try {
    execFileSync("dotnet", ["publish", "Client/Client.csproj", "-c", "Release", "-o", path.dirname(host)],
        { cwd: fixture, stdio: "inherit" });
    execFileSync("dotnet", ["build", "Plugin/ViewerFixture.csproj", "-c", "Release", "-o", path.dirname(plugin)],
        { cwd: fixture, stdio: "inherit" });
    // QUASAR_BROWSER is a comma-separated list of chromium, firefox and webkit.
    // Without it the checks run on Chromium and Firefox.
    const available = { chromium, firefox, webkit };
    const requested = (process.env.QUASAR_BROWSER ?? "chromium,firefox").split(",").map(name => name.trim());
    for (const browserType of requested.map(name => available[name] ?? assert.fail("Unknown browser " + name))) {
        const browser = await browserType.launch(browserType === chromium ? { executablePath: process.env.CHROME_PATH } : {});
        try {
            await check(browser, "/");
            await check(browser, "/test-panel/");
        } finally {
            await browser.close();
        }
    }
} finally {
    await rm(output, { recursive: true, force: true });
}
