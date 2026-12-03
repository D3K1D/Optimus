// node --test ui/tests/   — m9 §20.8 card motion (Design System v96 CardStage): the opened card takes the card area while
// the others slide aside and fade; closing brings them back; reduced motion is a plain switch; focus moves into the
// opened card and back to what opened it. CardStage on a small fake DOM (its timings and motions), then the real app on
// the fixture (the deck is a CardStage; open a card, close it; app-full runs with reduced motion).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import fs from 'node:fs';
import vm from 'node:vm';
import { startFullApp, all, byClass, hasClass, button, text } from './app-full.mjs';
const require = createRequire(import.meta.url);
const FIX = require('../js/fix-plan.js');
const CS = require('../js/connection-state.js');
const plain = (x) => (x === undefined ? x : JSON.parse(JSON.stringify(x)));   // objects from the vm realm
const eq = (a, b, m) => assert.deepEqual(plain(a), b, m), neq = (a, b, m) => assert.notDeepEqual(plain(a), b, m);

/* ---------- CardStage on a fake DOM ---------- */
// One component instance with persistent hooks; host elements stay a tree; the test attaches the ref and runs effects.
function harness(reduce, o = {}) {
  let hooks = [], i = 0, effects = [], dirty = false;
  const toArray = (c) => { const out = []; (function f(x) { if (x == null || typeof x === 'boolean') return; if (Array.isArray(x)) { x.forEach(f); return; } out.push(x.key != null ? Object.assign({}, x, { key: '.$' + x.key }) : x); })(c); return out; };
  const React = {
    createElement(type, props, ...ch) { const p = Object.assign({}, props); const key = p.key == null ? null : String(p.key); delete p.key; if (ch.length) p.children = ch.length === 1 ? ch[0] : ch; return { type, props: p, key }; },
    Children: { toArray },
    useRef(v) { const k = i++; if (!(k in hooks)) hooks[k] = { current: v === undefined ? null : v }; return hooks[k]; },
    useState(v) { const k = i++; if (!(k in hooks)) hooks[k] = { v }; const s = hooks[k]; s.set = s.set || ((n) => { const nx = typeof n === 'function' ? n(s.v) : n; if (nx !== s.v) { s.v = nx; dirty = true; } }); return [s.v, s.set]; },
    useEffect(fn, deps) { const k = i++; const s = hooks[k] || (hooks[k] = {}); if (s.ran && deps) return; s.ran = true; effects.push(fn); },
    useLayoutEffect(fn) { i++; effects.push(fn); },
    useMemo: (f) => f(), useCallback: (f) => f, useId: () => 'id', Fragment: 'fragment'
  };
  const window = { React, OptTool: Object.assign({}, CS, { fixPlan: FIX }), matchMedia: () => ({ matches: reduce, addEventListener() {} }), addEventListener() {}, removeEventListener() {} };
  // A fake clock (the height hold sets no timers since v103) (setTimeout / clearTimeout inside components.js); moved on by clock.tick(ms).
  const clock = { now: 0, timers: [], seq: 0 };
  clock.set = (fn, ms) => { const id = ++clock.seq; clock.timers.push({ id, at: clock.now + (ms || 0), fn }); return id; };
  clock.clear = (id) => { clock.timers = clock.timers.filter((t) => t.id !== id); };
  clock.tick = (ms) => { const end = clock.now + ms; for (;;) { const due = clock.timers.filter((t) => t.at <= end).sort((a, b) => a.at - b.at)[0]; if (!due) break; clock.timers = clock.timers.filter((t) => t !== due); clock.now = due.at; due.fn(); } clock.now = end; };
  const ctx = vm.createContext({ window, document: { documentElement: {} }, navigator: {}, console, setTimeout: clock.set, clearTimeout: clock.clear, requestAnimationFrame: () => 0, cancelAnimationFrame() {} });
  vm.runInContext(fs.readFileSync(new URL('../js/components.js', import.meta.url), 'utf8'), ctx);
  const OT = window.OptTool;

  // The page: three cards in a row (or a column), each slot with a card, its title and two buttons in it.
  // o.keepDisplay: the renderer leaves display:none in place on close (CardStage must show the cards itself before measuring).
  const doc = { body: { tag: 'body' }, activeElement: null, defaultView: { innerHeight: 800 } };
  doc.activeElement = doc.body;
  const anims = [], log = [];
  function mkEl(key) {
    const el = { key, dataset: { key }, style: {}, attrs: {}, running: [], tag: 'slot' };
    const node = (tag, extra) => { const n = Object.assign({ tag, attrs: {}, parent: el, isConnected: true, disabled: false, textContent: '' }, extra);
      n.hasAttribute = (a) => a in n.attrs; n.setAttribute = (a, v) => { n.attrs[a] = String(v); };
      n.getClientRects = () => (el.style.display === 'none' ? [] : [1]);
      n.matches = (sel) => tag === 'button' && /button/.test(sel); n.closest = (sel) => (sel === '.ot-stage-slot' ? el : n.matches(sel) ? n : null);
      n.focus = (opt) => { log.push('focus ' + key + ' ' + tag + (opt && opt.preventScroll ? ' preventScroll' : '')); doc.activeElement = n; };
      return n; };
    el.card = node('card'); el.title = node('title');
    el.btn = node('button', { textContent: 'Preview change' }); el.btn2 = node('button', { textContent: 'Ask about this' });
    el.firstElementChild = el.card;
    el.querySelector = (sel) => (sel === '.ot-insight-claim' ? el.title : /^button/.test(sel) ? el.btn : null);
    el.querySelectorAll = (sel) => (sel === 'button' ? [el.btn, el.btn2] : []);
    el.setAttribute = (n, v) => { el.attrs[n] = String(v); }; el.removeAttribute = (n) => { delete el.attrs[n]; }; el.hasAttribute = (n) => n in el.attrs;
    el.contains = (n) => [el.card, el.title, el.btn, el.btn2].includes(n);
    el.getAnimations = () => el.running;
    el.animate = (frames, opts) => { const a = { el: key, frames, opts, onfinish: null, cancel() { el.running = el.running.filter((x) => x !== a); } }; anims.push(a); el.running.push(a); log.push('animate ' + key); return a; };
    el.scrollIntoView = (opt) => { log.push('scroll ' + key + ' ' + JSON.stringify(opt)); };
    return el;
  }
  const els = {};
  let layout = 'row', openKey = null, tree = null, boxTop = 50;
  function rect(el, order) {
    if (el.style.display === 'none') return { left: 0, top: 0, width: 0, height: 0 };
    if (el.style.position === 'absolute') return { left: parseFloat(el.style.left), top: parseFloat(el.style.top), width: parseFloat(el.style.width), height: 180 };
    if (el.key === openKey) return { left: 0, top: 0, width: layout === 'row' ? 1052 : 343, height: 400 };
    const n = order.filter((k) => k !== openKey && els[k].style.position !== 'absolute' && els[k].style.display !== 'none').indexOf(el.key) + (openKey ? 1 : 0);
    return layout === 'row' ? { left: n * 356, top: 0, width: 340, height: 180 } : { left: 0, top: n * 400, width: 343, height: 380 };
  }
  // The card area is as tall as its lowest card still in the layout, or its min-height (v103 hold) when that is taller.
  const natural = () => Math.max(0, ...box.children.filter((el) => el.style.display !== 'none' && el.style.position !== 'absolute' && el.getBoundingClientRect).map((el) => el.getBoundingClientRect().bottom - boxTop));
  const boxHeight = () => Math.max(natural(), parseFloat(box.style.minHeight) || 0);
  const box = { ownerDocument: doc, children: [], style: {}, animate() {}, getBoundingClientRect: () => ({ left: 100, top: boxTop, width: 1052, height: boxHeight(), bottom: boxTop + boxHeight() }),
    contains: (n) => box.children.some((el) => el === n || el.contains(n)), scrolled: null, scrollIntoView(o) { box.scrolled = o; } };
  function render(props) {
    openKey = props.openKey == null ? null : props.openKey;
    do {
      dirty = false; i = 0; effects = [];
      tree = OT.CardStage(props);
      const order = tree.props.children.map((s) => s.key);
      box.children = order.map((k) => els[k] || (els[k] = mkEl(k)));
      tree.props.children.forEach((s) => {
        const el = els[s.key];
        if (s.props.style && s.props.style.display === 'none') el.style.display = 'none';
        else if (s.props.style && !o.keepDisplay) delete el.style.display;
        el.attrs['aria-hidden'] = s.props['aria-hidden'];
        el.getBoundingClientRect = () => { const r = rect(el, order); return { left: r.left + 100, top: r.top + boxTop, width: r.width, bottom: r.top + boxTop + r.height }; };
      });
      tree.props.ref.current = box;
      effects.forEach((f) => f());
    } while (dirty);
    return tree;
  }
  const kids = (keys) => keys.map((k) => React.createElement('div', { key: k }, k));
  // What Tab can reach, in order: a card's button unless its slot is out of the layout or inert.
  const tabOrder = () => box.children.filter((el) => el.style.display !== 'none' && !el.hasAttribute('inert')).map((el) => el.key);
  return { render, kids, els, anims, doc, box, log, tabOrder, clock, natural, boxHeight, column() { layout = 'column'; }, top(t) { boxTop = t; },
    slot: (k) => tree.props.children.find((s) => s.key === k), get tree() { return tree; } };
}

