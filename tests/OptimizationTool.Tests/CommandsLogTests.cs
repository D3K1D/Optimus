using System.Text.Json.Nodes;
using OptimizationTool.Engine;
using OptimizationTool.Engine.Actions.Scripts;
using OptimizationTool.Engine.Agent;
using OptimizationTool.Engine.Commands;
using OptimizationTool.Host.Elevation;
using OptimizationTool.Tests.Commands;
using OptimizationTool.Transport;
using OptimizationTool.Transport.Logging;
using OptimizationTool.Windows.Commands;
using OptimizationTool.Windows.Storage;

namespace OptimizationTool.Tests;

/// <summary>
/// The commands round's developer-log lines (sections A to E of the round's log brief): each line carries its site, its codes
/// and counts, and never the user's name, a path, a command's text, a parameter value or an exception's message. The sample
/// identity is "jamie": it is put in every path, command, value and exception message the code sees, and must not reach the log.
/// Fakes only: no PowerShell starts, no helper is launched and nothing on this PC changes. Places only real Windows reaches
/// (the PowerShell worker's own lines, the job, the recycle bin's shell calls, the helper's plan frames, the process snapshot)
/// are covered by the build, not here.
/// </summary>
[Collection(AppLogCurrentCollection.Name)]
public sealed class CommandsLogTests : IDisposable
{
    private const string Jamie = "jamie";
    private static readonly ScrubIdentity Identity = new([Jamie], ["DESKTOP-K7Q2"], [@"C:\Users\jamie"]);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ot-tests", "cmdlog-" + Guid.NewGuid().ToString("N"));
    private readonly StringWriter _echo = new();

