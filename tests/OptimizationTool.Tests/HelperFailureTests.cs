using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json.Nodes;
using OptimizationTool.Engine;
using OptimizationTool.Engine.Actions;
using OptimizationTool.Host.Elevation;
using OptimizationTool.Windows.Actions.Broker;

namespace OptimizationTool.Tests;

/// <summary>
/// m9 §20.12: every way the administrator helper can fail closes the plan with nothing written, its code, its locks and
/// the one-helper exclusion released, and the case the UI words it by (one table, <see cref="AdminFailCases"/>). One row per
/// case and path (write; the checks path is in AdminChecksTests). The real host-side BrokerElevation runs over a
/// local unelevated pipe; the "helper" is a scripted client in this process with a fake process. Nothing is elevated,
/// no UAC prompt appears and nothing touches this PC. (The log line per case is added by the error-logging work.)
/// </summary>
public partial class HelperFailureTests
{
    private static readonly string Self = Environment.ProcessPath!;

    internal sealed class FakeProcess(int? code) : IBrokerProcess
    {
        public readonly TaskCompletionSource Exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool HasExited => Exit.Task.IsCompleted;
        public Task WaitForExitAsync() => Exit.Task;
        public int? ExitCode => code;
        public void Dispose() { }
    }

    /// <summary>One launch of the fake helper: UAC cancelled, Windows refused, never connects, or connects and runs a script; then exits with Exit.</summary>
    internal sealed record Launch(bool Cancel = false, bool Refused = false, string? Error = null, bool Connects = true, int? Exit = BrokerExit.NothingWritten, bool Stays = true,
        Func<NamedPipeClientStream, string, Task>? Script = null);

