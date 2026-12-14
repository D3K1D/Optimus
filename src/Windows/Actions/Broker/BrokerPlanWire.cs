using System.Globalization;
using System.Text.Json.Nodes;
using OptimizationTool.Engine.Commands;

namespace OptimizationTool.Windows.Actions.Broker;

// §21 phase 3 part H (contracts/m9-ai-powers.md §21.11 items 4, 5, 12): the helper's PLAN connection. Its first frame fixes
// the connection's type (as request, script and read do); afterwards the host may only ask for the next administrator step,
// answer a pause, stop, or end the session. Every helper frame carries the launch nonce and a sequence number from 1 without
// gaps; plan_end is always last.
//
// Host → helper:
//   {type:"plan", version:1, nonce, planId, operationId, planHash, approvalHash, guardVersion, approvedAt, folder, restorePoint,
//    steps:[{n, kind, admin, title, what, command, undoCommand, contentHash, tags, tier, undo, programs}]}   (every ticked step)
//   {type:"plan_next", nonce, n}        run administrator step n (0 = the restore point), in the plan's order
//   {type:"plan_continue", nonce, n}    Run it anyway, for the step paused on an unsigned or invalid program
//   {type:"stop", nonce}                Stop: the step's processes end, a pause ends, the session ends
//   {type:"plan_done", nonce}           the plan ended: the session ends
// Helper → host:
//   plan_ready {}                       after Run in the helper's window and its journal record
//   plan_step_started {n}               the step is about to start (nothing of it ran before this frame)
//   plan_step_paused {n, signature, checked}
//   plan_step_output {n, text}          the step's raw output, in pieces (the host filters it)
//   plan_step_end {n, state, exitCode, code, truncated, signatures, restorePoint}
//   plan_end {state, code}              complete | declined | refused | stopped | timeout | bad_frame

/// <summary>One ticked step on the plan connection (see <see cref="AdminPlanStep"/>).</summary>
public sealed record BrokerPlanStep(int N, string Kind, bool Admin, string Title, string What, string? Command, string? UndoCommand,
    string? ContentHash, IReadOnlyList<string> Tags, string Tier, string Undo, IReadOnlyList<string> Programs)
{
    public static BrokerPlanStep From(AdminPlanStep s) =>
        new(s.N, s.Kind, s.Admin, s.Title, s.What, s.Command, s.UndoCommand, s.ContentHash, s.Tags, s.Tier, s.Undo, s.Programs);

    public JsonObject ToJson() => new()
    {
        ["n"] = N, ["kind"] = Kind, ["admin"] = Admin, ["title"] = Title, ["what"] = What, ["command"] = Command, ["undoCommand"] = UndoCommand,
        ["contentHash"] = ContentHash, ["tags"] = Strings(Tags), ["tier"] = Tier, ["undo"] = Undo, ["programs"] = Strings(Programs),
    };

    internal static JsonArray Strings(IEnumerable<string> items) => new([.. items.Select(s => (JsonNode?)JsonValue.Create(s))]);
}

