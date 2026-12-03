using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json.Nodes;
using OptimizationTool.Engine.Actions;
using OptimizationTool.Host.Elevation;
using OptimizationTool.Windows.Actions.Broker;
using OptimizationTool.Windows.Actions.Firewall;

namespace OptimizationTool.Broker.Tests;

/// <summary>
/// Host side of the boundary over a real (unelevated, local) named pipe, with a fake launcher standing in for UAC
/// and a scripted fake broker. Nothing is elevated and the firewall is never touched.
/// </summary>
public sealed class BrokerElevationTests
{
    private static readonly string Self = Environment.ProcessPath!; // the "broker" image the fake client really runs as

    private static ElevatedStep Firewall(int n = 1) =>
        new(n, FirewallPlan.ActionId, FirewallPlan.HandlerVersion, FirewallPlan.Target(), FirewallPlan.State(false, false), FirewallPlan.State(true, true), null);

    private static ElevatedRequest Request(params ElevatedStep[] steps) => new("plan-1", "hash-1", steps.Length == 0 ? [Firewall()] : steps);

    /// <summary>The launched broker process as the host sees it: exits when <see cref="Exit"/> completes.</summary>
    private sealed class FakeProcess : IBrokerProcess
    {
        public readonly TaskCompletionSource Exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Disposed;
        public int? Code;
        public bool HasExited => Exit.Task.IsCompleted;
        public Task WaitForExitAsync() => Exit.Task;
        public int? ExitCode => Code;
        public void Dispose() => Disposed = true;
    }

    /// <summary>
    /// Connects to the host's pipe like the broker would and runs the script. Its fake process exits when the script ends
    /// and, when <see cref="Linger"/> is set, only once that completes too (a broker still writing after the pipe is gone).
    /// <paramref name="handle"/> false: Windows reported a start but gave no process handle.
    /// </summary>
    private sealed class FakeLauncher(Func<NamedPipeClientStream, string, Task>? script, bool cancel = false, bool handle = true) : IBrokerLauncher
    {
        public string? Arguments { get; private set; }
        public Task? Running { get; private set; }
        public int Launches { get; private set; }
        public FakeProcess? Process { get; private set; }
        public TaskCompletionSource? Linger { get; init; }
        /// <summary>The fake helper's exit code (BrokerExit), read by the host once it exited.</summary>
        public int? ExitCode { get; init; }

        public BrokerLaunch Launch(string brokerPath, string arguments)
        {
            Launches++;
            Arguments = arguments;
            if (cancel) return new BrokerLaunch(false, true, 0);
            var parts = arguments.Split(' ');
            var parsed = BrokerArgs.Parse(parts) ?? throw new InvalidOperationException("bad args");
            var process = handle ? new FakeProcess { Code = ExitCode } : null;
            Process = process;
            if (script is not null)
                Running = Task.Run(async () =>
                {
                    try
                    {
                        using var pipe = new NamedPipeClientStream(".", parsed.Pipe, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
                        await pipe.ConnectAsync(5000);
                        await script(pipe, parsed.Nonce);
                    }
                    finally
                    {
                        if (Linger is not null) await Linger.Task;
                        process?.Exit.TrySetResult();
                    }
                });
            else process?.Exit.TrySetResult();
            return new BrokerLaunch(true, false, (uint)Environment.ProcessId, Process: process);
        }
    }

    // ---------------------------------------------------------------- the session ends with the broker process (m9 §13 R2)

    [Theory]
    [InlineData("pipe_loss")]
    [InlineData("timeout")]
    [InlineData("bad_frame")]
    public async Task After_a_transport_failure_the_session_ends_only_when_the_broker_process_exits(string kind)
    {
        var linger = new TaskCompletionSource();
        var launcher = new FakeLauncher(async (p, n) =>
        {
            await BrokerProtocol.ReadAsync(p, CancellationToken.None);
            switch (kind)
            {
                case "pipe_loss": p.Dispose(); break;
                case "timeout": await Task.Delay(1500); break;
                default: await BrokerProtocol.WriteAsync(p, new JsonObject { ["nonce"] = n, ["what"] = "not a response" }, CancellationToken.None); break;
            }
        }) { Linger = linger };
        var e = new BrokerElevation(Self, launcher, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(400));
        var result = await e.RunAsync(Request(), CancellationToken.None, CancellationToken.None);
        Assert.Equal("indeterminate", result.Steps[0].Outcome.State);
        Assert.True(result.Dispatched);
        var ended = result.Ended!;
        await Task.Delay(300);
        Assert.False(ended.IsCompleted); // the pipe is gone, the broker may still be writing
        Assert.False(launcher.Process!.Disposed);
        linger.SetResult();
        await ended.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(launcher.Process.Disposed); // the handle is closed only after the process ended
    }

