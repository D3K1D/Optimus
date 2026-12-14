// node --test ui/tests/   — m9 §20.7 in the real app (Design System Version 106: RecycleBinChange, UninstallChange, WhatsInside):
// AppFlow and every component it renders, on the fixture backend (app-full.mjs). Moving items to the Recycle Bin from a card
// (approve, partial and Try again, Put back and Put all back with their action.undo payloads, Show in File Explorer sending
// shell.revealItem {planId, n:1, item}), beside the chat, an approval that couldn't start; uninstalling a program (Stop
// waiting, Check again, the 30-minute wait running out, each way it can fail to start, the refusals); What's inside on a
// storage card. Every backend call is recorded; nothing real is moved, started or read.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { startFullApp, all, text, byClass, button, hasClass } from './app-full.mjs';

const say = (n) => text(n).replace(/\s+/g, ' ');
// The app's objects come from another realm (vm): compared as plain data.
const plain = (o) => JSON.parse(JSON.stringify(o));
const ITEMS = ['Old phone backup 2023', 'setup-installer.exe', 'holiday-video-final-final.mp4', 'Old backups'];

// Fix for me on the first report card, the fixture's assistant answering with a removal (recycle | uninstall).
async function removalInCard(reply, before) {
  const app = await startFullApp();
  // The fixture's sample has the video in use; these flows start with every item free.
  await app.inner.call('fixture.recycleState', { name: 'holiday-video-final-final.mp4', inUse: false });
  if (before) await before(app);
  const cid = app.reportCardId();
  await app.inner.call('fixture.setFixReply', { mode: reply });
  await app.click(button(app.card(cid), 'Fix for me'));
  const cls = reply === 'recycle' ? 'ot-recycle' : 'ot-uninstall';
  await app.until(() => !!app.card(cid) && byClass(app.card(cid), cls).length === 1 && !!button(app.card(cid), 'Approve…'), 'the removal in the card');
  const box = () => byClass(app.card(cid), cls)[0];
  const actionId = reply === 'recycle' ? 'files.recycle' : 'program.uninstall';
  const planId = app.calls.filter((c) => c.method === 'action.get' && c.result && c.result.actionId === actionId).pop().result.planId;
  return { app, cid, box, planId };
}
const rows = (box) => byClass(box, 'ot-recycle-item');
const rowOf = (box, name) => rows(box).find((r) => text(byClass(r, 'ot-recycle-name')[0]) === name);
const approved = (app) => app.calls.filter((c) => c.method === 'shell.approvePlan').pop();

/* ------------------------------------------------------------------ files.recycle */

test('recycle in a card: the items with their places, Show in File Explorer sends shell.revealItem {planId, n:1, item}; Approve… runs it to done', async () => {
  const { app, box, planId } = await removalInCard('recycle');
  const s = say(box());
  for (const w of ['Approve?', 'Move 4 items to the Recycle Bin?', 'Moves to the Recycle Bin', 'Documents › Projects › … › Phone',
    'Camera roll · Left out: kept in OneDrive or another cloud folder', 'Temp · Left out: protected place', 'You can put them back from the Recycle Bin.']) assert.ok(s.includes(w), w);
  assert.deepEqual(rows(box()).map((r) => text(byClass(r, 'ot-recycle-name')[0])), ITEMS);
  assert.ok(button(box(), 'Not now'), 'in a card: Not now');
  // Show in File Explorer: the page names only the plan, the step (1) and the item's number, never a path.
  let mark = app.calls.length;
  await app.click(button(rowOf(box(), 'Old backups'), 'Show in File Explorer'));
  const rev = app.after(mark, 'shell.revealItem');
  assert.equal(rev.length, 1);
  assert.deepEqual(plain(rev[0].params), { planId, n: 1, item: 4 });
  assert.deepEqual(plain(rev[0].result), { status: 'opened' });
  // Approve…: the native approval of exactly this plan; the items move one by one; done with Put back on each.
  mark = app.calls.length;
  await app.click(button(box(), 'Approve…'));
  assert.deepEqual(app.after(mark, 'shell.approvePlan').map((c) => plain(c.params)), [{ planId }]);
  await app.until(() => say(box()).includes('Moved to the Recycle Bin.'), 'done');
  assert.ok(say(box()).includes('4 of 4 moved') && say(box()).includes('The space comes back when you empty it.'));
  assert.equal(all(box()).filter((n) => n.type === 'button' && text(n).trim() === 'Put back').length, 4);
  assert.equal(all(box()).filter((n) => n.type === 'button' && text(n).includes('Show in File Explorer')).length, 0, 'moved items are in the bin');
  assert.ok(button(box(), 'Put all back'));
});

