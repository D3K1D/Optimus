// node --test ui/tests/   — m9 §21 phase 4 (U1) on the real app (AppFlow and every component with its own state, mini-react.mjs)
// on the fixture backend: a checklist in a card, Run with the ticked steps, the live run, the checklist staying in its card when
// done or paused (card.fix finished / running), Undo of a step (its undo checklist beside the chat), Needs you (Run it anyway, Stop the plan), and the command trail in a card
// (Stop) and in Activity (Stop of the running command, agent.stopCommand), and a reopened task's stored trail.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { startFullApp, all, text, byClass, button, hasClass } from './app-full.mjs';

const cmd = (title, command, more) => Object.assign({ kind: 'command', title, what: 'Changes something.', command, undo: 'no', admin: false }, more || {});
const DNS = { title: 'Fix the DNS', why: 'Lookups time out.', steps: [
  cmd('Set DNS', 'Set-DnsClientServerAddress -InterfaceAlias Wi-Fi -ServerAddresses 1.1.1.1', { undo: 'yes', undoCommand: 'Set-DnsClientServerAddress -InterfaceAlias Wi-Fi -ResetServerAddresses' }),
  cmd('Flush the cache', 'ipconfig /flushdns', { undo: 'none', needs: [1] }),
  cmd('Wipe drive D', 'Format-Volume -DriveLetter D')] };
const INSTALL = { title: 'Update the driver', why: 'It crashes.', steps: [
  cmd('Download', 'Invoke-WebRequest https://example.com/setup.exe -OutFile C:\\dl\\setup.exe', { undo: 'none' }),
  cmd('Install', 'Start-Process C:\\dl\\setup.exe -Wait', { needs: [1] })] };

const DETACHED = { title: 'Clean up nightly', why: 'The temp folder fills up.', steps: [
  cmd('Schedule the clean-up', 'Register-ScheduledTask -TaskName Cleanup -Action (New-ScheduledTaskAction -Execute cleanmgr.exe)', { undo: 'none' })] };

// Fix for me on the first report card with the turn held, then the AI proposes `args` from that turn (bound to the card).
async function proposeInCard(app, args) {
  await app.inner.call('fixture.setFixReply', { mode: 'hold' });
  const cid = app.reportCardId();
  await app.click(button(app.card(cid), 'Fix for me'));
  await app.until(() => !!app.taskId(), 'the task');
  const r = await app.inner.call('fixture.agentTool', { taskId: app.taskId(), tool: 'propose_fix', args });
  assert.ok(r && r.planId, JSON.stringify(r));
  await app.inner.call('fixture.finishTurn', { taskId: app.taskId() });
  await app.until(() => app.panel(cid) && byClass(app.panel(cid), 'ot-checklist')[0], 'the checklist in the card');
  return { cid, planId: r.planId };
}
const inCard = (app, cid) => byClass(app.panel(cid), 'ot-checklist')[0] || null;
const beside = (app, title) => byClass(app.tree, 'ot-checklist').filter((n) => !app.cards().some((c) => all(c).includes(n))).find((n) => !title || text(n).includes(title)) || null;
const boxes = (n) => all(n).filter((x) => x.type === 'input' && x.props.type === 'checkbox');
const states = (n) => byClass(n, 'ot-cl-step').map((s) => text(byClass(s, 'ot-plan-state')[0] || { children: [] }));

test('detached (Design v110): the fixture tags a step that starts work outside itself, the grey badge needs no risky-steps window, and the done step says Optimus can’t tell if it worked', async () => {
  const app = await startFullApp();
  const { cid, planId } = await proposeInCard(app, DETACHED);
  const got = await app.inner.call('action.get', { planId });
  assert.deepEqual(got.steps[0].tags, ['detached']);
  const cl = inCard(app, cid);
  const badge = byClass(cl, 'ot-step-badge').find((b) => text(b) === 'Keeps running on its own');
  assert.ok(badge && !hasClass(badge, 'is-risk'), 'grey');
  const mark = app.calls.length;
  await app.click(button(inCard(app, cid), 'Run 1 step'));
  assert.equal(app.after(mark, 'shell.approvePlan').length, 1);
  await app.until(() => inCard(app, cid) && text(inCard(app, cid)).includes('1 of 1 done'), 'done in the card');
  assert.ok(text(inCard(app, cid)).includes('Part of this keeps running on its own, so Optimus can’t tell if it worked.'));
});

