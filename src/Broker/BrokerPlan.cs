using System.Globalization;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using OptimizationTool.Engine.Commands;
using OptimizationTool.Windows.Actions.Broker;
using OptimizationTool.Windows.Actions.RestorePoint;

namespace OptimizationTool.Broker;

/// <summary>One step on the helper's administrator every-step window: every word from the helper's own check or the design.</summary>
/// <param name="Badges">The badge line in order: the marker ("Administrator" / "Runs without administrator rights"), then the
/// red words (red), then the other words; each with whether it is red.</param>
public sealed record BrokerPlanViewStep(int N, string Title, string What, bool Admin, IReadOnlyList<(string Text, bool Red)> Badges, bool Danger, string? Command);

/// <summary>How a line of the every-step window is drawn.</summary>
public enum BrokerPlanLineKind { Heading, Explanation, Notice, StepName, What, Badges, Red, Command }

/// <summary>One line of the every-step window, in order (the badge line's pieces are in <see cref="BrokerPlanViewStep.Badges"/>).</summary>
public sealed record BrokerPlanLine(BrokerPlanLineKind Kind, string Text, int Step = 0);

/// <summary>
/// The helper's own window for a plan with administrator steps (§21.11 item 11; design README "Windows dialogs",
/// "Administrator steps, every step listed", final words): the heading and the line under it, the restore-point line first
/// when it is ticked (§21.11 item 4), then every ticked step of the plan in order, numbered as in the app: title, what line,
/// the badge line (the marker first, then the red words, then the others), the danger red line, the exact command. Cancel /
/// Run; no tick, no delay. Administrator steps show the helper's OWN guard tags (which matched the host's exactly).
/// </summary>
public sealed record BrokerPlanView(bool RestorePoint, IReadOnlyList<BrokerPlanViewStep> Steps)
{
    public const string TitleBar = "Optimus · Administrator steps";
    public const string Heading = "Run these as administrator?";
    public const string HeadingOne = "Run this as administrator?";
    public const string Explanation = BrokerConfirmView.Explanation;
    /// <summary>The line under the heading when some listed steps run without administrator rights (Design v107 HelperPlanWords 6).</summary>
    public const string ExplanationMixed = "You approved this plan in Optimus. Windows asked for permission because some steps need administrator rights.";
    public const string RestorePointLine = "A restore point is made first.";
    public const string AdminMarker = "Administrator";
    public const string UserMarker = "Runs without administrator rights";
    public const string DangerLine = "Optimus can’t tell in advance what this will delete. It depends on what is on your PC when it runs.";
    public const string CancelText = BrokerConfirmView.CancelText;
    public const string RunText = "Run";

    /// <summary>A step's badge line: the marker, the red words (StepBadgeWords.RedWords, the shell's own helper), then the undo word and the grey tag words.</summary>
    /// <remarks>S-36: a command step's undo is the AI's claim, "&lt;AI&gt; says it can be undone"; a ready-made change keeps "Can undo".</remarks>
    public static IReadOnlyList<(string Text, bool Red)> BadgesOf(bool admin, IReadOnlyList<string> tags, string undo, string kind = "command", string? ai = null)
    {
        var list = new List<(string, bool)> { (admin ? AdminMarker : UserMarker, false) };
        list.AddRange(StepBadgeWords.RedWords(tags).Select(w => (w, true)));
        if (!tags.Contains(StepTags.Irreversible) && StepBadgeWords.UndoWord(undo, kind, ai) is { } u) list.Add((u, false));
        foreach (var t in tags.Where(t => !StepTags.Red.Contains(t)))
            if (StepBadgeWords.GreyWord(t) is { } g) list.Add((g, false));
        return list;
    }

    /// <summary>From the request: every ticked step, an administrator step with the helper's own tags.</summary>
    public static BrokerPlanView Build(BrokerPlanRequest request, IReadOnlyDictionary<int, IReadOnlyList<string>> ownTags) =>
        new(request.RestorePoint, [.. request.Steps.Select(s =>
        {
            var tags = s.Admin && ownTags.TryGetValue(s.N, out var own) ? own : s.Tags;
            return new BrokerPlanViewStep(s.N, s.Title, s.What, s.Admin, BadgesOf(s.Admin, tags, s.Undo, s.Kind, request.Ai), tags.Contains(StepTags.Danger), s.Command);
        })]);

    /// <summary>The window's lines in order (tests check the wording and the order here without showing a window).</summary>
    public IReadOnlyList<BrokerPlanLine> Lines()
    {
        var lines = new List<BrokerPlanLine>
        {
            new(BrokerPlanLineKind.Heading, Steps.Count == 1 ? HeadingOne : Heading),
            new(BrokerPlanLineKind.Explanation, Steps.All(s => s.Admin) ? Explanation : ExplanationMixed),
        };
        if (RestorePoint) lines.Add(new(BrokerPlanLineKind.Notice, RestorePointLine));
        foreach (var s in Steps)
        {
            lines.Add(new(BrokerPlanLineKind.StepName, s.N.ToString(CultureInfo.InvariantCulture) + ". " + s.Title, s.N));
            if (s.What.Length > 0) lines.Add(new(BrokerPlanLineKind.What, s.What, s.N));
            lines.Add(new(BrokerPlanLineKind.Badges, string.Join(" · ", s.Badges.Select(b => b.Text)), s.N));
            if (s.Danger) lines.Add(new(BrokerPlanLineKind.Red, DangerLine, s.N));
            if (s.Command is { } c) lines.Add(new(BrokerPlanLineKind.Command, c, s.N));
        }
        return lines;
    }
}

