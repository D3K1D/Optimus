using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using OptimizationTool.Engine.Commands;
using OptimizationTool.Windows.Actions.Broker;
using OptimizationTool.Windows.Actions.RestorePoint;

namespace OptimizationTool.Broker.Tests;

// §21 phase 3 part H: the helper's plan session (BrokerPlan.cs) with fakes for the guard, the parser, the runner, the
// signatures, the restore point, the window, the journal and the folder check. Nothing starts PowerShell, nothing is
// elevated, no restore point is made and no window is shown.

internal sealed class PlanGuard : IStepGuard
{
    public const string V = "sg-test-1";
    public string Version { get; set; } = V;
    public readonly ConcurrentQueue<string> Assessed = new();

    public readonly Dictionary<string, StepAssessment> Answers = new(StringComparer.Ordinal)
    {
        [PlanKit.StopSpooler] = new(StepTier.Allowed, null, null, [StepTags.Service], true, null),
        [PlanKit.StartSpooler] = new(StepTier.Allowed, null, null, [StepTags.Service], true, null),
        [PlanKit.ClearCache] = new(StepTier.Danger, "unknown_target", null, [StepTags.Deletes], true, null),
        [PlanKit.Installer] = new(StepTier.Allowed, null, null, [StepTags.Program], true, PlanKit.SetupExe),
    };

    public StepAssessment Assess(string command, PsParse parse, ClassifyContext ctx)
    {
        Assessed.Enqueue(command);
        return Answers.TryGetValue(command, out var a) ? a : new StepAssessment(StepTier.Allowed, null, null, [], true, null);
    }
}

internal sealed class PlanParser : IStepParser
{
    public bool Available = true;
    public int Opened, Closed;
    public Func<string, PsParse> Parse = _ => PsParse.Unavailable;
    public readonly ConcurrentQueue<string> Parsed = new();

    public Task<IStepParseSession?> OpenAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref Opened);
        return Task.FromResult<IStepParseSession?>(Available ? new Session(this) : null);
    }

    private sealed class Session(PlanParser owner) : IStepParseSession
    {
        public ClassifyContext Context { get; } = new(CommandManifest.Default, null, () => DateTimeOffset.UnixEpoch);

        public Task<PsParse> ParseAsync(string text, CancellationToken ct)
        {
            owner.Parsed.Enqueue(text);
            return Task.FromResult(owner.Parse(text));
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref owner.Closed);
            return ValueTask.CompletedTask;
        }
    }
}

internal sealed class PlanRunner(Log log) : ICommandStepRunner
{
    public readonly ConcurrentQueue<CommandStepRun> Runs = new();
    public volatile bool Cancelled;
    public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Func<CommandStepRun, CancellationToken, Task<CommandRunResult>> Run = (r, _) =>
        Task.FromResult(new CommandRunResult(CommandRunState.Done, 0, "ok " + r.N, false, null));

    public IPlanFolder CreateFolder() => throw new InvalidOperationException("the helper never makes the plan's folder");

    /// <summary>The environment an administrator step runs with (§21 final R: the program check uses its PATH).</summary>
    public readonly Dictionary<string, string> Environment = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PATH"] = @"C:\Windows\system32;C:\Windows\system32\Wbem", ["PATHEXT"] = ".COM;.EXE;.BAT;.CMD",
    };

    public IReadOnlyDictionary<string, string>? EnvironmentFor(string folder) => Environment;

    public Task<CommandRunResult> RunAsync(CommandStepRun run, CancellationToken ct)
    {
        log.Add("run:" + run.N);
        Runs.Enqueue(run);
        Started.TrySetResult();
        return Run(run, ct);
    }

    /// <summary>A step that runs until it is stopped (Stop, the host gone): then its processes end.</summary>
    public void Hang() => Run = async (_, ct) =>
    {
        try { await Task.Delay(Timeout.Infinite, ct); }
        catch (OperationCanceledException) { Cancelled = true; }
        return new CommandRunResult(CommandRunState.Stopped, null, "partial", false, null);
    };
}

internal sealed class PlanSignatures : IProgramSignatures
{
    public string Status = ProgramSignatureResult.Unsigned;
    public string? Problem;
    public DateTimeOffset Changed = DateTimeOffset.UtcNow.AddHours(1);
    public int Held;
    public readonly ConcurrentQueue<string> Opened = new();

    /// <summary>When set (§21 final R): only these files are there; every other path is missing.</summary>
    public HashSet<string>? Present;

    public HeldProgramResult Open(string path)
    {
        Opened.Enqueue(path);
        if (Problem is { } p) return new HeldProgramResult(null, p);
        if (Present is { } present && !present.Contains(path)) return new HeldProgramResult(null, HeldProgramResult.Missing);
        Interlocked.Increment(ref Held);
        return new HeldProgramResult(new HeldFile(this, path, Changed), null);
    }

    public ProgramSignatureResult Verify(IHeldProgram held) => new(Status, Status == ProgramSignatureResult.Signed ? "Contoso Ltd" : null);

    private sealed class HeldFile(PlanSignatures owner, string path, DateTimeOffset changed) : IHeldProgram
    {
        private int _done;
        public string Path => path;
        public DateTimeOffset LastChanged => changed;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) Interlocked.Decrement(ref owner.Held); }
    }
}

internal sealed class PlanRestorePoints(Log log) : IRestorePointSystem
{
    public string? Off;
    public RestorePointResult Result = new("created", new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero));
    public ManualResetEventSlim? Block;
    public int Creates;

    public string? Unavailable() => Off;

    public RestorePointResult Create(string description)
    {
        log.Add("restore-point");
        Interlocked.Increment(ref Creates);
        Block?.Wait(TimeSpan.FromSeconds(30));
        return Result;
    }
}

internal sealed class PlanWindow(Log log) : IBrokerPlanConfirm
{
    public bool Run = true;
    public TaskCompletionSource? Hold;
    public volatile bool Cancelled;
    public readonly List<BrokerPlanView> Shown = [];

    public async Task<bool> AskAsync(BrokerPlanView view, CancellationToken ct)
    {
        lock (Shown) Shown.Add(view);
        log.Add("window");
        if (Hold is { } h)
            try { await h.Task.WaitAsync(ct); }
            catch (OperationCanceledException) { Cancelled = true; throw; }
        return Run;
    }
}

/// <summary>The helper's "Run this program anyway?" window (§21 review D4): answers in order (then Run anyway), or held open.</summary>
internal sealed class PlanRunAnyway(Log log) : IBrokerRunAnywayConfirm
{
    public readonly ConcurrentQueue<bool> Answers = new();
    public TaskCompletionSource? Hold;
    public volatile bool Cancelled;
    public readonly List<BrokerRunAnywayView> Shown = [];

    public async Task<bool> AskAsync(BrokerRunAnywayView view, CancellationToken ct)
    {
        lock (Shown) Shown.Add(view);
        log.Add("run-anyway");
        if (Hold is { } h)
            try { await h.Task.WaitAsync(ct); }
            catch (OperationCanceledException) { Cancelled = true; throw; }
        return !Answers.TryDequeue(out var a) || a;
    }
}

internal sealed class PlanJournal(Log log) : IBrokerPlanJournal
{
    public readonly HashSet<string> Ops = [];
    public bool FailSeen, FailBegin, FailStep;
    public readonly List<string> Records = [];

    public bool SeenPlan(string operationId) => FailSeen ? throw new IOException("journal unreadable") : Ops.Contains(operationId);

    public string BeginPlan(BrokerPlanRequest request, DateTimeOffset at)
    {
        if (FailBegin) throw new IOException("disk full");
        Ops.Add(request.OperationId);
        Add("begin");
        return "rcpt-0000000000000b01";
    }

    public void PlanStep(string receiptId, int n, string? commandSha256, DateTimeOffset at)
    {
        if (FailStep) throw new IOException("disk full");
        Add($"step:{n}:{commandSha256?[..8] ?? "-"}");
    }

    public void PlanStepEnd(string receiptId, int n, string state, int? exitCode, DateTimeOffset at) => Add($"step-end:{n}:{state}:{exitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-"}");

    public void EndPlan(string receiptId, string state, DateTimeOffset at) => Add("end:" + state);

    private void Add(string record)
    {
        lock (Records) Records.Add(record);
        log.Add(record.Split(':')[0] == "step" ? "step:" + record.Split(':')[1] : record.StartsWith("step-end", StringComparison.Ordinal) ? string.Join(':', record.Split(':')[..3]) : record);
    }
}

/// <summary>The plan connection as the host sees it: the helper's frames so far (each must parse as the host parses it).</summary>
internal sealed class PlanHostView(Duplex pipe, string nonce)
{
    public Duplex Pipe => pipe;

    public async Task<List<BrokerPlanFrames.Parsed>> Frames()
    {
        byte[] bytes;
        lock (pipe.Output) bytes = pipe.Output.ToArray();
        var ms = new MemoryStream(bytes);
        var list = new List<BrokerPlanFrames.Parsed>();
        while (ms.Position < ms.Length)
        {
            JsonNode? node;
            var at = ms.Position;
            try { node = await BrokerProtocol.ReadAsync(ms, CancellationToken.None); }
            catch (Exception) when (at < ms.Length) { break; } // a frame still being written
            list.Add(BrokerPlanFrames.Parse(node, nonce) ?? throw new InvalidDataException("a helper frame the host can't parse: " + node?.ToJsonString()));
        }
        return list;
    }

