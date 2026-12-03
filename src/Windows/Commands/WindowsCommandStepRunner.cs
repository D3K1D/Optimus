using System.Text;
using OptimizationTool.Engine.Commands;
using OptimizationTool.Transport.Logging;
using OptimizationTool.Windows.Actions.Scripts;

namespace OptimizationTool.Windows.Commands;

/// <summary>
/// Runs an APPROVED command step (contracts/m9-ai-powers.md §21.3, §21.11 items 4–5): the exact approved text, in the full
/// language (never the locked read-only runspace of phase 1), by the verified System32 Windows PowerShell 5.1 with
/// -NoProfile -NonInteractive, as the user, in its own job object (kill on close, no breakaway; no memory, process or UI
/// limits, since the user approved what it runs), in the plan's own scratch folder (<see cref="CreateFolder"/>: new and
/// empty at the run's start, removed at its end; the guard reads a relative path without <c>..</c> as that folder). The
/// text travels as -EncodedCommand (UTF-16LE, base64) so no shell ever re-parses it and the execution policy does not apply
/// to it. stdin is closed (a prompt fails instead of hanging). Both streams are drained into one bounded buffer. A step ends
/// when PowerShell has exited and the job has no process left (what it started without waiting runs to its end), or at the
/// time limit; the time limit and Stop end every process in the job. Tests drive it with fake jobs only; the Live test runs
/// a read (Get-Date).
/// </summary>
public sealed class WindowsCommandStepRunner : ICommandStepRunner
{
    private readonly ICommandJobFactory _jobs;
    private readonly ICommandHost _host;
    private readonly Func<string, IReadOnlyDictionary<string, string>> _environment;

    /// <param name="workRoot">Where the plans' scratch folders are made (default: the user's temp folder, as the workers').</param>
    public WindowsCommandStepRunner(string? workRoot = null) : this(new WindowsCommandJobFactory(), new WindowsCommandHost(workRoot), _ => UserEnvironment())
    {
    }

    /// <summary>
    /// The elevated helper's runner (§21 review C1): every step's environment is built from scratch for its folder
    /// (<see cref="AdministratorEnvironment(string)"/>), never inherited from the helper, whose own environment Windows built
    /// from the user's profile. The helper never makes a folder with it (its folders are its own trusted ones).
    /// </summary>
    public static WindowsCommandStepRunner ForAdministrator() =>
        new(new WindowsCommandJobFactory(), new WindowsCommandHost(), AdministratorEnvironment);

    internal WindowsCommandStepRunner(ICommandJobFactory jobs, ICommandHost host, Func<string, IReadOnlyDictionary<string, string>> environment, TimeSpan? jobPoll = null)
    {
        _jobs = jobs;
        _host = host;
        _environment = environment;
        _jobPoll = jobPoll ?? TimeSpan.FromMilliseconds(250);
    }

    /// <summary>How often the job's active process count is read while PowerShell has exited and something it started still runs.</summary>
    private readonly TimeSpan _jobPoll;

    /// <summary>The plan's scratch folder: a new, empty, app-made folder from the host (never the profile folder); dispose removes it.</summary>
    public IPlanFolder CreateFolder() => new PlanFolder(_host, _host.CreateWorkFolder());

