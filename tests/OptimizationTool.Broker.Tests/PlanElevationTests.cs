using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json.Nodes;
using OptimizationTool.Engine.Commands;
using OptimizationTool.Host.Elevation;
using OptimizationTool.Windows.Actions.Broker;

namespace OptimizationTool.Broker.Tests;

/// <summary>
/// §21 phase 3 part H, the host side of the helper's plan session (BrokerElevation.Plan.cs), over a real unelevated local
/// pipe with a fake launcher and a scripted fake helper. Nothing is elevated, nothing runs, no UAC.
/// </summary>
public sealed class PlanElevationTests
{
    private static readonly string Self = Environment.ProcessPath!;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private sealed class FakeProcess : IBrokerProcess
    {
        public readonly TaskCompletionSource Exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool HasExited => Exit.Task.IsCompleted;
        public Task WaitForExitAsync() => Exit.Task;
        public int? ExitCode => 0;
        public void Dispose() { }
    }

    /// <summary>One scripted helper per launch; its process exits after its script and, when set, after <see cref="Linger"/>.</summary>
    private sealed class FakeLauncher(Func<Helper, Task> script, bool cancel = false) : IBrokerLauncher
    {
        private int _launches;
        public int Launches => Volatile.Read(ref _launches);
        public TaskCompletionSource? Linger { get; set; }

        public BrokerLaunch Launch(string brokerPath, string arguments)
        {
            Interlocked.Increment(ref _launches);
            if (cancel) return new BrokerLaunch(false, true, 0);
            var parsed = BrokerArgs.Parse(arguments.Split(' '))!;
            var process = new FakeProcess();
            var linger = Linger;
            _ = Task.Run(async () =>
            {
                try
                {
                    using var pipe = new NamedPipeClientStream(".", parsed.Pipe, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
                    await pipe.ConnectAsync(5000);
                    await script(new Helper(pipe, parsed.Nonce));
                }
                catch (Exception) { /* a helper that dies */ }
                finally
                {
                    if (linger is not null) await linger.Task;
                    process.Exit.TrySetResult();
                }
            });
            return new BrokerLaunch(true, false, (uint)Environment.ProcessId, Process: process);
        }
    }

    /// <summary>The fake helper's side of the pipe: the plan it was sent, frames it writes (seq counted), frames it reads.</summary>
    private sealed class Helper(NamedPipeClientStream pipe, string nonce)
    {
        public string Nonce => nonce;
        public int Seq;

        public async Task<BrokerPlanRequest> PlanAsync()
        {
            var plan = BrokerPlanRequest.Parse(await BrokerProtocol.ReadAsync(pipe, CancellationToken.None));
            Assert.NotNull(plan);
            Assert.Equal(nonce, plan.Nonce);
            return plan;
        }

        /// <summary>The next host frame: (next | continue | done | stop, n); null for anything else or a closed pipe.</summary>
        public async Task<(string Kind, int N)?> NextAsync()
        {
            try { return BrokerPlanCommands.Parse(await BrokerProtocol.ReadAsync(pipe, CancellationToken.None), nonce); }
            catch (Exception ex) when (ex is IOException or InvalidDataException) { return null; }
        }

        public Task Send(JsonObject frame) => BrokerProtocol.WriteAsync(pipe, frame, CancellationToken.None);

        public Task Ready() => Send(BrokerPlanFrames.Ready(nonce, ++Seq));
        public Task Started(int n) => Send(BrokerPlanFrames.StepStarted(nonce, ++Seq, n));
        public Task Output(int n, string text) => Send(BrokerPlanFrames.StepOutput(nonce, ++Seq, n, text));

        public Task End(int n, string state, int? exit = null, string? code = null, (string, DateTimeOffset?)? rp = null) =>
            Send(BrokerPlanFrames.StepEnd(nonce, ++Seq, n, state, exit, code, false, [], rp));

        public Task SessionEnd(string state, string? code = null) => Send(BrokerPlanFrames.End(nonce, ++Seq, state, code));
    }