test('CardStage: open — the card grows into the area (280 ms), the others fade 24 px aside (180 ms) and leave the layout', () => {
  const s = harness(false), keys = ['a', 'b', 'c'];
  s.render({ openKey: null, children: s.kids(keys) });
  assert.equal(s.anims.length, 0, 'nothing moves on the first render');
  assert.ok(!hasClass(s.tree, 'is-open'));
  s.render({ openKey: 'b', children: s.kids(keys) });
  assert.ok(hasClass(s.tree, 'ot-stage') && hasClass(s.tree, 'is-open'));
  assert.ok(hasClass(s.slot('b'), 'is-open') && !hasClass(s.slot('a'), 'is-open'));
  const open = s.anims.find((a) => a.el === 'b');
  assert.equal(open.opts.duration, 280); assert.equal(open.opts.easing, 'cubic-bezier(.2,.8,.2,1)');
  assert.equal(open.frames[0].transform, 'translate(356px,0px)'); assert.equal(open.frames[0].width, '340px'); assert.equal(open.frames[1].width, '1052px');
  const a = s.anims.find((x) => x.el === 'a'), c = s.anims.find((x) => x.el === 'c');
  eq(a.frames[1], { opacity: 0, transform: 'translateX(-24px)' }, 'left of it: slides left');
  eq(c.frames[1], { opacity: 0, transform: 'translateX(24px)' }, 'right of it: slides right');
  eq([a.opts.duration, a.opts.easing, a.opts.fill], [180, 'ease-in', 'forwards']);
  assert.equal(s.els.a.style.position, 'absolute', 'lifted out of the layout where it was');
  assert.equal(s.slot('a').props['aria-hidden'], true); assert.equal(s.slot('b').props['aria-hidden'], undefined);
  assert.notEqual(s.els.a.style.display, 'none', 'still fading');
  a.onfinish(); c.onfinish();
  s.render({ openKey: 'b', children: s.kids(keys) });
  eq(s.slot('a').props.style, { display: 'none' }, 'gone after the fade: nothing in it is focusable');
  eq(s.slot('c').props.style, { display: 'none' });
});

