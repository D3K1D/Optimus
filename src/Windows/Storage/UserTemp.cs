using System.Runtime.InteropServices;
using System.Text;
using OptimizationTool.Transport.Logging;

namespace OptimizationTool.Windows.Storage;

/// <summary>
/// The user's temporary folder for the folder check, the tree and files.recycle (m9 §20.7; second-delivery answers E3-5).
/// Worked out here in the host, the user's own process, never in the administrator helper (an over-the-shoulder prompt
/// runs it as another account). GetTempPath2W is asked, and its answer is taken only when it is local app data\Temp itself or a
/// folder inside it (§21 review D5), where Windows puts the user's TEMP; a TMP or TEMP handed down from whatever started the
/// host and pointing anywhere else (also elsewhere in local app data) is not trusted, and local app data\Temp is used instead.
/// </summary>
internal static class UserTemp
{
    /// <summary>The user's temporary folder (full path, no trailing separator), or null when the local app data folder is unknown.</summary>
    public static string? Folder() =>
        Choose(TempPath2(), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify));

    /// <summary>
    /// <paramref name="candidate"/> when it is <paramref name="localAppData"/>\Temp or a folder inside it; otherwise
    /// localAppData\Temp; null when localAppData is not a full local path.
    /// </summary>
    internal static string? Choose(string? candidate, string? localAppData)
    {
        var local = Full(localAppData);
        if (local is null)
        {
            AppLog.Current.Info("storage: user temp folder unknown reason=no_local_app_data");
            return null;
        }
        var known = local + "\\Temp";
        var temp = Full(candidate);
        if (temp is not null && (string.Equals(temp, known, StringComparison.OrdinalIgnoreCase)
                                 || temp.StartsWith(known + "\\", StringComparison.OrdinalIgnoreCase)))
            return temp;
        // Never either path: only why the candidate was not taken.
        AppLog.Current.Info($"storage: user temp falls back to the known folder reason={(candidate is null ? "no_candidate" : temp is null ? "not_full_local" : "outside_known")}");
        return known;
    }

    private static string? Full(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        try
        {
            var full = Path.GetFullPath(path);
            return full.Length > 3 ? full.TrimEnd('\\', '/') : full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    /// <summary>GetTempPath2W (Windows 11 and updated Windows 10); where it is missing, .NET's own temp path.</summary>
    private static string? TempPath2()
    {
        try
        {
            var buffer = new StringBuilder(MaxPath + 1);
            var n = GetTempPath2W((uint)buffer.Capacity, buffer);
            if (n == 0 || n > buffer.Capacity)
            {
                AppLog.Current.Info($"storage: GetTempPath2W gave no path win32={(n == 0 ? Marshal.GetLastWin32Error() : 0)} length={n}");
                return null;
            }
            return buffer.ToString();
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            AppLog.Current.Info($"storage: GetTempPath2W missing (the .NET temp path is the candidate) reason={ex.GetType().Name}");
            return Path.GetTempPath();
        }
    }

    private const int MaxPath = 260;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetTempPath2W(uint length, StringBuilder buffer);
}
