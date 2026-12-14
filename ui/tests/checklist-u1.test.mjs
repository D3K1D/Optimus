// node --test ui/tests/   — m9 §21 phase 4 (U1), Design System Version 106: plans with commands as the design's PlanChecklist
// (ticks and needs, badges with red first, danger, refused steps, Run, the approval's payload, live states, Needs you, Signed
// by, Undo), the command trail (CommandTrail: live, Stop, administrator items, a reopened task), AdminChecks with commands,
// the leftovers that went (cooldown, needs scripts, the multi-step wording) and the layout rules that can be read from the CSS.
// Components render whole with their own state (mini-react.mjs); the pure helpers are checklist.js.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import fs from 'node:fs';
import vm from 'node:vm';
import { createMiniReact, all, text, byClass, button, buttons, hasClass } from './mini-react.mjs';
const require = createRequire(import.meta.url);
const FIX = require('../js/fix-plan.js');
const CS = require('../js/connection-state.js');
const CL = require('../js/checklist.js');
const src = (f) => fs.readFileSync(new URL('../js/' + f, import.meta.url), 'utf8');

function load() {
  const R = createMiniReact();
  const window = { React: R.React, OptTool: Object.assign({}, CS, { fixPlan: FIX }), matchMedia: () => ({ matches: false, addEventListener() {} }) };
  window.window = window;
  const ctx = vm.createContext({ window, document: { documentElement: {} }, navigator: { clipboard: { writeText: () => Promise.resolve() } }, console, setTimeout, clearTimeout,
    requestAnimationFrame: () => 0, cancelAnimationFrame() {} });
  for (const f of ['components.js', 'checklist.js', 'commands-ui.js']) vm.runInContext(src(f), ctx, { filename: f });
  return { R, OT: window.OptTool };
}
// One component on its own React: render() again after a handler changed its state.
function mount(name, props) {
  const { R, OT } = load();
  const m = { OT, props, tree: null, render() { m.tree = R.render(() => R.React.createElement(OT[name], m.props)); return m.tree; } };
  m.render();
  return m;
}
const noop = () => {};
const boxes = (t) => all(t).filter((n) => n.type === 'input' && n.props.type === 'checkbox');
const steps = (t) => byClass(t, 'ot-cl-step').filter((n) => !hasClass(n, 'is-rp'));
const badges = (n) => byClass(n, 'ot-step-badge').map((b) => [text(b), hasClass(b, 'is-risk')]);
const untick = (m, box) => { box.props.onChange({ target: { checked: false } }); return m.render(); };

// A host checklist step (action-plan.schema.json checklistStep) and plan.
const step = (n, more) => Object.assign({ n, kind: 'command', title: 'Step ' + n, what: 'Does thing ' + n + '.', command: 'Get-Thing -Id ' + n, commandSha256: 'a'.repeat(64),
  undoCommand: null, undoSha256: null, undo: 'no', admin: false, tags: [], tier: 'allowed', never: null, runsProgram: null, programs: [], undoPrograms: [], refused: null,
  needs: [], why: null }, more || {});
const plan = (list, more) => Object.assign({ planId: 'plan-0123456789abcdef', kind: 'checklist', status: 'awaiting_user', title: 'Fix the DNS', why: { text: 'Lookups time out.', by: 'Claude' },
  steps: list, runnable: list.filter((s) => !s.refused).length, restorePoint: { available: false, reason: 'flag_off' }, undoOf: null, ineligible: null }, more || {});
const view = (pl, op, entry) => CL.checklistView(pl, op, entry);
function checklist(pl, op, entry, more) {
  const v = view(pl, op, entry);
  return mount('PlanChecklist', Object.assign({ title: v.title, reason: v.reason, steps: v.steps, state: v.state, restorePoint: v.restorePoint, restorePointState: v.restorePointState,
    restorePointAt: v.restorePointAt, idBase: 'cl-t', onApprove: noop, onDecline: noop }, more || {}));
}

