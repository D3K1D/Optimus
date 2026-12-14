// node --test ui/tests/   — design v111 item 2 (ReviewFixes/README.md) on the real app (AppFlow on the fixture backend,
// app-full.mjs): Undo on a finished plan beside the chat puts the Undo plan in that plan's place. Exactly one plan is left
// there, and the finished plan never comes back asking "Approve?".
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { startFullApp, all, text, button, hasClass } from './app-full.mjs';

const STARTUP = { title: 'Quieter startup', why: 'Two apps open with Windows that you rarely use.', steps: [
  { actionId: 'startup.disable', targetRef: { evidenceId: 'ev-fx-startup-spotify' } },
  { actionId: 'startup.disable', targetRef: { evidenceId: 'ev-fx-startup-steam' } },
  { actionId: 'setting.set', parameters: { settingId: 'notifications.windows_tips', value: 'off' } }] };

// Plans beside the chat (not inside a card), top to bottom.
const side = (app) => all(app.tree).filter((n) => hasClass(n, 'ot-approval') && !app.cards().some((c) => all(c).includes(n)));
const title = (n) => { const h = all(n).find((x) => x.type === 'h3'); return h ? text(h).trim() : ''; };
const approveButtons = (app) => side(app).filter((n) => !!button(n, 'Approve')).length;

// An agent task (Fix for me that found nothing), then the agent proposes the startup fix beside the chat; approved, it runs
// to Verified.
async function finishedPlan(app) {
  await app.inner.call('fixture.setFixReply', { mode: 'none' });
  const cid = app.reportCardId();
  await app.click(button(app.card(cid), 'Fix for me'));
  await app.until(() => app.panel(cid) && text(app.panel(cid)).includes('didn’t find a fix'), 'an agent task');
  const r = await app.inner.call('fixture.agentTool', { taskId: app.taskId(), tool: 'propose_fix', args: STARTUP });
  assert.ok(r && r.planId, JSON.stringify(r));
  await app.until(() => side(app).length === 1 && button(side(app)[0], 'Approve'), 'the plan beside the chat');
  await app.click(button(side(app)[0], 'Approve'));
  await app.until(() => side(app).length === 1 && button(side(app)[0], 'Undo all'), 'the plan verified');
  return r.planId;
}
function assertOnlyUndo(app) {
  const s = side(app);
  assert.equal(s.length, 1, 'exactly one plan beside the chat: ' + JSON.stringify(s.map(title)));
  assert.equal(title(s[0]), 'Undo');
  assert.equal(approveButtons(app), 1, 'one Approve: the Undo plan’s own');
  assert.ok(!s.some((n) => title(n) === 'Quieter startup'), 'the finished plan is gone, not asking again');
}

test('Undo on one step of a finished plan: the Undo plan takes its place, exactly one plan, no stale Approve', async () => {
  const app = await startFullApp();
  await finishedPlan(app);
  const undo = all(side(app)[0]).find((n) => n.type === 'button' && text(n).trim() === 'Undo');
  await app.click(undo);
  await app.until(() => side(app).some((n) => title(n) === 'Undo'), 'the Undo plan');
  await app.settle(300);
  assertOnlyUndo(app);
});

test('Undo all on a finished plan: exactly one plan (the Undo plan), and it stays that way after it is approved', async () => {
  const app = await startFullApp();
  await finishedPlan(app);
  await app.click(button(side(app)[0], 'Undo all'));
  await app.until(() => side(app).some((n) => title(n) === 'Undo'), 'the Undo plan');
  await app.settle(300);
  assertOnlyUndo(app);
  await app.click(button(side(app)[0], 'Approve'));
  await app.settle(600);
  assert.equal(side(app).length, 1, 'still one plan once the Undo ran');
  assert.equal(approveButtons(app), 0, 'nothing asks again');
});

test('the host announces the Undo plan before action.undo answers (desktop order): still exactly one plan', async () => {
  const app = await startFullApp();
  await finishedPlan(app);
  // The desktop host sends action.plan for a new plan as it is made, so the event can land before the call's answer.
  app.gate = (method, params, through) => {
    if (method !== 'action.undo') return undefined;
    return through().then(async (plan) => {
      app.emit({ type: 'action.plan', payload: { planId: plan.planId, status: plan.status, requestedBy: { kind: 'claude_code' } } });
      await app.settle(200);
      return plan;
    });
  };
  await app.click(button(side(app)[0], 'Undo all'));
  await app.until(() => side(app).some((n) => title(n) === 'Undo'), 'the Undo plan');
  await app.settle(300);
  assertOnlyUndo(app);
});

test('a second plan still waiting below: the Undo plan goes in the finished plan’s place, above it', async () => {
  const app = await startFullApp();
  await finishedPlan(app);
  // The tester's walk: the AI had proposed the same fix again, and that proposal still waits for an answer.
  await app.inner.call('fixture.agentTool', { taskId: app.taskId(), tool: 'propose_fix', args: STARTUP });
  await app.until(() => side(app).length === 2, 'the second proposal');
  await app.click(button(side(app)[0], 'Undo all'));
  await app.until(() => side(app).some((n) => title(n) === 'Undo'), 'the Undo plan');
  await app.settle(300);
  assert.deepEqual(side(app).map(title), ['Undo', 'Quieter startup'], 'the Undo plan first, the waiting proposal after it');
  assert.ok(!button(side(app)[1], 'Undo all'), 'the plan below is the new proposal, not the finished one back');
});