    public async Task<BrokerPlanFrames.Parsed> WaitFor(string kind, int n = -1)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            if ((await Frames()).FirstOrDefault(f => f.Kind == kind && (n < 0 || f.N == n)) is { } found) return found;
            if (DateTime.UtcNow > until) throw new TimeoutException("no " + kind + " frame");
            await Task.Delay(5);
        }
    }

    public Task Next(int n) => pipe.Push(BrokerPlanCommands.Next(nonce, n));
    public Task Continue(int n) => pipe.Push(BrokerPlanCommands.Continue(nonce, n));
    public Task Done() => pipe.Push(BrokerPlanCommands.Done(nonce));
    public Task Stop() => pipe.Push(BrokerStop.ToJson(nonce));
}

/// <summary>A plan, its steps and one helper with every fake wired.</summary>
internal sealed class PlanKit
{
    public const string StopSpooler = "Stop-Service -Name Spooler";
    public const string StartSpooler = "Start-Service -Name Spooler";
    public const string ClearCache = "Remove-Item $cache -Recurse";
    public const string SetupExe = @"C:\Users\u\Downloads\setup.exe";
    public const string Installer = @"& 'C:\Users\u\Downloads\setup.exe' /S";
    public const string Folder = @"C:\Users\u\AppData\Local\Temp\OptimusCommands\w-0123456789abcdef";
    public const string AdminFolder = @"C:\ProgramData\OptimizationTool\plan-run\w-0123456789abcdef";
    public static readonly string PlanHash = new('b', 64);
    public static readonly DateTimeOffset ApprovedAt = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);

    public static readonly BrokerPlanStep Admin1 = new(1, "command", true, "Pause printing", "Stops the print spooler.", StopSpooler, StartSpooler, null,
        [StepTags.Service], "allowed", "yes", []);
    public static readonly BrokerPlanStep User2 = new(2, "command", false, "Show the network", "", "ipconfig /all", null, null, [], "allowed", "none", []);
    public static readonly BrokerPlanStep Admin3 = new(3, "command", true, "Clear the cache", "Empties the cache folder.", ClearCache, null, null,
        [StepTags.Deletes, StepTags.Danger], "danger", "no", []);
    public static readonly BrokerPlanStep Change4 = new(4, "change", false, "Turn on the firewall", "", null, null, new string('c', 64), [], "allowed", "yes", []);
    public static readonly BrokerPlanStep Admin5 = new(5, "command", true, "Install the driver", "Runs the vendor's installer.", Installer, null, null,
        [StepTags.Program], "allowed", "no", [SetupExe]);

    public static BrokerPlanRequest Plan(bool restorePoint = true, IReadOnlyList<BrokerPlanStep>? steps = null, string? nonce = null,
        string op = "op-0000000000000001", string guard = PlanGuard.V)
    {
        var r = new BrokerPlanRequest(nonce ?? Kit.Nonce(), "plan-0000000000000001", op, PlanHash, new string('0', 64), guard, ApprovedAt, Folder,
            restorePoint, steps ?? [Admin1, User2, Admin3, Change4]);
        return r with { ApprovalHash = r.ComputeApprovalHash() };
    }

    public readonly Rig Rig = new();
    public readonly PlanGuard Guard = new();
    public readonly PlanParser Parser = new();
    public readonly PlanRunner Runner;
    public readonly PlanSignatures Signatures = new();
    public readonly PlanRestorePoints RestorePoints;
    public readonly PlanWindow Window;
    public readonly PlanJournal Journal;
    public readonly PlanRunAnyway RunAnyway;
    public bool FolderTrusted = true;
    public readonly List<string> FoldersAsked = [];
    public int FoldersHeld;
    public Func<BrokerPlanOptions, BrokerPlanOptions> Tune = o => o;
    public Log Log => Rig.Log;

    public PlanKit()
    {
        Runner = new PlanRunner(Rig.Log);
        RestorePoints = new PlanRestorePoints(Rig.Log);
        Window = new PlanWindow(Rig.Log);
        Journal = new PlanJournal(Rig.Log);
        RunAnyway = new PlanRunAnyway(Rig.Log);
    }

    private IHeldWorkFolder? Hold(string folder)
    {
        lock (FoldersAsked) FoldersAsked.Add(folder);
        Log.Add("folder");
        if (!FolderTrusted) return null;
        Interlocked.Increment(ref FoldersHeld);
        return new AdminFolderHeld(() => Interlocked.Decrement(ref FoldersHeld));
    }

    /// <summary>The helper's own administrator folder (§21 review C3): what the steps run in, never the host's folder.</summary>
    private sealed class AdminFolderHeld(Action release) : IHeldWorkFolder
    {
        private int _done;
        public string Path => AdminFolder;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) release(); }
    }

    public BrokerPlanOptions Options() =>
        Tune(new BrokerPlanOptions(Guard, Parser, Runner, Signatures, null, RestorePoints, Window, Journal, Hold) { RunAnyway = RunAnyway });

    public BrokerSession Session(string? nonce = null, bool plans = true) =>
        new(new BrokerSessionOptions(nonce ?? Kit.Nonce(), Kit.HostImage, Kit.Self, Rig.Handlers, Rig.Journal, Rig.Ledger, Rig.Confirm) { Plans = plans ? Options() : null });

    /// <summary>Starts the helper on a plan frame; the test plays the host through the returned view.</summary>
    public async Task<(Task<BrokerResult> Running, PlanHostView Host)> Start(JsonObject plan, string? nonce = null, bool plans = true, PeerInfo? server = null)
    {
        var pipe = await Duplex.WithFrames(plan);
        var running = Session(nonce, plans).RunAsync(pipe, server ?? Kit.Host, CancellationToken.None);
        return (running, new PlanHostView(pipe, nonce ?? Kit.Nonce()));
    }

    /// <summary>A request the helper ends on its own (a refusal): its result and frames.</summary>
    public async Task<(BrokerResult Result, List<BrokerPlanFrames.Parsed> Frames)> Refused(JsonObject plan, string? nonce = null, bool plans = true, PeerInfo? server = null)
    {
        var (running, host) = await Start(plan, nonce, plans, server);
        var result = await running.WaitAsync(TimeSpan.FromSeconds(20));
        return (result, await host.Frames());
    }
}

public sealed class PlanSessionTests
{
    private static string EndOf(List<BrokerPlanFrames.Parsed> frames) =>
        frames.Count > 0 && frames[^1].Kind == "session_end" ? frames[^1].State + ":" + frames[^1].Code : "no end";

    private static void Gapless(List<BrokerPlanFrames.Parsed> frames) => Assert.Equal(Enumerable.Range(1, frames.Count), frames.Select(f => f.Seq));

    // ---------------------------------------------------------------- one session, the plan's order

    [Fact]
    public async Task One_session_runs_the_restore_point_then_each_administrator_step_when_asked_exactly_as_shown()
    {
        var k = new PlanKit();
        var plan = PlanKit.Plan();
        var (running, host) = await k.Start(plan.ToJson());
        await host.WaitFor("ready");
        // Nothing ran before the host asks: the window, its journal record, then plan_ready.
        Assert.Empty(k.Runner.Runs);
        Assert.Equal(0, k.RestorePoints.Creates);

        await host.Next(0);
        var rp = await host.WaitFor("end", 0);
        Assert.Equal(("done", ("created", (DateTimeOffset?)k.RestorePoints.Result.At)), (rp.State, rp.RestorePoint!.Value));
        await host.Next(1);
        var one = await host.WaitFor("end", 1);
        Assert.Equal(("done", (int?)0), (one.State, one.ExitCode));
        // Step 2 runs in the host (a user step); the helper is asked only for its administrator steps.
        await host.Next(3);
        await host.WaitFor("end", 3);
        await host.Done();
        var result = await running.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(("completed", true), (result.Code, result.Wrote));

        var frames = await host.Frames();
        Gapless(frames);
        Assert.Equal(["ready", "started", "end", "started", "output", "end", "started", "output", "end", "session_end"], frames.Select(f => f.Kind));
        Assert.Equal([0, 0, 1, 1, 1, 3, 3, 3], frames.Skip(1).SkipLast(1).Select(f => f.N));
        Assert.Equal("ok 1", frames[4].Text);
        Assert.Equal("complete:", EndOf(frames));

        // The folder held, the window, the journal before every step and its end, then the end record.
        Assert.Equal(["folder", "window", "begin", "step:0", "restore-point", "step-end:0:done", "step:1", "run:1", "step-end:1:done",
            "step:3", "run:3", "step-end:3:done", "end:complete"], k.Log.Events);
        Assert.Contains($"step:1:{ChecklistHashes.Sha256(PlanKit.StopSpooler)[..8]}", k.Journal.Records);
        Assert.Contains("step:0:-", k.Journal.Records);
        // Each step exactly as approved, in the plan's scratch folder, with the host's limits.
        Assert.Equal([1, 3], k.Runner.Runs.Select(r => r.N));
        Assert.All(k.Runner.Runs, r => Assert.Equal((PlanKit.AdminFolder, "op-0000000000000001", TimeSpan.FromMinutes(10), BrokerPlanFrames.MaxStepOutputChars),
            (r.Folder, r.OperationId, r.Timeout, r.MaxOutputBytes)));
        Assert.Equal([PlanKit.StopSpooler, PlanKit.ClearCache], k.Runner.Runs.Select(r => r.Command));
        // The helper's own parse of every administrator command and undo command alone (never a user step alone), then the
        // plan it shows read in order (final S item 4): the first command, then each longer run of the commands joined.
        Assert.Equal([PlanKit.StopSpooler, PlanKit.StartSpooler, PlanKit.ClearCache,
            PlanKit.StopSpooler, PlanKit.StopSpooler + "\nipconfig /all", PlanKit.StopSpooler + "\nipconfig /all\n" + PlanKit.ClearCache], k.Parser.Parsed);
        Assert.Equal((1, 1), (k.Parser.Opened, k.Parser.Closed));
        Assert.Equal([PlanKit.Folder], k.FoldersAsked);
        Assert.Equal(0, k.FoldersHeld); // released with the session
        Assert.Contains(Kit.Nonce(), k.Rig.Ledger.Used);
    }

