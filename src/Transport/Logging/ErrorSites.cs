namespace OptimizationTool.Transport.Logging;

/// <summary>One named place in the code worth pointing to: id <c>E-&lt;AREA&gt;-&lt;nnn&gt;</c>, area and a one-line summary.</summary>
public sealed record ErrorSite(string Id, string Area, string Summary);

/// <summary>
/// The table of error-site ids. Every <c>"E-XXX-nnn"</c> literal under <c>src/</c> must be listed here (a test checks).
/// To add one: a constant and one line in <see cref="All"/>, in its area's group.
/// Areas: RES research, CHK check-up, PRV providers, ACT actions, FIX fix plans, BEN bench, SCN scan,
/// HST host, APP desktop shell, MCP bridge, BRK broker, UNH unhandled exceptions, FIL files.recycle, UNI program.uninstall,
/// STO storage folders and tree, CMD commands (run_command, its worker, job and download zones), AGT agent tasks (permissions, card tools, asks).
/// </summary>
public static class ErrorSites
{
    // UNH: unhandled exceptions
    public const string HostUnhandled = "E-UNH-001";
    public const string DesktopUnhandled = "E-UNH-002";
    public const string McpUnhandled = "E-UNH-003";
    public const string UnobservedTask = "E-UNH-004";
    public const string WinFormsThread = "E-UNH-005";

    // HST: host
    public const string HostRpcInternal = "E-HST-001";
    public const string HostClientRefused = "E-HST-002";
    public const string HostPipeAccept = "E-HST-003";

    // APP: desktop shell
    public const string HostExitedUnexpectedly = "E-APP-001";
    public const string BackendLost = "E-APP-002";
    public const string BackendHelloFailed = "E-APP-003";
    public const string BackendUnavailable = "E-APP-004";
    public const string BackendNeedsUpdate = "E-APP-005";
    public const string BackendHostExitedEarly = "E-APP-006";
    public const string BackendUntrustedHost = "E-APP-007";
    public const string BackendLaunchFailed = "E-APP-008";

    // ACT: actions
    public const string ActionOpFailed = "E-ACT-001";
    public const string ActionExecuteFailed = "E-ACT-002";
    public const string ActionStraggler = "E-ACT-003";
    public const string ActionResolveFailed = "E-ACT-004";
    public const string ActionReconcile = "E-ACT-005";
    public const string ActionRecheck = "E-ACT-006";
    public const string ActionShutdown = "E-ACT-007";
    public const string ActionElevationNotStarted = "E-ACT-008";
    public const string AdminChecksEnded = "E-ACT-009";
    public const string ActionCheckAgain = "E-ACT-010";
    public const string ActionReconcileNotConfirmed = "E-ACT-011";
    public const string AdminPlanNotOpened = "E-ACT-012";
    public const string AdminPlanRestorePoint = "E-ACT-013";
    public const string AdminPlanStepEnded = "E-ACT-014";
    public const string AdminPlanEndFailed = "E-ACT-015";
    public const string ChecklistSequenceRefused = "E-ACT-016";
    public const string ChecklistFolder = "E-ACT-017";
    public const string ChecklistRunFailed = "E-ACT-018";
    public const string ChecklistRestorePoint = "E-ACT-019";
    public const string ChecklistProgramUnresolved = "E-ACT-020";
    public const string ChecklistHelperWait = "E-ACT-021";
    public const string ChecklistUndoRead = "E-ACT-022";
    public const string ChecklistCommandStep = "E-ACT-023";

    // FIL: files.recycle (move to the Recycle Bin, put back, Try again, Show in File Explorer)
    public const string FilesItemProgress = "E-FIL-001";
    public const string FilesPutBackRefused = "E-FIL-002";
    public const string FilesRetryRefused = "E-FIL-003";
    public const string FilesDeletedPermanently = "E-FIL-004";
    public const string FilesNotRecyclable = "E-FIL-005";
    public const string FilesRecycleFailed = "E-FIL-006";
    public const string FilesPutBackFailed = "E-FIL-007";
    public const string FilesScanUnreadable = "E-FIL-008";
    public const string FilesCloudCheck = "E-FIL-009";
    public const string FilesRecycleCom = "E-FIL-010";
    public const string FilesBinRecord = "E-FIL-011";
    public const string FilesBinLookup = "E-FIL-012";
    public const string FilesStaleBinRecord = "E-FIL-013";
    public const string FilesPutBackException = "E-FIL-014";
    public const string FilesRevealRefused = "E-FIL-015";
    public const string FilesRevealOpenFailed = "E-FIL-016";
    public const string FilesRunEnded = "E-FIL-017";
    public const string FilesChangedAtDelete = "E-FIL-018";
    public const string FilesRevealTask = "E-FIL-019";