    internal sealed class Helper(Func<int, Launch> next) : IBrokerLauncher
    {
        public int Launches;
        public readonly TaskCompletionSource Linger = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public BrokerLaunch Launch(string brokerPath, string arguments)
        {
            var l = next(Interlocked.Increment(ref Launches));
            if (l.Cancel) return new BrokerLaunch(false, true, 0);
            if (l.Refused) return new BrokerLaunch(false, false, 0, l.Error ?? "5");
            var parts = arguments.Split(' ');
            var process = new FakeProcess(l.Exit);
            if (!l.Connects)
            {
                if (l.Stays) _ = Linger.Task.ContinueWith(_ => process.Exit.TrySetResult(), TaskScheduler.Default);
                else process.Exit.TrySetResult(); // it exits before connecting
                return new BrokerLaunch(true, false, (uint)Environment.ProcessId, Process: process);
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    using var pipe = new NamedPipeClientStream(".", parts[1], PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
                    await pipe.ConnectAsync(5000);
                    if (l.Script is { } s) await s(pipe, parts[3]);
                }
                catch (Exception) { /* the host closed the pipe */ }
                finally { process.Exit.TrySetResult(); }
            });
            return new BrokerLaunch(true, false, (uint)Environment.ProcessId, Process: process);
        }
    }

    // ---------------------------------------------------------------- the write path

    /// <summary>The helper answers every step with this state and code, before any session record (no receipt): nothing ran.</summary>
    internal static Func<NamedPipeClientStream, string, Task> Refuses(string code, string state = "failed") => async (p, n) =>
    {
        var req = BrokerRequest.Parse(await BrokerProtocol.ReadAsync(p, CancellationToken.None))!;
        await BrokerProtocol.WriteAsync(p, new BrokerResponse(n, [.. req.Steps.Select(s => new BrokerStepOutcome(s.N, state, [], "Nothing changed.", code, "x"))], null).ToJson(),
            CancellationToken.None);
    };

    internal static readonly Func<NamedPipeClientStream, string, Task> ReadsThenDrops = async (p, _) =>
    {
        await BrokerProtocol.ReadAsync(p, CancellationToken.None);
        p.Dispose();
    };

    internal static async Task AnswerVerified(NamedPipeClientStream p, string n)
    {
        var req = BrokerRequest.Parse(await BrokerProtocol.ReadAsync(p, CancellationToken.None))!;
        await BrokerProtocol.WriteAsync(p, new BrokerResponse(n, [.. req.Steps.Select(s => new BrokerStepOutcome(s.N, "verified", new JsonObject { ["value"] = "on" }, "Done."))],
            "rcpt-00000000000000d1").ToJson(), CancellationToken.None);
    }

    /// <summary>How the first launch fails, per case; the code it must end with.</summary>
    private static (Launch First, string Code, bool Missing) WriteCase(string kind) => kind switch
    {
        "missing" => (new Launch(), "broker_missing", true),
        "unverified_host" => (new Launch(Exit: BrokerExit.ServerMismatch, Script: ReadsThenDrops), "server_mismatch", false),
        "journal" => (new Launch(Script: Refuses("journal_failed")), "journal_failed", false),
        "windows" => (new Launch(Refused: true), "broker_not_started", false),
        "untrusted_folder" => (new Launch(Refused: true, Error: ShellExecuteLauncher.UntrustedFolder), "untrusted_folder", false),
        "uac" => (new Launch(Cancel: true), "uac_cancelled", false),
        "window_cancel" => (new Launch(Script: Refuses("broker_cancelled", "declined")), "broker_cancelled", false),
        "other_account" => (new Launch(Script: Refuses("different_admin")), "different_admin", false),
        "no_start" => (new Launch(Connects: false), "broker_timeout", false),
        "busy" => (new Launch(Script: Refuses("journal_busy")), "journal_busy", false),
        "internal" => (new Launch(Connects: false, Exit: BrokerExit.BadArguments, Stays: false), "bad_request", false),
        "replayed" => (new Launch(Script: Refuses("replayed")), "replayed", false),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    [Theory]
    [InlineData("missing", "helperMissing")]
    [InlineData("unverified_host", "helperMissing")]
    [InlineData("journal", "helperMissing")]
    [InlineData("windows", "windowsBlocked")]
    [InlineData("untrusted_folder", "helperMissing")]
    [InlineData("uac", "promptDeclined")]
    [InlineData("window_cancel", "cancelled")]
    [InlineData("other_account", "otherAccount")]
    [InlineData("no_start", "noStart")]
    [InlineData("busy", "busy")]
    [InlineData("internal", "internal")]
    [InlineData("replayed", "internal")]
    public async Task An_administrator_write_that_never_ran_fails_closed_with_its_code_and_case(string kind, string adminCase)
    {
        var (first, code, missing) = WriteCase(kind);
        var helper = new Helper(n => n == 1 ? first : new Launch(Script: AnswerVerified));
        var pc = new FakeSettings().Set("c", "off");
        pc.Privilege["c"] = "admin";
        var journal = Path.Combine(Path.GetTempPath(), "ot-helper-fail-tests", Guid.NewGuid().ToString("N"));
        var elevation = new BrokerElevation(missing ? Path.Combine(journal, "missing.exe") : Self, helper, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(10), journal)
            { ExitWait = TimeSpan.FromSeconds(5) };
        await using var host = TestHost.StartActions([new FakeActionModule(new FakeSettingHandler(pc))], elevation: elevation, enableAdmin: true);
        var c = await host.ConnectAsync(minor: 3);

        var plan = await PreviewC(c);
        var op = await Act.Approve(c, plan);
        if (kind == "no_start") helper.Linger.SetResult(); // the helper that never connected exits now

        // Ended with its code (never unclear), and the case the UI words it by, once on the operation and once on the plan.
        var declined = kind is "uac" or "window_cancel";
        Assert.Equal("failed", op.Str("state"));
        Assert.Equal((code, adminCase), (op["error"].Str("code"), op["error"].Str("adminCase")));
        // Design v113 item 5: a helper in a folder other programs can change has its own words (keyed by the code).
        if (kind == "untrusted_folder")
            Assert.Contains("Optimus can’t use administrator rights from this copy. Install it with the Optimus installer.", op.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        var after = await c.Call("action.get", new JsonObject { ["planId"] = plan.Str("planId") });
        Assert.Equal(declined ? "declined" : "failed", after.Str("status"));
        Assert.Equal((code, adminCase), (after["ineligible"].Str("code"), after["ineligible"].Str("adminCase")));
        SchemaTests.AssertValidRef("action-plan.schema.json", after);
        // Nothing written.
        Assert.Equal("off", pc.Values["c"]);
        Assert.Equal(0, pc.Writes);
        // Locks and the exclusion released: the same resource can run again at once, with a new helper.
        var again = await Act.Approve(c, await PreviewC(c)).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(missing ? "failed" : "verified", again.Str("state"));
        Assert.Equal(missing ? 0 : 2, helper.Launches);
    }

    /// <summary>
    /// m9 §20.12 (review): a helper that sent no answer and exits with a code that is not its own nothing-written value (1 from
    /// an End task, 0, anything unknown) may have written: unclear, and the locks stay held until it has exited.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    [InlineData(255)]
    public async Task A_helper_that_exits_with_any_other_code_after_the_request_leaves_the_write_unclear_and_locked(int exit)
    {
        Helper? helper = null;
        helper = new Helper(n => n == 1
            ? new Launch(Exit: exit, Script: async (p, _) =>
            {
                await BrokerProtocol.ReadAsync(p, CancellationToken.None);
                p.Dispose();
                await helper!.Linger.Task; // still running (maybe writing) after the pipe is gone
            })
            : new Launch(Script: AnswerVerified));
        var pc = new FakeSettings().Set("c", "off");
        pc.Privilege["c"] = "admin";
        var journal = Path.Combine(Path.GetTempPath(), "ot-helper-fail-tests", Guid.NewGuid().ToString("N"));
        await using var host = TestHost.StartActions([new FakeActionModule(new FakeSettingHandler(pc))],
            elevation: new BrokerElevation(Self, helper, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), journal) { ExitWait = TimeSpan.FromMilliseconds(300) },
            enableAdmin: true);
        var c = await host.ConnectAsync(minor: 3);
        var op = await Act.Approve(c, await PreviewC(c));
        Assert.Equal("indeterminate", op.Str("state"));
        Assert.Null((await c.Call("action.get", new JsonObject { ["planId"] = op.Str("planId") }))["ineligible"]); // never "not started"
        // Held while the helper runs: the same resource is refused.
        var second = await PreviewC(c);
        await Assert.ThrowsAsync<OptimizationTool.Transport.JsonRpcException>(() => Act.Approve(c, second));
        helper.Linger.SetResult(); // it exits with that code: the locks follow, and the change can run again
        for (var i = 0; ; i++)
        {
            try { Assert.Equal("verified", (await Act.Approve(c, await PreviewC(c))).Str("state")); break; }
            catch (OptimizationTool.Transport.JsonRpcException) when (i < 100) { await Task.Delay(50); }
        }
    }

    /// <summary>Case 7 on the write path: a write past its watchdog may have landed, so it stays unclear, with its case; the locks follow the helper's exit.</summary>
    [Fact]
    public async Task A_write_that_took_too_long_is_unclear_with_its_case()
    {
        var helper = new Helper(n => n == 1
            ? new Launch(Exit: BrokerExit.Wrote, Script: async (p, nonce) =>
            {
                var req = BrokerRequest.Parse(await BrokerProtocol.ReadAsync(p, CancellationToken.None))!;
                await BrokerProtocol.WriteAsync(p, new BrokerResponse(nonce, [.. req.Steps.Select(s => new BrokerStepOutcome(s.N, "indeterminate", [],
                    "The change didn't finish in time.", "write_timeout"))], "rcpt-00000000000000d2").ToJson(), CancellationToken.None);
            })
            : new Launch(Script: AnswerVerified));
        var pc = new FakeSettings().Set("c", "off");
        pc.Privilege["c"] = "admin";
        var journal = Path.Combine(Path.GetTempPath(), "ot-helper-fail-tests", Guid.NewGuid().ToString("N"));
        await using var host = TestHost.StartActions([new FakeActionModule(new FakeSettingHandler(pc))],
            elevation: new BrokerElevation(Self, helper, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), journal), enableAdmin: true);
        var c = await host.ConnectAsync(minor: 3);
        var op = await Act.Approve(c, await PreviewC(c));
        Assert.Equal("indeterminate", op.Str("state"));
        Assert.Equal(("write_timeout", "tooLong"), (op["error"].Str("code"), op["error"].Str("adminCase")));
        Assert.Equal("verified", (await Act.Approve(c, await PreviewC(c)).WaitAsync(TimeSpan.FromSeconds(20))).Str("state"));
    }

    /// <summary>Decision 3 for fixes: a fix whose administrator session never ran sets the code once (operation and plan), its admin steps not run.</summary>
    [Fact]
    public async Task A_fix_whose_helper_never_ran_carries_the_code_once_and_its_steps_are_not_run()
    {
        var helper = new Helper(_ => new Launch(Script: Refuses("journal_busy")));
        var pc = new FakeSettings().Set("a", "off").Set("c", "off");
        pc.Privilege["c"] = "admin";
        var journal = Path.Combine(Path.GetTempPath(), "ot-helper-fail-tests", Guid.NewGuid().ToString("N"));
        await using var host = TestHost.StartActions([new FakeActionModule(new FakeSettingHandler(pc))],
            elevation: new BrokerElevation(Self, helper, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), journal), enableAdmin: true);
        var c = await host.ConnectAsync(minor: 3);
        var plan = await host.Server.Engine.Actions.CreateFixAsync("T", "W", "Claude",
            [new FixStepRequest("setting.set", new JsonObject { ["settingId"] = "a", ["value"] = "on" }, null, null),
             new FixStepRequest("setting.set", new JsonObject { ["settingId"] = "c", ["value"] = "on" }, null, null)], null, RequestedBy.User);
        var approved = await Act.Approve(c, plan);
        await c.WaitForEvent(e => e.Str("type") == "operation.state" && e["payload"].Str("planId") == plan.Str("planId") && e["payload"]!["step"] is null
            && e["payload"].Str("state") is "verified" or "failed" or "indeterminate" or "partial");
        var op = await c.Call("operation.get", new JsonObject { ["operationId"] = approved.Str("operationId") });
        Assert.Equal("partial", op.Str("state")); // the user step ran; the administrator step did not
        Assert.Equal(["verified", "skipped"], op["steps"]!.AsArray().Select(s => s.Str("state")));
        Assert.Null(op["steps"]![1]!["error"]);
        Assert.Equal(("journal_busy", "busy"), (op["error"].Str("code"), op["error"].Str("adminCase")));
        Assert.Null(op["error"]!["n"]);
        var after = await c.Call("action.get", new JsonObject { ["planId"] = plan.Str("planId") });
        Assert.Equal(("partial", "journal_busy", "busy"), (after.Str("status"), after["ineligible"].Str("code"), after["ineligible"].Str("adminCase")));
        Assert.Equal("off", pc.Values["c"]);
    }

    internal static Task<JsonObject> PreviewC(Client c) => c.Call("action.preview", new JsonObject
    {
        ["idempotencyKey"] = Guid.NewGuid().ToString(), ["actionId"] = "setting.set", ["parameters"] = new JsonObject { ["settingId"] = "c", ["value"] = "on" },
    });

    internal static async Task WaitUntil(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(50);
        Assert.True(done());
    }

    // ---------------------------------------------------------------- the one table

    /// <summary>Every helper code on the write, script and check paths has exactly one case, or is listed as keeping its own words.</summary>
    [Fact]
    public void Every_helper_code_has_one_case_or_keeps_its_own_words()
    {
        string[] codes =
        [
            // host (BrokerElevation)
            "bad_request", "action_not_allowed", "broker_missing", "nonce_reuse", "uac_cancelled", "untrusted_folder", "broker_not_started", "broker_timeout", "broker_mismatch",
            "different_admin", "server_mismatch", "session_mismatch", "broker_exited", "helper_busy", "bad_response", "interrupted", "malformed", "stopped",
            "not_admitted", "admin_unavailable",
            // broker (sessions, scripts, reads)
            "bad_nonce", "replayed", "journal_failed", "journal_busy", "version_mismatch", "plan_mismatch", "too_large", "no_record", "unreadable",
            "changed_since", "ineligible", "broker_cancelled", "write_timeout", "write_error", "pipe_lost", "check_not_allowed", "serialisation",
            "hash_mismatch", "managed", "policy_changed", "guard_*", "timeout",
            // engine
            "stale_plan", "launch_failed",
        ];
        foreach (var code in codes)
            Assert.True(AdminFailCases.Of(code) is not null ^ AdminFailCases.OwnWords.Contains(code), $"{code}: needs exactly one case, or a place in OwnWords");
        Assert.Equal(10, AdminFailCases.Keys.Count);
        Assert.All(AdminFailCases.Keys, k => Assert.Contains(k, AdminFailCases.Table.Values)); // every case is reached
        Assert.All(AdminFailCases.Table.Values, v => Assert.Contains(v, AdminFailCases.Keys));
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"var ADMIN_FAIL_CASES = \{(?<body>.*?)\};", System.Text.RegularExpressions.RegexOptions.Singleline)]
    private static partial System.Text.RegularExpressions.Regex FixtureTable();

    [System.Text.RegularExpressions.GeneratedRegex(@"(?<code>[a-z_]+):\s*'(?<key>[A-Za-z]+)'")]
    private static partial System.Text.RegularExpressions.Regex FixtureRow();

    /// <summary>The fixture's copy (ui/js/adapter-fixture-actions.js, ADMIN_FAIL_CASES) is exactly the host's table.</summary>
    [Fact]
    public void The_fixture_mirrors_the_one_table()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "OptimizationTool.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var js = File.ReadAllText(Path.Combine(dir!.FullName, "ui", "js", "adapter-fixture-actions.js"));
        var body = FixtureTable().Match(js);
        Assert.True(body.Success, "ADMIN_FAIL_CASES not found in adapter-fixture-actions.js");
        var rows = FixtureRow().Matches(body.Groups["body"].Value).ToDictionary(m => m.Groups["code"].Value, m => m.Groups["key"].Value);
        Assert.Equal(AdminFailCases.Table.OrderBy(k => k.Key), rows.OrderBy(k => k.Key));
    }
}
