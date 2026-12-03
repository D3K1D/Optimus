// node --test ui/tests/   — m9 §21 phase 6, Design System Version 107: cards the AI makes (found: summary, facts, meter, events,
// the sources it looked at), its explanation and its guide in the card (FixPanel explain / guide, Check again), the open
// places (Settings pages and the host's Windows tools), "Why am I seeing this?" hidden on a found card without report evidence;
// then the real app on the fixture (Explain / Show me how, Check again with intent recheck, shell.openTool) and found-ui.js
// in the page. The fixture's checks (caps, dropped sources, the allowlist, opinions) are in fixture-host-parity.test.mjs.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import fs from 'node:fs';
import vm from 'node:vm';
import { createMiniReact, all, text, byClass, button, hasClass } from './mini-react.mjs';
import { startFullApp } from './app-full.mjs';
const require = createRequire(import.meta.url);
const FIX = require('../js/fix-plan.js');
const CS = require('../js/connection-state.js');
const src = (f) => fs.readFileSync(new URL('../js/' + f, import.meta.url), 'utf8');

function load() {
  const R = createMiniReact();
  const window = { React: R.React, OptTool: Object.assign({}, CS, { fixPlan: FIX }), matchMedia: () => ({ matches: false, addEventListener() {} }) };
  window.window = window;
  const ctx = vm.createContext({ window, document: { documentElement: {} }, navigator: { clipboard: { writeText: () => Promise.resolve() } }, console, setTimeout, clearTimeout,
    requestAnimationFrame: () => 0, cancelAnimationFrame() {} });
  for (const f of ['components.js', 'checklist.js', 'commands-ui.js', 'found-ui.js']) vm.runInContext(src(f), ctx, { filename: f });
  return { R, OT: window.OptTool };
}
function mount(name, props) {
  const { R, OT } = load();
  const m = { OT, props, tree: null, render() { m.tree = R.render(() => R.React.createElement(OT[name], m.props)); return m.tree; } };
  m.render();
  return m;
}
const FOUND = { by: 'Claude', summary: 'Your C: drive is nearly full.', next: 'guide',
  facts: [{ label: 'Free', value: '4 GB', tone: 'bad' }, { label: 'Largest folder', value: 'Downloads' }, { label: 'Recycle Bin', value: 'Empty', tone: 'good' }],
  meter: { label: 'Used', value: 236, max: 240, unit: 'GB', mark: 216, markLabel: 'Slows down' },
  eventsTitle: 'Recent', events: [1, 2, 3, 4, 5, 6].map((i) => ({ at: 'Day ' + i, text: 'Low space warning ' + i, tone: i === 1 ? 'bad' : undefined })),
  sources: [{ kind: 'command', label: 'Free space by drive', command: 'Get-PSDrive C', output: 'Used 236 GB' }, { kind: 'scan', label: 'Storage scan', evidenceId: 'ev-1' },
    { kind: 'reading', label: 'Disk reading', output: 'Disk 0: healthy' }] };
const card = (more) => Object.assign({ category: 'storage', text: 'Drive nearly full', aiTag: true, ai: 'Claude', options: ['Ask about this', 'Hide'], onOption() {}, onAsk() {} }, more);