    // UNI: program.uninstall
    public const string UninstallCommandRefused = "E-UNI-001";
    public const string UninstallProtected = "E-UNI-002";
    public const string UninstallReadFailed = "E-UNI-003";
    public const string UninstallPinMismatch = "E-UNI-004";
    public const string UninstallNotStarted = "E-UNI-005";
    public const string UninstallNotConfirmed = "E-UNI-006";
    public const string UninstallStillInstalled = "E-UNI-007";
    public const string UninstallPollRead = "E-UNI-008";
    public const string UninstallEnded = "E-UNI-009";
    public const string UninstallProcessSnapshot = "E-UNI-010";

    // STO: storage.folders and storage.tree
    public const string StorageCountStopped = "E-STO-001";
    public const string StorageTreeRefused = "E-STO-002";
    public const string StorageNodesCleared = "E-STO-003";
    public const string StorageFoldersPartial = "E-STO-004";

    // FIX: fix plans
    public const string FixOpFailed = "E-FIX-001";
    public const string FixStepFailed = "E-FIX-002";
    public const string FixStepExecuteFailed = "E-FIX-003";
    public const string FixRunFailed = "E-FIX-004";
    public const string FixBrokerFailed = "E-FIX-005";
    public const string FixReconcile = "E-FIX-006";
    public const string FixUndoStepFailed = "E-FIX-007";

    // BEN: bench
    public const string BenchRunFailed = "E-BEN-001";
    public const string BenchPartFailed = "E-BEN-002";
    public const string BenchWorkerLaunch = "E-BEN-003";
    public const string BenchWorkerStderr = "E-BEN-004";
    public const string BenchWorkerExit = "E-BEN-005";
    public const string BenchSensors = "E-BEN-006";
    public const string BenchStop = "E-BEN-007";
    public const string BenchFolder = "E-BEN-008";

    // BRK: broker (logged by the host; the broker writes no log)
    public const string BrokerUacCancelled = "E-BRK-001";
    public const string BrokerNotConnected = "E-BRK-002";
    public const string BrokerRefused = "E-BRK-003";
    public const string BrokerNoAnswer = "E-BRK-004";
    public const string BrokerExitError = "E-BRK-005";
    public const string BrokerAnswerRefused = "E-BRK-006";
    public const string BrokerNotStartedAfterRequest = "E-BRK-007";
    public const string BrokerCheckTimeout = "E-BRK-008";
    public const string BrokerPlanRefused = "E-BRK-009";
    public const string BrokerPlanNotOpened = "E-BRK-010";
    public const string BrokerPlanBroken = "E-BRK-011";
    public const string BrokerPlanCallback = "E-BRK-012";

    // CMD: commands (run_command: the worker, the parse, the classifier's refusals, runaway protection; the job and download zones)
    public const string CommandWorkerUnavailable = "E-CMD-001";
    public const string CommandNotStarted = "E-CMD-002";
    public const string CommandRunFailed = "E-CMD-003";
    public const string CommandTimedOut = "E-CMD-004";
    public const string CommandParseUnavailable = "E-CMD-005";
    public const string CommandIdentityUnreadable = "E-CMD-006";
    public const string CommandAskStopped = "E-CMD-007";
    public const string CommandWorkerClose = "E-CMD-008";
    public const string CommandJobQuery = "E-CMD-009";
    public const string CommandZoneUnreadable = "E-CMD-010";

    // AGT: agent tasks (permissions, card tools, asks)
    public const string PermissionsFailClosed = "E-AGT-001";
    public const string CardToolRefused = "E-AGT-002";
    public const string RecheckAskRefused = "E-AGT-003";

    // SCN: scan
    public const string ScanFailed = "E-SCN-001";
    public const string ScanCollectorFailed = "E-SCN-002";
    public const string ScanCollectorGap = "E-SCN-003";
    public const string ScanStop = "E-SCN-004";

