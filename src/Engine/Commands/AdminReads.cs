using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OptimizationTool.Engine.Commands;

/// <summary>
/// One fixed entry of the manifest's admin list (m9 §21.11 item 6): a ready-made read that needs administrator rights,
/// as an exact command text from readonly-commands.md §6. <see cref="Label"/> and <see cref="Reads"/> are the design's
/// words for the check it replaces (Design System v79, "Windows dialogs", "Administrator checks").
/// </summary>
public sealed record AdminReadEntry(string Id, string Command, string Label, string Reads);

/// <summary>
/// Administrator read requests for commands (m9 §21.11 item 6, §17.2): what the host and the elevated helper share. A
/// request item is either a compiled check (Agent.AdminChecks), an entry of <see cref="Entries"/> (its fixed text), or the
/// AI's own command (<see cref="CommandId"/>). Command items run in the helper's locked worker exactly as its own
/// classifier saw them; each result is one item (<see cref="ResultItem"/>) carrying the RAW output, which the host filters
/// with run_command's output filter before anyone sees it.
/// </summary>
public static partial class AdminReads
{
    /// <summary>The id of a request item that is the AI's own command.</summary>
    public const string CommandId = "command";

    /// <summary>
    /// The version of the command path (classifier, manifest, result item shape). Host and helper are built together; a
    /// request at another version is refused by the helper (version_mismatch).
    /// </summary>
    public const string Version = "1";

    /// <summary>A command item's reason, as run_command's (the user reads it in the app and in the helper's window).</summary>
    public const int MaxWhy = 200;

    /// <summary>What one command may hand back before the host filters it (the frame to the host is smaller still).</summary>
    public const int MaxRawBytes = 1 << 20;

    /// <summary>The helper's watchdog above the worker's own time limit for a command (start-up of a run, the frame).</summary>
    public static readonly TimeSpan WatchdogMargin = TimeSpan.FromSeconds(30);

    /// <summary>Starting the helper's elevated worker (the offered check and the session) before its window, at most.</summary>
    public static readonly TimeSpan WorkerStart = TimeSpan.FromMinutes(2);

    public const string StorageHealth = Agent.AdminChecks.StorageHealth, Encryption = Agent.AdminChecks.Encryption;

    /// <summary>
    /// The manifest's admin list: the two compiled checks of §17.2 that §6 gives a command form for. Disk health is
    /// <c>Get-StorageReliabilityCounter</c> (admin), fed by <c>Get-PhysicalDisk</c> and cut to its counters (no serial
    /// numbers); drive encryption is <c>Get-BitLockerVolume</c> (admin), which the classifier only lets through with its forced
    /// projection (no key protectors, so no recovery password). Defender's history has no administrator form in §6
    /// (<c>Get-MpThreat</c> and <c>Get-MpThreatDetection</c> work as the user), so it stays a compiled check.
    /// </summary>
    public static readonly IReadOnlyList<AdminReadEntry> Entries =
    [
        new(StorageHealth, "Get-PhysicalDisk | Get-StorageReliabilityCounter | Select-Object DeviceId,Temperature,Wear,ReadErrorsTotal,WriteErrorsTotal,PowerOnHours",
            "Disk health", "Your drives’ own health reports and warnings."),
        new(Encryption, "Get-BitLockerVolume", "Drive encryption status", "Whether BitLocker protects each drive."),
    ];

    public static AdminReadEntry? Entry(string? id) => Entries.FirstOrDefault(e => e.Id == id);

    /// <summary>A command item: the AI's own command or an entry of the admin list.</summary>
    public static bool IsCommandItem(string? id) => id == CommandId || Entry(id) is not null;

    /// <summary>
    /// A command item's shape as host and helper check it before anything runs: the version, no window, the command text
    /// (an entry's must be its fixed text exactly; a free one 1–4096 characters), the reason (a free command needs one of at
    /// most 200 plain characters; an entry has none, its line is compiled). Null when it fits; otherwise a refusal code.
    /// </summary>
    public static string? ShapeError(string id, string handlerVersion, int? window, string? command, string? why)
    {
        if (handlerVersion != Version) return "version_mismatch";
        if (window is not null || string.IsNullOrEmpty(command) || command.Length > CommandClassifier.MaxTextLength) return "bad_request";
        if (Entry(id) is { } entry) return command == entry.Command ? why is null ? null : "bad_request" : "command_changed";
        if (id != CommandId) return "check_not_allowed";
        return why is not null && PlainWhy(why) ? null : "bad_request";
    }