test('CardStage: close — the card shrinks back (240 ms), the others fade back in (220 ms) 30 ms apart from their side', () => {
  const s = harness(false), keys = ['a', 'b', 'c'];
  s.render({ openKey: null, children: s.kids(keys) });
  s.render({ openKey: 'b', children: s.kids(keys) });
  s.anims.filter((x) => x.el !== 'b').forEach((x) => x.onfinish());
  s.render({ openKey: 'b', children: s.kids(keys) });
  s.anims.length = 0;
  s.render({ openKey: null, children: s.kids(keys) });
  assert.ok(!hasClass(s.tree, 'is-open'));
  keys.forEach((k) => { eq(s.slot(k).props.style, {}); assert.equal(s.slot(k).props['aria-hidden'], undefined); assert.equal(s.els[k].style.position, ''); });
  const back = s.anims.find((x) => x.el === 'b');
  assert.equal(back.opts.duration, 240); assert.equal(back.frames[0].width, '1052px'); assert.equal(back.frames[1].width, '340px');
  const a = s.anims.find((x) => x.el === 'a'), c = s.anims.find((x) => x.el === 'c');
  eq(a.frames[0], { opacity: 0, transform: 'translateX(-24px)' }); eq(c.frames[0], { opacity: 0, transform: 'translateX(24px)' });
  eq([a.opts.duration, a.opts.easing, a.opts.fill, a.opts.delay, c.opts.delay], [220, 'ease-out', 'backwards', 0, 30]);
});

