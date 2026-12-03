/* m9 §21 phase 6: cards the AI makes, ported from Design System Version 107 (components/bundle.js "Cards the AI makes: what
   it found, shown plainly, with the evidence it looked at"): FoundMeter, FoundBlock, GuideSteps and ExplainPanel. Words as the
   design has them. Loaded after commands-ui.js (it uses Icon, Button, CommandBlock, CommandOutput and Disclose).
   App additions (each marked below): the guide step's `open` is a place id from the host's allowlist, shown with its button
   word (guideOpenLabel); steps capped at the host's 8; a diagnostic reading's output without a command. */
(function () {
  var React = window.React, h = React.createElement, OT = window.OptTool;
  var Icon = OT.Icon, Button = OT.Button;
  function cx() { return Array.prototype.filter.call(arguments, Boolean).join(' '); }

  var FOUND_SRC = { command: 'terminal', log: 'list', scan: 'scan', reading: 'pulse', file: 'file' };
  function FoundMeter(m) {
    var pct = Math.max(0, Math.min(100, m.value / m.max * 100)), mk = m.mark != null ? Math.max(0, Math.min(100, m.mark / m.max * 100)) : null;
    var over = m.mark != null && m.value >= m.mark;
    return h('div', { className: cx('ot-found-meter', over && 'is-over') },
      h('div', { className: 'ot-found-meter-top' },
        h('span', { className: 'text-callout' }, m.label),
        h('span', { className: 'text-mono-sm' }, h('strong', null, m.value + (m.unit ? ' ' + m.unit : '')), h('span', { className: 'ot-muted' }, ' of ' + m.max + (m.unit ? ' ' + m.unit : '')))),
      h('div', { className: 'ot-found-bar', role: 'img', 'aria-label': m.label + ': ' + m.value + ' of ' + m.max + (m.unit ? ' ' + m.unit : '') + (m.markLabel ? ', ' + m.markLabel + ' at ' + m.mark : '') },
        h('span', { className: 'ot-found-fill', style: { width: pct + '%' } }),
        mk != null && h('span', { className: 'ot-found-mark', style: { left: mk + '%' } })),
      (m.markLabel || m.note) && h('div', { className: 'text-mono-sm ot-muted ot-found-meter-note' }, [m.markLabel && 'Line: ' + m.markLabel + (m.mark != null ? ' (' + m.mark + (m.unit ? ' ' + m.unit : '') + ')' : ''), m.note].filter(Boolean).join(' · ')));
  }
  function FoundBlock(p) {
    var f = p.found || {}, ai = f.by || p.ai || 'Claude';
    var ev = React.useState(false), allEv = ev[0], setAllEv = ev[1];
    var facts = (f.facts || []).slice(0, 6), events = f.events || [], shownEv = allEv ? events.slice(0, 20) : events.slice(0, 4);
    var srcs = (f.sources || []).slice(0, 12);
    return h('div', { className: 'ot-found' },
      f.summary && h('p', { className: 'text-callout ot-found-summary' }, f.summary),
      facts.length > 0 && h('dl', { className: 'ot-found-facts' }, facts.map(function (x, i) {
        return h('div', { key: i, className: cx('ot-found-fact', x.tone && 'is-' + x.tone) }, h('dt', { className: 'text-mono-sm ot-muted' }, x.label), h('dd', { className: 'text-callout' }, x.value));
      })),
      f.meter && FoundMeter(f.meter),
      events.length > 0 && h('div', { className: 'ot-found-events' },
        f.eventsTitle && h('div', { className: 'text-caption ot-muted' }, f.eventsTitle),
        h('ol', { className: 'ot-found-timeline' }, shownEv.map(function (x, i) {
          return h('li', { key: i, className: cx(x.tone && 'is-' + x.tone) }, h('span', { className: 'text-mono-sm ot-muted ot-found-at' }, x.at), h('span', { className: 'text-callout' }, x.text));
        })),
        events.length > 4 && h('button', { type: 'button', className: 'ot-out-more text-mono-sm', 'aria-expanded': allEv, onClick: function () { setAllEv(!allEv); } },
          h(Icon, { name: 'chevron', size: 14, className: 'ot-out-chev' }), allEv ? 'Show fewer' : 'Show all ' + events.length)),
      srcs.length > 0 && h(OT.Disclose, { label: 'What ' + ai + ' looked at', meta: String(srcs.length), className: 'ot-found-src' },
        h('ul', { className: 'ot-found-srclist' }, srcs.map(function (s, i) {
          var body = s.command ? h(React.Fragment, null, h(OT.CommandBlock, { command: s.command }), s.output != null && h(OT.CommandOutput, { text: s.output, lines: 4 }))
            // App addition: a diagnostic's reading has output and no command (the design's "Details").
            : s.output != null ? h(OT.CommandOutput, { text: s.output, lines: 4 }) : null;
          return h('li', { key: i },
            h('div', { className: 'ot-found-srchead' }, h(Icon, { name: FOUND_SRC[s.kind] || 'report', size: 14 }), h('span', { className: 'text-callout' }, s.label),
              s.evidenceId && p.onCite && h('button', { type: 'button', className: 'ot-cite text-mono-sm', onClick: function () { p.onCite(s.evidenceId); } }, h(Icon, { name: 'report', size: 12 }), 'Open in report')),
            body && h(OT.Disclose, { label: s.kind === 'command' ? 'Command and output' : 'Details' }, body));
        }))));
  }

  // The button word for a guide step's place id (the host's allowlist, GuidePlaces). Design v108: "Open " + the name Windows
  // shows, with the sliders icon; a Settings page uses "Open settings".
  var GUIDE_OPEN = {
    device_manager: 'Open Device Manager',
    task_manager: 'Open Task Manager',
    event_viewer: 'Open Event Viewer',
    disk_management: 'Open Disk Management',
    services: 'Open Services',
    reliability_monitor: 'Open Reliability Monitor'
  };
  function isSettingsPlace(id) { return typeof id === 'string' && /^(ms-settings:|windowsdefender:\/\/)/.test(id); }
  function guideOpenLabel(id) { return GUIDE_OPEN[id] || (isSettingsPlace(id) ? 'Open settings' : null); }

  /* Guide: steps the user does, with a tick each (just for them) and Check again when the AI can look again. */
  function GuideSteps(p) {
    var d = React.useState({}), done = d[0], setDone = d[1], ai = p.ai || 'Claude';
    var steps = (p.steps || []).slice(0, 8), n = steps.filter(function (s, i) { return done[i]; }).length;
    return h('div', { className: 'ot-guide-steps' },
      h('div', { className: 'ot-fix-line', role: 'note' }, h(Icon, { name: 'sliders', size: 16 }), h('span', { className: 'text-callout' }, h('strong', null, p.title || 'You do this one.'), p.intro ? ' ' + p.intro : '')),
      h('ol', { className: 'ot-plan ot-cl' }, steps.map(function (s, i) {
        var id = (p.idBase || 'gs') + '-' + i, open = s.open ? guideOpenLabel(s.open) || s.open : null;
        return h('li', { key: i, className: cx('ot-cl-step', done[i] && 'is-ticked-done') },
          h('span', { className: 'ot-cl-check' }, h('input', { type: 'checkbox', id: id, checked: !!done[i], onChange: function (e) { var v = e.target.checked; setDone(function (c) { var x = Object.assign({}, c); x[i] = v; return x; }); } })),
          h('div', { className: 'ot-plan-body' },
            h('label', { htmlFor: id, className: 'text-callout ot-plan-title' }, s.text),
            s.detail && h('p', { className: 'text-callout ot-muted ot-plan-does' }, s.detail),
            open && h('span', null, h(Button, { variant: 'ghost', size: 'sm', icon: 'sliders', onClick: function () { if (p.onOpen) p.onOpen(i); } }, open))));
      })),
      p.recheck && h('p', { className: cx('ot-fix-line text-callout', p.recheck === 'gone' && 'is-ok'), role: 'status' }, h(Icon, { name: p.recheck === 'gone' ? 'check' : 'repeat', size: 16 }),
        p.recheck === 'gone' ? ai + ' looked again: it’s fixed.' : ai + ' looked again: it’s still happening.'),
      h('div', { className: 'ot-approval-actions' },
        h('span', { className: 'text-mono-sm ot-muted ot-plan-count' }, n + ' of ' + steps.length + ' done'),
        p.onClose && h(Button, { variant: 'ghost', size: 'sm', onClick: p.onClose }, 'Close'),
        p.onCheckAgain && h(Button, { variant: n === steps.length ? 'primary' : 'neu', size: 'sm', icon: 'repeat', disabled: p.checking, onClick: p.onCheckAgain }, p.checking ? 'Looking…' : 'Check again')));
  }

  /* Explain: the AI's plain explanation in the card, then the way on (guide or fix). */
  function ExplainPanel(p) {
    var ai = p.ai || 'Claude', paras = String(p.text || '').split(/\n\n+/);
    return h('div', { className: 'ot-explain' },
      h('div', { className: 'text-caption ot-muted ot-answer-from' }, h(Icon, { name: 'spark', size: 14 }), ai),
      paras.map(function (t, i) { return h('p', { key: i, className: 'text-callout' }, t); }),
      h('div', { className: 'ot-approval-actions' },
        p.onClose && h(Button, { variant: 'ghost', size: 'sm', onClick: p.onClose }, 'Close'),
        p.onGuide && h(Button, { variant: p.onFix ? 'neu' : 'primary', size: 'sm', icon: 'sliders', onClick: p.onGuide }, 'Show me how'),
        p.onFix && h(Button, { variant: 'primary', size: 'sm', icon: 'spark', onClick: p.onFix }, 'Fix for me')));
  }

  OT.FoundBlock = FoundBlock; OT.GuideSteps = GuideSteps; OT.ExplainPanel = ExplainPanel;
  OT.guideOpenLabel = guideOpenLabel; OT.isSettingsPlace = isSettingsPlace;
  OT.GUIDE_TOOLS = Object.keys(GUIDE_OPEN);
})();
