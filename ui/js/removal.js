/* Removing files, folders and programs (contracts/m9-ai-powers.md §20.7, §20.11; Design System Version 106: RecycleBinChange,
   UninstallChange, WhatsInside, RemovalWords). Two parts:
     OptTool.removal   pure helpers (no React, no DOM; node tests load this file): the date, count, size and place forms, and
                       the host's plan and operation (files.recycle, program.uninstall) and storage.tree answers turned into
                       the design's props.
     OptTool.RecycleApproval, UninstallApproval, FolderTree, CardContents (the design's components, ported word for word),
                       and StorageContents (CardContents fed by storage.tree, one level at a time).
   Every word here is the design's (RemovalWords answers the programmer's list; "As built" keeps the host's text). */
(function (root) {
  'use strict';

  /* ---------------------------------------------------------------- forms */

  // The user's Windows language: the backend's when it names one (the fixture can), else the page's (WebView2 follows
  // Windows' display language).
  function localeOf(backend) {
    var l = backend && typeof backend.windowsLocale === 'function' ? backend.windowsLocale() : null;
    if (l) return l;
    var nav = (root && root.navigator) || (typeof navigator !== 'undefined' ? navigator : null);
    return (nav && nav.language) || undefined;
  }
  function numberFormat(loc, o) {
    try { return new Intl.NumberFormat(loc || undefined, o); } catch (e) { return new Intl.NumberFormat(undefined, o); }
  }
  // Counts with the language's thousands separator ("3,120", "3.120", "3 120").
  function fmtCount(n, loc) { return numberFormat(loc).format(Number(n) || 0); }
  function plural(n, one, many, loc) { return fmtCount(n, loc) + ' ' + (Number(n) === 1 ? one : many); }
  // Sizes as the host writes them (RecycleBin.Size: 1024 steps, "0.#" in the current culture, no grouping).
  var KB = 1024, MB = KB * 1024, GB = MB * 1024;
  function fmtBytes(b, loc) {
    if (b == null || isNaN(b)) return null;
    var one = numberFormat(loc, { maximumFractionDigits: 1, useGrouping: false }), none = numberFormat(loc, { maximumFractionDigits: 0, useGrouping: false });
    return b >= GB ? one.format(b / GB) + ' GB' : b >= MB ? one.format(b / MB) + ' MB' : b >= KB ? none.format(b / KB) + ' KB' : none.format(b) + ' bytes';
  }
  // RemovalWords: dates as day, short month, year in the user's Windows language ("d MMM yyyy" with the current culture).
  function fmtDate(iso, loc) {
    if (!iso) return null;
    var d = new Date(iso);
    if (isNaN(d.getTime())) return null;
    try {
      var parts = new Intl.DateTimeFormat(loc || undefined, { day: 'numeric', month: 'short', year: 'numeric' }).formatToParts(d);
      var get = function (t) { var x = parts.filter(function (q) { return q.type === t; })[0]; return x ? x.value : null; };
      if (get('day') && get('month') && get('year')) return get('day') + ' ' + get('month') + ' ' + get('year');
    } catch (e) { /* below */ }
    return d.getDate() + ' ' + ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'][d.getMonth()] + ' ' + d.getFullYear();
  }

  /* ---------------------------------------------------------------- words (RemovalWords, RecycleBinChange, UninstallChange, WhatsInside) */

  var RECYCLE_LEFT_OUT = {
    protected: 'protected place',
    cloud: 'kept in OneDrive or another cloud folder',
    noRecycleBin: 'this drive has no Recycle Bin',
    // A link to another place, a system file, a very long path, or changed since the AI looked.
    unsafe: 'Optimus can’t move it safely'
  };
  // Put back couldn't be done (item state). Optimus never overwrites.
  var PUT_BACK_FAILED = {
    nameTaken: 'Couldn’t put back: something with the same name is there now. You can restore it from the Recycle Bin yourself.',
    binEmptied: 'Couldn’t put back: it’s no longer in the Recycle Bin.',
    folderGone: 'Couldn’t put back: the folder it came from no longer exists.'
  };
  var ITEM_STATE = {
    pending: 'Next', moving: 'Moving…', moved: 'In the Recycle Bin', inuse: 'In use · not moved', gone: 'No longer there',
    deleted: 'Deleted for good by Windows', failed: 'Couldn’t move', notRun: 'Not moved · stopped before it', restored: 'Put back', putting: 'Putting back…'
  };
  var ITEM_BAD = { inuse: true, deleted: true, failed: true };
  // Why the uninstaller didn't start (state failed, cause). Each is followed by "Nothing was changed."
  var UNINSTALL_FAIL = { open: 'Optimus couldn’t open the uninstaller.', changed: 'The uninstaller changed after you approved it, so it wasn’t started.', stopped: 'Stopped before it started.', cancelled: 'You said no at Windows’ prompt.', noStart: 'The uninstaller couldn’t start.' };
  // Why a program can't be uninstalled here (the host's refusal), after "<AI>'s plan can't be done."
  var UNINSTALL_REFUSED = { protected: 'This is Optimus itself. Uninstall it from Windows Settings.', unsupported: 'Its uninstaller isn’t a plain program Optimus can start. Use Windows Settings for this one.', notFound: 'It isn’t installed any more.', readFailed: 'Windows didn’t give Optimus the list of programs. Try again.', readUninstaller: 'Optimus couldn’t read its uninstaller.', changedSince: 'Its uninstaller changed since Claude looked. Ask again.', unknownTarget: 'Optimus couldn’t tell which installed program this is.' };
  var TREE_ERROR = { gone: 'This folder is no longer there.', notFolder: 'This can’t be opened.', unreadable: 'Optimus can’t read this folder.', unavailable: 'What’s inside isn’t available in this version.' };
  // Why a removal couldn't start (the footer line while awaiting; role alert; design v107 HelperPlanWords 1). busy, scan and
  // benchmark are the shared START_ERRORS (OptTool.approvalStartError); anything else "Couldn’t start: <error>".
  var REMOVAL_CLOSED = { recycle: 'The Windows window was closed, so nothing was moved.', putBack: 'The Windows window was closed, so nothing was put back.', uninstall: 'The Windows window was closed, so the uninstaller wasn’t started.' };
  var REMOVAL_CANCELLED = 'This was cancelled. Nothing changed.';

  /* ---------------------------------------------------------------- host shapes → design props */

  var RECYCLE = 'files.recycle', UNINSTALL = 'program.uninstall';
  function isRecycle(plan) { return !!plan && plan.kind !== 'fix' && plan.actionId === RECYCLE && !!plan.itemList; }
  function isUninstall(plan) { return !!plan && plan.kind !== 'fix' && plan.actionId === UNINSTALL; }
  function isRemoval(plan) { return isRecycle(plan) || isUninstall(plan); }
  function isPutBack(plan) { return isRecycle(plan) && plan.itemList.kind === 'putBack'; }
  var ENDED = { verified: 1, completed: 1, failed: 1, indeterminate: 1, partial: 1, declined: 1, cancelled: 1, expired: 1, rolled_back_failed: 1, stopped: 1, timed_out: 1, not_run: 1 };
  function opEnded(op) { return !!op && !!ENDED[op.state]; }

  // files.recycle: plan.itemList {kind, items [{n, name, kind, place, size, files, changed, used}], leftOut, totalBytes} and
  // op.itemList {kind, items [{n, name, state}], leftOut, done, of} → RecycleApproval {kind, state, items, total, leftOut, progress}.
  // opts.putting: item numbers a put back now running moves back (the original card's "Putting back…").
  function recycleView(plan, op, opts) {
    opts = opts || {};
    var loc = opts.locale, list = plan.itemList || { kind: 'recycle', items: [], leftOut: [], totalBytes: 0 };
    var back = list.kind === 'putBack', opList = (op && op.itemList) || null;
    var stateOf = {};
    ((opList && opList.items) || []).forEach(function (i) { stateOf[i.n] = i.state; });
    var runLeft = ((opList && opList.leftOut) || []);
    var state = !op ? 'awaiting' : !opEnded(op) ? 'moving' : null;
    var items = (list.items || []).slice().sort(function (a, b) { return a.n - b.n; }).map(function (it) {
      var s = op ? stateOf[it.n] || 'pending' : null;
      if (s === 'moved' && opts.putting && opts.putting.indexOf(it.n) >= 0) s = 'putting';
      var out = { n: it.n, name: it.name, kind: it.kind === 'folder' ? 'folder' : 'file', where: it.place || null, size: fmtBytes(it.size, loc),
        files: it.kind === 'folder' && it.files != null ? it.files : null, changed: fmtDate(it.changed, loc), used: fmtDate(it.used, loc), state: s };
      if (s === 'leftOut') {
        var why = runLeft.filter(function (l) { return l.name === it.name && RECYCLE_LEFT_OUT[l.reason]; }).pop();
        out.reason = why ? why.reason : 'unsafe';
      }
      return out;
    });
    var progress = 0;
    if (state === 'moving') {
      var first = items.map(function (i) { return i.state; }).indexOf('pending');
      if (first >= 0) { items[first].state = back ? 'putting' : 'moving'; progress = first; }
      else progress = items.length;
    }
    if (!state) {
      // Ended: Windows deleted one for good → stopped; else the operation's own end (a later put back changes the items, not it).
      var okN = items.filter(function (i) { return i.state === (back ? 'restored' : 'moved'); }).length;
      state = items.some(function (i) { return i.state === 'deleted'; }) ? 'stopped'
        : op.state === 'verified' ? 'done' : op.state === 'partial' ? 'partial' : op.state === 'failed' ? 'none' : okN > 0 ? 'partial' : 'none';
    }
    // The left-out list under the items: the reasons the design words (a put back's refusals show on the original's items).
    var leftOut = (list.leftOut || []).filter(function (l) { return !!RECYCLE_LEFT_OUT[l.reason]; }).map(function (l) { return { name: l.name, reason: l.reason }; });
    return { kind: back ? 'putBack' : 'recycle', state: state, items: items, total: fmtBytes(list.totalBytes, loc), leftOut: leftOut, progress: progress };
  }
  // The original operation's items that a put back now waiting or running moves back: [n].
  function puttingFor(entries, operationId) {
    var out = [];
    (entries || []).forEach(function (e) {
      var pl = e && e.plan;
      if (!pl || !isPutBack(pl) || pl.undoOf !== operationId || !e.op || opEnded(e.op)) return;
      (pl.itemList.items || []).forEach(function (i) { if (out.indexOf(i.n) < 0) out.push(i.n); });
    });
    return out;
  }

  // program.uninstall: plan.target {label, publisher, version, sizeBytes, program {signer, signature}} and its operation →
  // UninstallApproval {state, program, cause?, detail?, timedOut?}. The host's error: code, and under it reason (not_opened,
  // start_failed; stopped_waiting, wait_timed_out) and win32 (Windows' error number, shown "Windows error N").
  function uninstallView(plan, op, opts) {
    opts = opts || {};
    var t = plan.target || {}, g = t.program || {};
    var program = { name: t.label || plan.label, maker: t.publisher || undefined, version: t.version || undefined, size: fmtBytes(t.sizeBytes, opts.locale) || undefined,
      signed: g.signature === 'valid' && g.signer ? g.signer : undefined, signature: g.signature === 'invalid' ? 'invalid' : g.signature === 'none' ? 'unsigned' : undefined };
    var v = { state: 'awaiting', program: program };
    if (!op) return v;
    var err = op.error || {}, code = err.code, reason = err.reason;
    if (op.state === 'verified') v.state = 'done';
    else if (op.state === 'completed') v.state = 'still';
    else if (op.state === 'indeterminate' && (!code || code === 'not_confirmed')) { v.state = 'stopped'; v.timedOut = reason === 'wait_timed_out'; }
    else if (opEnded(op)) {
      v.state = 'failed';
      v.cause = code === 'uac_cancelled' ? 'cancelled' : code === 'changed_since' ? 'changed' : code === 'cancelled' ? 'stopped'
        : reason === 'not_opened' ? 'open' : 'noStart';
      if (v.cause === 'noStart' && typeof err.win32 === 'number' && err.win32 !== 0) v.detail = 'Windows error ' + err.win32;
    } else v.state = 'open';
    return v;
  }

  // An ineligible removal plan → FixPanel blocked {cause} (the design's BLOCKED_WHY) or {reason} (RemovalWords' sentence),
  // or null when the general mapping (fix-plan.js blockedCause) stands.
  var RECYCLE_CAUSE = { 'protected': 'protectedPlace', cloud_synced: 'cloud', no_recycle_bin: 'noRecycleBin', unsafe_item: 'unsafe' };
  function refusal(plan, ai) {
    var inel = (plan && plan.ineligible) || {}, code = inel.code, msg = String(inel.message || '');
    // Windows Settings for the two that send the user there (the host's manualUri).
    var settings = inel.manualUri ? { settingsUri: inel.manualUri } : {};
    if (isRecycle(plan) || (plan && plan.actionId === RECYCLE)) return RECYCLE_CAUSE[code] ? { cause: RECYCLE_CAUSE[code] } : null;
    if (!plan || plan.actionId !== UNINSTALL) return null;
    // protected: Optimus itself (category optimus) has its own sentence; drivers and the rest are the design's protectedProgram.
    if (code === 'protected') return inel.category === 'optimus' ? Object.assign({ reason: UNINSTALL_REFUSED.protected }, settings) : { cause: 'protectedProgram' };
    if (code === 'unsupported') return Object.assign({ reason: UNINSTALL_REFUSED.unsupported }, settings);
    if (code === 'not_found') return { reason: UNINSTALL_REFUSED.notFound };
    if (code === 'read_failed') return { reason: /uninstaller/.test(msg) ? UNINSTALL_REFUSED.readUninstaller : UNINSTALL_REFUSED.readFailed };
    if (code === 'changed_since' || code === 'stale_plan') return { reason: UNINSTALL_REFUSED.changedSince.replace('Claude', ai || 'Claude') };
    if (code === 'unknown_target') return { reason: UNINSTALL_REFUSED.unknownTarget };
    return null;
  }

  // action.undo for Put back (one item) and Put all back (no items: every item still in the bin).
  function putBackParams(key, operationId, n) {
    var p = { idempotencyKey: key, operationId: operationId };
    if (n != null) p.items = [n];
    return p;
  }

  // storage.tree → the design's tree items ({id, name, kind, size, files, counting, atLeast, remove, link, cloud}); children,
  // more and error come from the levels read under each folder (nodes: id → {result} | {error}).
  var TREE_REASON = { node_gone: 'gone', node_not_folder: 'notFolder', unreadable: 'unreadable' };
  function treeItems(result, nodes, loc) {
    return ((result && result.items) || []).map(function (r) {
      var it = { id: r.id, name: r.name, kind: r.kind === 'file' ? 'file' : 'folder', size: r.bytes == null ? null : fmtBytes(r.bytes, loc), files: r.kind === 'file' ? null : r.files,
        counting: !!r.counting, atLeast: !!r.atLeast, remove: !!r.remove, link: !!r.link, cloud: !!r.cloud };
      var n = nodes && nodes[r.id];
      if (n && n.error) it.error = n.error;
      else if (n && n.result) { it.children = treeItems(n.result, nodes, loc); it.more = treeMore(n.result, loc); }
      return it;
    });
  }
  function treeMore(result, loc) { var m = result && result.more; return m && m.count > 0 ? { count: m.count, size: fmtBytes(m.bytes, loc) } : undefined; }

  var removal = { localeOf: localeOf, fmtCount: fmtCount, plural: plural, fmtBytes: fmtBytes, fmtDate: fmtDate,
    isRecycle: isRecycle, isUninstall: isUninstall, isRemoval: isRemoval, isPutBack: isPutBack, opEnded: opEnded,
    recycleView: recycleView, puttingFor: puttingFor, uninstallView: uninstallView, refusal: refusal, putBackParams: putBackParams,
    treeItems: treeItems, treeMore: treeMore, TREE_REASON: TREE_REASON,
    WORDS: { REMOVAL_CLOSED: REMOVAL_CLOSED, REMOVAL_CANCELLED: REMOVAL_CANCELLED, RECYCLE_LEFT_OUT: RECYCLE_LEFT_OUT, PUT_BACK_FAILED: PUT_BACK_FAILED, ITEM_STATE: ITEM_STATE, UNINSTALL_FAIL: UNINSTALL_FAIL, UNINSTALL_REFUSED: UNINSTALL_REFUSED, TREE_ERROR: TREE_ERROR } };

  /* ---------------------------------------------------------------- components (design bundle, Version 107) */

  function cx() { return Array.prototype.filter.call(arguments, Boolean).join(' '); }
  // Why a removal couldn't start (errorCause, error): the design's removalStartError.
  function removalStartError(p, kind) {
    var c = p.errorCause, f = O() && O().approvalStartError;
    return c === 'closed' ? REMOVAL_CLOSED[kind] : c === 'cancelled' ? REMOVAL_CANCELLED : f && (c || p.error) ? f(p) : null;
  }
  function h() { var R = root.React; return R.createElement.apply(R, arguments); }
  function O() { return root.OptTool; }

  /* Move files and folders to the Recycle Bin. Every item is listed with where it is, its size and dates. */
  function RecycleApproval(p) {
    var OT = O(), Icon = OT.Icon, Button = OT.Button, SeverityBadge = OT.SeverityBadge, Logo = OT.Logo, NeuCard = OT.NeuCard, loc = p.locale;
    var st = p.state || 'awaiting', items = p.items || [], ai = p.from || 'Claude', back = p.kind === 'putBack';
    var movedN = items.filter(function (it) { return it.state === (back ? 'restored' : 'moved'); }).length;
    var deletedAt = items.map(function (it) { return it.state; }).indexOf('deleted'), anyInUse = items.some(function (it) { return it.state === 'inuse'; });
    var head = st === 'awaiting' ? h(SeverityBadge, { kind: 'exposure', icon: 'alert' }, 'Approve?')
      : st === 'moving' ? h('span', { className: 'ot-badge ot-badge-run' }, h(Logo, { size: 14, mono: true, spin: true, decorative: true }), back ? 'Putting back' : 'Moving')
        : st === 'done' ? h(SeverityBadge, { kind: 'verified' }, back ? 'Put back' : 'Moved')
          : st === 'stopped' ? h(SeverityBadge, { kind: 'threat', icon: 'stop' }, 'Stopped')
            : st === 'partial' ? h(SeverityBadge, { kind: 'exposure', icon: 'alert' }, back ? 'Partly put back' : 'Partly moved')
              : h(SeverityBadge, { kind: 'gap', icon: 'gap' }, back ? 'Nothing put back' : 'Nothing moved');
    var title = p.title || (back ? (st === 'awaiting' || st === 'moving' ? 'Put ' + plural(items.length, 'item', 'items', loc) + ' back from the Recycle Bin?' : 'Put back from the Recycle Bin')
      : st === 'awaiting' || st === 'moving' ? 'Move ' + plural(items.length, 'item', 'items', loc) + ' to the Recycle Bin?' : 'Move to the Recycle Bin');
    var banner = deletedAt >= 0 ? h('div', { className: 'ot-plan-warn', role: 'alert' }, h(Icon, { name: 'alert', size: 18 }),
      h('span', { className: 'text-callout' }, h('strong', null, 'Windows deleted ' + items[deletedAt].name + ' for good instead of moving it to the Recycle Bin, so Optimus stopped.'), ' Items after it weren’t touched.'))
      : st === 'partial' ? h('div', { className: 'ot-plan-warn is-result', role: 'alert' }, h(Icon, { name: 'alert', size: 18 }),
        h('span', { className: 'text-callout' }, h('strong', null, back ? 'Some items couldn’t be put back.' : 'Some items couldn’t be moved.'), anyInUse && !back ? ' Some are in use. Close the program using them and try again.' : ''))
        : st === 'none' ? h('div', { className: 'ot-plan-warn is-neutral', role: 'status' }, h(Icon, { name: 'gap', size: 18 }),
          h('span', { className: 'text-callout' }, h('strong', null, back ? 'Nothing was put back.' : 'Nothing was moved.'), back ? '' : anyInUse ? ' The items are in use or no longer there.' : ''))
          : st === 'done' ? h('div', { className: 'ot-plan-warn is-ok', role: 'status' }, h(Icon, { name: 'check', size: 18 }),
            h('span', { className: 'text-callout' }, h('strong', null, back ? 'Put back from the Recycle Bin.' : 'Moved to the Recycle Bin.'), back ? ' They’re where they were.' : ' The space comes back when you empty it.')) : null;
    var foot, se = st === 'awaiting' && !p.waiting && removalStartError(p, back ? 'putBack' : 'recycle');
    if (st === 'awaiting') foot = h('div', { className: 'ot-approval-actions' },
      p.waiting ? h('span', { className: 'text-mono-sm ot-muted ot-plan-count', 'aria-live': 'polite' }, 'Approve in the Windows window that opened.')
        : se ? h('span', { className: 'text-callout ot-plan-fail ot-plan-count', role: 'alert' }, se) : null,
      h(Button, { variant: 'ghost', disabled: p.waiting, onClick: p.onDecline }, p.errorCause === 'cancelled' ? 'Close' : p.inCard ? 'Not now' : 'Decline'),
      p.errorCause !== 'cancelled' && h(Button, { variant: 'primary', icon: p.waiting ? null : se ? 'repeat' : 'check', disabled: p.waiting, onClick: p.onApprove }, p.waiting ? 'Waiting…' : se ? 'Retry' : p.inCard ? 'Approve…' : 'Approve'));
    else if (st === 'moving') foot = h('div', { className: 'ot-approval-actions' },
      h('span', { className: 'text-mono-sm ot-muted ot-plan-count', 'aria-live': 'polite' }, (back ? 'Putting back ' : 'Moving ') + Math.min((p.progress || 0) + 1, items.length) + ' of ' + items.length + '…'));
    else foot = h('div', { className: 'ot-approval-actions' },
      h('span', { className: 'text-mono-sm ot-muted ot-plan-count' }, movedN + ' of ' + items.length + (back ? ' put back' : ' moved')),
      !back && movedN > 1 && p.onPutBackAll && h(Button, { variant: 'neu', icon: 'undo', onClick: p.onPutBackAll }, 'Put all back'),
      (st === 'partial' || st === 'none') && p.onRetry && h(Button, { variant: 'neu', icon: 'repeat', onClick: p.onRetry }, 'Try again'),
      p.onClose && h(Button, { variant: 'ghost', onClick: p.onClose }, 'Close'));
    return h(NeuCard, { as: 'section', className: cx('ot-approval', 'ot-recycle', 'is-' + st, p.inCard && 'is-incard', p.className), 'aria-busy': st === 'moving' || undefined },
      h('div', { className: 'ot-approval-head' }, head, p.requestedBy !== null && h('span', { className: 'text-mono-sm ot-muted' }, p.requestedBy || ai)),
      h('h3', { className: 'text-title-2' }, title),
      p.reason && h('blockquote', { className: 'ot-plan-quote text-callout' }, h('span', { className: 'ot-plan-from' }, 'From ' + ai + ': '), p.reason),
      h('div', { className: 'ot-recycle-sum' },
        h('span', { className: 'ot-step-badge text-mono-sm' }, h(Icon, { name: back ? 'undo' : 'trash', size: 12, strokeWidth: 2.25 }), back ? 'Moves back from the Recycle Bin' : 'Moves to the Recycle Bin'),
        h('span', { className: 'text-mono-sm ot-muted' }, plural(items.length, 'item', 'items', loc) + (p.total ? ' · ' + p.total : ''))),
      banner,
      h('ul', { className: 'ot-recycle-list', 'aria-label': 'Items' }, items.map(function (it, i) {
        var meta = [it.size, it.kind === 'folder' && it.files != null ? plural(it.files, 'file', 'files', loc) : null, it.changed && 'Changed ' + it.changed, it.used && 'Last used ' + it.used].filter(Boolean).join(' · ');
        var ended = st === 'done' || st === 'partial' || st === 'none' || st === 'stopped';
        return h('li', { key: it.n != null ? it.n : i, className: cx('ot-recycle-item', it.state && 'is-' + it.state) },
          h(Icon, { name: it.kind === 'folder' ? 'folder' : 'file', size: 18, className: 'ot-recycle-icon' }),
          h('div', { className: 'ot-recycle-text' },
            h('span', { className: 'text-callout ot-recycle-name' }, it.name),
            it.where && h('span', { className: 'text-mono-sm ot-muted ot-recycle-where' }, it.where),
            meta && h('span', { className: 'text-mono-sm ot-muted' }, meta),
            (ended || st === 'moving') && ITEM_STATE[it.state] && h('span', { className: cx('text-mono-sm ot-recycle-state', ITEM_BAD[it.state] ? 'ot-plan-fail' : 'ot-muted') }, ITEM_STATE[it.state]),
            it.state === 'leftOut' && h('span', { className: 'text-mono-sm ot-muted' }, 'Left out · ' + (RECYCLE_LEFT_OUT[it.reason] || RECYCLE_LEFT_OUT.unsafe)),
            ended && PUT_BACK_FAILED[it.state] && h('span', { className: 'text-callout ot-plan-fail', role: 'status' }, PUT_BACK_FAILED[it.state])),
          h('span', { className: 'ot-recycle-end' },
            ended && !back && it.state === 'moved' && p.onPutBack ? h(Button, { variant: 'ghost', size: 'sm', icon: 'undo', onClick: function () { p.onPutBack(i); } }, 'Put back')
              : it.state !== 'moved' && it.state !== 'putting' && it.state !== 'gone' && it.state !== 'deleted' && it.state !== 'restored' && !PUT_BACK_FAILED[it.state] && p.onShow && h(Button, { variant: 'ghost', size: 'sm', icon: 'folder', onClick: function () { p.onShow(i); } }, 'Show in File Explorer')));
      })),
      p.leftOut && p.leftOut.length > 0 && h('ul', { className: 'ot-plan-leftout' }, p.leftOut.map(function (x, k) {
        return h('li', { key: k, className: 'text-callout' }, h(Icon, { name: 'lock', size: 14 }), h('span', null, h('strong', null, x.name), ' · Left out: ' + (RECYCLE_LEFT_OUT[x.reason] || RECYCLE_LEFT_OUT.protected)));
      })),
      st === 'awaiting' && !back && h('p', { className: 'text-mono-sm ot-muted ot-plan-undo' }, h(Icon, { name: 'undo', size: 12 }), 'You can put them back from the Recycle Bin.'),
      st === 'awaiting' && back && h('p', { className: 'text-mono-sm ot-muted ot-plan-undo' }, h(Icon, { name: 'undo', size: 12 }), 'Each goes back to the folder it came from. Optimus never replaces anything that’s there now.'),
      h('div', { className: 'ot-approval-foot' }, foot));
  }

  /* Uninstall a classic desktop program with its own uninstaller. Can't be undone. No tick since Version 103: the red line
     and the red badge carry it. */
  function UninstallApproval(p) {
    var OT = O(), Icon = OT.Icon, Button = OT.Button, SeverityBadge = OT.SeverityBadge, Logo = OT.Logo, NeuCard = OT.NeuCard, R = root.React;
    var st = p.state || 'awaiting', g = p.program || {}, name = g.name || 'this program', ai = p.from || 'Claude';
    var head = st === 'awaiting' ? h(SeverityBadge, { kind: 'exposure', icon: 'alert' }, 'Approve?')
      : st === 'open' ? h('span', { className: 'ot-badge ot-badge-run' }, h(Logo, { size: 14, mono: true, spin: true, decorative: true }), 'Uninstaller open')
        : st === 'done' ? h(SeverityBadge, { kind: 'verified' }, 'Uninstalled')
          : st === 'still' ? h(SeverityBadge, { kind: 'exposure', icon: 'alert' }, 'Still installed')
            : st === 'stopped' ? h(SeverityBadge, { kind: 'gap', icon: 'stop' }, 'Not checked')
              : h(SeverityBadge, { kind: 'threat', icon: 'alert' }, 'Couldn’t start');
    var signer = g.signed ? 'Signed by ' + g.signed : g.signature === 'invalid' ? 'Signature not valid' : g.signature === 'unsigned' ? 'Not signed' : null;
    var rows = [['Maker', g.maker], ['Version', g.version], ['Size', g.size], ['Uninstaller', signer]].filter(function (r) { return r[1]; });
    var line = st === 'open' ? h('div', { className: 'ot-fix-line', role: 'status' }, h(Logo, { size: 16, mono: true, spin: true, decorative: true }), h('span', { className: 'text-callout' }, h('strong', null, name + '’s uninstaller is open.'), ' Finish its steps there.'))
      : st === 'done' ? h('div', { className: 'ot-plan-warn is-ok', role: 'status' }, h(Icon, { name: 'check', size: 18 }), h('span', { className: 'text-callout' }, h('strong', null, name + ' is uninstalled.'), ' To get it back, install it again.'))
        : st === 'still' ? h('div', { className: 'ot-plan-warn is-result', role: 'alert' }, h(Icon, { name: 'alert', size: 18 }), h('span', { className: 'text-callout' }, h('strong', null, 'The uninstaller closed, but ' + name + ' is still installed.')))
          : st === 'failed' ? h('div', { className: 'ot-plan-warn is-result', role: 'alert' }, h(Icon, { name: 'alert', size: 18 }), h('span', { className: 'text-callout' }, h('strong', null, UNINSTALL_FAIL[p.cause] || UNINSTALL_FAIL.noStart), ' Nothing was changed.', p.detail ? h('span', { className: 'text-mono-sm ot-muted ot-plan-detail' }, ' ' + p.detail) : null))
            : st === 'stopped' ? h('div', { className: 'ot-plan-warn is-neutral', role: 'status' }, h(Icon, { name: 'stop', size: 18 }), h('span', { className: 'text-callout' }, h('strong', null, p.timedOut ? 'Optimus stopped waiting after 30 minutes.' : 'Optimus stopped waiting.'), ' The uninstaller was left open. If you finish it, press Check again.')) : null;
    var foot, se = st === 'awaiting' && !p.waiting && removalStartError(p, 'uninstall');
    if (st === 'awaiting') foot = h('div', { className: 'ot-approval-actions' },
      p.waiting ? h('span', { className: 'text-mono-sm ot-muted ot-plan-count', 'aria-live': 'polite' }, 'Approve in the Windows window that opened.')
        : se ? h('span', { className: 'text-callout ot-plan-fail ot-plan-count', role: 'alert' }, se) : null,
      h(Button, { variant: 'ghost', disabled: p.waiting, onClick: p.onDecline }, p.errorCause === 'cancelled' ? 'Close' : p.inCard ? 'Not now' : 'Decline'),
      p.errorCause !== 'cancelled' && h(Button, { variant: 'primary', icon: p.waiting ? null : se ? 'repeat' : 'check', disabled: p.waiting, onClick: p.onApprove }, p.waiting ? 'Waiting…' : se ? 'Retry' : p.inCard ? 'Approve…' : 'Approve'));
    else if (st === 'open') foot = h('div', { className: 'ot-approval-actions' }, h(Button, { variant: 'neu', icon: 'stop', disabled: !!p.stopping, onClick: p.onStopWaiting }, 'Stop waiting'));
    else foot = h('div', { className: 'ot-approval-actions' },
      st === 'still' && p.onRetry && h(Button, { variant: 'neu', icon: 'repeat', onClick: p.onRetry }, 'Try again'),
      st === 'stopped' && p.onCheckAgain && h(Button, { variant: 'neu', icon: p.checking ? null : 'repeat', disabled: !!p.checking, onClick: p.onCheckAgain },
        // App addition (ui-standards: no width jump): Checking… keeps the width of the icon and Check again.
        p.checking ? h('span', { className: 'ot-btn-hold', 'data-hold': 'Check again' }, 'Checking…') : 'Check again'),
      p.onClose && h(Button, { variant: 'ghost', onClick: p.onClose }, 'Close'));
    return h(NeuCard, { as: 'section', className: cx('ot-approval', 'ot-uninstall', 'is-' + st, p.inCard && 'is-incard', p.className), 'aria-busy': st === 'open' || undefined },
      h('div', { className: 'ot-approval-head' }, head, p.requestedBy !== null && h('span', { className: 'text-mono-sm ot-muted' }, p.requestedBy || ai)),
      h('h3', { className: 'text-title-2' }, 'Uninstall ' + name + (st === 'awaiting' ? '?' : '')),
      p.reason && st === 'awaiting' && h('blockquote', { className: 'ot-plan-quote text-callout' }, h('span', { className: 'ot-plan-from' }, 'From ' + ai + ': '), p.reason),
      rows.length > 0 && h('dl', { className: 'ot-approval-details' }, rows.map(function (r) {
        return h(R.Fragment, { key: r[0] }, h('dt', { className: 'text-callout ot-muted' }, r[0]), h('dd', { className: 'text-callout' }, r[1]));
      })),
      line,
      st === 'awaiting' && [
        h('p', { key: 'a', className: 'text-callout' }, 'Its own uninstaller opens. Follow its steps there.'),
        h('p', { key: 'b', className: 'text-callout ot-muted' }, 'Windows may ask for administrator rights.'),
        h('div', { key: 'c', className: 'ot-plan-badges' },
          h('span', { className: 'ot-step-badge text-mono-sm' }, h(Icon, { name: 'terminal', size: 12, strokeWidth: 2.25 }), 'Runs a program'),
          h('span', { className: 'ot-step-badge text-mono-sm is-risk' }, h(Icon, { name: 'lock', size: 12, strokeWidth: 2.25 }), 'Can’t be undone')),
        h('p', { key: 'd', className: 'text-callout ot-cl-dangerline' }, h(Icon, { name: 'alert', size: 14 }), 'This can’t be undone. To get it back, install it again.')],
      h('div', { className: 'ot-approval-foot' }, foot));
  }

  // A row's size: counting so far, at least (a lower bound), not counted (link, cloud, nothing found yet).
  function treeSize(it) {
    if (it.link || it.cloud || (!it.size && !it.counting)) return 'Not counted';
    if (it.counting) return it.size ? it.size + ' so far' : 'Counting…';
    return it.atLeast ? 'at least ' + it.size : it.size;
  }
  /* What's inside a storage card's subject: folders and files, biggest first, opened level by level. Read-only.
     onOpen(id, open): a folder was opened or closed (StorageContents reads its level then). */
  function FolderTree(p) {
    var OT = O(), Icon = OT.Icon, Logo = OT.Logo, R = root.React, loc = p.locale;
    var o = R.useState({}), open = o[0], setOpen = o[1];
    function level(items, depth, more) {
      return h('ul', { className: 'ot-tree-level', role: depth ? 'group' : 'tree', 'aria-label': depth ? undefined : (p.label || 'Contents') },
        items.map(function (it) {
          var isOpen = !!open[it.id], folder = it.kind !== 'file' && !it.link && !it.cloud;
          var row = [
            folder ? h(Icon, { key: 'c', name: 'chevron', size: 12, className: cx('ot-tree-chev', isOpen && 'is-open') }) : h('span', { key: 'c', className: 'ot-tree-chev' }),
            h(Icon, { key: 'i', name: folder ? 'folder' : 'file', size: 16, className: 'ot-tree-icon' }),
            h('span', { key: 'n', className: 'ot-tree-name', title: it.name }, it.name),
            it.link && h('span', { key: 'l', className: 'ot-tree-tag text-mono-sm' }, h(Icon, { name: 'link', size: 12 }), h('span', null, 'Link')),
            it.cloud && h('span', { key: 'k', className: 'ot-tree-tag text-mono-sm' }, h(Icon, { name: 'globe', size: 12 }), h('span', null, 'Cloud folder')),
            it.remove && h('span', { key: 'r', className: 'ot-tree-remove text-mono-sm' }, h(Icon, { name: 'trash', size: 12 }), h('span', null, 'To Recycle Bin')),
            h('span', { key: 's', className: 'ot-tree-size text-mono-sm' }, treeSize(it), it.files != null && it.size && h('span', { className: 'ot-tree-files ot-muted' }, ' · ' + plural(it.files, 'file', 'files', loc)))];
          return h('li', { key: it.id, role: 'treeitem', 'aria-expanded': folder ? isOpen : undefined, className: cx('ot-tree-item', it.remove && 'is-remove') },
            folder ? h('button', { type: 'button', className: 'ot-tree-row text-callout', onClick: function () {
              setOpen(function (c) { var n = Object.assign({}, c); n[it.id] = !c[it.id]; return n; });
              if (p.onOpen) p.onOpen(it.id, !isOpen);
            } }, row)
              : h('div', { className: 'ot-tree-row text-callout' }, row),
            folder && isOpen && (it.error ? h('p', { className: 'ot-tree-wait text-mono-sm ot-muted', role: 'status' }, h(Icon, { name: 'gap', size: 12 }), TREE_ERROR[it.error] || TREE_ERROR.unreadable)
              : it.children ? level(it.children, depth + 1, it.more) : h('p', { className: 'ot-tree-wait text-mono-sm ot-muted' }, h(Logo, { size: 12, mono: true, spin: true, decorative: true }), 'Counting…')));
        }),
        more && more.count > 0 && h('li', { className: 'ot-tree-more text-mono-sm ot-muted', role: 'none' }, plural(more.count, 'more', 'more', loc) + (more.size ? ' · ' + more.size : '')));
    }
    return h('div', { className: cx('ot-tree', p.className) }, level(p.items || [], 0, p.more));
  }
  /* The card's "What's inside" disclosure around FolderTree. Design v111 (review B, C, I, J) and v112: a full-width row with
     a folder icon, the size at the right and a chevron, so it reads as something that opens. state (storage.tree): none → no
     row; counting without a total → "Measuring…" (it doesn't open); counting with a total → "… so far"; partial →
     "at least …"; complete → the size. Nothing measured and nothing listed: no row (never "0 bytes"). */
  function CardContents(p) {
    var OT = O(), Icon = OT.Icon, Expand = OT.Expand, R = root.React;
    var o = R.useState(!!p.open), open = o[0], setOpen = o[1];
    var marked = (function find(list) { return (list || []).some(function (x) { return x.remove || find(x.children); }); })(p.items);
    if (p.state) { if (p.state === 'none') return null; p = Object.assign({}, p, { measuring: p.state === 'counting' && !p.total, counting: p.state === 'counting' && !!p.total, atLeast: p.state === 'partial' }); }
    var listed = (p.items || []).length > 0, waiting = !!p.measuring && !listed;
    if (!p.measuring && !p.total && !listed && !p.error) return null;
    return h('div', { className: 'ot-contents' },
      h('button', { type: 'button', className: 'ot-contents-btn text-callout', 'aria-expanded': open, disabled: waiting, onClick: function () { setOpen(!open); if (p.onToggle) p.onToggle(!open); } },
        h(Icon, { name: 'folder', size: 16 }), 'What’s inside',
        h('span', { className: 'text-mono-sm ot-muted ot-contents-size' }, p.measuring && !p.total ? 'Measuring…' : !p.total ? '' : p.counting ? p.total + ' so far' : p.atLeast ? 'at least ' + p.total : p.total),
        !waiting && h(Icon, { name: 'chevron', size: 14, className: 'ot-contents-chev' })),
      h(Expand, { contentKey: open ? 'tree' : 'none' }, open ? h('div', { className: 'ot-contents-body' },
        h(FolderTree, { items: p.items, more: p.more, label: p.label || 'What’s inside', locale: p.locale, onOpen: p.onOpen }),
        p.error && h('p', { className: 'text-mono-sm ot-muted', role: 'status' }, TREE_ERROR[p.error] || TREE_ERROR.unavailable),
        marked && h('p', { className: 'text-mono-sm ot-muted' }, 'Items marked “To Recycle Bin” are what ' + (p.ai || 'Claude') + '’s plan would move there.')) : null));
  }
  /* CardContents fed by storage.tree (m9 §20.7): load(node) answers one level ({total, counting, retryAfterMs, items, more});
     a level still counting is asked again after retryAfterMs while the card is on screen; a folder's level is read when it is
     first opened; refreshKey (the card's plan) reads every level again, so the "To Recycle Bin" marks follow the plan.
     The card's own refusals (not a storage card, unknown report or card) show nothing; unavailable says so. */
  function StorageContents(p) {
    var R = root.React, loc = p.locale;
    var s0 = R.useState({ root: null, nodes: {}, error: null, hidden: false }), s = s0[0], set = s0[1];
    var alive = R.useRef(true), timers = R.useRef({}), loadRef = R.useRef(p.load), loaded = R.useRef({}), first = R.useRef(true);
    loadRef.current = p.load;
    function read(node) {
      var key = node || '';
      clearTimeout(timers.current[key]);
      loaded.current[key] = true;
      var pr;
      try { pr = loadRef.current(node || null); } catch (e) { pr = Promise.reject(e); }
      Promise.resolve(pr).then(function (r) {
        if (!alive.current) return;
        set(function (c) {
          var n = Object.assign({}, c);
          if (!node) { n.root = r; n.error = null; } else { n.nodes = Object.assign({}, c.nodes); n.nodes[node] = { result: r }; }
          return n;
        });
        if (r && r.counting) timers.current[key] = setTimeout(function () { if (alive.current) read(node); }, Math.max(100, r.retryAfterMs || 1000));
      }, function (e) {
        if (!alive.current) return;
        var reason = e && e.data && e.data.reason;
        set(function (c) {
          var n = Object.assign({}, c);
          if (!node) { if (reason === 'unavailable') n.error = 'unavailable'; else n.hidden = true; }
          else { n.nodes = Object.assign({}, c.nodes); n.nodes[node] = { error: TREE_REASON[reason] || 'unreadable' }; }
          return n;
        });
      });
    }
    R.useEffect(function () {
      alive.current = true;
      read(null);
      return function () { alive.current = false; Object.keys(timers.current).forEach(function (k) { clearTimeout(timers.current[k]); }); };
    }, []);
    R.useEffect(function () {
      if (first.current) { first.current = false; return; }
      Object.keys(loaded.current).forEach(function (k) { read(k || null); });
    }, [p.refreshKey]);
    // state none: the card has nothing to measure (no row at all); a null total has no figure yet (never "0 bytes").
    if (s.hidden || (s.root && s.root.state === 'none')) return null;
    var rootR = s.root, items = treeItems(rootR, s.nodes, loc);
    var lower = rootR && rootR.state ? rootR.state === 'partial' : items.some(function (i) { return i.atLeast; });
    // The row's state (design v112): the host's, else from counting / lower bound; before the first answer: measuring.
    var state = !rootR ? 'counting' : rootR.state || (rootR.counting ? 'counting' : lower ? 'partial' : 'complete');
    return h(CardContents, { ai: p.ai, locale: loc, state: s.error ? null : state, total: rootR && rootR.total != null ? fmtBytes(rootR.total, loc) : undefined, counting: !!(rootR && rootR.counting), atLeast: !!(rootR && !rootR.counting && lower),
      error: s.error || undefined, items: items, more: treeMore(rootR, loc),
      onOpen: function (id, isOpen) { if (isOpen && !s.nodes[id]) read(id); } });
  }

  if (root) {
    root.OptTool = root.OptTool || {};
    root.OptTool.removal = removal;
    root.OptTool.RecycleApproval = RecycleApproval; root.OptTool.UninstallApproval = UninstallApproval;
    root.OptTool.FolderTree = FolderTree; root.OptTool.CardContents = CardContents; root.OptTool.StorageContents = StorageContents;
  }
  if (typeof module !== 'undefined' && module.exports) module.exports = removal;
})(typeof window !== 'undefined' ? window : null);
