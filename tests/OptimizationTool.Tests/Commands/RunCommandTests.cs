using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using OptimizationTool.Engine;
using OptimizationTool.Engine.Actions.Scripts;
using OptimizationTool.Engine.Agent;
using OptimizationTool.Engine.Commands;
using static OptimizationTool.Tests.Commands.CommandTestKit;

namespace OptimizationTool.Tests.Commands;

/// <summary>
/// m9 Â§21 phase 1 part D: run_command, the command trail, the runaway limits and the worker's life cycle, over a real pipe
/// with a fake command worker. No powershell.exe starts and nothing on the PC changes: parses come from the captured 5.1
/// fixtures or hand-written ASTs, and runs return scripted output.
/// </summary>
public sealed class RunCommandTests : IDisposable
{
    private const string OwnMac = "A4-C3-F0-11-22-33", NeighbourMac = "00-1A-2B-3C-4D-5E";
    private static readonly ScrubIdentity Identity = new(["jamie"], ["DESKTOP-K7Q2"], [@"C:\Users\jamie"]);

    private readonly string _bin = Path.Combine(Path.GetTempPath(), "ot-tests", "cli-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_bin)) Directory.Delete(_bin, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ---------------------------------------------------------------- fakes

    /// <summary>A command worker that never starts PowerShell: parses from fixtures, runs from a script.</summary>
    internal sealed class FakeWorker : ICommandWorker
    {
        public ConcurrentQueue<string> Parsed { get; } = new();
        public ConcurrentQueue<(CommandSpec Spec, CommandRunLimits Limits)> Runs { get; } = new();
        public ConcurrentDictionary<string, string> Asts { get; } = new(StringComparer.Ordinal);
        public Func<CommandSpec, CancellationToken, Task<CommandRunResult>> Run { get; set; } =
            (_, _) => Task.FromResult(new CommandRunResult(CommandRunState.Done, 0, "ok", false, null));
        public volatile bool Disposed;
        public IReadOnlySet<string> Offered { get; set; } = new HashSet<string>(
            CommandManifest.Default.Cmdlets.Values.Select(c => c.Name).Concat(CommandManifest.Default.Natives.Keys), StringComparer.OrdinalIgnoreCase);

        public Task<PsParse> ParseAsync(string text, CancellationToken ct)
        {
            Parsed.Enqueue(text);
            if (Asts.TryGetValue(text, out var json)) return Task.FromResult(PsParse.FromJson(json));
            return Task.FromResult(AllFixtures.TryGetValue(text, out var captured) ? PsParse.FromJson(captured) : PsParse.Unavailable);
        }

        public Task<CommandRunResult> RunAsync(CommandSpec spec, CommandRunLimits limits, IProgress<string>? lines, CancellationToken ct)
        {
            Runs.Enqueue((spec, limits));
            return Run(spec, ct);
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    internal sealed class FakeWorkers : ICommandWorkerFactory
    {
        public bool Available { get; set; } = true;
        public Action<FakeWorker>? Setup { get; set; }
        public ConcurrentQueue<(string TaskId, FakeWorker? Worker)> Starts { get; } = new();

        public ICommandWorker? Start(string taskId)
        {
            FakeWorker? w = null;
            if (Available)
            {
                w = new FakeWorker();
                Setup?.Invoke(w);
            }
            Starts.Enqueue((taskId, w));
            return w;
        }

        public FakeWorker Of(string taskId) => Starts.Single(s => s.TaskId == taskId).Worker!;
    }

    private sealed record Rig(TestHost Host, Client C, string ReportId, FakeWorkers Workers, FakeCli Cli) : IAsyncDisposable
    {
        public AgentService Agent => Host.Server.Engine.Agent;
        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }

    private static Task<Rig> Start(FakeWorkers? workers = null, ScrubIdentity? identity = null, params IProviderAdapter[] providers) =>
        StartWith(workers, identity, null, providers);

    private static async Task<Rig> StartWith(FakeWorkers? workers, ScrubIdentity? identity, TimeSpan? headlessLimit, IProviderAdapter[] providers)
    {
        workers ??= new FakeWorkers();
        var cli = new FakeCli();
        var o = AgentSetup.Options(null, providers.Length == 0 ? [new FakeProvider("anthropic_api")] : providers);
        var agent = new AgentOptions
        {
            Providers = o.Providers, Credentials = o.Credentials, Project = o.Project, RetryDelay = o.RetryDelay, McpExecutablePath = o.McpExecutablePath,
            CliRunner = cli, CommandWorkers = workers, OwnMacs = () => [OwnMac], CommandIdentity = () => (identity ?? Identity, null),
            HeadlessRunLimit = headlessLimit,
        };
        var host = TestHost.StartAgent(agent, [.. FakeAudit.Modules(new FakeWorld(), new CollectorOptions(), sampler: false)]);
        var c = await host.ConnectAsync();
        var reportId = await AgentSetup.Report(c);
        await AgentSetup.SetKey(c);
        return new Rig(host, c, reportId, workers, cli);
    }

    private static async Task<string> NewTask(Rig r, JsonObject? grant = null) => (await AgentSetup.StartTask(r.C, r.ReportId, grant: grant)).Str("taskId");

    private static JsonObject Args(string command, string why = "To see what runs.") => new() { ["command"] = command, ["why"] = why };

    private static Task<JsonObject> Run(Rig r, string taskId, string command, string? turnId = "turn-test-1", CancellationToken ct = default) =>
        r.Agent.CallToolAsync(taskId, Diagnostics.RunCommand, Args(command), "in_app", turnId, ct);

    private static List<JsonObject> Trail(Rig r, string taskId) =>
        [.. r.C.Events.Where(e => e.Str("stream") == "task:" + taskId && e.Str("type") == AgentService.CommandEvent).Select(e => e["payload"]!.AsObject())];

    private static async Task Until(Func<bool> condition, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The condition did not hold in time.");
            await Task.Delay(10);
        }
    }

    private static void AssertNotRun(JsonObject result, string? classification, string reason)
    {
        Assert.Null(result["error"]);
        Assert.Equal("not_run", result.Str("state"));
        Assert.Equal(classification, result["classification"]?.GetValue<string>());
        Assert.Equal(reason, result.Str("reason"));
        Assert.StartsWith("Not run:", result.Str("message"));
        Assert.Matches("^cmd-[0-9a-f]{16}$", result.Str("commandId"));
        SchemaTests.AssertValid("tool-result", result);
    }

    // ---------------------------------------------------------------- a read-only command runs

    [Fact]
    public async Task ReadOnly_RunsItsSpec_AndTheSameFilteredTextGoesToTheTrailAndTheAI()
    {
        var workers = new FakeWorkers
        {
            Setup = w => w.Run = (_, _) => Task.FromResult(new CommandRunResult(CommandRunState.Done, 0,
                $"Name      Owner  Mac\nsvchost   jamie  {OwnMac}\nrouter    -      {NeighbourMac}\nprofile   C:\\Users\\jamie\\AppData\\Local\\Temp\n", false, null)),
        };
        await using var r = await Start(workers);
        var taskId = await NewTask(r);
        Assert.Empty(r.Workers.Starts); // nothing starts before the first command

        var result = await Run(r, taskId, "Get-Process");
        Assert.Equal("done", result.Str("state"));
        Assert.Equal(0, (int)result["exitCode"]!);
        Assert.Equal(AgentService.UntrustedNote, result.Str("untrusted"));
        SchemaTests.AssertValid("tool-result", result);
        var output = result.Str("output");
        Assert.DoesNotContain("jamie", output);
        Assert.Contains("<user>", output);
        Assert.Contains(@"%LOCALAPPDATA%\Temp", output);
        Assert.Contains(OwnMac, output); // the PC's own adapter address is shown
        Assert.DoesNotContain(NeighbourMac, output); // another device's is masked
        Assert.Contains("<mac1>", output);
        Assert.Equal(1, (int)result["masked"]!);

        // The worker ran the classifier's spec under the 30 s limit.
        var worker = r.Workers.Of(taskId);
        var (spec, limits) = Assert.Single(worker.Runs);
        Assert.Equal("Get-Process", spec.Statements.Single().Pipeline.Single().Name);
        Assert.Equal(TimeSpan.FromSeconds(30), limits.Timeout);
        Assert.Equal(AgentService.MaxRawCommandBytes, limits.MaxOutputBytes);

        // The trail: live (running, then done), with the command as run and the same filtered text the AI got.
        var trail = Trail(r, taskId);
        Assert.Equal(["running", "done"], trail.Select(t => t.Str("state")));
        Assert.All(trail, t => Assert.Equal(result.Str("commandId"), t.Str("id")));
        Assert.Equal("Get-Process", trail[1].Str("command"));
        Assert.Equal("To see what runs.", trail[1].Str("why"));
        Assert.Equal(output, trail[1].Str("output"));
        Assert.False(trail[1]["admin"]!.GetValue<bool>());
        foreach (var e in r.C.Events.Where(e => e.Str("type") == AgentService.CommandEvent)) SchemaTests.AssertValid("event", e);

        // Kept on the task: a reopened task shows it.
        var got = await r.C.Call("agent.get", new JsonObject { ["taskId"] = taskId });
        var item = Assert.Single(got["commands"]!.AsArray())!;
        Assert.Equal(output, item.Str("output"));
        Assert.Equal("done", item.Str("state"));
        SchemaTests.AssertValid("agent-task", got);

        // The AI's tool event, as any other tool; its bytes count on the command output budget, not on totalBytes.
        Assert.Contains(r.C.Events, e => e.Str("type") == "agent.tool" && e["payload"].Str("tool") == "run_command" && e["payload"].Str("status") == "complete");
        Assert.Equal(0L, (long)got["used"]!["bytesShared"]!);
        Assert.True((long)got[AgentService.CommandBytesField]! > 0);
    }

    [Fact]
    public async Task CommandOutput_HasItsOwnBudget_PastItTheAIGetsAPlainCode_AndTheTrailStillShowsTheOutput()
    {
        var big = string.Join("\n", Enumerable.Range(0, 600).Select(i => $"line {i:D4} " + new string('x', 48)));
        var workers = new FakeWorkers { Setup = w => w.Run = (_, _) => Task.FromResult(new CommandRunResult(CommandRunState.Done, 0, big, false, null)) };
        await using var r = await Start(workers);
        var taskId = await NewTask(r);

        // Far more than the other tools' 128 KB: the task is never exhausted by command output.
        var shown = 0;
        JsonObject result;
        while ((result = await Run(r, taskId, "Get-Process"))["output"] is not null)
        {
            shown++;
            Assert.True(shown < AgentService.MaxCommandsPerAsk);
        }
        Assert.True(shown * 16 * 1024 > new Limits().TotalBytes);
        Assert.Equal(("done", 0, AgentService.OutputBudgetUsed), (result.Str("state"), (int)result["exitCode"]!, result.Str("code")));
        Assert.Contains("output budget for this task is used up", result.Str("message"));
        Assert.Null(result["error"]);
        SchemaTests.AssertValid("tool-result", result);
        Assert.Equal(big[..20], Trail(r, taskId)[^1].Str("output")[..20]); // the user's trail still shows it

        var task = await r.C.Call("agent.get", new JsonObject { ["taskId"] = taskId });
        Assert.Equal("active", task.Str("status"));
        Assert.Equal(0L, (long)task["used"]!["bytesShared"]!);
        Assert.True((long)task[AgentService.CommandBytesField]! <= AgentService.MaxCommandOutputBytes + 1024);
        // The other tools keep their own budget.
        Assert.Null((await r.Agent.CallToolAsync(taskId, "list_capabilities", new JsonObject(), "in_app", "turn-test-1", default))["error"]);
        // A command that is refused still says why.
        AssertNotRun(await Run(r, taskId, "$x = Get-Process"), "change", CommandReasons.Assignment);
    }

    [Fact]
    public async Task ANonZeroExitCode_OrATimeout_IsFailed_AndTheLongReadsGet120Seconds()
    {
        var workers = new FakeWorkers
        {
            Setup = w =>
            {
                w.Asts["Get-ComputerInfo"] = Root(Pipe(Cmd("Get-ComputerInfo")));
                w.Run = (spec, _) => Task.FromResult(spec.Statements[0].Pipeline[0].Kind == SpecKinds.Native
                    ? new CommandRunResult(CommandRunState.Done, 1, "The requested operation requires elevation.", false, null)
                    : new CommandRunResult(CommandRunState.TimedOut, null, "partial", true, null));
            },
        };
        await using var r = await Start(workers);
        var taskId = await NewTask(r);

        var native = await Run(r, taskId, "ipconfig /all");
        Assert.Equal(("failed", 1), (native.Str("state"), (int)native["exitCode"]!));
        var info = await Run(r, taskId, "Get-ComputerInfo");
        Assert.Equal(("failed", "timed_out"), (info.Str("state"), info.Str("code")));
        Assert.True(info["truncated"]!.GetValue<bool>());
        var runs = r.Workers.Of(taskId).Runs.ToList();
        Assert.Equal(TimeSpan.FromSeconds(30), runs[0].Limits.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(120), runs[1].Limits.Timeout);
        Assert.Equal(["failed", "failed"], Trail(r, taskId).Where(t => t.Str("state") != "running").Select(t => t.Str("state")));
    }

    // ---------------------------------------------------------------- placeholders, characters, statements

    [Fact]
    public async Task Placeholders_AreExpandedBeforeTheParse_AndTheTrailShowsTheRealValues()
    {
        var workers = new FakeWorkers
        {
            Setup = w => w.Asts["Get-Process -Name jamie"] = Root(Pipe(Cmd("Get-Process", Param("Name"), Word("jamie")))),
        };
        await using var r = await Start(workers);
        var taskId = await NewTask(r);

        var result = await Run(r, taskId, "Get-Process -Name <user>");
        Assert.Equal("done", result.Str("state"));
        var worker = r.Workers.Of(taskId);
        Assert.Equal("Get-Process -Name jamie", Assert.Single(worker.Parsed)); // parsed with the real value
        var parameter = Assert.Single(Assert.Single(worker.Runs).Spec.Statements[0].Pipeline[0].Parameters);
        Assert.Equal(("Name", "jamie"), (parameter.Name, parameter.Value!.GetValue<string>()));
        Assert.Equal("Get-Process -Name jamie", Trail(r, taskId)[^1].Str("command")); // shown exactly as run
        // The AI's own call (its tool event) keeps the placeholder it wrote.
        Assert.Contains(r.C.Events, e => e.Str("type") == "agent.tool" && e["payload"]!["arguments"].Str("command") == "Get-Process -Name <user>");
    }

    [Theory]
    [InlineData("Get-Process -Name <secret>", PlaceholderExpansionException.MaskedValue)]
    [InlineData("Get-NetNeighbor -LinkLayerAddress <mac1>", PlaceholderExpansionException.MaskedValue)]
    [InlineData("Get-Process -Name <user7>", PlaceholderExpansionException.UnknownPlaceholder)]
    public async Task AnExpansionRefusal_IsAClearResult_AndNothingParses(string command, string code)
    {
        await using var r = await Start();
        var taskId = await NewTask(r);
        AssertNotRun(await Run(r, taskId, command), null, code);
        Assert.All(r.Workers.Starts, s => Assert.Empty(s.Worker!.Parsed));
        Assert.Empty(Trail(r, taskId));
    }

    [Fact]
    public async Task AValueThatWouldBreakTheQuoting_IsRefused_AsUnsafeValue()
    {
        await using var r = await Start(identity: new ScrubIdentity(["jo'anne"], ["DESKTOP-K7Q2"], [@"C:\Users\jo'anne"]));
        var taskId = await NewTask(r);
        AssertNotRun(await Run(r, taskId, "Get-ChildItem -Path %USERPROFILE%"), null, PlaceholderExpansionException.UnsafeValue);
        Assert.Empty(Trail(r, taskId));
    }

    [Theory]
    [InlineData("Get-Process\u200B")] // zero-width space (format)
    [InlineData("Get-Process\u202E")] // right-to-left override (format)
    [InlineData("Get-Process\u0007")] // bell (control)
    [InlineData("Get-Process\u0000")] // NUL (control)
    public async Task ControlAndFormatCharacters_AreRefusedBeforeTheParse(string command)
    {
        await using var r = await Start();
        var taskId = await NewTask(r);
        var result = await Run(r, taskId, command);
        AssertNotRun(result, "blocked", CommandReasons.ForbiddenCharacter);
        Assert.StartsWith("U+", result.Str("detail"));
        Assert.Empty(r.Workers.Starts); // refused before the worker was needed
    }

    [Fact]
    public async Task TabAndNewLines_PassTheCharacterGate()
    {
        await using var r = await Start();
        var taskId = await NewTask(r);
        var result = await Run(r, taskId, "Get-Process\t-Name svchost\r\nGet-Service");
        AssertNotRun(result, "change", CommandReasons.ParserUnavailable); // reached the parser (no captured parse: fail closed)
        Assert.Single(r.Workers.Of(taskId).Parsed);
    }

    [Fact]
    public async Task MoreThanFiveStatements_AreRefused()
    {
        const string six = "Get-Process; Get-Process; Get-Process; Get-Process; Get-Process; Get-Process";
        var gp = Pipe(Cmd("Get-Process"));
        var workers = new FakeWorkers { Setup = w => w.Asts[six] = Root(gp, gp, gp, gp, gp, gp) };
        await using var r = await Start(workers);
        var taskId = await NewTask(r);
        var result = await Run(r, taskId, six);
        AssertNotRun(result, "change", CommandReasons.TooManyStatements);
        Assert.Equal("6", result.Str("detail"));
        Assert.Empty(r.Workers.Of(taskId).Runs);
    }

    // ---------------------------------------------------------------- verdicts

    [Theory]
    [InlineData("$x = Get-Process", "change", CommandReasons.Assignment)]
    [InlineData("Get-Process > C:\\out.txt", "change", CommandReasons.Redirection)]
    [InlineData("Test-Path \\\\evil\\share", "blocked", CommandReasons.UncPath)]
    [InlineData("Get-BitLockerVolume", "readOnly", "needs_admin")]
    public async Task OnlyAReadOnlyVerdictRuns_EveryOtherComesBackWithItsReason(string command, string classification, string reason)
    {
        await using var r = await Start();
        var taskId = await NewTask(r);
        AssertNotRun(await Run(r, taskId, command), classification, reason);
        Assert.Empty(r.Workers.Of(taskId).Runs);
        Assert.Empty(Trail(r, taskId));
    }

    [Fact]
    public async Task ACommandNotOfferedOnThisPc_IsNotRun_WithItsOwnCode_NeverAsAChange()
    {
        await using var r = await Start(new FakeWorkers { Setup = w => w.Offered = new HashSet<string>(StringComparer.OrdinalIgnoreCase) });
        var taskId = await NewTask(r);
        var result = await Run(r, taskId, "Get-Process");
        AssertNotRun(result, null, CommandReasons.NotOffered);
        Assert.Equal("Get-Process", result.Str("detail"));
        Assert.Contains("Try another way", result.Str("message"));
        Assert.DoesNotContain("change", result.Str("message"), StringComparison.OrdinalIgnoreCase);

        // On the allowlist but not in the manifest at all (Get-AppLockerPolicy on Windows Home): the same.
        var workers = new FakeWorkers { Setup = w => w.Asts["Get-AppLockerPolicy -Effective"] = Root(Pipe(Cmd("Get-AppLockerPolicy", Param("Effective")))) };
        await using var r2 = await Start(workers);
        var t2 = await NewTask(r2);
        AssertNotRun(await Run(r2, t2, "Get-AppLockerPolicy -Effective"), null, CommandReasons.NotOffered);
        Assert.Empty(r2.Workers.Of(t2).Runs);
        Assert.Empty(Trail(r2, t2));
    }

    [Fact]
    public async Task WorkerUnavailable_FailsClosed_AndTheFactoryIsAskedOncePerTask()
    {
        await using var r = await Start(new FakeWorkers { Available = false });
        var taskId = await NewTask(r);
        var first = await Run(r, taskId, "Get-Process");
        Assert.Equal("unavailable", first["error"].Str("code"));
        Assert.Matches("^cmd-[0-9a-f]{16}$", first.Str("commandId"));
        SchemaTests.AssertValid("tool-result", first);
        Assert.Equal("unavailable", (await Run(r, taskId, "Get-Service"))["error"].Str("code"));
        Assert.Single(r.Workers.Starts);
        Assert.Empty(Trail(r, taskId));
    }

    [Fact]
    public async Task ParseFailure_FailsClosed_AsAChange()
    {
        await using var r = await Start();
        var taskId = await NewTask(r);
        AssertNotRun(await Run(r, taskId, "Get-Something-Uncaptured"), "change", CommandReasons.ParserUnavailable);
        Assert.Empty(r.Workers.Of(taskId).Runs);
    }

    // ---------------------------------------------------------------- the permission and the limits

    [Fact]
    public async Task ThePermissionGate_IsReadOnlyChecks()
    {
        await using var r = await Start();
        var noChecks = AgentSetup.Grant([]);
        var taskId = await NewTask(r, noChecks);
        var refused = await Run(r, taskId, "Get-Process");
        Assert.Equal("not_allowed", refused["error"].Str("code"));
        Assert.Equal("This task may not run commands.", refused["error"].Str("message"));
        Assert.Matches("^cmd-", refused.Str("commandId"));
        Assert.Empty(r.Workers.Starts);
        Assert.DoesNotContain(Diagnostics.Tools(Grant.FromJson(GrantOfTask(r, taskId))), t => t.Name == Diagnostics.RunCommand);

        // With "Run read-only checks" on, the tool is offered and runs.
        var allowed = await NewTask(r);
        Assert.Contains(Diagnostics.Tools(Grant.FromJson(GrantOfTask(r, allowed))), t => t.Name == Diagnostics.RunCommand);
        Assert.Equal("done", (await Run(r, allowed, "Get-Process")).Str("state"));
    }

    private static JsonNode GrantOfTask(Rig r, string taskId) => r.Host.Server.Engine.Store.Read(db => AgentService.LoadTask(db, taskId))["grant"]!;

    [Fact]
    public async Task FortyFreeCommandsPerAsk_TheFortyFirstIsTooManyCommands()
    {
        await using var r = await Start();
        var taskId = await NewTask(r);
        for (var i = 0; i < AgentService.MaxCommandsPerAsk; i++)
            Assert.Equal("not_run", (await Run(r, taskId, "Get-Process\u0007", "turn-a")).Str("state")); // refused ones count too
        var over = await Run(r, taskId, "Get-Process", "turn-a");
        Assert.Equal(AgentService.TooManyCommands, over["error"].Str("code"));
        Assert.Equal("Command limit reached: this question has used its 40 commands, so no more can run for it. Answer with what you have.", over["error"].Str("message"));
        Assert.Matches("^cmd-", over.Str("commandId"));
        SchemaTests.AssertValid("tool-result", over);
        Assert.Empty(r.Workers.Starts); // the 41st never reached the worker

        // A new ask starts again from 0; a paired window (no ask) counts per task, and is told so plainly each time.
        Assert.Equal("done", (await Run(r, taskId, "Get-Process", "turn-b")).Str("state"));
        for (var i = 0; i < AgentService.MaxCommandsPerAsk; i++) await Run(r, taskId, "Get-Process\u0007", null);
        for (var i = 0; i < 2; i++)
        {
            var paired = await Run(r, taskId, "Get-Process", null);
            Assert.Equal(AgentService.TooManyCommands, paired["error"].Str("code"));
            Assert.StartsWith("Command limit reached: this task has used its 40 commands", paired["error"].Str("message"));
            SchemaTests.AssertValid("tool-result", paired);
        }
        Assert.Equal("active", (await r.C.Call("agent.get", new JsonObject { ["taskId"] = taskId })).Str("status")); // the pairing goes on
        SchemaTests.AssertValid("agent-task", await r.C.Call("agent.get", new JsonObject { ["taskId"] = taskId }));
    }

    [Fact]
    public async Task InApp_TheFortyFirstCommand_EndsTheAskAsTooManyCommands()
    {
        var calls = Enumerable.Range(0, 41).Select(_ => (Diagnostics.RunCommand, Args("Get-Process\u0007"))).ToArray();
        var provider = new FakeProvider("anthropic_api", FakeProvider.Step(FakeProvider.Call(calls)), FakeProvider.Step(FakeProvider.Say("Never reached.")));
        await using var r = await Start(null, null, provider);
        var taskId = await NewTask(r);
        var turnId = (await AgentSetup.Ask(r.C, taskId, "What's wrong with my internet?")).Str("turnId");
        var failed = await AgentSetup.TaskEvent(r.C, taskId, "agent.turn", p => p.Str("turnId") == turnId && p.Str("status") == "failed");
        Assert.Equal(AgentService.TooManyCommands, failed["payload"].Str("code"));
        SchemaTests.AssertValid("event", failed);
        Assert.Single(provider.Requests); // the ask stopped there: no second round trip
        Assert.Contains(provider.Requests.Single().Tools, t => t.Name == Diagnostics.RunCommand);
        Assert.DoesNotContain(r.C.Events, e => e.Str("type") == "agent.message" && e["payload"].Str("turnId") == turnId);
    }

    [Fact]
    public async Task Headless_TheFortyFirstCommand_KillsTheRun_AndEndsTheAskAsTooManyCommands()
    {
        Directory.CreateDirectory(_bin);
        var claude = Path.Combine(_bin, "claude.cmd");
        File.WriteAllText(claude, "@echo off");
        await using var r = await Start();
        await r.C.Call("provider.setClient", new JsonObject { ["kind"] = "claude_code_mcp", ["path"] = claude, ["signedIn"] = true, ["version"] = "2.1.318" });
        var taskId = (await AgentSetup.StartTask(r.C, r.ReportId, kind: "claude_code_mcp")).Str("taskId");
        var engine = r.Host.Server.Engine;
        var bridge = new CallContext("bridge-cmd", "agent", 6363);
        string? last = null;
        r.Cli.Script = async (launch, line, ct) =>
        {
            await engine.InvokeAsync("agent.pair", new JsonObject { ["client"] = "claude_code", ["runToken"] = FakeCli.Token(launch) }, bridge);
            for (var i = 0; i <= AgentService.MaxCommandsPerAsk; i++)
                last = ((JsonObject)(await engine.InvokeAsync("tool.call", new JsonObject { ["name"] = "run_command", ["arguments"] = Args("Get-Process\u0007") }, bridge))!)["error"]?["code"]?.GetValue<string>();
            await Task.Delay(Timeout.Infinite, ct); // killed by runaway protection
            return new CliExit(0, "");
        };
        var turnId = (await AgentSetup.Ask(r.C, taskId, "Look around.")).Str("turnId");
        var failed = await AgentSetup.TaskEvent(r.C, taskId, "agent.turn", p => p.Str("turnId") == turnId && p.Str("status") == "failed");
        Assert.Equal(AgentService.TooManyCommands, failed["payload"].Str("code"));
        Assert.Equal(AgentService.TooManyCommands, last);
        Assert.DoesNotContain(r.C.Events, e => e.Str("type") == "agent.message" && e["payload"].Str("turnId") == turnId);
    }

    /// <summary>A headless Claude Code task whose CLI runs <paramref name="script"/> with a bridge bound to the run.</summary>
    private async Task<(Rig Rig, string TaskId)> Headless(FakeWorkers workers, TimeSpan? limit, Func<AuditEngine, CallContext, Action<string>, CancellationToken, Task<CliExit>> script,
        bool maxTurns = false)
    {
        Directory.CreateDirectory(_bin);
        var claude = Path.Combine(_bin, "claude.cmd");
        File.WriteAllText(claude, "@echo off");
        var r = await StartWith(workers, null, limit, []);
        var client = new JsonObject { ["kind"] = "claude_code_mcp", ["path"] = claude, ["signedIn"] = true, ["version"] = "2.1.318" };
        if (maxTurns) client["claudeFlags"] = new JsonArray("--max-turns");
        await r.C.Call("provider.setClient", client);
        var taskId = (await AgentSetup.StartTask(r.C, r.ReportId, kind: "claude_code_mcp")).Str("taskId");
        var engine = r.Host.Server.Engine;
        var bridge = new CallContext("bridge-dl", "agent", 6464);
        r.Cli.Script = async (launch, line, ct) =>
        {
            await engine.InvokeAsync("agent.pair", new JsonObject { ["client"] = "claude_code", ["runToken"] = FakeCli.Token(launch) }, bridge);
            return await script(engine, bridge, line, ct);
        };
        return (r, taskId);
    }

    private static string ResultLine(string answer) => FakeCli.Claude("result", new JsonObject
    {
        ["subtype"] = "success", ["is_error"] = false, ["result"] = answer, ["session_id"] = Guid.NewGuid().ToString("D"), ["num_turns"] = 3,
    });

    [Fact]
    public async Task Headless_TheDeadlineCountsTheModelsTime_NotTheCommands()
    {
        // m9 Â§21 follow-up (item 5): commands that together take longer than the run's whole model time still fit.
        var workers = new FakeWorkers
        {
            Setup = w => w.Run = async (_, ct) =>
            {
                await Task.Delay(900, ct);
                return new CommandRunResult(CommandRunState.Done, 0, "ok", false, null);
            },
        };
        var (r, taskId) = await Headless(workers, TimeSpan.FromMilliseconds(600), async (engine, bridge, line, ct) =>
        {
            for (var i = 0; i < 3; i++)
                Assert.Equal("done", ((JsonObject)(await engine.InvokeAsync("tool.call", new JsonObject { ["name"] = "run_command", ["arguments"] = Args("Get-Process") }, bridge))!).Str("state"));
            await Task.Delay(100, ct); // a little model time: the run's deadline would have cancelled this
            line(ResultLine("All read."));
            return new CliExit(0, "");
        });
        await using (r)
        {
            var turnId = (await AgentSetup.Ask(r.C, taskId, "Look around.")).Str("turnId");
            var message = await AgentSetup.TaskEvent(r.C, taskId, "agent.message", p => p.Str("turnId") == turnId);
            Assert.Equal("All read.", message["payload"].Str("text"));
            Assert.Equal(3, r.Workers.Of(taskId).Runs.Count);
        }
    }

    [Fact]
    public async Task Headless_TheModelsOwnTimeStillEndsTheRunAsTimeout()
    {
        var (r, taskId) = await Headless(new FakeWorkers(), TimeSpan.FromMilliseconds(300), async (engine, bridge, line, ct) =>
        {
            Assert.Equal("done", ((JsonObject)(await engine.InvokeAsync("tool.call", new JsonObject { ["name"] = "run_command", ["arguments"] = Args("Get-Process") }, bridge))!).Str("state"));
            await Task.Delay(Timeout.Infinite, ct); // the model never answers
            return new CliExit(0, "");
        });
        await using (r)
        {
            var turnId = (await AgentSetup.Ask(r.C, taskId, "Look around.")).Str("turnId");
            var failed = await AgentSetup.TaskEvent(r.C, taskId, "agent.turn", p => p.Str("turnId") == turnId && p.Str("status") == "failed");
            Assert.Equal("timeout", failed["payload"].Str("code"));
        }
    }

    // ---- m9 §21 follow-up (item 6): the CLI's own --max-turns ends the ask as too_many_commands

    /// <summary>Recorded stream-json lines of a run cut off by --max-turns (Claude Code's result subtypes).</summary>
    private static readonly string[] MaxTurnsRun =
    [
        """{"type":"system","subtype":"init","session_id":"0b0c1a52-5f6e-4d3a-9c1b-2a3e4f5a6b7c","tools":["mcp__optimization-tool__run_command"]}""",
        """{"type":"assistant","message":{"content":[{"type":"text","text":"Let me look at one more thing."},{"type":"tool_use","id":"t1","name":"mcp__optimization-tool__run_command","input":{"command":"Get-Process","why":"x"}}]},"session_id":"0b0c1a52-5f6e-4d3a-9c1b-2a3e4f5a6b7c"}""",
        """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t1","content":"ok"}]}}""",
    ];

    private static string MaxTurnsResult(bool isError, string subtype = "error_max_turns", int numTurns = 9) =>
        $$$"""{"type":"result","subtype":"{{{subtype}}}","is_error":{{{(isError ? "true" : "false")}}},"duration_ms":41000,"num_turns":{{{numTurns}}},"session_id":"0b0c1a52-5f6e-4d3a-9c1b-2a3e4f5a6b7c","total_cost_usd":0.12,"usage":{"input_tokens":900,"output_tokens":120}}""";

    [Theory]
    [InlineData(false, "error_max_turns", 9, null)] // is_error false and no result text: the earlier text must not become the answer
    [InlineData(true, "error_max_turns", 9, null)]
    [InlineData(false, "error_max_turns", 3, 8)] // the subtype alone says it
    [InlineData(true, "error_during_execution", 8, 8)] // an error result that reached the cap counts too
    public void TheStream_ReadsMaxTurns_AsTheTurnLimit_WithNoAnswer(bool isError, string subtype, int numTurns, int? cap)
    {
        var stream = new HeadlessStream { MaxTurns = cap };
        foreach (var line in MaxTurnsRun) stream.Feed(line);
        stream.Feed(MaxTurnsResult(isError, subtype, numTurns));
        Assert.True(stream.HitTurnLimit);
        Assert.Null(stream.Answer);
        Assert.Equal(numTurns, stream.NumTurns);
        Assert.Equal("0b0c1a52-5f6e-4d3a-9c1b-2a3e4f5a6b7c", stream.Session);
        Assert.False(stream.LooksLikeAuth(""));
    }

    [Theory]
    [InlineData(true, "error_during_execution", 3, 8)] // an error before the cap: not the turn limit
    [InlineData(true, "error_during_execution", 9, null)] // no cap passed: only the subtype says it
    public void TheStream_DoesNotMistakeOtherErrorsForTheTurnLimit(bool isError, string subtype, int numTurns, int? cap)
    {
        var stream = new HeadlessStream { MaxTurns = cap };
        stream.Feed(MaxTurnsResult(isError, subtype, numTurns));
        Assert.False(stream.HitTurnLimit);
        Assert.Null(stream.Answer);
    }

    [Fact]
    public void TheStream_ASuccessAtTheCap_IsAnAnswer()
    {
        var stream = new HeadlessStream { MaxTurns = 8 };
        stream.Feed("""{"type":"result","subtype":"success","is_error":false,"result":"Done.","num_turns":8,"session_id":"0b0c1a52-5f6e-4d3a-9c1b-2a3e4f5a6b7c"}""");
        Assert.False(stream.HitTurnLimit);
        Assert.Equal("Done.", stream.Answer);
    }

    [Fact]
    public async Task Headless_ARunCutOffByMaxTurns_EndsAsTooManyCommands_NotClientError()
    {
        var (r, taskId) = await Headless(new FakeWorkers(), null, (engine, bridge, line, ct) =>
        {
            foreach (var l in MaxTurnsRun) line(l);
            line(MaxTurnsResult(isError: true));
            return Task.FromResult(new CliExit(1, "")); // the CLI exits non-zero after it
        }, maxTurns: true);
        await using (r)
        {
            var turnId = (await AgentSetup.Ask(r.C, taskId, "Look around.")).Str("turnId");
            var failed = await AgentSetup.TaskEvent(r.C, taskId, "agent.turn", p => p.Str("turnId") == turnId && p.Str("status") == "failed");
            Assert.Equal(AgentService.TooManyCommands, failed["payload"].Str("code"));
            SchemaTests.AssertValid("event", failed);
            Assert.Contains("--max-turns", r.Cli.Launches.Single().Arguments);
            Assert.DoesNotContain(r.C.Events, e => e.Str("type") == "agent.message" && e["payload"].Str("turnId") == turnId);
        }
    }

    [Fact]
    public async Task RunDeadline_IsPausedWhileACommandRuns_AndNests()
    {
        using var cts = new CancellationTokenSource();
        var clock = new RunDeadline(cts, TimeSpan.FromMilliseconds(300));
        clock.Pause(); // a command before the run started: nothing armed yet
        clock.Start();
        clock.Pause(); // nested
        clock.Resume();
        await Task.Delay(500);
        Assert.False(cts.IsCancellationRequested); // still paused by the first
        Assert.Equal(TimeSpan.FromMilliseconds(300), clock.Left);
        clock.Resume();
        await Task.Delay(100);
        Assert.False(cts.IsCancellationRequested);
        clock.Pause();
        var left = clock.Left;
        Assert.InRange(left, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(250));
        await Task.Delay(400);
        Assert.Equal(left, clock.Left);
        clock.Resume();
        await Until(() => cts.IsCancellationRequested, 2000);
        clock.End();
        cts.Dispose();
        clock.Pause();
        clock.Resume(); // after the run: never touches the disposed source
    }

    [Fact]
    public async Task OneCommandAtATime_PerTask()
    {
        var release = new SemaphoreSlim(0);
        var running = 0;
        var most = 0;
        var workers = new FakeWorkers
        {
            Setup = w => w.Run = async (_, ct) =>
            {
                var now = Interlocked.Increment(ref running);
                lock (w) most = Math.Max(most, now);
                await release.WaitAsync(ct);
                Interlocked.Decrement(ref running);
                return new CommandRunResult(CommandRunState.Done, 0, "ok", false, null);
            },
        };
        await using var r = await Start(workers);
        var taskId = await NewTask(r);
        var a = Run(r, taskId, "Get-Process");
        var b = Run(r, taskId, "Get-Service | Where-Object Status -eq Running");
        await Until(() => r.Workers.Starts.Count == 1 && r.Workers.Of(taskId).Runs.Count == 1);
        await Task.Delay(100);
        Assert.Single(r.Workers.Of(taskId).Runs); // the second waits for the first
        release.Release(2);
        Assert.Equal(["done", "done"], (await Task.WhenAll(a, b)).Select(x => x.Str("state")));
        Assert.Equal(1, most);
    }

    // ---------------------------------------------------------------- ids, Stop, the end of the task

    [Fact]
    public async Task EveryResultHasItsOwnId()
    {
        await using var r = await Start();
        var taskId = await NewTask(r);
        var results = new List<JsonObject>
        {
            await Run(r, taskId, "Get-Process"), await Run(r, taskId, "$x = Get-Process"), await Run(r, taskId, "Get-Process <secret>"),
            await r.Agent.CallToolAsync(taskId, Diagnostics.RunCommand, new JsonObject { ["command"] = "Get-Process" }, "in_app", "turn-test-1", default), // no why
        };
        Assert.Equal("invalid_arguments", results[^1]["error"].Str("code"));
        var ids = results.Select(x => x.Str("commandId")).ToList();
        Assert.All(ids, id => Assert.Matches("^cmd-[0-9a-f]{16}$", id));
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public async Task Stop_CancelsTheRunningCommand_TheTrailAndTheAISayStopped()
    {
        var workers = new FakeWorkers
        {
            Setup = w => w.Run = async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return new CommandRunResult(CommandRunState.Done, 0, "never", false, null);
            },
        };
        await using var r = await Start(workers);
        var taskId = await NewTask(r);
        var pending = Run(r, taskId, "Get-Process");
        var running = await AgentSetup.TaskEvent(r.C, taskId, AgentService.CommandEvent, p => p.Str("state") == "running");
        var commandId = running["payload"].Str("id");
        Assert.Equal("running", Assert.Single((await r.C.Call("agent.get", new JsonObject { ["taskId"] = taskId }))["commands"]!.AsArray())!.Str("state"));

        Assert.False((await r.C.Call("agent.stopCommand", new JsonObject { ["taskId"] = taskId, ["commandId"] = "cmd-0000000000000000" }))["stopped"]!.GetValue<bool>());
        var stop = await r.C.Call("agent.stopCommand", new JsonObject { ["taskId"] = taskId, ["commandId"] = commandId });
        Assert.True(stop["stopped"]!.GetValue<bool>());
        var result = await pending;
        Assert.Equal(("stopped", commandId), (result.Str("state"), result.Str("commandId")));
        Assert.Equal("stopped", Trail(r, taskId)[^1].Str("state"));
        Assert.False((await r.C.Call("agent.stopCommand", new JsonObject { ["taskId"] = taskId, ["commandId"] = commandId }))["stopped"]!.GetValue<bool>());
        Assert.Equal("active", (await r.C.Call("agent.get", new JsonObject { ["taskId"] = taskId })).Str("status")); // the task goes on
        Assert.Equal(-32001, (await r.C.Fails("agent.stopCommand", new JsonObject { ["taskId"] = "task-0000000000000000", ["commandId"] = commandId })).Code);
    }

    [Fact]
    public async Task TheWorker_IsDisposedAtTheTaskEnd_AndARunningCommandStops()
    {
        var workers = new FakeWorkers
        {
            Setup = w => w.Run = async (spec, ct) =>
            {
                if (spec.Statements[0].Pipeline[0].Name == "Get-Process") return new CommandRunResult(CommandRunState.Done, 0, "ok", false, null);
                await Task.Delay(Timeout.Infinite, ct);
                return new CommandRunResult(CommandRunState.Done, 0, "never", false, null);
            },
        };
        await using var r = await Start(workers);
        var taskId = await NewTask(r);
        Assert.Equal("done", (await Run(r, taskId, "Get-Process")).Str("state"));
        var worker = r.Workers.Of(taskId);
        Assert.False(worker.Disposed);

        var pending = Run(r, taskId, "Get-Service | Where-Object Status -eq Running");
        await AgentSetup.TaskEvent(r.C, taskId, AgentService.CommandEvent, p => p.Str("state") == "running" && p.Str("command").StartsWith("Get-Service", StringComparison.Ordinal));
        await r.C.Call("agent.stop", new JsonObject { ["taskId"] = taskId });
        var ended = await pending;
        Assert.Equal("revoked", ended["error"].Str("code")); // the task is over: nothing more is released
        await Until(() => worker.Disposed);
        Assert.Equal("stopped", Trail(r, taskId)[^1].Str("state"));
        Assert.Single(r.Workers.Starts);

        // A task that never ran a command never had a worker.
        var idle = await NewTask(r);
        await r.C.Call("agent.stop", new JsonObject { ["taskId"] = idle });
        Assert.DoesNotContain(r.Workers.Starts, s => s.TaskId == idle);
    }

    [Fact]
    public async Task AnItemLeftRunningByTheHost_ReadsStopped_WhenTheTaskIsReopened()
    {
        await using var r = await Start();
        var taskId = await NewTask(r);
        r.Host.Server.Engine.Store.Write(db => db.Exec("INSERT INTO agent_commands (command_id, task_id, body) VALUES ($c, $t, $b)",
            ("$c", "cmd-00000000000000aa"), ("$t", taskId), ("$b", new JsonObject
            {
                ["id"] = "cmd-00000000000000aa", ["turnId"] = null, ["command"] = "Get-Process", ["why"] = "x", ["state"] = "running", ["output"] = "",
                ["admin"] = false, ["exitCode"] = null, ["at"] = "2026-11-30T12:00:00Z",
            }.ToJsonString())));
        var got = await r.C.Call("agent.get", new JsonObject { ["taskId"] = taskId });
        Assert.Equal("stopped", Assert.Single(got["commands"]!.AsArray())!.Str("state"));
        SchemaTests.AssertValid("agent-task", got);
    }
}
