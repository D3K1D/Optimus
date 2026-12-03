using System.Text;
using OptimizationTool.Engine.Actions.Scripts;

namespace OptimizationTool.Engine.Commands;

/// <summary>What a placeholder stands for.</summary>
public enum PlaceholderKind
{
    /// <summary>A per-user folder: <c>%USERPROFILE%</c>, <c>%LOCALAPPDATA%</c>, <c>%APPDATA%</c>.</summary>
    Folder,
    /// <summary>A user name: <c>&lt;user&gt;</c>, <c>&lt;user2&gt;</c>, …</summary>
    User,
    /// <summary>A PC name: <c>&lt;pc&gt;</c>, <c>&lt;pc2&gt;</c>, …</summary>
    Pc,
    /// <summary>A domain name: <c>&lt;domain&gt;</c>, <c>&lt;domain2&gt;</c>, …</summary>
    Domain,
}

/// <summary>
/// One placeholder and the real value it stands for. <paramref name="InOutput"/>: the filter replaces the value in output
/// (false for a name too short or too common to hide, see <see cref="PlaceholderMap"/>; such an entry still expands if the
/// AI writes it). <paramref name="Compound"/>: the value is also replaced inside a longer word (see
/// <see cref="CommandOutputFilter"/>).
/// </summary>
public sealed record PlaceholderEntry(string Placeholder, string Value, PlaceholderKind Kind, bool InOutput, bool Compound)
{
    /// <summary>The value as the filter matches it: NFKC (full-width and compatibility forms folded).</summary>
    internal string Match { get; } = Nfkc(Value);

    internal static string Nfkc(string s)
    {
        try { return s.Normalize(NormalizationForm.FormKC); }
        catch (ArgumentException) { return s; }
    }
}

/// <summary>
/// The two-way map between this PC's names and the placeholders the AI sees (§21.11 item 3). Built once per task from the
/// same identity the script scrub uses (<see cref="ScrubIdentity"/>).
/// <para>The rules:</para>
/// <list type="bullet">
/// <item><b>Folders.</b> The profile folder is <c>%USERPROFILE%</c>; its <c>AppData\Local</c> and <c>AppData\Roaming</c>
/// are <c>%LOCALAPPDATA%</c> and <c>%APPDATA%</c> (the Windows defaults; nothing else is derived, so <c>Temp</c> shows as
/// <c>%LOCALAPPDATA%\Temp</c>). A folder of 3 characters or fewer (a drive root) is ignored. Only the first profile path is
/// used; a name inside any other path is still caught by the name rules.</item>
/// <item><b>Names.</b> Each distinct user, PC and domain name gets its own placeholder, numbered from the second one of a kind
/// (<c>&lt;user&gt;</c>, <c>&lt;user2&gt;</c>): the account name and a different profile folder leaf (<c>jamie_000</c>) are
/// both users, and an expansion is never a choice between two values. Names are compared NFKC and case-insensitively; a
/// name equal to one already listed (users first, then PCs, then domains) is not listed again, so a local account's
/// "domain" (the PC name) is the PC.</item>
/// <item><b>Short names</b> (fewer than 3 letters or digits, such as <c>Al</c> or <c>JD</c>) are not replaced in output.
/// As a whole word they appear in unrelated text (country codes, initials, columns), so replacing them would garble the
/// output and make the placeholders ambiguous; dropping the lines that contain them would cut network and driver lines
/// for nothing. Two letters identify almost nobody, and the places that do identify (the profile path, the PC name) are
/// replaced on their own. Such a name stays in the map, so a placeholder the AI writes still expands.</item>
/// <item><b>Common names</b> (<see cref="CommonWords"/>: <c>User</c>, <c>Owner</c>, <c>Admin</c>, <c>HOME</c>, <c>DESKTOP</c>,
/// …) are not replaced in output for the same reason: they name nobody, and replacing every "User" or "Admin" in Windows
/// text would garble it. The profile folder that holds them is still <c>%USERPROFILE%</c>.</item>
/// <item><b>Compound names</b> (<see cref="PlaceholderEntry.Compound"/>): a user or PC name of 4+ letters or digits that is
/// not common is also replaced inside a longer word when it is bounded there by a digit or a lower→upper case change
/// (<c>jamieBackup</c> → <c>&lt;user&gt;Backup</c>, <c>MyJamie</c>, <c>jamie2024</c>); <c>Jamieson</c>, <c>Benjamie</c> and
/// all-caps runs are left alone. Punctuation (<c>jamie-pc</c>, <c>jamie_old</c>, <c>jamie.DESKTOP</c>) is a word boundary
/// for every name of 3+. Domains match only as whole words (they are often common words).</item>
/// </list>
/// </summary>
public sealed class PlaceholderMap
{
    /// <summary>Names that are never replaced in output: they name nobody and appear all over Windows text.</summary>
    public static IReadOnlySet<string> CommonWords { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "user", "users", "admin", "administrator", "owner", "guest", "home", "test", "default", "public", "local", "system",
        "windows", "microsoft", "desktop", "laptop", "computer", "office", "work", "school", "family", "server", "client",
        "workgroup", "domain", "corp", "lan", "dell", "lenovo", "asus", "acer", "surface",
    };

