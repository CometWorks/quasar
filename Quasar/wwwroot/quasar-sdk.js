// One core client per page, using the same public SDK as plugins.
(() => {
    let loading;
    const client = () => loading ||= import(new URL("_quasar/sdk/v1/client.js", document.baseURI).href)
        .then(module => module.createClient({ baseUrl: document.baseURI }));
    const accessUrl = new URL("_quasar/sdk/v1/dashboard/access", document.baseURI);
    let access;
    function dashboardAccess() {
        return access ||= (async () => {
            const response = await fetch(accessUrl, { credentials: "same-origin", cache: "no-store", redirect: "error" });
            if (!response.ok) throw new Error("Could not load dashboard permissions (" + response.status + ").");
            const { access: grants, stamp } = await response.json();
            const url = new URL(accessUrl.pathname + "/changes", accessUrl);
            url.searchParams.set("stamp", stamp);
            let watch;
            function start() {
                watch?.abort();
                watch = new AbortController();
                void watchAccess(url, watch.signal);
            }
            window.addEventListener("pagehide", () => watch.abort());
            window.addEventListener("pageshow", event => { if (event.persisted) start(); });
            start();
            return grants;
        })().catch(error => { access = undefined; throw error; });
    }

    async function watchAccess(url, signal) {
        while (!signal.aborted) {
            try {
                const response = await fetch(url, { credentials: "same-origin", cache: "no-store", redirect: "error", signal });
                if (response.status === 204) continue;
                if (response.status === 401 || response.status === 403 ||
                    (response.ok && await response.json() === "reload")) {
                    if (!signal.aborted) location.reload();
                    return;
                }
            } catch { /* Reconnect with the same stamp to catch changes missed offline. */ }
            if (!signal.aborted) await new Promise(resolve => setTimeout(resolve, 3000));
        }
    }

    // A call that fails while Quasar itself is down (update cutover, restart, relay outage) shows the
    // reconnect popup and reloads once Quasar is healthy, instead of surfacing a transport error.
    // Nothing is replayed: the caller simply never sees the failure because the page reloads.
    async function quasarUnreachable() {
        try {
            return !(await fetch(new URL("api/health", document.baseURI),
                { cache: "no-store", redirect: "error", signal: AbortSignal.timeout(5000) })).ok;
        } catch { return true; }
    }
    async function guarded(work) {
        try { return await work(); }
        catch (error) {
            if (error?.name !== "AbortError" && await quasarUnreachable() && window.quasarConfigs?.awaitQuasarReconnect?.())
                return new Promise(() => {});
            throw error;
        }
    }

    let themeListener, currentBranding, lastNavigatedPath = location.pathname;
    const updateTheme = branding => themeListener?.invokeMethodAsync("ApplyTheme",
        document.querySelector("#quasar-wasm-shell").dataset.theme === "dark", branding);
    window.quasarSdk = Object.freeze({
        watchTheme(listener) { themeListener = listener; return updateTheme(currentBranding ?? null); },
        themeModeChanged() { return updateTheme(null); },
        dashboardAccess,
        async allowed(policy) { return (await dashboardAccess()).policies.includes(policy); },
        getClient: client,
        async prepare() { return (await client()).prepare(); },
        async transportStatus() {
            const sdk = await client();
            return sdk.connecting ? "connecting" : sdk.transport.path;
        },
        dashboardNavigated() {
            // Only a move to another page closes the overlay drawers: a page that changes its own query or hash keeps the
            // drawer it opened, and following a link inside a drawer is closed by the drawer's own click handler.
            if (location.pathname !== lastNavigatedPath)
                window.quasarUi?.drawers?.closeOverlays();
            lastNavigatedPath = location.pathname;
            for (const link of document.querySelectorAll(".quasar-nav-link")) {
                const active = new URL(link.href).pathname === location.pathname;
                link.classList.toggle("active", active);
                if (active) link.setAttribute("aria-current", "page"); else link.removeAttribute("aria-current");
            }
        },
        dashboardReady() { window.dispatchEvent(new Event("quasar-wasm-ready")); },
        darkMode() { return document.querySelector(".quasar-shell")?.dataset.theme !== "light"; },
        request: (...args) => guarded(async () => (await client()).request(...args)),
        readText: (plugin, operation, payload) => guarded(async () => {
            const handle = await (await client()).openRead(plugin, operation, payload);
            try { return await new Response(handle.body).text(); }
            finally { await handle.dispose(); }
        }),
        readJson: (plugin, operation, payload) => guarded(async () => {
            const handle = await (await client()).openRead(plugin, operation, payload);
            try { return await new Response(handle.body).json(); }
            finally { await handle.dispose(); }
        }),
        uploadJson: (plugin, operation, payload, document) => guarded(async () => {
            const handle = await (await client()).openWrite(plugin, operation, payload);
            try { return await handle.write(new Blob([document], { type: "application/json" })); }
            finally { await handle.dispose(); }
        }),
        applyBranding(branding) {
            const shell = document.querySelector("#quasar-wasm-shell");
            if (!shell) return;
            shell.dataset.darkPalette = branding.darkPalette;
            shell.dataset.lightPalette = branding.lightPalette;
            const dark = shell.dataset.theme !== "light";
            shell.style.cssText = dark ? branding.darkPalette : branding.lightPalette;
            const logo = shell.querySelector(".quasar-brand-mark");
            logo.dataset.darkLogo = branding.darkLogo;
            logo.dataset.lightLogo = branding.lightLogo;
            logo.src = dark ? branding.darkLogo : branding.lightLogo;
            shell.querySelector(".quasar-brand strong").textContent = branding.appName;
            shell.querySelector(".quasar-brand span").textContent = branding.appSubtitle;
            const footer = shell.querySelector(".quasar-sidebar-footer strong");
            if (footer?.firstChild?.nodeType === Node.TEXT_NODE) footer.firstChild.textContent = branding.appName + " ";
            const icon = document.querySelector("link[rel~='icon']");
            if (icon) icon.href = branding.favicon;
            currentBranding = branding.settings;
            return updateTheme(currentBranding);
        },
        uploadText: (plugin, operation, text) => guarded(async () => {
            const handle = await (await client()).openWrite(plugin, operation);
            try { return await handle.write(new Blob([text], { type: "application/json" })); }
            finally { await handle.dispose(); }
        }),
        async uploadFile(plugin, operation, input, name, size, payload = {}) {
            const file = input.files[0];
            if (!file || file.name !== name || file.size !== size)
                throw new Error("The selected file changed. Select it again.");
            return guarded(async () => {
                const handle = await (await client()).openWrite(plugin, operation, payload);
                try { return await handle.write(file); }
                finally { await handle.dispose(); }
            });
        },
        download: (...args) => guarded(async () => (await client()).download(...args)),
    });
})();
