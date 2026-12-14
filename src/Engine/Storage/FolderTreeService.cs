using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using OptimizationTool.Transport.Logging;

namespace OptimizationTool.Engine.Storage;

/// <summary>
/// What a pending plan on a card would remove, by path identity (m9 §20.7: the tree marks those items). The files.recycle
/// action (built beside this) implements it: the full local paths of the items pinned in every plan bound to that card that
/// still waits for the user's decision. Called inside the tree's read transaction; compared after
/// <see cref="UserPlaces.Normalize"/>, case-insensitively.
/// </summary>
public interface IRemovalPlans
{
    IReadOnlyCollection<string> PendingPaths(Db db, string reportId, string cardId);
}

/// <summary>
/// m9 §20.7 storage.tree {reportId, cardId, node?} (desktop only, read-only): one level at a time under a storage card's
/// subject, biggest first, at most <see cref="MaxItems"/> rows and "N more". The subject is the storage.folders items the
/// card cites (an AI card), else the user's own folders on the drive the card's evidence names (the drive cards). A card with
/// neither, or a drive that holds none of the user's folders, has nothing to measure: state none, total null (never "0 bytes").
/// <para>Counting: a file's size is known from the listing; a folder's is counted in the background (one worker, the folder
/// asked for last first). Until it is done the row says counting with the bytes found so far, the level says counting and
/// <c>retryAfterMs</c>: the page asks for the same node again (re-poll; no event). Counts are kept 5 minutes.</para>
/// <para>Node IDs are opaque (an HMAC with a key made at start, bound to the report and the card) and only ever name an
/// item this service listed; a path from the page is never read. After a restart the IDs are unknown (-32602, field node):
/// the page starts again from the top.</para>
/// <para>Links and cloud items are shown as such and never opened or counted into.</para>
/// </summary>
public sealed class FolderTreeService(Store store, IUserFiles? files, TimeProvider time) : IAsyncDisposable
{
    public const int MaxItems = 25, RetryAfterMs = 1000;

    /// <summary>A level's measurement state (storage-tree.schema.json result.state).</summary>
    public const string StateNone = "none", StateCounting = "counting", StatePartial = "partial", StateComplete = "complete";
    public static readonly TimeSpan CountTime = TimeSpan.FromSeconds(30), KeepCounts = TimeSpan.FromMinutes(5);
    public const long CountEntries = 2_000_000;
    private const int MaxNodes = 20_000, MaxSizes = 50_000, CacheDepth = 3;

    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly ConcurrentDictionary<string, NodeRef> _nodes = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly Dictionary<string, SizeEntry> _sizes = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _queue = new();
    private readonly CancellationTokenSource _stop = new();
    private Task? _worker;

    /// <summary>The pending plans' items (files.recycle); null marks nothing.</summary>
    public IRemovalPlans? Removals { get; set; }

    /// <summary>Test seam: the count of one folder (the product walks it through <see cref="FolderWalk"/>).</summary>
    internal TimeSpan CountBudget { get; init; } = CountTime;

    public JsonNode Get(JsonObject p)
    {
        if (p.Select(kv => kv.Key).FirstOrDefault(k => k is not ("reportId" or "cardId" or "node")) is { } extra)
            throw RpcError.Params(extra, $"Unknown parameter {extra}.");
        var reportId = P.Req(p, "reportId", 64);
        var cardId = P.Req(p, "cardId", 64);
        var node = P.Str(p, "node", required: false, maxLength: 64);
        if (files is null) throw RpcError.State("unavailable", "The folder tree is not available in this version.");

        var (roots, removals) = store.Read(db => Subject(db, reportId, cardId));
        IReadOnlyList<(FileEntry Entry, string Name)> level;
        if (node is null)
        {
            level = roots.Select(r => (Entry: files.Stat(r.Path), r.Name)).Where(x => x.Entry is not null).Select(x => (x.Entry!, x.Name)).ToList();
        }
        else
        {
            if (!_nodes.TryGetValue(node, out var at) || at.ReportId != reportId || at.CardId != cardId
                || !roots.Any(r => string.Equals(at.Path, r.Path, StringComparison.OrdinalIgnoreCase) || UserPlaces.Inside(at.Path, r.Path)))
                throw RpcError.Params("node", "Unknown node.");
            var self = files.Stat(at.Path);
            if (self is null)
            {
                AppLog.Current.Warn($"storage: tree refused reason=node_gone node={node}", ErrorSites.StorageTreeRefused);
                throw RpcError.State("node_gone", "That folder is no longer there.");
            }
            if (!self.Descends) throw RpcError.State("node_not_folder", "That item can't be opened.");
            try { level = files.List(at.Path).Where(e => !e.IsLegacyJunction).Select(e => (e, e.Name)).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Current.Warn($"storage: tree refused reason=unreadable node={node} ex={ex.GetType().Name} hr=0x{ex.HResult:X8}", ErrorSites.StorageTreeRefused);
                throw RpcError.State("unreadable", "That folder can't be read.");
            }
        }
        return Level(reportId, cardId, node, level, removals);
    }

