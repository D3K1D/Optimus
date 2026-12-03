using System.Globalization;
using System.Text.Json.Nodes;
using OptimizationTool.Engine.Agent;
using OptimizationTool.Transport.Logging;

namespace OptimizationTool.Engine.Storage;

/// <summary>
/// m9 §20.7: the storage.folders check as a collector (<c>user.folders</c>). It is never part of a scan (no module
/// registers it): it runs only when an AI asks for the check, so its evidence lives only in that task. The user's own folders
/// and the temporary folder are walked within a time and entry budget; the biggest items at one or two levels below a place
/// are kept, biggest first.
/// <para>Each item's value keeps its real path (<c>path</c>) for the host only: a targetRef resolves to it, and the
/// projector (<see cref="FoldersProjector"/>) never shares it. The leaf name is kept only when it passes the never-store
/// rules and the identity filter (<c>name</c>, else null); it leaves only when the task shares names, else an alias.</para>
/// </summary>
public sealed class UserFoldersCollector(IUserFiles files, Func<IReadOnlyList<LocalIdentity>> identities) : ICollector
{
    public const string CollectorId = "user.folders";

    /// <summary>The design's name and line for the check (Design System Version 90).</summary>
    public const string Label = "Biggest folders and files", Summary = "The biggest folders and files in your own folders.";

    /// <summary>Bounds: the walk's time and entries in all, the depth items are taken from, and how many items are kept.</summary>
    public static readonly TimeSpan WalkTime = TimeSpan.FromSeconds(6);
    public const long MaxEntries = 300_000;
    public const int MaxDepth = 2, MaxItems = 40, MaxNameLength = 120;

    public string Id => CollectorId;
    public string Version => "1";
    public string Category => "storage";
    public TimeSpan Timeout => TimeSpan.FromSeconds(10);
    string ICollector.Label => Label;

    public Task<CollectorResult> CollectAsync(CancellationToken ct) => Task.Run(() => Collect(ct), ct);

    /// <summary>The time budget for a test (the product always uses <see cref="WalkTime"/>).</summary>
    public TimeSpan Budget { get; init; } = WalkTime;