test('CardStage: one column (phone) — the others slide 16 px up or down; the area scrolls into view when its top is above the screen', () => {
  const s = harness(false), keys = ['a', 'b', 'c'];
  s.column(); s.box.getBoundingClientRect = () => ({ left: 16, top: -120, width: 343 });
  s.render({ openKey: null, children: s.kids(keys) });
  s.render({ openKey: 'b', children: s.kids(keys) });
  eq(s.anims.find((x) => x.el === 'a').frames[1].transform, 'translateY(-16px)');
  eq(s.anims.find((x) => x.el === 'c').frames[1].transform, 'translateY(16px)');
  eq(s.box.scrolled, { block: 'start', behavior: 'smooth' });
});

test('CardStage: reduced motion — a plain switch: no animation, the others out of the layout at once, back at once', () => {
  const s = harness(true), keys = ['a', 'b', 'c'];
  s.render({ openKey: null, children: s.kids(keys) });
  s.render({ openKey: 'b', children: s.kids(keys) });
  assert.equal(s.anims.length, 0);
  eq(s.slot('a').props.style, { display: 'none' }); eq(s.slot('c').props.style, { display: 'none' });
  assert.equal(s.els.a.style.position, undefined, 'never lifted');
  s.render({ openKey: null, children: s.kids(keys) });
  assert.equal(s.anims.length, 0);
  keys.forEach((k) => eq(s.slot(k).props.style, {}));
});

