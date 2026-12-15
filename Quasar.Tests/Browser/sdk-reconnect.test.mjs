import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';

const source = readFileSync(new URL('../../Quasar/wwwroot/quasar-sdk.js', import.meta.url), 'utf8');
const script = source.replace(/import\(new URL\("_quasar\/sdk\/v1\/client\.js", document\.baseURI\)\.href\)/, 'loadClient()');
assert.notEqual(script, source, 'client import stub must apply');

function harness(request, respond, reload) {
    const probes = [];
    let reconnects = 0;
    const window = {
        addEventListener() {}, dispatchEvent() {},
        quasarConfigs: { awaitQuasarReconnect() { reconnects++; return true; } },
    };
    vm.runInNewContext(script, {
        window, URL, Event, AbortSignal, AbortController, Promise, location: { reload },
        document: { baseURI: 'https://dash.test/panel/' },
        loadClient: async () => ({ createClient: () => ({ request }) }),
        async fetch(url) { probes.push(String(url)); return respond(url); },
    });
    return { sdk: window.quasarSdk, probes, get reconnects() { return reconnects; } };
}
const settled = (promise, ms = 20) => Promise.race([promise.then(() => 'resolved', () => 'rejected'),
    new Promise(resolve => setTimeout(() => resolve('pending'), ms))]);

test('a call failing while Quasar is down shows the reconnect popup instead of the error', async () => {
    const h = harness(async () => { throw new Error('Quasar SDK request failed (HTTP 502).'); }, () => ({ ok: false }));
    assert.equal(await settled(h.sdk.request('quasar.core', 'updates.dashboard', {})), 'pending');
    assert.deepEqual(h.probes, ['https://dash.test/panel/api/health']);
    assert.equal(h.reconnects, 1);
});

test('an unreachable health endpoint also counts as an outage', async () => {
    const h = harness(async () => { throw new TypeError('Failed to fetch'); }, () => { throw new TypeError('Failed to fetch'); });
    assert.equal(await settled(h.sdk.request('quasar.core', 'updates.dashboard', {})), 'pending');
    assert.equal(h.reconnects, 1);
});

test('errors from a healthy Quasar reach the page unchanged', async () => {
    const failure = Object.assign(new Error('Security administration permission is required.'), { status: 403 });
    const h = harness(async () => { throw failure; }, () => ({ ok: true }));
    await assert.rejects(h.sdk.request('quasar.core', 'updates.install', {}), error => error === failure);
    assert.equal(h.reconnects, 0);
});

test('cancelled calls are not mistaken for an outage', async () => {
    const h = harness(async () => { throw Object.assign(new Error('aborted'), { name: 'AbortError' }); }, () => ({ ok: false }));
    await assert.rejects(h.sdk.request('quasar.core', 'updates.dashboard', {}), { name: 'AbortError' });
    assert.deepEqual(h.probes, []);
    assert.equal(h.reconnects, 0);
});

test('a permission reload canceling a pending health check cannot schedule a second reload', async () => {
    const started = Promise.withResolvers();
    const health = Promise.withResolvers();
    let reloads = 0;
    const h = harness(async () => { throw new Error('Notifications disabled'); }, url => {
        if (url.pathname.endsWith('/dashboard/access'))
            return { ok: true, json: async () => ({ access: {}, stamp: 'old' }) };
        if (url.pathname.endsWith('/dashboard/access/changes'))
            return { ok: true, json: async () => 'reload' };
        started.resolve();
        return health.promise;
    }, () => {
        reloads++;
        health.reject(new TypeError('NetworkError when attempting to fetch resource.'));
    });
    const call = h.sdk.request('quasar.core', 'notifications.current', {});
    await started.promise;
    await h.sdk.dashboardAccess();
    assert.equal(await settled(call), 'pending');
    assert.equal(reloads, 1);
    assert.equal(h.reconnects, 0);
});
