// node --test ui/tests/   — UI review E/P: the deck's counts. While check-up cards arrive the total holds still (they are
// counted apart as new); a card put off with Later stays in "n to review" and shows as "1 for later" on the deck line
// (design v111/v112). followup.snoozed lists the card and followup.unsnooze brings it back. The fixture
// mirrors the host's Followups.Counts; the pure helpers (connection-state.js) and the real app on the fixture are checked.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { startFullApp, all, byClass, button, text } from './app-full.mjs';
const require = createRequire(import.meta.url);
const { createFixtureAdapter } = require('../js/adapter-fixture.js');
const CS = require('../js/connection-state.js');
const fixture = JSON.parse(readFileSync(new URL('../fixtures/m1-simulated-audit.json', import.meta.url), 'utf8'));
const extras = JSON.parse(readFileSync(new URL('../fixtures/m2-extras.json', import.meta.url), 'utf8'));

function memStore() { const m = {}; return { getItem: (k) => (k in m ? m[k] : null), setItem: (k, v) => { m[k] = String(v); } }; }
const key = () => crypto.randomUUID();
const waitFor = (be, pred) => new Promise((r) => { const off = be.onEvent((e) => { if (pred(e)) { off(); r(e); } }); });
const isCk = (e) => e.type === 'research.state' && e.payload.phase === 'checkup';

function consistent(v) {
  const c = v.counts;
  // Design v113 6.2: toReview is shown + waiting + the cards for later (was pendingCount); new check-up cards wait for +N new.
  assert.equal(c.toReview, c.shown + c.waiting + c.snoozed);
  assert.equal(c.shown + c.waiting + c.newFromCheckup, v.pendingCount);
  assert.equal(c.shown, Math.min(3, v.pendingCount));
  assert.deepEqual(v.position, { first: c.reviewed + 1, total: c.reviewed + c.shown + c.waiting });
  assert.deepEqual(CS.cardPosition(v), v.position);
  assert.equal(CS.toReviewCount(v, 99), c.toReview);
}

test('pure helpers: the host position and counts when sent; an older host keeps the earlier numbers', () => {
  const old = { total: 12, pendingCount: 10 };
  assert.deepEqual(CS.cardPosition(old), { first: 3, total: 12 });
  assert.equal(CS.toReviewCount(old, 4), 10);
  assert.deepEqual(CS.cardPosition(null), { first: 1, total: 0 });
  assert.equal(CS.toReviewCount(null, 4), 4);
  const now = { total: 18, pendingCount: 17, counts: { shown: 3, waiting: 6, newFromCheckup: 8, snoozed: 1, reviewed: 0, toReview: 10 }, position: { first: 1, total: 9 } };
  assert.deepEqual(CS.cardPosition(now), { first: 1, total: 9 });
  assert.equal(CS.toReviewCount(now, 0), 10);   // design v113 6.2 (the host's toReview): shown + waiting + the card for later
  assert.deepEqual(CS.deckCounts(now, 0), { shown: 3, total: 10, later: 1 });
  assert.deepEqual(CS.deckCounts(old, 2), { shown: 2, total: 10, later: 0 });
});

test('fixture: while the online check-up adds cards, the "n / N" total holds still and the new ones are counted apart', async () => {
  const be = createFixtureAdapter({ fixture, extras, storage: memStore(), timeScale: 0.01 });
  const o = await be.call('onboarding.get');
  await be.call('onboarding.save', { expectedRevision: o.revision, patch: { uses: ['Gaming'], inventoryConsent: 'skipped', step: 'complete', provider: { value: 'api', label: 'Claude (API)' } } });
  await be.call('shell.requestApiKey', { kind: 'anthropic_api' });
  const perm = (await be.call('ai.getPermissions')).permissions;
  await be.call('ai.setPermissions', { idempotencyKey: key(), revision: perm.revision,
    permissions: { see: { specs: true, history: true, names: false }, do: { checks: true, change: true, admin: false, web: true } } });

  // Every view the page could read while the check-up runs (one per research.state event, and at the end).
  const views = [];
  const reportId = await new Promise((resolve) => {
    let rid = null;
    be.onEvent((e) => {
      if (e.type === 'scan.finished') { rid = e.payload.reportId; resolve(rid); }
      if (rid && isCk(e)) views.push(be.call('followup.get', { reportId: rid }));
    });
    be.call('scan.start', { idempotencyKey: key(), intent: 'audit.full', text: 'Begin scan' });
  });
  const first = await be.call('followup.get', { reportId });
  await waitFor(be, (e) => isCk(e) && e.payload.status !== 'running');
  const last = await be.call('followup.get', { reportId });
  const seen = [first].concat(await Promise.all(views), [last]);
  seen.forEach(consistent);
  assert.ok(last.counts.newFromCheckup > 0, 'the check-up added cards behind the shown ones');
  assert.ok(last.total > first.total, 'the deck itself grew');
  // The total of "n / N" and "n to review" never moved while cards arrived.
  assert.deepEqual([...new Set(seen.map((v) => v.position.total))], [first.position.total]);
  assert.deepEqual([...new Set(seen.map((v) => CS.toReviewCount(v)))], [CS.toReviewCount(first)]);

  // Show (followup.front) brings one forward: it is on screen now, so it joins the total.
  const ck = (await be.call('research.get', { reportId })).checkup.cards.filter((cid) => ![last.card.id].concat(last.upcoming.map((c) => c.id)).includes(cid));
  const shown = await be.call('followup.front', { reportId, cardIds: [ck[0]] });
  consistent(shown);
  assert.equal(shown.counts.newFromCheckup, last.counts.newFromCheckup - 1);
  assert.equal(shown.position.total, last.position.total + 1);
});

