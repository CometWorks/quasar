import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';

// SE-3165: quasar-sdk.js and quasar-configs.js together, through a simulated Quasar update restart.
const configs = readFileSync(new URL('../../Quasar/wwwroot/quasar-configs.js', import.meta.url), 'utf8');
const sdkSource = readFileSync(new URL('../../Quasar/wwwroot/quasar-sdk.js', import.meta.url), 'utf8');
const sdk = sdkSource.replace(/import\(new URL\("_quasar\/sdk\/v1\/client\.js", document\.baseURI\)\.href\)/, 'loadClient()');
assert.notEqual(sdk, sdkSource, 'client import stub must apply');

const element = tag => ({
    tag, children: [], attributes: {}, textContent: '', classes: new Set(),
    classList: { toggle(name, on) { on ? this.owner.classes.add(name) : this.owner.classes.delete(name); } },
    appendChild(child) { this.children.push(child); }, replaceChildren() { this.children = []; },
    setAttribute(key, value) { this.attributes[key] = value; }, remove() { this.removed = true; },
});

// Quasar answers, stops for the restart (requests and health fail), then answers again.
function harness() {
    const timers = [], health = [];
    let up = true;
    const shell = element('div');
    const window = {
        location: { href: 'https://quasar.test/panel/settings/updates' },
        addEventListener() {}, dispatchEvent() {},
        setTimeout(callback) { timers.push(callback); },
    };
    const document = {
        baseURI: 'https://quasar.test/panel/',
        body: { contains: child => shell.children.includes(child) },
        createElement(tag) { const created = element(tag); created.classList.owner = created; return created; },
        getElementById: id => id === 'quasar-wasm-shell' ? shell : null,
    };
    const context = vm.createContext({
        window, document, URL, Event, AbortSignal, Promise,
        loadClient: async () => ({ createClient: () => ({
            async request() {
                if (up) return { stage: 'Ready' };
                throw new TypeError('NetworkError when attempting to fetch resource.');
            },
        }) }),
        async fetch(url) {
            health.push(new URL(url).pathname);
            if (!up) throw new TypeError('NetworkError when attempting to fetch resource.');
            return { ok: true, async json() { return { status: 'ok' }; } };
        },
    });
    vm.runInContext(configs, context);
    vm.runInContext(sdk, context);
    timers.shift()(); // page-load resume check
    return {
        window, health, timers,
        get popup() { return window.quasarRestartFeedback; },
        set up(value) { up = value; },
        async tick() {
            assert.ok(timers.length, 'No timer scheduled');
            timers.shift()();
            await new Promise(resolve => setImmediate(resolve));
        },
    };
}

const settled = (promise, ms = 20) => Promise.race([promise.then(() => 'resolved', () => 'rejected'),
    new Promise(resolve => setTimeout(() => resolve('pending'), ms))]);

const steps = popup => popup.steps.map(step => step.classes.has('quasar-restart-feedback-step-done') ? 'done'
    : step.classes.has('quasar-restart-feedback-step-active') ? 'active' : 'todo');

test('an outage during an armed update shows update progress and reloads into the new release', async () => {
    const h = harness();
    h.window.quasarConfigs.armUpdateCutover({
        title: 'Updating Quasar to 1.7.1.32', showFeedback: true, requireUnhealthy: true, maxWaitMs: 600000,
        pollingMessage: 'Waiting for the new release.', successMessage: 'Quasar is back.',
        steps: ['Hand over to the updater', 'Stop current Quasar', 'Replace and start the new release', 'Reload Updates'],
    });
    assert.equal(await settled(h.window.quasarSdk.request('quasar.core', 'updates.dashboard', {})), 'resolved');

    // The updater stops Quasar between two polls: the poll never reports the transport error.
    h.up = false;
    assert.equal(await settled(h.window.quasarSdk.request('quasar.core', 'updates.dashboard', {})), 'pending');
    assert.equal(h.popup.title.textContent, 'Updating Quasar to 1.7.1.32');

    await h.tick(); // health still fails while the application is replaced
    assert.match(h.popup.status.textContent, /^Stage 3 of 4 · Waiting for the new release\./);
    assert.deepEqual(steps(h.popup), ['done', 'done', 'active', 'todo']);
    assert.equal(h.window.location.href, 'https://quasar.test/panel/settings/updates');

    h.up = true; // the new release starts and passes its health check
    await h.tick();
    assert.match(h.popup.status.textContent, /^Stage 4 of 4 · Quasar is back\./);
    assert.deepEqual(steps(h.popup), ['done', 'done', 'done', 'active']);
    h.window.location.href = '';
    await h.tick();
    assert.equal(h.window.location.href, 'https://quasar.test/panel/settings/updates');
    assert.ok(h.health.every(path => path === '/panel/api/health'));
});

test('without an armed update the outage shows the generic reconnect popup', async () => {
    const h = harness();
    h.window.quasarConfigs.armUpdateCutover({ title: 'Updating Quasar to 1.7.1.32' });
    h.window.quasarConfigs.disarmUpdateCutover();
    h.up = false;
    assert.equal(await settled(h.window.quasarSdk.request('quasar.core', 'updates.dashboard', {})), 'pending');
    assert.equal(h.popup.title.textContent, 'Quasar connection interrupted');
});
