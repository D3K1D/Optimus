using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace OptimizationTool.Engine.Commands;

/// <summary>
/// The free-text filter for command output (§21.5, §21.9 decision 1, §21.11 item 3): it replaces names with placeholders
/// the way <c>LogScrubber</c> does and masks secrets the way <c>Sanitize</c> detects them, but it masks the match and keeps
/// the line, and it leaves paths, IP addresses, MAC addresses and GUIDs alone (the AI diagnoses and acts on them). The text
/// it returns is what the AI gets and what the user sees. Pure and deterministic; thread-safe.
/// <para>Per line, in this order:</para>
/// <list type="number">
/// <item><b>Clean.</b> CR/LF and CRLF end lines; a bare CR (a console progress overwrite) keeps only what follows the last
/// one. ANSI escape sequences, control characters (tab kept), bidi embeddings/overrides/isolates and the invisible
/// marks U+200B, U+2060 and U+FEFF are removed, a lone surrogate becomes U+FFFD, trailing spaces go.</item>
/// <item><b>PEM blocks</b> (<c>-----BEGIN …-----</c> to <c>-----END …-----</c>, keys and certificates alike): the body
/// becomes one <see cref="Secret"/> line; an unterminated block (cut output) is masked to the end.</item>
/// <item><b>Labelled secrets</b>, value masked to the end of the line: the Wi-Fi key (<see cref="WifiKeyLabels"/>, several
/// languages), passwords, tokens, secrets and API keys (English plus German, French, Spanish, Portuguese and Dutch words for
/// password), serial numbers (<c>SerialNumber</c>, <c>BiosSeralNumber</c>, <c>S/N</c>, <c>IdentifyingNumber</c>,
/// <c>UUID</c>, <c>Seriennummer</c>, <c>Numéro de série</c>, <c>Número de serie</c>, "Volume Serial Number is …"), product
/// keys (<c>ProductKey</c>, <c>OA3xOriginalProductKey</c>, <c>BackupProductKeyDefault</c>, <c>DigitalProductId</c>,
/// localised "product key"), and the access point's BSSID (<see cref="Bssid"/>). In a table, a column headed by a serial or
/// product-key name is masked in the rows below it until a blank line; so is a ConvertTo-Csv column whose quoted header is a
/// secret property (<see cref="CommandRules.IsSecretProperty"/>; a row that doesn't parse is masked whole). A label may
/// close a quote before its colon (ConvertTo-Json's <c>"SerialNumber":  "…"</c>). <c>name=value</c> forms (<c>password=</c>,
/// <c>token=</c>, <c>sig=</c>, <c>client_secret=</c>, …) mask the value only.</item>
/// <item><b>Secret shapes</b> wherever they are: bearer and basic credentials, a URL's password, AWS key ids, JWTs, GitHub,
/// Slack, <c>sk-</c> and Google API keys, product keys and grouped serials (5×5 or 4+ groups of 4–8 upper-case letters or
/// digits, which also covers BitLocker recovery passwords and the Windows product ID), long base64 runs (32+ characters
/// mixing upper case, lower case and 4+ digits, path-like runs excepted) → <see cref="Secret"/>; email addresses →
/// <see cref="Email"/>; account SIDs (<c>S-1-5-21-…</c> machine and domain accounts, <c>S-1-12-1-…</c> Entra ID) →
/// <see cref="Sid"/>.</item>
/// <item><b>Other devices' hardware addresses</b> → <c>&lt;mac1&gt;</c>, <c>&lt;mac2&gt;</c>, … numbered in order of first
/// appearance within one output, the same address always the same number whatever its case or separator
/// (<c>aa-bb-…</c>, <c>AA:BB:…</c>, <c>aabb.ccdd.eeff</c>, bare <c>AABBCCDDEEFF</c>), so the AI still sees a duplicate or a
/// changed entry. Shown as they are: this PC's own addresses (<see cref="PlaceholderMap.OwnMacs"/>; with none known every
/// address is masked), group addresses (the first octet's lowest bit set: broadcast <c>ff-ff-ff-ff-ff-ff</c>, IPv4
/// multicast <c>01-00-5e-…</c>, IPv6 multicast <c>33-33-…</c>, which name no device) and the all-zero address of an
/// incomplete neighbour entry. Six groups inside a longer run (a DHCPv6 DUID, an IPv6 address) are not an address. A bare
/// 12-hex-digit token counts only standing alone (after a space, quote, <c>=</c>, <c>,</c>, <c>(</c> or <c>[</c>) and mixing
/// letters and digits, so numbers and device instance paths (<c>…&amp;0&amp;A4C3F0112233_C00000000</c>) are kept.</item>
/// <item><b>Names</b> → placeholders of the <see cref="PlaceholderMap"/>, longest first, never inside a placeholder or a
/// mask already in the line. Folders match at a path boundary (<c>C:\Users\jamie2</c> and <c>C:\Users\jamie.old</c> are
/// not the profile); names match as whole words, plus the compound rule (see <see cref="PlaceholderMap"/>). A line that is
/// not NFKC-normal is folded first when its folded form contains a name (full-width look-alikes).</item>
/// </list>
/// <para><b>Kept on purpose:</b> IPv4 and IPv6 addresses (public ones too), this PC's adapter MAC addresses, GUIDs (adapter, driver,
/// power-scheme and class ids), device instance paths (but a USB device's serial in one is masked, S-19), hashes and certificate thumbprints (hex is never a "long token"
/// here), paths, URLs without credentials, and Wi-Fi network names (SSIDs): an SSID is what the AI needs to act on a profile
/// (<c>netsh wlan show profile name=…</c>), a mask could not be written back, and it also appears as a profile name on
/// other lines. What locates a home is the access point's BSSID (Wi-Fi location databases), so that is masked.</para>
/// <para><b>Lines.</b> Blank runs collapse to one blank line and leading/trailing blank lines go. A line longer than
/// <see cref="OutputCaps.MaxLineChars"/> is split; each continuation starts with <see cref="ContinuedLinePrefix"/>, and a
/// split never cuts a placeholder, a mask or a surrogate pair. Over the cap, the head and the tail are kept (the head gets
/// up to half the lines and characters, the tail the rest) around one <see cref="OmittedLinesMarker"/> line.</para>
/// <para><b>Budget.</b> Every regex has a 100 ms timeout; a timeout turns that one line into <see cref="Unscrubbable"/>
/// (fail closed, never raw text).</para>
/// </summary>
public sealed partial class CommandOutputFilter : ICommandOutputFilter
{
    /// <summary>The line put where lines were left out, for the AI (format argument: how many). Not user-facing wording.</summary>
    public const string OmittedLinesMarker = "… {0} lines left out …";