test('CardStage (v97): focus moves to the opened card’s title; on close back to the button that opened it, else its first button', () => {
  const keys = ['a', 'b', 'c'];
  // Opened by a click on the card itself: the title takes focus (tabindex -1, no scroll); on close the card's first button.
  let s = harness(false);
  s.render({ openKey: null, children: s.kids(keys) });
  s.render({ openKey: 'b', children: s.kids(keys) });
  assert.equal(s.doc.activeElement, s.els.b.title); assert.equal(s.els.b.title.attrs.tabindex, '-1');
  assert.ok(s.log.includes('focus b title preventScroll'));
  s.doc.activeElement = s.doc.body;   // Collapse is gone with the open card
  s.render({ openKey: null, children: s.kids(keys) });
  assert.equal(s.doc.activeElement, s.els.b.btn, 'no opener remembered: the first button');
  // Opened from a button (focused, then pressed): back to that button on close.
  s = harness(true);
  s.render({ openKey: null, children: s.kids(keys) });
  s.tree.props.onFocus({ target: s.els.b.btn2 }); s.doc.activeElement = s.els.b.btn2;
  s.render({ openKey: 'b', children: s.kids(keys) });
  assert.equal(s.doc.activeElement, s.els.b.title, 'the title, even when opened from a button');
  s.doc.activeElement = s.doc.body;
  s.render({ openKey: null, children: s.kids(keys) });
  assert.equal(s.doc.activeElement, s.els.b.btn2);
  // The opener was re-rendered (a new button with the same label): found again by card and label.
  s = harness(true);
  s.render({ openKey: null, children: s.kids(keys) });
  s.tree.props.onClickCapture({ target: s.els.c.btn2 });
  s.render({ openKey: 'c', children: s.kids(keys) });
  const old = s.els.c.btn2; old.isConnected = false;
  s.els.c.btn2 = Object.assign({}, old, { isConnected: true, focus() { s.doc.activeElement = s.els.c.btn2; } });
  s.doc.activeElement = s.doc.body;
  s.render({ openKey: null, children: s.kids(keys) });
  assert.equal(s.doc.activeElement, s.els.c.btn2);
  // Typing in the card's Ask field (which opens it) keeps focus; focus elsewhere on the page is left alone.
  s = harness(false);
  s.render({ openKey: null, children: s.kids(keys) });
  const field = { tagName: 'INPUT' }; s.els.a.contains = ((c) => (n) => n === field || c(n))(s.els.a.contains);
  s.doc.activeElement = field;
  s.render({ openKey: 'a', children: s.kids(keys) });
  assert.equal(s.doc.activeElement, field);
  s = harness(false);
  s.render({ openKey: null, children: s.kids(keys) });
  const elsewhere = { tag: 'prompt' }; s.doc.activeElement = elsewhere;
  s.render({ openKey: 'c', children: s.kids(keys) });
  assert.equal(s.doc.activeElement, elsewhere);
});

test('CardStage (v97): phone, closing — scroll back to the card only when its final place is not fully on screen, focus first', () => {
  const keys = ['a', 'b', 'c'];
  // Third card opened from far down; on close its place (top 800 + area top) is below the screen: scroll, smooth, nearest.
  let s = harness(false); s.column();
  s.render({ openKey: null, children: s.kids(keys) });
  s.render({ openKey: 'c', children: s.kids(keys) });
  s.anims.filter((x) => x.el !== 'c').forEach((x) => x.onfinish());
  s.render({ openKey: 'c', children: s.kids(keys) });
  s.log.length = 0; s.anims.length = 0; s.doc.activeElement = s.doc.body;
  s.render({ openKey: null, children: s.kids(keys) });
  eq(s.log.slice(0, 2), ['focus c button preventScroll', 'scroll c {"block":"nearest","behavior":"smooth"}'], 'focus first (no scroll of its own), then the scroll');
  // In the same pass as the shrink, just before it starts (scrollIntoView would otherwise read the card's moved box).
  assert.ok(s.log.indexOf('animate c') > 1 && s.anims.some((x) => x.el === 'c' && x.opts.duration === 240));
  // Its place fully on screen (first card): no scroll.
  s = harness(false); s.column();
  s.render({ openKey: null, children: s.kids(keys) });
  s.render({ openKey: 'a', children: s.kids(keys) });
  s.log.length = 0; s.doc.activeElement = s.doc.body;
  s.render({ openKey: null, children: s.kids(keys) });
  assert.ok(!s.log.some((l) => l.startsWith('scroll')), 'fully on screen: the page stays');
  // Above the screen: scroll too; reduced motion: instant.
  s = harness(true); s.column(); s.top(-500);
  s.render({ openKey: null, children: s.kids(keys) });
  s.render({ openKey: 'a', children: s.kids(keys) });
  s.log.length = 0;
  s.render({ openKey: null, children: s.kids(keys) });
  assert.ok(s.log.includes('scroll a {"block":"nearest","behavior":"auto"}'));
});

