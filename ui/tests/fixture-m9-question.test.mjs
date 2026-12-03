// node --test ui/tests/   — m9 §20.3: cards that ask a question carry question: true (as the host's Followups.IsQuestion).
// The cases are shared with the host's QuestionCardTests (ui/fixtures/question-cases.json), so both answer them alike.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
const require = createRequire(import.meta.url);
const { createFixtureAdapter } = require('../js/adapter-fixture.js');
const fixture = JSON.parse(readFileSync(new URL('../fixtures/m1-simulated-audit.json', import.meta.url), 'utf8'));
const extras = JSON.parse(readFileSync(new URL('../fixtures/m2-extras.json', import.meta.url), 'utf8'));
const cases = JSON.parse(readFileSync(new URL('../fixtures/question-cases.json', import.meta.url), 'utf8')).cases;
function memStore() { const m = {}; return { getItem: (k) => (k in m ? m[k] : null), setItem: (k, v) => { m[k] = String(v); } }; }
const key = () => crypto.randomUUID();

test('endsInQuestion answers every shared case as the host does', () => {
  assert.ok(cases.length >= 30);
  for (const c of cases) assert.equal(createFixtureAdapter.endsInQuestion(c.text), c.question, JSON.stringify(c.text));
});

test('report cards ask in their text; AI-added and check-up cards in their title or reason', () => {
  const q = createFixtureAdapter.isQuestion;
  assert.equal(q({ origin: 'report', title: 'Firewall', text: 'Did you turn it off yourself?' }), true);
  assert.equal(q({ origin: 'report', title: 'Is it off?', text: 'The firewall is off.' }), false);
  assert.equal(q({ origin: 'ai', title: 'Do you still use this app?', text: 'It starts with Windows.', why: 'It starts with Windows.' }), true);
  assert.equal(q({ origin: 'ai', title: 'Startup app', text: 'x', why: 'Do you still use it?' }), true);
  assert.equal(q({ origin: 'ai', title: 'Known issue', text: 'Did the last update fail?' }), true);
  assert.equal(q({ origin: 'ai', title: 'Startup app', text: 'It starts with Windows.', why: 'It starts with Windows.' }), false);
});

test('followup.get: the card and the upcoming ones carry question', async () => {
  const be = createFixtureAdapter({ fixture, extras, storage: memStore(), timeScale: 0.01 });
  const o = await be.call('onboarding.get');
  await be.call('onboarding.save', { expectedRevision: o.revision, patch: { inventoryConsent: 'skipped', step: 'complete' } });
  const fin = new Promise((r) => { const off = be.onEvent((e) => { if (e.type === 'scan.finished') { off(); r(e); } }); });
  await be.call('scan.start', { idempotencyKey: key(), intent: 'audit.full', text: 'Begin scan' });
  const reportId = (await fin).payload.reportId;
  const fu = await be.call('followup.get', { reportId });
  for (const c of [fu.card, ...fu.upcoming]) {
    assert.equal(typeof c.question, 'boolean');
    assert.equal(c.question, createFixtureAdapter.endsInQuestion(c.text)); // the fixture's rule cards end "Would you like to …?"
  }
  assert.equal(fu.card.question, true);
});
