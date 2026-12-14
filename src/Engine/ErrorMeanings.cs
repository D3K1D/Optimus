using System.Globalization;

namespace OptimizationTool.Engine;

/// <summary>
/// A stable meaning key for the error codes Windows logs most often on update and install failures, so a card can say what a
/// code means instead of showing the bare number (the page maps the key to words; this table never holds user-facing text).
/// Codes are HRESULTs ("0x80073d02") or Win32 codes ("0x20", "32"); an HRESULT in the Win32 facility (0x8007xxxx) is looked up
/// by its Win32 code. Unknown codes have no key (null): the page shows the code alone, as before.
/// </summary>
public static class ErrorMeanings
{
    /// <summary>Win32 error codes (winerror.h), looked up directly and through HRESULT_FROM_WIN32.</summary>
    private static readonly Dictionary<int, string> Win32 = new()
    {
        [2] = "file_not_found",            // ERROR_FILE_NOT_FOUND
        [3] = "path_not_found",            // ERROR_PATH_NOT_FOUND
        [5] = "access_denied",             // ERROR_ACCESS_DENIED
        [8] = "out_of_memory",             // ERROR_NOT_ENOUGH_MEMORY
        [14] = "out_of_memory",            // ERROR_OUTOFMEMORY
        [32] = "file_in_use",              // ERROR_SHARING_VIOLATION
        [39] = "disk_full",                // ERROR_HANDLE_DISK_FULL
        [112] = "disk_full",               // ERROR_DISK_FULL
        [1058] = "service_disabled",       // ERROR_SERVICE_DISABLED
        [1168] = "not_found",              // ERROR_NOT_FOUND
        [1460] = "timed_out",              // ERROR_TIMEOUT
        [1603] = "install_failed",         // ERROR_INSTALL_FAILURE
        [1618] = "another_install_running", // ERROR_INSTALL_ALREADY_RUNNING
        [3010] = "restart_needed",         // ERROR_SUCCESS_REBOOT_REQUIRED
        [3017] = "restart_needed",         // ERROR_FAIL_REBOOT_REQUIRED
        [15603] = "package_dependency",    // ERROR_INSTALL_RESOLVE_DEPENDENCY_FAILED
        [15609] = "install_failed",        // ERROR_INSTALL_FAILED (app packages)
        [15618] = "app_in_use",            // ERROR_PACKAGES_IN_USE: the app or something it changes is in use
    };

    /// <summary>HRESULTs outside the Win32 facility: component servicing (CBS) and Windows Update (WU_E_*).</summary>
    private static readonly Dictionary<uint, string> HResults = new()
    {
        [0x800F081F] = "source_files_missing", // CBS_E_SOURCE_MISSING
        [0x800F0922] = "install_failed",       // CBS_E_INSTALLERS_FAILED
        [0x80240017] = "not_applicable",       // WU_E_NOT_APPLICABLE
        [0x80240022] = "install_failed",       // WU_E_ALL_UPDATES_FAILED
        [0x80240034] = "download_failed",      // WU_E_DOWNLOAD_FAILED
        [0x8024200B] = "install_failed",       // WU_E_UH_INSTALLERFAILURE
        [0x8024402C] = "no_connection",        // WU_E_PT_WINHTTP_NAME_NOT_RESOLVED
        [0x80244022] = "server_busy",          // WU_E_PT_HTTP_STATUS_SERVICE_UNAVAIL
    };

    /// <summary>Every key the table can return (for the page's word list and its tests).</summary>
    public static IReadOnlyList<string> Keys { get; } = [.. Win32.Values.Concat(HResults.Values).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    /// <summary>The meaning key of a code as Windows logs it ("0x80073d02", "0x0000009f", "32"), or null when unknown or unreadable.</summary>
    public static string? Of(string? code)
    {
        if (Parse(code) is not { } value) return null;
        if (HResults.TryGetValue(value, out var key)) return key;
        if ((value & 0xFFFF0000) == 0x80070000) return Win32.GetValueOrDefault((int)(value & 0xFFFF));
        return value <= 0xFFFF ? Win32.GetValueOrDefault((int)value) : null;
    }

    /// <summary>Device Manager problem codes (cfg.h CM_PROB_*), the code a device card shows.</summary>
    private static readonly Dictionary<int, string> Problems = new()
    {
        [1] = "not_configured",           // CM_PROB_NOT_CONFIGURED
        [10] = "cannot_start",            // CM_PROB_FAILED_START
        [12] = "resource_conflict",       // CM_PROB_NORMAL_CONFLICT
        [14] = "restart_needed",          // CM_PROB_NEED_RESTART
        [18] = "reinstall_driver",        // CM_PROB_REINSTALL
        [19] = "registry_problem",        // CM_PROB_REGISTRY
        [21] = "being_removed",           // CM_PROB_WILL_BE_REMOVED
        [22] = "disabled",                // CM_PROB_DISABLED
        [24] = "not_present",             // CM_PROB_DEVICE_NOT_THERE
        [28] = "no_driver",               // CM_PROB_FAILED_INSTALL: no driver is installed
        [29] = "disabled_by_firmware",    // CM_PROB_HARDWARE_DISABLED
        [31] = "driver_failed",           // CM_PROB_FAILED_ADD
        [32] = "driver_service_disabled", // CM_PROB_DISABLED_SERVICE
        [37] = "driver_failed",           // CM_PROB_FAILED_DRIVER_ENTRY
        [39] = "driver_missing_or_corrupt", // CM_PROB_DRIVER_FAILED_LOAD
        [43] = "device_reported_problem", // CM_PROB_FAILED_POST_START
        [45] = "not_connected",           // CM_PROB_PHANTOM
        [48] = "driver_blocked",          // CM_PROB_DRIVER_BLOCKED
        [52] = "unsigned_driver",         // CM_PROB_UNSIGNED_DRIVER
    };

    /// <summary>Every device problem key (for the page's word list and its tests).</summary>
    public static IReadOnlyList<string> ProblemKeys { get; } = [.. Problems.Values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    /// <summary>The meaning key of a Device Manager problem code, or null when it is not in the table.</summary>
    public static string? OfDeviceProblem(int code) => Problems.GetValueOrDefault(code);

    /// <summary>The code as a number: "0x…" is hex, plain digits are decimal. Null when it is not a 32-bit code.</summary>
    public static uint? Parse(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        var s = code.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(s.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hex) ? hex : null;
        if (uint.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var dec)) return dec;
        return int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var neg) ? unchecked((uint)neg) : null;
    }
}
