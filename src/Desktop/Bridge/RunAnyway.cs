using System.Text.Json.Nodes;

namespace OptimizationTool.Desktop.Bridge;

/// <summary>What "Run this program anyway?" shows (§21 review D4, Design v109): the step's number and title, the file and why.</summary>
public sealed record RunAnywayView(int N, string Title, string File, bool Invalid);

/// <summary>
/// The words of "Run a program anyway" (design README "Confirm risky steps", Design v109) for the shell's own window: a step
/// without administrator rights. The administrator variant ("Optimus · Administrator steps", "It runs as administrator.")
/// is the helper's window.
/// </summary>
public static class RunAnywayText
{
    public const string TitleBar = RiskyStepsText.TitleBar;
    public const string Heading = "Run this program anyway?";
    public const string Unsigned = "It isn’t signed, so Windows can’t confirm who made it.";
    public const string Invalid = "Its signature isn’t valid, so it may have been changed after it was signed.";
    public const string ProgramLabel = "Program:";
    public const string Trust = "Only run it if you trust where it came from.";
    public const string Cancel = "Cancel";
    public const string Run = "Run anyway";

    public static string Step(int n) => $"Step {n}";

    /// <summary>The window's lines in order (tests check the wording here without showing a window).</summary>
    public static IReadOnlyList<DialogLine> Lines(RunAnywayView view) =>
    [
        new(DialogLineKind.Heading, Heading),
        new(DialogLineKind.Notice, view.Invalid ? Invalid : Unsigned),
        new(DialogLineKind.StepName, $"{Step(view.N)} {view.Title}"),
        new(DialogLineKind.Notice, ProgramLabel),
        new(DialogLineKind.Notice, view.File),
        new(DialogLineKind.Notice, Trust),
    ];
}

/// <summary>
/// Shell-handled <c>shell.runAnyway {operationId}</c> (§21 review D4): "Run it anyway…" on a checklist paused for an unsigned
/// or invalid download. The page only asks; the shell reads the operation and the plan from the host itself (operation.get,
/// action.get), never from the page. A step without administrator rights → the shell's own "Run this program anyway?"
/// window, and only its Run anyway sends <c>operation.continue {operationId, n, confirm:"shell"}</c>; an administrator step →
/// no shell window: <c>operation.continue {…, confirm:"helper"}</c>; the helper's own window asks before anything starts, and
/// the host answers only once that window did (the step started: continued; its Cancel paused the step again: cancelled),
/// so the page waits (confirmingRunAnyway) until then.
/// The page gets <c>{status: continued | cancelled | unavailable | error, error?, operation?}</c>. Cancel leaves the plan
/// paused on the step.
/// </summary>
public sealed partial class PlanApproval
{
    public const string RunAnywayMethod = "shell.runAnyway";

    private bool _runAnywayOpen;

    public async Task<string> HandleRunAnywayAsync(JsonNode id, JsonObject? parameters, IBackend backend, AppLog log, CancellationToken ct)
    {
        if (parameters is null || parameters.Count != 1 || parameters["operationId"] is not JsonValue v || !v.TryGetValue<string>(out var operationId)
            || !OperationIdPattern().IsMatch(operationId))
        {
            log.Warn($"shell: refused {RunAnywayMethod} (invalid params)");
            return BridgeMessages.Error(id, -32602, "Invalid params.", new JsonObject { ["field"] = "operationId" });
        }
        lock (_lock)
        {
            if (_runAnywayOpen) return BridgeMessages.Error(id, -32013, "A confirmation is already open.", new JsonObject { ["reason"] = "busy" });
            _runAnywayOpen = true;
        }
        try
        {
            var outcome = await RunAnywayAsync(operationId, backend, ct);
            log.Info($"shell: {RunAnywayMethod} {operationId} status={outcome["status"]!.GetValue<string>()}");
            return BridgeMessages.Result(id, outcome);
        }
        catch (BackendUnavailableException) { return BridgeMessages.Result(id, Status("error", "backend_unavailable")); }
        catch (OperationCanceledException) { return BridgeMessages.Result(id, Status("error", "cancelled")); }
        finally
        {
            lock (_lock) _runAnywayOpen = false;
        }
    }

    private async Task<JsonObject> RunAnywayAsync(string operationId, IBackend backend, CancellationToken ct)
    {
        // 1. The operation and its paused step, as the host has them.
        var got = await backend.CallAsync("operation.get", new JsonObject { ["operationId"] = operationId }, ct);
        if (got["error"] is JsonObject getError) return FromError(getError);
        if (got["result"] is not JsonObject op || Str(op["kind"]) != "checklist" || Str(op["state"]) != "paused") return Status("unavailable", "not_paused");
        var paused = (op["steps"] as JsonArray ?? []).OfType<JsonObject>().Where(s => Str(s["state"]) == "paused").ToList();
        if (paused.Count != 1 || paused[0]["n"] is not JsonValue nv || !nv.TryGetValue<int>(out var n) || n is < 1 or > 20) return Status("unavailable", "not_paused");
        var status = Str(paused[0]["signature"]?["status"]);
        if (status is not ("unsigned" or "invalid")) return Status("unavailable", "not_paused");
        if (Str(op["planId"]) is not { } planId || !PlanIdPattern().IsMatch(planId)) return Status("error", "bad_plan");

        // 2. The step in the host's plan: its title and whether it needs administrator rights.
        var plan = await backend.CallAsync("action.get", new JsonObject { ["planId"] = planId }, ct);
        if (plan["error"] is JsonObject planError) return FromError(planError);
        var step = (plan["result"]?["steps"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(s => s["n"] is JsonValue sv && sv.TryGetValue<int>(out var sn) && sn == n);
        if (step is null) return Status("error", "bad_plan");
        var admin = step["admin"] is JsonValue av && av.TryGetValue<bool>(out var a) && a;

        // 3. A step without administrator rights: the shell's own window decides. An administrator step: the helper's.
        if (!admin)
        {
            var file = PlanView.Clean(Str(paused[0]["signature"]?["file"]), 260) is { Length: > 0 } f ? f : "?";
            var view = new RunAnywayView(n, PlanView.Clean(Str(step["title"]) ?? Str(step["label"]), 120), file, status == "invalid");
            if (!await _prompt.ConfirmRunAnywayAsync(view, ct)) return Status("cancelled"); // the status line logs it
        }
        var continued = await backend.CallAsync("operation.continue", new JsonObject
        {
            ["operationId"] = operationId, ["n"] = n, ["confirm"] = admin ? "helper" : "shell",
        }, ct);
        if (continued["error"] is JsonObject continueError) return FromError(continueError);
        // An administrator step: the host answered once the helper's own window did. Its Cancel leaves the step paused.
        var after = continued["result"] as JsonObject;
        var stillPaused = admin && after is not null && Str(after["state"]) == "paused"
            && (after["steps"] as JsonArray ?? []).OfType<JsonObject>().Any(s => Str(s["state"]) == "paused" && s["n"] is JsonValue pv && pv.TryGetValue<int>(out var pn) && pn == n);
        var result = Status(stillPaused ? "cancelled" : "continued");
        if (after is not null && Str(after["operationId"]) == operationId) result["operation"] = after.DeepClone();
        return result;
    }
}
