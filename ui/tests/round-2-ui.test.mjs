// node --test ui/tests/   — UI round 2 (design v113, design/design-system/components/RoundTwo/README.md), by item ID.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import fs from 'node:fs';
import vm from 'node:vm';
const require = createRequire(import.meta.url);
const FIX = require('../js/fix-plan.js');
const CS = require('../js/connection-state.js');

// A React stub: function components are called (hooks give their initial values), host elements stay as a tree.
function loadComponents(files = ['components.js']) {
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
const buttons = (tree) => nodes(tree).filter((n) => n.type === 'button').map((b) => text(b).trim());
const noop = () => {};
const src = (f) => fs.readFileSync(new URL('../js/' + f, import.meta.url), 'utf8');
const cssSrc = (f) => fs.readFileSync(new URL('../css/' + f, import.meta.url), 'utf8').replace(/\/\*[\s\S]*?\*\//g, '');
const allCss = fs.readdirSync(new URL('../css/', import.meta.url)).filter((f) => f.endsWith('.css')).map(cssSrc).join('\n');

/* ---------- R1-4: the online check-up is announced once ---------- */
test('R1-4: the toolbar chip has no "new" state; the result or research status shows instead', () => {
  const ck = (status, more) => Object.assign({ status, lastAt: null, cards: [], missed: [] }, more);
  assert.deepEqual(CS.toolbarChip({ status: 'done', checkup: ck('failed') }, { newCheckups: 4 }), { checkupStatus: 'failed' });
  assert.equal(CS.toolbarChip({ status: 'done', checkup: ck('done', { cards: ['c1'] }) }, { newCheckups: 1 }), null);
  const chip = OT.ToolbarStatus({ newCheckups: 3, onShowNew: noop });
  assert.equal(chip, null);
  assert.ok(!src('app-flow.js').includes('newCheckups'));
});

test('R1-4: the "+N new" pill is named like its tooltip and rings once when cards arrive', () => {
  const line = OT.DeckLine({ shown: 3, total: 16, newCount: 8, laterCount: 2, onShowNew: noop, onShowLater: noop });
  const pill = nodes(line).find((n) => n.type === 'button' && has(n, 'is-new'));
  assert.equal(text(pill).trim(), '+8 new');
  assert.equal(pill.props['aria-label'], 'Show 8 new from the online check-up');
  assert.equal(pill.props.title, '8 new from the online check-up');
  assert.ok(!has(pill, 'is-arrived'));
  const rung = OT.DeckLine({ shown: 0, total: 0, newCount: 2, justArrived: true, onShowNew: noop });
  assert.ok(has(nodes(rung).find((n) => n.type === 'button'), 'is-arrived'));
  assert.match(allCss, /\.ot-deck-pill\.is-arrived\s*\{\s*animation:\s*ot-new-ring 1\.2s/);
  assert.match(allCss, /prefers-reduced-motion: reduce\)\s*\{\s*\.ot-deck-pill\.is-arrived\s*\{\s*animation:\s*none/);
});

test('R1-4: the deck line shows whenever new check-up cards wait, even with no cards on screen', () => {
  assert.match(src('app-flow.js'), /\(cards\.length > 0 \|\| deckCounts\.later > 0 \|\| moved \|\| ckNew\.length > 0\) && h\(OT\.DeckLine/);
  assert.match(src('app-flow.js'), /justArrived: justArrived/);
});

/* ---------- 16: switches on the permissions page ---------- */
test('16: each permission switch is named by its row title and described by its grey line; fixed rows have no input', () => {
  const t = OT.PermissionsPanel({ agent: 'Claude', onContinue: noop });
  const rows = nodes(t).filter((n) => has(n, 'ot-perm-row'));
  assert.ok(rows.length > 3);
  let named = 0;
  for (const row of rows) {
    const title = text(nodes(row).find((n) => has(n, 'ot-perm-title')));
    const input = nodes(row).find((n) => n.type === 'input');
    const line = nodes(row).find((n) => has(n, 'ot-perm-line'));
    if (has(row, 'is-fixed')) { assert.equal(input, undefined, title); continue; }
    assert.equal(input.props.role, 'switch');
    assert.equal(input.props['aria-label'], title);
    if (line) {
      assert.equal(line.props.id, input.props['aria-describedby']);
      assert.ok(line.props.id.startsWith('ot-perm-line-'));
      assert.ok(!has(line, 'text-mono-sm'), 'the line is a sentence in sans');
    } else assert.equal(input.props['aria-describedby'], undefined);
    assert.ok(!nodes(row).some((n) => has(n, 'ot-sr')), 'no hidden duplicate label');
    named++;
  }
  assert.ok(named > 2);
  assert.match(allCss, /\.ot-perm-line\s*\{\s*font-family:\s*var\(--font-sans\);\s*font-size:\s*13px/);
});

test('16: Toggle passes ariaLabel and describedBy to its input', () => {
  const t = OT.Toggle({ checked: true, ariaLabel: 'PC specs', describedBy: 'ot-perm-line-specs', onChange: noop });
  const input = nodes(t).find((n) => n.type === 'input');
  assert.equal(input.props['aria-label'], 'PC specs');
  assert.equal(input.props['aria-describedby'], 'ot-perm-line-specs');
});

/* ---------- N: check-up text is never line-clamped ---------- */
test('N: the report sheet’s check-up row shows its title and summary whole (no clamp class, no clamp rule)', () => {
  const summary = 'Realtek fixed this in driver 10.68. Yours is 10.61. Some boards also need a BIOS update before the new driver installs, so check the maker’s page first.';
  const t = OT.ReportSheet({ rows: [], checkups: [{ id: 'ck-1', kind: 'Bug', title: 'Some Realtek 2.5GbE adapters drop the connection after the PC wakes from sleep.', text: summary, sources: [{ sourceId: 's1', site: 'realtek.com' }], time: '14:10' }], onClose: noop });
  const row = nodes(t).find((n) => has(n, 'is-checkup') && has(n, 'ot-rrow'));
  assert.ok(row);
  const spans = nodes(row).filter((n) => n.type === 'span');
  assert.ok(spans.some((n) => text(n) === summary));
  assert.ok(!nodes(row).some((n) => /clamp/.test(String(n.props.className || ''))));
  const clamps = allCss.split('}').filter((r) => /line-clamp/.test(r)).map((r) => r.split('{')[0]);
  assert.ok(!clamps.some((sel) => /is-checkup|ot-rrow-sum|ot-checkup-title|ot-insight-claim/.test(sel)), clamps.join(' | '));
});

/* ---------- D-320: at 320 px ---------- */
const RP = loadComponents(['components.js', 'report-problem.js']);
test('D-320: the permission line is a plain sans sentence; Permissions goes under the text below 480 px', () => {
  const t = OT.PermissionsSummary({ text: 'Reads your report · asks before changes', onChange: noop });
  assert.ok(has(t, 'ot-perm-sum'));
  assert.ok(!has(t, 'text-mono-sm'));
  assert.deepEqual(buttons(t), ['Permissions']);
  assert.match(allCss, /\.ot-perm-sum\s*\{\s*font-family:\s*var\(--font-sans\);\s*font-size:\s*13px/);
  assert.match(allCss, /@media \(max-width: 479px\)\s*\{\s*\.ot-perm-sum\s*\{\s*grid-template-columns:\s*auto minmax\(0, 1fr\);[^}]*\}\s*\.ot-perm-sum \.ot-perm-change\s*\{\s*grid-column:\s*2;\s*justify-self:\s*start;/);
});

test('D-320: under 640 px the tools head the logo menu, with their icons, above Report a problem', () => {
  const got = [];
  const tools = ['Suggestions', 'Summarize with AI', 'History', 'Activity', 'Scan', 'Report'].map((label, i) => ({ icon: ['list', 'spark', 'history', 'pulse', 'scan', 'report'][i], label, onClick: () => got.push(label) }));
  const t = RP.AppMenu({ open: true, version: '0.9.5', tools, onReport: noop });
  const lists = nodes(t).filter((n) => n.type === 'ul');
  assert.equal(lists.length, 2);
  assert.ok(has(lists[0], 'ot-appmenu-tools'));
  assert.deepEqual(buttons(lists[0]), tools.map((x) => x.label));
  assert.deepEqual(buttons(lists[1]), ['Report a problemTell the developers what went wrong']);
  nodes(lists[0]).filter((n) => n.type === 'button').forEach((b) => b.props.onClick());
  assert.deepEqual(got, tools.map((x) => x.label));
  // Without tools (640 px and up, or the toolbar in view) the menu is as before.
  assert.equal(nodes(RP.AppMenu({ open: true, onReport: noop })).filter((n) => n.type === 'ul').length, 1);
  assert.match(allCss, /@media \(max-width: 639px\)\s*\{\s*\.ot-flow-top > \.ot-toolwrap\.is-compact\s*\{\s*display:\s*none;/);
  const flow = src('app-flow.js');
  assert.match(flow, /var toolsInMenu = toolOnMain && toolAway && narrowTop;/);
  assert.match(flow, /problems\.menu\(topTools\)/);
  assert.match(flow, /toolsInMenu && h\('div', \{ className: 'ot-topmenus' \}, toolMenus\('ot-appmenu-btn'\)\)/);
  assert.match(flow, /id === 'main' && toolAway && !toolsInMenu && toolwrap\(true\)/);
});

test('D-320: the report’s tick column is 20 px at every width; under 480 px groups and rows give their width to the text', () => {
  const rrow = allCss.split('}').filter((r) => /(^|\s|,)\.ot-rrow\s*\{/.test(r) && /grid-template-columns/.test(r));
  assert.ok(rrow.length >= 2);
  for (const r of rrow) assert.match(r, /grid-template-columns:\s*20px 1fr/);
  assert.match(allCss, /@media \(max-width: 479px\)\s*\{\s*\.ot-sheet-scroll\s*\{\s*padding-left:\s*var\(--space-3\);\s*padding-right:\s*var\(--space-3\);\s*\}\s*\.ot-rgroup\s*\{\s*padding:\s*var\(--space-3\);\s*\}\s*\.ot-rrow\s*\{\s*gap:\s*var\(--space-2\);\s*padding:\s*8px 4px;/);
});

test('D-320: a question card is Yes · No · Later; further options go on one "Or:" line under it', () => {
  const seen = [];
  const t = OT.InsightCard({ category: 'security', question: true, ai: 'Claude', text: 'Defender’s virus definitions are 9 days old. Would you like to update them?',
    observation: 'Last quick scan: 6 days ago.', options: ['Update definitions', 'Quick scan', 'Ask about this', 'Ignore'], onOption: (o) => seen.push(o), onLater: noop });
  const row = nodes(t).find((n) => has(n, 'ot-insight-actions'));
  assert.deepEqual(buttons(row), ['Yes', 'No', 'Later']);
  const alts = nodes(t).find((n) => has(n, 'ot-insight-alts'));
  assert.ok(alts);
  assert.equal(text(alts).replace(/\s+/g, ' '), 'Or:Quick scan');
  const link = nodes(alts).find((n) => n.type === 'button');
  assert.ok(has(link, 'ot-alt-link'));
  nodes(row).find((n) => n.type === 'button' && text(n).trim() === 'Yes').props.onClick();
  link.props.onClick();
  assert.deepEqual(seen, ['Update definitions', 'Quick scan']);
  const two = OT.InsightCard({ category: 'security', question: true, text: 'x?', options: ['View steps', 'Open settings', 'Quick scan', 'Ignore'], onOption: noop, onLater: noop });
  assert.equal(text(nodes(two).find((n) => has(n, 'ot-insight-alts'))), 'Or:Open settings·Quick scan');
  // Nothing more to offer: no line.
  const one = OT.InsightCard({ category: 'security', question: true, text: 'x?', options: ['View steps', 'Ignore'], onOption: noop, onLater: noop });
  assert.equal(nodes(one).filter((n) => has(n, 'ot-insight-alts')).length, 0);
  assert.match(allCss, /\.ot-alt-link\s*\{\s*min-height:\s*32px;/);
});

/* ---------- ReviewComplete at 320 px ---------- */
test('ReviewComplete: under 480 px a row’s state and Undo/Restore go under its text', () => {
  assert.match(allCss, /@media \(max-width: 479px\)\s*\{\s*\.ot-change-row\s*\{\s*grid-template-columns:\s*20px minmax\(0, 1fr\);\s*\}\s*\.ot-change-end\s*\{\s*grid-column:\s*2;\s*flex-wrap:\s*wrap;/);
  const t = OT.ReviewComplete({ items: [{ id: 'a', status: 'verified', text: 'Switched to Balanced on battery', undo: true }, { id: 'b', status: 'later', text: 'Apps that start at sign-in' }], onUndo: noop, onRestore: noop });
  const rows = nodes(t).filter((n) => has(n, 'ot-change-row'));
  assert.equal(rows.length, 2);
  for (const r of rows) assert.ok(nodes(r).some((n) => has(n, 'ot-change-end')));
});

/* ---------- 6.1 report cards that aren't questions ---------- */
test('6.1: a plain report card is Got it · Hide (menu) · Later; Got it marks it reviewed; no quiet row', () => {
  const seen = [], hid = [];
  const t = OT.InsightCard({ category: 'performance', plainReport: true, text: 'Your PC hasn’t restarted in 23 days.', observation: 'Some Windows updates wait for a restart.',
    options: ['Ignore', 'Intended', 'Ask about this'], onOption: (o) => seen.push(o), onIgnore: (c) => hid.push(c), onLater: noop });
  const row = nodes(t).find((n) => has(n, 'ot-insight-actions'));
  assert.deepEqual(buttons(row), ['Got it', 'Hide', 'Later']);
  assert.equal(nodes(t).filter((n) => has(n, 'ot-insight-quiet')).length, 0, 'the quiet row is retired');
  const got = nodes(row).find((n) => n.type === 'button' && text(n).trim() === 'Got it');
  assert.ok(has(got, 'is-primary') || /primary/.test(got.props.className), 'Got it is primary');
  got.props.onClick();
  assert.deepEqual(seen, ['Got it']);
  const hide = nodes(row).find((n) => n.type === 'button' && text(n).trim() === 'Hide');
  assert.equal(hide.props['aria-haspopup'], 'true');
  // When Optimus can fix it, Fix for me takes Got it's place.
  const fix = OT.InsightCard({ category: 'performance', plainReport: true, text: 'x', options: ['Ignore'], fixAvailable: 'yes', ai: 'Claude', onFix: noop, onOption: noop, onLater: noop });
  const frow = nodes(fix).find((n) => has(n, 'ot-insight-actions'));
  assert.deepEqual(buttons(frow).filter((b) => b !== 'Got it'), buttons(frow));
  assert.equal(buttons(frow)[1], 'Hide');
  assert.equal(buttons(frow).length, 3);
});

test('6.1, v114: the Hide menu (eye icon) offers Hide this · I set this on purpose · Ask again in 30 days · Hide all like this', () => {
  // The stub renders NoMenu closed inside the card; open the same menu directly with the card's default choices.
  const picked = [];
  const open = OT.NoMenu({ open: true, id: 'ot-hide-x', label: 'Hide', icon: 'eye', choices: OT.HIDE_CHOICES, onNo: (c) => picked.push(c) });
  const btn = nodes(open).find((n) => n.type === 'button' && text(n).includes('Hide') && n.props['aria-haspopup']);
  assert.ok(btn, 'the Hide button opens a menu');
  const items = nodes(open).filter((n) => n.type === 'button' && has(n, 'ot-menu-item'));
  assert.deepEqual(items.map((n) => text(n)), ['Hide this', 'I set this on purpose', 'Ask again in 30 days', 'Hide all like this']);
  items.forEach((n) => n.props.onClick());
  assert.deepEqual(picked, ['finding', 'intended', 'snooze', 'rule']);
});

test('6.1: a card with its own action keeps one row; Ignore, Intended and Later sit at its end, quiet', () => {
  const t = OT.InsightCard({ category: 'performance', text: 'x', options: ['Open settings', 'Ignore', 'Intended'], onOption: noop, onLater: noop });
  const rows = nodes(t).filter((n) => has(n, 'ot-insight-actions'));
  assert.equal(rows.length, 1);
  assert.deepEqual(buttons(rows[0]), ['Open settings', 'Ignore', 'Intended', 'Later']);
  assert.equal(nodes(t).filter((n) => has(n, 'ot-insight-quiet')).length, 0);
});

/* ---------- 6.4 the sticky plan foot ---------- */
test('6.4: the plan foot that holds the buttons sticks while a plan waits (.ot-approval.is-awaiting > .ot-approval-foot)', () => {
  assert.match(allCss, /\.ot-approval\.is-awaiting > \.ot-approval-foot\s*\{\s*position:\s*sticky;\s*bottom:\s*0;/);
  const cu = fs.readFileSync(new URL('../js/commands-ui.js', import.meta.url), 'utf8');
  // The checklist in review (and waiting) is drawn as the awaiting approval card, with its buttons in the foot.
  assert.match(cu, /var stateCls = \{ review: 'awaiting', waiting: 'awaiting'/);
  assert.match(cu, /className: cx\('ot-approval', 'ot-checklist', 'is-' \+ stateCls/);
  assert.match(cu, /h\('div', \{ className: 'ot-approval-foot' \}, foot\)/);
});

/* ---------- 6.6 source titles ---------- */
test('6.6: source titles lose a trailing site name, a leading "Re:" and extra spaces; over 80 characters they end at a whole word with "…"', () => {
  assert.equal(CS.sourceTitle('Re:   Fan curve resets after   sleep | Contoso', 'www.contoso.com'), 'Fan curve resets after sleep');
  assert.equal(CS.sourceTitle('Known issue with the latest chipset driver - Contoso Support', 'support.contoso.com'), 'Known issue with the latest chipset driver');
  // A tail that is not the site stays.
  assert.equal(CS.sourceTitle('Windows 11 version 24H2 - known issues', 'learn.microsoft.com'), 'Windows 11 version 24H2 - known issues');
  const long = 'Firmware 1903 shortens start-up times on some boards when the fast boot option is on GX550';
  const cut = CS.sourceTitle(long, 'www.example.com');
  assert.equal(cut, 'Firmware 1903 shortens start-up times on some boards when the fast boot option…');
  assert.ok(cut.length <= 80);
  // Never mid-word: the text before "…" is a prefix of the title that ends at a word boundary.
  assert.equal(long.charAt(cut.length - 1), ' ');
  // The check-up card's sources use the source's own domain.
  const c = CS.checkupOf({ origin: 'ai', title: 'x', text: 'y.', checkup: { kind: 'bug', sources: [{ sourceId: 's', title: 'Driver notes | Contoso', domain: 'www.contoso.com' }] } });
  assert.equal(c.sources[0].title, 'Driver notes');
});