    [Fact]
    public async Task The_window_lists_every_ticked_step_in_order_with_the_restore_point_first_and_the_helpers_own_badges()
    {
        var k = new PlanKit();
        k.Window.Run = false;
        var (result, frames) = await k.Refused(PlanKit.Plan().ToJson());
        Assert.Equal("declined:broker_cancelled", EndOf(frames));
        Assert.Equal(("broker_cancelled", false), (result.Code, result.Wrote));
        Assert.Empty(k.Journal.Records);
        Assert.Empty(k.Runner.Runs);

        var view = Assert.Single(k.Window.Shown);
        Assert.Equal([1, 2, 3, 4], view.Steps.Select(s => s.N)); // every ticked step, user steps too
        var lines = view.Lines();
        Assert.Equal(
        [
            // Design v107 HelperPlanWords 6: some steps run without administrator rights.
            (BrokerPlanLineKind.Heading, BrokerPlanView.Heading),
            (BrokerPlanLineKind.Explanation, "You approved this plan in Optimus. Windows asked for permission because some steps need administrator rights."),
            (BrokerPlanLineKind.Notice, BrokerPlanView.RestorePointLine),
            (BrokerPlanLineKind.StepName, "1. Pause printing"), (BrokerPlanLineKind.What, "Stops the print spooler."),
            // S-36: a command step's undo is the AI's claim (no AI named in the frame: "AI").
            (BrokerPlanLineKind.Badges, string.Join(" · ", BrokerPlanView.AdminMarker, "AI says it can be undone", StepBadgeWords.GreyWord(StepTags.Service))),
            (BrokerPlanLineKind.Command, PlanKit.StopSpooler),
            (BrokerPlanLineKind.StepName, "2. Show the network"),
            (BrokerPlanLineKind.Badges, string.Join(" · ", BrokerPlanView.UserMarker, StepBadgeWords.UndoWord("none"))),
            (BrokerPlanLineKind.Command, "ipconfig /all"),
            (BrokerPlanLineKind.StepName, "3. Clear the cache"), (BrokerPlanLineKind.What, "Empties the cache folder."),
            (BrokerPlanLineKind.Badges, string.Join(" · ", BrokerPlanView.AdminMarker, StepBadgeWords.RedWord(StepTags.Danger), StepBadgeWords.UndoWord("no"),
                StepBadgeWords.GreyWord(StepTags.Deletes))),
            (BrokerPlanLineKind.Red, BrokerPlanView.DangerLine), (BrokerPlanLineKind.Command, PlanKit.ClearCache),
            (BrokerPlanLineKind.StepName, "4. Turn on the firewall"),
            (BrokerPlanLineKind.Badges, string.Join(" · ", BrokerPlanView.UserMarker, StepBadgeWords.UndoWord("yes"))),
        ], lines.Select(l => (l.Kind, l.Text)));
        // The red words are drawn red, the marker and the rest are not.
        Assert.Equal([false, true, false, false], view.Steps[2].Badges.Select(b => b.Red));
    }

    /// <summary>S-36: the window words a command step's undo as the AI's claim, as the page does (S-7); a ready-made change keeps "Can undo".</summary>
    [Fact]
    public void The_window_says_the_AI_claims_a_command_step_can_be_undone()
    {
        var plan = PlanKit.Plan(steps: [PlanKit.Admin1, PlanKit.Change4]) with { Ai = "Claude" };
        var parsed = BrokerPlanRequest.Parse(plan.ToJson());
        Assert.NotNull(parsed);
        Assert.Equal("Claude", parsed!.Ai);
        var view = BrokerPlanView.Build(parsed, new Dictionary<int, IReadOnlyList<string>>());
        Assert.Contains("Claude says it can be undone", view.Steps[0].Badges.Select(b => b.Text));
        Assert.DoesNotContain("Can undo", view.Steps[0].Badges.Select(b => b.Text));
        Assert.Contains("Can undo", view.Steps[1].Badges.Select(b => b.Text));
        // Only a short plain name is shown; anything else makes the frame malformed.
        foreach (var bad in new[] { "Claude\nRun", "", new string('a', 41), "<b>x</b>" })
        {
            var json = plan.ToJson();
            json["ai"] = bad;
            Assert.Null(BrokerPlanRequest.Parse(json));
        }
        var none = plan.ToJson();
        none["ai"] = null;
        Assert.Null(BrokerPlanRequest.Parse(none)!.Ai);
    }

    [Fact]
    public void The_window_shows_the_helpers_own_tags_for_an_administrator_step_with_the_security_words_first()
    {
        var plan = PlanKit.Plan(restorePoint: false, steps: [PlanKit.Admin1 with { Tags = [StepTags.Service] }]);
        var own = new Dictionary<int, IReadOnlyList<string>> { [1] = [StepTags.DeletesForGood, StepTags.Security, StepTags.Irreversible] };
        var view = BrokerPlanView.Build(plan, own);
        var lines = view.Lines();
        Assert.Equal(BrokerPlanView.HeadingOne, lines[0].Text);
        // Every listed step is an administrator step: the line stays as before.
        Assert.Equal((BrokerPlanLineKind.Explanation, "You approved these in Optimus. Windows asked for permission because they need administrator rights."), (lines[1].Kind, lines[1].Text));
        Assert.DoesNotContain(lines, l => l.Kind == BrokerPlanLineKind.Notice);
        var badges = view.Steps[0].Badges;
        Assert.Equal([BrokerPlanView.AdminMarker, StepBadgeWords.SecurityWord, StepBadgeWords.RedWord(StepTags.DeletesForGood), StepBadgeWords.RedWord(StepTags.Irreversible)],
            badges.Select(b => b.Text)); // irreversible replaces the undo word
        Assert.Equal(StepBadgeWords.RedWords(own[1]), badges.Where(b => b.Red).Select(b => b.Text));
        // A user step shows what the host sent (the helper never runs it).
        var user = BrokerPlanView.Build(PlanKit.Plan(steps: [PlanKit.Admin1, PlanKit.User2 with { Tags = [StepTags.RestartsNow] }]), new Dictionary<int, IReadOnlyList<string>>());
        Assert.Contains(StepBadgeWords.RedWord(StepTags.RestartsNow), user.Steps[1].Badges.Where(b => b.Red).Select(b => b.Text));
    }

    // ---------------------------------------------------------------- the helper trusts nothing from the host

    [Fact]
    public async Task Anything_that_differs_from_what_was_approved_is_refused_before_the_window_and_runs_nothing()
    {
        async Task<string> Refused(BrokerPlanRequest plan, Action<PlanKit>? arrange = null)
        {
            var k = new PlanKit();
            arrange?.Invoke(k);
            var (result, frames) = await k.Refused(plan.ToJson());
            Assert.Single(frames);
            Assert.Empty(k.Window.Shown);
            Assert.Empty(k.Runner.Runs);
            Assert.Empty(k.Journal.Records);
            Assert.Equal(0, k.RestorePoints.Creates);
            Assert.Equal(0, k.FoldersHeld);
            Assert.False(result.Wrote);
            Assert.Equal(frames[0].Code, result.Code);
            return EndOf(frames);
        }
        var ok = PlanKit.Plan();
        // A command changed after approval (the approval hash no longer matches), or the hash itself.
        Assert.Equal("refused:hash_mismatch", await Refused(ok with { Steps = [PlanKit.Admin1 with { Command = "Stop-Service -Name Spooler -Force" }, PlanKit.User2, PlanKit.Admin3, PlanKit.Change4] }));
        Assert.Equal("refused:hash_mismatch", await Refused(ok with { Steps = [PlanKit.Admin1 with { UndoCommand = null }, PlanKit.User2, PlanKit.Admin3, PlanKit.Change4] }));
        Assert.Equal("refused:hash_mismatch", await Refused(ok with { RestorePoint = false }));
        Assert.Equal("refused:hash_mismatch", await Refused(ok with { ApprovalHash = new string('d', 64) }));
        // Another guard than the helper's.
        Assert.Equal("refused:version_mismatch", await Refused(ok, k => k.Guard.Version = "sg-test-2"));
        // The helper's own guard sees other tags, another tier or other programs than the host sent.
        Assert.Equal("refused:plan_mismatch", await Refused(ok, k => k.Guard.Answers[PlanKit.StopSpooler] = new(StepTier.Allowed, null, null, [StepTags.Service, StepTags.RestartsNow], true, null)));
        Assert.Equal("refused:plan_mismatch", await Refused(ok, k => k.Guard.Answers[PlanKit.ClearCache] = new(StepTier.Allowed, null, null, [StepTags.Deletes, StepTags.Danger], true, null)));
        Assert.Equal("refused:plan_mismatch", await Refused(ok, k => k.Guard.Answers[PlanKit.StartSpooler] = new(StepTier.Allowed, null, null, [StepTags.Service, StepTags.Registry], true, null)));
        Assert.Equal("refused:plan_mismatch", await Refused(PlanKit.Plan(steps: [PlanKit.Admin5 with { Programs = [] }])));
        // Its own guard blocks it: never the host's word.
        Assert.Equal("refused:guard_boot_or_disk", await Refused(ok, k => k.Guard.Answers[PlanKit.StopSpooler] = new(StepTier.Blocked, "boot_or_disk", null, [], true, null)));
        Assert.Equal("refused:guard_blocked", await Refused(ok, k => k.Guard.Answers[PlanKit.ClearCache] = new(StepTier.BlockedByTarget, "Not A Code", null, [], true, null)));
        // No parser, a parser work folder that can't be held, or a parse that throws: nothing can be checked.
        Assert.Equal("refused:parser_unavailable", await Refused(ok, k => k.Parser.Available = false));
        Assert.Equal("refused:parser_unavailable", await Refused(ok, k => k.Tune = o => o with { HoldWorkRoot = () => null! }));
        Assert.Equal("refused:parser_unavailable", await Refused(ok, k => k.Tune = o => o with { HoldWorkRoot = () => throw new IOException("reparse point") }));
        Assert.Equal("refused:parser_unavailable", await Refused(ok, k => k.Parser.Parse = _ => throw new IOException("worker gone")));
        // A scratch folder the helper can't trust.
        Assert.Equal("refused:folder_untrusted", await Refused(ok, k => k.FolderTrusted = false));
    }

