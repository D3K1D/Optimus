// node --test ui/tests/   — m9 §20.5 (§19.1) "the first message is never wasted" and §20.2 "a typed yes is a fix request",
// in the real AppFlow on the fixture (app-full.mjs), with the box of Design System v89 (FirstMessage): the scan starts by
// itself after first setup (once), the words typed before or during the scan are kept in the box (the waiting and Saved
// lines, × clears), and once the report exists they go to the chosen AI with its first look in ONE run.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { startFullApp, all, text, byClass, button, hasClass, tick } from './app-full.mjs';

const SCAN_FIN = (e) => e.type === 'scan.finished';
function box(app) { return byClass(app.tree, 'ot-promptbox')[0] || null; }
function input(app) { return byClass(app.tree, 'ot-promptbox-input')[0]; }
function line(app) { const l = byClass(app.tree, 'ot-promptbox-saved')[0]; return l ? text(l) : null; }
// Design v111 A, 14: during a scan the AI's line is inside the scan panel, not under the box.
function hint(app) { const l = byClass(app.tree, 'ot-scanstat-hint')[0]; return l ? text(l) : null; }
function sendBtn(app) { return byClass(app.tree, 'ot-promptbox-send')[0]; }
async function type(app, t) { input(app).props.onChange({ target: { value: t } }); await app.settle(); }
async function enter(app) { box(app).props.onSubmit({ preventDefault() {} }); await app.settle(); }
async function say(app, t) { await type(app, t); await enter(app); }
const scans = (app) => app.calls.filter((c) => c.method === 'scan.start');
const asks = (app) => app.calls.filter((c) => c.method === 'agent.ask');
async function skipSetup(app) {
  await app.until(() => !!button(app.tree, 'Skip for now'), 'the last setup step');
  await app.click(button(app.tree, 'Skip for now'));
  await app.until(() => scans(app).length > 0 && byClass(app.tree, 'ot-promptbox').length > 0, 'the scan started by itself');
}
async function finishScan(app) { app.releaseEvents(); }
// m9 §20.5: the first look is a host intent; the page sends only the user's own words (none: a plain first look).
const LOOK = (ask) => ({ intent: ask.params.intent, text: ask.params.text, cardId: ask.params.cardId });
// The first look's run has ended (its Continue is enabled): nothing of it is left running when the test ends.
const answered = (app) => app.until(() => !!button(app.tree, 'Continue') && !button(app.tree, 'Continue').props.disabled, 'the first look answered');
const fullScanItem = (app) => all(app.tree).find((n) => n.type === 'button' && n.props['data-menu-item'] && text(n).startsWith('Full scan'));

test('first setup ends with no report: the scan starts by itself, once; the scan panel is under the box', async () => {
  const app = await startFullApp({ fresh: 'setup', hold: SCAN_FIN });
  await skipSetup(app);
  await app.settle(200);
  assert.equal(scans(app).length, 1);
  assert.equal(scans(app)[0].params.intent, 'audit.full');
  // Design v111 A: the scan is its own panel under the Ask box (the box is never pushed down); the AI's line is inside it.
  const main = all(app.tree).find((n) => hasClass(n, 'ot-flow-main'));
  const kids = main.children.filter((n) => n && typeof n === 'object');
  const iScan = kids.findIndex((n) => byClass(n, 'ot-scan').length || hasClass(n, 'ot-scan') || text(n).includes('Stop'));
  const iBox = kids.findIndex((n) => hasClass(n, 'ot-promptbox'));
  assert.ok(iBox >= 0 && iScan > iBox, 'the scan panel is under the box');
  assert.equal(input(app).props.placeholder, 'Ask anything');
  assert.equal(line(app), null, 'no hint under the box during a scan');
  assert.equal(hint(app), 'Claude answers after the scan.');
});

