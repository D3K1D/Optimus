using System.IO.Enumeration;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using OptimizationTool.Engine.Storage;

namespace OptimizationTool.Windows.Storage;

/// <summary>
/// m9 §20.7: the user's own folders on this PC for storage.folders and storage.tree. Read-only: directory listings (one
/// level, links never followed), attributes and times from the listing itself, and the known folders as Windows resolves
/// them now (redirection counts). Never used by tests (§0.7).
/// </summary>
public sealed partial class WindowsUserFiles : IUserFiles
{
    private static readonly Guid Downloads = new("374DE290-123F-4565-9164-39C4925E467B"); // FOLDERID_Downloads

    private static readonly EnumerationOptions OneLevel = new()
    {
        RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = 0, ReturnSpecialDirectories = false,
    };

    private readonly Lazy<bool> _lastAccess = new(ReadLastAccessRecorded);

    public IReadOnlyList<UserPlace> Places()
    {
        var list = new List<UserPlace>();
        void Add(string place, string? path)
        {
            if (!string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path)) list.Add(new UserPlace(place, path));
        }
        Add(UserPlaces.Downloads, KnownFolder(Downloads));
        Add(UserPlaces.Desktop, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolderOption.DoNotVerify));
        Add(UserPlaces.Documents, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments, Environment.SpecialFolderOption.DoNotVerify));
        Add(UserPlaces.Pictures, Environment.GetFolderPath(Environment.SpecialFolder.MyPictures, Environment.SpecialFolderOption.DoNotVerify));
        Add(UserPlaces.Videos, Environment.GetFolderPath(Environment.SpecialFolder.MyVideos, Environment.SpecialFolderOption.DoNotVerify));
        Add(UserPlaces.Music, Environment.GetFolderPath(Environment.SpecialFolder.MyMusic, Environment.SpecialFolderOption.DoNotVerify));
        Add(UserPlaces.Temp, UserTemp.Folder()); // worked out here in the host, from the known folder (UserTemp)
        return list;
    }

    public IEnumerable<FileEntry> List(string folder) =>
        new FileSystemEnumerable<FileEntry>(folder, static (ref FileSystemEntry e) => new FileEntry(e.FileName.ToString(), e.ToFullPath(), e.IsDirectory,
            e.IsDirectory ? 0 : e.Length, e.Attributes, e.LastWriteTimeUtc.UtcDateTime, e.LastAccessTimeUtc.UtcDateTime), OneLevel);

    public FileEntry? Stat(string path)
    {
        try
        {
            FileSystemInfo info = new DirectoryInfo(path);
            if (!info.Exists) info = new FileInfo(path);
            if (!info.Exists) return null;
            var folder = info is DirectoryInfo;
            return new FileEntry(info.Name, info.FullName, folder, folder ? 0 : ((FileInfo)info).Length, info.Attributes, info.LastWriteTimeUtc, info.LastAccessTimeUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    public bool LastAccessRecorded => _lastAccess.Value;

    /// <summary>
    /// NtfsDisableLastAccessUpdate (fsutil behavior query disablelastaccess): the low bit set means last-access times are not
    /// updated (0x80000000/0x80000002 user/system managed and on; 0x80000001/0x80000003 off; 0/1 on older Windows). Not
    /// readable or missing: not reported.
    /// </summary>
    private static bool ReadLastAccessRecorded()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\FileSystem");
            return key?.GetValue("NtfsDisableLastAccessUpdate") is int v && (v & 1) == 0;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException) { return false; }
    }

    private static string? KnownFolder(Guid id)
    {
        if (SHGetKnownFolderPath(id, 0, 0, out var p) != 0) { Marshal.FreeCoTaskMem(p); return null; }
        try { return Marshal.PtrToStringUni(p); }
        finally { Marshal.FreeCoTaskMem(p); }
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHGetKnownFolderPath(in Guid rfid, uint dwFlags, nint hToken, out nint ppszPath);
}
