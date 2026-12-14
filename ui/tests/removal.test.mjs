// node --test ui/tests/   — m9 §20.7, §20.11 (Design System Version 107: RecycleBinChange, UninstallChange, WhatsInside,
// RemovalWords): js/removal.js. The pure helpers (the host's plans, operations and storage.tree answers → the design's
// props; the date, count, size and place forms in the Windows language) and the ported components rendered whole through
// mini-react.mjs: every state, the left-out reasons, the uninstall rows and error sentences, the tree's size forms, Link and
// Cloud rows that never open, "N more", the put-back payload, and the layout rules a test can read.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import fs from 'node:fs';
import vm from 'node:vm';
import { createMiniReact, all, text, byClass, button, click, hasClass } from './mini-react.mjs';
const require = createRequire(import.meta.url);
const RM = require('../js/removal.js');
const src = (f) => fs.readFileSync(new URL('../js/' + f, import.meta.url), 'utf8');
const tick = (ms = 0) => new Promise((r) => setTimeout(r, ms));

// The components on the real components.js (Icon, Button, NeuCard, SeverityBadge, Logo, Expand), rendered whole.
function load() {
  const R = createMiniReact();
  const window = { React: R.React, OptTool: {}, matchMedia: () => ({ matches: true, addEventListener() {}, removeEventListener() {} }), addEventListener() {}, removeEventListener() {} };
  const document = { documentElement: { dataset: {}, style: {} }, querySelector: () => null, querySelectorAll: () => [], getElementById: () => null, addEventListener() {}, removeEventListener() {} };
  const ctx = vm.createContext({ window, document, navigator: { language: 'en-US' }, console, setTimeout, clearTimeout, requestAnimationFrame: () => 0, cancelAnimationFrame() {} });
  window.window = window;
  for (const f of ['components.js', 'removal.js']) vm.runInContext(src(f), ctx, { filename: f });
  const OT = window.OptTool;
  return { R, OT, render: (type, props) => R.render(() => R.React.createElement(OT[type], props)) };
}
const say = (t) => text(t).replace(/\s+/g, ' ');

/* ------------------------------------------------------------------ forms */

test('dates: day, short month, year in the Windows language (RemovalWords "d MMM yyyy")', () => {
  const iso = '2024-03-14T10:00:00.0000000Z';
  assert.equal(RM.fmtDate(iso, 'en-US'), '14 Mar 2024');
  assert.equal(RM.fmtDate(iso, 'en-GB'), '14 Mar 2024');
  assert.equal(RM.fmtDate(iso, 'de-DE'), '14 März 2024');
  assert.equal(RM.fmtDate(iso, 'fr-FR'), '14 mars 2024');
  assert.equal(RM.fmtDate(iso, 'nl-NL'), '14 mrt 2024');
  assert.equal(RM.fmtDate(null, 'en-US'), null);
  assert.equal(RM.fmtDate('not a date', 'en-US'), null);
  assert.equal(RM.fmtDate(iso, 'xx-not-a-tag!'), '14 Mar 2024', 'an unknown tag falls back');
});

test('counts: the language\'s thousands separator; one and many', () => {
  assert.equal(RM.fmtCount(3120, 'en-US'), '3,120');
  assert.equal(RM.fmtCount(3120, 'de-DE'), '3.120');
  assert.equal(RM.fmtCount(3120, 'fr-FR'), '3\u202f120');
  assert.equal(RM.plural(1, 'file', 'files', 'en-US'), '1 file');
  assert.equal(RM.plural(1204, 'file', 'files', 'de-DE'), '1.204 files');
  assert.equal(RM.plural(0, 'item', 'items', 'en-US'), '0 items');
});

test('sizes: 1024 steps, one decimal for GB and MB, none below, no grouping, the language\'s decimal mark', () => {
  assert.equal(RM.fmtBytes(10307921510, 'en-US'), '9.6 GB');
  assert.equal(RM.fmtBytes(10307921510, 'de-DE'), '9,6 GB');
  assert.equal(RM.fmtBytes(1288490188, 'en-US'), '1.2 GB');
  assert.equal(RM.fmtBytes(901775360, 'en-US'), '860 MB');
  assert.equal(RM.fmtBytes(2202010, 'en-US'), '2.1 MB');
  assert.equal(RM.fmtBytes(2202010, 'fr-FR'), '2,1 MB');
  assert.equal(RM.fmtBytes(1536, 'en-US'), '2 KB');
  assert.equal(RM.fmtBytes(500, 'en-US'), '500 bytes');
  assert.equal(RM.fmtBytes(0, 'en-US'), '0 bytes');
  assert.equal(RM.fmtBytes(5000 * 1073741824, 'en-US'), '5000 GB', 'never grouped');
  assert.equal(RM.fmtBytes(null), null);
});

test('the Windows language: the backend\'s when it names one, else the page\'s', () => {
  assert.equal(RM.localeOf({ windowsLocale: () => 'de-DE' }), 'de-DE');
  assert.equal(RM.localeOf({ windowsLocale: () => null }), (globalThis.navigator && globalThis.navigator.language) || undefined);
  assert.equal(RM.localeOf({}), (globalThis.navigator && globalThis.navigator.language) || undefined);
});

/* ------------------------------------------------------------------ files.recycle → RecycleApproval */

const ITEMS = [
  { n: 1, name: 'Old phone backup 2023', kind: 'folder', place: 'Downloads', size: 10307921510, files: 1204, changed: '2024-03-14T10:00:00Z', used: '2024-04-02T12:00:00Z' },
  { n: 2, name: 'setup-installer.exe', kind: 'file', place: 'Downloads', size: 1288490188, files: null, changed: '2025-01-03T10:00:00Z', used: null },
  { n: 3, name: 'Old backups', kind: 'folder', place: 'Documents › Projects › … › Phone', size: 3435973837, files: 3120, changed: '2023-11-05T10:00:00Z', used: null }
];
const plan = (o = {}) => Object.assign({ planId: 'plan-1', actionId: 'files.recycle', kind: 'provider', status: 'awaiting_user',
  itemList: { kind: 'recycle', items: ITEMS, leftOut: [{ name: 'Camera roll', reason: 'cloud' }, { name: 'Temp', reason: 'protected' }], totalBytes: 15032385535 } }, o);
const op = (state, states, o = {}) => Object.assign({ operationId: 'op-1', planId: 'plan-1', state,
  itemList: { kind: 'recycle', items: states.map((s, i) => ({ n: i + 1, name: ITEMS[i].name, state: s })), leftOut: [], done: states.filter((s) => s !== 'pending').length, of: states.length } }, o);