/* ---------- ticks and needs ---------- */
test('ticks follow needs: unticking a step unticks and disables the steps that need it; Run counts the ticks', () => {
  const pl = plan([step(1), step(2, { needs: [1] }), step(3)]);
  const got = [];
  const m = checklist(pl, null, null, { onApprove: (idx, o) => got.push([idx, o]) });
  assert.deepEqual(boxes(m.tree).map((b) => b.props.checked), [true, true, true]);
  assert.ok(text(m.tree).includes('3 of 3 ticked'));
  assert.ok(button(m.tree, 'Run 3 steps'));
  const t = untick(m, boxes(m.tree)[0]);
  assert.deepEqual(boxes(t).map((b) => [b.props.checked, !!b.props.disabled]), [[false, false], [false, true], [true, false]]);
  assert.ok(text(steps(t)[1]).includes('Needs step 1, which isn’t ticked.'));
  assert.ok(text(steps(t)[0]).includes('Later steps may need this one.'));
  button(t, 'Run 1 step').props.onClick();
  assert.deepEqual(JSON.parse(JSON.stringify(got)), [[[2], { restorePoint: false }]]);   // (made in the components' own realm)
  // The approval's payload: the host's step numbers, sorted, and the restore-point choice.
  assert.deepEqual(CL.approvalParams(pl.planId, view(pl).steps, got[0][0], got[0][1]), { planId: pl.planId, ticked: [3], restorePoint: false });
  assert.deepEqual(CL.approvalParams('p', view(pl).steps, [2, 0, 0, 9], { restorePoint: true }), { planId: 'p', ticked: [1, 3], restorePoint: true });
});

/* ---------- badges, danger, refused ---------- */
test('badges: Admin first, then the undo badge, then the host’s tags with the red ones first and in red; security reads “Turns off protection”', () => {
  const pl = plan([step(1, { admin: true, undo: 'yes', undoCommand: 'Undo-Thing', tags: ['deletes', 'registry', 'restartsNow', 'security', 'unsaved'] })]);
  assert.deepEqual(view(pl).steps[0].tags, ['restartsNow', 'security', 'unsaved', 'deletes', 'registry']);
  const m = checklist(pl);
  assert.deepEqual(badges(steps(m.tree)[0]), [['Administrator', false], ['Claude says it can be undone', false], ['Restarts the PC', true], ['Turns off protection', true],
    ['May lose unsaved work', true], ['Deletes files', false], ['Edits the registry', false]]);
  assert.ok(text(m.tree).includes('Windows asks once for administrator rights.'));
  // irreversible replaces the grey undo badge with the red one.
  const m2 = checklist(plan([step(1, { undo: 'none', tags: ['irreversible', 'slow'] })]));
  assert.deepEqual(badges(steps(m2.tree)[0]), [['Can’t be undone', true], ['Takes a while', false]]);
});
test('danger: the red badge and the red line, and only the step’s own tick (no extra one)', () => {
  const pl = plan([step(1, { tier: 'danger', tags: ['deletes', 'unknownTarget'], command: 'Remove-Item "$dir\\*" -Recurse' }), step(2)]);
  const v = view(pl);
  assert.equal(v.steps[0].danger, true);
  assert.deepEqual(v.steps[0].tags, ['deletes'], 'the danger tag is drawn from danger');
  const m = checklist(pl);
  const s0 = steps(m.tree)[0];
  assert.deepEqual(badges(s0).slice(0, 2), [['Can’t tell what it deletes', true], ['Can’t undo', false]]);
  const line = byClass(s0, 'ot-cl-dangerline')[0];
  assert.equal(text(line), 'Optimus can’t tell in advance what this will delete. It depends on what is on your PC when it runs.');
  assert.equal(boxes(s0).length, 1);
  assert.equal(boxes(s0)[0].props.checked, true);
  assert.ok(button(m.tree, 'Run 2 steps'));
});
test('refused steps: struck and locked with their sentence (never run, hardware, hidden, the host’s own); Run counts only what can run', () => {
  const pl = plan([
    step(1, { tier: 'blocked', refused: { code: 'fixture_rule', message: 'Optimus never runs this command.' } }),
    step(2, { tier: 'blocked', never: 'hardware', refused: { code: 'fixture_rule', message: 'Optimus never changes voltages, clock speeds or fan speeds.' } }),
    step(3, { tier: 'blocked', refused: { code: 'runtime_code', message: 'x' } }),
    step(4, { admin: true, refused: { code: 'admin_steps_later', message: 'This ready-made change needs administrator rights, so it can’t be part of this plan yet.' } }),
    step(5, { needs: [4], refused: { code: 'needs_refused', message: 'This step needs a step that can’t run.' } }),
    step(6)]);
  const m = checklist(pl);
  const s = steps(m.tree);
  const lines = s.map((x) => byClass(x, 'ot-cl-never').map(text)[0] || null);
  assert.deepEqual(lines, ['Optimus never runs commands like this, even with your approval.', 'Optimus never tunes hardware such as voltages or fans, even with your approval.',
    'Optimus only runs commands it can show you.', 'This ready-made change needs administrator rights, so it can’t be part of this plan yet.',
    'This step needs a step that can’t run.', null]);
  assert.deepEqual(s.map((x) => hasClass(x, 'is-never')), [true, true, true, true, true, false]);
  assert.deepEqual(boxes(m.tree).map((b) => [b.props.checked, !!b.props.disabled]), [[false, true], [false, true], [false, true], [false, true], [false, true], [true, false]]);
  assert.ok(text(m.tree).includes('1 of 1 ticked'));
  assert.ok(!text(m.tree).includes('Windows asks once'), 'a refused administrator step is not ticked');
  assert.ok(button(m.tree, 'Run 1 step'));
});
test('Run is disabled and reads “Run” when nothing can run (nothing_runs) or nothing is ticked', () => {
  const pl = plan([step(1, { tier: 'blocked', refused: { code: 'fixture_rule', message: 'Optimus never runs this command.' } })],
    { status: 'ineligible', ineligible: { code: 'nothing_runs', message: 'No step of this plan can run.' } });
  assert.equal(view(pl).nothingRuns, true);
  assert.equal(view(pl).state, 'review');
  const m = checklist(pl);
  assert.ok(text(m.tree).includes('Nothing in this plan can run.'));
  assert.equal(button(m.tree, 'Run').props.disabled, true);
  const m2 = checklist(plan([step(1)]));
  const t = untick(m2, boxes(m2.tree)[0]);
  assert.equal(button(t, 'Run').props.disabled, true);
});

