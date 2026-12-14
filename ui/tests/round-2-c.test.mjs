// node --test ui/tests/   — UI round 2, part C (design v114, design/design-system/components/RoundTwo/README.md,
// "v114. Answers to the round-2 build"), by item ID.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import fs from 'node:fs';
import vm from 'node:vm';
const require = createRequire(import.meta.url);
const FIX = require('../js/fix-plan.js');
const CS = require('../js/connection-state.js');

// A React stub: function components are called (hooks give their initial values), host elements stay as a tree.
function loadComponents(files = ['components.js'], state) {
  const React = {
    createElement(type, props, ...children) {
      props = Object.assign({}, props, { children: children.length <= 1 ? children[0] : children });
      return typeof type === 'function' ? type(props) : { type, props };
    },
    useState: (v) => [state && state.length ? state.shift() : typeof v === 'function' ? v() : v, () => {}], useRef: (v) => ({ current: v === undefined ? null : v }),
    useEffect() {}, useLayoutEffect() {}, useMemo: (f) => f(), useCallback: (f) => f, useId: () => 'id', Fragment: 'fragment'
  };
  const window = { React, OptTool: Object.assign({}, CS, { fixPlan: FIX }), matchMedia: () => ({ matches: false, addEventListener() {} }) };
  const ctx = vm.createContext({ window, document: { documentElement: {} }, navigator: {}, console, setTimeout, clearTimeout, requestAnimationFrame: () => 0, cancelAnimationFrame() {} });
  for (const f of files) vm.runInContext(fs.readFileSync(new URL('../js/' + f, import.meta.url), 'utf8'), ctx);
  return window.OptTool;
}
const OT = loadComponents();
function nodes(n, out = []) {
  if (n == null || n === false || n === true) return out;
  if (Array.isArray(n)) { n.forEach((x) => nodes(x, out)); return out; }
  if (typeof n !== 'object') return out;
  out.push(n); nodes(n.props && n.props.children, out); return out;
}
function text(n) {
  if (n == null || n === false || n === true) return '';
  if (Array.isArray(n)) return n.map(text).join('');
  if (typeof n !== 'object') return String(n);
  return text(n.props && n.props.children);
}
const has = (n, c) => String((n.props && n.props.className) || '').split(/\s+/).includes(c);
const cls = (t, c) => nodes(t).filter((n) => has(n, c));
const buttons = (tree) => nodes(tree).filter((n) => n.type === 'button').map((b) => text(b).trim());
const noop = () => {};
const src = (f) => fs.readFileSync(new URL('../js/' + f, import.meta.url), 'utf8');
const cssSrc = (f) => fs.readFileSync(new URL('../css/' + f, import.meta.url), 'utf8').replace(/\/\*[\s\S]*?\*\//g, '');
const allCss = fs.readdirSync(new URL('../css/', import.meta.url)).filter((f) => f.endsWith('.css')).map(cssSrc).join('\n');

/* ---------- S-19: the privacy line ---------- */
test('S-19: "Names and secrets · Never" says Wi-Fi names and IP addresses are shared', () => {
  const t = OT.PermissionsPanel({ agent: 'Claude', skipNote: true, onContinue: noop });
  const row = cls(t, 'ot-perm-row').find((r) => text(r).includes('Names and secrets'));
  assert.ok(text(row).includes('Your name, the PC’s name, passwords and keys stay hidden. Wi-Fi names and IP addresses are shared.'));
});

/* ---------- S-7: an undo the AI wrote ---------- */
const CL = require('../js/checklist.js');
const { createMiniReact, all: mAll, text: mText, byClass: mByClass, hasClass: mHasClass, button: mButton } = await import('./mini-react.mjs');
function loadMini() {
  const R = createMiniReact();
  const window = { React: R.React, OptTool: Object.assign({}, CS, { fixPlan: FIX }), matchMedia: () => ({ matches: false, addEventListener() {} }), addEventListener() {}, removeEventListener() {} };
  window.window = window;
  const ctx = vm.createContext({ window, document: { documentElement: {}, addEventListener() {}, removeEventListener() {}, getElementById: () => null, activeElement: null }, navigator: { clipboard: { writeText: () => Promise.resolve() } }, console, setTimeout, clearTimeout,
    requestAnimationFrame: () => 0, cancelAnimationFrame() {} });
  for (const f of ['components.js', 'checklist.js', 'commands-ui.js']) vm.runInContext(src(f), ctx, { filename: f });
  return { R, OT: window.OptTool };
}
function mountMini(name, props) { const { R, OT: O } = loadMini(); return R.render(() => R.React.createElement(O[name], props)); }
const clStep = (n, more) => Object.assign({ n, kind: 'command', title: 'Step ' + n, what: 'Does thing ' + n + '.', command: 'Get-Thing -Id ' + n, commandSha256: 'a'.repeat(64),
  undoCommand: null, undoSha256: null, undo: 'no', admin: false, tags: [], tier: 'allowed', never: null, runsProgram: null, programs: [], undoPrograms: [], refused: null,
  needs: [], why: null }, more || {});
const clPlan = (list) => ({ planId: 'plan-0123456789abcdef', kind: 'checklist', status: 'awaiting_user', title: 'Fix it', why: { text: 'Because.', by: 'Claude' },
  steps: list, runnable: list.length, restorePoint: { available: false, reason: 'flag_off' }, undoOf: null, ineligible: null });
const undoBadge = (stepNode) => mByClass(stepNode, 'ot-step-badge').map(mText).find((t) => /undo|undone/i.test(t));

test('S-7: a command step’s undo is the AI’s claim; a ready-made change keeps “Can undo”', () => {
  const pl = clPlan([
    clStep(1, { undo: 'yes', undoCommand: 'Undo-Thing -Id 1', undoSha256: 'b'.repeat(64) }),
    { n: 2, kind: 'change', label: 'Turn on Game Mode', title: 'Turn on Game Mode', what: null, undo: 'yes', admin: false, tags: [], tier: 'allowed', needs: [], refused: null, why: null,
      rows: [{ label: 'Game Mode', before: 'Off', after: 'On' }] },
    clStep(3, { undo: 'no' }),
    clStep(4, { undo: 'none' })]);
  const v = CL.checklistView(pl, null, null);
  assert.deepEqual(v.steps.map((s) => s.kind), ['command', 'change', 'command', 'command']);
  const m = mountMini('PlanChecklist', { title: v.title, reason: v.reason, steps: v.steps, state: v.state, restorePoint: v.restorePoint, idBase: 'c7', ai: 'ChatGPT', onApprove: noop, onDecline: noop });
  const rows = mByClass(m, 'ot-cl-step').filter((n) => !mHasClass(n, 'is-rp'));
  assert.deepEqual(rows.map(undoBadge), ['ChatGPT says it can be undone', 'Can undo', 'Can’t undo', 'Nothing to undo']);
  // No AI name given: the checklist's default AI.
  const d = mountMini('PlanChecklist', { title: v.title, reason: v.reason, steps: v.steps.slice(0, 1), state: v.state, idBase: 'c7b', onApprove: noop, onDecline: noop });
  assert.equal(undoBadge(mByClass(d, 'ot-cl-step')[0]), 'Claude says it can be undone');
});

/* ---------- R2-2: the report sheet's source link is a 24 px target ---------- */
test('R2-2: .ot-rrow-srcbtn is inline-flex, centred, at least 24 px tall at every width; the 2-line clamp is gone', () => {
  const rules = [...allCss.matchAll(/([^{}]*\.ot-rrow-srcbtn[^{}]*)\{([^}]*)\}/g)];
  const base = rules.find((r) => r[1].trim() === '.ot-rrow-srcbtn');
  assert.ok(base, 'the base rule');
  assert.match(base[2], /display:\s*inline-flex/);
  assert.match(base[2], /align-items:\s*center/);
  assert.match(base[2], /min-height:\s*24px/);
  // No later rule (any width) lowers it.
  for (const r of rules) assert.ok(!/min-height:\s*(1?\d|2[0-3])px|height:\s*(1?\d|2[0-3])px/.test(r[2]), r[1]);
  assert.ok(!allCss.includes('ot-rrow-clamp'));
});

