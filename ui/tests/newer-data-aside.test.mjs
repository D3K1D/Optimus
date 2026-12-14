// node --test ui/tests/   — F-6: the way out of a false "newer data" refusal (shell.setNewerDataAside), host side
// only: the fixture mirrors the shell, and the desktop adapter posts it while the backend is not ready. The screen's
// "Or: Start fresh" line (design v114) is tested in round-2-c.test.mjs.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
const require = createRequire(import.meta.url);
const { createFixtureAdapter } = require('../js/adapter-fixture.js');
const { createDesktopAdapter } = require('../js/adapter-desktop.js');
const fixture = JSON.parse(readFileSync(new URL('../fixtures/m1-simulated-audit.json', import.meta.url), 'utf8'));
const extras = JSON.parse(readFileSync(new URL('../fixtures/m2-extras.json', import.meta.url), 'utf8'));

function memStore() { const m = {}; return { getItem: (k) => (k in m ? m[k] : null), setItem: (k, v) => { m[k] = String(v); } }; }
const NEWER = { code: 'data_newer_than_app', fileVersion: 12, appVersion: 11 };

test('fixture: setNewerDataAside works only while the newer-data refusal is shown, then the app starts', async () => {
  const be = createFixtureAdapter({ fixture, extras, storage: memStore(), timeScale: 0.01 });
  assert.deepEqual(await be.call('shell.setNewerDataAside', {}), { movedAside: false, reason: 'not_newer_data' });
  await be.call('fixture.setBackendState', { state: 'connecting', detail: 'needs_update', reason: NEWER });
  await assert.rejects(be.call('shell.setNewerDataAside', { path: 'x' }), (e) => e.code === -32602);
  const seen = [];
  be.onState((state, info) => seen.push([state, info.detail]));
  assert.deepEqual(await be.call('shell.setNewerDataAside', {}), { movedAside: true });
  assert.deepEqual(seen[0], ['connecting', null]);
  await new Promise((r) => { const t = setInterval(() => { if (seen.some((s) => s[0] === 'ready')) { clearInterval(t); r(); } }, 5); });
  assert.deepEqual(await be.call('shell.setNewerDataAside', {}), { movedAside: false, reason: 'not_newer_data' });
});

test('desktop: setNewerDataAside goes to the shell at once while other calls wait for the backend', async () => {
  const sent = [], fns = [];
  const wv = { postMessage: (m) => sent.push(m), addEventListener: (t, fn) => fns.push(fn), removeEventListener() {} };
  const deliver = (data) => fns.forEach((fn) => fn({ data }));
  const be = createDesktopAdapter(wv);
  deliver({ type: 'backend', state: 'connecting', detail: 'needs_update', reason: NEWER });
  const held = be.call('onboarding.get');
  const aside = be.call('shell.setNewerDataAside', {});
  assert.deepEqual(sent.map((m) => m.method), ['shell.setNewerDataAside']);
  deliver({ type: 'rpc.result', id: sent[0].id, result: { movedAside: true } });
  assert.deepEqual(await aside, { movedAside: true });
  deliver({ type: 'backend', state: 'ready', detail: null });
  assert.deepEqual(sent.map((m) => m.method), ['shell.setNewerDataAside', 'onboarding.get']);
  deliver({ type: 'rpc.result', id: sent[1].id, result: { step: 'complete' } });
  assert.deepEqual(await held, { step: 'complete' });
});