    [Fact]
    public async Task The_parsers_work_folder_is_held_while_it_parses_and_the_scratch_folder_for_the_whole_session()
    {
        var k = new PlanKit();
        var workHeld = 0;
        var workSeen = new List<int>();
        k.Tune = o => o with { HoldWorkRoot = () => { Interlocked.Increment(ref workHeld); return new Releaser(() => Interlocked.Decrement(ref workHeld)); } };
        k.Parser.Parse = t => { lock (workSeen) workSeen.Add(workHeld); return PsParse.Unavailable; };
        var (running, host) = await k.Start(PlanKit.Plan(restorePoint: false).ToJson());
        await host.WaitFor("ready");
        Assert.All(workSeen, held => Assert.Equal(1, held));
        Assert.Equal(1, k.FoldersHeld);
        await host.Next(1);
        await host.WaitFor("end", 1);
        Assert.Equal(1, k.FoldersHeld);
        await host.Done();
        await running.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal((0, 0), (k.FoldersHeld, workHeld));
    }

    private sealed class Releaser(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    [Fact]
    public async Task The_helpers_real_guard_rechecks_an_administrator_step_and_accepts_only_its_own_tags()
    {
        var ctx = new ClassifyContext(CommandManifest.Default, null, () => DateTimeOffset.UnixEpoch);
        var guard = new StepGuard();
        var view = StepGuardView.Combine(guard.Assess(CommandFixtures.Change, CommandFixtures.Parse(CommandFixtures.Change), ctx), null);
        Assert.Equal(StepTier.Allowed, view.Worst);
        var step = new BrokerPlanStep(1, "command", true, "Pause printing", "", CommandFixtures.Change, null, null, view.Tags, view.Tier, "no", view.Programs);

        async Task<(List<BrokerPlanFrames.Parsed> Frames, PlanKit Kit)> Check(BrokerPlanStep s)
        {
            var k = new PlanKit();
            k.Tune = o => o with { Guard = guard };
            k.Parser.Parse = CommandFixtures.Parse;
            k.Window.Run = false; // only the check is wanted here
            var (_, frames) = await k.Refused(PlanKit.Plan(restorePoint: false, steps: [s], guard: guard.Version).ToJson());
            return (frames, k);
        }
        var (same, shown) = await Check(step);
        Assert.Equal("declined:broker_cancelled", EndOf(same)); // checked, reached the window
        Assert.Single(shown.Window.Shown);
        var (fewer, _) = await Check(step with { Tags = [] });
        Assert.Equal(view.Tags.Count == 0 ? "declined:broker_cancelled" : "refused:plan_mismatch", EndOf(fewer));
        var (more, _) = await Check(step with { Tags = [.. view.Tags, StepTags.Slow] });
        Assert.Equal("refused:plan_mismatch", EndOf(more));
    }

    [Fact]
    public async Task A_replay_a_seen_operation_another_nonce_and_a_busy_or_broken_journal_run_nothing()
    {
        var k = new PlanKit();
        var (running, host) = await k.Start(PlanKit.Plan(restorePoint: false).ToJson());
        await host.WaitFor("ready");
        await host.Done();
        await running.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Single(k.Window.Shown);

        // The same launch nonce again; a new nonce for the same operation; another nonce than the launch's.
        var (_, again) = await k.Refused(PlanKit.Plan(restorePoint: false).ToJson());
        Assert.Equal("refused:replayed", EndOf(again));
        var (_, sameOp) = await k.Refused(PlanKit.Plan(restorePoint: false, nonce: Kit.Nonce('e')).ToJson(), nonce: Kit.Nonce('e'));
        Assert.Equal("refused:replayed", EndOf(sameOp));
        var (_, wrong) = await k.Refused(PlanKit.Plan(restorePoint: false, nonce: Kit.Nonce('f'), op: "op-0000000000000002").ToJson(), nonce: Kit.Nonce('b'));
        Assert.Equal("refused:bad_nonce", EndOf(wrong));
        Assert.Single(k.Window.Shown);

        var busy = new PlanKit();
        busy.Rig.Ledger.Busy = true;
        Assert.Equal("refused:journal_busy", EndOf((await busy.Refused(PlanKit.Plan().ToJson())).Frames));
        var failed = new PlanKit();
        failed.Rig.Ledger.Fail = true;
        Assert.Equal("refused:journal_failed", EndOf((await failed.Refused(PlanKit.Plan().ToJson())).Frames));
        var unreadable = new PlanKit();
        unreadable.Journal.FailSeen = true;
        Assert.Equal("refused:journal_failed", EndOf((await unreadable.Refused(PlanKit.Plan().ToJson())).Frames));
        // The record after Run can't be written: refused after the window, nothing ran.
        var noRecord = new PlanKit();
        noRecord.Journal.FailBegin = true;
        var (nr, nf) = await noRecord.Refused(PlanKit.Plan().ToJson());
        Assert.Equal("refused:journal_failed", EndOf(nf));
        Assert.Single(noRecord.Window.Shown);
        Assert.Equal((0, false), (noRecord.RestorePoints.Creates, nr.Wrote));
        Assert.Empty(noRecord.Runner.Runs);
    }

    [Fact]
    public async Task A_helper_without_plan_wiring_or_another_administrator_ends_with_a_refused_end_frame()
    {
        var none = new PlanKit();
        var (nr, nf) = await none.Refused(PlanKit.Plan().ToJson(), plans: false);
        Assert.Equal("refused:action_not_allowed", EndOf(nf));
        Assert.Equal(("action_not_allowed", 1), (nr.Code, Assert.Single(nf).Seq));

        var other = new PlanKit();
        var (or, of) = await other.Refused(PlanKit.Plan().ToJson(), server: Kit.Host with { User = Kit.OtherAdmin });
        Assert.Equal("refused:different_admin", EndOf(of));
        Assert.False(or.Wrote);
        Assert.Empty(other.Window.Shown);
        Assert.Empty(other.Rig.Ledger.Used); // decided before anything is consumed
    }

    [Fact]
    public async Task A_malformed_plan_is_a_bad_request()
    {
        var k = new PlanKit();
        var extra = PlanKit.Plan().ToJson();
        extra["script"] = "x";
        Assert.Equal("refused:bad_request", EndOf((await k.Refused(extra)).Frames));
        var userOnly = PlanKit.Plan(steps: [PlanKit.User2]).ToJson(); // no step needs the helper
        Assert.Equal("refused:bad_request", EndOf((await new PlanKit().Refused(userOnly)).Frames));
    }

    // ---------------------------------------------------------------- the order and what may come in between

    [Fact]
    public async Task Only_the_next_administrator_step_in_the_plans_order_runs_anything_else_ends_the_session()
    {
        async Task<(string End, PlanKit Kit)> Session(BrokerPlanRequest plan, Func<PlanHostView, Task> host, Action<PlanKit>? arrange = null)
        {
            var k = new PlanKit();
            arrange?.Invoke(k);
            var (running, view) = await k.Start(plan.ToJson());
            await view.WaitFor("ready");
            await host(view);
            await running.WaitAsync(TimeSpan.FromSeconds(20));
            var frames = await view.Frames();
            Gapless(frames);
            return (EndOf(frames), k);
        }
        // The restore point comes first when ticked.
        var (skipRp, k1) = await Session(PlanKit.Plan(), h => h.Next(1));
        Assert.Equal("bad_frame:bad_frame", skipRp);
        Assert.Equal(0, k1.RestorePoints.Creates);
        Assert.Empty(k1.Runner.Runs);
        // A user step is never the helper's; steps out of order; the same step twice.
        Assert.Equal("bad_frame:bad_frame", (await Session(PlanKit.Plan(restorePoint: false), h => h.Next(2))).End);
        Assert.Equal("bad_frame:bad_frame", (await Session(PlanKit.Plan(restorePoint: false), h => h.Next(3))).End);
        var (twice, k2) = await Session(PlanKit.Plan(restorePoint: false), async h => { await h.Next(1); await h.WaitFor("end", 1); await h.Next(1); });
        Assert.Equal("bad_frame:bad_frame", twice);
        Assert.Single(k2.Runner.Runs);
        // A continue nobody asked for, another nonce, a malformed frame.
        Assert.Equal("bad_frame:bad_frame", (await Session(PlanKit.Plan(restorePoint: false), h => h.Continue(1))).End);
        Assert.Equal("bad_frame:bad_frame", (await Session(PlanKit.Plan(restorePoint: false), h => h.Pipe.Push(BrokerPlanCommands.Next(Kit.Nonce('c'), 1)))).End);
        Assert.Equal("bad_frame:bad_frame", (await Session(PlanKit.Plan(restorePoint: false), h => { h.Pipe.PushRaw([5, 0, 0, 0, (byte)'{', (byte)'x', 0, 0, 0]); return Task.CompletedTask; })).End);
        // After a step that did not end with exit code 0 nothing more runs: asking for the next step ends the session.
        var (halted, k3) = await Session(PlanKit.Plan(restorePoint: false), async h => { await h.Next(1); await h.WaitFor("end", 1); await h.Next(3); },
            k => k.Runner.Run = (r, _) => Task.FromResult(new CommandRunResult(CommandRunState.Done, 1, "access denied", false, null)));
        Assert.Equal("bad_frame:bad_frame", halted);
        Assert.Equal([1], k3.Runner.Runs.Select(r => r.N));
        Assert.Contains("step-end:1:done:1", k3.Journal.Records);
        // ...and plan_done after it ends the session cleanly.
        var (stopsClean, _) = await Session(PlanKit.Plan(restorePoint: false), async h => { await h.Next(1); await h.WaitFor("end", 1); await h.Done(); },
            k => k.Runner.Run = (r, _) => Task.FromResult(new CommandRunResult(CommandRunState.Done, 1, "", false, null)));
        Assert.Equal("complete:", stopsClean);
    }

    [Fact]
    public async Task A_restore_point_that_is_not_made_runs_nothing_after_it()
    {
        foreach (var arrange in new Action<PlanKit>[]
                 {
                     k => k.RestorePoints.Off = RestorePointPlan.ProtectionOff,
                     k => k.RestorePoints.Result = new RestorePointResult("failed", null),
                 })
        {
            var k = new PlanKit();
            arrange(k);
            var (running, host) = await k.Start(PlanKit.Plan().ToJson());
            await host.WaitFor("ready");
            await host.Next(0);
            var end = await host.WaitFor("end", 0);
            Assert.Equal("failed", end.State);
            Assert.Equal(("failed", (DateTimeOffset?)null), end.RestorePoint!.Value);
            Assert.Equal(k.RestorePoints.Off is null ? "restore_point_failed" : RestorePointPlan.ProtectionOff, end.Code);
            await host.Next(1);
            await running.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal("bad_frame:bad_frame", EndOf(await host.Frames()));
            Assert.Empty(k.Runner.Runs);
            Assert.Contains("step-end:0:failed:-", k.Journal.Records);
        }
    }

    [Fact]
    public async Task A_restore_point_that_never_returns_ends_the_session_and_the_helper_exits()
    {
        var k = new PlanKit();
        k.RestorePoints.Block = new ManualResetEventSlim(false);
        k.Tune = o => o with { RestorePointTimeout = TimeSpan.FromMilliseconds(200) };
        try
        {
            var (running, host) = await k.Start(PlanKit.Plan().ToJson());
            await host.WaitFor("ready");
            await host.Next(0);
            var result = await running.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(("write_timeout", true), (result.Code, result.Wrote)); // Program exits with BrokerExit.Wrote
            var frames = await host.Frames();
            Assert.Equal(("failed", "write_timeout"), (frames[^2].State, frames[^2].Code));
            Assert.Equal("timeout:write_timeout", EndOf(frames));
            Assert.Equal("end:timeout", k.Journal.Records[^1]);
        }
        finally { k.RestorePoints.Block.Set(); }
    }

    // ---------------------------------------------------------------- the downloaded-installer rule inside the helper

    [Fact]
    public async Task An_unsigned_new_program_pauses_the_step_until_the_host_says_run_it_anyway()
    {
        var k = new PlanKit();
        var (running, host) = await k.Start(PlanKit.Plan(restorePoint: false, steps: [PlanKit.Admin5]).ToJson());
        await host.WaitFor("ready");
        await host.Next(5);
        var paused = await host.WaitFor("paused", 5);
        Assert.Equal((ProgramSignatureResult.Unsigned, "setup.exe"), (paused.Signature!.Status, paused.Signature.File));
        Assert.Empty(k.Runner.Runs);
        Assert.DoesNotContain(await host.Frames(), f => f.Kind == "started");
        await host.Continue(5);
        var end = await host.WaitFor("end", 5);
        Assert.Equal(("done", ProgramSignatureResult.Unsigned), (end.State, Assert.Single(end.Signatures).Status));
        await host.Done();
        await running.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, k.Signatures.Held); // held from the check until the step ended, then let go
        Assert.Equal([PlanKit.SetupExe], k.Signatures.Opened);
        Assert.Equal(["ready", "paused", "started", "output", "end", "session_end"], (await host.Frames()).Select(f => f.Kind));
        // §21 review D4: the page's Run it anyway only asked; the helper's own window confirmed it before the step started.
        var shown = Assert.Single(k.RunAnyway.Shown);
        Assert.Equal((5, "Install the driver", "setup.exe", false), (shown.N, shown.Title, shown.File, shown.Invalid));
        Assert.True(k.Log.Events.IndexOf("run-anyway") < k.Log.Events.IndexOf("run:5"));
    }