/* ---------- R2-3: the logo menu's version ---------- */
test('R2-3: the logo menu shows the version the shell reports, "Optimus" alone without one; the fixture’s is clearly not a release', async () => {
  const RP = loadComponents(['components.js', 'report-problem.js']);
  const ver = (v) => text(cls(RP.AppMenu({ open: true, version: v, onReport: noop }), 'ot-appmenu-ver')[0]);
  assert.equal(ver('0.9.5'), 'Optimus 0.9.5');
  assert.equal(ver(null), 'Optimus');
  assert.ok(!src('report-problem.js').includes('0.9.0') && !src('app-flow.js').includes('0.9.0') && !src('adapter-fixture.js').includes('0.9.0'));
  const { createFixtureAdapter } = require('../js/adapter-fixture.js');
  const fixture = JSON.parse(fs.readFileSync(new URL('../fixtures/m1-simulated-audit.json', import.meta.url), 'utf8'));
  const extras = JSON.parse(fs.readFileSync(new URL('../fixtures/m2-extras.json', import.meta.url), 'utf8'));
  const m = {}; const storage = { getItem: (k) => (k in m ? m[k] : null), setItem: (k, v) => { m[k] = String(v); } };
  const be = createFixtureAdapter({ fixture, extras, storage, timeScale: 0.01 });
  const st = await be.call('shell.crashStatus', {});
  assert.equal(st.version, '0.0.0-fixture');
  assert.ok((await be.call('shell.problemReport', { operation: 'scan' })).text.startsWith('Optimus 0.0.0-fixture · '));
});

