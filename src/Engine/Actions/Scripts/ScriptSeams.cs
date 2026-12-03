namespace OptimizationTool.Engine.Actions.Scripts;

// Seams kept from the retired approved scripts (m9 §5) that checklists and administrator plans still use: the restore
// point pre-step and the identity the output scrub removes.

/// <summary>Restore point before a checklist or administrator plan: availability on the card, and the outcome of making one.</summary>
public sealed record RestorePointAvailability(bool Available, string? Reason);

/// <param name="Result">created | reused | failed | declined.</param>
public sealed record RestorePointOutcome(string Result, DateTimeOffset? At)
{
    /// <summary>The restore point's broker session really ended (see <see cref="ElevatedResult.Ended"/>); null: already ended.</summary>
    public Task? Ended { get; init; }
}

/// <summary>The restore-point pre-step (<c>restore_point.create</c> through the elevated broker).</summary>
public interface IRestorePointStep
{
    RestorePointAvailability Availability();
    Task<RestorePointOutcome> CreateAsync(CancellationToken ct);
}

/// <summary>
/// Who and where this PC is, for the output scrub of command steps: every name is replaced where it appears.
/// <paramref name="DomainNames"/>: DNS domains (the primary DNS suffix), matched as whole words like the domain of
/// <see cref="PcNames"/>.
/// </summary>
public sealed record ScrubIdentity(IReadOnlyList<string> UserNames, IReadOnlyList<string> PcNames, IReadOnlyList<string> ProfilePaths,
    IReadOnlyList<string>? DomainNames = null)
{
    public static ScrubIdentity Current()
    {
        var users = new List<string> { Environment.UserName };
        var pcs = new List<string> { Environment.MachineName, Environment.UserDomainName };
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 0) users.Add(Path.GetFileName(profile.TrimEnd('\\')));
        return new ScrubIdentity(users.Where(u => u.Length > 1).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            pcs.Where(p => p.Length > 1).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), profile.Length > 0 ? [profile] : []);
    }

    /// <summary>Labels of a DNS domain that name nobody: they stay in output (a top-level or home-router suffix).</summary>
    private static readonly HashSet<string> CommonLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "com", "net", "org", "edu", "gov", "local", "lan", "home", "localdomain", "internal", "intra", "corp", "co", "uk",
        "de", "fr", "nl", "io", "arpa", "in-addr", "attlocal", "router", "fritz", "box", "domain", "workgroup",
    };

    /// <summary>PC makers whose name Windows setup often puts as owner or organisation.</summary>
    private static readonly HashSet<string> Makers = new(StringComparer.OrdinalIgnoreCase)
    {
        "hp", "hewlett-packard", "hewlett", "msi", "samsung", "toshiba", "sony", "gigabyte", "alienware", "razer", "fujitsu",
        "medion", "vaio", "huawei", "xiaomi", "lg", "dynabook", "panasonic", "intel", "oem",
    };

    /// <summary>
    /// This identity with the other names Windows holds (§21 review A5): the account's full name and each word of it, the
    /// registered owner and organisation, the Microsoft-account e-mail and its local part, as user names; the DNS domain
    /// and primary DNS suffix, and each of their labels that names something, as domains. Blank values are skipped.
    /// </summary>
    public ScrubIdentity WithNames(IEnumerable<string?>? fullNames = null, IEnumerable<string?>? owners = null,
        IEnumerable<string?>? emails = null, IEnumerable<string?>? dnsDomains = null)
    {
        var users = UserNames.ToList();
        foreach (var raw in fullNames ?? [])
        {
            var name = raw?.Trim();
            if (string.IsNullOrEmpty(name)) continue;
            users.Add(name);
            // "Jamie Q. Sample": the surname alone also identifies; short words and initials are dropped by the map's rules.
            users.AddRange(name.Split([' ', ',', '\t'], StringSplitOptions.RemoveEmptyEntries).Select(w => w.Trim('.', '(', ')')));
        }
        foreach (var raw in owners ?? [])
        {
            // Owner and organisation as a whole: an OEM's own name there ("Dell Inc.") is kept, it appears in hardware output.
            var name = raw?.Trim();
            if (string.IsNullOrEmpty(name)) continue;
            var first = name.Split(' ', ',', '.')[0];
            if (Engine.Commands.PlaceholderMap.CommonWords.Contains(first) || Makers.Contains(first)) continue;
            users.Add(name);
        }
        foreach (var raw in emails ?? [])
        {
            var email = raw?.Trim();
            if (string.IsNullOrEmpty(email)) continue;
            users.Add(email);
            var at = email.IndexOf('@');
            if (at > 0) users.Add(email[..at]);
        }
        var domains = (DomainNames ?? []).ToList();
        foreach (var raw in dnsDomains ?? [])
        {
            var domain = raw?.Trim().Trim('.');
            if (string.IsNullOrEmpty(domain)) continue;
            domains.Add(domain);
            // whoami /fqdn writes the labels apart (DC=corp,DC=example,DC=org): each label that names something.
            var labels = domain.Split('.');
            if (labels.Length > 1) domains.AddRange(labels.Where(l => !CommonLabels.Contains(l)));
        }
        static List<string> Clean(IEnumerable<string> names) =>
            [.. names.Where(n => n.Length > 1).Distinct(StringComparer.OrdinalIgnoreCase)];
        return this with { UserNames = Clean(users), DomainNames = Clean(domains) };
    }
}

/// <summary>The restore-point wiring shared by checklists and administrator plans. Null: no restore point (flag_off).</summary>
public sealed class ScriptOptions
{
    public IRestorePointStep? RestorePoint { get; init; }
}
