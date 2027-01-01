import assert from "node:assert/strict";

/** Searches the fixture's server log in its open console dialog, and leaves the dialog open. */
export async function checkConsole(page, shot = async () => {}) {
    const dialog = page.getByRole("dialog");
    const output = dialog.getByRole("region", {name: "Server log output"});
    const search = dialog.getByRole("textbox", {name: "Search Server log"});
    const count = dialog.locator(".quasar-console-count");
    const latest = dialog.getByRole("button", {name: "Jump to latest"});
    const counted = text => count.filter({hasText: new RegExp("^" + text.replace("+", "\\+") + "$")}).waitFor();
    // Centred, so neither hidden nor next to an edge that loads more lines.
    const shows = async line => {
        await output.locator(`.quasar-log-line-current[data-line="${line}"]`).waitFor();
        await page.waitForFunction(line => {
            const row = document.querySelector(`.quasar-log-line-current[data-line="${line}"]`);
            if (!row) return false;
            const box = row.parentElement.getBoundingClientRect(), at = row.getBoundingClientRect();
            return at.top >= box.top && at.bottom <= box.bottom;
        }, line);
    };

    assert.equal(await latest.count(), 0, "A new console follows the log");
    await shot("follow");

    await output.click();
    await page.keyboard.press("Control+f");
    assert.ok(await search.evaluate(input => input === document.activeElement), "Ctrl+F focuses the search");
    await page.keyboard.type("STACKneedle");
    await counted("3 of 3");
    await shows(1401);
    assert.deepEqual(await output.locator("mark").allTextContents(), ["stackNeedle"]);
    await latest.waitFor();
    await shot("search");

    await page.keyboard.press("Shift+Enter");
    await counted("2 of 3");
    await shows(701);
    await page.keyboard.press("Enter");
    await page.keyboard.press("Enter");
    await counted("1 of 3");
    await shows(1);

    await dialog.getByRole("button", {name: "Use regex"}).click();
    await search.fill("needle(700|1400)$");
    await counted("1 of 2");
    await shows(701);
    await search.fill("needle(");
    await dialog.getByText("Invalid regex: insufficient closing parentheses at character 7.", {exact: true}).waitFor();
    await shot("regex-error");
    await search.fill("needle\\d+");
    await counted("2 of 3");

    await dialog.getByRole("button", {name: "Only matches"}).click();
    await output.getByRole("button", {name: "Open line 1401 in the full log"}).waitFor();
    assert.equal(await output.locator(".quasar-log-line").count(), 3);
    await shot("only-matches");
    await output.locator('[data-line="1401"] .quasar-log-text').click();
    await counted("3 of 3");
    await shows(1401);

    // The first Escape clears the search, and the dialog stays.
    await search.press("Escape");
    assert.equal(await search.inputValue(), "");
    await output.locator("mark").first().waitFor({state: "detached"});
    assert.ok(await dialog.isVisible());

    const time = dialog.getByRole("textbox", {name: "Go to time, as written in the log"});
    await time.fill("13:00:05");
    await time.press("Enter");
    await shows(362);
    await time.fill("2028-01-01 10:00");
    await time.press("Enter");
    await dialog.getByText("No entry at or after 2028-01-01 10:00", {exact: false}).waitFor();
    await shot("time");

    // Selected text leaves the line numbers out.
    const copied = await output.evaluate(element => {
        const rows = element.querySelectorAll(".quasar-log-line");
        const selection = window.getSelection();
        selection.setBaseAndExtent(rows[0], 0, rows[1], rows[1].childNodes.length);
        const text = selection.toString();
        selection.removeAllRanges();
        return text.trim();
    });
    assert.match(copied, /^2027-01-01 [^\n]+\n+2027-01-01 [^\n]+$/);

    // Scrolling to an edge loads the lines beyond it.
    const first = await output.locator(".quasar-log-line").first().getAttribute("data-line");
    await output.evaluate(element => { element.scrollTop = 0; });
    await output.locator(`.quasar-log-line:first-child:not([data-line="${first}"])`).waitFor();

    await dialog.getByRole("button", {name: "Errors", exact: true}).click();
    await dialog.getByText("Error at line 1401", {exact: true}).waitFor();
    await shows(1401);
    assert.equal(await dialog.getByText("No entry at or after", {exact: false}).count(), 0);
    await shot("errors");
    await output.getByRole("button", {name: "Open line 701 in the full log"}).click();
    await shows(701);

    await latest.click();
    await output.getByText("Fixture server log entry").waitFor();
    await latest.waitFor({state: "detached"});
    assert.ok(await output.evaluate(element => element.scrollHeight - element.scrollTop - element.clientHeight < 2));
    await output.evaluate(element => { element.scrollTop -= 400; });
    await latest.waitFor();
    await output.click();
    await page.keyboard.press("Control+End");
    await latest.waitFor({state: "detached"});
}
