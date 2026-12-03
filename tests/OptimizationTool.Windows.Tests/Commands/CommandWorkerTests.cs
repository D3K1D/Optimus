using System.Text;
using System.Text.Json.Nodes;
using OptimizationTool.Engine.Commands;
using OptimizationTool.Windows.Commands;

namespace OptimizationTool.Windows.Tests.Commands;

/// <summary>The worker's life on fakes: start, unavailable, requests, timeout, kill and respawn, stop, truncation, idle close.</summary>
public sealed class CommandWorkerTests
{
    private static readonly CommandRunLimits Limits = new(TimeSpan.FromSeconds(5), 64 * 1024);

    internal static CommandSpec Cmdlets(params SpecElement[] pipeline) => new(1, [new SpecStatement(pipeline, false)]);

    internal static SpecElement GetDate(string? format = "yyyy") =>
        new(SpecKinds.Cmdlet, "Get-Date", "Microsoft.PowerShell.Utility", format is null ? [] : [new SpecParameter("Format", JsonValue.Create(format))]);

    private static Func<JsonObject, FakeWorker, Task> Lines(params string[] lines) => async (_, w) =>
    {
        foreach (var l in lines) await w.SendAsync(new JsonObject { ["t"] = "line", ["s"] = l });
        await w.SendAsync(FakeCommandWorld.End());
    };

    private static Task UntilKilled(FakeWorker w) => w.Process.WaitForExitAsync(CancellationToken.None);

    // ---- Start.