test('a found card: Found by tag (no AI tag), the summary, facts with tones, the meter over its line, a timeline of 4 with Show all, the sources', () => {
  const cites = [];
  const m = mount('InsightCard', card({ found: FOUND, evidence: [], onCite: (id) => cites.push(id) }));
  const t = m.tree;
  assert.equal(text(byClass(t, 'ot-found-tag')[0]), 'Found by Claude');
  assert.equal(byClass(t, 'is-ai').length, 0, 'the plain AI tag gives way to Found by');
  assert.equal(text(byClass(t, 'ot-found-summary')[0]), 'Your C: drive is nearly full.');
  const facts = byClass(t, 'ot-found-fact');
  assert.deepEqual(facts.map((f) => [text(f), hasClass(f, 'is-bad'), hasClass(f, 'is-good')]),
    [['Free4 GB', true, false], ['Largest folderDownloads', false, false], ['Recycle BinEmpty', false, true]]);
  const meter = byClass(t, 'ot-found-meter')[0];
  assert.ok(hasClass(meter, 'is-over'), 'past its line');
  const bar = byClass(meter, 'ot-found-bar')[0];
  assert.equal(bar.props.role, 'img');
  assert.equal(bar.props['aria-label'], 'Used: 236 of 240 GB, Slows down at 216');
  assert.equal(byClass(meter, 'ot-found-mark')[0].props.style.left, '90%');
  assert.equal(text(byClass(meter, 'ot-found-meter-note')[0]), 'Line: Slows down (216 GB)');
  assert.equal(byClass(t, 'ot-found-timeline')[0].children.filter(Boolean).length, 4);
  m.props = Object.assign({}, m.props); click(button(t, 'Show all 6')); m.render();
  assert.equal(byClass(m.tree, 'ot-found-timeline')[0].children.filter(Boolean).length, 6);
  assert.ok(button(m.tree, 'Show fewer'));
  // The sources: closed under "What Claude looked at", then each with its command and output, or a reading's details.
  const disc = byClass(m.tree, 'ot-found-src')[0];
  assert.ok(text(disc).includes('What Claude looked at'));
  click(all(disc).find((n) => n.type === 'button')); m.render();
  const list = byClass(m.tree, 'ot-found-srclist')[0];
  assert.ok(text(list).includes('Free space by drive') && text(list).includes('Storage scan') && text(list).includes('Disk reading'));
  click(button(list, 'Open in report'));
  assert.deepEqual(cites, ['ev-1']);
  assert.ok(all(list).some((n) => n.type === 'button' && text(n).includes('Command and output')));
  assert.ok(all(list).some((n) => n.type === 'button' && text(n).includes('Details')));
});
const click = (b) => { if (!b) throw new Error('no such button'); b.props.onClick({ preventDefault() {}, stopPropagation() {}, target: b, currentTarget: b }); };

test('"Why am I seeing this?" is hidden on a found card without report evidence, and shown when it cites some', () => {
  const why = (t) => all(t).some((n) => n.type === 'button' && text(n).includes('Why am I seeing this?'));
  assert.equal(why(mount('InsightCard', card({ found: FOUND, evidence: [] })).tree), false);
  assert.equal(why(mount('InsightCard', card({ found: FOUND, evidence: [{ id: 'ev-1', display: 'C: 4 GB free' }] })).tree), true);
  assert.equal(why(mount('InsightCard', card({ evidence: [] })).tree), true, 'a card without found keeps it');
});

test('the guide in the card: steps with ticks (just for the user), open buttons by place, Check again, its outcome lines, at most 8 steps', () => {
  const opened = [], again = [];
  const steps = [{ text: 'Open Storage settings', detail: 'Turn on Storage Sense.', open: 'ms-settings:storagesense' }, { text: 'Look at drivers', open: 'device_manager' },
    { text: 'Check the log', open: 'event_viewer' }, { text: 'Look at the disks', open: 'disk_management' }, { text: 'Look at what runs', open: 'task_manager' },
    { text: 'Look at services', open: 'services' }, { text: 'Look at the history', open: 'reliability_monitor' }, { text: 'Restart' }, { text: 'A ninth' }];
  const m = mount('FixPanel', { state: 'guide', ai: 'Claude', guide: { title: 'Free some space', intro: 'About five minutes.', steps, idBase: 'gs-x', onOpen: (i) => opened.push(i) },
    onClose() {}, onCheckAgain: () => again.push(1), checking: false });
  const t = m.tree;
  assert.ok(text(t).includes('Free some space') && text(t).includes('About five minutes.'));
  assert.equal(byClass(t, 'ot-cl-step').length, 8, 'at most 8 steps');
  const labels = byClass(t, 'ot-cl-step').map((s) => (all(s).find((n) => n.type === 'button') ? text(all(s).find((n) => n.type === 'button')) : null));
  assert.deepEqual(labels, ['Open settings', 'Open Device Manager', 'Open Event Viewer', 'Open Disk Management', 'Open Task Manager', 'Open Services', 'Open Reliability Monitor', null]);
  click(button(t, 'Open Device Manager'));
  assert.deepEqual(opened, [1]);
  assert.ok(text(t).includes('0 of 8 done'));
  const box = all(t).find((n) => n.type === 'input' && n.props.type === 'checkbox');
  box.props.onChange({ target: { checked: true } }); m.render();
  assert.ok(text(m.tree).includes('1 of 8 done'));
  assert.ok(hasClass(byClass(m.tree, 'ot-cl-step')[0], 'is-ticked-done'));
  click(button(m.tree, 'Check again'));
  assert.deepEqual(again, [1]);
  m.props = Object.assign({}, m.props, { checking: true }); m.render();
  assert.ok(button(m.tree, 'Looking…').props.disabled);
  m.props = Object.assign({}, m.props, { checking: false, recheck: 'gone' }); m.render();
  assert.ok(text(m.tree).includes('Claude looked again: it’s fixed.'));
  m.props = Object.assign({}, m.props, { recheck: 'still' }); m.render();
  assert.ok(text(m.tree).includes('Claude looked again: it’s still happening.'));
  assert.equal(m.OT.guideOpenLabel('regedit'), null, 'a place off the list has no button word');
});

