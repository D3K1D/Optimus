using System.Text.Json.Nodes;

namespace OptimizationTool.Engine.Commands;

// §21 phase 3 part H (contracts/m9-ai-powers.md §21.11 items 4, 5, 11, 12): the helper's plan session. A checklist with a
// ticked administrator step opens ONE helper session (one UAC prompt): the helper shows every ticked step in its own window,
// runs the guard again on every administrator command, makes the restore point as step 0 when it is ticked, and then runs
// one administrator step each time the host asks for the next, in the plan's order, exactly as shown. User-scope steps run
// in the host between them. Tests use fakes for every seam here; nothing is elevated by a test.

/// <summary>
/// One ticked step of the plan as the helper's window lists it. <see cref="Admin"/> steps are commands the helper re-assesses
/// and runs; the others run in the host and are only listed ("Runs without administrator rights"). <see cref="Command"/> and
/// <see cref="UndoCommand"/> are the exact approved texts (null for a catalog change); <see cref="ContentHash"/> is a catalog
/// change's (covered by the approval hash). <see cref="Tags"/>, <see cref="Tier"/> and <see cref="Programs"/> are the host's
/// guard results, which the helper's own run of the guard must reproduce exactly for an administrator step.
/// </summary>
public sealed record AdminPlanStep(int N, string Kind, bool Admin, string Title, string What, string? Command, string? UndoCommand,
    string? ContentHash, IReadOnlyList<string> Tags, string Tier, string Undo, IReadOnlyList<string> Programs);

/// <summary>
/// What the host sends to open a plan session: the plan and operation, the plan hash and the approval hash (§21.11 item 5),
/// the guard version, the host's approval time (the helper never uses a later one for the downloaded-installer rule), the
/// plan's scratch folder (the helper checks and holds it), the restore-point tick, and every ticked step in order.
/// </summary>
public sealed record AdminPlanRequest(string PlanId, string OperationId, string PlanHash, string ApprovalHash, string GuardVersion,
    DateTimeOffset ApprovedAt, string Folder, bool RestorePoint, IReadOnlyList<AdminPlanStep> Steps)
{
    /// <summary>
    /// Called once the Windows prompt was answered and the helper has the plan (its own window opens next): the run's waiting
    /// line changes from the Windows prompt to the helper's window (Design v107 HelperPlanWords 4). Never throws back.
    /// </summary>
    public Action? WindowShown { get; init; }

    /// <summary>
    /// S-36: the AI that wrote the plan (the plan's <c>why.by</c>), for the helper's window: a command step's undo is the AI's
    /// own claim, "&lt;AI&gt; says it can be undone". Null: "AI". Only a short plain name (<see cref="StepBadgeWords.AiName"/>).
    /// </summary>
    public string? Ai { get; init; }
}

/// <summary>A program the downloaded-installer rule checked: signed (with its signer), unsigned or invalid, and its file name.</summary>
public sealed record AdminSignature(string Status, string? Publisher, string File)
{
    public JsonObject ToJson() => new() { ["status"] = Status, ["publisher"] = Publisher, ["file"] = File };
}

/// <summary>
/// One step's end inside the helper. State: <c>done</c> (exit code known), <c>failed</c> (no exit code, or a code),
/// <c>stopped</c>, <c>timed_out</c>, <c>not_started</c> (nothing ran: a locked program, the journal, the launch),
/// <c>skipped</c> (the plan was stopped while the step waited for the user), or <c>lost</c> (the helper or the pipe went
/// away after the step started: Optimus can't tell how far it got). <see cref="Output"/> is RAW: the host filters it
/// before anyone sees it. Step 0 (the restore point) carries <see cref="RestorePoint"/>.
/// </summary>
public sealed record AdminStepResult(string State, int? ExitCode, string Output, bool Truncated, string? Code, IReadOnlyList<AdminSignature> Signatures)
{
    /// <summary>Step 0 only: created | reused | failed, and when.</summary>
    public (string Result, DateTimeOffset? At)? RestorePoint { get; init; }

    public static AdminStepResult NotStarted(string code) => new("not_started", null, "", false, code, []);
}

/// <summary>
/// The opened session, or why it did not open (<see cref="Code"/>: uac_cancelled, broker_cancelled, plan_mismatch,
/// hash_mismatch, version_mismatch, helper_busy, …; nothing ran). <see cref="Ended"/>: when a helper was launched but the
/// session did not open, completes when that helper process has exited (null: nothing is running).
/// </summary>
public sealed record AdminPlanOpen(IAdminPlanSession? Session, string? Code)
{
    public Task? Ended { get; init; }
}

/// <summary>
/// The pause of the downloaded-installer rule inside the helper (§21.11 item 12): the step's first unsigned or invalid
/// program, and every program checked so far. True = Run it anyway (continue), false = Stop the plan.
/// </summary>
public delegate Task<bool> AdminStepPause(AdminSignature signature, IReadOnlyList<AdminSignature> checkedSoFar);

/// <summary>
/// An open plan session (after UAC and the helper's window). Steps are asked for one at a time and in the plan's order;
/// the helper refuses anything else. Disposing it ends the session (the plan ended); the helper exits after.
/// </summary>
public interface IAdminPlanSession : IAsyncDisposable
{
    /// <summary>
    /// Runs step <paramref name="n"/> in the helper (0 = the restore point). <paramref name="stop"/> is Stop: the helper ends
    /// every process of the step and the session. Never throws for a helper problem: the result says what happened.
    /// </summary>
    Task<AdminStepResult> RunAsync(int n, AdminStepPause pause, CancellationToken stop);

