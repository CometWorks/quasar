import assert from "node:assert/strict";
import { test } from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";

const assets = new URL("../../Quasar/wwwroot/", import.meta.url);
const playwrightModule = process.env.PLAYWRIGHT_MODULE;
const browsers = (process.env.QUASAR_BROWSER || "chromium,firefox").split(",").map(name => name.trim());

for (const name of browsers) {
    test(`opening and closing a modal preserves page scroll in ${name}`, {
        skip: !playwrightModule && "Set PLAYWRIGHT_MODULE to run browser checks",
    }, async () => {
        const playwright = await import(pathToFileURL(playwrightModule).href);
        const browser = await playwright[name].launch(name === "chromium" ? { executablePath: process.env.CHROME_PATH } : {});
        try {
            const page = await browser.newPage({ reducedMotion: "reduce" });
            await page.setContent(`<!doctype html>
                <main style="height: 400vh; padding-top: 200vh">
                    <button id="open-dialog">Open dialog</button>
                </main>
                <dialog class="quasar-dialog" aria-label="Test modal">
                    <div class="quasar-dialog-content"><button id="dialog-action">OK</button></div>
                </dialog>`);
            await page.addStyleTag({ path: fileURLToPath(new URL("app.css", assets)) });
            await page.addStyleTag({ path: fileURLToPath(new URL("quasar-ui.css", assets)) });
            await page.addScriptTag({ path: fileURLToPath(new URL("quasar-ui.js", assets)) });
            const previousScroll = await page.evaluate(() => {
                const dialog = document.querySelector("dialog");
                document.querySelector("#open-dialog").addEventListener("click", () => {
                    quasarUi.dialogs.show(dialog, {}, { invokeMethodAsync: async () => {} });
                });
                window.scrollTo(0, window.innerHeight * 1.8);
                return window.scrollY;
            });
            assert.ok(previousScroll > 0);

            await page.locator("#open-dialog").press("Enter");
            const modal = page.locator("dialog");
            await modal.waitFor({ state: "visible" });
            assert.equal(await page.evaluate(() => window.scrollY), previousScroll, "Opening the modal moved the page");
            assert.equal(await page.evaluate(() => document.activeElement.id), "dialog-action");

            await page.keyboard.press("Escape");
            await modal.waitFor({ state: "hidden" });
            await page.locator("html.quasar-dialog-open").waitFor({ state: "detached" });
            assert.equal(await page.evaluate(() => window.scrollY), previousScroll, "Closing the modal moved the page");
            assert.equal(await page.evaluate(() => document.activeElement.id), "open-dialog");
        } finally {
            await browser.close();
        }
    });
}