    private static AdminPlanRequest Request(bool restorePoint = true, IReadOnlyList<BrokerPlanStep>? steps = null)
    {
        var p = PlanKit.Plan(restorePoint, steps);
        return new AdminPlanRequest(p.PlanId, p.OperationId, p.PlanHash, p.ApprovalHash, p.GuardVersion, p.ApprovedAt, p.Folder, p.RestorePoint,
            [.. p.Steps.Select(s => new AdminPlanStep(s.N, s.Kind, s.Admin, s.Title, s.What, s.Command, s.UndoCommand, s.ContentHash, s.Tags, s.Tier, s.Undo, s.Programs))]);
    }

    private static BrokerElevation Elevation(FakeLauncher launcher) =>
        new(Self, launcher, TimeSpan.FromSeconds(10))
        {
            LifetimeBoundOverride = TimeSpan.FromMinutes(5), PlanOpenWait = Wait, PlanFrameWait = Wait, PlanEndWait = TimeSpan.FromSeconds(5),
            ExitWait = TimeSpan.FromSeconds(1),
        };

    private static readonly AdminStepPause NoPause = (_, _) => Task.FromResult(false);

    private static (string, string?) Pair(AdminStepResult r) => (r.State, r.Code);

    private static (IAdminPlanSession?, string?) Pair(AdminPlanOpen o) => (o.Session, o.Code);

    /// <summary>A helper that answers ready, then runs every plan_next as started, one output line, done; plan_done ends it.</summary>
    private static Func<Helper, Task> WellBehaved(TaskCompletionSource<bool>? doneSeen = null) => async h =>
    {
        await h.PlanAsync();
        await h.Ready();
        while (await h.NextAsync() is { } cmd)
        {
            switch (cmd.Kind)
            {
                case "next":
                    await h.Started(cmd.N);
                    if (cmd.N == 0) await h.End(0, "done", rp: ("created", new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero)));
                    else
                    {
                        await h.Output(cmd.N, "step " + cmd.N + "\n");
                        await h.End(cmd.N, "done", 0);
                    }
                    break;
                case "done":
                    doneSeen?.TrySetResult(true);
                    await h.SessionEnd("complete");
                    return;
                default:
                    return;
            }
        }
    };

    [Fact]
    public async Task The_session_opens_on_plan_ready_runs_each_step_asked_for_and_sends_plan_done_when_it_ends()
    {
        var doneSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var launcher = new FakeLauncher(WellBehaved(doneSeen));
        var open = await Elevation(launcher).OpenAsync(Request(), CancellationToken.None);
        Assert.Null(open.Code);
        var session = Assert.IsAssignableFrom<IAdminPlanSession>(open.Session);

        var rp = await session.RunAsync(0, NoPause, CancellationToken.None);
        Assert.Equal(("done", "created"), (rp.State, rp.RestorePoint?.Result));
        var one = await session.RunAsync(1, NoPause, CancellationToken.None);
        Assert.Equal(("done", 0, "step 1\n"), (one.State, one.ExitCode, one.Output));
        Assert.Null(one.RestorePoint);
        var three = await session.RunAsync(3, NoPause, CancellationToken.None);
        Assert.Equal(("done", (int?)0), (three.State, three.ExitCode));

        await session.DisposeAsync();
        Assert.True(await doneSeen.Task.WaitAsync(Wait));
        await session.Ended.WaitAsync(Wait);
        Assert.Equal(1, launcher.Launches);
        // Once ended, a further step is not started (the session's end code).
        Assert.Equal(("not_started", "complete"), Pair(await session.RunAsync(5, NoPause, CancellationToken.None)));
    }

    [Theory]
    [InlineData("refused", "hash_mismatch", "hash_mismatch")]
    [InlineData("refused", "folder_untrusted", "folder_untrusted")]
    [InlineData("declined", null, "broker_cancelled")]
    [InlineData("timeout", null, "timeout")]
    public async Task The_helpers_refusal_before_ready_is_the_open_code_and_nothing_ran(string state, string? code, string expected)
    {
        var launcher = new FakeLauncher(async h =>
        {
            await h.PlanAsync();
            await h.SessionEnd(state, code);
        });
        var open = await Elevation(launcher).OpenAsync(Request(), CancellationToken.None);
        Assert.Null(open.Session);
        Assert.Equal(expected, open.Code);
        Assert.NotNull(open.Ended);
        await open.Ended!.WaitAsync(Wait);
    }

