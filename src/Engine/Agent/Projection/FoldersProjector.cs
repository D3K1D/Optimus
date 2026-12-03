using System.Text.Json.Nodes;
using OptimizationTool.Engine.Storage;

namespace OptimizationTool.Engine.Agent;

/// <summary>
/// m9 §20.7: user.folders (the storage.folders check). Shared per item: the place class, how deep, folder or file, a type
/// class, the size in MiB, the file count, last changed and (where Windows records it) last used as dates, whether it is a
/// cloud item or a link and whether the figures are a lower bound. The name is the item's alias ("Folder C", "File B"),
/// or with shared names the leaf name the collector kept (already through the never-store rules and the identity filter),
/// marked untrusted. The real path, the alias key and the stored display never leave.
/// </summary>
internal sealed class FoldersProjector : Projector
{
    public override IReadOnlyCollection<string> CollectorIds { get; } = [UserFoldersCollector.CollectorId];
    public override string Source(string collectorId) => "Your own folders";

    public override Mapped? Map(string collectorId, string subject, JsonObject v, Out o)
    {
        if (subject == "folders.summary")
        {
            o.Int("places", v["places"], 0, 16);
            var complete = o.Bool("complete", v["complete"]);
            var items = o.Int("items", v["items"], 0, UserFoldersCollector.MaxItems) ?? 0;
            o.Int("candidates", v["candidates"], 0, 10_000_000);
            o.Int("maxDepth", v["maxDepth"], 1, 8);
            o.Bool("lastUsedRecorded", v["lastUsedRecorded"]);
            if (complete is null) return null;
            return new(subject, complete == true
                ? $"The user's own folders were read in full; the {Say.N(items)} biggest items are listed."
                : $"The user's own folders were read in part (a time or size bound, or no access); the {Say.N(items)} biggest items found are listed.");
        }
        if (subject.StartsWith("folders.summary.", StringComparison.Ordinal))
        {
            var place = o.Enum("place", v["place"], UserPlaces.All);
            if (place is null || subject != "folders.summary." + place) return null;
            if (v["drive"] is not null) Drive(v["drive"], o);
            var found = o.Bool("found", v["found"]);
            if (found != true) return new(subject, $"{UserPlaces.Label(place)} was not found.");
            var cloud = o.Bool("cloud", v["cloud"]) == true;
            var link = o.Bool("link", v["link"]) == true;
            var complete = o.Bool("complete", v["complete"]);
            if (cloud || link) return new(subject, $"{UserPlaces.Label(place)} is {(cloud ? "a cloud folder" : "a link")} and was not opened.");
            var mib = o.Mib("sizeMiB", v["bytes"]);
            var files = o.Int("files", v["files"], 0, long.MaxValue);
            o.Int("cloudItems", v["cloudItems"], 0, int.MaxValue);
            o.Int("links", v["links"], 0, int.MaxValue);
            if (mib is null) return null;
            return new(subject, $"{UserPlaces.Label(place)} holds {Size(mib.Value)}{(files is not null ? $" in {Say.Plural(files.Value, "file", "files")}" : "")}{(complete == false ? " (at least)" : "")}.");
        }
        if (!subject.StartsWith("folders.item.", StringComparison.Ordinal) || subject.Length > "folders.item.".Length + 3) return null;
        var p = o.Enum("place", v["place"], UserPlaces.All);
        var depth = o.Int("depth", v["depth"], 1, UserFoldersCollector.MaxDepth);
        var kind = o.Enum("kind", v["kind"], "folder", "file");
        if (p is null || depth is null || kind is null) return null;
        o.Enum("typeClass", v["typeClass"], FileTypes.All);
        var size = o.Mib("sizeMiB", v["bytes"]);
        var count = kind == "folder" && v["files"] is not null ? o.Int("files", v["files"], 0, long.MaxValue) : null;
        var changed = v["lastWrite"] is null ? null : o.Date("lastChanged", v["lastWrite"]);
        if (v["lastAccess"] is not null) o.Date("lastUsed", v["lastAccess"]);
        var isCloud = o.Bool("cloud", v["cloud"]) == true;
        var isLink = o.Bool("link", v["link"]) == true;
        var atLeast = o.Bool("atLeast", v["atLeast"]) == true;

        // The alias is keyed by the item (its path's hash), so two items with the same leaf name never share one.
        var aliasKind = kind == "folder" ? "folder" : "file";
        var key = Read.Str(v["aliasKey"]);
        if (key is null) return null;
        var label = AliasMap.Canonical(aliasKind, o.Aliases.Alias(aliasKind, key));
        if (o.Share.Names && Read.Str(v["name"]) is { } kept && Sanitize.Name(Sanitize.Fold(kept)) is { } clean && clean == Sanitize.Fold(kept))
        {
            o.V["name"] = clean;
            o.MarkUntrusted("name");
            label = clean;
        }
        else o.V["name"] = label;

        var where = depth == 1 ? $"in {UserPlaces.Label(p)}" : $"in {UserPlaces.Label(p)}, {Say.N(depth.Value)} levels down";
        var what = isCloud ? " (a cloud item, not opened)" : isLink ? " (a link, not opened)" : "";
        var figures = size is null ? "" : $": {(atLeast ? "at least " : "")}{Size(size.Value)}{(count is not null ? $" in {Say.Plural(count.Value, "file", "files")}" : "")}";
        var when = changed is not null ? $", last changed {changed}" : "";
        return new(subject, $"{label} {where}{what}{figures}{when}.");
    }

    private static void Drive(JsonNode? n, Out o)
    {
        if (Read.Str(n) is { Length: 1 } d && char.IsAsciiLetterUpper(d[0])) o.V["drive"] = d; else o.Dropped(n);
    }

    private static string Size(double mib) => mib >= 1024 ? $"{Say.N(Math.Round(mib / 1024, 1))} GiB" : $"{Say.N(mib)} MiB";
}
