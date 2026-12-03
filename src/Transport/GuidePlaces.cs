namespace OptimizationTool.Transport;

/// <summary>
/// m9 §21.11 item 12 (Design System Version 100, phase 6): the places a guide step may open (guide_card steps[].open). One
/// table for the host (the tool's enum and its check) and the shell (what each id opens): the reviewed Settings pages of
/// <see cref="SettingsPages"/> by their URI, opened with <c>shell.openSettings</c>, and a short list of built-in Windows tools
/// by id, opened with <c>shell.openTool</c>. Nothing else can be opened from a guide. The UI's fixture keeps a copy
/// (GUIDE_TOOLS in ui/js/adapter-fixture.js), held equal by a test.
/// </summary>
public static class GuidePlaces
{
    /// <summary>
    /// The built-in tools in order: id, the program in the system folder (a bare file name: the shell joins it to the real
    /// system directory, never PATH) and its one fixed argument (null: none).
    /// </summary>
    public static IReadOnlyList<(string Id, string Program, string? Argument)> Tools { get; } =
    [
        ("device_manager", "mmc.exe", "devmgmt.msc"),
        ("event_viewer", "mmc.exe", "eventvwr.msc"),
        ("disk_management", "mmc.exe", "diskmgmt.msc"),
        ("task_manager", "Taskmgr.exe", null),
        ("services", "mmc.exe", "services.msc"),
        ("reliability_monitor", "perfmon.exe", "/rel"),
    ];

    /// <summary>Every id a guide step may name: the Settings pages first (their URIs), then the tools.</summary>
    public static IReadOnlyList<string> Ids { get; } = [.. SettingsPages.All.Select(p => p.Uri), .. Tools.Select(t => t.Id)];

    /// <summary>True for a Settings page id (opened through shell.openSettings).</summary>
    public static bool IsSettingsPage(string id) => SettingsPages.EnglishPath(id) is not null;

    /// <summary>The tool with this id, or null (exact, case-sensitive).</summary>
    public static (string Id, string Program, string? Argument)? Tool(string id)
    {
        foreach (var t in Tools)
            if (string.Equals(t.Id, id, StringComparison.Ordinal)) return t;
        return null;
    }
}
