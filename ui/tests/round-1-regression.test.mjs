// node --test ui/tests/   — fixes from the tester's round-1 regression (artifacts/ui-review/report.md, "Round 1 regression"):
//   R1-1  nothing makes the page scroll sideways (the CSS rules; ui/tools/overflow-audit.mjs checks it in a real browser);
//   R1-3  AI check-up text is never cut mid-word (design v111 N, ReviewFixes/README.md).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import fs from 'node:fs';
import vm from 'node:vm';
const require = createRequire(import.meta.url);
const CS = require('../js/connection-state.js');
const FIX = require('../js/fix-plan.js');

const cssFiles = fs.readdirSync(new URL('../css/', import.meta.url)).filter((f) => f.endsWith('.css'));
const css = (f) => fs.readFileSync(new URL('../css/' + f, import.meta.url), 'utf8').replace(/\/\*[\s\S]*?\*\//g, '');
// Every rule of a sheet: {sel, body}. The sheets have no nested blocks except @media, whose rules are read the same way.
function rules(src) {
  const out = [], re = /([^{}]+)\{([^{}]*)\}/g;
  let m;
  while ((m = re.exec(src))) out.push({ sel: m[1].replace(/@media[^{]*\{/g, '').trim(), body: m[2] });
  return out;
}
const all = cssFiles.flatMap((f) => rules(css(f)).map((r) => Object.assign({ file: f }, r)));
const decl = (body, prop) => { const m = new RegExp('(?:^|;)\\s*' + prop + '\\s*:\\s*([^;]+)').exec(body); return m ? m[1].trim() : null; };

/* ---------- R1-1 ---------- */
test('R1-1: no box is pushed past its parent by a negative viewport length (that makes the stage scroll sideways)', () => {
  const bad = all.filter((r) => /(?:^|;)\s*(?:left|right|inset|inset-inline(?:-start|-end)?|margin-left|margin-right|margin-inline(?:-start|-end)?)\s*:[^;]*-\s*[\d.]+v(?:w|max|i)\b/.test(r.body));
  assert.deepEqual(bad.map((r) => r.file + ': ' + r.sel), []);
});

test('R1-1: the sticky top row’s band reaches the window’s edges with shadows, inside the row’s own box', () => {
  const band = all.filter((r) => r.sel.split(',').some((s) => s.trim() === '.ot-flow-stage.has-top > .ot-flow-top::before')).pop();
  assert.ok(band, 'the band rule');
  assert.equal(band.file, 'review.css');
  assert.equal(decl(band.body, 'left'), '0');
  assert.equal(decl(band.body, 'right'), '0');
  assert.match(decl(band.body, 'box-shadow'), /100vmax var\(--ground\)/);
  assert.match(decl(band.body, 'clip-path'), /^inset\(0 -100vmax -1px\)$/);
});

test('R1-1: the stage (the page’s scroller) never scrolls sideways; review.css loads after components.css', () => {
  const stage = all.filter((r) => r.sel === '.ot-flow-stage' && decl(r.body, 'overflow-x'));
  assert.ok(stage.some((r) => /^(hidden|clip)$/.test(decl(r.body, 'overflow-x'))), 'overflow-x hidden on .ot-flow-stage');
  const html = fs.readFileSync(new URL('../index.html', import.meta.url), 'utf8');
  assert.ok(html.indexOf('css/review.css') > html.indexOf('css/components.css'));
});

/* ---------- R1-3 ---------- */
// The drivers sample of the fixture as the host sends it: text capped at 400 on a word with "…", source title at 120.
const GX = { origin: 'ai', title: 'Graphics driver freezes after sleep',
  text: 'Contoso lists driver 551.23 as causing short freezes in games and video after the PC wakes from sleep. It happens on GX 40 series cards, and this PC has one. The freezes stop after a restart and come back after the next sleep. Version 552.12 fixes it. You can update from the Contoso app or from Windows Update. Until then, restarting instead of…',
  checkup: { kind: 'bug', sources: [
    { sourceId: 'src-1', title: 'Contoso graphics driver 551.23 known issues: short freezes in games and video playback after resuming from sleep on GX…', domain: 'support.contoso.com' },
    { sourceId: 'src-2', title: 'Driver 552.12 release notes', domain: 'www.contoso.com' },
    { sourceId: 'src-3', title: 'Stutter after sleep - Mark as New', domain: 'forums.contoso.com' }] } };

test('R1-3: a check-up card’s text is whole up to 280 characters, cut only at a sentence end (never “…”)', () => {
  const c = CS.checkupOf(GX);
  assert.ok(c.text.length <= 280, c.text.length + ' characters');
  assert.ok(c.text.endsWith('.'), c.text);
  assert.ok(!c.text.includes('…'));
  assert.ok(c.text.startsWith('Contoso lists driver 551.23'));
  assert.ok(c.text.includes('Version 552.12 fixes it.'), 'every sentence that fits is kept');
  const short = CS.checkupOf(Object.assign({}, GX, { text: 'Firmware 1903 shortens start-up. This PC runs 1813.' }));
  assert.equal(short.text, 'Firmware 1903 shortens start-up. This PC runs 1813.', 'short text unchanged');
});

test('R1-3: check-up source titles are cleaned; a title the host capped ends before its last separator, not mid-word', () => {
  const t = CS.checkupOf(GX).sources.map((s) => s.title);
  assert.deepEqual(t, ['Contoso graphics driver 551.23 known issues', 'Driver 552.12 release notes', 'Stutter after sleep']);
  assert.equal(CS.sourceTitle('A capped title with no separator in it at all, which goes on for…'), 'A capped title with no separator in it at all, which goes on for…', 'no separator: as sent');
  assert.equal(CS.sourceTitle('Short: and capped…'), 'Short: and capped…', 'a first part under 12 characters is kept whole');
  assert.equal(CS.sourceTitle('Known issues: freezes'), 'Known issues: freezes', 'an uncapped title keeps its separator');
  // The report sheet's row reads the same text.
  assert.equal(CS.checkupRow(GX, 0, () => '').text, CS.checkupOf(GX).text);
});

test('R1-3: no line clamp or ellipsis applies to a check-up card’s title, summary or source titles', () => {
  const cuts = all.filter((r) => /line-clamp|text-overflow\s*:\s*ellipsis/.test(r.body));
  for (const r of cuts) {
    for (const s of r.sel.split(',').map((x) => x.trim())) {
      assert.ok(!/ot-insight-claim|ot-checkup-title|ot-source-t\b/.test(s), r.file + ': ' + s);
      if (/ot-insight-obs/.test(s)) assert.ok(/:not\(\.ot-checkup\)/.test(s), r.file + ': ' + s + ' must leave .ot-checkup out');
    }
  }
});

test('R1-3: the check-up card shows the shaped text and source titles, each with its tooltip', () => {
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
  const nodes = (n, out = []) => { if (n == null || typeof n !== 'object') return out; if (Array.isArray(n)) { n.forEach((x) => nodes(x, out)); return out; } out.push(n); nodes(n.props && n.props.children, out); return out; };
  const text = (n) => (n == null || n === false || n === true ? '' : Array.isArray(n) ? n.map(text).join('') : typeof n !== 'object' ? String(n) : text(n.props && n.props.children));
  const has = (n, c) => String((n.props && n.props.className) || '').split(/\s+/).includes(c);
  const card = window.OptTool.InsightCard({ category: 'stability', checkup: CS.checkupOf(GX), onOpenSource() {}, onAsk() {}, onOption() {} });
  const obs = nodes(card).find((n) => has(n, 'ot-insight-obs'));
  assert.equal(text(obs), CS.checkupOf(GX).text);
  const srcs = nodes(card).filter((n) => has(n, 'ot-source'));
  assert.deepEqual(srcs.map((s) => s.props.title), ['Contoso graphics driver 551.23 known issues', 'Driver 552.12 release notes', 'Stutter after sleep']);
  assert.ok(!nodes(card).filter((n) => has(n, 'ot-source-t')).some((n) => text(n).endsWith('…')));
});
