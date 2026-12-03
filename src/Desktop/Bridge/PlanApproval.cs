using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OptimizationTool.Desktop.Bridge;

/// <summary>NotTicked: a plan flagged irreversible or data_loss was closed without the required tick (m9 §4.1), a decline.</summary>
public enum PlanDecision { Decline, Approve, Expired, NotTicked }

/// <summary>The trusted approval surface (native dialog in production). Anything but an explicit Approve is a decline.</summary>
public interface IPlanApprovalPrompt
{
    Task<PlanDecision> ConfirmAsync(PlanView view, CancellationToken ct);

    /// <summary>
    /// m9 §21.11 item 11: "Optimus · Confirm risky steps" for a plan without administrator steps but with a ticked red-badge
    /// step. True only for an explicit Run; Esc, Enter and closing are Cancel. A prompt that knows no such window cancels.
    /// </summary>
    Task<bool> ConfirmRiskyAsync(RiskyStepsView view, CancellationToken ct) => Task.FromResult(false);

    /// <summary>
    /// §21 review D4: "Run this program anyway?" for a paused step without administrator rights. True only for an explicit
    /// Run anyway; Esc, Enter and closing are Cancel. A prompt that knows no such window cancels.
    /// </summary>
    Task<bool> ConfirmRunAnywayAsync(RunAnywayView view, CancellationToken ct) => Task.FromResult(false);
}

/// <summary>
/// Shell-handled <c>shell.approvePlan {planId}</c> (m4-actions.md §1.2, §4 "Shell approval flow"). The shell reads the
/// plan from the host, shows it natively, and on Approve sends <c>action.challenge</c> then
/// <c>action.approve {planId, planHash, nonce}</c> on its own connection. The renderer only gets <c>{status, operationId?}</c>.
/// </summary>
public sealed partial class PlanApproval
{
    public const string Method = "shell.approvePlan";
    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(1);

    private readonly IPlanApprovalPrompt _prompt;
    private readonly Func<long> _nowTicks;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Lock _lock = new();
    private bool _open;
    private long _lastStartTicks = long.MinValue;