/* ---------- the approval's answers ---------- */
test('approval errors: blocked_in_sequence on its step (the host’s sentence), or in the footer without n; Confirm risky steps cancelled; busy', () => {
  const SEQ = 'After the steps before it, this step would do more than on its own. Optimus won’t run them together.';
  assert.deepEqual(CL.approvalError({ status: 'unavailable', error: 'blocked_in_sequence', n: 2 }), { errorCause: null, error: null, blockedAt: 2 });
  const pl = plan([step(1), step(2)]);
  const m = checklist(pl, null, { blockedAt: 2 });
  assert.deepEqual(steps(m.tree).map((s) => byClass(s, 'ot-plan-fail').map(text)[0] || null), [null, SEQ]);
  assert.equal(byClass(steps(m.tree)[1], 'ot-plan-fail')[0].props.role, 'alert');
  // Without n (the propose-time check timed out, or an older shell): the footer says it.
  const noN = CL.approvalError({ status: 'unavailable', error: 'blocked_in_sequence' });
  assert.deepEqual(noN, { errorCause: null, error: SEQ, blockedAt: null });
  assert.ok(text(checklist(pl, null, null, { error: noN.error }).tree).includes('Couldn’t start: ' + SEQ));
  const closed = CL.approvalError({ status: 'cancelled' });
  assert.ok(text(checklist(pl, null, null, { errorCause: closed.errorCause }).tree).includes('The Windows approval window was closed, so nothing changed.'));
  assert.equal(CL.approvalError({ status: 'unavailable', error: 'action_active' }).errorCause, 'busy');
  assert.equal(CL.approvalError({ status: 'unavailable', error: 'admin_steps_later' }).error, 'This ready-made change needs administrator rights, so it can’t be part of this plan yet.');
  assert.equal(CL.approvalError({ status: 'error', error: 'bad_ticks' }).error, 'Windows didn’t answer.');
  for (const s of ['approved', 'stale', 'expired']) assert.equal(CL.approvalError({ status: s }), null);
});

/* ---------- running, paused, done ---------- */
const op = (state, st, more) => Object.assign({ operationId: 'op-0123456789abcdef', planId: 'plan-0123456789abcdef', kind: 'checklist', state, ticked: st.filter((s) => s.state !== 'notTicked').map((s) => s.n),
  restorePoint: null, undo: { available: false, reason: 'not_verified' }, error: null, steps: st.map((s) => Object.assign({ undo: { available: false, reason: 'not_verified' } }, s)) }, more || {});
