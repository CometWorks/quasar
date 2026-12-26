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

        // Closing a toast that holds focus returns focus to the control that had it before the toast.
        const toastTrigger = page.getByRole("button", { name: "Toast: require interaction" });
        const clearToasts = page.getByRole("button", { name: "Clear toasts" });
        const stayingToasts = page.locator(".quasar-toast", { hasText: "This toast stays until dismissed." });
        const isFocused = locator => locator.evaluate(element => document.activeElement === element);
        const openStayingToasts = async count => {
            for (let index = 0; index < count; index++) {
                await toastTrigger.click();
                await stayingToasts.nth(index).waitFor({ state: "visible", timeout: 10000 });
            }
            await toastTrigger.focus();
        };

        await openStayingToasts(1);
        await stayingToasts.locator(".quasar-toast-close").focus();
        assert.equal(await isFocused(stayingToasts.locator(".quasar-toast-close")), true);
        await page.keyboard.press("Enter");
        await stayingToasts.waitFor({ state: "detached", timeout: 10000 });
        assert.equal(await isFocused(toastTrigger), true,
            "Closing a focused toast must return focus to the control that had it before");

        // A key that is still held down when the toast goes does not press the control that gets focus back.
        await openStayingToasts(1);
        await stayingToasts.locator(".quasar-toast-close").focus();
        const presses = await toastTrigger.evaluateHandle(element => {
            const seen = { count: 0, repeats: 0 };
            element.addEventListener("click", () => { seen.count++; });
            document.addEventListener("keydown", event => { seen.repeats += event.repeat ? 1 : 0; });
            return seen;
        });
        await page.keyboard.down("Enter");
        await stayingToasts.waitFor({ state: "detached", timeout: 10000 });
        assert.equal(await isFocused(toastTrigger), true);
        await page.keyboard.down("Enter");
        await page.keyboard.press("Shift");
        await page.keyboard.down("Enter");
        await page.keyboard.up("Enter");
        assert.deepEqual(await presses.jsonValue(), { count: 0, repeats: 0 },
            "A held key must not press the control that gets focus back, or reach another handler");
        await page.keyboard.press("Enter");
        assert.equal(await presses.evaluate(seen => seen.count), 1, "The next key press must work again");
        await stayingToasts.waitFor({ state: "visible", timeout: 10000 });
        await clearToasts.click();
        await stayingToasts.waitFor({ state: "detached", timeout: 10000 });

        // The same with a real click on the close button.
        await openStayingToasts(1);
        await stayingToasts.locator(".quasar-toast-close").click();
        await stayingToasts.waitFor({ state: "detached", timeout: 10000 });
        assert.equal(await isFocused(toastTrigger), true, "A click on the close button must return focus");

        // The action button returns focus the same way after its action ran.
        await page.getByRole("button", { name: "Toast with action" }).click();
        const actionToast = page.locator(".quasar-toast", { hasText: "This toast has an action button." });
        await actionToast.waitFor({ state: "visible", timeout: 10000 });
        await toastTrigger.focus();
        await actionToast.locator(".quasar-toast-action").focus();
        const actionDisabled = await actionToast.locator(".quasar-toast-action").evaluateHandle(element => {
            const seen = { disabled: false };
            new MutationObserver(() => { seen.disabled ||= element.disabled; }).observe(element, { attributes: true });
            return seen;
        });
        await page.keyboard.press("Enter");
        await actionToast.waitFor({ state: "detached", timeout: 10000 });
        assert.equal(await actionDisabled.evaluate(seen => seen.disabled), true,
            "The action button must be disabled while its action runs");
        assert.equal(await isFocused(toastTrigger), true, "A toast action must return focus");

        // An action can open a dialog and wait for it. The toast goes when the dialog has closed, and its button is disabled
        // until then, so the browser cannot return focus to it.
        for (const kind of ["dialog", "modeless dialog"]) {
            await page.getByRole("button", { name: "Toast with " + kind, exact: true }).click();
            const dialogToast = page.locator(".quasar-toast", { hasText: "This toast opens a dialog." });
            await dialogToast.waitFor({ state: "visible", timeout: 10000 });
            await toastTrigger.focus();
            await dialogToast.locator(".quasar-toast-action").focus();
            await page.keyboard.press("Enter");
            const toastDialog = page.locator('dialog.quasar-dialog[aria-label="Toast dialog"]');
            await toastDialog.waitFor({ state: "visible", timeout: 10000 });
            await toastDialog.getByRole("button", { name: "Confirm", exact: true }).focus();
            await page.keyboard.press("Enter");
            await toastDialog.waitFor({ state: "detached", timeout: 10000 });
            await dialogToast.waitFor({ state: "detached", timeout: 10000 });
            assert.equal(await isFocused(toastTrigger), true, "A toast that opened a " + kind + " must return focus");
        }

        // A user who left the toast by clicking plain text keeps that: the later removal must not move focus. The click
        // from script removes the toast without focusing its close button.
        await openStayingToasts(1);
        await stayingToasts.locator(".quasar-toast-close").focus();
        await stayingToasts.locator(".quasar-toast-message").click();
        assert.equal(await page.evaluate(() => document.activeElement === document.body), true);
        await stayingToasts.locator(".quasar-toast-close").evaluate(element => element.click());
        await stayingToasts.waitFor({ state: "detached", timeout: 10000 });
        assert.equal(await page.evaluate(() => document.activeElement === document.body), true,
            "A toast the user left must not pull focus back");

        // The same after moving on to another control.
        await openStayingToasts(1);
        await stayingToasts.locator(".quasar-toast-close").focus();
        await clearToasts.focus();
        await stayingToasts.locator(".quasar-toast-close").evaluate(element => element.click());
        await stayingToasts.waitFor({ state: "detached", timeout: 10000 });
        assert.equal(await isFocused(clearToasts), true, "A toast that does not hold focus must not move it");

        // An element that takes focus for a moment and is removed again, as a clipboard copy does over plain HTTP, does
        // not replace the control used before it.
        await openStayingToasts(1);
        await page.evaluate(() => {
            const area = document.createElement("textarea");
            document.body.append(area);
            area.focus();
            area.remove();
        });
        await stayingToasts.locator(".quasar-toast-close").focus();
        await page.keyboard.press("Enter");
        await stayingToasts.waitFor({ state: "detached", timeout: 10000 });
        assert.equal(await isFocused(toastTrigger), true, "A removed helper element must not take the place of the control");

        // Two toasts removed together: the one that holds focus decides where focus returns.
        await openStayingToasts(2);
        await stayingToasts.nth(0).locator(".quasar-toast-close").focus();
        await clearToasts.focus();
        await stayingToasts.nth(1).locator(".quasar-toast-close").focus();
        await clearToasts.evaluate(element => element.click());
        await page.waitForFunction(() => document.querySelector(".quasar-toast") === null, null, { timeout: 10000 });
        assert.equal(await isFocused(clearToasts), true, "Focus must return to the control used before the focused toast");

        // A control that cannot take focus any more hands it to its nearest ancestor that can.
        await openStayingToasts(1);
        await stayingToasts.locator(".quasar-toast-close").focus();
        await toastTrigger.evaluate(element => { element.disabled = true; });
        await page.keyboard.press("Enter");
        await stayingToasts.waitFor({ state: "detached", timeout: 10000 });
        assert.equal(await isFocused(page.getByTestId("toast-focus-fallback")), true,
            "A disabled control must hand focus to its nearest ancestor that can take it");
        await toastTrigger.evaluate(element => { element.disabled = false; });

        // The rule follows the public class, so markup without the toast component shows the cases the host cannot produce
        // on demand. Each case focuses the second button, then the first one, then the toast's button. The last function of
        // a case runs before the toast takes focus. A press and focus from script stand for a user, focus alone for a script.
        await page.exposeFunction("realClick", (x, y) => page.mouse.click(x, y));
        await page.exposeFunction("realKeyDown", key => page.keyboard.down(key));
        await page.exposeFunction("realKeyUp", key => page.keyboard.up(key));
        await page.exposeFunction("realKeyPress", key => page.keyboard.press(key));
        const markupCases = await page.evaluate(async () => {
            const area = document.createElement("div");
            area.style.cssText = "position:fixed;top:0;left:0;z-index:99999";
            area.innerHTML = '<p id="focus-plain">Plain text</p><div id="focus-row" tabindex="-1"><button id="focus-first">First</button>'
                + '<label><input id="focus-text"></label></div>'
                + '<button id="focus-second">Second</button><div id="focus-shadow"></div><iframe id="focus-frame" height="20"></iframe>'
                + '<iframe id="focus-other-frame" height="20"></iframe><div id="focus-delegate"></div>'
                + '<div id="focus-scroller" tabindex="-1" style="height:50px;overflow:auto"><button>Top</button>'
                + '<div data-quasar-cellnav tabindex="0"><table><tbody><tr><td><button>In cell</button></td></tr></tbody></table></div>'
                + '<div style="height:500px"></div></div>'
                + '<div id="focus-host"></div><div id="focus-target" tabindex="-1"></div>'
                + '<form id="focus-form" tabindex="-1"><input name="focus"><input name="isContentEditable"><button type="button">In form</button></form>';
            document.body.append(area);
            const [plain, row, first, text, second, shadow, frame, otherFrame, delegate, scroller, host, target, form] = ["plain", "row",
                "first", "text", "second", "shadow", "frame", "other-frame", "delegate", "scroller", "host", "target", "form"]
                .map(id => document.getElementById("focus-" + id));
            shadow.attachShadow({ mode: "open" }).innerHTML = "<button>One</button><button>Two</button>";
            const [shadowFirst, shadowSecond] = shadow.shadowRoot.querySelectorAll("button");
            delegate.attachShadow({ mode: "open", delegatesFocus: true }).innerHTML = "<input>";
            const closed = document.createElement("focus-closed");
            const closedRoot = closed.attachShadow({ mode: "closed", delegatesFocus: true });
            closedRoot.innerHTML = "<input>";
            const closedDiv = document.createElement("div");
            closedDiv.attachShadow({ mode: "closed", delegatesFocus: true }).innerHTML = "<input>";
            const shadowFrame = document.createElement("iframe");
            shadow.shadowRoot.append(shadowFrame);
            delegate.after(closed, closedDiv);
            const [table, tableRow] = [scroller.querySelector("[data-quasar-cellnav]"), scroller.querySelector("tr")];
            const oldCell = tableRow.firstChild;
            const useTable = () => {
                tableRow.replaceChildren(oldCell);
                oldCell.firstChild.focus();
            };
            const cell = document.createElement("td");
            cell.tabIndex = 0;
            cell.setAttribute("data-quasar-cell-active", "");
            cell.textContent = "Cell";
            const wrong = [];
            const settle = (delay = 50) => new Promise(resolve => setTimeout(resolve, delay));
            await settle();
            const focusInFrame = async element => {
                element.contentDocument.body.innerHTML = "<button>Inside</button>";
                element.contentWindow.focus();
                element.contentDocument.querySelector("button").focus();
                for (let tries = 0; focused() !== element && tries < 20; tries++)
                    await settle();
                await settle();
            };
            const press = (element, pointerType) =>
                element.dispatchEvent(new PointerEvent("pointerdown", { bubbles: true, pointerType }));
            const click = element => {
                const box = element.getBoundingClientRect();
                return window.realClick(box.x + box.width / 2, box.y + box.height / 2);
            };
            const keyboard = (action, name) =>
                ({ down: window.realKeyDown, up: window.realKeyUp, press: window.realKeyPress })[action](name);
            // A key event made by a script. Returns false when it was ignored.
            const key = (type, name, repeat = false) => document.activeElement.dispatchEvent(
                new KeyboardEvent(type, { bubbles: true, cancelable: true, key: name, repeat }));
            let [clicks, repeats] = [0, 0];
            const countRepeats = event => { repeats += event.isTrusted && event.repeat ? 1 : 0; };
            first.addEventListener("click", () => { clicks++; });
            document.addEventListener("keydown", countRepeats, true);
            // Each further "down" is a repeat of the held key.
            const holdKey = async (toast, name, value, held) => {
                await keyboard("down", name);
                toast.remove();
                await settle();
                clicks = repeats = 0;
                await keyboard("down", name);
                await keyboard("press", "Shift");
                if (!key("keydown", value) || !key("keydown", value, true) || !key("keypress", value))
                    wrong.push("a " + name + " event made by a script was ignored");
                await keyboard("down", name);
                await keyboard("up", name);
                if (clicks !== 0 || repeats !== 0)
                    wrong.push(name + " was held: " + clicks + " clicks, " + repeats + " repeats seen");
                await keyboard("press", name);
                if (clicks !== 1)
                    wrong.push(name + " was pressed again: " + clicks + " clicks");
                await keyboard("down", name);
                await keyboard("down", name);
                await keyboard("up", name);
                if (clicks !== 1 + held)
                    wrong.push(name + " was held again: " + clicks + " clicks");
            };
            const addHelper = (home = area) => {
                const element = document.createElement("textarea");
                home.append(element);
                element.focus();
                return element;
            };
            const helper = () => addHelper().remove();
            const openDialog = (modal, home = area, content = "<p>Text</p><button>One</button><button>Two</button>") => {
                const dialog = document.createElement("dialog");
                dialog.innerHTML = content;
                home.append(dialog);
                if (modal)
                    dialog.showModal();
                else
                    dialog.show();
                return dialog;
            };
            // The toast draws its button disabled while the action runs. The browser takes focus from it a moment later.
            const disableButton = async toast => {
                toast.firstChild.disabled = true;
                for (let tries = 0; tries === 0 || toast.contains(document.activeElement) && tries < 40; tries++)
                    await settle();
            };
            const actionOpens = async (toast, modal, home, content) => {
                await disableButton(toast);
                const dialog = openDialog(modal, home, content);
                await settle();
                return dialog;
            };
            const openInTwoRoots = async toast => {
                const outer = area.appendChild(document.createElement("div"));
                const inner = outer.attachShadow({ mode: "open" }).appendChild(document.createElement("div"));
                await actionOpens(toast, false, inner.attachShadow({ mode: "open" }));
                toast.remove();
                await settle();
                return [outer, inner];
            };
            const addToast = () => {
                const toast = document.createElement("div");
                toast.className = "quasar-toast";
                toast.innerHTML = "<button>Close</button><p>Message</p>";
                host.append(toast);
                return toast;
            };
            const remove = toast => toast.remove();
            const cases = {
                "the element around the toast is removed": [first, () => host.replaceChildren(),
                    toast => { const around = document.createElement("div"); host.append(around); around.append(toast); }],
                "the toast is removed while it is pressed": [first, toast => { press(toast.firstChild, "mouse"); toast.remove(); }],
                "another toast is removed first": [first, async (toast, other) => {
                    other.remove();
                    await Promise.resolve();
                    toast.remove();
                }],
                "the toast is moved first": [first, async (toast, other) => {
                    host.insertBefore(toast, other);
                    await Promise.resolve();
                    toast.firstChild.focus();
                    toast.remove();
                }],
                "the button is disabled for a while": [first, async toast => {
                    // The browser takes focus from a disabled button a moment later.
                    const left = new Promise(resolve => toast.addEventListener("focusout", resolve, { once: true }));
                    toast.firstChild.disabled = true;
                    await Promise.race([left, settle(1000)]);
                    toast.remove();
                }],
                "two helper elements took focus": [first, remove, () => { helper(); helper(); }],
                "more helper elements than are noted took focus": [first, remove, () => {
                    for (let count = 0; count < 12; count++)
                        helper();
                }],
                "the user went back and forth between two controls": [first, toast => {
                    second.disabled = shadowFirst.disabled = true;
                    toast.remove();
                }, () => {
                    for (let count = 0; count < 6; count++) {
                        second.focus();
                        shadowFirst.focus();
                    }
                }],
                "the action of the toast used a helper element": [first, async toast => {
                    toast.firstChild.disabled = true;
                    helper();
                    await settle();
                    toast.remove();
                }],
                "a helper element and the toast are removed together": [first, toast => { helper(); toast.remove(); }],
                "a helper element and then a toast that is removed took focus": [first, (toast, other) => {
                    const element = document.body.lastChild;
                    element.focus();
                    element.remove();
                    other.firstChild.focus();
                    other.remove();
                }, () => document.body.append(document.createElement("textarea"))],
                "a helper element is removed later": [first, async toast => {
                    const element = addHelper(target);
                    await settle();
                    element.remove();
                    await settle();
                    toast.remove();
                }],
                "a helper element is removed after the toast": [first, async toast => {
                    const element = addHelper(target);
                    toast.remove();
                    await settle();
                    element.remove();
                }],
                "a helper element gives focus up and stays": [first, async toast => {
                    const element = addHelper(target);
                    toast.remove();
                    await settle();
                    element.blur();
                    await settle();
                    if (document.activeElement !== first)
                        wrong.push("focus did not return when the helper element gave it up");
                    element.remove();
                }],
                "a helper element moved focus on to another one": [first, async toast => {
                    const elements = [addHelper(target), addHelper(target)];
                    toast.remove();
                    await settle();
                    elements.forEach(element => element.remove());
                }],
                "a helper element is in a closed shadow root": [first, async toast => {
                    const element = addHelper(closedRoot);
                    await settle();
                    element.remove();
                    await settle();
                    toast.remove();
                }],
                "a helper element gives focus back to the toast": [first, toast => {
                    const element = addHelper(target);
                    toast.firstChild.focus();
                    element.remove();
                    toast.remove();
                }],
                "a script takes focus from the button": [first, async toast => {
                    toast.firstChild.blur();
                    await settle();
                    toast.remove();
                }],
                "a script moves focus on and the user types there": [document.body, async toast => {
                    second.focus();
                    await keyboard("press", "Shift");
                    second.blur();
                    await settle();
                    toast.remove();
                }],
                "a script moves focus on and the user presses there": [document.body, async toast => {
                    second.focus();
                    press(second, "mouse");
                    second.blur();
                    await settle();
                    toast.remove();
                }],
                "a script moves focus on and the user clicks there": [document.body, async toast => {
                    const element = addHelper();
                    await click(element);
                    toast.remove();
                    await settle();
                    element.remove();
                }],
                "a script moves focus on, the user types there and the control is removed": [document.body, async toast => {
                    const element = addHelper();
                    await keyboard("press", "Shift");
                    toast.remove();
                    await settle();
                    element.remove();
                }],
                "a script moves focus on twice and the user goes back": [document.body, async toast => {
                    second.focus();
                    text.focus();
                    press(second, "mouse");
                    second.focus();
                    toast.remove();
                    await click(second);
                    second.disabled = true;
                    second.blur();
                }],
                "a script moves focus on and the user clicks into a frame": [frame, async toast => {
                    second.focus();
                    toast.remove();
                    await settle();
                    await click(frame);
                }],
                "a script moves focus into a frame": [document.body, async toast => {
                    await focusInFrame(frame);
                    toast.remove();
                    window.focus();
                    frame.blur();
                    await settle();
                    host.append(document.createElement("i"));
                }],
                "the user left for a control that gives focus up at once": [document.body, async toast => {
                    press(second, "mouse");
                    second.focus();
                    second.blur();
                    await settle();
                    toast.remove();
                }],
                "the user left with the Tab key": [document.body, async toast => {
                    await keyboard("press", "Tab");
                    if (toast.contains(document.activeElement))
                        wrong.push("the Tab key did not leave the toast");
                    document.activeElement.blur();
                    await settle();
                    toast.remove();
                }],
                "the user pressed Tab after the button was disabled": [document.body, async toast => {
                    await disableButton(toast);
                    // As after the last control of the page, where focus goes on to the browser.
                    document.addEventListener("keydown", event => event.preventDefault(), { once: true });
                    await keyboard("press", "Tab");
                    toast.remove();
                }],
                "the user pressed another key after the button was disabled": [first, async toast => {
                    await disableButton(toast);
                    await keyboard("press", "Shift");
                    toast.remove();
                }],
                "the user clicked plain text before the toast got focus": [first, remove, () => click(plain)],
                "a control of the page is removed": [document.body, async () => {
                    const control = target.appendChild(document.createElement("button"));
                    press(control, "mouse");
                    control.focus();
                    control.remove();
                }],
                "the user left with a held Tab key": [document.body, async (toast, other) => {
                    other.firstChild.focus();
                    await keyboard("down", "Tab");
                    if (!toast.contains(document.activeElement))
                        wrong.push("the Tab key did not go to the next toast");
                    await keyboard("down", "Tab");
                    await keyboard("up", "Tab");
                    document.activeElement.blur();
                    await settle();
                    toast.remove();
                }],
                "the user clicked the text of the toast": [document.body, async toast => {
                    await click(toast.lastChild);
                    toast.remove();
                }],
                "the user clicked the text of the toast while its button is disabled": [document.body, async toast => {
                    await disableButton(toast);
                    await click(toast.lastChild);
                    toast.remove();
                }],
                "a frame in the toast was used": [first, async toast => {
                    const inner = toast.appendChild(document.createElement("iframe"));
                    await settle();
                    press(first, "mouse");
                    first.focus();
                    await focusInFrame(inner);
                    toast.remove();
                }],
                "the user clicked plain text after a frame in the toast": [document.body, async toast => {
                    const inner = toast.appendChild(document.createElement("iframe"));
                    await settle();
                    await focusInFrame(inner);
                    await click(plain);
                    toast.remove();
                }],
                "a click on the button opens a dialog": [first, async toast => {
                    let dialog;
                    toast.firstChild.addEventListener("click", () => {
                        // A download is started this way.
                        second.click();
                        toast.firstChild.disabled = true;
                        dialog = openDialog(true);
                    });
                    await click(toast.firstChild);
                    toast.remove();
                    await settle();
                    await click(dialog.lastChild);
                    dialog.close();
                }],
                "a key on the button opens a dialog": [first, async toast => {
                    let dialog;
                    toast.addEventListener("keydown", event => {
                        event.preventDefault();
                        if (event.key === "o") {
                            toast.firstChild.disabled = true;
                            dialog = openDialog(false);
                        }
                    });
                    await keyboard("press", "Tab");
                    await keyboard("press", "o");
                    toast.remove();
                    await settle();
                    dialog.close();
                }],
                "a dialog closes and the action opens another one": [first, async toast => {
                    (await actionOpens(toast, true)).close();
                    await settle();
                    const dialog = openDialog(true);
                    toast.remove();
                    await settle();
                    dialog.close();
                }],
                "a dialog opens another one and closes first": [first, async toast => {
                    const outer = await actionOpens(toast, true);
                    const inner = openDialog(true);
                    outer.close();
                    toast.remove();
                    await settle();
                    inner.close();
                }],
                "the user goes on in the dialog, also to its text": [first, async toast => {
                    const dialog = await actionOpens(toast, true);
                    toast.remove();
                    await click(dialog.lastChild);
                    await keyboard("press", "Tab");
                    await click(dialog.firstChild);
                    await keyboard("press", "Escape");
                    if (dialog.open)
                        wrong.push("Escape did not close the dialog");
                }],
                "the control in the dialog goes away": [first, async toast => {
                    const dialog = await actionOpens(toast, false);
                    toast.remove();
                    dialog.querySelector("button").focus();
                    dialog.querySelector("button").remove();
                    await settle();
                    if (document.activeElement === first)
                        wrong.push("focus left a dialog that is still open");
                    dialog.close();
                }],
                "a frame in the dialog has focus": [first, async toast => {
                    const dialog = await actionOpens(toast, false, area, "<iframe></iframe>");
                    await focusInFrame(dialog.firstChild);
                    toast.remove();
                    dialog.close();
                }],
                "the user leaves the dialog for a control": [document.body, async toast => {
                    const dialog = await actionOpens(toast, false);
                    press(second, "mouse");
                    second.focus();
                    toast.remove();
                    dialog.close();
                    await settle();
                    if (document.activeElement !== second)
                        wrong.push("a dialog the user left moved focus as it closed");
                    second.blur();
                }],
                "the user leaves the dialog for plain text": [document.body, async toast => {
                    const dialog = await actionOpens(toast, false);
                    toast.remove();
                    await click(plain);
                    dialog.close();
                }],
                "the user leaves a frame in the dialog for plain text": [document.body, async toast => {
                    const dialog = await actionOpens(toast, false, area, "<iframe></iframe>");
                    await focusInFrame(dialog.firstChild);
                    toast.remove();
                    await click(plain);
                    dialog.close();
                }],
                "the user comes back to the dialog": [second, async toast => {
                    const dialog = await actionOpens(toast, false);
                    toast.remove();
                    press(second, "mouse");
                    second.focus();
                    press(dialog.lastChild, "mouse");
                    dialog.lastChild.focus();
                    dialog.close();
                }],
                "a script goes back to the dialog": [second, async toast => {
                    const dialog = await actionOpens(toast, false);
                    toast.remove();
                    press(second, "mouse");
                    second.focus();
                    dialog.lastChild.focus();
                    dialog.close();
                }],
                "the user comes back to the dialog and the other control is gone": [first, async toast => {
                    const dialog = await actionOpens(toast, false);
                    toast.remove();
                    // More controls than are noted.
                    for (let count = 0; count < 12; count++)
                        dialog.appendChild(document.createElement("button")).focus();
                    press(second, "mouse");
                    second.focus();
                    press(dialog.lastChild, "mouse");
                    dialog.lastChild.focus();
                    second.disabled = true;
                    dialog.close();
                }],
                "a dialog is closed and opened again at once": [first, async toast => {
                    const dialog = await actionOpens(toast, false);
                    toast.remove();
                    dialog.close();
                    dialog.show();
                    await settle();
                    if (!dialog.contains(document.activeElement))
                        wrong.push("focus left a dialog that was opened again");
                    dialog.close();
                }],
                "a dialog is removed while it is open and added again later": [document.body, async toast => {
                    const dialog = await actionOpens(toast, false);
                    toast.remove();
                    dialog.remove();
                    await settle();
                    press(second, "mouse");
                    second.focus();
                    second.disabled = true;
                    area.append(dialog);
                    dialog.lastChild.focus();
                    dialog.close();
                }],
                "the outer element of a dialog in two shadow roots is removed": [first, async toast => {
                    const [outer] = await openInTwoRoots(toast);
                    outer.remove();
                }],
                "the inner element of a dialog in two shadow roots is removed": [first, async toast => {
                    const [outer, inner] = await openInTwoRoots(toast);
                    inner.remove();
                    await settle();
                    if (document.activeElement !== first)
                        wrong.push("focus was lost with an element in a shadow root");
                    outer.remove();
                }],
                "a dialog is moved into a shadow root and removed there": [first, async toast => {
                    const dialog = await actionOpens(toast, false);
                    toast.remove();
                    shadow.shadowRoot.append(dialog);
                    await settle();
                    dialog.remove();
                }],
                "the browser has freed the toast while its dialog is open": [first, async toast => {
                    const { WeakRef } = window;
                    let weak = false;
                    window.WeakRef = class {
                        constructor(element) {
                            this.element = element === toast ? undefined : element;
                            weak ||= element === toast;
                        }

                        deref() {
                            return this.element;
                        }
                    };
                    const dialog = await actionOpens(toast, false);
                    window.WeakRef = WeakRef;
                    if (!weak)
                        wrong.push("the toast is kept in memory");
                    toast.remove();
                    await settle();
                    dialog.close();
                }],
                "a dialog in the dialog closes first": [first, async toast => {
                    const outer = await actionOpens(toast, true);
                    const inner = openDialog(true, outer);
                    toast.remove();
                    await settle();
                    inner.close();
                    await settle();
                    if (!outer.contains(document.activeElement))
                        wrong.push("focus left the outer dialog as the inner one closed");
                    outer.close();
                }],
                "a script replaced the functions of the page": [first, async toast => {
                    const dialog = await actionOpens(toast, false);
                    const functions = window.quasarUi;
                    window.quasarUi = {};
                    toast.remove();
                    dialog.close();
                    await settle();
                    window.quasarUi = functions;
                }],
                "a dialog is shown as a popover": [first, async toast => {
                    toast.firstChild.disabled = true;
                    const dialog = document.createElement("dialog");
                    dialog.popover = "manual";
                    dialog.innerHTML = "<button>One</button>";
                    area.append(dialog);
                    dialog.showPopover();
                    dialog.firstChild.focus();
                    toast.remove();
                    await settle();
                    if (document.activeElement !== dialog.firstChild)
                        wrong.push("focus left a dialog that is shown as a popover");
                    dialog.firstChild.blur();
                    await settle();
                    if (document.activeElement !== document.body)
                        wrong.push("focus returned while the popover is open");
                    dialog.hidePopover();
                    dialog.remove();
                }],
                "the dialog closes while focus is in another toast": [first, async (toast, other) => {
                    const dialog = await actionOpens(toast, false);
                    dialog.lastChild.focus();
                    press(other.firstChild, "mouse");
                    other.firstChild.focus();
                    toast.remove();
                    dialog.remove();
                    await settle();
                    other.remove();
                }],
                "a dialog in a shadow root is opened again later by the user": [document.body, async toast => {
                    const dialog = await actionOpens(toast, false, shadow.shadowRoot);
                    toast.remove();
                    await settle();
                    dialog.close();
                    // A script goes on elsewhere before the browser tells that the dialog has closed.
                    second.focus();
                    await settle();
                    press(second, "mouse");
                    second.disabled = true;
                    dialog.show();
                    await settle();
                    dialog.close();
                }],
                "a dialog is opened again later by the user": [document.body, async toast => {
                    const dialog = await actionOpens(toast, false);
                    press(second, "mouse");
                    second.focus();
                    toast.remove();
                    dialog.close();
                    await settle();
                    press(second, "mouse");
                    second.disabled = true;
                    dialog.show();
                    await settle();
                    dialog.close();
                }],
                "the control was moved and is removed while the toast holds focus": [target, async toast => {
                    target.append(first);
                    await settle();
                    first.remove();
                    toast.remove();
                }],
                "the control was moved and is removed while a dialog is open": [target, async toast => {
                    const dialog = await actionOpens(toast, true);
                    target.append(first);
                    await settle();
                    first.remove();
                    toast.remove();
                    dialog.close();
                }],
                "the control was moved before the toast took focus": [target, toast => { first.remove(); toast.remove(); },
                    () => target.append(first)],
                "the controls used last are gone": [first, remove, () => {
                    const buttons = Array.from({ length: 4 }, () => area.appendChild(document.createElement("button")));
                    buttons.forEach(button => button.focus());
                    buttons.forEach(button => button.remove());
                }],
                "the control was removed before the toast": [row, remove, () => first.remove()],
                "the control was moved": [target, toast => { first.disabled = true; toast.remove(); }, () => target.append(first)],
                "the control was moved, used again and removed": [target, remove, () => {
                    target.append(first);
                    first.focus();
                    first.remove();
                }],
                "a form field is named like a DOM member": [row, toast => {
                    row.querySelector("form button").disabled = true;
                    toast.remove();
                }, async toast => {
                    row.insertAdjacentHTML("beforeend", '<form><input name="parentElement"><input name="closest">'
                        + '<input name="getRootNode"><input name="localName"><input><button type="button">In form</button></form>');
                    // The tooltip code reads matches of an added element, so the field gets that name afterwards.
                    await settle();
                    row.querySelector("form input:not([name])").name = "matches";
                    row.querySelector("form button").focus();
                    press(toast.firstChild, "touch");
                }],
                "the toast is a form with such fields": [first, async () => {
                    host.insertAdjacentHTML("beforeend", '<form class="quasar-toast"><input name="isConnected"><input name="contains">'
                        + '<button type="button">Close</button></form>');
                    first.focus();
                    host.lastChild.lastChild.focus();
                    host.lastChild.remove();
                }],
                "the user left a toast that is a form with such fields": [second, async () => {
                    host.insertAdjacentHTML("beforeend", '<form class="quasar-toast"><input name="isConnected"><input name="contains">'
                        + '<button type="button">Close</button></form>');
                    const [formToast, close] = [host.lastChild, host.lastChild.lastChild];
                    first.focus();
                    close.focus();
                    press(close, "mouse");
                    close.blur();
                    await settle();
                    formToast.remove();
                    await settle();
                    if (document.activeElement !== document.body)
                        wrong.push("a form toast the user left pulled focus back");
                    second.focus();
                }],
                "a form that takes focus has a field named focus": [form, toast => {
                    form.lastChild.disabled = true;
                    toast.remove();
                }, toast => {
                    form.lastChild.focus();
                    press(toast.firstChild, "touch");
                }],
                "a form is named host": [first, remove, () =>
                    row.insertAdjacentHTML("beforeend", '<form name="host" aria-hidden="true"></form>')],
                "forms are named body and activeElement": [first, async toast => {
                    toast.remove();
                    await settle();
                    if (!first.matches(":focus"))
                        wrong.push("focus did not return while forms are named body and activeElement");
                    row.querySelectorAll("form").forEach(form => form.remove());
                }, () => row.insertAdjacentHTML("beforeend", '<form name="body"></form><form name="activeElement"></form>')],
                "forms are named so, focus was in a frame and the toast is pressed": [otherFrame, async toast => {
                    press(toast.firstChild, "mouse");
                    toast.firstChild.dispatchEvent(new FocusEvent("focusout", { bubbles: true }));
                    await settle();
                    toast.remove();
                    await settle();
                    row.querySelectorAll("form").forEach(form => form.remove());
                }, async toast => {
                    await focusInFrame(frame);
                    await focusInFrame(otherFrame);
                    row.insertAdjacentHTML("beforeend", '<form name="body"></form><form name="activeElement"></form>');
                    press(toast.firstChild, "mouse");
                }],
                "a form with a field named isConnected was used and removed": [row, remove, () => {
                    row.insertAdjacentHTML("beforeend", '<form tabindex="-1"><input name="isConnected"></form>');
                    const usedForm = row.lastChild;
                    usedForm.focus();
                    usedForm.remove();
                }],
                "a link was used and removed": [row, remove, () => {
                    const link = document.createElement("a");
                    link.href = "https://example.invalid/page";
                    row.append(link);
                    link.focus();
                    link.remove();
                }],
                "the control is removed": [row, toast => { first.remove(); toast.remove(); }],
                "the control is hidden": [row, toast => { first.hidden = true; toast.remove(); }],
                "the control is disabled and no ancestor takes focus": [second, toast => {
                    first.disabled = true;
                    row.removeAttribute("tabindex");
                    toast.remove();
                }],
                "the control is in a hidden subtree": [second, toast => {
                    row.setAttribute("aria-hidden", "true");
                    toast.remove();
                }],
                "the control is inert": [second, toast => { row.inert = true; toast.remove(); }],
                "nothing can take focus": [document.body, async toast => {
                    document.body.inert = true;
                    await settle();
                    toast.remove();
                    await settle();
                    // It is not tried again later.
                    document.body.inert = false;
                    await settle();
                    host.append(document.createElement("i"));
                }],
                "the focus method of the control fails": [row, async toast => {
                    const report = window.reportError;
                    const reported = [];
                    window.reportError = error => reported.push(error.message);
                    Object.defineProperty(first, "focus", { configurable: true, get() { throw new Error("no focus"); } });
                    toast.remove();
                    await settle();
                    delete first.focus;
                    window.reportError = report;
                    if (reported.join() !== "no focus")
                        wrong.push("a failing focus method was reported as " + reported);
                }],
                "a browser has no reportError": [row, async toast => {
                    const report = window.reportError;
                    window.reportError = undefined;
                    Object.defineProperty(first, "focus", { configurable: true, get() { throw new Error("no focus"); } });
                    toast.remove();
                    await settle();
                    delete first.focus;
                    window.reportError = report;
                }],
                "Enter is held down": [first, toast => holdKey(toast, "Enter", "Enter", 2)],
                "Space is held down": [first, toast => holdKey(toast, "Space", " ", 1)],
                "another key is held down": [text, async toast => {
                    await keyboard("down", "x");
                    toast.remove();
                    await settle();
                    await keyboard("down", "x");
                    await keyboard("down", "x");
                    await keyboard("up", "x");
                    if (text.value !== "xx")
                        wrong.push("a held letter key typed " + text.value);
                    text.value = "";
                }, () => text.focus()],
                "a handler removes the toast as Enter goes down": [() => row.querySelector("form input"), async toast => {
                    let submits = 0;
                    row.querySelector("form").addEventListener("submit", event => { event.preventDefault(); submits++; });
                    toast.addEventListener("keydown", () => toast.remove());
                    await keyboard("down", "Enter");
                    await keyboard("press", "x");
                    await keyboard("up", "Enter");
                    if (submits !== 0 || row.querySelector("form input").value !== "x")
                        wrong.push("the key that removed the toast: " + submits + " submits, typed " + row.querySelector("form input").value);
                    await keyboard("press", "Enter");
                    if (submits !== 1)
                        wrong.push("Enter after that: " + submits + " submits");
                }, () => {
                    row.insertAdjacentHTML("beforeend", "<form><input></form>");
                    row.querySelector("form input").focus();
                }],
                "the window loses focus while the toast holds it": [first, async toast => {
                    // The browser sends focusout then as well, and the button stays the active element.
                    toast.firstChild.dispatchEvent(new FocusEvent("focusout", { bubbles: true }));
                    await settle();
                    toast.remove();
                }],
                "focus already moved on": [second, toast => { second.focus(); toast.remove(); }],
                "an ancestor hands focus on": [text, toast => {
                    first.remove();
                    row.addEventListener("focus", () => text.focus(), { once: true });
                    toast.remove();
                }],
                "the control was scrolled away": [scroller.firstChild, async toast => {
                    // WebKit scrolls to a newly focused element a moment later, and then to whatever has focus by that time.
                    await settle();
                    scroller.scrollTop = 300;
                    toast.remove();
                    await settle();
                    if (scroller.scrollTop !== 300)
                        wrong.push("returning focus scrolled to " + scroller.scrollTop);
                }, () => scroller.firstChild.focus()],
                "a table that was drawn again and scrolled away": [cell, async toast => {
                    tableRow.innerHTML = '<td tabindex="-1">Before</td>';
                    tableRow.append(cell);
                    await settle();
                    scroller.scrollTop = 300;
                    toast.remove();
                    await settle();
                    if (scroller.scrollTop !== 300)
                        wrong.push("returning focus to a table scrolled to " + scroller.scrollTop);
                }, useTable],
                "a cell before the active one holds another table": [cell, toast => {
                    tableRow.innerHTML = '<td tabindex="-1"><div data-quasar-cellnav tabindex="0"><table><tbody><tr>'
                        + '<td tabindex="0" data-quasar-cell-active>Inner</td></tr></tbody></table></div></td>';
                    tableRow.append(cell);
                    toast.remove();
                }, useTable],
                "a table without an active cell holds another table": [table, toast => {
                    tableRow.innerHTML = '<td tabindex="-1"><div data-quasar-cellnav tabindex="0"><table><tbody><tr>'
                        + '<td tabindex="0" data-quasar-cell-active>Inner</td></tr></tbody></table></div></td>';
                    toast.remove();
                }, useTable],
                "the active cell of a table is hidden": [table, toast => {
                    tableRow.innerHTML = '<td tabindex="0" data-quasar-cell-active hidden>Cell</td>';
                    toast.remove();
                }, useTable],
                "the active cell of a table is in a hidden subtree": [scroller, toast => {
                    tableRow.innerHTML = '<td tabindex="0" data-quasar-cell-active aria-hidden="true">Cell</td>';
                    toast.remove();
                }, useTable],
                "the active cell of a table is editable and the toast was touched": [scroller, toast => {
                    tableRow.innerHTML = '<td tabindex="0" data-quasar-cell-active contenteditable="true">Cell</td>';
                    toast.remove();
                }, toast => { useTable(); press(toast.firstChild, "touch"); }],
                "a toast in a shadow root held focus before": [first, remove, () => {
                    const inner = document.createElement("div");
                    inner.className = "quasar-toast";
                    inner.innerHTML = "<button>Inner</button>";
                    shadow.shadowRoot.append(inner);
                    inner.firstChild.focus();
                }],
                "the control is in a shadow root": [shadowSecond, remove, () => { shadowFirst.focus(); shadowSecond.focus(); }],
                "the control in a shadow root is disabled": [shadow, toast => {
                    shadowFirst.disabled = true;
                    toast.remove();
                }, () => { shadow.tabIndex = -1; shadowFirst.focus(); }],
                "the shadow root is in a hidden subtree": [first, toast => {
                    shadow.setAttribute("aria-hidden", "true");
                    toast.remove();
                }, () => shadowFirst.focus()],
                "focus was in a frame": [frame, remove, () => focusInFrame(frame)],
                "focus moved between frames": [otherFrame, remove, async toast => {
                    await focusInFrame(frame);
                    await focusInFrame(otherFrame);
                    press(toast.firstChild, "mouse");
                }],
                "focus moved between frames by script": [frame, remove, async () => {
                    await focusInFrame(frame);
                    await focusInFrame(otherFrame);
                }],
                "focus was in a frame in a shadow root": [shadowFrame, remove, () => focusInFrame(shadowFrame)],
                "focus moves into a frame as the toast is removed": [frame, toast => {
                    frame.contentWindow.focus();
                    frame.contentDocument.querySelector("button").focus();
                    toast.remove();
                }, async () => { await focusInFrame(frame); window.focus(); first.focus(); }],
                "a text field was used and the toast was touched": [row, remove,
                    toast => { text.focus(); press(toast.firstChild, "touch"); }],
                "a text field was used and the toast was pressed with a pen": [row, remove,
                    toast => { text.focus(); press(toast.firstChild, "pen"); }],
                "a frame was used and the toast was touched": [first, remove, async toast => {
                    await focusInFrame(frame);
                    press(toast.firstChild, "touch");
                }],
                "a text field in a delegating host was used and the toast was touched": [first, remove,
                    toast => { delegate.focus(); press(toast.firstChild, "touch"); }],
                "a text field in a closed delegating host was used and the toast was touched": [first, remove,
                    toast => { closed.focus(); press(toast.firstChild, "touch"); }],
                "a text field in a closed shadow root of a div was used and the toast was touched": [first, remove,
                    toast => { closedDiv.focus(); press(toast.firstChild, "touch"); }],
                "an ancestor of the text field has a focus method and the toast was touched": [second, async toast => {
                    toast.remove();
                    await settle();
                    area.lastChild.remove();
                }, toast => {
                    const around = area.appendChild(document.createElement("div"));
                    around.focus = () => second.focus();
                    addHelper(around);
                    press(toast.firstChild, "touch");
                }],
                "a text field was used and a mouse press followed the touch": [text, remove, toast => {
                    text.focus();
                    press(toast.firstChild, "touch");
                    press(toast.firstChild, "mouse");
                }],
                "a text field was used and a key followed the touch": [text, remove, async toast => {
                    text.focus();
                    press(toast.firstChild, "touch");
                    await keyboard("press", "Shift");
                }],
            };
            for (const modal of [true, false]) {
                const kind = modal ? "a dialog" : "a modeless dialog";
                Object.assign(cases, {
                    [kind + " closes before the toast is removed"]: [first, async toast => {
                        const dialog = await actionOpens(toast, modal);
                        dialog.lastChild.focus();
                        dialog.close();
                        await settle();
                        if (document.activeElement === first)
                            wrong.push("focus did not wait for the toast as " + kind + " closed");
                        toast.remove();
                    }],
                    [kind + " closes after the toast is removed"]: [first, async toast => {
                        const dialog = await actionOpens(toast, modal);
                        toast.remove();
                        await settle();
                        if (!dialog.contains(document.activeElement))
                            wrong.push("focus left " + kind + " as the toast was removed");
                        dialog.close();
                    }],
                    [kind + " is removed while it is open"]: [first, async toast => {
                        const dialog = await actionOpens(toast, modal);
                        toast.remove();
                        await settle();
                        dialog.remove();
                    }],
                    [kind + " in a shadow root is removed while it is open"]: [first, async toast => {
                        const dialog = await actionOpens(toast, modal, shadow.shadowRoot);
                        toast.remove();
                        await settle();
                        dialog.remove();
                    }],
                    [kind + " is in a shadow root"]: [first, async toast => {
                        const dialog = await actionOpens(toast, modal, shadow.shadowRoot);
                        dialog.close();
                        await settle();
                        toast.remove();
                    }],
                });
            }
            const focused = () => {
                let element = document.activeElement;
                while (element?.shadowRoot?.activeElement)
                    element = element.shadowRoot.activeElement;
                return element;
            };
            for (const [name, [expected, act, prepare]] of Object.entries(cases)) {
                const other = addToast();
                const toast = addToast();
                press(second, "mouse");
                window.focus();
                second.focus();
                first.focus();
                await prepare?.(toast);
                window.focus();
                toast.firstChild.focus();
                await act(toast, other);
                await settle();
                // WebKit keeps the button of a closed dialog as the active element until it draws the page again.
                for (let tries = 0; focused()?.closest("dialog:not([open])") && tries < 40; tries++)
                    await settle();
                if (focused() !== (typeof expected === "function" ? expected() : expected))
                    wrong.push(name + ": " + focused()?.outerHTML.slice(0, 80));
                document.body.inert = false;
                host.replaceChildren();
                [area, shadow.shadowRoot].forEach(home => home.querySelectorAll("dialog").forEach(dialog => dialog.remove()));
                row.prepend(first);
                row.tabIndex = -1;
                first.hidden = first.disabled = second.disabled = shadowFirst.disabled = row.inert = false;
                row.removeAttribute("aria-hidden");
                shadow.removeAttribute("aria-hidden");
                shadow.removeAttribute("tabindex");
                shadow.shadowRoot.querySelector(".quasar-toast")?.remove();
                row.querySelectorAll("form").forEach(form => form.remove());
            }
            document.removeEventListener("keydown", countRepeats, true);
            area.remove();
            return wrong;
        });
        assert.deepEqual(markupCases, []);

        // A form field hides the member of its form that has the same name, such as closest, id or parentElement. A page can
        // use a form as a menu or a popover, or put one inside a control, so here forms have a field for every such name.
        const fieldNames = await page.evaluate(async () => {
            const names = new Set();
            for (let type = HTMLFormElement.prototype; type; type = Object.getPrototypeOf(type))
                Object.getOwnPropertyNames(type).forEach(name => names.add(name));
            const makeForm = (attributes, html, ...children) => {
                const form = document.createElement("form");
                Object.entries(attributes).forEach(([name, value]) => form.setAttribute(name, value));
                form.innerHTML = html;
                form.append(...children, ...Array.from(names, name => {
                    const field = document.createElement("fieldset");
                    field.name = name;
                    // Not shown, so the pointer of the browser cannot rest on a field and make it the target of an event.
                    field.hidden = true;
                    // A script that takes the field for the parent of the form would climb without end and hang the page.
                    field.closest = field.matches = () => { throw new Error("The script used the field " + name); };
                    return field;
                }));
                return form;
            };
            const settle = () => new Promise(resolve => setTimeout(resolve, 60));
            const isOpen = panel => Element.prototype.matches.call(panel, ":popover-open");
            const focused = () => document.activeElement.textContent;
            const send = (target, event) => EventTarget.prototype.dispatchEvent.call(target, event);
            const items = "<button type='button' role='menuitem'>One</button><button type='button' role='menuitem'>Two</button>";

            const area = document.body.appendChild(document.createElement("div"));
            area.innerHTML = "<button>Outside</button>"
                + "<button popovertarget='names-menu' data-quasar-popover-trigger>Menu</button>"
                + "<button popovertarget='names-popover' data-quasar-popover-trigger>Popover</button>"
                + "<div data-quasar-context='names-context'></div>"
                + "<span class='quasar-tip'><span class='quasar-tip-text' id='names-form-tip'>More about the form</span></span>"
                + "<details class='quasar-disclosure'><summary class='quasar-disclosure-summary'></summary></details>";
            const [outside, menuTrigger, popoverTrigger] = area.children;
            const submenu = makeForm({ popover: "", "data-quasar-menu": "" }, "<button type='button' role='menuitem'>Inner</button>");
            const menu = makeForm({ id: "names-menu", popover: "", "data-quasar-menu": "" }, items, submenu);
            const popover = makeForm({ id: "names-popover", popover: "", "data-quasar-popover": "" }, "<button type='button'>In popover</button>");
            const itemForm = makeForm({ role: "menuitem", tabindex: "-1" }, "Item");
            const context = makeForm({ id: "names-context", popover: "", "data-quasar-menu": "" }, "", itemForm);
            const opener = makeForm({ tabindex: "0" }, "");
            const summaryForm = makeForm({}, "<span>Text</span>");
            const tipForm = makeForm({}, "<span class='quasar-tip'><button type='button' id='names-tipped'>Tipped</button>"
                + "<span class='quasar-tip-text' id='names-tip'>More about it</span></span>");
            const tippedForm = makeForm({ tabindex: "0" }, "");
            const formAsTip = makeForm({ class: "quasar-tip" }, "<button type='button' id='names-in-tip'>Tipped</button>"
                + "<span class='quasar-tip-text' id='names-own-tip'>More about it</span>");
            const formAsGrid = makeForm({ "data-quasar-cellnav": "", tabindex: "0" },
                "<table><tbody><tr><td tabindex='-1'>A1</td><td tabindex='-1'>A2</td></tr></tbody></table>");
            area.append(menu, popover, context, tipForm, formAsTip, formAsGrid);
            area.querySelector("[data-quasar-context]").append(opener);
            area.querySelector("summary").append(summaryForm);
            area.querySelector(".quasar-tip").prepend(tippedForm);

            const result = {};
            menuTrigger.focus();
            menuTrigger.click();
            await settle();
            result.menuOpens = [isOpen(menu), focused(), menuTrigger.getAttribute("aria-expanded")];
            send(document.activeElement, new KeyboardEvent("keydown", { key: "ArrowDown", bubbles: true }));
            result.arrowDown = focused();
            HTMLElement.prototype.showPopover.call(submenu);
            await settle();
            document.activeElement.click();
            await settle();
            result.itemChosen = [isOpen(submenu), isOpen(menu), focused()];
            for (const [name, trigger, panel] of [["focusLeavesMenu", menuTrigger, menu], ["focusLeavesPopover", popoverTrigger, popover]]) {
                trigger.click();
                await settle();
                const opened = [isOpen(panel), focused()];
                outside.focus();
                await settle();
                result[name] = [...opened, isOpen(panel), focused()];
            }

            send(opener, new MouseEvent("contextmenu", { bubbles: true, cancelable: true }));
            await settle();
            result.contextMenu = [isOpen(context), document.activeElement === itemForm];
            HTMLElement.prototype.hidePopover.call(context);
            await settle();
            result.contextMenu.push(document.activeElement === opener);

            result.toggles = 0;
            area.addEventListener("quasardisclosuretoggle", () => { result.toggles++; });
            area.querySelector("summary span").click();
            send(summaryForm, new MouseEvent("click", { bubbles: true, cancelable: true }));
            HTMLElement.prototype.focus.call(formAsGrid);
            result.cells = ["ArrowDown", "ArrowRight"].map(key => {
                send(document.activeElement, new KeyboardEvent("keydown", { key, bubbles: true }));
                return focused();
            });
            result.descriptions = [area.querySelector("#names-tipped"), tippedForm, area.querySelector("#names-in-tip")]
                .map(control => Element.prototype.getAttribute.call(control, "aria-describedby"));
            const dialog = area.appendChild(document.createElement("dialog"));
            const description = makeForm({ "data-quasar-dialog-description": "" }, "Description");
            dialog.append(description);
            window.quasarUi.dialogs.show(dialog, { modal: false }, { invokeMethodAsync: () => Promise.resolve() });
            result.dialog = [dialog.open, document.getElementById(dialog.getAttribute("aria-describedby")) === description];
            window.quasarUi.dialogs.close(dialog);
            await settle();
            area.remove();
            return result;
        });
        assert.deepEqual(fieldNames, {
            menuOpens: [true, "One", "true"],
            arrowDown: "Two",
            itemChosen: [false, false, "Menu"],
            focusLeavesMenu: [true, "One", false, "Outside"],
            focusLeavesPopover: [true, "In popover", false, "Outside"],
            contextMenu: [true, true, true],
            toggles: 2,
            cells: ["A1", "A2"],
            descriptions: ["names-tip", "names-form-tip", "names-own-tip"],
            dialog: [true, true],
        }, "A field must not hide a member of its form from the script");

        // A form, image, frame, embed or object hides the member of the document that has its name, such as getElementById. The
        // script has to load and work on a page that has an element for every such name.
        const scriptSrc = await page.locator('script[src*="quasar-ui"]').first().getAttribute("src");
        const documentPage = await page.context().newPage();
        try {
            const documentErrors = [];
            documentPage.on("pageerror", error => documentErrors.push(error.message));
            const [script, members] = await page.evaluate(async src => {
                const names = new Set();
                for (let type = HTMLDocument.prototype; type; type = Object.getPrototypeOf(type))
                    Object.getOwnPropertyNames(type).forEach(name => names.add(name));
                return [await (await fetch(src)).text(), [...names]];
            }, scriptSrc);
            const tags = ["form", "img", "iframe", "embed", "object"];
            const elements = members.map((name, index) => {
                const tag = tags[index % tags.length];
                return "<" + tag + " name='" + name + "' hidden></" + tag + ">";
            }).join("");
            await documentPage.route("https://panel.invalid/document-names", route => route.fulfill({
                contentType: "text/html",
                body: "<!doctype html><body>" + elements
                    + "<button id='outside'>Outside</button>"
                    + "<button id='trigger' popovertarget='menu' data-quasar-popover-trigger>Menu</button>"
                    + "<div id='menu' popover data-quasar-menu><button role='menuitem'>One</button><button role='menuitem'>Two</button></div>"
                    + "<span class='quasar-tip'><button id='tipped'>Tipped</button><span class='quasar-tip-text' id='tip'>More</span></span>"
                    + "<script>" + script + "</script></body>",
            }));
            await documentPage.goto("https://panel.invalid/document-names");
            const documentNames = await documentPage.evaluate(async () => {
                const byId = id => Document.prototype.getElementById.call(document, id);
                const activeElement = Object.getOwnPropertyDescriptor(Document.prototype, "activeElement").get;
                const focused = () => activeElement.call(document).textContent;
                const settle = () => new Promise(resolve => setTimeout(resolve, 60));
                const result = { hidden: typeof document.getElementById !== "function" && typeof document.addEventListener !== "function" };
                byId("trigger").focus();
                byId("trigger").click();
                await settle();
                result.menuOpens = [byId("menu").matches(":popover-open"), focused(), byId("trigger").getAttribute("aria-expanded")];
                activeElement.call(document).dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowDown", bubbles: true }));
                result.arrowDown = focused();
                byId("outside").focus();
                await settle();
                result.focusLeavesMenu = [byId("menu").matches(":popover-open"), focused()];
                window.quasarUi.focus("tipped");
                result.focusById = focused();
                result.description = byId("tipped").getAttribute("aria-describedby");
                return result;
            });
            assert.deepEqual(documentNames, {
                hidden: true,
                menuOpens: [true, "One", "true"],
                arrowDown: "Two",
                focusLeavesMenu: [false, "Outside"],
                focusById: "Tipped",
                description: "tip",
            }, "A named element must not hide a member of the document from the script");
            assert.deepEqual(documentErrors, []);
        } finally {
            await documentPage.close();
        }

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
