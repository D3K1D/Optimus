using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32;
using OptimizationTool.Transport.Logging;
using OptimizationTool.Windows.Reliability;
using OptimizationTool.Windows.Security.Common;

namespace OptimizationTool.Windows.Actions.Apps;

// The real seams of program.uninstall (m9 §20.7). Written, never run by the tests: they use fakes for every one of these
// (ProcessTreeRun, the following logic, is tested over a fake IProcessTable).

/// <summary>S-17: Windows Installer's own product record (MsiGetProductInfoW, read-only), in every context the user can see.</summary>
internal sealed class WindowsMsiProducts : IMsiProducts
{
    private const uint Success = 0, MoreData = 234, UnknownProduct = 1605, UnknownProperty = 1608, BadConfiguration = 1610;

    public MsiProduct? Find(string productCode)
    {
        var (name, known) = Read(productCode, "ProductName");
        if (!known) return null;
        return new MsiProduct(name, Read(productCode, "Publisher").Value);
    }

    /// <summary>One property; Known is false only when Windows Installer has no such product.</summary>
    private static (string? Value, bool Known) Read(string productCode, string property)
    {
        var size = 256u;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var buffer = new char[size + 1];
            var cch = size + 1;
            var rc = MsiGetProductInfoW(productCode, property, buffer, ref cch);
            if (rc == Success) return (new string(buffer, 0, (int)Math.Min(cch, size)), true);
            if (rc == MoreData && cch < 4096) { size = cch + 1; continue; }
            if (rc is UnknownProduct or BadConfiguration) return (null, false);
            if (rc == UnknownProperty) return (null, true);
            throw new System.ComponentModel.Win32Exception((int)rc);
        }
        throw new System.ComponentModel.Win32Exception((int)MoreData);
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint MsiGetProductInfoW(string product, string property, [Out] char[] value, ref uint valueChars);
}

/// <summary>The Uninstall registrations through the installed-apps collector's own reader.</summary>
internal sealed class WindowsUninstallEntries : IUninstallEntries
{
    public RawUninstallEntry? Read(string scope, string keyName)
    {
        var (hive, view) = scope switch
        {
            "hklm64" => (RegistryHive.LocalMachine, RegistryView.Registry64),
            "hklm32" => (RegistryHive.LocalMachine, RegistryView.Registry32),
            "hkcu" => (RegistryHive.CurrentUser, RegistryView.Default),
            _ => throw new ArgumentException("Unknown scope.", nameof(scope)),
        };
        if (keyName.Length == 0 || keyName.Contains('\\')) throw new ArgumentException("Bad key name.", nameof(keyName));
        using var root = RegistryKey.OpenBaseKey(hive, view);
        using var sub = root.OpenSubKey(AppsReader.UninstallPath + "\\" + keyName, writable: false);
        return sub is null ? null : AppsReader.Entry(sub, scope, keyName);
    }
}

/// <summary>File checks, the share-read pin and the offline Authenticode check.</summary>
internal sealed class WindowsProgramFiles : IProgramFiles
{
    private const long MaxHashBytes = 512L << 20;

    public string WindowsFolder { get; } = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');

    public string Expand(string text) => Environment.ExpandEnvironmentVariables(text);

