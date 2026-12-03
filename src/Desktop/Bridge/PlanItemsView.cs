using System.Globalization;
using System.Text.Json.Nodes;

namespace OptimizationTool.Desktop.Bridge;

/// <summary>One item of a step's item list as the native approval shows it: the name (bold), where it is, and the facts line.</summary>
public sealed record PlanItemView(int N, string Name, string Where, string Meta);

/// <summary>
/// A step's item list (m9 §20.7, the design's RecycleBinChange and the brand README "Move to the Recycle Bin"): the total
/// line, every item, the left-out lines. Built only from the host's <c>itemList</c>, every string cleaned; more than 20
/// items refuses the view (the host makes such a plan too_large).
/// </summary>
public sealed record PlanItemsView(string Kind, string Total, IReadOnlyList<PlanItemView> Items, IReadOnlyList<string> LeftOut)
{
    public const int MaxItems = 20;
    /// <summary>The design's badge words (RecycleBinChange).</summary>
    public const string RecycleBadge = "Moves to the Recycle Bin";
    /// <summary>The design's left-out lines (RecycleBinChange, v92): "&lt;name&gt; · Left out: …".</summary>
    public const string LeftOutProtected = "Left out: protected place", LeftOutCloud = "Left out: kept in OneDrive or another cloud folder",
        LeftOutNoBin = "Left out: this drive has no Recycle Bin", LeftOutUnsafe = "Left out: Optimus can’t move it safely";
    /// <summary>The design's put-back lines (v92), here after the item's name.</summary>
    public const string NameTaken = "Couldn’t put back: something with the same name is there now. You can restore it from the Recycle Bin yourself.",
        BinEmptied = "Couldn’t put back: it’s no longer in the Recycle Bin.", FolderGone = "Couldn’t put back: the folder it came from no longer exists.";
    /// <summary>Needs a design: the put-back approval's heading and badge (the design words only the moving one).</summary>
    public static string PutBackTitle(int n) => $"Put {Count(n)} back from the Recycle Bin?";
    public const string PutBackBadge = "Puts back from the Recycle Bin";

    /// <summary>The design's heading: "Move 5 items to the Recycle Bin?".</summary>
    public static string RecycleTitle(int n) => $"Move {Count(n)} to the Recycle Bin?";

    public bool PutBack => Kind == "putBack";
    public string Title => PutBack ? PutBackTitle(Items.Count) : RecycleTitle(Items.Count);
    public string Badge => PutBack ? PutBackBadge : RecycleBadge;

    /// <summary>The view of a host itemList, or null when it is malformed or too long (the dialog then refuses the plan).</summary>
    public static PlanItemsView? From(JsonNode? node)
    {
        if (node is not JsonObject list || list["items"] is not JsonArray items || items.Count > MaxItems) return null;
        var views = new List<PlanItemView>();
        foreach (var i in items)
        {
            if (i is not JsonObject o || o["n"] is not JsonValue nv || !nv.TryGetValue<int>(out var n)) return null;
            var name = PlanView.Clean(Str(o["name"]), PlanView.MaxTitle);
            if (name.Length == 0) return null;
            views.Add(new PlanItemView(n, name, PlanView.Clean(Str(o["place"]), PlanView.MaxLine), Meta(o)));
        }
        var left = new List<string>();
        foreach (var l in (list["leftOut"] as JsonArray ?? []).OfType<JsonObject>().Take(MaxItems))
        {
            var name = PlanView.Clean(Str(l["name"]), PlanView.MaxTitle);
            var why = Str(l["reason"]) switch
            {
                "protected" => LeftOutProtected, "cloud" => LeftOutCloud, "noRecycleBin" => LeftOutNoBin,
                "nameTaken" => NameTaken, "binEmptied" => BinEmptied, "folderGone" => FolderGone, _ => LeftOutUnsafe,
            };
            if (name.Length > 0) left.Add(name + " · " + why);
        }
        var total = list["totalBytes"] is JsonValue tv && tv.TryGetValue<long>(out var bytes) ? bytes : 0;
        var kind = Str(list["kind"]) == "putBack" ? "putBack" : "recycle";
        return new PlanItemsView(kind, $"{Count(views.Count)} · {Size(total)}", views, left);
    }

    /// <summary>"size · N files · Changed 14 Mar 2024 · Last used 2 Apr 2024" (files for a folder; Last used only where known).</summary>
    private static string Meta(JsonObject o)
    {
        var parts = new List<string>();
        if (o["size"] is JsonValue sv && sv.TryGetValue<long>(out var size)) parts.Add(Size(size));
        if (o["files"] is JsonValue fv && fv.TryGetValue<int>(out var files)) parts.Add(files == 1 ? "1 file" : files.ToString("N0", CultureInfo.InvariantCulture) + " files");
        if (Date(o["changed"]) is { } changed) parts.Add("Changed " + changed);
        if (Date(o["used"]) is { } used) parts.Add("Last used " + used);
        return string.Join(" · ", parts);
    }

    private static string? Date(JsonNode? n) =>
        Str(n) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)
            ? d.ToLocalTime().ToString("d MMM yyyy", CultureInfo.InvariantCulture) : null;

    internal static string Size(long bytes)
    {
        const double Kb = 1024, Mb = Kb * 1024, Gb = Mb * 1024;
        var c = CultureInfo.InvariantCulture;
        return bytes >= Gb ? (bytes / Gb).ToString("0.#", c) + " GB" : bytes >= Mb ? (bytes / Mb).ToString("0.#", c) + " MB"
            : bytes >= Kb ? (bytes / Kb).ToString("0", c) + " KB" : bytes + " bytes";
    }

    private static string Count(int n) => n == 1 ? "1 item" : $"{n} items";
    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
