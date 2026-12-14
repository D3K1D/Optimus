// node --test ui/tests/   — UI round 2 item 5 (design v113, design/design-system/components/RoundTwo/README.md): words for the
// new safety codes. The guard's danger reasons (step.dangerReason) as the red badge and red line, the too_long step and
// banner, and untrusted_folder's own words (still the helperMissing case for grouping).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import fs from 'node:fs';
import vm from 'node:vm';
import { createMiniReact, all, text, byClass, button, hasClass } from './mini-react.mjs';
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
function mount(name, props) {
  const { R, OT } = load();
  return R.render(() => R.React.createElement(OT[name], props));
}
const noop = () => {};
const steps = (t) => byClass(t, 'ot-cl-step').filter((n) => !hasClass(n, 'is-rp'));
const badges = (n) => byClass(n, 'ot-step-badge').map((b) => [text(b), hasClass(b, 'is-risk')]);
const step = (n, more) => Object.assign({ n, kind: 'command', title: 'Step ' + n, what: 'Does thing ' + n + '.', command: 'Get-Thing -Id ' + n, commandSha256: 'a'.repeat(64),
  undoCommand: null, undoSha256: null, undo: 'no', admin: false, tags: [], tier: 'allowed', never: null, runsProgram: null, programs: [], undoPrograms: [], refused: null,
  needs: [], why: null }, more || {});
const plan = (list) => ({ planId: 'plan-0123456789abcdef', kind: 'checklist', status: 'awaiting_user', title: 'Fix it', why: { text: 'Because.', by: 'Claude' },
  steps: list, runnable: list.filter((s) => !s.refused).length, restorePoint: { available: false, reason: 'flag_off' }, undoOf: null, ineligible: null });
function checklist(pl, more) {
  const v = CL.checklistView(pl, null, null);
  return mount('PlanChecklist', Object.assign({ title: v.title, reason: v.reason, steps: v.steps, state: v.state, restorePoint: v.restorePoint, idBase: 'cl-t', onApprove: noop, onDecline: noop }, more || {}));
}

const REASONS = {
  remote_program: ['Runs a program from the internet', 'This downloads a program and runs it straight away, so Optimus can’t check it first.'],
  unknown_change: ['Unknown change', 'Optimus doesn’t know this command, and it changes something on your PC.'],
  autostart: ['Starts on its own', 'This makes something start by itself, for example when Windows starts or a program opens.']
};

test('5: each danger reason is the red badge and the red line under the step; no reason keeps “Can’t tell what it deletes”', () => {
  const list = Object.keys(REASONS).map((r, i) => step(i + 1, { tier: 'danger', dangerReason: r }));
  list.push(step(4, { tier: 'danger', tags: ['unknownTarget'] }));
  const t = checklist(plan(list));
  const rows = steps(t);
  Object.values(REASONS).forEach(([badge, line], i) => {
    assert.deepEqual(badges(rows[i]).filter(([, red]) => red).map(([w]) => w), [badge], 'badge ' + badge);
    assert.equal(text(byClass(rows[i], 'ot-cl-dangerline')[0]), line);
  });
  assert.deepEqual(badges(rows[3]).filter(([, red]) => red).map(([w]) => w), ['Can’t tell what it deletes']);
  assert.ok(text(byClass(rows[3], 'ot-cl-dangerline')[0]).startsWith('Optimus can’t tell in advance'));
  // A reason on a step that is not danger shows nothing.
  assert.equal(CL.checklistView(plan([step(1, { dangerReason: 'autostart' })])).steps[0].dangerReason, undefined);
});

test('5: a too-long command is a locked never-run step with its own line', () => {
  const pl = plan([step(1), step(2, { tier: 'blocked', never: 'tooLong', refused: { code: 'too_large', message: 'Optimus never runs commands like this, even with your approval.' } })]);
  const v = CL.checklistView(pl);
  assert.equal(v.steps[1].never, 'tooLong');
  const t = checklist(pl);
  const row = steps(t)[1];
  assert.ok(hasClass(row, 'is-never'));
  assert.equal(text(byClass(row, 'ot-cl-never')[0]), 'This command is too long to show in full, so Optimus won’t run it.');
  assert.equal(all(row).find((n) => n.type === 'input').props.disabled, true);
});

test('5: the shell refusing too_long shows the plan’s can’t-run banner naming the step', () => {
  const long = 'Write-Output ' + 'x'.repeat(4100);
  const pl = plan([step(1), step(2, { command: long })]);
  const why = CL.approvalError({ status: 'unavailable', error: 'too_long' }, pl.steps, [1, 2]);
  assert.deepEqual([why.error, why.errorCause, why.tooLongAt], [null, null, 1]);
  const t = checklist(pl, { tooLongAt: why.tooLongAt });
  const warn = byClass(t, 'ot-plan-warn')[0];
  assert.equal(text(warn), 'This plan can’t run. Nothing was changed. Step 2 is too long to show in full.');
  assert.equal(warn.props.role, 'alert');
  // Without a step over the limit the banner keeps only its first sentence.
  assert.equal(CL.approvalError({ status: 'unavailable', error: 'too_long' }, pl.steps, [1]).tooLongAt, -1);
});

test('5: untrusted_folder has its own words and no Report a problem; its case stays helperMissing', () => {
  const x = { code: 'untrusted_folder', adminCase: 'helperMissing' };
  assert.equal(FIX.adminCaseOf(x), 'untrustedFolder');
  assert.equal(FIX.adminCaseOf({ code: 'broker_missing', adminCase: 'helperMissing' }), 'helperMissing');
  const { OT } = load();
  const sentence = 'Optimus can’t use administrator rights from this copy, because its helper is in a folder other programs can change. Install Optimus with its installer.';
  assert.equal(OT.adminFail('untrustedFolder', 'change'), sentence + ' Nothing was changed.');
  const { R } = load();
  const t = R.render(() => R.React.createElement(load().OT.FixPanel, { state: 'blocked', adminFail: 'untrustedFolder', ai: 'Claude', onReport: noop, onRetry: noop }));
  assert.ok(text(t).includes(sentence + ' Nothing was changed.'));
  assert.ok(!button(t, 'Report a problem'));
  // The fixture's copy of the host's table keeps the case.
  const FA = require('../js/adapter-fixture-actions.js');
  assert.equal(FA.ADMIN_FAIL_CASES.untrusted_folder, 'helperMissing');
});

test('5: the fixture guard gives the danger reasons the host gives', () => {
  const host = src('adapter-fixture-checklist.js');
  assert.match(host, /reason: 'remote_program'/);
  assert.match(host, /reason: 'autostart'/);
  assert.match(host, /dangerReason: worst\.tier === 'danger'/);
});
