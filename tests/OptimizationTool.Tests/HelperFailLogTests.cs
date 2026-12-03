using System.IO.Pipes;
using System.Text.Json.Nodes;
using OptimizationTool.Engine.Actions;
using OptimizationTool.Engine.Agent;
using OptimizationTool.Host.Elevation;
using OptimizationTool.Transport.Logging;
using OptimizationTool.Windows.Actions.Broker;
using static OptimizationTool.Tests.HelperFailureTests;

namespace OptimizationTool.Tests;

/// <summary>
/// m9 §20.12, decision 8: every administrator-helper failure on the write and checks paths logs one Warn with its
/// site, its code and its case (adminCase); the engine's end lines carry the real code; an exit is logged by its name (or
/// its number) with requestSent; "result unknown" fires only when the exit can't prove nothing was written. Driven on the
/// fake helper of <see cref="HelperFailureTests"/> (a scripted pipe client in this process): nothing is elevated, no UAC
/// prompt appears and nothing touches this PC. No line carries a path, a user name or a PC name.
/// </summary>
[Collection(AppLogCurrentCollection.Name)]
public sealed class HelperFailLogTests : IDisposable
{
    private static readonly string Self = Environment.ProcessPath!;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ot-tests", "helperlog-" + Guid.NewGuid().ToString("N"));
    private readonly StringWriter _echo = new();

    public HelperFailLogTests()
    {
        Directory.CreateDirectory(_dir);
        // A scrubber that knows no names: what the lines say is what the code wrote, so a leak shows.
        AppLog.Open("host", null, devLog: false, _echo, makeCurrent: true, scrubber: LogScrubber.None);
    }

