using System.Runtime.InteropServices;

namespace OptimizationTool.Windows.Storage;

/// <summary>
/// Makes cloud placeholders visible to this process (m9 §20.7; second-delivery answers E3-2): Windows can hide placeholder
/// attributes from a process, so the folder check, the tree and files.recycle would take an online-only OneDrive file for a
/// local one. The host calls <see cref="Expose()"/> once at start-up (RtlSetProcessPlaceholderCompatibilityMode with
/// PHCM_EXPOSE_PLACEHOLDERS). A failure is ignored: the checks then see what Windows shows by default.
/// </summary>
public static partial class PlaceholderMode
{
    /// <summary>PHCM_EXPOSE_PLACEHOLDERS.</summary>
    internal const sbyte ExposePlaceholders = 2;

    /// <summary>True when the mode was set; false when Windows refused it or does not have the call.</summary>
    public static bool Expose() => Expose(RtlSetProcessPlaceholderCompatibilityMode);

    /// <summary>The same through a seam (tests pass a fake; they never change the mode of their own process).</summary>
    internal static bool Expose(Func<sbyte, sbyte> set)
    {
        try { return set(ExposePlaceholders) >= 0; } // the previous mode, or PHCM_ERROR_INVALID_PARAMETER / PHCM_ERROR_NO_TEB (< 0)
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { return false; }
    }

    [LibraryImport("ntdll.dll")]
    private static partial sbyte RtlSetProcessPlaceholderCompatibilityMode(sbyte mode);
}