    public bool IsFixedLocalDrive(string path)
    {
        try { return Path.GetPathRoot(path) is { Length: 3 } root && new DriveInfo(root).DriveType == DriveType.Fixed; }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return false; }
    }

    public bool HasReparsePoint(string path)
    {
        try
        {
            for (var p = path; p is not null && p.Length > 3; p = Path.GetDirectoryName(p))
                if (File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint)) return true;
            return false;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return true; } // unreadable: refuse
    }

    public bool IsRegularFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var a = File.GetAttributes(path);
            return !a.HasFlag(FileAttributes.Directory) && !a.HasFlag(FileAttributes.Device);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return false; }
    }

    public IPinnedFile? OpenPinned(string path)
    {
        try { return new Pinned(path, new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    public ProgramSignature Signature(string path)
    {
        using var checker = new SignatureChecker();
        var s = checker.Check(path);
        return s.Status switch { "valid" => new("valid", s.Signer), "invalid" => new("invalid", s.Signer), _ => new("none", null) };
    }

    /// <summary>Read, with read sharing only: no writer, renamer or deleter can open it until it is disposed.</summary>
    private sealed class Pinned(string path, FileStream stream) : IPinnedFile
    {
        public string Path => path;

        public string? Sha256()
        {
            try
            {
                if (stream.Length > MaxHashBytes) return null;
                stream.Position = 0;
                return Convert.ToHexStringLower(SHA256.HashData(stream));
            }
            catch (IOException) { return null; }
        }

        public void Dispose() => stream.Dispose();
    }
}

/// <summary>
/// ShellExecuteExW "open" as the user (SEE_MASK_NOCLOSEPROCESS, on its own STA thread as the shell expects); never "runas",
/// never the helper. A manifest that needs administrator rights gets Windows' own prompt; a No there is ERROR_CANCELLED
/// (1223). The program file stays held with read sharing by the caller meanwhile, which does not stop it starting.
/// </summary>
internal sealed class WindowsUninstallLauncher : IUninstallLauncher
{
    private const int ERROR_CANCELLED = 1223;

    public UninstallerStart Start(IPinnedFile program, string arguments)
    {
        UninstallerStart? result = null;
        var thread = new Thread(() => result = StartHere(program.Path, arguments)) { IsBackground = true, Name = "uninstall-start" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(); // returns when the process exists, or when Windows' prompt was answered
        return result ?? new UninstallerStart("failed");
    }

    private static UninstallerStart StartHere(string file, string arguments)
    {
        var info = new ShellNative.SHELLEXECUTEINFOW
        {
            cbSize = Marshal.SizeOf<ShellNative.SHELLEXECUTEINFOW>(),
            fMask = ShellNative.SEE_MASK_NOCLOSEPROCESS | ShellNative.SEE_MASK_NOASYNC | ShellNative.SEE_MASK_FLAG_NO_UI,
            lpVerb = "open",
            lpFile = file,
            lpParameters = arguments.Length == 0 ? null : arguments,
            lpDirectory = Path.GetDirectoryName(file),
            nShow = ShellNative.SW_SHOWNORMAL,
        };
        if (!ShellNative.ShellExecuteExW(ref info))
        {
            var error = Marshal.GetLastWin32Error();
            return error == ERROR_CANCELLED ? new UninstallerStart("cancelled", error) : new UninstallerStart("failed", error);
        }
        if (info.hProcess == IntPtr.Zero) return new UninstallerStart("started", 0, new ProcessTreeRun(WindowsProcessTable.Shared, 0, null));
        // The started process's id and start time identify it; the handle is closed at once (nothing is ever ended).
        try
        {
            var pid = ProcessNative.GetProcessId(info.hProcess);
            long? created = ProcessNative.GetProcessTimes(info.hProcess, out var c, out _, out _, out _) ? c : null;
            return new UninstallerStart("started", 0, new ProcessTreeRun(WindowsProcessTable.Shared, pid, created));
        }
        finally { ProcessNative.CloseHandle(info.hProcess); }
    }
}

/// <summary>One process in a snapshot: its id and its parent's id (Toolhelp).</summary>
internal readonly record struct ProcessLink(uint Pid, uint Parent);

/// <summary>
/// The processes running now, read-only (the seam of <see cref="ProcessTreeRun"/>; tests use a fake). Nothing here can end,
/// change or wait on a process.
/// </summary>
internal interface IProcessTable
{
    /// <summary>Every process now (id and parent id), or null when the snapshot can't be taken.</summary>
    IReadOnlyList<ProcessLink>? Snapshot();
    /// <summary>When the process started (a FILETIME), or null when Windows won't say (an elevated or protected process).</summary>
    long? Created(uint pid);
}

/// <summary>
/// Whether the started uninstaller, or anything it started, still runs (second-delivery answers E2-3). Inno Setup and NSIS
/// copy themselves to the temp folder, start the copy and exit at once; a copy elevated through Windows' prompt is created
/// by the UAC service, so it never joins a job object of ours, but it names its requester as parent. So the tree is followed
/// in process snapshots: every process whose parent is in the tree and that started no earlier than that parent. A process
/// whose start time Windows won't give is followed by its id and parent id instead. Only ever looked at; nothing is ended.
/// "Uninstalled" is never read from here: only the entry disappearing says that.
/// </summary>
internal sealed class ProcessTreeRun : IUninstallerRun
{
    private const int MaxTracked = 64;
    private readonly IProcessTable _table;
    private readonly Dictionary<uint, (uint? Parent, long? Created)> _tree = [];
    private readonly object _gate = new();

    /// <param name="pid">The started process (0: unknown, so Optimus can't tell and keeps waiting).</param>
    /// <param name="created">Its start time, when known.</param>
    public ProcessTreeRun(IProcessTable table, uint pid, long? created)
    {
        _table = table;
        if (pid != 0) _tree[pid] = (null, created);
    }

    public bool StillOpen()
    {
        lock (_gate)
        {
            if (_tree.Count == 0) return true; // no process to follow: Optimus can't tell, so it keeps waiting (until Stop or 30 minutes)
            var now = _table.Snapshot();
            if (now is null) return true;
            Grow(now);
            var running = now.ToDictionary(p => p.Pid, p => p.Parent);
            return _tree.Any(t => running.TryGetValue(t.Key, out var parent) && Same(t.Key, t.Value, parent));
        }
    }

    /// <summary>The process now under that id is the one followed: same start time when known, else same parent.</summary>
    private bool Same(uint pid, (uint? Parent, long? Created) known, uint parentNow)
    {
        if (known.Created is { } c) return _table.Created(pid) is not { } now || now == c;
        return known.Parent is not { } p || p == parentNow;
    }

    /// <summary>Adds the children of every followed process, until nothing new turns up.</summary>
    private void Grow(IReadOnlyList<ProcessLink> now)
    {
        bool added;
        do
        {
            added = false;
            foreach (var (pid, parent) in now)
            {
                if (_tree.Count >= MaxTracked) return;
                if (pid == parent || _tree.ContainsKey(pid) || !_tree.TryGetValue(parent, out var p)) continue;
                var created = _table.Created(pid);
                if (created is { } c && p.Created is { } pc && c < pc) continue; // started before its "parent": a reused id, not a child
                _tree[pid] = (parent, created);
                added = true;
            }
        } while (added);
    }

    public void Dispose()
    {
        lock (_gate) _tree.Clear(); // holds no handles; the processes keep running
    }
}

/// <summary>The real process table: a Toolhelp snapshot, and a start time through a query-only handle closed at once.</summary>
internal sealed class WindowsProcessTable : IProcessTable
{
    public static readonly WindowsProcessTable Shared = new();
    private static long _lastSnapshotWarn;

    public IReadOnlyList<ProcessLink>? Snapshot()
    {
        var snapshot = ProcessNative.CreateToolhelp32Snapshot(ProcessNative.TH32CS_SNAPPROCESS, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
        {
            // Optimus can't tell whether the uninstaller still runs: it keeps waiting (until Stop or 30 minutes). At most once a
            // minute: the wait polls every few seconds.
            var now = Environment.TickCount64;
            var last = Interlocked.Read(ref _lastSnapshotWarn);
            if (last == 0 || now - last >= 60_000)
            {
                Interlocked.Exchange(ref _lastSnapshotWarn, now);
                AppLog.Current.Warn($"uninstall: no process snapshot win32={Marshal.GetLastWin32Error()}", ErrorSites.UninstallProcessSnapshot);
            }
            return null;
        }
        try
        {
            var all = new List<ProcessLink>();
            var entry = new ProcessNative.PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<ProcessNative.PROCESSENTRY32W>() };
            for (var ok = ProcessNative.Process32FirstW(snapshot, ref entry); ok; ok = ProcessNative.Process32NextW(snapshot, ref entry))
                all.Add(new ProcessLink(entry.th32ProcessID, entry.th32ParentProcessID));
            return all;
        }
        finally { ProcessNative.CloseHandle(snapshot); }
    }

    public long? Created(uint pid)
    {
        var h = ProcessNative.OpenProcess(ProcessNative.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero)
        {
            // e.g. elevated: followed by id and parent instead. Debug: a snapshot may hold many such processes.
            if (AppLog.Current.DevEnabled) AppLog.Current.Debug($"uninstall: process start time refused win32={Marshal.GetLastWin32Error()}");
            return null;
        }
        try { return ProcessNative.GetProcessTimes(h, out var c, out _, out _, out _) ? c : null; }
        finally { ProcessNative.CloseHandle(h); }
    }
}

internal static class ProcessNative
{
    public const uint TH32CS_SNAPPROCESS = 0x2, PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] public static extern uint GetProcessId(IntPtr process);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);
}

internal static class ShellNative
{
    public const uint SEE_MASK_NOCLOSEPROCESS = 0x40, SEE_MASK_NOASYNC = 0x100, SEE_MASK_FLAG_NO_UI = 0x400;
    public const int SW_SHOWNORMAL = 1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SHELLEXECUTEINFOW
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        public string? lpVerb, lpFile, lpParameters, lpDirectory;
        public int nShow;
        public IntPtr hInstApp, lpIDList;
        public string? lpClass;
        public IntPtr hkeyClass;
        public uint dwHotKey;
        public IntPtr hIconOrMonitor, hProcess;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ShellExecuteExW(ref SHELLEXECUTEINFOW info);
}