test('a checklist in a card: the steps as the host made them, Run sends {planId, ticked, restorePoint}, it runs live, then stays in the card (finished) with Undo', async () => {
  const app = await startFullApp();
  const { cid, planId } = await proposeInCard(app, DNS);
  const cl = inCard(app, cid);
  assert.ok(hasClass(cl, 'is-incard'));
  assert.ok(text(cl).includes('Fix the DNS') && text(cl).includes('From Claude: Lookups time out.'));
  assert.ok(text(cl).includes('Optimus never runs commands like this, even with your approval.'), 'the refused step says why');
  assert.deepEqual(boxes(cl).map((b) => [b.props.checked, !!b.props.disabled]), [[true, false], [true, false], [false, true]]);
  assert.ok(byClass(cl, 'ot-step-badge').some((b) => text(b) === 'Changes the network'));
  const mark = app.calls.length;
  await app.click(button(inCard(app, cid), 'Run 2 steps'));
  const ap = app.after(mark, 'shell.approvePlan');
  assert.equal(JSON.stringify(ap.map((c) => c.params)), JSON.stringify([{ planId, ticked: [1, 2], restorePoint: false }]));
  // Done: card.fix is finished (a done checklist is never verified); the checklist stays in the card, never beside the chat.
  await app.until(() => app.panel(cid) && inCard(app, cid) && text(inCard(app, cid)).includes('2 of 2 done'), 'done in the card');
  assert.equal(beside(app, 'Fix the DNS'), null);
  const side = inCard(app, cid);
  assert.deepEqual(states(side), ['Done', 'Done', 'Never run']);
  assert.ok(app.after(mark, 'operation.get').length > 0, 'the operation was read again for output');
  // The output, opened.
  const disc = byClass(byClass(side, 'ot-cl-step')[1], 'ot-disc-btn')[0];
  await app.click(disc);
  assert.ok(text(byClass(inCard(app, cid), 'ot-cl-step')[1]).includes('Ran: Flush the cache'));
  // Undo of step 1: an undo checklist of its undo command, beside the chat.
  const undo = all(inCard(app, cid)).find((n) => n.type === 'button' && n.props['aria-label'] === 'Undo: Set DNS');
  const m2 = app.calls.length;
  await app.click(undo);
  assert.equal(app.after(m2, 'action.undo')[0].params.steps.join(','), '1');
  await app.until(() => beside(app, 'Undo: Set DNS') && button(beside(app, 'Undo: Set DNS'), 'Run 1 step'), 'the undo checklist');
  await app.click(button(beside(app, 'Undo: Set DNS'), 'Run 1 step'));
  await app.until(() => states(inCard(app, cid))[0] === 'Undone', 'the original step reads Undone (in its card)');
});

