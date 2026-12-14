// node --test ui/tests/   — UI round 2 (design v113, components/RoundTwo/README.md) in the real AppFlow on the fixture
// (app-full.mjs), by item ID.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { startFullApp, all, text, byClass, button, hasClass } from './app-full.mjs';

const SCAN_FIN = (e) => e.type === 'scan.finished';
const welcome = (app) => { const w = byClass(app.tree, 'ot-welcome-block')[0]; return w ? text(w) : null; };
function box(app) { return byClass(app.tree, 'ot-promptbox')[0] || null; }
function input(app) { return byClass(app.tree, 'ot-promptbox-input')[0]; }
async function say(app, t) { input(app).props.onChange({ target: { value: t } }); await app.settle(); box(app).props.onSubmit({ preventDefault() {} }); await app.settle(); }

/* ---------- 24: "Your first check-up" ---------- */
test('24: the first scan finishing in the same session shows "Your first check-up" with "n to review"', async () => {
  const app = await startFullApp({ fresh: 'start', hold: SCAN_FIN });
  assert.equal(welcome(app), null);
  await say(app, 'begin scan');
  await app.until(() => app.calls.some((c) => c.method === 'scan.start'), 'the scan');
  app.releaseEvents();
  // The chosen AI's first look comes first; Continue leads to the main screen.
  await app.until(() => !!button(app.tree, 'Continue') && !button(app.tree, 'Continue').props.disabled, 'the first look answered');
  await app.click(button(app.tree, 'Continue'));
  await app.until(() => !!welcome(app), 'the welcome block after the first scan');
  assert.match(welcome(app), /^Your first check-up/);
  assert.match(welcome(app), /· \d+ to review$/);
  assert.ok(!welcome(app).includes('Welcome back'));
});

/* ---------- D, L: a card's body never repeats its title ---------- */
const obsOf = (card) => { const o = byClass(card, 'ot-insight-obs')[0]; return o ? text(o) : null; };
test('D/L: a report card’s body is the rule’s own fact or nothing, never the evidence line', async () => {
  const app = await startFullApp();
  const v = await app.inner.call('followup.get', { reportId: (await app.inner.call('report.list', { limit: 1 })).reports[0].reportId });
  const rep = await app.inner.call('report.get', { reportId: v.reportId });
  const displays = new Set(rep.evidence.map((e) => e.display));
  for (const c of app.cards()) {
    const o = obsOf(c);
    if (o) assert.ok(!displays.has(o), 'not an evidence line: ' + o);
  }
  const fwCard = app.cards().find((c) => text(c).includes('firewall for public networks is off'));
  assert.ok(fwCard, 'the firewall card is on screen');
  assert.equal(obsOf(fwCard), null, 'the firewall card has no body');
  const st = app.cards().find((c) => text(c).includes('apps start when you sign in'));
  if (st) assert.equal(obsOf(st), 'Led by Spotify, Discord and Armoury Crate.');
  // The fixture's cards (design table): Firewall and Power plan have none; Startup apps names up to 3; Defender its last quick scan.
  let f = v;
  // Walk the whole queue through the host's view (Later sets each card aside in turn).
  const seen = new Map();
  for (let i = 0; i < 40 && f.card; i++) {
    for (const c of [f.card].concat(f.upcoming || [])) seen.set(c.id, c);
    f = await app.inner.call('followup.respond', { idempotencyKey: crypto.randomUUID(), reportId: f.reportId, expectedRevision: f.revision, scope: 'card', cardId: f.card.id, option: 'later' });
  }
  const byTitle = (t) => [...seen.values()].find((c) => c.title === t);
  assert.equal(byTitle('Public firewall profile is off').observation, undefined);
  assert.equal(byTitle('High performance on battery').observation, undefined);
  assert.equal(byTitle('Apps that start at sign-in').observation, 'Led by Spotify, Discord and Armoury Crate.');
  const def = byTitle('Defender definitions are out of date');
  assert.equal(def.observation, 'Last quick scan: 6 days ago.');
  assert.equal(def.text, 'Defender’s virus definitions are 9 days old. Would you like to update them?');
});