test('fixture: Later counts as snoozed, the total drops, followup.snoozed lists it and followup.unsnooze brings it back', async () => {
  const be = createFixtureAdapter({ fixture, extras, storage: memStore(), timeScale: 0.01 });
  const fin = waitFor(be, (e) => e.type === 'scan.finished');
  await be.call('scan.start', { idempotencyKey: key(), intent: 'audit.full', text: 'Begin scan' });
  const reportId = (await fin).payload.reportId;
  let v = await be.call('followup.get', { reportId });
  consistent(v);
  const total = v.position.total, cid = v.card.id;
  v = await be.call('followup.respond', { idempotencyKey: key(), reportId, expectedRevision: v.revision, scope: 'card', cardId: cid, option: 'later' });
  consistent(v);
  assert.deepEqual([v.counts.snoozed, v.counts.reviewed, v.position.first, v.position.total], [1, 0, 1, total - 1]);

  const list = await be.call('followup.snoozed', { reportId });
  assert.deepEqual(list.cards.map((c) => [c.cardId, c.status, c.until]), [[cid, 'later', null]]);
  assert.deepEqual(await CS.listSnoozed((m, p) => be.call(m, p), reportId), list.cards);
  assert.deepEqual(await CS.listSnoozed(() => Promise.reject({ code: -32601 }), reportId), []);   // an older host

  const back = await CS.unsnooze((m, p) => be.call(m, p), reportId, cid, key());
  consistent(back);
  assert.equal(back.card.id, cid);
  assert.deepEqual([back.counts.snoozed, back.position.total], [0, total]);
  await assert.rejects(be.call('followup.unsnooze', { idempotencyKey: key(), reportId, cardId: cid }), (e) => e.code === -32013 && e.data.reason === 'not_snoozed');
  await assert.rejects(be.call('followup.unsnooze', { reportId, cardId: cid }), (e) => e.code === -32602 && e.data.field === 'idempotencyKey');
  await assert.rejects(be.call('followup.snoozed', {}), (e) => e.code === -32602 && e.data.field === 'reportId');

  // A finding's Snooze: listed with its end; unsnooze clears it.
  const until = new Date(Date.now() + 30 * 864e5).toISOString();
  v = await be.call('finding.setDisposition', { idempotencyKey: key(), reportId, findingId: back.card.findingId, status: 'snoozed', scope: 'finding', expiresAt: until });
  consistent(v);
  assert.equal(v.counts.snoozed, 1);
  const s = (await be.call('followup.snoozed', { reportId })).cards;
  assert.deepEqual(s.map((c) => [c.cardId, c.status, c.until]), [[cid, 'snoozed', until]]);
  const again = await be.call('followup.unsnooze', { idempotencyKey: key(), reportId, cardId: cid });
  consistent(again);
  assert.deepEqual([again.card.id, again.counts.snoozed], [cid, 0]);
});

// Design v111/v112: no per-card "n / N"; the deck line over the cards says "3 of N shown" and "1 for later", and after
// Later "Moved to later." with Undo. "n to review" (Welcome back) counts the cards for later, so it holds still.
const deck = (app) => { const d = all(app.tree).find((n) => n.props && /(^| )ot-deck( |$)/.test(n.props.className || '')); return d ? text(d) : null; };
const welcome = (app) => { const w = all(app.tree).find((n) => n.props && /ot-welcome-bar/.test(n.props.className || '')); return w ? text(w) : null; };

test('app: the deck line shows the counts; after Later it says Moved to later. with Undo, and Undo brings the card back', async () => {
  const app = await startFullApp();
  await app.reload();   // reopened: the Welcome back line with "n to review"
  await app.until(() => app.cards().length === 3 && !!welcome(app) && !!deck(app), 'the deck, its line and Welcome back');
  assert.equal(app.cards().some((c) => byClass(c, 'text-mono-sm').map(text).some((t) => /^\d+ \/ \d+$/.test(t))), false);
  const n = Number(/· (\d+) to review$/.exec(welcome(app))[1]);
  assert.ok(deck(app).startsWith('3 of ' + n + ' shown'), deck(app));

  const first = app.cards()[0].props['data-card'];
  await app.click(button(app.card(first), 'Later'));
  await app.until(() => !app.card(first) && /Moved to later\./.test(deck(app) || ''), 'the card put off and the line');
  assert.match(deck(app), /1 for later/);
  assert.match(welcome(app), new RegExp('· ' + n + ' to review$'));
  const line = all(app.tree).find((n) => n.props && /(^| )ot-deck( |$)/.test(n.props.className || ''));
  await app.click(button(line, 'Undo'));
  await app.until(() => !!app.card(first), 'the card back');
});
