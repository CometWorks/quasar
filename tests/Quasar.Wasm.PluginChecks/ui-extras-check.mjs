// Browser checks for the later native controls: placement, submenus, context menu, tabs, the stepper,
// pickers, the table extras, and a small accessibility audit. Called from browser.test.mjs.
import assert from "node:assert/strict";
import path from "node:path";

// A small built-in audit, not axe: names, ids and references that a screen reader depends on.
const auditScript = scopeSelector => {
    const scope = document.querySelector(scopeSelector) ?? document.body;
    const problems = [];
    const visible = element => element.getClientRects().length > 0 && getComputedStyle(element).visibility !== "hidden";
    const nameOf = element => {
        if (element.getAttribute("aria-label")?.trim())
            return element.getAttribute("aria-label");
        const labelledBy = element.getAttribute("aria-labelledby");
        if (labelledBy && labelledBy.split(/\s+/).some(id => document.getElementById(id)?.textContent.trim()))
            return "labelled";
        if (element.labels && [...element.labels].some(label => label.textContent.trim()))
            return "label";
        if (element.getAttribute("title")?.trim())
            return element.getAttribute("title");
        return element.textContent.trim() || element.querySelector("img[alt]:not([alt=''])")?.alt || "";
    };

    for (const element of scope.querySelectorAll("button, a[href], input:not([type=hidden]), select, textarea, [role=button], [role=tab], [role=menuitem], [role=treeitem], [role=gridcell] > button")) {
        if (!visible(element))
            continue;
        if (!nameOf(element))
            problems.push(`no accessible name: <${element.tagName.toLowerCase()} class="${element.className}">`);
        if (Number(element.getAttribute("tabindex")) > 0)
            problems.push(`positive tabindex: <${element.tagName.toLowerCase()}>`);
    }

    const seen = new Set();
    for (const element of scope.querySelectorAll("[id]")) {
        if (seen.has(element.id))
            problems.push(`duplicate id: ${element.id}`);
        seen.add(element.id);
    }

    for (const element of scope.querySelectorAll("[aria-labelledby], [aria-describedby]")) {
        for (const attribute of ["aria-labelledby", "aria-describedby"]) {
            for (const id of (element.getAttribute(attribute) ?? "").split(/\s+/).filter(Boolean)) {
                if (!document.getElementById(id))
                    problems.push(`${attribute} points at a missing id: ${id}`);
            }
        }
    }

    for (const image of scope.querySelectorAll("img:not([alt])"))
        problems.push(`image without alt: ${image.src}`);
    for (const tab of scope.querySelectorAll("[role=tab]")) {
        if (!tab.closest("[role=tablist]"))
            problems.push("tab outside a tablist");
    }

    return problems;
};