test('running: each step’s live state and its output so far; Stop after this step', () => {
  const pl = plan([step(1), step(2), step(3)]);
  const o = op('running', [{ n: 1, state: 'done', output: 'Ran: Step 1\n', exitCode: 0 }, { n: 2, state: 'running', output: 'half\n' }, { n: 3, state: 'notTicked' }]);
  let stopped = 0;
  const m = checklist(pl, o, null, { onStop: () => stopped++ });
  assert.deepEqual(steps(m.tree).map((s) => text(byClass(s, 'ot-plan-state')[0])), ['Done', 'Running', 'Not ticked']);
  assert.ok(byClass(m.tree, 'ot-track')[0], 'the progress bar');
  assert.ok(text(m.tree).includes('Step 2 of 2'));
  assert.ok(text(steps(m.tree)[1]).includes('Output so far'));
  button(m.tree, 'Stop after this step').props.onClick();
  assert.equal(stopped, 1);
  assert.equal(boxes(m.tree).length, 0, 'no ticks while it runs');
});
test('paused: “Needs you”, the unsigned installer’s words, Run it anyway (continue) and Stop the plan (stop)', () => {
  const pl = plan([step(1, { tags: ['download'] }), step(2, { tags: ['program'], runsProgram: 'C:\\dl\\setup.exe', programs: ['C:\\dl\\setup.exe'], needs: [1] })]);
  const o = op('paused', [{ n: 1, state: 'done', output: 'ok', exitCode: 0 }, { n: 2, state: 'paused', signatures: [{ status: 'unsigned', publisher: null, file: 'setup.exe' }] }]);
  const calls = [];
  const m = checklist(pl, o, null, { onRunAnyway: (i) => calls.push(['continue', i]), onStop: () => calls.push(['stop']) });
  assert.equal(view(pl, o).state, 'paused');
  assert.ok(text(m.tree).includes('Needs you'));
  const pz = byClass(m.tree, 'ot-cl-paused')[0];
  assert.equal(text(pz), 'This installer isn’t signed. Nobody vouches for who made setup.exe. The plan is paused here.Run it anyway…Stop the plan');
  assert.ok(text(m.tree).includes('Paused at step 2 of 2'));
  button(m.tree, 'Run it anyway…').props.onClick();
  button(m.tree, 'Stop the plan').props.onClick();
  assert.deepEqual(calls, [['continue', 1], ['stop']]);
  // §21 review D4 (Design v109): while the shell's window is open both buttons wait.
  const w = checklist(pl, o, null, { confirmingRunAnyway: true, onRunAnyway: () => calls.push(['again']), onStop: () => calls.push(['stop again']) });
  assert.equal(text(byClass(w.tree, 'ot-cl-paused')[0]), 'This installer isn’t signed. Nobody vouches for who made setup.exe. The plan is paused here.Confirm in the window that opened.Waiting…Stop the plan');
  assert.equal(button(w.tree, 'Waiting…').props.disabled, true);
  assert.equal(button(w.tree, 'Stop the plan').props.disabled, true);
  assert.ok(hasClass(all(m.tree).find((n) => hasClass(n, 'ot-checklist')), 'is-paused'));
});
test('detached (Design v110): the grey “Keeps running on its own” badge, never red; a done or verified step that carries it says Optimus can’t tell if it worked', () => {
  const pl = plan([step(1, { tags: ['detached', 'slow'] }), step(2), step(3, { tags: ['detached'] }), step(4, { tags: ['detached'] })]);
  const before = checklist(pl);
  assert.deepEqual(badges(steps(before.tree)[0]).filter(([t]) => t !== 'Can’t undo'), [['Keeps running on its own', false], ['Takes a while', false]]);
  const o = op('partial', [{ n: 1, state: 'done', exitCode: 0, output: 'Task registered.' }, { n: 2, state: 'done', exitCode: 0, output: '' },
    { n: 3, state: 'verified', exitCode: 0, output: '' }, { n: 4, state: 'failed', exitCode: 1, output: '' }]);
  const m = checklist(pl, o);
  const line = 'Part of this keeps running on its own, so Optimus can’t tell if it worked.';
  const s = steps(m.tree);
  const dt = byClass(s[0], 'ot-cl-signed');
  assert.equal(dt.length, 1);
  assert.equal(text(dt[0]), line);
  // Design v111 item 25: sentences in plans are plain text (no monospace).
  assert.ok(hasClass(dt[0], 'text-callout') && hasClass(dt[0], 'ot-muted') && !hasClass(dt[0], 'text-mono-sm'));
  // The clock icon: the same path as the clock of the “Takes a while” badge.
  const pathOf = (n) => (all(n).find((x) => x.type === 'path') || { props: {} }).props.d;
  const clock = pathOf(byClass(steps(before.tree)[0], 'ot-step-badge').find((b) => text(b) === 'Takes a while'));
  assert.ok(clock && pathOf(dt[0]) === clock, 'the clock icon');
  assert.ok(text(s[2]).includes(line), 'verified too');
  assert.ok(!text(s[1]).includes(line), 'only a step that carries the tag');
  assert.ok(!text(s[3]).includes(line), 'a failed step says why it failed instead');
});
test('done: Signed by, Undo per step (named) and Undo all; a failed step says why; Done means the command finished', () => {
  const pl = plan([step(1, { undo: 'yes', undoCommand: 'Undo-1' }), step(2, { undo: 'yes', undoCommand: 'Undo-2', runsProgram: 'C:\\x\\a.exe' }), step(3, { undo: 'none' })]);
  const o = op('done', [{ n: 1, state: 'done', exitCode: 0, output: '', undo: { available: true, reason: null } },
    { n: 2, state: 'done', exitCode: 0, output: '', undo: { available: true, reason: null }, signature: { status: 'signed', publisher: 'Contoso Ltd', file: 'a.exe' } },
    { n: 3, state: 'done', exitCode: 0, output: '', undo: { available: false, reason: 'nothing_to_undo' } }], { undo: { available: true, reason: null } });
  const undone = [];
  const m = checklist(pl, o, null, { onUndoStep: (i) => undone.push(i), onUndoAll: () => undone.push('all'), onClose: noop });
  assert.ok(text(m.tree).includes('Signed by Contoso Ltd'));
  const und = buttons(m.tree).filter((b) => text(b).trim() === 'Undo');
  assert.deepEqual(und.map((b) => b.props['aria-label']), ['Undo: Step 1', 'Undo: Step 2']);
  und[1].props.onClick();
  button(m.tree, 'Undo all').props.onClick();
  assert.deepEqual(undone, [1, 'all']);
  assert.ok(text(m.tree).includes('3 of 3 done'));
  assert.ok(text(m.tree).includes('Done means the command finished. Optimus can’t check what it changed.'));
  const f = checklist(plan([step(1), step(2)]), op('partial', [{ n: 1, state: 'done', exitCode: 0 }, { n: 2, state: 'failed', exitCode: 5 }]));
  assert.ok(text(f.tree).includes('It ended with error code 5.'));
  assert.ok(text(f.tree).includes('Step 2 failed. The steps before it ran. Later steps were skipped.'));
  // An undo plan's title (no title of its own).
  assert.equal(view(plan([step(1), step(2)], { title: null, undoOf: 'op-1' })).title, 'Undo 2 steps');
});