test('CardStage (v97): on close the hidden cards are shown again before measuring — the shrink and the scroll use the real final place', () => {
  // The renderer leaves display:none on the others: CardStage clears it itself first.
  const s = harness(false, { keepDisplay: true }), keys = ['a', 'b', 'c']; s.column();
  s.render({ openKey: null, children: s.kids(keys) });
  s.render({ openKey: 'c', children: s.kids(keys) });
  s.anims.filter((x) => x.el !== 'c').forEach((x) => x.onfinish());
  s.render({ openKey: 'c', children: s.kids(keys) });
  assert.equal(s.els.a.style.display, 'none');
  s.anims.length = 0; s.log.length = 0;
  s.render({ openKey: null, children: s.kids(keys) });
  assert.equal(s.els.a.style.display, '', 'shown again');
  const back = s.anims.find((x) => x.el === 'c');
  assert.equal(back.frames[0].transform, 'translate(0px,-800px)', 'from the top of the area down to its real place (third, 800 px)');
  assert.ok(s.log.some((l) => l.startsWith('scroll c')), 'its real place is below the screen');
});
test('CardStage: a card added while one is open stays out of the layout; nothing to move from: the others simply leave', () => {
  const s = harness(false);
  s.render({ openKey: null, children: s.kids(['a', 'b']) });
  s.render({ openKey: 'a', children: s.kids(['a', 'b']) });
  s.anims.filter((x) => x.el === 'b').forEach((x) => x.onfinish());
  s.render({ openKey: 'a', children: s.kids(['n', 'a', 'b']) });
  eq(s.slot('n').props.style, { display: 'none' }); assert.equal(s.slot('n').props['aria-hidden'], true);
  // A card opened that was not on screen before (nothing measured for it): no motion, the others leave at once.
  const t = harness(false);
  t.render({ openKey: null, children: t.kids(['a', 'b']) });
  t.render({ openKey: 'x', children: t.kids(['x', 'a', 'b']) });
  assert.equal(t.anims.length, 0);
  eq(t.slot('a').props.style, { display: 'none' });
});

/* ---------- The real app on the fixture ---------- */
test('app: the deck is a CardStage — open a card: it takes the area and the others leave; Collapse: they come back (reduced motion)', async () => {
  const app = await startFullApp();
  const stage = () => all(app.tree).find((n) => hasClass(n, 'ot-cards')) || null;
  const slots = () => (stage() ? stage().children.filter((n) => hasClass(n, 'ot-stage-slot')) : []);
  assert.ok(hasClass(stage(), 'ot-stage'), 'the deck is the stage');
  assert.ok(slots().length >= 2, 'more than one card on the fixture');
  assert.ok(!hasClass(stage(), 'is-open') && !hasClass(stage(), 'has-open'));
  slots().forEach((s) => { assert.equal(s.props['aria-hidden'], undefined); neq(s.props.style, { display: 'none' }); });
  // A click on the second card (not on a control) opens it.
  const cid = slots()[1].props['data-key'];
  const card = app.card(cid);
  card.props.onClick({ target: card, currentTarget: card, preventDefault() {}, stopPropagation() {} });
  await app.settle();
  assert.ok(hasClass(stage(), 'is-open'));
  const open = slots().filter((s) => hasClass(s, 'is-open'));
  assert.equal(open.length, 1); assert.equal(open[0].props['data-key'], cid);
  assert.ok(byClass(open[0], 'ot-insight').some((n) => hasClass(n, 'is-open')), 'the card itself is the open card (full content)');
  slots().filter((s) => s !== open[0]).forEach((s) => {
    assert.equal(s.props['aria-hidden'], true);
    eq(s.props.style, { display: 'none' }, 'reduced motion: out of the layout at once');
  });
  // Collapse brings the others back.
  await app.click(button(app.card(cid), 'Collapse') || all(app.card(cid)).find((n) => n.type === 'button' && n.props['aria-label'] === 'Collapse'));
  assert.ok(!hasClass(stage(), 'is-open'));
  slots().forEach((s) => { assert.equal(s.props['aria-hidden'], undefined); eq(s.props.style, {}); assert.ok(!hasClass(s, 'is-open')); });
  assert.ok(text(stage()).length > 0);
});