test('design v108 option order: the pick leads, Explain and Show me how stay together, then Fix for me', () => {
  const row = (options) => all(byClass(mount('InsightCard', card({ found: FOUND, options, fixAvailable: 'yes', onFix() {} })).tree, 'ot-insight-actions')[0])
    .filter((n) => n.type === 'button').map(text).filter((t) => ['Explain', 'Show me how', 'Fix for me'].includes(t));
  assert.deepEqual(row(['Explain', 'Show me how', 'Ask about this', 'Hide']), ['Explain', 'Show me how', 'Fix for me']);
  assert.deepEqual(row(['Show me how', 'Explain', 'Ask about this', 'Hide']), ['Show me how', 'Explain', 'Fix for me']);
  assert.deepEqual(row(['Ask about this', 'Explain', 'Show me how', 'Hide']), ['Fix for me', 'Explain', 'Show me how'], 'next = fix');
  assert.deepEqual(row(['Explain', 'Ask about this', 'Hide']), ['Explain', 'Fix for me']);
});

test('the explanation in the card: paragraphs from the AI, Close, Show me how and Fix for me when offered', () => {
  const got = [];
  const m = mount('FixPanel', { state: 'explain', ai: 'Claude', text: 'It is full.\n\nFree some space.', onClose: () => got.push('close'), onGuide: () => got.push('guide'), onFix: () => got.push('fix') });
  const t = m.tree;
  assert.deepEqual(all(byClass(t, 'ot-explain')[0]).filter((n) => n.type === 'p').map(text), ['It is full.', 'Free some space.']);
  click(button(t, 'Show me how')); click(button(t, 'Fix for me')); click(button(t, 'Close'));
  assert.deepEqual(got, ['guide', 'fix', 'close']);
  const only = mount('FixPanel', { state: 'explain', ai: 'Claude', text: 'x', onClose() {} }).tree;
  assert.equal(button(only, 'Show me how'), null); assert.equal(button(only, 'Fix for me'), null);
});

