using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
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
/// The downloaded-installer rule's real file seam (§21.11 item 12), with S-3's protection against a swapped link.
/// <para><b>Open.</b> Every folder on the program's path, from the drive down, is opened without following reparse points
/// and held without delete sharing, so none of them can be renamed, removed or replaced by a junction while the step runs
/// (F-3: opened to list, or to traverse, so the share mode counts; see <see cref="ProgramFiles.OpenNoFollow"/>).
/// A folder that is a junction, a symbolic link or a mount point is refused (<see cref="HeldProgramResult.Locked"/>), and
/// so is a program file that is any reparse point: what the user approved could otherwise lead somewhere else once the
/// check is done. The file itself is opened the same way with read sharing only (nobody can write, rename or delete it),
/// and its times come from that handle.</para>
/// <para><b>Verify.</b> The path Windows resolves for the held handle must be the path asked for; then the offline
/// Authenticode check reads the file through that handle (WinVerifyTrust's hFile, the catalog hash from the handle).</para>
/// <para>Why this and not a copy into the helper's run folder: the step's command names the program by its path, and the
/// approval binds that exact text, so running a copy would mean rewriting an approved command. Holding the path keeps
/// what runs and what was checked the same file without changing the command.</para>
/// <para>A path with no file there is <see cref="HeldProgramResult.Missing"/> before any of this (F-1), so a PATH folder
/// that is a share, sits under a junction or can't be opened doesn't refuse a bare name it doesn't hold.</para>
/// <para>Folders that hold cloud files (OneDrive placeholders) are reparse points that don't redirect names, so they are
/// held like plain folders; only name-redirecting ones (junctions, symbolic links, mount points) are refused.</para>
/// </summary>
public sealed class WindowsProgramSignatures : IProgramSignatures
{
    public HeldProgramResult Open(string path)
    {
        var handles = new List<SafeFileHandle>();
        try
        {
            string full;
            try { full = System.IO.Path.GetFullPath(path); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return new HeldProgramResult(null, HeldProgramResult.Locked); }
            // F-1: no file there is Missing, whatever the path is. A bare name is looked up in every PATH folder and the
            // first answer that is not Missing wins, so a network folder, a folder under a junction or one that can't be
            // opened must not refuse a name it doesn't hold (or a cmdlet). File.Exists follows links: a program that IS
            // reached through a junction exists, and the walk below still refuses it.
            if (!File.Exists(full)) return new HeldProgramResult(null, HeldProgramResult.Missing);
            // A drive path only: no \\server\share, no \\?\ device path (nothing here could hold a network path's folders).
            if (full.Length < 3 || !char.IsAsciiLetter(full[0]) || full[1] != ':' || full[2] != '\\') return Refuse(handles, HeldProgramResult.Locked);
            var root = System.IO.Path.GetPathRoot(full)!;
            var folders = new List<string>();
            for (var d = System.IO.Path.GetDirectoryName(full); d is not null && d.Length > root.Length; d = System.IO.Path.GetDirectoryName(d)) folders.Add(d);
            folders.Reverse();
            foreach (var folder in folders)
            {
                var h = ProgramFiles.OpenNoFollow(folder, directory: true, out var error);
                if (h is null) return Refuse(handles, error is ProgramFiles.ErrorFileNotFound or ProgramFiles.ErrorPathNotFound ? HeldProgramResult.Missing : HeldProgramResult.Locked);
                handles.Add(h);
                var (attributes, tag) = ProgramFiles.AttributeTag(h);
                if ((attributes & ProgramFiles.AttributeDirectory) == 0) return Refuse(handles, HeldProgramResult.Missing);
                if ((attributes & ProgramFiles.AttributeReparsePoint) != 0 && ProgramFiles.NameSurrogate(tag)) return Refuse(handles, HeldProgramResult.Locked);
            }
            var file = ProgramFiles.OpenNoFollow(full, directory: false, out var fileError);
            // A folder of that name can't be opened as a file (access denied): no program is there.
            if (file is null)
                return Refuse(handles, fileError is ProgramFiles.ErrorFileNotFound or ProgramFiles.ErrorPathNotFound || Directory.Exists(full) ? HeldProgramResult.Missing : HeldProgramResult.Locked);
            handles.Add(file);
            var (fileAttributes, _) = ProgramFiles.AttributeTag(file);
            if ((fileAttributes & ProgramFiles.AttributeDirectory) != 0) return Refuse(handles, HeldProgramResult.Missing);
            if ((fileAttributes & ProgramFiles.AttributeReparsePoint) != 0) return Refuse(handles, HeldProgramResult.Locked);
            var latest = new[] { File.GetCreationTimeUtc(file), File.GetLastWriteTimeUtc(file) }.Max();
            return new HeldProgramResult(new Held(full, file, handles, new DateTimeOffset(latest, TimeSpan.Zero)), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            return Refuse(handles, HeldProgramResult.Locked);
        }
    }

    private static HeldProgramResult Refuse(List<SafeFileHandle> handles, string problem)
    {
        foreach (var h in handles) h.Dispose();
        handles.Clear();
        return new HeldProgramResult(null, problem);
    }

    public ProgramSignatureResult Verify(IHeldProgram held)
    {
        try
        {
            if (held is not Held h) return new ProgramSignatureResult(ProgramSignatureResult.Invalid, null);
            // The file Windows resolves for the held handle must be the one asked for (no link, no other volume path).
            if (ProgramFiles.FinalPath(h.File) is not { } final || !string.Equals(final, h.Path, StringComparison.OrdinalIgnoreCase))
                return new ProgramSignatureResult(ProgramSignatureResult.Invalid, null);
            using var checker = new OptimizationTool.Windows.Security.Common.SignatureChecker();
            var s = checker.CheckHandle(h.Path, h.File);
            return s.Status switch
            {
                "valid" => new ProgramSignatureResult(ProgramSignatureResult.Signed, s.Signer),
                "invalid" => new ProgramSignatureResult(ProgramSignatureResult.Invalid, s.Signer),
                _ => new ProgramSignatureResult(ProgramSignatureResult.Unsigned, null),
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return new ProgramSignatureResult(ProgramSignatureResult.Invalid, null); }
    }

    private sealed class Held(string path, SafeFileHandle file, List<SafeFileHandle> handles, DateTimeOffset lastChanged) : IHeldProgram
    {
        public string Path => path;
        public SafeFileHandle File => file;
        public DateTimeOffset LastChanged => lastChanged;
        public void Dispose()
        {
            foreach (var h in Enumerable.Reverse(handles)) h.Dispose();
        }
    }
}

/// <summary>S-3's file calls: opens that never follow a reparse point, attributes and the final path read through a handle.</summary>
internal static class ProgramFiles
{
    public const int ErrorFileNotFound = 2, ErrorPathNotFound = 3;
    public const uint AttributeDirectory = 0x10, AttributeReparsePoint = 0x400;
    private const uint GenericRead = 0x80000000, FileReadAttributes = 0x80, Synchronize = 0x00100000;
    private const uint FileListDirectory = 0x1, FileTraverse = 0x20;
    private const uint ShareRead = 1, ShareWrite = 2, OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
    private const int ErrorAccessDenied = 5;

    /// <summary>
    /// Opens without following a reparse point. A folder: shared for read and write but not delete, so nobody can open it
    /// for delete (rename, remove, swap) while it is held. F-3: Windows records a handle's share mode only when it asks for
    /// data access (read, write, execute or delete); an attributes-only handle denies nothing. So a folder is opened to list
    /// its contents, or, where the user may only pass through it, to traverse it; a folder that allows neither (Windows
    /// keeps the user out of it, so the user can't rename it either) is opened for its attributes only, as before. A file:
    /// read, shared for read only. Null with the Win32 error when it can't be opened.
    /// </summary>
    public static SafeFileHandle? OpenNoFollow(string path, bool directory, out int error)
    {
        if (!directory) return Open(path, GenericRead | FileReadAttributes | Synchronize, ShareRead, OpenReparsePoint, out error);
        SafeFileHandle? h = null;
        error = ErrorAccessDenied;
        foreach (var access in FolderAccess)
        {
            h = Open(path, access | FileReadAttributes | Synchronize, ShareRead | ShareWrite, BackupSemantics | OpenReparsePoint, out error);
            if (h is not null || error != ErrorAccessDenied) break;
        }
        return h;
    }

    /// <summary>F-3: the folder access tried in turn; the last (none) only reads attributes and so blocks nothing.</summary>
    internal static readonly uint[] FolderAccess = [FileListDirectory, FileTraverse, 0];

    private static SafeFileHandle? Open(string path, uint access, uint share, uint flags, out int error)
    {
        var h = CreateFileW(path, access, share, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        error = h.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        if (!h.IsInvalid) return h;
        h.Dispose();
        return null;
    }

    /// <summary>The attributes and reparse tag read through the handle (FileAttributeTagInfo).</summary>
    public static (uint Attributes, uint Tag) AttributeTag(SafeFileHandle h)
    {
        if (!GetFileInformationByHandleEx(h, 9 /* FileAttributeTagInfo */, out var info, (uint)Marshal.SizeOf<FILE_ATTRIBUTE_TAG_INFO>()))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return (info.FileAttributes, info.ReparseTag);
    }

    /// <summary>A reparse tag that redirects names: a junction or mount point, a symbolic link, or any other name surrogate.</summary>
    public static bool NameSurrogate(uint tag) => (tag & 0x20000000) != 0 || tag is 0xA0000003 or 0xA000000C;

    /// <summary>The path Windows resolves for the handle, as a drive path; null when it can't be read or is not on a drive.</summary>
    public static string? FinalPath(SafeFileHandle h)
    {
        var buffer = new char[1024];
        var n = GetFinalPathNameByHandleW(h, buffer, (uint)buffer.Length, 0 /* FILE_NAME_NORMALIZED | VOLUME_NAME_DOS */);
        if (n == 0 || n >= buffer.Length) return null;
        var s = new string(buffer, 0, (int)n);
        if (s.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return null;
        return s.StartsWith(@"\\?\", StringComparison.Ordinal) ? s[4..] : s;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_ATTRIBUTE_TAG_INFO
    {
        public uint FileAttributes;
        public uint ReparseTag;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out FILE_ATTRIBUTE_TAG_INFO info, uint size);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] path, uint length, uint flags);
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
