namespace OptimizationTool.Windows.Commands;

// §21 phase 1 part B: every process start, job object and pipe the command worker touches goes through these small seams,
// so the tests drive the worker with fakes and never start a real process (the Live tests use the real ones).

/// <summary>
/// One process to start: <see cref="FileName"/> is always a full path the host resolved itself (never looked up on PATH or
/// in the working folder); <see cref="Arguments"/> is the exact argv, quoted by the MSVC rules (as
/// <c>ProcessStartInfo.ArgumentList</c> does) and never re-parsed by a shell; <see cref="Environment"/> is the whole
/// environment (built from scratch). <see cref="KeepInput"/>: stdin stays open for the host to write (the worker);
/// otherwise the child reads end-of-file at once (native tools).
/// </summary>
internal sealed record ProcessLaunch(
    string FileName,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment,
    string WorkingDirectory,
    bool KeepInput);

/// <summary>The fixed limits of a worker's job object (readonly-commands.md §5.4).</summary>
internal sealed record CommandJobLimits(long ProcessMemoryBytes, int ActiveProcesses, bool Restricted = true)
{
    /// <summary>About 512 MB per process; the worker plus one native tool and their console hosts.</summary>
    public static readonly CommandJobLimits Default = new(512L * 1024 * 1024, 6);

    /// <summary>
    /// m9 §21.3: an APPROVED command step (installers, driver tools, their windows): kill on close and no breakaway only; no
    /// memory, process-count or UI limits, because the user approved what it runs.
    /// </summary>
    public static readonly CommandJobLimits ApprovedStep = new(0, 0, Restricted: false);
}

/// <summary>Creates the job object a worker session and its native tools run in.</summary>
internal interface ICommandJobFactory
{
    /// <summary>A new job with kill-on-close, the limits and the UI restrictions; throws when Windows refuses.</summary>
    ICommandJob Create(CommandJobLimits limits);
}

/// <summary>A job object. Disposing it (kill on close) ends every process still in it.</summary>
internal interface ICommandJob : IDisposable
{
    /// <summary>Starts the process suspended, puts it in this job before any of its code runs, then resumes it. Throws on failure.</summary>
    ICommandProcess Start(ProcessLaunch launch);

    /// <summary>Ends every process in the job (time limit, Stop, idle close, dispose).</summary>
    void Kill();

    /// <summary>
    /// How many processes are still in the job (an approved step ends only when this is 0: an installer started without
    /// -Wait is not cut off mid-install). 0 once killed or disposed; a count Windows can't give reads as 0.
    /// </summary>
    int ActiveProcesses { get; }
}

/// <summary>One started process: its pipes, its exit and a kill for itself alone.</summary>
internal interface ICommandProcess : IDisposable
{
    /// <summary>stdin (null when <see cref="ProcessLaunch.KeepInput"/> was false).</summary>
    Stream? Input { get; }
    Stream Output { get; }
    Stream Error { get; }
    Task WaitForExitAsync(CancellationToken ct);
    /// <summary>The exit code once it has exited, else null.</summary>
    int? ExitCode { get; }
    /// <summary>Ends this process only (a native tool past its output cap).</summary>
    void Kill();
}

/// <summary>What the worker needs from Windows besides processes: where things are, and its working folders.</summary>
internal interface ICommandHost
{
    /// <summary>The system directory from GetSystemDirectoryW (never an environment variable).</summary>
    string SystemDirectory { get; }

    /// <summary>The verified Windows PowerShell 5.1 (System32, no reparse point, Microsoft-signed), or null.</summary>
    string? LocatePowerShell();

    /// <summary>
    /// True when <paramref name="path"/> is a native tool's file directly in the real System32, with no reparse point on the
    /// file or on any folder of its path (<see cref="NativeTools.IsDirectSystemFile"/>); no link is followed.
    /// </summary>
    bool IsPlainFile(string path);

    /// <summary>A new, empty, app-made folder for one worker session.</summary>
    string CreateWorkFolder();

    /// <summary>Best effort; never throws.</summary>
    void DeleteWorkFolder(string folder);

    /// <summary>The child's whole environment for <paramref name="workFolder"/> (PATH and PSModulePath System32 only).</summary>
    IReadOnlyDictionary<string, string> Environment(string workFolder);
}