/* ---------- R2-1: schtasks /sc onlogon and onstart start on their own ---------- */
test('R2-1, S-32: the fixture guard, like sg-3.9, makes every task create, a change that sets or enables it, and Enable-ScheduledTask danger autostart; /sc once is not', () => {
  const line = src('adapter-fixture-checklist.js').split('\n').find((l) => /schtasks/.test(l) && /reason: 'autostart'/.test(l));
  assert.ok(line, 'the fixture rule');
  const re = vm.runInNewContext('(' + line.match(/re: (\/.*\/i),/)[1] + ')');
  for (const t of ['schtasks /create /tn Updater /tr "C:\\Tools\\updater.exe" /sc onlogon', 'schtasks /create /tn Updater /tr "C:\\Tools\\updater.exe" /sc onstart /ru SYSTEM',
    'schtasks.exe /sc ONLOGON /create /tn Updater /tr C:\\Tools\\updater.exe', 'schtasks /create /tn Cleanup /tr "C:\\Tools\\clean.exe" /sc daily',
    'schtasks /create /tn x /sc $t /tr C:\\Tools\\a.exe', 'schtasks /create /tn x /xml C:\\t.xml', 'schtasks /change /tn Updater /tr C:\\Tools\\new.exe',
    'schtasks /change /tn Updater /enable', 'Enable-ScheduledTask -TaskName Updater']) assert.ok(re.test(t), t);
  for (const t of ['schtasks /create /tn Once /tr C:\\Tools\\a.exe /sc once /st 23:00', 'schtasks /change /tn Updater /disable', 'schtasks /delete /tn Updater /f',
    'schtasks /query /tn onlogon', 'schtasks /run /tn Updater', 'Disable-ScheduledTask -TaskName Updater']) assert.ok(!re.test(t), t);
  // The step shows the red "Starts on its own" badge.
  const v = CL.checklistView(clPlan([clStep(1, { tier: 'danger', dangerReason: 'autostart', admin: true, tags: ['program', 'detached'], command: 'schtasks /create /tn Updater /tr "C:\\Tools\\updater.exe" /sc onlogon' })]), null, null);
  const m = mountMini('PlanChecklist', { title: v.title, reason: v.reason, steps: v.steps, state: v.state, idBase: 'r21', onApprove: noop, onDecline: noop });
  const red = mByClass(m, 'ot-step-badge').filter((b) => mHasClass(b, 'is-risk')).map(mText);
  assert.deepEqual(red, ['Starts on its own']);
});