test('CardStage: fading cards are inert from the start of the fade until fully back in — Tab cannot land in them', () => {
  const s = harness(false), keys = ['a', 'b', 'c'], inert = (k) => s.els[k].hasAttribute('inert');
  s.render({ openKey: null, children: s.kids(keys) });
  eq(s.tabOrder(), keys);
  s.render({ openKey: 'b', children: s.kids(keys) });
  assert.ok(inert('a') && inert('c') && !inert('b'), 'inert as soon as they start fading away');
  assert.notEqual(s.els.a.style.display, 'none', 'still fading (visible)');
  eq(s.tabOrder(), ['b'], 'Tab skips the buttons in the fading cards');
  s.anims.filter((x) => x.el !== 'b').forEach((x) => x.onfinish());
  s.render({ openKey: 'b', children: s.kids(keys) });
  assert.ok(inert('a') && inert('c'), 'still inert while hidden');
  s.anims.length = 0;
  s.render({ openKey: null, children: s.kids(keys) });
  assert.ok(inert('a') && inert('c'), 'still inert while fading back in');
  eq(s.tabOrder(), ['b']);
  s.anims.filter((x) => x.el === 'a').forEach((x) => x.onfinish());
  assert.ok(!inert('a') && inert('c'), 'each card leaves inert when it is fully back');
  s.anims.filter((x) => x.el === 'c').forEach((x) => x.onfinish());
  eq(s.tabOrder(), keys);
  // Opened again before the others were back: a late end of the fade-in does not lift inert.
  s.render({ openKey: 'a', children: s.kids(keys) });
  s.anims.length = 0;
  s.render({ openKey: null, children: s.kids(keys) });
  const late = s.anims.filter((x) => x.el === 'b');
  s.render({ openKey: 'c', children: s.kids(keys) });
  late.forEach((x) => x.onfinish());
  assert.ok(inert('b') && inert('a') && !inert('c'));
});

test('CardStage: reduced motion — inert while hidden, lifted at once on close', () => {
  const s = harness(true), keys = ['a', 'b', 'c'];
  s.render({ openKey: null, children: s.kids(keys) });
  s.render({ openKey: 'a', children: s.kids(keys) });
  assert.ok(s.els.b.hasAttribute('inert') && s.els.c.hasAttribute('inert') && !s.els.a.hasAttribute('inert'));
  eq(s.tabOrder(), ['a']);
  s.render({ openKey: null, children: s.kids(keys) });
  keys.forEach((k) => assert.ok(!s.els[k].hasAttribute('inert')));
  eq(s.tabOrder(), keys);
});

/* ---------- v103: the card area keeps its height from before opening until the card closes ---------- */
// Phone, one column: three cards 380 px tall, 20 px apart (the area 1180 px); the open card is 400 px.
function phoneOpen(reduce, key = 'c') {
  const s = harness(reduce), keys = ['a', 'b', 'c']; s.column();
  s.render({ openKey: null, children: s.kids(keys) });
  assert.equal(s.boxHeight(), 1180);
  s.render({ openKey: key, children: s.kids(keys) });
  return { s, keys };
}
const settleFades = (s, keys, open) => { s.anims.filter((x) => x.el !== open && x.onfinish).forEach((x) => x.onfinish()); s.render({ openKey: open, children: s.kids(keys) }); };

test('CardStage (v103): open — the area keeps its height from before opening for as long as the card is open; no release, no timers', () => {
  const { s, keys } = phoneOpen(false);
  assert.equal(s.box.style.minHeight, '1180px', 'held at the height measured before opening');
  assert.equal(s.natural(), 400, 'the others already left the layout');
  assert.equal(s.boxHeight(), 1180, 'the page does not get shorter');
  assert.ok(!s.box.style.transition, 'nothing animates the height');
  assert.equal(s.clock.timers.length, 0, 'no release is scheduled');
  settleFades(s, keys, 'c');
  eq(s.slot('a').props.style, { display: 'none' });
  s.clock.tick(5000);
  s.render({ openKey: 'c', children: s.kids(keys) });
  assert.equal(s.box.style.minHeight, '1180px', 'still held long after the card has settled');
  assert.equal(s.boxHeight(), 1180);
  assert.ok(!s.box.style.transition);
});