test('Needs you in the card (card.fix running while paused): an unsigned installer pauses the plan; Run it anyway… → the shell’s window (shell.runAnyway) → done', async () => {
  const app = await startFullApp();
  const { cid } = await proposeInCard(app, INSTALL);
  await app.inner.call('fixture.signature', { status: 'unsigned' });
  await app.click(button(inCard(app, cid), 'Run 2 steps'));
  await app.until(() => app.panel(cid) && inCard(app, cid) && button(inCard(app, cid), 'Run it anyway…'), 'paused in the card');
  assert.equal(beside(app, 'Update the driver'), null);
  const side = inCard(app, cid);
  assert.ok(text(side).includes('Needs you'));
  assert.ok(text(side).includes('This installer isn’t signed. Nobody vouches for who made setup.exe. The plan is paused here.'));
  // The fixture mirrors the host's programs (plan) and signatures (operation).
  const pl = await app.inner.call('action.get', { planId: app.calls.find((c) => c.method === 'shell.approvePlan').params.planId });
  assert.deepEqual([pl.steps[1].runsProgram, pl.steps[1].programs, pl.steps[0].programs, pl.steps[1].undoPrograms], ['C:\\dl\\setup.exe', ['C:\\dl\\setup.exe'], [], []]);
  const op = await app.inner.call('operation.get', { operationId: pl.operation ? pl.operation.operationId : app.calls.find((c) => c.method === 'shell.approvePlan').result.operationId });
  assert.deepEqual(op.steps[1].signatures, [{ status: 'unsigned', publisher: null, file: 'setup.exe' }]);
  const mark = app.calls.length;
  await app.click(button(side, 'Run it anyway…'));
  // §21 review D4: the page only asks the shell; it never sends operation.continue itself.
  assert.deepEqual(app.after(mark, 'shell.runAnyway').map((c) => c.params.operationId), [op.operationId]);
  assert.equal(app.after(mark, 'operation.continue').length, 0);
  await app.until(() => text(inCard(app, cid)).includes('2 of 2 done'), 'done');
});

test('Needs you: Stop the plan → operation.stop → Stopped, later steps skipped', async () => {
  const app = await startFullApp();
  const { cid } = await proposeInCard(app, INSTALL);
  await app.inner.call('fixture.signature', { status: 'invalid' });
  await app.click(button(inCard(app, cid), 'Run 2 steps'));
  await app.until(() => app.panel(cid) && inCard(app, cid) && button(inCard(app, cid), 'Stop the plan'), 'paused');
  assert.ok(text(inCard(app, cid)).includes('Its signature isn’t valid.'));
  const mark = app.calls.length;
  await app.click(button(inCard(app, cid), 'Stop the plan'));
  assert.equal(app.after(mark, 'operation.stop').length, 1);
  await app.until(() => app.panel(cid) && inCard(app, cid) && text(inCard(app, cid)).includes('Stopped.'), 'stopped (card.fix stopped)');
  assert.deepEqual(states(inCard(app, cid)), ['Done', 'Skipped']);
  assert.ok(text(inCard(app, cid)).includes('Later steps were skipped.') && !text(inCard(app, cid)).includes('before anything ran'), 'a Stop mid-run');
});

test('a refused Confirm risky steps (cancelled): the checklist keeps waiting and says the window was closed', async () => {
  const app = await startFullApp();
  const { cid } = await proposeInCard(app, { title: 'Restart', why: 'Updates wait.', steps: [cmd('Restart now', 'Restart-Computer')] });
  await app.inner.call('fixture.setApproval', { status: 'cancelled' });
  await app.click(button(inCard(app, cid), 'Run 1 step'));
  await app.until(() => text(inCard(app, cid)).includes('The Windows approval window was closed, so nothing changed.'), 'the line');
  assert.ok(button(inCard(app, cid), 'Run 1 step'), 'Run stays');
  assert.ok(byClass(inCard(app, cid), 'ot-step-badge').some((b) => text(b) === 'Restarts the PC' && hasClass(b, 'is-risk')));
});

test('the trail in a card: its Stop stops the run that owns the card’s fix (agent.cancel), and the running command with it', async () => {
  const app = await startFullApp();
  await app.inner.call('fixture.setCommands', { hold: true });
  await app.inner.call('fixture.setFixReply', { mode: 'hold' });
  const cid = app.reportCardId();
  await app.click(button(app.card(cid), 'Fix for me'));
  await app.until(() => !!app.taskId(), 'the task');
  const ran = app.inner.call('fixture.agentTool', { taskId: app.taskId(), tool: 'run_command', args: { command: 'Get-Service', why: 'To see the services.' } });
  await app.until(() => app.panel(cid) && byClass(app.panel(cid), 'ot-trail')[0] && button(byClass(app.panel(cid), 'ot-trail')[0], 'Stop'), 'the trail with Stop');
  const mark = app.calls.length;
  await app.click(button(byClass(app.panel(cid), 'ot-trail')[0], 'Stop'));
  assert.equal(app.after(mark, 'agent.cancel').length, 1);
  const r = await ran;
  assert.equal(r.state, 'stopped');
});

