// node --test ui/tests/   — UI round 1 (design v111 "0.9.5 review fixes" and v112 card details): the new components
// (EvidenceChip and CiteChips, DeckLine, CardDetails, NewerDataScreen, AdminRequestNote, EarlierAnswer), the permission
// line's Permissions button, the chooser's Back only when reopened, and the pure helpers in connection-state.js
// (questionTitle, deckCounts, researchSummary, sourceTitle, newerData, the pill's waiting state).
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
const buttons = (tree) => nodes(tree).filter((n) => n.type === 'button').map((b) => text(b).trim());
const noop = () => {};

test('EvidenceChip: the plain name, cut at 32 characters with the full name as its tooltip, and a count', () => {
  const short = OT.EvidenceChip({ label: 'Windows Firewall settings', kind: 'scan', onClick: noop });
  assert.ok(has(short, 'ot-evchip'));
  assert.equal(text(short).trim(), 'Windows Firewall settings');
  assert.equal(short.props.title, undefined);
  const long = OT.EvidenceChip({ label: 'Windows Update history for the last thirty days', onClick: noop });
  assert.ok(text(long).trim().endsWith('…'));
  assert.ok(text(long).trim().length <= 33);
  assert.equal(long.props.title, 'Windows Update history for the last thirty days');
  const counted = OT.EvidenceChip({ label: 'System event log', count: 3, onClick: noop });
  assert.equal(text(counted).trim(), 'System event log · 3');
});

test('CiteChips: no ids, same source joins with a count, more than three shows two and "+N more"', () => {
  const seen = [];
  const t = OT.CiteChips({ cites: [{ id: 'ev-1', label: 'System event log' }, { id: 'ev-2', label: 'System event log' }, { id: 'ev-3', label: 'Ports' }], onCite: (id) => seen.push(id) });
  const chips = nodes(t).filter((n) => has(n, 'ot-evchip'));
  assert.deepEqual(chips.map((c) => text(c).trim()), ['System event log · 2', 'Ports']);
  assert.ok(!text(t).includes('ev-'));
  chips[0].props.onClick();
  assert.deepEqual(seen, ['ev-1']);
  const many = OT.CiteChips({ cites: ['A', 'B', 'C', 'D'].map((l, i) => ({ id: 'e' + i, label: l })), onCite: noop });
  assert.deepEqual(nodes(many).filter((n) => has(n, 'ot-evchip')).map((c) => text(c).trim()), ['A', 'B', '+2 more']);
});

test('DeckLine: "n of N shown", the new and later pills, and "Moved to later." with Undo', () => {
  const line = OT.DeckLine({ shown: 3, total: 18, newCount: 8, laterCount: 2, onShowNew: noop, onShowLater: noop });
  assert.ok(text(line).startsWith('3 of 18 shown'));
  assert.ok(text(line).includes('More appear as you finish these.'));
  assert.deepEqual(buttons(line), ['+8 new', '2 for later']);
  let undone = 0;
  const moved = OT.DeckLine({ shown: 3, total: 18, moved: { onUndo: () => undone++ } });
  assert.ok(text(moved).startsWith('Moved to later.'));
  nodes(moved).find((n) => n.type === 'button' && text(n).trim() === 'Undo').props.onClick();
  assert.equal(undone, 1);
  assert.ok(!text(OT.DeckLine({ shown: 2, total: 2 })).includes('More appear'));
});

test('CardDetails: ports, errors by count with their plain meaning, a device and one named only by its id', () => {
  const ports = OT.CardDetails({ details: { ports: { protocol: 'tcp', shown: [3389, 5040, 7680], total: 7 } } });
  assert.equal(text(ports), 'Listens on TCP 3389, 5040, 7680 and 4 more.');
  const errs = OT.CardDetails({ details: { errors: [{ meaning: 'app_in_use', count: 2 }, { meaning: 'download_failed', count: 5 }, { text: 'The parameter is incorrect.', count: 1 }] } });
  const rows = nodes(errs).filter((n) => n.type === 'li').map((n) => text(n));
  assert.equal(rows.length, 3);
  assert.ok(rows[0].startsWith(OT.ERROR_MEANINGS.download_failed) && rows[0].endsWith('5 times'));
  assert.ok(rows[2].startsWith('Windows says: The parameter is incorrect.'));
  const dev = OT.CardDetails({ details: { device: { name: 'Wintun network adapter', 'class': 'Network adapters', problem: 'driver_failed', nameFrom: 'friendly_name' } } });
  assert.ok(text(dev).startsWith('Wintun network adapter · Network adapters'));
  assert.ok(text(dev).includes(OT.DEVICE_PROBLEMS.driver_failed));
  const raw = OT.CardDetails({ details: { device: { name: 'ROOT\\NET\\0001', nameFrom: 'device_id' } } });
  assert.ok(text(raw).includes('“ROOT\\NET\\0001” device'));
  assert.ok(text(raw).includes('Windows gives it no friendly name; this is its type.'));
  assert.equal(OT.CardDetails({ details: {} }), null);
});

