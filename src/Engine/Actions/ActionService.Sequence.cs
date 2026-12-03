using System.Text.Json.Nodes;
using OptimizationTool.Engine.Commands;
using OptimizationTool.Transport.Logging;

namespace OptimizationTool.Engine.Actions;

// The whole plan in order (m9 §21 P2 integration): each command step is assessed on its own when the plan is made; when it
// is proposed, at approval and again before the run the ticked steps' commands are also read JOINED in order, with the real
// parser. A link, a cd or a variable set in one step and used in a later one only shows up there. Final S item 7: each step
// is compared with ITSELF (PlanSequence, the same code the helper runs). A step that is blocked read in order refuses the
// plan (blocked_in_sequence, with that step). A step that becomes danger or gets a red tag is RAISED when the plan is
// proposed: tier and tags carry the raise (so the plan hash, the badges and the window rule see it) and ownTier/ownTags keep
// its own. At approval and before the run the ticked steps are read again from their own tier and tags: a raise the step
// doesn't show refuses; the helper is sent each step's own tier and tags with the raise the ticked steps give (it derives
// the same with its own guard, or refuses with plan_mismatch). An unrelated danger step elsewhere never hides a raise.
public sealed partial class ActionService
{
    /// <summary>A step does more after the ticked steps before it than on its own (and the plan can't show it): refused, nothing runs.</summary>
    public const string BlockedInSequence = "blocked_in_sequence";

    /// <summary>No parser could read the joined commands (fail closed).</summary>
    public const string SequenceParserUnavailable = "parser_unavailable";

    private static List<string> TagList(JsonNode? tags) => (tags as JsonArray ?? []).Select(t => t?.GetValue<string>()).OfType<string>().ToList();

    /// <summary>A command step's OWN tier and tags (the guard over it alone): ownTier/ownTags when it was raised, else tier/tags.</summary>
    internal static (string Tier, List<string> Tags) OwnOf(JsonObject s) =>
        (s["ownTier"]?.GetValue<string>() ?? s["tier"]?.GetValue<string>() ?? "allowed", TagList(s["ownTags"] ?? s["tags"]));

    /// <summary>
    /// The ticked command steps read in order from their own tier and tags (PlanSequence). A refusal {code, message, n, detail}
    /// when a step is blocked so, when no parser can read them, or (<paramref name="mustBeShown"/>) when a step's raise is more
    /// than its tier and tags show; else the raised steps by n (empty with fewer than two commands).
    /// </summary>
    internal async Task<(JsonObject? Refusal, IReadOnlyDictionary<int, SequenceRaise> Raised)> ReadSequenceAsync(JsonObject plan, IReadOnlyList<int> ticked,
        bool mustBeShown, CancellationToken ct)
    {
        var none = new Dictionary<int, SequenceRaise>();
        var commands = StepsOf(plan).Where(s => s.Text("kind") == "command" && ticked.Contains(s["n"]!.GetValue<int>())).ToList();
        if (commands.Count < 2) return (null, none);
        var steps = commands.Select(s =>
        {
            var (tier, tags) = OwnOf(s);
            return new SequenceStep(s["n"]!.GetValue<int>(), s.Text("command"), tier, tags);
        }).ToList();
        var guard = StepWiring.GuardOrStub;

        IStepParseSession? session = null;
        try
        {
            string? why = StepWiring.Parser is null ? "no_parser" : null;
            try { session = StepWiring.Parser is { } parser ? await parser.OpenAsync(ct).ConfigureAwait(false) : null; }
            catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
            {
                session = null;
                why = ex.GetType().Name;
            }
            if (session is null)
            {
                AppLog.Current.Warn($"checklist: whole plan in order refused reason={SequenceParserUnavailable} why={why ?? "not_opened"} steps={commands.Count}", ErrorSites.ChecklistSequenceRefused);
                return (SequenceRefusal(SequenceParserUnavailable, ChecklistWords.SequenceUnchecked, null, null), none);
            }

            // §21 final (R × S): read with the environment each kind of step runs with. Administrator steps run in the helper
            // with its environment (its folder as TEMP and TMP) and the helper reads the whole plan with that one, so an
            // all-administrator plan is read so here too: the raises match the helper's exactly. A plan with both kinds is
            // read both ways and the worse of the two kept (a raise only the user's environment shows fails closed in the
            // helper as plan_mismatch); a plan of user steps only is read with the user's environment, as before.
            var adminCount = commands.Count(s => s["admin"]?.GetValue<bool>() == true);
            var adminCtx = adminCount > 0 && StepWiring.AdminStepEnvironment is { } adminEnv ? session.Context with { StepEnvironment = adminEnv } : null;
            var read = adminCtx is null || adminCount < commands.Count
                ? await PlanSequence.ReadAsync(guard, session, steps, ct).ConfigureAwait(false)
                : null;
            if (adminCtx is not null)
            {
                var asAdmin = await PlanSequence.ReadAsync(guard, session, steps, ct, adminCtx).ConfigureAwait(false);
                read = read is null ? asAdmin : PlanSequence.Join(asAdmin, read, steps);
            }
            read ??= new SequenceResult(null, none);
            if (read.Blocked is { } found) return (SequenceRefusal(BlockedInSequence, ChecklistWords.BlockedInSequence, found.N, found.What), none);
            if (mustBeShown)
                foreach (var s in commands)
                {
                    var n = s["n"]!.GetValue<int>();
                    if (read.Raised.TryGetValue(n, out var raise)
                        && PlanSequence.Unshown(raise, s["tier"]?.GetValue<string>() ?? "allowed", TagList(s["tags"])) is { } what)
                        return (SequenceRefusal(BlockedInSequence, ChecklistWords.BlockedInSequence, n, what), none);
                }
            return (null, read.Raised);
        }
        finally
        {
            if (session is not null)
            {
                try { await session.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    AppLog.Current.Warn($"checklist: closing the whole-plan parser failed ex={ex.GetType().Name}", ErrorSites.ChecklistSequenceRefused);
                }
            }
        }
    }

