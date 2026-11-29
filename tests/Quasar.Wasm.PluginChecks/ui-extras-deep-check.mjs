// More browser checks for the later native controls: popups inside a native dialog, nested dialogs, moving and
// resizing table columns, a long press on a touch screen, and the controls without the kit script.
import assert from "node:assert/strict";

export async function checkUiExtrasDeep(page, prefix) {
    const url = "https://panel.invalid" + prefix + "?ui=extras";
    const engine = page.context().browser().browserType().name();
    const isShown = locator => locator.evaluate(element => {
        const box = element.getBoundingClientRect();
        const hit = document.elementFromPoint(box.x + box.width / 2, box.y + box.height / 2);
        return hit !== null && element.contains(hit);
    }, undefined, { timeout: 500 });
    const waitShown = async (locator, message) => {
        for (let attempt = 0; attempt < 60 && !(await isShown(locator).catch(() => false)); attempt++)
            await page.waitForTimeout(50);
        assert.equal(await isShown(locator), true, message);
    };
    const open = async () => {
        await page.goto(url);
        await page.getByRole("heading", { name: "Native UI extras (test plugin)" }).waitFor({ timeout: 15000 });
    };

    // Popups inside a native modal dialog, and a dialog opened from a dialog.
    console.log("  extras deep: dialog (" + engine + ")");
    await open();
    await page.getByRole("button", { name: "Open full dialog" }).click();
    const full = page.locator("dialog.quasar-dialog", { hasText: "Full dialog" });
    await full.waitFor({ state: "visible", timeout: 5000 });
    await waitShown(full.locator(".quasar-dialog-corner-close"), "The dialog close button must be shown");

    const menuTrigger = full.getByRole("button", { name: "Dialog menu", exact: true });
    await menuTrigger.click();
    const menu = page.getByRole("menu", { name: "Dialog menu", exact: true });
    await waitShown(menu, "A menu must open above its native dialog");
    const triggerBox = await menuTrigger.boundingBox();
    assert.ok((await menu.boundingBox()).x >= triggerBox.x + triggerBox.width - 4, "An end-placed menu must open after its trigger");
    await page.getByRole("menuitem", { name: "Dialog more" }).focus();
    await page.keyboard.press("ArrowRight");
    const deep = page.getByRole("menuitem", { name: "Dialog deep" });
    await waitShown(deep, "A submenu must open above its native dialog");
    await deep.click();
    await page.waitForFunction(() => document.querySelector("[data-testid=extras-dialog-state]")?.textContent.includes("dialog-item=deep"), null, { timeout: 5000 });

    await full.getByRole("button", { name: "Dialog tip button" }).hover();
    await waitShown(page.getByRole("tooltip").filter({ hasText: "Dialog tip" }), "A tooltip must show above its native dialog");
    await page.mouse.move(0, 0);

    const fruit = full.getByRole("combobox", { name: "Dialog fruit" });
    await fruit.fill("ban");
    const option = page.getByRole("listbox", { name: "Dialog fruit" }).getByRole("option", { name: "Banana" });
    await waitShown(option, "A combobox list must show above its native dialog");
    await option.click();
    assert.equal(await fruit.inputValue(), "Banana");

    await full.locator(".quasar-calendar-day", { hasText: /^20$/ }).click();
    assert.equal((await full.locator(".quasar-calendar-day.is-selected").textContent()).trim(), "20");

    await full.getByRole("button", { name: "Open nested" }).click();
    // By its accessible name, the title it was opened with. The host draws every dialog as a sibling of the
    // others, not inside the dialog that opened it, so this finds the nested dialog and nothing else.
    const nested = page.getByRole("dialog", { name: "Nested dialog", exact: true });
    await nested.waitFor({ state: "visible", timeout: 5000 });
    assert.equal(await page.locator("dialog.quasar-dialog[open]").count(), 2, "Two dialogs must be open at once");
    await page.keyboard.press("Escape");
    await nested.waitFor({ state: "hidden", timeout: 5000 });
    assert.equal(await page.locator("dialog.quasar-dialog[open]").count(), 1, "Escape must close only the top dialog");
    await full.locator(".quasar-dialog-corner-close").click();
    await full.waitFor({ state: "hidden", timeout: 5000 });

    // Moving and resizing columns of a table whose columns own their cells.
    console.log("  extras deep: columns (" + engine + ")");
    await open();
    const owned = page.locator(".owned-table");
    const headings = async () => (await owned.locator("thead th").allTextContents()).map(text => text.trim()).filter(Boolean);
    assert.deepEqual(await headings(), ["Server", "Load", "Health"]);

    await owned.getByRole("button", { name: "Columns" }).click();
    await owned.getByRole("button", { name: "Move Load later" }).click();
    await page.waitForFunction(() => [...document.querySelectorAll(".owned-table thead th")].map(cell => cell.textContent.trim()).filter(Boolean).join() === "Server,Health,Load", null, { timeout: 5000 });
    const firstRow = (await owned.locator("tbody tr").first().locator("td").allTextContents()).map(text => text.trim());
    assert.equal(firstRow.length, 3);
    assert.ok(/^\d+$/.test(firstRow[2]), "The Load cell must have moved with its heading: " + firstRow.join("|"));

    await page.keyboard.press("Escape");
    await owned.locator("thead th", { hasText: "Load" }).focus();
    await page.keyboard.press("Alt+ArrowLeft");
    await page.waitForFunction(() => [...document.querySelectorAll(".owned-table thead th")].map(cell => cell.textContent.trim()).filter(Boolean).join() === "Server,Load,Health", null, { timeout: 5000 });
    assert.equal(await page.evaluate(() => document.activeElement?.textContent.trim()), "Load", "Focus must stay on the moved heading");

    const loadHeading = owned.locator("thead th", { hasText: "Load" });
    const before = (await loadHeading.boundingBox()).width;
    const handle = loadHeading.locator(".quasar-table-resize");
    const handleBox = await handle.boundingBox();
    await page.mouse.move(handleBox.x + handleBox.width / 2, handleBox.y + handleBox.height / 2);
    await page.mouse.down();
    await page.mouse.move(handleBox.x + handleBox.width / 2 + 60, handleBox.y + handleBox.height / 2, { steps: 5 });
    await page.mouse.up();
    const dragged = (await loadHeading.boundingBox()).width;
    assert.ok(dragged > before + 30, `Dragging the edge must widen the column (${before} -> ${dragged})`);
    await handle.focus();
    await page.keyboard.press("ArrowRight");
    assert.ok((await loadHeading.boundingBox()).width >= dragged + 8, "The arrow key must widen the column");

    // A column under a group heading must resize too: a fixed table layout reads its widths from the first row, which here
    // holds the group heading.
    console.log("  extras deep: grouped column resize (" + engine + ")");
    await open();
    const grouped = page.locator(".grouped-table");
    await grouped.locator("thead tr.quasar-table-groups").waitFor({ timeout: 10000 });
    // The Server column is dragged, not the last one: its edge is 60 px from the right of the 1280 px window, and a mouse moved
    // outside the window is reported by Firefox at x = 0.
    const groupedLoad = grouped.locator("thead tr:not(.quasar-table-groups) th", { hasText: "Server" });
    const groupedHealth = grouped.locator("thead tr:not(.quasar-table-groups) th", { hasText: "Health" });
    await groupedLoad.scrollIntoViewIfNeeded();
    const loadBefore = (await groupedLoad.boundingBox()).width;
    const groupedHandle = groupedLoad.locator(".quasar-table-resize");
    // The card is below the fold of the page: the mouse works in view coordinates, so the heading is scrolled into view first.
    await groupedHandle.scrollIntoViewIfNeeded();
    const groupedBox = await groupedHandle.boundingBox();
    await page.mouse.move(groupedBox.x + groupedBox.width / 2, groupedBox.y + groupedBox.height / 2);
    await page.mouse.down();
    await page.mouse.move(groupedBox.x + groupedBox.width / 2 + 60, groupedBox.y + groupedBox.height / 2, { steps: 5 });
    await page.mouse.up();
    const loadDragged = (await groupedLoad.boundingBox()).width;
    assert.ok(loadDragged > loadBefore + 30, `Dragging a column under a group heading must widen it (${loadBefore} -> ${loadDragged})`);
    await groupedHandle.focus();
    await page.keyboard.press("ArrowRight");
    assert.ok((await groupedLoad.boundingBox()).width >= loadDragged + 8, "The arrow key must widen a column under a group heading");
    // A narrower column stays narrower, and the column next to it is not changed by a width pinned on the group heading.
    const healthBefore = (await groupedHealth.boundingBox()).width;
    await page.keyboard.press("ArrowLeft");
    await page.keyboard.press("ArrowLeft");
    await page.keyboard.press("ArrowLeft");
    assert.ok((await groupedLoad.boundingBox()).width < loadDragged, "The arrow key must narrow a column under a group heading");
    assert.ok(Math.abs((await groupedHealth.boundingBox()).width - healthBefore) <= 2, "A column that was not resized must keep its width");

    // The browser opening or closing a disclosure itself (find in page does this) must reach the component: its
    // OpenChanged callback fires. Setting open on the details element is the same toggle event the browser raises.
    console.log("  extras deep: disclosure events (" + engine + ")");
    await open();
    const disclosureState = page.getByTestId("disclosure-state");
    assert.equal((await disclosureState.textContent()).trim(), "untouched");
    await page.locator("details.events-disclosure").evaluate(element => { element.open = true; });
    await page.waitForFunction(() => document.querySelector("[data-testid=disclosure-state]")?.textContent.trim() === "open", null, { timeout: 5000 });
    assert.equal(await page.locator("details.events-disclosure").getAttribute("data-quasar-open"), "true", "The component must draw the open state the browser made");
    await page.locator("details.events-disclosure").evaluate(element => { element.open = false; });
    await page.waitForFunction(() => document.querySelector("[data-testid=disclosure-state]")?.textContent.trim() === "closed", null, { timeout: 5000 });
    assert.equal(await page.locator("details.events-disclosure").getAttribute("data-quasar-open"), "false", "The component must draw the closed state the browser made");

    // The table family: a window onto a long list, keyboard movement between cells, moving rows, totals, and a compare table.
    console.log("  extras deep: table family (" + engine + ")");
    await open();
    const windowed = page.locator(".windowed-table");
    const scroller = windowed.locator(".quasar-table-viewport");
    const drawnRows = () => windowed.locator("tbody tr[data-quasar-win-index]").count();
    const firstDrawn = () => scroller.evaluate(element => Number(element.querySelector("tr[data-quasar-win-index]")?.getAttribute("data-quasar-win-index") ?? -1));
    await windowed.locator("tbody tr[data-quasar-win-index]").first().waitFor({ timeout: 10000 });
    const drawnAtStart = await drawnRows();
    assert.ok(drawnAtStart > 0 && drawnAtStart <= 30, "A window onto 2,000 rows must draw only a few: " + drawnAtStart);
    // 2,000 rows, the heading row, and the totals row the Load column asks for.
    assert.equal(await windowed.locator("table").getAttribute("aria-rowcount"), "2002");

    await scroller.evaluate(element => { element.scrollTop = element.scrollHeight / 2; });
    await page.waitForFunction(() => {
        const rows = [...document.querySelectorAll(".windowed-table tbody tr[data-quasar-win-index]")];
        const first = Number(rows[0]?.getAttribute("data-quasar-win-index") ?? -1);
        return rows.length > 0 && rows.length <= 30 && first > 700 && first < 1100;
    }, null, { timeout: 10000 });
    const gap = await scroller.evaluate(element => {
        const box = element.getBoundingClientRect();
        const rows = [...element.querySelectorAll("tr[data-quasar-win-index]")];
        return { top: rows[0].getBoundingClientRect().top - box.top, bottom: box.bottom - rows.at(-1).getBoundingClientRect().bottom };
    });
    assert.ok(gap.top <= 2 && gap.bottom <= 2, "Rows must fill the view with no blank gap after a scroll: " + JSON.stringify(gap));

    await scroller.evaluate(element => { element.scrollTop = element.scrollHeight; });
    await windowed.getByText("Row 1999", { exact: true }).waitFor({ timeout: 10000 });
    assert.ok(await drawnRows() <= 30, "Scrolling to the end must not draw every row");
    assert.ok((await firstDrawn()) > 1800, "The window must have moved to the end");
    assert.match(await windowed.locator("tfoot").innerText(), /Total/);
    assert.equal((await windowed.locator("tfoot td").nth(1).innerText()).trim(), "49000", "The total must cover every row, not only the rows drawn");
    assert.equal(await windowed.locator("tr.quasar-window-spacer").count(), 2);

    // Cell keyboard movement.
    const features = page.locator(".feature-table");
    await features.focus();
    await page.keyboard.press("ArrowDown");
    const activeTag = () => page.evaluate(() => document.activeElement?.tagName + ":" + document.activeElement?.textContent.trim().slice(0, 20));
    const first = await activeTag();
    assert.match(first, /^(TH|TD):/, "The first arrow key must move into the cells: " + first);
    await page.keyboard.press("ArrowDown");
    const second = await activeTag();
    assert.notEqual(second, first, "ArrowDown must move to the cell below");
    await page.keyboard.press("ArrowRight");
    assert.notEqual(await activeTag(), second, "ArrowRight must move to the next cell");

    // Moving a row with its button keeps the focus on the button and moves the row.
    const names = async () => (await features.locator("tbody tr td:nth-child(2)").allTextContents()).map(text => text.trim());
    assert.deepEqual(await names(), ["Alpha", "Bravo", "Charlie"]);
    await features.getByRole("button", { name: "Move Alpha down" }).click();
    await page.waitForFunction(() => [...document.querySelectorAll(".feature-table tbody tr td:nth-child(2)")].map(cell => cell.textContent.trim()).join() === "Bravo,Alpha,Charlie", null, { timeout: 5000 });
    assert.equal(await page.evaluate(() => document.activeElement?.getAttribute("aria-label")), "Move Alpha down", "Focus must stay on the move button");

    // A sort stops row moving, and the buttons say why.
    await features.getByRole("button", { name: "Load" }).click();
    assert.ok(await features.getByRole("button", { name: "Move Bravo up" }).isDisabled(), "A sorted table must not move rows");

    // The compare table: records across, fields down, differences marked.
    const compare = page.locator(".compare-table");
    assert.deepEqual((await compare.locator("thead th[scope=col]").allTextContents()).map(text => text.trim()).filter(Boolean), ["Alpha", "Bravo", "Charlie"]);
    assert.equal(await compare.locator("tbody th[scope=row]").count(), 3, "One field row for each of the three columns");
    assert.equal(await compare.locator("tbody tr.is-different").count(), 2, "The two fields whose values differ must be marked, and the constant one not");
    assert.equal(await compare.locator("tbody tr").count(), 3);
    await compare.locator("tbody th button.quasar-table-sort").first().click();
    await page.waitForFunction(() => [...document.querySelectorAll(".compare-table thead th[scope=col]")].map(cell => cell.textContent.trim()).filter(Boolean).join() === "Bravo,Alpha,Charlie", null, { timeout: 5000 });

    // A long press shows a tooltip on a touch screen. The touch events are sent through the browser protocol, so
    // this runs in Chromium only.
    if (engine === "chromium") {
        console.log("  extras deep: touch (" + engine + ")");
        await open();
        const client = await page.context().newCDPSession(page);
        try {
            await client.send("Emulation.setTouchEmulationEnabled", { enabled: true, maxTouchPoints: 1 });
            const button = page.getByRole("button", { name: "Bottom tip" });
            const box = await button.boundingBox();
            const point = { x: box.x + box.width / 2, y: box.y + box.height / 2, id: 1 };
            await client.send("Input.dispatchTouchEvent", { type: "touchStart", touchPoints: [point] });
            try {
                // The finger stays down while waitShown polls (up to 3 s); the script shows the tooltip once the press
                // has lasted 450 ms, so no fixed wait is needed.
                await waitShown(page.getByRole("tooltip").filter({ hasText: "Opens below" }), "A long press must show the tooltip");
            } finally {
                // The finger is lifted and touch emulation is turned off also when the check fails.
                await client.send("Input.dispatchTouchEvent", { type: "touchEnd", touchPoints: [] });
            }
        } finally {
            await client.send("Emulation.setTouchEmulationEnabled", { enabled: false }).catch(() => undefined);
            await client.detach().catch(() => undefined);
        }
    }

    // The controls still work when the kit script does not load. They only lose its refinements.
    console.log("  extras deep: without the kit script (" + engine + ")");
    const bare = await page.context().newPage();
    try {
        await bare.route("**/quasar-ui.js", route => route.abort());
        await bare.goto(url);
        await bare.getByRole("heading", { name: "Native UI extras (test plugin)" }).waitFor({ timeout: 15000 });

        await bare.getByRole("tab", { name: "Two" }).click();
        await bare.waitForFunction(() => document.querySelector("[role=tab][aria-selected=true]")?.textContent.includes("Two"), null, { timeout: 5000 });

        await bare.getByText("First", { exact: true }).click();
        await bare.waitForFunction(() => document.querySelector(".quasar-accordion details")?.hasAttribute("open"), null, { timeout: 5000 });

        await bare.getByRole("button", { name: "Next", exact: true }).click();
        await bare.getByText("Finish panel").waitFor({ timeout: 5000 });

        await bare.locator(".quasar-calendar-day", { hasText: /^17$/ }).click();
        await bare.waitForFunction(() => document.querySelector(".quasar-calendar-day.is-selected")?.textContent.trim() === "17", null, { timeout: 5000 });
    } finally {
        await bare.close();
    }
}
