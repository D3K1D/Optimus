using OptimizationTool.Windows.Actions.Protection;

namespace OptimizationTool.Windows.Actions.Files;

/// <summary>
/// One file or folder as the file system reports it, never following a link (opened with FILE_FLAG_OPEN_REPARSE_POINT).
/// <see cref="FileId"/>: volume serial and the 128-bit file ID (FileIdInfo), "serial:id" in hex. <see cref="Size"/>: a file's
/// length (0 for a folder). <see cref="Links"/>: the hard-link count (files).
/// </summary>
internal sealed record ItemFacts(bool IsFolder, FileAttributes Attributes, string FileId, long Size, DateTime LastWriteUtc, int Links);

/// <summary>A folder's contents, walked without following links, up to a cap: total bytes, files, and what was seen.</summary>
internal sealed record FolderScan(long Bytes, int Files, bool Link, bool Cloud, bool Capped);

/// <summary>
/// The volume an item is on. <see cref="DriveType"/>: fixed | removable | remote | cdrom | ramdisk | unknown;
/// <see cref="Substituted"/>: a SUBST or mapped drive letter; <see cref="FileSystem"/>: NTFS, ReFS, FAT32, exFAT, …;
/// <see cref="VolumeGuid"/>: "{…}" from GetVolumeNameForVolumeMountPoint (the bin's registry key).
/// </summary>
internal sealed record VolumeFacts(string Root, string DriveType, bool Substituted, string? FileSystem, string? VolumeGuid, long TotalBytes);

/// <summary>
/// The current user's Recycle Bin on one volume (§20.12 "Recycling" pre-checks). <see cref="NukeOnDelete"/>: the bin is
/// switched off for the drive; <see cref="MaxCapacityMb"/>: its size in MiB (null when Windows keeps no value: the default
/// for the drive's size applies); <see cref="PolicyOff"/>: NoRecycleFiles by policy; <see cref="UsedBytes"/>: what the bin
/// holds now on that drive (null: unknown); <see cref="PolicyPercent"/>: RecycleBinSize by policy, a percent of the drive
/// that replaces MaxCapacity (null: not set).
/// </summary>
internal sealed record BinFacts(bool NukeOnDelete, long? MaxCapacityMb, bool PolicyOff, long? UsedBytes, int? PolicyPercent = null);

/// <summary>What Windows' own record of a bin item ($I) says: the original full path, its size and when it was deleted.</summary>
internal sealed record BinInfoRecord(string OriginalPath, long Size, DateTimeOffset DeletedAt);

/// <summary>What the shell's Recycle Bin folder says about a bin item: System.Recycle.DeletedFrom and DateDeleted.</summary>
internal sealed record ShellBinEntry(string DeletedFrom, DateTimeOffset DeletedAt);

/// <summary>
/// Read-only facts for files.recycle. Tests use a fake; nothing here writes. The real one is <see cref="WindowsRecycleFileSystem"/>.
/// </summary>
internal interface IRecycleFileSystem
{
    /// <summary>The item's final, fully normalised path (GetFinalPathNameByHandle, links resolved), or null when it is not there.</summary>
    string? FinalPath(string path);
    /// <summary>The item itself (a link is reported as a link, never followed), or null when it is not there or can't be read.</summary>
    ItemFacts? Facts(string path);
    /// <summary>A folder's contents up to <paramref name="cap"/> entries; null when part of it can't be read.</summary>
    FolderScan? Scan(string folder, int cap);
    /// <summary>The path is inside a cloud files sync root (CfGetSyncRootInfoByPath succeeds).</summary>
    bool UnderSyncRoot(string path);
    VolumeFacts? Volume(string path);
    BinFacts? Bin(VolumeFacts volume);
    /// <summary>The user's known folders and the refused roots, each normalised as <see cref="FinalPath"/> does.</summary>
    KnownPlaces Places();
}

/// <summary>How one recycle attempt ended (one IFileOperation for one item).</summary>
/// <summary>Changed: the identity check at the moment of the delete (PreDeleteItem) failed, so Windows was stopped (§21 review D2).</summary>
internal enum RecycleKind { Moved, DeletedForGood, NotRecyclable, InUse, Gone, Failed, Changed }

/// <summary>One recycle attempt: <see cref="BinPath"/> is the item's new place in the bin (Moved only); <see cref="Hr"/> the HRESULT.</summary>
internal sealed record RecycleAttempt(RecycleKind Kind, string? BinPath, int Hr);

/// <summary>How one put back ended.</summary>
/// <summary>Changed: the folder chain failed its link check right before the move, so nothing moved (§21 review D3).</summary>
internal enum PutBackKind { Restored, NameTaken, BinGone, FolderGone, Failed, Changed }

internal sealed record PutBackAttempt(PutBackKind Kind, int Hr);

