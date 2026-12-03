// node --test ui/tests/   — m9 §20.7, §20.11: the fixture mirrors files.recycle as the host builds it (RecycleFilesHandler,
// ActionService.Items.cs; tests/OptimizationTool.Tests/RecycleEngineTests.cs): the plan's item list and left-out items, the
// operation's per-item states and "n of k", partial, put back per item and all with the three refusals, Try again (retryOf)
// and shell.revealItem answering only from the plan. Shapes are checked against contracts/schemas and the host's field sets.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
const require = createRequire(import.meta.url);
const { createFixtureAdapter } = require('../js/adapter-fixture.js');
const fixture = JSON.parse(readFileSync(new URL('../fixtures/m1-simulated-audit.json', import.meta.url), 'utf8'));
const extras = JSON.parse(readFileSync(new URL('../fixtures/m2-extras.json', import.meta.url), 'utf8'));
function memStore() { const m = {}; return { getItem: (k) => (k in m ? m[k] : null), setItem: (k, v) => { m[k] = String(v); } }; }
const key = () => crypto.randomUUID();
const until = (be, pred) => new Promise((r) => { const off = be.onEvent((e) => { if (pred(e)) { off(); r(e); } }); });
const TERMINAL = ['verified', 'failed', 'indeterminate', 'partial'];
const ended = (be, planId) => until(be, (e) => e.type === 'operation.state' && e.payload.planId === planId && TERMINAL.includes(e.payload.state));
const setup = () => createFixtureAdapter({ fixture, extras, storage: memStore(), timeScale: 0.01, adminReleased: false });

// ---- the host schemas (the same small validator as fixture-host-parity.test.mjs, for the keywords used here) ----
const SCHEMAS = Object.fromEntries(['action-plan', 'operation', 'event', 'scan'].map((n) => [n + '.schema.json', JSON.parse(readFileSync(new URL('../../contracts/schemas/' + n + '.schema.json', import.meta.url), 'utf8'))]));
function errors(name, value) {
  const at = (doc, p) => (p || '').split('/').filter(Boolean).reduce((n, k) => n[k], doc);
  const typeOk = (t, v) => t === 'null' ? v === null : t === 'array' ? Array.isArray(v) : t === 'object' ? v !== null && typeof v === 'object' && !Array.isArray(v)
    : t === 'integer' ? Number.isInteger(v) : t === 'number' ? typeof v === 'number' : typeof v === t;
  const isObj = (v) => v !== null && typeof v === 'object' && !Array.isArray(v);
  const ok = (s, v, base) => { const e = []; check(s, v, base, '$', e); return !e.length; };
  function check(s, v, base, path, out) {
    if (s === true || s === undefined) return;
    if (s.$ref) { const [file, p] = s.$ref.split('#'); const doc = file ? SCHEMAS[file] : base; check(at(doc, p), v, doc, path, out); }
    if (s.type && ![].concat(s.type).some((t) => typeOk(t, v))) { out.push(`${path}: expected ${s.type}`); return; }
    if ('const' in s && JSON.stringify(v) !== JSON.stringify(s.const)) out.push(`${path}: not const`);
    if (s.enum && !s.enum.some((x) => JSON.stringify(x) === JSON.stringify(v))) out.push(`${path}: ${JSON.stringify(v)} not in enum`);
    if (s.not && ok(s.not, v, base)) out.push(`${path}: matches a not`);
    if (typeof v === 'string' && s.pattern && !new RegExp(s.pattern).test(v)) out.push(`${path}: pattern`);
    if (s.oneOf) { const n = s.oneOf.filter((o) => ok(o, v, base)).length; if (n !== 1) out.push(`${path}: matches ${n} of oneOf`); }
    if (s.allOf) s.allOf.forEach((o) => check(o, v, base, path, out));
    if (s.if) { if (ok(s.if, v, base)) { if (s.then) check(s.then, v, base, path, out); } else if (s.else) check(s.else, v, base, path, out); }
    if (Array.isArray(v)) {
      if (s.maxItems != null && v.length > s.maxItems) out.push(`${path}: too many`);
      if (s.items) v.forEach((x, i) => check(s.items, x, base, `${path}[${i}]`, out));
    } else if (isObj(v)) {
      (s.required || []).forEach((k) => { if (!(k in v)) out.push(`${path}: missing ${k}`); });
      Object.keys(v).forEach((k) => {
        if (s.properties && s.properties[k]) check(s.properties[k], v[k], base, `${path}.${k}`, out);
        else if (s.additionalProperties === false) out.push(`${path}: unexpected ${k}`);
        else if (isObj(s.additionalProperties)) check(s.additionalProperties, v[k], base, `${path}.${k}`, out);
      });
    }
  }
  const root = SCHEMAS[name + '.schema.json'];
  const out = [];
  check(root, value, root, '$', out);
  return out;
}
const valid = (name, value, what) => assert.deepEqual(errors(name, value), [], `${what} should match ${name}.schema.json: ${JSON.stringify(value).slice(0, 300)}`);

