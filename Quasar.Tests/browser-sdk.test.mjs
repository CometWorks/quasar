import test from "node:test";
import assert from "node:assert/strict";
import { createClient, QuasarSdkError } from "../Quasar/wwwroot/_quasar/sdk/v1/client.js";

const originalFetch = globalThis.fetch;
const originalLocation = globalThis.location;
// Each test stands for a fresh page; panel state, including cached session tokens, is per page.
test.beforeEach(() => { delete globalThis[Symbol.for("Quasar.SDK.v1.panels")]; globalThis.location = { href: "https://dash.test/my-panel/_quasar/plugins/viewer/", origin: "https://dash.test" }; });
test.afterEach(() => { globalThis.fetch = originalFetch; globalThis.location = originalLocation; });

test("preserves the explicit panel prefix, antiforgery, credentials and cancellation", async () => {
    const calls = [];
    globalThis.fetch = async (url, options) => {
        calls.push({ url: String(url), options });
        return Response.json(calls.length === 1 ? { version: 1, headerName: "RequestVerificationToken", requestToken: "csrf" } : { answer: 42 });
    };
    const abort = new AbortController();
    const signal = abort.signal;
    const client = createClient({ baseUrl: "https://dash.test/my-panel/" });
    assert.deepEqual(await client.request("example.plugin", "read", {}, { signal }), { answer: 42 });
    assert.equal(calls[0].url, "https://dash.test/my-panel/_quasar/sdk/v1/session");
    assert.equal(calls[1].url, "https://dash.test/my-panel/_quasar/sdk/v1/operations/example.plugin/read");
    for (const { options } of calls) {
        assert.ok(options.signal instanceof AbortSignal);
        assert.equal(options.credentials, "same-origin");
        assert.equal(options.redirect, "error");
        assert.equal(options.cache, "no-store");
    }
    assert.equal(calls[1].options.headers.RequestVerificationToken, "csrf");
});

test("rejects a foreign base, raw destination IDs and oversized control payloads", async () => {
    globalThis.fetch = () => { throw new Error("must not call fetch"); };
    assert.throws(() => createClient({ baseUrl: "https://other.test/" }), TypeError);
    const client = createClient({ baseUrl: "https://dash.test/my-panel/" });
    await assert.rejects(client.request("../other", "read"), TypeError);
    await assert.rejects(client.request("example.plugin", "read", { bytes: "x".repeat(65536) }), TypeError);
});

test("reports access denial without replaying an operation", async () => {
    let calls = 0;
    globalThis.fetch = async () => {
        calls++;
        return calls === 1 ? Response.json({ version: 1, headerName: "csrf", requestToken: "token" })
            : Response.json({ detail: "Forbidden" }, { status: 403 });
    };
    await assert.rejects(createClient({ baseUrl: "https://dash.test/my-panel/" }).request("example.plugin", "write"),
        error => error instanceof QuasarSdkError && error.status === 403);
    assert.equal(calls, 2);
});

test("rejects protocol mismatch before sending the operation", async () => {
    let calls = 0;
    globalThis.fetch = async () => { calls++; return Response.json({ version: 2, headerName: "csrf", requestToken: "token" }); };
    await assert.rejects(createClient({ baseUrl: "https://dash.test/my-panel/" }).request("example.plugin", "read"),
        error => error.status === 426);
    assert.equal(calls, 1);
});

test("binary reads remain pull-driven and dispose their owned lease", async () => {
    const calls = [];
    const id = "a".repeat(32);
    let pulls = 0;
    globalThis.fetch = async (url, options) => {
        calls.push({ url: String(url), options });
        if (String(url).endsWith("/session")) return Response.json({ version: 1, headerName: "csrf", requestToken: "token" });
        if (String(url).endsWith("/example.plugin/file")) return Response.json({ id, kind: "read", url: `/my-panel/_quasar/sdk/v1/resources/${id}` });
        if (options.method === "DELETE") return new Response(null, { status: 204 });
        return new Response(new ReadableStream({ pull(controller) { pulls++; controller.enqueue(new Uint8Array(65536)); } }));
    };
    const client = createClient({ baseUrl: "https://dash.test/my-panel/" });
    const file = await client.openRead("example.plugin", "file");
    assert.ok(pulls <= 1);
    const reader = file.body.getReader();
    assert.equal((await reader.read()).value.length, 65536);
    await reader.cancel();
    await file.dispose();
    assert.equal(calls.filter(call => call.options.method === "DELETE").length, 1);
    assert.equal(calls[2].options.signal.aborted, true);
    client.dispose();
});