    /// <summary>The start of each further piece of a split long line, for the AI.</summary>
    public const string ContinuedLinePrefix = "… ";

    public const string Secret = "<secret>", Email = "<email>", Sid = "<sid>", Bssid = "<bssid>", Unscrubbable = "<unscrubbable>";

    private const int TimeoutMs = 100;
    private const RegexOptions Opts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    /// <summary>The labels netsh puts before a Wi-Fi key in clear text, by Windows display language (lower case, as matched).</summary>
    public static IReadOnlyList<string> WifiKeyLabels { get; } =
    [
        "key content", "schlüsselinhalt", "contenu de la clé", "contenido de la clave", "contenuto chiave", "conteúdo da chave", "sleutelinhoud",
    ];

    public static CommandOutputFilter Instance { get; } = new();

    private readonly Action<string>? _probe;

    public CommandOutputFilter() { }

    /// <summary>Tests: <paramref name="probe"/> runs on every cleaned line before it is scrubbed (it may throw a regex timeout).</summary>
    internal CommandOutputFilter(Action<string> probe) => _probe = probe;

    // ------------------------------------------------------------------ Filter

    public FilteredOutput Filter(string raw, PlaceholderMap map, OutputCaps caps)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(caps);
        caps.Validate();
        var masked = 0;
        var lines = new List<string>();
        var inPem = false;
        Column? column = null;
        Csv? csv = null;
        var macs = new MacNumbers(map.OwnMacs);
        foreach (var rawLine in SplitLines(raw ?? ""))
        {
            var line = Clean(rawLine);
            if (inPem)
            {
                var end = line.IndexOf("-----END ", StringComparison.OrdinalIgnoreCase);
                if (end < 0) continue;
                inPem = false;
                line = line[end..];
            }
            else if (PemHeaderEnd(line) is var header and > 0)
            {
                var end = line.IndexOf("-----END ", header, StringComparison.OrdinalIgnoreCase);
                if (end >= 0)
                {
                    if (end > header) { line = line[..header] + Secret + line[end..]; masked++; }
                }
                else
                {
                    lines.Add(Scrub(line[..header], map, ref column, ref csv, ref masked, macs));
                    lines.Add(Secret);
                    masked++;
                    inPem = true;
                    continue;
                }
            }
            lines.Add(Scrub(line, map, ref column, ref csv, ref masked, macs));
        }

