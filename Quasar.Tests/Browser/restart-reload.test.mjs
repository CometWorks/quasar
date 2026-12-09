import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';

const script = readFileSync(new URL('../../Quasar/wwwroot/quasar-configs.js', import.meta.url), 'utf8');
const response = (payload, ok = true) => ({ ok, async json() { return payload; } });

function harness(replies, base = '/', { timeout = ms => AbortSignal.timeout(ms) } = {}) {
    const requests = [], timers = [], storage = new Map();
    const window = {
        location: { href: '' },
        dispatchEvent() {},
        sessionStorage: {
            getItem: key => storage.get(key),
            setItem: (key, value) => storage.set(key, value),
            removeItem: key => storage.delete(key)
        },
        setTimeout(callback) { timers.push(callback); }
    };
    vm.runInNewContext(script, {
        window, document: { baseURI: 'https://quasar.test' + base }, URL, Event, AbortSignal: { timeout },
        async fetch(url, options) {
            requests.push({ path: url.pathname, ...options });
            assert.ok(replies.length, 'Unexpected request: ' + url);
            const reply = replies.shift();
            if (reply instanceof Error) throw reply;
            if (typeof reply === 'function') return reply(options);
            return reply;
        }
    });
    // Finish the page-load resume callback before starting a new update session.
    timers.shift()();
    return {
        window, requests, timers, storage,
        async tick() {
            assert.ok(timers.length, 'No timer scheduled');
            timers.shift()();
            await new Promise(resolve => setImmediate(resolve));
        },
        start(options = {}) {
            window.quasarConfigs.reloadWhenHealthy('/settings/updates', {
                expectedVersion: '1.3.2.123', initialDelayMs: 0, ...options
            });
        }
    };
}

test('restart feedback shows completed stages in an accessible progress bar', () => {
    const element = tag => ({
        tag, children: [], attributes: {}, classList: { toggle() {} },
        appendChild(child) { this.children.push(child); },
        replaceChildren() { this.children = []; },
        setAttribute(key, value) { this.attributes[key] = value; }
    });
    const shell = element('div');
    const document = {
        body: { contains: child => shell.children.includes(child) },
        createElement: element,
        getElementById: id => id === 'quasar-wasm-shell' ? shell : null
    };
    const events = [];
    const window = { setTimeout() {}, dispatchEvent(event) { events.push(event.type); } };
    vm.runInNewContext(script, { window, document, URL, Event });
    window.quasarConfigs.showRestartFeedback();
    const state = window.quasarRestartFeedback;
    assert.deepEqual(shell.children, [state.root]);
    assert.equal(state.progress.tag, 'progress');
    assert.equal(state.progress.attributes['aria-label'], 'Restart steps completed');
    assert.equal(state.progress.max, 4);
    assert.equal(state.progress.value, 0);
    assert.deepEqual(events, ['quasar-restart-feedback-changed']);
    window.quasarConfigs.updateRestartFeedback('Checking worker health', 'health');
    assert.equal(state.progress.value, 2);
    window.quasarConfigs.updateRestartFeedback('Reloading', 'reload');
    assert.equal(state.progress.value, 4);
    window.quasarConfigs.showRestartFeedback({ steps: ["Detected", "Check health", "Reload"] });
    assert.equal(state.progress.max, 3);
    window.quasarConfigs.updateRestartFeedback("Checking health", "health");
    assert.equal(state.progress.value, 1);
    window.quasarConfigs.updateRestartFeedback("Timed out", "timeout");
    assert.equal(state.progress.value, 1);
    assert.match(state.status.textContent, /^Stage 2 of 3/);
});

for (const base of ['/', '/my-panel/']) {
    test(`update waits for the target version with status-only health at ${base}`, async () => {
        const h = harness([
            response({ status: 'ok' }), response({ version: '1.3.2.122' }),
            response({ status: 'ok' }), response({ version: '1.3.2.123' })
        ], base);
        h.start();
        await h.tick();
        assert.equal(h.window.location.href, '');
        await h.tick();
        assert.equal(h.window.location.href, '');
        await h.tick();
        assert.equal(h.window.location.href, 'https://quasar.test' + base + 'settings/updates');
        assert.deepEqual(h.requests.map(request => request.path),
            [base + 'api/health', base + 'api/version', base + 'api/health', base + 'api/version']);
        assert.ok(h.requests.every(request => request.cache === 'no-store'));
        assert.ok(h.requests.every(request => request.signal instanceof AbortSignal));
        assert.equal(h.requests[1].redirect, 'error');
        assert.equal(h.storage.size, 0);
    });
}

for (const payload of [{ version: '1.3.2.123' }, { Version: '1.3.2.123' }]) {
    test(`rollback accepts legacy health payload ${JSON.stringify(payload)}`, async () => {
        const h = harness([response({ status: 'ok', ...payload })]);
        h.start();
        await h.tick();
        await h.tick();
        assert.ok(h.window.location.href.endsWith('/settings/updates'));
        assert.equal(h.requests.length, 1);
    });
}