    private JsonObject Level(string reportId, string cardId, string? node, IReadOnlyList<(FileEntry Entry, string Name)> level, HashSet<string> removals)
    {
        var rows = new List<(JsonObject Row, long? Bytes, bool Counting)>();
        foreach (var (e, name) in level)
        {
            string path;
            try { path = UserPlaces.Normalize(e.FullPath); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            var id = NodeId(reportId, cardId, path);
            if (_nodes.Count >= MaxNodes)
            {
                AppLog.Current.Warn($"storage: node table full, cleared nodes={_nodes.Count} max={MaxNodes}", ErrorSites.StorageNodesCleared);
                _nodes.Clear();
            }
            _nodes[id] = new NodeRef(reportId, cardId, path);
            long? bytes;
            long? count = null;
            var busy = false;
            var atLeast = false;
            if (!e.IsFolder) bytes = e.DataLocal && !e.IsLink ? Math.Max(0, e.Length) : 0;
            else if (!e.Descends) bytes = null;
            else
            {
                var s = Size(path);
                bytes = s.Bytes;
                count = s.Files;
                busy = !s.Done;
                atLeast = s.Done && !s.Complete;
            }
            rows.Add((new JsonObject
            {
                ["id"] = id, ["name"] = name, ["kind"] = e.IsFolder ? "folder" : "file", ["bytes"] = bytes, ["files"] = e.IsFolder ? count : null,
                ["counting"] = busy, ["atLeast"] = atLeast, ["remove"] = removals.Contains(path),
                ["expandable"] = e.Descends, ["cloud"] = e.IsCloud, ["link"] = e.IsLink,
            }, bytes, busy));
        }
        var ordered = rows.OrderByDescending(r => r.Bytes ?? -1).ThenBy(r => r.Row.Text("name"), StringComparer.OrdinalIgnoreCase).ToList();
        var shown = ordered.Take(MaxItems).ToList();
        var rest = ordered.Skip(MaxItems).ToList();
        var counting = ordered.Any(r => r.Counting);
        // One measurement for the level, said once: nothing to measure (the card's own level has no folders: the drive holds
        // none of the user's folders, or the card is not about folders or a drive), still counting, a lower bound, or complete.
        // total is null whenever no figure is known yet (nothing to measure, or counting has found nothing so far): never a
        // placeholder 0.
        var state = node is null && ordered.Count == 0 ? StateNone
            : counting ? StateCounting
            : ordered.Any(r => r.Row["atLeast"]?.GetValue<bool>() == true) ? StatePartial : StateComplete;
        var known = ordered.Where(r => r.Bytes is not null).ToList();
        long? total = state == StateNone || (counting && known.Sum(r => r.Bytes!.Value) == 0) ? null : known.Sum(r => r.Bytes!.Value);
        var result = new JsonObject
        {
            ["reportId"] = reportId, ["cardId"] = cardId, ["node"] = node, ["state"] = state,
            ["total"] = total, ["counting"] = counting,
            ["items"] = new JsonArray([.. shown.Select(r => (JsonNode?)r.Row)]),
            ["more"] = rest.Count == 0 ? null : new JsonObject { ["count"] = rest.Count, ["bytes"] = rest.Sum(r => r.Bytes ?? 0) },
        };
        if (counting) result["retryAfterMs"] = RetryAfterMs;
        return result;
    }

    // ---------------------------------------------------------------- the card's subject

    private sealed record Root(string Path, string Name);

    private (IReadOnlyList<Root> Roots, HashSet<string> Removals) Subject(Db db, string reportId, string cardId)
    {
        var report = ReportService.Load(db, reportId); // -32001 for an unknown report
        var state = db.Scalar("SELECT state FROM followups WHERE report_id = $r", ("$r", reportId)) as string;
        var card = state is null ? null : (Json.Parse(state)?["cards"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(c => c.Text("id") == cardId);
        if (card is null) throw RpcError.NotFound("card", cardId);
        if (card.Text("category") != "storage") throw RpcError.State("not_storage_card", "Only storage cards have a folder tree.");

        var evidenceIds = Json.Strings(card["evidenceIds"]);
        var roots = new List<Root>();
        foreach (var id in evidenceIds.Distinct(StringComparer.Ordinal))
        {
            var body = db.Query("SELECT body FROM agent_evidence WHERE evidence_id = $e AND collector_id = $c",
                r => Json.Parse(r.GetString(0)) as JsonObject, ("$e", id), ("$c", UserFoldersCollector.CollectorId)).FirstOrDefault();
            if (body?["value"] is not JsonObject v || v["path"] is not JsonValue pv || !pv.TryGetValue<string>(out var path)) continue;
            if (!body.Text("subject").StartsWith("folders.item.", StringComparison.Ordinal)) continue;
            var leaf = System.IO.Path.GetFileName(path);
            if (leaf.Length > 0) roots.Add(new Root(path, leaf));
        }
        // A drive card: the user's own folders on the drive its evidence names. A storage card that cites neither folders nor a
        // drive (the large-apps card cites installed apps) has no subject here: its own figures are the publisher-reported sizes
        // in its text, and counting the system drive's folders under it would show an unrelated, contradicting total.
        if (roots.Count == 0 && DriveOf(report, evidenceIds) is { } letter)
        {
            foreach (var place in files!.Places().Where(pl => Array.IndexOf(UserPlaces.All, pl.Place) >= 0).GroupBy(pl => pl.Place).Select(g => g.First())
                         .OrderBy(pl => Array.IndexOf(UserPlaces.All, pl.Place)))
            {
                string path;
                try { path = UserPlaces.Normalize(place.Path); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
                if (UserPlaces.DriveLetter(path) == letter) roots.Add(new Root(path, UserPlaces.Label(place.Place)));
            }
        }
        var removals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Removals?.PendingPaths(db, reportId, cardId) ?? [])
        {
            try { removals.Add(UserPlaces.Normalize(path)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        return (roots, removals);
    }

    /// <summary>
    /// The drive letter a drive card's evidence names: a volume fact (subject volume.&lt;letter&gt;, value.letter), or null when
    /// the card cites no drive. The system drive's volume fact names the system drive's letter like any other.
    /// </summary>
    internal static string? DriveOf(JsonObject report, IReadOnlyCollection<string> evidenceIds)
    {
        foreach (var e in (report["evidence"] as JsonArray ?? []).OfType<JsonObject>().Where(e => evidenceIds.Contains(e.Text("id"))))
        {
            if (e["value"]?["letter"] is JsonValue l && l.TryGetValue<string>(out var s) && s is { Length: 1 } && char.IsAsciiLetter(s[0]))
                return s.ToUpperInvariant();
            if (e["subject"] is JsonValue sv && sv.TryGetValue<string>(out var subject)
                && subject.Length == "volume.x".Length && subject.StartsWith("volume.", StringComparison.Ordinal) && char.IsAsciiLetter(subject[^1]))
                return char.ToUpperInvariant(subject[^1]).ToString();
        }
        return null;
    }

    private string NodeId(string reportId, string cardId, string path) =>
        "nd-" + Convert.ToHexStringLower(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(reportId + "\0" + cardId + "\0" + path.ToLowerInvariant())))[..20];

    private sealed record NodeRef(string ReportId, string CardId, string Path);

    // ---------------------------------------------------------------- background counting

    private sealed class SizeEntry
    {
        public long Bytes, Files;
        public bool Done, Complete;
        public DateTimeOffset At;
    }

    private readonly record struct SizeView(long? Bytes, long? Files, bool Done, bool Complete);

    /// <summary>The folder's size now: done, or counting with what was found so far (the folder is queued, asked-for-last first).</summary>
    private SizeView Size(string path)
    {
        var key = path.ToLowerInvariant();
        lock (_gate)
        {
            if (_sizes.TryGetValue(key, out var s) && s.Done && time.GetUtcNow() - s.At < KeepCounts)
                return new(s.Bytes, s.Files, true, s.Complete);
            if (s is null || s.Done)
            {
                if (_sizes.Count >= MaxSizes) { foreach (var k in _sizes.Where(kv => kv.Value.Done).Select(kv => kv.Key).ToList()) _sizes.Remove(k); }
                _sizes[key] = s = new SizeEntry { At = time.GetUtcNow() };
            }
            var queued = _queue.Find(path);
            if (queued is not null) _queue.Remove(queued);
            if (!_stop.IsCancellationRequested) _queue.AddFirst(path);
            _worker ??= Task.Run(CountLoop);
            return new(s.Bytes > 0 ? s.Bytes : null, s.Files > 0 ? s.Files : null, false, false);
        }
    }

    private void CountLoop()
    {
        while (true)
        {
            string path;
            SizeEntry entry;
            lock (_gate)
            {
                if (_queue.First is not { } first || _stop.IsCancellationRequested) { _worker = null; return; }
                path = first.Value;
                _queue.RemoveFirst();
                if (!_sizes.TryGetValue(path.ToLowerInvariant(), out entry!) || entry.Done) continue;
            }
            FolderTotals totals;
            var budget = new WalkBudget(CountBudget, CountEntries, _stop.Token);
            var counting = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                totals = FolderWalk.Walk(files!, path, budget, CacheDepth,
                    (e, depth, t) => { if (e.Descends && t.Complete) Remember(e.FullPath, t); },
                    (bytes, count) => { lock (_gate) { entry.Bytes = bytes; entry.Files = count; } });
                // Not complete: the bound (time or entries) was reached, or a folder inside could not be read. Stopping is not a failure.
                if (!totals.Complete && !_stop.IsCancellationRequested)
                    AppLog.Current.Warn($"storage: count stopped early reason={(budget.Exhausted ? "bound" : "unreadable")} bytes={totals.Bytes} files={totals.Files} ms={counting.ElapsedMilliseconds}",
                        ErrorSites.StorageCountStopped);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                AppLog.Current.Warn($"storage: count failed reason={ex.GetType().Name} ms={counting.ElapsedMilliseconds}", ErrorSites.StorageCountStopped);
                totals = new FolderTotals { Complete = false };
            }
            lock (_gate)
            {
                entry.Bytes = totals.Bytes;
                entry.Files = totals.Files;
                entry.Complete = totals.Complete;
                entry.Done = !_stop.IsCancellationRequested || totals.Complete;
                entry.At = time.GetUtcNow();
            }
        }
    }

    /// <summary>A folder inside the one being counted, counted in full on the way: kept, so opening it is instant.</summary>
    private void Remember(string fullPath, FolderTotals t)
    {
        string key;
        try { key = UserPlaces.Normalize(fullPath).ToLowerInvariant(); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return; }
        lock (_gate)
        {
            if (_sizes.Count >= MaxSizes) return;
            if (_sizes.TryGetValue(key, out var s) && !s.Done)
            {
                s.Bytes = t.Bytes; s.Files = t.Files; s.Complete = true; s.Done = true; s.At = time.GetUtcNow();
                return;
            }
            _sizes[key] = new SizeEntry { Bytes = t.Bytes, Files = t.Files, Complete = true, Done = true, At = time.GetUtcNow() };
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        Task? worker;
        lock (_gate) worker = _worker;
        if (worker is not null) await worker.ConfigureAwait(false);
        _stop.Dispose();
    }
}