    // ---------------------------------------------------------------- §21 final R: the check and the launch use the same resolver

    /// <summary>One administrator step whose (helper's own) guard lists <paramref name="programs"/>.</summary>
    private static (PlanKit Kit, BrokerPlanStep Step) ProgramStep(string command, params string[] programs)
    {
        var k = new PlanKit();
        k.Guard.Answers[command] = new StepAssessment(StepTier.Allowed, null, null, [StepTags.Program], true, programs.FirstOrDefault()) { Programs = programs };
        k.Signatures.Status = ProgramSignatureResult.Signed;
        return (k, new BrokerPlanStep(5, "command", true, "Run the tool", "", command, null, null, [StepTags.Program], "allowed", "no", programs));
    }

    private static async Task<(BrokerPlanFrames.Parsed End, PlanKit Kit)> RunOne(PlanKit k, BrokerPlanStep step)
    {
        var (running, host) = await k.Start(PlanKit.Plan(restorePoint: false, steps: [step]).ToJson());
        await host.WaitFor("ready");
        await host.Next(5);
        var end = await host.WaitFor("end", 5);
        await host.Done();
        await running.WaitAsync(TimeSpan.FromSeconds(20));
        return (end, k);
    }

    [Fact]
    public async Task FinalR_item3_a_program_missing_when_the_step_starts_is_refused_before_anything_runs()
    {
        var (k, step) = ProgramStep(PlanKit.Installer, PlanKit.SetupExe);
        k.Signatures.Present = [];
        var (end, _) = await RunOne(k, step);
        Assert.Equal(("not_started", "program_missing"), (end.State, end.Code));
        Assert.Empty(k.Runner.Runs);
        Assert.Equal(0, k.Signatures.Held);
    }

    [Fact]
    public async Task FinalR_item5_a_bare_program_is_found_on_the_administrator_steps_own_PATH()
    {
        var (k, step) = ProgramStep("vendor-tool.exe /S", @"?.\vendor-tool.exe", "vendor-tool.exe");
        const string onPath = @"C:\Windows\system32\Wbem\vendor-tool.exe";
        k.Signatures.Present = [onPath];
        var (end, _) = await RunOne(k, step);
        Assert.Equal("done", end.State);
        Assert.Equal("vendor-tool.exe", Assert.Single(end.Signatures).File);
        // The folder copy in the helper's own folder, then the PATH the step runs with (never the helper's own PATH).
        Assert.Equal([PlanKit.AdminFolder + @"\vendor-tool.exe", @"C:\Windows\system32\vendor-tool.exe", onPath], k.Signatures.Opened);
        Assert.Equal(0, k.Signatures.Held);
    }

    [Fact]
    public async Task FinalR_item5_a_bare_program_found_nowhere_never_runs()
    {
        var (k, step) = ProgramStep("vendor-tool.exe /S", @"?.\vendor-tool.exe", "vendor-tool.exe");
        k.Signatures.Present = [];
        var (end, _) = await RunOne(k, step);
        Assert.Equal(("not_started", "program_unresolved"), (end.State, end.Code));
        Assert.Empty(k.Runner.Runs);
    }

    [Fact]
    public async Task FinalR_item6_a_program_in_a_subfolder_is_checked_in_the_helpers_own_folder()
    {
        var (k, step) = ProgramStep(@"Set-Location .\sub; & .\setup.exe", @".\sub\setup.exe");
        k.Signatures.Present = [PlanKit.AdminFolder + @"\sub\setup.exe"];
        var (end, _) = await RunOne(k, step);
        Assert.Equal("done", end.State);
        Assert.Equal([PlanKit.AdminFolder + @"\sub\setup.exe"], k.Signatures.Opened);
    }

    // ---------------------------------------------------------------- §21 review D4: Run it anyway, confirmed in the helper's window

    [Fact]
    public void The_run_anyway_window_has_the_design_words_in_order()
    {
        Assert.Equal("Optimus · Administrator steps", BrokerRunAnywayView.TitleBar);
        Assert.Equal(("Cancel", "Run anyway"), (BrokerRunAnywayView.CancelText, BrokerRunAnywayView.RunText));
        Assert.Equal(
        [
            (BrokerPlanLineKind.Heading, "Run this program anyway?"),
            (BrokerPlanLineKind.Explanation, "It isn’t signed, so Windows can’t confirm who made it."),
            (BrokerPlanLineKind.Explanation, "It runs as administrator."),
            (BrokerPlanLineKind.What, "Step 5"),
            (BrokerPlanLineKind.StepName, "Install the driver"),
            (BrokerPlanLineKind.What, "Program:"),
            (BrokerPlanLineKind.Command, "setup.exe"),
            (BrokerPlanLineKind.Notice, "Only run it if you trust where it came from."),
        ], new BrokerRunAnywayView(5, "Install the driver", "setup.exe", false).Lines().Select(l => (l.Kind, l.Text)));
        Assert.Equal("Its signature isn’t valid, so it may have been changed after it was signed.",
            new BrokerRunAnywayView(5, "Install the driver", "setup.exe", true).Lines()[1].Text);
    }