test('recycleView: awaiting with every item\'s place, size and dates; the total; the left-out list', () => {
  const v = RM.recycleView(plan(), null, { locale: 'en-US' });
  assert.equal(v.state, 'awaiting');
  assert.equal(v.kind, 'recycle');
  assert.equal(v.total, '14 GB');
  assert.deepEqual(v.items[0], { n: 1, name: 'Old phone backup 2023', kind: 'folder', where: 'Downloads', size: '9.6 GB', files: 1204, changed: '14 Mar 2024', used: '2 Apr 2024', state: null });
  assert.deepEqual([v.items[1].files, v.items[1].used, v.items[2].where], [null, null, 'Documents › Projects › … › Phone']);
  assert.deepEqual(v.leftOut, [{ name: 'Camera roll', reason: 'cloud' }, { name: 'Temp', reason: 'protected' }]);
  // Only the four reasons the design words are listed (a put back's refusals show on the original's items).
  assert.deepEqual(RM.recycleView(plan({ itemList: Object.assign({}, plan().itemList, { leftOut: [{ n: 1, name: 'x', reason: 'nameTaken' }, { name: 'y', reason: 'noRecycleBin' }] }) }), null).leftOut,
    [{ name: 'y', reason: 'noRecycleBin' }]);
});

test('recycleView: moving marks the item in flight and counts "n of k"; the end follows the operation', () => {
  let v = RM.recycleView(plan(), op('attempted', ['moved', 'pending', 'pending']));
  assert.deepEqual([v.state, v.progress, v.items.map((i) => i.state)], ['moving', 1, ['moved', 'moving', 'pending']]);
  v = RM.recycleView(plan(), op('verified', ['moved', 'moved', 'moved']));
  assert.equal(v.state, 'done');
  v = RM.recycleView(plan(), op('partial', ['moved', 'inuse', 'moved']));
  assert.deepEqual([v.state, v.items[1].state], ['partial', 'inuse']);
  v = RM.recycleView(plan(), op('failed', ['inuse', 'gone', 'failed']));
  assert.equal(v.state, 'none');
  // Windows deleted one for good: stopped; the ones after it never ran.
  v = RM.recycleView(plan(), op('indeterminate', ['moved', 'deleted', 'notRun'], { error: { code: 'deleted_permanently' } }));
  assert.deepEqual([v.state, v.items.map((i) => i.state)], ['stopped', ['moved', 'deleted', 'notRun']]);
});

test('recycleView: a run-time left-out item says why (by name); a put back running marks the original\'s items', () => {
  const o = op('partial', ['moved', 'leftOut', 'moved']);
  o.itemList.leftOut = [{ name: 'Camera roll', reason: 'cloud' }, { name: 'setup-installer.exe', reason: 'noRecycleBin' }];
  let v = RM.recycleView(plan(), o);
  assert.deepEqual([v.items[1].state, v.items[1].reason], ['leftOut', 'noRecycleBin']);
  v = RM.recycleView(plan(), op('verified', ['moved', 'moved', 'moved']), { putting: [2] });
  assert.deepEqual(v.items.map((i) => i.state), ['moved', 'putting', 'moved']);
  // puttingFor: put backs of this operation with an operation still running.
  const pb = (n, opState) => ({ plan: { actionId: 'files.recycle', kind: 'provider', undoOf: 'op-1', itemList: { kind: 'putBack', items: [{ n }] } }, op: opState ? { state: opState } : null });
  assert.deepEqual(RM.puttingFor([pb(2, 'attempted'), pb(3, null), pb(1, 'verified'), { plan: { actionId: 'files.recycle', itemList: { kind: 'putBack', items: [{ n: 1 }] }, undoOf: 'op-9' }, op: { state: 'attempted' } }], 'op-1'), [2]);
});

test('the put-back payload: one item, or all (no items)', () => {
  assert.deepEqual(RM.putBackParams('k-1', 'op-1', 2), { idempotencyKey: 'k-1', operationId: 'op-1', items: [2] });
  assert.deepEqual(RM.putBackParams('k-1', 'op-1', null), { idempotencyKey: 'k-1', operationId: 'op-1' });
});

test('RecycleApproval: awaiting words, the item rows, the left-out reasons, Approve and Not now in a card', () => {
  const { render } = load();
  const t = render('RecycleApproval', Object.assign({ inCard: true, from: 'Claude', reason: 'These are old.', locale: 'en-US', onApprove() {}, onDecline() {}, onShow() {} }, RM.recycleView(plan(), null, { locale: 'en-US' })));
  const s = say(t);
  for (const w of ['Approve?', 'Move 3 items to the Recycle Bin?', 'From Claude: These are old.', 'Moves to the Recycle Bin', '3 items · 14 GB',
    'Old phone backup 2023', 'Downloads', '9.6 GB · 1,204 files · Changed 14 Mar 2024 · Last used 2 Apr 2024', '1.2 GB · Changed 3 Jan 2025',
    'Documents › Projects › … › Phone', 'Camera roll · Left out: kept in OneDrive or another cloud folder', 'Temp · Left out: protected place',
    'You can put them back from the Recycle Bin.']) assert.ok(s.includes(w), w + ' in ' + s);
  assert.ok(button(t, 'Approve…') && button(t, 'Not now'));
  assert.equal(byClass(t, 'ot-recycle-item').length, 3);
  assert.ok(hasClass(byClass(t, 'ot-approval')[0], 'is-incard') && hasClass(byClass(t, 'ot-approval')[0], 'is-awaiting'));
  assert.equal(all(t).filter((n) => n.type === 'button' && text(n).includes('Show in File Explorer')).length, 3);
  // Waiting for Windows' approval: the line and both buttons off.
  const w = render('RecycleApproval', Object.assign({ waiting: true }, RM.recycleView(plan(), null)));
  assert.ok(say(w).includes('Approve in the Windows window that opened.'));
  assert.ok(button(w, 'Waiting…').props.disabled && button(w, 'Decline').props.disabled);
});

