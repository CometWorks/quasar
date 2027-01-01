import assert from "node:assert/strict";
import {join} from "node:path";
import {checkConsole} from "./console.test.mjs";

export async function checkFleet(browser, base) {
    const context = await browser.newContext({ignoreHTTPSErrors: true});
    try {
        const errors = [], circuits = [];
        context.on("weberror", event => errors.push(event.error().message));
        context.on("console", message => {
            // Fixture-only operation 403/500s and the deliberate SRI fallback surface as resource messages;
            // the route smoke checks the page, and the full suite covers those operations.
            const text = message.text();
            const where = message.location()?.url ?? "";
            const fixtureRequest = /\/_quasar\/sdk\/|\/operations\/|\/api\/|\/rtc\/attempts|\/_nebula\/releases\/[a-f0-9]+\/_framework\/Quasar\.Client\./.test(where);
            const expected = (text.startsWith("Failed to load resource") && fixtureRequest)
                || text.includes("SRI's integrity checks failed")
                || text.includes("integrity attribute match")
                || text.includes("Failed to find a valid digest in the 'integrity' attribute");
            if (message.type() === "error" && !expected)
                errors.push(message.page()?.url() + " " + text);
        });
        context.on("response", response => {
            if (response.status() < 500) return;
            const path = new URL(response.url()).pathname;
            // The fixture has no direct RTC peer and no production service graph; those 503/500s are not UI failures.
            if (path.endsWith("/rtc/attempts") || path.includes("/operations/") || path.includes("/api/")
                || path.includes("/_quasar/sdk/")) return;
            errors.push(response.status() + " " + response.url());
        });
        context.on("request", request => { if (request.url().includes("/_blazor")) circuits.push(request.url()); });
        await context.request.get(base + "fixture/fleet-login");
        const page = await context.newPage();
        await page.goto(base);
        const fleet = page.getByRole("heading", {name: "Fleet overview"});
        await fleet.waitFor();
        const fonts = page.locator('link[href^="https://fonts.googleapis.com"], link[href^="https://fonts.gstatic.com"]');
        assert.equal(await fonts.count(), 0, "The fixture must use fallback fonts");
        await page.locator(".quasar-server-name-cell").filter({hasText: "Europa fleet fixture"}).waitFor();
        await page.getByRole("button", {name: "Cards", exact: true}).click();
        await page.locator(".quasar-card-grid .quasar-server-identity").filter({hasText: "Europa fleet fixture"}).waitFor();
        assert.equal(await page.locator(".quasar-server-table").count(), 0);
        await page.getByRole("button", {name: "List", exact: true}).click();
        await page.locator(".quasar-server-name-cell").filter({hasText: "Europa fleet fixture"}).waitFor();
        await page.getByRole("button", {name: "Show live data"}).click();
        await page.getByRole("heading", {name: "Recent chat", exact: true}).waitFor();
        await page.getByRole("button", {name: "Show console output"}).click();
        await page.getByRole("region", {name: "Server log output"}).getByText("Fixture server log entry").waitFor();
        await checkConsole(page);
        await page.keyboard.press("Escape");
        // The Logs page shows the same file, follows it, and filters and downloads the selection.
        const logs = await context.newPage();
        await logs.goto(base + "logs");
        const entries = logs.getByRole("region", {name: "Log entries"});
        await entries.getByText("Fixture server log entry").waitFor();
        await logs.getByLabel("Server or cluster").selectOption({label: "Europa fleet fixture"});
        await logs.getByRole("combobox", {name: "Log", exact: true}).selectOption({label: "Server log"});
        await entries.getByText("Fixture server log entry").waitFor();
        assert.equal(await logs.getByRole("combobox", {name: "File", exact: true}).locator("option").count(), 2);
        const [download] = await Promise.all([logs.waitForEvent("download"), logs.getByRole("button", {name: "Download", exact: true}).click()]);
        assert.match(download.suggestedFilename(), /^quasar-logs-Europa-fleet-fixture-.*\.txt$/);
        await logs.getByLabel("Contains").fill("no such text");
        await logs.getByLabel("Contains").press("Enter");
        await logs.getByText("No log entries match this selection.").waitFor();
        for (const width of [390, 1440]) {
            await logs.setViewportSize({width, height: 900});
            const overflow = await logs.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
            assert.ok(overflow <= 1, "logs overflows by " + overflow + "px at " + width + "px");
        }
        await logs.close();
        await page.getByRole("button", {name: "More actions for Europa fleet fixture"}).click();
        await page.getByRole("button", {name: "Edit server", exact:true}).click();
        const editor = page.getByRole("dialog");
        await editor.getByLabel("Server name", {exact:false}).first().waitFor();
        assert.equal(await editor.getByLabel("Server name", {exact:false}).first().inputValue(), "Europa fleet fixture");
        await editor.getByRole("button", {name: "Cancel", exact:true}).click();
        await page.getByRole("button", {name: "Setup guide"}).click();
        const dialog = page.getByRole("dialog");
        await dialog.getByRole("button", {name: "Single Magnetar"}).click();
        await page.getByText("Step 1 of 5", {exact: false}).waitFor();
        await page.reload();
        await page.getByText("Step 1 of 5", {exact: false}).waitFor();
        await page.getByRole("button", {name: "Skip setup"}).click();
        await page.getByRole("button", {name: "Import server", exact: true}).click();
        const importer = page.getByRole("dialog");
        await importer.getByRole("button", {name: "Vanilla Dedicated Server"}).click();
        await importer.getByRole("button", {name: "Next", exact: true}).click();
        await importer.getByRole("button", {name: "Upload ZIP", exact: true}).click();
        await importer.locator("input[type=file]").setInputFiles(join(process.env.QUASAR_INSTALL_DIR, "selective-server.zip"));
        const direct = base.endsWith("/fixture-panel/") && !!process.env.QUASAR_RTC_TEST_PEER;
        if (direct) await page.waitForFunction(async () => (await quasarSdk.transportStatus()) === "direct");
        await page.evaluate(() => {
            window.fixtureZipBytes = 0;
            const slice = File.prototype.slice;
            File.prototype.slice = function(start, end, type) {
                const part = slice.call(this, start, end, type);
                if (this.name === "selective-server.zip") window.fixtureZipBytes += part.size;
                return part;
            };
        });
        let httpUploads = 0;
        const record = request => {
            if (request.method() === "PUT" && request.url().includes("/sdk/v1/resources/"))
                httpUploads++;
        };
        page.on("request", record);
        const before = await page.evaluate(async () => (await quasarSdk.getClient()).transport.sentBytes);
        await importer.getByRole("button", {name:"Analyze",exact:true}).click();
        await importer.getByText("Review detected data", {exact:true}).waitFor();
        const transferred = await page.evaluate(() => window.fixtureZipBytes);
        const peerBytes = await page.evaluate(async () => (await quasarSdk.getClient()).transport.sentBytes) - before;
        page.off("request", record);
        assert.ok(transferred >= 256 * 1024 && transferred < 320 * 1024, "Unexpected source ZIP bytes " + transferred);
        if (direct) {
            assert.equal(httpUploads, 0);
            assert.ok(peerBytes >= 256 * 1024 && peerBytes < 512 * 1024, "Unexpected direct upload bytes " + peerBytes);
        } else assert.ok(httpUploads > 0, "Expected file ranges through the HTTP SDK");
        await importer.getByRole("button", {name:"Cancel",exact:true}).click();
        console.log(browser.browserType().name() + " reviewed a 4.25 MiB server ZIP using " + transferred + " bytes over " + (direct ? "WebRTC" : base.endsWith("/fixture-panel/") ? "the hosted HTTP fallback" : "local HTTP"));

        await page.close();

        // Smoke every top-level dashboard route. A page is healthy when it renders a heading, the shell leaves its
        // loading state and no request or script reports an error.
        const routes = [
            "", "access", "analytics", "settings/appearance", "audit", "backup", "chat", "clusters/new",
            "configs", "discord", "settings/display", "entities", "hosts", "hosts/enroll", "logs", "notifications",
            "players", "plugins", "analytics/plugin-history", "setup", "settings/security",
            "settings/server-list", "settings/ui-plugins", "settings/updates", "world-templates", "worlds"
        ];
        // Each direct visit starts with its own sessionStorage and no requests from the last page.
        async function checkRoute(route) {
            const page = await context.newPage();
            try {
                await page.setViewportSize({width: 1440, height: 900});
                const response = await page.goto(base + route);
                assert.ok(response, route + " did not navigate");
                assert.equal(response.status(), 200, route + " returned " + response.status());
                await page.locator("#quasar-wasm-loading[hidden]").waitFor({state: "attached", timeout: 30000});
                const heading = await page.locator("h1, h2").first()
                    .waitFor({state: "visible", timeout: 10000}).then(() => true).catch(() => false);
                if (!heading) {
                    const body = (await page.locator("body").innerText()).replace(/\s+/g, " ");
                    assert.fail(route + " rendered no page heading: " + body.slice(0, 200));
                }
                assert.equal(await page.locator("#blazor-error-ui").isVisible(), false,
                    route + " hit the Blazor error UI");
            } catch (error) {
                throw new Error(`route ${route} at ${page.url()}: ${error.message} ${errors.slice(0, 3).join(" ")}`, {cause: error});
            } finally { await page.close(); }
        }
        // Only overlap the read-only visits. The setup and permission checks change shared state.
        const start = performance.now();
        for (let i = 0; i < routes.length; i += 2)
            await Promise.all(routes.slice(i, i + 2).map(checkRoute));
        console.log(browser.browserType().name() + " rendered every top-level dashboard route at " + base
            + " (" + routes.length + " routes in " + Math.round(performance.now() - start) + " ms)");

        // Base-reset policy: raw semantic lists keep their indent, component lists keep their own padding,
        // paragraphs and headings keep no global margin, and the three pages stay inside the viewport.
        const engine = browser.browserType().name();
        for (const route of ["setup", "settings/security", "settings/updates"]) {
            const page = await context.newPage();
            // Firefox can treat canceled SDK calls as an outage on a same-URL reload.
            // The resumed reconnect then reloads again during WASM startup. Resize the live page.
            await page.setViewportSize({width: 390, height: 900});
            const response = await page.goto(base + route);
            assert.equal(response.status(), 200, route + " returned " + response.status());
            await page.locator("#quasar-wasm-loading[hidden]").waitFor({state: "attached", timeout: 30000});
            await page.locator("h1, h2").first().waitFor({timeout: 30000});
            const boot = await page.evaluate(() => performance.timeOrigin);
            for (const width of [390, 1440, 1920]) {
                await page.setViewportSize({width, height: 900});
                const rules = await page.evaluate(() => {
                    const probe = (tag, className) => {
                        const element = document.createElement(tag);
                        if (className) element.className = className;
                        element.textContent = "probe";
                        document.body.append(element);
                        const style = getComputedStyle(element);
                        const values = {padding: style.paddingInlineStart, margin: style.margin, listStyleType: style.listStyleType};
                        element.remove();
                        return values;
                    };
                    const list = probe("ul");
                    const item = document.createElement("li");
                    document.body.append(item);
                    const itemDisplay = getComputedStyle(item).display;
                    item.remove();
                    const right = Math.max(0, ...[...document.querySelectorAll("body *")]
                        .map(element => element.getBoundingClientRect().right));
                    return {
                        boot: performance.timeOrigin,
                        listPadding: list.padding,
                        listStyleType: list.listStyleType,
                        listItemDisplay: itemDisplay,
                        listComponentPadding: probe("ul", "quasar-list").padding,
                        stepperPadding: probe("ol", "quasar-stepper").padding,
                        activityPadding: probe("ul", "quasar-activity").padding,
                        paragraphMargin: probe("p").margin,
                        headingMargin: probe("h2").margin,
                        overflow: Math.max(0, Math.round(right - window.innerWidth))
                    };
                });
                assert.equal(rules.boot, boot, route + " reloaded at " + width + "px");
                assert.equal(rules.listPadding, "24px", route + " must indent raw lists at " + width + "px");
                assert.notEqual(rules.listStyleType, "none", route + " must keep raw list markers at " + width + "px");
                assert.equal(rules.listItemDisplay, "list-item", route + " must keep raw list items at " + width + "px");
                assert.equal(rules.listComponentPadding, "0px", route + " must let .quasar-list own its padding at " + width + "px");
                assert.equal(rules.stepperPadding, "0px", route + " must let .quasar-stepper own its padding at " + width + "px");
                assert.equal(rules.activityPadding, "0px", route + " must let .quasar-activity own its padding at " + width + "px");
                assert.equal(rules.paragraphMargin, "0px", route + " must not add a paragraph margin at " + width + "px");
                assert.equal(rules.headingMargin, "0px", route + " must not add a heading margin at " + width + "px");
                if (rules.overflow > 1) {
                    const wide = await page.evaluate(() => {
                        const viewport = document.documentElement.clientWidth;
                        return [...document.querySelectorAll("body *")]
                            .map(element => {
                                const box = element.getBoundingClientRect();
                                return {tag: element.tagName, cls: String(element.className).slice(0, 80),
                                    left: Math.round(box.left), right: Math.round(box.right), width: Math.round(box.width),
                                    text: (element.textContent ?? "").trim().slice(0, 60)};
                            })
                            .filter(item => item.right > viewport + 1 || item.left < -1 || item.width > viewport + 1)
                            .sort((a, b) => b.right - a.right)
                            .slice(0, 12);
                    });
                    console.log("A5 overflow debug " + route + " " + width + " " + JSON.stringify({
                        documentScrollWidth: await page.evaluate(() => document.documentElement.scrollWidth),
                        bodyScrollWidth: await page.evaluate(() => document.body.scrollWidth),
                        viewport: await page.evaluate(() => document.documentElement.clientWidth),
                        wide
                    }));
                    if (process.env.QUASAR_SHOTS) {
                        await page.screenshot({path: join(process.env.QUASAR_SHOTS,
                            `overflow-${engine}-${route.replaceAll("/", "-")}-${width}.png`), fullPage: true});
                    }
                }
                assert.ok(rules.overflow <= 1, route + " overflows by " + rules.overflow + "px at " + width + "px");
                if (process.env.QUASAR_SHOTS) {
                    await page.screenshot({path: join(process.env.QUASAR_SHOTS,
                        `dashboard-${engine}-${route.replaceAll("/", "-")}-${width}.png`), fullPage: true});
                }
            }
            await page.close();
        }
        console.log(browser.browserType().name() + " checked the base reset and three widths at " + base);

        assert.deepEqual(errors, []);
        assert.deepEqual(circuits, []);
        console.log(browser.browserType().name() + " switched fleet layouts, opened standalone live data, the log console and the server editor, resumed the setup guide, and visited every route at " + base);
    } finally { await context.close(); }
}