// The host's shapes (RecycleFilesHandler.ItemList, ActionService.Items StartItems / FinishItems).
const LIST_FIELDS = ['items', 'kind', 'leftOut', 'totalBytes'];
const ITEM_FIELDS = ['changed', 'files', 'kind', 'n', 'name', 'place', 'size', 'used'];
const OP_LIST_FIELDS = ['done', 'items', 'kind', 'leftOut', 'of'];

async function start() {
  const be = setup();
  const o = await be.call('onboarding.get');
  await be.call('onboarding.save', { expectedRevision: o.revision, patch: { inventoryConsent: 'skipped', step: 'complete', provider: { value: 'api', label: 'Claude (API)' } } });
  const fin = until(be, (e) => e.type === 'scan.finished');
  await be.call('scan.start', { idempotencyKey: key(), intent: 'audit.full', text: 'Begin scan' });
  const reportId = (await fin).payload.reportId;
  const ids = (await be.call('fixture.storageItems', { reportId })).evidenceIds;
  const events = [];
  be.onEvent((e) => { if (e.type === 'operation.state' || e.type === 'action.plan') events.push(e); });
  return { be, reportId, ids, events };
}
const items = (ids) => ({ items: ids.map((evidenceId) => ({ targetRef: { evidenceId } })) });
const preview = (be, reportId, ids) => be.call('action.preview', { idempotencyKey: key(), actionId: 'files.recycle', reportId, parameters: items(ids) });
async function approve(be, plan) {
  const done = ended(be, plan.planId);
  const a = await be.call('shell.approvePlan', { planId: plan.planId });
  assert.equal(a.status, 'approved');
  await done;
  return be.call('operation.get', { operationId: a.operationId });
}
const states = (op) => op.itemList.items.map((i) => i.state);

test('plan: the item list with the left-out items, as the host shapes it', async () => {
  const { be, reportId, ids } = await start();
  const plan = await preview(be, reportId, [ids['Old phone backup 2023'], ids['invoice-scan.pdf'], ids['Camera roll'], ids['Shortcut to Projects']]);
  valid('action-plan', plan, 'recycle plan');
  assert.equal(plan.status, 'awaiting_user');
  assert.deepEqual(Object.keys(plan.itemList).sort(), LIST_FIELDS);
  assert.deepEqual(Object.keys(plan.itemList.items[0]).sort(), ITEM_FIELDS);
  assert.deepEqual(plan.itemList.items.map((i) => i.name), ['Old phone backup 2023', 'invoice-scan.pdf']);
  assert.deepEqual(plan.itemList.leftOut, [{ name: 'Camera roll', reason: 'cloud' }, { name: 'Shortcut to Projects', reason: 'unsafe' }]);
  assert.equal(plan.itemList.items[0].files, 1204);
  assert.deepEqual(plan.flags, []);
  assert.deepEqual(plan.undo, { supported: true, conditions: 'You can put them back from the Recycle Bin.' });
  assert.ok(!JSON.stringify(plan.itemList).includes('C:\\'), 'the display list never carries a path');
  // All refused: ineligible with the most common reason, the list still says why.
  const blocked = await preview(be, reportId, [ids.Temp]);
  valid('action-plan', blocked, 'blocked plan');
  assert.equal(blocked.ineligible.code, 'protected');
  assert.deepEqual(blocked.itemList.leftOut, [{ name: 'Temp', reason: 'protected' }]);
  assert.equal((await preview(be, reportId, ['ev-nope'])).ineligible.code, 'unknown_target');
});