for (const [reason, words] of [['protected', 'protected place'], ['cloud', 'kept in OneDrive or another cloud folder'], ['noRecycleBin', 'this drive has no Recycle Bin'], ['unsafe', 'Optimus can’t move it safely']]) {
  test('left out (' + reason + '): "' + words + '" under the items and on a run-time item', () => {
    const { render } = load();
    const o = op('partial', ['moved', 'leftOut', 'moved']);
    o.itemList.leftOut = [{ name: 'setup-installer.exe', reason }];
    const t = render('RecycleApproval', Object.assign({}, RM.recycleView(plan({ itemList: Object.assign({}, plan().itemList, { leftOut: [{ name: 'Elsewhere', reason }] }) }), o)));
    assert.ok(say(t).includes('Elsewhere · Left out: ' + words));
    assert.ok(say(byClass(t, 'ot-recycle-item')[1]).includes('Left out · ' + words));
  });
}

test('RecycleApproval: moving, done with Put back per item and Put all back (the payload is the item\'s number), partial with Try again, none, stopped', () => {
  const { render } = load();
  let t = render('RecycleApproval', RM.recycleView(plan(), op('attempted', ['moved', 'pending', 'pending'])));
  assert.ok(say(t).includes('Moving') && say(t).includes('Moving 2 of 3…') && say(t).includes('In the Recycle Bin') && say(t).includes('Moving…'));
  assert.equal(byClass(t, 'ot-approval')[0].props['aria-busy'], true);
  const backs = [];
  let all_ = 0;
  t = render('RecycleApproval', Object.assign({ onPutBack: (i) => backs.push(i), onPutBackAll: () => all_++, onClose() {}, onShow() {} }, RM.recycleView(plan(), op('verified', ['moved', 'moved', 'moved']))));
  assert.ok(say(t).includes('Moved to the Recycle Bin. The space comes back when you empty it.') && say(t).includes('3 of 3 moved'));
  const pbs = all(t).filter((n) => n.type === 'button' && text(n).trim() === 'Put back');
  assert.equal(pbs.length, 3);
  click(pbs[2]); click(button(t, 'Put all back'));
  assert.deepEqual([backs, all_], [[2], 1]);
  assert.equal(all(t).filter((n) => n.type === 'button' && text(n).includes('Show in File Explorer')).length, 0, 'moved items are in the bin: no Show');
  // A put back running on item 2: "Putting back…" there, no Put back button on it.
  const v = RM.recycleView(plan(), op('verified', ['moved', 'moved', 'moved']), { putting: [2] });
  t = render('RecycleApproval', Object.assign({ onPutBack() {} }, v));
  assert.ok(say(byClass(t, 'ot-recycle-item')[1]).includes('Putting back…'));
  assert.equal(button(byClass(t, 'ot-recycle-item')[1], 'Put back'), null);
  t = render('RecycleApproval', Object.assign({ onRetry() {}, onShow() {} }, RM.recycleView(plan(), op('partial', ['moved', 'inuse', 'moved']))));
  assert.ok(say(t).includes('Partly moved') && say(t).includes('Some items couldn’t be moved. Some are in use. Close the program using them and try again.') && say(t).includes('In use · not moved'));
  assert.ok(button(t, 'Try again') && button(byClass(t, 'ot-recycle-item')[1], 'Show in File Explorer'));
  t = render('RecycleApproval', Object.assign({ onRetry() {} }, RM.recycleView(plan(), op('failed', ['inuse', 'gone', 'failed']))));
  assert.ok(say(t).includes('Nothing moved') && say(t).includes('Nothing was moved. The items are in use or no longer there.') && say(t).includes('No longer there') && say(t).includes('Couldn’t move'));
  t = render('RecycleApproval', RM.recycleView(plan(), op('indeterminate', ['moved', 'deleted', 'notRun'])));
  assert.ok(say(t).includes('Stopped') && say(t).includes('Windows deleted setup-installer.exe for good instead of moving it to the Recycle Bin, so Optimus stopped. Items after it weren’t touched.'));
  assert.ok(say(t).includes('Deleted for good by Windows') && say(t).includes('Not moved · stopped before it'));
});

test('RecycleApproval: a put back (its own words) and the three refusals on the original\'s items', () => {
  const { render } = load();
  const back = plan({ itemList: Object.assign({}, plan().itemList, { kind: 'putBack', leftOut: [] }) });
  let t = render('RecycleApproval', RM.recycleView(back, null));
  assert.ok(say(t).includes('Put 3 items back from the Recycle Bin?') && say(t).includes('Moves back from the Recycle Bin') && say(t).includes('Each goes back to the folder it came from. Optimus never replaces anything that’s there now.'));
  const bop = op('verified', ['restored', 'restored', 'restored']); bop.itemList.kind = 'putBack';
  t = render('RecycleApproval', RM.recycleView(back, bop));
  assert.ok(say(t).includes('Put back from the Recycle Bin. They’re where they were.') && say(t).includes('3 of 3 put back'));
  t = render('RecycleApproval', Object.assign({ onPutBack() {}, onShow() {} }, RM.recycleView(plan(), op('verified', ['nameTaken', 'binEmptied', 'folderGone']))));
  for (const w of ['Couldn’t put back: something with the same name is there now. You can restore it from the Recycle Bin yourself.', 'Couldn’t put back: it’s no longer in the Recycle Bin.',
    'Couldn’t put back: the folder it came from no longer exists.']) assert.ok(say(t).includes(w), w);
  assert.equal(all(t).filter((n) => n.type === 'button').filter((b) => /Put back|Show in File Explorer/.test(text(b))).length, 0);
});

/* ------------------------------------------------------------------ program.uninstall → UninstallApproval */

const uplan = (sig = 'valid') => ({ planId: 'plan-u', actionId: 'program.uninstall', kind: 'provider', status: 'awaiting_user',
  target: { type: 'program', label: 'Contoso Studio', publisher: 'Contoso Ltd', version: '4.2.1', sizeBytes: 6442450944, program: { signer: sig === 'valid' ? 'Contoso Ltd' : null, signature: sig } } });
const uop = (state, error, progress) => ({ operationId: 'op-u', state, error: error || null, progress: progress || null });