test('the trail in a card: live items from agent.command; Activity’s Stop stops the running command (agent.stopCommand); a reopened task keeps its trail', async () => {
  const app = await startFullApp();
  await app.inner.call('fixture.setCommands', { hold: true });
  await app.inner.call('fixture.setFixReply', { mode: 'hold' });
  const cid = app.reportCardId();
  await app.click(button(app.card(cid), 'Fix for me'));
  await app.until(() => !!app.taskId(), 'the task');
  const tid = app.taskId();
  const ran = app.inner.call('fixture.agentTool', { taskId: tid, tool: 'run_command', args: { command: 'ipconfig /all', why: 'To see the adapters.' } });
  await app.until(() => app.panel(cid) && byClass(app.panel(cid), 'ot-trail')[0], 'the trail in the card');
  const trail = byClass(app.panel(cid), 'ot-trail')[0];
  assert.ok(text(trail).startsWith('Claude is looking around · 1ipconfig /all'), text(trail));
  assert.ok(!text(app.panel(cid)).includes('Claude is looking into it…'));
  // Activity: the live trail under the steps, with the running command's Stop.
  let act = button(app.tree, 'Activity');
  if (!act) { await app.click(all(app.tree).find((n) => hasClass(n, 'ot-pill-open'))); act = button(app.tree, 'Activity'); }
  await app.click(act);
  await app.until(() => byClass(app.tree, 'ot-activity-trail')[0], 'the trail in Activity');
  const at = byClass(app.tree, 'ot-activity-trail')[0];
  const mark = app.calls.length;
  await app.click(button(at, 'Stop'));
  const sc = app.after(mark, 'agent.stopCommand');
  assert.equal(sc.length, 1);
  assert.equal(sc[0].params.taskId, tid);
  assert.ok(/^cmd-/.test(sc[0].params.commandId));
  assert.equal(app.after(mark, 'agent.cancel').length, 0, 'the task goes on');
  await ran;
  await app.until(() => byClass(app.tree, 'ot-trail-row').length === 0 && byClass(app.panel(cid), 'ot-trail')[0], 'settled');
  // A reload: the task comes back with its stored commands (agent.get commands).
  await app.reload();
  await app.until(() => byClass(app.tree, 'ot-trail')[0] || (app.panel(cid) && byClass(app.panel(cid), 'ot-trail')[0]), 'the stored trail after a reload', 6000);
  const got = app.calls.filter((c) => c.method === 'agent.get' && c.result).pop();
  assert.equal(got.result.commands.length, 1);
  assert.equal(got.result.commands[0].state, 'stopped');
});

// m9 §21 P4: the host's whole-plan check refuses the approval (shell.approvePlan unavailable blocked_in_sequence {n, detail}):
// the step's own line says why (the host's sentence); nothing ran and the plan still waits.
test('blocked_in_sequence at approval: the fixture answers it with n and detail; the blocked step says why and the plan keeps waiting', async () => {
  const app = await startFullApp();
  const { cid, planId } = await proposeInCard(app, DNS);
  await app.inner.call('fixture.setApproval', { error: 'blocked_in_sequence', n: 2, detail: 'step 2: Changes the network' });
  const mark = app.calls.length;
  await app.click(button(inCard(app, cid), 'Run 2 steps'));
  const ap = app.after(mark, 'shell.approvePlan');
  assert.equal(ap.length, 1);
  assert.equal(JSON.stringify(ap[0].result), JSON.stringify({ status: 'unavailable', error: 'blocked_in_sequence', n: 2, detail: 'step 2: Changes the network' }));
  const SEQ = 'After the steps before it, this step would do more than on its own. Optimus won’t run them together.';
  await app.until(() => inCard(app, cid) && text(byClass(inCard(app, cid), 'ot-cl-step')[1]).includes(SEQ), 'the blocked step says why');
  assert.ok(!text(byClass(inCard(app, cid), 'ot-cl-step')[0]).includes(SEQ), 'only that step');
  assert.ok(button(inCard(app, cid), 'Run 2 steps'), 'the plan still waits');
  assert.equal((await app.inner.call('action.get', { planId })).status, 'awaiting_user');
  // Once: the next Run approves and runs.
  await app.click(button(inCard(app, cid), 'Run 2 steps'));
  await app.until(() => inCard(app, cid) && text(inCard(app, cid)).includes('2 of 2 done'), 'done after a new Run');
});