test('CardStage (v103): an area that is taller with the card open — the hold never clips the open card', () => {
  const s = harness(false), keys = ['a', 'b', 'c'];
  s.render({ openKey: null, children: s.kids(keys) });
  s.render({ openKey: 'b', children: s.kids(keys) });
  assert.equal(s.box.style.minHeight, '180px');
  assert.equal(s.boxHeight(), 400, 'the open card sets the height');
});

test('CardStage (v103): reduced motion — no hold, the area changes at once', () => {
  const { s, keys } = phoneOpen(true);
  assert.ok(!s.box.style.minHeight);
  assert.equal(s.boxHeight(), 400);
  s.render({ openKey: null, children: s.kids(keys) });
  assert.ok(!s.box.style.minHeight);
  assert.equal(s.boxHeight(), 1180);
});

test('CardStage (v103): close — the hold is let go before the hidden cards are shown and measured; scroll, then shrink, as built', () => {
  const { s, keys } = phoneOpen(false);
  settleFades(s, keys, 'c');
  s.clock.tick(3000);
  // The page sees the hold go before anything is measured or scrolled.
  const seen = [];
  const rect = s.box.getBoundingClientRect; s.box.getBoundingClientRect = () => { seen.push(s.box.style.minHeight); return rect(); };
  s.anims.length = 0; s.log.length = 0; s.doc.activeElement = s.doc.body;
  s.render({ openKey: null, children: s.kids(keys) });
  assert.ok(seen.length > 0 && seen.every((m) => m === ''), 'no held height while measuring');
  assert.equal(s.box.style.minHeight, '');
  assert.equal(s.boxHeight(), 1180, 'the others fill the area again');
  eq(s.log.slice(0, 2), ['focus c button preventScroll', 'scroll c {"block":"nearest","behavior":"smooth"}'], 'focus, then the close scroll');
  assert.ok(s.log.indexOf('animate c') > 1, 'then the shrink');
  assert.equal(s.anims.find((x) => x.el === 'c').frames[0].transform, 'translate(0px,-800px)', 'from the area top to its real place');
  // Closed during the open move itself: cleared too.
  const t = phoneOpen(false).s;
  t.render({ openKey: null, children: t.kids(['a', 'b', 'c']) });
  assert.equal(t.box.style.minHeight, '');
  assert.equal(t.clock.timers.length, 0);
});

test('CardStage (v103): another card opens while one is open — one hold, kept or held again from it; never stuck', () => {
  // Another card with a place to move from: held again at the height on screen.
  let { s, keys } = phoneOpen(false);
  s.render({ openKey: 'a', children: s.kids(keys) });
  assert.equal(s.box.style.minHeight, '1180px');
  s.render({ openKey: null, children: s.kids(keys) });
  assert.equal(s.box.style.minHeight, '', 'let go on close');
  // A card with nothing to move from: the hold is kept (the page does not get shorter), and let go on close.
  ({ s, keys } = phoneOpen(false));
  s.render({ openKey: 'x', children: s.kids(['x', ...keys]) });
  assert.equal(s.box.style.minHeight, '1180px');
  s.render({ openKey: null, children: s.kids(['x', ...keys]) });
  assert.equal(s.box.style.minHeight, '');
  assert.equal(s.clock.timers.length, 0);
  // Open, close, open again: held from the fresh height each time, not from an old one.
  ({ s, keys } = phoneOpen(false));
  s.render({ openKey: null, children: s.kids(keys) });
  s.render({ openKey: 'b', children: s.kids(keys) });
  assert.equal(s.box.style.minHeight, '1180px');
});