    /// <summary>A reason the helper may show: 1–200 characters, no control or format characters.</summary>
    public static bool PlainWhy(string why) =>
        why.Length is > 0 and <= MaxWhy && !why.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format);

    // ---------------------------------------------------------------- time limits (run_command's, shared with the helper)

    /// <summary>m9 §21.11 item 8: one command's time limit; the research note's long reads get 120 s.</summary>
    public static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30), LongCommandTimeout = TimeSpan.FromSeconds(120);

    /// <summary>The research note's long reads (Get-ComputerInfo, pathping, DISM /ScanHealth, powercfg /energy) get 120 s.</summary>
    public static TimeSpan TimeoutFor(CommandSpec spec) =>
        spec.Statements.SelectMany(s => s.Pipeline).Any(IsLongRead) ? LongCommandTimeout : CommandTimeout;

    /// <summary>The helper's watchdog for one command item: its own limit plus <see cref="WatchdogMargin"/>.</summary>
    public static TimeSpan Watchdog(CommandSpec spec) => TimeoutFor(spec) + WatchdogMargin;

    /// <summary>The longest a command item can take in the helper (for the host's wait and the helper's budget).</summary>
    public static TimeSpan MaxWatchdog => LongCommandTimeout + WatchdogMargin;

    /// <summary>
    /// The longest the helper's reading can take for a request of these item ids: 60 s per compiled check, the longest
    /// command time and margin per command item, and starting its worker once when there is any command item.
    /// </summary>
    public static TimeSpan ReadWork(IReadOnlyCollection<string> ids)
    {
        var commands = ids.Count(IsCommandItem);
        return Agent.AdminChecks.CheckTimeout * (ids.Count - commands) + MaxWatchdog * commands + (commands > 0 ? WorkerStart : TimeSpan.Zero);
    }

    private static bool IsLongRead(SpecElement e)
    {
        static bool Arg(SpecElement e, params string[] words) =>
            (e.Argv ?? []).Any(a => words.Any(w => string.Equals(a.TrimStart('/', '-'), w, StringComparison.OrdinalIgnoreCase)));
        return e.Kind switch
        {
            SpecKinds.Cmdlet => string.Equals(e.Name, "Get-ComputerInfo", StringComparison.OrdinalIgnoreCase),
            SpecKinds.Native => e.Name.ToLowerInvariant() switch
            {
                "pathping.exe" => true,
                "dism.exe" => Arg(e, "scanhealth"),
                "powercfg.exe" => Arg(e, "energy"),
                _ => false,
            },
            _ => false,
        };
    }

    // ---------------------------------------------------------------- the result item

    /// <summary>How a command item's run ended, as its result item says.</summary>
    public static readonly IReadOnlyList<string> RunStates = ["done", "failed", "timed_out", "stopped", "not_started"];

    private static readonly HashSet<string> ResultKeys = ["run", "exitCode", "output", "truncated", "code"];

    /// <summary>
    /// The one result item of a command item: <c>{run, exitCode, output, truncated, code}</c>. <c>output</c> is RAW (the
    /// helper never filters; the host does, before anything is stored or shown).
    /// </summary>
    public static JsonObject ResultItem(CommandRunResult r, string output, bool truncated) => new()
    {
        ["run"] = r.State switch
        {
            CommandRunState.Done => "done",
            CommandRunState.TimedOut => "timed_out",
            CommandRunState.Stopped => "stopped",
            CommandRunState.NotStarted => "not_started",
            _ => "failed",
        },
        ["exitCode"] = r.ExitCode,
        ["output"] = output,
        ["truncated"] = truncated,
        ["code"] = r.Code is { } c && CodeRegex().IsMatch(c) ? c : null,
    };

    /// <summary>Strict (host intake): exactly the five keys, each of its type.</summary>
    public static bool ConformsResult(JsonNode? item) =>
        item is JsonObject o && o.Count == ResultKeys.Count && o.All(kv => ResultKeys.Contains(kv.Key))
        && o["run"] is JsonValue rv && rv.TryGetValue<string>(out var run) && RunStates.Contains(run)
        && (o["exitCode"] is null || (o["exitCode"] is JsonValue ev && ev.TryGetValue<int>(out _)))
        && o["output"] is JsonValue ov && ov.TryGetValue<string>(out _)
        && o["truncated"] is JsonValue tv && tv.TryGetValue<bool>(out _)
        && (o["code"] is null || (o["code"] is JsonValue cv && cv.TryGetValue<string>(out var code) && CodeRegex().IsMatch(code)));

    [GeneratedRegex("^[a-z_]{1,40}$")]
    private static partial Regex CodeRegex();
}