/// <summary>
/// The only writers of files.recycle, and the bin's own records. <see cref="Recycle"/> moves one item to the Recycle Bin and
/// never deletes it for good (<see cref="RecycleSink"/>); <see cref="PutBack"/> moves a bin item back to its original place
/// without ever replacing or renaming, then removes its $I record. Tests use a fake; no test moves a real file (§0.7).
/// </summary>
internal interface IRecycleShell
{
    /// <summary>
    /// Recycles <paramref name="path"/>. <paramref name="atDelete"/> is asked in PreDeleteItem, at the moment Windows is about
    /// to remove an item, with that item's file-system path (null when Windows gives none): false stops the delete before
    /// anything moves and the attempt ends <see cref="RecycleKind.Changed"/> (§21 review D2).
    /// </summary>
    RecycleAttempt Recycle(string path, Func<string?, bool> atDelete);
    /// <summary>The $I record beside <paramref name="binPath"/> ($R… → $I…), or null when it is missing or not readable as one.</summary>
    BinInfoRecord? ReadInfo(string binPath);
    /// <summary>The shell's Recycle Bin entry whose file-system path is <paramref name="binPath"/>, or null.</summary>
    ShellBinEntry? ShellEntry(string binPath);
    /// <summary>
    /// Moves <paramref name="binPath"/> to <paramref name="originalPath"/> (same volume, never replacing what is there), creating
    /// the missing parent folders first when <paramref name="createParent"/> is true, then removes the item's $I record.
    /// <paramref name="beforeMove"/> is asked right before the move (after any folder was made): false moves nothing and the
    /// attempt ends <see cref="PutBackKind.Changed"/> (§21 review D3: the folder chain is checked for links again).
    /// </summary>
    PutBackAttempt PutBack(string binPath, string originalPath, bool createParent, Func<bool> beforeMove);
}

/// <summary>
/// The second line against a permanent delete (m9 §20.12, decision a, as the second-delivery answers changed it): the
/// guarantee is the handler's pre-checks (a drive with a bin, and the item fits what the bin still holds), because Microsoft
/// does not document that Windows clears the flag below for a too-big item. This is the progress sink of the one
/// IFileOperation per item (one per item on purpose: an error from PreDeleteItem cancels every operation still pending in
/// that IFileOperation). <see cref="PreDelete"/>: Windows says, for each item it is about to delete, whether it can recycle
/// it (TSF_DELETE_RECYCLE_IF_POSSIBLE); without that flag the delete is cancelled before anything happens.
/// <see cref="PostDelete"/>: a success without a newly created bin item means the item was deleted for good (documented);
/// that is reported as such (never verified) and ends the run. Pure logic, so the tests drive it directly.
/// </summary>
internal sealed class RecycleSink(Func<string?, bool>? atDelete = null)
{
    public const uint RecycleIfPossible = 0x80;               // TSF_DELETE_RECYCLE_IF_POSSIBLE
    public const int Cancelled = unchecked((int)0x800704C7);   // HRESULT_FROM_WIN32(ERROR_CANCELLED)

    public bool Refused { get; private set; }
    /// <summary>The identity check in PreDeleteItem failed (§21 review D2).</summary>
    public bool Changed { get; private set; }
    public bool DeletedForGood { get; private set; }
    public string? BinPath { get; private set; }
    public int? DeleteHr { get; private set; }

    /// <summary>
    /// The HRESULT PreDeleteItem returns: S_OK only when Windows will recycle the item and the item it names is still the one
    /// that was checked (<paramref name="itemPath"/>, asked of the identity check at this moment: file ID, no link on the way).
    /// </summary>
    public int PreDelete(uint flags, string? itemPath = null)
    {
        if (atDelete is not null)
        {
            bool same;
            try { same = atDelete(itemPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { same = false; }
            if (!same)
            {
                Changed = true;
                return Cancelled;
            }
        }
        if ((flags & RecycleIfPossible) != 0) return 0;
        Refused = true;
        return Cancelled;
    }

    public void PostDelete(int hrDelete, string? newlyCreated)
    {
        DeleteHr = hrDelete;
        if (hrDelete < 0) return;
        if (newlyCreated is null) DeletedForGood = true;
        else BinPath = newlyCreated;
    }

    /// <summary>The attempt's outcome from what the sink saw and PerformOperations' own HRESULT.</summary>
    public RecycleAttempt Result(int performHr)
    {
        if (DeletedForGood) return new(RecycleKind.DeletedForGood, null, performHr);
        if (Changed) return new(RecycleKind.Changed, null, Cancelled);
        if (Refused) return new(RecycleKind.NotRecyclable, null, Cancelled);
        if (BinPath is not null && performHr >= 0) return new(RecycleKind.Moved, BinPath, performHr);
        var hr = DeleteHr is < 0 ? DeleteHr.Value : performHr;
        return new(Classify(hr), null, hr);
    }

    /// <summary>
    /// A failed delete: a sharing or lock violation, or access denied (an open handle without FILE_SHARE_DELETE), is in use;
    /// file or path not found is gone; anything else failed. A success without a bin item and without a delete is a failure.
    /// </summary>
    internal static RecycleKind Classify(int hr) => hr switch
    {
        unchecked((int)0x80070020) or unchecked((int)0x80070021) or unchecked((int)0x80070005) => RecycleKind.InUse,
        unchecked((int)0x80070002) or unchecked((int)0x80070003) => RecycleKind.Gone,
        _ => RecycleKind.Failed,
    };
}