test('a scan the user stops is not started again, and a later start with no report shows the empty box', async () => {
  const app = await startFullApp({ fresh: 'setup', hold: SCAN_FIN });
  await skipSetup(app);
  await app.click(button(app.tree, 'Stop'));
  await app.settle(300);
  assert.equal(scans(app).length, 1, 'not restarted');
  const app2 = await startFullApp({ fresh: 'start' });
  await app2.settle(300);
  assert.equal(scans(app2).length, 0, 'a later start does not scan by itself');
  assert.ok(box(app2), 'the empty box');
  assert.equal(input(app2).props.value, '');
});

test('words typed during the scan are kept (Saved line, tick), and go with the first look as ONE run titled with them', async () => {
  const app = await startFullApp({ fresh: 'setup', hold: SCAN_FIN });
  await skipSetup(app);
  await say(app, 'Why is my PC slow when I start it?');
  assert.equal(scans(app).length, 1, 'no second scan');
  assert.equal(input(app).props.value, 'Why is my PC slow when I start it?', 'visible in the box');
  assert.equal(line(app), 'Saved. Claude answers it with the first look.');
  assert.equal(sendBtn(app).props['aria-label'], 'Saved');
  assert.equal(sendBtn(app).props.disabled, true);
  assert.equal(asks(app).length, 0, 'nothing goes to the AI before the report');
  await finishScan(app);
  await app.until(() => asks(app).length > 0, 'the combined ask');
  await app.settle(300);
  assert.equal(asks(app).length, 1, 'one AI run, not two');
  assert.deepEqual(LOOK(asks(app)[0]), { intent: 'first_look', text: 'Why is my PC slow when I start it?', cardId: undefined }, 'exactly one ask: the intent and the plain words');
  // The answer (design v89): its title is the question, with the grey line under it.
  await app.until(() => all(app.tree).some((n) => n.type === 'h2' && text(n) === 'Why is my PC slow when I start it?'), 'the answer titled with the question');
  const sub = byClass(app.tree, 'ot-answer-sub')[0];
  assert.equal(text(sub), 'With Claude’s first look at your PC');
  // It counted as the first look: Continue leads to the page; a later report brings no second first look.
  await app.click(button(app.tree, 'Continue'));
  await app.settle(300);
  assert.equal(box(app) && input(app).props.value, '', 'the box is empty again');
});

test('words typed before the scan start it with their intent and are kept; a pure scan command is not kept', async () => {
  const app = await startFullApp({ fresh: 'start', hold: SCAN_FIN });
  assert.equal(line(app), 'Claude answers after the scan.');
  await say(app, 'make my PC run faster');
  await app.until(() => scans(app).length === 1, 'the scan');
  assert.equal(scans(app)[0].params.text, 'make my PC run faster');
  assert.equal(input(app).props.value, 'make my PC run faster');
  assert.equal(line(app), 'Saved. Claude answers it with the first look.');
  await finishScan(app);
  await app.until(() => asks(app).length > 0, 'the combined ask');
  assert.deepEqual(LOOK(asks(app)[0]), { intent: 'first_look', text: 'make my PC run faster', cardId: undefined });
  await answered(app);

  const b = await startFullApp({ fresh: 'start', hold: SCAN_FIN });
  await say(b, 'begin scan');
  await b.until(() => scans(b).length === 1, 'the scan');
  assert.equal(input(b).props.value, '', 'not kept: the box is empty');
  assert.equal(line(b), null);
  assert.equal(hint(b), 'Claude answers after the scan.');
  await finishScan(b);
  await b.until(() => asks(b).length > 0, 'the plain first look');
  await b.settle(200);
  assert.equal(asks(b).length, 1);
  assert.deepEqual(LOOK(asks(b)[0]), { intent: 'first_look', text: undefined, cardId: undefined }, 'the first look alone: no text');
  await answered(b);
});