test('the real app: a found card, Explain and Show me how, a step opening a tool (shell.openTool) and Check again (intent recheck)', async () => {
  const app = await startFullApp();
  // A task: Fix for me on a report card, held, then finished.
  await app.inner.call('fixture.setFixReply', { mode: 'hold' });
  const rcid = app.reportCardId();
  await app.click(button(app.card(rcid), 'Fix for me'));
  await app.until(() => !!app.taskId(), 'the task');
  await app.inner.call('fixture.finishTurn', { taskId: app.taskId() });
  const taskId = app.taskId();
  const tool = (name, args) => app.inner.call('fixture.agentTool', { taskId, tool: name, args });
  const added = await tool('add_card', { title: 'Drive nearly full', why: 'Little space left.', category: 'storage',
    found: { summary: 'Your C: drive is nearly full.', facts: [{ label: 'Free', value: '4 GB', tone: 'bad' }], next: 'explain', sources: [{ label: 'Nope', commandId: 'cmd-00000000deadbeef' }] } });
  assert.equal(added.droppedSources, 1);
  const cid = added.cardId;
  const fu = await app.inner.call('followup.get', { reportId: (await app.inner.call('followup.front', { reportId: (await app.inner.call('agent.get', { taskId })).scope.reportId, cardIds: [cid] })).reportId });
  assert.equal(fu.card.id, cid);
  await tool('explain_card', { cardRef: { cardId: cid }, text: 'It is full.\n\nFree some space.' });
  await tool('guide_card', { cardRef: { cardId: cid }, title: 'Free some space', intro: 'About five minutes.', steps: [{ text: 'Look at what runs', open: 'task_manager' }, { text: 'Open Storage settings', open: 'ms-settings:storagesense' }] });
  await app.until(() => app.card(cid) && button(app.card(cid), 'Explain'), 'the found card with Explain');
  const c = app.card(cid);
  assert.ok(text(c).includes('Found by Claude') && text(c).includes('Your C: drive is nearly full.'));
  assert.equal(all(c).some((n) => n.type === 'button' && text(n).includes('Why am I seeing this?')), false);
  // next = explain (design v108): Explain leads, Show me how right after it, then Fix for me (when offered) and the card's own options.
  const opts = byClass(c, 'ot-approval-actions').length ? [] : all(c).filter((n) => n.type === 'button').map(text);
  assert.equal(opts.find((o) => ['Explain', 'Show me how', 'Fix for me', 'Ignore'].includes(o)), 'Explain', opts.join(' | '));
  assert.equal(opts.indexOf('Show me how'), opts.indexOf('Explain') + 1, opts.join(' | '));
  // The card's own options as on every card (design v108): Ask about this (the field below) and Ignore, not the check-up card's Hide.
  assert.ok(opts.indexOf('Show me how') < opts.indexOf('Ignore'), opts.join(' | '));
  assert.ok(!opts.includes('Hide'), opts.join(' | '));
  await app.click(button(app.card(cid), 'Explain'));
  assert.ok(byClass(app.panel(cid), 'ot-explain')[0], 'the explanation in the card');
  await app.click(button(app.panel(cid), 'Show me how'));
  assert.ok(byClass(app.panel(cid), 'ot-guide-steps')[0], 'the guide in the card');
  let mark = app.calls.length;
  await app.click(button(app.panel(cid), 'Open Task Manager'));
  assert.equal(JSON.stringify(app.after(mark, 'shell.openTool').map((x) => x.params)), JSON.stringify([{ tool: 'task_manager' }]));
  // The fixture is the website: a Settings page only says it would open (the desktop shell opens it).
  mark = app.calls.length;
  await app.click(button(app.panel(cid), 'Open settings'));
  assert.equal(app.after(mark, 'shell.openTool').length, 0);
  // Check again: agent.ask with intent recheck on this card (no text); its answer stays out of the card; the outcome shows in the guide.
  await app.inner.call('fixture.setRecheckReply', { outcome: 'still_happening' });
  mark = app.calls.length;
  await app.click(button(app.panel(cid), 'Check again'));
  const asks = app.after(mark, 'agent.ask');
  assert.equal(asks.length, 1);
  assert.equal(asks[0].params.intent, 'recheck'); assert.equal(asks[0].params.cardId, cid); assert.ok(!('text' in asks[0].params));
  await app.until(() => app.panel(cid) && text(app.panel(cid)).includes('Claude looked again: it’s still happening.'), 'the recheck outcome in the guide');
  assert.equal(byClass(app.card(cid), 'ot-card-reply').length, 0);
  await app.click(button(app.panel(cid), 'Close'));
  assert.equal(app.panel(cid), null, 'closed: the card is as before');
});

test('found-ui.js and found.css are in the page, after commands-ui.js', () => {
  const html = fs.readFileSync(new URL('../index.html', import.meta.url), 'utf8');
  assert.ok(html.indexOf('js/commands-ui.js') < html.indexOf('js/found-ui.js') && html.indexOf('js/found-ui.js') < html.indexOf('js/app-flow.js'));
  assert.ok(html.includes('css/found.css'));
  const css = fs.readFileSync(new URL('../css/found.css', import.meta.url), 'utf8');
  for (const c of ['ot-found-tag', 'ot-found-facts', 'ot-found-meter', 'ot-found-timeline', 'ot-found-srclist', 'ot-explain', 'ot-guide-steps']) assert.ok(css.includes('.' + c), c);
  assert.ok(/@media \(max-width: 420px\)/.test(css), 'the timeline stacks on narrow screens');
});
