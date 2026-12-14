using System.Text.RegularExpressions;

namespace OptimizationTool.Engine.Agent;

/// <summary>
/// A web source's title as a card shows it (research labels and check-up cards). Search providers return the page's raw
/// title: forum pages add buttons ("Mark as New", "Bookmark"), the site name and the page number, and some pages have no
/// title, so a URL slug ("samsung-990-pro-firmware-bug.2632571") comes back instead. This strips that noise with a small
/// rule table and falls back to the host name when nothing useful is left. The text is already plain (see
/// <see cref="ResearchPolicy.CleanText"/>); this only removes, re-spaces and capitalises.
/// </summary>
internal static class SourceTitles
{
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(100);
    private const RegexOptions Opts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    /// <summary>The separators between a title and its noise or site name.</summary>
    private static readonly Regex Separator = new(@"\s+[-–—|·:»]{1,2}\s+|\s*\|\s*", Opts, Limit);

    /// <summary>A segment that is page furniture, not title (whole segment).</summary>
    private static readonly Regex Noise = new(@"^(?:mark as (?:new|read)|bookmark|subscribe(?: to rss feed)?|mute|printer friendly page|email to a friend|report (?:inappropriate content|abuse)|topic options|reply|solved|answered|resolved|closed|page \d{1,4}(?: of \d{1,5})?|\d{1,4}\s*/\s*\d{1,5}|forums?|community|support|discussion|thread|home)$", Opts, Limit);

    /// <summary>Noise at the start of the title (forum status tags and reply prefixes).</summary>
    private static readonly Regex Prefix = new(@"^(?:\s*(?:\[(?:solved|resolved|fixed|closed|answered|updated?)\]|\((?:solved|resolved|fixed|closed|answered)\)|(?:solved|resolved|fixed|re|fw)\s*:)\s*)+", Opts, Limit);

    /// <summary>
    /// A trailing id or hash: a forum thread id after a word (".2632571"), an issue number (" #48213"), "_12345",
    /// "(id 1234)", a 7+ digit run, or a hex hash of 8+ characters with letters and digits. Model numbers and versions
    /// ("RTX 4090", "31.0.101.5333", "version 2004") stay.
    /// </summary>
    private static readonly Regex TrailingId = new(@"(?:(?<=[a-z])\.\d{4,}|\s*#\d{2,}|[_-]\d{5,}|\s+\d{7,}|\s*\((?:id\s*)?#?\d{3,}\)|[\s._-]+(?=[0-9a-f]*\d)(?=[0-9a-f]*[a-f])[0-9a-f]{8,})$", Opts, Limit);

    /// <summary>A site-name tail: a last segment naming a forum or site kind.</summary>
    private static readonly Regex SiteWord = new(@"\b(?:forums?|community|communities|support|answers|wiki|news|blog|knowledge ?base|help center|tech community|learn|docs?)\b", Opts, Limit);

    private static readonly Regex Spaces = new(@"\s+", RegexOptions.CultureInvariant, Limit);

    /// <summary>Design v113 6.6: the longest title a source shows, "…" included.</summary>
    public const int Max = 80;

    /// <summary>
    /// Design v113 6.6: a title over <see cref="Max"/> characters cut at its last whole word, ending with "…"; never
    /// mid-word ("…on GX…" becomes "…on…"). <paramref name="host"/> when not even one whole word fits.
    /// </summary>
    public static string Cut(string title, string host)
    {
        if (title.Length <= Max) return title;
        var space = title.LastIndexOf(' ', Max - 1);   // the text before it and "…" fit in Max
        var s = space > 0 ? title[..space].TrimEnd(' ', ',', ';', ':', '-', '–', '—', '|', '·') : "";
        return s.Length == 0 ? host : s + "…";
    }

    /// <summary>
    /// The cleaned title, or <paramref name="host"/> when nothing useful is left. <paramref name="title"/> is already plain
    /// text (control characters, tags and links removed); <paramref name="host"/> is the source's domain.
    /// </summary>
    public static string Clean(string? title, string host)
    {
        try { return Tidy(title ?? "", host) is { Length: > 0 } t ? t : host; }
        catch (RegexMatchTimeoutException) { return host; }
    }

    private static string Tidy(string raw, string host)
    {
        var s = Spaces.Replace(raw, " ").Trim();
        if (s.Length == 0) return "";
        // A URL slug in place of a title: words joined by hyphens or underscores, all lower case.
        if (!s.Contains(' ') && (s.Contains('-') || s.Contains('_')) && !s.Any(char.IsUpper))
            s = TrailingId.Replace(s, "").Replace('-', ' ').Replace('_', ' ');

        // Split on the separators; drop furniture anywhere and site-name tails at the end, keeping at least one segment.
        var parts = Separator.Split(s).Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        parts.RemoveAll(p => Noise.IsMatch(p));
        var site = SiteLabel(host);
        while (parts.Count > 1 && IsSiteName(parts[^1], site)) parts.RemoveAt(parts.Count - 1);
        while (parts.Count > 1 && IsSiteName(parts[0], site) && !IsSiteName(parts[1], site)) parts.RemoveAt(0);
        if (parts.Count == 0) return "";
        s = string.Join(" - ", parts);

        s = Prefix.Replace(s, "");
        for (var i = 0; i < 2; i++) s = TrailingId.Replace(s, "");
        s = Spaces.Replace(s, " ").Trim(' ', '-', '–', '—', '|', ':', '·', ',', '.');
        if (s.Length == 0 || !s.Any(char.IsLetter) || IsSiteName(s, site)) return "";
        // An all-lower-case title (a slug or a forum's lower-cased one) starts with a capital.
        if (!s.Any(char.IsUpper)) s = char.ToUpperInvariant(s[0]) + s[1..];
        return s;
    }

    /// <summary>The host's main label: "community.amd.com" → "amd", "www.reddit.com" → "reddit", "bbs.example.co.uk" → "example".</summary>
    private static string SiteLabel(string host)
    {
        var labels = host.Split('.');
        if (labels.Length < 2) return host;
        // A two-letter country code under a short second level (co.uk, com.au): the label before it.
        var i = labels.Length - 2;
        if (labels.Length >= 3 && labels[^1].Length == 2 && labels[i].Length <= 3) i--;
        return labels[i];
    }

    /// <summary>Words a site name adds around the site's own label ("AMD Community", "Samsung Global", "The Verge").</summary>
    private static readonly Regex Filler = new(@"\b(?:the|official|global|site|inc|llc|ltd|corp(?:oration)?|en|us|uk|com|net|org)\b", Opts, Limit);
    private static readonly Regex Subreddit = new(@"^r/[a-z0-9_]{2,21}$", Opts, Limit);

    /// <summary>A segment that is only the site's name: its main label, site words (forum, support, …) and filler words.</summary>
    private static bool IsSiteName(string segment, string site)
    {
        if (Subreddit.IsMatch(segment)) return true;
        var rest = segment;
        if (site.Length >= 2) rest = Regex.Replace(rest, Regex.Escape(site), " ", Opts, Limit);
        rest = Filler.Replace(SiteWord.Replace(rest, " "), " ");
        return rest.Length < segment.Length && !rest.Any(char.IsLetterOrDigit);
    }
}