// The restore-point tick shows only when an administrator step is ticked (the helper's plan session makes it first).
const ADMIN = { title: 'Repair the update service', why: 'Updates fail.', steps: [
  cmd('Reset the update cache', 'Remove-Item C:\Windows\SoftwareDistribution\Download\* -Recurse', { admin: true, undo: 'none' }),
  cmd('Flush the cache', 'ipconfig /flushdns', { undo: 'none' })] };
async function proposeAdmin(app) {
  await app.inner.call('fixture.setAdminAvailable', { available: true });
  const r = await app.inner.call('fixture.proposeFix', { args: ADMIN, grant: { admin: true } });
  assert.ok(r && r.planId, JSON.stringify(r));
  await app.until(() => beside(app, ADMIN.title) && button(beside(app, ADMIN.title), 'Run 2 steps'), 'the admin checklist beside the chat');
  return r.planId;
}
const rpBox = (n) => all(n).find((x) => x.type === 'input' && /-rp$/.test(x.props.id || '')) || null;
const rpRow = (n) => byClass(n, 'is-rp')[0] || null;

test('restore point: offered (ticked) only while an administrator step is ticked; Run sends restorePoint true; it is made first, then the steps run', async () => {
  const app = await startFullApp();
  const planId = await proposeAdmin(app);
  const pl = await app.inner.call('action.get', { planId });
  assert.deepEqual(JSON.parse(JSON.stringify(pl.restorePoint)), { available: true, reason: null });
  assert.equal(pl.steps[0].admin, true);
  assert.ok(text(beside(app, ADMIN.title)).includes('Make a restore point first'));
  assert.equal(rpBox(beside(app, ADMIN.title)).props.checked, true);
  // Untick the administrator step: no restore point offered.
  const adminBox = () => boxes(beside(app, ADMIN.title)).find((b) => b !== rpBox(beside(app, ADMIN.title)));
  adminBox().props.onChange({ target: { checked: false } });
  await app.until(() => rpBox(beside(app, ADMIN.title)) === null, 'no restore point without an administrator step');
  assert.ok(!text(beside(app, ADMIN.title)).includes('Make a restore point first'));
  assert.ok(button(beside(app, ADMIN.title), 'Run 1 step'));
  adminBox().props.onChange({ target: { checked: true } });
  await app.until(() => !!rpBox(beside(app, ADMIN.title)), 'offered again');
  const mark = app.calls.length;
  await app.click(button(beside(app, ADMIN.title), 'Run 2 steps'));
  assert.equal(JSON.stringify(app.after(mark, 'shell.approvePlan').map((c) => c.params)), JSON.stringify([{ planId, ticked: [1, 2], restorePoint: true }]));
  await app.until(() => beside(app, ADMIN.title) && text(beside(app, ADMIN.title)).includes('2 of 2 done'), 'done');
  const row = rpRow(beside(app, ADMIN.title));
  assert.ok(row && hasClass(row, 'is-done') && text(row).includes('Restore point'));
  assert.match(text(byClass(row, 'ot-plan-state')[0]), /^\d\d:\d\d$/);
  const op = (await app.inner.call('action.get', { planId })).operation;
  assert.equal(op.restorePoint.result, 'created');
});