/// <summary>
/// Host → helper, the plan session's first frame. The helper trusts none of it: it recomputes the approval hash from the
/// steps, re-runs the guard on every administrator command, checks and holds the folder, and shows the steps in its own
/// window. Strict parsing: every key present, nothing unknown, every value within its cap.
/// </summary>
public sealed record BrokerPlanRequest(string Nonce, string PlanId, string OperationId, string PlanHash, string ApprovalHash, string GuardVersion,
    DateTimeOffset ApprovedAt, string Folder, bool RestorePoint, IReadOnlyList<BrokerPlanStep> Steps)
{
    public const int Version = 1;

    /// <summary>S-36: the plan's AI, shown only in the window's undo words (<see cref="StepBadgeWords.AiName"/>); null: "AI".</summary>
    public string? Ai { get; init; }
    /// <summary>A plan's steps (the fix cap, m9 §4); the step numbers a ticked set can name.</summary>
    public const int MaxSteps = 6, MaxN = 20;
    public const int MaxTitle = 120, MaxWhat = 400, MaxCommand = 4096, MaxPrograms = 64, MaxPath = 1024; // §21 final R: bare names and their folder copies are listed too

    public static readonly IReadOnlySet<string> Tiers = new HashSet<string>(StringComparer.Ordinal) { "allowed", "danger", "blocked", "blockedByTarget" };
    public static readonly IReadOnlySet<string> Undos = new HashSet<string>(StringComparer.Ordinal) { "yes", "no", "none" };

    public static BrokerPlanRequest From(string nonce, AdminPlanRequest r) =>
        new(nonce, r.PlanId, r.OperationId, r.PlanHash, r.ApprovalHash, r.GuardVersion, r.ApprovedAt, r.Folder, r.RestorePoint, [.. r.Steps.Select(BrokerPlanStep.From)])
        {
            Ai = StepBadgeWords.AiName(r.Ai),
        };

    public JsonObject ToJson() => new()
    {
        ["type"] = "plan", ["version"] = Version, ["nonce"] = Nonce, ["planId"] = PlanId, ["operationId"] = OperationId, ["planHash"] = PlanHash,
        ["approvalHash"] = ApprovalHash, ["guardVersion"] = GuardVersion,
        ["approvedAt"] = ApprovedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
        ["folder"] = Folder, ["restorePoint"] = RestorePoint, ["steps"] = new JsonArray([.. Steps.Select(s => (JsonNode?)s.ToJson())]), ["ai"] = Ai,
    };

    /// <summary>The approval hash recomputed from these steps (§21.11 item 5): what the helper compares with <see cref="ApprovalHash"/>.</summary>
    public string ComputeApprovalHash() => ChecklistHashes.Ticked(PlanHash, GuardVersion, RestorePoint, Steps.Select(s => new ChecklistHashes.Item(s.N,
        s.Command is { } c ? ChecklistHashes.Sha256(c) : null, s.UndoCommand is { } u ? ChecklistHashes.Sha256(u) : null, s.ContentHash)));

    public static bool IsPlan(JsonNode? node) => node is JsonObject o && BrokerWire.Str(o["type"]) == "plan";

    private static readonly HashSet<string> Keys =
        ["type", "version", "nonce", "planId", "operationId", "planHash", "approvalHash", "guardVersion", "approvedAt", "folder", "restorePoint", "steps", "ai"];

    private static readonly HashSet<string> StepKeys = ["n", "kind", "admin", "title", "what", "command", "undoCommand", "contentHash", "tags", "tier", "undo", "programs"];

    /// <summary>Null when anything is missing, unknown, mistyped, out of order or over a cap; or when no step needs the helper.</summary>
    public static BrokerPlanRequest? Parse(JsonNode? node)
    {
        if (node is not JsonObject o || o.Count != Keys.Count || o.Any(kv => !Keys.Contains(kv.Key)) || BrokerWire.Str(o["type"]) != "plan"
            || BrokerWire.Int(o["version"]) != Version) return null;
        var nonce = BrokerWire.Str(o["nonce"], 64);
        var planId = BrokerWire.Str(o["planId"], 80);
        var operationId = BrokerWire.Str(o["operationId"], 64);
        var planHash = BrokerWire.Str(o["planHash"], 64);
        var approvalHash = BrokerWire.Str(o["approvalHash"], 64);
        var guardVersion = BrokerWire.Str(o["guardVersion"], 64);
        var folder = BrokerWire.Str(o["folder"], 260);
        if (nonce is null || planId is null || operationId is null || planHash is null || !BrokerWire.IsHash(planHash) || approvalHash is null
            || !BrokerWire.IsHash(approvalHash) || guardVersion is null || !Plain(guardVersion) || folder is null || !Plain(folder)) return null;
        if (BrokerWire.Str(o["approvedAt"], 40) is not { } at || !DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var approvedAt)) return null;
        if (o["restorePoint"] is not JsonValue rv || !rv.TryGetValue<bool>(out var restorePoint)) return null;
        if (o["steps"] is not JsonArray a || a.Count is 0 or > MaxSteps) return null;
        var steps = new List<BrokerPlanStep>();
        foreach (var item in a)
        {
            if (ParseStep(item) is not { } step || (steps.Count > 0 && step.N <= steps[^1].N)) return null;
            steps.Add(step);
        }
        if (!steps.Any(s => s.Admin)) return null;
        string? ai = null;
        if (o["ai"] is not null)
        {
            if (BrokerWire.Str(o["ai"], 40) is not { } aiText || StepBadgeWords.AiName(aiText) is null) return null;
            ai = aiText;
        }
        return new BrokerPlanRequest(nonce, planId, operationId, planHash, approvalHash, guardVersion, approvedAt, folder, restorePoint, steps) { Ai = ai };
    }

    private static BrokerPlanStep? ParseStep(JsonNode? node)
    {
        if (node is not JsonObject s || s.Count != StepKeys.Count || s.Any(kv => !StepKeys.Contains(kv.Key))) return null;
        if (BrokerWire.Int(s["n"]) is not { } n || n is < 1 or > MaxN) return null;
        var kind = BrokerWire.Str(s["kind"]);
        if (s["admin"] is not JsonValue av || !av.TryGetValue<bool>(out var admin)) return null;
        var title = Text(s["title"], MaxTitle);
        var what = Text(s["what"], MaxWhat);
        var tier = BrokerWire.Str(s["tier"]);
        var undo = BrokerWire.Str(s["undo"]);
        if (title is null || title.Length == 0 || what is null || tier is null || !Tiers.Contains(tier) || undo is null || !Undos.Contains(undo)) return null;
        var tags = StringList(s["tags"], StepTags.All.Count + 2, 40);
        var programs = StringList(s["programs"], MaxPrograms, MaxPath);
        if (tags is null || programs is null || tags.Any(t => !StepTags.All.Contains(t)) || tags.Distinct(StringComparer.Ordinal).Count() != tags.Count) return null;
        if (programs.Any(p => !Plain(p))) return null;
        string? command = null, undoCommand = null, contentHash = null;
        switch (kind)
        {
            case "command":
                command = BrokerWire.Str(s["command"], MaxCommand);
                undoCommand = s["undoCommand"] is null ? null : BrokerWire.Str(s["undoCommand"], MaxCommand);
                if (command is null || CommandClassifier.ForbiddenCharacter(command) is not null || (s["undoCommand"] is not null && undoCommand is null)
                    || (undoCommand is not null && CommandClassifier.ForbiddenCharacter(undoCommand) is not null) || s["contentHash"] is not null) return null;
                break;
            case "change":
                // A ready-made change runs in the host (an administrator one never reaches a plan with commands).
                contentHash = BrokerWire.Str(s["contentHash"], 128);
                if (admin || s["command"] is not null || s["undoCommand"] is not null || contentHash is null || programs.Count > 0) return null;
                break;
            default: return null;
        }
        return new BrokerPlanStep(n, kind!, admin, title, what, command, undoCommand, contentHash, tags, tier, undo, programs);
    }

    /// <summary>Window text: present (may be empty), within its cap, no control or format characters.</summary>
    private static string? Text(JsonNode? n, int max) =>
        n is JsonValue v && v.TryGetValue(out string? s) && s.Length <= max && Plain(s) ? s : null;

    private static bool Plain(string s) => !s.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format);

    private static List<string>? StringList(JsonNode? n, int maxItems, int maxChars)
    {
        if (n is not JsonArray a || a.Count > maxItems) return null;
        var list = new List<string>();
        foreach (var x in a)
        {
            if (BrokerWire.Str(x, maxChars) is not { } s) return null;
            list.Add(s);
        }
        return list;
    }
}

