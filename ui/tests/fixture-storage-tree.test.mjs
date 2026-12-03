// node --test ui/tests/   — m9 §20.7 in the fixture, mirroring the host: storage.tree on storage cards (src/Engine/Storage/
// FolderTreeService.cs) and the storage.folders check (src/Engine/Agent/Diagnostics.cs, UserFoldersCollector). Every answer is
// checked against the host's schemas (storage-tree.schema.json, provider-list.schema.json).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
const require = createRequire(import.meta.url);
const { createFixtureAdapter } = require('../js/adapter-fixture.js');
const fixture = JSON.parse(readFileSync(new URL('../fixtures/m1-simulated-audit.json', import.meta.url), 'utf8'));
const extras = JSON.parse(readFileSync(new URL('../fixtures/m2-extras.json', import.meta.url), 'utf8'));
const SCHEMAS = Object.fromEntries(['storage-tree', 'provider-list'].map((n) => [n, JSON.parse(readFileSync(new URL(`../../contracts/schemas/${n}.schema.json`, import.meta.url), 'utf8'))]));
function memStore() { const m = {}; return { getItem: (k) => (k in m ? m[k] : null), setItem: (k, v) => { m[k] = String(v); } }; }
const adapter = () => createFixtureAdapter({ fixture, extras, storage: memStore(), timeScale: 0.01, adminReleased: false });
const key = () => crypto.randomUUID();
const waitFor = (be, pred) => new Promise((r) => { const off = be.onEvent((e) => { if (pred(e)) { off(); r(e); } }); });

// A small validator for the keywords these schemas use (local $ref, type, enum, pattern, bounds, required, additionalProperties, oneOf, items).
function errors(doc, s, v, path = '$', out = []) {
  if (s.$ref) { s = s.$ref.split('#')[1].split('/').filter(Boolean).reduce((n, k) => n[k], doc); }
  const typeOk = (t) => t === 'null' ? v === null : t === 'array' ? Array.isArray(v) : t === 'object' ? v !== null && typeof v === 'object' && !Array.isArray(v)
    : t === 'integer' ? Number.isInteger(v) : typeof v === t;
  if (s.type && ![].concat(s.type).some(typeOk)) { out.push(`${path}: type ${s.type}`); return out; }
  if (s.enum && !s.enum.includes(v)) out.push(`${path}: ${v} not in enum`);
  if (typeof v === 'string' && s.pattern && !new RegExp(s.pattern).test(v)) out.push(`${path}: pattern`);
  if (typeof v === 'number' && s.minimum != null && v < s.minimum) out.push(`${path}: minimum`);
  if (s.oneOf && s.oneOf.filter((o) => errors(doc, o, v, path).length === 0).length !== 1) out.push(`${path}: oneOf`);
  if (Array.isArray(v)) { if (s.maxItems != null && v.length > s.maxItems) out.push(`${path}: maxItems`); if (s.items) v.forEach((x, i) => errors(doc, s.items, x, `${path}[${i}]`, out)); }
  if (v && typeof v === 'object' && !Array.isArray(v)) {
    (s.required || []).forEach((k) => { if (!(k in v)) out.push(`${path}.${k}: required`); });
    Object.keys(v).forEach((k) => {
      if (s.properties && s.properties[k]) errors(doc, s.properties[k], v[k], `${path}.${k}`, out);
      else if (s.additionalProperties === false) out.push(`${path}.${k}: not allowed`);
    });
  }
  return out;
}
const valid = (name, v, ref) => { const doc = SCHEMAS[name]; assert.deepEqual(errors(doc, ref ? { $ref: ref } : doc, v), []); };

async function withReport(be) {
  const o = await be.call('onboarding.get');
  await be.call('onboarding.save', { expectedRevision: o.revision, patch: { uses: ['Gaming'], inventoryConsent: 'skipped', step: 'complete' } });
  const fin = waitFor(be, (e) => e.type === 'scan.finished');
  await be.call('scan.start', { idempotencyKey: key(), intent: 'audit.full', text: 'Begin scan' });
  const reportId = (await fin).payload.reportId;
  let f = await be.call('followup.get', { reportId });
  const other = f.card.category !== 'storage' ? f.card.id : f.upcoming.find((c) => c.category !== 'storage').id;
  // "Later" on the cards in front until the storage card is shown.
  for (let i = 0; i < 20 && f.card && f.card.category !== 'storage'; i++)
    f = await be.call('followup.respond', { idempotencyKey: key(), reportId, expectedRevision: f.revision, scope: 'card', cardId: f.card.id, option: 'later' });
  return { reportId, storage: f.card.id, other };
}
const tree = async (be, p) => { const r = await be.call('storage.tree', p); valid('storage-tree', r, '#/$defs/result'); return r; };
const row = (level, name) => level.items.find((i) => i.name === name);

