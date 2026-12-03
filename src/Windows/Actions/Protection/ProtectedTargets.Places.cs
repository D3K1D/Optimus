namespace OptimizationTool.Windows.Actions.Protection;

/// <summary>
/// The places on this PC as Windows names them for the current user (m9 §20.12 "Protected"), each already fully normalised
/// (the final path, as <c>GetFinalPathNameByHandle</c> gives it). <see cref="Allowed"/>: the six known folders and the
/// temporary folder (keys <see cref="ProtectedTargets.PlaceKeys"/>); <see cref="Refused"/>: Windows, the program folders,
/// ProgramData, AppData (roaming and local) and the profile root, by key. <see cref="Names"/> (m9 §20.7): the known folders' names as
/// Windows shows them in the user's language ("Downloads", "Téléchargements"), by key; a key without one uses the English name.
/// </summary>
public sealed record KnownPlaces(IReadOnlyList<KeyValuePair<string, string>> Allowed, IReadOnlyList<KeyValuePair<string, string>> Refused,
    IReadOnlyDictionary<string, string>? Names = null);

/// <summary>
/// What <see cref="ProtectedTargets.FilePlace"/> found: refused (<see cref="Refused"/> set), or allowed inside the known folder
/// <see cref="FolderKey"/> at <see cref="FolderPath"/>, with the folders between it and the item (<see cref="Parts"/>, the
/// item's own name not included).
/// </summary>
public sealed record PlaceCheck(Protection? Refused, string? FolderKey, string? FolderPath, IReadOnlyList<string> Parts)
{
    public bool Allowed => Refused is null;
}

public static partial class ProtectedTargets
{
    /// <summary>The allowed places, in display order: the six known folders, then the temporary folder.</summary>
    public static readonly IReadOnlyList<string> PlaceKeys = ["downloads", "desktop", "documents", "pictures", "videos", "music", "temp"];

    /// <summary>The refused roots a known folder may sit inside: the profile (always), local AppData (only the temporary folder).</summary>
    public const string ProfileKey = "profile", LocalAppDataKey = "localappdata";

    /// <summary>Folder names refused wherever they are (the bin's own store and the volume's system folder).</summary>
    private static readonly string[] RefusedNames = ["$recycle.bin", "system volume information"];

    /// <summary>One sentence for a refused place (the plan's left-out reason carries the design's words).</summary>
    public const string PlaceReason = "Optimus only removes things inside your own folders and temporary files.";

    /// <summary>
    /// m9 §20.7, §20.12 (decision e): an item may be moved to the Recycle Bin only when it is strictly inside one of the user's six
    /// known folders or the temporary folder; the known folder itself never. Everything else is protected: Windows, the
    /// program folders, ProgramData, AppData (outside the temporary folder), the profile root, other profiles, any
    /// <c>$Recycle.Bin</c> or <c>System Volume Information</c>. <paramref name="normalizedPath"/> must already be the item's final
    /// path; the comparison is on fully normalised paths (case folded, <c>\\?\</c> and trailing separators removed), never on
    /// the raw string a caller gave. A known folder redirected inside a refused root (for example into Windows) allows nothing.
    /// </summary>
    public static PlaceCheck FilePlace(string? normalizedPath, KnownPlaces places)
    {
        static PlaceCheck No() => new(new Protection(Protection.ProtectedCode, PlaceReason), null, null, []);
        var path = NormalPlace(normalizedPath);
        if (path is null) return No();
        var parts = path.Split('\\');
        if (parts.Any(p => RefusedNames.Contains(p, StringComparer.OrdinalIgnoreCase))) return No();

        string? key = null, root = null;
        foreach (var (k, raw) in places.Allowed)
        {
            if (NormalPlace(raw) is not { } a) continue;
            if (string.Equals(path, a, StringComparison.OrdinalIgnoreCase)) return No(); // the known folder itself
            if (Inside(path, a) && (root is null || a.Length > root.Length)) (key, root) = (k, a);
        }
        if (key is null || root is null) return No();

        foreach (var (k, raw) in places.Refused)
        {
            if (NormalPlace(raw) is not { } r) continue;
            var holdsItem = string.Equals(path, r, StringComparison.OrdinalIgnoreCase) || Inside(path, r);
            if (!holdsItem) continue;
            // A refused root inside the known folder, or one the known folder sits in (except the profile, and local AppData
            // for the temporary folder), refuses the item.
            var holdsRoot = string.Equals(root, r, StringComparison.OrdinalIgnoreCase) || Inside(root, r);
            if (!holdsRoot) return No();
            var fine = k == ProfileKey || (k == LocalAppDataKey && key == "temp");
            if (!fine) return No();
        }
        var between = path[root.TrimEnd('\\').Length..].TrimStart('\\').Split('\\');
        return new PlaceCheck(null, key, root, between[..^1]);
    }

    /// <summary>A fully qualified local path folded for comparison, or null (UNC, device, relative, dot segments, empty parts).</summary>
    internal static string? NormalPlace(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Any(char.IsControl)) return null;
        var p = raw.Replace('/', '\\');
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) p = p[4..];
        if (p.StartsWith(@"\\", StringComparison.Ordinal) || p.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase)) return null;
        if (p.Length < 3 || !char.IsAsciiLetter(p[0]) || p[1] != ':' || p[2] != '\\') return null;
        p = p.TrimEnd('\\');
        if (p.Length == 2) return p.ToUpperInvariant() + "\\"; // a drive root
        var segments = p[3..].Split('\\');
        if (segments.Any(s => s.Length == 0 || s == "." || s == ".." || s.EndsWith(' ') || s.EndsWith('.'))) return null;
        return char.ToUpperInvariant(p[0]) + p[1..];
    }

    private static bool Inside(string path, string root) =>
        path.Length > root.Length + (root.EndsWith('\\') ? 0 : 1)
        && path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
        && (root.EndsWith('\\') || path[root.Length] == '\\');
}