    // MCP: bridge
    public const string McpToolFailed = "E-MCP-001";
    public const string McpHelloFailed = "E-MCP-002";
    public const string McpConnectFailed = "E-MCP-003";
    public const string McpPairingFailed = "E-MCP-004";

    // PRV: providers
    public const string ProviderTimeout = "E-PRV-001";
    public const string ProviderNetwork = "E-PRV-002";
    public const string ProviderHttpStatus = "E-PRV-003";
    public const string ProviderIncomplete = "E-PRV-004";
    public const string ProviderStreamError = "E-PRV-005";
    public const string CliLaunchFailed = "E-PRV-006";
    public const string CliExitNonZero = "E-PRV-007";
    public const string CliRunFailed = "E-PRV-008";
    public const string ChatRunFailed = "E-PRV-009";
    public const string ChatToolBlocked = "E-PRV-010";
    public const string ChatNotStarted = "E-PRV-011";

    // RES: research (labels phase and chat web_lookup)
    public const string LookupRefused = "E-RES-001";
    public const string LookupProviderUnsupported = "E-RES-002";
    public const string LookupWebOff = "E-RES-003";
    public const string LookupNotSignedIn = "E-RES-004";
    public const string LookupUnsupported = "E-RES-005";
    public const string LookupTimeout = "E-RES-006";
    public const string LookupProviderError = "E-RES-007";
    public const string LookupCancelled = "E-RES-008";
    public const string LookupFenceTaskInactive = "E-RES-009";
    public const string LookupFenceWebOff = "E-RES-010";
    public const string LookupFenceChanged = "E-RES-011";
    public const string LookupNothingStored = "E-RES-012";
    public const string ResearchNotStarted = "E-RES-013";
    public const string ResearchNotSignedIn = "E-RES-014";
    public const string ResearchUnsupported = "E-RES-015";
    public const string ResearchCallFailed = "E-RES-016";
    public const string ResearchFenced = "E-RES-017";
    public const string ResearchRunFailed = "E-RES-018";
    public const string ResearchNoSeam = "E-RES-019";
    public const string ResearchAnswerDropped = "E-RES-020";
    public const string ResearchNoObservedSource = "E-RES-021";
    public const string ResearchSubjectsSkipped = "E-RES-022";
    public const string UrlRefused = "E-RES-023";
    public const string SourceOpenBlocked = "E-RES-024";
    public const string ResearchCliUnavailable = "E-RES-025";
    public const string ResearchCliNotSignedIn = "E-RES-026";
    public const string ResearchCliSearchLimit = "E-RES-027";
    public const string ResearchCliToolBlocked = "E-RES-028";
    public const string ResearchCliNotStarted = "E-RES-029";
    public const string ResearchCliNoAnswer = "E-RES-030";
    public const string ResearchCliFolderAcl = "E-RES-031";
    public const string ResearchCliCleanup = "E-RES-032";
    public const string ResearchCliObservedCapped = "E-RES-033";

    // CHK: check-up
    public const string CheckupNotStarted = "E-CHK-001";
    public const string CheckupNotSignedIn = "E-CHK-002";
    public const string CheckupNoSeam = "E-CHK-003";
    public const string CheckupUnsupported = "E-CHK-004";
    public const string CheckupCallFailed = "E-CHK-005";
    public const string CheckupFenced = "E-CHK-006";
    public const string CheckupRunFailed = "E-CHK-007";
    public const string CheckupKillAboveSearches = "E-CHK-008";
    public const string CheckupAnswerUnusable = "E-CHK-009";
    public const string CheckupResultsDropped = "E-CHK-010";
    public const string CheckupIdentityFiltered = "E-CHK-011";
    public const string CheckupBudget = "E-CHK-012";