test('recycle: Put back sends action.undo {operationId, items:[n]}; Put all back sends no items', async () => {
  const { app, box } = await removalInCard('recycle');
  await app.click(button(box(), 'Approve…'));
  await app.until(() => say(box()).includes('Moved to the Recycle Bin.'), 'done');
  const opId = approved(app).result.operationId;
  let mark = app.calls.length;
  await app.click(button(rowOf(box(), 'setup-installer.exe'), 'Put back'));
  let undo = app.after(mark, 'action.undo');
  assert.equal(undo.length, 1);
  assert.deepEqual(Object.keys(undo[0].params).sort(), ['idempotencyKey', 'items', 'operationId']);
  assert.deepEqual(plain([undo[0].params.operationId, undo[0].params.items]), [opId, [2]]);
  mark = app.calls.length;
  await app.click(button(box(), 'Put all back'));
  undo = app.after(mark, 'action.undo');
  assert.equal(undo.length, 1);
  assert.deepEqual(Object.keys(undo[0].params).sort(), ['idempotencyKey', 'operationId'], 'Put all back: no items');
  assert.equal(undo[0].params.operationId, opId);
});

test('recycle: an item in use ends partly moved; Try again asks for a new plan of the rest (action.preview {retryOf})', async () => {
  const { app, box } = await removalInCard('recycle', (a) => a.inner.call('fixture.recycleState', { name: 'setup-installer.exe', inUse: true }));
  await app.click(button(box(), 'Approve…'));
  await app.until(() => say(box()).includes('Partly moved'), 'partial');
  assert.ok(say(box()).includes('Some items couldn’t be moved. Some are in use. Close the program using them and try again.'));
  assert.ok(say(rowOf(box(), 'setup-installer.exe')).includes('In use · not moved'));
  assert.ok(button(rowOf(box(), 'setup-installer.exe'), 'Show in File Explorer'), 'an item not moved can be shown');
  assert.ok(say(box()).includes('3 of 4 moved'), say(box()));
  const opId = approved(app).result.operationId;
  const mark = app.calls.length;
  await app.click(button(box(), 'Try again'));
  const pv = app.after(mark, 'action.preview');
  assert.equal(pv.length, 1);
  assert.deepEqual([pv[0].params.actionId, pv[0].params.retryOf], ['files.recycle', opId]);
  assert.ok(pv[0].params.idempotencyKey);
  // The new plan (the item still in use) waits beside the chat with its own Approve.
  await app.until(() => byClass(app.tree, 'ot-recycle').some((b) => say(b).includes('Move 1 item to the Recycle Bin?')), 'the retry plan');
});

test('recycle beside the chat (an assistant\'s plan): Decline and Approve; an approval that couldn\'t start says why (v107) with Retry', async () => {
  const app = await startFullApp();
  const rid = (await app.inner.call('report.list', {})).reports[0].reportId;
  const p = await app.inner.call('fixture.proposeRecycle', { reportId: rid, names: ['Old phone backup 2023', 'setup-installer.exe'] });
  await app.until(() => byClass(app.tree, 'ot-recycle').length === 1, 'the plan beside the chat');
  const side = () => byClass(app.tree, 'ot-recycle')[0];
  assert.ok(!hasClass(side(), 'is-incard'));
  assert.ok(button(side(), 'Decline') && button(side(), 'Approve'));
  // The Windows window was closed: the removal card's own words in the foot (role alert); the button reads Retry.
  app.gate = (m) => (m === 'shell.approvePlan' ? Promise.resolve({ status: 'declined' }) : undefined);
  await app.click(button(side(), 'Approve'));
  await app.until(() => say(side()).includes('The Windows window was closed, so nothing was moved.'), 'the approval error');
  assert.ok(!button(side(), 'Approve') && button(side(), 'Retry') && button(side(), 'Decline'));
  app.gate = null;
  const mark = app.calls.length;
  await app.click(button(side(), 'Retry'));
  assert.deepEqual(app.after(mark, 'shell.approvePlan').map((c) => plain(c.params)), [{ planId: p.planId }]);
  await app.until(() => say(side()).includes('Moved to the Recycle Bin.'), 'done beside the chat');
  assert.ok(!say(side()).includes('was closed'), 'the error goes with a new approval');
});

/* ------------------------------------------------------------------ program.uninstall */