    [Fact]
    public async Task Uac_cancelled_opens_nothing()
    {
        var launcher = new FakeLauncher(_ => Task.CompletedTask, cancel: true);
        var open = await Elevation(launcher).OpenAsync(Request(), CancellationToken.None);
        Assert.Equal((null, "uac_cancelled"), Pair(open));
        Assert.Null(open.Ended);
    }

    [Fact]
    public async Task A_ready_frame_out_of_sequence_does_not_open()
    {
        var launcher = new FakeLauncher(async h =>
        {
            await h.PlanAsync();
            h.Seq++; // ready as seq 2: a gap
            await h.Ready();
            await h.NextAsync();
        });
        var open = await Elevation(launcher).OpenAsync(Request(), CancellationToken.None);
        Assert.Equal((null, "bad_response"), Pair(open));
    }

    [Theory]
    [InlineData("gap_at_started")]
    [InlineData("gap_at_output")]
    [InlineData("other_step")]
    [InlineData("output_before_started")]
    [InlineData("wrong_nonce")]
    public async Task A_gap_or_a_frame_out_of_place_is_lost_and_sends_stop(string kind)
    {
        var stopSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var launcher = new FakeLauncher(async h =>
        {
            await h.PlanAsync();
            await h.Ready();
            Assert.Equal(("next", 1), await h.NextAsync());
            switch (kind)
            {
                case "gap_at_started": h.Seq++; await h.Started(1); break;
                case "gap_at_output": await h.Started(1); h.Seq++; await h.Output(1, "x"); break;
                case "other_step": await h.Started(3); break;
                case "output_before_started": await h.Output(1, "x"); break;
                default: await h.Send(BrokerPlanFrames.StepStarted(new string('f', 64), ++h.Seq, 1)); break;
            }
            if (await h.NextAsync() is ("stop", _)) stopSeen.TrySetResult(true);
        });
        var open = await Elevation(launcher).OpenAsync(Request(), CancellationToken.None);
        await using var session = open.Session!;
        Assert.Equal(("lost", "interrupted"), Pair(await session.RunAsync(1, NoPause, CancellationToken.None)));
        Assert.True(await stopSeen.Task.WaitAsync(Wait));
        // A broken session runs nothing further.
        Assert.Equal(("not_started", "interrupted"), Pair(await session.RunAsync(3, NoPause, CancellationToken.None)));
    }

    [Fact]
    public async Task The_helper_ending_the_session_mid_step_is_lost_and_before_a_start_is_not_started()
    {
        var launcher = new FakeLauncher(async h =>
        {
            await h.PlanAsync();
            await h.Ready();
            await h.NextAsync();
            await h.Started(1);
            await h.SessionEnd("bad_frame", "bad_frame");
        });
        var open = await Elevation(launcher).OpenAsync(Request(), CancellationToken.None);
        await using (var session = open.Session!)
        {
            Assert.Equal(("lost", "bad_frame"), Pair(await session.RunAsync(1, NoPause, CancellationToken.None)));
            Assert.Equal(("not_started", "bad_frame"), Pair(await session.RunAsync(3, NoPause, CancellationToken.None)));
        }

        var before = new FakeLauncher(async h =>
        {
            await h.PlanAsync();
            await h.Ready();
            await h.NextAsync();
            await h.SessionEnd("timeout", "timeout");
        });
        await using var s2 = (await Elevation(before).OpenAsync(Request(), CancellationToken.None)).Session!;
        Assert.Equal(("not_started", "timeout"), Pair(await s2.RunAsync(1, NoPause, CancellationToken.None)));
    }

