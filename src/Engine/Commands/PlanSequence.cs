namespace OptimizationTool.Engine.Commands;

/// <summary>One command step of a plan, in order, with its OWN tier and tags (the guard over it alone).</summary>
public sealed record SequenceStep(int N, string Command, string Tier, IReadOnlyCollection<string> Tags);

/// <summary>A step read in order is Blocked (or blocked by target) where alone it wasn't: the step and its tier's name.</summary>
public sealed record SequenceFinding(int N, string What);

/// <summary>A step read in order does more than alone: the tier and tags it carries (its own, raised to danger and with the
/// new red tags added, in ordinal order after its own).</summary>
public sealed record SequenceRaise(string Tier, IReadOnlyList<string> Tags);

/// <summary>What reading the plan in order found: a step it blocks (the plan is refused), else the raised steps by n.</summary>
public sealed record SequenceResult(SequenceFinding? Blocked, IReadOnlyDictionary<int, SequenceRaise> Raised);

/// <summary>
/// The whole plan in order (m9 §21 P3H item 5; final S items 4 and 7), the one reading the host and the helper both do with
/// their own guard and parser. A link, a cd or a variable set in one step and used in a later one only shows up when the
/// commands are read together. Each step is compared with ITSELF: step k is read after steps 1..k−1 (joined with a line
/// break, parsed as one text) and only its own statements count. Read so, a step that is Blocked (or blocked by target)
/// refuses the plan; a step that becomes danger or gets a red tag it lacks alone is RAISED: it carries that tier and tag
/// (in the plan hash, in its badges, and in what the helper is sent and re-derives). An unrelated danger step never hides it.
/// </summary>
public static class PlanSequence
{
    /// <summary>A parse that fails reads as unavailable (the guard fails closed on it: Blocked); <paramref name="ct"/> ending throws.
    /// <paramref name="context"/> (§21 final, R × S): the context to read with when not the session's own: the host reads
    /// administrator steps with the environment the helper runs them with (the helper's own session already has it).</summary>
    public static async Task<SequenceResult> ReadAsync(IStepGuard guard, IStepParseSession session, IReadOnlyList<SequenceStep> steps, CancellationToken ct,
        ClassifyContext? context = null)
    {
        var ctx = context ?? session.Context;
        var raised = new Dictionary<int, SequenceRaise>();
        if (steps.Count < 2) return new SequenceResult(null, raised);
        var text = steps[0].Command;
        var before = await ParseAsync(session, text, ct).ConfigureAwait(false);
        for (var k = 1; k < steps.Count; k++)
        {
            // Where step k starts: after the earlier steps' statements (a parse without them: from the start, never less).
            var fromStatement = before.Ast?.Statements.Count ?? 0;
            var fromOffset = text.Length + 1;
            text = text + "\n" + steps[k].Command;
            var parse = await ParseAsync(session, text, ct).ConfigureAwait(false);
            StepAssessment a;
            try { a = guard.AssessInSequence(text, parse, fromStatement, fromOffset, ctx); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { a = new StepAssessment(StepTier.Blocked, StepReasons.Internal, null, [], false, null); }
            var step = steps[k];
            var own = TierOf(step.Tier);
            if ((a.Tier is StepTier.Blocked or StepTier.BlockedByTarget) && StepGuardView.Rank(a.Tier) > StepGuardView.Rank(own))
                return new SequenceResult(new SequenceFinding(step.N, StepGuardView.Name(a.Tier)), raised);
            if (Raise(a, step) is { } r) raised[step.N] = r;
            before = parse;
        }
        return new SequenceResult(null, raised);
    }

    /// <summary>The step's raised tier and tags when <paramref name="inOrder"/> (not blocked) does more than it alone, else null.
    /// The added tags are the red ones, and S-31's "deletes": an overwrite of what an earlier step put at that path.</summary>
    public static SequenceRaise? Raise(StepAssessment inOrder, SequenceStep step)
    {
        var own = TierOf(step.Tier);
        var tier = inOrder.Tier == StepTier.Danger && StepGuardView.Rank(own) < StepGuardView.Rank(StepTier.Danger) ? StepTier.Danger : own;
        var added = StepGuardView.Combine(inOrder, null).Tags
            .Where(t => (StepTags.Red.Contains(t) || t == StepTags.Deletes) && !step.Tags.Contains(t)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (tier == own && added.Count == 0) return null;
        return new SequenceRaise(StepGuardView.Name(tier), [.. step.Tags, .. added]);
    }

    /// <summary>Two reads of the same steps joined: the first refusal, else for each step the worse tier and every added red tag.</summary>
    public static SequenceResult Join(SequenceResult a, SequenceResult b, IReadOnlyList<SequenceStep> steps)
    {
        if (a.Blocked is not null || b.Blocked is not null) return new SequenceResult(a.Blocked ?? b.Blocked, new Dictionary<int, SequenceRaise>());
        var raised = new Dictionary<int, SequenceRaise>();
        foreach (var step in steps)
        {
            a.Raised.TryGetValue(step.N, out var x);
            b.Raised.TryGetValue(step.N, out var y);
            if (x is null || y is null) { if ((x ?? y) is { } one) raised[step.N] = one; continue; }
            var tier = StepGuardView.Rank(TierOf(x.Tier)) >= StepGuardView.Rank(TierOf(y.Tier)) ? x.Tier : y.Tier;
            var added = x.Tags.Concat(y.Tags).Where(t => !step.Tags.Contains(t)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
            raised[step.N] = new SequenceRaise(tier, [.. step.Tags, .. added]);
        }
        return new SequenceResult(null, raised);
    }

    /// <summary>A stored tier name; anything else reads as allowed (the strictest comparison).</summary>
    public static StepTier TierOf(string? name) => name switch
    {
        "danger" => StepTier.Danger, "blockedByTarget" => StepTier.BlockedByTarget, "blocked" => StepTier.Blocked, _ => StepTier.Allowed,
    };

    /// <summary>What <paramref name="raise"/> adds beyond what a step shows (its tier and tags), for a refusal's detail; null when shown.</summary>
    public static string? Unshown(SequenceRaise raise, string shownTier, IReadOnlyCollection<string> shownTags)
    {
        if (StepGuardView.Rank(TierOf(raise.Tier)) > StepGuardView.Rank(TierOf(shownTier))) return raise.Tier;
        var missing = raise.Tags.Where(t => !shownTags.Contains(t)).Order(StringComparer.Ordinal).ToList();
        return missing.Count > 0 ? string.Join(",", missing) : null;
    }

    private static async Task<PsParse> ParseAsync(IStepParseSession session, string text, CancellationToken ct)
    {
        try { return await session.ParseAsync(text, ct).WaitAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException) { return PsParse.Unavailable; }
    }
}