    [Fact]
    public async Task Cancel_in_the_helpers_window_leaves_the_step_paused_and_only_its_Run_anyway_runs_the_program()
    {
        var k = new PlanKit();
        k.Signatures.Status = ProgramSignatureResult.Invalid;
        k.RunAnyway.Answers.Enqueue(false); // Cancel the first time
        var (running, host) = await k.Start(PlanKit.Plan(restorePoint: false, steps: [PlanKit.Admin5]).ToJson());
        await host.WaitFor("ready");
        await host.Next(5);
        await host.WaitFor("paused", 5);
        await host.Continue(5);
        // Paused again (the same frame, the same program): nothing started.
        await Until(async () => (await host.Frames()).Count(f => f.Kind == "paused") == 2);
        Assert.Empty(k.Runner.Runs);
        Assert.DoesNotContain(await host.Frames(), f => f.Kind == "started");
        Assert.True(Assert.Single(k.RunAnyway.Shown).Invalid);
        // Run it anyway again, confirmed this time.
        await host.Continue(5);
        var end = await host.WaitFor("end", 5);
        Assert.Equal("done", end.State);
        await host.Done();
        await running.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(2, k.RunAnyway.Shown.Count);
        Assert.Single(k.Runner.Runs);
        Assert.Equal(["ready", "paused", "paused", "started", "output", "end", "session_end"], (await host.Frames()).Select(f => f.Kind));
        Assert.Equal(0, k.Signatures.Held);
    }

    [Fact]
    public async Task Without_the_helpers_window_Run_anyway_never_runs_the_program()
    {
        var k = new PlanKit();
        k.Tune = o => o with { RunAnyway = null };
        var (running, host) = await k.Start(PlanKit.Plan(restorePoint: false, steps: [PlanKit.Admin5]).ToJson());
        await host.WaitFor("ready");
        await host.Next(5);
        await host.WaitFor("paused", 5);
        await host.Continue(5);
        await Until(async () => (await host.Frames()).Count(f => f.Kind == "paused") == 2);
        await host.Stop();
        await running.WaitAsync(TimeSpan.FromSeconds(20));
        var frames = await host.Frames();
        Assert.Equal(("skipped", "stopped"), (frames[^2].State, frames[^2].Code));
        Assert.Equal("stopped:stopped", EndOf(frames));
        Assert.Empty(k.Runner.Runs);
    }

    [Fact]
    public async Task Stop_or_the_host_gone_while_the_helpers_window_is_open_closes_it_and_runs_nothing()
    {
        var stop = new PlanKit();
        stop.RunAnyway.Hold = new TaskCompletionSource();
        var (running, host) = await stop.Start(PlanKit.Plan(restorePoint: false, steps: [PlanKit.Admin5]).ToJson());
        await host.WaitFor("ready");
        await host.Next(5);
        await host.WaitFor("paused", 5);
        await host.Continue(5);
        await Until(() => Task.FromResult(stop.RunAnyway.Shown.Count == 1));
        await host.Stop();
        await running.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(stop.RunAnyway.Cancelled);
        var frames = await host.Frames();
        Assert.Equal(("skipped", "stopped"), (frames[^2].State, frames[^2].Code));
        Assert.Equal("stopped:stopped", EndOf(frames));
        Assert.Empty(stop.Runner.Runs);

        var gone = new PlanKit();
        gone.RunAnyway.Hold = new TaskCompletionSource();
        var (gr, gh) = await gone.Start(PlanKit.Plan(restorePoint: false, steps: [PlanKit.Admin5]).ToJson());
        await gh.WaitFor("ready");
        await gh.Next(5);
        await gh.WaitFor("paused", 5);
        await gh.Continue(5);
        await Until(() => Task.FromResult(gone.RunAnyway.Shown.Count == 1));
        gh.Pipe.HangUp();
        Assert.Equal("pipe_lost", (await gr.WaitAsync(TimeSpan.FromSeconds(20))).Code);
        Assert.True(gone.RunAnyway.Cancelled);
        Assert.Empty(gone.Runner.Runs);
        Assert.Equal("end:lost", gone.Journal.Records[^1]);
    }

