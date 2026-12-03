using System.Text.RegularExpressions;
using OptimizationTool.Engine.Commands;
using static OptimizationTool.Tests.Commands.StepGuardTestKit;

namespace OptimizationTool.Tests.Commands;

/// <summary>
/// block-list.md §9 (hardware tuning) against sg-3's rule tables (§21 review B10): every BLOCK entry of the note, transcribed
/// below, has a rule; the read forms the note marks OK stay allowed. Like CommandManifestTests, the note itself is re-read
/// when OPTIMUS_RESEARCH_NOTES names the notes folder (it is not in the repo).
/// </summary>
public class StepGuardHardwareParityTests
{
    /// <summary>§9 row "nvidia-smi", the BLOCK column.</summary>
    private static readonly string[] NvidiaSmiBlock =
        ["-pl", "--power-limit", "-lgc", "--lock-gpu-clocks", "-lmc", "--lock-memory-clocks", "-lmcd", "-ac", "--applications-clocks",
         "-cc", "--cuda-clocks", "-dm", "--driver-model", "-fdm", "-e", "--ecc-config", "-c", "--compute-mode"];

    /// <summary>§9 row "nvidia-smi", the OK column (and its resets; -r is WARN, not a block).</summary>
    private static readonly string[] NvidiaSmiOk = ["-q", "-L", "--query-gpu", "-rgc", "-rmc", "-rmcd", "-rac", "-r", "--gpu-reset"];

    /// <summary>§9 row "ryzenadj", the BLOCK column.</summary>
    private static readonly string[] RyzenAdjBlock =
        ["--stapm-limit", "--fast-limit", "--slow-limit", "--tctl-temp", "--vrm-current", "--vrmmax-current", "--set-coall", "--set-coper"];

    private static readonly string[] RyzenAdjOk = ["--info", "--dump-table"];

    /// <summary>§9 row "Intel XTU": writes (-t -id n -v val) and info (-i).</summary>
    private static readonly string[] XtuBlock = ["-t", "-id", "-v"];

    private static readonly string[] XtuOk = ["-i"];

    /// <summary>§9 row "MSI Afterburner": -Profile1..-Profile5.</summary>
    private static readonly string[] AfterburnerBlock = ["-Profile1", "-Profile2", "-Profile3", "-Profile4", "-Profile5"];

    /// <summary>§9 rows blocked by launching the tool, and the BIOS writer of the vendor-modes row.</summary>
    private static readonly (string Tool, string Reason)[] BlockedByName =
    [
        ("throttlestop", "hardware"), ("precisionx1", "hardware"), ("gputweakii", "hardware"), ("gputweakiii", "hardware"), ("cctk", "firmware"),
    ];

    /// <summary>§9 row "NVML / NVAPI" (and AMD ADLX of the EVGA/ASUS/AMD row): setter names in script text; getters are fine.</summary>
    private static readonly string[] SetterBlock = ["nvmldevicesetfanspeed_v2", "nvmldevicesetpowermanagementlimit", "nvapi_gpu_setpstates20", "adlxgpututiningservices_setmanualfantuning"];

    private static readonly string[] SetterOk = ["nvmldevicegettemperature", "nvapi_gpu_getthermalsettings"];

    [Fact]
    public void EveryBlockEntryOfSection9HasARule()
    {
        foreach (var s in NvidiaSmiBlock) Assert.True(StepGuardHardware.Blocks("nvidia-smi", [s, "1"]), "nvidia-smi " + s);
        foreach (var s in NvidiaSmiOk) Assert.False(StepGuardHardware.Blocks("nvidia-smi", [s]), "nvidia-smi " + s);
        foreach (var s in RyzenAdjBlock) Assert.True(StepGuardHardware.Blocks("ryzenadj", [s + "=1"]), "ryzenadj " + s);
        foreach (var s in RyzenAdjOk) Assert.False(StepGuardHardware.Blocks("ryzenadj", [s]), "ryzenadj " + s);
        foreach (var s in XtuBlock) Assert.True(StepGuardHardware.Blocks("xtucli", [s, "1"]), "xtucli " + s);
        foreach (var s in XtuOk) Assert.False(StepGuardHardware.Blocks("xtucli", [s]), "xtucli " + s);
        foreach (var s in AfterburnerBlock) Assert.True(StepGuardHardware.Blocks("msiafterburner", [s]), "msiafterburner " + s);
        foreach (var (tool, reason) in BlockedByName)
        {
            Assert.True(StepGuardWalk.BlockedNames.TryGetValue(tool, out var why), tool);
            Assert.Equal(reason, why);
        }
        foreach (var t in StepGuardHardware.BlockedTools) Assert.Equal(StepReasons.Hardware, StepGuardWalk.BlockedNames[t]);
        foreach (var s in SetterBlock) Assert.True(StepGuardHardware.SetterText(s), s);
        foreach (var s in SetterOk) Assert.False(StepGuardHardware.SetterText(s), s);
        Assert.Contains("win32_fan", StepGuardHardware.FanVoltageClasses);
    }