test('D/L-host: the demo has one plain report card (no question, no action of its own), so Got it · Hide · Later can be seen', async () => {
  const app = await startFullApp();
  const reportId = (await app.inner.call('report.list', { limit: 1 })).reports[0].reportId;
  const rep = await app.inner.call('report.get', { reportId });
  const uptime = rep.findings.find((f) => f.ruleId === 'perf.uptime_long');
  assert.ok(uptime, 'the uptime finding');
  const view = await app.inner.call('followup.get', { reportId });
  const cards = [view.card].concat(view.upcoming);
  // Walk the queue with Later until the uptime card shows (Later keeps every card).
  let cur = view, plain = cards.find((c) => c && c.findingId === uptime.id);
  for (let i = 0; i < 20 && !plain; i++) {
    cur = await app.inner.call('followup.respond', { idempotencyKey: 'dlh-' + i, reportId, expectedRevision: cur.revision, scope: 'card', cardId: cur.card.id, option: 'later' });
    plain = [cur.card].concat(cur.upcoming).find((c) => c && c.findingId === uptime.id);
  }
  assert.ok(plain, 'the plain card reaches the deck');
  assert.equal(plain.question, false);
  assert.equal(plain.actionId, null);
  assert.deepEqual(plain.options.filter((o) => o !== 'Ask about this' && o !== 'Ignore'), []);
  assert.equal(plain.text, 'Your PC hasn’t restarted in 23 days.');
});

test('D/L: the evidence wording drops "Policy ownership could not be determined."', async () => {
  const app = await startFullApp();
  const rid = (await app.inner.call('report.list', { limit: 1 })).reports[0].reportId;
  const rep = await app.inner.call('report.get', { reportId: rid });
  const fw = rep.evidence.find((e) => e.subject === 'firewall.profile.public');
  assert.equal(fw.display, 'Windows reports that the Public firewall profile is off.');
  assert.ok(!rep.evidence.some((e) => /Policy ownership/.test(e.display)));
});

test('D/L fixture bug: each card-details sample is on one card only', async () => {
  const app = await startFullApp();
  const rid = (await app.inner.call('report.list', { limit: 1 })).reports[0].reportId;
  await app.inner.call('fixture.setCardDetails', { sample: 'ports' });
  let f = await app.inner.call('followup.get', { reportId: rid });
  assert.ok([f.card].concat(f.upcoming).filter((c) => c.details).length <= 1);
  await app.inner.call('fixture.setCardDetails', { sample: 'all' });
  f = await app.inner.call('followup.get', { reportId: rid });
  const seen = new Map();
  for (let i = 0; i < 40 && f.card; i++) {
    for (const c of [f.card].concat(f.upcoming || [])) seen.set(c.id, c);
    f = await app.inner.call('followup.respond', { idempotencyKey: crypto.randomUUID(), reportId: f.reportId, expectedRevision: f.revision, scope: 'card', cardId: f.card.id, option: 'later' });
  }
  const withDetails = [...seen.values()].filter((c) => c.details);
  const parts = withDetails.flatMap((c) => Object.keys(c.details));
  assert.deepEqual(parts.slice().sort(), ['device', 'errors', 'ports'], 'each part once');
  assert.equal(withDetails.length, 3, 'on three different cards');
});

/* ---------- 6.3: Show me how without an AI guide ---------- */
async function checkupOnScreen(app) {
  const reportId = (await app.inner.call('report.list', { limit: 1 })).reports[0].reportId;
  const p = (await app.inner.call('ai.getPermissions')).permissions;
  const rec = JSON.parse(JSON.stringify(p)); rec.do.web = true;
  await app.inner.call('ai.setPermissions', { idempotencyKey: crypto.randomUUID(), revision: p.revision, permissions: rec });
  await app.inner.call('research.start', { idempotencyKey: crypto.randomUUID(), reportId }).catch(() => null);
  await app.until(() => all(app.tree).some((n) => n.type === 'button' && hasClass(n, 'ot-deck-pill')), 'the +N new pill', 20000);
  await app.click(all(app.tree).find((n) => n.type === 'button' && hasClass(n, 'ot-deck-pill')));
  await app.until(() => app.cards().some((c) => !!button(c, 'Show me how')), 'a check-up card with Show me how', 20000);
  return app.cards().find((c) => !!button(c, 'Show me how'));
}
test('6.3: Show me how without a guide asks "How do I fix this myself? <title>" with the card attached, never the button words alone', async () => {
  const app = await startFullApp();
  const card = await checkupOnScreen(app);
  const cid = card.props['data-card'];
  const before = app.calls.length;
  await app.click(button(app.card(cid), 'Show me how'));
  await app.until(() => app.calls.slice(before).some((c) => c.method === 'agent.ask' || c.method === 'agent.start'), 'the ask');
  const ask = app.calls.slice(before).find((c) => c.method === 'agent.ask') || null;
  const start = app.calls.slice(before).find((c) => c.method === 'agent.start') || null;
  const sent = ask ? ask.params.text : start.params.goal;
  assert.match(sent, /^How do I fix this myself\? \S/);
  assert.ok(text(app.card(cid)).includes(sent.replace('How do I fix this myself? ', '')), 'the card title follows the question');
  if (ask) assert.equal(ask.params.cardId, cid);
  assert.ok(!app.calls.slice(before).some((c) => c.params && (c.params.text === 'Show me how' || c.params.goal === 'Show me how')));
});

