// language.js: where Studio takes the platform's language from, and the direction it sets before the app starts.
// Run with: node --test studio/ElsaStudio.Host.Tests/language.test.mjs
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { runInNewContext } from 'node:vm';

const script = readFileSync(new URL('../ElsaStudio.Host/wwwroot/language.js', import.meta.url), 'utf8');

function storage(values = {}) {
  const items = new Map(Object.entries(values));
  return { getItem: (k) => items.get(k) ?? null, setItem: (k, v) => items.set(k, String(v)) };
}

function load({ search = '', local = storage(), session = storage() } = {}) {
  const page = {};
  const window = { location: { search }, localStorage: local, sessionStorage: session };
  runInNewContext(script, { window, document: { documentElement: page, addEventListener() {} }, URLSearchParams });
  return { culture: window.elsaStudioCulture(), lang: page.lang, dir: page.dir, local, session };
}

test('nothing said: English, left to right, and the platform decides nothing', () => {
  const { culture, lang, dir } = load();
  assert.deepEqual([culture, lang, dir], [null, 'en', 'ltr']);
});

test('the address names Arabic: ar, right to left', () => {
  for (const asked of ['ar', 'ar-SA', 'ar-EG']) {
    const { culture, lang, dir } = load({ search: `?tenant=acme&culture=${asked}` });
    assert.deepEqual([culture, lang, dir], ['ar', 'ar', 'rtl']);
  }
});

test('the address is kept for the sign-in redirect, which loses it', () => {
  const session = storage();
  load({ search: '?culture=ar', session });
  assert.equal(load({ session }).culture, 'ar');
});

test('on the same origin, the client\'s saved language is read, and a newer one replaces the remembered one', () => {
  const session = storage({ 'elsa-studio.culture': 'ar' });
  const { culture, dir } = load({ local: storage({ 'mb.culture': 'en' }), session });
  assert.deepEqual([culture, dir], ['en-US', 'ltr']);
});

test('the address wins over the client\'s saved language', () => {
  assert.equal(load({ search: '?culture=ar', local: storage({ 'mb.culture': 'en' }) }).culture, 'ar');
});

test('a language Studio does not offer, or a malformed one, is ignored', () => {
  for (const asked of ['fr', 'arabic', 'ar"><script>', '']) {
    const { culture, dir } = load({ search: `?culture=${encodeURIComponent(asked)}` });
    assert.deepEqual([culture, dir], [null, 'ltr']);
  }
});

test('the platform\'s language does not overwrite the culture Studio saved', () => {
  const local = storage({ BlazorCulture: 'en-US' });
  load({ search: '?culture=ar', local });
  assert.equal(local.getItem('BlazorCulture'), 'en-US');
});

test('without a platform language the saved culture decides, and a saved ar-SA becomes ar', () => {
  const { culture, dir, local } = load({ local: storage({ BlazorCulture: 'ar-SA' }) });
  assert.deepEqual([culture, dir, local.getItem('BlazorCulture')], [null, 'rtl', 'ar']);
});

test('blocked storage does not stop the page', () => {
  const blocked = { getItem() { throw new Error('blocked'); }, setItem() { throw new Error('blocked'); } };
  assert.equal(load({ search: '?culture=ar', local: blocked, session: blocked }).culture, 'ar');
});
