/* Fixture adapter, m9 §20.7 part: program.uninstall (a classic program's own uninstaller, started as the user), simulated.
   Nothing here starts anything: the "uninstaller" is a flag in the fixture's state. Plugged into adapter-fixture-actions.js
   (plans, approval, operations). It mirrors the host as built (src/Windows/Actions/Apps/ProgramUninstall.cs,
   src/Engine/Actions/ActionService.Execution.cs WaitsForUser and OperationRecheckAsync); ui/tests/fixture-host-parity.test.mjs
   checks its shapes against contracts/schemas and its words against the host's source.

     Plan (single, kind provider, privilege none, flags [irreversible, runs_code], undo unsupported): target {type:"program",
       id:"<scope>\<keyName>", scope, keyName, label, publisher, version, sizeBytes, program {path, arguments, signer, signature,
       sha256, msi, productCode}}, before {installed:true}, after {installed:false}, rows [Program: <name> → Uninstalled],
       context [[Maker,…],[Version,…],[Size,…]] where known. Ineligible: protected with its category (optimus: Optimus itself;
       driver, …: blocked cause protectedProgram) or unsupported (notPlainUninstaller), manualUri ms-settings:appsfeatures.
     Operation (the UninstallApproval states): attempted with progress "Waiting for the uninstaller" (open) → verified, result
       uninstalled (done) | completed, result still_installed (still) | indeterminate, error not_confirmed (stopped: Stop waiting,
       never ends the uninstaller; reason stopped_waiting, or wait_timed_out after 30 minutes) | failed, result not_started
       (failed: uac_cancelled, not_started with reason not_opened or start_failed and win32 when Windows gave a number,
       changed_since).
     operation.recheck {operationId} (Check again): only an indeterminate not_confirmed one → verified or completed, rechecked:true;
       anything else -32013 not_recheckable.

   Dev hooks (fixture only):
     fixture.proposeUninstall {sample?: studio | msi | unsigned | driver | optimus | script}   an assistant asks to uninstall (the card's plan)
     fixture.uninstallStart {result: started | cancelled | failed | win32 | open | changed}   how the next approved uninstaller
       starts (default started; win32: failed with Windows' error number (win32 1260); open: Optimus couldn't open it; changed:
       its file changed after approval)
     fixture.uninstallFinish {result: gone | still | timeout}   the open uninstaller: the user finished (gone), closed it (still),
       or the 30-minute wait ran out (timeout)
     fixture.setInstalled {installed}   the program's registration, as Check again will read it
     fixture.uninstallSample {sample}   the next uninstall named only by evidence resolves as this sample */
