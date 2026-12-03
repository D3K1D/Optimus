using System.Text;
using OptimizationTool.Engine.Commands;
using OptimizationTool.Transport.Logging;

namespace OptimizationTool.Windows.Commands;

/// <summary>
/// Native tools (spec kind <c>native</c>) are started by the HOST, never by PowerShell (§21.11 item 1; readonly-commands.md
/// §2b, §5): by the full path the host resolves itself (its own system directory + the bare file name), never from PATH or
/// the working folder; the spec's path is accepted only when it equals that resolution; the argv is checked again with the
/// classifier's own rules (<see cref="NativeArgvRules"/>) and passed as an explicit list.
/// </summary>
internal static class NativeTools
{
    /// <summary>A bare file name ending in <c>.exe</c>: no folder, drive, stream, wildcard or extra dot.</summary>
    public static bool IsBareExe(string name) =>
        name.Length > 4
        && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
        && name.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|', '\0']) < 0
        && !name[..^4].Contains('.')
        && name.Trim() == name;

    /// <summary>
    /// The full path to start for <paramref name="element"/>, or a refusal code (<see cref="CommandRunCodes"/>): the name must
    /// be a bare offered tool the classifier knows, the spec's path must equal the host's own resolution, the file must sit
    /// directly in System32 with no reparse point on it or above it (<see cref="ICommandHost.IsPlainFile"/>), and the argv
    /// must pass the tool's rules again.
    /// </summary>
    public static (string? Path, string? Code) Resolve(SpecElement element, IReadOnlySet<string> offered, ICommandHost host)
    {
        var name = element.Name;
        if (!IsBareExe(name) || !NativeArgvRules.IsKnown(name)) return (null, CommandRunCodes.NotOffered);
        if (!offered.Contains(name)) return (null, CommandRunCodes.NotOffered);
        var resolved = Path.Combine(host.SystemDirectory, name.ToLowerInvariant());
        if (element.Path is null || !Path.IsPathFullyQualified(element.Path) || !Same(element.Path, resolved)) return (null, CommandRunCodes.NativePath);
        if (!host.IsPlainFile(resolved)) return (null, CommandRunCodes.NativePath);
        if (element.Argv is null || NativeArgvRules.Check(name, element.Argv) is not null) return (null, CommandRunCodes.NativeArgument);
        return (resolved, null);
    }

    /// <summary>
    /// The read-only set's rule for a native tool's file: <paramref name="path"/> is a bare <c>.exe</c> directly in
    /// <paramref name="systemDirectory"/> (the real System32, a local fully qualified path named System32), written exactly as
    /// its full path; the file exists, is not a folder and is not a reparse point; and every folder from System32 up to the
    /// drive root exists and is not a reparse point. No link is followed: <paramref name="attributes"/> reads an item's own
    /// attributes (null = missing or unreadable, which refuses). Never throws.
    /// </summary>
    public static bool IsDirectSystemFile(string path, string systemDirectory, Func<string, FileAttributes?> attributes)
    {
        var refused = DirectSystemFileRefusal(path, systemDirectory, attributes);
        // Debug only (the offered check probes every manifest tool): the rule that refused, never the path.
        if (refused is not null) AppLog.Current.Debug($"command: native tool not a direct System32 file reason={refused}");
        return refused is null;
    }

    /// <summary>Null when the rule holds; else which part of it refused (a fixed key, or the exception type).</summary>
    private static string? DirectSystemFileRefusal(string path, string systemDirectory, Func<string, FileAttributes?> attributes)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path) || !Path.IsPathFullyQualified(systemDirectory)) return "not_full";
            if (path.StartsWith(@"\\", StringComparison.Ordinal) || systemDirectory.StartsWith(@"\\", StringComparison.Ordinal)) return "unc"; // UNC, \\?\, \\.\
            var system = systemDirectory.TrimEnd('\\');
            if (!string.Equals(Path.GetFullPath(system), system, StringComparison.OrdinalIgnoreCase)) return "system_not_canonical";
            if (!string.Equals(Path.GetFileName(system), "System32", StringComparison.OrdinalIgnoreCase)) return "not_system32";
            if (!string.Equals(Path.GetFullPath(path), path, StringComparison.OrdinalIgnoreCase)) return "not_canonical";
            var name = Path.GetFileName(path);
            if (!IsBareExe(name) || !string.Equals(Path.GetDirectoryName(path), system, StringComparison.OrdinalIgnoreCase)) return "not_direct_exe";
            if (attributes(path) is not { } file) return "missing";
            if ((file & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return "not_plain";
            for (var folder = system; folder is not null; folder = Path.GetDirectoryName(folder))
                if (attributes(folder) is not { } a || !a.HasFlag(FileAttributes.Directory) || a.HasFlag(FileAttributes.ReparsePoint)) return "folder_not_plain";
            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return ex.GetType().Name;
        }
    }

    /// <summary>An item's own attributes (a link's, never its target's); null when it is missing or unreadable.</summary>
    public static FileAttributes? OwnAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    private static bool Same(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    /// <summary>The console code page native tools write to a pipe (the OEM code page), else UTF-8.</summary>
    public static Encoding OutputEncoding() => Actions.Scripts.ScriptProcess.OutputEncoding();
}