/* ---------- item 7: the v114 bundle changes, mirrored in the app ---------- */
test('B2: a check-up row’s tick column is the globe mark, not the id', () => {
  const s = src('components.js');
  const row = s.slice(s.indexOf("className: cx('ot-rrow is-checkup'"), s.indexOf("className: cx('ot-rrow is-checkup'") + 400);
  assert.match(row, /h\('span', \{ className: 'ot-rrow-mark', 'aria-hidden': true \}, h\(Icon, \{ name: 'globe', size: 14 \}\)\)/);
  assert.ok(!/c\.id\)/.test(row.split('ot-rrow-main')[0]));
});

test('B3: the logo menu’s tools are the six, with no Organize', () => {
  const s = src('app-flow.js');
  const list = s.slice(s.indexOf('var topTools = toolsInMenu ? ['), s.indexOf('var topTools = toolsInMenu ? [') + 900);
  assert.deepEqual([...list.matchAll(/label: '([^']+)'/g)].map((m) => m[1]), ['Suggestions', 'Summarize with AI', 'History', 'Activity', 'Scan', 'Report']);
  assert.ok(!/Organize/.test(s));
});

test('B4: Show me how stores no "Show me how: <title>" label; it asks the AI the plain question', () => {
  const s = src('app-flow.js');
  assert.ok(!s.includes("'Show me how: '"));
  assert.match(s, /agentAsk\('How do I fix this myself\? ' \+ title, card\.id, null\); return; \}/);
});

test('B5: the fixture’s long check-up sample is the reworded title, 100 characters or fewer', () => {
  const t = 'This graphics driver can make games and videos freeze briefly after the PC wakes from sleep.';
  assert.ok(src('adapter-fixture-research.js').includes("title: '" + t + "'"));
  assert.ok(t.length <= 100);
});

test('B6: untrustedFolder is one sentence in the admin-failure spot, with no separate “why”', () => {
  const s = 'Optimus can’t use administrator rights from this copy, because its helper is in a folder other programs can change. Install Optimus with its installer.';
  assert.equal(OT.adminFail('untrustedFolder', 'change'), s + ' Nothing was changed.');
  const card = OT.FixPanel({ state: 'blocked', adminFail: 'untrustedFolder', ai: 'Claude', onReport: noop, onRetry: noop });
  assert.equal(text(card).split('because its helper').length, 2);
  assert.ok(!text(card).includes('so Optimus won’t start it'));
});

test('B7: the too-long banner without a step number says “One step is too long to show in full.”', () => {
  const v = CL.checklistView(clPlan([clStep(1)]), null, null);
  const m = mountMini('PlanChecklist', { title: v.title, reason: v.reason, steps: v.steps, state: v.state, idBase: 'b7', tooLongAt: -1, onApprove: noop, onDecline: noop });
  assert.equal(mText(mByClass(m, 'ot-plan-warn')[0]), 'This plan can’t run. Nothing was changed. One step is too long to show in full.');
});

