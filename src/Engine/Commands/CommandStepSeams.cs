namespace OptimizationTool.Engine.Commands;

// §21 phase 2 part P (contracts/m9-ai-powers.md §21.3, §21.11 items 4, 5, 9, 11, 12): the seams of command steps in plans.
// A command step runs only after the user approved the exact ticked commands; then it runs AS WRITTEN (the full language,
// never the locked read-only runspace of phase 1), as the user, in its own job object. Tests use fakes for every seam here.

/// <summary>
/// One approved command step to run. <see cref="Command"/> is the exact approved text (placeholders already expanded when the
/// plan was made); <see cref="Timeout"/> and <see cref="MaxOutputBytes"/> are runaway protection only.
/// </summary>
public sealed record CommandStepRun(string OperationId, int N, string Command, TimeSpan Timeout, int MaxOutputBytes)
{
    /// <summary>The plan's scratch folder (<see cref="ICommandStepRunner.CreateFolder"/>): the step's working folder. A runner refuses a step without one.</summary>
    public string? Folder { get; init; }
}

/// <summary>
/// Runs an approved command step: a System32 Windows PowerShell started with -NoProfile, as the user, inside a job object
/// (killed on Stop, on the time limit and when the host stops). The step ends only when PowerShell has exited AND the job has
/// no process left (an installer started without -Wait is not cut off), or at the time limit (the job is killed: timed out).
/// The output it returns is raw: the caller filters it before
/// anyone (the user or the AI) sees it. Cancelling <c>ct</c> is Stop: every process in the job ends.
/// </summary>
public interface ICommandStepRunner
{
    /// <summary>
    /// A fresh, empty, app-made folder for one plan's run: every step of the run works in it (never the profile folder), and
    /// the guard reads a relative path without <c>..</c> as this folder. Made at the run's start; disposing it removes it
    /// (best effort, never throws). Throws when it can't be made: then nothing runs.
    /// </summary>
    IPlanFolder CreateFolder();

    Task<CommandRunResult> RunAsync(CommandStepRun run, CancellationToken ct);

    /// <summary>
    /// §21 final R: the exact environment a step in <paramref name="folder"/> runs with, so the program check finds programs
    /// on the same PATH the run uses. Null: this process's environment (a runner that passes it on unchanged).
    /// </summary>
    IReadOnlyDictionary<string, string>? EnvironmentFor(string folder) => null;
}

/// <summary>One plan run's scratch folder (<see cref="ICommandStepRunner.CreateFolder"/>). Dispose removes it.</summary>
public interface IPlanFolder : IDisposable
{
    string Path { get; }
}

/// <summary>
/// A program file held open for reading with read sharing only (no writer, renamer or deleter until disposed), from the
/// signature check until the step that starts it has ended. <see cref="LastChanged"/>: the latest of its creation, last
/// write and change times, read through the held handle.
/// </summary>
public interface IHeldProgram : IDisposable
{
    string Path { get; }
    DateTimeOffset LastChanged { get; }
}

/// <summary>An Authenticode answer: <c>signed</c> (with the leaf signer), <c>unsigned</c> or <c>invalid</c>.</summary>
public sealed record ProgramSignatureResult(string Status, string? Publisher)
{
    public const string Signed = "signed", Unsigned = "unsigned", Invalid = "invalid";
}

/// <summary>A held program, or why it could not be held: <c>missing</c> (nothing there: the step is refused before it starts,
/// §21 final R item 3) or <c>locked</c>.</summary>
public sealed record HeldProgramResult(IHeldProgram? Held, string? Problem)
{
    public const string Missing = "missing", Locked = "locked";
}

/// <summary>The downloaded-installer rule's file seam (§21.11 item 12, the accepted rule).</summary>
public interface IProgramSignatures
{
    /// <summary>Opens the file with read sharing only. Never throws.</summary>
    HeldProgramResult Open(string path);

    /// <summary>The held file's Authenticode signature (offline). Never throws: anything unreadable is invalid.</summary>
    ProgramSignatureResult Verify(IHeldProgram held);
}

/// <summary>
/// Where a file came from, by its <c>Zone.Identifier</c> stream (the mark Windows and browsers put on downloads). The
/// downloaded-installer rule checks a program whose ZoneId is 3 (Internet) or 4 (Untrusted) whatever its file times say, so
/// a download with an old time can't escape the check.
/// </summary>
public interface IDownloadZones
{
    /// <summary>The ZoneId in the file's Zone.Identifier stream; null when it has none or it can't be read. Never throws.</summary>
    int? ZoneOf(string path);
}

/// <summary>The zones that mean "from the web".</summary>
public static class DownloadZone
{
    public const int Internet = 3, Untrusted = 4;

    public static bool FromWeb(int? zone) => zone is Internet or Untrusted;

    /// <summary>The ZoneId of a Zone.Identifier stream's text (<c>[ZoneTransfer]</c> then <c>ZoneId=n</c>); null when there is none.</summary>
    public static int? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var inSection = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().Trim('\0', '﻿');
            if (line.StartsWith('[')) { inSection = line.Equals("[ZoneTransfer]", StringComparison.OrdinalIgnoreCase); continue; }
            if (!inSection) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0 || !line[..eq].Trim().Equals("ZoneId", StringComparison.OrdinalIgnoreCase)) continue;
            return int.TryParse(line[(eq + 1)..].Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var zone)
                ? zone : null;
        }
        return null;
    }
}

