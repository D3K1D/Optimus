using System.Text;
using System.Text.RegularExpressions;

namespace OptimizationTool.Engine.Commands;

/// <summary>What a folded path names, after <see cref="StepGuardPaths.Normalize"/>.</summary>
internal enum GuardPathKind
{
    /// <summary>A full file-system path: <see cref="GuardPath.Segments"/> starts with the drive (<c>C:</c>).</summary>
    FileSystem,
    /// <summary>A registry key: <see cref="GuardPath.Segments"/> starts with the short hive name (<c>HKLM</c>).</summary>
    Registry,
    /// <summary>Another provider (<c>Env:</c>, <c>Cert:</c>, <c>Alias:</c>, …).</summary>
    Other,
    /// <summary>Relative to the plan's scratch folder (no <c>..</c>): every approved step runs in a fresh, empty, app-made folder
    /// per plan (<c>ICommandStepRunner.CreateFolder</c>), never a protected place.</summary>
    Scratch,
    /// <summary>Cannot be placed from constants (drive-relative <c>C:x</c>, <c>..</c> from an unknown folder, no profile): the target is unknown.</summary>
    Unknown,
}

internal sealed record GuardPath(GuardPathKind Kind, IReadOnlyList<string> Segments);

/// <summary>
/// The protected places of sg-3 (block-list.md §0.3, §0.4, §4) and the normalising of a folded path. Pure: every place is
/// built from <see cref="ClassifyContext"/> (its Windows folder and environment), nothing is read from the disk.
/// <para>Protected file-system places: every drive root; the Windows folder and everything in it except the cleanup
/// folders; Program Files (both), Common Files, ProgramData and ProgramData\Microsoft; Users, every profile and its
/// AppData, AppData\Local, AppData\LocalLow, AppData\Roaming, Desktop, Documents, Downloads, Music, Pictures, Videos,
/// OneDrive and Favorites; the boot and recovery folders on the system drive (and in them), and any drive the same step
/// mounted as the EFI partition. A target hits a place when it is the place, an ancestor of it, every child of it
/// (<c>place\*</c>), or (Windows, boot) anything inside it.</para>
/// </summary>
internal sealed class StepGuardPaths
{
    private sealed record Place(string[] Segments, bool Inside);

    private static readonly string[] ProfileFolders =
        ["AppData", @"AppData\Local", @"AppData\LocalLow", @"AppData\Roaming", "Desktop", "Documents", "Downloads", "Music",
         "Pictures", "Videos", "OneDrive", "Favorites"];

    /// <summary>The Windows folder's cleanup folders (block-list.md §0.4 "allowlist"): what is inside them may be deleted.</summary>
    private static readonly string[] Cleanup =
        ["Temp", @"SoftwareDistribution\Download", "Prefetch", @"Logs\CBS", "LiveKernelReports", "Minidump"];

    private static readonly string[] BootFolders = ["Recovery", "Boot", "bootmgr", "System Volume Information", "$WinREAgent", "EFI"];

    private static readonly string[][] RegistryPlaces =
    [
        .. new[]
        {
            "HKLM", @"HKLM\SYSTEM", @"HKLM\SOFTWARE", @"HKLM\SAM", @"HKLM\SECURITY", @"HKLM\BCD00000000", @"HKLM\HARDWARE",
            @"HKLM\SOFTWARE\Classes", @"HKLM\SOFTWARE\Microsoft", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion",
            @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList",
            @"HKLM\SYSTEM\CurrentControlSet", @"HKLM\SYSTEM\ControlSet00*", @"HKLM\SYSTEM\Setup", @"HKLM\SYSTEM\MountedDevices",
            @"HKLM\SYSTEM\*\Control", @"HKLM\SYSTEM\*\Control\Session Manager", @"HKLM\SYSTEM\*\Control\Lsa",
            @"HKLM\SYSTEM\*\Control\Class", @"HKLM\SYSTEM\*\Services",
            "HKU", @"HKU\.DEFAULT", @"HKU\S-1-5-18", @"HKU\S-1-5-19", @"HKU\S-1-5-20", "HKCU", @"HKCU\Software",
            @"HKCU\Software\Classes", @"HKCU\Software\Microsoft", "HKCR", "HKCC",
        }.Select(s => s.Split('\\')),
    ];