/// <summary>The helper's every-step window: true = Run, false = Cancel. Fakes in tests; the real one is never shown by tests.</summary>
public interface IBrokerPlanConfirm
{
    Task<bool> AskAsync(BrokerPlanView view, CancellationToken ct);
}

/// <summary>
/// §21 review D4 (Design v109, "Confirm risky steps"): the helper's own "Run this program anyway?" window for an unsigned
/// or invalid program on an administrator step. Every word from the design; the file name only from the helper's own check.
/// </summary>
public sealed record BrokerRunAnywayView(int N, string Title, string File, bool Invalid)
{
    public const string TitleBar = BrokerPlanView.TitleBar;
    public const string Heading = "Run this program anyway?";
    public const string UnsignedLine = "It isn’t signed, so Windows can’t confirm who made it.";
    public const string InvalidLine = "Its signature isn’t valid, so it may have been changed after it was signed.";
    public const string AdminLine = "It runs as administrator.";
    public const string ProgramLabel = "Program:";
    public const string TrustLine = "Only run it if you trust where it came from.";
    public const string CancelText = BrokerConfirmView.CancelText;
    public const string RunText = "Run anyway";

    /// <summary>The window's lines in order: heading, the signature line, the administrator line, "Step N", the step's title,
    /// "Program:", the file name (monospace box), the trust line.</summary>
    public IReadOnlyList<BrokerPlanLine> Lines() =>
    [
        new(BrokerPlanLineKind.Heading, Heading),
        new(BrokerPlanLineKind.Explanation, Invalid ? InvalidLine : UnsignedLine),
        new(BrokerPlanLineKind.Explanation, AdminLine),
        new(BrokerPlanLineKind.What, "Step " + N.ToString(CultureInfo.InvariantCulture), N),
        new(BrokerPlanLineKind.StepName, Title, N),
        new(BrokerPlanLineKind.What, ProgramLabel, N),
        new(BrokerPlanLineKind.Command, File, N),
        new(BrokerPlanLineKind.Notice, TrustLine),
    ];
}

/// <summary>The helper's "Run this program anyway?" window: true = Run anyway, false = Cancel. Fakes in tests; never shown by tests.</summary>
public interface IBrokerRunAnywayConfirm
{
    Task<bool> AskAsync(BrokerRunAnywayView view, CancellationToken ct);
}

/// <summary>
/// The helper's record of plan sessions in its protected journal: <c>rcpt-*.plan.json</c> after Run, one record before each
/// step starts and one after it ends, and <c>rcpt-*.plan-end.json</c>. An operation's session runs at most once.
/// </summary>
public interface IBrokerPlanJournal
{
    bool SeenPlan(string operationId);
    string BeginPlan(BrokerPlanRequest request, DateTimeOffset at);
    /// <summary>Written before step <paramref name="n"/> starts (0 = the restore point); a failure starts nothing.</summary>
    void PlanStep(string receiptId, int n, string? commandSha256, DateTimeOffset at);
    void PlanStepEnd(string receiptId, int n, string state, int? exitCode, DateTimeOffset at);
    void EndPlan(string receiptId, string state, DateTimeOffset at);
}

/// <summary>
/// The helper's plan wiring: the guard and a parser of its own (the same code and manifest as the host), the approved-step
/// runner (System32 PowerShell 5.1, a job, the step waits for the job to empty), the downloaded-installer rule's seams, the
/// restore-point system, its window and journal, and the administrator steps' own folder (§21 review C3: new, in a trusted
/// chain only administrators can write to, held until the session ends; null refuses the plan). Limits are runaway protection; the helper's process budget is extended to fit each phase.
/// </summary>
public sealed record BrokerPlanOptions(IStepGuard Guard, IStepParser Parser, ICommandStepRunner Runner, IProgramSignatures? Signatures, IDownloadZones? Zones,
    IRestorePointSystem RestorePoints, IBrokerPlanConfirm Confirm, IBrokerPlanJournal Journal, Func<string, IHeldWorkFolder?> HoldFolder)
{
    /// <summary>
    /// §21 review D4: the helper's own native confirmation of "Run it anyway" for an unsigned or invalid program on an
    /// administrator step. Null: never confirmed (the step stays paused until Stop or the pause limit).
    /// </summary>
    public IBrokerRunAnywayConfirm? RunAnyway { get; init; }

    /// <summary>A step's time limit (as the host's).</summary>
    public TimeSpan StepTimeout { get; init; } = TimeSpan.FromMinutes(10);
    /// <summary>How long a paused step waits for Run it anyway or Stop (as the host's pause limit, plus a minute).</summary>
    public TimeSpan PauseLimit { get; init; } = TimeSpan.FromMinutes(31);
    /// <summary>How long the helper waits for the host's next frame (a user step and its pause may run meanwhile).</summary>
    public TimeSpan IdleLimit { get; init; } = TimeSpan.FromMinutes(45);
    /// <summary>The restore point's watchdog: one that doesn't return in time ends the session (the helper exits).</summary>
    public TimeSpan RestorePointTimeout { get; init; } = TimeSpan.FromMinutes(10);
    /// <summary>The parse of every administrator command (a worker start and the parses).</summary>
    public TimeSpan ParseTimeout { get; init; } = TimeSpan.FromMinutes(2);
    public int MaxOutputBytes { get; init; } = BrokerPlanFrames.MaxStepOutputChars;
    /// <summary>Held while the parser's worker runs (its trusted work folder); null: nothing to hold.</summary>
    public Func<IDisposable>? HoldWorkRoot { get; init; }
}