export async function checkUiExtras(page, prefix) {
    const state = page.getByTestId("extras-state");
    const stateText = async () => (await state.textContent()).replace(/\s+/g, " ");
    const waitForState = async fragment => {
        for (let attempt = 0; attempt < 80 && !(await stateText()).includes(fragment); attempt++)
            await page.waitForTimeout(50);
        assert.ok((await stateText()).includes(fragment), `Expected "${fragment}" in: ${await stateText()}`);
    };
    // A short timeout, so a control that is not there yet counts as not shown instead of waiting 30 seconds.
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
    const shot = async (name, options = {}) => {
        if (!process.env.QUASAR_SHOTS || prefix !== "/")
            return;
        const engine = page.context().browser().browserType().name();
        await page.screenshot({ path: path.join(process.env.QUASAR_SHOTS, `extras-${engine}-${name}.png`), ...options });
    };
    const engine = page.context().browser().browserType().name();

    await page.goto("https://panel.invalid" + prefix + "?ui=extras");
    await page.getByRole("heading", { name: "Native UI extras (test plugin)" }).waitFor({ timeout: 15000 });
    await shot("01-initial", { fullPage: true });

    console.log("  extras tooltips ({engine})".replace("{engine}", engine));
    // Tooltip placement: below, and at the end, with a delay.
    const bottomButton = page.getByRole("button", { name: "Bottom tip" });
    await bottomButton.hover();
    const bottomTip = page.getByRole("tooltip").filter({ hasText: "Opens below" });
    await waitShown(bottomTip, "The bottom tooltip must be shown on hover");
    const buttonBox = await bottomButton.boundingBox();
    const tipBox = await bottomTip.boundingBox();
    assert.ok(tipBox.y >= buttonBox.y + buttonBox.height - 2, "A bottom tooltip must sit below its control");
    await page.mouse.move(0, 0);

    const endButton = page.getByRole("button", { name: "End tip" });
    await endButton.hover();
    const endTip = page.getByRole("tooltip").filter({ hasText: "Opens at the end" });
    await waitShown(endTip, "The end tooltip must be shown after its delay");
    assert.ok((await endTip.boundingBox()).x >= (await endButton.boundingBox()).x + (await endButton.boundingBox()).width - 2,
        "An end tooltip must sit after its control");
    await page.mouse.move(0, 0);

    console.log("  extras menu ({engine})".replace("{engine}", engine));
    // Menu opening upward, then a submenu by keyboard and a pick.
    const trigger = page.getByRole("button", { name: "Actions", exact: true });
    await trigger.click();
    const menu = page.getByRole("menu", { name: "Actions", exact: true });
    await waitShown(menu, "The menu must open");
    assert.ok((await menu.boundingBox()).y + (await menu.boundingBox()).height <= (await trigger.boundingBox()).y + 4,
        "A top-placed menu must open above its trigger");
    await page.getByRole("menuitem", { name: "More" }).focus();
    await page.keyboard.press("ArrowRight");
    const deep = page.getByRole("menuitem", { name: "Deep item" });
    await waitShown(deep, "The submenu must open with the right arrow");
    await deep.click();
    await waitForState("item=deep");

    console.log("  extras context menu ({engine})".replace("{engine}", engine));
    // Context menu at the pointer.
    const region = page.locator("#context-region");
    const regionBox = await region.boundingBox();
    await region.click({ button: "right", position: { x: 40, y: 12 }, timeout: 15000 });
    const contextItem = page.getByRole("menuitem", { name: "Context item" });
    await waitShown(contextItem, "The context menu must open on right click");
    const contextBox = await contextItem.boundingBox();
    assert.ok(Math.abs(contextBox.x - (regionBox.x + 40)) < 80, "The context menu must open near the pointer");
    await contextItem.click();
    await waitForState("item=context");

    console.log("  extras sheet ({engine})".replace("{engine}", engine));
    // A bottom sheet dialog.
    await page.getByRole("button", { name: "Open sheet" }).click();
    const dialog = page.locator("dialog.quasar-dialog-bottom");
    await dialog.waitFor({ state: "visible", timeout: 5000 });
    const dialogBox = await dialog.boundingBox();
    const viewport = page.viewportSize();
    const sheet = await dialog.evaluate(element => {
        const style = getComputedStyle(element);
        return { position: style.position, marginTop: style.marginTop, marginBottom: style.marginBottom, top: style.top, bottom: style.bottom, height: style.height };
    });
    assert.ok(dialogBox.y + dialogBox.height > viewport.height - 40,
        `A bottom dialog must sit against the bottom edge: box ${JSON.stringify(dialogBox)}, viewport ${JSON.stringify(viewport)}, style ${JSON.stringify(sheet)}`);
    await shot("02-sheet");
    await page.keyboard.press("Escape");
    await dialog.waitFor({ state: "hidden", timeout: 5000 });

    console.log("  extras tabs ({engine})".replace("{engine}", engine));
    // Tabs on the side with a close button, the accordion and the collapsed breadcrumbs.
    const tablist = page.getByRole("tablist");
    assert.equal(await tablist.getAttribute("aria-orientation"), "vertical");
    await page.getByRole("tab", { name: /One/ }).focus();
    await page.keyboard.press("ArrowDown");
    assert.equal(await page.getByRole("tab", { name: "Two" }).getAttribute("aria-selected"), "true");
    await page.locator(".quasar-tab-close").nth(1).click();
    await waitForState("closed=two");

    await page.getByText("First", { exact: true }).click();
    await page.getByText("Second", { exact: true }).click();
    assert.equal(await page.locator(".quasar-accordion details[open]").count(), 1, "Opening one disclosure must close the other");

    await page.locator(".quasar-breadcrumbs-more summary").click();
    await page.locator(".quasar-breadcrumbs-more").getByText("B", { exact: true }).waitFor({ state: "visible", timeout: 3000 });

    console.log("  extras pagination and stepper ({engine})".replace("{engine}", engine));
    // Pagination edges, the stepper and the pausable carousel.
    // The tables lower on the page have pagers too; the standalone one is the first in the Navigation card.
    await page.getByRole("button", { name: "Last page" }).first().click();
    assert.equal((await page.locator(".quasar-pagination [aria-current=page]").first().textContent()).trim(), "9");
    await page.getByText("Choose panel").waitFor({ timeout: 3000 });
    await page.getByRole("button", { name: "Next", exact: true }).click();
    await page.getByText("Finish panel").waitFor({ timeout: 3000 });
    await page.getByRole("button", { name: "Finish", exact: true }).click();
    await waitForState("wizard=done");
    await page.getByRole("button", { name: "Pause slideshow" }).click();
    await page.getByRole("button", { name: "Start slideshow" }).waitFor({ timeout: 3000 });

    console.log("  extras tree ({engine})".replace("{engine}", engine));
    // The tree loads a level when opened and ticks items.
    await page.locator(".quasar-tree-item", { hasText: "root" }).first().locator(".quasar-tree-toggle").first().click();
    await waitForState("expanded=root");
    await page.locator(".quasar-tree-item", { hasText: "kid" }).first().waitFor({ timeout: 3000 });
    await page.locator(".quasar-tree-check").first().check();
    await waitForState("checked=root");

    console.log("  extras fields ({engine})".replace("{engine}", engine));
    // The notice closes and the colour picker, checkbox, and counters work.
    await page.getByRole("button", { name: "Dismiss" }).click();
    await waitForState("notice=closed");

    const name = page.locator("#extras-name");
    await name.fill("abc");
    assert.equal((await page.locator(".quasar-input-counter").textContent()).trim(), "3 / 20");
    await name.fill("");
    // Leave the field first: its error line appears when it loses focus, and a button below it moves
    // down at that moment, so a click made in the same instant can miss. Wait for the field to be marked
    // invalid, which is drawn together with that line.
    await name.blur();
    await page.waitForFunction(() => document.getElementById("extras-name")?.getAttribute("aria-invalid") === "true", null, { timeout: 5000 });
    await page.getByRole("button", { name: "Validate form" }).click();
    const summaryLink = page.locator(".quasar-form-summary-link");
    await summaryLink.waitFor({ state: "visible", timeout: 5000 });
    await summaryLink.click();
    assert.equal(await page.evaluate(() => document.activeElement?.id), "extras-name", "The summary link must focus the field");
    await name.fill("ok");
    await name.blur();
    // The value is committed on blur and the error line goes; the rest of the page moves back up then.
    await page.waitForFunction(() => !document.getElementById("extras-name")?.hasAttribute("aria-invalid"), null, { timeout: 5000 });

    const price = page.getByLabel("Price");
    assert.equal(await price.inputValue(), "1.234,50");

    const all = page.getByLabel("Select all");
    assert.equal(await all.evaluate(element => element.indeterminate), true, "The checkbox must show the mixed state");
    const probe = await all.evaluate(element => {
        window.__probe = [];
        for (const name of ["click", "change", "input"])
            element.addEventListener(name, () => window.__probe.push(name));
        const box = element.getBoundingClientRect();
        const hit = document.elementFromPoint(box.x + box.width / 2, box.y + box.height / 2);
        return { box: [box.x, box.y, box.width, box.height], hit: hit ? hit.tagName + "." + hit.className : null, disabled: element.disabled };
    });
    await all.click();
    // Clearing the mixed look takes a round trip through Blazor: wait for it rather than a fixed time. A timeout is left to
    // the assert below, which says what the checkbox holds.
    const allId = await all.evaluate(element => element.id);
    await page.waitForFunction(id => document.getElementById(id)?.indeterminate === false, allId, { timeout: 5000 }).catch(() => {});
    probe.events = await page.evaluate(() => window.__probe);
    const mixedAfter = await all.evaluate(element => ({ indeterminate: element.indeterminate, checked: element.checked, aria: element.getAttribute("aria-checked"), id: element.id }));
    assert.equal(mixedAfter.indeterminate, false, "A change must clear the mixed state: " + JSON.stringify(mixedAfter) + JSON.stringify(probe) + " state: " + await stateText());

    assert.equal(await page.locator("optgroup").count(), 3, "The select must group its options");
    await page.getByLabel("Fruit").selectOption({ label: "None" });

    const pick = page.getByRole("combobox", { name: "Pick" });
    await pick.fill("ban");
    await page.getByRole("listbox", { name: "Pick" }).getByRole("option", { name: "Banana" }).click();
    assert.equal(await pick.inputValue(), "Banana");

    const chip = page.getByRole("button", { name: "Cherry" });
    await chip.click();
    assert.equal(await chip.getAttribute("aria-pressed"), "true");

    const minimum = page.getByRole("slider", { name: "Minimum" });
    await minimum.focus();
    await page.keyboard.press("ArrowRight");
    await page.waitForFunction(() => document.querySelector(".quasar-range-value")?.textContent.includes("21%"), null, { timeout: 5000 });

    const colour = page.getByLabel("Brand colour");
    await colour.fill("#112233");
    const afterFill = await colour.inputValue();
    await colour.blur();
    await page.waitForFunction(() => getComputedStyle(document.querySelector(".quasar-colorpick-preview")).backgroundColor.startsWith("rgb(17, 34, 51"), null, { timeout: 5000 })
        .catch(async error => {
            const seen = await page.evaluate(() => ({
                preview: document.querySelector(".quasar-colorpick-preview")?.getAttribute("style"),
                text: [...document.querySelectorAll(".quasar-colorpick-text")].map(input => input.value),
                picker: [...document.querySelectorAll(".quasar-colorpick-input")].map(input => input.value),
                alert: document.querySelector(".quasar-colorpick [role=alert]")?.textContent,
            }));
            throw new Error("Colour did not change (after fill: " + afterFill + "): " + JSON.stringify(seen) + " " + error.message);
        });

    const start = page.getByLabel("From");
    await start.fill("2026-03-25");
    await page.waitForFunction(() => document.querySelectorAll(".quasar-date-range input[type=date]")[1].value === "2026-03-25", null, { timeout: 5000 });

    console.log("  extras calendar ({engine})".replace("{engine}", engine));
    // The calendar dims Sundays, picks a day and moves with the keyboard.
    const sunday = page.locator(".quasar-calendar-day.is-disabled").first();
    assert.equal(await sunday.getAttribute("aria-disabled"), "true");
    const focusedDay = page.locator(".quasar-calendar-day[tabindex='0']");
    await focusedDay.focus();
    const before = (await focusedDay.textContent()).trim();
    await page.keyboard.press("ArrowRight");
    await page.waitForFunction(old => document.activeElement?.classList.contains("quasar-calendar-day") && document.activeElement.textContent.trim() !== old, before, { timeout: 5000 });
    await shot("03-pickers", { fullPage: true });

    console.log("  extras table ({engine})".replace("{engine}", engine));
    // Table: filter operators, export, and the saved view surviving a reload.
    const filter = page.locator(".servers-table input.quasar-table-filter").nth(1);
    await filter.fill(">10");
    await filter.blur();
    await page.waitForFunction(() => [...document.querySelector(".servers-table").querySelectorAll("tbody tr:not(.quasar-window-spacer) td:first-child")].map(cell => cell.textContent).join() === "Alpha,Charlie", null, { timeout: 5000 })
        .catch(async error => {
            const seen = await page.evaluate(() => ({
                filters: [...document.querySelectorAll("input.quasar-table-filter")].map(input => input.value),
                body: document.querySelector(".quasar-table tbody")?.outerHTML.slice(0, 900),
                busy: document.querySelector(".quasar-table-wrap")?.getAttribute("aria-busy"),
            }));
            throw new Error("Table rows wrong: " + JSON.stringify(seen) + " " + error.message);
        });
    const downloadPromise = page.waitForEvent("download", { timeout: 10000 });
    await page.getByRole("button", { name: "Export CSV" }).click();
    const download = await downloadPromise;
    assert.equal(download.suggestedFilename(), "export.csv");
    const stream = await download.createReadStream();
    let csv = "";
    for await (const chunk of stream)
        csv += chunk.toString("utf8");
    assert.ok(csv.includes("Name,Load") && csv.includes("Alpha,12") && !csv.includes("Bravo"), "The export must hold the filtered rows: " + csv);

    await page.goto("https://panel.invalid" + prefix + "?ui=extras");
    await page.getByRole("heading", { name: "Native UI extras (test plugin)" }).waitFor({ timeout: 15000 });
    await page.waitForFunction(() => document.querySelectorAll(".servers-table input.quasar-table-filter")[1]?.value === ">10", null, { timeout: 10000 });

    console.log("  extras audit ({engine})".replace("{engine}", engine));
    // Colour schemes and the audit. Forced colours are emulated in Chromium only.
    if (engine === "chromium") {
        await page.emulateMedia({ forcedColors: "active" });
        const outline = await page.locator(".quasar-calendar-day.is-selected").evaluate(element => getComputedStyle(element).outlineStyle);
        assert.equal(outline, "solid", "A selected day must stay visible in forced colours");
        await page.emulateMedia({ forcedColors: "none" });
    }

    const problems = await page.evaluate(auditScript, ".quasar-main, main");
    assert.deepEqual(problems, [], "Accessibility audit found:\n" + problems.join("\n"));

    // axe-core, when AXE_CORE points at axe.min.js (for example from `npm install axe-core`). It is not a
    // dependency of the repository; the browser container installs it for the run.
    if (process.env.AXE_CORE) {
        await page.addScriptTag({ path: process.env.AXE_CORE });
        const result = await page.evaluate(async () => {
            const outcome = await window.axe.run(document.querySelector("main") ?? document.body, {
                runOnly: { type: "tag", values: ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"] },
                rules: { region: { enabled: false } },
            });
            return outcome.violations.map(violation => ({
                id: violation.id,
                impact: violation.impact,
                help: violation.help,
                nodes: violation.nodes.slice(0, 4).map(node => node.target.join(" ") + " :: " + node.html.slice(0, 120)),
            }));
        });
        assert.deepEqual(result, [], "axe found:\n" + JSON.stringify(result, null, 1));
    }
}
