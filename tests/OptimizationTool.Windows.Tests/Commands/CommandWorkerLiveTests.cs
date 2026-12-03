using System.Text.Json.Nodes;
using OptimizationTool.Engine.Commands;
using OptimizationTool.Windows.Commands;

namespace OptimizationTool.Windows.Tests.Commands;

/// <summary>
/// The real worker on this PC: a real powershell.exe in a real job. Pure reads only (parse a string, Get-Date, the time
/// zone, a command that must be absent); the only files touched are the work folders under a temp folder made and deleted
/// here.
/// </summary>
[Trait("Category", "Live")]
public sealed class CommandWorkerLiveTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "optimus-cmd-live-" + Guid.NewGuid().ToString("N"));
    private static readonly CommandRunLimits Limits = new(TimeSpan.FromSeconds(60), 64 * 1024);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private async Task<(ICommandWorker Worker, CommandRunResult Result)> ClassifyAndRun(ICommandWorker worker, string text)
    {
        var parse = await worker.ParseAsync(text, CancellationToken.None);
        Assert.NotNull(parse.Ast);
        var c = new CommandClassifier().Classify(text, parse, new ClassifyContext(CommandManifest.Default, worker.Offered, () => DateTimeOffset.Now));
        Assert.True(c.Verdict == CommandVerdict.ReadOnly, $"{text}: {c.Verdict} {c.Reason} {c.Detail}");
        return (worker, await worker.RunAsync(c.Spec!, Limits, null, CancellationToken.None));
    }

    [Fact]
    public async Task Starts_parses_and_runs_pure_reads_in_the_locked_session()
    {
        var factory = new WindowsCommandWorkerFactory(CommandManifest.Default, _root);
        await using var worker = factory.Start("live-test");
        Assert.NotNull(worker);
        Assert.Contains("Get-Date", worker.Offered);
        Assert.Contains("Out-String", worker.Offered);
        Assert.Contains("tzutil.exe", worker.Offered);

        var parse = await worker.ParseAsync("Get-Date -Format yyyy", CancellationToken.None);
        Assert.NotNull(parse.Ast);
        Assert.Empty(parse.Errors);

        var (_, date) = await ClassifyAndRun(worker, "Get-Date -Format yyyy");
        Assert.Equal(CommandRunState.Done, date.State);
        Assert.Equal(DateTime.Now.Year.ToString(System.Globalization.CultureInfo.InvariantCulture), date.Output.Trim());

        var (_, zone) = await ClassifyAndRun(worker, "tzutil /g");
        Assert.Equal(CommandRunState.Done, zone.State);
        Assert.Equal(TimeZoneInfo.Local.Id, zone.Output.Trim());

        // The native tool's output is pipeline input to the locked runspace.
        var (_, piped) = await ClassifyAndRun(worker, "tzutil /g | Select-String -Pattern zzqq -NotMatch");
        Assert.Equal(CommandRunState.Done, piped.State);
        Assert.Contains(TimeZoneInfo.Local.Id, piped.Output, StringComparison.Ordinal);

        var (_, shaped) = await ClassifyAndRun(worker, "Get-Date | Select-Object -Property Year");
        Assert.Equal(CommandRunState.Done, shaped.State);
        Assert.Contains("Year", shaped.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reads_from_each_kind_of_module_run_in_the_locked_session()
    {
        var factory = new WindowsCommandWorkerFactory(CommandManifest.Default, _root);
        await using var worker = factory.Start("live-modules");
        Assert.NotNull(worker);
        string[] reads =
        [
            "Get-Service -Name Winmgmt",                                                   // binary cmdlet, Management
            "Get-NetAdapter | Select-Object -Property Name",                               // CDXML function
            "Get-StartApps | Select-Object -First 1",                                      // script module function
            "Get-CimInstance -ClassName Win32_OperatingSystem | Select-Object -Property Version", // CimCmdlets
            "Get-WinEvent -LogName System -MaxEvents 1",                                   // Diagnostics, format view
            "Get-ScheduledTask -TaskPath '\\Microsoft\\Windows\\Defrag\\'",                // CDXML with a path value
            "Get-Volume",                                                                    // Storage: its manifest reads $env:windir while it loads
            "Get-NetIPConfiguration",                                                        // calls CimCmdlets and NetAdapter inside
            "Get-AppxPackage | Select-Object -First 1",                                       // loads after Utility and Management
        ];
        foreach (var text in reads)
        {
            var (_, r) = await ClassifyAndRun(worker, text);
            Assert.True(r.State == CommandRunState.Done, $"{text}: {r.State} {r.Code} {r.Output}");
            Assert.False(string.IsNullOrWhiteSpace(r.Output), text);
        }

        // The Env: drive is gone once the modules have loaded.
        var (_, drives) = await ClassifyAndRun(worker, "Get-PSDrive");
        Assert.Equal(CommandRunState.Done, drives.State);
        Assert.Contains(drives.Output.Split('\n'), l => l.StartsWith("Variable ", StringComparison.Ordinal));
        Assert.DoesNotContain(drives.Output.Split('\n'), l => l.StartsWith("Env ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Typed_values_the_cap_and_a_real_timeout_behave()
    {
        var factory = new WindowsCommandWorkerFactory(CommandManifest.Default, _root);
        await using var worker = factory.Start("live-limits");
        Assert.NotNull(worker);

        // A hashtable with a host-evaluated date ({"$datetime": …}) becomes a real Hashtable and DateTime in the worker.
        var (_, events) = await ClassifyAndRun(worker, "Get-WinEvent -FilterHashtable @{ LogName = 'System'; StartTime = (Get-Date).AddDays(-30) } -MaxEvents 1");
        Assert.True(events.State == CommandRunState.Done, $"{events.State} {events.Code} {events.Output}");

        // The worker cuts at the cap and stops the pipeline.
        var text = "Get-Service";
        var parse = await worker.ParseAsync(text, CancellationToken.None);
        var spec = new CommandClassifier().Classify(text, parse, new ClassifyContext(CommandManifest.Default, worker.Offered, () => DateTimeOffset.Now)).Spec!;
        var cut = await worker.RunAsync(spec, new CommandRunLimits(TimeSpan.FromSeconds(60), 300), null, CancellationToken.None);
        Assert.Equal(CommandRunState.Done, cut.State);
        Assert.True(cut.Truncated);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(cut.Output) <= 300);

        // A native tool past the time limit: the job is killed (loopback only), and the next command starts a new worker.
        text = "ping -n 4 127.0.0.1";
        parse = await worker.ParseAsync(text, CancellationToken.None);
        spec = new CommandClassifier().Classify(text, parse, new ClassifyContext(CommandManifest.Default, worker.Offered, () => DateTimeOffset.Now)).Spec!;
        var slow = await worker.RunAsync(spec, new CommandRunLimits(TimeSpan.FromMilliseconds(1200), 64 * 1024), null, CancellationToken.None);
        Assert.Equal(CommandRunState.TimedOut, slow.State);
        var (_, after) = await ClassifyAndRun(worker, "Get-Date -Format yyyy");
        Assert.Equal(CommandRunState.Done, after.State);
        Assert.Equal(2, ((PowerShellCommandWorker)worker).SessionsStarted);
    }

    [Fact]
    public async Task A_command_off_the_allowlist_is_absent_in_the_runspace()
    {
        var host = new WindowsCommandHost(_root);
        var powerShell = host.LocatePowerShell();
        Assert.NotNull(powerShell);
        using var session = await WorkerSession.StartAsync(host, new WindowsCommandJobFactory(), powerShell, TimeSpan.FromSeconds(60), CancellationToken.None);
        Assert.NotNull(session);
        var modules = WorkerBootstrap.ModuleFolder(host.SystemDirectory);

        async Task<(bool Failed, string Output)> Run(string command)
        {
            var request = new JsonObject
            {
                ["op"] = "run",
                ["modules"] = new JsonArray(Path.Combine(modules, "Microsoft.PowerShell.Utility"), Path.Combine(modules, "Microsoft.PowerShell.Management")),
                ["public"] = new JsonArray("Microsoft.PowerShell.Utility\\Get-Date", "Microsoft.PowerShell.Utility\\Out-String"),
                ["pipeline"] = new JsonArray(new JsonObject { ["command"] = command, ["params"] = new JsonArray() }),
                ["merge"] = false, ["input"] = null, ["maxBytes"] = 65536, ["width"] = 240,
            };
            await session.Channel.SendAsync(request, CancellationToken.None);
            var output = new List<string>();
            while (true)
            {
                var frame = await session.Channel.ReadAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));
                Assert.NotNull(frame);
                var t = WorkerSession.Str(frame, "t");
                if (t == "line") { output.Add(WorkerSession.Str(frame, "s")!); continue; }
                Assert.Equal("end", t);
                return (WorkerSession.Flag(frame, "failed") || WorkerSession.Flag(frame, "hadErrors"), string.Join('\n', output));
            }
        }

        var allowed = await Run("Microsoft.PowerShell.Utility\\Get-Date");
        Assert.False(allowed.Failed, allowed.Output);
        // Get-Random and Get-Location are harmless reads that are not on the allowlist: imported, but Private.
        var random = await Run("Microsoft.PowerShell.Utility\\Get-Random");
        Assert.True(random.Failed);
        Assert.Contains("not recognized", random.Output, StringComparison.OrdinalIgnoreCase);
        var location = await Run("Microsoft.PowerShell.Management\\Get-Location");
        Assert.True(location.Failed);
        Assert.Contains("not recognized", location.Output, StringComparison.OrdinalIgnoreCase);
    }
}