        var display = new List<string>();
        foreach (var line in Compact(lines)) SplitLong(line, caps.MaxLineChars, display);
        return Cap(display, caps, masked);
    }

    /// <summary>The index just past a <c>-----BEGIN …-----</c> header in <paramref name="line"/>, or -1.</summary>
    private static int PemHeaderEnd(string line)
    {
        var begin = line.IndexOf("-----BEGIN ", StringComparison.OrdinalIgnoreCase);
        if (begin < 0) return -1;
        var close = line.IndexOf("-----", begin + 11, StringComparison.Ordinal);
        return close < 0 ? -1 : close + 5;
    }

    private static IEnumerable<string> SplitLines(string raw)
    {
        foreach (var piece in raw.Split('\n'))
        {
            var line = piece.EndsWith('\r') ? piece[..^1] : piece;
            var cr = line.LastIndexOf('\r');
            if (cr >= 0)
            {
                // A console overwrite: keep what was written last (the last non-empty piece).
                var parts = line.Split('\r');
                line = parts.LastOrDefault(p => p.Length > 0) ?? "";
            }
            yield return line;
        }
    }

    /// <summary>ANSI escapes, control characters (tab kept), bidi controls and invisible marks removed; lone surrogates → U+FFFD; trailing spaces trimmed.</summary>
    internal static string Clean(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '\u001b')
            {
                i = SkipEscape(s, i);
                continue;
            }
            if (c == '\t') { sb.Append(c); continue; }
            if (char.IsControl(c) || c is '\u200b' or '\u2060' or '\ufeff' || c is >= '\u202a' and <= '\u202e' || c is >= '\u2066' and <= '\u206f') continue;
            if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                sb.Append(c).Append(s[++i]);
                continue;
            }
            sb.Append(char.IsSurrogate(c) ? '\ufffd' : c);
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>The index of the last character of the escape sequence that starts at <paramref name="i"/>.</summary>
    private static int SkipEscape(string s, int i)
    {
        if (i + 1 >= s.Length) return i;
        var kind = s[i + 1];
        if (kind == '[')
        {
            for (var j = i + 2; j < s.Length; j++)
                if (s[j] is >= '@' and <= '~') return j;
            return s.Length - 1;
        }
        if (kind == ']')
        {
            for (var j = i + 2; j < s.Length; j++)
            {
                if (s[j] == '\u0007') return j;
                if (s[j] == '\u001b' && j + 1 < s.Length && s[j + 1] == '\\') return j + 1;
            }
            return s.Length - 1;
        }
        return i + 1;
    }

    /// <summary>Blank runs collapsed to one blank line; leading and trailing blank lines dropped.</summary>
    private static List<string> Compact(List<string> lines)
    {
        var list = new List<string>(lines.Count);
        foreach (var line in lines)
        {
            var blank = line.Length == 0;
            if (blank && (list.Count == 0 || list[^1].Length == 0)) continue;
            list.Add(line);
        }
        while (list.Count > 0 && list[^1].Length == 0) list.RemoveAt(list.Count - 1);
        return list;
    }

    private static void SplitLong(string line, int max, List<string> into)
    {
        if (line.Length <= max) { into.Add(line); return; }
        var spans = TokenSpans(line);
        var pos = 0;
        while (pos < line.Length)
        {
            var prefix = pos == 0 ? "" : ContinuedLinePrefix;
            var cut = Math.Min(line.Length, pos + max - prefix.Length);
            if (cut < line.Length)
            {
                if (char.IsLowSurrogate(line[cut]) && cut - 1 > pos) cut--;
                foreach (var (start, end) in spans)
                    if (start < cut && cut < end && start > pos) { cut = start; break; }
            }
            into.Add(prefix + line[pos..cut]);
            pos = cut;
        }
    }

    private static FilteredOutput Cap(List<string> lines, OutputCaps caps, int masked)
    {
        var total = lines.Sum(l => l.Length + 1) - (lines.Count > 0 ? 1 : 0);
        if (lines.Count <= caps.MaxLines && total <= caps.MaxChars)
            return new FilteredOutput(string.Join('\n', lines), 0, masked, false);

        var marker = string.Format(CultureInfo.InvariantCulture, OmittedLinesMarker, lines.Count);
        var lineBudget = caps.MaxLines - 1;
        var charBudget = caps.MaxChars - marker.Length - 1;
        int head = 0, used = 0;
        while (head < lines.Count && head < (lineBudget + 1) / 2 && used + lines[head].Length + 1 <= charBudget / 2)
            used += lines[head++].Length + 1;
        int tail = 0;
        while (lines.Count - 1 - tail >= head && head + tail < lineBudget && used + lines[lines.Count - 1 - tail].Length + 1 <= charBudget)
            used += lines[lines.Count - 1 - tail++].Length + 1;
        var omitted = lines.Count - head - tail;
        var kept = new List<string>(head + tail + 1);
        kept.AddRange(lines.Take(head));
        kept.Add(string.Format(CultureInfo.InvariantCulture, OmittedLinesMarker, omitted));
        kept.AddRange(lines.Skip(lines.Count - tail));
        return new FilteredOutput(string.Join('\n', kept), omitted, masked, true);
    }

    // ------------------------------------------------------------------ one line

    /// <summary>A table column whose rows are masked: [Start, End) in each row.</summary>
    private sealed record Column(int Start, int End);

    /// <summary>
    /// The numbers given to other devices' hardware addresses in one output, in order of first appearance. A line that ends
    /// in a timeout gives back the numbers it took (<see cref="Rollback"/>), so numbering never depends on a failed line.
    /// </summary>
    private sealed class MacNumbers(IReadOnlySet<string> own)
    {
        private readonly Dictionary<string, int> _numbers = new(StringComparer.Ordinal);
        private readonly List<string> _order = [];

        public int Mark => _order.Count;

        public void Rollback(int mark)
        {
            while (_order.Count > mark)
            {
                _numbers.Remove(_order[^1]);
                _order.RemoveAt(_order.Count - 1);
            }
        }

        /// <summary>The placeholder for <paramref name="mac"/>, or null when it stays shown (own, group or all-zero).</summary>
        public string? PlaceholderFor(string mac)
        {
            if (PlaceholderMap.NormalizeMac(mac) is not { } hex) return null;
            if (own.Contains(hex) || hex == "000000000000" || (Convert.ToInt32(hex[..2], 16) & 1) == 1) return null;
            if (!_numbers.TryGetValue(hex, out var n))
            {
                _order.Add(hex);
                _numbers[hex] = n = _order.Count;
            }
            return "<mac" + n.ToString(CultureInfo.InvariantCulture) + ">";
        }
    }

    private static string MaskMacs(string s, MacNumbers macs, ref int count)
    {
        var n = 0;
        var result = MacShape().Replace(s, m =>
        {
            if (m.Groups["bare"].Success && !(m.Value.Any(char.IsAsciiDigit) && m.Value.Any(char.IsAsciiLetter))) return m.Value;
            if (macs.PlaceholderFor(m.Value) is not { } placeholder) return m.Value;
            n++;
            return placeholder;
        });
        count += n;
        return result;
    }

    private string Scrub(string line, PlaceholderMap map, ref Column? column, ref Csv? csv, ref int masked, MacNumbers macs)
    {
        if (line.Length == 0)
        {
            column = null;
            csv = null;
            return line;
        }
        var count = 0;
        var next = column;
        var nextCsv = csv;
        var mark = macs.Mark;
        try
        {
            _probe?.Invoke(line);
            var s = line;
            if (next is not null)
            {
                if (!DashRow().IsMatch(s)) s = MaskColumn(s, next, ref count);
            }
            else next = HeaderColumn(s);
            if (nextCsv is not null) s = MaskCsv(s, nextCsv, ref count);
            else nextCsv = CsvHeader(s);
            s = ReplaceValue(WifiKey(), s, Secret, ref count);
            s = ReplaceValue(SecretLabel(), s, Secret, ref count, v => !NotSecret.Contains(v.Trim().TrimEnd(',').Trim().Trim('"')));
            s = ReplaceValue(SerialLabel(), s, Secret, ref count);
            s = ReplaceValue(ProductKeyLabel(), s, Secret, ref count);
            s = ReplaceValue(BssidLabel(), s, Bssid, ref count);
            s = ReplaceValue(UsbSerial(), s, Secret, ref count, v => v.Any(char.IsAsciiDigit)); // S-19
            s = ReplaceValue(BluetoothAddress(), s, Secret, ref count); // S-37
            s = ReplaceValue(SecretAssignment(), s, Secret, ref count);
            s = ReplaceValue(BearerOrBasic(), s, Secret, ref count, v => v.Any(c => char.IsAsciiDigit(c) || c is '+' or '/' or '=' or '.' or '_' or '-' or '~'));
            s = ReplaceValue(UrlPassword(), s, Secret, ref count);
            s = ReplaceAll(KnownKey(), s, Secret, ref count);
            s = ReplaceAll(ProductKeyShape(), s, Secret, ref count);
            s = ReplaceAll(EmailShape(), s, Email, ref count);
            s = ReplaceAll(AccountSid(), s, Sid, ref count);
            s = MaskMacs(s, macs, ref count);
            s = ReplaceAll(Base64Run(), s, Secret, ref count, LooksRandom);
            s = ReplaceNames(s, map);
            column = next;
            csv = nextCsv;
            masked += count;
            return s;
        }
        catch (RegexMatchTimeoutException)
        {
            // A serial column already open stays open: the rows below still get masked.
            macs.Rollback(mark);
            masked++;
            return Unscrubbable;
        }
    }

    private static string ReplaceValue(Regex regex, string s, string token, ref int count, Func<string, bool>? only = null)
    {
        var n = 0;
        var result = regex.Replace(s, m =>
        {
            var v = m.Groups["v"];
            if (only is not null && !only(v.Value)) return m.Value;
            n++;
            return string.Concat(m.Value.AsSpan(0, v.Index - m.Index), token, m.Value.AsSpan(v.Index - m.Index + v.Length));
        });
        count += n;
        return result;
    }

    private static string ReplaceAll(Regex regex, string s, string token, ref int count, Func<string, bool>? only = null)
    {
        var n = 0;
        var result = regex.Replace(s, m =>
        {
            if (only is not null && !only(m.Value)) return m.Value;
            n++;
            return token;
        });
        count += n;
        return result;
    }

    /// <summary>Values after a password or token label that are a state, not a secret (<c>PasswordRequired</c>-style lines).</summary>
    private static readonly HashSet<string> NotSecret = new(StringComparer.OrdinalIgnoreCase)
    {
        "true", "false", "yes", "no", "none", "(none)", "present", "absent", "n/a", "enabled", "disabled", "not present",
    };

    /// <summary>A table header naming a serial or product-key column: every word starts upper-case and one is such a name.</summary>
    private static Column? HeaderColumn(string s)
    {
        if (!HeaderRow().IsMatch(s)) return null;
        var words = WordSpans().Matches(s);
        for (var i = 0; i < words.Count; i++)
        {
            if (!SerialColumnName().IsMatch(words[i].Value)) continue;
            return new Column(words[i].Index, i + 1 < words.Count ? words[i + 1].Index : int.MaxValue);
        }
        return null;
    }

    private static string MaskColumn(string s, Column column, ref int count)
    {
        if (s.Length <= column.Start) return s;
        var end = Math.Min(s.Length, column.End);
        var cell = s[column.Start..end];
        var lead = cell.Length - cell.TrimStart().Length;
        var value = cell.Trim();
        if (value.Length == 0 || value.Contains(Secret, StringComparison.Ordinal)) return s;
        count++;
        var after = s.AsSpan(column.Start + lead + value.Length);
        if (after.IsWhiteSpace()) return string.Concat(s.AsSpan(0, column.Start + lead), Secret);
        // Keep the columns to the right where they were when the mask is no longer than the value.
        var gap = char.IsWhiteSpace(after[0]) ? "" : " ";
        return string.Concat(s.AsSpan(0, column.Start + lead), Secret.PadRight(value.Length), gap, after);
    }

    /// <summary>CSV columns whose rows are masked (ConvertTo-Csv; §21 review A3): the delimiter and the column numbers.</summary>
    private sealed record Csv(char Delimiter, int[] Columns);

    /// <summary>
    /// A ConvertTo-Csv header (every field quoted, one delimiter) naming a secret property
    /// (<see cref="CommandRules.IsSecretProperty"/>): that column is masked in the rows below it until a blank line.
    /// </summary>
    private static Csv? CsvHeader(string s)
    {
        if (s.Length < 2 || s[0] != '"') return null;
        var close = s.IndexOf('"', 1);
        if (close < 0) return null;
        var delimiter = close + 1 < s.Length ? s[close + 1] : ',';
        if (delimiter is '"' or ' ') return null;
        var fields = CsvFields(s, delimiter);
        if (fields is null) return null;
        var columns = new List<int>();
        for (var i = 0; i < fields.Count; i++)
        {
            var (start, end) = fields[i];
            if (end - start < 2 || s[start] != '"') return null;
            var name = s[(start + 1)..(end - 1)];
            if (name.Length == 0 || name.Contains('"')) return null;
            if (CommandRules.IsSecretProperty(name)) columns.Add(i);
        }
        return columns.Count == 0 ? null : new Csv(delimiter, [.. columns]);
    }

    /// <summary>The fields of one CSV line as [start, end) spans (quotes included), or null when it doesn't parse.</summary>
    private static List<(int Start, int End)>? CsvFields(string s, char delimiter)
    {
        var fields = new List<(int, int)>();
        var i = 0;
        while (true)
        {
            var start = i;
            if (i < s.Length && s[i] == '"')
            {
                i++;
                while (true)
                {
                    if (i >= s.Length) return null; // a value that goes on to the next line
                    if (s[i] == '"')
                    {
                        if (i + 1 < s.Length && s[i + 1] == '"') { i += 2; continue; }
                        i++;
                        break;
                    }
                    i++;
                }
                if (i < s.Length && s[i] != delimiter) return null;
            }
            else
            {
                while (i < s.Length && s[i] != delimiter)
                {
                    if (s[i] == '"') return null;
                    i++;
                }
            }
            fields.Add((start, i));
            if (i >= s.Length) return fields;
            i++; // the delimiter
        }
    }

    /// <summary>The secret columns of a CSV row masked; a row that doesn't parse (a value over several lines) is masked whole.</summary>
    private static string MaskCsv(string s, Csv csv, ref int count)
    {
        var fields = CsvFields(s, csv.Delimiter);
        if (fields is null)
        {
            count++;
            return Secret;
        }
        var sb = new StringBuilder(s);
        foreach (var c in csv.Columns.OrderByDescending(c => c))
        {
            if (c >= fields.Count) continue;
            var (start, end) = fields[c];
            var value = s[start..end];
            if (value is "" or "\"\"") continue;
            sb.Remove(start, end - start).Insert(start, "\"" + Secret + "\"");
            count++;
        }
        return sb.ToString();
    }

    /// <summary>A base64 run that looks random: 4+ digits, 2+ upper and 2+ lower case, and no short path-like segments between slashes.</summary>
    private static bool LooksRandom(string run)
    {
        int digits = 0, upper = 0, lower = 0;
        foreach (var c in run)
        {
            if (char.IsAsciiDigit(c)) digits++;
            else if (char.IsAsciiLetterUpper(c)) upper++;
            else if (char.IsAsciiLetterLower(c)) lower++;
        }
        if (digits < 4 || upper < 2 || lower < 2) return false;
        return !run.Contains('/') || run.Split('/').Max(p => p.Length) >= 16;
    }

    // ------------------------------------------------------------------ names

    private static string ReplaceNames(string s, PlaceholderMap map)
    {
        var entries = map.InOutputByLength;
        if (entries.Count == 0 || s.Length == 0) return s;
        if (!s.IsNormalized(NormalizationForm.FormKC))
        {
            var folded = PlaceholderEntry.Nfkc(s);
            if (entries.Any(e => folded.Contains(e.Match, StringComparison.OrdinalIgnoreCase))) s = folded;
        }
        var taken = TokenSpans(s);
        var found = new List<(int Start, int End, string Placeholder)>();
        foreach (var e in entries)
        {
            var v = e.Match;
            if (v.Length == 0) continue;
            var i = s.IndexOf(v, StringComparison.OrdinalIgnoreCase);
            while (i >= 0)
            {
                var end = i + v.Length;
                var next = i + 1;
                if (!taken.Any(t => t.Start < end && i < t.End) && Bounded(s, i, end, e))
                {
                    taken.Add((i, end));
                    found.Add((i, end, e.Placeholder));
                    next = end;
                }
                i = next < s.Length ? s.IndexOf(v, next, StringComparison.OrdinalIgnoreCase) : -1;
            }
        }
        if (found.Count == 0) return s;
        found.Sort((a, b) => a.Start.CompareTo(b.Start));
        var sb = new StringBuilder(s.Length);
        var at = 0;
        foreach (var (start, end, placeholder) in found)
        {
            sb.Append(s, at, start - at).Append(placeholder);
            at = end;
        }
        return sb.Append(s, at, s.Length - at).ToString();
    }

    private static bool Bounded(string s, int i, int end, PlaceholderEntry e)
    {
        var hardBefore = i == 0 || !char.IsLetterOrDigit(s[i - 1]);
        if (e.Kind == PlaceholderKind.Folder)
            return hardBefore && (end == s.Length || !(char.IsLetterOrDigit(s[end]) || s[end] is '.' or '-' or '_' or '$' or '~'));
        var hardAfter = end == s.Length || !char.IsLetterOrDigit(s[end]);
        if (hardBefore && hardAfter) return true;
        if (!e.Compound) return false;
        var softBefore = i == 0 || !char.IsLetter(s[i - 1]) || char.IsLower(s[i - 1]) && char.IsUpper(s[i]);
        var softAfter = end == s.Length || !char.IsLetter(s[end]) || char.IsLower(s[end - 1]) && char.IsUpper(s[end]);
        return softBefore && softAfter;
    }

    /// <summary>Where placeholders and masks already are (names never match inside them; splits never cut them).</summary>
    private static List<(int Start, int End)> TokenSpans(string s)
    {
        var list = new List<(int, int)>();
        foreach (Match m in Token().Matches(s)) list.Add((m.Index, m.Index + m.Length));
        return list;
    }

    // ------------------------------------------------------------------ Expand

    private static readonly char[] Unsafe = ['\'', '"', '`', '$', '\u2018', '\u2019', '\u201a', '\u201b', '\u201c', '\u201d', '\u201e'];

    public string Expand(string command, PlaceholderMap map)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(map);
        try
        {
            return ExpandToken().Replace(command, m =>
            {
                if (m.Groups["mask"].Success) throw new PlaceholderExpansionException(PlaceholderExpansionException.MaskedValue, m.Value);
                var value = map.ValueOf(m.Value);
                if (value is null)
                {
                    // %USERPROFILE% and friends are ordinary Windows text too: without a value they stay as written.
                    if (m.Groups["env"].Success) return m.Value;
                    throw new PlaceholderExpansionException(PlaceholderExpansionException.UnknownPlaceholder, m.Value);
                }
                if (value.IndexOfAny(Unsafe) >= 0 || value.Any(char.IsControl))
                    throw new PlaceholderExpansionException(PlaceholderExpansionException.UnsafeValue, m.Value);
                return value;
            });
        }
        catch (RegexMatchTimeoutException)
        {
            throw new PlaceholderExpansionException(PlaceholderExpansionException.Timeout, "");
        }
    }

    // ------------------------------------------------------------------ patterns

    [GeneratedRegex(@"%(?:USERPROFILE|LOCALAPPDATA|APPDATA)%|<(?:user|pc|domain)\d*>|<(?:secret|email|sid|bssid|unscrubbable|mac\d+)>", Opts, TimeoutMs)]
    private static partial Regex Token();

    [GeneratedRegex(@"%(?<env>USERPROFILE|LOCALAPPDATA|APPDATA)%|<(?:user|pc|domain)\d*>|<(?<mask>secret|email|sid|bssid|unscrubbable|mac\d*)>", Opts, TimeoutMs)]
    private static partial Regex ExpandToken();

    /// <summary>
    /// A hardware address: six two-digit groups with one separator throughout, or three dotted four-digit groups, not part of a
    /// longer run (a DUID, an IPv6 address); or a bare 12-hex-digit token standing alone (<c>bare</c>, checked further by the caller).
    /// </summary>
    [GeneratedRegex(@"(?<![0-9A-Za-z.\-])(?<![0-9A-Fa-f]:)(?<!::)(?:[0-9A-Fa-f]{2}(?<sep>[-:])[0-9A-Fa-f]{2}(?:\k<sep>[0-9A-Fa-f]{2}){4}|[0-9A-Fa-f]{4}\.[0-9A-Fa-f]{4}\.[0-9A-Fa-f]{4})(?![0-9A-Za-z\-])(?!:[0-9A-Fa-f])(?!\.[0-9A-Za-z])|(?<=^|[\s(""'=,\[])(?<bare>[0-9A-Fa-f]{12})(?=$|[\s)""',\];])", RegexOptions.CultureInvariant, TimeoutMs)]
    private static partial Regex MacShape();

    [GeneratedRegex(@"(?<![a-z])(?:key\s+content|schlüsselinhalt|contenu\s+de\s+la\s+cl[ée]|contenido\s+de\s+la\s+clave|contenuto\s+(?:della\s+)?chiave|conte[úu]do\s+da\s+chave|sleutelinhoud)[""']?[ \t]*:[ \t]*(?<v>\S.*)$", Opts, TimeoutMs)]
    private static partial Regex WifiKey();

    /// <summary>Password, secret, token and key labels with a colon: the rest of the line.</summary>
    [GeneratedRegex(@"(?<![a-z0-9])(?:[a-z_-]*(?:pass(?:word|wd|phrase)|pwd|secret|token|api[_-]?key|access[_-]?key|private[_-]?key|account[_-]?key|secret[_-]?key|subscription[_-]?key)|passwort|kennwort|mot\s+de\s+passe|contrase[ñn]a|senha|wachtwoord|authorization|(?:set-)?cookie)[""']?[ \t]*:[ \t]*(?<v>\S.*)$", Opts, TimeoutMs)]
    private static partial Regex SecretLabel();

    [GeneratedRegex(@"(?<![a-z0-9])(?:[a-z]*ser(?:i)?al(?:[ \t]*(?:number|no\.?|num|nr\.?))?|s/n|identifyingnumber|uuid|seriennummer|num[ée]ro\s+de\s+s[ée]rie|n[úu]mero\s+de\s+serie)(?:[""']?[ \t]*[:=#]|[ \t]+is(?![a-z]))[ \t]*(?<v>\S.*)$", Opts, TimeoutMs)]
    private static partial Regex SerialLabel();

    [GeneratedRegex(@"(?<![a-z0-9])(?:[a-z0-9]*product[ \t]*key(?:default)?|digitalproductid\d*|produktschlüssel|cl[ée]\s+d[eu]\s+produit|clave\s+de\s+producto)[""']?[ \t]*[:=][ \t]*(?<v>\S.*)$", Opts, TimeoutMs)]
    private static partial Regex ProductKeyLabel();

    [GeneratedRegex(@"(?<![a-z0-9])bssid(?:[ \t]*\d+)?[""']?[ \t]*:[ \t]*(?<v>\S.*)$", Opts, TimeoutMs)]
    private static partial Regex BssidLabel();

    /// <summary>
    /// S-19: the serial part of a USB device's instance ID (<c>USBSTOR\Disk&amp;Ven_…\4C5300…&amp;0</c>,
    /// <c>USB\VID_…&amp;PID_…\0123ABC</c>, and the <c>#</c>-joined form inside a device path). A part with an <c>&amp;</c>
    /// (<c>5&amp;2a3b4c&amp;0&amp;3</c>) is Windows' own port-based ID, not a serial, and is kept; so is the rest of the path.
    /// </summary>
    [GeneratedRegex(@"(?<![A-Za-z0-9])USB(?:STOR)?(?:\\[^\\\s#]+\\|#[^#\s\\]+#)(?<v>[A-Za-z0-9_.-]{5,})(?=&\d+\b|[#\s""',;)\]]|$)", Opts, TimeoutMs)]
    private static partial Regex UsbSerial();

    /// <summary>
    /// S-37 (with S-19): a Bluetooth device's address inside its instance ID (<c>BTHENUM\{…}_VID&amp;…\7&amp;1a2b3c4d&amp;0&amp;3C22FB123456_C00000000</c>,
    /// <c>BTHLE\Dev_3c22fb123456\…</c>, <c>BTHLEDevice\{…}_Dev_VID&amp;…_3c22fb123456\…</c>, and the <c>#</c>-joined form): the
    /// 12 hex digits that name the user's phone or headphones. The service GUIDs and Windows' own parts stay.
    /// </summary>
    [GeneratedRegex(@"(?<=(?<![A-Za-z0-9])BTH(?:ENUM|LE|LEDEVICE)[\\#][^\s""',;)\]]*?[&_\\#])(?<v>[0-9A-Fa-f]{12})(?=[_&\\#\s""',;)\]]|$)", Opts, TimeoutMs)]
    private static partial Regex BluetoothAddress();

    /// <summary><c>name=value</c>: the value only (quoted, or up to a space or separator).</summary>
    [GeneratedRegex(@"(?<![a-z0-9])(?:[a-z_-]*(?:pass(?:word|wd|phrase)|pwd|secret|token|api[_-]?key|access[_-]?key|private[_-]?key|account[_-]?key|secret[_-]?key)|sig|passwort|kennwort)[ \t]*=[ \t]*(?<v>""[^""]*""|'[^']*'|[^\s;&,'""<>]+)", Opts, TimeoutMs)]
    private static partial Regex SecretAssignment();

    [GeneratedRegex(@"(?<![a-z0-9])(?:bearer|basic)[ \t]+(?<v>[A-Za-z0-9._~+/-]{8,}={0,2})", Opts, TimeoutMs)]
    private static partial Regex BearerOrBasic();

    [GeneratedRegex(@"\b[a-z][a-z0-9+.-]{1,15}://[^\s/@:]{1,256}:(?<v>[^\s/@]{1,256})@", Opts, TimeoutMs)]
    private static partial Regex UrlPassword();

    [GeneratedRegex(@"\b(?:(?:AKIA|ASIA|AGPA|AIDA|AROA)[0-9A-Z]{16}|eyJ[A-Za-z0-9_-]{6,}\.[A-Za-z0-9_-]{6,}(?:\.[A-Za-z0-9_-]+)?|gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|xox[abprs]-[A-Za-z0-9-]{10,}|sk-[A-Za-z0-9_-]{16,}|AIza[0-9A-Za-z_-]{30,})", RegexOptions.CultureInvariant, TimeoutMs)]
    private static partial Regex KnownKey();

    /// <summary>NeverStore's product key / grouped serial shape.</summary>
    [GeneratedRegex(@"(?<![A-Za-z0-9-])(?:[A-Z0-9]{4,8}(?:-[A-Z0-9]{4,8}){3,}|(?i:[a-z0-9]{5}(?:-[a-z0-9]{5}){4}))(?![A-Za-z0-9-])", RegexOptions.CultureInvariant, TimeoutMs)]
    private static partial Regex ProductKeyShape();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)*\.[A-Za-z]{2,}", RegexOptions.CultureInvariant, TimeoutMs)]
    private static partial Regex EmailShape();

    [GeneratedRegex(@"\bS-1-(?:5-21|12-1)(?:-\d+){2,}\b", Opts, TimeoutMs)]
    private static partial Regex AccountSid();

    [GeneratedRegex(@"(?<![A-Za-z0-9+/])[A-Za-z0-9+/]{32,}={0,2}(?![A-Za-z0-9+/=])", RegexOptions.CultureInvariant, TimeoutMs)]
    private static partial Regex Base64Run();

    [GeneratedRegex(@"^[ \t]*-[- \t]*$", RegexOptions.CultureInvariant, TimeoutMs)]
    private static partial Regex DashRow();

    [GeneratedRegex(@"^[ \t]*[A-Z][A-Za-z0-9_]*(?:[ \t]+[A-Z][A-Za-z0-9_]*)*[ \t]*$", RegexOptions.CultureInvariant, TimeoutMs)]
    private static partial Regex HeaderRow();

    [GeneratedRegex(@"\S+", RegexOptions.CultureInvariant, TimeoutMs)]
    private static partial Regex WordSpans();

    [GeneratedRegex(@"^(?:[A-Za-z]*Ser(?:i)?al(?:Number|No)?|IdentifyingNumber|UUID|[A-Za-z0-9]*ProductKey(?:Default)?)$", Opts, TimeoutMs)]
    private static partial Regex SerialColumnName();
}