    [Fact]
    public async Task Stop_during_a_step_sends_stop_and_the_helpers_stopped_end_is_the_result()
    {
        using var stop = new CancellationTokenSource();
        var launcher = new FakeLauncher(async h =>
        {
            await h.PlanAsync();
            await h.Ready();
            await h.NextAsync();
            await h.Started(1);
            stop.Cancel();
            Assert.Equal(("stop", 0), await h.NextAsync());
            await h.End(1, "stopped");
            await h.SessionEnd("stopped");
        });
        var open = await Elevation(launcher).OpenAsync(Request(), CancellationToken.None);
        var session = open.Session!;
        Assert.Equal(("stopped", null), Pair(await session.RunAsync(1, NoPause, stop.Token)));
        // Stop ended the session: no later step is asked for.
        Assert.Equal(("not_started", "stopped"), Pair(await session.RunAsync(3, NoPause, CancellationToken.None)));
        // Ending it reads the helper's plan_end (no plan_done after Stop) without waiting out a write.
        var took = System.Diagnostics.Stopwatch.StartNew();
        await session.DisposeAsync();
        Assert.True(took.Elapsed < TimeSpan.FromSeconds(5), took.Elapsed.ToString());
        await session.Ended.WaitAsync(Wait);
    }

    [Fact]
    public async Task Stop_before_a_step_starts_nothing_and_stop_while_the_window_is_open_reaches_the_helper()
    {
        var launcher = new FakeLauncher(WellBehaved());
        await using (var session = (await Elevation(launcher).OpenAsync(Request(), CancellationToken.None)).Session!)
        {
            using var stopped = new CancellationTokenSource();
            stopped.Cancel();
            Assert.Equal(("not_started", "stopped"), Pair(await session.RunAsync(1, NoPause, stopped.Token)));
        }

        using var stop = new CancellationTokenSource();
        var windowOpen = new FakeLauncher(async h =>
        {
            await h.PlanAsync();
            stop.Cancel();
            Assert.Equal(("stop", 0), await h.NextAsync());
            await h.SessionEnd("stopped");
        });
        var open = await Elevation(windowOpen).OpenAsync(Request(), stop.Token);
        Assert.Equal((null, "stopped"), Pair(open));
    }

    [Fact]
    public async Task The_pause_asks_the_callback_run_anyway_continues_and_stop_skips()
    {
        var sig = new AdminSignature(ProgramSignatureResult.Unsigned, null, "setup.exe");
        var signed = new AdminSignature(ProgramSignatureResult.Signed, "Vendor", "helper.exe");
        Func<Helper, Task> Script(TaskCompletionSource<string> answer) => async h =>
        {
            await h.PlanAsync();
            await h.Ready();
            await h.NextAsync();
            await h.Send(BrokerPlanFrames.StepPaused(h.Nonce, ++h.Seq, 1, sig, [signed, sig]));
            var reply = await h.NextAsync();
            answer.TrySetResult(reply?.Kind ?? "none");
            if (reply is ("continue", 1))
            {
                await h.Started(1);
                await h.End(1, "done", 0);
                await h.NextAsync(); // plan_done
                await h.SessionEnd("complete");
            }
            else
            {
                await h.End(1, "skipped", code: "stopped");
                await h.SessionEnd("stopped");
            }
        };

        // Run it anyway.
        var asked = new List<(AdminSignature, IReadOnlyList<AdminSignature>)>();
        var go = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var session = (await Elevation(new FakeLauncher(Script(go))).OpenAsync(Request(), CancellationToken.None)).Session!)
        {
            var r = await session.RunAsync(1, (s, soFar) => { asked.Add((s, soFar)); return Task.FromResult(true); }, CancellationToken.None);
            Assert.Equal(("done", (int?)0), (r.State, r.ExitCode));
        }
        Assert.Equal("continue", await go.Task.WaitAsync(Wait));
        var (askedSig, askedSoFar) = Assert.Single(asked);
        Assert.Equal(sig, askedSig);
        Assert.Equal([signed, sig], askedSoFar);

