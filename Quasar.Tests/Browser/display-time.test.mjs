import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';

// ViewerTimeZone passes the viewer's wall clock as milliseconds since 1970-01-01 of that wall clock.
const script = readFileSync(new URL('../../Quasar/wwwroot/quasar-configs.js', import.meta.url), 'utf8');

// Loads quasar-configs.js with the browser's default locale set to `locale`.
function configs(locale) {
    const window = { setTimeout() {} };
    const DateTimeFormat = function (requested, options) {
        assert.equal(requested, undefined, 'the browser locale must be used');
        assert.equal(options.hourCycle, undefined, 'hourCycle must stay unset');
        assert.equal(options.hour12, undefined, 'hour12 must stay unset');
        return new Intl.DateTimeFormat(locale, options);
    };
    vm.runInNewContext(script, { window, document: { baseURI: 'https://quasar.test/' }, URL, Intl: { DateTimeFormat } });
    return window.quasarConfigs;
}

const midnight = Date.UTC(2026, 11, 17, 0, 44, 43);
const afternoon = Date.UTC(2026, 11, 17, 18, 10, 32);

test('zh-CN midnight uses the 24-hour clock (DIS-0207)', () => {
    const zh = configs('zh-CN');
    assert.equal(zh.formatDisplayTime(midnight, false), '2026/12/17 00:44:43');
    assert.equal(zh.formatDisplayTime(midnight, true), '2026/12/17\n00:44:43');
    assert.doesNotMatch(zh.formatDisplayTime(midnight, false), /上午|下午|凌晨/);
});

test('en-US keeps its 12-hour clock', () => {
    const en = configs('en-US');
    // ICU versions differ on the space before AM/PM (U+0020 or U+202F).
    assert.match(en.formatDisplayTime(midnight, false), /^12\/17\/26, 12:44:43\sAM$/);
    assert.match(en.formatDisplayTime(afternoon, true), /^12\/17\/26\n6:10:32\sPM$/);
});

test('the wall clock is printed unchanged, whatever zone the browser is in', () => {
    const de = configs('de-DE');
    assert.equal(de.formatDisplayTime(afternoon, false), '17.12.26, 18:10:32');
});