    public static IReadOnlyDictionary<string, ErrorSite> All { get; } = new[]
    {
        // UNH
        new ErrorSite(HostUnhandled, "UNH", "Host: unhandled exception"),
        new ErrorSite(DesktopUnhandled, "UNH", "Desktop shell: unhandled exception"),
        new ErrorSite(McpUnhandled, "UNH", "MCP bridge: unhandled exception"),
        new ErrorSite(UnobservedTask, "UNH", "Unobserved task exception"),
        new ErrorSite(WinFormsThread, "UNH", "Desktop shell: exception on the UI thread"),

        // HST
        new ErrorSite(HostRpcInternal, "HST", "Host: a JSON-RPC method failed with an internal error"),
        new ErrorSite(HostClientRefused, "HST", "Host: a client was refused (other user or session, untrusted image, dev option off)"),
        new ErrorSite(HostPipeAccept, "HST", "Host: accepting a pipe client or creating the next pipe instance failed"),

        // APP
        new ErrorSite(HostExitedUnexpectedly, "APP", "Desktop shell: the host process exited unexpectedly"),
        new ErrorSite(BackendLost, "APP", "Desktop shell: the connection to the host was lost"),
        new ErrorSite(BackendHelloFailed, "APP", "Desktop shell: session.hello failed, timed out or was refused"),
        new ErrorSite(BackendUnavailable, "APP", "Desktop shell: the host pipe is not available"),
        new ErrorSite(BackendNeedsUpdate, "APP", "Desktop shell: the host needs a newer Optimus"),
        new ErrorSite(BackendHostExitedEarly, "APP", "Desktop shell: a launched host exited before it connected"),
        new ErrorSite(BackendUntrustedHost, "APP", "Desktop shell: the pipe server is not the installed host"),
        new ErrorSite(BackendLaunchFailed, "APP", "Desktop shell: the host could not be launched"),

        // ACT
        new ErrorSite(ActionOpFailed, "ACT", "Action: the operation ended failed or indeterminate"),
        new ErrorSite(ActionExecuteFailed, "ACT", "Action: the handler threw while executing"),
        new ErrorSite(ActionStraggler, "ACT", "Action: still running after its deadline (locks held)"),
        new ErrorSite(ActionResolveFailed, "ACT", "Action: resolving the target failed or gave an invalid resolution"),
        new ErrorSite(ActionReconcile, "ACT", "Action: restart reconcile failed"),
        new ErrorSite(ActionRecheck, "ACT", "Action: a manual recheck failed"),
        new ErrorSite(ActionShutdown, "ACT", "Action: stopping actions at shutdown failed"),
        new ErrorSite(ActionElevationNotStarted, "ACT", "Action: the engine's deadline passed, but the helper call ended not started (code, case)"),
        new ErrorSite(AdminChecksEnded, "ACT", "Administrator checks: how a request ended (state, code, case)"),
        new ErrorSite(ActionCheckAgain, "ACT", "Check again (operation.recheck) of a waiting action: refused, unreadable, or its outcome"),
        new ErrorSite(ActionReconcileNotConfirmed, "ACT", "Restart reconcile: a waiting action (program.uninstall) not seen done ends not_confirmed"),
        new ErrorSite(AdminPlanNotOpened, "ACT", "Checklist: the helper's plan session did not open (code and case, or the exception type)"),
        new ErrorSite(AdminPlanRestorePoint, "ACT", "Checklist: the restore point in the helper's session was not made (state, code, or the exception type)"),
        new ErrorSite(AdminPlanStepEnded, "ACT", "Checklist: an administrator step ended other than done (state, code, exit code) or its exchange threw"),
        new ErrorSite(AdminPlanEndFailed, "ACT", "Checklist: ending the helper's plan session failed (exception type)"),
        new ErrorSite(ChecklistSequenceRefused, "ACT", "Checklist: the whole plan in order was refused at proposal or approval (code, n), had no parser, or its parser failed to close"),
        new ErrorSite(ChecklistFolder, "ACT", "Checklist: the plan's scratch folder could not be made or removed (exception type)"),
        new ErrorSite(ChecklistRunFailed, "ACT", "Checklist: the run, its finish, the step runner or a change step's handler threw (exception type)"),
        new ErrorSite(ChecklistRestorePoint, "ACT", "Checklist: the restore point before user steps threw (exception type)"),
        new ErrorSite(ChecklistProgramUnresolved, "ACT", "Checklist: a step's program was missing, locked or could not be placed before the step ran (code)"),
        new ErrorSite(ChecklistHelperWait, "ACT", "Checklist: no answer from the helper's window in time after Run it anyway, or still ending 10 s after Stop"),
        new ErrorSite(ChecklistUndoRead, "ACT", "Checklist: reading a change step's target for its undo failed (exception type)"),
        new ErrorSite(ChecklistCommandStep, "ACT", "Checklist command step: stopped or timed out (whether PowerShell exited, processes left in the job), or not launched"),

        // FIL
        new ErrorSite(FilesItemProgress, "FIL", "files.recycle: an item's progress could not be saved (the final state is written at the end)"),
        new ErrorSite(FilesPutBackRefused, "FIL", "files.recycle put back: refused (not_verified, not_supported, not_undoable)"),
        new ErrorSite(FilesRetryRefused, "FIL", "Try again refused: files.recycle items (not_retryable, nothing_to_retry) or a single change on an evidence target (not_retryable)"),
        new ErrorSite(FilesDeletedPermanently, "FIL", "files.recycle: Windows deleted an item for good instead of recycling it; the run stopped"),
        new ErrorSite(FilesNotRecyclable, "FIL", "files.recycle: the progress sink refused a permanent delete; the item is left out (noRecycleBin)"),
        new ErrorSite(FilesRecycleFailed, "FIL", "files.recycle: an item could not be moved (HRESULT)"),
        new ErrorSite(FilesPutBackFailed, "FIL", "files.recycle put back: an item could not be moved back (HRESULT)"),
        new ErrorSite(FilesScanUnreadable, "FIL", "files.recycle: a folder could not be read in full while checking it"),
        new ErrorSite(FilesCloudCheck, "FIL", "files.recycle: the cloud sync-root check is unavailable (cldapi)"),
        new ErrorSite(FilesRecycleCom, "FIL", "files.recycle: the shell file operation failed with a COM error"),
        new ErrorSite(FilesBinRecord, "FIL", "files.recycle: a bin item's $I record could not be read"),
        new ErrorSite(FilesBinLookup, "FIL", "files.recycle: looking a bin item up in the shell's Recycle Bin failed"),
        new ErrorSite(FilesStaleBinRecord, "FIL", "files.recycle put back: the item is back but its $I record was not removed"),
        new ErrorSite(FilesPutBackException, "FIL", "files.recycle put back: the move threw"),
        new ErrorSite(FilesRevealRefused, "FIL", "Show in File Explorer: refused (bad params, unknown item, or a stored path that is not plain and local)"),
        new ErrorSite(FilesRevealOpenFailed, "FIL", "Show in File Explorer: File Explorer could not be opened"),
        new ErrorSite(FilesRunEnded, "FIL", "files.recycle: a recycle or put back ended (state and counts)"),
        new ErrorSite(FilesChangedAtDelete, "FIL", "files.recycle: the item changed before the delete (D2); it is left out (reason=changed)"),
        new ErrorSite(FilesRevealTask, "FIL", "Show in File Explorer from a confirm window: the reveal task threw (exception type)"),

        // UNI
        new ErrorSite(UninstallCommandRefused, "UNI", "program.uninstall: the uninstall command was refused by the parser (its key)"),
        new ErrorSite(UninstallProtected, "UNI", "program.uninstall: the program is protected (its category)"),
        new ErrorSite(UninstallReadFailed, "UNI", "program.uninstall: the registration or the uninstaller could not be read at preview"),
        new ErrorSite(UninstallPinMismatch, "UNI", "program.uninstall: the uninstaller no longer matches its pin (changed_since)"),
        new ErrorSite(UninstallNotStarted, "UNI", "program.uninstall: the uninstaller was not started (cancelled, failed with its Win32 error, not opened)"),
        new ErrorSite(UninstallNotConfirmed, "UNI", "program.uninstall: Optimus stopped waiting (Stop waiting or the 30-minute limit)"),
        new ErrorSite(UninstallStillInstalled, "UNI", "program.uninstall: the uninstaller closed and the program is still installed"),
        new ErrorSite(UninstallPollRead, "UNI", "program.uninstall: reading the registration threw while waiting"),
        new ErrorSite(UninstallEnded, "UNI", "program.uninstall: the registration is gone (uninstalled)"),
        new ErrorSite(UninstallProcessSnapshot, "UNI", "program.uninstall: no process snapshot while waiting (Win32 error); Optimus keeps waiting"),

        // STO
        new ErrorSite(StorageCountStopped, "STO", "storage.tree: a folder count stopped at its bound (time or entries) or a folder could not be read"),
        new ErrorSite(StorageTreeRefused, "STO", "storage.tree: a request was refused (unreadable, node_gone)"),
        new ErrorSite(StorageNodesCleared, "STO", "storage.tree: the node-id table was full and was cleared"),
        new ErrorSite(StorageFoldersPartial, "STO", "storage.folders: the check ended partial (counts)"),

        // FIX
        new ErrorSite(FixOpFailed, "FIX", "Fix plan: the operation ended failed, partial or indeterminate"),
        new ErrorSite(FixStepFailed, "FIX", "Fix plan: a step ended failed or indeterminate"),
        new ErrorSite(FixStepExecuteFailed, "FIX", "Fix plan: a step's handler threw"),
        new ErrorSite(FixRunFailed, "FIX", "Fix plan: the run or its finish failed"),
        new ErrorSite(FixBrokerFailed, "FIX", "Fix plan: the broker session failed"),
        new ErrorSite(FixReconcile, "FIX", "Fix plan: restart reconcile of a step failed"),
        new ErrorSite(FixUndoStepFailed, "FIX", "Fix plan: preparing the undo of a step failed"),

        // SCR

        // BEN
        new ErrorSite(BenchRunFailed, "BEN", "Bench: the run failed or could not be finished"),
        new ErrorSite(BenchPartFailed, "BEN", "Bench: a part failed (worker error, deadline, heartbeat, invalid result)"),
        new ErrorSite(BenchWorkerLaunch, "BEN", "Bench: the worker could not be launched or sent no hello"),
        new ErrorSite(BenchWorkerStderr, "BEN", "Bench: the worker wrote a diagnostic code to stderr"),
        new ErrorSite(BenchWorkerExit, "BEN", "Bench: the worker exited with a non-zero code"),
        new ErrorSite(BenchSensors, "BEN", "Bench: sensors, power or hardware could not be read"),
        new ErrorSite(BenchStop, "BEN", "Bench: stopping a run failed"),
        new ErrorSite(BenchFolder, "BEN", "Bench: the disk test folder was refused"),

        // BRK
        new ErrorSite(BrokerUacCancelled, "BRK", "Broker: the user cancelled the UAC prompt"),
        new ErrorSite(BrokerNotConnected, "BRK", "Broker: not started, timed out, or failed verification (mismatch, different admin)"),
        new ErrorSite(BrokerRefused, "BRK", "Broker: refused before launch on a write, script or checks (bad request, not allowed, missing, nonce reuse, helper busy, checks off)"),
        new ErrorSite(BrokerNoAnswer, "BRK", "Broker: no or a bad answer after the request was sent (result unknown), or checks interrupted or malformed"),
        new ErrorSite(BrokerExitError, "BRK", "Broker: its exit (by name, or the number), when it is not its own wrote or nothing-written end"),
        new ErrorSite(BrokerAnswerRefused, "BRK", "Broker: the helper answered with a code (a refusal before anything ran, a step not done, a script's not-started frame, a checks end other than complete)"),
        new ErrorSite(BrokerNotStartedAfterRequest, "BRK", "Broker: no answer after the request, but the helper's exit proves nothing was written or run"),
        new ErrorSite(BrokerCheckTimeout, "BRK", "Broker: an administrator check ran past the helper's watchdog (timeout)"),
        new ErrorSite(BrokerPlanRefused, "BRK", "Broker plan session: refused by the host before launch (bad_request, broker_missing, nonce_reuse)"),
        new ErrorSite(BrokerPlanNotOpened, "BRK", "Broker plan session: the helper was launched but the session did not open (code and case)"),
        new ErrorSite(BrokerPlanBroken, "BRK", "Broker plan session: a step's frames broke off (step n, started or not); the result is unknown"),
        new ErrorSite(BrokerPlanCallback, "BRK", "Broker plan session: a host callback threw (window shown, step started)"),

        // CMD
        new ErrorSite(CommandWorkerUnavailable, "CMD", "Commands: the worker could not be started (the factory's reason, the step that failed, or it threw); commands are unavailable"),
        new ErrorSite(CommandNotStarted, "CMD", "Commands: the worker refused a spec before anything ran (code, element kind)"),
        new ErrorSite(CommandRunFailed, "CMD", "Commands: a run failed in the worker (worker_failed, launch_failed, an error frame) or the worker threw"),
        new ErrorSite(CommandTimedOut, "CMD", "Commands: a run timed out in the worker, or the host's backstop fired"),
        new ErrorSite(CommandParseUnavailable, "CMD", "Commands: the parse timed out, threw or was unavailable (fail closed)"),
        new ErrorSite(CommandIdentityUnreadable, "CMD", "Commands: the name map's identity or this PC's own adapter addresses could not be read"),
        new ErrorSite(CommandAskStopped, "CMD", "Commands: runaway protection ended an ask, a run or a task (too_many_commands: commands, turns, the CLI's max turns, exhausted)"),
        new ErrorSite(CommandWorkerClose, "CMD", "Commands: closing a worker failed, or its gate wait timed out"),
        new ErrorSite(CommandJobQuery, "CMD", "Commands: a job's process count could not be read (Win32 error); the step stops waiting"),
        new ErrorSite(CommandZoneUnreadable, "CMD", "Downloaded-installer check: the Zone.Identifier stream could not be read; treated as no zone"),

        // AGT
        new ErrorSite(PermissionsFailClosed, "AGT", "Permissions: the stored record could not be read; everything is off (fail closed)"),
        new ErrorSite(CardToolRefused, "AGT", "explain_card / guide_card refused (unknown card, a place to open not on the list)"),
        new ErrorSite(RecheckAskRefused, "AGT", "agent.ask recheck (Check again on a guide) refused (no cardId, card out of scope)"),

        // SCN
        new ErrorSite(ScanFailed, "SCN", "Scan: the run failed"),
        new ErrorSite(ScanCollectorFailed, "SCN", "Scan: a collector threw"),
        new ErrorSite(ScanCollectorGap, "SCN", "Scan: a collector timed out or was denied"),
        new ErrorSite(ScanStop, "SCN", "Scan: stopping scans at shutdown failed"),

        // MCP
        new ErrorSite(McpToolFailed, "MCP", "MCP bridge: a tool call returned an error"),
        new ErrorSite(McpHelloFailed, "MCP", "MCP bridge: session.hello failed"),
        new ErrorSite(McpConnectFailed, "MCP", "MCP bridge: the host pipe could not be reached"),
        new ErrorSite(McpPairingFailed, "MCP", "MCP bridge: pairing could not be started"),

        // PRV
        new ErrorSite(ProviderTimeout, "PRV", "Provider: the call timed out"),
        new ErrorSite(ProviderNetwork, "PRV", "Provider: the provider could not be reached"),
        new ErrorSite(ProviderHttpStatus, "PRV", "Provider: an HTTP error status"),
        new ErrorSite(ProviderIncomplete, "PRV", "Provider: the answer was cut off"),
        new ErrorSite(ProviderStreamError, "PRV", "Provider: the streamed answer failed (error event, budget, no terminal event)"),
        new ErrorSite(CliLaunchFailed, "PRV", "Headless CLI: could not be started"),
        new ErrorSite(CliExitNonZero, "PRV", "Headless CLI: exited with a non-zero code"),
        new ErrorSite(CliRunFailed, "PRV", "Headless CLI: the run failed (read loop, broken pipe)"),
        new ErrorSite(ChatRunFailed, "PRV", "Headless chat: the run failed with an exception (turn failed as internal)"),
        new ErrorSite(ChatToolBlocked, "PRV", "Headless chat: the guard stopped the run, a tool outside its set (tool_blocked)"),
        new ErrorSite(ChatNotStarted, "PRV", "Headless chat: the CLI did not start (launch error code)"),

        // RES
        new ErrorSite(LookupRefused, "RES", "web_lookup: refused before the call (limit, out of scope, not researchable, no subject name, release)"),
        new ErrorSite(LookupProviderUnsupported, "RES", "web_lookup: this AI has no research seam"),
        new ErrorSite(LookupWebOff, "RES", "web_lookup: web search is \"no\" for this AI and model (or the CLI is not ready)"),
        new ErrorSite(LookupNotSignedIn, "RES", "web_lookup: the AI is not signed in"),
        new ErrorSite(LookupUnsupported, "RES", "web_lookup: the provider refused web search"),
        new ErrorSite(LookupTimeout, "RES", "web_lookup: the call timed out"),
        new ErrorSite(LookupProviderError, "RES", "web_lookup: the provider returned an error"),
        new ErrorSite(LookupCancelled, "RES", "web_lookup: the asking run was cancelled"),
        new ErrorSite(LookupFenceTaskInactive, "RES", "web_lookup fence: the task is no longer active"),
        new ErrorSite(LookupFenceWebOff, "RES", "web_lookup fence: online lookups were turned off"),
        new ErrorSite(LookupFenceChanged, "RES", "web_lookup fence: the model or account changed during the call"),
        new ErrorSite(LookupNothingStored, "RES", "web_lookup: the answer gave no usable label"),
        new ErrorSite(ResearchNotStarted, "RES", "Research: a run did not start (web off, no provider, web \"no\")"),
        new ErrorSite(ResearchNotSignedIn, "RES", "Research: the AI is not signed in"),
        new ErrorSite(ResearchUnsupported, "RES", "Research: the provider refused web search"),
        new ErrorSite(ResearchCallFailed, "RES", "Research: a call failed (provider error, timeout, run budget)"),
        new ErrorSite(ResearchFenced, "RES", "Research fence: the run was cancelled (permissions, provider, model, account or report changed)"),
        new ErrorSite(ResearchRunFailed, "RES", "Research: the run failed with an exception"),
        new ErrorSite(ResearchNoSeam, "RES", "Research: no research seam for this AI"),
        new ErrorSite(ResearchAnswerDropped, "RES", "Research: the answer could not be parsed"),
        new ErrorSite(ResearchNoObservedSource, "RES", "Research: no listed source was observed by the provider"),
        new ErrorSite(ResearchSubjectsSkipped, "RES", "Research: findings skipped (no name that may leave this PC)"),
        new ErrorSite(UrlRefused, "RES", "URL hygiene refused a source URL"),
        new ErrorSite(SourceOpenBlocked, "RES", "research.source: the stored URL failed hygiene"),
        new ErrorSite(ResearchCliUnavailable, "RES", "Headless research: the CLI cannot research (no_client, no_profile, no_capability)"),
        new ErrorSite(ResearchCliNotSignedIn, "RES", "Headless research: the CLI is not signed in (reported, or a sign-in-looking failure)"),
        new ErrorSite(ResearchCliSearchLimit, "RES", "Headless research: the call searched more than allowed and was killed (search_limit)"),
        new ErrorSite(ResearchCliToolBlocked, "RES", "Headless research: the guard killed the call, something outside the profile (tool_blocked)"),
        new ErrorSite(ResearchCliNotStarted, "RES", "Headless research: the CLI did not start (launch error code)"),
        new ErrorSite(ResearchCliNoAnswer, "RES", "Headless research: the CLI gave no answer (exit code, stderr length)"),
        new ErrorSite(ResearchCliFolderAcl, "RES", "Headless research: restricting the run folder failed"),
        new ErrorSite(ResearchCliCleanup, "RES", "Headless research: deleting the run folder failed"),
        new ErrorSite(ResearchCliObservedCapped, "RES", "Headless research: the observed-sources cap was reached and later sources were not recorded (counts)"),

        // CHK
        new ErrorSite(CheckupNotStarted, "CHK", "Check-up: not started (refused or web \"no\")"),
        new ErrorSite(CheckupNotSignedIn, "CHK", "Check-up: the AI is not signed in"),
        new ErrorSite(CheckupNoSeam, "CHK", "Check-up: no research seam for this AI"),
        new ErrorSite(CheckupUnsupported, "CHK", "Check-up: the provider refused web search"),
        new ErrorSite(CheckupCallFailed, "CHK", "Check-up: a call failed (provider error, timeout)"),
        new ErrorSite(CheckupFenced, "CHK", "Check-up fence: cancelled (permissions, provider, model, account or report changed)"),
        new ErrorSite(CheckupRunFailed, "CHK", "Check-up: the run failed with an exception"),
        new ErrorSite(CheckupKillAboveSearches, "CHK", "Check-up: the answer ran more searches than allowed"),
        new ErrorSite(CheckupAnswerUnusable, "CHK", "Check-up: the answer could not be parsed or was too big"),
        new ErrorSite(CheckupResultsDropped, "CHK", "Check-up: results dropped by the host rules (not sent, URL not observed, shape, cap)"),
        new ErrorSite(CheckupIdentityFiltered, "CHK", "Check-up: summary names left out by the identity filter"),
        new ErrorSite(CheckupBudget, "CHK", "Check-up: stopped by the run budget or the call cap"),
    }.ToDictionary(s => s.Id, StringComparer.Ordinal);
}