test('restore point: Made only when the host made one; a Stop before it was made reads Skipped, never Made', () => {
  const pl = plan([step(1, { admin: true }), step(2)], { restorePoint: { available: true, reason: null } });
  const rp = (o) => CL.restorePointState(o);
  const rpText = (o) => text(byClass(byClass(checklist(pl, o).tree, 'is-rp')[0], 'ot-plan-state')[0]);
  const none = { result: null, at: null };
  // Stop while the helper's window was open: every step skipped, no restore point (nothingRan).
  const stopped = op('stopped', [{ n: 1, state: 'skipped' }, { n: 2, state: 'skipped' }], { restorePoint: none, nothingRan: true });
  assert.equal(rp(stopped), 'skipped');
  assert.equal(view(pl, stopped).restorePointAt, undefined);
  assert.equal(rpText(stopped), 'Skipped');
  // Ended without a result, even without nothingRan (an older host): not made.
  assert.equal(rp(op('failed', [{ n: 1, state: 'skipped' }, { n: 2, state: 'skipped' }], { restorePoint: none })), 'skipped');
  assert.equal(rp(op('stopped', [{ n: 1, state: 'queued' }, { n: 2, state: 'notTicked' }], { restorePoint: none })), 'skipped');
  // Running: being made until the host says; made, reused, failed and declined as the host says.
  assert.equal(rp(op('running', [{ n: 1, state: 'queued' }, { n: 2, state: 'queued' }], { restorePoint: none })), 'running');
  const made = { result: 'created', at: '2026-12-01T10:02:00Z' };
  assert.equal(rp(op('stopped', [{ n: 1, state: 'done', exitCode: 0 }, { n: 2, state: 'skipped' }], { restorePoint: made })), 'done');
  assert.equal(rp(op('done', [{ n: 1, state: 'done', exitCode: 0 }, { n: 2, state: 'done', exitCode: 0 }], { restorePoint: { result: 'reused', at: null } })), 'done');
  assert.equal(rpText(op('done', [{ n: 1, state: 'done', exitCode: 0 }, { n: 2, state: 'done', exitCode: 0 }], { restorePoint: { result: 'reused', at: null } })), 'Made');
  for (const r of ['failed', 'declined']) assert.equal(rp(op('failed', [{ n: 1, state: 'skipped' }, { n: 2, state: 'skipped' }], { restorePoint: { result: r, at: null } })), 'failed');
  assert.equal(rp(op('done', [{ n: 1, state: 'done' }], { restorePoint: null })), null);
});

