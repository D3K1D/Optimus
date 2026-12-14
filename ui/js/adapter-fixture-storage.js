/* Fixture adapter, m9 §20.7 part: storage.tree on storage cards, mirroring the host (src/Engine/Storage/FolderTreeService.cs,
   contracts/schemas/storage-tree.schema.json). Plugged into adapter-fixture.js. Every name and size is invented: no real
   folder is read.

   As the host: {reportId, cardId, node?}; one level at a time, biggest first, at most 25 rows and "N more"; sizes in bytes;
   a folder still counting has counting:true (the level too, with retryAfterMs) and the page asks again; node ids are
   opaque ("nd-" + 20 hex, bound to the report and the card); links and cloud items are shown and never opened; remove:true
   marks what a pending plan on the card would move to the Recycle Bin. Errors: -32602 {field} for an unknown parameter or
   node, -32001 for an unknown report or card, -32013 {reason: not_storage_card | node_not_folder}.

   Beyond the contract (fixture only):
     fixture.setTreeRemovals {reportId, cardId, names:[...]}   marks the items with these names (a pending plan's items)
     fixture.setTreeState {unavailable?, gone?: [names]}   the tree isn't available (a host without the file seam); folders
       with these names are gone when opened (node_gone). Documents › Projects is a lower bound (atLeast), Documents ›
       Private can't be read (unreadable).
     The folder "Videos to sort" counts for its first two answers, then is done (the counting state).
   Every storage card (rule or AI) opens on the same sample: the user's own folders on the drive. */