    /// <summary>At approval and before the run: the refusal, or null (the raises the ticked steps give are all shown).</summary>
    internal async Task<JsonObject?> CheckSequenceAsync(JsonObject plan, IReadOnlyList<int> ticked, CancellationToken ct) =>
        (await ReadSequenceAsync(plan, ticked, mustBeShown: true, ct).ConfigureAwait(false)).Refusal;

    /// <summary>When proposed: each raise written onto its step (tier and tags raised, ownTier/ownTags its own), before the plan is hashed.</summary>
    internal static void ApplyRaises(IEnumerable<JsonObject> steps, IReadOnlyDictionary<int, SequenceRaise> raised)
    {
        foreach (var s in steps)
        {
            if (!raised.TryGetValue(s["n"]!.GetValue<int>(), out var r)) continue;
            var (tier, tags) = OwnOf(s);
            s["ownTier"] = tier;
            s["ownTags"] = Json.Array(tags);
            s["tier"] = r.Tier;
            s["tags"] = Json.Array(r.Tags);
        }
    }

    /// <summary>{code, message, n, detail}: detail is "step n: what" (the stricter tier, or the new red tags).</summary>
    private static JsonObject SequenceRefusal(string code, string message, int? n, string? what)
    {
        var o = Refusal(code, message);
        if (n is { } step)
        {
            o["n"] = step;
            o["detail"] = $"step {step}: {what}";
        }
        return o;
    }

    /// <summary>At approval: a refused sequence is -32013 with reason blocked_in_sequence (or parser_unavailable), n and detail.</summary>
    private async Task RefuseBadSequenceAsync(JsonObject plan, IReadOnlyList<int> ticked)
    {
        using var limit = new CancellationTokenSource(SequenceCheckLimit);
        JsonObject? bad;
        try { bad = await CheckSequenceAsync(plan, ticked, limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { bad = SequenceRefusal(SequenceParserUnavailable, ChecklistWords.SequenceUnchecked, null, null); }
        if (bad is null) return;
        AppLog.Current.Warn($"checklist: approval refused for the whole plan in order reason={bad.Text("code")} n={bad["n"]?.ToString() ?? "none"} steps={ticked.Count}", ErrorSites.ChecklistSequenceRefused);
        var data = new JsonObject { ["reason"] = bad.Text("code") };
        if (bad["n"] is JsonValue n) data["n"] = n.DeepClone();
        if (bad["detail"] is JsonValue d) data["detail"] = d.DeepClone();
        throw new RpcError(ErrorCodes.InvalidState, bad.Text("message"), data);
    }

    /// <summary>How long the whole-plan check may take (a worker start and up to 20 parses).</summary>
    internal static readonly TimeSpan SequenceCheckLimit = TimeSpan.FromMinutes(2);
}