/// <summary>
/// The real parser for a plan's ticked commands joined in order (m9 §21 P2 integration, "the whole plan in order"): besides
/// each step on its own, the joined text is assessed at approval and again before the run, so a link, a <c>cd</c> or a
/// variable set in one step and used in a later one is seen. Parses only; never runs anything.
/// </summary>
public interface IStepParser
{
    /// <summary>A parser session, or null when no parser can start on this PC (then a plan of several commands can't be approved).</summary>
    Task<IStepParseSession?> OpenAsync(CancellationToken ct);
}

/// <summary>One parser session: the context the guard assesses with, and the real parse of a text.</summary>
public interface IStepParseSession : IAsyncDisposable
{
    ClassifyContext Context { get; }

    Task<PsParse> ParseAsync(string text, CancellationToken ct);
}

/// <summary>
/// The production <see cref="IStepParser"/>: a command worker of its own (the same 5.1 parser and emitter the agent's steps
/// were parsed with), started for one check and closed after it. Its context is the agent's: the shipped manifest, the
/// commands this PC offers, and this process's environment. <paramref name="stepEnvironment"/> (§21 final R item 2): the
/// environment the assessed steps run with, when it is not this process's (the helper's administrator steps).
/// </summary>
public sealed class WorkerStepParser(ICommandWorkerFactory workers, Func<DateTimeOffset>? now = null, Func<string, string?>? stepEnvironment = null) : IStepParser
{
    public async Task<IStepParseSession?> OpenAsync(CancellationToken ct)
    {
        var worker = await Task.Run(() => workers.Start("plan-sequence"), ct).ConfigureAwait(false);
        return worker is null ? null : new Session(worker, new ClassifyContext(CommandManifest.Default, worker.Offered, now ?? (() => DateTimeOffset.UtcNow))
        {
            StepEnvironment = stepEnvironment,
            // S-follow: the overwrite tag looks at the disk the same way in the host and in the helper.
            ItemExists = GuardDisk.Exists,
        });
    }

    private sealed class Session(ICommandWorker worker, ClassifyContext context) : IStepParseSession
    {
        public ClassifyContext Context => context;
        public Task<PsParse> ParseAsync(string text, CancellationToken ct) => worker.ParseAsync(text, ct);
        public ValueTask DisposeAsync() => worker.DisposeAsync();
    }
}

/// <summary>The command-step wiring of the action service. Without a runner command steps are refused (unavailable).</summary>
public sealed class CommandStepOptions
{
    /// <summary>sg-3. Null: the fail-closed stub (every command Blocked).</summary>
    public IStepGuard? Guard { get; init; }

    public ICommandStepRunner? Runner { get; init; }

    /// <summary>Null: a step that starts a program changed after approval pauses (it can't be checked).</summary>
    public IProgramSignatures? Signatures { get; init; }

    /// <summary>Null: only the file times decide which programs are checked.</summary>
    public IDownloadZones? Zones { get; init; }

    /// <summary>The parser for the whole plan in order. Null: a plan with two or more ticked commands is refused (parser_unavailable).</summary>
    public IStepParser? Parser { get; init; }

    /// <summary>
    /// §21 final R item 2: the environment an administrator step runs with in the helper, as the guard reads it (its folder
    /// as <c>.</c>; <see cref="StepProgramPath.GuardEnvironment"/>). An administrator step is assessed with it, as the
    /// helper assesses it, so <c>$env:TEMP\setup.exe</c> is the step's own folder on both sides. Null: the host's own.
    /// </summary>
    public Func<string, string?>? AdminStepEnvironment { get; init; }

    public ICommandOutputFilter Filter { get; init; } = CommandOutputFilter.Instance;

    /// <summary>The two-way name map (the same one run_command uses). Null: nothing is replaced (an empty map).</summary>
    public Func<PlaceholderMap>? Map { get; init; }

    /// <summary>One step's time limit (driver and installer steps need minutes).</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>The raw output kept from one step before it is filtered.</summary>
    public int MaxOutputBytes { get; init; } = 1 << 20;

    /// <summary>How long a paused plan (an unsigned download) waits for Run it anyway or Stop the plan before it stops.</summary>
    public TimeSpan PauseLimit { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// §21 phase 3 H: the helper's plan session for plans with administrator steps (one UAC prompt per plan). Null, or
    /// administrator actions off: administrator command steps are refused (admin_unavailable).
    /// </summary>
    public IAdminPlans? AdminPlans { get; init; }

    /// <summary>The guard in use: the wired one, else the fail-closed stub.</summary>
    public IStepGuard GuardOrStub => Guard ?? FailClosedStepGuard.Instance;
}

/// <summary>
/// The guard used until sg-3 is wired: every command is Blocked, so nothing can be approved or run. Never the production
/// guard once <c>StepGuard</c> exists (see the SWAP AT MERGE line in the host's wiring).
/// </summary>
public sealed class FailClosedStepGuard : IStepGuard
{
    public static readonly FailClosedStepGuard Instance = new();

    /// <summary>The code every step gets from this stub.</summary>
    public const string Reason = "guard_unavailable";

    public string Version => "sg-3-unavailable";

    public StepAssessment Assess(string command, PsParse parse, ClassifyContext ctx) =>
        new(StepTier.Blocked, Reason, null, [], false, null);
}
