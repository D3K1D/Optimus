// node --test ui/tests/   — review of the Fix for me UI (deck request generations), on the real app: AppFlow and every
// component with its own state (mini-react.mjs), on the fixture backend.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { startFullApp, text } from './app-full.mjs';

const cardFix = (state, extra) => Object.assign({ state, by: 'Claude', taskId: 'task-00000000000000aa', attemptId: 'fix-00000000000000a1', planId: null, operationId: null,
  requestId: null, opinion: null, code: null, updatedAt: new Date().toISOString() }, extra);
const withFix = (deck, cid, fx) => Object.assign({}, deck, {
  card: deck.card && deck.card.id === cid ? Object.assign({}, deck.card, { fix: fx }) : deck.card,
  upcoming: (deck.upcoming || []).map((c) => (c && c.id === cid ? Object.assign({}, c, { fix: fx }) : c)) });

/* ---------- 1: a deck reply older than the newest accepted one is dropped ---------- */
test('generations: snapshot A (before a card.fix event) returning after snapshot B (after it) doesn’t bring the older deck back', async () => {
  const app = await startFullApp();
  const cid = app.reportCardId();
  let releaseA = null;
  app.gate = (m, p, run) => (m === 'followup.get' ? run().then((r) => new Promise((res) => { releaseA = () => res(r); })) : undefined);
  app.resume();   // A: the deck is read again (held)
  await app.until(() => !!releaseA, 'snapshot A on its way');
  const fx = cardFix('working');
  app.gate = (m, p, run) => (m === 'followup.get' ? run().then((r) => withFix(r, cid, fx)) : undefined);   // B: the host's deck now has the fix
  app.emit({ stream: 'user', type: 'card.fix', payload: { cardId: cid, reportId: null, fix: fx } });
  app.resume();
  await app.settle(150);
  assert.ok(text(app.panel(cid)).includes('Claude is looking into it…'), 'B installed');
  app.gate = null;
  releaseA();
  await app.settle(150);
  assert.ok(app.panel(cid) && text(app.panel(cid)).includes('Claude is looking into it…'), 'A, older than B, was dropped');
});