    private static async Task Until(Func<Task<bool>> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (!await condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("condition not met");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task Stop_or_no_answer_at_the_pause_skips_the_step_and_ends_the_session()
    {
        var stop = new PlanKit();
        var (running, host) = await stop.Start(PlanKit.Plan(restorePoint: false, steps: [PlanKit.Admin5]).ToJson());
        await host.WaitFor("ready");
        await host.Next(5);
        await host.WaitFor("paused", 5);
        await host.Stop();
        await running.WaitAsync(TimeSpan.FromSeconds(20));
        var frames = await host.Frames();
        Assert.Equal(("skipped", "stopped"), (frames[^2].State, frames[^2].Code));
        Assert.Equal("stopped:stopped", EndOf(frames));
        Assert.Empty(stop.Runner.Runs);

        var quiet = new PlanKit();
        quiet.Tune = o => o with { PauseLimit = TimeSpan.FromMilliseconds(200) };
        var (qr, qh) = await quiet.Start(PlanKit.Plan(restorePoint: false, steps: [PlanKit.Admin5]).ToJson());
        await qh.WaitFor("ready");
        await qh.Next(5);
        await qr.WaitAsync(TimeSpan.FromSeconds(20));
        var qf = await qh.Frames();
        Assert.Equal(("skipped", "pause_timeout"), (qf[^2].State, qf[^2].Code));
        Assert.Equal("timeout:pause_timeout", EndOf(qf));
        Assert.Empty(quiet.Runner.Runs);
        Assert.Equal(0, quiet.Signatures.Held);
    }

    [Fact]
    public async Task A_signed_or_old_program_runs_without_a_pause_and_a_locked_one_does_not_start()
    {
        async Task<(List<BrokerPlanFrames.Parsed> Frames, PlanKit Kit)> Run(Action<PlanKit> arrange)
        {
            var k = new PlanKit();
            arrange(k);
            var (running, host) = await k.Start(PlanKit.Plan(restorePoint: false, steps: [PlanKit.Admin5]).ToJson());
            await host.WaitFor("ready");
            await host.Next(5);
            await host.WaitFor("end", 5);
            await host.Done();
            await running.WaitAsync(TimeSpan.FromSeconds(20));
            return (await host.Frames(), k);
        }
        var (signed, _) = await Run(k => k.Signatures.Status = ProgramSignatureResult.Signed);
        Assert.DoesNotContain(signed, f => f.Kind == "paused");
        Assert.Equal(new AdminSignature(ProgramSignatureResult.Signed, "Contoso Ltd", "setup.exe"), Assert.Single(signed.Single(f => f.Kind == "end").Signatures));
        // Unchanged since before the approval (and not from the web): not checked at all.
        var (old, _) = await Run(k => k.Signatures.Changed = PlanKit.ApprovedAt.AddDays(-30));
        Assert.DoesNotContain(old, f => f.Kind == "paused");
        Assert.Empty(old.Single(f => f.Kind == "end").Signatures);
        var (locked, lk) = await Run(k => k.Signatures.Problem = HeldProgramResult.Locked);
        Assert.Equal(("not_started", "program_locked"), (locked.Single(f => f.Kind == "end").State, locked.Single(f => f.Kind == "end").Code));
        Assert.DoesNotContain(locked, f => f.Kind == "started");
        Assert.Empty(lk.Runner.Runs);
    }

    // ---------------------------------------------------------------- Stop, the host gone, time limits, output

    [Fact]
    public async Task Stop_during_a_step_ends_its_processes_and_the_session()
    {
        var k = new PlanKit();
        k.Runner.Hang();
        var (running, host) = await k.Start(PlanKit.Plan(restorePoint: false).ToJson());
        await host.WaitFor("ready");
        await host.Next(1);
        await k.Runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await host.Stop();
        var result = await running.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(k.Runner.Cancelled);
        var frames = await host.Frames();
        Assert.Equal(("stopped", (string?)null, "partial"), (frames[^2].State, frames[^2].Code, frames.Single(f => f.Kind == "output").Text));
        Assert.Equal("stopped:stopped", EndOf(frames));
        Assert.Equal(("stopped", true), (result.Code, result.Wrote));
        Assert.Equal(["step-end:1:stopped:-", "end:stopped"], k.Journal.Records.TakeLast(2));
    }

    [Fact]
    public async Task The_host_going_away_ends_the_step_and_the_session()
    {
        var k = new PlanKit();
        k.Runner.Hang();
        var (running, host) = await k.Start(PlanKit.Plan(restorePoint: false).ToJson());
        await host.WaitFor("ready");
        await host.Next(1);
        await k.Runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        host.Pipe.HangUp();
        var result = await running.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(k.Runner.Cancelled);
        Assert.Equal("pipe_lost", result.Code);
        Assert.Equal("end:lost", k.Journal.Records[^1]);
        Assert.Equal(0, k.FoldersHeld);
    }

    [Fact]
    public async Task The_host_going_away_between_steps_is_journalled_as_lost_not_complete()
    {
        // §21 review C5: after plan_ready, and again after a step ended, a lost pipe ends the session as "lost".
        var idle = new PlanKit();
        var (running, host) = await idle.Start(PlanKit.Plan(restorePoint: false).ToJson());
        await host.WaitFor("ready");
        host.Pipe.HangUp();
        Assert.Equal("pipe_lost", (await running.WaitAsync(TimeSpan.FromSeconds(20))).Code);
        Assert.Equal(["begin", "end:lost"], idle.Journal.Records);
        Assert.Equal(0, idle.FoldersHeld);

        var after = new PlanKit();
        var (ar, ah) = await after.Start(PlanKit.Plan(restorePoint: false).ToJson());
        await ah.WaitFor("ready");
        await ah.Next(1);
        await ah.WaitFor("end", 1);
        ah.Pipe.HangUp();
        var result = await ar.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(("pipe_lost", true), (result.Code, result.Wrote));
        Assert.Equal("end:lost", after.Journal.Records[^1]);
        Assert.DoesNotContain("end:complete", after.Journal.Records);
    }

    [Fact]
    public async Task Stop_or_the_host_gone_while_the_window_is_open_closes_it_and_runs_nothing()
    {
        var stop = new PlanKit();
        stop.Window.Hold = new TaskCompletionSource();
        var (running, host) = await stop.Start(PlanKit.Plan().ToJson());
        while (stop.Window.Shown.Count == 0) await Task.Delay(5);
        await host.Stop();
        var result = await running.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(stop.Window.Cancelled);
        Assert.Equal("stopped:stopped", EndOf(await host.Frames()));
        Assert.Equal(("stopped", false), (result.Code, result.Wrote));
        Assert.Empty(stop.Journal.Records);

        var gone = new PlanKit();
        gone.Window.Hold = new TaskCompletionSource();
        var (gr, gh) = await gone.Start(PlanKit.Plan().ToJson());
        while (gone.Window.Shown.Count == 0) await Task.Delay(5);
        gh.Pipe.HangUp();
        Assert.Equal("pipe_lost", (await gr.WaitAsync(TimeSpan.FromSeconds(20))).Code);
        Assert.True(gone.Window.Cancelled);
        Assert.Empty(gone.Journal.Records);
        Assert.Empty(await gh.Frames());
    }

    [Fact]
    public async Task A_host_that_asks_for_nothing_more_ends_the_session_at_the_idle_limit()
    {
        var k = new PlanKit();
        k.Tune = o => o with { IdleLimit = TimeSpan.FromMilliseconds(200) };
        var (running, host) = await k.Start(PlanKit.Plan().ToJson());
        await running.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("timeout:idle_timeout", EndOf(await host.Frames()));
        Assert.Equal("end:timeout", k.Journal.Records[^1]);
        Assert.Equal(0, k.RestorePoints.Creates);
    }

    [Fact]
    public async Task A_steps_raw_output_comes_in_bounded_pieces_and_is_cut_at_the_per_step_cap()
    {
        async Task<List<BrokerPlanFrames.Parsed>> Run(string output)
        {
            var k = new PlanKit();
            k.Runner.Run = (_, _) => Task.FromResult(new CommandRunResult(CommandRunState.Done, 0, output, false, null));
            var (running, host) = await k.Start(PlanKit.Plan(restorePoint: false, steps: [PlanKit.Admin1]).ToJson());
            await host.WaitFor("ready");
            await host.Next(1);
            await host.WaitFor("end", 1);
            await host.Done();
            await running.WaitAsync(TimeSpan.FromSeconds(30));
            var frames = await host.Frames();
            Gapless(frames);
            return frames;
        }
        var text = string.Concat(Enumerable.Range(0, 4000).Select(i => "line " + i + "\n"));
        var some = await Run(text);
        Assert.All(some.Where(f => f.Kind == "output"), f => Assert.InRange(f.Text!.Length, 1, BrokerPlanFrames.MaxOutputChars));
        Assert.Equal(text, string.Concat(some.Where(f => f.Kind == "output").Select(f => f.Text)));
        Assert.False(some.Single(f => f.Kind == "end").Truncated);

        var big = await Run(new string('x', BrokerPlanFrames.MaxStepOutputChars + 100));
        Assert.Equal(BrokerPlanFrames.MaxStepOutputChars, big.Where(f => f.Kind == "output").Sum(f => f.Text!.Length));
        Assert.True(big.Single(f => f.Kind == "end").Truncated);
    }

    [Fact]
    public async Task A_step_whose_record_cannot_be_written_does_not_start()
    {
        var k = new PlanKit();
        k.Journal.FailStep = true;
        var (running, host) = await k.Start(PlanKit.Plan().ToJson());
        await host.WaitFor("ready");
        await host.Next(0);
        var rp = await host.WaitFor("end", 0);
        Assert.Equal(("not_started", "journal_failed"), (rp.State, rp.Code));
        await host.Done();
        await running.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(0, k.RestorePoints.Creates);
        Assert.Empty(k.Runner.Runs);
    }

    // ---------------------------------------------------------------- the wire

    [Fact]
    public void The_plan_and_its_frames_parse_strictly()
    {
        var ok = PlanKit.Plan().ToJson();
        var parsed = BrokerPlanRequest.Parse(ok)!;
        Assert.Equal(PlanKit.Plan().ApprovalHash, parsed.ComputeApprovalHash());
        Assert.Equal(PlanKit.ApprovedAt, parsed.ApprovedAt);

        JsonObject Tampered(Action<JsonObject> change)
        {
            var c = (JsonObject)ok.DeepClone();
            change(c);
            return c;
        }
        Assert.Null(BrokerPlanRequest.Parse(Tampered(o => o["version"] = 2)));
        Assert.Null(BrokerPlanRequest.Parse(Tampered(o => o.Remove("folder"))));
        Assert.Null(BrokerPlanRequest.Parse(Tampered(o => o["planHash"] = "not-a-hash")));
        Assert.Null(BrokerPlanRequest.Parse(Tampered(o => o["folder"] = "C:\\x\u202Ey")));
        Assert.Null(BrokerPlanRequest.Parse(Tampered(o => o["steps"] = new JsonArray())));
        Assert.Null(BrokerPlanRequest.Parse(Tampered(o => o["steps"]![0]!["extra"] = 1)));
        Assert.Null(BrokerPlanRequest.Parse(Tampered(o => o["steps"]![0]!["n"] = 21)));
        Assert.Null(BrokerPlanRequest.Parse(Tampered(o => o["steps"]![1]!["n"] = 1))); // out of order
        Assert.Null(BrokerPlanRequest.Parse(Tampered(o => o["steps"]![0]!["tags"] = new JsonArray("service", "service"))));
        Assert.Null(BrokerPlanRequest.Parse(Tampered(o => o["steps"]![0]!["tags"] = new JsonArray("madeUp"))));
        Assert.Null(BrokerPlanRequest.Parse(Tampered(o => o["steps"]![0]!["tier"] = "fine")));
        Assert.Null(BrokerPlanRequest.Parse(Tampered(o => o["steps"]![0]!["title"] = "")));
        Assert.Null(BrokerPlanRequest.Parse(Tampered(o => o["steps"]![0]!["command"] = "Stop-Service\u0000 x")));
        Assert.Null(BrokerPlanRequest.Parse(Tampered(o => o["steps"]![3]!["admin"] = true))); // an administrator ready-made change
        Assert.Null(BrokerPlanRequest.Parse(Tampered(o => o["steps"]![3]!["command"] = "x")));
        Assert.Null(BrokerPlanRequest.Parse(Tampered(o => o["steps"]![0]!["kind"] = "script")));

        var n = Kit.Nonce();
        Assert.Equal(("next", 0), BrokerPlanCommands.Parse(BrokerPlanCommands.Next(n, 0), n));
        Assert.Equal(("continue", 3), BrokerPlanCommands.Parse(BrokerPlanCommands.Continue(n, 3), n));
        Assert.Equal(("done", 0), BrokerPlanCommands.Parse(BrokerPlanCommands.Done(n), n));
        Assert.Equal(("stop", 0), BrokerPlanCommands.Parse(BrokerStop.ToJson(n), n));
        Assert.Null(BrokerPlanCommands.Parse(BrokerPlanCommands.Next(Kit.Nonce('b'), 1), n));
        Assert.Null(BrokerPlanCommands.Parse(BrokerPlanCommands.Continue(n, 0), n)); // the restore point never pauses
        Assert.Null(BrokerPlanCommands.Parse(BrokerPlanCommands.Next(n, 21), n));
        var extraNext = BrokerPlanCommands.Next(n, 1);
        extraNext["command"] = "x";
        Assert.Null(BrokerPlanCommands.Parse(extraNext, n));

        Assert.Null(BrokerPlanFrames.Parse(BrokerPlanFrames.Ready(Kit.Nonce('b'), 1), n));
        Assert.Null(BrokerPlanFrames.Parse(BrokerPlanFrames.Ready(n, 0), n));
        Assert.Null(BrokerPlanFrames.Parse(BrokerPlanFrames.End(n, 2, "verified", null), n));
        Assert.Null(BrokerPlanFrames.Parse(BrokerPlanFrames.End(n, 2, "complete", "Not A Code"), n));
        Assert.Null(BrokerPlanFrames.Parse(BrokerPlanFrames.StepEnd(n, 2, 1, "lost", null, null, false, [], null), n)); // lost is the host's word
        var end = BrokerPlanFrames.Parse(BrokerPlanFrames.StepEnd(n, 2, 0, "done", null, null, false, [], ("reused", PlanKit.ApprovedAt)), n)!;
        Assert.Equal(("end", "reused", (DateTimeOffset?)PlanKit.ApprovedAt), (end.Kind, end.RestorePoint!.Value.Result, end.RestorePoint.Value.At));
        var output = BrokerPlanFrames.StepOutput(n, 3, 1, new string('y', BrokerPlanFrames.MaxOutputChars + 5));
        Assert.Equal(BrokerPlanFrames.MaxOutputChars, BrokerPlanFrames.Parse(output, n)!.Text!.Length); // clipped when made
    }

    // ---------------------------------------------------------------- final S item 4: the whole plan in order, in the helper

    /// <summary>A plain command's parse as the 5.1 emitter writes it (bare words; "-X" a parameter), built by hand: no PowerShell.</summary>
    internal static PsParse Simple(params string[] words)
    {
        var elements = new JsonArray([.. words.Skip(1).Select(w => (JsonNode?)(w.StartsWith('-')
            ? new JsonObject { ["t"] = "parameter", ["name"] = w[1..], ["text"] = w, ["arg"] = null }
            : w.StartsWith('$') ? new JsonObject { ["t"] = "variable", ["path"] = w[1..], ["drive"] = null, ["unscoped"] = true, ["splatted"] = false }
            : new JsonObject { ["t"] = "string", ["kind"] = "BareWord", ["value"] = w }))]);
        var command = new JsonObject
        {
            ["t"] = "command", ["op"] = "Unknown", ["name"] = new JsonObject { ["t"] = "string", ["kind"] = "BareWord", ["value"] = words[0] },
            ["elements"] = elements, ["redirections"] = new JsonArray(),
        };
        var ast = new JsonObject
        {
            ["v"] = 1, ["statements"] = new JsonArray(new JsonObject { ["t"] = "pipeline", ["elements"] = new JsonArray(command) }), ["errors"] = new JsonArray(),
            ["requirements"] = false, ["usings"] = 0, ["paramBlock"] = false, ["namedBlocks"] = false, ["traps"] = false, ["truncated"] = false,
        };
        var parse = PsParse.FromJson(ast.ToJsonString());
        Assert.NotNull(parse.Ast);
        return parse;
    }

    private const string MakeJunction = @"New-Item -ItemType Junction -Path .\j -Value C:\Windows";
    private const string DeleteThrough = @"Remove-Item .\j\win.ini -Force";
    private const string GoToWindows = @"Set-Location C:\Windows";
    private const string DeleteSystem32 = @"Remove-Item System32 -Recurse";
    private const string DangerAlone = @"Remove-Item $q -Recurse";

    /// <summary>The helper's real guard and a parser of fixture lines: a joined text is its lines' statements in order, as
    /// the real parser reads lines joined by a line break.</summary>
    private static (PlanKit Kit, BrokerPlanRequest Plan) RealGuardPlan(params (string Command, bool Admin)[] steps)
    {
        var lines = new Dictionary<string, PsParse>(StringComparer.Ordinal)
        {
            [MakeJunction] = Simple("New-Item", "-ItemType", "Junction", "-Path", @".\j", "-Value", @"C:\Windows"),
            [DeleteThrough] = Simple("Remove-Item", @".\j\win.ini", "-Force"),
            [PlanKit.StopSpooler] = Simple("Stop-Service", "-Name", "Spooler"),
            ["ipconfig /all"] = Simple("ipconfig", "/all"),
            [GoToWindows] = Simple("Set-Location", @"C:\Windows"),
            [DeleteSystem32] = Simple("Remove-Item", "System32", "-Recurse"),
            [DangerAlone] = Simple("Remove-Item", "$q", "-Recurse"),
        };
        var k = new PlanKit();
        k.Parser.Parse = text =>
        {
            var parts = text.Split('\n').Select(l => lines.TryGetValue(l, out var p) ? p : null).ToList();
            if (parts.Any(p => p is null)) return PsParse.Unavailable;
            return new PsParse(parts[0]!.Ast! with { Statements = [.. parts.SelectMany(p => p!.Ast!.Statements)] }, []);
        };
        var guard = new StepGuard();
        k.Tune = o => o with { Guard = guard };
        // Each step as the host would send it: the same guard's own answer for it alone (the helper re-checks exactly that).
        var ctx = new ClassifyContext(CommandManifest.Default, null, () => DateTimeOffset.UnixEpoch);
        var n = 0;
        var sent = steps.Select(s =>
        {
            var view = StepGuardView.Combine(guard.Assess(s.Command, lines[s.Command], ctx), null);
            Assert.True(view.Worst is StepTier.Allowed or StepTier.Danger, s.Command + " alone: " + view.Tier);
            return new BrokerPlanStep(++n, "command", s.Admin, "Step " + n, "", s.Command, null, null, view.Tags, view.Tier, "no", view.Programs);
        }).ToList();
        return (k, PlanKit.Plan(restorePoint: false, steps: sent, guard: StepGuard.CurrentVersion));
    }

    /// <summary>The plan as an honest host sends it: each command step's own tier and tags with the raise the steps read in
    /// order give (PlanSequence over the same guard and texts, as ActionService does).</summary>
    private static async Task<BrokerPlanRequest> Raised(PlanKit k, BrokerPlanRequest plan)
    {
        await using var session = (await k.Parser.OpenAsync(CancellationToken.None))!;
        var read = await PlanSequence.ReadAsync(new StepGuard(), session,
            [.. plan.Steps.Select(s => new SequenceStep(s.N, s.Command!, s.Tier, s.Tags))], CancellationToken.None);
        Assert.Null(read.Blocked);
        var steps = plan.Steps.Select(s => read.Raised.TryGetValue(s.N, out var r) ? s with { Tier = r.Tier, Tags = r.Tags } : s).ToList();
        var raised = plan with { Steps = steps };
        return raised with { ApprovalHash = raised.ComputeApprovalHash() };
    }

    [Fact]
    public async Task The_helper_reads_the_plan_it_shows_in_order_and_shows_a_delete_through_a_link_raised_to_danger()
    {
        // Each alone passes the helper's own check: a junction in the step's folder, then a delete in the step's folder.
        var (k, own) = RealGuardPlan((MakeJunction, true), (DeleteThrough, true));
        Assert.Equal("allowed", own.Steps[1].Tier);
        Assert.DoesNotContain(StepTags.Danger, own.Steps[1].Tags);
        // Read in order, step 2 deletes through the link: the host sends it raised (danger, unknownTarget) and the helper,
        // deriving the same with its own guard, shows it so: the danger badge and red line in its own window.
        var plan = await Raised(k, own);
        Assert.Equal("danger", plan.Steps[1].Tier);
        k.Window.Run = false;
        var (_, frames) = await k.Refused(plan.ToJson());
        Assert.Equal("declined:broker_cancelled", EndOf(frames));
        var shown = Assert.Single(k.Window.Shown).Steps[1];
        Assert.True(shown.Danger);
        Assert.Contains((StepBadgeWords.RedWord(StepTags.Danger), true), shown.Badges);
        Assert.Contains(MakeJunction + "\n" + DeleteThrough, k.Parser.Parsed);
        Assert.Empty(k.Runner.Runs);

        // The link made by a user step (the host runs it) counts the same: the administrator step after it is raised.
        var (k2, own2) = RealGuardPlan((MakeJunction, false), (DeleteThrough, true));
        var plan2 = await Raised(k2, own2);
        Assert.Equal("danger", plan2.Steps[1].Tier);
        k2.Window.Run = false;
        Assert.Equal("declined:broker_cancelled", EndOf((await k2.Refused(plan2.ToJson())).Frames));
        Assert.True(Assert.Single(k2.Window.Shown).Steps[1].Danger);
    }

    [Fact]
    public async Task The_helper_refuses_a_plan_whose_raised_badges_differ_from_its_own_reading()
    {
        // A host that sends the step's own badges (not raised), or a raise the helper doesn't find: plan_mismatch, no window.
        var (k, own) = RealGuardPlan((MakeJunction, true), (DeleteThrough, true));
        var (result, frames) = await k.Refused(own.ToJson());
        Assert.Equal("refused:plan_mismatch", EndOf(frames));
        Assert.Equal(("plan_mismatch", false), (result.Code, result.Wrote));
        Assert.Empty(k.Window.Shown);
        Assert.Empty(k.Runner.Runs);
        Assert.Empty(k.Journal.Records);
        Assert.Equal(k.Parser.Opened, k.Parser.Closed);

        var (k2, own2) = RealGuardPlan((DeleteThrough, true), (MakeJunction, true)); // the delete first: nothing to raise
        var invented = own2 with { Steps = [own2.Steps[0] with { Tier = "danger", Tags = [.. own2.Steps[0].Tags, StepTags.Danger] }, own2.Steps[1]] };
        invented = invented with { ApprovalHash = invented.ComputeApprovalHash() };
        Assert.Equal("refused:plan_mismatch", EndOf((await k2.Refused(invented.ToJson())).Frames));

        // Read in order, a step that becomes blocked by target refuses the plan: a cd, then a relative recursive delete.
        var (k3, own3) = RealGuardPlan((GoToWindows, true), (DeleteSystem32, true));
        Assert.Equal("refused:blocked_in_sequence", EndOf((await k3.Refused(own3.ToJson())).Frames));
        Assert.Empty(k3.Window.Shown);
    }

    [Fact]
    public async Task Host_and_helper_read_a_plan_in_order_with_the_same_code_and_get_the_same_answer()
    {
        // PlanSequence is the one reading: the step, and what it is raised to, from the same guard over the same texts. An
        // unrelated danger step first (its own unknown target) doesn't hide it.
        var (k, plan) = RealGuardPlan((DangerAlone, true), (MakeJunction, true), (DeleteThrough, true));
        Assert.Equal("danger", plan.Steps[0].Tier);
        var steps = plan.Steps.Select(s => new SequenceStep(s.N, s.Command!, s.Tier, s.Tags)).ToList();
        await using var session = (await k.Parser.OpenAsync(CancellationToken.None))!;
        var read = await PlanSequence.ReadAsync(new StepGuard(), session, steps, CancellationToken.None);
        Assert.Null(read.Blocked);
        var raise = Assert.Single(read.Raised);
        Assert.Equal((3, "danger"), (raise.Key, raise.Value.Tier));
        Assert.Equal([.. plan.Steps[2].Tags, StepTags.Danger], raise.Value.Tags);
    }
}
