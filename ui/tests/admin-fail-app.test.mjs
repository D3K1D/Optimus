// node --test ui/tests/   — m9 §20.12 / design v93 on the real app (AppFlow on the fixture backend, mini-react.mjs): an
// administrator fix whose helper session never ran (fixture.failAdminSession), in a card and beside the chat; the user's
// own cancel flashes "Cancelled · nothing changed"; Report a problem opens the menu's preview (problems.openReport).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { startFullApp, all, text, byClass, button, hasClass } from './app-full.mjs';

const HELPER = 'Optimus can’t use administrator rights on this PC. Reinstalling Optimus may fix it.';
const INTERNAL = 'Something went wrong inside Optimus before it started.';
const fixOf = async (app, cid) => {
  const fu = await app.inner.call('followup.get', { reportId: app.calls.find((c) => c.method === 'followup.get').params.reportId });
  return [fu.card].concat(fu.upcoming || []).find((c) => c && c.id === cid).fix;
};
// Fix for me on the first report card, answered with the administrator sample fix; then the next session fails with code.
async function failInCard(app, code) {
  await app.inner.call('fixture.setFixReply', { mode: 'plan_admin' });
  const cid = app.reportCardId();
  await app.click(button(app.card(cid), 'Fix for me'));
  await app.until(() => app.panel(cid) && button(app.panel(cid), 'Approve…'), 'the administrator plan in the card');
  await app.inner.call('fixture.failAdminSession', { code });
  await app.click(button(app.panel(cid), 'Approve…'));
  return cid;
}

test('a card: the helper is missing → blocked with its sentence, Nothing was changed, Report a problem (opens the preview) and Fix for me', async () => {
  const app = await startFullApp({ flag: true, admin: true });
  const cid = await failInCard(app, 'broker_missing');
  await app.until(() => app.panel(cid) && text(app.panel(cid)).includes(HELPER + ' Nothing was changed.'), 'the helperMissing panel');
  const f = await fixOf(app, cid);
  assert.deepEqual([f.state, f.code, f.adminCase], ['blocked', 'broker_missing', 'helperMissing'], 'the fixture derives as the host (FixAttempts.Failed)');
  const pl = await app.inner.call('action.get', { planId: f.planId });
  assert.deepEqual([pl.status, pl.ineligible.code, pl.ineligible.adminCase], ['failed', 'broker_missing', 'helperMissing']);
  assert.deepEqual([pl.operation.state, pl.operation.error.adminCase, pl.operation.steps.map((s) => s.state)], ['failed', 'helperMissing', ['skipped']]);
  assert.ok(button(app.panel(cid), 'Fix for me'));
  assert.equal(button(app.panel(cid), 'Permissions'), null);
  const mark = app.calls.length;
  await app.click(button(app.panel(cid), 'Report a problem'));
  await app.until(() => byClass(app.tree, 'ot-rp')[0] && all(byClass(app.tree, 'ot-rp')[0]).some((n) => n.type === 'pre'), 'the report preview');
  assert.equal(JSON.stringify(app.after(mark, 'shell.problemReport').map((c) => c.params)), JSON.stringify([{ operation: 'fix' }]));
});

test('a card: internal → its sentence and Report a problem; windowsBlocked → no Report a problem', async () => {
  const app = await startFullApp({ flag: true, admin: true });
  const cid = await failInCard(app, 'bad_nonce');
  await app.until(() => app.panel(cid) && text(app.panel(cid)).includes(INTERNAL + ' Nothing was changed.'), 'the internal panel');
  assert.ok(button(app.panel(cid), 'Report a problem'));
  const app2 = await startFullApp({ flag: true, admin: true });
  const cid2 = await failInCard(app2, 'broker_not_started');
  await app2.until(() => app2.panel(cid2) && text(app2.panel(cid2)).includes('Windows didn’t allow administrator rights here. Nothing was changed.'), 'the windowsBlocked panel');
  assert.equal(button(app2.panel(cid2), 'Report a problem'), null);
});

// Moved here from the component level: the user's own No at Windows' prompt, or Cancel in Optimus's administrator window.
for (const code of ['uac_cancelled', 'broker_cancelled']) test('a card: the user’s own cancel (' + code + ') → the card is back to normal and flashes “Cancelled · nothing changed” once', async () => {
  const app = await startFullApp({ flag: true, admin: true });
  const cid = await failInCard(app, code);
  await app.until(() => app.toasts.includes('Cancelled · nothing changed'), 'the flash');
  await app.until(() => !app.panel(cid) && !!button(app.card(cid), 'Fix for me'), 'the card back to normal');
  assert.equal(await fixOf(app, cid), null, 'declined: no fix on the card');
  await app.settle(300);
  assert.equal(app.toasts.filter((t) => t === 'Cancelled · nothing changed').length, 1, 'once');
  assert.ok(!text(app.tree).includes('You said no at Windows’ prompt.') && !text(app.tree).includes('You cancelled it in Optimus’s administrator window.'));
});

test('beside the chat: the banner says it once, the steps keep their lock', async () => {
  const app = await startFullApp({ flag: true, admin: true });
  // A task from Fix for me whose turn ended (no fix): its next tool call is outside a fix turn, so the plan is beside the chat.
  await app.inner.call('fixture.setFixReply', { mode: 'none' });
  const cid = app.reportCardId();
  await app.click(button(app.card(cid), 'Fix for me'));
  await app.until(() => app.panel(cid) && text(app.panel(cid)).includes('didn’t find a fix'), 'no fix');
  const nf = await fixOf(app, cid);   // the fixture's card.fix has the host's adminCase field (null when none)
  assert.deepEqual([nf.state, 'adminCase' in nf, nf.adminCase], ['no_fix', true, null]);
  const args = { title: 'Slow down SysMain', why: 'SysMain keeps the disk busy after you sign in.', steps: [{ actionId: 'service.disable', targetRef: { evidenceId: 'ev-fx-svc-sysmain' }, parameters: { stop: false } }] };
  const r = await app.inner.call('fixture.agentTool', { taskId: app.taskId(), tool: 'propose_fix', args });
  assert.ok(r && r.planId, JSON.stringify(r));
  const side = () => all(app.tree).filter((n) => hasClass(n, 'ot-approval') && !app.cards().some((c) => all(c).includes(n))).find((n) => text(n).includes('Slow down SysMain')) || null;
  await app.until(() => side() && button(side(), 'Approve'), 'the plan beside the chat');
  await app.inner.call('fixture.failAdminSession', { code: 'bad_nonce' });
  await app.click(button(side(), 'Approve'));
  await app.until(() => side() && text(side()).includes('This fix can’t run. Nothing was changed. ' + INTERNAL), 'the can’t-run banner');
  assert.equal(text(side()).split(INTERNAL).length, 2, 'once for the plan');
  const steps = byClass(side(), 'ot-plan-step');
  assert.ok(steps.length === 1 && steps.every((s) => hasClass(s, 'is-blocked')), 'the steps keep their lock');
  assert.ok(!text(side()).includes('Step 1 can’t run'), 'never on each step');
});