test('uninstall in a card: the rows; Approve… opens it; Stop waiting → Not checked; Check again (Checking…) → still installed', async () => {
  const { app, box, planId } = await removalInCard('uninstall');
  const s = say(box());
  for (const w of ['Uninstall Contoso Studio?', 'MakerContoso Ltd', 'UninstallerSigned by Contoso Ltd', 'Runs a program', 'Can’t be undone',
    'This can’t be undone. To get it back, install it again.']) assert.ok(s.includes(w), w);
  await app.click(button(box(), 'Approve…'));
  assert.deepEqual(plain(approved(app).params), { planId });
  await app.until(() => say(box()).includes('Contoso Studio’s uninstaller is open.'), 'open');
  const opId = approved(app).result.operationId;
  let mark = app.calls.length;
  await app.click(button(box(), 'Stop waiting'));
  assert.deepEqual(app.after(mark, 'operation.stop').map((c) => plain(c.params)), [{ operationId: opId }]);
  await app.until(() => say(box()).includes('Not checked'), 'stopped');
  assert.ok(say(box()).includes('Optimus stopped waiting. The uninstaller was left open. If you finish it, press Check again.'));
  assert.ok(!say(box()).includes('after 30 minutes'));
  // Check again: off and "Checking…" while it reads; one operation.recheck.
  let release;
  app.gate = (m, p, through) => (m === 'operation.recheck' ? new Promise((r) => { release = () => r(through()); }) : undefined);
  mark = app.calls.length;
  await app.click(button(box(), 'Check again'));
  assert.ok(button(box(), 'Checking…').props.disabled);
  release(); app.gate = null;
  await app.until(() => say(box()).includes('Still installed'), 'checked: still installed');
  assert.deepEqual(app.after(mark, 'operation.recheck').map((c) => plain(c.params)), [{ operationId: opId }]);
  assert.ok(say(box()).includes('The uninstaller closed, but Contoso Studio is still installed.') && button(box(), 'Close'));
  // Try again: the plan names the program by its installed-apps evidence (targetRef), so a new plan for the same program is
  // asked for by the operation it retries (action.preview {retryOf}; the host finds the evidence) and waits beside the chat.
  const pl = app.calls.filter((c) => c.method === 'action.get' && c.result && c.result.planId === planId).pop().result;
  assert.ok(pl.targetRef && /^ev-app/.test(pl.targetRef.evidenceId), JSON.stringify(pl.targetRef));
  mark = app.calls.length;
  await app.click(button(box(), 'Try again'));
  const pv = app.after(mark, 'action.preview');
  assert.equal(pv.length, 1);
  const q = plain(pv[0].params);
  assert.deepEqual(Object.keys(q).sort(), ['actionId', 'idempotencyKey', 'retryOf']);
  assert.deepEqual([q.actionId, q.retryOf], ['program.uninstall', opId]);
  assert.equal(pv[0].result.retryOf, opId);
  assert.ok(pl.findingId && pl.reportId, 'the plan keeps its finding');
  assert.equal(pv[0].result.status, 'awaiting_user', JSON.stringify(pv[0].result.ineligible));
  await app.until(() => byClass(app.tree, 'ot-uninstall').some((n) => !hasClass(n, 'is-incard')), 'the new plan beside the chat');
});

test('uninstall: the 30-minute wait running out says so (the host\'s reason wait_timed_out); Check again → uninstalled', async () => {
  const { app, box } = await removalInCard('uninstall');
  await app.click(button(box(), 'Approve…'));
  await app.until(() => !!button(box(), 'Stop waiting'), 'open');
  await app.inner.call('fixture.uninstallFinish', { result: 'timeout' });
  await app.until(() => say(box()).includes('Optimus stopped waiting after 30 minutes.'), 'timed out');
  assert.ok(say(box()).includes('The uninstaller was left open. If you finish it, press Check again.'));
  await app.inner.call('fixture.setInstalled', { installed: false });
  await app.click(button(box(), 'Check again'));
  await app.until(() => say(box()).includes('Contoso Studio is uninstalled.'), 'uninstalled');
});

for (const [start, words] of [
  ['cancelled', 'You said no at Windows’ prompt. Nothing was changed.'],
  ['failed', 'The uninstaller couldn’t start. Nothing was changed.'],
  ['win32', 'The uninstaller couldn’t start. Nothing was changed. Windows error 1260'],
  ['open', 'Optimus couldn’t open the uninstaller. Nothing was changed.'],
  ['changed', 'The uninstaller changed after you approved it, so it wasn’t started. Nothing was changed.']]) {
  test(`uninstall that didn't start (${start}): "${words}"`, async () => {
    const { app, box } = await removalInCard('uninstall', (a) => a.inner.call('fixture.uninstallStart', { result: start }));
    await app.click(button(box(), 'Approve…'));
    await app.until(() => say(box()).includes('Couldn’t start'), 'failed');
    assert.ok(say(byClass(box(), 'ot-plan-warn')[0]).includes(words), say(box()));
    if (start !== 'win32') assert.ok(!say(box()).includes('Windows error'));
  });
}