test('× removes the kept words; editing and Enter replaces them (one kept message, no queue)', async () => {
  const app = await startFullApp({ fresh: 'setup', hold: SCAN_FIN });
  await skipSetup(app);
  await say(app, 'first words');
  const x = byClass(app.tree, 'ot-promptbox-clear')[0];
  assert.equal(x.props['aria-label'], 'Remove');
  await app.click(x);
  assert.equal(input(app).props.value, '');
  assert.equal(line(app), null);
  assert.equal(hint(app), 'Claude answers after the scan.');
  assert.equal(byClass(app.tree, 'ot-promptbox-clear').length, 0);
  await say(app, 'second words');
  await type(app, 'third words');
  assert.equal(sendBtn(app).props['aria-label'], 'Save', 'edited: the arrow again');
  assert.equal(line(app), null);
  assert.equal(hint(app), 'Claude answers after the scan.');
  await enter(app);
  assert.equal(line(app), 'Saved. Claude answers it with the first look.');
  await finishScan(app);
  await app.until(() => asks(app).length > 0, 'the combined ask');
  await app.settle(200);
  assert.equal(asks(app).length, 1);
  assert.deepEqual(LOOK(asks(app)[0]), { intent: 'first_look', text: 'third words', cardId: undefined });
  await answered(app);
});

test('× before the report: the plain first look runs', async () => {
  const app = await startFullApp({ fresh: 'setup', hold: SCAN_FIN });
  await skipSetup(app);
  await say(app, 'never mind');
  await app.click(byClass(app.tree, 'ot-promptbox-clear')[0]);
  await finishScan(app);
  await app.until(() => asks(app).length > 0, 'the first look');
  assert.deepEqual(LOOK(asks(app)[0]), { intent: 'first_look', text: undefined, cardId: undefined });
  await app.until(() => !!button(app.tree, 'Continue') && !button(app.tree, 'Continue').props.disabled, 'the first look answered');
  assert.ok(all(app.tree).some((n) => n.type === 'h2' && text(n) === 'First look at your PC'), 'nothing kept: the usual title');
  assert.equal(byClass(app.tree, 'ot-answer-sub').length, 0);
});

test('first look already done: kept words are an ordinary question after the rescan', async () => {
  const app = await startFullApp({});   // a report, Claude connected (its first look is not offered at start here)
  // The first look on this report first (Scan → Full scan brings a report; its first look runs with nothing kept).
  app.holdEvents(SCAN_FIN);
  await app.click(button(app.tree, 'Scan'));
  await app.click(fullScanItem(app));
  await app.until(() => scans(app).length === 1, 'the rescan');
  app.releaseEvents();
  await app.until(() => asks(app).length === 1, 'the first look');
  await app.until(() => !!button(app.tree, 'Continue') && !button(app.tree, 'Continue').props.disabled, 'the first look answered');
  await app.click(button(app.tree, 'Continue'));
  await app.settle(200);
  // A second rescan; words typed during it.
  app.holdEvents(SCAN_FIN);
  await app.click(button(app.tree, 'Scan'));
  await app.click(fullScanItem(app));
  await app.until(() => scans(app).length === 2, 'the second rescan');
  await say(app, 'what should I fix first?');
  // design v94 rescan: the first look was done, so the Saved line says it is answered after the scan.
  assert.equal(line(app), 'Saved. Claude answers it after the scan.');
  app.releaseEvents();
  await app.until(() => asks(app).length === 2, 'the kept question');
  assert.equal(asks(app)[1].params.text, 'what should I fix first?', 'an ordinary question');
  await app.settle(200);
  assert.equal(asks(app).length, 2);
});

