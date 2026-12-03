namespace OptimizationTool.Engine.Commands;

/// <summary>
/// The free-text filter for command output (contracts/m9-ai-powers.md §21.5, §21.9 decision 1, §21.11 item 3). The user's,
/// the PC's and the domain's names become placeholders the AI can write back into commands; secrets are masked; paths and
/// network addresses are otherwise shown. The filtered text is what the AI gets AND what the user is shown (design v99).
/// Both members are pure and deterministic: the same input gives the same output, with no clock, no I/O and no state.
/// </summary>
public interface ICommandOutputFilter
{
    /// <summary>
    /// The text of one command's output as the AI and the user see it: control characters removed (tab kept), secrets
    /// masked, names replaced by <paramref name="map"/>'s placeholders, long lines split, and capped by <paramref name="caps"/>
    /// keeping the head and the tail. Never throws for any <paramref name="raw"/>; a line that cannot be scrubbed within the
    /// regex budget becomes <see cref="CommandOutputFilter.Unscrubbable"/> (fail closed, never raw text).
    /// </summary>
    FilteredOutput Filter(string raw, PlaceholderMap map, OutputCaps caps);

    /// <summary>
    /// A command the AI wrote with every placeholder of <paramref name="map"/> turned back into its real value. The host calls
    /// it before it parses, shows and hashes the command (commands are shown with real values). It is the exact inverse of
    /// <see cref="Filter"/> on the placeholders the filter produces (up to letter case: Windows names and paths ignore case,
    /// and the real value is written as the map holds it). Throws <see cref="PlaceholderExpansionException"/> instead of
    /// guessing: a mask that stands for many values (<c>&lt;secret&gt;</c>, <c>&lt;email&gt;</c>, …), a name placeholder the
    /// map does not hold, or a value that would break the command's quoting.
    /// </summary>
    string Expand(string command, PlaceholderMap map);
}

/// <summary>
/// One command's filtered output. <paramref name="OmittedLines"/>: lines left out by the cap (counted after long lines are
/// split and blank runs collapsed, i.e. lines as the AI would have seen them). <paramref name="MaskedSecrets"/>: masks put in
/// (secrets, emails, SIDs, BSSIDs, other devices' MAC addresses, and lines that became <see cref="CommandOutputFilter.Unscrubbable"/>); names replaced by
/// placeholders are not counted. <paramref name="Truncated"/>: the cap left something out.
/// </summary>
public sealed record FilteredOutput(string Text, int OmittedLines, int MaskedSecrets, bool Truncated);

/// <summary>
/// The per-command cap on what the AI and the user see. <paramref name="MaxChars"/> and <paramref name="MaxLines"/> bound the
/// whole text (the omitted-lines marker included); <paramref name="MaxLineChars"/> bounds one line, a longer line is split.
/// </summary>
public sealed record OutputCaps(int MaxChars, int MaxLines, int MaxLineChars)
{
    /// <summary>16 KiB, 400 lines, 1000 characters a line: room for a full <c>ipconfig /all</c> or <c>pnputil /enum-drivers</c>.</summary>
    public static OutputCaps Default { get; } = new(16_384, 400, 1_000);

    /// <summary>The smallest caps <see cref="CommandOutputFilter"/> accepts: one line plus the marker must fit.</summary>
    internal void Validate()
    {
        if (MaxLineChars < 32) throw new ArgumentOutOfRangeException(nameof(MaxLineChars), MaxLineChars, "At least 32.");
        if (MaxLines < 3) throw new ArgumentOutOfRangeException(nameof(MaxLines), MaxLines, "At least 3.");
        if (MaxChars < MaxLineChars + 64) throw new ArgumentOutOfRangeException(nameof(MaxChars), MaxChars, "At least MaxLineChars + 64.");
    }
}

/// <summary>
/// <see cref="ICommandOutputFilter.Expand"/> refused a command. <see cref="Code"/> is one of <see cref="MaskedValue"/>,
/// <see cref="UnknownPlaceholder"/>, <see cref="UnsafeValue"/> or <see cref="Timeout"/>; <see cref="Token"/> is the placeholder as the AI wrote it.
/// The message carries no real value.
/// </summary>
public sealed class PlaceholderExpansionException : Exception
{
    /// <summary>The command contains a mask (<c>&lt;secret&gt;</c>, <c>&lt;email&gt;</c>, <c>&lt;sid&gt;</c>, <c>&lt;bssid&gt;</c>, <c>&lt;macN&gt;</c>, <c>&lt;unscrubbable&gt;</c>): a mask cannot be turned back into its value.</summary>
    public const string MaskedValue = "masked_value";

    /// <summary>A name placeholder (<c>&lt;user…&gt;</c>, <c>&lt;pc…&gt;</c>, <c>&lt;domain…&gt;</c>) the map does not hold.</summary>
    public const string UnknownPlaceholder = "unknown_placeholder";

    /// <summary>The real value holds a quote, a backtick or <c>$</c>, so putting it into the text could change how the command parses.</summary>
    public const string UnsafeValue = "unsafe_value";

    /// <summary>The placeholder search ran out of its regex budget.</summary>
    public const string Timeout = "timeout";

    public PlaceholderExpansionException(string code, string token)
        : base($"The command cannot be expanded: {code} ({token}).")
    {
        Code = code;
        Token = token;
    }

    public string Code { get; }
    public string Token { get; }
}