    /// <summary>
    /// As <see cref="RunAsync(int, AdminStepPause, CancellationToken)"/>, and <paramref name="started"/> is called when the
    /// helper reports the step started (§21 review D4: after Run it anyway the helper's own window answers first; started
    /// means it chose Run anyway, a second pause means Cancel). A session that can't tell never calls it.
    /// </summary>
    Task<AdminStepResult> RunAsync(int n, AdminStepPause pause, Action? started, CancellationToken stop) => RunAsync(n, pause, stop);

    /// <summary>Completes when the helper process has exited (never without a process handle: the plan's locks stay held).</summary>
    Task Ended { get; }
}

/// <summary>Opens plan sessions: UAC, the helper's checks and its window. Never throws for a helper problem.</summary>
public interface IAdminPlans
{
    Task<AdminPlanOpen> OpenAsync(AdminPlanRequest request, CancellationToken stop);
}

/// <summary>
/// The guard's answer for one command step, made the same way in the host (the plan) and in the helper (its own check of an
/// administrator step): the worse tier of the command and its undo command wins; tags are both texts' tags (the known ones,
/// in order, distinct) plus the danger tag when the worse tier is danger; the resolved admin is the AI's flag or either
/// text's minimum. <see cref="UndoTier"/> and <see cref="UndoTags"/> are the undo command's own (its undo plan's step).
/// </summary>
public sealed record StepGuardView(StepTier Worst, string Tier, IReadOnlyList<string> Tags, bool NeedsAdmin, string? Never, string? Reason,
    IReadOnlyList<string> Programs, IReadOnlyList<string> UndoPrograms, string? UndoTier, IReadOnlyList<string>? UndoTags)
{
    /// <summary>The tiers from least to most restrictive.</summary>
    public static int Rank(StepTier t) => t switch { StepTier.Allowed => 0, StepTier.Danger => 1, StepTier.BlockedByTarget => 2, _ => 3 };

    public static string Name(StepTier t) => t switch
    {
        StepTier.Allowed => "allowed", StepTier.Danger => "danger", StepTier.BlockedByTarget => "blockedByTarget", _ => "blocked",
    };

    /// <summary><paramref name="undo"/> null: the step has no undo command.</summary>
    public static StepGuardView Combine(StepAssessment command, StepAssessment? undo)
    {
        var u = undo ?? new StepAssessment(StepTier.Allowed, null, null, [], false, null);
        var worst = Rank(u.Tier) > Rank(command.Tier) ? u : command;
        var tags = WithDetached(command).Concat(WithDetached(u)).Where(StepTags.All.Contains).Distinct(StringComparer.Ordinal).ToList();
        if (worst.Tier == StepTier.Danger && !tags.Contains(StepTags.Danger)) tags.Add(StepTags.Danger);
        List<string>? undoTags = null;
        if (undo is not null)
        {
            undoTags = WithDetached(undo).Where(StepTags.All.Contains).Distinct(StringComparer.Ordinal).ToList();
            if (undo.Tier == StepTier.Danger && !undoTags.Contains(StepTags.Danger)) undoTags.Add(StepTags.Danger);
        }
        return new StepGuardView(worst.Tier, Name(worst.Tier), tags, command.NeedsAdmin || u.NeedsAdmin, command.Never ?? u.Never, worst.Reason,
            ProgramList(command), ProgramList(u), undo is null ? null : Name(undo.Tier), undoTags);
    }

    /// <summary>The guard's tags, and the grey detached tag when the step starts work outside its own job (§21 review 2d).</summary>
    private static IEnumerable<string> WithDetached(StepAssessment a) => a.OutsideJob ? a.Tags.Append(StepTags.Detached) : a.Tags;

    /// <summary>The guard's literal programs, in order and distinct (RunsProgram when a guard gives no list).</summary>
    public static List<string> ProgramList(StepAssessment a)
    {
        var list = a.Programs.Count > 0 ? a.Programs : a.RunsProgram is { } one ? [one] : [];
        return list.Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}

/// <summary>
/// The approval hash (§21.11 item 5), shared by the host (stored on the operation, checked before the run) and the helper
/// (which recomputes it from the steps it was sent): the plan hash, the guard's version, the restore-point tick, and per
/// ticked step in order its number, the SHA-256 of its exact command and undo command, and a catalog change's content hash.
/// </summary>
public static class ChecklistHashes
{
    public sealed record Item(int N, string? CommandSha256, string? UndoSha256, string? ContentHash);

    public static string Ticked(string? planHash, string guardVersion, bool restorePoint, IEnumerable<Item> items) => Json.Digest(new JsonObject
    {
        ["planHash"] = planHash, ["guardVersion"] = guardVersion, ["restorePoint"] = restorePoint,
        ["ticked"] = new JsonArray([.. items.OrderBy(i => i.N).Select(i => (JsonNode?)new JsonObject
        {
            ["n"] = i.N, ["command"] = i.CommandSha256, ["undoCommand"] = i.UndoSha256, ["contentHash"] = i.ContentHash,
        })]),
    });

    /// <summary>Lower-case hex SHA-256 of the text's UTF-8 bytes.</summary>
    public static string Sha256(string text) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
}
