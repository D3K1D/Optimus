using System.Text.Json.Nodes;
using OptimizationTool.Engine.Agent;
using OptimizationTool.Engine.Commands;
using OptimizationTool.Transport.Logging;

namespace OptimizationTool.Engine.Actions;

// §21 phase 3 part H (contracts/m9-ai-powers.md §21.11 items 4, 5, 11, 12): administrator command steps of a checklist run in
// the helper's ONE plan session. The run opens it when a ticked step needs administrator rights (window policy (a): UAC, then
// the helper's own window listing every ticked step); the restore point, when ticked, runs inside it as step 0 and a restore
// point that isn't made runs nothing; then each administrator step is asked for in the plan's order while user-scope steps
// run here between them. Output comes back raw and goes through the same filter as a user step's; the step states, exit
// codes, the downloaded-installer pause and Undo are the same as for user steps. The session ends with the plan.
public sealed partial class ActionService
{
    /// <summary>Administrator command steps can run here: the switch (administrator actions) and the helper's plan session.</summary>
    internal bool AdminPlansAvailable => _options.EnableAdminActions && StepWiring.AdminPlans is not null;

    /// <summary>
    /// The one rule for an administrator command step (m9 §17.1 with §21 P3H): the switch and the helper first
    /// (admin_unavailable), then, for a plan a task asked for, the task's administrator rights (admin_not_allowed). Null: allowed.
    /// </summary>
    private (string Code, string Message)? AdminPlanRefusal(Grant? grant) =>
        !AdminPlansAvailable ? (AdminUnavailable, AdminUnavailableMessage)
        : grant is not null && !grant.Admin ? (AdminNotAllowed, AdminNotAllowedMessage)
        : null;

    /// <summary>The run's error when the helper's session did not open: its code, the plain sentence and the code's case (m9 §20.12).</summary>
    private static JsonObject AdminSessionError(string code)
    {
        var e = Refusal(code, ChecklistWords.AdminSessionFailed);
        e["adminCase"] = AdminFailCases.Of(code);
        return e;
    }

    /// <summary>
    /// The steps of the helper's window: every ticked step, in order, as the plan stores it. A command step's tier and tags
    /// are its own with the raise the ticked steps read in order give (<paramref name="raised"/>, final S item 7): exactly what
    /// the helper derives with its own guard (it refuses anything else); never less than the plan shows for those steps.
    /// </summary>
    private static List<AdminPlanStep> AdminPlanSteps(JsonObject plan, IReadOnlyList<int> ticked, IReadOnlyDictionary<int, SequenceRaise> raised) =>
        [.. StepsOf(plan).Where(s => ticked.Contains(s["n"]!.GetValue<int>())).Select(s =>
        {
            var command = s.Text("kind") == "command";
            var n = s["n"]!.GetValue<int>();
            var (tier, tags) = !command ? (s["tier"]?.GetValue<string>() ?? "allowed", TagList(s["tags"]))
                : raised.TryGetValue(n, out var r) ? (r.Tier, r.Tags.ToList()) : OwnOf(s);
            return new AdminPlanStep(n, command ? "command" : "change", s["admin"]?.GetValue<bool>() == true,
                (command ? s.Text("title") : s.Text("label")) ?? "", s["what"]?.GetValue<string>() ?? "",
                command ? s.Text("command") : null, command ? s["undoCommand"]?.GetValue<string>() : null,
                command ? null : s["contentHash"]?.GetValue<string>(),
                tags,
                tier,
                command ? s.Text("undo") ?? "no" : s["undo"]?["supported"]?.GetValue<bool>() == true ? "yes" : "no",
                command ? StepPrograms(s) : []);
        })];

