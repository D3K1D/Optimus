using System.Text;
using OptimizationTool.Engine.Commands;
using OptimizationTool.Windows.Commands;

namespace OptimizationTool.Windows.Tests.Commands;

/// <summary>
/// m9 §21.3: the approved-step runner over fake jobs and processes (nothing starts): the exact text as -EncodedCommand, an
/// unrestricted job of its own, exit code and both streams, the output cap, the time limit and Stop killing the job.
/// </summary>
public sealed class CommandStepRunnerTests
{
    private const string Ps = @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell-step.exe"; // not the fake worker's path: a scripted process

    private static (WindowsCommandStepRunner Runner, FakeCommandWorld World) Rig(FakeNativeScript script)
    {
        var world = new FakeCommandWorld { Native = _ => script };
        world.Host.PowerShellPath = Ps;
        var runner = new WindowsCommandStepRunner(world.Jobs, world.Host, _ => new Dictionary<string, string> { ["PATH"] = "x" }, TimeSpan.FromMilliseconds(10));
        return (runner, world);
    }

    [Fact]
    public async Task AStepEndsOnlyWhenItsJobIsEmpty_SoAnInstallerStartedWithoutWaitRunsToItsEnd()
    {
        var (runner, world) = Rig(new FakeNativeScript(["started setup"], [], 0));
        world.JobChildren = 1; // Start-Process setup.exe without -Wait: still in the job after PowerShell exits
        var run = runner.RunAsync(Run("Start-Process C:\\dl\\setup.exe"), CancellationToken.None);
        await FakeCommandWorld.Until(() => world.Natives.Count == 1 && world.Natives.Single().Process.HasExited);
        await Task.Delay(200);
        Assert.False(run.IsCompleted); // PowerShell has exited; the installer has not
        var job = world.Jobs.Created.Single();
        Assert.Equal(0, job.Kills); // nothing was ended
        Volatile.Write(ref job.Children, 0); // the installer finishes
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(CommandRunState.Done, result.State);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("started setup\n", result.Output);
        Assert.Equal(1, job.Kills); // only the close of the empty job
    }

    [Fact]
    public async Task AJobThatNeverEmpties_TimesOutAndIsKilled_AndStopEndsItAtOnce()
    {
        var (runner, world) = Rig(new FakeNativeScript(["started"], [], 0));
        world.JobChildren = 1;
        var timedOut = await runner.RunAsync(Run("Start-Process C:\\dl\\app.exe", timeout: TimeSpan.FromMilliseconds(300)), CancellationToken.None);
        Assert.Equal(CommandRunState.TimedOut, timedOut.State);
        Assert.Null(timedOut.ExitCode);
        var first = world.Jobs.Created.Single();
        Assert.True(first.Kills >= 2); // killed at the limit, then closed
        Assert.Equal(0, first.ActiveProcesses);

        using var stop = new CancellationTokenSource();
        var stopping = runner.RunAsync(Run("Start-Process C:\\dl\\app.exe"), stop.Token);
        await FakeCommandWorld.Until(() => world.Natives.Count == 2 && world.Natives.Last().Process.HasExited);
        await stop.CancelAsync();
        var stopped = await stopping.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(CommandRunState.Stopped, stopped.State);
        Assert.Equal(0, world.Jobs.Created.Last().ActiveProcesses);
    }