/// <summary>
/// One plan session in the helper (§21.11 items 4, 5, 12). Order: the request strictly parsed; the launch nonce consumed
/// (a replay runs nothing) and the operation never seen before; the guard's version, then the approval hash recomputed from
/// the steps sent; the guard run again with its own parser on every administrator command and undo command, which must give
/// exactly the tier, tags and programs the host sent (and never a blocked tier), then the whole plan read in order with the
/// same guard (no step may do more after the ones before it: blocked_in_sequence); the scratch folder checked and held; the
/// helper's own window listing every ticked step; a journal record; then <c>plan_ready</c>. From then on it runs ONE
/// administrator step each time the host asks for the next, strictly in the plan's order (the restore point first when
/// ticked), exactly as shown, and nothing else: a failed step or restore point ends what it will run. Each step: a journal
/// record, the downloaded-installer rule on its programs (an unsigned or invalid one pauses the step until the host says
/// continue or stop), <c>plan_step_started</c>, the run, the raw output in pieces, <c>plan_step_end</c>. Stop, the time
/// budget and the host going away end every process of the step and the session.
/// </summary>
internal sealed class BrokerPlanSession(BrokerSessionOptions o, BrokerPlanOptions p, TimeProvider time)
{
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly Channel<JsonNode?> _in = Channel.CreateUnbounded<JsonNode?>();
    private int _seq;
    private volatile bool _lost;
    private volatile bool _badFrame;
    private bool _wrote;
    private string Nonce => o.Nonce;
    private readonly DateTimeOffset _started = time.GetUtcNow();

    /// <summary>A host frame or the end of the host's input, as the session's single reader saw it.</summary>
    private sealed record HostFrame(string Kind, int N);

