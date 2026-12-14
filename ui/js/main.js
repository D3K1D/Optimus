// Boots the app on the selected backend (desktop bridge inside the WebView2 shell, fixture in a browser).
(function () {
  var OT = window.OptTool;
  OT.backend = OT.selectBackend();
  var startup = Promise.resolve();   // fixture: a ?fixtureBackend state is applied before the loading screen is wired
  if (OT.backend.kind === 'fixture') {
    // Dev hook (website/fixture only): show any §9 connection state offline.
    //   OT_fixture.setProviderState('anthropic_api', 'error', 'auth')   ·   ?fixtureState=claude_code_mcp:client_closed
    var set = function (kind, status, detail, code) { return OT.backend.call('fixture.setProviderState', { kind: kind, status: status, detail: detail || null, code: code || null }); };
    // Startup states (protocol-v1 §7):  OT_fixture.setBackendState('connecting', 'needs_update')  ·  ?fixtureBackend=connecting:cant_start[:recover]
    //   Data from a newer Optimus (design v112 NewerDataScreen):  OT_fixture.setNewerData()  ·  ?fixtureBackend=connecting:needs_update:newer
    var setBackend = function (state, detail, recover, reason) { return OT.backend.call('fixture.setBackendState', { state: state, detail: detail || null, recoverOnRetry: !!recover, reason: reason || null }); };
    var NEWER = { code: 'data_newer_than_app', fileVersion: 12, appVersion: 11 };
    var setNewerData = function () { return setBackend('connecting', 'needs_update', false, NEWER); };
    //   F-6 Start fresh's next answer:  OT_fixture.setNewerAsideAnswer('in_use')  (declined | in_use | not_newer | not_newer_data | unavailable)
    var setNewerAsideAnswer = function (reason) { return OT.backend.call('fixture.setNewerAsideAnswer', { reason: reason || null }); };
    // M9: what the selected provider offers on the permissions page:  OT_fixture.setAvailable({ tools: false, web: 'no' })
    var setAvailable = function (a) { return OT.backend.call('fixture.setAvailable', a || {}); };
    // M9 §4 fix plans:  OT_fixture.proposeFix('risky')  (startup | risky | ineligible | conflict | admin)  ·  OT_fixture.failStep(3, 'indeterminate')
    //   OT_fixture.setApproval({ tick: false })  ·  OT_fixture.resetFixPc()
    //   OT_fixture.setAdminAvailable(true)  administrator steps (off by default, as the host: such a fix is ineligible, admin_unavailable;
    //   on, 'risky' gets its admin step, run last)
    //   OT_fixture.proposeFix({ title, why, steps: [{ kind: 'command', … }] }, { admin: true })  a checklist; the grant stands in for the task's
    var proposeFix = function (sample, grant) { var p = typeof sample === 'object' ? { args: sample } : { sample: sample || 'startup' }; if (grant) p.grant = grant; return OT.backend.call('fixture.proposeFix', p); };
    var failStep = function (n, outcome) { return OT.backend.call('fixture.failStep', { n: n, outcome: outcome || 'failed' }); };
    var setApproval = function (a) { return OT.backend.call('fixture.setApproval', a || {}); };
    var resetFixPc = function () { return OT.backend.call('fixture.resetFixPc'); };
    var setAdminAvailable = function (on) { return OT.backend.call('fixture.setAdminAvailable', { available: on !== false }); };
    // M9 §6 research:  OT_fixture.setResearch('running', 3, 7)  ·  OT_fixture.setResearch('running', 0, 3, true)  (the trial)
    //   OT_fixture.setResearchVerdict('RemoteHelper.exe', 'worth_a_look')  (null: no label)  ·  OT_fixture.setResearch({ trialOutcome: 'no' })
    //   next run ends partial or failed:  OT_fixture.setResearch({ budgetCalls: 1 })  ·  ({ failCalls: 1 })  ·  ({ failCalls: 'all' })
    var setResearch = function (status, done, total, trial) { return OT.backend.call('fixture.setResearch', typeof status === 'object' ? status : { status: status, done: done || 0, total: total || 0, trial: !!trial }); };
    var setResearchVerdict = function (name, verdict, basis) { return OT.backend.call('fixture.setResearch', { label: { name: name, verdict: verdict === undefined ? 'considered_safe' : verdict, basis: basis || null } }); };
    // M9 §6.8 check-up:  OT_fixture.checkupTick(7)  (moves the clock on 7 days and runs the hourly check: a check-up starts once a week)
    //   OT_fixture.setCheckup({ status: 'running' })  (off | idle | running | done | partial | failed | unavailable; null clears)
    //   next check-up:  OT_fixture.setCheckup({ failCalls: 1 })  ·  ({ failCalls: 'all' })  ·  ({ budgetCalls: 1 })  ·  ({ outcome: 'unsupported' })
    //   OT_fixture.getCheckup()  what the last check-up’s five calls were sent
    var checkupTick = function (days) { return OT.backend.call('fixture.checkupTick', { days: days || 0 }); };
    var setCheckup = function (o) { return OT.backend.call('fixture.setCheckup', o || {}); };
    var getCheckup = function () { return OT.backend.call('fixture.getCheckup'); };
    // Design v54 one-step cards:  OT_fixture.setLongScan()  the next Defender scan takes ~8 s with progress (Stop ends it)
    //   OT_fixture.failSingle()  the next single change fails (Check again, Open settings)
    //   guided task: View steps, or Preview change on a card without a catalog action (manual.open); Check again is "still the same" once, then verified
    var setLongScan = function (on) { return OT.backend.call('fixture.setLongScan', { long: on !== false }); };
    var failSingle = function () { return OT.backend.call('fixture.failSingle'); };
    // Design v56/v59 report-only results:  OT_fixture.requestAction('repair.sfc', findingId)  (repair.dism_restorehealth | network.flush_dns | explorer.restart)
    //   OT_fixture.setReportResult('could_not_repair')  the next one reports this: sfc finished | failed, explorer started | not_running | failed … (see adapter-fixture-actions.js)
    //   OT_fixture.setWindowsLanguage(false)  Windows in another language: no Settings path on guided steps (plans now, cards from the next scan)
    var requestAction = function (actionId, findingId) { return OT.backend.call('fixture.requestAction', { actionId: actionId, findingId: findingId || null }); };
    var setReportResult = function (result) { return OT.backend.call('fixture.setReportResult', { result: result || null }); };
    var setWindowsLanguage = function (english) { return OT.backend.call('fixture.setWindowsLanguage', typeof english === 'string' ? { locale: english } : { english: english !== false }); };
    // m9 §20.3/§20.12 Fix for me outcomes:  OT_fixture.setFixReply('nothing_to_fix')  (none | hold | plan | plan_admin | needs_user | nothing_to_fix |
    //   recycle | uninstall; nothing_to_fix on a resolvable card offers Resolved)  ·  OT_fixture.failAdminSession('broker_missing')  the next approved
    //   administrator fix never runs its helper (broker_missing → helperMissing, bad_nonce → internal, uac_cancelled / broker_cancelled → the user's own cancel)
    var setFixReply = function (mode) { return OT.backend.call('fixture.setFixReply', { mode: mode || 'plan' }); };
    // m9 §20.7 removals:  OT_fixture.setFixReply('recycle' | 'uninstall')  the card's plan  ·  OT_fixture.proposeRecycle()  beside the chat
    //   OT_fixture.recycleState('setup-installer.exe', { inUse: true })  (deleted | fail | leftOutAtRun: 'noRecycleBin' | taken | binEmptied | folderGone)
    //   OT_fixture.proposeUninstall('studio')  (msi | unsigned | driver | script)  ·  OT_fixture.uninstallStart('win32')  (cancelled | failed | open | changed)
    //   OT_fixture.uninstallFinish('timeout')  (gone | still)  ·  OT_fixture.setInstalled(false)  ·  OT_fixture.setTreeState({ unavailable: true, gone: ['DCIM'] })
    //   OT_fixture.setWindowsLanguage('de-DE')  dates, counts and sizes in that language (true / false: English or not, as before)
    var lastReport = function () { return OT.backend.call('report.list', {}).then(function (r) { var l = (r && (r.reports || r.items)) || []; return l.length ? l[0].reportId : null; }, function () { return null; }); };
    var proposeRecycle = function (names) { return lastReport().then(function (rid) { return OT.backend.call('fixture.proposeRecycle', { reportId: rid, names: names || undefined }); }); };
    var recycleState = function (name, flags) { return OT.backend.call('fixture.recycleState', Object.assign({ name: name }, flags || {})); };
    var proposeUninstall = function (sample) { return OT.backend.call('fixture.proposeUninstall', { sample: sample || 'studio' }); };
    var uninstallStart = function (result) { return OT.backend.call('fixture.uninstallStart', { result: result || 'started' }); };
    var uninstallFinish = function (result) { return OT.backend.call('fixture.uninstallFinish', { result: result || 'gone' }); };
    var setInstalled = function (installed) { return OT.backend.call('fixture.setInstalled', { installed: installed !== false }); };
    var setTreeState = function (s) { return OT.backend.call('fixture.setTreeState', s || {}); };
    var failAdminSession = function (code) { return OT.backend.call('fixture.failAdminSession', { code: code || 'broker_missing' }); };
    // Browser checks (docs: the app tests' harness, ui/tests/app-full.mjs):  OT_fixture.call('fixture.adminSession', { hold: true })  any method
    //   OT_fixture.plainCards()  open cards show Fix for me (no card is a question)  ·  OT_fixture.taskId()  the newest active task
    //   OT_fixture.holdNext('operation.recheck') … OT_fixture.release('operation.recheck')  ·  OT_fixture.answerNext('shell.approvePlan', { status: 'declined' })
    //   OT_fixture.uninstallSample('script')  the card's next uninstall is refused (optimus | script: Open Windows Settings)
    var call = function (method, params) { return OT.backend.call(method, params || {}); };
    var plainCards = function (on) { return call('fixture.setQuestions', { plain: on !== false }); };
    // Design v112 card details, each part on its own card: OT_fixture.cardDetails('ports' | 'errors' | 'device' | 'raw' | 'all'), null clears. Reopen the card to see it.
    var cardDetails = function (sample) { return call('fixture.setCardDetails', { sample: sample || null }); };
    var taskId = function () { return call('agent.active').then(function (r) { return r.tasks.length ? r.tasks[0].taskId : null; }); };
    var holdNext = function (method) { return call('fixture.holdNext', { method: method }); };
    var release = function (method) { return call('fixture.release', { method: method }); };
    var answerNext = function (method, result) { return call('fixture.answerNext', { method: method, result: result }); };
    var uninstallSample = function (sample) { return call('fixture.uninstallSample', { sample: sample || 'script' }); };
    window.OT_fixture = { call: call, plainCards: plainCards, cardDetails: cardDetails, taskId: taskId, holdNext: holdNext, release: release, answerNext: answerNext, uninstallSample: uninstallSample,
      proposeRecycle: proposeRecycle, recycleState: recycleState, proposeUninstall: proposeUninstall, uninstallStart: uninstallStart,
      uninstallFinish: uninstallFinish, setInstalled: setInstalled, setTreeState: setTreeState,
      setFixReply: setFixReply, failAdminSession: failAdminSession, setLongScan: setLongScan, failSingle: failSingle, requestAction: requestAction, setReportResult: setReportResult, setWindowsLanguage: setWindowsLanguage,
      setProviderState: set, setBackendState: setBackend, setNewerData: setNewerData, setNewerAsideAnswer: setNewerAsideAnswer, setAvailable: setAvailable,
      proposeFix: proposeFix, failStep: failStep, setApproval: setApproval, resetFixPc: resetFixPc, setAdminAvailable: setAdminAvailable,
      setResearch: setResearch, setResearchVerdict: setResearchVerdict, checkupTick: checkupTick, setCheckup: setCheckup, getCheckup: getCheckup };
    var m = /[?&]fixtureState=([^&]+)/.exec(location.search);
    if (m) decodeURIComponent(m[1]).split(',').forEach(function (one) { var a = one.split(':'); set(a[0], a[1], a[2], a[3]).catch(function () {}); });
    var b = /[?&]fixtureBackend=([^&]+)/.exec(location.search);
    if (b) { var bp = decodeURIComponent(b[1]).split(':'); startup = setBackend(bp[0], bp[1], bp[2] === 'recover', bp[2] === 'newer' ? NEWER : null).catch(function () {}); }
  }
  ReactDOM.createRoot(document.getElementById('root')).render(React.createElement(OT.ErrorBoundary, null, React.createElement(OT.AppFlow, { backend: OT.backend })));
  startup.then(function () { OT.wireLoading(OT.backend, window.OT_loading); });
})();