    [Fact]
    public void AnAdministratorStepsEnvironment_IsBuiltFromScratch_WithTheSystemModuleFolderOnly()
    {
        // §21 review C1 (R3): nothing of the user's environment reaches an elevated step.
        const string sys = @"C:\Windows\System32";
        var folder = @"C:\ProgramData\OptimizationTool\plan-run\w-0123456789abcdef";
        var scratch = OptimizationTool.Windows.Actions.Scripts.PowerShellInterpreter.Environment(folder, sys, f => f switch
        {
            Environment.SpecialFolder.Windows => @"C:\Windows",
            Environment.SpecialFolder.ProgramFiles => @"C:\Program Files",
            Environment.SpecialFolder.UserProfile => @"C:\Users\u",
            _ => @"C:\Somewhere",
        }, "u", "PC", "PC", 8, true);
        var env = WindowsCommandStepRunner.AdministratorEnvironment(scratch, sys);
        Assert.Equal(@"C:\Windows\System32\WindowsPowerShell\v1.0\Modules", env["PSModulePath"]);
        Assert.Equal((folder, folder), (env["TEMP"], env["TMP"]));
        Assert.Equal(@"C:\Windows\System32;C:\Windows\System32\Wbem;C:\Windows\System32\WindowsPowerShell\v1.0", env["PATH"]);
        foreach (var key in env.Keys)
            Assert.False(key.StartsWith("COR_", StringComparison.OrdinalIgnoreCase) || key.StartsWith("CORECLR_", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase) || key.StartsWith("COMPlus_", StringComparison.OrdinalIgnoreCase), key);
        // On this PC, whatever this test process inherited: still none of it.
        Environment.SetEnvironmentVariable("COR_PROFILER_PATH", @"C:\Users\u\evil.dll");
        try
        {
            var real = WindowsCommandStepRunner.AdministratorEnvironment(folder);
            Assert.False(real.ContainsKey("COR_PROFILER_PATH"));
            Assert.Equal(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "Modules"), real["PSModulePath"]);
            Assert.DoesNotContain(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), real["PSModulePath"], StringComparison.OrdinalIgnoreCase);
            Assert.Equal(folder, real["TEMP"]);
        }
        finally { Environment.SetEnvironmentVariable("COR_PROFILER_PATH", null); }
    }

    [Fact]
    public async Task EachStepGetsTheEnvironmentBuiltForItsOwnFolder()
    {
        var world = new FakeCommandWorld { Native = _ => new FakeNativeScript(["ok"], [], 0) };
        world.Host.PowerShellPath = Ps;
        var asked = new List<string>();
        var runner = new WindowsCommandStepRunner(world.Jobs, world.Host, f => { asked.Add(f); return new Dictionary<string, string> { ["TEMP"] = f }; }, TimeSpan.FromMilliseconds(10));
        await runner.RunAsync(Run("Get-Date", folder: @"C:\ProgramData\OptimizationTool\plan-run\w-1"), CancellationToken.None);
        Assert.Equal([@"C:\ProgramData\OptimizationTool\plan-run\w-1"], asked);
        var (launch, _, _) = Assert.Single(world.Natives);
        Assert.Equal(@"C:\ProgramData\OptimizationTool\plan-run\w-1", launch.Environment["TEMP"]);
        Assert.Equal(@"C:\ProgramData\OptimizationTool\plan-run\w-1", launch.WorkingDirectory);
    }

    private const string Scratch = @"C:\Fake\OptimusCommands\w-plan";

    private static CommandStepRun Run(string command, int maxBytes = 1 << 20, TimeSpan? timeout = null, string? folder = Scratch) =>
        new("op-1", 1, command, timeout ?? TimeSpan.FromSeconds(10), maxBytes) { Folder = folder };

    [Fact]
    public async Task RunsTheExactText_AsEncodedCommand_InAnUnrestrictedJobOfItsOwn()
    {
        var (runner, world) = Rig(new FakeNativeScript(["line one", "line two"], ["warn"], 0));
        const string command = "Set-DnsClientServerAddress -InterfaceAlias 'Wi-Fi' -ServerAddresses 1.1.1.1\nipconfig /flushdns";
        var result = await runner.RunAsync(Run(command), CancellationToken.None);
        Assert.Equal(CommandRunState.Done, result.State);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("line one\n", result.Output);
        Assert.Contains("warn\n", result.Output);
        var (launch, _, job) = Assert.Single(world.Natives);
        Assert.Equal(Ps, launch.FileName);
        Assert.Equal(["-NoProfile", "-NonInteractive", "-InputFormat", "None", "-OutputFormat", "Text", "-EncodedCommand"], launch.Arguments.Take(7));
        Assert.Equal(command, Encoding.Unicode.GetString(Convert.FromBase64String(launch.Arguments[7])));
        Assert.False(launch.KeepInput);
        Assert.Equal(Scratch, launch.WorkingDirectory); // the plan's scratch folder, never the profile folder
        Assert.False(job.Limits.Restricted);
        Assert.True(job.Disposed); // kill on close: anything the step left behind ends with it
    }

    [Fact]
    public async Task ThePlanFolder_IsANewHostMadeFolder_RemovedOnDispose_AndAStepWithoutOneNeverStarts()
    {
        var (runner, world) = Rig(new FakeNativeScript(["ok"], [], 0));
        var folder = runner.CreateFolder();
        Assert.Equal(Assert.Single(world.Host.Created), folder.Path);
        var result = await runner.RunAsync(Run("Get-Thing", folder: folder.Path), CancellationToken.None);
        Assert.Equal(CommandRunState.Done, result.State);
        Assert.Equal(folder.Path, Assert.Single(world.Natives).Launch.WorkingDirectory);
        Assert.Empty(world.Host.Deleted);
        folder.Dispose();
        folder.Dispose();
        Assert.Equal([folder.Path], world.Host.Deleted);

        var none = await runner.RunAsync(Run("Get-Thing", folder: null), CancellationToken.None);
        Assert.Equal(CommandRunState.NotStarted, none.State);
        Assert.Equal("no_folder", none.Code);
        Assert.Single(world.Natives);
    }

    [Fact]
    public async Task ANonZeroExit_IsReturnedAsItsCode_AndTheOutputIsCapped()
    {
        var (runner, _) = Rig(new FakeNativeScript([new string('x', 50), new string('y', 50)], [], 3));
        var result = await runner.RunAsync(Run("Get-Thing", maxBytes: 60), CancellationToken.None);
        Assert.Equal(CommandRunState.Done, result.State);
        Assert.Equal(3, result.ExitCode);
        Assert.True(result.Truncated);
        Assert.True(result.Output.Length <= 60);
    }

    [Fact]
    public async Task TheTimeLimitAndStop_KillTheJob()
    {
        var (runner, world) = Rig(new FakeNativeScript(["started"], [], 0, Hang: true));
        var timedOut = await runner.RunAsync(Run("Start-Sleep 999", timeout: TimeSpan.FromMilliseconds(200)), CancellationToken.None);
        Assert.Equal(CommandRunState.TimedOut, timedOut.State);
        Assert.Null(timedOut.ExitCode);
        Assert.True(world.Jobs.Created.Single().Kills > 0);

        using var stop = new CancellationTokenSource(200);
        var stopped = await runner.RunAsync(Run("Start-Sleep 999"), stop.Token);
        Assert.Equal(CommandRunState.Stopped, stopped.State);
    }

    [Fact]
    public async Task AClixmlErrorStream_IsDecodedToItsMessages_ProgressDropped()
    {
        const string xml = "<Objs Version=\"1.1.0.1\" xmlns=\"http://schemas.microsoft.com/powershell/2004/04\"><Obj S=\"progress\" RefId=\"0\"><TN RefId=\"0\"><T>System.Management.Automation.PSCustomObject</T></TN><MS><I64 N=\"SourceId\">1</I64></MS></Obj><S S=\"Error\">Access is denied._x000D__x000A_</S><S S=\"Warning\">Be careful</S></Objs>";
        var (runner, _) = Rig(new FakeNativeScript(["2026"], ["#< CLIXML", xml], 1));
        var result = await runner.RunAsync(Run("Get-Thing"), CancellationToken.None);
        Assert.Equal("2026\nAccess is denied.\nBe careful\n", result.Output);
        Assert.Equal(1, result.ExitCode);
    }

    [Fact]
    public async Task NoPowerShell_OrARefusedJob_IsNotStarted()
    {
        var (runner, world) = Rig(new FakeNativeScript([], [], 0));
        world.Host.PowerShellPath = null;
        Assert.Equal(CommandRunState.NotStarted, (await runner.RunAsync(Run("x"), CancellationToken.None)).State);
        world.Host.PowerShellPath = Ps;
        world.Jobs.Refuse = true;
        var refused = await runner.RunAsync(Run("x"), CancellationToken.None);
        Assert.Equal(CommandRunState.NotStarted, refused.State);
        Assert.Equal("launch_failed", refused.Code);
        Assert.Empty(world.Natives);
    }
}

