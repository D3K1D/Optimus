// node --test ui/tests/   — m9 §20 first delivery, Design System v89–v94, on the components and the page's pure helpers:
// question cards (Yes · No), Resolved (green, the report tag, Bring back), needs scripts (gone), the
// failure-word table (one word per problem: pill, panel, failed answer, picker tile, ChatGPT line, flashes), the
// administrator-helper cases (adminFail) in the three places, and the first message's grey line and rescan line.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import fs from 'node:fs';
import vm from 'node:vm';
const require = createRequire(import.meta.url);
const FIX = require('../js/fix-plan.js');
const CS = require('../js/connection-state.js');

// A React stub: function components are called (hooks give their initial values), host elements stay as a tree.
function loadComponents() {
  const React = {
    createElement(type, props, ...children) {
      props = Object.assign({}, props, { children: children.length <= 1 ? children[0] : children });
      return typeof type === 'function' ? type(props) : { type, props };
    },
    useState: (v) => [typeof v === 'function' ? v() : v, () => {}], useRef: (v) => ({ current: v === undefined ? null : v }),
    useEffect() {}, useLayoutEffect() {}, useMemo: (f) => f(), useCallback: (f) => f, useId: () => 'id', Fragment: 'fragment'
  };
  const window = { React, OptTool: Object.assign({}, CS, { fixPlan: FIX }), matchMedia: () => ({ matches: false, addEventListener() {} }) };
  const ctx = vm.createContext({ window, document: { documentElement: {} }, navigator: {}, console, setTimeout, clearTimeout, requestAnimationFrame: () => 0, cancelAnimationFrame() {} });
  vm.runInContext(fs.readFileSync(new URL('../js/components.js', import.meta.url), 'utf8'), ctx);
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
const buttons = (t) => nodes(t).filter((n) => n.type === 'button').map((b) => text(b).trim());
const button = (t, label) => nodes(t).find((n) => n.type === 'button' && text(n).trim() === label) || null;
const noop = () => {};

/* ---------- v89 QuestionCards ---------- */
const QCARD = { category: 'privacy_telemetry', ai: 'Claude', text: 'Start shows suggested apps and tips. Would you like to hide them?', question: true,
  options: ['Ask about this', 'Intended', 'Ignore'], fixAvailable: 'yes', onFix: noop, onOption: noop, onLater: noop, onPermissions: noop };
test('question card: Yes · No (· the field) · Later; Intended left out; Yes is Fix for me, or the card’s own change', () => {
  let fixed = 0, opt = [];
  const t = OT.InsightCard(Object.assign({}, QCARD, { onFix: () => { fixed++; }, onOption: (o) => opt.push(o) }));
  assert.deepEqual(buttons(t).filter((b) => b && b !== 'Why am I seeing this?'), ['Yes', 'No', 'Later']);
  assert.equal(button(t, 'Fix for me'), null, 'Yes replaces Fix for me');
  button(t, 'Yes').props.onClick(); button(t, 'No').props.onClick();
  assert.equal(fixed, 1); assert.deepEqual(opt, ['Ignore'], 'No is Ignore');
  // The card's own change: Yes previews it (Preview change is not shown again).
  opt = [];
  const own = OT.InsightCard(Object.assign({}, QCARD, { options: ['Preview change', 'Ask about this', 'Ignore'], onOption: (o) => opt.push(o) }));
  assert.deepEqual(buttons(own).filter((b) => b && b !== 'Why am I seeing this?'), ['Yes', 'No', 'Later']);
  button(own, 'Yes').props.onClick();
  assert.deepEqual(opt, ['Preview change']);
  // Another fix running: Yes disabled with the busy line. Changes off: the Permissions line on press.
  const busy = OT.InsightCard(Object.assign({}, QCARD, { fixAvailable: 'busy' }));
  assert.equal(button(busy, 'Yes').props.disabled, true);
  assert.ok(text(busy).includes('Claude is working on another fix.'));
  // Nothing can do it: no Yes.
  const none = OT.InsightCard(Object.assign({}, QCARD, { fixAvailable: undefined }));
  assert.equal(button(none, 'Yes'), null);
  assert.ok(button(none, 'No'));
  // A card that doesn't ask keeps today's buttons.
  const plain = OT.InsightCard(Object.assign({}, QCARD, { question: false }));
  assert.ok(button(plain, 'Fix for me') && button(plain, 'Ignore') && button(plain, 'Intended') && !button(plain, 'Yes'));
});

/* ---------- v89/v90/v91 Resolved ---------- */
test('Resolved: the line, Close and the green Resolved; Ignore, Intended and No left out while offered; notFromScan; a threat keeps Close only', () => {
  let resolved = 0;
  const fix = { state: 'nothing', ai: 'Claude', note: 'It only shares with PCs on your own network.', onClose: noop, onResolve: () => { resolved++; } };
  const t = OT.InsightCard(Object.assign({}, QCARD, { fix }));
  assert.ok(text(t).includes('Claude thinks this doesn’t need fixing.'));
  assert.ok(text(t).includes('Resolved hides this card now and in future scans. It stays in the full report.'));
  const r = button(t, 'Resolved');
  assert.ok(has(r, 'ot-btn-resolved'), 'the green token class');
  assert.ok(button(t, 'Close'));
  for (const gone of ['No', 'Ignore', 'Intended']) assert.equal(button(t, gone), null, gone);
  r.props.onClick(); assert.equal(resolved, 1);
  const ai = OT.FixPanel(Object.assign({}, fix, { notFromScan: true }));
  assert.ok(text(ai).includes('Resolved removes this card.'));
  const threat = OT.FixPanel({ state: 'nothing', ai: 'Claude', onClose: noop });
  assert.ok(text(threat).includes('Optimus keeps this card open until a scan shows it’s fine.'));
  assert.equal(button(threat, 'Resolved'), null);
  const css = fs.readFileSync(new URL('../css/components.css', import.meta.url), 'utf8');
  assert.match(css, /\.ot-btn-resolved, \.ot-btn-resolved:hover \{ background: var\(--resolved\); color: var\(--on-resolved\); \}/);
  assert.match(css, /\.ot-rrow-decision\.is-resolved \{ color: var\(--resolved\); background: var\(--resolved-tint\); \}/);
  const tokens = fs.readFileSync(new URL('../css/tokens.css', import.meta.url), 'utf8');
  for (const k of ['--resolved:', '--on-resolved:', '--resolved-tint:']) assert.equal(tokens.split(k).length, 3, k + ' in both themes');
});
test('the full report: a decided row keeps its place, muted, with its tag and Bring back', () => {
  const back = [];
  const rows = [{ id: 'ev-1', cat: 'privacy_telemetry', title: 'Delivery Optimization shares updates', value: 'Local network only', src: 'reg', time: '12:02', decision: { kind: 'resolved', by: 'Claude' } },
    { id: 'ev-2', cat: 'privacy_telemetry', title: 'Optional diagnostics', value: 'On', src: 'reg', time: '12:02', decision: { kind: 'intended' } },
    { id: 'ev-3', cat: 'privacy_telemetry', title: 'Tips', value: 'On', src: 'reg', time: '12:02', decision: { kind: 'ignored' } },
    { id: 'ev-4', cat: 'privacy_telemetry', title: 'Open', value: 'x', src: 'reg', time: '12:02' }];
  const t = OT.ReportSheet({ rows, onBringBack: (id) => back.push(id), onClose: noop });
  const tags = nodes(t).filter((n) => has(n, 'ot-rrow-decision'));
  assert.deepEqual(tags.map(text), ['Resolved by Claude', 'Intended', 'Ignored']);
  assert.ok(has(tags[0], 'is-resolved'));
  assert.equal(nodes(t).filter((n) => has(n, 'is-decided')).length, 3);
  nodes(t).filter((n) => n.type === 'button' && text(n).trim() === 'Bring back').forEach((b) => b.props.onClick());
  assert.deepEqual(back, ['ev-1', 'ev-2', 'ev-3']);
});

/* ---------- v90 needs scripts ---------- */
// m9 §21 phase 4 (U1): needs scripts and scriptsOff are gone (scripts are part of change); an old state shows no panel.
test('needs scripts is gone: no panel of its own, no scriptsOff sentence or Permissions for it', () => {
  assert.equal(FIX.fixPanelState({ state: 'needs_scripts' }), null);
  const blocked = OT.FixPanel({ state: 'blocked', cause: 'scriptsOff', ai: 'Claude', onPermissions: noop, onRetry: noop });
  assert.ok(!text(blocked).includes('script'));
  assert.ok(text(blocked).includes('Optimus can’t run it.'));
  assert.ok(!button(blocked, 'Permissions') && button(blocked, 'Fix for me'));
});

/* ---------- v93 adminFail: the host's case in the three places ---------- */
const SENT = {
  helperMissing: 'Optimus can’t use administrator rights on this PC. Reinstalling Optimus may fix it.',
  windowsBlocked: 'Windows didn’t allow administrator rights here.',
  promptDeclined: 'You said no at Windows’ prompt.',
  cancelled: 'You cancelled it in Optimus’s administrator window.',
  otherAccount: 'A different Windows account answered the prompt, so Optimus stopped.',
  noStart: 'Windows took too long to start it.',
  tooLong: 'It took too long and was stopped.',
  busy: 'Another administrator task is still running. Try again in a moment.',
  internal: 'Something went wrong inside Optimus before it started.',
  managed: 'Your organisation’s settings don’t allow this.',
  // Design v113 item 5: untrusted_folder's own words (its case stays helperMissing for grouping; not a fault, so no report).
  untrustedFolder: 'Optimus can’t use administrator rights from this copy, because its helper is in a folder other programs can change. Install Optimus with its installer.' };
const CHECK_SENT = { cancelled: 'You cancelled the checks in Optimus’s administrator window.', noStart: 'Windows took too long to start the checks.', tooLong: 'The checks took too long and were stopped.' };
test('adminFail: every case in the card, beside the chat (once) and the checks, with the right ending; Report a problem only for helperMissing and internal', () => {
  assert.equal(JSON.stringify(OT.ADMIN_FAIL_KEYS.slice().sort()), JSON.stringify(Object.keys(SENT).sort()), 'the ten cases and untrustedFolder');
  for (const [key, s] of Object.entries(SENT)) {
    const report = key === 'helperMissing' || key === 'internal';
    // The card's fix panel.
    const card = OT.FixPanel({ state: 'blocked', adminFail: key, ai: 'Claude', onReport: noop, onRetry: noop });   // the page passes no Permissions with a case
    assert.ok(text(card).includes(s + ' Nothing was changed.'), key);
    assert.ok(!text(card).includes('plan can’t be done'), key);
    assert.equal(!!button(card, 'Report a problem'), report, key + ' report');
    assert.ok(button(card, 'Fix for me'), key);
    assert.equal(button(card, 'Permissions'), null, key);
    // What the host sends: the code and its case (untrusted_folder is the helperMissing case with its own words).
    const sent = key === 'untrustedFolder' ? { code: 'untrusted_folder', adminCase: 'helperMissing' } : { code: 'x', adminCase: key };
    // Beside the chat: the can't-run banner says it once; the steps keep their lock and no note.
    const v = FIX.planView({ kind: 'fix', status: 'failed', steps: [{ n: 1, label: 'A' }, { n: 2, label: 'B' }] },
      { state: 'failed', error: sent, steps: [{ n: 1, state: 'skipped' }, { n: 2, state: 'skipped' }] }, null, {});
    assert.equal(v.state, 'cantrun', key); assert.equal(v.adminFail, key);
    assert.ok(v.steps.every((x) => x.state === 'blocked' && !x.note), key);
    const plan = OT.ApprovalCard({ title: 'Fix', steps: v.steps, state: 'cantrun', blockedWhy: OT.adminFail(key, 'plain') });
    assert.equal(text(plan).split(s).length, 2, key + ' once');
    assert.ok(text(plan).includes('This fix can’t run. Nothing was changed. ' + s), key);
    // The checks request.
    const q = Object.assign({ state: 'failed', checks: [{ label: 'Disk health', state: 'failed' }] }, sent);
    const cv = FIX.checksView(q, 0);
    assert.equal(cv.state + '/' + cv.cause, 'failed/' + key);
    const ck = OT.AdminChecks({ state: cv.state, cause: cv.cause, ai: 'Claude', checks: cv.checks, onReport: noop });
    assert.ok(text(ck).includes((CHECK_SENT[key] || s) + ' Claude goes on without them.'), key);
    assert.equal(!!button(ck, 'Report a problem'), report, key + ' checks report');
  }
  // A code without a case keeps its path's own words; an unknown case is not one.
  assert.equal(FIX.adminCaseOf({ adminCase: 'somethingNew' }), null);
  assert.equal(FIX.adminCaseOf({ code: 'broker_missing' }), null, 'the page never maps codes: the host sends the case');
  assert.equal(OT.failWord('adminCancelled'), 'Cancelled · nothing changed');
});

/* ---------- v91 the failure-word table ---------- */
const STATES = { offline: 'Can’t reach it', busy: 'Busy right now', notsaved: 'Not saved', unknown: 'Not working', notfinished: 'Sign-in didn’t finish',
  signin: 'Not signed in', badkey: 'Key rejected', nocredit: 'No credit', noteligible: 'Not available', limit: 'Limit reached', signedout: 'Signed out',
  nokey: 'Needs a key', setup: 'Not set up', cantrun: 'Can’t run', pairing: 'Wants to pair', manual: 'Not connected yet', rejected: 'Couldn’t connect', closed: 'Window closed' };
// [entry kind, status, detail] → pill state (connection-state.js pillPanelState).
const ROWS = [['anthropic_api', 'error', 'network', 'offline'], ['anthropic_api', 'error', 'unavailable', 'busy'], ['anthropic_api', 'error', 'storage', 'notsaved'],
  ['anthropic_api', 'error', 'something_new', 'unknown'], ['chatgpt_plan', 'error', 'callback_timeout', 'notfinished'], ['chatgpt_plan', 'not_configured', null, 'signin'],
  ['anthropic_api', 'error', 'auth', 'badkey'], ['anthropic_api', 'error', 'quota', 'nocredit'], ['anthropic_api', 'error', 'not_eligible', 'noteligible'],
  ['chatgpt_plan', 'error', 'quota', 'limit'], ['chatgpt_plan', 'error', 'auth', 'signedout'], ['anthropic_api', 'not_configured', null, 'nokey'],
  ['claude_code_mcp', 'waiting', 'never_seen', 'setup'], ['claude_code_mcp', 'error', 'unavailable', 'cantrun'], ['claude_code_mcp', 'pending', null, 'pairing'],
  ['claude_code_mcp', 'waiting', 'idle', 'manual'], ['claude_code_mcp', 'error', 'bridge_rejected', 'rejected'], ['claude_code_mcp', 'client_closed', null, 'closed'],
  ['chatgpt_plan', 'error', 'network', 'offline'], ['chatgpt_plan', 'error', 'unavailable', 'busy'], ['chatgpt_plan', 'error', 'storage', 'notsaved'], ['chatgpt_plan', 'error', 'something_new', 'unknown']];
test('one word per problem: pill, panel, failed answer, picker tile, ChatGPT line and every flash say the same', () => {
  for (const [kind, status, detail, state] of ROWS) {
    const s = { kind, entry: { kind, status, detail, code: '1234' } };
    const ps = CS.pillPanelState(s, false), word = STATES[state];
    assert.equal(ps.state, state, kind + ' ' + status + ' ' + detail);
    assert.equal(OT.pillStatus(ps.state).detail, word, 'pill ' + state);
    const panel = OT.AIPillPanel({ state: ps.state, kind: ps.kind, provider: 'Claude' });
    assert.ok(text(panel).includes(word), 'panel ' + state);
    const fa = OT.FailedAnswer({ state: ps.state, kind: ps.kind, ai: 'Claude', onAction: noop });
    assert.ok(text(fa).startsWith(word), 'failed answer ' + state);
    assert.ok(!/Activity|Connect an AI/.test(text(fa)), 'never Activity or Connect an AI');
    assert.equal(OT.failWord(state), word, 'flash ' + state);
    assert.equal(CS.connectionState(s).word, word, 'the state word the page flashes (asking while it can’t be used) ' + state);
    const tile = CS.tileStatus(kind === 'chatgpt_plan' ? 'chatgpt' : kind === 'anthropic_api' ? 'api-key' : 'claude', undefined, CS.connectionState(s));
    if (tile && status === 'error') assert.equal(tile, word, 'tile ' + state);
  }
  // The ChatGPT line for a state Optimus doesn't recognise.
  assert.equal(CS.chatgptState(CS.connectionState({ kind: 'chatgpt_plan', entry: { kind: 'chatgpt_plan', status: 'error', detail: 'something_new' } })), 'unknown');
  // Failed answers that aren't a connection state.
  assert.ok(text(OT.FailedAnswer({ reason: 'noAnswer', ai: 'ChatGPT' })).includes('ChatGPT didn’t answer. Ask again.'));
  assert.ok(text(OT.FailedAnswer({ reason: 'toolBlocked', ai: 'Claude' })).includes('Stopped: Claude tried something it isn’t allowed to do.'));
  // The key dialog and the other flashes.
  const flashes = { auth: 'Key rejected', quota: 'No credit', network: 'Can’t reach it', offline: 'Can’t reach it', backend_unavailable: 'Can’t reach it', unavailable: 'Busy right now',
    not_eligible: 'Not available', storage: 'Not saved', keyDialogOpen: 'Already open', failed: 'Not working', saveFailed: 'Couldn’t save', disconnectFailed: 'Couldn’t disconnect',
    connectFailed: 'Couldn’t connect', added: 'Added', addFailed: 'Couldn’t add', pairDenied: 'Denied', pairFailed: 'Didn’t go through', pairExpired: 'Code expired',
    pairChanged: 'Already answered', startFailed: 'Couldn’t start', wait: 'One moment', stopFailed: 'Couldn’t stop', stopUnsupported: 'Can’t stop this one' };
  for (const [k, w] of Object.entries(flashes)) assert.equal(OT.failWord(k), w, k);
  // Activity title endings.
  assert.deepEqual([OT.TASK_END.stopped, OT.TASK_END.expired, OT.TASK_END.exhausted, OT.TASK_END.failed], ['Stopped', 'Ended', 'Step limit reached', 'Failed']);
  // The grey hint under a ChatGPT or key choice is the panel's hint for that state.
  const hint = (kind, d) => CS.connectionState({ kind, entry: { kind, status: 'error', detail: d } }).hint;
  assert.equal(hint('anthropic_api', 'auth'), 'The key was turned down. Check it and add it again.');
  assert.equal(hint('anthropic_api', 'network'), 'Check your internet connection.');
  assert.equal(hint('anthropic_api', 'unavailable'), 'Try again in a minute.');
  assert.equal(hint('chatgpt_plan', 'callback_timeout'), 'The browser didn’t come back to Optimus. Try again, or pick another AI.');
});
test('retired words: none of them is left in the page’s code', () => {
  const dir = new URL('../js/', import.meta.url);
  // v95: bench.js too, and no exception for the picker's warn list (Offline is retired there as well).
  const files = fs.readdirSync(dir).filter((f) => f.endsWith('.js') && !/^adapter-fixture/.test(f));
  assert.ok(files.includes('bench.js'));
  const retired = ["'Offline'", "'Waiting'", "'Not connected'", "'Not added'", "'Not stopped'", "'No answer'", "'Setup issue'", "'Budget used'", "'Key not accepted'",
    "'No credit left'", "'Busy · try again'", "'Key not saved'", "'Busy'", "'Closed'", 'the AI tried a blocked tool', 'the app save', 'back to the app', 'Sign in to ChatGPT again.',
    'The key wasn’t accepted.', 'firstLookWith', "'Copy failed'", 'Reading the app guide', 'Read the app guide'];
  // v95: flashes that are now failWord keys ("Not available" and "Not saved" stay only as connection-state words).
  // v96: Refreshed only through failWord('refreshed') as well.
  const flashes = /(?:flash|setDone)\('(?:Not available|Not saved|Updated|Expired|Copy failed|Not stopped|Refreshed)'\)/;
  for (const f of files) {
    const src = fs.readFileSync(new URL(f, dir), 'utf8')
      // The benchmark's own reason a part wasn't measured (contract m6 §6 busy) is not the retired connection word.
      .replace("busy: 'Busy', thermal_stop:", 'thermal_stop:');
    for (const w of retired) assert.ok(!src.includes(w), f + ': ' + w);
    assert.doesNotMatch(src, flashes, f);
  }
});
test('v95: the last flashes, the guide step titles, Offline off the picker list', () => {
  const words = { stopFailed: 'Couldn’t stop', saveFailed: 'Couldn’t save', unavailableNow: 'Can’t do that now', saved: 'Saved', pairChanged: 'Already answered',
    pairExpired: 'Code expired', planExpired: 'Out of date', copyFailed: 'Couldn’t copy', busyOther: 'Another task is running' };
  for (const [k, w] of Object.entries(words)) assert.equal(OT.failWord(k), w, k);
  assert.equal(OT.failWord('noteligible'), 'Not available', 'Not available stays the connection state word');
  assert.equal(FIX.activityWords('get_app_guide', false).title, 'Reading Optimus’s guide…');
  assert.equal(FIX.activityWords('get_app_guide', true).title, 'Read Optimus’s guide');
  const status = (w) => nodes(OT.ProviderOption({ value: 'claude', title: 'Claude', glyph: 'C', status: w })).find((n) => has(n, 'ot-provider-status'));
  assert.ok(!has(status('Offline'), 'is-warn'), 'Offline is not a warn word');
  // The benchmark's words come from the same table (bench.js with the components loaded).
  const win = { OptTool: OT };
  const ctx = vm.createContext({ window: win, module: undefined, console });
  vm.runInContext(fs.readFileSync(new URL('../js/bench.js', import.meta.url), 'utf8').replace('if (!root || !root.React', 'root.__h = helpers; if (!root || !root.React'), ctx);
  assert.equal(win.__h.startErrorWord({ code: -32013, data: { reason: 'action_active' } }), 'Another task is running');
  const app = fs.readFileSync(new URL('../js/app-flow.js', import.meta.url), 'utf8'), bench = fs.readFileSync(new URL('../js/bench.js', import.meta.url), 'utf8');
  assert.match(bench, /opts\.flash\(failWord\('stopFailed'/, 'benchmark Stop failed: Couldn’t stop');
  // 'saved' stays in the table, but no flash in app-flow uses it now: the one call site (the follow-ups refetch) flashes Refreshed.
  assert.equal(OT.failWord('saved'), 'Saved');
  for (const k of ['stopFailed', 'saveFailed', 'unavailableNow', 'planExpired', 'copyFailed']) assert.ok(app.includes("OT.failWord('" + k + "')"), k);
});

test('v96: a follow-ups conflict flashes Refreshed (Out of date stays for plans); Bring back sits at the start', () => {
  assert.equal(OT.failWord('refreshed'), 'Refreshed');
  assert.equal(OT.failWord('planExpired'), 'Out of date');
  const app = fs.readFileSync(new URL('../js/app-flow.js', import.meta.url), 'utf8');
  // The -32002 conflict (a newer version replaced what the user chose) adopts err.data.current and flashes Refreshed, never Saved.
  const conflict = app.split('\n').find((l) => l.includes('err.code === -32002 && err.data && err.data.current) { setFu(err.data.current, since);'));
  assert.ok(conflict, 'the follow-ups conflict line');
  assert.ok(conflict.includes("flash(OT.failWord('refreshed'))") && !conflict.includes("failWord('saved')"), conflict);
  // The -32013 / -32001 refetch (the deck is re-read; nothing was saved) also flashes Refreshed, never Saved.
  const refetch = app.split('\n').find((l) => l.includes("backend.call('followup.get', { reportId: f.reportId }).then(function (cur) { setFu(cur, since2);"));
  assert.ok(refetch, 'the follow-ups refetch line');
  assert.ok(refetch.includes("flash(OT.failWord('refreshed'))") && !refetch.includes("failWord('saved')"), refetch);
  assert.match(app, /if \(r\.status === 'stale' \|\| r\.status === 'expired'\)[\s\S]{0,600}flash\(OT\.failWord\('planExpired'\)\)/, 'stale and expired plans: Out of date');
  const css = fs.readFileSync(new URL('../css/components.css', import.meta.url), 'utf8');
  assert.match(css, /\.ot-rrow-back \{ align-self: flex-start; \}/);
  assert.doesNotMatch(css, /\.ot-rrow-back \{[^}]*justify-self/);
});

/* ---------- v94 the first message ---------- */
test('first message: the grey line under the question; the rescan line; the line under the box has its backing', () => {
  const act = OT.AgentActivity({ finished: true, agent: 'Claude', goal: 'Why is my PC slow?', withFirstLook: true, answer: 'x', steps: [] });
  assert.equal(text(nodes(act).find((n) => has(n, 'ot-answer-sub'))), 'With Claude’s first look at your PC');
  const panel = OT.AnswerPanel({ item: { id: 'a', q: 'Why is my PC slow?', text: 'x', firstLook: true, cites: [] }, ai: 'Claude' });
  assert.equal(text(nodes(panel).find((n) => has(n, 'ot-answer-sub'))), 'With Claude’s first look at your PC');
  assert.equal(nodes(OT.AnswerPanel({ item: { id: 'a', q: 'Why?', text: 'x', cites: [] } })).filter((n) => has(n, 'ot-answer-sub')).length, 0);
  const line = (p) => text(nodes(OT.PromptBox(p)).find((n) => has(n, 'ot-promptbox-saved')));
  assert.equal(line({ waiting: true, rescan: true, ai: 'Claude' }), 'Claude answers after the scan.');
  const css = fs.readFileSync(new URL('../css/components.css', import.meta.url), 'utf8');
  assert.match(css, /\.ot-promptbox-saved \{[^}]*border-radius: 999px;[^}]*background: color-mix\(in srgb, var\(--ground\) 88%, transparent\); \}/);
  assert.match(css, /\.ot-answer-sub \{ margin: -4px 0 4px; \}/);
});
test('diff pass vs v94: a question card’s Later sits on the Yes · No row (no quieter row); Resolved leaves no empty quieter row', () => {
  const t = OT.InsightCard(QCARD);
  const row = nodes(t).find((n) => has(n, 'ot-insight-actions'));
  assert.deepEqual(buttons(row), ['Yes', 'No', 'Later']);
  assert.equal(nodes(t).filter((n) => has(n, 'ot-insight-quiet')).length, 0);
  const res = OT.InsightCard({ category: 'performance', ai: 'Claude', text: 'x', options: ['Ask about this', 'Ignore', 'Intended'],
    fix: { state: 'nothing', ai: 'Claude', onClose: noop, onResolve: noop } });
  assert.equal(nodes(res).filter((n) => has(n, 'ot-insight-quiet')).length, 0);
  // Design v113 (6.1) retired the quieter row: a plain report card is Got it · Hide · Later on its one row.
  const plain = OT.InsightCard({ category: 'performance', ai: 'Claude', text: 'x', options: ['Ask about this', 'Ignore'], plainReport: true, onLater: noop });
  assert.equal(nodes(plain).filter((n) => has(n, 'ot-insight-quiet')).length, 0);
  assert.deepEqual(buttons(nodes(plain).find((n) => has(n, 'ot-insight-actions'))), ['Got it', 'Hide', 'Later']);
});