test('uninstallView: the program\'s rows and every state', () => {
  assert.deepEqual(RM.uninstallView(uplan(), null, { locale: 'en-US' }), { state: 'awaiting', program: { name: 'Contoso Studio', maker: 'Contoso Ltd', version: '4.2.1', size: '6 GB', signed: 'Contoso Ltd', signature: undefined } });
  assert.equal(RM.uninstallView(uplan('none'), null).program.signature, 'unsigned');
  assert.equal(RM.uninstallView(uplan('invalid'), null).program.signature, 'invalid');
  assert.equal(RM.uninstallView(uplan(), uop('attempted', null, 'Waiting for the uninstaller')).state, 'open');
  assert.equal(RM.uninstallView(uplan(), uop('verified')).state, 'done');
  assert.equal(RM.uninstallView(uplan(), uop('completed')).state, 'still');
  // The host's reason under not_confirmed says whether the 30 minutes ran out (never its message).
  assert.deepEqual(RM.uninstallView(uplan(), uop('indeterminate', { code: 'not_confirmed', message: 'x', reason: 'stopped_waiting' })), Object.assign(RM.uninstallView(uplan(), null), { state: 'stopped', timedOut: false }));
  assert.equal(RM.uninstallView(uplan(), uop('indeterminate', { code: 'not_confirmed', message: 'x', reason: 'wait_timed_out' })).timedOut, true);
  assert.equal(RM.uninstallView(uplan(), uop('indeterminate', { code: 'not_confirmed', message: 'Optimus stopped waiting after 30 minutes; the uninstaller was left open.' })).timedOut, false, 'no reason: not the timeout');
  const failed = (error) => { const v = RM.uninstallView(uplan(), uop('failed', Object.assign({ message: 'x' }, error))); return [v.state, v.cause, v.detail]; };
  assert.deepEqual(failed({ code: 'uac_cancelled' }), ['failed', 'cancelled', undefined]);
  assert.deepEqual(failed({ code: 'changed_since' }), ['failed', 'changed', undefined]);
  assert.deepEqual(failed({ code: 'cancelled' }), ['failed', 'stopped', undefined]);
  assert.deepEqual(failed({ code: 'not_started', reason: 'not_opened' }), ['failed', 'open', undefined]);
  assert.deepEqual(failed({ code: 'not_started', reason: 'start_failed' }), ['failed', 'noStart', undefined]);
  assert.deepEqual(failed({ code: 'not_started', reason: 'start_failed', win32: 1260 }), ['failed', 'noStart', 'Windows error 1260']);
  assert.deepEqual(failed({ code: 'not_started', reason: 'start_failed', win32: -2147024891 }), ['failed', 'noStart', 'Windows error -2147024891'], 'an HRESULT as a signed number');
  assert.deepEqual(failed({ code: 'not_started', message: 'Win32 error 1260' }), ['failed', 'noStart', undefined], 'never read from the message');
});

test('UninstallApproval: awaiting rows and lines (no tick), Approve; each ending\'s sentence and button', () => {
  const { render } = load();
  let t = render('UninstallApproval', Object.assign({ from: 'Claude', reason: 'Unused for a year.', onApprove() {}, onDecline() {} }, RM.uninstallView(uplan(), null, { locale: 'en-US' })));
  const s = say(t);
  for (const w of ['Approve?', 'Uninstall Contoso Studio?', 'From Claude: Unused for a year.', 'MakerContoso Ltd', 'Version4.2.1', 'Size6 GB', 'UninstallerSigned by Contoso Ltd',
    'Its own uninstaller opens. Follow its steps there.', 'Windows may ask for administrator rights.', 'Runs a program', 'Can’t be undone', 'This can’t be undone. To get it back, install it again.']) assert.ok(s.includes(w), w + ' in ' + s);
  assert.ok(button(t, 'Approve') && !button(t, 'Approve').props.disabled, 'no tick: Approve is on');
  assert.equal(all(t).filter((n) => n.type === 'input').length, 0);
  assert.ok(say(render('UninstallApproval', RM.uninstallView(uplan('none'), null))).includes('UninstallerNot signed'));
  assert.ok(say(render('UninstallApproval', RM.uninstallView(uplan('invalid'), null))).includes('UninstallerSignature not valid'));
  let stops = 0;
  t = render('UninstallApproval', Object.assign({ onStopWaiting: () => stops++ }, RM.uninstallView(uplan(), uop('attempted', null, 'Waiting for the uninstaller'))));
  assert.ok(say(t).includes('Uninstaller open') && say(t).includes('Contoso Studio’s uninstaller is open. Finish its steps there.'));
  click(button(t, 'Stop waiting')); assert.equal(stops, 1);
  t = render('UninstallApproval', Object.assign({ onClose() {} }, RM.uninstallView(uplan(), uop('verified'))));
  assert.ok(say(t).includes('Uninstalled') && say(t).includes('Contoso Studio is uninstalled. To get it back, install it again.') && button(t, 'Close'));
  t = render('UninstallApproval', Object.assign({ onRetry() {}, onClose() {} }, RM.uninstallView(uplan(), uop('completed'))));
  assert.ok(say(t).includes('Still installed') && say(t).includes('The uninstaller closed, but Contoso Studio is still installed.') && button(t, 'Try again'));
  t = render('UninstallApproval', Object.assign({ onCheckAgain() {}, onClose() {} }, RM.uninstallView(uplan(), uop('indeterminate', { code: 'not_confirmed', message: '', reason: 'stopped_waiting' }))));
  assert.ok(say(t).includes('Not checked') && say(t).includes('Optimus stopped waiting. The uninstaller was left open. If you finish it, press Check again.') && button(t, 'Check again'));
  t = render('UninstallApproval', Object.assign({ onCheckAgain() {} }, RM.uninstallView(uplan(), uop('indeterminate', { code: 'not_confirmed', message: '', reason: 'wait_timed_out' }))));
  assert.ok(say(t).includes('Optimus stopped waiting after 30 minutes. The uninstaller was left open.'));
  t = render('UninstallApproval', Object.assign({ onCheckAgain() {}, checking: true }, RM.uninstallView(uplan(), uop('indeterminate', { code: 'not_confirmed', message: '' }))));
  // v107: "Checking…" while it checks, off, no icon.
  assert.ok(button(t, 'Checking…').props.disabled, 'off while it checks');
  assert.ok(!button(t, 'Checking…').props.icon);
  assert.equal(button(t, 'Check again'), null);
  // Its width stays Check again's: the label holds the icon space and the longer words (styled in removal.css).
  const hold = all(button(t, 'Checking…')).find((n) => n.props && n.props.className === 'ot-btn-hold');
  assert.equal(hold && hold.props['data-hold'], 'Check again');
  const rcss = fs.readFileSync(new URL('../css/removal.css', import.meta.url), 'utf8');
  assert.ok(/\.ot-btn-hold::after \{ content: attr\(data-hold\); height: 0;[^}]*visibility: hidden; padding-left: calc\(18px \+ var\(--space-2\)\); \}/.test(rcss));
});

