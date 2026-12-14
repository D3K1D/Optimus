using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OptimizationTool.Engine.Agent;

/// <summary>
/// Whether a card has a fix route: a way Optimus can change the PC for it, either a capability (startup.disable,
/// service.disable, defender.update_signatures, …) or a command-step plan the AI proposes. The card view carries it as
/// <c>fixRoute</c>, and the UI offers "Fix for me" only when it is true; Explain, Show me how and Ask about this stay.
/// A card from the scan always has one (its own rule, or a plan the AI builds for it). The AI's cards are where it
/// matters: the online check-up reports advisories about anything on the PC, and an AI card can be about anything, so
/// these rules keep Fix for me off what Optimus cannot do for the user:
/// <list type="bullet">
/// <item>firmware: a BIOS, UEFI, microcode or device firmware update needs the maker's own tool and a reboot, so it is
/// never a plan (checked on the check-up entry and on any AI card's title and summary);</item>
/// <item>check-up areas: hardware (model and firmware advisories) and programs (third-party app advisories: the fix is
/// the maker's update) have none; drivers, Windows settings and background items (startup apps, services, tasks) have
/// one;</item>
/// <item>check-up kind end_of_life: the fix is replacing the product, so none.</item>
/// </list>
/// </summary>
internal static class FixRoute
{
    /// <summary>The check-up areas (<see cref="CheckupPolicy.Areas"/>) that have a fix route.</summary>
    private static readonly HashSet<string> CheckupAreas = new(StringComparer.Ordinal) { "drivers", "windows", "background" };

    private static readonly Regex Firmware = new(@"\b(?:bios|uefi|firmware|microcode|smbios|agesa)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>The card's fix route, from its stored form (a check-up card's key is "area|entry name|kind").</summary>
    public static bool Has(JsonObject card)
    {
        if (card["origin"]?.GetValue<string>() != "ai") return true;
        if (card["checkupKey"] is JsonValue k && k.TryGetValue<string>(out var key))
        {
            var parts = key.Split('|');
            if (parts.Length != 3) return false;
            return ForCheckup(parts[0], parts[1], parts[2], Str(card["title"]));
        }
        // An AI card (add_card): no route only when it is about firmware.
        var found = card["found"] as JsonObject;
        return !MentionsFirmware(Str(card["title"]), Str(card["why"]), Str(found?["summary"]));
    }

    /// <summary>A check-up result's fix route: <paramref name="area"/> and <paramref name="kind"/> as in <see cref="CheckupPolicy"/>.</summary>
    internal static bool ForCheckup(string area, string entryName, string kind, string? title) =>
        CheckupAreas.Contains(area) && kind != "end_of_life" && !MentionsFirmware(entryName, title);

    private static bool MentionsFirmware(params string?[] texts)
    {
        try { return texts.Any(t => t is { Length: > 0 } && Firmware.IsMatch(t)); }
        catch (RegexMatchTimeoutException) { return true; } // unsure: no Fix for me
    }

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
