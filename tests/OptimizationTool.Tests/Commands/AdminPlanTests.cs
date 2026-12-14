using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using OptimizationTool.Engine.Actions;
using OptimizationTool.Engine.Actions.Scripts;
using OptimizationTool.Engine.Commands;
using OptimizationTool.Tests.Scripts;
using static OptimizationTool.Tests.Commands.CommandStepPlanTests;

namespace OptimizationTool.Tests.Commands;

/// <summary>
/// §21 phase 3 part H: administrator command steps of a checklist run in the helper's ONE plan session. The helper is a fake
/// (<see cref="FakeAdminPlans"/>): no UAC, no helper process, nothing elevated. The host's side is checked here: one session
/// per plan with every ticked step listed in order, the restore point as step 0 inside it (one UAC prompt; not made → nothing
/// runs), user steps run in the host between the administrator steps, the same step states, output filter, pause and Undo.
/// </summary>
public sealed class AdminPlanTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    /// <summary>The helper's plan sessions, faked: each open is one UAC prompt; the order of everything goes to <see cref="Log"/>.</summary>
    internal sealed class FakeAdminPlans : IAdminPlans
    {
        public ConcurrentQueue<AdminPlanRequest> Opened { get; } = new();
        public ConcurrentQueue<string> Log { get; } = new();
        public List<FakeSession> Sessions { get; } = [];
        /// <summary>The open's refusal code (UAC cancelled, the helper's own refusal, …): nothing runs.</summary>
        public string? Refuse { get; set; }
        /// <summary>The open waits for Stop (the user stops the plan while Windows asks).</summary>
        public bool HoldOpen { get; set; }
        public Func<int, AdminStepPause, CancellationToken, Task<AdminStepResult>>? Behave { get; set; }

        public async Task<AdminPlanOpen> OpenAsync(AdminPlanRequest request, CancellationToken stop)
        {
            Opened.Enqueue(request);
            Log.Enqueue("open");
            if (!HoldOpen) request.WindowShown?.Invoke();
            if (HoldOpen)
            {
                request.WindowShown?.Invoke(); // the helper has the plan and shows its window, which waits for the user
                try { await Task.Delay(Timeout.Infinite, stop); }
                catch (OperationCanceledException) { return new AdminPlanOpen(null, "stopped") { Ended = Task.CompletedTask }; }
            }
            if (Refuse is { } code) return new AdminPlanOpen(null, code) { Ended = Task.CompletedTask };
            var session = new FakeSession(this);
            lock (Sessions) Sessions.Add(session);
            return new AdminPlanOpen(session, null);
        }
    }

    internal sealed class FakeSession(FakeAdminPlans owner) : IAdminPlanSession
    {
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<int> Ran { get; } = new();
        public bool Disposed { get; private set; }
        public Task Ended => _ended.Task;

        public async Task<AdminStepResult> RunAsync(int n, AdminStepPause pause, CancellationToken stop)
        {
            Ran.Enqueue(n);
            owner.Log.Enqueue("admin " + n);
            if (owner.Behave is { } b) return await b(n, pause, stop);
            return n == 0
                ? new AdminStepResult("done", null, "", false, null, []) { RestorePoint = ("created", T0) }
                : new AdminStepResult("done", 0, "ran administrator step " + n + "\nuser jamie here", false, null, []);
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            owner.Log.Enqueue("end");
            _ended.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed record Rig(TestHost Host, Client C, FakeGuard Guard, FakeRunner Runner, FakeSignatures Signatures, FakeRestorePoint RestorePoint, FakeAdminPlans Admin)
        : IAsyncDisposable
    {
        public ActionService Actions => Host.Server.Engine.Actions;
        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }

    private static async Task<Rig> Start(bool admin = true, bool helper = true, IStepGuard? guard = null, Func<string, string?>? adminEnv = null)
    {
        var pc = new FakeSettings().Set("a", "off");
        var g = new FakeGuard();
        var run = new FakeRunner();
        var sig = new FakeSignatures();
        var plans = new FakeAdminPlans();
        run.OnRun = r => plans.Log.Enqueue("user " + r.N);
        var rp = new FakeRestorePoint { Available = true };
        var host = TestHost.StartActions([new FakeActionModule(new FakeSettingHandler(pc))], null, time: new ManualTime(T0), enableAdmin: admin,
            scripts: new ScriptOptions { RestorePoint = rp },
            commandSteps: new CommandStepOptions
            {
                Guard = guard ?? g, Runner = run, Signatures = sig, Parser = new FakeParser(), Zones = new FakeZones(), AdminStepEnvironment = adminEnv,
                Map = () => PlaceholderMap.FromIdentity(new ScrubIdentity(["jamie"], ["DESKTOP-K7Q2"], [@"C:\Users\jamie"])),
                PauseLimit = TimeSpan.FromSeconds(20),
                AdminPlans = helper ? plans : null,
            });
        return new Rig(host, await host.ConnectAsync(minor: 3), g, run, sig, rp, plans);
    }

    private static Task<JsonObject> Propose(Rig r, params FixStepRequest[] steps) =>
        r.Actions.CreateFixAsync("Fix the driver", "It crashes.", "Claude", steps, null, RequestedBy.User);

    private static JsonObject TickedParams(JsonObject plan, int[] ticked, bool restorePoint) => new()
    {
        ["planId"] = plan.Str("planId"), ["ticked"] = new JsonArray([.. ticked.Select(n => (JsonNode?)n)]), ["restorePoint"] = restorePoint,
    };

    private static async Task<JsonObject> Approve(Rig r, JsonObject plan, int[] ticked, bool restorePoint = false)
    {
        var nonce = (await r.C.Call("action.challenge", TickedParams(plan, ticked, restorePoint))).Str("nonce");
        var p = TickedParams(plan, ticked, restorePoint);
        p["planHash"] = plan.Str("planHash");
        p["nonce"] = nonce;
        return await r.C.Call("action.approve", p);
    }

    private static async Task<JsonObject> Ended(Rig r, string operationId, params string[] states)
    {
        states = states.Length == 0 ? ["done", "partial", "failed", "stopped"] : states;
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            var op = await r.C.Call("operation.get", new JsonObject { ["operationId"] = operationId });
            if (states.Contains(op.Str("state"))) return op;
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Operation stayed {op.Str("state")}.");
            await Task.Delay(10);
        }
    }

    private static string[] States(JsonObject op) => [.. op["steps"]!.AsArray().Select(s => s.Str("state"))];

    private static JsonObject StepOf(JsonObject plan, int n) => plan["steps"]!.AsArray().OfType<JsonObject>().Single(s => (int)s["n"]! == n);

    // ---------------------------------------------------------------- the plan

    [Fact]
    public async Task Propose_AnAdministratorCommandStepIsAllowed_WithTheHelper_AndRefusedWithoutIt()
    {
        await using (var r = await Start())
        {
            var plan = await Propose(r, Cmd("Step-One"), Cmd("Set-Driver ADMIN"), Cmd("Set-Other", admin: true));
            Assert.Equal("awaiting_user", plan.Str("status"));
            Assert.Null(StepOf(plan, 2)["refused"]);
            Assert.True((bool)StepOf(plan, 2)["admin"]!); // the guard's minimum
            Assert.True((bool)StepOf(plan, 3)["admin"]!); // the AI's flag
            Assert.Equal("admin", plan.Str("privilege"));
            Assert.Equal(3, (int)plan["runnable"]!);
            SchemaTests.AssertValid("action-plan", plan);
        }
        // The switch off, or no helper: refused admin_unavailable (their dependants too); the plan's other steps still run.
        foreach (var (admin, helper) in new[] { (false, true), (true, false) })
        {
            await using var r = await Start(admin, helper);
            var plan = await Propose(r, Cmd("Step-One"), Cmd("Set-Driver ADMIN"), Cmd("After", needs: [2]));
            Assert.Equal(ActionService.AdminUnavailable, StepOf(plan, 2)["refused"].Str("code"));
            Assert.Equal(ActionService.NeedsRefused, StepOf(plan, 3)["refused"].Str("code"));
            Assert.Equal("none", plan.Str("privilege"));
            Assert.Equal(1, (int)plan["runnable"]!);
            Assert.Equal("refused", (await r.C.Fails("action.challenge", TickedParams(plan, [2], false))).ErrorData.Str("reason"));
        }
    }

    [Fact]
    public async Task Run_ARaisedAdministratorStep_IsSentToTheHelperRaised_AndOnlyAsFarAsTheTickedStepsRaiseIt()
    {
        await using var r = await Start();
        // Final S item 7: step 2 (administrator) deletes through the link step 1 made: raised to danger with unknownTarget.
        var plan = await Propose(r, Cmd("New-Item LINK"), Cmd("Remove-Item UNDER ADMIN"));
        Assert.Equal(("danger", "allowed"), (StepOf(plan, 2).Str("tier"), StepOf(plan, 2).Str("ownTier")));
        Assert.Equal("done", (await Ended(r, (await Approve(r, plan, [1, 2])).Str("operationId"))).Str("state"));
        // The helper is sent the raised tier and tags: what it derives itself with the same reading (PlanSequence).
        var sent = Assert.Single(r.Admin.Opened).Steps[1];
        Assert.Equal("danger", sent.Tier);
        Assert.Equal([StepTags.Registry, StepTags.Danger], sent.Tags);

        // Step 1 not ticked: nothing before step 2 makes the link, so the helper is sent its own tier and tags (the plan still
        // shows the raise, which never hides less than the step does).
        var plan2 = await Propose(r, Cmd("New-Item LINK"), Cmd("Remove-Item UNDER ADMIN"));
        Assert.Equal("done", (await Ended(r, (await Approve(r, plan2, [2])).Str("operationId"))).Str("state"));
        var alone = r.Admin.Opened.Last().Steps.Single();
        Assert.Equal("allowed", alone.Tier);
        Assert.Equal([StepTags.Registry], alone.Tags);
    }

    [Fact]
    public async Task Run_OneSession_ListsEveryTickedStepInOrder_RestorePointIsStepZero_UserStepsRunBetween()
    {
        await using var r = await Start();
        var plan = await Propose(r, Cmd("Step-One"), Cmd("Set-Driver ADMIN"), Cmd("Step-Three"), Cmd("Set-Other ADMIN", "Undo-Other UNDO-NET"), Cmd("Step-Five"));
        var op = await Approve(r, plan, [1, 2, 3, 4], restorePoint: true);
        var done = await Ended(r, op.Str("operationId"));
        Assert.Equal("done", done.Str("state"));
        Assert.Equal(["done", "done", "done", "done", "notTicked"], States(done));

        // One session (one UAC prompt) for the whole plan; the restore point runs inside it as step 0, before anything else.
        var request = Assert.Single(r.Admin.Opened);
        Assert.Equal(["open", "admin 0", "user 1", "admin 2", "user 3", "admin 4", "end"], r.Admin.Log);
        Assert.Equal(0, r.RestorePoint.Calls); // not the host's own restore-point pre-step
        Assert.Equal("created", done["restorePoint"].Str("result"));
        Assert.True(Assert.Single(r.Admin.Sessions).Disposed);

        // The helper's window lists every ticked step in order (the others are marked, not run there), exactly as approved.
        Assert.Equal([1, 2, 3, 4], request.Steps.Select(s => s.N));
        Assert.Equal([false, true, false, true], request.Steps.Select(s => s.Admin));
        Assert.Equal(["Step-One", "Set-Driver ADMIN", "Step-Three", "Set-Other ADMIN"], request.Steps.Select(s => s.Command));
        Assert.Equal("Undo-Other UNDO-NET", request.Steps[3].UndoCommand);
        Assert.Equal(["registry", "network"], request.Steps[3].Tags);
        Assert.Equal("allowed", request.Steps[3].Tier);
        Assert.True(request.RestorePoint);
        Assert.Equal("sg-3-test", request.GuardVersion);
        Assert.Equal("Claude", request.Ai); // S-36: the plan's AI, for the window's "Claude says it can be undone"
        Assert.Equal(plan.Str("planId"), request.PlanId);
        Assert.Equal(op.Str("operationId"), request.OperationId);
        Assert.Equal(plan.Str("planHash"), request.PlanHash);
        Assert.Equal(Assert.Single(r.Runner.Folders), request.Folder); // the plan's own scratch folder
        // The approval hash the helper recomputes from the steps it was sent is the one the host approved.
        Assert.Equal(ActionService.TickedHash(plan, [1, 2, 3, 4], true, "sg-3-test"), request.ApprovalHash);
        Assert.Equal(request.ApprovalHash, ChecklistHashes.Ticked(request.PlanHash, request.GuardVersion, request.RestorePoint,
            request.Steps.Select(s => new ChecklistHashes.Item(s.N, ChecklistHashes.Sha256(s.Command!), s.UndoCommand is { } u ? ChecklistHashes.Sha256(u) : null, null))));

        // The administrator step's output goes through the same filter as a user step's.
        var admin = done["steps"]!.AsArray()[1]!;
        Assert.Equal(0, (int)admin["exitCode"]!);
        Assert.Contains("<user>", admin.Str("output"));
        Assert.DoesNotContain("jamie", admin.Str("output"));
        Assert.Equal(["Step-One", "Step-Three"], r.Runner.Ran); // the host ran only the user steps
        SchemaTests.AssertValid("operation", done);
    }

    [Fact]
    public async Task Run_WithoutAnAdministratorStepTicked_NoSessionOpens()
    {
        await using var r = await Start();
        var plan = await Propose(r, Cmd("Step-One"), Cmd("Set-Driver ADMIN"));
        var done = await Ended(r, (await Approve(r, plan, [1], restorePoint: true)).Str("operationId"));
        Assert.Equal("done", done.Str("state"));
        Assert.Empty(r.Admin.Opened);
        Assert.Equal(1, r.RestorePoint.Calls); // the host's own restore-point pre-step, as before
    }

    [Fact]
    public async Task Run_ARestorePointNotMade_RunsNothing_InTheSameSession()
    {
        await using var r = await Start();
        r.Admin.Behave = (n, _, _) => Task.FromResult(n == 0
            ? new AdminStepResult("failed", null, "", false, "protection_off", []) { RestorePoint = ("failed", null) }
            : new AdminStepResult("done", 0, "", false, null, []));
        var plan = await Propose(r, Cmd("Step-One"), Cmd("Set-Driver ADMIN"));
        var failed = await Ended(r, (await Approve(r, plan, [1, 2], restorePoint: true)).Str("operationId"));
        Assert.Equal("failed", failed.Str("state"));
        Assert.Equal("no_restore_point", failed["error"].Str("code"));
        Assert.Equal("failed", failed["restorePoint"].Str("result"));
        Assert.Equal(["skipped", "skipped"], States(failed));
        Assert.Empty(r.Runner.Ran);
        Assert.Equal(["open", "admin 0", "end"], r.Admin.Log); // one UAC prompt, nothing after the restore point
        Assert.Single(r.Runner.Removed);
        SchemaTests.AssertValid("operation", failed);
    }

    [Theory]
    [InlineData("uac_cancelled")]
    [InlineData("broker_cancelled")] // Cancel in the helper's window
    [InlineData("hash_mismatch")] // the helper found the steps differ from the approval
    [InlineData("plan_mismatch")] // the helper's own guard run differs from the host's
    public async Task Run_ASessionThatDoesNotOpen_RunsNothing_AndSaysWhy(string code)
    {
        await using var r = await Start();
        r.Admin.Refuse = code;
        var plan = await Propose(r, Cmd("Step-One"), Cmd("Set-Driver ADMIN"));
        var failed = await Ended(r, (await Approve(r, plan, [1, 2], restorePoint: true)).Str("operationId"));
        Assert.Equal("failed", failed.Str("state"));
        Assert.Equal(code, failed["error"].Str("code"));
        Assert.Equal(ChecklistWords.AdminSessionFailed, failed["error"].Str("message"));
        Assert.Equal(["skipped", "skipped"], States(failed));
        Assert.Empty(r.Runner.Ran);
        Assert.Equal(0, r.RestorePoint.Calls);
        Assert.Equal("failed", failed["restorePoint"].Str("result")); // it runs inside the session: none was made
        Assert.Single(r.Runner.Removed);
        SchemaTests.AssertValid("operation", failed);
    }

    [Fact]
    public async Task Stop_WhileWindowsAsks_EndsThePlanStopped_AndNothingRuns()
    {
        await using var r = await Start();
        r.Admin.HoldOpen = true;
        var plan = await Propose(r, Cmd("Step-One"), Cmd("Set-Driver ADMIN"));
        var op = await Approve(r, plan, [1, 2]);
        await Until(() => !r.Admin.Opened.IsEmpty);
        // Design v107 HelperPlanWords 4: while the session opens the plan waits for the user (the helper's window now).
        var opening = await r.C.WaitForEvent(e => e.Str("type") == "operation.state" && e["payload"].Str("operationId") == op.Str("operationId")
            && e["payload"].Str("adminSession") == ActionService.AdminSessionWindow);
        Assert.Equal("Waiting for your approval", opening["payload"].Str("progress"));
        var waiting = await r.C.Call("operation.get", new JsonObject { ["operationId"] = op.Str("operationId") });
        Assert.Equal(("running", ActionService.AdminSessionWindow), (waiting.Str("state"), waiting.Str("adminSession")));
        SchemaTests.AssertValid("operation", waiting);
        SchemaTests.AssertValid("event", opening);
        await r.C.Call("operation.stop", new JsonObject { ["operationId"] = op.Str("operationId") });
        var stopped = await Ended(r, op.Str("operationId"));
        Assert.Equal("stopped", stopped.Str("state"));
        Assert.Equal(["skipped", "skipped"], States(stopped));
        Assert.Empty(r.Runner.Ran);
        // HelperPlanWords 7: Stop before the helper's window answered → nothing ran (the UI's "Stopped before anything ran.").
        Assert.True((bool)stopped["nothingRan"]!);
        Assert.Null(stopped["adminSession"]);
        SchemaTests.AssertValid("operation", stopped);
    }

    [Fact]
    public async Task Stop_DuringAnAdministratorStep_GoesToTheHelper_AndNothingRunsAfter()
    {
        await using var r = await Start();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        r.Admin.Behave = async (n, _, stop) =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, stop); }
            catch (OperationCanceledException) { return new AdminStepResult("stopped", null, "partial output", false, null, []); }
            return new AdminStepResult("done", 0, "", false, null, []);
        };
        var plan = await Propose(r, Cmd("Step-One"), Cmd("Set-Driver ADMIN"), Cmd("After"));
        var op = await Approve(r, plan, [1, 2, 3]);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await r.C.Call("operation.stop", new JsonObject { ["operationId"] = op.Str("operationId") });
        var stopped = await Ended(r, op.Str("operationId"));
        Assert.Equal("stopped", stopped.Str("state"));
        Assert.Equal(["done", "failed", "skipped"], States(stopped));
        Assert.Equal("stopped", stopped["steps"]!.AsArray()[1]!["error"].Str("code"));
        Assert.Null(stopped["nothingRan"]); // a Stop mid-run: step 1 ran
        Assert.Null(stopped["adminSession"]);
        Assert.DoesNotContain("After", r.Runner.Ran);
        Assert.True(Assert.Single(r.Admin.Sessions).Disposed);
    }

    [Theory]
    [InlineData("lost", "interrupted")] // the helper or the pipe went away after the step started (budget, host gone)
    [InlineData("timed_out", "timed_out")]
    [InlineData("not_started", "program_locked")]
    [InlineData("not_started", "program_missing")] // §21 final R item 3: the helper refused a step whose program wasn't there
    [InlineData("not_started", "program_unresolved")]
    public async Task Run_AnAdministratorStepThatDoesNotEndDone_StopsTheRest(string state, string code)
    {
        await using var r = await Start();
        r.Admin.Behave = (n, _, _) => Task.FromResult(new AdminStepResult(state, null, "", false, state == "lost" ? "interrupted" : state == "not_started" ? code : null, []));
        var plan = await Propose(r, Cmd("Step-One"), Cmd("Set-Driver ADMIN"), Cmd("After"));
        var partial = await Ended(r, (await Approve(r, plan, [1, 2, 3])).Str("operationId"));
        Assert.Equal("partial", partial.Str("state"));
        Assert.Equal(["done", "failed", "skipped"], States(partial));
        Assert.Equal(code, partial["steps"]!.AsArray()[1]!["error"].Str("code"));
        if (state == "lost") Assert.Equal(ChecklistWords.AdminStepLost, partial["steps"]!.AsArray()[1]!["error"].Str("message"));
        if (code.StartsWith("program_", StringComparison.Ordinal)) Assert.Equal(ChecklistWords.ProgramLocked, partial["steps"]!.AsArray()[1]!["error"].Str("message"));
        Assert.DoesNotContain("After", r.Runner.Ran);
        Assert.True(Assert.Single(r.Admin.Sessions).Disposed);
        SchemaTests.AssertValid("operation", partial);
    }

    [Fact]
    public async Task Run_ANonZeroExitCodeFailsTheStep_LikeAUserStep()
    {
        await using var r = await Start();
        r.Admin.Behave = (n, _, _) => Task.FromResult(new AdminStepResult("done", 5, "nope", false, null, []));
        var plan = await Propose(r, Cmd("Set-Driver ADMIN"), Cmd("After"));
        var failed = await Ended(r, (await Approve(r, plan, [1, 2])).Str("operationId"));
        Assert.Equal("failed", failed.Str("state"));
        Assert.Equal("exit_code", failed["steps"]!.AsArray()[0]!["error"].Str("code"));
        Assert.Equal(5, (int)failed["steps"]!.AsArray()[0]!["exitCode"]!);
        Assert.Empty(r.Runner.Ran);
    }

    // ---------------------------------------------------------------- the downloaded-installer rule, in the helper

    [Fact]
    public async Task Pause_TheHelpersUnsignedProgramPausesThePlan_RunItAnywayGoesBackToTheHelper()
    {
        await using var r = await Start();
        var sig = new AdminSignature("unsigned", null, "setup.exe");
        r.Admin.Behave = async (n, pause, _) => await pause(sig, [sig])
            ? new AdminStepResult("done", 0, "installed", false, null, [sig])
            : new AdminStepResult("skipped", null, "", false, "stopped", [sig]);
        var plan = await Propose(r, Cmd(@"Start-Process RUN:C:\dl\setup.exe ADMIN"), Cmd("After"));
        var op = await Approve(r, plan, [1, 2]);
        var paused = await Ended(r, op.Str("operationId"), "paused");
        Assert.Equal(["paused", "queued"], States(paused));
        Assert.Equal("unsigned", paused["steps"]!.AsArray()[0]!["signature"].Str("status"));
        Assert.Equal("setup.exe", paused["steps"]!.AsArray()[0]!["signature"].Str("file"));
        // §21 review D4: an administrator step is confirmed by the helper's own window, never by the shell's.
        Assert.Equal("not_confirmed", (await r.C.Fails("operation.continue", CommandStepPlanTests.Go(op, 1, "shell"))).ErrorData.Str("reason"));
        await r.C.Call("operation.continue", CommandStepPlanTests.Go(op, 1, "helper"));
        var done = await Ended(r, op.Str("operationId"));
        Assert.Equal("done", done.Str("state"));
        Assert.Equal(["After"], r.Runner.Ran);
        SchemaTests.AssertValid("operation", done);

        // Stop the plan from the pause: the helper skips the step, nothing after it runs.
        var again = await Propose(r, Cmd(@"Start-Process RUN:C:\dl\setup.exe ADMIN"), Cmd("Later"));
        var op2 = await Approve(r, again, [1, 2]);
        await Ended(r, op2.Str("operationId"), "paused");
        await r.C.Call("operation.stop", new JsonObject { ["operationId"] = op2.Str("operationId") });
        var stopped = await Ended(r, op2.Str("operationId"));
        Assert.Equal("stopped", stopped.Str("state"));
        Assert.Equal(["skipped", "skipped"], States(stopped));
        Assert.DoesNotContain("Later", r.Runner.Ran);
    }

    [Fact]
    public async Task Pause_TheHelpersWindowCancel_PausesTheStepAgain_ThenItsRunAnywayRuns()
    {
        // §21 review D4 seam: operation.continue (confirm helper) hands the go-ahead to the helper, whose own window asks; on
        // its Cancel the helper reports the pause again (a second paused frame), so the plan is "Needs you" once more.
        await using var r = await Start();
        var sig = new AdminSignature("invalid", null, "driver.exe");
        var helperWindow = new Queue<bool>([false, true]); // the helper's window: Cancel, then Run anyway
        var ran = false;
        r.Admin.Behave = async (n, pause, _) =>
        {
            while (await pause(sig, [sig]))
                if (helperWindow.Dequeue()) { ran = true; return new AdminStepResult("done", 0, "ok", false, null, [sig]); }
            return new AdminStepResult("skipped", null, "", false, "stopped", [sig]);
        };
        var plan = await Propose(r, Cmd(@"Start-Process RUN:C:\dl\driver.exe ADMIN"));
        var op = await Approve(r, plan, [1]);
        await Ended(r, op.Str("operationId"), "paused");
        await r.C.Call("operation.continue", CommandStepPlanTests.Go(op, 1, "helper"));
        await Until(() => helperWindow.Count == 1); // the helper's Cancel…
        await Ended(r, op.Str("operationId"), "paused"); // …paused again, nothing ran
        Assert.False(ran);
        await r.C.Call("operation.continue", CommandStepPlanTests.Go(op, 1, "helper"));
        Assert.Equal("done", (await Ended(r, op.Str("operationId"))).Str("state"));
        Assert.True(ran);
    }

    // ---------------------------------------------------------------- undo

    [Fact]
    public async Task Undo_OfAnAdministratorStep_IsAnAdministratorStep_InANewSession_WithTheUndoCommandsOwnTags()
    {
        await using var r = await Start();
        var plan = await Propose(r, Cmd("Set-Driver ADMIN", "Undo-Driver UNDO-NET"), Cmd("Set-B", "Undo-B"));
        Assert.Equal("allowed", StepOf(plan, 1).Str("undoTier"));
        Assert.Equal(["registry", "network"], StepOf(plan, 1)["undoTags"]!.AsArray().Select(t => t!.GetValue<string>()));
        var op = await Ended(r, (await Approve(r, plan, [1, 2])).Str("operationId"));
        Assert.Equal("done", op.Str("state"));
        Assert.True((bool)op["steps"]!.AsArray()[0]!["undo"]!["available"]!);

        var undo = await r.C.Call("action.undo", new JsonObject { ["idempotencyKey"] = Guid.NewGuid().ToString(), ["operationId"] = op.Str("operationId") });
        Assert.Equal(["Undo-B", "Undo-Driver UNDO-NET"], undo["steps"]!.AsArray().Select(s => s.Str("command")));
        Assert.Equal([false, true], undo["steps"]!.AsArray().Select(s => (bool)s!["admin"]!));
        Assert.Equal(["registry", "network"], StepOf(undo, 2)["tags"]!.AsArray().Select(t => t!.GetValue<string>()));
        SchemaTests.AssertValid("action-plan", undo);

        var undone = await Ended(r, (await Approve(r, undo, [1, 2])).Str("operationId"));
        Assert.Equal("done", undone.Str("state"));
        Assert.Equal(2, r.Admin.Opened.Count); // the undo has its own session (its own UAC prompt)
        Assert.Equal(["Undo-B", "Undo-Driver UNDO-NET"], r.Admin.Opened.Last().Steps.Select(s => s.Command));
        Assert.Equal([2], r.Admin.Sessions[1].Ran);
        var original = await r.C.Call("operation.get", new JsonObject { ["operationId"] = op.Str("operationId") });
        Assert.Equal(["undone", "undone"], States(original));
    }

    /// <summary>
    /// §21 final R item 2: an administrator step runs in the helper with TEMP and TMP set to its own folder, so the host
    /// assesses it with that environment, exactly as the helper does: <c>$env:TEMP\setup.exe</c> is the step's own folder
    /// (<c>.\setup.exe</c>) on both sides. A user step keeps the user's TEMP.
    /// </summary>
    [Fact]
    public async Task FinalR_Item2_AnAdministratorStepIsAssessedWithTheEnvironmentItRunsWith()
    {
        const string folder = @"C:\ProgramData\OptimizationTool\plan-run\w-0123456789abcdef";
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["TEMP"] = folder, ["TMP"] = folder, ["PATH"] = @"C:\Windows\system32" };
        await using var r = await Start(guard: new StepGuard(), adminEnv: StepProgramPath.GuardEnvironment(env, folder));
        const string text = "& \"$env:TEMP\\setup.exe\" /S";
        FixStepRequest Step(bool admin) => new("", null, null, null)
        {
            Command = new CommandStepInput("Run the installer", "Runs it.", text, null, "no", admin, StepGuardTestKit.Parse(text), null, StepGuardTestKit.Context(), null),
        };
        var plan = await Propose(r, Step(admin: true), Step(admin: false));
        var steps = plan["steps"]!.AsArray();
        Assert.Equal([@".\setup.exe"], steps[0]!["programs"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.True((bool)steps[0]!["admin"]!);
        Assert.Equal([@"C:\Users\jamie\AppData\Local\Temp\setup.exe"], steps[1]!["programs"]!.AsArray().Select(p => p!.GetValue<string>()));
        // The helper's own check (its parser carries the same environment) lists exactly the same: no plan_mismatch.
        var helperCtx = StepGuardTestKit.Context() with { StepEnvironment = StepProgramPath.GuardEnvironment(env, folder) };
        Assert.Equal([@".\setup.exe"], new StepGuard().Assess(text, StepGuardTestKit.Parse(text), helperCtx).Programs);
    }

    /// <summary>The fake guard, noting for each plan read in order whether it was read with the administrator steps' environment.</summary>
    private sealed class SequenceEnvGuard : IStepGuard
    {
        private readonly FakeGuard inner = new();
        public readonly ConcurrentQueue<bool> ReadAsAdmin = new();
        public string Version => inner.Version;
        public StepAssessment Assess(string command, PsParse parse, ClassifyContext ctx) => inner.Assess(command, parse, ctx);

        public StepAssessment AssessInSequence(string text, PsParse parse, int fromStatement, int fromOffset, ClassifyContext ctx)
        {
            ReadAsAdmin.Enqueue(ctx.StepEnvironment is not null);
            return ((IStepGuard)inner).AssessInSequence(text, parse, fromStatement, fromOffset, ctx);
        }
    }

    /// <summary>
    /// §21 final (R × S): the host reads the plan in order with the environment its steps run with, as the helper does. An
    /// all-administrator plan is read with the helper's environment only (the raises match the helper's own reading); a
    /// plan of user steps with the user's; a plan with both kinds both ways (the worse kept).
    /// </summary>
    [Fact]
    public async Task FinalJoin_ThePlanIsReadInOrderWithTheEnvironmentItsStepsRunWith()
    {
        var guard = new SequenceEnvGuard();
        await using var r = await Start(guard: guard, adminEnv: name => name is "TEMP" or "TMP" ? "." : null);

        await Propose(r, Cmd("Step-One", admin: true), Cmd("Step-Two", admin: true));
        Assert.NotEmpty(guard.ReadAsAdmin);
        Assert.All(guard.ReadAsAdmin, Assert.True);

        guard.ReadAsAdmin.Clear();
        await Propose(r, Cmd("Step-One"), Cmd("Step-Two"));
        Assert.NotEmpty(guard.ReadAsAdmin);
        Assert.All(guard.ReadAsAdmin, Assert.False);

        guard.ReadAsAdmin.Clear();
        await Propose(r, Cmd("Step-One"), Cmd("Step-Two", admin: true));
        Assert.Equal([false, true], guard.ReadAsAdmin.Distinct().Order());
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The condition did not become true.");
            await Task.Delay(10);
        }
    }
}