/* ---------- the command trail ---------- */
const item = (id, state, more) => Object.assign({ id, turnId: 'turn-1', command: 'Get-Thing ' + id, why: 'To look at ' + id + '.', state, output: state === 'running' ? '' : 'out ' + id, admin: false, exitCode: state === 'done' ? 0 : null, at: '2026-12-01T10:00:00Z' }, more || {});
test('trail helpers: live items replace themselves by id (newest 200); a turn’s items; the running free command', () => {
  let list = [];
  list = CL.mergeCommand(list, item('cmd-1', 'running'));
  list = CL.mergeCommand(list, item('cmd-2', 'running', { admin: true }));
  list = CL.mergeCommand(list, item('cmd-1', 'done'));
  assert.deepEqual(list.map((c) => [c.id, c.state]), [['cmd-1', 'done'], ['cmd-2', 'running']]);
  assert.equal(CL.runningCommand(list), null, 'an administrator item isn’t stopped this way');
  list = CL.mergeCommand(list, item('cmd-3', 'running', { turnId: 'turn-2' }));
  assert.equal(CL.runningCommand(list).id, 'cmd-3');
  assert.deepEqual(CL.trailItems(list, 'turn-2').map((c) => c.id), ['cmd-3']);
  let many = [];
  for (let i = 0; i < 205; i++) many = CL.mergeCommand(many, item('cmd-' + i, 'done'));
  assert.equal(many.length, 200);
  assert.equal(many[0].id, 'cmd-5');
});
test('CommandTrail: live (looking around · n, the latest command, Stop), Admin marked, rows open to their output; finished: ran n commands, no Stop', () => {
  let stops = 0;
  const cmds = CL.trailItems([item('cmd-1', 'done'), item('cmd-2', 'done', { admin: true }), item('cmd-3', 'running')]);
  const m = mount('CommandTrail', { commands: cmds, running: true, ai: 'Claude', onStop: () => stops++ });
  assert.ok(text(m.tree).startsWith('Claude is looking around · 3Get-Thing cmd-3'));
  button(m.tree, 'Stop').props.onClick();
  assert.equal(stops, 1);
  all(m.tree).find((n) => hasClass(n, 'ot-trail-toggle')).props.onClick();
  const t = m.render();
  const rows = byClass(t, 'ot-trail-row');
  assert.deepEqual(rows.map((r) => [hasClass(r, 'is-' + (r === rows[2] ? 'running' : 'done')), byClass(r, 'ot-step-badge').map(text)[0] || null]), [[true, null], [true, 'Administrator'], [true, null]]);
  byClass(rows[1], 'ot-trail-cmd')[0].props.onClick();
  assert.ok(text(byClass(m.render(), 'ot-trail-row')[1]).includes('out cmd-2'));
  assert.ok(text(t).includes('Read-only commands run without asking. They don’t change anything.'));
  const done = mount('CommandTrail', { commands: cmds.slice(0, 2), ai: 'Claude', onStop: noop });
  assert.ok(text(done.tree).startsWith('Claude ran 2 commands'));
  assert.equal(button(done.tree, 'Stop'), null);
});
test('FixPanel working: the trail with its Stop replaces the looking-into-it line once a command ran; Activity live and finished', () => {
  let stops = 0;
  const cmds = CL.trailItems([item('cmd-1', 'running')]);
  const w = mount('FixPanel', { state: 'working', ai: 'Claude', commands: cmds, onStop: () => stops++ });
  assert.ok(byClass(w.tree, 'ot-trail')[0] && hasClass(byClass(w.tree, 'ot-trail')[0], 'is-compact'));
  assert.ok(!text(w.tree).includes('Claude is looking into it…'));
  assert.equal(buttons(w.tree).filter((b) => text(b).trim() === 'Stop').length, 1);
  button(w.tree, 'Stop').props.onClick();
  assert.equal(stops, 1);
  const plain = mount('FixPanel', { state: 'working', ai: 'Claude', onStop: noop });
  assert.ok(text(plain.tree).includes('Claude is looking into it…'));
  // Activity, live: the trail under the steps; its Stop is the running command's (agent.stopCommand).
  let cmdStops = 0;
  const a = mount('ActivityPanel', { title: 'Claude', active: true, items: [], used: {}, limits: {}, agent: 'Claude', commands: cmds, onStopCommand: () => cmdStops++, onStop: noop });
  const trail = byClass(a.tree, 'ot-activity-trail')[0];
  assert.ok(trail && hasClass(trail, 'is-live'));
  button(trail, 'Stop').props.onClick();
  assert.equal(cmdStops, 1);
  const noRun = mount('ActivityPanel', { title: 'Claude', active: true, items: [], used: {}, limits: {}, agent: 'Claude', commands: CL.trailItems([item('cmd-1', 'done')]), onStopCommand: null });
  assert.equal(button(byClass(noRun.tree, 'ot-activity-trail')[0], 'Stop'), null);
  // Finished: the fold between the answer and the steps.
  const f = mount('ActivityPanel', { title: 'Claude', finished: true, items: [], agent: 'Claude', goal: 'Why is it slow?', commands: CL.trailItems([item('cmd-1', 'done'), item('cmd-2', 'failed')]) });
  assert.ok(text(byClass(f.tree, 'ot-activity-trail')[0]).startsWith('Claude ran 2 commands'));
});