for (const [error, words] of [
  [{ code: 'not_started', reason: 'not_opened' }, 'Optimus couldn’t open the uninstaller. Nothing was changed.'],
  [{ code: 'changed_since' }, 'The uninstaller changed after you approved it, so it wasn’t started. Nothing was changed.'],
  [{ code: 'cancelled' }, 'Stopped before it started. Nothing was changed.'],
  [{ code: 'uac_cancelled' }, 'You said no at Windows’ prompt. Nothing was changed.'],
  [{ code: 'not_started', reason: 'start_failed' }, 'The uninstaller couldn’t start. Nothing was changed.'],
  [{ code: 'not_started', reason: 'start_failed', win32: 1260 }, 'The uninstaller couldn’t start. Nothing was changed. Windows error 1260']]) {
  test('UninstallApproval failed (' + JSON.stringify(error) + '): "' + words + '"', () => {
    const { render } = load();
    const t = render('UninstallApproval', RM.uninstallView(uplan(), uop('failed', Object.assign({ message: 'host text' }, error))));
    assert.ok(say(t).includes('Couldn’t start'));
    assert.ok(say(byClass(t, 'ot-plan-warn')[0]).includes(words), say(t));
  });
}

test('v107: a removal that couldn\'t start says why in its own words (role alert) with Retry; cancelled shows only Close; Open Windows Settings on a blocked removal', () => {
  const { render } = load();
  const W = RM.WORDS;
  // closed: per kind.
  let t = render('RecycleApproval', Object.assign({ errorCause: 'closed', onApprove() {}, onDecline() {} }, RM.recycleView(plan(), null)));
  assert.ok(say(t).includes('The Windows window was closed, so nothing was moved.'));
  assert.equal(all(t).filter((n) => n.props && n.props.role === 'alert').length, 1);
  assert.ok(button(t, 'Retry') && !button(t, 'Approve') && button(t, 'Decline'));
  t = render('RecycleApproval', Object.assign({ errorCause: 'closed', onApprove() {}, onDecline() {} }, RM.recycleView(plan({ itemList: Object.assign({}, plan().itemList, { kind: 'putBack' }) }), null)));
  assert.ok(say(t).includes(W.REMOVAL_CLOSED.putBack));
  t = render('UninstallApproval', Object.assign({ errorCause: 'closed', onApprove() {}, onDecline() {} }, RM.uninstallView(uplan(), null)));
  assert.ok(say(t).includes('The Windows window was closed, so the uninstaller wasn’t started.') && button(t, 'Retry'));
  // cancelled: only Close.
  t = render('UninstallApproval', Object.assign({ errorCause: 'cancelled', inCard: true, onApprove() {}, onDecline() {} }, RM.uninstallView(uplan(), null)));
  assert.ok(say(t).includes('This was cancelled. Nothing changed.'));
  assert.deepEqual(byClass(t, 'ot-approval-actions')[0] && all(byClass(t, 'ot-approval-actions')[0]).filter((n) => n.type === 'button').map((n) => say(n).trim()), ['Close']);
  // busy, scan, benchmark: the shared sentences; anything else "Couldn’t start: <error>".
  t = render('UninstallApproval', Object.assign({ errorCause: 'busy', onApprove() {}, onDecline() {} }, RM.uninstallView(uplan(), null)));
  assert.ok(say(t).includes('Another change is running. Try again when it finishes.'));
  t = render('UninstallApproval', Object.assign({ error: 'no answer', onApprove() {} }, RM.uninstallView(uplan(), null)));
  assert.ok(say(t).includes('Couldn’t start: no answer'));
  t = render('RecycleApproval', Object.assign({ waiting: true, errorCause: 'closed' }, RM.recycleView(plan(), null)));
  assert.ok(!say(t).includes('was closed') && button(t, 'Waiting…').props.disabled, 'waiting wins');
  // FixPanel blocked: "Open Windows Settings" in place of Fix for me when the refusal names a Settings page.
  let opened = 0;
  t = render('FixPanel', { state: 'blocked', ai: 'Claude', reason: 'Its uninstaller isn’t a plain program Optimus can start. Use Windows Settings for this one.', onRetry() {}, onOpenSettings: () => opened++ });
  click(button(t, 'Open Windows Settings'));
  assert.equal(opened, 1);
  assert.equal(button(t, 'Fix for me'), null);
  const plainBlocked = render('FixPanel', { state: 'blocked', ai: 'Claude', cause: 'protectedProgram', onRetry() {} });
  assert.equal(button(plainBlocked, 'Open Windows Settings'), null);
  assert.ok(button(plainBlocked, 'Fix for me'));
  assert.equal(W.TODO_DESIGNER, undefined);
});
/* ------------------------------------------------------------------ refusals → FixPanel blocked */

test('refusal: the host\'s ineligible codes → the design\'s cause or RemovalWords sentence', () => {
  const r = (actionId, code, message, ai, extra) => RM.refusal({ actionId, kind: 'provider', itemList: actionId === 'files.recycle' ? { kind: 'recycle', items: [] } : undefined, ineligible: Object.assign({ code, message }, extra) }, ai);
  const S = { manualUri: 'ms-settings:appsfeatures' };
  assert.deepEqual(r('files.recycle', 'protected'), { cause: 'protectedPlace' });
  assert.deepEqual(r('files.recycle', 'cloud_synced'), { cause: 'cloud' });
  assert.deepEqual(r('files.recycle', 'no_recycle_bin'), { cause: 'noRecycleBin' });
  assert.deepEqual(r('files.recycle', 'unsafe_item'), { cause: 'unsafe' });
  assert.equal(r('files.recycle', 'too_large'), null, 'the general mapping stands');
  // protected: Optimus itself by its category (never by the message), with Windows Settings; drivers and the rest are protectedProgram.
  assert.deepEqual(r('program.uninstall', 'protected', 'x', null, Object.assign({ category: 'optimus' }, S)), { reason: 'This is Optimus itself. Uninstall it from Windows Settings.', settingsUri: 'ms-settings:appsfeatures' });
  assert.deepEqual(r('program.uninstall', 'protected', 'This is part of Optimus.', null, { category: 'driver' }), { cause: 'protectedProgram' });
  assert.deepEqual(r('program.uninstall', 'protected', 'This is part of Optimus.'), { cause: 'protectedProgram' }, 'no category: not Optimus');
  assert.deepEqual(r('program.uninstall', 'unsupported', 'x', null, S), { reason: 'Its uninstaller isn’t a plain program Optimus can start. Use Windows Settings for this one.', settingsUri: 'ms-settings:appsfeatures' });
  assert.deepEqual(r('program.uninstall', 'unsupported'), { reason: 'Its uninstaller isn’t a plain program Optimus can start. Use Windows Settings for this one.' });
  assert.deepEqual(r('program.uninstall', 'not_found'), { reason: 'It isn’t installed any more.' });
  assert.deepEqual(r('program.uninstall', 'read_failed', 'Windows didn\'t list your programs.'), { reason: 'Windows didn’t give Optimus the list of programs. Try again.' });
  assert.deepEqual(r('program.uninstall', 'read_failed', 'Optimus couldn\'t read the uninstaller.'), { reason: 'Optimus couldn’t read its uninstaller.' });
  assert.deepEqual(r('program.uninstall', 'changed_since', '', 'ChatGPT'), { reason: 'Its uninstaller changed since ChatGPT looked. Ask again.' });
  assert.deepEqual(r('program.uninstall', 'unknown_target'), { reason: 'Optimus couldn’t tell which installed program this is.' });
  assert.equal(RM.refusal({ actionId: 'power.select_scheme', ineligible: { code: 'protected' } }), null);
});