test('uninstall refused: the fixture\'s plans as the host sends them → Optimus itself (category optimus) and an unsupported uninstaller offer Windows Settings; a driver is protectedProgram', async () => {
  const app = await startFullApp();
  for (const [sample, want] of [
    ['optimus', { reason: 'This is Optimus itself. Uninstall it from Windows Settings.', settingsUri: 'ms-settings:appsfeatures' }],
    ['script', { reason: 'Its uninstaller isn’t a plain program Optimus can start. Use Windows Settings for this one.', settingsUri: 'ms-settings:appsfeatures' }],
    ['driver', { cause: 'protectedProgram' }]]) {
    const plan = await app.inner.call('fixture.proposeUninstall', { sample });
    assert.equal(plan.status, 'ineligible', sample);
    assert.deepEqual(plain(app.OT.removal.refusal(plan, 'Claude')), want, sample);
  }
});

test('an assistant\'s uninstall with a targetRef and no finding (no report): still installed → Try again sends {retryOf} and the new plan waits', async () => {
  const app = await startFullApp();
  const plan = await app.inner.call('fixture.proposeUninstall', { sample: 'studio' });
  assert.equal(plan.status, 'awaiting_user', JSON.stringify(plan.ineligible));
  assert.ok(plan.targetRef && plan.reportId === null && plan.findingId === null, JSON.stringify([plan.targetRef, plan.reportId]));
  const side = () => byClass(app.tree, 'ot-uninstall').find((n) => !hasClass(n, 'is-incard') && say(n).includes('Contoso Studio'));
  await app.until(() => side() && button(side(), 'Approve'), 'the plan beside the chat');
  await app.click(button(side(), 'Approve'));
  await app.until(() => side() && !!button(side(), 'Stop waiting'), 'open');
  await app.inner.call('fixture.uninstallFinish', { result: 'still' });
  await app.until(() => side() && say(side()).includes('Still installed') && button(side(), 'Try again'), 'still installed with Try again');
  const opId = app.calls.filter((c) => c.method === 'shell.approvePlan' && c.result && c.result.operationId).pop().result.operationId;
  const mark = app.calls.length;
  await app.click(button(side(), 'Try again'));
  const pv = app.after(mark, 'action.preview');
  assert.equal(pv.length, 1);
  assert.deepEqual(Object.keys(plain(pv[0].params)).sort(), ['actionId', 'idempotencyKey', 'retryOf']);
  assert.equal(pv[0].params.retryOf, opId);
  assert.equal(pv[0].result.status, 'awaiting_user', JSON.stringify(pv[0].result.ineligible));
  assert.deepEqual([pv[0].result.retryOf, pv[0].result.targetRef.evidenceId], [opId, plan.targetRef.evidenceId]);
});

/* ------------------------------------------------------------------ storage.tree → What's inside */

test('What\'s inside on a storage card: storage.tree {reportId, cardId}, then a folder\'s level {node} when it is first opened; cloud rows never open', async () => {
  const app = await startFullApp();
  for (let i = 0; i < 8 && !all(app.tree).some((n) => hasClass(n, 'ot-contents')); i++) await app.click(button(app.cards()[0], 'Later'));
  const box = () => all(app.tree).find((n) => hasClass(n, 'ot-contents'));
  assert.ok(box(), 'a storage card shows What\'s inside');
  const first = app.calls.filter((c) => c.method === 'storage.tree');
  assert.equal(first.length, 1);
  assert.deepEqual(Object.keys(first[0].params).sort(), ['cardId', 'reportId']);
  // Design v111 B: a full-width row with the size at the right.
  const head = () => byClass(box(), 'ot-contents-btn')[0];
  assert.ok(say(head()).startsWith('What’s inside'));
  assert.match(say(byClass(head(), 'ot-contents-size')[0]), /^(at least )?\d/);
  await app.click(head());
  assert.ok(say(box()).includes('Downloads'));
  let mark = app.calls.length;
  await app.click(all(box()).find((n) => n.type === 'button' && text(n).includes('Downloads')));
  await app.until(() => say(box()).includes('Old phone backup 2023'), 'the level under Downloads');
  const opened = app.after(mark, 'storage.tree');
  assert.equal(opened.length, 1);
  assert.deepEqual([opened[0].params.cardId, opened[0].params.reportId, /^nd-[0-9a-f]{20}$/.test(opened[0].params.node)], [first[0].params.cardId, first[0].params.reportId, true]);
  mark = app.calls.length;
  const cloudRow = byClass(box(), 'ot-tree-item').find((r) => text(byClass(r, 'ot-tree-name')[0]) === 'Shared with me');
  assert.ok(cloudRow && say(cloudRow).includes('Cloud folder'));
  assert.equal(all(cloudRow).filter((n) => n.type === 'button').length, 0);
});
