using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OptimizationTool.Engine.Agent;

// m9 §17.2: the administrator checks' evidence (collectorId admin.<check id>). Every item already matched its check's exact
// field list in the helper and again at intake (AdminChecks.Conforms); this allowlist re-reads each field with its type and
// closed set, so nothing else can leave. Threat names and disk models are names: an alias unless the task shares names.
// Each check has one summary (its state and coverage) so "nothing found" and "could not read all of it" stay different.

internal sealed class AdminChecksProjector : Projector
{
    private static readonly string[] Codes =
        ["defender_not_primary", "defender_unavailable", "bitlocker_unavailable", "storage_unavailable", "access_denied", "read_error", "other"];

    private static readonly Regex MinuteRx = new("^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}Z$", RegexOptions.CultureInvariant);

    // m9 §21.11 item 6: Disk health and Drive encryption status are command entries now (their output is filtered command
    // text, not evidence), so only Defender's history is projected here.
    public override IReadOnlyCollection<string> CollectorIds { get; } = ["admin." + AdminChecks.DefenderHistory];

    public override string Source(string collectorId) => "Microsoft Defender (administrator check)";

    public override Mapped? Map(string collectorId, string subject, JsonObject v, Out o)
    {
        var check = collectorId["admin.".Length..];
        if (subject == check + ".summary") return Summary(subject, v, o);
        return check switch
        {
            AdminChecks.DefenderHistory when subject.StartsWith(check + ".detection.", StringComparison.Ordinal) => Detection(subject, v, o),
            _ => null,
        };
    }

    private static Mapped? Summary(string subject, JsonObject v, Out o)
    {
        o.Enum("state", v["state"], "ok");
        var complete = o.Bool("complete", v["complete"]);
        var total = o.Int("total", v["total"], 0, 100_000);
        var returned = o.Int("returned", v["returned"], 0, AdminChecks.MaxItems);
        if (v["windowDays"] is not null) o.Int("windowDays", v["windowDays"], 1, Diagnostics.MaxAdminWindowDays);
        if (v["code"] is not null) o.Enum("code", v["code"], Codes);
        if (complete is null || returned is null) return null;
        var display = complete == true
            ? returned == 0 ? "Read in full: nothing found." : $"Read in full: {Say.N(returned.Value)} found."
            : $"Could not read all of it: {Say.N(returned.Value)} of {(total is null ? "more" : Say.N(total.Value))} returned.";
        return new(subject, display, "reported");
    }

    private static Mapped? Detection(string subject, JsonObject v, Out o)
    {
        var name = o.Name("threatName", "threat", Read.Str(v["threatName"])) ?? "an unnamed threat";
        var category = o.Enum("category", v["category"], [.. AdminChecks.ThreatCategories]);
        var severity = o.Enum("severity", v["severity"], [.. AdminChecks.ThreatSeverities]) ?? "unknown";
        var action = o.Enum("action", v["action"], [.. AdminChecks.ThreatActions]) ?? "unknown";
        if (Read.Str(v["detectedAt"]) is { } at && MinuteRx.IsMatch(at)) o.V["detectedAt"] = at; else o.Dropped(v["detectedAt"]);
        var succeeded = v["succeeded"] is null ? null : o.Bool("succeeded", v["succeeded"]);
        o.Enum("foundBy", v["foundBy"], [.. AdminChecks.DetectionSources]);
        o.Int("affectedItems", v["affectedItems"], 0, 100_000);
        if (category is null) return null;
        var outcome = succeeded switch { true => "", false => " (it did not succeed)", _ => "" };
        return new(subject, $"Microsoft Defender found {name} ({severity}); action: {action.Replace('_', ' ')}{outcome}.", "reported");
    }
}