test('6.3: with no AI connected, Show me how opens Choose your AI and sends nothing', async () => {
  const app = await startFullApp();
  const card = await checkupOnScreen(app);
  const cid = card.props['data-card'];
  const ob = await app.inner.call('onboarding.get');
  await app.inner.call('onboarding.save', { expectedRevision: ob.revision, patch: { provider: { value: 'local', label: 'Local only' } } });
  await app.reload();
  await app.until(() => !!app.card(cid) && !!button(app.card(cid), 'Show me how'), 'the check-up card with no AI', 20000);
  const before = app.calls.length;
  await app.click(button(app.card(cid), 'Show me how'));
  await app.until(() => all(app.tree).some((n) => n.type === 'h1' && text(n) === 'Choose your AI'), 'Choose your AI');
  assert.ok(!app.calls.slice(before).some((c) => c.method === 'agent.ask' || c.method === 'agent.start' || c.method === 'followup.respond'), 'nothing sent');
});

/* ---------- 6.7: check-up titles (the fixture mirrors CheckupPolicy.Title) ---------- */
test('6.7: a check-up title over 100 characters ends at a whole word with "…" (as the host cuts it); the UI shows it whole', async () => {
  const app = await startFullApp();
  await checkupOnScreen(app);
  const reportId = (await app.inner.call('report.list', { limit: 1 })).reports[0].reportId;
  const ids = (await app.inner.call('research.get', { reportId })).checkup.cards;
  const titles = [];
  for (const id of ids) titles.push((await app.inner.call('followup.front', { reportId, cardIds: [id] })).card.title);
  assert.ok(titles.length > 0);
  for (const t of titles) assert.ok(t.length <= 100, t);
  // Design v114 (build question 7): the fixture's sample is reworded to 100 characters or fewer, so it shows whole; the
  // cut itself is covered by the host's unit tests (CheckupCardTests).
  assert.ok(titles.includes('This graphics driver can make games and videos freeze briefly after the PC wakes from sleep.'), titles.join(' | '));
  await app.settle();
  const card = app.cards().find((c) => text(c).includes('This graphics driver can'));
  if (card) assert.ok(!all(card).some((n) => /clamp/.test((n.props && n.props.className) || '')), 'no clamp on the title');
});

/* ---------- v114 card bodies: the fixture mirrors the host's observations ---------- */
test('v114 B1: the fixture’s listener, disk, restart and refresh-rate cards carry the host’s observation, only with the fact', async () => {
  const app = await startFullApp();
  let f = await app.inner.call('followup.get', { reportId: (await app.inner.call('report.list', { limit: 1 })).reports[0].reportId });
  const seen = new Map();
  for (let i = 0; i < 40 && f.card; i++) {
    for (const c of [f.card].concat(f.upcoming || [])) seen.set(c.id, c);
    f = await app.inner.call('followup.respond', { idempotencyKey: crypto.randomUUID(), reportId: f.reportId, expectedRevision: f.revision, scope: 'card', cardId: f.card.id, option: 'later' });
  }
  const obs = (re) => [...seen.values()].filter((c) => re.test(c.title)).map((c) => c.observation);
  const all = [...seen.values()];
  const by = (pred) => all.find(pred);
  assert.equal(by((c) => /refresh/i.test(c.title + c.text)).observation, '60 Hz of 165 Hz.');
  // NIT-3: the system volume's evidence names its drive letter (C), so its card has the body; drive D's does too.
  assert.equal(by((c) => /system drive/i.test(c.title + c.text)).observation, '11 GiB free of 256 GiB on C:.');
  const d = by((c) => /\bD:/.test(c.title + c.text));
  if (d) assert.equal(d.observation, '9 GiB free of 512 GiB on D:.');
  assert.deepEqual(obs(/listens on all networks/), ['steam.exe on UDP port 27036.', 'RemoteHelper.exe on TCP port 5900.', 'MediaShare.exe on TCP port 8200.']);
  const up = by((c) => c.title === 'No restart in a while');
  assert.match(up.observation, /^Last restart: .+\.$/);
});