/* ---------- AdminChecks with commands ---------- */
test('AdminChecks with commands: each command and its why, “They only read.”, Run; named checks stay as they were; no wait', () => {
  const q = { requestId: 'chk-1', state: 'awaiting_user', checks: [
    { operationId: 'op-1', id: 'command', label: 'Your command', command: 'Get-BitLockerVolume', why: 'To see whether drive C is encrypted.', state: 'awaiting_user' },
    { operationId: 'op-2', id: 'storage.health', label: 'Disk health', command: 'Get-PhysicalDisk | Get-StorageReliabilityCounter', why: 'Disk wear.', state: 'awaiting_user' }] };
  const cmds = CL.checkCommands(q);
  assert.deepEqual(cmds, [{ command: 'Get-BitLockerVolume', why: 'To see whether drive C is encrypted.' }, { command: 'Get-PhysicalDisk | Get-StorageReliabilityCounter', why: 'Disk wear.' }]);
  assert.equal(CL.checkCommands({ checks: [{ label: 'Disk health' }] }), null);
  let ran = 0;
  const m = mount('FixPanel', { state: 'checks', ai: 'Claude', checks: ['Your command', 'Disk health'], checkCommands: cmds, checksState: 'ask', onRunChecks: () => ran++, onDeclineChecks: noop });
  const t = text(m.tree);
  assert.ok(t.includes('Claude wants to run these. They need administrator rights.'));
  assert.deepEqual(byClass(m.tree, 'ot-adminchecks-src').map(text), ['Get-BitLockerVolume', 'Get-PhysicalDisk | Get-StorageReliabilityCounter']);
  assert.deepEqual(byClass(m.tree, 'ot-adminchecks-why').map(text), ['To see whether drive C is encrypted.', 'Disk wear.']);
  assert.ok(t.includes('They only read. Windows asks first.'));
  assert.deepEqual(buttons(m.tree).map((b) => text(b).trim()), ['Not now', 'Run']);
  button(m.tree, 'Run').props.onClick();
  assert.equal(ran, 1);
  const named = mount('AdminChecks', { state: 'ask', ai: 'Claude', checks: ['Disk health'], secondsLeft: 40 });
  assert.ok(text(named.tree).includes('Claude wants to read these.') && text(named.tree).includes('Nothing is changed. Windows asks first.'));
  assert.equal(!!button(named.tree, 'Run checks').props.disabled, false);
  const wait = mount('AdminChecks', { state: 'wait', ai: 'Claude', checks: ['Disk health'], secondsLeft: 40 });
  assert.ok(!/You can run these in/.test(text(wait.tree)));
});

/* ---------- leftovers ---------- */
test('leftovers are gone: the cooldown, needs scripts / scriptsOff, approved scripts and the multi-step wording', () => {
  for (const f of ['components.js', 'app-flow.js', 'fix-plan.js', 'commands-ui.js', 'checklist.js']) {
    const s = src(f);
    for (const gone of ['You can run these in', 'You said no a moment ago', 'needsScripts', 'needs_scripts', 'scriptsOff', 'retryAt', 'secondsLeft', 'could do this with a script', 'cooldown',
      'ScriptApproval', 'propose_script', 'scriptView', 'Show script'])
      assert.ok(!s.includes(gone), f + ': ' + gone);
    assert.ok(!/multi-step fix/i.test(s), f + ': multi-step fix');
  }
  assert.equal(FIX.fixPanelState({ state: 'needs_scripts' }), null);
  assert.equal(FIX.checksView({ state: 'awaiting_user', retryAt: new Date(Date.now() + 60000).toISOString(), checks: [{ label: 'x', state: 'awaiting_user' }] }, Date.now()).state, 'ask');
  assert.equal(FIX.afterStale({ kind: 'checklist' }), 'expire');
  assert.equal(FIX.afterStale({ kind: 'checklist', undoOf: 'op-1' }), 'undo');
});