/// <summary>Host → helper frames after the first (see the file's header). Parsed strictly by the helper.</summary>
public static class BrokerPlanCommands
{
    public static JsonObject Next(string nonce, int n) => new() { ["type"] = "plan_next", ["nonce"] = nonce, ["n"] = n };
    public static JsonObject Continue(string nonce, int n) => new() { ["type"] = "plan_continue", ["nonce"] = nonce, ["n"] = n };
    public static JsonObject Done(string nonce) => new() { ["type"] = "plan_done", ["nonce"] = nonce };

    /// <summary>(kind next | continue | done | stop, n) for a well-formed frame of this nonce; null otherwise.</summary>
    public static (string Kind, int N)? Parse(JsonNode? node, string nonce)
    {
        if (BrokerStop.Is(node, nonce) && node is JsonObject so && so.Count == 2) return ("stop", 0);
        if (node is not JsonObject o || BrokerWire.Str(o["nonce"], 64) is not { } n || !BrokerProtocol.NonceEquals(n, nonce)) return null;
        switch (BrokerWire.Str(o["type"]))
        {
            case "plan_done" when o.Count == 2: return ("done", 0);
            case "plan_next" when o.Count == 3 && BrokerWire.Int(o["n"]) is { } next && next is >= 0 and <= BrokerPlanRequest.MaxN: return ("next", next);
            case "plan_continue" when o.Count == 3 && BrokerWire.Int(o["n"]) is { } c && c is >= 1 and <= BrokerPlanRequest.MaxN: return ("continue", c);
            default: return null;
        }
    }
}

