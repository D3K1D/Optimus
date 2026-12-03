using System.Text;
using OptimizationTool.Windows.Actions.Scripts;

namespace OptimizationTool.Tests.Scripts;

/// <summary>
/// The PowerShell child-process parts shared by command steps and the locked worker that can be checked without starting
/// anything: the command line, the from-scratch environment and stream draining.
/// </summary>
public class ScriptRunnerPartsTests
{
    [Fact]
    public void The_command_line_is_quoted_per_argument()
    {
        Assert.Equal(@"""C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe"" -NoProfile -File ""C:\x y\script.ps1""",
            PowerShellInterpreter.CommandLine(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", ["-NoProfile", "-File", @"C:\x y\script.ps1"]));
        Assert.Equal(@"""a"" ""b\"" c"" d\", PowerShellInterpreter.CommandLine("a", ["b\" c", @"d\"]));
        Assert.Equal(@"C:\Windows\System32\WindowsPowerShell\v1.0", PowerShellInterpreter.FolderOf(@"C:\Windows\System32"));
    }

    [Fact]
    public void The_environment_is_built_from_scratch_nothing_inherited()
    {
        string Folder(Environment.SpecialFolder f) => f switch
        {
            Environment.SpecialFolder.Windows => @"C:\Windows",
            Environment.SpecialFolder.ProgramFiles => @"C:\Program Files",
            Environment.SpecialFolder.UserProfile => @"C:\Users\Sam",
            Environment.SpecialFolder.CommonDesktopDirectory => @"C:\Users\Public\Desktop",
            _ => @"C:\Other",
        };
        var env = PowerShellInterpreter.Environment(@"C:\d\script-runs\ab", @"C:\Windows\System32", Folder, "Sam", "DESKTOP-SAM7", "DESKTOP-SAM7", 8, true);
        Assert.Equal(@"C:\Windows\System32;C:\Windows\System32\Wbem;C:\Windows\System32\WindowsPowerShell\v1.0", env["PATH"]);
        Assert.Equal(@"C:\Program Files\WindowsPowerShell\Modules;C:\Windows\System32\WindowsPowerShell\v1.0\Modules", env["PSModulePath"]);
        Assert.Equal(@"C:\d\script-runs\ab", env["TEMP"]);
        Assert.Equal(@"C:\d\script-runs\ab", env["TMP"]);
        Assert.Equal(@"C:\Windows", env["SystemRoot"]);
        Assert.Equal("C:", env["SystemDrive"]);
        Assert.Equal(@"\Users\Sam", env["HOMEPATH"]);
        // Nothing from this process: no profiler, startup hook, module path or any other variable it happens to have.
        Environment.SetEnvironmentVariable("OT_SCRIPT_TEST_LEAK", "leak");
        try
        {
            var real = PowerShellInterpreter.Environment(@"C:\d\x");
            Assert.DoesNotContain("OT_SCRIPT_TEST_LEAK", real.Keys);
            foreach (var bad in new[] { "COR_ENABLE_PROFILING", "COR_PROFILER", "CORECLR_ENABLE_PROFILING", "DOTNET_STARTUP_HOOKS", "PSExecutionPolicyPreference", "__PSLockdownPolicy" })
                Assert.DoesNotContain(bad, real.Keys);
            Assert.Equal(@"C:\d\x", real["TEMP"]);
        }
        finally { Environment.SetEnvironmentVariable("OT_SCRIPT_TEST_LEAK", null); }
        Assert.Equal("A=1\0b=2\0\0", ScriptProcess.Block(new Dictionary<string, string> { ["b"] = "2", ["A"] = "1", ["bad=name"] = "x" }));
    }

    [Fact]
    public async Task Streams_are_drained_into_bounded_lines()
    {
        var lines = new List<string>();
        var text = "one\r\ntwo\n" + new string('x', 10) + "\nlast";
        await ScriptProcess.DrainAsync(new MemoryStream(Encoding.ASCII.GetBytes(text)), Encoding.ASCII, lines.Add, maxLine: 4);
        Assert.Equal(["one", "two", "xxxx", "xxxx", "xx", "last"], lines);
    }
}
