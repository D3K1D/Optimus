using System.Text.RegularExpressions;

namespace OptimizationTool.Broker;

/// <summary>A folder the helper made for elevated work and holds until the session ends; dispose lets it go and removes it.</summary>
public interface IHeldWorkFolder : IDisposable
{
    string Path { get; }
}

/// <summary>
/// §21 review C3/C4 (rule R3): where the helper's elevated work happens. Nothing elevated reads, loads or runs from a place
/// a normal user can write to, so every folder here is a trusted chain under %ProgramData% (<see cref="TrustedChain"/>):
/// owner Administrators, a protected list where only SYSTEM and Administrators can write and the interactive user can read,
/// held (no delete sharing) while in use. <see cref="ParseRoot"/>: the plan parser's workers; <see cref="ReadRoot"/>: the
/// elevated read worker (it was the user's <c>%TEMP%\OptimusCommands</c>); <see cref="RunRoot"/>: one new folder per plan
/// session, the administrator steps' working folder and TEMP. The host's own scratch folder (in the user's temp folder) is
/// never used by the helper: its name only names the helper's folder, so both sides know it.
/// </summary>
internal static partial class PlanFolderTrust
{
    private static string AppRoot => Path.Combine(TrustedChain.ProgramData, "OptimizationTool");

    /// <summary>The helper's own parser workers' folders.</summary>
    public static string ParseRoot => Path.Combine(AppRoot, "plan-parse");

    /// <summary>The elevated read worker's folders (§21 review C4).</summary>
    public static string ReadRoot => Path.Combine(AppRoot, "admin-read");

    /// <summary>The administrator steps' folders, one per plan session (§21 review C3).</summary>
    public static string RunRoot => Path.Combine(AppRoot, "plan-run");

    [GeneratedRegex("^w-[0-9a-f]{16}$", RegexOptions.CultureInvariant)]
    private static partial Regex FolderName();

    /// <summary>
    /// The plan's administrator folder: <c>&lt;runRoot&gt;\&lt;the host folder's name&gt;</c>, created new (never adopted) in the
    /// trusted chain from <paramref name="trustRoot"/>, empty, and held with the chain until disposed, which removes it.
    /// Null when the host's folder name is not <c>w-&lt;16 hex&gt;</c>, the chain can't be held, or the folder already exists or
    /// doesn't come out trusted (folder_untrusted: nothing runs).
    /// </summary>
    public static IHeldWorkFolder? CreateRunFolder(ITrustedFileSystem fs, string trustRoot, string runRoot, string hostFolder)
    {
        string name;
        try { name = Path.GetFileName(Path.TrimEndingDirectorySeparator(hostFolder)); }
        catch (ArgumentException) { return null; }
        if (!FolderName().IsMatch(name)) return null;
        TrustedChain? chain = null;
        IHeldFolder? held = null;
        try
        {
            chain = TrustedChain.Open(fs, trustRoot, runRoot);
            var path = Path.Combine(chain.Path, name);
            if (fs.OpenFolder(path) is { } existing)
            {
                existing.Dispose();
                chain.Dispose();
                return null; // never adopted: an earlier session's leftover or anything else
            }
            held = fs.CreateFolder(path);
            if (!TrustPolicy.IsTrustedFolder(held.Facts) || Directory.EnumerateFileSystemEntries(path).Any())
            {
                held.Dispose();
                chain.Dispose();
                return null;
            }
            return new RunFolder(path, chain, held);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            held?.Dispose();
            chain?.Dispose();
            return null;
        }
    }

    private sealed class RunFolder(string path, TrustedChain chain, IHeldFolder held) : IHeldWorkFolder
    {
        private int _disposed;
        public string Path => path;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            held.Dispose();
            // What the steps left behind goes with the folder (best effort: a program still running may keep a file open).
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            chain.Dispose();
        }
    }
}