    /// <summary>
    /// Opens the helper's plan session for this run (one UAC prompt and the helper's window). Opened: the session is on
    /// <paramref name="live"/>. Not opened: the run's error (null when the user stopped the plan meanwhile: the run ends stopped).
    /// </summary>
    private async Task<(bool Opened, JsonObject? Error)> OpenAdminSessionAsync(string operationId, JsonObject op, JsonObject plan, IReadOnlyList<int> ticked,
        bool restorePoint, LiveChecklist live, IReadOnlyDictionary<int, SequenceRaise> raised)
    {
        if (StepWiring.AdminPlans is not { } plans || !_options.EnableAdminActions) return (false, AdminSessionError(AdminUnavailable));
        if (live.Folder is null) return (false, Refusal(FolderUnavailable, ChecklistWords.NoFolder));
        var request = new AdminPlanRequest(plan.Text("planId"), operationId, plan.Text("planHash"), op.Text("approvalHash"), StepGuardVersion,
            Parse(op.Text("approvedAt")), live.Folder.Path, restorePoint, AdminPlanSteps(plan, ticked, raised))
        {
            // The Windows prompt was answered and the helper has the plan: its own window opens next.
            WindowShown = () => ChecklistTransition(operationId, o => o["adminSession"] = AdminSessionWindow),
            // S-36: the AI that wrote the plan, for the window's "<AI> says it can be undone".
            Ai = StepBadgeWords.AiName(plan["why"]?["by"] is JsonValue bv && bv.TryGetValue<string>(out var by) ? by : null),
        };
        // Design v107 HelperPlanWords 4: the plan still waits for the user (the Windows prompt, then the helper's window).
        ChecklistTransition(operationId, o =>
        {
            o["progress"] = AdminProgress.Waiting;
            o["adminSession"] = AdminSessionPrompt;
        });
        AdminPlanOpen opened;
        try { opened = await plans.OpenAsync(request, live.Stop.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Current.Warn($"checklist: op {operationId} helper session not opened reason=interrupted ex={ex.GetType().Name}", ErrorSites.AdminPlanNotOpened);
            opened = new AdminPlanOpen(null, "interrupted");
        }
        // The helper's process keeps the plan's locks until it has exited, whatever happened on the pipe.
        if (opened.Ended is { } ended) live.StillRunning.Add(ended);
        ChecklistTransition(operationId, o =>
        {
            o["progress"] = null;
            o.Remove("adminSession");
            // The restore point runs inside the session: one that never opened made none.
            if (opened.Session is null && restorePoint) o["restorePoint"] = new JsonObject { ["result"] = "failed", ["at"] = null };
        });
        if (opened.Session is not { } session)
        {
            // The host's helper lines log the launch itself; this is the run's side (a Stop meanwhile ends the run stopped).
            var code = opened.Code ?? "broker_exited";
            var line = $"checklist: op {operationId} helper session not opened reason={LogCode(code)} adminCase={AdminFailCases.Of(code) ?? "none"} stopped={(live.StopAsked ? "yes" : "no")}";
            if (live.StopAsked || AdminFailCases.UserCancelled(code)) AppLog.Current.Info(line, ErrorSites.AdminPlanNotOpened);
            else AppLog.Current.Warn(line, ErrorSites.AdminPlanNotOpened);
            return (false, live.StopAsked ? null : AdminSessionError(code));
        }
        live.Admin = session;
        live.StillRunning.Add(session.Ended);
        return (true, null);
    }

    /// <summary>Step 0 of the helper's session: the restore point. Created or reused → true; anything else runs nothing.</summary>
    private async Task<bool> AdminRestorePointAsync(string operationId, LiveChecklist live)
    {
        ChecklistTransition(operationId, op => op["progress"] = "Making a restore point");
        AdminStepResult r;
        try { r = await live.Admin!.RunAsync(0, NoPause, live.Stop.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Current.Warn($"checklist: op {operationId} restore point in the helper session threw ex={ex.GetType().Name}", ErrorSites.AdminPlanRestorePoint);
            r = AdminStepResult.NotStarted("interrupted");
        }
        var made = r.State == "done" && r.RestorePoint is { Result: "created" or "reused" };
        var result = made ? r.RestorePoint!.Value.Result : "failed";
        if (!made)
            AppLog.Current.Warn($"checklist: op {operationId} restore point not made state={LogCode(r.State)} reason={LogCode(r.Code)} result={LogCode(r.RestorePoint?.Result)}", ErrorSites.AdminPlanRestorePoint);
        ChecklistTransition(operationId, op =>
        {
            op["restorePoint"] = new JsonObject { ["result"] = result, ["at"] = made && r.RestorePoint!.Value.At is { } at ? Time.Format(at) : null };
            op["progress"] = null;
        });
        return made;
    }

    private static readonly AdminStepPause NoPause = (_, _) => Task.FromResult(false);

    /// <summary>
    /// One administrator command step, run by the helper exactly as shown: running, the helper's own downloaded-installer
    /// pause (the plan pauses here as for a user step, and Run it anyway or Stop the plan goes back to the helper), then the
    /// step's end with its raw output filtered here like a user step's.
    /// </summary>
    private async Task<string> RunAdminCommandStepAsync(string operationId, JsonObject step, int i, int k, LiveChecklist live)
    {
        var n = step["n"]!.GetValue<int>();
        ChecklistStep(operationId, n, i, k, row => row["state"] = "running");
        if (live.Admin is not { } session)
            return EndStep(operationId, n, i, k, "failed", Refusal("broker_exited", ChecklistWords.AdminStepNotStarted), null, null);
        // §21 review D4: after Run it anyway the helper's own window answers first. The step stays paused until the helper
        // reports it started (its Run anyway); its Cancel sends the pause again. operation.continue waits for that answer.
        var waiting = 0;
        // The pause limit counts from the step's first pause, as the helper's does: a Cancel in its window pauses the step
        // again but never extends the wait, so the host always gives up (and sends Stop) before the helper would.
        System.Diagnostics.Stopwatch? sinceFirstPause = null;
        AdminStepPause pause = async (signature, soFar) =>
        {
            sinceFirstPause ??= System.Diagnostics.Stopwatch.StartNew();
            var left = StepWiring.PauseLimit - sinceFirstPause.Elapsed;
            var decision = await PauseAsync(operationId, n, i, k, signature.ToJson(), live, Signatures(soFar), left).ConfigureAwait(false);
            if (decision) Interlocked.Exchange(ref waiting, 1);
            return decision;
        };
        void Started()
        {
            if (Interlocked.Exchange(ref waiting, 0) == 1)
                ChecklistStep(operationId, n, i, k, row => row["state"] = "running", opState: "running", planState: "running");
            HelperAnswered(live);
        }
        AdminStepResult result;
        try { result = await session.RunAsync(n, pause, Started, live.Stop.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Current.Warn($"checklist: op {operationId} step {n} administrator step exchange threw ex={ex.GetType().Name}", ErrorSites.AdminPlanStepEnded);
            result = new AdminStepResult("lost", null, "", false, "interrupted", []);
        }
        finally { HelperAnswered(live); }
        var all = Signatures(result.Signatures);
        // signature: the first program that needed the user, else the first checked (as a user step's receipt).
        var signature = (result.Signatures.FirstOrDefault(s => s.Status != ProgramSignatureResult.Signed) ?? result.Signatures.FirstOrDefault())?.ToJson();
        if (result.State == "skipped") return EndStep(operationId, n, i, k, "skipped", null, null, signature, stopPlan: true, live, signatures: all);

        var filtered = FilterStepOutput(result.Output);
        var output = new JsonObject
        {
            ["output"] = filtered.Text, ["exitCode"] = result.ExitCode, ["omittedLines"] = filtered.OmittedLines,
            ["masked"] = filtered.MaskedSecrets, ["truncated"] = filtered.Truncated || result.Truncated,
        };
        var done = result.State == "done" && result.ExitCode is 0;
        if (!done)
        {
            var line = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"checklist: op {operationId} step {n} administrator step ended state={LogCode(result.State)} reason={LogCode(result.Code)} exit={(result.ExitCode is { } x ? x.ToString(System.Globalization.CultureInfo.InvariantCulture) : "none")}");
            if (result.State == "stopped") AppLog.Current.Info(line, ErrorSites.AdminPlanStepEnded); // the user's Stop
            else AppLog.Current.Warn(line, ErrorSites.AdminPlanStepEnded);
        }
        JsonObject? stepError = done ? null : result.State switch
        {
            "stopped" => Refusal("stopped", ChecklistWords.StoppedPlan),
            "timed_out" => Refusal("timed_out", ChecklistWords.StepFailed),
            "not_started" when result.Code is StepProgramPath.Locked or StepProgramPath.Unresolved or StepProgramPath.Missing => Refusal(result.Code, ChecklistWords.ProgramLocked),
            "not_started" => Refusal(result.Code is { Length: > 0 and <= 40 } c ? c : "not_started", ChecklistWords.AdminStepNotStarted),
            "lost" => Refusal("interrupted", ChecklistWords.AdminStepLost),
            _ => Refusal(result.ExitCode is null ? result.Code ?? "failed" : "exit_code", ChecklistWords.StepFailed),
        };
        var ended = EndStep(operationId, n, i, k, done ? "done" : "failed", stepError, output, signature, signatures: all,
            undo: done && step["undoCommand"] is JsonValue ? new JsonObject { ["available"] = true, ["reason"] = null } : null,
            undoReason: step.Text("undo") == "none" ? "nothing_to_undo" : "not_supported");
        if (done && step["undoOf"] is JsonObject undoOf) _store.Write(db => MarkChecklistUndone(db, undoOf));
        return ended;
    }

    /// <summary>A code for the developer log: a short lowercase word (the helper's codes), "none" when absent, else "other".</summary>
    internal static string LogCode(string? code) =>
        code is null ? "none" : code.Length is > 0 and <= 40 && code.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_') ? code : "other";

    private static JsonArray? Signatures(IReadOnlyList<AdminSignature> list) =>
        list.Count == 0 ? null : new JsonArray([.. list.Select(s => (JsonNode?)s.ToJson())]);

    /// <summary>Ends the helper's session with the plan (done, a failed step, Stop or the host stopping). Never throws.</summary>
    private static async Task EndAdminSessionAsync(LiveChecklist live)
    {
        if (live.Admin is not { } session) return;
        live.Admin = null;
        try { await session.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Current.Warn($"checklist: ending the helper session failed ex={ex.GetType().Name}", ErrorSites.AdminPlanEndFailed);
        }
    }

    /// <summary>The host's progress words while the helper's session opens (Design v107 HelperPlanWords 4, the activity line).</summary>
    internal static class AdminProgress
    {
        public const string Waiting = "Waiting for your approval";
    }

    /// <summary>A checklist operation's adminSession while the helper's session opens: the Windows prompt, then the helper's window.</summary>
    public const string AdminSessionPrompt = "prompt", AdminSessionWindow = "window";
}