test('restore point not made: nothing runs (no_restore_point) and the checklist says so', async () => {
  const app = await startFullApp();
  await app.inner.call('fixture.checklistRestorePoint', { result: 'failed' });
  const planId = await proposeAdmin(app);
  await app.click(button(beside(app, ADMIN.title), 'Run 2 steps'));
  await app.until(() => beside(app, ADMIN.title) && text(beside(app, ADMIN.title)).includes('Couldn’t make a restore point, so nothing was run.'), 'failed');
  assert.ok(hasClass(rpRow(beside(app, ADMIN.title)), 'is-failed'));
  const op = (await app.inner.call('action.get', { planId })).operation;
  assert.deepEqual([op.state, op.error.code, op.restorePoint.result, op.steps.map((s) => s.state).join()], ['failed', 'no_restore_point', 'failed', 'skipped,skipped']);
});

// Design v107 HelperPlanWords 4 and 7: while the helper's session opens (op.adminSession prompt, then window) the checklist
// waits (Waiting…, off) with the prompt's line, then the window's; a Stop before anything ran says so.
const footLine = (n) => text(byClass(n, 'ot-plan-count')[0] || { children: [] });
test('the helper\'s session opening: “Approve in the Windows prompt.”, then “Check the steps in the window that opened, then press Run.”, Waiting… throughout; then it runs', async () => {
  const app = await startFullApp();
  const planId = await proposeAdmin(app);
  await app.inner.call('fixture.adminSession', { hold: true });
  await app.click(button(beside(app, ADMIN.title), 'Run 2 steps'));
  await app.until(() => footLine(beside(app, ADMIN.title)) === 'Approve in the Windows prompt.', 'the prompt line');
  assert.ok(button(beside(app, ADMIN.title), 'Waiting…').props.disabled);
  const op = (await app.inner.call('action.get', { planId })).operation;
  assert.deepEqual([op.state, op.adminSession, op.progress], ['running', 'prompt', 'Waiting for your approval']);
  await app.inner.call('fixture.adminSession', { advance: true });
  await app.until(() => footLine(beside(app, ADMIN.title)) === 'Check the steps in the window that opened, then press Run.', 'the window line');
  assert.ok(button(beside(app, ADMIN.title), 'Waiting…').props.disabled);
  assert.equal((await app.inner.call('action.get', { planId })).operation.adminSession, 'window');
  await app.inner.call('fixture.adminSession', { advance: true });
  await app.until(() => text(beside(app, ADMIN.title)).includes('2 of 2 done'), 'done');
  const done = (await app.inner.call('action.get', { planId })).operation;
  assert.equal(done.adminSession, undefined);
  assert.equal(done.nothingRan, undefined);
});

test('Stop while the helper\'s window is open: “Stopped before anything ran. Nothing changed.” (nothingRan)', async () => {
  const app = await startFullApp();
  await app.inner.call('fixture.checklistRestorePoint', { result: 'created' });
  const planId = await proposeAdmin(app);
  // Untick the restore point so nothing is made first.
  const rp = rpBox(beside(app, ADMIN.title));
  rp.props.onChange({ target: { checked: false } });
  await app.until(() => rpBox(beside(app, ADMIN.title)).props.checked === false, 'restore point unticked');
  await app.inner.call('fixture.adminSession', { hold: true });
  await app.click(button(beside(app, ADMIN.title), 'Run 2 steps'));
  await app.until(() => footLine(beside(app, ADMIN.title)) === 'Approve in the Windows prompt.', 'the prompt line');
  await app.inner.call('fixture.adminSession', { advance: true });
  await app.until(() => footLine(beside(app, ADMIN.title)) === 'Check the steps in the window that opened, then press Run.', 'the window line');
  const opId = (await app.inner.call('action.get', { planId })).operation.operationId;
  await app.inner.call('operation.stop', { operationId: opId });
  await app.until(() => text(beside(app, ADMIN.title)).includes('Stopped before anything ran. Nothing changed.'), 'stopped before anything ran');
  const op = (await app.inner.call('action.get', { planId })).operation;
  assert.deepEqual([op.state, op.nothingRan, op.adminSession], ['stopped', true, undefined]);
});