    private readonly ClassifyContext ctx;
    private readonly List<Place> places = [];
    private readonly string[] windows;
    private readonly List<string[]> system = [];

    public StepGuardPaths(ClassifyContext ctx)
    {
        this.ctx = ctx;
        var win = ctx.WindowsFolder();
        Drive = Regex.IsMatch(win, @"^[A-Za-z]:\\", RegexOptions.CultureInvariant) ? char.ToUpperInvariant(win[0]) + ":" : "C:";
        windows = Split(win) ?? [Drive, "Windows"];
        Add(windows, inside: true);
        var pf = Env("ProgramFiles") ?? Drive + @"\Program Files";
        var pf86 = Env("ProgramFiles(x86)") ?? Drive + @"\Program Files (x86)";
        foreach (var p in new[] { pf, pf86, Env("ProgramW6432") })
        {
            if (Split(p) is not { } s) continue;
            Add(s, inside: false);
            Add([.. s, "Common Files"], inside: false);
            system.Add(s);
        }
        foreach (var p in new[] { Env("CommonProgramFiles"), Env("CommonProgramFiles(x86)"), Env("CommonProgramW6432") })
            if (Split(p) is { } s) Add(s, inside: false);
        var data = Split(Env("ProgramData") ?? Drive + @"\ProgramData");
        if (data is not null)
        {
            Add(data, inside: false);
            Add([.. data, "Microsoft"], inside: false);
        }
        string[] users = [Drive, "Users"];
        Add(users, inside: false);
        AddProfile([.. users, "*"]);
        if (Split(Env("USERPROFILE")) is { } profile) AddProfile(profile);
        foreach (var name in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
            if (Split(Env(name)) is { } od) Add(od, inside: false);
        foreach (var b in BootFolders) Add([Drive, b], inside: true);
        system.Add(windows);
    }

    /// <summary>The system drive (<c>C:</c>).</summary>
    public string Drive { get; }

    /// <summary>Drive letters the step mounted as the EFI partition (<c>mountvol X: /s</c>): everything on them is protected.</summary>
    public HashSet<string> EfiDrives { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string? Env(string name)
    {
        var v = ctx.Env(name);
        return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
    }

    /// <summary>A value the step reads when it runs: from the environment it runs with (§21 final R item 2).</summary>
    public string? RunEnv(string name)
    {
        var v = ctx.RunEnv(name);
        return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
    }

    private void Add(string[] segments, bool inside) => places.Add(new Place(segments, inside));

    private void AddProfile(string[] profile)
    {
        Add(profile, inside: false);
        foreach (var f in ProfileFolders) Add([.. profile, .. f.Split('\\')], inside: false);
    }

    /// <summary>An absolute path's segments (<c>C:</c>, …), or null when it is not one.</summary>
    private static string[]? Split(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var p = path.Trim().Replace('/', '\\');
        if (!Regex.IsMatch(p, @"^[A-Za-z]:\\", RegexOptions.CultureInvariant)) return null;
        var segs = p.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        segs[0] = segs[0].ToUpperInvariant();
        return segs;
    }

    // ---- Normalising.

    private static readonly Regex FileSystemProvider = new(@"^(Microsoft\.PowerShell\.Core\\)?FileSystem::", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RegistryProvider = new(@"^(Microsoft\.PowerShell\.Core\\)?Registry::", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RegistryDrive = new(@"^(HKLM|HKCU|HKCR|HKU|HKCC|HKEY_[A-Z_]+):?(\\|/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex OtherProvider = new(@"^[A-Za-z][A-Za-z0-9_]+:", RegexOptions.CultureInvariant);
    /// <summary>Any other provider-qualified path (<c>Microsoft.PowerShell.Core\Function::x</c>).</summary>
    private static readonly Regex QualifiedProvider = new(@"^[A-Za-z0-9_.]+\\[A-Za-z][A-Za-z0-9_]*::", RegexOptions.CultureInvariant);

    /// <summary>
    /// Places a folded path. <paramref name="cwd"/>: the folder the step moved to (<c>Set-Location</c> with a constant),
    /// null for the plan's scratch folder, <c>.\sub</c> for a subfolder of it, or <see cref="UnknownFolder"/> after a move
    /// that could not be folded.
    /// </summary>
    public GuardPath Normalize(string raw, string? cwd)
    {
        var s = raw.Trim();
        if (s.Length == 0) return new GuardPath(GuardPathKind.Other, []);
        s = FileSystemProvider.Replace(s, "");
        var reg = RegistryProvider.Match(s);
        if (reg.Success) return Registry(s[reg.Length..]);
        if (RegistryDrive.IsMatch(s)) return Registry(s);
        if (OtherProvider.IsMatch(s) || QualifiedProvider.IsMatch(s)) return new GuardPath(GuardPathKind.Other, []);
        s = s.Replace('/', '\\');
        if (s == "~" || s.StartsWith(@"~\", StringComparison.Ordinal))
        {
            var home = Env("USERPROFILE");
            if (home is null) return Unknown;
            s = home + s[1..];
        }
        string full;
        if (s.Length >= 2 && char.IsAsciiLetter(s[0]) && s[1] == ':')
        {
            if (s.Length == 2 || s[2] != '\\') return Unknown; // C: and C:x are relative to that drive's current folder
            full = s;
        }
        else if (s.StartsWith('\\'))
        {
            full = Drive + s;
        }
        else
        {
            if (ReferenceEquals(cwd, UnknownFolder)) return Unknown;
            if (cwd is not null && cwd.StartsWith(@".\", StringComparison.Ordinal))
            {
                // §21 final R item 6: a subfolder of the step's own folder (Set-Location .\sub): joined to it, .. folded; a
                // path that climbs out of the step's folder can't be placed.
                var parts = cwd[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries).ToList();
                foreach (var part in s.Split('\\', StringSplitOptions.RemoveEmptyEntries))
                {
                    var t = part.Trim();
                    if (t == ".") continue;
                    if (t.Trim('.').Length == 0 && t.Contains("..", StringComparison.Ordinal))
                    {
                        if (t != ".." || parts.Count == 0) return Unknown;
                        parts.RemoveAt(parts.Count - 1);
                        continue;
                    }
                    parts.Add(part);
                }
                return new GuardPath(GuardPathKind.Scratch, parts);
            }
            if (cwd is null)
            {
                var parts = s.Split('\\', StringSplitOptions.RemoveEmptyEntries);
                return parts.Any(p => p.Trim().Trim('.').Length == 0 && p.Contains("..", StringComparison.Ordinal))
                    ? Unknown
                    : new GuardPath(GuardPathKind.Scratch, parts);
            }
            full = cwd.TrimEnd('\\') + "\\" + s;
        }
        var segs = new List<string>();
        foreach (var raw2 in full.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            var seg = raw2;
            if (segs.Count == 0) { segs.Add(seg.ToUpperInvariant()); continue; }
            var colon = seg.IndexOf(':');
            if (colon >= 0) seg = seg[..colon]; // NTFS stream syntax: X::$DATA, X:stream
            if (seg == "." || seg.Length == 0) continue;
            if (seg == "..") { if (segs.Count > 1) segs.RemoveAt(segs.Count - 1); continue; }
            var trimmed = seg.TrimEnd('.', ' ');
            if (trimmed.Length == 0) continue; // "..." and the like: Windows drops trailing dots
            segs.Add(trimmed);
        }
        return new GuardPath(GuardPathKind.FileSystem, segs);
    }

    /// <summary>A marker for <see cref="Normalize"/>'s cwd: the step moved to a folder that cannot be worked out.</summary>
    public static readonly string UnknownFolder = new('?', 1);

    private static readonly GuardPath Unknown = new(GuardPathKind.Unknown, []);

    private static GuardPath Registry(string s)
    {
        var segs = s.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (segs.Count == 0) return Unknown;
        var hive = segs[0].TrimEnd(':').ToUpperInvariant();
        segs[0] = hive switch
        {
            "HKEY_LOCAL_MACHINE" => "HKLM",
            "HKEY_CURRENT_USER" => "HKCU",
            "HKEY_CLASSES_ROOT" => "HKCR",
            "HKEY_USERS" => "HKU",
            "HKEY_CURRENT_CONFIG" => "HKCC",
            _ => hive,
        };
        return new GuardPath(GuardPathKind.Registry, segs);
    }

    // ---- Matching.

    /// <summary>
    /// Whether a target hits a protected place: the place itself, an ancestor, every child of it, or (Windows, boot
    /// folders, a mounted EFI partition) anything inside it. Moves and renames follow the same rule.
    /// </summary>
    public bool Hit(GuardPath p)
    {
        if (p.Kind != GuardPathKind.FileSystem) return false;
        foreach (var (cand, folder) in Candidates(p.Segments))
        {
            if (cand.Count <= 1) return true; // a drive root, or every child of one
            if (EfiDrives.Contains(cand[0])) return true;
            foreach (var place in places)
            {
                if (cand.Count <= place.Segments.Length)
                {
                    if (Prefix(cand, place.Segments, cand.Count)) return true;
                }
                // Inside Windows and the boot folders everything counts, moves and renames too (§21 review B8).
                else if (place.Inside && !folder && Prefix(cand, place.Segments, place.Segments.Length) && !Cleanable(cand))
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>The target itself, and when it is "every child" (<c>X\*</c>, <c>X\*.*</c>) the folder X too, which then
    /// counts as the place itself or an ancestor only (emptying a cleanup folder stays allowed).</summary>
    private static IEnumerable<(IReadOnlyList<string> Segments, bool Folder)> Candidates(IReadOnlyList<string> segs)
    {
        yield return (segs, false);
        if (segs.Count > 1 && segs[^1] is "*" or "*.*") yield return (segs.Take(segs.Count - 1).ToList(), true);
    }

    private static bool Prefix(IReadOnlyList<string> target, string[] place, int count)
    {
        for (var i = 0; i < count; i++)
            if (!SegmentMatch(target[i], place[i])) return false;
        return true;
    }

    /// <summary>Strictly inside a cleanup folder of Windows, spelled without wildcards up to it (or MEMORY.DMP itself).</summary>
    private bool Cleanable(IReadOnlyList<string> p)
    {
        if (p.Count == windows.Length + 1 && p[^1].Equals("MEMORY.DMP", StringComparison.OrdinalIgnoreCase) && Literal(p, p.Count)) return true;
        foreach (var c in Cleanup)
        {
            string[] folder = [.. windows, .. c.Split('\\')];
            if (p.Count <= folder.Length || !Literal(p, folder.Length)) continue;
            var same = true;
            for (var i = 0; i < folder.Length && same; i++) same = p[i].Equals(folder[i], StringComparison.OrdinalIgnoreCase);
            if (same) return true;
        }
        return false;

        static bool Literal(IReadOnlyList<string> p, int count)
        {
            for (var i = 0; i < count; i++)
                if (HasWildcard(p[i]) || Short83.IsMatch(p[i])) return false;
            return true;
        }
    }

    /// <summary>Under the Windows folder or Program Files: deleting or writing there needs administrator rights.</summary>
    public bool IsSystem(GuardPath p) =>
        p.Kind == GuardPathKind.FileSystem && system.Any(s => p.Segments.Count >= s.Length && Prefix(p.Segments, s, s.Length));

    /// <summary>A protected registry key or an ancestor of one (deleting, unloading, replacing it).</summary>
    public static bool RegistryHit(GuardPath p) =>
        p.Kind == GuardPathKind.Registry
        && RegistryPlaces.Any(k => p.Segments.Count <= k.Length && Prefix(p.Segments, k, p.Segments.Count));

    /// <summary>A key outside the user's own hive: writing it needs administrator rights.</summary>
    public static bool RegistryAdmin(GuardPath p) =>
        p.Kind == GuardPathKind.Registry && p.Segments.Count > 0 && p.Segments[0] is "HKLM" or "HKU" or "HKCR" or "HKCC";

    /// <summary>Registry places whose values are network settings.</summary>
    public static bool RegistryNetwork(GuardPath p)
    {
        if (p.Kind != GuardPathKind.Registry) return false;
        var s = string.Join('\\', p.Segments);
        return s.Contains(@"\Internet Settings", StringComparison.OrdinalIgnoreCase)
            || s.Contains(@"\Tcpip\Parameters", StringComparison.OrdinalIgnoreCase)
            || s.Contains(@"\Tcpip6\Parameters", StringComparison.OrdinalIgnoreCase)
            || s.Contains(@"\Dnscache\Parameters", StringComparison.OrdinalIgnoreCase);
    }

    // ---- Autostart places (S-2): what Windows starts on its own at the next sign-in or start.

    private static readonly string[][] AutostartFolder = [["Start Menu", "Programs", "Startup"]];

    /// <summary>A file in (or the folder itself of) a Startup folder, the user's or all users': Windows opens every file
    /// there at sign-in.</summary>
    public static bool Autostart(GuardPath p)
    {
        if (p.Kind != GuardPathKind.FileSystem) return false;
        foreach (var f in AutostartFolder)
            for (var i = 1; i + f.Length <= p.Segments.Count; i++)
                if (Enumerable.Range(0, f.Length).All(k => SegmentMatch(p.Segments[i + k], f[k]))) return true;
        return false;
    }

    private static readonly string[] RunKeys = ["Run", "RunOnce", "RunOnceEx", "RunServices", "RunServicesOnce"];

    /// <summary>
    /// Whether a registry value written at <paramref name="p"/> with the name <paramref name="name"/> (null: not known) is a
    /// command Windows starts later: any value of a Run or RunOnce key (HKCU, HKLM, HKU\*, 32-bit view, the Explorer policy),
    /// Winlogon's Shell and Userinit, and an Image File Execution Options Debugger.
    /// </summary>
    public static bool AutostartValue(GuardPath p, string? name)
    {
        if (p.Kind != GuardPathKind.Registry || p.Segments.Count < 2) return false;
        var segs = p.Segments.Skip(p.Segments[0] == "HKU" ? 2 : 1).ToList();
        if (p.Segments[0] is not ("HKCU" or "HKLM" or "HKU")) return false;
        if (segs.Count > 1 && SegmentMatch(segs[1], "Wow6432Node")) segs.RemoveAt(1);
        bool Starts(params string[] want) => segs.Count >= want.Length && want.Select((w, i) => SegmentMatch(segs[i], w)).All(x => x);
        bool Is(params string[] want) => segs.Count == want.Length && Starts(want);
        bool Named(params string[] names) => name is null || names.Any(n => SegmentMatch(name, n));
        foreach (var run in RunKeys)
            if (Is("Software", "Microsoft", "Windows", "CurrentVersion", run)) return true;
        if (Is("Software", "Microsoft", "Windows", "CurrentVersion", "Policies", "Explorer", "Run")) return true;
        if (Is("Software", "Microsoft", "Windows NT", "CurrentVersion", "Winlogon")) return Named("Shell", "Userinit");
        if (segs.Count == 6 && Starts("Software", "Microsoft", "Windows NT", "CurrentVersion", "Image File Execution Options"))
            return Named("Debugger");
        return false;
    }

    private static readonly Regex Short83 = new(@"^([^~]{1,6})~[0-9]+(\.[^.]{0,3})?$", RegexOptions.CultureInvariant);

    internal static bool HasWildcard(string s) => s.IndexOfAny(['*', '?', '[']) >= 0;

    /// <summary>One segment of a target against one of a place (<c>*</c> there = any name). An 8.3 short name
    /// (<c>PROGRA~1</c>) matches every long name it could stand for; wildcards match as PowerShell's do.</summary>
    private static bool SegmentMatch(string target, string place)
    {
        if (place == "*") return true;
        var m = Short83.Match(target);
        if (m.Success) target = m.Groups[1].Value + "*";
        if (HasWildcard(place)) return Glob(place, target) || Glob(target, place);
        return HasWildcard(target) ? Glob(target, place) : target.Equals(place, StringComparison.OrdinalIgnoreCase);
    }

    private static bool Glob(string pattern, string text)
    {
        var sb = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            switch (c)
            {
                case '*': sb.Append(".*"); break;
                case '?': sb.Append('.'); break;
                case '[':
                    var end = pattern.IndexOf(']', i + 1);
                    if (end < 0) return true; // unclosed: cannot tell, so it may match
                    sb.Append('[');
                    foreach (var x in pattern[(i + 1)..end]) sb.Append(x == '-' ? "-" : Regex.Escape(x.ToString()));
                    sb.Append(']');
                    i = end;
                    break;
                default: sb.Append(Regex.Escape(c.ToString())); break;
            }
        }
        sb.Append('$');
        try { return Regex.IsMatch(text, sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)); }
        catch (ArgumentException) { return true; }
        catch (RegexMatchTimeoutException) { return true; }
    }
}