/* ---------- layout rules that can be read ---------- */
test('layout: every class the commands UI uses is styled; narrow screens stack; long commands wrap; reduced motion; no new libraries', () => {
  const css = fs.readdirSync(new URL('../css/', import.meta.url)).map((f) => fs.readFileSync(new URL('../css/' + f, import.meta.url), 'utf8')).join('\n');
  const used = new Set();
  for (const f of ['commands-ui.js']) for (const m of src(f).matchAll(/['\s](ot-[a-z0-9-]+)/g)) used.add(m[1]);
  const missing = [...used].filter((c) => !new RegExp('\\.' + c.replace(/-/g, '\\-') + '(?![a-z0-9-])').test(css));
  assert.deepEqual(missing, []);
  const cmd = fs.readFileSync(new URL('../css/commands.css', import.meta.url), 'utf8');
  const narrow = cmd.slice(cmd.indexOf('@media (max-width: 420px)'));
  assert.ok(/\.ot-cl \.ot-cl-step \{ grid-template-columns: 26px minmax\(0, 1fr\); \}/.test(narrow), 'a step stacks on a phone');
  assert.ok(/\.ot-cmd-copy span \{ position: absolute;/.test(narrow), 'Copy keeps only its icon on a phone');
  for (const c of ['ot-cmd-src', 'ot-out-text', 'ot-trail-src', 'ot-adminchecks-src']) assert.ok(new RegExp('\\.' + c + ' \\{[^}]*overflow-wrap: anywhere').test(cmd), c + ' wraps');
  assert.ok(/\.ot-trail-last \{[^}]*text-overflow: ellipsis/.test(cmd));
  // Design v108: on a phone the trail's Stop takes its own row, right-aligned, and the latest command wraps to two lines at
  // most (a very long command doesn't grow the row); above 420 px it stays one line, cut with an ellipsis.
  assert.ok(/\.ot-trail-head \{ flex-wrap: wrap; \}/.test(narrow) && /\.ot-trail-head > \.ot-trail-toggle \{ flex-basis: 100%; \}/.test(narrow), 'the trail’s Stop drops under the text on a phone');
  assert.ok(/\.ot-trail-head > \.ot-btn \{ margin: 0 0 6px auto; \}/.test(narrow), 'Stop sits right on its own row');
  const last = (narrow.match(/\.ot-trail-last \{([^}]*)\}/) || [])[1] || '';
  for (const d of ['white-space: normal', 'overflow-wrap: anywhere', 'display: -webkit-box', '-webkit-box-orient: vertical', '-webkit-line-clamp: 2']) assert.ok(last.includes(d), 'the latest command on a phone: ' + d);
  assert.ok(!/overflow: visible/.test(last), 'the clamp keeps the base rule’s overflow: hidden');
  assert.ok(/\.ot-trail-last \{[^}]*overflow: hidden/.test(cmd.slice(0, cmd.indexOf('@media (max-width: 420px)'))), 'the base rule hides the overflow');
  assert.ok(/@media \(prefers-reduced-motion: reduce\)/.test(cmd));
  for (const c of ['ot-cmd-copy', 'ot-out-more', 'ot-disc-btn', 'ot-trail-toggle', 'ot-trail-cmd', 'ot-cl-check input']) assert.ok(new RegExp('\\.' + c + ':focus-visible').test(cmd), c + ' shows focus');
  assert.ok(!/\bimport\b|require\(/.test(src('commands-ui.js')) && !/\bimport\b|require\(/.test(src('checklist.js').replace(/module\.exports/g, '')));
  const html = fs.readFileSync(new URL('../index.html', import.meta.url), 'utf8');
  const order = ['js/components.js', 'js/checklist.js', 'js/commands-ui.js', 'js/app-flow.js'].map((s) => html.indexOf(s));
  assert.ok(order.every((x, i) => x > 0 && (i === 0 || x > order[i - 1])), 'loaded after components.js, before app-flow.js');
  assert.ok(html.includes('css/commands.css'));
});
