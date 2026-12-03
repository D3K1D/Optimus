namespace OptimizationTool.Engine.Storage;

/// <summary>
/// m9 §20.7: the user's own folders as the file system shows them. The only way the folder check (storage.folders) and the
/// card tree (storage.tree) read the disk; the live implementation is src/Windows/Storage/WindowsUserFiles.cs, tests pass
/// fakes only (§0.7: no test reads a real user folder). Every path here stays on the PC.
/// </summary>
public interface IUserFiles
{
    /// <summary>The user's own folders (Downloads, Desktop, Documents, Pictures, Videos, Music) and the temporary folder, as
    /// Windows resolves them now (redirection counts). A place Windows does not report is left out.</summary>
    IReadOnlyList<UserPlace> Places();

    /// <summary>The direct children of a folder. Throws <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/>
    /// when the folder cannot be read; never follows a link.</summary>
    IEnumerable<FileEntry> List(string folder);

    /// <summary>The item itself now, or null when it is gone or cannot be read.</summary>
    FileEntry? Stat(string path);

    /// <summary>True when Windows records last-access times on these drives (otherwise "last used" is never reported).</summary>
    bool LastAccessRecorded { get; }
}

/// <summary>One of the user's own folders: its class (<see cref="UserPlaces"/>) and its full local path.</summary>
public sealed record UserPlace(string Place, string Path);

/// <summary>One directory entry, as read from the directory listing (no extra handle is opened).</summary>
public sealed record FileEntry(string Name, string FullPath, bool IsFolder, long Length, FileAttributes Attributes, DateTime LastWriteUtc, DateTime LastAccessUtc)
{
    // Cloud placeholder attributes (https://learn.microsoft.com/en-us/windows/win32/fileio/file-attribute-constants).
    public const FileAttributes RecallOnOpen = (FileAttributes)0x40000, Pinned = (FileAttributes)0x80000, Unpinned = (FileAttributes)0x100000,
        RecallOnDataAccess = (FileAttributes)0x400000;

    /// <summary>A cloud item (OneDrive or another sync provider): a placeholder, pinned or unpinned, or offline.</summary>
    public bool IsCloud => (Attributes & (RecallOnOpen | RecallOnDataAccess | Pinned | Unpinned | FileAttributes.Offline)) != 0;

    /// <summary>A link of any kind (junction, symbolic link, other reparse point) that is not a cloud item.</summary>
    public bool IsLink => (Attributes & FileAttributes.ReparsePoint) != 0 && !IsCloud;

    /// <summary>Its data is on this PC (a cloud placeholder whose data is online counts as nothing here).</summary>
    public bool DataLocal => (Attributes & (RecallOnOpen | RecallOnDataAccess | FileAttributes.Offline)) == 0;

    /// <summary>A folder Optimus opens and counts: not a link and not a cloud item.</summary>
    public bool Descends => IsFolder && !IsLink && !IsCloud;

    /// <summary>
    /// One of Windows' own compatibility junctions (a hidden, system folder link such as "My Music" in Documents or
    /// "Application Data" in the profile): not the user's, so it is skipped entirely, neither listed nor counted as a link.
    /// </summary>
    public bool IsLegacyJunction => IsFolder && IsLink && (Attributes & (FileAttributes.Hidden | FileAttributes.System)) == (FileAttributes.Hidden | FileAttributes.System);
}

/// <summary>The place classes (which known folder) and their fixed English labels.</summary>
public static class UserPlaces
{
    public const string Downloads = "downloads", Desktop = "desktop", Documents = "documents", Pictures = "pictures", Videos = "videos",
        Music = "music", Temp = "temp";

    /// <summary>In the order they are read and shown.</summary>
    public static readonly string[] All = [Downloads, Desktop, Documents, Pictures, Videos, Music, Temp];

    /// <summary>The place's name in the tree (the known folder's English name; "Temporary files" for the temporary folder).</summary>
    public static string Label(string place) => place switch
    {
        Downloads => "Downloads", Desktop => "Desktop", Documents => "Documents", Pictures => "Pictures", Videos => "Videos", Music => "Music",
        _ => "Temporary files",
    };

    /// <summary>A path compared by identity: full, no trailing separator, case-insensitive (callers compare with OrdinalIgnoreCase).</summary>
    public static string Normalize(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        var root = System.IO.Path.GetPathRoot(full) ?? "";
        return full.Length > root.Length ? full.TrimEnd('\\', '/') : full;
    }

    /// <summary>True when <paramref name="path"/> is strictly inside <paramref name="folder"/> (both normalised).</summary>
    public static bool Inside(string path, string folder) =>
        path.Length > folder.Length + 1 && path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && path[folder.Length] is '\\' or '/';

    /// <summary>The drive letter of a local path ("C"), or null.</summary>
    public static string? DriveLetter(string path) =>
        path.Length >= 2 && path[1] == ':' && char.IsAsciiLetter(path[0]) ? char.ToUpperInvariant(path[0]).ToString() : null;
}

/// <summary>A type class from a file's extension (m9 §20.7): what kind of thing it is, never its name.</summary>
public static class FileTypes
{
    public const string Video = "video", Image = "image", Audio = "audio", Archive = "archive", Installer = "installer", DiskImage = "disk_image",
        Document = "document", Data = "data", Partial = "partial_download", Other = "other", Mixed = "mixed", Empty = "empty";

    /// <summary>Every class a file or folder may have.</summary>
    public static readonly string[] All = [Video, Image, Audio, Archive, Installer, DiskImage, Document, Data, Partial, Other, Mixed, Empty];

    private static readonly Dictionary<string, string> ByExtension = Build();

    private static Dictionary<string, string> Build()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(string cls, params string[] exts) { foreach (var e in exts) map[e] = cls; }
        Add(Video, ".mp4", ".mkv", ".mov", ".avi", ".wmv", ".webm", ".m4v", ".mpg", ".mpeg", ".flv", ".3gp", ".mts", ".m2ts", ".ts");
        Add(Image, ".jpg", ".jpeg", ".png", ".gif", ".heic", ".heif", ".webp", ".bmp", ".tif", ".tiff", ".raw", ".cr2", ".cr3", ".nef", ".arw", ".dng", ".psd", ".svg");
        Add(Audio, ".mp3", ".wav", ".flac", ".m4a", ".aac", ".ogg", ".wma", ".opus", ".aiff");
        Add(Archive, ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".zst", ".cab");
        Add(Installer, ".exe", ".msi", ".msix", ".msixbundle", ".appx", ".appxbundle", ".msp");
        Add(DiskImage, ".iso", ".img", ".vhd", ".vhdx", ".vmdk", ".qcow2", ".wim", ".esd");
        Add(Document, ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".odt", ".ods", ".odp", ".txt", ".rtf", ".csv", ".md", ".epub");
        Add(Data, ".db", ".sqlite", ".pst", ".ost", ".mdf", ".ldf", ".bak", ".dat", ".log");
        Add(Partial, ".crdownload", ".part", ".partial", ".download", ".tmp", ".temp");
        return map;
    }

    /// <summary>The class of a file name from its extension ("other" when unknown).</summary>
    public static string Of(string name) => ByExtension.TryGetValue(System.IO.Path.GetExtension(name), out var c) ? c : Other;
}