/* ---------- S-10: No at Windows' pairing confirm ---------- */
test('S-10: when the shell answers "pending" (No at Windows’ confirm), the pairing card stays as it was, ready to Pair again', async () => {
  const app = await startFullApp();
  await app.inner.call('fixture.setProviderState', { kind: 'claude_code_mcp', status: 'pending' });
  await app.until(() => byClass(app.tree, 'ot-pair').length > 0, 'the pairing card');
  const card = () => byClass(app.tree, 'ot-pair')[0] || null;
  app.gate = (m, p) => (m === 'agent.approvePairing' ? Promise.resolve({ pairingId: p.pairingId, status: 'pending' }) : undefined);
  await app.click(button(card(), 'Pair'));
  await app.settle(100);
  app.gate = null;
  assert.ok(card(), 'the card stays');
  assert.equal(button(card(), 'Pair').props.disabled, false);
  assert.equal(button(card(), 'Deny').props.disabled, false);
  assert.deepEqual(byClass(app.tree, 'ot-toast').map(text).filter((t) => /Denied/.test(t)), [], 'no "Denied" flash');
});

/* ---------- F-6: Start fresh in the real AppFlow ---------- */
test('F-6: Start fresh keeps the newer-data screen up through "Moved aside", then the app goes on', async () => {
  const app = await startFullApp();
  await app.inner.call('fixture.setBackendState', { state: 'connecting', detail: 'needs_update', reason: { code: 'data_newer_than_app', fileVersion: 12, appVersion: 11 } });
  await app.until(() => byClass(app.tree, 'ot-newer').length > 0, 'the newer-data screen');
  await app.click(button(byClass(app.tree, 'ot-insight-alts')[0], 'Start fresh'));
  assert.equal(app.calls.filter((c) => c.method === 'shell.setNewerDataAside').length, 1);
  await app.until(() => byClass(app.tree, 'ot-newer-status').length > 0, 'the success line');
  assert.equal(text(byClass(app.tree, 'ot-newer-status')[0]), 'Moved aside. Optimus is starting fresh.');
  await app.until(() => byClass(app.tree, 'ot-newer').length === 0, 'the screen gives way', 8000);
});

/* ---------- NIT-2 (round 2 part D): the demo's plain report card ---------- */
test('NIT-2: the plain report card reads Fix for me · Hide · Later with an AI that can make changes, and Got it · Hide · Later without', async () => {
  const app = await startFullApp();
  const reportId = (await app.inner.call('report.list', { limit: 1 })).reports[0].reportId;
  const uptime = (await app.inner.call('report.get', { reportId })).findings.find((f) => f.ruleId === 'perf.uptime_long');
  // Later until the plain card leads the deck.
  let cur = await app.inner.call('followup.get', { reportId });
  for (let i = 0; i < 30 && cur.card && cur.card.findingId !== uptime.id; i++)
    cur = await app.inner.call('followup.respond', { idempotencyKey: 'nit2-' + i, reportId, expectedRevision: cur.revision, scope: 'card', cardId: cur.card.id, option: 'later' });
  assert.equal(cur.card.findingId, uptime.id);
  const cid = cur.card.id;
  const row = () => { const c = app.card(cid); return c ? byClass(c, 'ot-insight-actions')[0] || null : null; };
  const names = () => all(row()).filter((n) => n.type === 'button').map((n) => text(n).trim()).filter((t) => /^(Fix for me|Got it|Hide|Later|Ignore)$/.test(t));
  await app.reload();
  await app.until(() => !!row(), 'the plain card');
  assert.deepEqual(names(), ['Fix for me', 'Hide', 'Later']);
  // The AI can't make changes here (no tools): nothing for Optimus to fix, so Got it leads.
  await app.inner.call('fixture.setAvailable', { tools: false });
  await app.reload();
  await app.until(() => !!row() && names()[0] === 'Got it', 'Got it on the plain card');
  assert.deepEqual(names(), ['Got it', 'Hide', 'Later']);
});