test('B8–B10: Hide keeps “Hide all like this”; a card with its own action ends <own buttons> · Hide · Later, with no quiet Ignore or Intended', () => {
  assert.deepEqual(JSON.parse(JSON.stringify(OT.HIDE_CHOICES.map((c) => [c.id, c.label]))), [['finding', 'Hide this'], ['intended', 'I set this on purpose'], ['snooze', 'Ask again in 30 days'], ['rule', 'Hide all like this']]);
  const picked = [];
  const t = OT.InsightCard({ category: 'performance', text: 'x', options: ['Preview change', 'View steps', 'Ignore', 'Intended'], onOption: noop, onLater: noop,
    onNo: (c) => picked.push(c), onIgnore: noop, ignoreChoices: [{ id: 'finding', label: 'Hide this' }] });
  const row = cls(t, 'ot-insight-actions')[0];
  assert.deepEqual(buttons(row), ['Preview change', 'View steps', 'Hide', 'Later']);
  // Hide opens the Hide menu; its last choice hides every finding of this kind.
  const { R, OT: O } = loadMini();
  const props = { category: 'performance', text: 'x', options: ['Preview change', 'Ignore', 'Intended'], onOption: noop, onLater: noop, onNo: (c) => picked.push(c), onIgnore: noop };
  let tree = R.render(() => R.React.createElement(O.InsightCard, props));
  mButton(tree, 'Hide').props.onClick();
  tree = R.render(() => R.React.createElement(O.InsightCard, props));
  assert.deepEqual(mByClass(tree, 'ot-menu-item').map(mText), ['Hide this', 'I set this on purpose', 'Ask again in 30 days', 'Hide all like this']);
  mByClass(tree, 'ot-menu-item')[3].props.onClick();
  assert.deepEqual(picked, ['rule']);
  // The Ignore scope chips are not drawn under such a card.
  assert.equal(cls(t, 'ot-ignore-choice').length, 0);
  // B11: without onNo (an AI card), the row keeps its quiet buttons.
  const ai = OT.InsightCard({ category: 'performance', text: 'x', options: ['Open settings', 'Ignore'], onOption: noop, onLater: noop });
  assert.deepEqual(buttons(cls(ai, 'ot-insight-actions')[0]), ['Open settings', 'Ignore', 'Later']);
  // The page passes onNo for a finding's card only.
  assert.match(src('app-flow.js'), /onNo: aiCard \? null : function \(choice\) \{ ignoreAs\(curCard, choice\); \},/);
});

/* ---------- F-6: Start fresh on the newer-data screen ---------- */
function newerScreen(answer, extra) {
  const { R, OT: O } = loadMini();
  const calls = { aside: 0, retry: 0, cancel: 0 };
  let resolve = null;
  const props = Object.assign({ onGetNewest: noop, onClose: noop, onRetry: () => calls.retry++, onCancel: () => calls.cancel++,
    onSetAside: () => { calls.aside++; return answer === undefined ? new Promise((r) => { resolve = r; }) : Promise.resolve(answer); } }, extra || {});
  const view = { calls, render: () => R.render(() => R.React.createElement(O.NewerDataScreen, props)), resolve: (v) => resolve(v) };
  return view;
}
const tick = () => new Promise((r) => setTimeout(r, 0));

test('F-6: "Or: Start fresh" goes straight to the shell (Windows asks), reads "Moving…" while it waits, then "Moved aside" with no buttons', async () => {
  const v = newerScreen();
  let t = v.render();
  const alts = mByClass(t, 'ot-insight-alts')[0];
  assert.equal(mText(alts), 'Or:Start fresh');
  mButton(alts, 'Start fresh').props.onClick();
  t = v.render();
  assert.equal(v.calls.aside, 1, 'no in-page confirm: one click reaches the shell');
  assert.equal(mText(mByClass(t, 'ot-newer')[0]).includes('Start fresh?'), false);
  const moving = mButton(mByClass(t, 'ot-insight-alts')[0], 'Moving…');
  assert.equal(moving.props.disabled, true);
  assert.equal(mButton(t, 'Get the newest version').props.disabled, true);
  v.resolve({ movedAside: true });
  await tick(); t = v.render();
  assert.equal(mText(mAll(t).find((n) => n.type === 'h1')), 'Start fresh?');
  const ok = mByClass(t, 'ot-newer-status')[0];
  assert.equal(mText(ok), 'Moved aside. Optimus is starting fresh.');
  assert.equal(ok.props.role, 'status');
  assert.deepEqual(mAll(mByClass(t, 'ot-newer')[0]).filter((n) => n.type === 'button').map(mText), []);
});