/// <summary>Helper → host frames of a plan session (see the file's header), each with the nonce and its sequence number.</summary>
public static class BrokerPlanFrames
{
    /// <summary>Raw output per frame (characters) and per step in all (the rest is cut and counted as truncated).</summary>
    public const int MaxOutputChars = 16 * 1024, MaxStepOutputChars = 1 << 20;

    public static readonly IReadOnlySet<string> StepStates = new HashSet<string>(StringComparer.Ordinal)
        { "done", "failed", "stopped", "timed_out", "not_started", "skipped" };

    public static readonly IReadOnlySet<string> EndStates = new HashSet<string>(StringComparer.Ordinal)
        { "complete", "declined", "refused", "stopped", "timeout", "bad_frame" };

    private static JsonObject Frame(string type, string nonce, int seq) => new() { ["type"] = type, ["nonce"] = nonce, ["seq"] = seq };

    public static JsonObject Ready(string nonce, int seq) => Frame("plan_ready", nonce, seq);

    public static JsonObject StepStarted(string nonce, int seq, int n)
    {
        var f = Frame("plan_step_started", nonce, seq);
        f["n"] = n;
        return f;
    }

    public static JsonObject StepOutput(string nonce, int seq, int n, string text)
    {
        var f = Frame("plan_step_output", nonce, seq);
        f["n"] = n;
        f["text"] = BrokerWire.Clip(text, MaxOutputChars);
        return f;
    }

    public static JsonObject StepPaused(string nonce, int seq, int n, AdminSignature signature, IReadOnlyList<AdminSignature> soFar)
    {
        var f = Frame("plan_step_paused", nonce, seq);
        f["n"] = n;
        f["signature"] = Sig(signature);
        f["checked"] = new JsonArray([.. soFar.Select(s => (JsonNode?)Sig(s))]);
        return f;
    }

    public static JsonObject StepEnd(string nonce, int seq, int n, string state, int? exitCode, string? code, bool truncated,
        IReadOnlyList<AdminSignature> signatures, (string Result, DateTimeOffset? At)? restorePoint)
    {
        var f = Frame("plan_step_end", nonce, seq);
        f["n"] = n;
        f["state"] = state;
        f["exitCode"] = exitCode;
        f["code"] = code;
        f["truncated"] = truncated;
        f["signatures"] = new JsonArray([.. signatures.Select(s => (JsonNode?)Sig(s))]);
        f["restorePoint"] = restorePoint is { } rp ? new JsonObject
        {
            ["result"] = rp.Result, ["at"] = rp.At?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        } : null;
        return f;
    }

    public static JsonObject End(string nonce, int seq, string state, string? code)
    {
        var f = Frame("plan_end", nonce, seq);
        f["state"] = state;
        f["code"] = code;
        return f;
    }

    private static JsonObject Sig(AdminSignature s) => new()
    {
        ["status"] = s.Status, ["publisher"] = BrokerWire.Clip(s.Publisher, 200), ["file"] = BrokerWire.Clip(s.File, 260),
    };

    /// <summary>One parsed helper frame.</summary>
    public sealed record Parsed(string Kind, int Seq, int N, string? Text, string? State, int? ExitCode, string? Code, bool Truncated,
        IReadOnlyList<AdminSignature> Signatures, AdminSignature? Signature, (string Result, DateTimeOffset? At)? RestorePoint);