test('FixPanel blocked: the removal causes in the design\'s words; recycle and uninstall states show their cards in the card', () => {
  const { render, OT } = load();
  const blocked = (p) => say(render('FixPanel', Object.assign({ state: 'blocked', ai: 'Claude', onRetry() {} }, p)));
  assert.ok(blocked({ cause: 'protectedPlace' }).includes('Claude’s plan can’t be done. Optimus only removes things inside your own folders and temporary files, never a whole folder like Downloads, Windows or other programs’ folders.'));
  assert.ok(blocked({ cause: 'cloud' }).includes('It’s kept in OneDrive or another cloud folder, so removing it here would remove it everywhere.'));
  assert.ok(blocked({ cause: 'noRecycleBin' }).includes('This drive has no Recycle Bin, and Optimus never deletes things for good.'));
  assert.ok(blocked({ cause: 'unsafe' }).includes('Optimus can’t move these safely: they’re links, system files, or changed since Claude looked.'));
  assert.ok(blocked({ cause: 'protectedProgram' }).includes('Optimus doesn’t uninstall security software, drivers, parts of Windows or programs other programs need.'));
  assert.ok(blocked({ reason: 'It isn’t installed any more.' }).includes('Claude’s plan can’t be done. It isn’t installed any more.'));
  let t = render('FixPanel', { state: 'recycle', ai: 'Claude', plan: Object.assign({ onApprove() {}, onDecline() {} }, RM.recycleView(plan(), null)) });
  assert.ok(byClass(t, 'ot-recycle').length === 1 && hasClass(byClass(t, 'ot-recycle')[0], 'is-incard') && button(t, 'Approve…') && button(t, 'Not now'));
  t = render('FixPanel', { state: 'uninstall', ai: 'Claude', plan: Object.assign({ onApprove() {}, onDecline() {} }, RM.uninstallView(uplan(), null)) });
  assert.ok(byClass(t, 'ot-uninstall').length === 1 && button(t, 'Approve…'));
  assert.ok(OT.Icon && say(t).includes('Uninstall Contoso Studio?'));
});

/* ------------------------------------------------------------------ storage.tree → FolderTree, CardContents, StorageContents */

const level = (items, more = null, extra = {}) => Object.assign({ total: items.reduce((t, i) => t + (i.bytes || 0), 0), counting: items.some((i) => i.counting), items, more }, extra);
const row = (id, name, o = {}) => Object.assign({ id, name, kind: 'folder', bytes: 1048576, files: 3, counting: false, atLeast: false, remove: false, expandable: true, cloud: false, link: false }, o);

test('treeItems: sizes, the kinds, and a level\'s "N more"', () => {
  const items = RM.treeItems(level([row('nd-1', 'Downloads', { bytes: 10307921510, files: 1204 }), row('nd-2', 'a.pdf', { kind: 'file', bytes: 2202010, files: null, expandable: false })]), {}, 'en-US');
  assert.deepEqual(items[0], { id: 'nd-1', name: 'Downloads', kind: 'folder', size: '9.6 GB', files: 1204, counting: false, atLeast: false, remove: false, link: false, cloud: false });
  assert.deepEqual([items[1].kind, items[1].size, items[1].files], ['file', '2.1 MB', null]);
  assert.deepEqual(RM.treeMore(level([], { count: 6, bytes: 1529839616 }), 'en-US'), { count: 6, size: '1.4 GB' });
  assert.equal(RM.treeMore(level([], null)), undefined);
  // A level read under a folder becomes its children; an error, its line.
  const nested = RM.treeItems(level([row('nd-1', 'A'), row('nd-2', 'B')]), { 'nd-1': { result: level([row('nd-3', 'C')], { count: 2, bytes: 10 }) }, 'nd-2': { error: 'gone' } });
  assert.deepEqual([nested[0].children[0].name, nested[0].more.count, nested[1].error], ['C', 2, 'gone']);
});