    [Fact]
    public void Start_launches_system32_powershell_with_the_fixed_bootstrap_in_a_locked_job()
    {
        var world = new FakeCommandWorld();
        var worker = world.Start();
        Assert.Equal(1, worker.SessionsStarted);
        var w = world.Workers.Last();
        Assert.Equal(FakeCommandWorld.PowerShell, w.Launch.FileName);
        Assert.True(Path.IsPathFullyQualified(w.Launch.FileName));
        Assert.Equal(new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "RemoteSigned", "-EncodedCommand" }, w.Launch.Arguments.Take(6));
        Assert.Equal(WorkerBootstrap.Loader, Encoding.Unicode.GetString(Convert.FromBase64String(w.Launch.Arguments[6])));
        Assert.Equal(WorkerBootstrap.Script, w.Bootstrap);
        Assert.Contains(ParseEmitter.Script, w.Bootstrap, StringComparison.Ordinal); // part A's emitter, not a fork
        Assert.Matches("^[0-9a-f]{32}$", w.Nonce!);
        Assert.True(w.Launch.KeepInput);
        Assert.Equal(FakeCommandWorld.System32, w.Launch.Environment["PATH"]);
        Assert.Equal(FakeCommandWorld.Modules, w.Launch.Environment["PSModulePath"]);
        Assert.Equal(".COM;.EXE", w.Launch.Environment["PATHEXT"]);
        Assert.Equal(world.Host.Created.Last(), w.Launch.WorkingDirectory);
        Assert.Equal(512L * 1024 * 1024, w.Job.Limits.ProcessMemoryBytes);
        // The describe session was closed and its folder deleted; the task's worker is a fresh one.
        Assert.Equal(2, world.Workers.Count);
        Assert.True(world.Workers.First().Job.Disposed);
        Assert.Contains(world.Workers.First().Launch.WorkingDirectory, world.Host.Deleted);
        Assert.False(w.Job.Disposed);
    }

    [Fact]
    public void Start_is_null_when_powershell_is_not_trusted()
    {
        var world = new FakeCommandWorld();
        world.Host.PowerShellPath = null;
        Assert.Null(world.Factory().Start("t"));
        Assert.Empty(world.Workers);
    }

    [Fact]
    public void Start_is_null_when_windows_refuses_the_job()
    {
        var world = new FakeCommandWorld();
        world.Jobs.Refuse = true;
        Assert.Null(world.Factory().Start("t"));
        Assert.Equal(world.Host.Created.Count, world.Host.Deleted.Count);
    }

    [Fact]
    public void Start_is_null_when_the_worker_never_says_hello()
    {
        var world = new FakeCommandWorld { Hello = false };
        world.Options = world.Options with { StartTimeout = TimeSpan.FromMilliseconds(300) };
        Assert.Null(world.Factory().Start("t"));
        Assert.All(world.Workers, w => Assert.True(w.Job.Disposed));
        Assert.Equal(world.Host.Created.Count, world.Host.Deleted.Count);
    }

    [Fact]
    public void Start_is_null_when_the_bootstrap_check_cannot_be_read()
    {
        var world = new FakeCommandWorld { MutateDescribe = list => list.Clear() };
        Assert.Null(world.Factory().Start("t"));
        Assert.All(world.Workers, w => Assert.True(w.Job.Disposed));
    }

    // ---- Requests.

    [Fact]
    public async Task A_run_sends_the_spec_as_module_qualified_commands_and_returns_the_lines()
    {
        var world = new FakeCommandWorld { OnRun = Lines("", "2026", "") };
        var worker = world.Start();
        var seen = new List<string>();
        var spec = Cmdlets(GetDate(), new SpecElement(SpecKinds.Cmdlet, "Select-Object", "Microsoft.PowerShell.Utility", [new SpecParameter("First", JsonValue.Create(1))]),
            new SpecElement(SpecKinds.Cmdlet, "Get-Unique", "Microsoft.PowerShell.Utility", [new SpecParameter("AsString")]));
        var r = await worker.RunAsync(spec, Limits, new SyncProgress(seen), CancellationToken.None);
        Assert.Equal(CommandRunState.Done, r.State);
        Assert.Equal(0, r.ExitCode);
        Assert.Equal("2026", r.Output);
        Assert.False(r.Truncated);
        Assert.Null(r.Code);
        Assert.Equal(new[] { "", "2026", "" }, seen);

        var req = Assert.Single(world.RunRequests());
        var pipeline = (JsonArray)req["pipeline"]!;
        Assert.Equal("Microsoft.PowerShell.Utility\\Get-Date", (string?)pipeline[0]!["command"]);
        Assert.Equal("Format", (string?)pipeline[0]!["params"]![0]!["name"]);
        Assert.Equal("yyyy", (string?)pipeline[0]!["params"]![0]!["value"]);
        Assert.Equal(1, (int)pipeline[1]!["params"]![0]!["value"]!);
        Assert.False(((JsonObject)pipeline[2]!["params"]![0]!).ContainsKey("value")); // a switch
        Assert.Equal(Limits.MaxOutputBytes, (int)req["maxBytes"]!);
        Assert.Equal(WorkerBootstrap.Width, (int)req["width"]!);
        Assert.Null(req["input"]);
        Assert.False((bool)req["merge"]!);
        var modules = ((JsonArray)req["modules"]!).Select(m => (string)m!).ToList();
        Assert.Equal(new[] { FakeCommandWorld.Modules + @"\Microsoft.PowerShell.Utility\Microsoft.PowerShell.Utility.psd1", FakeCommandWorld.Modules + @"\Microsoft.PowerShell.Management\Microsoft.PowerShell.Management.psd1" }, modules);
        var visible = ((JsonArray)req["public"]!).Select(m => (string)m!).ToList();
        Assert.Contains("Microsoft.PowerShell.Utility\\Out-String", visible);
        Assert.Contains("Microsoft.PowerShell.Core\\Where-Object", visible);
        Assert.Contains("Microsoft.PowerShell.Management\\Get-Service", visible);
        Assert.DoesNotContain(visible, v => v.StartsWith("NetAdapter\\", StringComparison.Ordinal)); // not imported, not listed
        Assert.All(visible, v => Assert.Contains(v[(v.IndexOf('\\') + 1)..], worker.Offered));
    }

    [Fact]
    public async Task A_cmdlet_from_another_module_is_imported_by_its_system32_path()
    {
        var world = new FakeCommandWorld();
        var worker = world.Start();
        var r = await worker.RunAsync(Cmdlets(new SpecElement(SpecKinds.Cmdlet, "Get-NetAdapter", "NetAdapter", [])), Limits, null, CancellationToken.None);
        Assert.Equal(CommandRunState.Done, r.State);
        var req = Assert.Single(world.RunRequests());
        Assert.Equal(new[] { "Microsoft.PowerShell.Utility", "Microsoft.PowerShell.Management", "NetAdapter" },
            ((JsonArray)req["modules"]!).Select(m => Path.GetFileNameWithoutExtension((string)m!)));
        Assert.Contains("NetAdapter\\Get-NetAdapter", ((JsonArray)req["public"]!).Select(m => (string)m!));
    }

    [Fact]
    public async Task Errors_reported_by_powershell_fail_the_run_with_its_output()
    {
        var world = new FakeCommandWorld
        {
            OnRun = async (_, w) =>
            {
                await w.SendAsync(new JsonObject { ["t"] = "line", ["s"] = "Cannot find path" });
                await w.SendAsync(FakeCommandWorld.End(hadErrors: true));
            },
        };
        var worker = world.Start();
        var r = await worker.RunAsync(Cmdlets(GetDate()), Limits, null, CancellationToken.None);
        Assert.Equal(CommandRunState.Failed, r.State);
        Assert.Equal(1, r.ExitCode);
        Assert.Equal(CommandRunCodes.CommandError, r.Code);
        Assert.Equal("Cannot find path", r.Output);
    }

    [Fact]
    public async Task Statements_run_one_after_another_each_in_its_own_request()
    {
        var world = new FakeCommandWorld();
        var worker = world.Start();
        var spec = new CommandSpec(1, [new SpecStatement([GetDate()], false), new SpecStatement([GetDate("HH")], true)]);
        var r = await worker.RunAsync(spec, Limits, null, CancellationToken.None);
        Assert.Equal("ok\nok", r.Output);
        var reqs = world.RunRequests();
        Assert.Equal(2, reqs.Count);
        Assert.True((bool)reqs[1]["merge"]!);
    }

    [Fact]
    public async Task The_spec_is_checked_again_before_anything_runs()
    {
        var world = new FakeCommandWorld();
        var worker = world.Start();
        async Task<string?> Code(CommandSpec spec) => (await worker.RunAsync(spec, Limits, null, CancellationToken.None)).Code;

        Assert.Equal(CommandRunCodes.BadSpec, await Code(new CommandSpec(2, [new SpecStatement([GetDate()], false)])));
        Assert.Equal(CommandRunCodes.BadSpec, await Code(new CommandSpec(1, [])));
        Assert.Equal(CommandRunCodes.BadSpec, await Code(new CommandSpec(1, [new SpecStatement([], false)])));
        Assert.Equal(CommandRunCodes.BadSpec, await Code(Cmdlets(new SpecElement("script", "x", null, []))));
        Assert.Equal(CommandRunCodes.BadSpec, await Code(Cmdlets(new SpecElement(SpecKinds.Cmdlet, "Get-Date", "Microsoft.PowerShell.Utility", [new SpecParameter("ComputerNameX")]))));
        Assert.Equal(CommandRunCodes.NotOffered, await Code(Cmdlets(new SpecElement(SpecKinds.Cmdlet, "Get-Date", "Evil", []))));
        Assert.Equal(CommandRunCodes.NotOffered, await Code(Cmdlets(new SpecElement(SpecKinds.Cmdlet, "Get-Date", null, []))));
        Assert.Equal(CommandRunCodes.NotOffered, await Code(Cmdlets(new SpecElement(SpecKinds.Cmdlet, "Remove-Item", "Microsoft.PowerShell.Management", []))));
        Assert.Equal(CommandRunCodes.NotOffered, await Code(Cmdlets(new SpecElement(SpecKinds.Cmdlet, "Invoke-Expression", "Microsoft.PowerShell.Utility", []))));
        Assert.Empty(world.RunRequests());
    }

    [Fact]
    public async Task Parse_returns_the_emitters_ast_and_fails_closed_on_an_error()
    {
        var world = new FakeCommandWorld();
        var worker = world.Start();
        var p = await worker.ParseAsync("Get-Date", CancellationToken.None);
        Assert.NotNull(p.Ast);
        Assert.Equal("Get-Date", (string?)world.Workers.Last().Requests.Single(r => (string?)r["op"] == "parse")["text"]);

        world.OnParse = (_, w) => w.SendAsync(new JsonObject { ["t"] = "error", ["code"] = "failed" });
        Assert.Same(PsParse.Unavailable, await worker.ParseAsync("Get-Date", CancellationToken.None));

        world.OnParse = (_, w) => w.SendAsync(new JsonObject { ["t"] = "result", ["ast"] = "{broken" });
        Assert.Same(PsParse.Unavailable, await worker.ParseAsync("Get-Date", CancellationToken.None));
    }

    [Fact]
    public async Task A_parse_that_hangs_kills_the_worker_and_fails_closed()
    {
        var world = new FakeCommandWorld();
        world.Options = world.Options with { ParseTimeout = TimeSpan.FromMilliseconds(200) };
        world.OnParse = (_, w) => UntilKilled(w);
        var worker = world.Start();
        Assert.Same(PsParse.Unavailable, await worker.ParseAsync("Get-Date", CancellationToken.None));
        Assert.True(world.Workers.Last().Job.Disposed);
        Assert.False(worker.HasSession);
    }

    // ---- Limits and life.

    [Fact]
    public async Task A_timeout_kills_the_job_and_the_next_command_starts_a_new_worker()
    {
        var world = new FakeCommandWorld();
        var worker = world.Start();
        world.OnRun = async (_, w) =>
        {
            await w.SendAsync(new JsonObject { ["t"] = "line", ["s"] = "partial" });
            await UntilKilled(w);
        };
        var first = world.Workers.Last();
        var r = await worker.RunAsync(Cmdlets(GetDate()), Limits with { Timeout = TimeSpan.FromMilliseconds(300) }, null, CancellationToken.None);
        Assert.Equal(CommandRunState.TimedOut, r.State);
        Assert.Null(r.ExitCode);
        Assert.Equal("partial", r.Output);
        Assert.True(first.Job.Kills > 0);
        Assert.True(first.Job.Disposed);
        Assert.Contains(first.Launch.WorkingDirectory, world.Host.Deleted);

        world.OnRun = Lines("again");
        var next = await worker.RunAsync(Cmdlets(GetDate()), Limits, null, CancellationToken.None);
        Assert.Equal(CommandRunState.Done, next.State);
        Assert.Equal("again", next.Output);
        Assert.Equal(2, worker.SessionsStarted);
        Assert.NotSame(first, world.Workers.Last());
    }

    [Fact]
    public async Task A_worker_that_dies_mid_run_fails_the_run_and_is_replaced()
    {
        var world = new FakeCommandWorld();
        var worker = world.Start();
        world.OnRun = async (_, w) =>
        {
            await w.SendAsync(new JsonObject { ["t"] = "line", ["s"] = "before" });
            w.Exit();
        };
        var r = await worker.RunAsync(Cmdlets(GetDate()), Limits, null, CancellationToken.None);
        Assert.Equal(CommandRunState.Failed, r.State);
        Assert.Equal(CommandRunCodes.WorkerFailed, r.Code);
        Assert.Equal("before", r.Output);

        world.OnRun = Lines("fine");
        Assert.Equal("fine", (await worker.RunAsync(Cmdlets(GetDate()), Limits, null, CancellationToken.None)).Output);
        Assert.Equal(2, worker.SessionsStarted);
    }

    [Fact]
    public async Task A_forged_or_broken_frame_ends_the_worker()
    {
        var world = new FakeCommandWorld();
        var worker = world.Start();
        world.OnRun = async (_, w) =>
        {
            await w.SendRawAsync("ffffffffffffffffffffffffffffffff " + Convert.ToBase64String("""{"t":"line","s":"forged"}"""u8.ToArray()));
            await w.SendRawAsync("stray console text");
            await w.SendRawAsync(w.Nonce + " %%%");
        };
        var r = await worker.RunAsync(Cmdlets(GetDate()), Limits, null, CancellationToken.None);
        Assert.Equal(CommandRunState.Failed, r.State);
        Assert.Equal(CommandRunCodes.WorkerFailed, r.Code);
        Assert.DoesNotContain("forged", r.Output, StringComparison.Ordinal);
        Assert.False(worker.HasSession);
    }

    [Fact]
    public async Task Stop_kills_the_job_and_returns_stopped()
    {
        var world = new FakeCommandWorld();
        var worker = world.Start();
        var started = new TaskCompletionSource();
        world.OnRun = async (_, w) =>
        {
            started.TrySetResult();
            await UntilKilled(w);
        };
        using var stop = new CancellationTokenSource();
        var run = worker.RunAsync(Cmdlets(GetDate()), Limits with { Timeout = TimeSpan.FromSeconds(30) }, null, stop.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await stop.CancelAsync();
        var r = await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(CommandRunState.Stopped, r.State);
        Assert.True(world.Workers.Last().Job.Disposed);
    }

    [Fact]
    public async Task A_stop_before_the_turn_comes_returns_stopped_without_running()
    {
        var world = new FakeCommandWorld();
        var worker = world.Start();
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();
        var r = await worker.RunAsync(Cmdlets(GetDate()), Limits, null, stop.Token);
        Assert.Equal(CommandRunState.Stopped, r.State);
        Assert.Empty(world.RunRequests());
    }

    [Fact]
    public async Task Output_is_cut_at_the_cap_in_utf8_bytes()
    {
        var world = new FakeCommandWorld { OnRun = Lines("12345", "éé", "abcdefghij", "never") };
        var worker = world.Start();
        var seen = new List<string>();
        // "12345\n" = 6 bytes, "éé\n" = 5 bytes: 11 of 12; the next line does not fit.
        var r = await worker.RunAsync(Cmdlets(GetDate()), Limits with { MaxOutputBytes = 12 }, new SyncProgress(seen), CancellationToken.None);
        Assert.Equal(CommandRunState.Done, r.State);
        Assert.True(r.Truncated);
        Assert.Equal("12345\néé", r.Output);
        Assert.Equal(new[] { "12345", "éé" }, seen);
        Assert.True(Encoding.UTF8.GetByteCount(r.Output) + 1 <= 12);
    }

    [Fact]
    public async Task A_cut_reported_by_the_worker_is_truncated_and_later_statements_do_not_run()
    {
        var world = new FakeCommandWorld
        {
            OnRun = async (_, w) =>
            {
                await w.SendAsync(new JsonObject { ["t"] = "line", ["s"] = "some" });
                await w.SendAsync(FakeCommandWorld.End(truncated: true));
            },
        };
        var worker = world.Start();
        var spec = new CommandSpec(1, [new SpecStatement([GetDate()], false), new SpecStatement([GetDate()], false)]);
        var r = await worker.RunAsync(spec, Limits, null, CancellationToken.None);
        Assert.True(r.Truncated);
        Assert.Equal("some", r.Output);
        Assert.Single(world.RunRequests());
    }

    [Fact]
    public async Task One_command_at_a_time()
    {
        var world = new FakeCommandWorld();
        var release = new TaskCompletionSource();
        var calls = 0;
        world.OnRun = async (_, w) =>
        {
            if (Interlocked.Increment(ref calls) == 1) await release.Task;
            await w.SendAsync(FakeCommandWorld.End());
        };
        var worker = world.Start();
        var a = worker.RunAsync(Cmdlets(GetDate()), Limits, null, CancellationToken.None);
        var b = worker.RunAsync(Cmdlets(GetDate()), Limits, null, CancellationToken.None);
        await FakeCommandWorld.Until(() => world.RunRequests().Count == 1);
        await Task.Delay(150);
        Assert.Single(world.RunRequests()); // b waits for a
        Assert.False(b.IsCompleted);
        release.SetResult();
        await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, world.RunRequests().Count);
    }

    [Fact]
    public async Task Two_idle_minutes_close_the_worker_and_the_next_command_starts_another()
    {
        var world = new FakeCommandWorld();
        world.Options = world.Options with { IdleTimeout = TimeSpan.FromMilliseconds(150) };
        var worker = world.Start();
        await worker.RunAsync(Cmdlets(GetDate()), Limits, null, CancellationToken.None);
        var first = world.Workers.Last();
        await FakeCommandWorld.Until(() => !worker.HasSession);
        var before = worker.SessionsStarted;
        Assert.True(first.Job.Disposed);
        Assert.Contains(first.Launch.WorkingDirectory, world.Host.Deleted);

        var r = await worker.RunAsync(Cmdlets(GetDate()), Limits, null, CancellationToken.None);
        Assert.Equal(CommandRunState.Done, r.State);
        Assert.Equal(before + 1, worker.SessionsStarted);
    }

    [Fact]
    public async Task Dispose_closes_the_worker_and_later_requests_are_unavailable()
    {
        var world = new FakeCommandWorld();
        var worker = world.Start();
        var w = world.Workers.Last();
        await worker.DisposeAsync();
        Assert.True(w.Job.Disposed);
        Assert.Contains(w.Launch.WorkingDirectory, world.Host.Deleted);
        var r = await worker.RunAsync(Cmdlets(GetDate()), Limits, null, CancellationToken.None);
        Assert.Equal(CommandRunState.NotStarted, r.State);
        Assert.Equal(CommandRunCodes.WorkerUnavailable, r.Code);
        Assert.Same(PsParse.Unavailable, await worker.ParseAsync("Get-Date", CancellationToken.None));
        await worker.DisposeAsync(); // twice is fine
    }

    [Fact]
    public async Task Dispose_during_a_run_ends_it_as_stopped()
    {
        var world = new FakeCommandWorld();
        var worker = world.Start();
        var started = new TaskCompletionSource();
        world.OnRun = async (_, w) =>
        {
            started.TrySetResult();
            await UntilKilled(w);
        };
        var run = worker.RunAsync(Cmdlets(GetDate()), Limits with { Timeout = TimeSpan.FromSeconds(30) }, null, CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.DisposeAsync();
        Assert.Equal(CommandRunState.Stopped, (await run.WaitAsync(TimeSpan.FromSeconds(5))).State);
    }

    [Fact]
    public async Task A_killed_worker_is_replaced_even_before_its_process_has_ended()
    {
        var world = new FakeCommandWorld();
        var worker = world.Start();
        var first = world.Workers.Last();
        // A time limit that fires just as a run ends kills the session; the next run must not reuse it.
        worker.CurrentSession!.Kill();
        var r = await worker.RunAsync(Cmdlets(GetDate()), Limits, null, CancellationToken.None);
        Assert.Equal(CommandRunState.Done, r.State);
        Assert.NotSame(first, world.Workers.Last());
        Assert.Equal(2, worker.SessionsStarted);
    }

    [Fact]
    public async Task A_time_limit_of_zero_is_refused()
    {
        var world = new FakeCommandWorld();
        var worker = world.Start();
        var r = await worker.RunAsync(Cmdlets(GetDate()), Limits with { Timeout = TimeSpan.Zero }, null, CancellationToken.None);
        Assert.Equal(CommandRunState.NotStarted, r.State);
        Assert.Equal(CommandRunCodes.BadSpec, r.Code);
    }

    [Fact]
    public async Task When_a_new_worker_cannot_start_the_run_is_not_started()
    {
        var world = new FakeCommandWorld();
        var worker = world.Start();
        world.Workers.Last().Exit(); // the worker died between commands
        world.Jobs.Refuse = true;
        var r = await worker.RunAsync(Cmdlets(GetDate()), Limits, null, CancellationToken.None);
        Assert.Equal(CommandRunState.NotStarted, r.State);
        Assert.Equal(CommandRunCodes.WorkerUnavailable, r.Code);
    }

    /// <summary>IProgress that records synchronously (Progress&lt;T&gt; posts to the thread pool).</summary>
    internal sealed class SyncProgress(List<string> into) : IProgress<string>
    {
        public void Report(string value)
        {
            lock (into) into.Add(value);
        }
    }
}