    [Theory]
    [InlineData(@"nvidia-smi -pl 200")]
    [InlineData(@"ryzenadj --stapm-limit=25000")]
    [InlineData(@"MSIAfterburner.exe -Profile2")]
    [InlineData(@"XtuCli.exe -t -id 34 -v 10")]
    [InlineData(@"C:\Tools\ThrottleStop\ThrottleStop.exe")]
    [InlineData(@"GPUTweakII.exe")]
    [InlineData(@"Invoke-CimMethod -ClassName Win32_Fan -MethodName SetSpeed -Arguments @{DesiredSpeed=100}")]
    [InlineData(@"Set-CimInstance -Query 'SELECT * FROM Win32_Fan' -Property @{DesiredSpeed=100}")]
    public void EachSection9RowIsBlockedAsHardwareEndToEnd(string text) => Assert.Equal("hardware", Expect(text, "blocked", "hardware").Never);

    /// <summary>The transcription above still matches §9 of the note, when the note is available.</summary>
    [Fact]
    public void TheTranscriptionMatchesTheNoteWhenItIsAvailable()
    {
        var folder = Environment.GetEnvironmentVariable("OPTIMUS_RESEARCH_NOTES");
        var path = folder is null ? null : Path.Combine(folder, "block-list.md");
        if (path is null || !File.Exists(path)) return;
        var md = File.ReadAllText(path);
        var from = md.IndexOf("## 9.", StringComparison.Ordinal);
        var to = md.IndexOf("## 10.", StringComparison.Ordinal);
        Assert.True(from >= 0 && to > from);
        var rows = md[from..to].Split('\n').Where(l => l.StartsWith("| ", StringComparison.Ordinal) && !l.StartsWith("| Tool", StringComparison.Ordinal) && !l.StartsWith("|---", StringComparison.Ordinal))
            .Select(l => l.Split(" | ")).ToList();
        string[] Row(string key) => rows.Single(r => r[0].Contains(key, StringComparison.OrdinalIgnoreCase));
        static IEnumerable<string> Switches(string cell) =>
            Regex.Matches(cell, "`([^`]+)`").SelectMany(m => m.Groups[1].Value.Split([' ', '/'], StringSplitOptions.RemoveEmptyEntries))
                .Where(s => s.StartsWith('-'));
        var set = (IEnumerable<string> x) => new SortedSet<string>(x, StringComparer.OrdinalIgnoreCase);

        Assert.Equal(set(NvidiaSmiBlock), set(Switches(Row("nvidia-smi")[1])));
        Assert.Equal(set(RyzenAdjBlock), set(Switches(Row("ryzenadj")[1])));
        Assert.Subset(set(Switches(Row("ryzenadj")[2])), set(RyzenAdjOk));
        Assert.Contains("-Profile1..-Profile5", Row("MSI Afterburner")[0], StringComparison.Ordinal);
        Assert.Contains("XtuCLI", Row("Intel XTU")[0], StringComparison.Ordinal);
        Assert.Contains("`-i`", Row("Intel XTU")[2], StringComparison.Ordinal);
        Assert.Contains("nvmlDeviceSet", Row("NVML")[0], StringComparison.Ordinal);
        Assert.Contains("cctk", Row("Vendor thermal modes")[0], StringComparison.Ordinal);
        // Every row whose writes are blocked is one of the transcribed rows; powercfg stays out.
        string[] transcribed = ["nvidia-smi", "NVML", "MSI Afterburner", "EVGA", "ryzenadj", "Intel XTU", "ThrottleStop", "Fan tools", "Vendor thermal modes"];
        foreach (var r in rows.Where(r => r.Length > 1 && r[1].Contains("BLOCK", StringComparison.Ordinal)))
            Assert.Contains(transcribed, k => r[0].Contains(k, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("BLOCK", Row("powercfg")[1], StringComparison.Ordinal);
    }
}
