// The real app (AppFlow and every component it renders, with their own state) on the fixture backend, in node, through
// mini-react.mjs. Shared by the Fix for me tests: the backend is prepared as the host would be (a finished report,
// permissions set, Claude Code connected headless in the app), every call is recorded, and `gate` can hold or answer
// calls the test wants to time.
import assert from 'node:assert/strict';
import { afterEach } from 'node:test';
import { createRequire } from 'node:module';
import fs from 'node:fs';
import vm from 'node:vm';
import { createMiniReact, all, text, byClass, button as rawButton, click, hasClass } from './mini-react.mjs';
const require = createRequire(import.meta.url);
const { createFixtureAdapter } = require('../js/adapter-fixture.js');
const fixture = JSON.parse(fs.readFileSync(new URL('../fixtures/m1-simulated-audit.json', import.meta.url), 'utf8'));
const extras = JSON.parse(fs.readFileSync(new URL('../fixtures/m2-extras.json', import.meta.url), 'utf8'));
const src = (f) => fs.readFileSync(process.env.OT_JS_DIR ? process.env.OT_JS_DIR + '/' + f : new URL('../js/' + f, import.meta.url), 'utf8');   // OT_JS_DIR: another copy (to check a test fails without its fix)
export const tick = (ms = 0) => new Promise((r) => setTimeout(r, ms));
export const key = () => crypto.randomUUID();
const button = rawButton;
export { all, text, byClass, button, click, hasClass };
// Design v89 QuestionCards: every fixture card's text asks something, so the host marks it question and its Yes replaces
// both the card's own change and Fix for me. These tests are about Fix for me and its panel, so by default the deck is
// read as for cards that don't ask (question false); o.questions keeps the host's marks (the question-card tests).
function plainCards(method, r, o) {
  if (o.questions || !r || typeof r !== 'object' || !/^(followup.|finding.)/.test(method)) return r;
  const un = (c) => (c && c.question ? Object.assign({}, c, { question: false }) : c);
  return 'card' in r ? Object.assign({}, r, { card: un(r.card), upcoming: (r.upcoming || []).map(un) }) : r;
}
function memStore() {
  const m = {};
  return { getItem: (k) => (k in m ? m[k] : null), setItem: (k, v) => { m[k] = String(v); }, removeItem: (k) => { delete m[k]; } };
}
const selectors = [];   // what the app looked for in the page (document.querySelector)
export { selectors };
function load(R) {
  const window = {
    React: R.React, OptTool: {}, localStorage: memStore(),
    matchMedia: () => ({ matches: true, addEventListener() {}, removeEventListener() {} }),
    addEventListener() {}, removeEventListener() {}
  };
  const document = { documentElement: { dataset: {}, style: {} }, querySelector: (q) => { selectors.push(q); return null; }, querySelectorAll: () => [], getElementById: () => null,
    addEventListener() {}, removeEventListener() {}, body: { appendChild() {} }, activeElement: null };
  const ctx = vm.createContext({ window, document, navigator: {}, console, crypto, setTimeout, clearTimeout, setInterval, clearInterval,
    requestAnimationFrame: () => 0, cancelAnimationFrame() {} });
  window.window = window;
  for (const f of ['components.js', 'checklist.js', 'commands-ui.js', 'found-ui.js', 'connection-state.js', 'bench.js', 'report-problem.js', 'fix-plan.js', 'removal.js', 'app-flow.js']) vm.runInContext(src(f), ctx, { filename: f });
  return window.OptTool;
}
// o.fresh: no report yet. 'setup' lands on the last setup step (PC specs, Skip for now ends setup); 'start' is a later
// start of the app with setup done and no report. o.local: Local only is the chosen AI.
async function prepared(o) {
  const be = createFixtureAdapter({ fixture, extras, storage: memStore(), timeScale: 0.01 });
  const ob = await be.call('onboarding.get');
  const provider = o.local ? { value: 'local', label: 'Local only' } : { value: 'claude-code', label: 'Claude', kind: 'claude_code_mcp' };
  const patch = o.fresh === 'setup' ? { uses: ['Gaming'], goals: [], provider, step: 'specs' } : { uses: ['Gaming'], inventoryConsent: 'skipped', provider, step: 'complete' };
  await be.call('onboarding.save', { expectedRevision: ob.revision, patch });
  await be.call('fixture.setClient', { client: 'claude_code', installed: true, signedIn: true, registered: 'yes' });
  if (o.fresh) { if (!o.local) await setPermissions(be, o); return be; }
  const fin = new Promise((r) => { const off = be.onEvent((e) => { if (e.type === 'scan.finished') { off(); r(e); } }); });
  await be.call('scan.start', { idempotencyKey: key(), intent: 'audit.full', text: 'Begin scan' });
  await fin;
  if (o.flag) await be.call('fixture.setAdminAvailable', { available: true });
  await setPermissions(be, o);
  return be;
}
async function setPermissions(be, o) {
  const p = await be.call('ai.getPermissions');
  const rec = JSON.parse(JSON.stringify(p.permissions));
  // m9 §21.11 item 11: one change switch (scripts come with it); o.changes 'off' turns it off.
  rec.set = true; rec.do.change = (o.changes || 'fix') !== 'off'; rec.do.admin = !!o.admin;
  await be.call('ai.setPermissions', { idempotencyKey: key(), revision: p.permissions.revision, permissions: rec });
}
// Every app a test started is taken down after the test, passed or failed: its components unmount, so their timers (a
// scan's countdown while scan.finished is held, for example) stop and the test process can end.
const live = new Set();
afterEach(() => { for (const a of live) a.stop(); live.clear(); });
// o: {flag, admin, changes}. gate(method, params) may return a promise to answer the call instead of the fixture (or
// undefined to let it through); events can be held with holdEvents(pred) and let go with releaseEvents().
export async function startFullApp(o = {}) {
  const inner = await prepared(o);
  const calls = [], toasts = [];
  let gate = null, held = [], holdPred = o.hold || null;   // o.hold: events held from the first render on
  const listeners = [], stateListeners = [];
  inner.onState((st, info) => stateListeners.forEach((f) => f(st, info)));
  inner.onEvent((ev) => {
    if (holdPred && holdPred(ev)) { held.push(ev); return; }
    listeners.forEach((f) => f(ev));
  });
  const backend = {
    kind: 'fixture', state: () => inner.state(), detail: () => (inner.detail ? inner.detail() : null),
    onEvent: (f) => { listeners.push(f); return () => { const i = listeners.indexOf(f); if (i >= 0) listeners.splice(i, 1); }; },
    onState: (f) => { stateListeners.push(f); return () => { const i = stateListeners.indexOf(f); if (i >= 0) stateListeners.splice(i, 1); }; },
    call(method, params) {
      const rec = { method, params: params || {} };
      calls.push(rec);
      const g = gate && gate(method, params, () => inner.call(method, params));
      const p = (g || inner.call(method, params)).then((r) => plainCards(method, r, o));
      return p.then((r) => { rec.result = r; return r; }, (e) => { rec.error = e; throw e; });
    }
  };
  let R = createMiniReact(), OT = load(R);
  const roots = [R];
  let tree = null;
  const renderOnce = () => {
    tree = R.render(() => R.React.createElement(OT.AppFlow, { backend }));
    const t = byClass(tree, 'ot-toast')[0];
    if (t && toasts[toasts.length - 1] !== text(t)) toasts.push(text(t));
  };
  async function settle(ms = 100) {
    const end = Date.now() + ms;
    renderOnce();
    do { await tick(2); if (R.dirty) renderOnce(); } while (Date.now() < end || R.dirty);
  }
  const app = {
    inner, calls, toasts, OT, settle,
    get tree() { return tree; },
    set gate(g) { gate = g; },
    holdEvents(pred) { holdPred = pred; },
    // The shell reconnected to the host (the app re-reads its snapshots).
    resume() { stateListeners.forEach((f) => f(inner.state(), { resumed: true, detail: null })); },
    // An event as the host would send it, straight to the app.
    emit(ev) { listeners.forEach((f) => f(Object.assign({ seq: null, at: new Date().toISOString() }, ev))); },
    releaseEvents() { holdPred = null; const h = held; held = []; h.forEach((ev) => listeners.forEach((f) => f(ev))); },
    after(i, method) { return calls.slice(i).filter((c) => c.method === method); },
    cards() { return all(tree).filter((n) => n.props && n.props['data-card']); },
    card(cid) { return all(tree).find((n) => n.props && n.props['data-card'] === cid) || null; },
    reportCardId() {
      const c = app.cards().find((n) => !text(n).includes('AI check-up') && !all(n).some((x) => hasClass(x, 'is-ai')));
      return c ? c.props['data-card'] : null;
    },
    panel(cid) { const c = app.card(cid); return c ? byClass(c, 'ot-fixpanel')[0] || null : null; },
    side() { return all(tree).find((n) => hasClass(n, 'ot-checks-side')) || null; },
    taskId() { const s = calls.filter((c) => c.method === 'agent.start' && c.result).pop(); return s ? s.result.taskId : null; },
    async until(pred, what, ms = 4000) {
      const end = Date.now() + ms;
      while (Date.now() < end) { await settle(15); if (pred()) return; }
      assert.fail('timed out waiting for ' + what);
    },
    async click(b) { click(b); await settle(); },
    // The window reloaded: a fresh AppFlow (new page state, empty storage) on the same host; the old page hears nothing more.
    async reload() {
      listeners.length = 0; stateListeners.length = 0;
      R = createMiniReact(); roots.push(R); OT = load(R); app.OT = OT;
      await settle(200);
    },
    // Unmounts every page this app rendered (effect cleanups run) and drops held events; the page hears nothing more.
    stop() { listeners.length = 0; stateListeners.length = 0; held = []; for (const r of roots) r.render(() => null); }
  };
  live.add(app);
  if (o.fresh) { await app.settle(300); return app; }
  // Claude Code chosen and signed in (headless in the app): the deck with Fix for me on its cards.
  await app.until(() => !!app.reportCardId() && !!button(app.card(app.reportCardId()), 'Fix for me'), 'the deck with Fix for me');
  return app;
}