test('storage.tree: the drive card opens on the user\'s own folders, biggest first, sizes in bytes', async () => {
  const be = adapter();
  const { reportId, storage } = await withReport(be);
  const top = await tree(be, { reportId, cardId: storage });
  assert.deepEqual(top.items.map((i) => i.name).slice(0, 2), ['Downloads', 'Videos']);
  assert.equal(top.node, null);
  assert.equal(top.counting, false);
  assert.equal(top.more, null);
  assert.equal(top.total, top.items.reduce((t, i) => t + (i.bytes || 0), 0));
  assert.ok(top.items.every((i) => /^nd-[0-9a-f]{20}$/.test(i.id) && !/[\\:]/.test(i.id)));
  assert.equal(row(top, 'Downloads').expandable, true);
});

test('storage.tree: a long level is capped at 25 with N more; a folder counts first, then the page asks again', async () => {
  const be = adapter();
  const { reportId, storage } = await withReport(be);
  const dl = row(await tree(be, { reportId, cardId: storage }), 'Downloads').id;
  const first = await tree(be, { reportId, cardId: storage, node: dl });
  assert.equal(first.more, null);
  assert.equal(first.counting, true);
  assert.equal(first.retryAfterMs, 1000);
  assert.equal(row(first, 'Videos to sort').counting, true);
  assert.equal(row(first, 'Videos to sort').bytes, null);
  let next = first;
  for (let i = 0; i < 5 && next.counting; i++) next = await tree(be, { reportId, cardId: storage, node: dl });
  assert.equal(next.counting, false);
  assert.ok(!('retryAfterMs' in next));
  assert.equal(row(next, 'Videos to sort').bytes, 3800 * 1000 * 1000);
  const sizes = next.items.map((i) => (i.bytes == null ? -1 : i.bytes));
  assert.deepEqual(sizes, [...sizes].sort((a, b) => b - a));
  // DCIM holds 31 photos: 25 rows and "6 more".
  const backup = await tree(be, { reportId, cardId: storage, node: row(next, 'Old phone backup 2023').id });
  const dcim = await tree(be, { reportId, cardId: storage, node: row(backup, 'DCIM').id });
  assert.equal(dcim.items.length, 25);
  assert.equal(dcim.more.count, 6);
  assert.equal(dcim.more.bytes, 5 * 290 * 1000 * 1000 + 6 * 1000 * 1000);
  assert.equal(dcim.total, 30 * 290 * 1000 * 1000 + 6 * 1000 * 1000);
});

test('storage.tree: links and cloud items are shown but never opened; remove marks follow a pending plan', async () => {
  const be = adapter();
  const { reportId, storage } = await withReport(be);
  const dl = row(await tree(be, { reportId, cardId: storage }), 'Downloads').id;
  await be.call('fixture.setTreeRemovals', { reportId, cardId: storage, names: ['setup-installer.exe', 'Old phone backup 2023'] });
  const level = await tree(be, { reportId, cardId: storage, node: dl });
  assert.equal(row(level, 'setup-installer.exe').remove, true);
  assert.equal(row(level, 'Old phone backup 2023').remove, true);
  assert.equal(row(level, 'Work documents').remove, false);
  for (const name of ['Shared with me', 'Old games']) {
    const r = row(level, name);
    assert.equal(r.expandable, false);
    assert.equal(r.bytes, null);
    await assert.rejects(be.call('storage.tree', { reportId, cardId: storage, node: r.id }), (e) => e.code === -32013 && e.data.reason === 'node_not_folder');
  }
  assert.equal(row(level, 'Shared with me').cloud, true);
  assert.equal(row(level, 'Old games').link, true);
});

test('storage.tree: refusals as the host', async () => {
  const be = adapter();
  const { reportId, storage, other } = await withReport(be);
  const dl = row(await tree(be, { reportId, cardId: storage }), 'Downloads').id;
  const fails = (p, check) => assert.rejects(be.call('storage.tree', p), check);
  await fails({ reportId, cardId: storage, node: 'C:\\Users' }, (e) => e.code === -32602 && e.data.field === 'node');
  await fails({ reportId, cardId: storage, path: 'x' }, (e) => e.code === -32602 && e.data.field === 'path');
  await fails({ reportId }, (e) => e.code === -32602 && e.data.field === 'cardId');
  await fails({ reportId, cardId: other }, (e) => e.code === -32013 && e.data.reason === 'not_storage_card');
  await fails({ reportId, cardId: other, node: dl }, (e) => e.code === -32013);
  await fails({ reportId, cardId: 'card-0000000000000000' }, (e) => e.code === -32001);
  await fails({ reportId: 'report-0000000000000000', cardId: storage }, (e) => e.code === -32001);
});

test('storage.folders: offered with the design\'s name only after the dev hook, as a host with the file seam', async () => {
  const be = adapter();
  let list = await be.call('provider.list');
  assert.ok(!list.diagnostics.some((d) => d.id === 'storage.folders'));
  await be.call('fixture.setFoldersCheck', { available: true });
  list = await be.call('provider.list');
  const d = list.diagnostics.find((x) => x.id === 'storage.folders');
  valid('provider-list', d, '#/properties/diagnostics/items');
  assert.equal(d.label, 'Biggest folders and files');
  assert.equal(d.summary, 'The biggest folders and files in your own folders.');
  assert.equal(d.tier, 'user');
});