(function (root) {
  'use strict';

  var MB = 1000 * 1000, GB = 1000 * MB, MAX_ITEMS = 25, RETRY_MS = 1000;

  function file(name, bytes) { return { name: name, kind: 'file', bytes: bytes }; }
  function folder(name, children, extra) { var f = { name: name, kind: 'folder', children: children }; for (var k in extra || {}) f[k] = extra[k]; return f; }
  function range(n, make) { var a = []; for (var i = 0; i < n; i++) a.push(make(i)); return a; }

  // The sample: the user's own folders, Downloads holding what the design's preview shows.
  function sample() {
    return [
      folder('Downloads', [
        folder('Old phone backup 2023', [
          folder('DCIM', [file('IMG_2023_0412.jpg', 6 * MB)].concat(range(30, function (i) { return file('IMG_2023_' + (1000 + i) + '.jpg', 290 * MB); }))),
          folder('WhatsApp', [file('backup.crypt14', 710 * MB)])
        ]),
        file('setup-installer.exe', 1200 * MB),
        folder('Videos to sort', [file('clip-1.mp4', 2100 * MB), file('clip-2.mp4', 1700 * MB)], { countsFor: 2 }),
        folder('Game mods (old)', [file('mods.zip', 640 * MB)]),
        folder('Work documents', [file('slides.pptx', 300 * MB), file('notes.pdf', 112 * MB)]),
        folder('Shared with me', [], { cloud: true }),
        folder('Old games', [], { link: true })
      ].concat(range(10, function (i) { return file('download-' + (i < 9 ? '0' : '') + (i + 1) + '.pdf', 2 * MB + i * 10000); }))),
      folder('Desktop', [file('screenshot.png', 4 * MB)]),
      folder('Documents', [file('taxes.pdf', 3 * MB),
        // A count stopped early (a lower bound) and a folder Windows won't let Optimus read (opening it fails: unreadable).
        folder('Projects', [file('render.mov', 880 * MB), file('scene.blend', 40 * MB)], { atLeast: true }),
        folder('Private', [], { unreadable: true })]),
      folder('Pictures', [folder('Camera Roll', [file('photo.jpg', 5 * MB)])]),
      folder('Videos', [file('holiday.mp4', 2400 * MB)]),
      folder('Music', []),
      folder('Temporary files', [file('cache.tmp', 380 * MB)])
    ];
  }

  function sizeOf(n) {
    if (n.kind === 'file') return { bytes: n.bytes, files: null };
    if (n.cloud || n.link || n.unreadable) return { bytes: null, files: null, atLeast: false };
    // A count stopped early (atLeast, or a folder inside it that couldn't be read) is a lower bound, up to the top.
    var b = 0, f = 0, low = !!n.atLeast;
    n.children.forEach(function (c) { var s = sizeOf(c); b += s.bytes || 0; f += c.kind === 'file' ? 1 : (s.files || 0); low = low || !!s.atLeast || !!c.unreadable; });
    return { bytes: b, files: f, atLeast: low };
  }

  // FNV-1a over the parts, five rounds with different seeds: 20 hex characters (opaque, deterministic, never a path).
  function nodeId(parts) {
    var s = parts.join('\u0000'), out = '';
    for (var r = 0; r < 5; r++) {
      var h = (0x811c9dc5 ^ (r * 0x9e3779b1)) >>> 0;
      for (var i = 0; i < s.length; i++) { h ^= s.charCodeAt(i); h = Math.imul(h, 0x01000193) >>> 0; }
      out += ('0000000' + h.toString(16)).slice(-8).slice(0, 4);
    }
    return 'nd-' + out;
  }

  function createFixtureStorage(ctx) {
    var E = ctx.rpcError;
    var T = function () { var S = ctx.state(); S.storageTree = S.storageTree || { removals: {}, polls: {} }; return S.storageTree; };
    var nodes = {};   // id → {reportId, cardId, path: [names]} (in memory, as the host: unknown after a reload)

    function cardOf(reportId, cardId) {
      var fu = ctx.state().followups[reportId];
      if (!fu) throw E(-32001, 'not_found', { kind: 'report', id: reportId });
      var card = fu.cards[cardId];
      if (!card) throw E(-32001, 'not_found', { kind: 'card', id: cardId });
      if (card.category !== 'storage') throw E(-32013, 'invalid_state', { reason: 'not_storage_card' });
      return card;
    }

    function str(p, field, required) {
      var v = p[field];
      if (v == null) { if (required) throw E(-32602, 'invalid params', { field: field }); return null; }
      if (typeof v !== 'string' || v.length > 64) throw E(-32602, 'invalid params', { field: field });
      return v;
    }

    function tree(p) {
      Object.keys(p || {}).forEach(function (k) { if (k !== 'reportId' && k !== 'cardId' && k !== 'node') throw E(-32602, 'invalid params', { field: k }); });
      var reportId = str(p, 'reportId', true), cardId = str(p, 'cardId', true), node = str(p, 'node', false);
      if (T().unavailable) throw E(-32013, 'invalid_state', { reason: 'unavailable' });   // a host without the file seam
      cardOf(reportId, cardId);
      var level = sample(), path = [];
      if (node !== null) {
        var at = nodes[node];
        if (!at || at.reportId !== reportId || at.cardId !== cardId) throw E(-32602, 'invalid params', { field: 'node' });
        var n = null;
        at.path.forEach(function (name) { n = (n ? n.children : level).filter(function (c) { return c.name === name; })[0]; });
        if (n && (T().gone || []).indexOf(n.name) >= 0) throw E(-32013, 'invalid_state', { reason: 'node_gone' });
        if (!n || n.kind !== 'folder' || n.cloud || n.link) throw E(-32013, 'invalid_state', { reason: 'node_not_folder' });
        if (n.unreadable) throw E(-32013, 'invalid_state', { reason: 'unreadable' });
        level = n.children;
        path = at.path;
      }
      var marked = (T().removals[reportId + '|' + cardId]) || [];
      var rows = level.map(function (c) {
        var p2 = path.concat([c.name]), id = nodeId([reportId, cardId].concat(p2));
        nodes[id] = { reportId: reportId, cardId: cardId, path: p2 };
        var s = sizeOf(c), counting = false;
        if (c.countsFor) {
          var polls = T().polls[id] = (T().polls[id] || 0) + 1;
          if (polls <= c.countsFor) { counting = true; s = { bytes: polls === 1 ? null : Math.round(s.bytes / 2), files: polls === 1 ? null : 1 }; }
        }
        return {
          id: id, name: c.name, kind: c.kind, bytes: s.bytes, files: c.kind === 'folder' ? s.files : null,
          counting: counting, atLeast: !counting && !!s.atLeast, remove: marked.indexOf(c.name) >= 0,
          expandable: c.kind === 'folder' && !c.cloud && !c.link, cloud: !!c.cloud, link: !!c.link
        };
      });
      rows.sort(function (a, b) {
        var d = (b.bytes == null ? -1 : b.bytes) - (a.bytes == null ? -1 : a.bytes);
        return d !== 0 ? d : a.name.toLowerCase() < b.name.toLowerCase() ? -1 : a.name.toLowerCase() > b.name.toLowerCase() ? 1 : 0;
      });
      var shown = rows.slice(0, MAX_ITEMS), rest = rows.slice(MAX_ITEMS);
      var sum = function (list) { return list.reduce(function (t, r) { return t + (r.bytes || 0); }, 0); };
      var counting = rows.some(function (r) { return r.counting; });
      // As the host: one state for the level; no figure (null) when there is nothing to measure or nothing found yet.
      var state = node === null && !rows.length ? 'none' : counting ? 'counting' : rows.some(function (r) { return r.atLeast; }) ? 'partial' : 'complete';
      var total = state === 'none' || (counting && !sum(rows)) ? null : sum(rows);
      var out = { reportId: reportId, cardId: cardId, node: node, state: state, total: total, counting: counting, items: shown,
        more: rest.length ? { count: rest.length, bytes: sum(rest) } : null };
      if (counting) out.retryAfterMs = RETRY_MS;
      return out;
    }

    return {
      methods: {
        'storage.tree': tree,
        'fixture.setTreeState': function (p) {
          if (p && p.unavailable != null) T().unavailable = !!p.unavailable;
          if (p && p.gone != null) T().gone = (Array.isArray(p.gone) ? p.gone : []).slice();
          ctx.save();
          return { unavailable: !!T().unavailable, gone: (T().gone || []).slice() };
        },
        'fixture.setTreeRemovals': function (p) {
          cardOf(p.reportId, p.cardId);
          T().removals[p.reportId + '|' + p.cardId] = (p.names || []).slice();
          ctx.save();
          return { names: T().removals[p.reportId + '|' + p.cardId].slice() };
        }
      }
    };
  }

  createFixtureStorage.MAX_ITEMS = MAX_ITEMS;
  createFixtureStorage.nodeId = nodeId;
  if (root) { root.OptTool = root.OptTool || {}; root.OptTool.createFixtureStorage = createFixtureStorage; }
  if (typeof module !== 'undefined' && module.exports) module.exports = { createFixtureStorage: createFixtureStorage };
})(typeof window !== 'undefined' ? window : null);