    /// <summary>The least letters or digits a name needs to be replaced in output.</summary>
    public const int MinNameLength = 3;

    /// <summary>The least letters or digits a user or PC name needs to be replaced inside a longer word.</summary>
    public const int MinCompoundLength = 4;

    public const string UserProfile = "%USERPROFILE%", LocalAppData = "%LOCALAPPDATA%", AppData = "%APPDATA%";

    public static PlaceholderMap Empty { get; } = new([], new HashSet<string>(StringComparer.Ordinal));

    private PlaceholderMap(IReadOnlyList<PlaceholderEntry> entries, IReadOnlySet<string> ownMacs)
    {
        Entries = entries;
        OwnMacs = ownMacs;
        // Longest match first, so the profile folder wins over the user name it holds and DESKTOP-SAM7 over Sam.
        InOutputByLength = [.. entries.Where(e => e.InOutput).OrderByDescending(e => e.Match.Length).ThenBy(e => e.Placeholder, StringComparer.Ordinal)];
    }

    /// <summary>Every placeholder of this map, in the order they were made.</summary>
    public IReadOnlyList<PlaceholderEntry> Entries { get; }

    internal IReadOnlyList<PlaceholderEntry> InOutputByLength { get; }

    /// <summary>
    /// This PC's own hardware (MAC) addresses, normalised by <see cref="NormalizeMac"/> (12 upper-case hex digits). The filter
    /// shows these and masks every other device address as <c>&lt;mac1&gt;</c>, <c>&lt;mac2&gt;</c>, …; an empty set means no
    /// address is provably this PC's, so every device address is masked (fail closed).
    /// </summary>
    public IReadOnlySet<string> OwnMacs { get; }

    /// <summary>This map with <paramref name="ownMacs"/> as the PC's own hardware addresses (values that are not a MAC are skipped).</summary>
    public PlaceholderMap WithOwnMacs(IEnumerable<string?>? ownMacs) => new(Entries, Macs(ownMacs));