test('FolderTree: the size forms, Link and Cloud rows that never open, "N more", tags and the remove mark', () => {
  const { render } = load();
  const opened = [];
  const items = [
    { id: 'a', name: 'Old phone backup 2023', kind: 'folder', size: '9.6 GB', files: 1204, remove: true },
    { id: 'b', name: 'Videos to sort', kind: 'folder', size: '1.8 GB', counting: true },
    { id: 'c', name: 'Downloads', kind: 'folder', counting: true },
    { id: 'd', name: 'Projects', kind: 'folder', size: '920 MB', atLeast: true, files: 2 },
    { id: 'e', name: 'Shared with me', kind: 'folder', cloud: true },
    { id: 'f', name: 'Old games', kind: 'folder', link: true },
    { id: 'g', name: 'Music', kind: 'folder' },
    { id: 'h', name: 'setup-installer.exe', kind: 'file', size: '1.2 GB' }
  ];
  const t = render('FolderTree', { items, more: { count: 6, size: '1.4 GB' }, locale: 'en-US', onOpen: (id, open) => opened.push([id, open]) });
  const rows = byClass(t, 'ot-tree-item');
  const r = (name) => rows.find((x) => text(byClass(x, 'ot-tree-name')[0]) === name);
  assert.equal(say(byClass(r('Old phone backup 2023'), 'ot-tree-size')[0]), '9.6 GB · 1,204 files');
  assert.ok(say(r('Old phone backup 2023')).includes('To Recycle Bin') && hasClass(r('Old phone backup 2023'), 'is-remove'));
  assert.equal(say(byClass(r('Videos to sort'), 'ot-tree-size')[0]), '1.8 GB so far');
  assert.equal(say(byClass(r('Downloads'), 'ot-tree-size')[0]), 'Counting…');
  assert.equal(say(byClass(r('Projects'), 'ot-tree-size')[0]), 'at least 920 MB · 2 files');
  assert.equal(say(byClass(r('Shared with me'), 'ot-tree-size')[0]), 'Not counted');
  assert.equal(say(byClass(r('Old games'), 'ot-tree-size')[0]), 'Not counted');
  assert.equal(say(byClass(r('Music'), 'ot-tree-size')[0]), 'Not counted');
  assert.ok(say(r('Shared with me')).includes('Cloud folder') && say(r('Old games')).includes('Link'));
  // Link and Cloud rows (and files) are not buttons: they never open, and have no chevron or expanded state.
  for (const name of ['Shared with me', 'Old games', 'setup-installer.exe']) {
    assert.equal(all(r(name)).filter((n) => n.type === 'button').length, 0, name);
    assert.equal(r(name).props['aria-expanded'], undefined, name);
  }
  assert.equal(r('Music').props['aria-expanded'], false);
  assert.equal(say(byClass(t, 'ot-tree-more')[0]), '6 more · 1.4 GB');
  assert.equal(byClass(r('Old phone backup 2023'), 'ot-tree-name')[0].props.title, 'Old phone backup 2023', 'a cut name keeps its whole name');
  click(all(r('Music')).find((n) => n.type === 'button'));
  assert.deepEqual(opened, [['g', true]]);
  assert.equal(byClass(t, 'ot-tree')[0].children[0].props.role, 'tree');
});

async function storage(load_, refreshKey) {
  const env = load();
  const calls = [];
  const props = { load: (node) => { calls.push(node); return load_(node, calls.length); }, locale: 'en-US', ai: 'Claude', refreshKey };
  const draw = (p) => env.R.render(() => env.R.React.createElement(env.OT.StorageContents, Object.assign({}, props, p)));
  let t = draw();
  // Draws with p first (a new refreshKey runs its effect), then lets the loads' promises land; quicker than any retryAfterMs.
  const settle = async (p) => { t = draw(p); for (let i = 0; i < 20; i++) { await new Promise((r) => setImmediate(r)); if (env.R.dirty) t = draw(p); } return t; };
  return { env, calls, draw, settle, get t() { return t; } };
}
const reject = (reason) => Promise.reject(Object.assign(new Error('x'), { code: -32013, data: { reason } }));
// Design v111 B (CardContents): What’s inside is a full-width row (folder icon, the size at the right, a chevron).
const inside = (t) => byClass(t, 'ot-contents-btn')[0];
const insideSize = (t) => say(byClass(inside(t), 'ot-contents-size')[0]);

test('StorageContents: reads the top level, opens a folder\'s level on first open, shows "N more" and the plan\'s marks line', async () => {
  const top = level([row('nd-1', 'Downloads', { bytes: 10737418240, files: 30 }), row('nd-2', 'x.bin', { kind: 'file', bytes: 1024, files: null, expandable: false, remove: true })]);
  const dl = level([row('nd-3', 'DCIM', { bytes: 1048576 })], { count: 6, bytes: 1529839616 });
  const s = await storage((node) => Promise.resolve(node ? dl : top));
  let t = await s.settle();
  assert.deepEqual(s.calls, [null]);
  const head = inside(t);
  assert.ok(say(head).startsWith('What’s inside'));
  assert.equal(insideSize(t), '10 GB');
  click(head); t = await s.settle();
  assert.ok(say(t).includes('Items marked “To Recycle Bin” are what Claude’s plan would move there.'));
  const btn = all(t).find((n) => n.type === 'button' && text(n).includes('Downloads'));
  click(btn); t = await s.settle();
  assert.deepEqual(s.calls, [null, 'nd-1'], 'the level under Downloads, once');
  assert.ok(say(t).includes('DCIM') && say(t).includes('6 more · 1.4 GB'));
  click(all(t).find((n) => n.type === 'button' && text(n).includes('Downloads'))); t = await s.settle();
  click(all(t).find((n) => n.type === 'button' && text(n).includes('Downloads'))); t = await s.settle();
  assert.deepEqual(s.calls, [null, 'nd-1'], 'closing and opening again reads nothing new');
});

test('StorageContents: a counting level is asked again after retryAfterMs; the total reads "so far" then settles', async () => {
  const counting = level([row('nd-1', 'Videos to sort', { counting: true, bytes: 1073741824 })], null, { counting: true, retryAfterMs: 100 });
  const done = level([row('nd-1', 'Videos to sort', { bytes: 3984588800 })]);
  const s = await storage((node, n) => Promise.resolve(n === 1 ? counting : done));
  let t = await s.settle();
  assert.equal(insideSize(t), '1 GB so far');
  await tick(150);
  t = await s.settle();
  assert.equal(s.calls.length, 2);
  assert.equal(insideSize(t), '3.7 GB');
});

test('StorageContents: a lower bound reads "at least"; refusals: hidden for a card that isn\'t a storage card, "isn\'t available", a folder gone or unreadable', async () => {
  let s = await storage(() => Promise.resolve(level([row('nd-1', 'Projects', { atLeast: true, bytes: 964689920 })])));
  let t = await s.settle();
  assert.equal(insideSize(t), 'at least 920 MB');
  s = await storage(() => reject('not_storage_card'));
  t = await s.settle();
  assert.equal(t, null, 'nothing shown');
  s = await storage(() => reject('unavailable'));
  t = await s.settle();
  click(inside(t)); t = await s.settle();
  assert.ok(say(t).includes('What’s inside isn’t available in this version.'));
  for (const [reason, words] of [['node_gone', 'This folder is no longer there.'], ['unreadable', 'Optimus can’t read this folder.'], ['node_not_folder', 'This can’t be opened.']]) {
    s = await storage((node) => (node ? reject(reason) : Promise.resolve(level([row('nd-1', 'Private')]))));
    t = await s.settle();
    click(inside(t)); t = await s.settle();
    click(all(t).find((n) => n.type === 'button' && text(n).includes('Private'))); t = await s.settle();
    assert.ok(say(t).includes(words), reason);
  }
});

