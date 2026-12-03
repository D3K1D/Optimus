using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using OptimizationTool.Transport.Logging;
using OptimizationTool.Windows.Actions.Protection;
using OptimizationTool.Windows.Storage;

namespace OptimizationTool.Windows.Actions.Files;

/// <summary>
/// The real read-only facts for files.recycle (m9 §20.12): final paths, file identity without following links, folder walks,
/// the cloud sync-root call, the volume and the bin's settings. Written, never run by the tests (they use a fake).
/// </summary>
internal sealed class WindowsRecycleFileSystem : IRecycleFileSystem
{
    private const uint ReadAttributes = 0x80, ShareAll = 0x7, OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
    private const uint FileNameNormalized = 0x0;

    public string? FinalPath(string path)
    {
        using var h = RecycleInterop.CreateFileW(path, ReadAttributes, ShareAll, 0, OpenExisting, BackupSemantics, 0);
        if (h.IsInvalid) return null;
        var buffer = new StringBuilder(1024);
        var n = RecycleInterop.GetFinalPathNameByHandleW(h, buffer, (uint)buffer.Capacity, FileNameNormalized);
        if (n == 0 || n >= buffer.Capacity) return null;
        var s = buffer.ToString();
        if (s.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + s[8..];
        return s.StartsWith(@"\\?\", StringComparison.Ordinal) ? s[4..] : s;
    }

    public ItemFacts? Facts(string path)
    {
        using var h = RecycleInterop.CreateFileW(path, ReadAttributes, ShareAll, 0, OpenExisting, BackupSemantics | OpenReparsePoint, 0);
        if (h.IsInvalid || !RecycleInterop.GetFileInformationByHandle(h, out var info)) return null;
        var id = RecycleInterop.GetFileInformationByHandleEx(h, 18 /* FileIdInfo */, out var idInfo, (uint)Marshal.SizeOf<RecycleInterop.FILE_ID_INFO>())
            ? $"{idInfo.VolumeSerialNumber:x16}:{Convert.ToHexStringLower(idInfo.FileId)}"
            : $"{info.VolumeSerialNumber:x8}:{((ulong)info.FileIndexHigh << 32) | info.FileIndexLow:x16}";
        var attributes = (FileAttributes)info.FileAttributes;
        var size = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
        var write = DateTime.FromFileTimeUtc(((long)info.LastWriteTimeHigh << 32) | info.LastWriteTimeLow);
        return new ItemFacts(attributes.HasFlag(FileAttributes.Directory), attributes, id, attributes.HasFlag(FileAttributes.Directory) ? 0 : size, write, (int)info.NumberOfLinks);
    }

    public FolderScan? Scan(string folder, int cap)
    {
        const FileAttributes Cloud = (FileAttributes)0x400000 | (FileAttributes)0x40000 | FileAttributes.Offline | (FileAttributes)0x80000 | (FileAttributes)0x100000;
        long bytes = 0;
        int files = 0, seen = 0;
        bool link = false, cloud = false;
        var options = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = 0, ReturnSpecialDirectories = false };
        var pending = new Stack<string>();
        pending.Push(folder);
        try
        {
            while (pending.Count > 0)
            {
                var dir = new DirectoryInfo(pending.Pop());
                foreach (var entry in dir.EnumerateFileSystemInfos("*", options))
                {
                    if (++seen > cap) return new FolderScan(bytes, files, link, cloud, Capped: true);
                    var a = entry.Attributes;
                    cloud |= (a & Cloud) != 0;
                    if (a.HasFlag(FileAttributes.ReparsePoint)) { link = true; continue; } // never followed
                    if (a.HasFlag(FileAttributes.Directory)) pending.Push(entry.FullName);
                    else
                    {
                        files++;
                        bytes += ((FileInfo)entry).Length;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            AppLog.Current.Warn($"files: folder scan unreadable reason={ex.GetType().Name} hr=0x{ex.HResult:X8} seen={seen}", ErrorSites.FilesScanUnreadable);
            return null;
        }
        return new FolderScan(bytes, files, link, cloud, Capped: false);
    }

    public bool UnderSyncRoot(string path)
    {
        var buffer = new byte[4096];
        try { return RecycleInterop.CfGetSyncRootInfoByPath(path, 0 /* CF_SYNC_ROOT_INFO_BASIC */, buffer, (uint)buffer.Length, out _) >= 0; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            AppLog.Current.Warn($"files: cloud check unavailable reason={ex.GetType().Name}", ErrorSites.FilesCloudCheck);
            return false;
        }
    }

    public VolumeFacts? Volume(string path)
    {
        var root = new StringBuilder(300);
        if (!RecycleInterop.GetVolumePathNameW(path, root, (uint)root.Capacity)) return null;
        var r = root.ToString();
        var type = RecycleInterop.GetDriveTypeW(r) switch { 2 => "removable", 3 => "fixed", 4 => "remote", 5 => "cdrom", 6 => "ramdisk", _ => "unknown" };
        var substituted = false;
        if (r.Length >= 2 && r[1] == ':')
        {
            var target = new StringBuilder(1024);
            substituted = RecycleInterop.QueryDosDeviceW(r[..2], target, (uint)target.Capacity) > 0 && target.ToString().StartsWith(@"\??\", StringComparison.Ordinal);
        }
        var fsName = new StringBuilder(64);
        string? fileSystem = RecycleInterop.GetVolumeInformationW(r, null, 0, out _, out _, out _, fsName, (uint)fsName.Capacity) ? fsName.ToString() : null;
        var volumeName = new StringBuilder(64);
        string? guid = null;
        if (RecycleInterop.GetVolumeNameForVolumeMountPointW(r, volumeName, (uint)volumeName.Capacity))
        {
            var v = volumeName.ToString();
            var open = v.IndexOf('{');
            var close = v.IndexOf('}');
            if (open >= 0 && close > open) guid = v[open..(close + 1)];
        }
        long total = RecycleInterop.GetDiskFreeSpaceExW(r, out _, out var totalBytes, out _) ? (long)totalBytes : 0;
        return new VolumeFacts(r, type, substituted, fileSystem, guid, total);
    }

    public BinFacts? Bin(VolumeFacts volume)
    {
        if (volume.VolumeGuid is null) return null;
        bool nuke = false;
        long? capacity = null;
        using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\" + volume.VolumeGuid))
        {
            if (key?.GetValue("NukeOnDelete") is int n) nuke = n != 0;
            if (key?.GetValue("MaxCapacity") is int mb) capacity = (uint)mb;
        }
        // The shell reads Explorer policies from both hives (machine first).
        var policy = PolicyOff(Registry.LocalMachine) || PolicyOff(Registry.CurrentUser);
        var percent = PolicyPercent(Registry.LocalMachine) ?? PolicyPercent(Registry.CurrentUser);
        var info = new RecycleInterop.SHQUERYRBINFO { Size = Marshal.SizeOf<RecycleInterop.SHQUERYRBINFO>() };
        long? used = RecycleInterop.SHQueryRecycleBinW(volume.Root, ref info) < 0 ? null : info.TotalBytes;
        return new BinFacts(nuke, capacity, policy, used, percent);
    }

    private const string PolicyKey = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";

    private static bool PolicyOff(RegistryKey hive)
    {
        using var key = hive.OpenSubKey(PolicyKey);
        return key?.GetValue("NoRecycleFiles") is int v && v != 0;
    }

    /// <summary>RecycleBinSize ("Maximum allowed Recycle Bin size", a percent of the drive), or null when not set.</summary>
    private static int? PolicyPercent(RegistryKey hive)
    {
        using var key = hive.OpenSubKey(PolicyKey);
        return key?.GetValue("RecycleBinSize") is int v and >= 0 and <= 100 ? v : null;
    }

    public KnownPlaces Places()
    {
        string? Known(Guid id)
        {
            if (RecycleInterop.SHGetKnownFolderPath(ref id, 0, 0, out var p) < 0 || p == 0) return null;
            try { return Marshal.PtrToStringUni(p); }
            finally { Marshal.FreeCoTaskMem(p); }
        }
        string? Norm(string? path) => string.IsNullOrEmpty(path) ? null : FinalPath(path) ?? Path.GetFullPath(path);
        var allowed = new List<KeyValuePair<string, string>>();
        void Allow(string key, string? path) { if (Norm(path) is { } p) allowed.Add(new(key, p)); }
        Allow("downloads", Known(new Guid("374DE290-123F-4565-9164-39C4925E467B")));
        Allow("desktop", Known(new Guid("B4BFCC3A-DB2C-424C-B029-7FE99A87C641")));
        Allow("documents", Known(new Guid("FDD39AD0-238F-46AF-ADB4-6C85480369C7")));
        Allow("pictures", Known(new Guid("33E28130-4E1E-4676-835A-98395C3BC3BB")));
        Allow("videos", Known(new Guid("18989B1D-99B5-455B-841C-AB7C74E4DDFC")));
        Allow("music", Known(new Guid("4BD8D571-6D19-48D3-BE97-422220080E43")));
        Allow("temp", UserTemp.Folder());
        // m9 §20.7: the six known folders as Windows names them in the user's language (the place line of an item).
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        void Name(string key, Guid id) { if (DisplayName(id) is { } n) names[key] = n; }
        Name("downloads", new Guid("374DE290-123F-4565-9164-39C4925E467B"));
        Name("desktop", new Guid("B4BFCC3A-DB2C-424C-B029-7FE99A87C641"));
        Name("documents", new Guid("FDD39AD0-238F-46AF-ADB4-6C85480369C7"));
        Name("pictures", new Guid("33E28130-4E1E-4676-835A-98395C3BC3BB"));
        Name("videos", new Guid("18989B1D-99B5-455B-841C-AB7C74E4DDFC"));
        Name("music", new Guid("4BD8D571-6D19-48D3-BE97-422220080E43"));
        var refused = new List<KeyValuePair<string, string>>();
        void Refuse(string key, string? path) { if (Norm(path) is { } p) refused.Add(new(key, p)); }
        Refuse("windows", Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        Refuse("programfiles", Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        Refuse("programfilesx86", Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        Refuse("programdata", Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
        Refuse("appdata", Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        Refuse(ProtectedTargets.LocalAppDataKey, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        Refuse(ProtectedTargets.ProfileKey, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        return new KnownPlaces(allowed, refused, names);
    }

    /// <summary>
    /// A known folder's name as File Explorer shows it (SIGDN_NORMALDISPLAY, in the user's display language), without control
    /// characters, at most 64 characters; null when Windows gives none (the caller then uses the English name). Read-only.
    /// </summary>
    internal static string? DisplayName(Guid id)
    {
        try
        {
            var iid = typeof(RecycleInterop.IShellItem).GUID;
            var hr = RecycleInterop.SHGetKnownFolderItem(ref id, 0, 0, ref iid, out var item);
            if (hr < 0 || item is null) return NoDisplayName(id, "item", hr);
            hr = item.GetDisplayName(0 /* SIGDN_NORMALDISPLAY */, out var p);
            if (hr < 0 || p == 0) return NoDisplayName(id, "name", hr);
            string? name;
            try { name = Marshal.PtrToStringUni(p); }
            finally { Marshal.FreeCoTaskMem(p); }
            var clean = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
            return clean.Length is 0 or > 64 ? NoDisplayName(id, "shape", 0) : clean;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            return NoDisplayName(id, ex.GetType().Name, ex.HResult);
        }
    }

    /// <summary>The English name is used: which known folder (its GUID, a Windows constant), what failed and the HRESULT. Never the name.</summary>
    private static string? NoDisplayName(Guid id, string why, int hr)
    {
        AppLog.Current.Info($"files: known folder display name unread (English name used) folder={id:D} reason={why} hr=0x{hr:X8}");
        return null;
    }
}

/// <summary>
/// The real writers of files.recycle: one IFileOperation per item on its own STA thread, with the flags of decision (a) and
/// <see cref="RecycleSink"/> as its progress sink; put back with MoveFileExW without MOVEFILE_REPLACE_EXISTING (never replaces;
/// same volume, so never a copy), then the $I record removed. The bin's records: the $I file and the shell's Recycle Bin
/// folder (System.Recycle.DeletedFrom, System.Recycle.DateDeleted). Written, never run by the tests.
/// </summary>
internal sealed class WindowsRecycleShell : IRecycleShell
{
    internal const uint FOFX_RECYCLEONDELETE = 0x00080000, FOFX_ADDUNDORECORD = 0x20000000, FOF_NOCONFIRMATION = 0x10, FOF_SILENT = 0x4,
        FOF_NOERRORUI = 0x400, FOFX_EARLYFAILURE = 0x00100000, FOF_ALLOWUNDO = 0x40;
    /// <summary>"Send a warning if a file or folder is being destroyed during a delete operation rather than recycled"; it partly
    /// overrides FOF_NOCONFIRMATION, so if the pre-checks ever miss, the worst case is Windows' own warning, not a silent delete.</summary>
    internal const uint FOF_WANTNUKEWARNING = 0x4000;
    internal const uint RecycleFlags = FOFX_RECYCLEONDELETE | FOFX_ADDUNDORECORD | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI | FOFX_EARLYFAILURE
        | FOF_WANTNUKEWARNING | FOF_ALLOWUNDO;

    public RecycleAttempt Recycle(string path, Func<string?, bool> atDelete)
    {
        RecycleAttempt result = new(RecycleKind.Failed, null, unchecked((int)0x80004005));
        var thread = new Thread(() => result = RecycleOnSta(path, atDelete)) { IsBackground = true, Name = "files.recycle" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }

    private static RecycleAttempt RecycleOnSta(string path, Func<string?, bool> atDelete)
    {
        // §21 review D2: the sink asks the handler's identity check in PreDeleteItem, at the moment Windows removes the item.
        var sink = new RecycleSink(atDelete);
        RecycleInterop.IFileOperation? op = null;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("3ad05575-8857-4850-9277-11b85bdb8e09"), throwOnError: true)!;
            op = (RecycleInterop.IFileOperation)Activator.CreateInstance(type)!;
            var iid = typeof(RecycleInterop.IShellItem).GUID;
            var hr = RecycleInterop.SHCreateItemFromParsingName(path, 0, ref iid, out var item);
            if (hr < 0) return new RecycleAttempt(RecycleSink.Classify(hr), null, hr);
            hr = op.SetOperationFlags(RecycleFlags);
            if (hr < 0) return new RecycleAttempt(RecycleKind.Failed, null, hr);
            var bridge = new SinkBridge(sink);
            hr = op.Advise(bridge, out var cookie);
            if (hr < 0) return new RecycleAttempt(RecycleKind.Failed, null, hr);
            hr = op.DeleteItem(item, null);
            if (hr < 0) return new RecycleAttempt(RecycleSink.Classify(hr), null, hr);
            var performed = op.PerformOperations();
            op.Unadvise(cookie);
            return sink.Result(performed);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            AppLog.Current.Warn($"files: recycle COM failure reason={ex.GetType().Name} hr=0x{ex.HResult:X8}", ErrorSites.FilesRecycleCom);
            return sink.Result(ex.HResult < 0 ? ex.HResult : unchecked((int)0x80004005));
        }
        finally
        {
            if (op is not null) Marshal.FinalReleaseComObject(op);
        }
    }

    /// <summary>The COM-visible sink that hands PreDeleteItem / PostDeleteItem to <see cref="RecycleSink"/>; everything else is S_OK.</summary>
    [ComVisible(true)]
    private sealed class SinkBridge(RecycleSink sink) : RecycleInterop.IFileOperationProgressSink
    {
        public int StartOperations() => 0;
        public int FinishOperations(int hrResult) => 0;
        public int PreRenameItem(uint dwFlags, RecycleInterop.IShellItem psiItem, string? pszNewName) => 0;
        public int PostRenameItem(uint dwFlags, RecycleInterop.IShellItem psiItem, string? pszNewName, int hrRename, RecycleInterop.IShellItem? psiNewlyCreated) => 0;
        public int PreMoveItem(uint dwFlags, RecycleInterop.IShellItem psiItem, RecycleInterop.IShellItem psiDestinationFolder, string? pszNewName) => 0;
        public int PostMoveItem(uint dwFlags, RecycleInterop.IShellItem psiItem, RecycleInterop.IShellItem psiDestinationFolder, string? pszNewName, int hrMove, RecycleInterop.IShellItem? psiNewlyCreated) => 0;
        public int PreCopyItem(uint dwFlags, RecycleInterop.IShellItem psiItem, RecycleInterop.IShellItem psiDestinationFolder, string? pszNewName) => 0;
        public int PostCopyItem(uint dwFlags, RecycleInterop.IShellItem psiItem, RecycleInterop.IShellItem psiDestinationFolder, string? pszNewName, int hrCopy, RecycleInterop.IShellItem? psiNewlyCreated) => 0;
        public int PreDeleteItem(uint dwFlags, RecycleInterop.IShellItem psiItem) => sink.PreDelete(dwFlags, RecycleInterop.FileSystemPath(psiItem));
        public int PostDeleteItem(uint dwFlags, RecycleInterop.IShellItem psiItem, int hrDelete, RecycleInterop.IShellItem? psiNewlyCreated)
        {
            sink.PostDelete(hrDelete, psiNewlyCreated is null ? null : RecycleInterop.FileSystemPath(psiNewlyCreated));
            return 0;
        }
        public int PreNewItem(uint dwFlags, RecycleInterop.IShellItem psiDestinationFolder, string? pszNewName) => 0;
        public int PostNewItem(uint dwFlags, RecycleInterop.IShellItem psiDestinationFolder, string? pszNewName, string? pszTemplateName, uint dwFileAttributes, int hrNew, RecycleInterop.IShellItem? psiNewItem) => 0;
        public int UpdateProgress(uint iWorkTotal, uint iWorkSoFar) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }

    public BinInfoRecord? ReadInfo(string binPath)
    {
        var name = Path.GetFileName(binPath);
        var dir = Path.GetDirectoryName(binPath);
        if (dir is null || !name.StartsWith("$R", StringComparison.OrdinalIgnoreCase)) return null;
        var info = Path.Combine(dir, "$I" + name[2..]);
        try
        {
            var bytes = File.ReadAllBytes(info);
            return ParseInfo(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Current.Warn($"files: bin record unreadable reason={ex.GetType().Name} hr=0x{ex.HResult:X8}", ErrorSites.FilesBinRecord);
            return null;
        }
    }

    /// <summary>
    /// A version-2 $I record (Windows 10/11; not documented by Microsoft, a cross-check only): int64 version 2, int64 size,
    /// FILETIME deleted, int32 path length in characters (with the terminating null), UTF-16 path. Anything else: null.
    /// </summary>
    internal static BinInfoRecord? ParseInfo(byte[] b)
    {
        if (b.Length < 28 || BitConverter.ToInt64(b, 0) != 2) return null;
        var size = BitConverter.ToInt64(b, 8);
        var deleted = BitConverter.ToInt64(b, 16);
        var chars = BitConverter.ToInt32(b, 24);
        if (chars <= 0 || chars > 32_768 || 28 + chars * 2 > b.Length) return null;
        var path = Encoding.Unicode.GetString(b, 28, chars * 2).TrimEnd('\0');
        if (path.Length == 0 || size < 0) return null;
        DateTimeOffset when;
        try { when = new DateTimeOffset(DateTime.FromFileTimeUtc(deleted)); } // a FILETIME is UTC
        catch (ArgumentOutOfRangeException) { return null; }
        return new BinInfoRecord(path, size, when);
    }

    public ShellBinEntry? ShellEntry(string binPath)
    {
        ShellBinEntry? found = null;
        var thread = new Thread(() => found = FindOnSta(binPath)) { IsBackground = true, Name = "files.recycle bin" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return found;
    }

    private static ShellBinEntry? FindOnSta(string binPath)
    {
        try
        {
            if (RecycleInterop.PSGetPropertyKeyFromName("System.Recycle.DeletedFrom", out var fromKey) < 0
                || RecycleInterop.PSGetPropertyKeyFromName("System.Recycle.DateDeleted", out var dateKey) < 0) return null;
            var folder = new Guid("B7534046-3ECB-4C18-BE4E-64CD4CB7D6AC"); // FOLDERID_RecycleBinFolder
            var iid = typeof(RecycleInterop.IShellItem).GUID;
            if (RecycleInterop.SHGetKnownFolderItem(ref folder, 0, 0, ref iid, out var bin) < 0) return null;
            var bhid = new Guid("94f60519-2850-4924-aa5a-d15e84868039"); // BHID_EnumItems
            var enumIid = typeof(RecycleInterop.IEnumShellItems).GUID;
            if (bin.BindToHandler(0, ref bhid, ref enumIid, out var enumObject) < 0 || enumObject is not RecycleInterop.IEnumShellItems items) return null;
            while (items.Next(1, out var item, out var fetched) == 0 && fetched == 1)
            {
                if (!string.Equals(RecycleInterop.FileSystemPath(item), binPath, StringComparison.OrdinalIgnoreCase)) continue;
                if (item is not RecycleInterop.IShellItem2 item2) return null;
                if (item2.GetString(ref fromKey, out var fromPtr) < 0) return null;
                string? from;
                try { from = Marshal.PtrToStringUni(fromPtr); }
                finally { Marshal.FreeCoTaskMem(fromPtr); }
                if (from is null || item2.GetFileTime(ref dateKey, out var ft) < 0) return null;
                return new ShellBinEntry(from, new DateTimeOffset(DateTime.FromFileTimeUtc(ft))); // UTC, whole seconds
            }
            return null;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or ArgumentOutOfRangeException)
        {
            AppLog.Current.Warn($"files: bin lookup failed reason={ex.GetType().Name} hr=0x{ex.HResult:X8}", ErrorSites.FilesBinLookup);
            return null;
        }
    }

    public PutBackAttempt PutBack(string binPath, string originalPath, bool createParent, Func<bool> beforeMove)
    {
        try
        {
            if (!Path.Exists(binPath)) return new PutBackAttempt(PutBackKind.BinGone, 0);
            var parent = Path.GetDirectoryName(originalPath);
            if (parent is null) return new PutBackAttempt(PutBackKind.FolderGone, 0);
            if (!Directory.Exists(parent))
            {
                if (!createParent) return new PutBackAttempt(PutBackKind.FolderGone, 0);
                Directory.CreateDirectory(parent);
            }
            // §21 review D3: the folder chain is checked for links again right before the move.
            if (!beforeMove()) return new PutBackAttempt(PutBackKind.Changed, 0);
            // No MOVEFILE_REPLACE_EXISTING and no MOVEFILE_COPY_ALLOWED: an existing name fails, never replaced or renamed.
            if (!RecycleInterop.MoveFileExW(binPath, originalPath, 0))
            {
                var error = Marshal.GetLastWin32Error();
                var hr = unchecked((int)(0x80070000 | (uint)error));
                return error switch
                {
                    80 or 183 => new PutBackAttempt(PutBackKind.NameTaken, hr), // ERROR_FILE_EXISTS, ERROR_ALREADY_EXISTS
                    2 => new PutBackAttempt(PutBackKind.BinGone, hr),
                    3 => new PutBackAttempt(PutBackKind.FolderGone, hr),
                    _ => new PutBackAttempt(PutBackKind.Failed, hr),
                };
            }
            // Only now its $I record: the shell ignores an $I with no $R, so a stop between the two steps breaks nothing visible.
            var name = Path.GetFileName(binPath);
            var info = Path.Combine(Path.GetDirectoryName(binPath)!, "$I" + name[2..]);
            try { File.Delete(info); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The item is back; a stale $I only shows an empty entry.
                AppLog.Current.Warn($"files: stale bin record not removed reason={ex.GetType().Name} hr=0x{ex.HResult:X8}", ErrorSites.FilesStaleBinRecord);
            }
            RecycleInterop.SHChangeNotify(0x00001000 /* SHCNE_UPDATEDIR */, 0x0005 /* SHCNF_PATHW */, parent, 0);
            return new PutBackAttempt(PutBackKind.Restored, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            AppLog.Current.Warn($"files: put back threw reason={ex.GetType().Name} hr=0x{ex.HResult:X8}", ErrorSites.FilesPutBackException);
            return new PutBackAttempt(PutBackKind.Failed, ex.HResult);
        }
    }
}

internal static partial class RecycleInterop
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public uint CreationTimeLow, CreationTimeHigh, LastAccessTimeLow, LastAccessTimeHigh, LastWriteTimeLow, LastWriteTimeHigh;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FILE_ID_INFO
    {
        public ulong VolumeSerialNumber;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] FileId;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal struct SHQUERYRBINFO
    {
        public int Size;
        public long TotalBytes;
        public long Items;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PROPERTYKEY
    {
        public Guid FormatId;
        public uint PropertyId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool GetFileInformationByHandle(SafeFileHandle file, out BY_HANDLE_FILE_INFORMATION info);
    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out FILE_ID_INFO info, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern bool GetVolumePathNameW(string path, StringBuilder root, uint length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    internal static extern uint GetDriveTypeW(string root);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern uint QueryDosDeviceW(string device, StringBuilder target, uint length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern bool GetVolumeInformationW(string root, StringBuilder? name, uint nameLength, out uint serial, out uint maxComponent, out uint flags, StringBuilder fileSystem, uint fileSystemLength);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, StringBuilder volumeName, uint length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern bool GetDiskFreeSpaceExW(string root, out ulong freeToCaller, out ulong total, out ulong free);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern bool MoveFileExW(string from, string to, uint flags);
    [DllImport("cldapi.dll", CharSet = CharSet.Unicode)]
    internal static extern int CfGetSyncRootInfoByPath(string path, int infoClass, byte[] info, uint length, out uint returned);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    internal static extern int SHQueryRecycleBinW(string root, ref SHQUERYRBINFO info);
    [DllImport("shell32.dll")]
    internal static extern int SHGetKnownFolderPath(ref Guid id, uint flags, nint token, out nint path);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    internal static extern int SHCreateItemFromParsingName(string path, nint bindContext, ref Guid iid, out IShellItem item);
    [DllImport("shell32.dll")]
    internal static extern int SHGetKnownFolderItem(ref Guid id, uint flags, nint token, ref Guid iid, out IShellItem item);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    internal static extern void SHChangeNotify(uint eventId, uint flags, string item1, nint item2);
    [DllImport("propsys.dll", CharSet = CharSet.Unicode)]
    internal static extern int PSGetPropertyKeyFromName(string name, out PROPERTYKEY key);

    /// <summary>An item's file-system path (SIGDN_FILESYSPATH), or null.</summary>
    internal static string? FileSystemPath(IShellItem item)
    {
        if (item.GetDisplayName(0x80058000, out var p) < 0 || p == 0) return null;
        try { return Marshal.PtrToStringUni(p); }
        finally { Marshal.FreeCoTaskMem(p); }
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellItem
    {
        [PreserveSig] int BindToHandler(nint bindContext, ref Guid bhid, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object? handler);
        [PreserveSig] int GetParent(out IShellItem parent);
        [PreserveSig] int GetDisplayName(uint sigdn, out nint name);
        [PreserveSig] int GetAttributes(uint mask, out uint attributes);
        [PreserveSig] int Compare(IShellItem other, uint hint, out int order);
    }

    [ComImport, Guid("7e9fb0d3-919f-4307-ab2e-9b1860310c93"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellItem2
    {
        [PreserveSig] int BindToHandler(nint bindContext, ref Guid bhid, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object? handler);
        [PreserveSig] int GetParent(out IShellItem parent);
        [PreserveSig] int GetDisplayName(uint sigdn, out nint name);
        [PreserveSig] int GetAttributes(uint mask, out uint attributes);
        [PreserveSig] int Compare(IShellItem other, uint hint, out int order);
        [PreserveSig] int GetPropertyStore(int flags, ref Guid iid, out nint store);
        [PreserveSig] int GetPropertyStoreWithCreateObject(int flags, nint createObject, ref Guid iid, out nint store);
        [PreserveSig] int GetPropertyStoreForKeys(nint keys, uint count, int flags, ref Guid iid, out nint store);
        [PreserveSig] int GetPropertyDescriptionList(ref PROPERTYKEY key, ref Guid iid, out nint list);
        [PreserveSig] int Update(nint bindContext);
        [PreserveSig] int GetProperty(ref PROPERTYKEY key, nint value);
        [PreserveSig] int GetCLSID(ref PROPERTYKEY key, out Guid clsid);
        [PreserveSig] int GetFileTime(ref PROPERTYKEY key, out long fileTime);
        [PreserveSig] int GetInt32(ref PROPERTYKEY key, out int value);
        [PreserveSig] int GetString(ref PROPERTYKEY key, out nint value);
        [PreserveSig] int GetUInt32(ref PROPERTYKEY key, out uint value);
        [PreserveSig] int GetUInt64(ref PROPERTYKEY key, out ulong value);
        [PreserveSig] int GetBool(ref PROPERTYKEY key, out int value);
    }

    [ComImport, Guid("70629033-e363-4a28-a567-0db78006e6d7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IEnumShellItems
    {
        [PreserveSig] int Next(uint count, out IShellItem item, out uint fetched);
        [PreserveSig] int Skip(uint count);
        [PreserveSig] int Reset();
        [PreserveSig] int Clone(out IEnumShellItems copy);
    }

    [ComImport, Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int hrResult);
        [PreserveSig] int PreRenameItem(uint dwFlags, IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName);
        [PreserveSig] int PostRenameItem(uint dwFlags, IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, int hrRename, IShellItem? psiNewlyCreated);
        [PreserveSig] int PreMoveItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName);
        [PreserveSig] int PostMoveItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, int hrMove, IShellItem? psiNewlyCreated);
        [PreserveSig] int PreCopyItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName);
        [PreserveSig] int PostCopyItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, int hrCopy, IShellItem? psiNewlyCreated);
        [PreserveSig] int PreDeleteItem(uint dwFlags, IShellItem psiItem);
        [PreserveSig] int PostDeleteItem(uint dwFlags, IShellItem psiItem, int hrDelete, IShellItem? psiNewlyCreated);
        [PreserveSig] int PreNewItem(uint dwFlags, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName);
        [PreserveSig] int PostNewItem(uint dwFlags, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, [MarshalAs(UnmanagedType.LPWStr)] string? pszTemplateName, uint dwFileAttributes, int hrNew, IShellItem? psiNewItem);
        [PreserveSig] int UpdateProgress(uint iWorkTotal, uint iWorkSoFar);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }

    [ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IFileOperation
    {
        [PreserveSig] int Advise(IFileOperationProgressSink sink, out uint cookie);
        [PreserveSig] int Unadvise(uint cookie);
        [PreserveSig] int SetOperationFlags(uint flags);
        [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
        [PreserveSig] int SetProgressDialog(nint dialog);
        [PreserveSig] int SetProperties(nint properties);
        [PreserveSig] int SetOwnerWindow(nint owner);
        [PreserveSig] int ApplyPropertiesToItem(IShellItem item);
        [PreserveSig] int ApplyPropertiesToItems([MarshalAs(UnmanagedType.IUnknown)] object items);
        [PreserveSig] int RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string newName, IFileOperationProgressSink? sink);
        [PreserveSig] int RenameItems([MarshalAs(UnmanagedType.IUnknown)] object items, [MarshalAs(UnmanagedType.LPWStr)] string newName);
        [PreserveSig] int MoveItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? newName, IFileOperationProgressSink? sink);
        [PreserveSig] int MoveItems([MarshalAs(UnmanagedType.IUnknown)] object items, IShellItem destination);
        [PreserveSig] int CopyItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? newName, IFileOperationProgressSink? sink);
        [PreserveSig] int CopyItems([MarshalAs(UnmanagedType.IUnknown)] object items, IShellItem destination);
        [PreserveSig] int DeleteItem(IShellItem item, IFileOperationProgressSink? sink);
        [PreserveSig] int DeleteItems([MarshalAs(UnmanagedType.IUnknown)] object items);
        [PreserveSig] int NewItem(IShellItem destination, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string? template, IFileOperationProgressSink? sink);
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted(out int aborted);
    }
}
