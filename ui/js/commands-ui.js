/* m9 §21 phase 4 (U1): the commands UI, ported from Design System Version 106 (components/bundle.js "Commands: the plan as
   a checklist, the trail of what the AI ran, and command output"): CMD_TAGS, CommandBlock, CommandOutput, Disclose,
   CommandTrail and PlanChecklist with PlanStep. Words as the design has them. Loaded after components.js (it uses that
   file's Icon, Button, Logo, Expand, NeuCard, SeverityBadge, AskField and startError).
   App additions (each marked below): Logo's `spin` (the app's spinning gears) for the design's is-spin class; a step's
   `refusedText` (a refusal the design has no sentence for: the host's own, locked like a never-run step) and `blockedText`
   (shell.approvePlan blocked_in_sequence on that step: the host's sentence); the trail's rows keyed by the item's id;
   per-step Undo named by its step; the copy timer cleared when the block goes. */
(function () {
  var React = window.React, h = React.createElement, OT = window.OptTool;
  var Icon = OT.Icon, Button = OT.Button, Logo = OT.Logo, Expand = OT.Expand, NeuCard = OT.NeuCard, SeverityBadge = OT.SeverityBadge, AskField = OT.AskField;
  function cx() { return Array.prototype.filter.call(arguments, Boolean).join(' '); }
  function startError(p) { return OT.ui && OT.ui.startError ? OT.ui.startError(p) : null; }

  // Information badges Optimus adds from what it recognises in a command. `risk` badges are red.
  var CMD_TAGS = {
    deletes: { text: 'Deletes files', icon: 'trash' },
    deletesForGood: { text: 'Deletes files for good', icon: 'trash', risk: true },
    download: { text: 'Downloads from the internet', icon: 'globe' },
    driver: { text: 'Installs a driver', icon: 'cpu' },
    network: { text: 'Changes the network', icon: 'network' },
    offline: { text: 'Offline for a moment', icon: 'network' },
    program: { text: 'Runs a program', icon: 'terminal' },
    registry: { text: 'Edits the registry', icon: 'sliders' },
    service: { text: 'Changes a service', icon: 'sliders' },
    restart: { text: 'Restart needed', icon: 'repeat' },
    restartsNow: { text: 'Restarts the PC', icon: 'repeat', risk: true },
    signout: { text: 'Sign-out needed', icon: 'back' },
    unsaved: { text: 'May lose unsaved work', icon: 'alert', risk: true },
    slow: { text: 'Takes a while', icon: 'clock' },
    // Starts work outside the step (a WMI process, a scheduled task, a service, Shell.Application): grey, never the window.
    detached: { text: 'Keeps running on its own', icon: 'clock' },
    wipesFree: { text: 'Wipes free space', icon: 'disk' },
    encryptionOff: { text: 'Turns off drive encryption', icon: 'lock', risk: true },
    // Stops or disables antivirus, firewall, Defender real-time protection, a firewall profile, UAC or SmartScreen.
    security: { text: 'Turns off protection', icon: 'shield', risk: true },
    // Danger (§21.4): deletes or destroys, and Optimus can't work out the target in advance.
    unknownTarget: { text: 'Can’t tell what it deletes', icon: 'alert', risk: true },
    // Design v113 item 5: the step guard's danger reasons (step.dangerReason). Badge = text; the red line under the step = line.
    remote_program: { text: 'Runs a program from the internet', icon: 'globe', risk: true, line: 'This downloads a program and runs it straight away, so Optimus can’t check it first.' },
    unknown_change: { text: 'Unknown change', icon: 'alert', risk: true, line: 'Optimus doesn’t know this command, and it changes something on your PC.' },
    autostart: { text: 'Starts on its own', icon: 'repeat', risk: true, line: 'This makes something start by itself, for example when Windows starts or a program opens.' }
  };
  // A danger step's reason: s.dangerReason (a CMD_TAGS key above with a line), else the original "Can't tell what it deletes".
  function dangerTag(s) { var d = CMD_TAGS[s.dangerReason]; return d && d.line ? d : CMD_TAGS.unknownTarget; }
  // undo: 'yes' (came with an undo command, or a ready-made change Optimus can undo) | 'no' | 'none' (nothing to undo).
  var CMD_UNDO = { yes: { text: 'Can undo', icon: 'undo' }, no: { text: 'Can’t undo', icon: 'lock' }, none: { text: 'Nothing to undo', icon: 'check' },
    // A clean-up that can't be reversed (tag 'irreversible'): red, in place of the grey "Can't undo".
    irreversible: { text: 'Can’t be undone', icon: 'lock', risk: true } };
  var DANGER_LINE = 'Optimus can’t tell in advance what this will delete. It depends on what is on your PC when it runs.';
  // Per-step state words. A command is Done (Optimus can't read back what it did); a ready-made change is Verified.
  var CSTEP = { queued: 'Next', running: 'Running', done: 'Done', verified: 'Verified', failed: 'Failed', skipped: 'Skipped', notTicked: 'Not ticked', undone: 'Undone', never: 'Never run', stopped: 'Not run', paused: 'Waiting for you' };
  var SIG_WHY = { unsigned: ['This installer isn’t signed.', 'Nobody vouches for who made {file}.'], invalid: ['Its signature isn’t valid.', '{file} may have been changed after it was signed.'] };
  var NEVER_RUN = 'Optimus never runs commands like this, even with your approval.';
  // A command that builds or decodes what it runs can't be shown, so it isn't run.
  var NEVER_HIDDEN = 'Optimus only runs commands it can show you.';
  // Hardware tuning (voltages, fans) is on the never-run list too, with its own words.
  var NEVER_HW = 'Optimus never tunes hardware such as voltages or fans, even with your approval.';
  // too_long (Design v113 item 5): the command is over the length limit, so it is never shown cut or run.
  var NEVER_LONG = 'This command is too long to show in full, so Optimus won’t run it.';

  function cmdUndo(s) { return s.undo || (s.kind === 'change' ? (s.nothingToUndo ? 'none' : 'yes') : s.undoCommand ? 'yes' : 'no'); }
  // App addition: a step that can't be ticked (the design's never, or a refusal with the host's sentence).
  function locked(s) { return !!(s.never || s.refusedText); }

  // The exact command: monospace, selectable, wraps, with Copy. Several lines keep their numbers.
  function CommandBlock(p) {
    var c = React.useState(null), copied = c[0], setCopied = c[1];
    var timer = React.useRef(null);
    React.useEffect(function () { return function () { clearTimeout(timer.current); }; }, []);
    var lines = String(p.command || '').replace(/\t/g, '    ').replace(/\n$/, '').split('\n');
    function copy() {
      var done = function (ok) { setCopied(ok ? 'Copied' : 'Couldn’t copy'); clearTimeout(timer.current); timer.current = setTimeout(function () { setCopied(null); }, 2000); };
      try { navigator.clipboard.writeText(p.command).then(function () { done(true); }, function () { done(false); }); } catch (e) { done(false); }
    }
    return h('div', { className: cx('ot-cmd', p.className) },
      h('div', { className: 'ot-cmd-code text-mono-sm', role: 'region', tabIndex: 0, 'aria-label': p.label || 'Command' },
        lines.map(function (ln, i) {
          return h('div', { key: i, className: 'ot-cmd-line' }, lines.length > 1 && h('span', { className: 'ot-cmd-n', 'aria-hidden': true }, i + 1), h('span', { className: 'ot-cmd-src' }, ln || ' '));
        })),
      p.copy !== false && h('button', { type: 'button', className: 'ot-cmd-copy text-mono-sm', onClick: copy, 'aria-label': 'Copy command' }, h(Icon, { name: copied === 'Copied' ? 'check' : 'file', size: 14 }), h('span', { role: 'status' }, copied || 'Copy')));
  }

  // What a command printed: the first few lines, and the rest on request in a scrolling box.
  function CommandOutput(p) {
    var o = React.useState(!!p.open), all = o[0], setAll = o[1];
    var text = String(p.text || '').replace(/\s+$/, ''), lines = text ? text.split('\n') : [];
    var n = p.lines || 4, more = lines.length > n;
    if (!lines.length) return h('p', { className: 'text-mono-sm ot-muted ot-out-empty' }, p.emptyText || 'No output.');
    return h('div', { className: cx('ot-out', all && 'is-all', p.className) },
      h('pre', { className: 'ot-out-text text-mono-sm', tabIndex: all ? 0 : undefined, role: all ? 'region' : undefined, 'aria-label': all ? 'Output, ' + lines.length + ' lines' : undefined },
        (all || !more ? lines : (p.tail ? lines.slice(-n) : lines.slice(0, n))).join('\n')),
      more && h('button', { type: 'button', className: 'ot-out-more text-mono-sm', 'aria-expanded': all, onClick: function () { setAll(!all); } },
        h(Icon, { name: 'chevron', size: 14, className: 'ot-out-chev' }), all ? 'Show less' : 'Show all · ' + lines.length + ' lines'));
  }

  // A small disclosure: label + chevron, its content slides open.
  function Disclose(p) {
    var o = React.useState(!!p.open), open = o[0], setOpen = o[1];
    React.useEffect(function () { if (p.open) setOpen(true); }, [p.open]);
    return h('div', { className: cx('ot-disc', open && 'is-open', p.className) },
      h('button', { type: 'button', className: 'ot-disc-btn text-mono-sm', 'aria-expanded': open, onClick: function () { setOpen(!open); } },
        h(Icon, { name: 'chevron', size: 14, className: 'ot-disc-chev' }), p.label, p.meta && h('span', { className: 'ot-muted' }, ' · ' + p.meta)),
      h(Expand, { contentKey: open ? 'o' : 'c' }, open ? h('div', { className: 'ot-disc-body' }, p.children) : null));
  }

  /* The trail of read-only commands the AI ran while looking into something. Collapsed by default: one line with the
     count and the latest command; open, one row per command, each opening to its output. */
  function CommandTrail(p) {
    var cmds = p.commands || [], ai = p.ai || 'Claude';
    var o = React.useState(!!p.open), open = o[0], setOpen = o[1];
    var e = React.useState({}), ex = e[0], setEx = e[1];
    var running = !!p.running, last = cmds[cmds.length - 1];
    var n = cmds.length, word = n === 1 ? ' command' : ' commands';
    var title = running ? ai + ' is looking around' : ai + ' ran ' + n + word;
    return h('div', { className: cx('ot-trail', running && 'is-running', open && 'is-open', p.compact && 'is-compact', p.className) },
      h('div', { className: 'ot-trail-head' },
        h('button', { type: 'button', className: 'ot-trail-toggle', 'aria-expanded': open, onClick: function () { setOpen(!open); } },
          running ? h(Logo, { size: 16, mono: true, spin: true, decorative: true, className: 'is-spin' }) : h(Icon, { name: 'terminal', size: 16 }),
          h('span', { className: 'ot-trail-text' },
            h('span', { className: 'text-callout ot-trail-title' }, title, running && n > 0 && h('span', { className: 'ot-muted ot-trail-n' }, ' · ' + n)),
            !open && last && h('span', { className: 'text-mono-sm ot-muted ot-trail-last' }, last.command)),
          h(Icon, { name: 'chevron', size: 16, className: 'ot-trail-chev' })),
        running && p.onStop && h(Button, { variant: 'neu', size: 'sm', icon: 'stop', onClick: p.onStop }, 'Stop')),
      h(Expand, { contentKey: open ? 'o' : 'c' }, open ? h('div', { className: 'ot-trail-body' },
        h('ol', { className: 'ot-trail-list' }, cmds.map(function (c, i) {
          // App addition: a row is its item (by id), so a row keeps its open state as items arrive.
          var k = c.id || i, st = c.state || 'done', isOpen = !!ex[k];
          return h('li', { key: k, className: cx('ot-trail-row', 'is-' + st) },
            h('button', { type: 'button', className: 'ot-trail-cmd', 'aria-expanded': isOpen, disabled: st === 'running' && !c.output,
              onClick: function () { setEx(function (cur) { var n2 = Object.assign({}, cur); n2[k] = !cur[k]; return n2; }); } },
              h('span', { className: 'ot-trail-mark', 'aria-hidden': true }, st === 'running' ? h(Logo, { size: 12, mono: true, spin: true, decorative: true, className: 'is-spin' }) : h(Icon, { name: st === 'failed' ? 'close' : st === 'stopped' ? 'stop' : 'check', size: 12, strokeWidth: 2.5 })),
              h('span', { className: 'ot-trail-cmdtext' },
                h('span', { className: 'text-mono-sm ot-trail-src' }, c.command),
                c.why && h('span', { className: 'text-mono-sm ot-muted' }, c.why)),
              c.admin && h('span', { className: 'ot-step-badge text-mono-sm' }, h(Icon, { name: 'key', size: 12, strokeWidth: 2.25 }), 'Administrator'),
              st === 'failed' && h('span', { className: 'text-mono-sm ot-trail-fail' }, 'Failed'),
              st !== 'running' && h(Icon, { name: 'chevron', size: 14, className: 'ot-trail-rowchev' })),
            h(Expand, { contentKey: isOpen ? 'o' : 'c' }, isOpen ? h(CommandOutput, { text: c.output, open: false, lines: 6, emptyText: st === 'stopped' ? 'Stopped before it printed anything.' : 'It printed nothing.', className: 'ot-trail-out' }) : null));
        })),
        h('p', { className: 'text-mono-sm ot-muted ot-trail-note' }, p.note || 'Read-only commands run without asking. They don’t change anything.')) : null));
  }

  /* The plan as a checklist (replaces the fix review in a card, beside the chat, and the Windows approval).
     state: review | waiting (Windows asks) | running | paused | done | partial | failed | stopped | expired.
     step: { kind: 'command' | 'change', title, what, command, undoCommand, undo, admin, tags[], rows (change), needs[] (step
     indexes it depends on), never (on Optimus's never-run list), danger, signature, state, output, exitCode, note }. */
  function PlanChecklist(p) {
    var steps = (p.steps || []).slice(0, 12), ai = p.ai || 'Claude';
    var st = p.state || 'review', review = st === 'review' || st === 'waiting';
    var init = {}; steps.forEach(function (s, i) { if (locked(s) || s.ticked === false) init[i] = true; });
    var u = React.useState(init), off = u[0], setOff = u[1];
    var r = React.useState(p.restorePoint !== false), rp = r[0], setRp = r[1];
    // A step whose earlier step (needs) is unticked can't run: unticked with it.
    function isOff(i, o) { o = o || off; if (o[i] || locked(steps[i])) return true; return (steps[i].needs || []).some(function (k) { return k < i && isOff(k, o); }); }
    var tickedIdx = steps.map(function (s, i) { return i; }).filter(function (i) { return !isOff(i); });
    var anyAdmin = tickedIdx.some(function (i) { return steps[i].admin; });
    var runnable = steps.filter(function (s) { return !locked(s); }).length;
    var showRp = p.restorePoint !== null && p.restorePoint !== false && (review ? anyAdmin : !!p.restorePointState);
    var doneN = steps.filter(function (s) { return s.state === 'done' || s.state === 'verified'; }).length;
    var undoneN = steps.filter(function (s) { return s.state === 'undone'; }).length;
    var undoable = steps.filter(function (s) { return (s.state === 'done' || s.state === 'verified') && cmdUndo(s) === 'yes'; }).length;
    var failedAt = steps.map(function (s) { return s.state; }).indexOf('failed');
    var ranN = steps.filter(function (s) { return s.state && s.state !== 'notTicked' && s.state !== 'never'; }).length;
    var anyCmdDone = steps.some(function (s) { return s.kind !== 'change' && s.state === 'done'; });
    var allVerified = doneN > 0 && steps.every(function (s) { return s.state === 'verified' || s.state === 'notTicked' || s.state === 'never' || s.state === 'undone'; });
    var stateCls = { review: 'awaiting', waiting: 'awaiting', running: 'applying', done: 'verified' }[st] || st;
    var pausedAt = steps.map(function (x) { return x.state; }).indexOf('paused');
    var head = review ? h(SeverityBadge, { kind: 'exposure', icon: 'alert' }, 'Approve?')
      : st === 'paused' ? h(SeverityBadge, { kind: 'exposure', icon: 'alert' }, 'Needs you')
      : st === 'running' ? h('span', { className: 'ot-badge ot-badge-run' }, h(Logo, { size: 14, mono: true, spin: true, decorative: true, className: 'is-spin' }), 'Running')
        : st === 'done' ? h(SeverityBadge, { kind: 'verified', icon: 'check' }, allVerified ? 'Verified' : 'Done')
          : st === 'partial' ? h(SeverityBadge, { kind: 'exposure', icon: 'alert' }, 'Partly done')
            : st === 'stopped' ? h(SeverityBadge, { kind: 'gap', icon: 'stop' }, 'Stopped')
              : st === 'expired' ? h(SeverityBadge, { kind: 'gap', icon: 'clock' }, 'Out of date')
                : h(SeverityBadge, { kind: 'threat', icon: 'alert' }, 'Failed');

    function toggle(i, v) { setOff(function (cur) { var n = Object.assign({}, cur); if (v) delete n[i]; else n[i] = true; return n; }); }
    function badges(s) {
      var und = (s.tags || []).indexOf('irreversible') >= 0 ? CMD_UNDO.irreversible : CMD_UNDO[cmdUndo(s)], list = [];
      // S-7 (design v114): a command step's undo is the AI's own claim; only a ready-made change (kind change) is Optimus's "Can undo".
      if (und === CMD_UNDO.yes && s.kind !== 'change') und = { text: ai + ' says it can be undone', icon: 'undo' };
      if (s.admin) list.push(h('span', { key: 'a', className: 'ot-step-badge text-mono-sm is-admin' }, h(Icon, { name: 'key', size: 12, strokeWidth: 2.25 }), 'Administrator'));
      if (s.danger) list.push(h('span', { key: 'd', className: 'ot-step-badge text-mono-sm is-risk' }, h(Icon, { name: dangerTag(s).icon, size: 12, strokeWidth: 2.25 }), dangerTag(s).text));
      if (und) list.push(h('span', { key: 'u', className: cx('ot-step-badge text-mono-sm', und.risk && 'is-risk') }, h(Icon, { name: und.icon, size: 12, strokeWidth: 2.25 }), und.text));
      // NIT-1: the red "Starts on its own" already says it; the grey "Keeps running on its own" is left off beside it.
      (s.tags || []).forEach(function (t) { var d = CMD_TAGS[t]; if (d && !(s.danger && t === 'unknownTarget') && !(s.danger && t === 'detached' && dangerTag(s) === CMD_TAGS.autostart)) list.push(h('span', { key: t, className: cx('ot-step-badge text-mono-sm', d.risk && 'is-risk') }, h(Icon, { name: d.icon, size: 12, strokeWidth: 2.25 }), d.text)); });
      return h('div', { className: 'ot-plan-badges' }, list);
    }
    function rowLine(rw) {
      var same = rw.length < 3 || rw[2] == null || rw[1] === rw[2];
      return h('div', { key: rw[0], className: cx('ot-plan-row text-mono-sm', same && 'is-name') },
        h('span', { className: 'ot-muted' }, rw[0]),
        same ? h('span', { className: 'ot-diff-after' }, rw[1]) : [h('span', { key: 'b', className: 'ot-diff-before' }, rw[1]),
          h(Icon, { key: 'a', name: 'arrow', size: 14, className: 'ot-muted' }), h('span', { key: 'c', className: 'ot-diff-after' }, rw[2])]);
    }
    function mark(ss, i) {
      return ss === 'done' || ss === 'verified' ? h(Icon, { name: 'check', size: 14, strokeWidth: 2.5 }) : ss === 'failed' ? h(Icon, { name: 'close', size: 14, strokeWidth: 2.5 })
        : ss === 'paused' ? h(Icon, { name: 'alert', size: 14, strokeWidth: 2.25 }) : ss === 'running' ? h(Logo, { size: 14, mono: true, spin: true, decorative: true, className: 'is-spin' }) : ss === 'undone' ? h(Icon, { name: 'undo', size: 14 })
          : ss === 'never' ? h(Icon, { name: 'lock', size: 13 }) : ss === 'skipped' || ss === 'notTicked' || ss === 'stopped' ? h(Icon, { name: 'minus', size: 14 }) : i + 1;
    }

    var rpRow = showRp && (function () {
      var rs = p.restorePointState;
      return h('li', { className: cx('ot-cl-step is-rp', !review && rs && 'is-' + rs) },
        review ? h('span', { className: 'ot-cl-check' }, h('input', { type: 'checkbox', id: (p.idBase || 'cl') + '-rp', checked: rp, disabled: st === 'waiting', onChange: function (e) { setRp(e.target.checked); } }))
          : h('span', { className: 'ot-plan-num text-mono-sm', 'aria-hidden': true }, rs === 'done' ? h(Icon, { name: 'check', size: 14, strokeWidth: 2.5 }) : rs === 'running' ? h(Logo, { size: 14, mono: true, spin: true, decorative: true, className: 'is-spin' }) : rs === 'failed' ? h(Icon, { name: 'close', size: 14, strokeWidth: 2.5 }) : h(Icon, { name: 'history', size: 14 })),
        h('div', { className: 'ot-plan-body' },
          h('div', { className: 'ot-plan-top' },
            review ? h('label', { htmlFor: (p.idBase || 'cl') + '-rp', className: 'text-callout ot-plan-title' }, 'Make a restore point first') : h('span', { className: 'text-callout ot-plan-title' }, 'Restore point'),
            !review && rs && h('span', { className: cx('ot-plan-state text-mono-sm', 'is-' + rs) }, rs === 'done' ? (p.restorePointAt || 'Made') : CSTEP[rs] || '')),
          review && h('p', { className: 'text-callout ot-muted ot-plan-does' }, 'So Windows can go back to how it is now. Your files aren’t included.')));
    })();

    var list = st !== 'expired' && h('ol', { className: 'ot-plan ot-cl' }, rpRow, steps.map(function (s, i) {
      var ss = review ? null : s.state || 'queued', offNow = isOff(i), lk = locked(s), byNeeds = !off[i] && !lk && offNow;
      var laterOn = review && off[i] && !lk && steps.some(function (x, k) { return k > i && !isOff(k) && !(x.needs || []).length; });
      var id = (p.idBase || 'cl') + '-s' + i, cmd = s.kind !== 'change' && s.command;
      var showOut = !review && cmd && (ss === 'running' || ss === 'done' || ss === 'failed' || ss === 'paused') && (s.output || ss !== 'running');
      var lockLine = s.never ? (s.never === 'hidden' ? NEVER_HIDDEN : s.never === 'tooLong' ? NEVER_LONG : s.never === 'hardware' ? NEVER_HW : NEVER_RUN) : s.refusedText;
      return h('li', { key: s.n != null ? 'n' + s.n : i, className: cx('ot-cl-step', review && offNow && 'is-off', lk && 'is-never', ss && 'is-' + ss) },
        review ? h('span', { className: 'ot-cl-check' }, h('input', { type: 'checkbox', id: id, checked: !offNow, disabled: lk || byNeeds || st === 'waiting', 'aria-describedby': lk || byNeeds ? id + '-n' : undefined, onChange: function (e) { toggle(i, e.target.checked); } }))
          : h('span', { className: 'ot-plan-num text-mono-sm', 'aria-hidden': true }, mark(ss, i)),
        h('div', { className: 'ot-plan-body' },
          h('div', { className: 'ot-plan-top' },
            review ? h('label', { htmlFor: id, className: 'text-callout ot-plan-title' }, s.title) : h('span', { className: 'text-callout ot-plan-title' }, s.title),
            !review && h('span', { className: cx('ot-plan-state text-mono-sm', 'is-' + ss) }, CSTEP[ss] || '')),
          s.what && h('p', { className: 'text-callout ot-muted ot-plan-does' }, s.what),
          lk ? h('p', { id: id + '-n', className: 'text-callout ot-cl-never' }, h(Icon, { name: 'lock', size: 14 }), lockLine)
            : [s.rows && s.rows.length > 0 && h('div', { key: 'r', className: 'ot-plan-rows' }, s.rows.slice(0, 4).map(rowLine)),
              review && h(React.Fragment, { key: 'b' }, badges(s)),
              s.danger && h('p', { key: 'dg', className: 'text-callout ot-cl-dangerline' }, h(Icon, { name: 'alert', size: 14 }), s.dangerText || dangerTag(s).line || DANGER_LINE),
              !review && s.danger && h(React.Fragment, { key: 'db' }, h('div', { className: 'ot-plan-badges' }, h('span', { className: 'ot-step-badge text-mono-sm is-risk' }, h(Icon, { name: dangerTag(s).icon, size: 12, strokeWidth: 2.25 }), dangerTag(s).text))),
              byNeeds && h('p', { key: 'n', id: id + '-n', className: 'text-callout ot-muted ot-cl-dep' }, 'Needs step ' + ((s.needs || []).filter(function (k) { return isOff(k); })[0] + 1) + ', which isn’t ticked.'),
              laterOn && h('p', { key: 'l', className: 'text-callout ot-muted ot-cl-dep' }, h(Icon, { name: 'alert', size: 12 }), 'Later steps may need this one.'),
              // App addition: shell.approvePlan refused the plan in order at this step (the host's sentence).
              review && s.blockedText && h('p', { key: 'bs', className: 'text-callout ot-plan-fail', role: 'alert' }, s.blockedText),
              cmd && (review || !showOut) && h(Disclose, { key: 'c', label: 'Command', meta: s.command.split('\n').length > 1 ? s.command.split('\n').length + ' lines' : null }, h(CommandBlock, { command: s.command })),
              showOut && h(Disclose, { key: 'o', label: ss === 'running' ? 'Output so far' : 'Command and output', open: ss === 'failed' || ss === 'paused' },
                h(CommandBlock, { command: s.command }),
                h(CommandOutput, { text: s.output, tail: ss === 'running', lines: 4, emptyText: ss === 'running' ? 'Nothing printed yet.' : 'It printed nothing.' })),
              !review && s.signature && s.signature.status === 'signed' && h('p', { key: 'sg', className: 'text-callout ot-muted ot-cl-signed' }, h(Icon, { name: 'shield', size: 12 }), 'Signed by ' + s.signature.publisher),
              !review && (ss === 'done' || ss === 'verified') && (s.tags || []).indexOf('detached') >= 0 && h('p', { key: 'dt', className: 'text-callout ot-muted ot-cl-signed' }, h(Icon, { name: 'clock', size: 12 }), 'Part of this keeps running on its own, so Optimus can’t tell if it worked.'),
              !review && ss === 'paused' && s.signature && SIG_WHY[s.signature.status] && h('div', { key: 'pz', className: 'ot-plan-warn is-result ot-cl-paused', role: 'alert' }, h(Icon, { name: 'alert', size: 18 }),
                h('div', { className: 'ot-plan-warn-body' },
                  h('span', { className: 'text-callout' }, h('strong', null, SIG_WHY[s.signature.status][0]), ' ', SIG_WHY[s.signature.status][1].replace('{file}', s.signature.file || 'this file'), ' The plan is paused here.'),
                  h('div', { className: 'ot-approval-actions ot-cl-paused-actions' },
                    p.confirmingRunAnyway && h('span', { className: 'text-mono-sm ot-muted ot-plan-count', 'aria-live': 'polite' }, 'Confirm in the window that opened.'),
                    h(Button, { variant: 'ghost', size: 'sm', disabled: !!p.confirmingRunAnyway, onClick: function () { if (p.onRunAnyway) p.onRunAnyway(i); } }, p.confirmingRunAnyway ? 'Waiting…' : 'Run it anyway…'),
                    h(Button, { variant: 'primary', size: 'sm', icon: 'stop', disabled: !!p.confirmingRunAnyway, onClick: p.onStop }, 'Stop the plan')))),
              !review && ss === 'failed' && h('p', { key: 'f', className: 'text-callout ot-plan-fail' }, s.note || (s.exitCode != null ? 'It ended with error code ' + s.exitCode + '.' : 'It didn’t finish.')),
              !review && ss === 'verified' && s.receipt && h('p', { key: 'v', className: 'text-callout ot-plan-receipt' }, s.receipt)]),
        !review && (ss === 'done' || ss === 'verified') && cmdUndo(s) === 'yes' && p.onUndoStep && h('span', { className: 'ot-plan-end' }, h(Button, { variant: 'ghost', size: 'sm', icon: 'undo', 'aria-label': 'Undo: ' + s.title, onClick: function () { p.onUndoStep(i); } }, 'Undo')));
    }));

    var nTick = tickedIdx.length;
    var banner = null;
    // Design v113 item 5: the shell refused the run because a ticked step is too long to show in full (too_long).
    if (review && p.tooLongAt != null) banner = h('div', { className: 'ot-plan-warn is-neutral', role: 'alert' }, h(Icon, { name: 'lock', size: 18 }),
      h('span', { className: 'text-callout' }, h('strong', null, 'This plan can’t run. Nothing was changed.'), p.tooLongAt >= 0 ? ' Step ' + (p.tooLongAt + 1) + ' is too long to show in full.' : ' One step is too long to show in full.'));
    else if (st === 'failed' && p.restorePointState === 'failed') banner = h('div', { className: 'ot-plan-warn is-result', role: 'alert' }, h(Icon, { name: 'alert', size: 18 }),
      h('span', { className: 'text-callout' }, h('strong', null, 'Couldn’t make a restore point, so nothing was run.'), ' Untick it to run the plan without one.'));
    else if ((st === 'partial' || st === 'failed') && failedAt >= 0) banner = h('div', { className: 'ot-plan-warn is-result', role: 'alert' }, h(Icon, { name: 'alert', size: 18 }),
      h('span', { className: 'text-callout' }, h('strong', null, 'Step ' + (failedAt + 1) + ' failed.'), ' ', doneN ? 'The steps before it ran. Later steps were skipped.' : 'Later steps were skipped. Nothing else was run.'));
    else if (st === 'stopped') banner = h('div', { className: 'ot-plan-warn is-neutral', role: 'status' }, h(Icon, { name: 'stop', size: 18 }),
      h('span', { className: 'text-callout' }, h('strong', null, p.nothingRan ? 'Stopped before anything ran.' : 'Stopped.'), p.nothingRan ? ' Nothing changed.' : ' Later steps were skipped.'));
    else if (st === 'expired') banner = h('div', { className: 'ot-plan-warn is-neutral', role: 'note' }, h(Icon, { name: 'clock', size: 18 }),
      h('span', { className: 'text-callout' }, h('strong', null, 'This plan is out of date.'), ' Ask again for a new one.'));

    var count = undoneN ? undoneN + ' undone' + (doneN ? ' · ' + doneN + ' kept' : '') : ranN && !doneN ? 'Nothing was changed' : doneN + ' of ' + ranN + ' done';
    var foot;
    if (review) foot = h('div', { className: 'ot-approval-actions' },
      p.onBack && h(Button, { variant: 'ghost', icon: 'back', className: 'ot-plan-back', onClick: p.onBack }, 'Back'),
      // Design v111 (review 8): the administrator line carries the key icon, in sans, as the ApprovalCard does.
      st !== 'waiting' && !startError(p) && runnable && anyAdmin
        ? h('span', { className: 'text-callout ot-muted ot-plan-count ot-plan-admin', 'aria-live': 'polite' }, h(Icon, { name: 'key', size: 14 }), 'Windows asks once for administrator rights.')
        : h('span', { className: 'text-mono-sm ot-muted ot-plan-count', 'aria-live': 'polite' },
          st === 'waiting' ? (p.adminWindow ? 'Check the steps in the window that opened, then press Run.' : 'Approve in the Windows prompt.') : startError(p) || (!runnable ? 'Nothing in this plan can run.' : nTick + ' of ' + runnable + ' ticked')),
      h(Button, { variant: 'ghost', disabled: st === 'waiting', onClick: p.onDecline }, p.inCard ? 'Not now' : 'Decline'),
      h(Button, { variant: 'primary', icon: st === 'waiting' ? null : 'check', disabled: st === 'waiting' || !nTick, onClick: function () { if (p.onApprove) p.onApprove(tickedIdx, { restorePoint: showRp && rp }); } },
        st === 'waiting' ? 'Waiting…' : !nTick ? 'Run' : nTick === 1 ? 'Run 1 step' : 'Run ' + nTick + ' steps'));
    else if (st === 'paused') foot = h('div', { className: 'ot-approval-actions' }, h('span', { className: 'text-mono-sm ot-muted ot-plan-count', 'aria-live': 'polite' }, 'Paused at step ' + (pausedAt + 1) + ' of ' + ranN));
    else if (st === 'running') foot = h('div', { className: 'ot-approval-actions' },
      h('span', { className: 'text-mono-sm ot-muted ot-plan-count', 'aria-live': 'polite' }, p.stopping ? 'Stopping after this step…' : 'Step ' + Math.min(doneN + 1, ranN) + ' of ' + ranN),
      p.onStop && h(Button, { variant: 'neu', icon: 'stop', disabled: p.stopping, onClick: p.onStop }, p.stopping ? 'Stopping…' : 'Stop after this step'));
    else foot = h('div', { className: 'ot-approval-actions' },
      h('span', { className: 'text-mono-sm ot-muted ot-plan-count' }, st === 'expired' ? '' : count),
      undoable > 1 && p.onUndoAll && h(Button, { variant: 'neu', icon: 'undo', onClick: p.onUndoAll }, 'Undo all'),
      (st === 'partial' || st === 'failed') && p.onAskAgain && h(Button, { variant: 'neu', icon: 'spark', onClick: p.onAskAgain }, 'Ask ' + ai),
      p.onClose && h(Button, { variant: 'ghost', onClick: p.onClose }, 'Close'));

    return h(NeuCard, { as: 'section', className: cx('ot-approval', 'ot-checklist', 'is-' + stateCls, p.inCard && 'is-incard', p.className), 'aria-busy': st === 'running' || undefined, 'aria-label': p.title },
      h('div', { className: 'ot-approval-head' }, head, p.requestedBy !== null && !p.inCard && h('span', { className: 'text-mono-sm ot-muted' }, p.requestedBy || ai)),
      h('h3', { className: 'text-title-2' }, p.title),
      p.reason && st !== 'expired' && h('blockquote', { className: 'ot-plan-quote text-callout' }, h('span', { className: 'ot-plan-from' }, 'From ' + ai + ': '), p.reason),
      st === 'running' && h('div', { className: 'ot-track', role: 'progressbar', 'aria-label': 'Steps done', 'aria-valuenow': doneN, 'aria-valuemin': 0, 'aria-valuemax': ranN }, h('span', { style: { width: (ranN ? doneN / ranN * 100 : 0) + '%' } })),
      banner,
      list,
      review && p.onChangeRequest && h(AskField, { placeholder: 'Change something…', onSend: p.onChangeRequest, className: 'ot-plan-change' }),
      !review && anyCmdDone && st !== 'running' && st !== 'paused' && h('p', { className: 'text-callout ot-muted ot-cl-donenote' }, 'Done means the command finished. Optimus can’t check what it changed.'),
      h('div', { className: 'ot-approval-foot' }, foot));
  }

  OT.CMD_TAGS = CMD_TAGS;
  OT.CommandBlock = CommandBlock; OT.CommandOutput = CommandOutput; OT.CommandTrail = CommandTrail; OT.PlanChecklist = PlanChecklist;
  OT.Disclose = Disclose;   // m9 §21 phase 6: the found block's sources (found-ui.js)
})();