    private CollectorResult Collect(CancellationToken ct)
    {
        var ids = IdentityFilter.Prepare(identities());
        var places = files.Places().Where(p => Array.IndexOf(UserPlaces.All, p.Place) >= 0)
            .GroupBy(p => p.Place).Select(g => g.First()).OrderBy(p => Array.IndexOf(UserPlaces.All, p.Place)).ToList();
        var facts = new List<Fact>();
        var candidates = new List<(string Place, int Depth, FileEntry Entry, FolderTotals Totals)>();
        var complete = true;
        var partialPlaces = 0;
        var started = DateTime.UtcNow;
        var placeFacts = new List<Fact>();
        for (var i = 0; i < places.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var place = places[i];
            var root = files.Stat(place.Path);
            var value = new JsonObject { ["place"] = place.Place, ["drive"] = UserPlaces.DriveLetter(place.Path) };
            if (root is null || !root.IsFolder)
            {
                value["found"] = false;
                placeFacts.Add(new Fact($"folders.summary.{place.Place}", "Your own folders", "measured", value, $"{UserPlaces.Label(place.Place)} was not found.", null, "public"));
                continue;
            }
            value["found"] = true;
            value["cloud"] = root.IsCloud;
            value["link"] = root.IsLink;
            if (!root.Descends)
            {
                value["complete"] = false;
                placeFacts.Add(new Fact($"folders.summary.{place.Place}", "Your own folders", "measured", value,
                    $"{UserPlaces.Label(place.Place)} is {(root.IsCloud ? "a cloud folder" : "a link")} and was not opened.", null, "public"));
                continue;
            }
            // Each place gets its share of what is left, so one big folder cannot starve the others.
            var left = Budget - (DateTime.UtcNow - started);
            var share = left > TimeSpan.Zero ? left / (places.Count - i) : TimeSpan.Zero;
            var budget = new WalkBudget(share, MaxEntries / places.Count, ct);
            var placeName = place.Place;
            var totals = FolderWalk.Walk(files, place.Path, budget, MaxDepth, (e, depth, t) => candidates.Add((placeName, depth, e, t)));
            complete &= totals.Complete;
            if (!totals.Complete) partialPlaces++;
            value["bytes"] = totals.Bytes;
            value["files"] = totals.Files;
            value["complete"] = totals.Complete;
            value["cloudItems"] = totals.CloudItems;
            value["links"] = totals.Links;
            placeFacts.Add(new Fact($"folders.summary.{place.Place}", "Your own folders", "measured", value,
                $"{UserPlaces.Label(place.Place)} holds {Bytes(totals.Bytes)} in {totals.Files.ToString(CultureInfo.InvariantCulture)} files{(totals.Complete ? "" : " (at least)")}.", null, "public"));
        }

        var kept = candidates.OrderByDescending(c => c.Totals.Bytes).ThenBy(c => c.Depth).ThenBy(c => c.Entry.FullPath, StringComparer.OrdinalIgnoreCase)
            .Take(MaxItems).ToList();
        facts.Add(new Fact("folders.summary", "Your own folders", "measured", new JsonObject
        {
            ["places"] = places.Count, ["complete"] = complete, ["items"] = kept.Count, ["candidates"] = candidates.Count,
            ["maxDepth"] = MaxDepth, ["lastUsedRecorded"] = files.LastAccessRecorded,
        }, complete ? $"Read the user's own folders in full; the {kept.Count} biggest items are listed." : $"Read the user's own folders in part; the {kept.Count} biggest items found are listed.", null, "public"));
        facts.AddRange(placeFacts);
        for (var n = 0; n < kept.Count; n++)
        {
            var (place, depth, e, t) = kept[n];
            var path = UserPlaces.Normalize(e.FullPath);
            var value = new JsonObject
            {
                ["place"] = place, ["depth"] = depth, ["kind"] = e.IsFolder ? "folder" : "file",
                ["typeClass"] = e.IsFolder ? t.TypeClass() : FileTypes.Of(e.Name),
                ["bytes"] = t.Bytes, ["files"] = e.IsFolder ? t.Files : null,
                ["lastWrite"] = Iso(t.LastWriteUtc), ["lastAccess"] = files.LastAccessRecorded ? Hour(t.LastAccessUtc) : null,
                ["cloud"] = e.IsCloud, ["link"] = e.IsLink, ["atLeast"] = !t.Complete,
                ["name"] = ShareableName(e.Name, ids),
                ["aliasKey"] = Ids.Hash16("folders", path.ToLowerInvariant()),
                ["path"] = path, // local only: what a targetRef resolves to; never projected
            };
            facts.Add(new Fact($"folders.item.{n + 1:00}", "Your own folders", "measured", value,
                $"A {(e.IsFolder ? "folder" : "file")} in {UserPlaces.Label(place)}: {Bytes(t.Bytes)}.", null, "public"));
        }
        var status = complete ? "complete" : "partial";
        if (!complete)
            AppLog.Current.Warn(string.Create(CultureInfo.InvariantCulture,
                $"storage: folders read partial places={places.Count} partial={partialPlaces} items={kept.Count} candidates={candidates.Count} ms={(long)(DateTime.UtcNow - started).TotalMilliseconds}"),
                ErrorSites.StorageFoldersPartial);
        return new CollectorResult(facts, new CoverageReceipt(status, facts.Count, complete ? null : "Some folders were not read in full (time or size bound, or no access)."));
    }

    /// <summary>The leaf name when it may be kept at all (never-store rules, this PC's names, no separators, short); else null.</summary>
    public static string? ShareableName(string? name, IReadOnlyList<LocalIdentity> identities)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxNameLength || name.IndexOfAny(['\\', '/', ':']) >= 0) return null;
        if (NeverStore.RejectsName(name) || IdentityFilter.Contains(name, identities)) return null;
        return name;
    }

    private static string? Iso(DateTime utc) =>
        utc.Year < 1980 ? null : DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>
    /// Last access cut to the hour, never finer: Windows writes it lazily, up to about an hour late, and a virus scan or the
    /// indexer can touch it too (second-delivery answers E3-1). The projection then shares only the date.
    /// </summary>
    internal static string? Hour(DateTime utc) => Iso(new DateTime(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, DateTimeKind.Utc));

    internal static string Bytes(long bytes) => bytes >= 1L << 30
        ? (bytes / (double)(1L << 30)).ToString("0.#", CultureInfo.InvariantCulture) + " GiB"
        : (bytes / (double)(1L << 20)).ToString("0.#", CultureInfo.InvariantCulture) + " MiB";
}