test("disposing a completed read sends no cleanup request", async () => {
    const id = "a".repeat(32);
    const methods = [];
    globalThis.fetch = async (url, options) => {
        methods.push(options.method ?? "GET");
        if (String(url).endsWith("/session")) return Response.json({ version: 1, headerName: "csrf", requestToken: "token" });
        if (String(url).endsWith("/example.plugin/file")) return Response.json({ id, kind: "read", url: `/my-panel/_quasar/sdk/v1/resources/${id}` });
        return new Response("complete");
    };
    const client = createClient({ baseUrl: "https://dash.test/my-panel/" });
    const file = await client.openRead("example.plugin", "file");
    assert.equal(await new Response(file.body).text(), "complete");
    await file.dispose();
    client.dispose();
    assert.deepEqual(methods, ["GET", "POST", "GET"]);
});

test("uploads are single-use and carry cancellation and antiforgery", async () => {
    const calls = [];
    const id = "b".repeat(32);
    globalThis.fetch = async (url, options) => {
        calls.push({ url: String(url), options });
        if (String(url).endsWith("/session")) return Response.json({ version: 1, headerName: "csrf", requestToken: "token" });
        if (String(url).endsWith("/example.plugin/upload")) return Response.json({ id, kind: "upload", url: `/my-panel/_quasar/sdk/v1/resources/${id}` });
        return Response.json({ committed: true });
    };
    const client = createClient({ baseUrl: "https://dash.test/my-panel/" });
    const upload = await client.openWrite("example.plugin", "upload");
    const bytes = new Blob([new Uint8Array([1, 2, 3])]);
    assert.deepEqual(await upload.write(bytes), { committed: true });
    assert.equal(calls[2].options.method, "PUT");
    assert.equal(calls[2].options.body, bytes);
    assert.equal(calls[2].options.headers.csrf, "token");
    await assert.rejects(upload.write(bytes), /single-use/);
    await upload.dispose();
    assert.equal(calls.length, 3);
    client.dispose();
    await assert.rejects(client.request("example.plugin", "read"), /disposed/);
});

test("subscription disposal closes its resource without replay", async () => {
    const id = "c".repeat(32);
    let deleted = 0;
    globalThis.fetch = async (url, options) => {
        if (String(url).endsWith("/session")) return Response.json({ version: 1, headerName: "csrf", requestToken: "token" });
        if (String(url).endsWith("/example.plugin/watch")) return Response.json({ id, kind: "subscription", url: `/my-panel/_quasar/sdk/v1/resources/${id}` });
        if (options.method === "DELETE") { deleted++; return new Response(null, { status: 204 }); }
        return new Response('{"value":1}\n{"value":2}\n', { headers: { "Content-Type": "application/x-ndjson" } });
    };
    const client = createClient({ baseUrl: "https://dash.test/my-panel/" });
    for await (const item of client.subscribe("example.plugin", "watch")) { assert.equal(item.value, 1); break; }
    assert.equal(deleted, 1);
    client.dispose();
});

test("parallel plugin clients share four transfer slots and cancel queued work", async () => {
    let reserved = 0;
    let sessions = 0;
    globalThis.fetch = async (url, options) => {
        if (String(url).endsWith("/session")) { sessions++; return Response.json({ version: 1, headerName: "csrf", requestToken: "token" }); }
        if (String(url).endsWith("/example.plugin/file")) {
            const id = (++reserved).toString(16).padStart(32, "0");
            return Response.json({ id, kind: "read", url: `/my-panel/_quasar/sdk/v1/resources/${id}` });
        }
        if (options.method === "DELETE") return new Response(null, { status: 204 });
        return new Response(new ReadableStream({ pull() {} }));
    };
    const clients = Array.from({ length: 2 }, () => createClient({ baseUrl: "https://dash.test/my-panel/" }));
    const open = () => clients[reserved % 2].openRead("example.plugin", "file");
    const streams = await Promise.all(Array.from({ length: 4 }, open));
    assert.equal(reserved, 4);
    assert.equal(sessions, 1, "initial browser session setup is coalesced");
    let completed = false;
    const waiting = open().then(value => { completed = true; return value; });
    const stop = new AbortController();
    const cancelled = clients[1].openRead("example.plugin", "file", {}, { signal: stop.signal });
    stop.abort();
    await assert.rejects(cancelled);
    await new Promise(resolve => setTimeout(resolve, 10));
    assert.equal(completed, false);
    assert.equal(reserved, 4);
    await streams[0].dispose();
    const next = await waiting;
    assert.equal(reserved, 5);
    await Promise.all([...streams, next].map(stream => stream.dispose()));
    clients.forEach(client => client.dispose());
});

