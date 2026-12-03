using System.Diagnostics;

namespace OptimizationTool.Engine.Storage;

/// <summary>What a walk found under one folder (or, for a file, the file itself).</summary>
public sealed class FolderTotals
{
    public long Bytes { get; private set; }
    public long Files { get; private set; }
    public DateTime LastWriteUtc { get; private set; }
    public DateTime LastAccessUtc { get; private set; }

    /// <summary>False when the walk stopped early (time or entry bound) or a folder inside could not be read: the figures
    /// are then at least these.</summary>
    public bool Complete { get; internal set; } = true;

    /// <summary>Cloud items and links inside, which are shown as such and never opened.</summary>
    public int CloudItems { get; private set; }
    public int Links { get; private set; }

    private readonly Dictionary<string, long> _byClass = new(StringComparer.Ordinal);

    internal void AddFile(FileEntry e)
    {
        Files++;
        if (e.IsCloud) CloudItems++;
        else if (e.IsLink) Links++;
        Touch(e);
        if (!e.DataLocal || e.IsLink) return; // an online-only placeholder or a link uses no space here
        var bytes = Math.Max(0, e.Length);
        Bytes += bytes;
        var cls = FileTypes.Of(e.Name);
        _byClass[cls] = _byClass.GetValueOrDefault(cls) + bytes;
    }

    internal void AddSkipped(FileEntry e)
    {
        if (e.IsCloud) CloudItems++; else Links++;
        Touch(e);
    }

    internal void Touch(FileEntry e)
    {
        if (e.LastWriteUtc > LastWriteUtc) LastWriteUtc = e.LastWriteUtc;
        if (e.LastAccessUtc > LastAccessUtc) LastAccessUtc = e.LastAccessUtc;
    }

    internal void Merge(FolderTotals child)
    {
        Bytes += child.Bytes;
        Files += child.Files;
        CloudItems += child.CloudItems;
        Links += child.Links;
        if (child.LastWriteUtc > LastWriteUtc) LastWriteUtc = child.LastWriteUtc;
        if (child.LastAccessUtc > LastAccessUtc) LastAccessUtc = child.LastAccessUtc;
        foreach (var (k, v) in child._byClass) _byClass[k] = _byClass.GetValueOrDefault(k) + v;
        Complete &= child.Complete;
    }

    /// <summary>The class holding at least half the bytes, else "mixed"; "empty" when nothing local is inside.</summary>
    public string TypeClass()
    {
        if (Bytes <= 0) return FileTypes.Empty;
        var (cls, bytes) = _byClass.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).First();
        return bytes * 2 >= Bytes ? cls : FileTypes.Mixed;
    }
}

/// <summary>The bounds of one walk: a deadline and a number of directory entries, shared by everything it reads.</summary>
public sealed class WalkBudget(TimeSpan time, long entries, CancellationToken ct = default)
{
    private readonly long _deadline = Stopwatch.GetTimestamp() + (long)(time.TotalSeconds * Stopwatch.Frequency);
    private long _entries = entries;

    public CancellationToken Token { get; } = ct;

    /// <summary>Spends one entry; false once the time, the entries or the token are used up.</summary>
    public bool Spend()
    {
        if (Token.IsCancellationRequested) return false;
        if (--_entries < 0) return false;
        return Stopwatch.GetTimestamp() < _deadline;
    }

    public bool Exhausted => Token.IsCancellationRequested || _entries < 0 || Stopwatch.GetTimestamp() >= _deadline;
}

/// <summary>
/// One bounded walk under a folder through <see cref="IUserFiles"/>: totals bottom-up with an explicit stack (no recursion, so a
/// very deep tree cannot overflow it). Links and cloud folders are counted as such and never opened. When the budget runs
/// out every open folder is marked incomplete and still reported with what was counted.
/// </summary>
public static class FolderWalk
{
    /// <summary>Called for each entry at depth 1..recordDepth below the walked folder, with its final totals.</summary>
    public delegate void Record(FileEntry entry, int depth, FolderTotals totals);

    /// <param name="progress">Called now and then with the bytes and files counted so far (anywhere in the walk).</param>
    public static FolderTotals Walk(IUserFiles fs, string folder, WalkBudget budget, int recordDepth = 0, Record? record = null, Action<long, long>? progress = null)
    {
        var root = new FolderTotals();
        var stack = new Stack<Frame>();
        stack.Push(new Frame(null, root, Open(fs, folder, root), 0));
        long runningBytes = 0, runningFiles = 0, seen = 0;
        var stopped = false;
        while (stack.Count > 0)
        {
            var f = stack.Peek();
            FileEntry? e = null;
            if (!stopped)
            {
                if (!budget.Spend()) stopped = true;
                else
                {
                    try { if (f.Items.MoveNext()) e = f.Items.Current; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { f.Totals.Complete = false; }
                }
            }
            if (e is null)
            {
                if (stopped) f.Totals.Complete = false;
                stack.Pop();
                f.Items.Dispose();
                if (f.Entry is not null)
                {
                    f.Totals.Touch(f.Entry);
                    if (f.Depth <= recordDepth) record?.Invoke(f.Entry, f.Depth, f.Totals);
                }
                if (stack.Count > 0) stack.Peek().Totals.Merge(f.Totals);
                continue;
            }
            if (e.IsLegacyJunction) continue; // Windows' compatibility junctions: never followed, not the user's, not counted
            var depth = f.Depth + 1;
            if (e.Descends)
            {
                var t = new FolderTotals();
                stack.Push(new Frame(e, t, Open(fs, e.FullPath, t), depth));
                continue;
            }
            var own = new FolderTotals();
            if (e.IsFolder) own.AddSkipped(e); else own.AddFile(e);
            f.Totals.Merge(own);
            runningBytes += own.Bytes;
            runningFiles += own.Files;
            if (depth <= recordDepth) record?.Invoke(e, depth, own);
            if (progress is not null && ++seen % 512 == 0) progress(runningBytes, runningFiles);
        }
        progress?.Invoke(runningBytes, runningFiles);
        return root;
    }

    private static IEnumerator<FileEntry> Open(IUserFiles fs, string folder, FolderTotals totals)
    {
        try { return fs.List(folder).GetEnumerator(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            totals.Complete = false;
            return Enumerable.Empty<FileEntry>().GetEnumerator();
        }
    }

    private sealed record Frame(FileEntry? Entry, FolderTotals Totals, IEnumerator<FileEntry> Items, int Depth);
}