        // Stop (and a callback that throws counts as Stop).
        foreach (var pause in new AdminStepPause[] { (_, _) => Task.FromResult(false), (_, _) => throw new InvalidOperationException() })
        {
            var no = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var session = (await Elevation(new FakeLauncher(Script(no))).OpenAsync(Request(), CancellationToken.None)).Session!;
            Assert.Equal(("skipped", "stopped"), Pair(await session.RunAsync(1, pause, CancellationToken.None)));
            Assert.Equal("stop", await no.Task.WaitAsync(Wait));
        }
    }

    [Fact]
    public async Task A_pause_for_the_restore_point_is_out_of_place()
    {
        var launcher = new FakeLauncher(async h =>
        {
            await h.PlanAsync();
            await h.Ready();
            await h.NextAsync();
            await h.Send(BrokerPlanFrames.StepPaused(h.Nonce, ++h.Seq, 0, new AdminSignature(ProgramSignatureResult.Unsigned, null, "x.exe"), []));
            await h.NextAsync();
        });
        var called = false;
        await using var session = (await Elevation(launcher).OpenAsync(Request(), CancellationToken.None)).Session!;
        Assert.Equal(("lost", "interrupted"), Pair(await session.RunAsync(0, (_, _) => { called = true; return Task.FromResult(true); }, CancellationToken.None)));
        Assert.False(called);
    }

    [Fact]
    public async Task The_hosts_own_bad_request_launches_nothing()
    {
        var launcher = new FakeLauncher(WellBehaved());
        var elevation = Elevation(launcher);
        var good = Request();
        foreach (var bad in new[]
        {
            good with { Steps = [.. good.Steps.Where(s => !s.Admin)] },                               // no step needs the helper
            good with { Steps = [] },
            good with { Steps = [good.Steps[1], good.Steps[0]] },                                     // out of order
            good with { Steps = [good.Steps[0] with { N = 21 }] },                                    // past the numbers a plan can name
            good with { Steps = [good.Steps[0] with { Command = "Stop-Service\0 -Name Spooler" }] },   // a forbidden character
            good with { Steps = [good.Steps[0] with { Tier = "maybe" }] },
            good with { Steps = [good.Steps[0], good.Steps[3] with { Admin = true }] },                // an administrator ready-made change
            good with { PlanHash = "not a hash" },
            good with { Folder = "C:\\Temp\\a\nb" },
        })
        {
            var open = await elevation.OpenAsync(bad, CancellationToken.None);
            Assert.Equal((null, "bad_request"), Pair(open));
            Assert.Null(open.Ended);
        }
        Assert.Equal(0, launcher.Launches);
        // The exclusion was never taken: a good plan still opens at once.
        await using var session = (await elevation.OpenAsync(good, CancellationToken.None)).Session!;
        Assert.Equal(1, launcher.Launches);
    }

    [Fact]
    public async Task One_helper_at_a_time_held_for_the_session_and_released_when_its_process_exits()
    {
        var firstLinger = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var launcher = new FakeLauncher(WellBehaved()) { Linger = firstLinger };
        var elevation = Elevation(launcher);
        var first = (await elevation.OpenAsync(Request(), CancellationToken.None)).Session!;
        launcher.Linger = null; // the second helper exits right after its script

        // Held while the session is open: a second plan waits and launches nothing.
        var second = elevation.OpenAsync(Request(), CancellationToken.None);
        await Task.Delay(300);
        Assert.False(second.IsCompleted);
        Assert.Equal(1, launcher.Launches);
        // A Stop while waiting launches nothing.
        using (var stop = new CancellationTokenSource(200))
            Assert.Equal((null, "stopped"), Pair(await elevation.OpenAsync(Request(), stop.Token)));
        Assert.Equal(1, launcher.Launches);

        // Still held after the session ended, until the helper process exits.
        Assert.Equal("done", (await first.RunAsync(1, NoPause, CancellationToken.None)).State);
        await first.DisposeAsync();
        await Task.Delay(300);
        Assert.False(second.IsCompleted);
        Assert.Equal(1, launcher.Launches);

        firstLinger.TrySetResult();
        var opened = await second.WaitAsync(Wait);
        Assert.Null(opened.Code);
        Assert.Equal(2, launcher.Launches);
        await opened.Session!.DisposeAsync();
    }
}