    [Fact]
    public async Task A_clean_answer_also_ends_with_the_process_and_a_refusal_before_sending_ends_at_once()
    {
        var linger = new TaskCompletionSource();
        var launcher = new FakeLauncher((p, n) => Answer(p, n, "verified")) { Linger = linger };
        var result = await new BrokerElevation(Self, launcher, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10))
            .RunAsync(Request(), CancellationToken.None, CancellationToken.None);
        Assert.Equal("verified", result.Steps[0].Outcome.State);
        await Task.Delay(100);
        Assert.False(result.Ended!.IsCompleted);
        linger.SetResult();
        await result.Ended.WaitAsync(TimeSpan.FromSeconds(10));

        // Nothing was sent (no connection): nothing to wait for, and the handle is closed.
        var silent = new FakeLauncher(null);
        var none = await new BrokerElevation(Self, silent, TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(1))
            .RunAsync(Request(), CancellationToken.None, CancellationToken.None);
        Assert.False(none.Dispatched);
        Assert.True(none.Ended is null || none.Ended.IsCompleted);
        Assert.True(silent.Process!.Disposed);
    }

    [Fact]
    public async Task Without_a_process_handle_the_session_never_counts_as_ended()
    {
        var launcher = new FakeLauncher(async (p, _) => { await BrokerProtocol.ReadAsync(p, CancellationToken.None); p.Dispose(); }, handle: false);
        var result = await new BrokerElevation(Self, launcher, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2))
            .RunAsync(Request(), CancellationToken.None, CancellationToken.None);
        await launcher.Running!;
        Assert.Equal("indeterminate", result.Steps[0].Outcome.State);
        await Task.Delay(300);
        Assert.False(result.Ended!.IsCompleted); // termination can't be established: held until the host restarts
    }

    /// <summary>A scripted broker: reads the v2 request, checks every hash, answers each step with the given state.</summary>
    private static async Task<BrokerRequest> Answer(NamedPipeClientStream pipe, string nonce, string state, bool echoNonce = true)
    {
        var req = BrokerRequest.Parse(await BrokerProtocol.ReadAsync(pipe, CancellationToken.None))!;
        Assert.Equal(nonce, req.Nonce);
        foreach (var s in req.Steps) Assert.Equal(BrokerContent.Hash(s.ActionId, s.HandlerVersion, s.Target, s.Before, s.After, s.Parameters), s.ContentHash);
        var response = new BrokerResponse(echoNonce ? nonce : new string('f', 64),
            [.. req.Steps.Select(s => new BrokerStepOutcome(s.N, state, FirewallPlan.State(true, true), "done"))], "rcpt-0000000000000001");
        await BrokerProtocol.WriteAsync(pipe, response.ToJson(), CancellationToken.None);
        return req;
    }

    [Fact]
    public async Task Verified_answer_maps_per_step_with_the_brokers_receipt()
    {
        var launcher = new FakeLauncher((p, n) => Answer(p, n, "verified"));
        var e = new BrokerElevation(Self, launcher, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        var result = await e.RunAsync(Request(), CancellationToken.None, CancellationToken.None);
        Assert.Equal("verified", Assert.Single(result.Steps).Outcome.State);
        Assert.Equal("rcpt-0000000000000001", result.ReceiptId);
        Assert.True(result.Dispatched);
        Assert.Matches("^--pipe OptimizationTool\\.Broker\\.[0-9a-f]{32} --nonce [0-9a-f]{64}$", launcher.Arguments);
        await launcher.Running!;
    }

    [Fact]
    public async Task Progress_frames_of_a_long_step_reach_the_caller_and_bad_ones_are_dropped()
    {
        var launcher = new FakeLauncher(async (p, n) =>
        {
            var req = BrokerRequest.Parse(await BrokerProtocol.ReadAsync(p, CancellationToken.None))!;
            await BrokerProtocol.WriteAsync(p, BrokerProgress.ToJson(n, 1, "Checking Windows files · 10%"), CancellationToken.None);
            await BrokerProtocol.WriteAsync(p, BrokerProgress.ToJson(new string('f', 64), 1, "other session"), CancellationToken.None); // another nonce
            await BrokerProtocol.WriteAsync(p, BrokerProgress.ToJson(n, 5, "a step not sent"), CancellationToken.None);
            await BrokerProtocol.WriteAsync(p, BrokerProgress.ToJson(n, 1, "Checking Windows files · 80%"), CancellationToken.None);
            var answer = new BrokerResponse(n, [.. req.Steps.Select(s => new BrokerStepOutcome(s.N, "completed", new JsonObject { ["result"] = "no_violations" }, "done"))], "rcpt-0000000000000002");
            await BrokerProtocol.WriteAsync(p, answer.ToJson(), CancellationToken.None);
        });
        var seen = new List<(int, string)>();
        var e = new BrokerElevation(Self, launcher, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        var step = new ElevatedStep(1, "repair.sfc", "1.0.0", new JsonObject { ["type"] = "repair", ["id"] = "sfc" }, [], new JsonObject { ["operation"] = "sfc" }, null,
            Long: true, Deadline: TimeSpan.FromMinutes(60));
        var result = await e.RunAsync(new ElevatedRequest("plan-1", "hash-1", [step]) { Progress = new SyncProgress(seen) }, CancellationToken.None, CancellationToken.None);
        await launcher.Running!;
        Assert.Equal("completed", Assert.Single(result.Steps).Outcome.State);
        Assert.Equal([(1, "Checking Windows files · 10%"), (1, "Checking Windows files · 80%")], seen);
        // The host's wait covers the tool's own deadline (60 min) plus the broker's window and margins.
        Assert.True(BrokerElevation.ResponseWait([step]) >= TimeSpan.FromMinutes(64));
        Assert.True(BrokerElevation.ResponseWait([step with { Deadline = TimeSpan.FromMinutes(90) }]) >= TimeSpan.FromMinutes(94));
    }

    private sealed class SyncProgress(List<(int, string)> seen) : IProgress<(int N, string Text)>
    {
        public void Report((int N, string Text) value) { lock (seen) seen.Add(value); }
    }

    [Fact]
    public async Task Several_admin_steps_go_in_one_session_in_the_plans_order()
    {
        BrokerRequest? seen = null;
        var launcher = new FakeLauncher(async (p, n) => seen = await Answer(p, n, "verified"));
        var e = new BrokerElevation(Self, launcher, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        var steps = new[]
        {
            new ElevatedStep(2, "setting.set", "1.0.0", new JsonObject { ["type"] = "setting", ["id"] = "x" }, [], [], new JsonObject { ["settingId"] = "x", ["value"] = "on" }),
            Firewall(4),
        };
        var result = await e.RunAsync(Request(steps), CancellationToken.None, CancellationToken.None);
        await launcher.Running!;
        Assert.Equal(1, launcher.Launches); // one UAC prompt
        Assert.Equal([2, 4], seen!.Steps.Select(s => s.N));
        Assert.Equal([2, 4], result.Steps.Select(s => s.N));
    }

    [Fact]
    public async Task Uac_cancelled_is_declined_and_not_dispatched()
    {
        var e = new BrokerElevation(Self, new FakeLauncher(null, cancel: true));
        var result = await e.RunAsync(Request(), CancellationToken.None, CancellationToken.None);
        var outcome = Assert.Single(result.Steps).Outcome;
        Assert.Equal("declined", outcome.State);
        Assert.Equal("uac_cancelled", outcome.Code);
        Assert.False(result.Dispatched);
    }

    [Fact]
    public async Task Broker_cancelled_in_its_window_is_declined()
    {
        var launcher = new FakeLauncher(async (p, n) =>
        {
            var req = BrokerRequest.Parse(await BrokerProtocol.ReadAsync(p, CancellationToken.None))!;
            var answer = new BrokerResponse(n, [.. req.Steps.Select(s => new BrokerStepOutcome(s.N, "declined", [], "Cancelled.", "broker_cancelled"))], null);
            await BrokerProtocol.WriteAsync(p, answer.ToJson(), CancellationToken.None);
        });
        var e = new BrokerElevation(Self, launcher, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        var outcome = Assert.Single((await e.RunAsync(Request(), CancellationToken.None, CancellationToken.None)).Steps).Outcome;
        Assert.Equal("declined", outcome.State);
        Assert.Equal("broker_cancelled", outcome.Code);
    }

    [Fact]
    public async Task No_broker_connection_is_failed_because_nothing_was_sent()
    {
        var e = new BrokerElevation(Self, new FakeLauncher(null), TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(1));
        var result = await e.RunAsync(Request(), CancellationToken.None, CancellationToken.None);
        Assert.Equal("failed", result.Steps[0].Outcome.State);
        Assert.Equal("broker_exited", result.Steps[0].Outcome.Code);
        Assert.False(result.Dispatched);
    }

    [Fact]
    public async Task Broker_that_never_answers_is_indeterminate_and_dispatched()
    {
        var launcher = new FakeLauncher(async (p, _) => { await BrokerProtocol.ReadAsync(p, CancellationToken.None); await Task.Delay(1500); });
        var e = new BrokerElevation(Self, launcher, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(300));
        var result = await e.RunAsync(Request(), CancellationToken.None, CancellationToken.None);
        Assert.Equal("indeterminate", result.Steps[0].Outcome.State);
        Assert.True(result.Dispatched);
    }

    [Fact]
    public async Task Answer_with_wrong_nonce_is_indeterminate()
    {
        var launcher = new FakeLauncher((p, n) => Answer(p, n, "verified", echoNonce: false));
        var e = new BrokerElevation(Self, launcher, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        var outcome = (await e.RunAsync(Request(), CancellationToken.None, CancellationToken.None)).Steps[0].Outcome;
        Assert.Equal("indeterminate", outcome.State);
        Assert.Equal("bad_response", outcome.Code);
    }

    [Fact]
    public async Task Stop_is_forwarded_as_a_stop_frame()
    {
        using var stop = new CancellationTokenSource();
        var gotStop = new TaskCompletionSource<bool>();
        var launcher = new FakeLauncher(async (p, n) =>
        {
            await BrokerProtocol.ReadAsync(p, CancellationToken.None);
            stop.Cancel();
            gotStop.TrySetResult(BrokerStop.Is(await BrokerProtocol.ReadAsync(p, CancellationToken.None), n));
            var answer = new BrokerResponse(n, [new BrokerStepOutcome(1, "verified", [], "ok"), new BrokerStepOutcome(2, "skipped", [], "Not started.")], "rcpt-0000000000000002");
            await BrokerProtocol.WriteAsync(p, answer.ToJson(), CancellationToken.None);
        });
        var e = new BrokerElevation(Self, launcher, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        var result = await e.RunAsync(Request(Firewall(1), Firewall(2)), stop.Token, CancellationToken.None);
        Assert.True(await gotStop.Task);
        Assert.Equal(["verified", "skipped"], result.Steps.Select(s => s.Outcome.State));
    }

    [Fact]
    public async Task Client_that_is_not_the_broker_image_is_refused()
    {
        var launcher = new FakeLauncher(async (p, _) => { try { await BrokerProtocol.ReadAsync(p, CancellationToken.None); } catch (InvalidDataException) { } });
        var otherImage = Path.Combine(Path.GetTempPath(), "not-the-broker.exe");
        File.WriteAllBytes(otherImage, []);
        try
        {
            var e = new BrokerElevation(otherImage, launcher, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2));
            var outcome = (await e.RunAsync(Request(), CancellationToken.None, CancellationToken.None)).Steps[0].Outcome;
            Assert.Equal("failed", outcome.State);
            Assert.Equal("broker_mismatch", outcome.Code);
        }
        finally { File.Delete(otherImage); }
    }

    [Fact]
    public async Task Only_registered_admin_actions_are_elevated()
    {
        var launcher = new FakeLauncher(null);
        var e = new BrokerElevation(Self, launcher);
        var step = Firewall() with { ActionId = "power.select_scheme" };
        var result = await e.RunAsync(Request(step), CancellationToken.None, CancellationToken.None);
        Assert.Equal("action_not_allowed", result.Steps[0].Outcome.Code);
        Assert.Null(launcher.Arguments);
        var tooMany = await e.RunAsync(Request([.. Enumerable.Range(1, 7).Select(Firewall)]), CancellationToken.None, CancellationToken.None);
        Assert.Equal("bad_request", tooMany.Steps[0].Outcome.Code);
        Assert.Null(launcher.Arguments);
    }

    // ---------------------------------------------------------------- helper failures fail closed (m9 §20.12)

    /// <summary>
    /// Decision 1: a helper that exits before it connects ends the connect wait at once with its own code (never "didn't
    /// start in time"); nothing was sent, the result carries no session end (the plan's locks go at once) and the
    /// exclusion is free: the next session on the same host starts at once.
    /// </summary>
    [Theory]
    [InlineData(BrokerExit.BadArguments, "bad_request")]
    [InlineData(BrokerExit.SetupFailed, "broker_exited")]
    [InlineData(BrokerExit.Exception, "broker_exited")]
    [InlineData(null, "broker_exited")]
    public async Task A_helper_that_exits_before_connecting_ends_the_wait_at_once_with_its_code(int? exit, string code)
    {
        var launcher = new FakeLauncher(null) { ExitCode = exit };
        var e = new BrokerElevation(Self, launcher, TimeSpan.FromMinutes(3), TimeSpan.FromSeconds(5));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = await e.RunAsync(Request(), CancellationToken.None, CancellationToken.None);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), "it waited for the connect timeout");
        Assert.Equal(("failed", code), (result.Steps[0].Outcome.State, result.Steps[0].Outcome.Code));
        Assert.False(result.Dispatched);  // nothing was sent, so nothing can have been written
        Assert.Null(result.Ended);        // the plan's locks and lease are released at once
        Assert.True(launcher.Process!.Disposed);
        // The exclusion was released: a second session starts at once (otherwise it waits for the helper's lifetime bound).
        var again = await e.RunAsync(Request(), CancellationToken.None, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(code, again.Steps[0].Outcome.Code);
        Assert.Equal(2, launcher.Launches);
    }

    /// <summary>
    /// Decision 4: the helper refused an unverified host or session (no answer, by design) or failed before reading: its exit
    /// code proves nothing was written, so the plan is failed with that code, not unclear, and nothing is left to wait for.
    /// </summary>
    [Theory]
    [InlineData(BrokerExit.ServerMismatch, "server_mismatch")]
    [InlineData(BrokerExit.SessionMismatch, "session_mismatch")]
    [InlineData(BrokerExit.SetupFailed, "broker_exited")]
    [InlineData(BrokerExit.NothingWritten, "broker_exited")]
    public async Task No_answer_from_a_helper_whose_exit_proves_nothing_was_written_is_not_started(int exit, string code)
    {
        var launcher = new FakeLauncher(async (p, _) => { await BrokerProtocol.ReadAsync(p, CancellationToken.None); p.Dispose(); }) { ExitCode = exit };
        var result = await new BrokerElevation(Self, launcher, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10))
            .RunAsync(Request(Firewall(1), Firewall(2)), CancellationToken.None, CancellationToken.None);
        Assert.All(result.Steps, s => Assert.Equal(("failed", code), (s.Outcome.State, s.Outcome.Code)));
        Assert.False(result.Dispatched);
        Assert.Null(result.ReceiptId);
        Assert.True(result.Ended!.IsCompleted); // the helper has exited: the locks follow it, so they go now
    }

    /// <summary>
    /// m9 §20.12 (review): only the helper's own distinctive nothing-written codes prove nothing was written. 1 (what Windows
    /// hands back for a process ended from outside), 0, a crash code or anything unknown after the request was sent may
    /// have followed a write: unclear, dispatched, never "not started".
    /// </summary>
    [Theory]
    [InlineData(BrokerExit.Exception)]
    [InlineData(BrokerExit.Wrote)]
    [InlineData(1)]
    [InlineData(0)]
    [InlineData(255)]
    [InlineData(-1073741819)]
    public async Task No_answer_from_a_helper_that_may_have_written_stays_unclear(int exit)
    {
        var launcher = new FakeLauncher(async (p, _) => { await BrokerProtocol.ReadAsync(p, CancellationToken.None); p.Dispose(); }) { ExitCode = exit };
        var result = await new BrokerElevation(Self, launcher, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10))
            .RunAsync(Request(), CancellationToken.None, CancellationToken.None);
        Assert.Equal("indeterminate", result.Steps[0].Outcome.State);
        Assert.True(result.Dispatched);
        Assert.NotNull(result.Ended); // the locks follow the helper's end, as for any unclear result
    }

    /// <summary>
    /// m9 §20.12: the "exited, so not started" shortcut holds only while no request frame was written. A helper that exits
    /// once the frame is in its pipe (even unread, before any answer) with any code but its own nothing-written values is
    /// unclear, never broker_exited, however early that is.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    [InlineData(null)]
    public async Task A_helper_that_exits_after_the_request_frame_was_written_is_unclear_not_exited(int? exit)
    {
        Func<NamedPipeClientStream, string, Task> exitsUnread = async (p, _) => { await Task.Delay(300); p.Dispose(); }; // never reads, never answers
        var result = await new BrokerElevation(Self, new FakeLauncher(exitsUnread) { ExitCode = exit }, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10))
            .RunAsync(Request(), CancellationToken.None, CancellationToken.None);
        Assert.Equal("indeterminate", result.Steps[0].Outcome.State);
        Assert.NotEqual("broker_exited", result.Steps[0].Outcome.Code);
        Assert.True(result.Dispatched);

    }

    /// <summary>The broker's refusal of a request it couldn't read (no steps, no receipt): nothing ran, bad_request.</summary>
    [Fact]
    public async Task An_answer_with_no_steps_is_a_refusal_not_an_unknown_result()
    {
        var launcher = new FakeLauncher(async (p, n) =>
        {
            await BrokerProtocol.ReadAsync(p, CancellationToken.None);
            await BrokerProtocol.WriteAsync(p, new BrokerResponse(n, [], null).ToJson(), CancellationToken.None);
        }) { ExitCode = BrokerExit.NothingWritten };
        var result = await new BrokerElevation(Self, launcher, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10))
            .RunAsync(Request(), CancellationToken.None, CancellationToken.None);
        Assert.Equal(("failed", "bad_request"), (result.Steps[0].Outcome.State, result.Steps[0].Outcome.Code));
        Assert.False(result.Dispatched);
    }

    /// <summary>The engine's deadline runs out while another helper still holds the exclusion: helper_busy, nothing launched.</summary>
    [Fact]
    public async Task A_held_exclusion_until_the_deadline_is_helper_busy_and_launches_nothing()
    {
        var linger = new TaskCompletionSource();
        var first = new FakeLauncher((p, n) => Answer(p, n, "verified")) { Linger = linger };
        var e = new BrokerElevation(Self, first, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        var held = await e.RunAsync(Request(), CancellationToken.None, CancellationToken.None); // its helper hasn't exited: held
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var busy = await e.RunAsync(Request(), CancellationToken.None, deadline.Token);
        Assert.Equal(("failed", "helper_busy"), (busy.Steps[0].Outcome.State, busy.Steps[0].Outcome.Code));
        Assert.False(busy.Dispatched);
        Assert.Equal(1, first.Launches);
        linger.SetResult();
        await held.Ended!.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Pipe_acl_denies_network_and_allows_only_user_and_admins()
    {
        var user = new SecurityIdentifier("S-1-5-21-1-2-3-1001");
        var rules = BrokerElevation.Security(user).GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();
        Assert.Contains(rules, r => r.IdentityReference.Equals(new SecurityIdentifier(WellKnownSidType.NetworkSid, null)) && r.AccessControlType == System.Security.AccessControl.AccessControlType.Deny);
        Assert.Equal(2, rules.Count(r => r.AccessControlType == System.Security.AccessControl.AccessControlType.Allow));
    }
}
