using System.Text.RegularExpressions;

namespace OptimizationTool.Engine.Commands;

/// <summary>
/// §21 review (B4 × C3), §21 final R: the one resolver of the programs a step starts, the same in the host and in the
/// helper, so the check looks at exactly the files the run starts. The guard lists each program as
/// <list type="bullet">
/// <item>a full path;</item>
/// <item><c>.\name</c> (or <c>.\sub\name</c>): relative to the step's own folder;</item>
/// <item>a bare name (<c>vendor-tool.exe</c>, <c>vendor-tool</c>): found on the step's own PATH, as the run finds it;</item>
/// <item><see cref="Optional"/> before a full or relative path: the current folder's copy of a bare file name, checked when it is there.</item>
/// </list>
/// Whoever runs the step resolves the list against the folder and the environment the step really runs with (the host's
/// plan scratch folder and the user's environment for a user step; the helper's admins-only folder and its from-scratch
/// environment for an administrator step) and holds every file it finds before the step starts.
/// </summary>
public static class StepProgramPath
{
    /// <summary>Marks a listed path checked only when the file is there (the current folder's copy of a bare file name).</summary>
    public const char Optional = '?';

    /// <summary>A program the step starts is not there when the step starts (download it in an earlier step).</summary>
    public const string Missing = "program_missing";

    /// <summary>A listed program can't be placed: a relative path outside the step's folder, or a bare name found nowhere.</summary>
    public const string Unresolved = "program_unresolved";

    /// <summary>A program is being written or is held by someone else, so it can't be checked.</summary>
    public const string Locked = "program_locked";