test('F-6: No at Windows’ confirm (declined) goes back to the start, with nothing shown', async () => {
  const v = newerScreen({ movedAside: false, reason: 'declined' });
  let t = v.render();
  mButton(mByClass(t, 'ot-insight-alts')[0], 'Start fresh').props.onClick();
  await tick(); t = v.render();
  assert.equal(mByClass(t, 'ot-newer-status').length, 0);
  assert.ok(mButton(mByClass(t, 'ot-insight-alts')[0], 'Start fresh'));
  assert.ok(mText(t).includes('Your data is from a newer Optimus'));
});

const REFUSED = {
  in_use: ['Your data is in use, so nothing was moved. Close other Optimus windows, then try again.', 'Start fresh'],
  not_newer: ['Your data no longer reads as newer, so nothing was moved.', 'Try again'],
  not_newer_data: ['There’s nothing to move now.', 'Try again'],
  unavailable: ['Optimus can’t find its data folder, so nothing was moved.', 'Try again']
};
for (const [reason, [line, primary]] of Object.entries(REFUSED)) {
  test('F-6: refused ' + reason + ': its line under the confirm text, with an alert mark, and Cancel · ' + primary, async () => {
    const v = newerScreen({ movedAside: false, reason });
    let t = v.render();
    mButton(mByClass(t, 'ot-insight-alts')[0], 'Start fresh').props.onClick();
    await tick(); t = v.render();
    const panel = mByClass(t, 'ot-newer')[0];
    assert.ok(mText(panel).includes('Start fresh?Your reports and settings are kept and moved aside, and Optimus starts fresh. Nothing is deleted.'));
    const fail = mByClass(t, 'ot-newer-status')[0];
    assert.equal(mText(fail), line);
    assert.equal(fail.props.role, 'alert');
    assert.ok(mHasClass(fail, 'is-fail'));
    assert.deepEqual(mAll(mByClass(panel, 'ot-login-actions')[0]).filter((n) => n.type === 'button').map(mText), ['Cancel', primary]);
    mButton(t, primary).props.onClick();
    await tick(); t = v.render();
    if (primary === 'Try again') { assert.equal(v.calls.retry, 1); assert.equal(v.calls.aside, 1); assert.equal(v.calls.cancel, 1); }
    else assert.equal(v.calls.aside, 2, 'Start fresh asks the shell again (and Windows asks again)');
  });
}

test('F-6: Cancel on a refusal goes back to the start and lets the page stop holding the screen', async () => {
  const v = newerScreen({ movedAside: false, reason: 'in_use' });
  let t = v.render();
  mButton(mByClass(t, 'ot-insight-alts')[0], 'Start fresh').props.onClick();
  await tick(); t = v.render();
  mButton(t, 'Cancel').props.onClick();
  t = v.render();
  assert.equal(v.calls.cancel, 1);
  assert.ok(mText(t).includes('Your data is from a newer Optimus'));
});

