using System.IO.Pipes;
using System.Security.Principal;
using OptimizationTool.Engine.Commands;
using OptimizationTool.Host.Elevation;
using OptimizationTool.Windows.Actions.Broker;

namespace OptimizationTool.Broker.Tests;

/// <summary>
/// §21 review D4 (C × D joined), and B4 × C3: the host's side (BrokerElevation) and the helper's real plan session
/// (BrokerPlan.cs, every seam faked by <see cref="PlanKit"/>) over a real unelevated local pipe, launched by a fake
/// launcher. The host's pause callback plays the page and ActionService: true = "Run it anyway" on the page (the host
/// sends plan_continue), false = Stop the plan. Nothing is elevated, nothing runs, no window is shown.
/// </summary>
public sealed class RunAnywayPipeTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private sealed class FakeProcess : IBrokerProcess
    {
        public readonly TaskCompletionSource Exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool HasExited => Exit.Task.IsCompleted;
        public Task WaitForExitAsync() => Exit.Task;
        public int? ExitCode => 0;
        public void Dispose() { }
    }

    /// <summary>Each launch connects the kit's REAL helper session to the host's pipe with the launch's nonce.</summary>
    private sealed class HelperLauncher(PlanKit kit) : IBrokerLauncher
    {
        public Task<BrokerResult>? Helper;

        public BrokerLaunch Launch(string brokerPath, string arguments)
        {
            var parsed = BrokerArgs.Parse(arguments.Split(' '))!;
            var process = new FakeProcess();
            Helper = Task.Run(async () =>
            {
                try
                {
                    using var pipe = new NamedPipeClientStream(".", parsed.Pipe, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
                    await pipe.ConnectAsync(5000);
                    return await kit.Session(parsed.Nonce).RunAsync(pipe, Kit.Host, CancellationToken.None);
                }
                finally { process.Exit.TrySetResult(); }
            });
            return new BrokerLaunch(true, false, (uint)Environment.ProcessId, Process: process);
        }
    }

    private static AdminPlanRequest Request(params BrokerPlanStep[] steps) => Request(PlanGuard.V, steps);

    private static AdminPlanRequest Request(string guard, BrokerPlanStep[] steps)
    {
        var p = PlanKit.Plan(restorePoint: false, steps: steps, guard: guard);
        return new AdminPlanRequest(p.PlanId, p.OperationId, p.PlanHash, p.ApprovalHash, p.GuardVersion, p.ApprovedAt, p.Folder, p.RestorePoint,
            [.. p.Steps.Select(s => new AdminPlanStep(s.N, s.Kind, s.Admin, s.Title, s.What, s.Command, s.UndoCommand, s.ContentHash, s.Tags, s.Tier, s.Undo, s.Programs))]);
    }

    private static Task<(IAdminPlanSession Session, HelperLauncher Launcher)> Open(PlanKit kit, params BrokerPlanStep[] steps) => Open(kit, PlanGuard.V, steps);

    private static async Task<(IAdminPlanSession Session, HelperLauncher Launcher)> Open(PlanKit kit, string guard, BrokerPlanStep[] steps)
    {
        var launcher = new HelperLauncher(kit);
        var elevation = new BrokerElevation(Environment.ProcessPath!, launcher, TimeSpan.FromSeconds(10))
        {
            LifetimeBoundOverride = TimeSpan.FromMinutes(5), PlanOpenWait = Wait, PlanFrameWait = Wait, PlanEndWait = TimeSpan.FromSeconds(5),
            ExitWait = TimeSpan.FromSeconds(1),
        };
        var open = await elevation.OpenAsync(Request(guard, steps), CancellationToken.None);
        Assert.Null(open.Code);
        return (Assert.IsAssignableFrom<IAdminPlanSession>(open.Session), launcher);
    }

    [Fact]
    public async Task An_administrator_Run_anyway_is_confirmed_in_the_helpers_window_and_its_Cancel_pauses_the_step_again()
    {
        var kit = new PlanKit();
        kit.RunAnyway.Answers.Enqueue(false); // the helper's window: Cancel the first time, then Run anyway
        var (session, launcher) = await Open(kit, PlanKit.Admin5);
        var pauses = 0;
        var startedAt = -1;
        var pausedAgainBeforeStart = false;
        AdminStepPause pause = (signature, _) =>
        {
            pauses++;
            Assert.Equal(("unsigned", "setup.exe"), (signature.Status, signature.File));
            // The second pause is the helper's Cancel: nothing started, nothing ran, the window was shown once.
            if (pauses == 2) pausedAgainBeforeStart = startedAt < 0 && kit.Runner.Runs.IsEmpty && kit.RunAnyway.Shown.Count == 1;
            return Task.FromResult(true); // the page's Run it anyway (each time)
        };
        var result = await session.RunAsync(5, pause, () => startedAt = pauses, CancellationToken.None).WaitAsync(Wait);
        Assert.Equal(("done", (int?)0), (result.State, result.ExitCode));
        Assert.Equal(2, pauses);
        Assert.True(pausedAgainBeforeStart);
        Assert.Equal(2, startedAt); // started only after the helper's own window said Run anyway
        Assert.Equal(2, kit.RunAnyway.Shown.Count);
        Assert.Single(kit.Runner.Runs);
        Assert.True(kit.Log.Events.LastIndexOf("run-anyway") < kit.Log.Events.IndexOf("run:5"));
        await session.DisposeAsync();
        await launcher.Helper!.WaitAsync(Wait);
        Assert.Equal("end:complete", kit.Journal.Records[^1]);
        Assert.Equal(0, kit.Signatures.Held);
    }

    [Fact]
    public async Task Cancel_in_the_helpers_window_leaves_the_plan_paused_until_Stop_and_nothing_runs()
    {
        var kit = new PlanKit();
        kit.RunAnyway.Answers.Enqueue(false); // Cancel
        var (session, launcher) = await Open(kit, PlanKit.Admin5);
        var pauses = 0;
        var started = false;
        AdminStepPause pause = (_, _) =>
        {
            pauses++;
            // First: the page's Run it anyway. Second (the helper's Cancel): the step is paused again; the user then stops the plan.
            return Task.FromResult(pauses == 1);
        };
        var result = await session.RunAsync(5, pause, () => started = true, CancellationToken.None).WaitAsync(Wait);
        Assert.Equal(("skipped", "stopped"), (result.State, result.Code));
        Assert.Equal(2, pauses);
        Assert.False(started);
        Assert.Single(kit.RunAnyway.Shown);
        Assert.Empty(kit.Runner.Runs);
        await session.DisposeAsync();
        await launcher.Helper!.WaitAsync(Wait);
        Assert.Equal("end:stopped", kit.Journal.Records[^1]);
    }

    // ---------------------------------------------------------------- final S item 1: a host frame while the window is open

    /// <summary>
    /// A host that doesn't follow the rules (it sends its own frames, never through BrokerElevation), over a real local pipe:
    /// plan_step_paused(5), plan_continue(5) opens the helper's window, a second plan_continue(5) arrives while it is open.
    /// That frame is Cancel: the window closes, the step is paused again, and the program never starts.
    /// </summary>
    [Fact]
    public async Task A_second_plan_continue_while_the_helpers_window_is_open_is_Cancel_and_the_program_never_starts()
    {
        var kit = new PlanKit();
        kit.RunAnyway.Hold = new TaskCompletionSource(); // the window stays open until something closes it
        var nonce = Kit.Nonce();
        var name = "optimus-test-" + Guid.NewGuid().ToString("N");
        using var host = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var helper = Task.Run(async () =>
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(5000);
            return await kit.Session(nonce).RunAsync(pipe, Kit.Host, CancellationToken.None);
        });
        await host.WaitForConnectionAsync().WaitAsync(Wait);
        var seen = new List<BrokerPlanFrames.Parsed>();
        async Task<BrokerPlanFrames.Parsed> Read()
        {
            var f = BrokerPlanFrames.Parse(await BrokerProtocol.ReadAsync(host, CancellationToken.None).WaitAsync(Wait), nonce)!;
            seen.Add(f);
            return f;
        }
        async Task ReadUntil(string kind) { while ((await Read()).Kind != kind) { } }

        await BrokerProtocol.WriteAsync(host, PlanKit.Plan(restorePoint: false, steps: [PlanKit.Admin5], nonce: nonce).ToJson(), CancellationToken.None);
        await ReadUntil("ready");
        await BrokerProtocol.WriteAsync(host, BrokerPlanCommands.Next(nonce, 5), CancellationToken.None);
        await ReadUntil("paused");
        await BrokerProtocol.WriteAsync(host, BrokerPlanCommands.Continue(nonce, 5), CancellationToken.None);
        var until = DateTime.UtcNow + Wait;
        while (kit.RunAnyway.Shown.Count == 0 && DateTime.UtcNow < until) await Task.Delay(5);
        Assert.Single(kit.RunAnyway.Shown);
        // The second plan_continue while the window is open: Cancel, never Run anyway.
        await BrokerProtocol.WriteAsync(host, BrokerPlanCommands.Continue(nonce, 5), CancellationToken.None);
        var next = await Read();
        Assert.Equal(("paused", 5), (next.Kind, next.N)); // paused again, not started
        Assert.True(kit.RunAnyway.Cancelled);
        Assert.Empty(kit.Runner.Runs);

        // The plan stays paused until the user stops it: nothing ran.
        await BrokerProtocol.WriteAsync(host, BrokerStop.ToJson(nonce), CancellationToken.None);
        await ReadUntil("session_end");
        var result = await helper.WaitAsync(Wait);
        Assert.Equal("stopped", result.Code);
        Assert.DoesNotContain(seen, f => f.Kind == "started");
        Assert.Equal(("skipped", "stopped"), (seen[^2].State, seen[^2].Code));
        Assert.Empty(kit.Runner.Runs);
        Assert.Single(kit.RunAnyway.Shown);
        Assert.Equal("end:stopped", kit.Journal.Records[^1]);
        Assert.Equal(0, kit.Signatures.Held);
    }

    // ---------------------------------------------------------------- B4 × C3: relative programs in the helper's own folder

    private const string RelativeInstaller = @"& .\setup.exe /S";
    private const string EscapingInstaller = @"& .\sub\..\..\setup.exe /S";

    private static BrokerPlanStep Relative(string command, string program) =>
        new(5, "command", true, "Install the driver", "Runs the vendor's installer.", command, null, null, [StepTags.Program], "allowed", "no", [program]);

    [Fact]
    public async Task A_relative_program_is_checked_in_the_helpers_admin_folder()
    {
        var kit = new PlanKit();
        kit.Guard.Answers[RelativeInstaller] = new(StepTier.Allowed, null, null, [StepTags.Program], true, @".\setup.exe");
        var (session, launcher) = await Open(kit, Relative(RelativeInstaller, @".\setup.exe"));
        var result = await session.RunAsync(5, (_, _) => Task.FromResult(true), CancellationToken.None).WaitAsync(Wait);
        Assert.Equal("done", result.State);
        Assert.Equal([PlanKit.AdminFolder + @"\setup.exe"], kit.Signatures.Opened);
        Assert.Equal("setup.exe", Assert.Single(result.Signatures).File);
        await session.DisposeAsync();
        await launcher.Helper!.WaitAsync(Wait);
    }

    [Fact]
    public async Task A_relative_program_that_does_not_resolve_in_the_folder_never_runs()
    {
        var kit = new PlanKit();
        kit.Guard.Answers[EscapingInstaller] = new(StepTier.Allowed, null, null, [StepTags.Program], true, @".\sub\..\..\setup.exe");
        var (session, launcher) = await Open(kit, Relative(EscapingInstaller, @".\sub\..\..\setup.exe"));
        var result = await session.RunAsync(5, (_, _) => Task.FromResult(true), CancellationToken.None).WaitAsync(Wait);
        Assert.Equal(("not_started", "program_unresolved"), (result.State, result.Code));
        Assert.Empty(kit.Signatures.Opened);
        Assert.Empty(kit.Runner.Runs);
        await session.DisposeAsync();
        await launcher.Helper!.WaitAsync(Wait);
    }

    // ---------------------------------------------------------------- §21 final, R × S: the joined check and the program check agree

    private const string MakeSubJunction = @"New-Item -ItemType Junction -Path .\sub -Value C:\Users\Public";
    private const string RunSubSetup = @".\sub\setup.exe /S";

    /// <summary>
    /// An administrator plan over the real pipe with the helper's REAL guard: step 1 makes <c>.\sub</c> a junction, step 2
    /// runs <c>.\sub\setup.exe</c>. Alone, step 2 is an ordinary program in the step's folder. Read in order (the one
    /// PlanSequence the host and the helper both run), it starts a program through a link: raised to danger. An honest host
    /// sends the raise and the helper shows it; a host that sends step 2's own badges is refused (plan_mismatch) before any
    /// window. When step 2 starts, the helper's program check resolves <c>.\sub\setup.exe</c> in the same folder the step
    /// runs in, with the step's environment; the file isn't there, so the step is program_missing and never runs.
    /// </summary>
    [Fact]
    public async Task FinalJoin_an_administrator_program_run_through_a_junction_an_earlier_step_made_is_raised_alike_and_a_missing_one_never_runs()
    {
        var lines = new Dictionary<string, PsParse>(StringComparer.Ordinal)
        {
            [MakeSubJunction] = PlanSessionTests.Simple("New-Item", "-ItemType", "Junction", "-Path", @".\sub", "-Value", @"C:\Users\Public"),
            [RunSubSetup] = PlanSessionTests.Simple(@".\sub\setup.exe", "/S"),
        };
        PsParse Parse(string text)
        {
            var parts = text.Split('\n').Select(l => lines.TryGetValue(l, out var p) ? p : null).ToList();
            return parts.Any(p => p is null) ? PsParse.Unavailable : new PsParse(parts[0]!.Ast! with { Statements = [.. parts.SelectMany(p => p!.Ast!.Statements)] }, []);
        }
        var guard = new StepGuard();
        PlanKit Kit()
        {
            var k = new PlanKit();
            k.Parser.Parse = Parse;
            k.Tune = o => o with { Guard = guard };
            return k;
        }

        // The host's side: each step alone, then the plan read in order with the same code the helper runs.
        var ctx = new ClassifyContext(CommandManifest.Default, null, () => DateTimeOffset.UnixEpoch);
        var own = new[] { MakeSubJunction, RunSubSetup }.Select((c, i) =>
        {
            var view = StepGuardView.Combine(guard.Assess(c, lines[c], ctx), null);
            return new BrokerPlanStep(i + 1, "command", true, "Step " + (i + 1), "", c, null, null, view.Tags, view.Tier, "no", view.Programs);
        }).ToArray();
        Assert.Equal(("allowed", false), (own[1].Tier, own[1].Tags.Contains(StepTags.Danger)));
        Assert.Equal([@".\sub\setup.exe"], own[1].Programs);
        var hostKit = Kit();
        SequenceResult read;
        await using (var hostSession = (await hostKit.Parser.OpenAsync(CancellationToken.None))!)
            read = await PlanSequence.ReadAsync(guard, hostSession, [.. own.Select(s => new SequenceStep(s.N, s.Command!, s.Tier, s.Tags))], CancellationToken.None);
        Assert.Null(read.Blocked);
        var raise = Assert.Single(read.Raised);
        Assert.Equal((2, "danger"), (raise.Key, raise.Value.Tier));
        Assert.Contains(StepTags.Danger, raise.Value.Tags);
        var raised = new[] { own[0], own[1] with { Tier = raise.Value.Tier, Tags = raise.Value.Tags } };

        // A host that sends step 2 unraised: the helper's own reading differs, refused before any window; nothing ran.
        var refusedKit = Kit();
        var refusedLauncher = new HelperLauncher(refusedKit);
        var elevation = new BrokerElevation(Environment.ProcessPath!, refusedLauncher, TimeSpan.FromSeconds(10))
        {
            LifetimeBoundOverride = TimeSpan.FromMinutes(5), PlanOpenWait = Wait, PlanFrameWait = Wait, PlanEndWait = TimeSpan.FromSeconds(5),
            ExitWait = TimeSpan.FromSeconds(1),
        };
        var refused = await elevation.OpenAsync(Request(StepGuard.CurrentVersion, own), CancellationToken.None);
        Assert.Equal("plan_mismatch", refused.Code);
        Assert.Null(refused.Session);
        await refusedLauncher.Helper!.WaitAsync(Wait);
        Assert.Empty(refusedKit.Window.Shown);
        Assert.Empty(refusedKit.Runner.Runs);
        Assert.Empty(refusedKit.Signatures.Opened);

        // The honest host: the helper derives the same raise and shows step 2 with danger in its own window.
        var kit = Kit();
        kit.Signatures.Present = []; // setup.exe is never there
        var (session, launcher) = await Open(kit, StepGuard.CurrentVersion, raised);
        Assert.True(Assert.Single(kit.Window.Shown).Steps[1].Danger);
        Assert.Contains(MakeSubJunction + "\n" + RunSubSetup, kit.Parser.Parsed);
        var one = await session.RunAsync(1, (_, _) => Task.FromResult(true), CancellationToken.None).WaitAsync(Wait);
        Assert.Equal("done", one.State);
        var two = await session.RunAsync(2, (_, _) => Task.FromResult(true), CancellationToken.None).WaitAsync(Wait);
        Assert.Equal(("not_started", "program_missing"), (two.State, two.Code));
        // Checked where the step runs (the helper's own folder, the same one step 1 ran in), and step 2 never started.
        Assert.Equal([PlanKit.AdminFolder + @"\sub\setup.exe"], kit.Signatures.Opened);
        var run = Assert.Single(kit.Runner.Runs);
        Assert.Equal((1, PlanKit.AdminFolder), (run.N, run.Folder));
        Assert.Equal(0, kit.Signatures.Held);
        await session.DisposeAsync();
        await launcher.Helper!.WaitAsync(Wait);
    }
}