    private sealed class PlanFolder(ICommandHost host, string path) : IPlanFolder
    {
        private int _disposed;
        public string Path => path;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) host.DeleteWorkFolder(path);
        }
    }

    /// <summary>The arguments of one step: the exact text as -EncodedCommand.</summary>
    internal static IReadOnlyList<string> Arguments(string command) =>
        ["-NoProfile", "-NonInteractive", "-InputFormat", "None", "-OutputFormat", "Text", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(command))];

    /// <summary>The user's own environment, as when they type the command themselves (an approved step is theirs).</summary>
    private static IReadOnlyDictionary<string, string> UserEnvironment()
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            if (e.Key is string k && e.Value is string v) env[k] = v;
        return env;
    }

    /// <summary>
    /// An administrator step's environment (§21 review C1, R3): the worker's from-scratch one (system and profile locations
    /// from Windows APIs, PATH = System32, Wbem and the PowerShell folder, TEMP/TMP = the step's folder) with PSModulePath
    /// narrowed to the System32 module folder. Nothing of the user's: no COR_PROFILER*/CORECLR_*/DOTNET_*, no user PATH,
    /// no user or Program Files module folder. -NoProfile is in every step's arguments.
    /// </summary>
    public static IReadOnlyDictionary<string, string> AdministratorEnvironment(string folder) =>
        AdministratorEnvironment(PowerShellInterpreter.Environment(folder), PowerShellInterpreter.SystemDirectory);

    /// <summary>The same from a from-scratch base (<see cref="PowerShellInterpreter.Environment(string)"/>; tests give their own).</summary>
    internal static IReadOnlyDictionary<string, string> AdministratorEnvironment(IReadOnlyDictionary<string, string> scratch, string systemDirectory) =>
        new Dictionary<string, string>(scratch, StringComparer.OrdinalIgnoreCase) { ["PSModulePath"] = WorkerBootstrap.ModuleFolder(systemDirectory) };

    /// <summary>A stand-in folder: an administrator step's environment depends on its folder only through TEMP and TMP.</summary>
    private const string GuardFolder = @"C:\OptimusStepFolder";

    /// <summary>
    /// §21 final R item 2: an administrator step's environment as the guard reads it, in the host and in the helper alike:
    /// exactly <see cref="AdministratorEnvironment(string)"/>, with the step's folder (TEMP, TMP) read as <c>.</c>.
    /// </summary>
    public static Func<string, string?> AdministratorGuardEnvironment() =>
        StepProgramPath.GuardEnvironment(AdministratorEnvironment(GuardFolder), GuardFolder);

    /// <summary>The environment a step in <paramref name="folder"/> runs with: the one handed to its PowerShell (§21 final R).</summary>
    public IReadOnlyDictionary<string, string>? EnvironmentFor(string folder) => _environment(folder);

    public async Task<CommandRunResult> RunAsync(CommandStepRun run, CancellationToken ct)
    {
        // Only ever in the plan's own scratch folder: never the profile folder or the host's working folder.
        if (string.IsNullOrEmpty(run.Folder)) return NotLaunched(run, "no_folder", null);
        if (_host.LocatePowerShell() is not { } powershell) return NotLaunched(run, "unavailable", null);
        ICommandJob job;
        try { job = _jobs.Create(CommandJobLimits.ApprovedStep); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return NotLaunched(run, "launch_failed", ex, "job"); }
        using (job)
        {
            ICommandProcess process;
            try
            {
                process = job.Start(new ProcessLaunch(powershell, Arguments(run.Command), _environment(run.Folder), run.Folder, KeepInput: false));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return NotLaunched(run, "launch_failed", ex, "process"); }
            using (process)
            {
                var output = new Output(run.MaxOutputBytes);
                var encoding = ScriptProcess.OutputEncoding();
                var drains = Task.WhenAll(
                    ScriptProcess.DrainAsync(process.Output, encoding, output.Add),
                    ScriptProcess.DrainAsync(process.Error, encoding, output.AddError));
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(run.Timeout);
                CommandRunState? ended = null;
                var exited = false;
                try
                {
                    // The step ends when PowerShell has exited AND nothing it started is left in the job (Start-Process
                    // setup.exe without -Wait runs to its end), or at the time limit. Stop still ends everything at once.
                    await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
                    exited = true;
                    while (job.ActiveProcesses > 0) await Task.Delay(_jobPoll, limit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    ended = ct.IsCancellationRequested ? CommandRunState.Stopped : CommandRunState.TimedOut;
                    var line = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                        $"checklist: op {run.OperationId} step {run.N} command step {(ended == CommandRunState.Stopped ? "stopped" : "timed out")} powershellExited={(exited ? "yes" : "no")} leftInJob={job.ActiveProcesses} limitMs={(long)run.Timeout.TotalMilliseconds}");
                    if (ended == CommandRunState.Stopped) AppLog.Current.Info(line, ErrorSites.ChecklistCommandStep);
                    else AppLog.Current.Warn(line, ErrorSites.ChecklistCommandStep);
                    job.Kill(); // every process the step started ends
                }
                // The pipes close when the last writer in the job has gone; a child that keeps one open is ended with the job.
                try { await drains.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false); }
                catch (TimeoutException) { job.Kill(); }
                if (ended is { } state) return new CommandRunResult(state, null, output.Text, output.Truncated, null);
                var code = process.ExitCode;
                return new CommandRunResult(code is null ? CommandRunState.Failed : CommandRunState.Done, code, output.Text, output.Truncated, code is null ? "no_exit_code" : null);
            }
        }
    }

    /// <summary>Not launched: the reason (a fixed key), the part that failed and the exception type or Win32 error. Never the command.</summary>
    private static CommandRunResult NotLaunched(CommandStepRun run, string reason, Exception? ex, string part = "none")
    {
        var win32 = ex is System.ComponentModel.Win32Exception w ? $" win32={w.NativeErrorCode}" : "";
        AppLog.Current.Warn($"checklist: op {run.OperationId} step {run.N} command step not launched reason={reason} part={part} ex={ex?.GetType().Name ?? "none"}{win32}",
            ErrorSites.ChecklistCommandStep);
        return new CommandRunResult(CommandRunState.NotStarted, null, "", false, reason);
    }

    /// <summary>
    /// Both streams' lines in arrival order, the first <c>max</c> characters kept and the rest counted. Windows PowerShell
    /// writes its error stream as CLIXML when started with -EncodedCommand and a redirected stderr ("#&lt; CLIXML" first): those
    /// lines are collected and decoded at the end into their error, warning, verbose and information messages (progress
    /// records are dropped), so the text is what a console would show.
    /// </summary>
    internal sealed class Output(int max)
    {
        private const string ClixmlHeader = "#< CLIXML";
        private readonly StringBuilder _text = new();
        private readonly StringBuilder _clixml = new();
        private readonly Lock _lock = new();
        private bool _errorSeen, _errorIsClixml;
        public bool Truncated { get; private set; }

        public void Add(string line)
        {
            lock (_lock) Append(line);
        }

        public void AddError(string line)
        {
            lock (_lock)
            {
                if (!_errorSeen)
                {
                    _errorSeen = true;
                    if (line == ClixmlHeader)
                    {
                        _errorIsClixml = true;
                        return;
                    }
                }
                if (_errorIsClixml)
                {
                    if (_clixml.Length < max * 4) _clixml.Append(line).Append('\n');
                    else Truncated = true;
                    return;
                }
                Append(line);
            }
        }

        private void Append(string line)
        {
            if (_text.Length + line.Length + 1 > max)
            {
                Truncated = true;
                return;
            }
            _text.Append(line).Append('\n');
        }

        public string Text
        {
            get
            {
                lock (_lock)
                {
                    if (_clixml.Length > 0)
                    {
                        foreach (var message in DecodeClixml(_clixml.ToString())) Append(message);
                        _clixml.Clear();
                    }
                    return _text.ToString();
                }
            }
        }

        /// <summary>The messages of a CLIXML error stream (one or more &lt;Objs&gt; documents); unreadable XML comes back as plain lines.</summary>
        internal static IEnumerable<string> DecodeClixml(string xml)
        {
            var messages = new List<string>();
            foreach (var chunk in xml.Split("<Objs", StringSplitOptions.RemoveEmptyEntries))
            {
                var doc = "<Objs" + chunk;
                try
                {
                    var root = System.Xml.Linq.XElement.Parse(doc.Trim());
                    foreach (var s in root.Elements().Where(e => e.Name.LocalName == "S"))
                    {
                        var stream = (string?)s.Attribute("S");
                        if (stream is not ("Error" or "Warning" or "Verbose" or "Debug" or "Information")) continue;
                        var text = System.Text.RegularExpressions.Regex.Replace(s.Value, "_x([0-9A-Fa-f]{4})_", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
                        messages.AddRange(text.Replace("\r", "").Split('\n').Where(l => l.Length > 0));
                    }
                }
                catch (System.Xml.XmlException)
                {
                    messages.AddRange(doc.Split('\n').Where(l => l.Trim().Length > 0));
                }
            }
            return messages;
        }
    }
}