    /// <summary>
    /// The full path to check for <paramref name="program"/>: a full path as it is; <c>.\name</c> joined to
    /// <paramref name="folder"/>. Null when it can't be resolved (no folder, an empty, <c>.</c> or <c>..</c> part, a drive,
    /// a stream or a wildcard, or a result outside the folder): the step must then not run, never run unchecked.
    /// </summary>
    public static string? Resolve(string program, string? folder)
    {
        if (!program.StartsWith(@".\", StringComparison.Ordinal)) return program;
        if (string.IsNullOrEmpty(folder) || !Path.IsPathFullyQualified(folder)) return null;
        var rest = program[2..];
        var invalid = Path.GetInvalidFileNameChars();
        if (rest.Length == 0 || rest.Split('\\').Any(s => s.Length == 0 || s is "." or ".." || s.IndexOfAny(invalid) >= 0)) return null;
        string root, full;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            full = Path.GetFullPath(Path.Combine(root, rest));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        return full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase) && full.Length > root.Length + 1 ? full : null;
    }

    /// <summary>One program found for the check: its full path and the file held (null: no signature seam, it can't be read).</summary>
    public sealed record Found(string Path, IHeldProgram? Held);

    /// <summary>Every program found and held, or the refusal (<see cref="Missing"/>, <see cref="Unresolved"/>, <see cref="Locked"/>) with nothing held.</summary>
    public sealed record Lookup(IReadOnlyList<Found> Programs, string? Code)
    {
        public bool Ok => Code is null;
    }

    private static readonly Regex Extension = new(@"\.([A-Za-z0-9]{1,4})$", RegexOptions.CultureInvariant);
    private static readonly Regex VerbNoun = new(@"^[A-Za-z]+-[A-Za-z0-9_]+$", RegexOptions.CultureInvariant);
    private const string DefaultPathExt = ".COM;.EXE;.BAT;.CMD;.VBS;.VBE;.JS;.JSE;.WSF;.WSH;.MSC";

    /// <summary>
    /// §21 final R items 3, 5, 6: finds and holds every listed program as the step will start it, BEFORE the step starts.
    /// <paramref name="folder"/> and <paramref name="environment"/> are the ones the step runs with (PATH and PATHEXT come
    /// from it). Every program must be there: a missing one refuses the step (<see cref="Missing"/>), so a step can never
    /// download a program and start it unchecked; download it in one step and run it in the next. A bare name found nowhere
    /// is <see cref="Unresolved"/>, except a Verb-Noun name without an extension (a cmdlet) or a name whose current-folder
    /// copy was there. Without a signature seam (<paramref name="signatures"/> null) nothing can be read: each path is
    /// returned unheld (checked as invalid), and a bare name is the first place the run would look.
    /// </summary>
    public static Lookup Open(IEnumerable<string> listed, string? folder, Func<string, string?> environment, IProgramSignatures? signatures)
    {
        var found = new List<Found>();
        var presentInFolder = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Lookup Refuse(string code)
        {
            foreach (var f in found) f.Held?.Dispose();
            return new Lookup([], code);
        }
        void Add(string path, IHeldProgram? held)
        {
            // The same file reached two ways (a bare name and its folder's copy) is checked once.
            if (found.Any(f => f.Path.Equals(path, StringComparison.OrdinalIgnoreCase))) held?.Dispose();
            else found.Add(new Found(path, held));
        }
        foreach (var entry in listed)
        {
            var optional = entry.StartsWith(Optional);
            var item = optional ? entry[1..] : entry;
            var bare = item.Length > 0 && item.IndexOfAny(['\\', '/']) < 0 && !(item.Length >= 2 && item[1] == ':');
            if (bare && !optional)
            {
                if (Path.GetFileName(item) != item || item.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || item.IndexOfAny(['*', '?']) >= 0)
                    return Refuse(Unresolved);
                var cmdlet = !Extension.IsMatch(item) && VerbNoun.IsMatch(item);
                if (signatures is null && cmdlet) continue; // nothing can be read: a Verb-Noun name is taken as the cmdlet
                string? hit = null;
                HeldProgramResult? opened = null;
                foreach (var candidate in Candidates(item, folder, environment))
                {
                    var o = signatures?.Open(candidate) ?? new HeldProgramResult(null, null);
                    if (o.Problem == HeldProgramResult.Missing) continue;
                    (hit, opened) = (candidate, o);
                    break;
                }
                if (hit is null || opened is null)
                {
                    // Nothing on the PATH: a Verb-Noun name is a cmdlet, and a file the shell found in the current folder is checked above.
                    if (cmdlet || presentInFolder.Contains(item)) continue;
                    return Refuse(Unresolved);
                }
                if (opened.Problem == HeldProgramResult.Locked) return Refuse(Locked);
                Add(hit, opened.Held);
                continue;
            }
            if (Resolve(item, folder) is not { } program)
            {
                if (optional) continue; // the current folder's copy can't be there; the name itself is looked up next
                return Refuse(Unresolved);
            }
            var result = signatures?.Open(program) ?? new HeldProgramResult(null, null);
            if (result.Problem == HeldProgramResult.Missing)
            {
                if (optional) continue;
                return Refuse(Missing);
            }
            if (result.Problem == HeldProgramResult.Locked) return Refuse(Locked);
            if (optional) presentInFolder.Add(Path.GetFileName(program));
            Add(program, result.Held);
        }
        return new Lookup(found, null);
    }

    /// <summary>
    /// Where the run looks for a bare name, in order: each folder of the step's PATH (a relative one joined to the step's
    /// folder), the name itself when it has an extension, else the name with .ps1 then each PATHEXT extension.
    /// </summary>
    internal static IEnumerable<string> Candidates(string name, string? folder, Func<string, string?> environment)
    {
        var exts = Extension.IsMatch(name)
            ? new List<string> { "" }
            : new List<string> { ".ps1" }.Concat((environment("PATHEXT") is { Length: > 0 } pe ? pe : DefaultPathExt)
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(e => e.StartsWith('.') && e.Length > 1)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var raw in (environment("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dir = raw.Trim('"');
            if (dir.Length == 0 || dir.IndexOfAny(Path.GetInvalidPathChars()) >= 0) continue;
            if (!Path.IsPathFullyQualified(dir))
            {
                if (string.IsNullOrEmpty(folder) || !Path.IsPathFullyQualified(folder)) continue;
                dir = Path.Combine(folder, dir);
            }
            string full;
            try { full = Path.GetFullPath(dir); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            foreach (var ext in exts) yield return Path.Combine(full, name + ext);
        }
    }

    /// <summary>
    /// §21 final R item 2: an environment as the guard reads it for a step that runs in <paramref name="folder"/>. A value
    /// that is the folder (TEMP and TMP of an administrator step) or a path inside it reads as <c>.</c> or <c>.\rest</c>,
    /// the step's own folder; the host and the helper so list the same programs, and each resolves them against the folder
    /// its step really runs in. Every other value is exactly the step's.
    /// </summary>
    public static Func<string, string?> GuardEnvironment(IReadOnlyDictionary<string, string> environment, string folder)
    {
        var root = folder.TrimEnd('\\');
        return name =>
        {
            if (!environment.TryGetValue(name, out var v)) return null;
            var t = v.Trim().TrimEnd('\\');
            if (t.Equals(root, StringComparison.OrdinalIgnoreCase)) return ".";
            return t.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase) ? ".\\" + t[(root.Length + 1)..] : v;
        };
    }
}
