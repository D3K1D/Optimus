// `node --test ui/tests/` lands here: on Node 22 a directory argument resolves to this index, as one test process.
//
// So that one bad file can't hold up the whole run, this index runs each *.test.mjs in its own node process, one after
// another, with:
//   --test-timeout    a test that never ends fails after PER_TEST_MS instead of waiting forever;
//   --test-force-exit the process ends once its tests are done, even if a failed test left a timer or listener behind.
// A file still running after PER_FILE_MS is stopped and reported as failed.
//
// Each file's top-level results come back here (TAP) and are reported as tests named "<file> › <test>", so the summary
// counts the same tests as running the files directly, and a failure shows its file, its error and the summary.
// One file can still be run on its own: `node --test ui/tests/<file>.test.mjs`.
'use strict';
const { test } = require('node:test');
const { spawn } = require('node:child_process');
const { readdirSync } = require('node:fs');
const { join } = require('node:path');

const PER_TEST_MS = 120000;
const PER_FILE_MS = 600000;
const files = readdirSync(__dirname).filter((n) => n.endsWith('.test.mjs')).sort();

// The child is a test runner of its own (it prints TAP), not a child of this one.
const env = Object.assign({}, process.env);
delete env.NODE_TEST_CONTEXT;

function runFile(f) {
  return new Promise((resolve) => {
    const args = ['--test', '--test-reporter=tap', '--test-timeout=' + PER_TEST_MS, '--test-force-exit', join(__dirname, f)];
    const child = spawn(process.execPath, args, { cwd: join(__dirname, '..', '..'), env, stdio: ['ignore', 'pipe', 'pipe'], windowsHide: true });
    let out = '', err = '', timedOut = false;
    child.stdout.setEncoding('utf8').on('data', (d) => { out += d; });
    child.stderr.setEncoding('utf8').on('data', (d) => { err += d; });
    const timer = setTimeout(() => { timedOut = true; child.kill(); }, PER_FILE_MS);
    child.on('close', (code, signal) => { clearTimeout(timer); resolve({ out, err, code, signal, timedOut }); });
    child.on('error', (e) => { clearTimeout(timer); resolve({ out, err: err + String((e && e.stack) || e), code: -1, signal: null, timedOut }); });
  });
}

// Top-level TAP results: "ok 3 - name", "not ok 4 - name # SKIP why", each with an optional indented YAML block.
function parse(out) {
  const lines = out.split(/\r?\n/), results = [];
  for (let i = 0; i < lines.length; i++) {
    const m = /^(not )?ok \d+ - (.*)$/.exec(lines[i]);
    if (!m) continue;
    let name = m[2], directive = null, reason = '';
    const d = /^(.*?) # (SKIP|TODO)\b ?(.*)$/i.exec(name);
    if (d) { name = d[1]; directive = d[2].toUpperCase(); reason = d[3]; }
    name = name.replace(/\\#/g, '#').replace(/\\\\/g, '\\');
    const yaml = [];
    if (lines[i + 1] === '  ---') {
      for (i += 2; i < lines.length && lines[i] !== '  ...'; i++) yaml.push(lines[i].slice(2));
    }
    results.push({ ok: !m[1], name, directive, reason, details: yaml.join('\n') });
  }
  return results;
}

function report(f, r) {
  const label = f.replace(/\.test\.mjs$/, '');
  const results = parse(r.out);
  for (const t of results) {
    const name = label + ' › ' + t.name;
    if (t.directive === 'SKIP') test(name, { skip: t.reason || true }, () => {});
    else if (t.directive === 'TODO') test(name, { todo: t.reason || true }, () => {});
    else if (t.ok) test(name, () => {});
    else test(name, () => { throw new Error('failed in ' + f + '\n' + t.details); });
  }
  const failedHere = results.some((t) => !t.ok && !t.directive);
  if (r.timedOut || (r.code !== 0 && !failedHere) || !results.length) {
    const why = r.timedOut ? 'was still running after ' + PER_FILE_MS / 1000 + ' s and was stopped'
      : !results.length ? 'reported no tests (exit ' + r.code + ')' : 'ended with exit ' + (r.code == null ? r.signal : r.code);
    test(label + ' › the file ran to the end', () => { throw new Error(f + ' ' + why + '\n' + r.err.slice(-4000) + '\n' + r.out.slice(-2000)); });
  }
}

(async () => { for (const f of files) report(f, await runFile(f)); })();