test("back-forward suspension cancels work without permanently disposing the restored client", async t => {
    const previousAdd = globalThis.addEventListener;
    const previousRemove = globalThis.removeEventListener;
    let pagehide;
    globalThis.addEventListener = (name, callback) => { if (name === "pagehide") pagehide = callback; };
    globalThis.removeEventListener = () => {};
    t.after(() => { globalThis.addEventListener = previousAdd; globalThis.removeEventListener = previousRemove; });
    let writes = 0;
    globalThis.fetch = async url => String(url).endsWith("/session")
        ? Response.json({ version: 1, headerName: "csrf", requestToken: "token" })
        : Response.json({ writes: ++writes });
    const client = createClient({ baseUrl: "https://dash.test/my-panel/" });
    await client.request("example.plugin", "write");
    pagehide({ persisted: true });
    assert.equal(writes, 1, "suspension does not replay a mutation");
    assert.deepEqual(await client.request("example.plugin", "write"), { writes: 2 });
    pagehide({ persisted: false });
    await assert.rejects(client.request("example.plugin", "write"), /disposed/);
});

test("tunnelled operations reuse session tokens and refresh them after a rejection", async () => {
    const urls = [];
    let reject = false;
    globalThis.fetch = async url => {
        urls.push(String(url));
        if (String(url).endsWith("/session")) return Response.json({ version: 1, headerName: "csrf", requestToken: "token" + urls.length });
        if (reject) { reject = false; return Response.json({ detail: "Invalid antiforgery token." }, { status: 400 }); }
        return Response.json({ ok: true });
    };
    const client = createClient({ baseUrl: "https://dash.test/my-panel/" });
    for (let i = 0; i < 3; i++) await client.request("example.plugin", "read");
    assert.equal(urls.filter(url => url.endsWith("/session")).length, 1, "one session round trip serves later operations");
    reject = true;
    assert.deepEqual(await client.request("example.plugin", "write"), { ok: true }, "a stale antiforgery token is refreshed once");
    assert.equal(urls.filter(url => url.endsWith("/session")).length, 2);
    assert.equal(urls.filter(url => url.endsWith("/write")).length, 2);
    client.dispose();
});

test("other rejections are not retried and fetch fresh tokens next time", async () => {
    const urls = [];
    globalThis.fetch = async url => {
        urls.push(String(url));
        if (String(url).endsWith("/session")) return Response.json({ version: 1, headerName: "csrf", requestToken: "token" });
        if (String(url).endsWith("/write")) return Response.json({ detail: "Forbidden" }, { status: 403 });
        return Response.json({ ok: true });
    };
    const client = createClient({ baseUrl: "https://dash.test/my-panel/" });
    await client.request("example.plugin", "read");
    await assert.rejects(client.request("example.plugin", "write"), error => error.status === 403);
    assert.equal(urls.filter(url => url.endsWith("/write")).length, 1);
    await client.request("example.plugin", "read");
    assert.equal(urls.filter(url => url.endsWith("/session")).length, 2);
    client.dispose();
});

test("session setup rides out a brief gateway outage without sending an operation twice", async t => {
    t.mock.timers.enable({ apis: ["setTimeout"] });
    const urls = [];
    let sessions = 0;
    globalThis.fetch = async url => {
        urls.push(String(url));
        if (String(url).endsWith("/session")) {
            if (++sessions === 1) throw new TypeError("Failed to fetch");
            if (sessions === 2) return new Response("<html>Bad gateway</html>", { status: 502 });
            return Response.json({ version: 1, headerName: "csrf", requestToken: "token" });
        }
        return Response.json({ ok: true });
    };
    const client = createClient({ baseUrl: "https://dash.test/my-panel/" });
    const result = client.request("example.plugin", "read");
    for (let i = 0; i < 20 && sessions < 3; i++) { await new Promise(resolve => setImmediate(resolve)); t.mock.timers.tick(1500); }
    assert.deepEqual(await result, { ok: true });
    assert.equal(sessions, 3);
    assert.equal(urls.filter(url => url.endsWith("/read")).length, 1);
    client.dispose();
});

test("a lasting gateway failure names its HTTP status", async t => {
    t.mock.timers.enable({ apis: ["setTimeout"] });
    let sessions = 0;
    globalThis.fetch = async () => { sessions++; return new Response("Service unavailable", { status: 503 }); };
    const client = createClient({ baseUrl: "https://dash.test/my-panel/" });
    const rejected = assert.rejects(client.request("example.plugin", "read"), error => error instanceof QuasarSdkError
        && error.status === 503 && error.message === "Quasar SDK request failed (HTTP 503).");
    for (let i = 0; i < 20 && sessions < 3; i++) { await new Promise(resolve => setImmediate(resolve)); t.mock.timers.tick(1500); }
    await rejected;
    assert.equal(sessions, 3);
    client.dispose();
});