test('StorageContents: nothing to measure (state none) shows no row; no figure yet (total null) shows no "0 bytes"; state partial reads "at least"', async () => {
  // UI review C: a drive with none of the user's folders showed "What's inside · 0 bytes".
  let s = await storage(() => Promise.resolve({ state: 'none', total: null, counting: false, items: [], more: null }));
  let t = await s.settle();
  assert.equal(t, null, 'no What’s inside row at all');
  const empty = level([row('nd-1', 'Downloads', { counting: true, bytes: null, files: null })], null, { state: 'counting', total: null, counting: true, retryAfterMs: 100 });
  s = await storage((node, n) => Promise.resolve(n === 1 ? empty : level([row('nd-1', 'Downloads')])));
  t = await s.settle();
  assert.equal(insideSize(t), 'Measuring…', 'counting has found nothing yet: no figure (design v112 C)');
  assert.ok(!say(t).includes('0 bytes'));
  s = await storage(() => Promise.resolve(level([row('nd-1', 'Downloads', { atLeast: false, bytes: 964689920 })], null, { state: 'partial' })));
  t = await s.settle();
  assert.equal(insideSize(t), 'at least 920 MB', 'the host\'s partial state is the lower bound');
  s = await storage(() => Promise.resolve(level([row('nd-1', 'Downloads', { bytes: 0, files: 0 })], null, { state: 'complete', total: 0 })));
  t = await s.settle();
  assert.equal(insideSize(t), '0 bytes', 'a measured empty folder is a real 0');
});

test('StorageContents: a new plan on the card (refreshKey) reads the levels again, so the marks follow it', async () => {
  let marked = false;
  const s = await storage((node) => Promise.resolve(node ? level([row('nd-2', 'DCIM', { remove: marked })]) : level([row('nd-1', 'Downloads')])), 'a');
  let t = await s.settle({ refreshKey: 'a' });
  click(inside(t)); t = await s.settle({ refreshKey: 'a' });
  click(all(t).find((n) => n.type === 'button' && text(n).includes('Downloads'))); t = await s.settle({ refreshKey: 'a' });
  assert.equal(byClass(t, 'ot-tree-remove').length, 0);
  marked = true;
  t = await s.settle({ refreshKey: 'b' });
  assert.deepEqual(s.calls, [null, 'nd-1', null, 'nd-1']);
  assert.equal(byClass(t, 'ot-tree-remove').length, 1);
});

/* ------------------------------------------------------------------ layout rules a test can read */

test('layout: names wrap or cut with their whole name kept, lists scroll, narrow widths, reduced motion, the page loads the files', () => {
  const css = fs.readFileSync(new URL('../css/removal.css', import.meta.url), 'utf8');
  const rule = (sel) => { const m = css.match(new RegExp(sel.replace(/[.*+?^${}()|[\]\\]/g, '\\$&') + '\\s*\\{([^}]*)\\}')); return m ? m[1] : ''; };
  assert.match(rule('.ot-recycle-name'), /overflow-wrap: anywhere/);
  assert.match(rule('.ot-recycle-where'), /overflow-wrap: anywhere/);
  assert.match(rule('.ot-recycle-text'), /min-width: 0/);
  assert.match(rule('.ot-recycle-item'), /flex-wrap: wrap/, 'the end button wraps under the text on a narrow card');
  assert.match(rule('.ot-recycle-list'), /max-height: 420px; overflow-y: auto/);
  assert.match(rule('.ot-tree'), /max-height: 420px; overflow-y: auto/);
  assert.match(rule('.ot-tree-name'), /min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap/);
  assert.match(rule('.ot-tree-row'), /min-height: 36px/);
  assert.match(rule('button.ot-tree-row:focus-visible'), /outline: 2px solid/);
  assert.match(rule('.ot-uninstall .ot-approval-details dd'), /overflow-wrap: anywhere/);
  assert.match(css, /@media \(max-width: 420px\) \{ \.ot-tree-files \{ display: none; \}/);
  assert.match(css, /@media \(max-width: 400px\) \{ \.ot-tree-remove \{ font-size: 0;/);
  assert.match(css, /@media \(prefers-reduced-motion: reduce\) \{ \.ot-tree-chev \{ transition: none; \} \}/);
  // Only the design's tokens for colour (no raw colours).
  assert.ok(!/#[0-9a-f]{3,6}\b|rgb\(/i.test(css));
  const html = fs.readFileSync(new URL('../index.html', import.meta.url), 'utf8');
  assert.ok(html.indexOf('css/removal.css') > 0 && html.indexOf('css/removal.css') < html.indexOf('css/app.css'));
  assert.ok(html.indexOf('js/components.js') < html.indexOf('js/removal.js') && html.indexOf('js/removal.js') < html.indexOf('js/app-flow.js'));
});

test('words: every sentence the components show is the design\'s (RemovalWords as ported)', () => {
  const W = RM.WORDS;
  assert.deepEqual(W.RECYCLE_LEFT_OUT, { protected: 'protected place', cloud: 'kept in OneDrive or another cloud folder', noRecycleBin: 'this drive has no Recycle Bin', unsafe: 'Optimus can’t move it safely' });
  assert.deepEqual(Object.keys(W.ITEM_STATE).sort(), ['deleted', 'failed', 'gone', 'inuse', 'moved', 'moving', 'notRun', 'pending', 'putting', 'restored']);
  assert.deepEqual(W.UNINSTALL_FAIL, { open: 'Optimus couldn’t open the uninstaller.', changed: 'The uninstaller changed after you approved it, so it wasn’t started.', stopped: 'Stopped before it started.', cancelled: 'You said no at Windows’ prompt.', noStart: 'The uninstaller couldn’t start.' });
  // The design bundle's own copy of these words (the checkout's design mirror, when present): the same text.
  const bundle = new URL('../../design/design-system/components/bundle.js', import.meta.url);
  if (fs.existsSync(bundle)) {
    const b = fs.readFileSync(bundle, 'utf8');
    for (const s of [].concat(Object.values(W.RECYCLE_LEFT_OUT), Object.values(W.PUT_BACK_FAILED), Object.values(W.UNINSTALL_FAIL), Object.values(W.UNINSTALL_REFUSED), Object.values(W.TREE_ERROR)))
      assert.ok(b.includes(s), 'in the design: ' + s);
  }
});
