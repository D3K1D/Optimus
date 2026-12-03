// node --test ui/tests/   — m9 §21 P4: the fixture-only hooks a tester uses from the console to reach states the app tests reach
// with their harness (app-full.mjs plainCards and gate): fixture.setQuestions, fixture.holdNext / fixture.release,
// fixture.answerNext and fixture.uninstallSample (a card's uninstall refused with Open Windows Settings).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { startFullApp, byClass, button, text } from './app-full.mjs';
const require = createRequire(import.meta.url);
const { createFixtureAdapter } = require('../js/adapter-fixture.js');
const fixture = JSON.parse(readFileSync(new URL('../fixtures/m1-simulated-audit.json', import.meta.url), 'utf8'));
const extras = JSON.parse(readFileSync(new URL('../fixtures/m2-extras.json', import.meta.url), 'utf8'));
function memStore() { const m = {}; return { getItem: (k) => (k in m ? m[k] : null), setItem: (k, v) => { m[k] = String(v); } }; }
const key = () => crypto.randomUUID();
const tick = (ms = 0) => new Promise((r) => setTimeout(r, ms));

async function withReport(storage) {
  const be = createFixtureAdapter({ fixture, extras, storage: storage || memStore(), timeScale: 0.01 });
  const fin = new Promise((r) => { const off = be.onEvent((e) => { if (e.type === 'scan.finished') { off(); r(e.payload.reportId); } }); });
  await be.call('scan.start', { idempotencyKey: key(), intent: 'audit.full', text: 'Begin scan' });
  return { be, reportId: await fin };
}

test('fixture.setQuestions {plain}: no card is a question while on; kept across a restart; off again restores the marks', async () => {
  const storage = memStore();
  const { be, reportId } = await withReport(storage);
  assert.equal((await be.call('followup.get', { reportId })).card.question, true, 'the fixture cards ask');
  assert.deepEqual(await be.call('fixture.setQuestions', { plain: true }), { plain: true });
  const fu = await be.call('followup.get', { reportId });
  assert.ok([fu.card].concat(fu.upcoming).every((c) => c.question === false));
  const again = createFixtureAdapter({ fixture, extras, storage, timeScale: 0.01 });
  assert.equal((await again.call('followup.get', { reportId })).card.question, false, 'kept, as a reload');
  await again.call('fixture.setQuestions', { plain: false });
  assert.equal((await again.call('followup.get', { reportId })).card.question, true);
});

test('fixture.holdNext / fixture.release: the method waits, then runs as usual; answerNext answers once; fixture.* cannot be gated', async () => {
  const { be, reportId } = await withReport();
  await be.call('fixture.holdNext', { method: 'report.get' });
  let got = null;
  const p = be.call('report.get', { reportId }).then((r) => { got = r; });
  await tick(20);
  assert.equal(got, null, 'held');
  assert.deepEqual(await be.call('fixture.release', { method: 'report.get' }), { released: 1 });
  await p;
  assert.equal(got.reportId, reportId);
  assert.equal((await be.call('report.get', { reportId })).reportId, reportId, 'not held again');
  await be.call('fixture.answerNext', { method: 'shell.approvePlan', result: { status: 'declined' } });
  assert.deepEqual(await be.call('shell.approvePlan', { planId: 'plan-none' }), { status: 'declined' });
  await assert.rejects(be.call('shell.approvePlan', { planId: 'plan-none' }), (e) => e.code === -32001, 'once, then the real method');
  await assert.rejects(be.call('fixture.holdNext', { method: 'fixture.release' }), (e) => e.code === -32602);
  await assert.rejects(be.call('fixture.answerNext', { method: 'fixture.setQuestions', result: {} }), (e) => e.code === -32602);
});

test('fixture.uninstallSample: a card’s uninstall (Fix for me) is refused as that sample → the blocked panel with Open Windows Settings', async () => {
  const app = await startFullApp();
  await app.inner.call('fixture.uninstallSample', { sample: 'script' });
  await app.inner.call('fixture.setFixReply', { mode: 'uninstall' });
  const cid = app.reportCardId();
  await app.click(button(app.card(cid), 'Fix for me'));
  await app.until(() => app.panel(cid) && button(app.panel(cid), 'Open Windows Settings'), 'the blocked panel');
  assert.ok(text(app.panel(cid)).includes('Use Windows Settings for this one.'), text(app.panel(cid)));
  assert.equal(byClass(app.card(cid), 'ot-uninstall').length, 0);
  // Used once: the next one is the studio sample again.
  assert.equal((await app.inner.call('fixture.proposeUninstall', {})).status, 'awaiting_user');
  await assert.rejects(app.inner.call('fixture.uninstallSample', { sample: 'nope' }), (e) => e.code === -32602);
});
