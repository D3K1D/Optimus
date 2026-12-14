// Horizontal overflow audit: does any screen of the UI scroll sideways?
//
// Serves ui/ (ui/tools/serve.mjs on a free loopback port), opens it with the fixture adapter in headless Chrome or Edge,
// driven over the DevTools protocol (no packages), and checks each state at each width, in the dark and light themes:
//   - the page itself: document.scrollingElement.scrollWidth > clientWidth;
//   - every scroll container in the page (overflow-x auto or scroll, or hidden/clip on an element that scrolls up and
//     down, such as the stage .ot-flow-stage): scrollWidth > clientWidth.
// The app's page never scrolls (.ot-flow is overflow: hidden); the stage inside it is the scroller, so checking the page
// alone misses a stage that scrolls sideways.
//
// Usage: node ui/tools/overflow-audit.mjs [--widths 320,768,1280,1440] [--themes dark,light] [--height 900] [--chrome <exe>]
//        [--shots <folder>]   also saves a PNG of each state there, to look at.
// Exit code 0: nothing scrolls sideways. 1: something does (listed). 2: the audit couldn't run.
// Nothing on the PC changes: the fixture adapter stands in for the host, in a throwaway browser profile that is deleted.
import { spawn } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

const arg = (name, def) => { const i = process.argv.indexOf('--' + name); return i > 0 ? process.argv[i + 1] : def; };
const WIDTHS = arg('widths', '320,768,1280,1440').split(',').map(Number);
const THEMES = arg('themes', 'dark,light').split(',');
const HEIGHT = Number(arg('height', '900'));
const SHOTS = arg('shots', null);
const CHROME = arg('chrome', ['C:/Program Files/Google/Chrome/Application/chrome.exe', 'C:/Program Files (x86)/Google/Chrome/Application/chrome.exe',
  'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', '/usr/bin/google-chrome', '/usr/bin/chromium'].find((p) => existsSync(p)));
const SERVE = fileURLToPath(new URL('./serve.mjs', import.meta.url));
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

function freePort() {
  return new Promise((resolve, reject) => {
    const s = createServer(); s.on('error', reject);
    s.listen(0, '127.0.0.1', () => { const p = s.address().port; s.close(() => resolve(p)); });
  });
}
async function waitFor(fn, what, ms = 30000) {
  const end = Date.now() + ms;
  for (;;) {
    try { const v = await fn(); if (v) return v; } catch { /* not yet */ }
    if (Date.now() > end) throw new Error('timed out waiting for ' + what);
    await sleep(200);
  }
}

// A minimal DevTools protocol client over Node's built-in WebSocket.
function connect(url) {
  return new Promise((resolve, reject) => {
    const ws = new WebSocket(url), pending = new Map(), errors = [];
    let id = 0;
    ws.onmessage = (m) => {
      const d = JSON.parse(m.data);
      if (d.id && pending.has(d.id)) { const p = pending.get(d.id); pending.delete(d.id); d.error ? p.reject(new Error(d.error.message)) : p.resolve(d.result); }
      else if (d.method === 'Runtime.exceptionThrown') errors.push(d.params.exceptionDetails.text);
    };
    ws.onerror = () => reject(new Error('could not connect to the browser'));
    ws.onopen = () => resolve({
      errors,
      send: (method, params = {}) => new Promise((res, rej) => { const n = ++id; pending.set(n, { resolve: res, reject: rej }); ws.send(JSON.stringify({ id: n, method, params })); }),
      close: () => ws.close()
    });
  });
}

// Runs in the page: every place that scrolls sideways, with the widest elements inside it.
const MEASURE = `(() => {
  const name = (el) => el.tagName.toLowerCase() + (el.id ? '#' + el.id : '') + (typeof el.className === 'string' && el.className.trim() ? '.' + el.className.trim().split(/\\s+/).slice(0, 3).join('.') : '');
  const widest = (box) => {
    const r = box.getBoundingClientRect();
    return [...box.querySelectorAll('*')].map((el) => ({ el, right: el.getBoundingClientRect().right })).filter((x) => x.right > r.right + 1)
      .sort((a, b) => b.right - a.right).slice(0, 3).map((x) => name(x.el) + ' (right edge ' + Math.round(x.right) + ')');
  };
  const out = [];
  const se = document.scrollingElement || document.documentElement;
  if (se.scrollWidth > se.clientWidth) out.push({ where: 'page', scrollWidth: se.scrollWidth, clientWidth: se.clientWidth, widest: widest(se) });
  for (const el of document.querySelectorAll('body *')) {
    const cs = getComputedStyle(el), x = cs.overflowX, y = cs.overflowY;
    const scroller = x === 'auto' || x === 'scroll' || ((x === 'hidden' || x === 'clip') && (y === 'auto' || y === 'scroll'));
    if (!scroller || !el.clientWidth || el.scrollWidth <= el.clientWidth) continue;
    out.push({ where: name(el), scrollWidth: el.scrollWidth, clientWidth: el.clientWidth, widest: widest(el) });
  }
  return out;
})()`;

