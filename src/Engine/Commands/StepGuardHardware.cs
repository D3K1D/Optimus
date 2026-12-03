using System.Text.RegularExpressions;

namespace OptimizationTool.Engine.Commands;

/// <summary>
/// sg-3's hardware-tuning rules (block-list.md §9; product decision: safe fan curves only, voltage warn-only): every BLOCK
/// entry of §9 has a rule here or in the guard's blocked names, and StepGuardHardwareParityTests holds the two together.
/// A write from these tools is Blocked with <see cref="StepAssessment.Never"/> "hardware"; their read forms stay allowed.
/// </summary>
internal static class StepGuardHardware
{
    /// <summary>nvidia-smi's writes (§9 row 1): power limit, locked clocks, application and CUDA clocks, driver model, ECC, compute mode.</summary>
    public static readonly string[] NvidiaSmiWrites =
    [
        "-pl", "--power-limit", "-lgc", "--lock-gpu-clocks", "-lmc", "--lock-memory-clocks", "-lmcd", "--lock-memory-clocks-deferred",
        "-ac", "--applications-clocks", "-cc", "--cuda-clocks", "-dm", "--driver-model", "-fdm", "--force-driver-model",
        "-e", "--ecc-config", "-c", "--compute-mode",
    ];

    /// <summary>ryzenadj's read switches (§9): any other switch is a limit, temperature or curve-optimizer write.</summary>
    public static readonly string[] RyzenAdjReads = ["-i", "--info", "--dump-table", "-h", "--help"];

    /// <summary>Intel XTU's command line (§9, switches unverified): only its info switch reads; anything else may apply a value or profile.</summary>
    public static readonly string[] XtuCliReads = ["-i", "-info", "--info", "-h", "-help", "--help", "-?", "/?"];

    /// <summary>Tools whose launch applies saved voltages, clocks or fan settings (§9: ThrottleStop applies its ini; EVGA
    /// Precision X1 and ASUS GPU Tweak apply their profiles): blocked by name.</summary>
    public static readonly string[] BlockedTools =
    [
        "throttlestop", "precisionx1", "precisionx", "precisionx_x64", "precisionxoc", "gputweak", "gputweakii", "gputweakiii", "gputweak3",
    ];

    /// <summary>The native tools ruled by <see cref="Blocks"/>.</summary>
    public static readonly string[] ArgumentTools = ["nvidia-smi", "ryzenadj", "msiafterburner", "xtucli"];

    /// <summary>WMI/CIM classes of fans and voltage or current probes: a method or a property write on them is hardware tuning.</summary>
    public static readonly string[] FanVoltageClasses =
        ["win32_fan", "cim_fan", "win32_voltageprobe", "cim_voltagesensor", "win32_currentprobe", "cim_currentsensor"];

    /// <summary>Script text naming a hardware setter (§9: NVML <c>nvmlDeviceSet*</c>, NVAPI <c>NvAPI_*Set*</c>, AMD ADLX setters).</summary>
    public static bool SetterText(string lower) =>
        lower.Contains("nvmldeviceset", StringComparison.Ordinal)
        || Regex.IsMatch(lower, @"(nvapi|adlx)[a-z0-9_]*?_set", RegexOptions.CultureInvariant); // NvAPI_GPU_SetPstates20, not NvAPI_GPU_GetThermalSettings

    /// <summary>Whether a tool of <see cref="ArgumentTools"/> writes with these arguments (null entries: not constant, never a write here;
    /// the guard makes them Danger on its own).</summary>
    public static bool Blocks(string tool, IReadOnlyList<string?> argv)
    {
        var switches = argv.Where(a => a is not null && a.Length > 1 && a[0] is '-' or '/').Select(a => a!.ToLowerInvariant()).ToList();
        switch (tool.ToLowerInvariant())
        {
            case "nvidia-smi":
                return switches.Any(a => NvidiaSmiWrites.Any(w => a == w || a.StartsWith(w + "=", StringComparison.Ordinal)));
            case "ryzenadj":
                return switches.Any(a => a.StartsWith('-') && !RyzenAdjReads.Contains(a));
            case "msiafterburner":
                return switches.Any(a => a.Length > 8 && a[1..].StartsWith("profile", StringComparison.Ordinal) && char.IsAsciiDigit(a[8]));
            case "xtucli":
                return switches.Any(a => !XtuCliReads.Contains(a));
            default:
                return false;
        }
    }
}