    public async Task<BrokerResult> RunAsync(Stream pipe, JsonNode frame, CancellationToken ct)
    {
        var req = BrokerPlanRequest.Parse(frame);
        if (req is null) return await Refuse(pipe, "bad_request").ConfigureAwait(false);
        if (!BrokerProtocol.IsValidNonce(req.Nonce) || !BrokerProtocol.NonceEquals(req.Nonce, Nonce)) return await Refuse(pipe, "bad_nonce").ConfigureAwait(false);
        switch (o.Ledger.TryConsume(Nonce))
        {
            case NonceConsume.Consumed: break;
            case NonceConsume.Replayed: return await Refuse(pipe, "replayed").ConfigureAwait(false);
            case NonceConsume.Busy: return await Refuse(pipe, "journal_busy").ConfigureAwait(false);
            default: return await Refuse(pipe, "journal_failed").ConfigureAwait(false);
        }
        bool seen;
        try { seen = p.Journal.SeenPlan(req.OperationId); }
        catch (Exception) { return await Refuse(pipe, "journal_failed").ConfigureAwait(false); }
        if (seen) return await Refuse(pipe, "replayed").ConfigureAwait(false);

        // The same guard, the same version, the same approved bytes.
        if (p.Guard.Version != req.GuardVersion) return await Refuse(pipe, "version_mismatch").ConfigureAwait(false);
        if (req.ComputeApprovalHash() != req.ApprovalHash) return await Refuse(pipe, "hash_mismatch").ConfigureAwait(false);

        // The parser's work folders: the trusted chain is held first; one that can't be held parses nothing.
        IDisposable? workRoot = null;
        if (p.HoldWorkRoot is { } hold)
        {
            try { workRoot = hold(); }
            catch (Exception) { workRoot = null; }
            if (workRoot is null) return await Refuse(pipe, "parser_unavailable").ConfigureAwait(false);
        }
        using var heldWorkRoot = workRoot;
        var (checkCode, own) = await CheckAdminStepsAsync(req, ct).ConfigureAwait(false);
        if (checkCode is not null) return await Refuse(pipe, checkCode).ConfigureAwait(false);

        // §21 review C3: the administrator steps run in a new folder of the helper's own trusted chain (only administrators
        // can write to it), named after the host's scratch folder; never in the host's folder in the user's temp folder.
        IHeldWorkFolder? folder;
        try { folder = p.HoldFolder(req.Folder); }
        catch (Exception) { folder = null; }
        if (folder is null) return await Refuse(pipe, "folder_untrusted").ConfigureAwait(false);
        using var heldFolder = folder;

        // From here the host may only stop us (or go away): one reader for the whole session.
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reader = Task.Run(() => ReadLoopAsync(pipe, reading.Token), CancellationToken.None);
        try
        {
            return await SessionAsync(pipe, req, own, heldFolder.Path, ct).ConfigureAwait(false);
        }
        finally
        {
            await reading.CancelAsync().ConfigureAwait(false);
            try { await reader.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }


    /// <summary>The helper's own guard run on every administrator step: (refusal code, or null; each step's own tags and programs).</summary>
    private async Task<(string? Code, Dictionary<int, StepGuardView> Own)> CheckAdminStepsAsync(BrokerPlanRequest req, CancellationToken ct)
    {
        var own = new Dictionary<int, StepGuardView>();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(p.ParseTimeout);
        IStepParseSession? session = null;
        try
        {
            try { session = await p.Parser.OpenAsync(limit.Token).WaitAsync(limit.Token).ConfigureAwait(false); }
            catch (Exception) { session = null; }
            if (session is null) return ("parser_unavailable", own);
            foreach (var step in req.Steps.Where(s => s.Admin))
            {
                StepAssessment a, u;
                try
                {
                    a = p.Guard.Assess(step.Command!, await session.ParseAsync(step.Command!, limit.Token).WaitAsync(limit.Token).ConfigureAwait(false), session.Context);
                    u = step.UndoCommand is { } undo
                        ? p.Guard.Assess(undo, await session.ParseAsync(undo, limit.Token).WaitAsync(limit.Token).ConfigureAwait(false), session.Context)
                        : new StepAssessment(StepTier.Allowed, null, null, [], false, null);
                }
                catch (Exception) { return ("parser_unavailable", own); }
                var view = StepGuardView.Combine(a, step.UndoCommand is null ? null : u);
                if (view.Worst is StepTier.Blocked or StepTier.BlockedByTarget) return ("guard_" + (view.Reason is { } r && BrokerWire.IsCode(r) ? r : "blocked"), own);
                if (!view.Programs.SequenceEqual(step.Programs, StringComparer.OrdinalIgnoreCase)) return ("plan_mismatch", own);
                own[step.N] = view;
            }
            // Final S items 4 and 7: the whole plan it shows, read in order with its own guard and parser (PlanSequence, the
            // host's own code). A step blocked so refuses (blocked_in_sequence). A step that does more after the steps before it
            // (a link made in one step, a delete through it in the next) is raised: the helper derives the raised tier and red
            // tags itself and the host must have sent exactly them (plan_mismatch otherwise); its window shows them. The
            // administrator steps start from the helper's own check; the user steps (context, run by the host) from what was sent.
            var sequence = req.Steps.Where(s => s.Kind == "command" && s.Command is not null).OrderBy(s => s.N)
                .Select(s => s.Admin ? new SequenceStep(s.N, s.Command!, own[s.N].Tier, own[s.N].Tags) : new SequenceStep(s.N, s.Command!, s.Tier, s.Tags))
                .ToList();
            SequenceResult read;
            try { read = await PlanSequence.ReadAsync(p.Guard, session, sequence, limit.Token).WaitAsync(limit.Token).ConfigureAwait(false); }
            catch (Exception) { return ("parser_unavailable", own); }
            if (read.Blocked is not null) return ("blocked_in_sequence", own);
            foreach (var step in req.Steps.Where(s => s.Admin))
            {
                var view = own[step.N];
                if (read.Raised.TryGetValue(step.N, out var raise)) view = view with { Tier = raise.Tier, Tags = raise.Tags };
                if (view.Tier != step.Tier || !view.Tags.ToHashSet(StringComparer.Ordinal).SetEquals(step.Tags)) return ("plan_mismatch", own);
                own[step.N] = view;
            }
            return (null, own);
        }
        finally
        {
            if (session is not null)
                try { await session.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        }
    }

    private async Task<BrokerResult> SessionAsync(Stream pipe, BrokerPlanRequest req, Dictionary<int, StepGuardView> own, string folder, CancellationToken ct)
    {
        // The helper's own window, while watching for a stop or the host going away.
        bool run;
        using (var window = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var watch = Task.Run(async () =>
            {
                var f = await NextAsync(Timeout.InfiniteTimeSpan, window.Token).ConfigureAwait(false);
                if (f is not null) await window.CancelAsync().ConfigureAwait(false);
                return f;
            }, CancellationToken.None);
            try { run = await p.Confirm.AskAsync(BrokerPlanView.Build(req, own.ToDictionary(kv => kv.Key, kv => kv.Value.Tags)), window.Token).ConfigureAwait(false); }
            catch (Exception) { run = false; }
            if (!window.IsCancellationRequested) await window.CancelAsync().ConfigureAwait(false);
            HostFrame? during = null;
            try { during = await watch.ConfigureAwait(false); } catch (OperationCanceledException) { }
            if (during is not null)
                return during.Kind switch
                {
                    "lost" => Result("pipe_lost"),
                    "stop" => await End(pipe, "stopped", "stopped").ConfigureAwait(false),
                    _ => await End(pipe, "bad_frame", "bad_frame").ConfigureAwait(false),
                };
        }
        if (ct.IsCancellationRequested) return await End(pipe, "timeout", "timeout").ConfigureAwait(false);
        if (!run) return await End(pipe, "declined", "broker_cancelled").ConfigureAwait(false);

        string receiptId;
        try { receiptId = p.Journal.BeginPlan(req, time.GetUtcNow()); }
        catch (Exception) { return await End(pipe, "refused", "journal_failed").ConfigureAwait(false); }
        var state = "complete";
        string? code = null;
        try
        {
            o.ExtendBudget?.Invoke(p.IdleLimit + TimeSpan.FromMinutes(2));
            await Send(pipe, seq => BrokerPlanFrames.Ready(Nonce, seq)).ConfigureAwait(false);
            // The administrator steps the helper will run, in order: the restore point first when ticked.
            var order = (req.RestorePoint ? new[] { 0 } : []).Concat(req.Steps.Where(s => s.Admin).Select(s => s.N)).ToList();
            var next = 0;
            var halted = false;
            while (true)
            {
                // §21 review C5: a lost pipe is journalled as lost, never as complete.
                if (_lost)
                {
                    (state, code) = ("lost", "pipe_lost");
                    break;
                }
                var f = await NextAsync(p.IdleLimit, ct).ConfigureAwait(false);
                if (f is null)
                {
                    (state, code) = ct.IsCancellationRequested ? ("timeout", "timeout") : ("timeout", "idle_timeout");
                    break;
                }
                if (f.Kind == "lost")
                {
                    (state, code) = ("lost", "pipe_lost");
                    break;
                }
                if (f.Kind == "done") break;
                if (f.Kind == "stop") { (state, code) = ("stopped", "stopped"); break; }
                // Only the next administrator step in the plan's order, and only while nothing before it failed.
                if (f.Kind != "next" || halted || next >= order.Count || f.N != order[next])
                {
                    (state, code) = ("bad_frame", "bad_frame");
                    break;
                }
                next++;
                var outcome = f.N == 0
                    ? await RestorePointAsync(pipe, receiptId, ct).ConfigureAwait(false)
                    : await StepAsync(pipe, req, req.Steps.First(s => s.N == f.N), own[f.N], receiptId, folder, ct).ConfigureAwait(false);
                if (outcome.End is { } end)
                {
                    (state, code) = end;
                    break;
                }
                if (!outcome.Done) halted = true;
                o.ExtendBudget?.Invoke(p.IdleLimit + TimeSpan.FromMinutes(2));
            }
        }
        finally
        {
            try { p.Journal.EndPlan(receiptId, state, time.GetUtcNow()); }
            catch (Exception) { /* the step records stand */ }
        }
        if (state == "lost") return Result("pipe_lost"); // nobody to tell
        if (state == "timeout" && code == "write_timeout")
        {
            await End(pipe, "timeout", code).ConfigureAwait(false);
            return new BrokerResult("write_timeout", null, _wrote); // a stuck restore point: the helper exits now (Program)
        }
        return await End(pipe, state, code).ConfigureAwait(false);
    }

    /// <summary>A step's end for the loop: Done (exit 0 / restore point made) or an end of the whole session.</summary>
    private sealed record StepOutcome(bool Done, (string State, string? Code)? End = null);

    /// <summary>Step 0: the restore point, made by the helper itself (System Protection read first), under its watchdog.</summary>
    private async Task<StepOutcome> RestorePointAsync(Stream pipe, string receiptId, CancellationToken ct)
    {
        o.ExtendBudget?.Invoke(p.RestorePointTimeout + TimeSpan.FromMinutes(2));
        try { p.Journal.PlanStep(receiptId, 0, null, time.GetUtcNow()); }
        catch (Exception)
        {
            await Send(pipe, seq => BrokerPlanFrames.StepEnd(Nonce, seq, 0, "not_started", null, "journal_failed", false, [], ("failed", null))).ConfigureAwait(false);
            return new StepOutcome(false);
        }
        await Send(pipe, seq => BrokerPlanFrames.StepStarted(Nonce, seq, 0)).ConfigureAwait(false);
        if (_lost) return new StepOutcome(false, ("lost", "pipe_lost"));
        _wrote = true;
        RestorePointResult result;
        var work = Task.Run(() =>
        {
            var off = p.RestorePoints.Unavailable();
            return off is null ? p.RestorePoints.Create(RestorePointPlan.Description) : new RestorePointResult("failed", null, off);
        }, CancellationToken.None);
        try { result = await work.WaitAsync(p.RestorePointTimeout, time, ct).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            try { p.Journal.PlanStepEnd(receiptId, 0, "failed", null, time.GetUtcNow()); } catch (Exception) { }
            await Send(pipe, seq => BrokerPlanFrames.StepEnd(Nonce, seq, 0, "failed", null, "write_timeout", false, [], ("failed", null))).ConfigureAwait(false);
            return new StepOutcome(false, ("timeout", "write_timeout"));
        }
        catch (OperationCanceledException) { return new StepOutcome(false, ("timeout", "timeout")); }
        catch (Exception) { result = new RestorePointResult("failed", null, "restore_point_failed"); }
        var made = result.Result is "created" or "reused";
        try { p.Journal.PlanStepEnd(receiptId, 0, made ? "done" : "failed", null, time.GetUtcNow()); } catch (Exception) { }
        var rp = (made ? result.Result : "failed", made ? result.At : null);
        var code = made ? null : result.Code is { } c && BrokerWire.IsCode(c) ? c : "restore_point_failed";
        await Send(pipe, seq => BrokerPlanFrames.StepEnd(Nonce, seq, 0, made ? "done" : "failed", null, code, false, [], rp)).ConfigureAwait(false);
        return new StepOutcome(made);
    }

    /// <summary>One administrator command step, exactly as shown: journal, the downloaded-installer rule, started, run, output, end.</summary>
    private async Task<StepOutcome> StepAsync(Stream pipe, BrokerPlanRequest req, BrokerPlanStep step, StepGuardView own, string receiptId, string folder,
        CancellationToken ct)
    {
        var n = step.N;
        o.ExtendBudget?.Invoke(p.StepTimeout + p.PauseLimit + TimeSpan.FromMinutes(3));
        try { p.Journal.PlanStep(receiptId, n, ChecklistHashes.Sha256(step.Command!), time.GetUtcNow()); }
        catch (Exception)
        {
            await Send(pipe, seq => BrokerPlanFrames.StepEnd(Nonce, seq, n, "not_started", null, "journal_failed", false, [], null)).ConfigureAwait(false);
            return new StepOutcome(false);
        }
        var held = new List<IHeldProgram>();
        var checks = new List<AdminSignature>();
        try
        {
            // The downloaded-installer rule, the helper's own: the programs of its own guard run; a program created or changed
            // after the earlier of the host's approval time and this helper's start, or marked as from the web, is checked.
            var since = req.ApprovedAt < _started ? req.ApprovedAt : _started;
            // §21 review B4 × C3, §21 final R items 3, 5, 6: the host's resolver, with this step's own folder (the helper's
            // admins-only one) and the environment this step runs with (its PATH): every program must be there when the step
            // starts, and one that can't be placed never runs unchecked.
            var runEnv = p.Runner.EnvironmentFor(folder);
            var lookup = StepProgramPath.Open(own.Programs, folder,
                runEnv is null ? Environment.GetEnvironmentVariable : name => runEnv.TryGetValue(name, out var v) ? v : null, p.Signatures);
            if (lookup.Code is { } refused)
                return await StepEnd(pipe, receiptId, n, "not_started", null, refused, "", false, checks).ConfigureAwait(false);
            foreach (var found in lookup.Programs)
            {
                if (found.Held is { } h) held.Add(h);
                var isNew = found.Held is null || found.Held.LastChanged > since || DownloadZone.FromWeb(Zone(found.Held.Path));
                if (!isNew) continue;
                var sig = found.Held is null ? new ProgramSignatureResult(ProgramSignatureResult.Invalid, null) : Verify(found.Held);
                checks.Add(new AdminSignature(sig.Status, sig.Publisher, Path.GetFileName(found.Path)));
            }
            // The pause limit counts from the step's first pause, however often the helper's own window is cancelled.
            var pauseEnds = time.GetUtcNow() + p.PauseLimit;
            foreach (var check in checks.Where(c => c.Status != ProgramSignatureResult.Signed).ToList())
            {
                HostFrame? answer;
                var confirmed = false;
                while (true)
                {
                    await Send(pipe, seq => BrokerPlanFrames.StepPaused(Nonce, seq, n, check, checks)).ConfigureAwait(false);
                    var left = pauseEnds - time.GetUtcNow();
                    answer = left > TimeSpan.Zero ? await NextAsync(left, ct).ConfigureAwait(false) : null;
                    if (answer is not { Kind: "continue" } || answer.N != n) break;
                    // §21 review D4: "Run it anyway" on the page only asks; the program runs only on Run anyway in the helper's
                    // own window. Cancel there leaves the step paused (the same paused frame again). Final S item 1: any other
                    // host frame while the window is open (a second continue included) is Cancel too, never an answer; only a
                    // stop or the host going away end the step (handled below).
                    var (yes, during) = await ConfirmRunAnywayAsync(step, check, pauseEnds, ct).ConfigureAwait(false);
                    if (yes)
                    {
                        confirmed = true;
                        break;
                    }
                    if (during is { Kind: "stop" or "lost" })
                    {
                        answer = during;
                        break;
                    }
                    if (ct.IsCancellationRequested || time.GetUtcNow() >= pauseEnds)
                    {
                        answer = null;
                        break;
                    }
                }
                if (confirmed) continue;
                if (answer is { Kind: "lost" }) return new StepOutcome(false, ("lost", "pipe_lost"));
                if (answer is null && ct.IsCancellationRequested) return new StepOutcome(false, ("timeout", "timeout"));
                // Stop, the pause limit, or anything else: the step never starts and the session ends.
                var why = answer is null ? "pause_timeout" : answer.Kind == "stop" ? "stopped" : "bad_frame";
                await StepEnd(pipe, receiptId, n, "skipped", null, why, "", false, checks).ConfigureAwait(false);
                return new StepOutcome(false, why == "bad_frame" ? ("bad_frame", "bad_frame") : why == "stopped" ? ("stopped", "stopped") : ("timeout", why));
            }

            await Send(pipe, seq => BrokerPlanFrames.StepStarted(Nonce, seq, n)).ConfigureAwait(false);
            if (_lost) return new StepOutcome(false, ("lost", "pipe_lost"));
            _wrote = true;
            using var stepStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var stopAsked = false;
            var watch = Task.Run(async () =>
            {
                // While the step runs only a stop (or the host going away) is expected: either ends every process of the step.
                var f = await NextAsync(Timeout.InfiniteTimeSpan, stepStop.Token).ConfigureAwait(false);
                if (f is null) return;
                if (f.Kind == "stop") stopAsked = true;
                else if (f.Kind != "lost") _badFrame = true;
                await stepStop.CancelAsync().ConfigureAwait(false);
            }, CancellationToken.None);
            CommandRunResult result;
            try
            {
                result = await p.Runner.RunAsync(new CommandStepRun(req.OperationId, n, step.Command!, p.StepTimeout, p.MaxOutputBytes) { Folder = folder },
                    stepStop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { result = new CommandRunResult(CommandRunState.Stopped, null, "", false, null); }
            catch (Exception) { result = new CommandRunResult(CommandRunState.Failed, null, "", false, "internal"); }
            if (!stepStop.IsCancellationRequested) await stepStop.CancelAsync().ConfigureAwait(false);
            try { await watch.ConfigureAwait(false); } catch (OperationCanceledException) { }

            var (state, code) = result.State switch
            {
                CommandRunState.Done => ("done", (string?)null),
                CommandRunState.TimedOut => ("timed_out", null),
                CommandRunState.NotStarted => ("not_started", result.Code is { } c && BrokerWire.IsCode(c) ? c : "not_started"),
                CommandRunState.Stopped => (stopAsked ? "stopped" : "failed", stopAsked ? null : _lost ? "pipe_lost" : ct.IsCancellationRequested ? "timeout" : _badFrame ? "bad_frame" : "stopped"),
                _ => ("failed", result.Code is { } f && BrokerWire.IsCode(f) ? f : null),
            };
            var ended = await StepEnd(pipe, receiptId, n, state, result.ExitCode, code, result.Output ?? "", result.Truncated, checks).ConfigureAwait(false);
            if (_lost) return new StepOutcome(false, ("lost", "pipe_lost"));
            if (ct.IsCancellationRequested) return new StepOutcome(false, ("timeout", "timeout"));
            if (_badFrame) return new StepOutcome(false, ("bad_frame", "bad_frame"));
            if (stopAsked) return new StepOutcome(false, ("stopped", "stopped"));
            return ended;
        }
        finally
        {
            foreach (var h in held) h.Dispose();
        }
    }

    /// <summary>
    /// The helper's own "Run this program anyway?" window for one paused program (§21 review D4), while watching for a stop
    /// or the host going away (either closes it). (true, null) = Run anyway; (false, null) = Cancel, closed, or the pause
    /// limit; (false, frame) = the host frame that arrived while it was open.
    /// </summary>
    private async Task<(bool Confirmed, HostFrame? During)> ConfirmRunAnywayAsync(BrokerPlanStep step, AdminSignature check, DateTimeOffset pauseEnds,
        CancellationToken ct)
    {
        if (p.RunAnyway is not { } confirm) return (false, null); // no window: never confirmed
        var left = pauseEnds - time.GetUtcNow();
        if (left <= TimeSpan.Zero) return (false, null);
        using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
        window.CancelAfter(left);
        var watch = Task.Run(async () =>
        {
            var f = await NextAsync(Timeout.InfiniteTimeSpan, window.Token).ConfigureAwait(false);
            if (f is not null) await window.CancelAsync().ConfigureAwait(false);
            return f;
        }, CancellationToken.None);
        bool run;
        try
        {
            run = await confirm.AskAsync(new BrokerRunAnywayView(step.N, step.Title, check.File, check.Status == ProgramSignatureResult.Invalid),
                window.Token).ConfigureAwait(false);
        }
        catch (Exception) { run = false; }
        var interrupted = window.IsCancellationRequested;
        if (!interrupted) await window.CancelAsync().ConfigureAwait(false);
        HostFrame? during = null;
        try { during = await watch.ConfigureAwait(false); } catch (OperationCanceledException) { }
        if (during is not null) return (false, during);
        return (run && !interrupted, null);
    }

    /// <summary>The step's journal end, its raw output in pieces (capped), then plan_step_end.</summary>
    private async Task<StepOutcome> StepEnd(Stream pipe, string receiptId, int n, string state, int? exitCode, string? code, string output, bool truncated,
        IReadOnlyList<AdminSignature> checks)
    {
        try { p.Journal.PlanStepEnd(receiptId, n, state, exitCode, time.GetUtcNow()); } catch (Exception) { }
        if (output.Length > BrokerPlanFrames.MaxStepOutputChars)
        {
            output = output[..BrokerPlanFrames.MaxStepOutputChars];
            truncated = true;
        }
        for (var at = 0; at < output.Length && !_lost; at += BrokerPlanFrames.MaxOutputChars)
        {
            var piece = output.Substring(at, Math.Min(BrokerPlanFrames.MaxOutputChars, output.Length - at));
            await Send(pipe, seq => BrokerPlanFrames.StepOutput(Nonce, seq, n, piece)).ConfigureAwait(false);
        }
        await Send(pipe, seq => BrokerPlanFrames.StepEnd(Nonce, seq, n, state, exitCode, code, truncated, checks, null)).ConfigureAwait(false);
        return new StepOutcome(state == "done" && exitCode is 0);
    }

    private int? Zone(string path)
    {
        try { return p.Zones?.ZoneOf(path); }
        catch (Exception) { return null; }
    }

    private ProgramSignatureResult Verify(IHeldProgram held)
    {
        try { return p.Signatures!.Verify(held); }
        catch (Exception) { return new ProgramSignatureResult(ProgramSignatureResult.Invalid, null); }
    }

    // ---- the host's frames: one reader for the session; the session takes them in order

    private async Task ReadLoopAsync(Stream pipe, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
                _in.Writer.TryWrite(await BrokerProtocol.ReadAsync(pipe, ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is InvalidDataException && !BrokerProtocol.StreamEnded(ex))
        {
            _in.Writer.TryWrite(new JsonObject { ["type"] = "malformed" }); // never a valid host frame
        }
        catch (Exception) { /* the host is gone */ }
        _in.Writer.TryComplete();
    }

    /// <summary>The next host frame: (next|continue|done|stop|other, n), "lost" once the host is gone; null on the wait's end or <paramref name="ct"/>.</summary>
    private async Task<HostFrame?> NextAsync(TimeSpan wait, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (wait != Timeout.InfiniteTimeSpan) limit.CancelAfter(wait);
        try
        {
            if (!await _in.Reader.WaitToReadAsync(limit.Token).ConfigureAwait(false))
            {
                _lost = true;
                return new HostFrame("lost", 0);
            }
            _in.Reader.TryRead(out var node);
            return BrokerPlanCommands.Parse(node, Nonce) is { } c ? new HostFrame(c.Kind, c.N) : new HostFrame("other", 0);
        }
        catch (OperationCanceledException) { return null; }
    }

    // ---- frames out

    private BrokerResult Result(string code) => new(code, null, _wrote);

    /// <summary>A refusal before the window: plan_end refused with its code, nothing ran.</summary>
    private async Task<BrokerResult> Refuse(Stream pipe, string code)
    {
        await Send(pipe, seq => BrokerPlanFrames.End(Nonce, seq, "refused", code)).ConfigureAwait(false);
        return new BrokerResult(code, null, false);
    }

    private async Task<BrokerResult> End(Stream pipe, string state, string? code)
    {
        await Send(pipe, seq => BrokerPlanFrames.End(Nonce, seq, state, code)).ConfigureAwait(false);
        return new BrokerResult(code ?? (state == "complete" ? "completed" : state), null, _wrote);
    }

    /// <summary>A plan request this helper can't take at all (no plan wiring, another account): the end frame alone.</summary>
    internal static async Task<BrokerResult> RefuseAsync(Stream pipe, string nonce, string code)
    {
        try { await BrokerProtocol.WriteAsync(pipe, BrokerPlanFrames.End(nonce, 1, "refused", code), CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        return new BrokerResult(code, null, false);
    }

    /// <summary>One frame with the next sequence number, under the write lock; nothing once the host is gone. Bounded (10 s).</summary>
    private async Task Send(Stream pipe, Func<int, JsonObject> make)
    {
        await _write.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_lost) return;
            using var limit = new CancellationTokenSource(BrokerReadSession.DefaultWriteTimeout);
            try { await BrokerProtocol.WriteAsync(pipe, make(++_seq), limit.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidDataException or OperationCanceledException) { _lost = true; }
        }
        finally { _write.Release(); }
    }
}