(function (root) {
  'use strict';

  var ID = 'program.uninstall';
  var MANUAL = 'ms-settings:appsfeatures';
  // The host's words (ProgramUninstallHandler); the parity test reads them in the host's source.
  var WHAT = 'Opens a program\'s own uninstaller as you, as Windows Settings does; you follow its steps. To get the program back, install it again.';
  var LABEL = 'Uninstall a program';
  var UNSUPPORTED = 'Its uninstaller isn\'t a plain program Optimus can start. Uninstall it in Windows Settings.';
  var WAITING = 'Waiting for the uninstaller';
  var GONE = 'The program is no longer in Windows\' list of installed programs: it is uninstalled. To get it back, install it again.';
  var STILL = 'The uninstaller closed, but the program is still installed.';
  var UNCONFIRMED = 'Not confirmed: Optimus stopped waiting. Check again reads whether the program is gone.';
  var STOPPED_WAITING = 'Optimus stopped waiting; the uninstaller was left open.';
  var STOPPED_LATE = 'Optimus stopped waiting after 30 minutes; the uninstaller was left open.';
  // [code, receipt text, error message when it differs (the host's detail: "Win32 error N"), error.reason, error.win32].
  var NOT_STARTED = { cancelled: ['uac_cancelled', 'Windows\' prompt was cancelled. Nothing was started.'],
    failed: ['not_started', 'The uninstaller couldn\'t start. Nothing was changed.', null, 'start_failed'],
    win32: ['not_started', 'The uninstaller couldn\'t start. Nothing was changed.', 'Win32 error 1260', 'start_failed', 1260],
    open: ['not_started', 'Optimus couldn\'t open the uninstaller. Nothing was started.', null, 'not_opened'],
    changed: ['changed_since', 'The uninstaller changed since it was approved. Nothing was started.'] };
  // The host's reasons under not_confirmed (ProgramUninstallHandler.StoppedWaiting, WaitTimedOut).
  var REASON = { stopped: 'stopped_waiting', timedOut: 'wait_timed_out', notOpened: 'not_opened', startFailed: 'start_failed' };
  var MSI = '{0E2B1A90-1C3D-4F5E-9A8B-7C6D5E4F3A2B}';

  // The fixture's installed programs (generic names; paths are what the host pins and shows).
  var SAMPLES = {
    studio: { keyName: 'Contoso Studio', scope: 'hklm64', label: 'Contoso Studio', publisher: 'Contoso Ltd', version: '4.2.1', sizeBytes: 6442450944,
      program: { path: 'C:\\Program Files\\Contoso Studio\\unins000.exe', arguments: '', signer: 'Contoso Ltd', signature: 'valid', msi: false, productCode: null } },
    msi: { keyName: MSI, scope: 'hklm64', label: 'Fabrikam Reader', publisher: 'Fabrikam', version: '2.0.0', sizeBytes: 367001600,
      program: { path: 'C:\\Windows\\System32\\msiexec.exe', arguments: '/x ' + MSI, signer: 'Microsoft Windows', signature: 'valid', msi: true, productCode: MSI } },
    unsigned: { keyName: 'Northwind Tools', scope: 'hkcu', label: 'Northwind Tools', publisher: null, version: null, sizeBytes: null,
      program: { path: 'C:\\Users\\jamie\\AppData\\Local\\Northwind\\Update.exe', arguments: '--uninstall', signer: null, signature: 'none', msi: false, productCode: null } },
    driver: { label: 'Realtek High Definition Audio Driver', protect: 'This is a driver; Optimus never removes drivers.', category: 'driver' },
    optimus: { label: 'Optimus', protect: 'This is part of Optimus.', category: 'optimus' },
    script: { label: 'Contoso Helper', unsupported: true }
  };

  /** ctx: { X, emitPlan, emitOp, journal, later, now, randomHex, save, clone, rpcError, opView, ruleOf } */
  function createFixtureUninstall(ctx) {
    var E = ctx.rpcError, clone = ctx.clone;
    function U() { var x = ctx.X(); if (!x.uninstall) x.uninstall = { installed: {}, nextStart: null }; return x.uninstall; }
    function size(b) { return b >= 1073741824 ? (Math.round(b / 107374182.4) / 10) + ' GB' : Math.max(1, Math.round(b / 1048576)) + ' MB'; }
    function hash(s) { var h = ''; for (var i = 0; h.length < 64; i++) h += ((s.charCodeAt(i % s.length) * (i + 7)) % 16).toString(16); return h; }

    // The handler's Resolve: a protected program, an unsupported uninstaller, or the plan with its pin.
    function resolve(sampleName, evidence) {
      var next = !sampleName ? U().nextSample : null;
      if (next) U().nextSample = null;
      var s = SAMPLES[sampleName || next || 'studio'];
      if (!s) throw E(-32602, 'invalid params', { field: 'sample' });
      if (evidence && evidence.value && typeof evidence.value.name === 'string') s = Object.assign({}, s, { label: evidence.value.name });
      if (s.protect) return { ineligible: { code: 'protected', message: s.protect, manualUri: MANUAL, category: s.category } };
      if (s.unsupported) return { ineligible: { code: 'unsupported', message: UNSUPPORTED, manualUri: MANUAL } };
      if (U().installed[s.scope + '\\' + s.keyName] === false) return { ineligible: { code: 'not_found', message: 'That program isn\'t installed any more. Check again.', manualUri: MANUAL } };
      var p = clone(s.program);
      p.sha256 = hash(p.path);
      var target = { type: 'program', id: s.scope + '\\' + s.keyName, scope: s.scope, keyName: s.keyName, label: s.label, publisher: s.publisher,
        version: s.version, sizeBytes: s.sizeBytes, program: { path: p.path, arguments: p.arguments, signer: p.signer, signature: p.signature, sha256: p.sha256, msi: p.msi, productCode: p.productCode } };
      var context = [];
      if (s.publisher) context.push(['Maker', s.publisher]);
      if (s.version) context.push(['Version', s.version]);
      if (s.sizeBytes) context.push(['Size', size(s.sizeBytes)]);
      return { target: target, before: { installed: true }, after: { installed: false }, what: WHAT,
        rows: [{ label: 'Program', before: s.label, after: 'Uninstalled' }], context: context, tradeoffs: [], privilege: 'none',
        flags: ['irreversible', 'runs_code'], undo: { supported: false, conditions: null },
        resources: ['appreg:' + (s.scope + '\\' + s.keyName).toLowerCase(), 'uninstall:program'] };
    }

    function finish(op, plan, state, observed, receiptText, error) {
      var x = ctx.X(), t = ctx.now();
      op.state = state; op.progress = null; op.result = observed.result;
      op.receipt = state === 'verified' ? { receiptId: 'rcpt-' + ctx.randomHex(16), verifiedAt: t, observed: clone(observed), text: receiptText, benefit: 'unmeasured' }
        : state === 'completed' ? { receiptId: 'rcpt-' + ctx.randomHex(16), completedAt: t, observed: clone(observed), text: receiptText, benefit: 'unmeasured' } : null;
      op.error = error || null;
      if (state !== 'verified' && state !== 'completed') op.observed = clone(observed); else delete op.observed;
      op.undo = { available: false, reason: state === 'verified' || state === 'completed' ? 'not_supported' : 'not_verified' };
      ctx.journal(op, state, error ? error.code : null);
      plan.status = state;
      if (state === 'verified') U().installed[plan.target.id] = false;
      ctx.emitPlan(plan); ctx.emitOp(op, null); ctx.save();
      void x;
    }

    // Approve: prepared → attempted (the uninstaller starts as the user, or Windows' prompt says no) → it stays open.
    function approve(plan) {
      plan.status = 'approved'; ctx.emitPlan(plan);
      var t = ctx.now();
      var op = { operationId: 'op-' + ctx.randomHex(16), planId: plan.planId, actionId: plan.actionId, state: 'prepared', receipt: null, undo: null, error: null,
        progress: null, findingId: plan.findingId, requestedBy: clone(plan.requestedBy), createdAt: t, updatedAt: t, steps: [] };
      ctx.journal(op, 'prepared', null);
      ctx.X().ops[op.operationId] = op;
      op._uninstall = true;
      plan.status = 'running'; ctx.emitPlan(plan); ctx.emitOp(op, null);
      var start = U().nextStart || 'started'; U().nextStart = null;
      ctx.later('op:' + op.operationId, function () {
        op.state = 'attempted'; ctx.journal(op, 'attempted', null);
        if (start !== 'started') {
          var ns = NOT_STARTED[start];
          var err = { code: ns[0], message: ns[2] || ns[1] };
          if (ns[3]) err.reason = ns[3];
          if (ns[4]) err.win32 = ns[4];
          finish(op, plan, 'failed', { installed: true, result: 'not_started' }, ns[1], err);
          return;
        }
        op.progress = WAITING; op._open = true;
        ctx.emitOp(op, op.progress); ctx.save();
      }, 300);
      ctx.save();
      return { status: 'approved', operationId: op.operationId };
    }

    function openOp() {
      var ops = ctx.X().ops;
      return Object.keys(ops).map(function (k) { return ops[k]; }).filter(function (o) { return o._uninstall && o._open && o.state === 'attempted'; })[0] || null;
    }

    // Stop waiting: ends Optimus's wait only; the "uninstaller" stays as it is. Answers the operation as it is now.
    function stop(op) {
      if (!op._open || op.state !== 'attempted') return ctx.opView(op);
      var view = ctx.opView(op);
      op._open = false;
      var plan = ctx.X().plans[op.planId];
      ctx.later('op:' + op.operationId, function () {
        finish(op, plan, 'indeterminate', { installed: true, result: 'not_confirmed' }, UNCONFIRMED, { code: 'not_confirmed', message: STOPPED_WAITING, reason: REASON.stopped });
      }, 0);
      return view;
    }

    // Check again (operation.recheck): reads the registration once; starts and ends nothing.
    function recheck(p) {
      var op = ctx.X().ops[p && p.operationId];
      if (!op) throw E(-32001, 'not_found', { kind: 'operation', id: p && p.operationId });
      if (!op._uninstall || op.state !== 'indeterminate' || !op.error || op.error.code !== 'not_confirmed') throw E(-32013, 'invalid_state', { reason: 'not_recheckable' });
      var plan = ctx.X().plans[op.planId];
      var gone = U().installed[plan.target.id] === false;
      if (gone) finish(op, plan, 'verified', { installed: false, result: 'uninstalled' }, GONE, null);
      else finish(op, plan, 'completed', { installed: true, result: 'still_installed' }, STILL, null);
      op.rechecked = true; ctx.save();
      return ctx.opView(op);
    }

    var methods = {
      'operation.recheck': recheck,
      'fixture.uninstallStart': function (p) {
        var r = p && p.result;
        if (r !== 'started' && !NOT_STARTED[r]) throw E(-32602, 'invalid params', { field: 'result' });
        U().nextStart = r; return { result: r };
      },
      'fixture.uninstallFinish': function (p) {
        var op = openOp();
        if (!op) throw E(-32013, 'invalid_state', { reason: 'not_open' });
        var plan = ctx.X().plans[op.planId];
        op._open = false;
        // timeout: the host's 30-minute wait ran out (not confirmed, the uninstaller left open).
        if (p && p.result === 'timeout') finish(op, plan, 'indeterminate', { installed: true, result: 'not_confirmed' }, UNCONFIRMED, { code: 'not_confirmed', message: STOPPED_LATE, reason: REASON.timedOut });
        else if (p && p.result === 'still') finish(op, plan, 'completed', { installed: true, result: 'still_installed' }, STILL, null);
        else finish(op, plan, 'verified', { installed: false, result: 'uninstalled' }, GONE, null);
        return ctx.opView(op);
      },
      // Browser-check hook: the next uninstall named only by evidence (a card's Fix for me, setFixReply uninstall) resolves as
      // this sample (optimus or script: refused with Windows Settings).
      'fixture.uninstallSample': function (p) {
        if (!p || !SAMPLES[p.sample]) throw E(-32602, 'invalid params', { field: 'sample' });
        U().nextSample = p.sample; ctx.save(); return { sample: p.sample };
      },
      'fixture.setInstalled': function (p) {
        var s = SAMPLES[(p && p.sample) || 'studio'];
        if (!s || !s.keyName) throw E(-32602, 'invalid params', { field: 'sample' });
        U().installed[s.scope + '\\' + s.keyName] = p.installed !== false; ctx.save();
        return { installed: p.installed !== false };
      }
    };

    return { ID: ID, resolve: resolve, approve: approve, stop: stop, recheck: recheck, methods: methods,
      catalogRow: { actionId: ID, label: LABEL, privilege: 'none', undo: false, enabled: true, kind: 'provider', group: 'apps', what: WHAT,
        flags: ['irreversible', 'runs_code'], targetKind: 'installed program (from installed apps)' } };
  }

  createFixtureUninstall.WORDS = { WHAT: WHAT, LABEL: LABEL, UNSUPPORTED: UNSUPPORTED, WAITING: WAITING, GONE: GONE, STILL: STILL, UNCONFIRMED: UNCONFIRMED,
    STOPPED_WAITING: STOPPED_WAITING, STOPPED_LATE: STOPPED_LATE, NOT_STARTED: NOT_STARTED, REASON: REASON };
  createFixtureUninstall.SAMPLES = SAMPLES;
  if (root) { root.OptTool = root.OptTool || {}; root.OptTool.createFixtureUninstall = createFixtureUninstall; }
  if (typeof module !== 'undefined' && module.exports) module.exports = { createFixtureUninstall: createFixtureUninstall };
})(typeof window !== 'undefined' ? window : null);