    public PlanApproval(IPlanApprovalPrompt prompt, Func<long>? nowTicks = null, Func<DateTimeOffset>? utcNow = null)
    {
        _prompt = prompt;
        _nowTicks = nowTicks ?? Stopwatch.GetTimestamp;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<string> HandleAsync(JsonNode id, JsonObject? parameters, IBackend backend, AppLog log, CancellationToken ct)
    {
        // m9 §21.11 item 11: a checklist's approval also carries the ticked step numbers and the restore-point tick (nothing else).
        var choice = parameters is null ? default : TickedParams(parameters);
        if (parameters is null || parameters.Any(kv => kv.Key is not ("planId" or "ticked" or "restorePoint"))
            || parameters["planId"] is not JsonValue v || !v.TryGetValue<string>(out var planId) || !PlanIdPattern().IsMatch(planId)
            || choice.Field is not null)
        {
            log.Warn($"shell: refused {Method} (invalid params)");
            return BridgeMessages.Error(id, -32602, "Invalid params.", new JsonObject { ["field"] = choice.Field ?? "planId" });
        }

        lock (_lock)
        {
            if (_open)
                return BridgeMessages.Error(id, -32013, "An approval is already open.", new JsonObject { ["reason"] = "busy" });
            var now = _nowTicks();
            if (_lastStartTicks != long.MinValue && now - _lastStartTicks < MinInterval.TotalSeconds * Stopwatch.Frequency)
                return BridgeMessages.Error(id, -32013, "Too many requests.", new JsonObject { ["reason"] = "rate_limited" });
            _open = true;
            _lastStartTicks = now;
        }

        try
        {
            var outcome = await RunAsync(planId, choice.Ticked, choice.RestorePoint, backend, log, ct);
            log.Info($"shell: {Method} {planId} status={outcome["status"]!.GetValue<string>()}");
            return BridgeMessages.Result(id, outcome);
        }
        catch (BackendUnavailableException)
        {
            return BridgeMessages.Result(id, Status("error", "backend_unavailable"));
        }
        catch (OperationCanceledException)
        {
            return BridgeMessages.Result(id, Status("error", "cancelled"));
        }
        finally
        {
            lock (_lock) _open = false;
        }
    }

    /// <summary>ticked: distinct step numbers 1–20 (1–20 of them); restorePoint: a boolean, only beside ticked. Field = the bad one.</summary>
    private static (List<int>? Ticked, bool RestorePoint, string? Field) TickedParams(JsonObject p)
    {
        if (p["ticked"] is null) return (null, false, p["restorePoint"] is null ? null : "restorePoint");
        if (p["ticked"] is not JsonArray a || a.Count is 0 or > 20) return (null, false, "ticked");
        var ticked = new List<int>();
        foreach (var x in a)
        {
            if (x is not JsonValue v || !v.TryGetValue<int>(out var n) || n is < 1 or > 20 || ticked.Contains(n)) return (null, false, "ticked");
            ticked.Add(n);
        }
        var restorePoint = false;
        if (p["restorePoint"] is not null && (p["restorePoint"] is not JsonValue rv || !rv.TryGetValue(out restorePoint))) return (null, false, "restorePoint");
        ticked.Sort();
        return (ticked, restorePoint, null);
    }

    private async Task<JsonObject> RunAsync(string planId, List<int>? ticked, bool restorePoint, IBackend backend, AppLog log, CancellationToken ct)
    {
        // 1. The plan as the host has it.
        var got = await backend.CallAsync("action.get", new JsonObject { ["planId"] = planId }, ct);
        if (got["error"] is JsonObject getError) return FromError(getError);
        if (got["result"] is not JsonObject plan) return Status("error", "bad_plan");

        var status = Str(plan["status"]);
        if (status == "expired" || status is null) return Status(status ?? "error", status is null ? "bad_plan" : null);
        if (status != "awaiting_user") return Status("unavailable", CodeOrNull(status));
        if (Str(plan["planHash"]) is not { Length: > 0 and <= 128 } planHash) return Status("error", "bad_plan");
        if (Str(plan["planId"]) is { } echoed && echoed != planId) return Status("error", "bad_plan");

        // m9 §21.11 item 11: a plan with command steps is approved by its checklist, with a window only when it is risky.
        var checklist = Str(plan["kind"]) == "checklist";
        if (checklist != ticked is not null) return Status("error", checklist ? "not_ticked" : "not_checklist");
        if (checklist) return await RunChecklistAsync(planId, planHash, plan, ticked!, restorePoint, backend, log, ct);

        var view = PlanView.From(plan);
        if (view is null) return Status("error", "bad_plan");
        if (view.ExpiresAt <= _utcNow()) return Status("expired");

        // 2. The user decides on exactly this plan.
        var decision = await _prompt.ConfirmAsync(view, ct);
        if (decision == PlanDecision.Expired || (decision == PlanDecision.Approve && view.ExpiresAt <= _utcNow()))
            return Status("expired");
        if (decision != PlanDecision.Approve)
        {
            var declined = await backend.CallAsync("action.decline", new JsonObject { ["planId"] = planId }, ct);
            if (declined["error"] is JsonObject declineError) return FromError(declineError);
            return decision == PlanDecision.NotTicked && view.NeedsTick ? Status("declined", "not_ticked") : Status("declined");
        }

        // 3. Re-read: the plan must still be the one the user saw.
        var again = await backend.CallAsync("action.get", new JsonObject { ["planId"] = planId }, ct);
        if (again["error"] is JsonObject againError) return FromError(againError);
        if (Str(again["result"]?["planHash"]) != planHash)
        {
            log.Warn($"shell: {Method} {planId} changed after it was shown; not approved");
            return Status("stale");
        }
        if (Str(again["result"]?["status"]) is { } s2 && s2 != "awaiting_user")
            return s2 == "expired" ? Status("expired") : Status("unavailable", CodeOrNull(s2));

        // 4. One-time nonce, then approve the exact hash that was shown.
        var challenge = await backend.CallAsync("action.challenge", new JsonObject { ["planId"] = planId }, ct);
        if (challenge["error"] is JsonObject challengeError) return FromError(challengeError);
        if (Str(challenge["result"]?["nonce"]) is not { Length: > 0 and <= 256 } nonce) return Status("error", "bad_challenge");

        var approveParams = new JsonObject { ["planId"] = planId, ["planHash"] = planHash, ["nonce"] = nonce };
        var approved = await backend.CallAsync("action.approve", approveParams, ct);
        if (approved["error"] is JsonObject approveError) return FromError(approveError);

        var result = Status("approved");
        if (Str(approved["result"]?["operationId"]) is { } opId && OperationIdPattern().IsMatch(opId)) result["operationId"] = opId;
        return result;
    }

    /// <summary>
    /// A checklist (m9 §21.11 item 11, "only risky plans"): the shell classifies the ticked steps from the host's own plan
    /// (the page can't downgrade it). An administrator step (§21 phase 3 H) → no shell window: the click in the checklist is the
    /// approval, and after the one UAC prompt the helper's own window lists every ticked step (window policy (a)); a ticked
    /// red-badge step → "Confirm risky steps", where Cancel leaves the plan waiting (nothing is declined); otherwise the click
    /// in the checklist was the approval. Then the same re-read, challenge and approve, with the ticks bound into the nonce.
    /// </summary>
    private async Task<JsonObject> RunChecklistAsync(string planId, string planHash, JsonObject plan, List<int> ticked, bool restorePoint,
        IBackend backend, AppLog log, CancellationToken ct)
    {
        if (TryTime(plan["expiresAt"]) is { } expires && expires <= _utcNow()) return Status("expired");
        var (window, risky, error) = PlanWindowPolicy.Classify(plan, ticked);
        if (error is not null) return Status("error", error);
        var restorePointOffered = plan["restorePoint"]?["available"] is JsonValue av && av.TryGetValue<bool>(out var offered) && offered;
        if (restorePoint && !restorePointOffered) return Status("error", "no_restore_point");
        if (window == PlanWindow.Risky && !await _prompt.ConfirmRiskyAsync(risky!, ct)) return Status("cancelled"); // the status line logs it

        var again = await backend.CallAsync("action.get", new JsonObject { ["planId"] = planId }, ct);
        if (again["error"] is JsonObject againError) return FromError(againError);
        if (Str(again["result"]?["planHash"]) != planHash) return Status("stale"); // the status line logs it
        if (Str(again["result"]?["status"]) is { } s2 && s2 != "awaiting_user")
            return s2 == "expired" ? Status("expired") : Status("unavailable", CodeOrNull(s2));

        var ticks = new JsonArray([.. ticked.Select(n => (JsonNode?)JsonValue.Create(n))]);
        var challenge = await backend.CallAsync("action.challenge",
            new JsonObject { ["planId"] = planId, ["ticked"] = ticks.DeepClone(), ["restorePoint"] = restorePoint }, ct);
        if (challenge["error"] is JsonObject challengeError) return FromError(challengeError);
        if (Str(challenge["result"]?["nonce"]) is not { Length: > 0 and <= 256 } nonce) return Status("error", "bad_challenge");
        var approved = await backend.CallAsync("action.approve", new JsonObject
        {
            ["planId"] = planId, ["planHash"] = planHash, ["nonce"] = nonce, ["ticked"] = ticks.DeepClone(), ["restorePoint"] = restorePoint,
        }, ct);
        if (approved["error"] is JsonObject approveError) return FromError(approveError);
        var result = Status("approved");
        if (Str(approved["result"]?["operationId"]) is { } opId && OperationIdPattern().IsMatch(opId)) result["operationId"] = opId;
        return result;
    }

    private static DateTimeOffset? TryTime(JsonNode? n) =>
        Str(n) is { } s && DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    /// <summary>-32002 → stale; -32013 with an expiry reason → expired; otherwise a short code. Messages and data are not relayed.</summary>
    private static JsonObject FromError(JsonObject error)
    {
        var code = error["code"] is JsonValue c && c.TryGetValue<int>(out var ci) ? ci : 0;
        var reason = Str(error["data"]?["reason"]);
        return code switch
        {
            -32002 => Status("stale"),
            -32004 => Status("unavailable", "scan_active"), // m9 §5.7: a scan holds the lease; the plan keeps waiting
            -32013 when reason is "expired" or null => Status("expired"),
            -32013 when reason == "blocked_in_sequence" => Sequence(error["data"]),
            -32013 => Status("unavailable", CodeOrNull(reason)),
            -32001 => Status("error", "not_found"),
            _ => Status("error", "backend_error"),
        };
    }

    /// <summary>
    /// §21 P3H item 5: the whole plan in order was refused at approval: the step that made it worse (n) and the host's detail
    /// line pass to the page (n 1–20; the detail as plain text of at most 300 characters, else left out).
    /// </summary>
    private static JsonObject Sequence(JsonNode? data)
    {
        var o = Status("unavailable", "blocked_in_sequence");
        if (data?["n"] is JsonValue nv && nv.TryGetValue<int>(out var n) && n is >= 1 and <= 20) o["n"] = n;
        if (Str(data?["detail"]) is { Length: > 0 and <= 300 } detail && !detail.Any(ch => char.IsControl(ch) || char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format))
            o["detail"] = detail;
        return o;
    }

    private static JsonObject Status(string status, string? error = null)
    {
        var o = new JsonObject { ["status"] = status };
        if (error is not null) o["error"] = error;
        return o;
    }

    private static string? CodeOrNull(string? s) => s is not null && CodePattern().IsMatch(s) ? s : null;
    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    [GeneratedRegex("^plan-[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex PlanIdPattern();

    [GeneratedRegex("^op-[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex OperationIdPattern();

    [GeneratedRegex("^[a-z][a-z0-9_]{0,39}$")]
    private static partial Regex CodePattern();
}
