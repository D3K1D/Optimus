using System.Text.Json.Nodes;
using OptimizationTool.Engine.Actions;
using OptimizationTool.Windows.Actions.Files;
using OptimizationTool.Windows.Actions.Protection;

namespace OptimizationTool.Tests;

/// <summary>
/// An in-memory disk and Recycle Bin for files.recycle (m9 §20.7): no test touches a real file, folder or the real bin (§0.7).
/// Paths are case-insensitive; a recycle moves the entry (and everything under it) to a "$R…" name in the fake bin and writes
/// the fake $I record and shell entry, as Windows would.
/// </summary>
internal sealed class FakeDisk : IRecycleFileSystem, IRecycleShell
{
    public const string Home = @"C:\Users\u";
    public const string Downloads = Home + @"\Downloads", Documents = Home + @"\Documents", Temp = Home + @"\AppData\Local\Temp";
    public const string BinDir = @"C:\$Recycle.Bin\S-1-5-21-1";

    public sealed class Entry
    {
        public bool Folder;
        public FileAttributes Attributes;
        public string Id = "";
        public long Size;
        public DateTime Write = new(2024, 3, 14, 10, 0, 0, DateTimeKind.Utc);
        public int Links = 1;
    }

    public readonly Dictionary<string, Entry> Entries = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>A raw path that resolves elsewhere (a link in the path, an 8.3 name): raw → final.</summary>
    public readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase);
    public readonly HashSet<string> SyncRoots = new(StringComparer.OrdinalIgnoreCase);
    public VolumeFacts? Vol = new(@"C:\", "fixed", false, "NTFS", "{11111111-2222-3333-4444-555555555555}", 500L << 30);
    public BinFacts? BinNow = new(false, 50_000, false, 0);
    public KnownPlaces Known = new(
        [new("downloads", Downloads), new("desktop", Home + @"\Desktop"), new("documents", Documents), new("pictures", Home + @"\Pictures"),
         new("videos", Home + @"\Videos"), new("music", Home + @"\Music"), new("temp", Temp)],
        [new("windows", @"C:\Windows"), new("programfiles", @"C:\Program Files"), new("programdata", @"C:\ProgramData"),
         new("appdata", Home + @"\AppData\Roaming"), new("localappdata", Home + @"\AppData\Local"), new("profile", Home)]);

    /// <summary>How the next recycle of a path ends (default: moved).</summary>
    public readonly Dictionary<string, RecycleKind> RecycleAs = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<string> Recycled = [], PutBacks = [];
    public readonly Dictionary<string, BinInfoRecord> Infos = new(StringComparer.OrdinalIgnoreCase);
    public readonly Dictionary<string, ShellBinEntry> Shell = new(StringComparer.OrdinalIgnoreCase);
    public DateTimeOffset Now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
    private int _next = 1;

    public FakeDisk()
    {
        foreach (var f in new[] { @"C:\", @"C:\Users", Home, Downloads, Documents, Home + @"\Desktop", Home + @"\Pictures", Home + @"\Videos", Home + @"\Music",
                     Home + @"\AppData", Home + @"\AppData\Local", Temp, Home + @"\AppData\Roaming", @"C:\Windows", @"C:\$Recycle.Bin", BinDir })
            Entries[f.TrimEnd('\\') is { Length: 2 } root ? root + "\\" : f.TrimEnd('\\')] = new Entry { Folder = true, Id = Id() };
    }

    private string Id() => $"000000001234abcd:{_next++:x32}";

    public Entry File(string path, long size = 1000)
    {
        Parents(path);
        return Entries[path] = new Entry { Size = size, Id = Id() };
    }

    public Entry Folder(string path)
    {
        Parents(path);
        return Entries[path] = new Entry { Folder = true, Id = Id() };
    }

    private void Parents(string path)
    {
        for (var dir = Path.GetDirectoryName(path); dir is not null && !Entries.ContainsKey(dir); dir = Path.GetDirectoryName(dir))
            Entries[dir] = new Entry { Folder = true, Id = Id() };
    }

    private IEnumerable<string> Under(string folder) => Entries.Keys.Where(k => k.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)).ToList();

    // ---------------------------------------------------------------- IRecycleFileSystem

    public string? FinalPath(string path)
    {
        if (Aliases.TryGetValue(path, out var to)) path = to;
        var key = path.Length > 3 ? path.TrimEnd('\\') : path;
        return Entries.Keys.FirstOrDefault(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
    }

    public ItemFacts? Facts(string path)
    {
        var key = path.Length > 3 ? path.TrimEnd('\\') : path;
        return Entries.TryGetValue(key, out var e) ? new ItemFacts(e.Folder, e.Attributes | (e.Folder ? FileAttributes.Directory : 0), e.Id, e.Folder ? 0 : e.Size, e.Write, e.Links) : null;
    }

    public int Scans;
    public FolderScan? Scan(string folder, int cap)
    {
        Scans++;
        var under = Under(folder).Select(k => Entries[k]).ToList();
        const FileAttributes Cloud = (FileAttributes)0x400000 | FileAttributes.Offline;
        return new FolderScan(under.Where(e => !e.Folder).Sum(e => e.Size), under.Count(e => !e.Folder),
            under.Any(e => e.Attributes.HasFlag(FileAttributes.ReparsePoint)), under.Any(e => (e.Attributes & Cloud) != 0), under.Count > cap);
    }

    public bool UnderSyncRoot(string path) => SyncRoots.Any(r => path.StartsWith(r.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
    public VolumeFacts? Volume(string path) => Vol;
    public BinFacts? Bin(VolumeFacts volume) => BinNow;
    public KnownPlaces Places() => Known;

    // ---------------------------------------------------------------- IRecycleShell

    /// <summary>Runs right before the fake's PreDeleteItem (a swap between the last check and the delete, §21 review D2).</summary>
    public Action<string>? BeforeDelete;
    /// <summary>The path the fake's PreDeleteItem names (default: the path asked for).</summary>
    public Func<string, string?>? DeleteNames;
    /// <summary>Runs right before the fake put back's last check (a link made in the folder chain, §21 review D3).</summary>
    public Action<string>? BeforeMove;

    public RecycleAttempt Recycle(string path, Func<string?, bool> atDelete)
    {
        Recycled.Add(path);
        BeforeDelete?.Invoke(path);
        var sink = new RecycleSink(atDelete);
        if (sink.PreDelete(RecycleSink.RecycleIfPossible, DeleteNames is null ? path : DeleteNames(path)) != 0) return sink.Result(RecycleSink.Cancelled);
        var kind = RecycleAs.GetValueOrDefault(path, RecycleKind.Moved);
        if (kind is RecycleKind.Moved or RecycleKind.DeletedForGood)
        {
            var size = Entries[path].Folder ? Under(path).Sum(k => Entries[k].Folder ? 0 : Entries[k].Size) : Entries[path].Size;
            var bin = BinDir + @"\$R" + (_next++).ToString("X6") + Path.GetExtension(path);
            foreach (var k in Under(path).Append(path).ToList())
            {
                var e = Entries[k];
                Entries.Remove(k);
                if (kind == RecycleKind.Moved) Entries[bin + k[path.Length..]] = e;
            }
            if (kind == RecycleKind.DeletedForGood) return new RecycleAttempt(kind, null, 0);
            Infos[bin] = new BinInfoRecord(path, size, Now);
            Shell[bin] = new ShellBinEntry(Path.GetDirectoryName(path)!, Now);
            return new RecycleAttempt(kind, bin, 0);
        }
        return new RecycleAttempt(kind, null, kind == RecycleKind.InUse ? unchecked((int)0x80070020) : unchecked((int)0x80004005));
    }

    public BinInfoRecord? ReadInfo(string binPath) => Infos.GetValueOrDefault(binPath);
    public ShellBinEntry? ShellEntry(string binPath) => Shell.GetValueOrDefault(binPath);

    public PutBackAttempt PutBack(string binPath, string originalPath, bool createParent, Func<bool> beforeMove)
    {
        PutBacks.Add(binPath);
        if (!Entries.ContainsKey(binPath)) return new PutBackAttempt(PutBackKind.BinGone, 0);
        if (Entries.ContainsKey(originalPath)) return new PutBackAttempt(PutBackKind.NameTaken, 0);
        var parent = Path.GetDirectoryName(originalPath)!;
        if (!Entries.ContainsKey(parent))
        {
            if (!createParent) return new PutBackAttempt(PutBackKind.FolderGone, 0);
            Parents(originalPath);
        }
        BeforeMove?.Invoke(originalPath);
        if (!beforeMove()) return new PutBackAttempt(PutBackKind.Changed, 0);
        foreach (var k in Under(binPath).Append(binPath).ToList())
        {
            var e = Entries[k];
            Entries.Remove(k);
            Entries[originalPath + k[binPath.Length..]] = e;
        }
        Infos.Remove(binPath);
        Shell.Remove(binPath);
        return new PutBackAttempt(PutBackKind.Restored, 0);
    }

    // ---------------------------------------------------------------- requests

    /// <summary>An item of the storage.folders check as it is stored (collector user.folders, subject folders.item.…, value.path and lastAccess).</summary>
    public static TargetEvidence Evidence(string id, string path, string? lastAccess = null, string collector = RecycleFilesHandler.EvidenceCollector, string? subject = null)
    {
        var value = new JsonObject { ["path"] = path };
        if (lastAccess is not null) value["lastAccess"] = lastAccess;
        return new TargetEvidence(id, collector, subject ?? RecycleFilesHandler.ItemSubject + id, value, null);
    }

    /// <summary>A files.recycle request for these paths (evidence ev-1, ev-2, … in order).</summary>
    public static ActionRequest Request(params string[] paths) =>
        new(RecycleFilesHandler.Id, null, Parameters(paths.Length), null) { Items = [.. paths.Select((p, i) => Evidence("ev-" + (i + 1), p))] };

    public static JsonObject Parameters(int count) => new()
    {
        ["items"] = new JsonArray([.. Enumerable.Range(1, count).Select(i => (JsonNode)new JsonObject { ["targetRef"] = new JsonObject { ["evidenceId"] = "ev-" + i } })]),
    };
}