/// <summary>
/// The downloaded-installer rule's real file seam (§21.11 item 12): the file is opened with read sharing only (nobody can
/// write, rename or delete it while held), its times come from the held handle, and the Authenticode check is the offline
/// WinVerifyTrust of the collectors and the uninstaller. Not run by the tests (they use fakes).
/// </summary>
public sealed class WindowsProgramSignatures : IProgramSignatures
{
    public HeldProgramResult Open(string path)
    {
        try
        {
            if (!File.Exists(path)) return new HeldProgramResult(null, HeldProgramResult.Missing);
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 12, FileOptions.None);
            try
            {
                var info = new FileInfo(path);
                var latest = new[] { info.CreationTimeUtc, info.LastWriteTimeUtc }.Max();
                return new HeldProgramResult(new Held(path, stream, new DateTimeOffset(latest, TimeSpan.Zero)), null);
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }
        catch (FileNotFoundException) { return new HeldProgramResult(null, HeldProgramResult.Missing); }
        catch (DirectoryNotFoundException) { return new HeldProgramResult(null, HeldProgramResult.Missing); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new HeldProgramResult(null, HeldProgramResult.Locked);
        }
    }

    public ProgramSignatureResult Verify(IHeldProgram held)
    {
        try
        {
            using var checker = new OptimizationTool.Windows.Security.Common.SignatureChecker();
            var s = checker.Check(held.Path);
            return s.Status switch
            {
                "valid" => new ProgramSignatureResult(ProgramSignatureResult.Signed, s.Signer),
                "invalid" => new ProgramSignatureResult(ProgramSignatureResult.Invalid, s.Signer),
                _ => new ProgramSignatureResult(ProgramSignatureResult.Unsigned, null),
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return new ProgramSignatureResult(ProgramSignatureResult.Invalid, null); }
    }

    private sealed class Held(string path, FileStream stream, DateTimeOffset lastChanged) : IHeldProgram
    {
        public string Path => path;
        public DateTimeOffset LastChanged => lastChanged;
        public void Dispose() => stream.Dispose();
    }
}

/// <summary>
/// The real <see cref="IDownloadZones"/>: reads the file's <c>Zone.Identifier</c> alternate data stream (its first 4 KB,
/// sharing everything, so a held program can still be read) and parses its ZoneId. Never writes; never throws.
/// </summary>
public sealed class WindowsDownloadZones : IDownloadZones
{
    private const int MaxBytes = 4096;

    public int? ZoneOf(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || path.Contains("::", StringComparison.Ordinal) || path.IndexOf(':', 2) >= 0) return null; // a path, not a stream
            using var stream = new FileStream(path + ":Zone.Identifier", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
            var buffer = new byte[MaxBytes];
            var read = 0;
            while (read < buffer.Length && stream.Read(buffer, read, buffer.Length - read) is var n and > 0) read += n;
            return DownloadZone.Parse(Decode(buffer.AsSpan(0, read)));
        }
        catch (Exception ex) when (ex is FileNotFoundException)
        {
            return null; // no stream: the usual case, not worth a line
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // No file, or a stream that is there but can't be read: treated as no zone. Never the path.
            AppLog.Current.Warn($"command: download zone unreadable (treated as none) ex={ex.GetType().Name} hr=0x{ex.HResult:X8}", ErrorSites.CommandZoneUnreadable);
            return null;
        }
    }

    /// <summary>Zone.Identifier is ANSI text in practice; a UTF-16 one (with its byte-order mark) is read as such.</summary>
    private static string Decode(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE ? Encoding.Unicode.GetString(bytes[2..])
        : Encoding.UTF8.GetString(bytes);
}