    /// <summary>A well-formed frame of this nonce (kind ready | started | paused | output | end | session_end); null otherwise.</summary>
    public static Parsed? Parse(JsonNode? node, string nonce)
    {
        if (node is not JsonObject o || BrokerWire.Str(o["nonce"], 64) is not { } n || !BrokerProtocol.NonceEquals(n, nonce)
            || BrokerWire.Int(o["seq"]) is not { } seq || seq < 1) return null;
        int? StepN() => BrokerWire.Int(o["n"]) is { } x && x is >= 0 and <= BrokerPlanRequest.MaxN ? x : null;
        switch (BrokerWire.Str(o["type"]))
        {
            case "plan_ready" when o.Count == 3:
                return new("ready", seq, 0, null, null, null, null, false, [], null, null);
            case "plan_step_started" when o.Count == 4 && StepN() is { } started:
                return new("started", seq, started, null, null, null, null, false, [], null, null);
            case "plan_step_output" when o.Count == 5 && StepN() is { } outN && o["text"] is JsonValue tv && tv.TryGetValue(out string? text)
                                         && text.Length <= MaxOutputChars:
                return new("output", seq, outN, text, null, null, null, false, [], null, null);
            case "plan_step_paused" when o.Count == 6 && StepN() is { } pausedN && ParseSig(o["signature"]) is { } sig && ParseSigs(o["checked"]) is { } soFar:
                return new("paused", seq, pausedN, null, null, null, null, false, soFar, sig, null);
            case "plan_step_end" when o.Count == 10 && StepN() is { } endN && BrokerWire.Str(o["state"]) is { } state && StepStates.Contains(state)
                                      && o["truncated"] is JsonValue trv && trv.TryGetValue<bool>(out var truncated) && ParseSigs(o["signatures"]) is { } sigs
                                      && OptionalCode(o["code"], out var code) && OptionalInt(o["exitCode"], out var exit)
                                      && ParseRestorePoint(o["restorePoint"], out var rp):
                return new("end", seq, endN, null, state, exit, code, truncated, sigs, null, rp);
            case "plan_end" when o.Count == 5 && BrokerWire.Str(o["state"]) is { } endState && EndStates.Contains(endState) && OptionalCode(o["code"], out var endCode):
                return new("session_end", seq, 0, null, endState, null, endCode, false, [], null, null);
            default: return null;
        }
    }

    private static bool OptionalCode(JsonNode? n, out string? code)
    {
        code = null;
        if (n is null) return true;
        code = BrokerWire.Str(n, 64);
        return code is not null && BrokerWire.IsCode(code);
    }

    private static bool OptionalInt(JsonNode? n, out int? value)
    {
        value = null;
        if (n is null) return true;
        value = BrokerWire.Int(n);
        return value is not null;
    }

    private static bool ParseRestorePoint(JsonNode? n, out (string Result, DateTimeOffset? At)? rp)
    {
        rp = null;
        if (n is null) return true;
        if (n is not JsonObject o || o.Count != 2 || BrokerWire.Str(o["result"]) is not { } result || result is not ("created" or "reused" or "failed")) return false;
        DateTimeOffset? at = null;
        if (o["at"] is not null)
        {
            if (BrokerWire.Str(o["at"], 40) is not { } s || !DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)) return false;
            at = t;
        }
        rp = (result, at);
        return true;
    }

    private static AdminSignature? ParseSig(JsonNode? n)
    {
        if (n is not JsonObject o || o.Count != 3 || BrokerWire.Str(o["status"]) is not { } status
            || status is not (ProgramSignatureResult.Signed or ProgramSignatureResult.Unsigned or ProgramSignatureResult.Invalid)
            || BrokerWire.Str(o["file"], 260) is not { } file) return null;
        string? publisher = null;
        if (o["publisher"] is not null && (publisher = BrokerWire.Str(o["publisher"], 200)) is null) return null;
        return new AdminSignature(status, publisher, file);
    }

    private static List<AdminSignature>? ParseSigs(JsonNode? n)
    {
        if (n is not JsonArray a || a.Count > BrokerPlanRequest.MaxPrograms) return null;
        var list = new List<AdminSignature>();
        foreach (var x in a)
        {
            if (ParseSig(x) is not { } s) return null;
            list.Add(s);
        }
        return list;
    }
}
