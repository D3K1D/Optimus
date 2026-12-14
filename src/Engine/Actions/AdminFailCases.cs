namespace OptimizationTool.Engine.Actions;

/// <summary>
/// The ONE table from a helper failure's code to its user-facing case (m9 §20.12; the design's adminFail keys, v93). The
/// host sends the code and this case (<c>adminCase</c>) wherever an administrator plan, script or checks request ends
/// without anything written: the operation's error, the plan's error, the checks request and the card's fix. The fixture
/// keeps a copy (ui/js/adapter-fixture-actions.js, ADMIN_FAIL_CASES), checked against this one by a test.
/// A code that is not here keeps its own words (a handler's refusal, a changed script, the helper's guard): see <see cref="OwnWords"/>.
/// </summary>
public static class AdminFailCases
{
    public const string HelperMissing = "helperMissing", WindowsBlocked = "windowsBlocked", PromptDeclined = "promptDeclined", Cancelled = "cancelled",
        OtherAccount = "otherAccount", NoStart = "noStart", TooLong = "tooLong", Busy = "busy", Internal = "internal", Managed = "managed";

    /// <summary>The ten keys, in the design's order (cases 1–10).</summary>
    public static IReadOnlyList<string> Keys { get; } =
        [HelperMissing, WindowsBlocked, PromptDeclined, Cancelled, OtherAccount, NoStart, TooLong, Busy, Internal, Managed];

    /// <summary>code → case.</summary>
    public static IReadOnlyDictionary<string, string> Table { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // 1. Administrator changes aren't available on this PC: the helper is missing or not the expected program, the host
        //    isn't the installed one beside it, they don't match, or its journal fails the trust check or can't be written.
        ["broker_missing"] = HelperMissing,
        ["broker_mismatch"] = HelperMissing,
        ["server_mismatch"] = HelperMissing,
        ["session_mismatch"] = HelperMissing,
        ["version_mismatch"] = HelperMissing,
        ["journal_failed"] = HelperMissing,
        // S-12: the helper's file or folders are not administrator-only (a source or bin\ build), so it was never started.
        ["untrusted_folder"] = HelperMissing,
        // 2. Windows did not let it start (ShellExecute failed with something other than a cancel).
        ["broker_not_started"] = WindowsBlocked,
        // 3. The user said no at Windows' prompt.
        ["uac_cancelled"] = PromptDeclined,
        // 4. The user cancelled in the helper's window.
        ["broker_cancelled"] = Cancelled,
        // 5. Another administrator account answered.
        ["different_admin"] = OtherAccount,
        // 6. It did not start or answer in time (the connect wait; an answer that never came).
        ["broker_timeout"] = NoStart,
        // 7. It took too long: a write past its watchdog, the engine's deadline, a check's watchdog, a script out of time.
        ["write_timeout"] = TooLong,
        ["timeout"] = TooLong,
        // 8. Another administrator task is still running: the journal lock, or the one-helper exclusion.
        ["journal_busy"] = Busy,
        ["helper_busy"] = Busy,
        // 9. Something went wrong inside Optimus: a request the helper could not use, or a session that ended before it ran.
        ["bad_request"] = Internal,
        ["bad_nonce"] = Internal,
        ["nonce_reuse"] = Internal,
        ["replayed"] = Internal,
        ["plan_mismatch"] = Internal,
        ["action_not_allowed"] = Internal,
        ["check_not_allowed"] = Internal,
        ["serialisation"] = Internal,
        ["malformed"] = Internal,
        ["interrupted"] = Internal,
        ["broker_exited"] = Internal,
        // 10. Managed by the organisation: a script policy set by Group Policy, or one that changed since the approval.
        ["managed"] = Managed,
        ["policy_changed"] = Managed,
    };

    /// <summary>
    /// Codes on the helper paths that keep their own words instead of a case (the report lists them): the handler's or the
    /// helper's own refusal of this one change, a script that changed or that the helper's guard refused, a result that
    /// is unclear because something may have run, and the states of the "not available in this version" switch.
    /// </summary>
    public static IReadOnlySet<string> OwnWords { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "stale_plan", "changed_since", "ineligible", "no_record", "unreadable", "too_large", "hash_mismatch", "guard_*",
        "write_error", "bad_response", "pipe_lost", "stopped", "not_admitted", "admin_unavailable", "launch_failed",
    };

    /// <summary>The case of a helper failure's code, or null when it keeps its own words.</summary>
    public static string? Of(string? code) => code is not null && Table.TryGetValue(code, out var key) ? key : null;

    /// <summary>The user's own No at Windows' prompt or Cancel in the helper's window: the card returns to normal (design v93).</summary>
    public static bool UserCancelled(string? code) => code is "uac_cancelled" or "broker_cancelled";
}