    public void Dispose()
    {
        AppLog.Open("none", null, devLog: false, makeCurrent: true);
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string[] Lines()
    {
        lock (_echo) return _echo.ToString().Split('\n');
    }

    /// <summary>The one line of <paramref name="site"/> holding <paramref name="text"/>, at <paramref name="level"/>.</summary>
    private string AssertLine(string site, string text, string level = "WARN")
    {
        var line = Assert.Single(Lines(), l => l.Contains("[" + site + "]", StringComparison.Ordinal) && l.Contains(text, StringComparison.Ordinal));
        Assert.Contains($" {level} ", line, StringComparison.Ordinal);
        return line;
    }

    private void AssertNoLine(string text) => Assert.DoesNotContain(Lines(), l => l.Contains(text, StringComparison.Ordinal));

    /// <summary>Host-level broker lines (not the engine's end lines) that name this code.</summary>
    private int BrokerLinesWith(string code) => Lines().Count(l => l.Contains(" broker: ", StringComparison.Ordinal) && l.Contains("reason=" + code + " ", StringComparison.Ordinal));

    /// <summary>Nothing that identifies the PC or its user, and no path, is in the log.</summary>
    private void AssertClean()
    {
        var log = string.Join("\n", Lines());
        foreach (var bad in new[] { _dir, Path.GetTempPath().TrimEnd('\\'), Self, Environment.UserName, Environment.MachineName, @":\" })
            Assert.DoesNotContain(bad, log, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task Eventually(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(25);
    }

    private async Task<(TestHost Host, Client C, FakeSettings Pc)> WriteHost(Helper helper, bool missing = false, TimeSpan? exitWait = null, TimeSpan? connect = null)
    {
        var pc = new FakeSettings().Set("c", "off").Set("d", "off");
        pc.Privilege["c"] = "admin";
        pc.Privilege["d"] = "admin";
        var elevation = new BrokerElevation(missing ? Path.Combine(_dir, "missing.exe") : Self, helper, connect ?? TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), _dir)
            { ExitWait = exitWait ?? TimeSpan.FromSeconds(5) };
        var host = TestHost.StartActions([new FakeActionModule(new FakeSettingHandler(pc))], elevation: elevation, enableAdmin: true);
        return (host, await host.ConnectAsync(minor: 3), pc);
    }

    // ---------------------------------------------------------------- writes

    [Theory]
    [InlineData("missing", "broker_missing", "helperMissing", "broker: refused reason=broker_missing adminCase=helperMissing", ErrorSites.BrokerRefused)]
    [InlineData("journal", "journal_failed", "helperMissing", "broker: refused after request reason=journal_failed adminCase=helperMissing plan=", ErrorSites.BrokerAnswerRefused)]
    [InlineData("busy", "journal_busy", "busy", "broker: refused after request reason=journal_busy adminCase=busy plan=", ErrorSites.BrokerAnswerRefused)]
    [InlineData("other_account", "different_admin", "otherAccount", "broker: refused after request reason=different_admin adminCase=otherAccount plan=", ErrorSites.BrokerAnswerRefused)]
    [InlineData("replayed", "replayed", "internal", "broker: refused after request reason=replayed adminCase=internal plan=", ErrorSites.BrokerAnswerRefused)]
    [InlineData("version", "version_mismatch", "helperMissing", "broker: refused after request reason=version_mismatch adminCase=helperMissing plan=", ErrorSites.BrokerAnswerRefused)]
    public async Task A_write_refusal_logs_its_code_and_case_once_and_the_end_line_carries_them(string kind, string code, string adminCase, string text, string site)
    {
        var helper = new Helper(_ => kind == "missing" ? new Launch() : new Launch(Script: Refuses(code)));
        var (host, c, pc) = await WriteHost(helper, missing: kind == "missing");
        await using (host)
        {
            var op = await Act.Approve(c, await PreviewC(c));
            Assert.Equal(code, op["error"].Str("code"));
            AssertLine(site, text);
            Assert.Equal(1, BrokerLinesWith(code)); // one event, one host line
            AssertLine(ErrorSites.ActionOpFailed, $"action: op {op.Str("operationId")} failed {code} adminCase={adminCase}");
            Assert.Equal(0, pc.Writes);
        }
        AssertClean();
    }

    /// <summary>The helper exits before it connects: OpenAsync's one "not started" Warn; the exit itself is Info, by name, requestSent=no.</summary>
    [Fact]
    public async Task A_helper_that_exits_before_connecting_logs_one_not_started_line()
    {
        var helper = new Helper(_ => new Launch(Connects: false, Exit: BrokerExit.BadArguments, Stays: false));
        var (host, c, _) = await WriteHost(helper);
        await using (host)
        {
            var op = await Act.Approve(c, await PreviewC(c));
            Assert.Equal("bad_request", op["error"].Str("code"));
            AssertLine(ErrorSites.BrokerNotConnected, "broker: not started reason=bad_request adminCase=internal ms=");
            AssertLine(ErrorSites.BrokerExitError, "broker: exit=bad_arguments requestSent=no", "INFO");
            Assert.Equal(1, BrokerLinesWith("bad_request"));
            Assert.Single(Lines(), l => l.Contains(" WARN ", StringComparison.Ordinal) && l.Contains(" broker: ", StringComparison.Ordinal));
            AssertNoLine("not started after request");
            AssertNoLine("result unknown");
        }
        AssertClean();
    }

    /// <summary>No answer, and the exit proves nothing was written: "not started after request" with the exit's name; never "result unknown".</summary>
    [Theory]
    [InlineData(BrokerExit.ServerMismatch, "server_mismatch", "server_mismatch")]
    [InlineData(BrokerExit.SessionMismatch, "session_mismatch", "session_mismatch")]
    [InlineData(BrokerExit.NothingWritten, "broker_exited", "nothing_written")]
    [InlineData(BrokerExit.SetupFailed, "broker_exited", "setup_failed")]
    [InlineData(BrokerExit.BadArguments, "bad_request", "bad_arguments")]
    public async Task A_proven_nothing_written_exit_after_the_request_is_not_started_and_not_unknown(int exit, string code, string name)
    {
        var helper = new Helper(_ => new Launch(Exit: exit, Script: ReadsThenDrops));
        var (host, c, _) = await WriteHost(helper);
        await using (host)
        {
            var op = await Act.Approve(c, await PreviewC(c));
            Assert.Equal(("failed", code), (op.Str("state"), op["error"].Str("code")));
            AssertLine(ErrorSites.BrokerNotStartedAfterRequest,
                $"broker: not started after request reason={code} adminCase={AdminFailCases.Of(code)} exit={name} requestSent=yes");
            AssertNoLine("result unknown");
            Assert.Equal(1, BrokerLinesWith(code));
            if (exit != BrokerExit.NothingWritten) AssertLine(ErrorSites.BrokerExitError, $"broker: exit={name} requestSent=yes", "INFO");
        }
        AssertClean();
    }

    /// <summary>No answer and an exit that may have written (0, 1, the broker's exception, anything unknown): "result unknown" fires; the exit is Warn.</summary>
    [Theory]
    [InlineData(1, "1")]
    [InlineData(0, "0")]
    [InlineData(255, "255")]
    [InlineData(BrokerExit.Exception, "exception")]
    public async Task A_may_have_written_exit_after_the_request_logs_result_unknown(int exit, string name)
    {
        var helper = new Helper(_ => new Launch(Exit: exit, Script: ReadsThenDrops));
        var (host, c, _) = await WriteHost(helper, exitWait: TimeSpan.FromSeconds(2));
        await using (host)
        {
            var op = await Act.Approve(c, await PreviewC(c));
            Assert.Equal("indeterminate", op.Str("state"));
            AssertLine(ErrorSites.BrokerNoAnswer, "broker: result unknown reason=broker_timeout adminCase=noStart");
            AssertNoLine("not started after request");
            await Eventually(() => Lines().Any(l => l.Contains("broker: exit=", StringComparison.Ordinal)));
            AssertLine(ErrorSites.BrokerExitError, $"broker: exit={name} requestSent=yes");
        }
        AssertClean();
    }

    /// <summary>The engine's deadline passes while another helper holds the exclusion: the host's helper_busy line, the engine's deadline line, the end line.</summary>
    [Fact]
    public async Task A_deadline_while_the_helper_is_busy_logs_helper_busy_and_the_deadline()
    {
        Helper? helper = null;
        helper = new Helper(_ => new Launch(Exit: BrokerExit.Wrote, Script: async (p, n) =>
        {
            await AnswerVerified(p, n);
            await helper!.Linger.Task; // still running: the exclusion is held
        }));
        var (host, c, _) = await WriteHost(helper);
        await using (host)
        {
            Assert.Equal("verified", (await Act.Approve(c, await PreviewC(c))).Str("state"));
            host.Server.Engine.Actions.ElevationWaitSeam = TimeSpan.FromMilliseconds(300);
            var second = await c.Call("action.preview", new JsonObject
            {
                ["idempotencyKey"] = Guid.NewGuid().ToString(), ["actionId"] = "setting.set", ["parameters"] = new JsonObject { ["settingId"] = "d", ["value"] = "on" },
            });
            var op = await Act.Approve(c, second);
            Assert.Equal("helper_busy", op["error"].Str("code"));
            AssertLine(ErrorSites.BrokerRefused, "broker: not started reason=helper_busy adminCase=busy");
            AssertLine(ErrorSites.ActionElevationNotStarted, "action: deadline passed; the helper call ended not started reason=helper_busy adminCase=busy", "INFO");
            AssertLine(ErrorSites.ActionOpFailed, $"action: op {op.Str("operationId")} failed helper_busy adminCase=busy");
            Assert.Equal(1, BrokerLinesWith("helper_busy"));
            helper.Linger.SetResult();
        }
        AssertClean();
    }

    /// <summary>A fix whose helper session never ran: the end line carries the session's code and case.</summary>
    [Fact]
    public async Task A_fix_whose_helper_never_ran_logs_the_session_code()
    {
        var helper = new Helper(_ => new Launch(Script: Refuses("journal_busy")));
        var (host, c, _) = await WriteHost(helper);
        await using (host)
        {
            var plan = await host.Server.Engine.Actions.CreateFixAsync("T", "W", "Claude",
                [new FixStepRequest("setting.set", new JsonObject { ["settingId"] = "c", ["value"] = "on" }, null, null)], null, RequestedBy.User);
            var approved = await Act.Approve(c, plan);
            await c.WaitForEvent(e => e.Str("type") == "operation.state" && e["payload"].Str("planId") == plan.Str("planId") && e["payload"]!["step"] is null
                && e["payload"].Str("state") is "verified" or "failed" or "indeterminate" or "partial");
            AssertLine(ErrorSites.BrokerAnswerRefused, "broker: refused after request reason=journal_busy adminCase=busy plan=");
            AssertLine(ErrorSites.FixOpFailed, $"fix: op {approved.Str("operationId")} failed journal_busy session=journal_busy adminCase=busy");
            Assert.Equal(1, BrokerLinesWith("journal_busy"));
        }
        AssertClean();
    }

    // ---------------------------------------------------------------- checks (the host's read path)

    private static ElevatedReadRequest Read() => new("req-0001", [new(1, AdminChecks.DefenderHistory, AdminChecks.Find(AdminChecks.DefenderHistory)!.Version, null)]);

    private BrokerElevation Reads(Helper helper, bool enabled = true, bool missing = false) =>
        new(missing ? Path.Combine(_dir, "missing.exe") : Self, helper, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), _dir)
            { AdminChecksEnabled = enabled, ExitWait = TimeSpan.FromSeconds(5) };

    [Theory]
    [InlineData("off", "admin_unavailable", "none")]
    [InlineData("bad", "bad_request", "internal")]
    [InlineData("missing", "broker_missing", "helperMissing")]
    public async Task Checks_refused_before_launch_log_their_code_and_case(string kind, string code, string adminCase)
    {
        var helper = new Helper(_ => new Launch());
        var request = kind == "bad" ? new ElevatedReadRequest("bad id!", Read().Checks) : Read();
        var result = await Reads(helper, enabled: kind != "off", missing: kind == "missing").RunReadAsync(request, CancellationToken.None);
        Assert.Equal(("not_started", code), (result.State, result.Code));
        AssertLine(ErrorSites.BrokerRefused, $"broker: read refused reason={code} adminCase={adminCase}");
        Assert.Equal(0, helper.Launches);
        AssertClean();
    }

    private static Func<NamedPipeClientStream, string, Task> ReadFrames(Func<string, string, JsonObject[]> frames) => async (p, n) =>
    {
        var req = BrokerReadRequest.Parse(await BrokerProtocol.ReadAsync(p, CancellationToken.None))!;
        foreach (var f in frames(n, req.RequestId)) await BrokerProtocol.WriteAsync(p, f, CancellationToken.None);
    };

    private static readonly BrokerReadCoverage None = new(false, 0, 0);

    [Fact]
    public async Task A_checks_refusal_from_the_helper_logs_its_code_and_case()
    {
        var helper = new Helper(_ => new Launch(Script: ReadFrames((n, id) =>
            [BrokerReadFrames.Result(n, id, 1, 1, "failed", "journal_busy", None, []), BrokerReadFrames.End(n, id, 2, "refused", "journal_busy")])));
        var result = await Reads(helper).RunReadAsync(Read(), CancellationToken.None);
        Assert.Equal(("refused", "journal_busy"), (result.State, result.Code));
        AssertLine(ErrorSites.BrokerAnswerRefused, "broker: read end=refused reason=journal_busy adminCase=busy checks=1:failed/journal_busy");
        Assert.Equal(1, BrokerLinesWith("journal_busy"));
        AssertClean();
    }

    [Fact]
    public async Task An_unparsed_checks_refusal_logs_its_code_and_case()
    {
        var helper = new Helper(_ => new Launch(Script: ReadFrames((n, _) => [BrokerReadFrames.End(n, null, 1, "refused", "check_not_allowed")])));
        var result = await Reads(helper).RunReadAsync(Read(), CancellationToken.None);
        Assert.Equal(("refused", "check_not_allowed"), (result.State, result.Code));
        AssertLine(ErrorSites.BrokerAnswerRefused, "broker: read refused unparsed reason=check_not_allowed adminCase=internal");
        AssertClean();
    }

    /// <summary>Gap 4: the helper's checks watchdog (a check past its 60 s) is Warn with its own site.</summary>
    [Fact]
    public async Task The_checks_watchdog_timeout_logs_at_warn()
    {
        var helper = new Helper(_ => new Launch(Script: ReadFrames((n, id) =>
            [BrokerReadFrames.Started(n, id, 1), BrokerReadFrames.Result(n, id, 2, 1, "failed", "timeout", None, []), BrokerReadFrames.End(n, id, 3, "timeout", "timeout")])));
        var result = await Reads(helper).RunReadAsync(Read(), CancellationToken.None);
        Assert.Equal("timeout", result.State);
        AssertLine(ErrorSites.BrokerCheckTimeout, "broker: read end=timeout reason=timeout adminCase=tooLong checks=1:failed/timeout");
        AssertClean();
    }

    [Fact]
    public async Task Checks_whose_helper_exit_proves_it_never_read_log_not_started_after_request()
    {
        var helper = new Helper(_ => new Launch(Exit: BrokerExit.ServerMismatch, Script: ReadsThenDrops));
        var result = await Reads(helper).RunReadAsync(Read(), CancellationToken.None);
        Assert.Equal(("not_started", "server_mismatch"), (result.State, result.Code));
        AssertLine(ErrorSites.BrokerNotStartedAfterRequest, "broker: read not started after request reason=server_mismatch adminCase=helperMissing exit=server_mismatch requestSent=yes");
        AssertClean();
    }

    // ---------------------------------------------------------------- checks (how the request ended)

    [Theory]
    [InlineData("not_started", "broker_missing", "failed", "WARN", "helperMissing")]
    [InlineData("declined", "uac_cancelled", "declined", "INFO", "promptDeclined")]
    [InlineData("complete", null, "complete", "INFO", "none")]
    public async Task A_checks_request_end_logs_its_state_code_and_case(string session, string? code, string state, string level, string adminCase)
    {
        await using (var r = await AdminChecksTests.Start())
        {
            var taskId = await AdminChecksTests.NewTask(r);
            var a = await AdminChecksTests.Check(r, taskId, AdminChecks.StorageHealth, null);
            var requestId = AdminChecksTests.RequestOf(r, a.Str("operationId"));
            if (session != "complete")
                r.Reads.Script = (req, _) => Task.FromResult(new ElevatedReadResult(session, code,
                    [.. req.Checks.Select(c => new ElevatedCheckResult(c.N, session == "declined" ? "cancelled" : "failed", code, new ElevatedReadCoverage(false, 0, 0), []))],
                    session != "not_started"));
            await AdminChecksTests.Approve(r, requestId, 1);
            await AdminChecksTests.WaitChecks(r, requestId, state);
            AssertLine(ErrorSites.AdminChecksEnded, $"agent: checks request {requestId} ended state={state} reason={code ?? "none"} adminCase={adminCase}", level);
        }
        AssertClean();
    }

    // ---------------------------------------------------------------- the words

    [Theory]
    [InlineData(BrokerExit.Wrote, "wrote")]
    [InlineData(BrokerExit.NothingWritten, "nothing_written")]
    [InlineData(BrokerExit.BadArguments, "bad_arguments")]
    [InlineData(BrokerExit.Exception, "exception")]
    [InlineData(BrokerExit.ServerMismatch, "server_mismatch")]
    [InlineData(BrokerExit.SessionMismatch, "session_mismatch")]
    [InlineData(BrokerExit.SetupFailed, "setup_failed")]
    [InlineData(4, "4")]
    [InlineData(5, "5")]
    [InlineData(6, "6")]
    [InlineData(1, "1")]
    [InlineData(null, "unknown")]
    public void An_exit_is_logged_by_its_name_or_its_number(int? exit, string name) => Assert.Equal(name, BrokerElevation.ExitName(exit));

    [Theory]
    [InlineData("journal_busy", "reason=journal_busy adminCase=busy")]
    [InlineData("bad_response", "reason=bad_response adminCase=none")]
    [InlineData(null, "reason=none adminCase=none")]
    public void Why_is_the_code_and_its_case(string? code, string words) => Assert.Equal(words, BrokerElevation.Why(code));
}