test('run: each item reports its state and n of k; some in use is partial; put back per item and all, with the refusals', async () => {
  const { be, reportId, ids, events } = await start();
  const plan = await preview(be, reportId, [ids['setup-installer.exe'], ids['holiday-video-final-final.mp4'], ids['invoice-scan.pdf']]);
  const op = await approve(be, plan);
  valid('operation', op, 'partial recycle op');
  assert.equal(op.state, 'partial');
  assert.deepEqual(Object.keys(op.itemList).sort(), OP_LIST_FIELDS);
  assert.deepEqual(states(op), ['moved', 'inuse', 'moved']);
  assert.deepEqual(op.undo, { available: true, reason: null });
  assert.equal(op.error.code, 'partial');
  assert.ok(!('_records' in op));
  const progress = events.filter((e) => e.type === 'operation.state' && e.payload.operationId === op.operationId && e.payload.itemList).map((e) => e.payload.progress);
  assert.deepEqual(progress.slice(-3), ['1 of 3', '2 of 3', '3 of 3']);
  events.forEach((e) => { if (e.type === 'operation.state') valid('event', e, 'operation.state'); });

  // Put back item 1: its own plan to approve; then the original item reads restored.
  const one = await be.call('action.undo', { idempotencyKey: key(), operationId: op.operationId, items: [1] });
  valid('action-plan', one, 'put back plan');
  assert.equal(one.undoOf, op.operationId);
  assert.equal(one.itemList.kind, 'putBack');
  assert.equal(one.undo.supported, false);
  const back = await approve(be, one);
  assert.deepEqual(states(back), ['restored']);
  assert.deepEqual(states(await be.call('operation.get', { operationId: op.operationId })), ['restored', 'inuse', 'moved']);
  await assert.rejects(be.call('action.undo', { idempotencyKey: key(), operationId: op.operationId, items: [1] }), (e) => e.code === -32013);
  await assert.rejects(be.call('action.undo', { idempotencyKey: key(), operationId: op.operationId, items: [0] }), (e) => e.code === -32602);

  // Something new took the name: refused, shown on the original item at once; never replaced.
  await be.call('fixture.recycleState', { name: 'invoice-scan.pdf', taken: true });
  const taken = await be.call('action.undo', { idempotencyKey: key(), operationId: op.operationId, items: [3] });
  assert.equal(taken.status, 'ineligible');
  assert.equal(taken.ineligible.code, 'name_taken');
  assert.deepEqual(states(await be.call('operation.get', { operationId: op.operationId })), ['restored', 'inuse', 'nameTaken']);
  for (const [field, code, state] of [['binEmptied', 'bin_emptied', 'binEmptied'], ['folderGone', 'folder_gone', 'folderGone']]) {
    await be.call('fixture.recycleState', { name: 'invoice-scan.pdf', taken: false, binEmptied: false, folderGone: false, [field]: true });
    const r = await be.call('action.undo', { idempotencyKey: key(), operationId: op.operationId, items: [3] });
    assert.equal(r.ineligible.code, code);
    assert.equal(states(await be.call('operation.get', { operationId: op.operationId }))[2], state);
  }
  // Put all back once the folder is there again: item 3 goes; the operation is then undone.
  await be.call('fixture.recycleState', { name: 'invoice-scan.pdf', folderGone: false });
  const all = await be.call('action.undo', { idempotencyKey: key(), operationId: op.operationId });
  await approve(be, all);
  const original = await be.call('operation.get', { operationId: op.operationId });
  assert.deepEqual(states(original), ['restored', 'inuse', 'restored']);
  assert.deepEqual(original.undo, { available: false, reason: 'undone' });
  valid('operation', original, 'undone recycle op');
});

test('Try again is a new user plan for the items not moved; Show in File Explorer answers only from the plan', async () => {
  const { be, reportId, ids } = await start();
  const plan = await preview(be, reportId, [ids['setup-installer.exe'], ids['holiday-video-final-final.mp4']]);
  const op = await approve(be, plan);
  assert.equal(op.state, 'partial');
  await be.call('fixture.recycleState', { name: 'holiday-video-final-final.mp4', inUse: false });
  const retry = await be.call('action.preview', { idempotencyKey: key(), retryOf: op.operationId });
  valid('action-plan', retry, 'retry plan');
  assert.equal(retry.retryOf, op.operationId);
  assert.equal(retry.requestedBy.kind, 'user');
  assert.deepEqual(retry.itemList.items.map((i) => i.name), ['holiday-video-final-final.mp4']);
  const again = await approve(be, retry);
  assert.equal(again.state, 'verified');
  await assert.rejects(be.call('action.preview', { idempotencyKey: key(), retryOf: again.operationId }), (e) => e.code === -32013);

  assert.deepEqual(await be.call('shell.revealItem', { planId: plan.planId, n: 1, item: 2 }), { status: 'opened' });
  assert.deepEqual(await be.call('shell.revealItem', { planId: plan.planId, n: 1, item: 9 }), { status: 'unknown' });
  await assert.rejects(be.call('shell.revealItem', { planId: plan.planId, n: 1, item: 1, path: 'C:\\Windows' }), (e) => e.code === -32602);
  await assert.rejects(be.call('files.revealPath', { planId: plan.planId, n: 1, item: 1 }));
});
