using System.Collections.Concurrent;
using OptimizationTool.Engine.Storage;

namespace OptimizationTool.Tests;

/// <summary>
/// m9 §20.7: an in-memory file tree behind <see cref="IUserFiles"/> (§0.7: no test reads a real user folder; every path
/// here is made up and never touched on disk). Listing a link or a cloud folder throws, so a walk that would open one fails.
/// </summary>
public sealed class FakeUserFiles : IUserFiles
{
    public const string Root = @"C:\FakeProfile";
    public static readonly DateTime Old = new(2023, 4, 12, 10, 0, 0, DateTimeKind.Utc), Recent = new(2026, 11, 20, 9, 30, 0, DateTimeKind.Utc);

    private readonly ConcurrentDictionary<string, FileEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<string>> _children = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<UserPlace> _places = [];

    /// <summary>Every folder a walk listed, in order.</summary>
    public ConcurrentQueue<string> Listed { get; } = new();

    /// <summary>Waits this long before each listing (a slow disk), or until <see cref="Gate"/> opens.</summary>
    public TimeSpan ListDelay { get; set; }
    public ManualResetEventSlim? Gate { get; set; }

    public bool LastAccessRecorded { get; set; } = true;

    public IReadOnlyList<UserPlace> Places() => [.. _places];

    public FakeUserFiles Place(string place, string? path = null, FileAttributes extra = 0)
    {
        path ??= System.IO.Path.Combine(Root, UserPlaces.Label(place).Replace(" ", ""));
        Folder(path, extra);
        _places.Add(new UserPlace(place, path));
        return this;
    }

    public FakeUserFiles Folder(string path, FileAttributes extra = 0, DateTime? write = null)
    {
        Add(new FileEntry(System.IO.Path.GetFileName(path), path, true, 0, FileAttributes.Directory | extra, write ?? Old, write ?? Old));
        _children.TryAdd(path, []);
        return this;
    }

    public FakeUserFiles File(string path, long bytes, FileAttributes extra = 0, DateTime? write = null, DateTime? access = null)
    {
        Add(new FileEntry(System.IO.Path.GetFileName(path), path, false, bytes, FileAttributes.Archive | extra, write ?? Old, access ?? write ?? Old));
        return this;
    }

    private void Add(FileEntry e)
    {
        _entries[e.FullPath] = e;
        var parent = System.IO.Path.GetDirectoryName(e.FullPath);
        if (parent is null || parent.Length <= 3) return;
        if (!_entries.ContainsKey(parent)) Folder(parent);
        var list = _children.GetOrAdd(parent, _ => []);
        lock (list) if (!list.Contains(e.FullPath, StringComparer.OrdinalIgnoreCase)) list.Add(e.FullPath);
    }

    public IEnumerable<FileEntry> List(string folder)
    {
        if (!_entries.TryGetValue(folder, out var self) || !self.IsFolder) throw new DirectoryNotFoundException("not a folder");
        if (!self.Descends) throw new InvalidOperationException("A link or a cloud folder was opened.");
        Listed.Enqueue(folder);
        Gate?.Wait(TimeSpan.FromSeconds(10));
        if (ListDelay > TimeSpan.Zero) Thread.Sleep(ListDelay);
        List<string> names;
        var list = _children.GetOrAdd(folder, _ => []);
        lock (list) names = [.. list];
        return names.Select(n => _entries[n]).ToList();
    }

    public FileEntry? Stat(string path) => _entries.TryGetValue(path, out var e) ? e : null;
}