test('restart without a target version needs only health after the outage', async () => {
    const h = harness([new Error('Worker stopped'), response({ status: 'ok' })]);
    h.start({ expectedVersion: '', requireUnhealthy: true });
    await h.tick();
    await h.tick();
    await h.tick();
    assert.ok(h.window.location.href.endsWith('/settings/updates'));
    assert.ok(h.requests.every(request => request.path === '/api/health'));
});

test('denied or missing version responses keep polling', async () => {
    const h = harness([
        response({ status: 'ok' }), response(null, false),
        response({ status: 'ok' }), response({})
    ]);
    h.start();
    await h.tick();
    await h.tick();
    assert.equal(h.window.location.href, '');
    assert.equal(h.timers.length, 1);
});

test('a superseded poll cannot reload after its version request completes', async () => {
    let resolveVersion;
    const version = new Promise(resolve => { resolveVersion = resolve; });
    const h = harness([response({ status: 'ok' }), version]);
    h.start();
    await h.tick();
    h.window.quasarConfigs.clearRestartFeedback();
    resolveVersion(response({ version: '1.3.2.123' }));
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(h.window.location.href, '');
    assert.equal(h.timers.length, 0);
});

for (const path of ['health', 'version']) {
    test(`a hung ${path} request times out and update recovery continues`, async () => {
        const deadlines = [];
        const hung = options => new Promise((resolve, reject) => options.signal.addEventListener('abort', () => reject(options.signal.reason)));
        const h = harness([
            ...(path === 'version' ? [response({ status: 'ok' })] : []), hung,
            response({ status: 'ok' }), response({ version: '1.3.2.123' })
        ], '/jack/', { timeout(ms) {
            assert.equal(ms, 5000);
            const abort = new AbortController(); deadlines.push(abort); return abort.signal;
        } });
        h.start();
        await h.tick();
        assert.equal(h.window.location.href, '');
        assert.equal(h.timers.length, 0, 'A probe must not overlap its pending request');
        deadlines.at(-1).abort(new DOMException('Timed out', 'TimeoutError'));
        await new Promise(resolve => setImmediate(resolve));
        await h.tick();
        await h.tick();
        assert.equal(h.window.location.href, 'https://quasar.test/jack/settings/updates');
    });
}

test('a lost connection shows the reconnect popup and reloads the current page when Quasar is back', async () => {
    const h = harness([response({ status: 'Healthy' })], '/my-panel/');
    const shown = [];
    h.window.quasarConfigs.showRestartFeedback = options => { shown.push(options.title); return true; };
    h.window.quasarConfigs.updateRestartFeedback = () => true;
    h.window.location.href = 'https://quasar.test/my-panel/servers/alpha';
    assert.equal(h.window.quasarConfigs.awaitQuasarReconnect(), true);
    assert.equal(h.window.quasarConfigs.awaitQuasarReconnect(), true);
    assert.deepEqual(shown, ['Quasar connection interrupted'], 'one popup for many failed calls');
    assert.equal(h.storage.size, 1, 'the wait survives a manual reload');
    h.window.location.href = '';
    await h.tick();
    await h.tick();
    assert.equal(h.window.location.href, 'https://quasar.test/my-panel/servers/alpha');
    assert.equal(h.storage.size, 0);
    assert.deepEqual(h.requests.map(request => request.path), ['/my-panel/api/health']);
});

test('a reconnect started by a page that was left is not resumed by the next page', () => {
    const storage = new Map(), timers = [];
    let navigations = 0;
    const load = href => {
        const window = {
            location: { get href() { return href; }, set href(value) { navigations++; href = value; } },
            dispatchEvent() {},
            sessionStorage: {
                getItem: key => storage.get(key),
                setItem: (key, value) => storage.set(key, value),
                removeItem: key => storage.delete(key)
            },
            setTimeout(callback) { timers.push(callback); }
        };
        vm.runInNewContext(script, { window, document: { baseURI: 'https://quasar.test/' }, URL, Event,
            AbortSignal: { timeout: () => undefined }, async fetch() { return response({}); } });
        window.quasarConfigs.showRestartFeedback = () => true;
        window.quasarConfigs.updateRestartFeedback = () => true;
        return window;
    };
    // The worker page loses contact while the browser is already leaving it for the configs page.
    const left = load('https://quasar.test/fixture/worker-tool');
    timers.length = 0;
    left.quasarConfigs.awaitQuasarReconnect();
    assert.ok(storage.size, 'the reconnect is persisted');
    timers.length = 0;
    const next = load('https://quasar.test/configs?profileId=survival');
    timers.shift()();
    assert.equal(storage.size, 0, 'the next page drops the reconnect');
    assert.equal(next.location.href, 'https://quasar.test/configs?profileId=survival');
    assert.equal(navigations, 0);
    // A reload of the page that lost contact still resumes it.
    const lost = load('https://quasar.test/fixture/worker-tool');
    timers.length = 0;
    lost.quasarConfigs.awaitQuasarReconnect();
    timers.length = 0;
    load('https://quasar.test/fixture/worker-tool#details');
    timers.shift()();
    assert.equal(storage.size, 1, 'the same page resumes its reconnect');
});