// The fixture as browser-recipe.md prepares it: Claude chosen and connected, a finished scan, changes allowed, plain cards.
const SETUP = `(async () => {
  const be = OptTool.backend;
  const ob = await be.call('onboarding.get');
  await be.call('onboarding.save', { expectedRevision: ob.revision, patch: { uses: ['Gaming'], inventoryConsent: 'skipped', provider: { value: 'claude-code', label: 'Claude', kind: 'claude_code_mcp' }, step: 'complete' } });
  const fin = new Promise((r) => { const off = be.onEvent((e) => { if (e.type === 'scan.finished') { off(); r(); } }); });
  await be.call('scan.start', { idempotencyKey: crypto.randomUUID(), intent: 'audit.full', text: 'Begin scan' });
  await fin;
  const p = await be.call('ai.getPermissions');
  const rec = JSON.parse(JSON.stringify(p.permissions)); rec.set = true; rec.do.change = true;
  await be.call('ai.setPermissions', { idempotencyKey: crypto.randomUUID(), revision: p.permissions.revision, permissions: rec });
  await OT_fixture.plainCards();
  return true;
})()`;

// The states checked at each width: [name, script that reaches it (from the main page at the top)].
const STATES = [
  ['main page', `true`],
  ['main page scrolled down', `(() => { const s = document.querySelector('.ot-flow-stage'); s.scrollTop = s.scrollHeight; return true; })()`],
  ['report sheet', `(() => { const b = [...document.querySelectorAll('button')].find((x) => x.innerText.trim() === 'Report'); if (!b) return false; b.click(); return true; })()`],
  ['scan menu', `(() => { const b = [...document.querySelectorAll('button')].find((x) => x.innerText.trim() === 'Scan'); if (!b) return false; b.click(); return true; })()`]
];

async function main() {
  if (!CHROME) { console.error('No Chrome or Edge found; pass --chrome <exe>.'); return 2; }
  const port = await freePort();
  const server = spawn(process.execPath, [SERVE, '--port', String(port)], { stdio: ['ignore', 'pipe', 'inherit'], windowsHide: true });
  const profile = mkdtempSync(join(tmpdir(), 'ot-overflow-'));
  let browser = null, cdp = null;
  const stop = () => { try { cdp && cdp.close(); } catch { /* closed */ } if (browser) browser.kill(); server.kill(); };
  process.on('exit', stop);
  try {
    await waitFor(() => fetch(`http://127.0.0.1:${port}/`).then((r) => r.ok), 'the UI server');
    browser = spawn(CHROME, ['--headless=new', '--remote-debugging-port=0', '--user-data-dir=' + profile, '--no-first-run', '--no-default-browser-check',
      '--disable-extensions', '--disable-sync', '--mute-audio', 'about:blank'], { stdio: 'ignore', windowsHide: true });
    const devPort = await waitFor(() => readFileSync(join(profile, 'DevToolsActivePort'), 'utf8').split('\n')[0].trim(), 'the browser');
    const page = await waitFor(async () => (await (await fetch(`http://127.0.0.1:${devPort}/json/list`)).json()).find((t) => t.type === 'page'), 'a browser tab');
    cdp = await connect(page.webSocketDebuggerUrl);
    await cdp.send('Runtime.enable');
    const evalIn = async (expression) => {
      const r = await cdp.send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true });
      if (r.exceptionDetails) throw new Error((r.exceptionDetails.exception && r.exceptionDetails.exception.description) || r.exceptionDetails.text);
      return r.result.value;
    };
    const size = (w) => cdp.send('Emulation.setDeviceMetricsOverride', { width: w, height: HEIGHT, deviceScaleFactor: 1, mobile: false });
    const open = async (theme) => {
      await cdp.send('Page.navigate', { url: `http://127.0.0.1:${port}/?adapter=fixture` + (theme === 'light' ? '&theme=light' : '') });
      await waitFor(() => evalIn(`document.readyState === 'complete' && !!window.OptTool && !!OptTool.backend`), 'the app');
    };
    await size(1280);
    await open('dark');
    await evalIn(SETUP);
    const problems = [];
    let checks = 0;
    for (const theme of THEMES) {
      for (const w of WIDTHS) {
        await size(w);
        for (const [state, reach] of STATES) {
          await open(theme);
          await waitFor(() => evalIn(`document.querySelectorAll('[data-card]').length > 0`), 'the main page with cards');
          await sleep(1200);                                   // the cards' entrance
          if (!(await evalIn(reach))) { problems.push({ theme, width: w, state, where: '(state not reached)' }); continue; }
          await sleep(900);
          const found = await evalIn(MEASURE);
          checks++;
          if (SHOTS) {
            mkdirSync(SHOTS, { recursive: true });
            const shot = await cdp.send('Page.captureScreenshot', { format: 'png' });
            writeFileSync(join(SHOTS, theme + '-' + w + '-' + state.replace(/\W+/g, '-') + '.png'), Buffer.from(shot.data, 'base64'));
          }
          for (const f of found) problems.push(Object.assign({ theme, width: w, state }, f));
          console.log(`${found.length ? 'OVERFLOW' : 'ok      '}  ${theme.padEnd(5)} ${String(w).padStart(4)} px  ${state}`);
        }
      }
    }
    if (cdp.errors.length) console.log('Page errors:\n  ' + [...new Set(cdp.errors)].join('\n  '));
    console.log(`\n${checks} states checked, ${problems.length} problem(s).`);
    for (const p of problems) console.log(`- ${p.theme} ${p.width} px, ${p.state}: ${p.where}` + (p.scrollWidth ? ` scrolls sideways (${p.scrollWidth} px wide in ${p.clientWidth} px)` : '') + (p.widest && p.widest.length ? `; widest: ${p.widest.join(', ')}` : ''));
    return problems.length ? 1 : 0;
  } finally {
    stop();
    await sleep(500);
    try { rmSync(profile, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 }); } catch { /* left in the temp folder */ }
  }
}

main().then((code) => { process.exitCode = code; }, (e) => { console.error('The audit could not run: ' + (e && e.message)); process.exitCode = 2; });