test('NewerDataScreen: the words, Get the newest version and Close', () => {
  let got = 0, closed = 0;
  const t = OT.NewerDataScreen({ onGetNewest: () => got++, onClose: () => closed++ });
  assert.ok(text(t).includes('Your data is from a newer Optimus'));
  // v114 (F-6): the quiet "Or: Start fresh" line follows the two buttons (round-2-c.test.mjs).
  assert.deepEqual(buttons(t), ['Close', 'Get the newest version', 'Start fresh']);
  nodes(t).filter((n) => n.type === 'button').slice(0, 2).forEach((b) => b.props.onClick());
  assert.deepEqual([got, closed], [1, 1]);
});

test('AdminRequestNote: one grey line per ended state, nothing for others', () => {
  assert.equal(text(OT.AdminRequestNote({ state: 'declined', ai: 'Codex' })), 'You declined the administrator check. Codex went on without it.');
  assert.ok(text(OT.AdminRequestNote({ state: 'expired' })).startsWith('The administrator check timed out'));
  assert.equal(text(OT.AdminRequestNote({ state: 'cancelled' })), 'The administrator check was cancelled. Nothing ran.');
  assert.equal(OT.AdminRequestNote({ state: 'waiting' }), null);
});

test('EarlierAnswer: one row with the question and its time; it opens the answer', () => {
  let opened = 0;
  const t = OT.EarlierAnswer({ question: 'Why is my PC slow?', time: '14:05', onOpen: () => opened++ });
  assert.ok(has(t, 'ot-earlier'));
  assert.equal(text(t), 'Why is my PC slow?14:05');
  t.props.onClick();
  assert.equal(opened, 1);
});

test('PermissionsSummary: the button reads Permissions and opens the permissions (item 10)', () => {
  let opened = 0;
  const t = OT.PermissionsSummary({ text: 'reads your specs', onChange: () => opened++ });
  const b = nodes(t).find((n) => n.type === 'button');
  assert.equal(text(b), 'Permissions');
  b.props.onClick();
  assert.equal(opened, 1);
});

test('helpers: questionTitle, deckCounts, newerData', () => {
  assert.equal(CS.questionTitle('Why is my PC slow?\nmore'), 'Why is my PC slow?');
  assert.equal(CS.questionTitle('   '), 'Answer');
  const long = CS.questionTitle('word '.repeat(30));
  assert.ok(long.endsWith('…') && long.length <= 60);
  assert.deepEqual(CS.deckCounts({ counts: { shown: 3, waiting: 6, newFromCheckup: 8, snoozed: 2, reviewed: 0, toReview: 11 } }, 0), { shown: 3, total: 11, later: 2 });
  assert.equal(CS.newerData({ code: 'data_newer_than_app', fileVersion: 12, appVersion: 11 }), true);
  assert.equal(!!CS.newerData(null), false);
});

test('helpers: the AI check-up summary is cut at a sentence end within 280 characters; source titles are cleaned', () => {
  const s = 'One sentence here. '.repeat(20).trim();
  const cut = CS.researchSummary(s);
  assert.ok(cut.length <= 280 && cut.endsWith('.'));
  assert.ok(!cut.includes('…'));
  assert.equal(CS.researchSummary('Short.'), 'Short.');
  const one = 'x'.repeat(300) + '. Next.';
  assert.equal(CS.researchSummary(one), 'x'.repeat(300) + '.');
  assert.equal(CS.sourceTitle('Fix error 0x80073d02 - Mark as New'), 'Fix error 0x80073d02');
  assert.equal(CS.sourceTitle('WINTUN ADAPTER NOT WORKING'), 'Wintun adapter not working');
  assert.equal(CS.sourceTitle('Store app update fails #123456'), 'Store app update fails');
});

test('pillPanelState: a plan the AI asked for waits → "waiting"; working wins', () => {
  const s = { kind: 'claude_code_mcp', entry: { kind: 'claude_code_mcp', status: 'connected' }, waiting: true };
  assert.equal(CS.pillPanelState(s, false).state, 'waiting');
  assert.equal(CS.pillPanelState(s, true).state, 'live');
  assert.equal(OT.pillStatus('waiting').detail, 'Waiting for you');
});