    public CommandsLogTests()
    {
        Directory.CreateDirectory(_dir);
        // A scrubber that knows no names: what the lines say is what the code wrote, so a leak shows.
        AppLog.Open("host", _dir, devLog: true, _echo, makeCurrent: true, scrubber: LogScrubber.None);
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

    private string[] DevLines()
    {
        if (!File.Exists(AppLog.DevPathFor(_dir))) return [];
        using var stream = new FileStream(AppLog.DevPathFor(_dir), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n');
    }

    /// <summary>A line of <paramref name="site"/> (null: no site) holding <paramref name="text"/>, at <paramref name="level"/>.</summary>
    private string AssertLine(string? site, string text, string level = "WARN")
    {
        var line = Assert.Single(Lines(), l => (site is null || l.Contains("[" + site + "]", StringComparison.Ordinal)) && l.Contains(text, StringComparison.Ordinal));
        Assert.Contains($" {level} ", line, StringComparison.Ordinal);
        return line;
    }

    /// <summary>Neither the sample user nor any of the private texts is anywhere in the log (the normal lines or the dev log).</summary>
    private void AssertClean(params string[] privateTexts)
    {
        var log = string.Join("\n", Lines()) + "\n" + string.Join("\n", DevLines());
        foreach (var bad in privateTexts.Append(Jamie).Append(_dir))
            Assert.DoesNotContain(bad, log, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- rigs

    private static async Task<(TestHost Host, Client C, string ReportId, string TaskId)> AgentHost(FakeProvider? provider = null)
    {
        var host = TestHost.StartAgent(AgentSetup.Options(null, provider ?? new FakeProvider("anthropic_api")));
        var c = await host.ConnectAsync(minor: 5);
        var reportId = await AgentSetup.Report(c);
        await AgentSetup.SetKey(c);
        var taskId = (await AgentSetup.StartTask(c, reportId)).Str("taskId");
        return (host, c, reportId, taskId);
    }

    private static async Task<(TestHost Host, string TaskId)> CommandHost(ICommandWorkerFactory workers)
    {
        var o = AgentSetup.Options(null, new FakeProvider("anthropic_api"));
        var agent = new AgentOptions
        {
            Providers = o.Providers, Credentials = o.Credentials, Project = o.Project, RetryDelay = o.RetryDelay, McpExecutablePath = o.McpExecutablePath,
            CliRunner = new FakeCli(), CommandWorkers = workers, OwnMacs = () => ["A4-C3-F0-11-22-33"], CommandIdentity = () => (Identity, null),
        };
        var host = TestHost.StartAgent(agent, [.. FakeAudit.Modules(new FakeWorld(), new CollectorOptions(), sampler: false)]);
        var c = await host.ConnectAsync();
        var reportId = await AgentSetup.Report(c);
        await AgentSetup.SetKey(c);
        return (host, (await AgentSetup.StartTask(c, reportId)).Str("taskId"));
    }

    private static Task<JsonObject> Tool(TestHost host, string taskId, string tool, JsonObject args, string? turnId = null) =>
        host.Server.Engine.Agent.CallToolAsync(taskId, tool, args, "in_app", turnId, default);

    private static JsonObject RunArgs(string command) => new() { ["command"] = command, ["why"] = "To see what jamie runs." };

    /// <summary>A factory that throws, its message naming the user.</summary>
    private sealed class ThrowingWorkers : ICommandWorkerFactory
    {
        public ICommandWorker? Start(string taskId) => throw new InvalidOperationException(@"C:\Users\jamie\AppData\Local\Temp could not be made");
    }

    // ---------------------------------------------------------------- A: the LOG PLACE markers

    [Fact]
    public async Task A_APlanTheHostRefuses_LogsItsReason_NeverItsFolderOrCommands()
    {
        var elevation = new BrokerElevation(Path.Combine(_dir, "missing.exe"), journalRoot: _dir);
        var step = new AdminPlanStep(1, "command", true, "Clean jamie's folder", "Removes jamie's files", @"Remove-Item C:\Users\jamie\old -Recurse", null, null,
            [], "change", "none", []);
        var request = new AdminPlanRequest("plan-jamie", "op-jamie", "jamie-hash", "jamie-approval", "1", DateTimeOffset.UtcNow, @"C:\Users\jamie\plan", false, [step]);

        var open = await elevation.OpenAsync(request, CancellationToken.None);

        Assert.Null(open.Session);
        Assert.True(open.Code is "bad_request" or "broker_missing", open.Code);
        AssertLine(ErrorSites.BrokerPlanRefused, $"broker: plan refused reason={open.Code} ");
        AssertClean(@"Remove-Item", "jamie-hash");
    }

    [Fact]
    public async Task A_AddCard_DroppedSources_AreCountedOnly()
    {
        var (host, _, _, taskId) = await AgentHost();
        await using var _h = host;
        var added = await Tool(host, taskId, "add_card", new JsonObject
        {
            ["title"] = "jamie's photo app crashes", ["why"] = "jamie said so.", ["category"] = "performance",
            ["found"] = new JsonObject
            {
                ["summary"] = "It closes for jamie.",
                ["sources"] = new JsonArray(
                    new JsonObject { ["label"] = "jamie's command", ["commandId"] = "cmd-nope" },
                    new JsonObject { ["label"] = "jamie scan", ["evidenceId"] = "ev-nope" }),
            },
        });
        Assert.True(added.Str("status") == "added", added.ToJsonString());
        AssertLine(null, $"agent: task {taskId} add_card {added.Str("cardId")} sources dropped count=2", "INFO");
        AssertClean("photo app", "closes for");
    }

    // ---------------------------------------------------------------- B: commands phase 1

    [Fact]
    public async Task B_AFactoryThatThrows_LogsTheTypeOnly()
    {
        var (host, taskId) = await CommandHost(new ThrowingWorkers());
        await using var _h = host;
        var result = await Tool(host, taskId, Diagnostics.RunCommand, RunArgs("Get-Process -Name jamie"), "turn-log-1");
        Assert.Equal("unavailable", result["error"].Str("code"));
        AssertLine(ErrorSites.CommandWorkerUnavailable, $"command: task {taskId} worker unavailable reason=factory_threw ex=InvalidOperationException");
        AssertClean("could not be made", "Get-Process -Name");
    }

    [Fact]
    public async Task B_AWorkerThatThrows_LogsTheTypeOnly()
    {
        var workers = new RunCommandTests.FakeWorkers { Setup = w => w.Run = (_, _) => throw new IOException(@"C:\Users\jamie\Desktop\notes.txt is locked") };
        var (host, taskId) = await CommandHost(workers);
        await using var _h = host;
        await Tool(host, taskId, Diagnostics.RunCommand, RunArgs("Get-Process"), "turn-log-1");
        var line = AssertLine(ErrorSites.CommandRunFailed, "failed reason=internal worker threw ex=IOException");
        Assert.Matches("command: cmd-[0-9a-f]{16} failed", line);
        AssertClean("notes.txt", "is locked");
    }

    // ---------------------------------------------------------------- C: commands phase 2

    [Fact]
    public async Task C_ThePairedWindowLimit_LogsTheScopeAndCount_NeverTheCommand()
    {
        var (host, taskId) = await CommandHost(new RunCommandTests.FakeWorkers());
        await using var _h = host;
        for (var i = 0; i < AgentService.MaxCommandsPerAsk; i++)
            await Tool(host, taskId, Diagnostics.RunCommand, RunArgs("Get-ChildItem C:\\Users\\jamie\u0007")); // refused ones count too
        var over = await Tool(host, taskId, Diagnostics.RunCommand, RunArgs("Get-ChildItem C:\\Users\\jamie"));
        Assert.Equal(AgentService.TooManyCommands, over["error"].Str("code"));
        AssertLine(ErrorSites.CommandAskStopped, $"command: task {taskId} refused reason={AgentService.TooManyCommands} scope=paired_window used={AgentService.MaxCommandsPerAsk}");
        AssertClean("Get-ChildItem");
    }

    [Fact]
    public void C_StoredPermissionsThatFailClosed_LogTheFieldName_OnlyWhenItIsTheSchemas()
    {
        JsonObject Record(JsonObject @do) => new()
        {
            ["version"] = 2, ["revision"] = 7, ["set"] = true,
            ["see"] = new JsonObject { ["specs"] = true, ["history"] = true, ["names"] = false },
            ["do"] = @do,
        };

        // A field the user's data named (an unknown key): never written; a known field holding a private value: the field only.
        var unknown = Permissions.FromStored(Record(new JsonObject { ["checks"] = true, ["change"] = false, ["admin"] = false, ["web"] = false, ["jamie"] = true }));
        var badValue = Permissions.FromStored(Record(new JsonObject { ["checks"] = @"C:\Users\jamie", ["change"] = false, ["admin"] = false, ["web"] = false }));
        var future = Permissions.FromStored(new JsonObject { ["version"] = 9, ["revision"] = 3, ["owner"] = "jamie" });

        Assert.False(unknown.Checks || badValue.Checks || future.Checks);
        AssertLine(ErrorSites.PermissionsFailClosed, "agent: permissions unreadable, all off reason=invalid_field field=unknown_field version=2 revision=7");
        AssertLine(ErrorSites.PermissionsFailClosed, "agent: permissions unreadable, all off reason=invalid_field field=permissions.do.checks version=2 revision=7");
        AssertLine(ErrorSites.PermissionsFailClosed, "agent: permissions unreadable, all off reason=unknown_version version=9 revision=3");
        AssertClean();
    }

    [Fact]
    public void C_AnUnreadableDownloadZone_LogsTheTypeAndHResult_NeverThePath()
    {
        Assert.Null(new WindowsDownloadZones().ZoneOf("C:\\Users\\jamie\\Downloads\\set\0up.exe"));
        AssertLine(ErrorSites.CommandZoneUnreadable, "command: download zone unreadable (treated as none) ex=");
        AssertClean("up.exe");
    }

    [Fact]
    public void C_ANativeToolNotInSystem32_IsADebugLineWithTheRule()
    {
        Assert.False(NativeTools.IsDirectSystemFile(@"C:\Users\jamie\tools\ipconfig.exe", @"C:\Windows\System32", _ => FileAttributes.Normal));
        Assert.Contains(DevLines(), l => l.Contains(" DEBUG command: native tool not a direct System32 file reason=not_direct_exe", StringComparison.Ordinal));
        AssertClean(@"\tools\");
    }

    // ---------------------------------------------------------------- D: removal answers

    [Fact]
    public void D_TheUserTempFallback_LogsWhy_NeverEitherPath()
    {
        Assert.Equal(@"C:\Users\jamie\AppData\Local\Temp", UserTemp.Choose(@"D:\Shared\jamie-tmp", @"C:\Users\jamie\AppData\Local"));
        Assert.Equal(@"C:\Users\jamie\AppData\Local\Temp", UserTemp.Choose(@"jamie\relative", @"C:\Users\jamie\AppData\Local"));
        Assert.Null(UserTemp.Choose(@"C:\Users\jamie\AppData\Local\Temp", null));
        AssertLine(null, "storage: user temp falls back to the known folder reason=outside_known", "INFO");
        AssertLine(null, "storage: user temp falls back to the known folder reason=not_full_local", "INFO");
        AssertLine(null, "storage: user temp folder unknown reason=no_local_app_data", "INFO");
        AssertClean("jamie-tmp", "relative");
    }

    // ---------------------------------------------------------------- E: later reports

    [Fact]
    public async Task E_ExplainCard_OnACardThatIsNotThere_LogsTheReasonAndOnlyAWellFormedId()
    {
        var (host, _, _, taskId) = await AgentHost();
        await using var _h = host;
        JsonObject Explain(string cardId) => new() { ["cardRef"] = new JsonObject { ["cardId"] = cardId }, ["text"] = "jamie should restart." };

        Assert.Equal("invalid_arguments", (await Tool(host, taskId, "explain_card", Explain("card-0000000000000000")))["error"].Str("code"));
        Assert.Equal("invalid_arguments", (await Tool(host, taskId, "explain_card", Explain("card-jamie")))["error"].Str("code"));

        AssertLine(ErrorSites.CardToolRefused, $"agent: task {taskId} explain_card refused reason=unknown_card card=card-0000000000000000");
        AssertLine(ErrorSites.CardToolRefused, $"agent: task {taskId} explain_card refused reason=unknown_card card=other");
        AssertClean("should restart");
    }

    [Fact]
    public async Task E_ARecheckAskWithoutACard_LogsItsReason()
    {
        var (host, c, _, taskId) = await AgentHost(new FakeProvider("anthropic_api", FakeProvider.Step(FakeProvider.Say("Looked again."))));
        await using var _h = host;
        var e = await c.Fails("agent.ask", new JsonObject { ["idempotencyKey"] = Guid.NewGuid().ToString(), ["taskId"] = taskId, ["intent"] = "recheck", ["text"] = "jamie asks again" });
        Assert.Equal(ErrorCodes.InvalidParams, e.Code);
        AssertLine(ErrorSites.RecheckAskRefused, $"agent: task {taskId} ask recheck refused reason=no_card");
        AssertClean("asks again");
    }

    [Fact]
    public void LogIds_KeepOnlyWellFormedIds()
    {
        Assert.Equal("card-0123456789abcdef", Ids.LogId("card-0123456789abcdef", "card"));
        Assert.Equal("other", Ids.LogId("card-jamie", "card"));
        Assert.Equal("other", Ids.LogId(@"C:\Users\jamie", "card"));
        Assert.Equal("other", Ids.LogId("task-0123456789abcdef", "card"));
        Assert.Equal("none", Ids.LogId(null, "card"));
    }
}