/// <summary>
/// The real Zone.Identifier read on this PC: a temp file this test makes (with and without the stream), read while the
/// signature seam holds it, then deleted. Nothing else is touched.
/// </summary>
[Trait("Category", "Live")]
public sealed class WindowsDownloadZonesLiveTests
{
    [Fact]
    public void ReadsTheZoneOfAFileItMade_WhileTheFileIsHeld()
    {
        var folder = Path.Combine(Path.GetTempPath(), "optimus-zone-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var marked = Path.Combine(folder, "marked.exe");
            var plain = Path.Combine(folder, "plain.exe");
            File.WriteAllBytes(marked, [0x4D, 0x5A]);
            File.WriteAllBytes(plain, [0x4D, 0x5A]);
            File.WriteAllText(marked + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://example.com/setup.exe\r\n");

            var opened = new WindowsProgramSignatures().Open(marked);
            using (opened.Held)
            {
                Assert.NotNull(opened.Held);
                Assert.Equal(DownloadZone.Internet, new WindowsDownloadZones().ZoneOf(marked)); // readable while held
            }
            Assert.Null(new WindowsDownloadZones().ZoneOf(plain));
            Assert.Null(new WindowsDownloadZones().ZoneOf(Path.Combine(folder, "missing.exe")));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}

/// <summary>The real runner on this PC: a pure read only (Get-Date). Nothing changes.</summary>
[Trait("Category", "Live")]
public sealed class CommandStepRunnerLiveTests
{
    [Fact]
    public async Task RunsAPureRead_WithItsExitCode()
    {
        var runner = new WindowsCommandStepRunner();
        string path;
        using (var folder = runner.CreateFolder())
        {
            path = folder.Path;
            var result = await runner.RunAsync(new CommandStepRun("op-live", 1, "Get-Date -Format yyyy; (Get-Location).Path", TimeSpan.FromSeconds(60), 64 * 1024)
            {
                Folder = folder.Path,
            }, CancellationToken.None);
            Assert.Equal(CommandRunState.Done, result.State);
            Assert.Equal(0, result.ExitCode);
            var lines = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.Matches(@"^\d{4}$", lines[0]);
            Assert.Equal(folder.Path.TrimEnd('\\'), lines[1].TrimEnd('\\'), ignoreCase: true); // it ran in the plan's folder
        }
        Assert.False(Directory.Exists(path)); // removed at the end
    }
}