test('Local only: the words rank the suggestions; words typed during the scan rank them once the report exists', async () => {
  const app = await startFullApp({ fresh: 'start', local: true, hold: SCAN_FIN });
  assert.equal(input(app).props.placeholder, 'What matters most to you?');
  assert.equal(line(app), 'Optimus puts what matches it first.');
  await say(app, 'Gaming');
  await app.until(() => scans(app).length === 1, 'the scan');
  assert.equal(scans(app)[0].params.text, 'Gaming');
  assert.equal(line(app), 'Saved. Optimus puts what matches it first.');
  await type(app, 'Privacy');
  await enter(app);
  const n0 = app.calls.length;
  app.releaseEvents();
  await app.until(() => app.after(n0, 'followup.respond').length > 0, 'the ranking');
  const r = app.after(n0, 'followup.respond')[0].params;
  assert.equal(r.scope, 'report');
  assert.equal(r.text, 'Privacy');
  assert.equal(app.calls.filter((c) => c.method === 'agent.ask' || c.method === 'agent.start').length, 0, 'no AI');
  // The words the scan started with ranked already: not sent again.
  const b = await startFullApp({ fresh: 'start', local: true, hold: SCAN_FIN });
  await say(b, 'Gaming');
  await b.until(() => scans(b).length === 1, 'the scan');
  const m0 = b.calls.length;
  b.releaseEvents();
  await b.until(() => b.after(m0, 'followup.get').length > 0, 'the report');
  await b.settle(300);
  assert.equal(b.after(m0, 'followup.respond').length, 0);
});

test('a failed scan and an AI that is not connected leave the words in the box (no longer kept, nothing sent)', async () => {
  const app = await startFullApp({ fresh: 'setup', hold: SCAN_FIN });
  await skipSetup(app);
  await say(app, 'is my PC safe?');
  const sc = scans(app)[0].result;
  app.emit({ stream: (sc.eventCursor && sc.eventCursor.stream) || 'scan:' + sc.scanId, seq: 1e9, type: 'scan.finished', payload: { status: 'failed', reportId: null } });
  await app.settle(300);
  assert.equal(asks(app).length, 0);
  assert.equal(input(app).props.value, 'is my PC safe?');
  assert.equal(line(app), 'Claude answers after the scan.', 'no Saved line: not kept any more');

  const b = await startFullApp({ fresh: 'setup', hold: SCAN_FIN });
  await skipSetup(b);
  await say(b, 'is my PC safe?');
  await b.inner.call('fixture.setClient', { client: 'claude_code', installed: true, signedIn: false });
  b.resume();   // the app checks Claude Code again: not signed in
  await b.settle(300);
  b.releaseEvents();
  await b.until(() => b.calls.some((c) => c.method === 'followup.get'), 'the report');
  await b.settle(300);
  assert.equal(asks(b).length, 0, 'nothing sent to an AI that is not connected');
  assert.equal(b.calls.filter((c) => c.method === 'agent.start').length, 0);
  assert.equal(input(b).props.value, 'is my PC safe?');
  assert.equal(line(b), null, 'no waiting line once the report is there');
});

test('typedYes: short affirmatives only; "yes but…" and questions are not', () => {
  return startFullApp({ fresh: 'start' }).then((app) => {
    const y = app.OT.typedYes;
    for (const t of ['yes', 'Yes.', 'yes!', 'YES please', 'yeah', 'yep', 'sure', 'ok', 'Okay, do it', 'go ahead', 'Go for it', 'do it', 'Do that for me',
      'fix it', 'fix that for me', 'please do', 'yes, please do it', "let's do it", 'Let’s do it', 'sounds good', 'ok thanks', 'do it now', 'yes do it please'])
      assert.equal(y(t), true, t);
    for (const t of ['', 'no', 'yes?', 'do it?', 'yes but not now', 'yes, but what does it change?', 'ok but later', 'why?', 'please',
      'thanks', 'what would it do', 'do it later', 'yes and also tell me about my GPU', 'not yet', "don't do it", 'go ahead and explain first'])
      assert.equal(y(t), false, t);
    const p = app.OT.pureScanCommand;
    for (const t of ['scan', 'Begin scan', 'start a scan', 'run a full scan now', 'scan my PC', 'Start a new scan.']) assert.equal(p(t), true, t);
    for (const t of ['start a scan and tell me why it lags', 'make my PC run faster', 'scan for viruses please explain']) assert.equal(p(t), false, t);
  });
});