test('F-6: the page calls shell.setNewerDataAside and shell.retryBackend; the fixture can answer like the shell', async () => {
  const s = src('app-flow.js');
  assert.match(s, /backend\.call\('shell\.setNewerDataAside', \{\}\)/);
  assert.match(s, /onRetry: function \(\) \{ setNewerHold\(false\); backend\.call\('shell\.retryBackend', \{\}\)/);
  const { createFixtureAdapter } = require('../js/adapter-fixture.js');
  const fixture = JSON.parse(fs.readFileSync(new URL('../fixtures/m1-simulated-audit.json', import.meta.url), 'utf8'));
  const extras = JSON.parse(fs.readFileSync(new URL('../fixtures/m2-extras.json', import.meta.url), 'utf8'));
  const m = {}; const storage = { getItem: (k) => (k in m ? m[k] : null), setItem: (k, v) => { m[k] = String(v); } };
  const be = createFixtureAdapter({ fixture, extras, storage, timeScale: 0.01 });
  await be.call('fixture.setBackendState', { state: 'connecting', detail: 'needs_update', reason: { code: 'data_newer_than_app', fileVersion: 12, appVersion: 11 } });
  await be.call('fixture.setNewerAsideAnswer', { reason: 'in_use' });
  assert.deepEqual(await be.call('shell.setNewerDataAside', {}), { movedAside: false, reason: 'in_use' });
  assert.deepEqual(await be.call('shell.setNewerDataAside', {}), { movedAside: true });
  await assert.rejects(be.call('fixture.setNewerAsideAnswer', { reason: 'nope' }), (e) => e.code === -32602);
});

/* ---------- Demo fix: an anchored menu wider than its wrapper stays inside the card ---------- */
test('demo fix: a card’s Hide/No menu (wider than its button) is clamped to the card, not to the button’s wrapper', () => {
  const s = src('components.js');
  // Layout runs only in a browser (checked by the CDP demo at 320 px); this pins the rule so it isn't lost.
  assert.match(s, /var card = w > wr\.width && el\.closest && el\.closest\('\[data-card\], \.ot-insight'\), br = card \? card\.getBoundingClientRect\(\) : wr;/);
  assert.match(s, /pop\.style\.left = \(Math\.max\(br\.left, Math\.min\(tr\.left \+ tr\.width \/ 2 - w \/ 2, br\.right - w\)\) - wr\.left\) \+ 'px'/);
  // Same arithmetic as before when the menu fits its wrapper (br is the wrapper).
  const place = (wr, tr, w, card) => { const br = w > wr.width && card ? card : wr; return Math.max(br.left, Math.min(tr.left + tr.width / 2 - w / 2, br.right - w)) - wr.left; };
  const old = (wr, tr, w) => Math.max(0, Math.min(tr.left + tr.width / 2 - wr.left - w / 2, wr.width - w));
  const row = { left: 20, right: 300, width: 280 };
  assert.equal(place(row, { left: 200, width: 60 }, 120, null), old(row, { left: 200, width: 60 }, 120));
  // 320 px: Hide at x 173..253 in a 26..294 card; the 200 px menu ends at the card's right edge (294), not 373.
  const hide = { left: 173, right: 253, width: 80 }, card = { left: 26, right: 294, width: 268 };
  assert.equal(hide.left + place(hide, hide, 200, card) + 200, 294);
});

/* ---------- NIT-1 (round 2 part D): no grey "Keeps running on its own" beside the red "Starts on its own" ---------- */
test('NIT-1: a step with the red "Starts on its own" badge drops the grey "Keeps running on its own"; other steps keep it', () => {
  const steps = [
    clStep(1, { tier: 'danger', dangerReason: 'autostart', admin: true, tags: ['program', 'detached'], command: 'schtasks /create /tn Updater /tr "C:\\Tools\\updater.exe" /sc onlogon' }),
    clStep(2, { tier: 'allowed', admin: true, tags: ['program', 'detached'], command: 'schtasks /create /tn Once /tr C:\\Tools\\a.exe /sc once /st 23:00' }),
  ];
  const v = CL.checklistView(clPlan(steps), null, null);
  const m = mountMini('PlanChecklist', { title: v.title, reason: v.reason, steps: v.steps, state: v.state, idBase: 'nit1', onApprove: noop, onDecline: noop });
  const rows = mByClass(m, 'ot-plan-badges').map((row) => mByClass(row, 'ot-step-badge').map(mText));
  assert.equal(rows.length, 2);
  assert.ok(rows[0].includes('Starts on its own'), rows[0].join(' · '));
  assert.ok(!rows[0].includes('Keeps running on its own'), rows[0].join(' · '));
  assert.ok(rows[1].includes('Keeps running on its own'), rows[1].join(' · '));
});
