using System.Text.Json;
using OptimizationTool.Engine.Commands;

namespace OptimizationTool.Tests.Commands;

/// <summary>
/// Drives the step guard from parse fixtures captured once from Windows PowerShell 5.1 with the bodies-emitting parser
/// (Fixtures/stepguard-fixtures.json, made by tools/commands/Capture-AstFixtures.ps1 -Texts …stepguard-texts.txt -Out
/// …stepguard-fixtures.json; parse only, nothing ran). Never starts PowerShell.
/// </summary>
internal static class StepGuardTestKit
{
    public static readonly Dictionary<string, string> Env = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SystemRoot"] = @"C:\Windows", ["windir"] = @"C:\Windows", ["SystemDrive"] = "C:",
        ["ProgramFiles"] = @"C:\Program Files", ["ProgramFiles(x86)"] = @"C:\Program Files (x86)", ["ProgramW6432"] = @"C:\Program Files",
        ["CommonProgramFiles"] = @"C:\Program Files\Common Files", ["ProgramData"] = @"C:\ProgramData",
        ["USERNAME"] = "jamie", ["USERPROFILE"] = @"C:\Users\jamie", ["APPDATA"] = @"C:\Users\jamie\AppData\Roaming",
        ["LOCALAPPDATA"] = @"C:\Users\jamie\AppData\Local", ["TEMP"] = @"C:\Users\jamie\AppData\Local\Temp",
        ["TMP"] = @"C:\Users\jamie\AppData\Local\Temp", ["OneDrive"] = @"C:\Users\jamie\OneDrive",
    };

    private static readonly Lazy<Dictionary<string, string>> Fixtures = new(() =>
    {
        var path = Path.Combine(CommandTestKit.RepoRoot(), "tests", "OptimizationTool.Tests", "Commands", "Fixtures", "stepguard-fixtures.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in doc.RootElement.EnumerateArray())
            map[item.GetProperty("text").GetString()!] = item.GetProperty("ast").GetRawText();
        return map;
    });

    public static IReadOnlyDictionary<string, string> AllFixtures => Fixtures.Value;

    public static PsParse Parse(string text) =>
        Fixtures.Value.TryGetValue(text, out var json) ? PsParse.FromJson(json) : throw new KeyNotFoundException("No step guard fixture for: " + text);

    public static ClassifyContext Context() =>
        new(CommandManifest.Default, null, () => CommandTestKit.Now, name => Env.TryGetValue(name, out var v) ? v : null, @"C:\Windows");

    public static StepAssessment Assess(string text) => new StepGuard().Assess(text, Parse(text), Context());

    public static StepAssessment AssessJson(string text, string json) => new StepGuard().Assess(text, PsParse.FromJson(json), Context());

    public static string TierName(StepTier t) => t switch
    {
        StepTier.Allowed => "allowed",
        StepTier.Danger => "danger",
        StepTier.Blocked => "blocked",
        _ => "blockedByTarget",
    };

    /// <summary>Checks tier, reason, tags (space-separated, in order; null = not checked) and admin ("admin", "user" or null).</summary>
    public static StepAssessment Expect(string text, string tier, string? reason, string? tags = null, string? admin = null)
    {
        var a = Assess(text);
        var what = $"{text} → {TierName(a.Tier)} {a.Reason} [{string.Join(' ', a.Tags)}] admin={a.NeedsAdmin}";
        Assert.True(tier == TierName(a.Tier), "tier: " + what);
        Assert.True(reason == a.Reason, "reason: " + what);
        if (tags is not null) Assert.True(tags == string.Join(' ', a.Tags), "tags: " + what);
        if (admin is not null) Assert.True((admin == "admin") == a.NeedsAdmin, "admin: " + what);
        return a;
    }
}
