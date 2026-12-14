/* m9 §21 phase 4 (U1): command steps in plans ("checklists"), the command trail and administrator read requests with
   commands. Pure helpers that turn the host's checklist plan, its operation, agent.command items and checks requests into
   the props of the design's PlanChecklist, CommandTrail and AdminChecks (Design System Version 106, components/bundle.js).
   No React, no DOM: shared by commands-ui.js, app-flow.js and the node tests. */
(function (root) {
  'use strict';

  // design CMD_TAGS (v106): the red ("risk") badges. Red words come first in a step's badge line (the design's samples and
  // its "Windows dialogs" rule). unknownTarget is the danger badge, drawn from `danger`; irreversible is the undo badge.
  var RED_TAGS = ['deletesForGood', 'restartsNow', 'unsaved', 'encryptionOff', 'security', 'unknownTarget', 'irreversible'];
  var DANGER_TAG = 'unknownTarget';
  function isRed(t) { return RED_TAGS.indexOf(t) >= 0; }
  // The host's tags in the design's order: red first (stable), the danger tag left to `danger`.
  function stepTags(tags) {
    var list = (Array.isArray(tags) ? tags : []).filter(function (t, i, a) { return typeof t === 'string' && t !== DANGER_TAG && a.indexOf(t) === i; });
    return list.filter(isRed).concat(list.filter(function (t) { return !isRed(t); }));
  }

  // Words the design has no text for, as the host words them (src/Engine/Actions/ActionService.Checklist.cs ChecklistWords).
  // The shell sends only the code (PlanApproval FromError), so the page keeps the host's sentence for it.
  var HOST_WORDS = {
    blocked_in_sequence: 'After the steps before it, this step would do more than on its own. Optimus won’t run them together.',
    parser_unavailable: 'Optimus couldn’t check these steps together, so they can’t run together.',
    admin_steps_later: 'This ready-made change needs administrator rights, so it can’t be part of this plan yet.'
  };

  // A refused step (it can't be ticked). The guard's own refusals (tier blocked or blockedByTarget) are the design's
  // never-run step: true (NEVER_RUN), 'hardware' (NEVER_HW) or 'hidden' (NEVER_HIDDEN: code built or decoded at run time).
  // Any other refusal (admin_steps_later, needs_refused, unavailable, an expansion code, a catalog step that can't be a step)
  // keeps the host's own sentence (refusedText): the design has none for them.
  var HIDDEN_CODES = { runtime_code: 1 };
  function neverOf(s) {
    if (!s || !s.refused) return null;
    if (s.never === 'hardware') return 'hardware';
    // Design v113 item 5: a command over the length limit (the host's never "tooLong", refusal too_large).
    if (s.never === 'tooLong' || s.refused.code === 'too_large') return 'tooLong';
    if (s.tier !== 'blocked' && s.tier !== 'blockedByTarget') return null;
    return HIDDEN_CODES[s.refused.code] ? 'hidden' : true;
  }
  function refusedText(s) {
    if (!s || !s.refused || neverOf(s)) return null;
    var m = typeof s.refused.message === 'string' ? s.refused.message.trim() : '';
    return m || null;
  }

  // design PlanStep undo: 'yes' | 'no' | 'none'. A command step carries the AI's own; a catalog step's {supported, nothingToUndo}.
  function planUndo(s) {
    if (s.undo === 'yes' || s.undo === 'no' || s.undo === 'none') return s.undo;
    var u = s.undo || {};
    return u.nothingToUndo ? 'none' : u.supported ? 'yes' : 'no';
  }

  // Step states the design draws (CSTEP). The host's checklist step states are the same names.
  var STEP_STATES = { queued: 1, running: 1, done: 1, verified: 1, failed: 1, skipped: 1, notTicked: 1, undone: 1, paused: 1 };
  // A failed step's line: the design's "It ended with error code N." when there is an exit code, its "It didn't finish." for a
  // stop or a time-out; the host's own sentence where the design has no words for the cause (the program couldn't be checked,
  // the app stopped while it ran, the commands no longer matched …).
  var GENERIC_FAIL = { exit_code: 1, stopped: 1, timed_out: 1, not_started: 1, failed: 1, step_failed: 1 };
  function failNote(o) {
    if (!o || o.state !== 'failed' || o.exitCode != null) return null;
    var e = o.error;
    if (!e || GENERIC_FAIL[e.code] || typeof e.message !== 'string' || !e.message.trim()) return null;
    return e.message.trim();
  }
  function shownSignature(o) {
    if (!o) return null;
    var sig = o.signature || (Array.isArray(o.signatures) && o.signatures.length ? o.signatures[0] : null);
    return sig && typeof sig === 'object' ? { status: sig.status, publisher: sig.publisher || null, file: sig.file || null } : null;
  }

  // The plan's state as PlanChecklist names it: review | waiting | running | paused | done | partial | failed | stopped | expired.
  var OP_STATE = { running: 'running', prepared: 'running', paused: 'paused', done: 'done', partial: 'partial', failed: 'failed', stopped: 'stopped' };
  var PLAN_STATE = { approved: 'running', running: 'running', paused: 'paused', done: 'done', partial: 'partial', failed: 'failed', stopped: 'stopped', expired: 'expired' };
  // op.adminSession (prompt | window): the run is opening the helper's session (the Windows prompt, then the helper's own
  // window): the plan still waits for the user (design v107 HelperPlanWords 4).
  function checklistState(plan, op, entry) {
    if (op && op.state === 'running' && (op.adminSession === 'prompt' || op.adminSession === 'window')) return 'waiting';
    if (op && OP_STATE[op.state]) return OP_STATE[op.state];
    if (entry && entry.approving) return 'waiting';
    return PLAN_STATE[plan && plan.status] || 'review';
  }

  function hhmm(iso) {
    var d = new Date(iso);
    if (!iso || isNaN(d)) return null;
    var p = function (n) { return (n < 10 ? '0' : '') + n; };
    return p(d.getHours()) + ':' + p(d.getMinutes());
  }
  // The restore point's line while and after the plan runs (op.restorePoint {result, at}; null when not asked for). Only
  // the host's result says it was made: a run that ended without one (a Stop first, nothingRan) shows it skipped.
  function restorePointState(op) {
    var rp = op && op.restorePoint;
    if (!rp) return null;
    if (rp.result === 'created' || rp.result === 'reused') return 'done';
    if (rp.result === 'failed' || rp.result === 'declined') return 'failed';
    if (op.error && op.error.code === 'no_restore_point') return 'failed';
    var live = OP_STATE[op.state] === 'running' || op.state === 'paused';
    if (!live || op.nothingRan === true) return 'skipped';
    var started = (op.steps || []).some(function (s) { return s.state !== 'queued' && s.state !== 'notTicked'; });
    return started ? 'skipped' : 'running';
  }

  /* A checklist plan (action-plan.schema.json kind checklist) and its operation (operation.schema.json kind checklist) →
     PlanChecklist props: {state, title, reason, steps (design PlanStep, with n), restorePoint, restorePointState,
     restorePointAt, nothingRuns, adminWindow, nothingRan}. entry: the page's own {approving, ticked, blockedAt}.
     Before the run a step's needs (the host's step numbers) become the design's indexes; after it, each step reads its
     operation entry: state, output, exitCode, signature, the failure line, and whether Undo is still possible. */
  function checklistView(plan, op, entry) {
    plan = plan || {}; entry = entry || {};
    var list = Array.isArray(plan.steps) ? plan.steps : [];
    var idxOf = {}; list.forEach(function (s, i) { idxOf[s.n] = i; });
    var byN = {}; ((op && op.steps) || []).forEach(function (o) { byN[o.n] = o; });
    var state = checklistState(plan, op, entry);
    var ran = state !== 'review' && state !== 'waiting' && state !== 'expired';
    var ticked = Array.isArray(op && op.ticked) ? op.ticked : Array.isArray(entry.ticked) ? entry.ticked : null;
    var steps = list.map(function (s) {
      var command = s.kind !== 'change', undo = planUndo(s);
      var v = { n: s.n, kind: command ? 'command' : 'change', title: command ? s.title || '' : s.label || s.title || '', what: s.what || null,
        command: command ? s.command || '' : undefined, undoCommand: command ? s.undoCommand || null : undefined, undo: undo, admin: !!s.admin,
        tags: stepTags(s.tags), needs: (s.needs || []).map(function (n) { return idxOf[n]; }).filter(function (i) { return i != null; }),
        never: neverOf(s) || undefined, refusedText: refusedText(s) || undefined,
        danger: s.tier === 'danger' || (s.tags || []).indexOf(DANGER_TAG) >= 0 || undefined,
        // Design v113 item 5: why the guard made it danger (its badge and red line); absent: "Can't tell what it deletes".
        dangerReason: s.tier === 'danger' && typeof s.dangerReason === 'string' ? s.dangerReason : undefined };
      if (!command) v.rows = (s.rows || []).map(function (r) { return [r.label, r.before, r.after]; });
      if (s.refused) v.ticked = false;
      if (entry.blockedAt != null && entry.blockedAt === s.n && !ran) v.blockedText = HOST_WORDS.blocked_in_sequence;
      if (!ran) return v;
      var o = byN[s.n] || null;
      var st = s.refused ? 'never' : o && STEP_STATES[o.state] ? o.state : ticked && ticked.indexOf(s.n) < 0 ? 'notTicked' : 'queued';
      v.state = st;
      if (o) {
        if (typeof o.output === 'string') v.output = o.output;
        if (o.exitCode != null) v.exitCode = o.exitCode;
        var sig = shownSignature(o); if (sig) v.signature = sig;
        var note = failNote(o); if (note) v.note = note;
        if (o.receipt && typeof o.receipt.text === 'string') v.receipt = o.receipt.text;
        // After the run Undo follows the operation: only a step it can still undo offers it.
        if (o.undo && (st === 'done' || st === 'verified')) v.undo = o.undo.available ? 'yes' : o.undo.reason === 'nothing_to_undo' ? 'none' : 'no';
      } else if (undo === 'yes') v.undo = 'no';
      return v;
    });
    var undoPlan = !!plan.undoOf;
    var title = plan.title || (undoPlan ? (steps.length > 1 ? 'Undo ' + steps.length + ' steps' : steps[0] ? steps[0].title : '') : '');
    var why = plan.why && typeof plan.why === 'object' ? plan.why : plan.why ? { text: String(plan.why) } : null;
    var rpOffered = !undoPlan && !!(plan.restorePoint && plan.restorePoint.available);
    var rps = restorePointState(op);
    return { state: state, title: title, reason: why && why.text ? why.text : null, by: why && why.by ? why.by : null, steps: steps,
      restorePoint: rpOffered ? undefined : false, restorePointState: rps || undefined, restorePointAt: rps === 'done' ? hhmm(op.restorePoint.at) || undefined : undefined,
      nothingRuns: !!(plan.ineligible && plan.ineligible.code === 'nothing_runs'),
      // design v107: the helper's window is open (waiting); Stop came before anything ran (stopped).
      adminWindow: state === 'waiting' && !!op && op.adminSession === 'window', nothingRan: state === 'stopped' && !!op && op.nothingRan === true };
  }

  // PlanChecklist onApprove(tickedIndexes, {restorePoint}) → shell.approvePlan's params {planId, ticked: [n…], restorePoint}.
  function approvalParams(planId, steps, tickedIdx, opts) {
    var list = steps || [];
    var ticked = (tickedIdx || []).filter(function (i) { return i >= 0 && i < list.length; }).map(function (i) { return list[i].n != null ? list[i].n : i + 1; })
      .filter(function (n, i, a) { return a.indexOf(n) === i; }).sort(function (a, b) { return a - b; });
    return { planId: planId, ticked: ticked, restorePoint: !!(opts && opts.restorePoint) };
  }

  /* shell.approvePlan's answer for a checklist → what the checklist shows, or null (approved, stale, expired: handled as a
     plan). {errorCause} is a design START_ERRORS key; {error} the design's "Couldn’t start: …" with a sentence; {blockedAt}
     a step number whose line says why the steps can't run together.
       cancelled               Cancel in "Optimus · Confirm risky steps": nothing changed and the plan still waits (closed)
       unavailable action_active | scan_active | bench_active   busy | scan | benchmark
       unavailable blocked_in_sequence (n)  the step's own line (the host's sentence); without n, the footer
       unavailable parser_unavailable | admin_steps_later       the host's sentence in the footer
       unavailable too_long (Design v113 item 5)  the "This plan can't run" banner; tooLongAt: the index of the first ticked
                                                   step whose command is over the limit (steps, ticked: the plan's), else -1
       anything else (not_ticked, bad_ticks, no_restore_point, a shell error)   "Couldn’t start: Windows didn’t answer." */
  var MAX_STEP_COMMAND = 4096;
  var BUSY_CAUSE = { action_active: 'busy', scan_active: 'scan', bench_active: 'benchmark' };
  var NO_ANSWER = 'Windows didn’t answer.';
  function approvalError(r, steps, ticked) {
    var s = (r && r.status) || 'error', e = (r && r.error) || null;
    if (s === 'approved' || s === 'stale' || s === 'expired') return null;
    if (e === 'too_long') {
      var at = -1;
      (steps || []).forEach(function (st, i) {
        if (at < 0 && (!ticked || ticked.indexOf(st.n) >= 0) && typeof st.command === 'string' && st.command.length > MAX_STEP_COMMAND) at = i;
      });
      return { errorCause: null, error: null, blockedAt: null, tooLongAt: at };
    }
    if (s === 'cancelled') return { errorCause: 'closed', error: null, blockedAt: null };
    if (s === 'unavailable' && BUSY_CAUSE[e]) return { errorCause: BUSY_CAUSE[e], error: null, blockedAt: null };
    if (s === 'unavailable' && e === 'blocked_in_sequence') {
      var n = r && typeof r.n === 'number' ? r.n : null;
      return n != null ? { errorCause: null, error: null, blockedAt: n } : { errorCause: null, error: HOST_WORDS.blocked_in_sequence, blockedAt: null };
    }
    if (s === 'unavailable' && HOST_WORDS[e]) return { errorCause: null, error: HOST_WORDS[e], blockedAt: null };
    return { errorCause: null, error: NO_ANSWER, blockedAt: null };
  }

  /* ---------- The command trail (agent.command, agent.get commands) ---------- */
  // An agent.command item into the trail: replaced by id where it was, else added at the end; the newest 200 kept.
  function mergeCommand(list, item) {
    var cur = Array.isArray(list) ? list : [];
    if (!item || typeof item.id !== 'string') return cur;
    var i = -1; cur.forEach(function (c, k) { if (c.id === item.id) i = k; });
    var next = cur.slice();
    if (i >= 0) next[i] = Object.assign({}, cur[i], item); else next.push(item);
    return next.slice(-200);
  }
  // design CommandRun {command, why, state, output, admin} from the host's item (agent-task.schema.json $defs/command).
  var RUN_STATES = { running: 1, done: 1, failed: 1, stopped: 1 };
  function trailItems(list, turnId) {
    return (Array.isArray(list) ? list : []).filter(function (c) { return c && (turnId === undefined || c.turnId === turnId); }).map(function (c) {
      return { id: c.id, command: c.command, why: c.why || undefined, state: RUN_STATES[c.state] ? c.state : 'done', output: c.output || '', admin: !!c.admin };
    });
  }
  // The item running now (Stop on the trail stops it with agent.stopCommand), or null. Administrator items run in the helper.
  function runningCommand(list) {
    var r = null;
    (Array.isArray(list) ? list : []).forEach(function (c) { if (c && c.state === 'running' && !c.admin) r = c; });
    return r;
  }

  /* ---------- Administrator reads with commands (checks.schema.json request.checks[] command, why) ---------- */
  // design AdminChecks commands [{command, why}] when the request lists the AI's own commands (or the admin list's entries,
  // which carry theirs); a named check without a command shows its label in the same list. null: named checks only.
  function checkCommands(q) {
    var list = (q && q.checks) || [];
    if (!list.some(function (c) { return c && typeof c.command === 'string' && c.command; })) return null;
    return list.map(function (c) { return { command: c.command || c.label || '', why: c.command ? c.why || undefined : undefined }; });
  }

  var api = { RED_TAGS: RED_TAGS, HOST_WORDS: HOST_WORDS, stepTags: stepTags, neverOf: neverOf, refusedText: refusedText, planUndo: planUndo,
    checklistState: checklistState, checklistView: checklistView, restorePointState: restorePointState, approvalParams: approvalParams, approvalError: approvalError,
    mergeCommand: mergeCommand, trailItems: trailItems, runningCommand: runningCommand, checkCommands: checkCommands };
  if (root) { root.OptTool = root.OptTool || {}; root.OptTool.checklist = api; }
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
})(typeof window !== 'undefined' ? window : null);