    /// <summary>
    /// A hardware address as 12 upper-case hex digits (<c>a4-c3-f0-11-22-33</c>, <c>A4:C3:F0:11:22:33</c>,
    /// <c>a4c3.f011.2233</c> and <c>A4C3F0112233</c> are all <c>A4C3F0112233</c>), or null when it is not one.
    /// </summary>
    public static string? NormalizeMac(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac)) return null;
        var hex = new System.Text.StringBuilder(12);
        foreach (var c in mac.Trim())
        {
            if (char.IsAsciiHexDigit(c)) hex.Append(char.ToUpperInvariant(c));
            else if (c is not ('-' or ':' or '.')) return null;
        }
        return hex.Length == 12 ? hex.ToString() : null;
    }

    private static HashSet<string> Macs(IEnumerable<string?>? macs) =>
        new((macs ?? []).Select(NormalizeMac).OfType<string>(), StringComparer.Ordinal);

    /// <summary>The real value of <paramref name="placeholder"/> (any case), or null when the map does not hold it.</summary>
    public string? ValueOf(string placeholder) =>
        Entries.FirstOrDefault(e => string.Equals(e.Placeholder, placeholder, StringComparison.OrdinalIgnoreCase))?.Value;

    /// <summary>
    /// The map for <paramref name="identity"/>. <see cref="ScrubIdentity.PcNames"/> holds the PC name and, on a domain-joined
    /// PC, the domain name (<see cref="ScrubIdentity.Current"/>): with <paramref name="domainName"/> given, the PC name equal
    /// to it is the domain; without, the first is the PC and the others are domains. <paramref name="ownMacs"/>: this PC's
    /// adapter addresses (see <see cref="OwnMacs"/>).
    /// </summary>
    public static PlaceholderMap FromIdentity(ScrubIdentity identity, string? domainName = null, IEnumerable<string?>? ownMacs = null)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var pcs = new List<string>();
        var domains = new List<string>();
        for (var i = 0; i < identity.PcNames.Count; i++)
        {
            var name = identity.PcNames[i];
            var isDomain = domainName is null ? i > 0 : string.Equals(name?.Trim(), domainName.Trim(), StringComparison.OrdinalIgnoreCase);
            (isDomain ? domains : pcs).Add(name!);
        }
        domains.AddRange(identity.DomainNames ?? []);
        return Create(identity.UserNames, pcs, domains, identity.ProfilePaths.Count > 0 ? identity.ProfilePaths[0] : null, ownMacs);
    }

    /// <summary>The map for these names, this profile folder and these own hardware addresses (null or blank values are skipped).</summary>
    public static PlaceholderMap Create(IEnumerable<string?> userNames, IEnumerable<string?> pcNames, IEnumerable<string?> domainNames, string? profilePath,
        IEnumerable<string?>? ownMacs = null)
    {
        var entries = new List<PlaceholderEntry>();
        var profile = profilePath?.Trim().TrimEnd('\\', '/');
        if (!string.IsNullOrEmpty(profile) && profile.Length > 3)
        {
            entries.Add(new(LocalAppData, profile + @"\AppData\Local", PlaceholderKind.Folder, true, false));
            entries.Add(new(AppData, profile + @"\AppData\Roaming", PlaceholderKind.Folder, true, false));
            entries.Add(new(UserProfile, profile, PlaceholderKind.Folder, true, false));
        }
        var seen = new List<string>();
        Add(userNames, PlaceholderKind.User, "user");
        Add(pcNames, PlaceholderKind.Pc, "pc");
        Add(domainNames, PlaceholderKind.Domain, "domain");
        return new PlaceholderMap(entries, Macs(ownMacs));

        void Add(IEnumerable<string?> names, PlaceholderKind kind, string stem)
        {
            var n = 0;
            foreach (var raw in names ?? Enumerable.Empty<string?>())
            {
                var value = raw?.Trim();
                if (string.IsNullOrEmpty(value)) continue;
                var folded = PlaceholderEntry.Nfkc(value);
                if (seen.Any(s => string.Equals(s, folded, StringComparison.OrdinalIgnoreCase))) continue;
                seen.Add(folded);
                n++;
                var letters = folded.Count(char.IsLetterOrDigit);
                var inOutput = letters >= MinNameLength && !CommonWords.Contains(folded);
                var compound = inOutput && kind != PlaceholderKind.Domain && letters >= MinCompoundLength;
                entries.Add(new($"<{stem}{(n == 1 ? "" : n.ToString(System.Globalization.CultureInfo.InvariantCulture))}>", value, kind, inOutput, compound));
            }
        }
    }
}