test('a typed yes on a card is a fix request bound to the card; anything else typed there stays a question', async () => {
  const app = await startFullApp({});
  const cid = app.reportCardId();
  const askOn = async (t) => {
    const f = byClass(app.card(cid), 'ot-ask')[0];
    assert.ok(f, 'the card ask field');
    const inp = all(f).find((n) => n.type === 'input');
    inp.props.onChange({ target: { value: t } }); await app.settle();
    const f2 = byClass(app.card(cid), 'ot-ask')[0];
    f2.props.onSubmit({ preventDefault() {} }); await app.settle(200);
  };
  await askOn('what does this mean?');
  await app.until(() => asks(app).length === 1, 'the question');
  assert.equal(asks(app)[0].params.intent, undefined);
  assert.equal(asks(app)[0].params.cardId, cid);
  // Its answer first, then the yes.
  await app.until(() => !app.calls.some((c) => c.method === 'agent.ask' && !c.result && !c.error) && byClass(app.card(cid), 'ot-ask').length > 0, 'the answer');
  await app.settle(800);
  await askOn('Yes, do it');
  await app.until(() => asks(app).length === 2, 'the fix request');
  assert.deepEqual({ intent: asks(app)[1].params.intent, cardId: asks(app)[1].params.cardId, text: asks(app)[1].params.text }, { intent: 'fix', cardId: cid, text: 'Yes, do it' });
  await tick(0);
});

/* ---------- m9 §20.5 after G: the first look is a host intent ---------- */
test('history after a reload: the first look shows the user’s words (never a composed prompt) and keeps its grey line', async () => {
  const app = await startFullApp({ fresh: 'setup', hold: SCAN_FIN });
  await skipSetup(app);
  await say(app, 'Why is my PC slow when I start it?');
  await finishScan(app);
  await app.until(() => asks(app).length > 0, 'the first look');
  await answered(app);
  await app.click(button(app.tree, 'Continue'));
  await app.settle(200);
  await app.reload();
  await app.settle(400);
  // The answer as History has it after the reload: the stored question is the user's words, with intent first_look.
  const hist = await app.inner.call('agent.get', { taskId: app.taskId() });
  const q = (hist.activity || []).filter((e) => e.type === 'agent.question').map((e) => e.payload).find((p) => p && p.intent === 'first_look');
  assert.ok(q, 'agent.question carries intent first_look');
  assert.equal(q.text, 'Why is my PC slow when I start it?');
  const OTx = app.OT, list = OTx.reconcileAnswers([], hist.activity || [], { taskId: app.taskId(), reportId: null });
  const a = list.find((x) => x.firstLook);
  assert.ok(a, 'the reloaded entry is the first look');
  assert.equal(a.q, 'Why is my PC slow when I start it?');
  // Shown on main's answer panel: titled with the words, the grey line under it.
  const panel = OTx.AnswerPanel({ item: Object.assign({}, a, { cites: [] }), ai: 'Claude' });
  assert.ok(JSON.stringify(panel).includes('With Claude’s first look at your PC'));
  assert.ok(!text(app.tree).includes('Look over my latest report'), 'no composed prompt on screen');
});

test('the kept words go to the AI chosen when the report arrives (its save came first), as the first look’s intent', async () => {
  const app = await startFullApp({ fresh: 'setup', hold: SCAN_FIN });
  await skipSetup(app);
  await say(app, 'is my disk healthy?');
  // The AI on the scanning screen cannot be changed (Change is off mid-scan); the choice is read when the report arrives.
  await finishScan(app);
  await app.until(() => asks(app).length > 0, 'the first look');
  const start = app.calls.filter((c) => c.method === 'agent.start').pop();
  assert.equal(start.params.recipientKind, 'claude_code_mcp', 'the chosen AI (app-full.mjs: Claude Code)');
  const iSave = app.calls.map((c) => c.method).lastIndexOf('onboarding.save'), iStart = app.calls.indexOf(start);
  assert.ok(iSave < iStart, 'the save precedes the start');
  assert.deepEqual({ intent: asks(app)[0].params.intent, text: asks(app)[0].params.text, taskId: asks(app)[0].params.taskId },
    { intent: 'first_look', text: 'is my disk healthy?', taskId: start.result.taskId });
  await answered(app);
});
