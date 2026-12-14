using System.Text.Json.Nodes;
using OptimizationTool.Engine.Commands;

namespace OptimizationTool.Desktop.Bridge;

/// <summary>Which native window a checklist's approval needs (m9 §21.11 item 11, "only risky plans").</summary>
public enum PlanWindow
{
    /// <summary>No window: the click in the checklist is the approval.</summary>
    None,
    /// <summary>No administrator step but a ticked red-badge step: "Optimus · Confirm risky steps".</summary>
    Risky,
    /// <summary>A ticked administrator step: UAC and the helper's window (phase 3; refused until then).</summary>
    Admin,
}

/// <summary>One red-badge step as the confirmation lists it: its number, title, red badge words, danger line and exact command.</summary>
public sealed record RiskyStep(int N, string Title, IReadOnlyList<string> RedWords, bool Danger, string Command);

/// <summary>What "Confirm risky steps" shows: only the red-badge steps, and how many other ticked steps run without asking.</summary>
public sealed record RiskyStepsView(IReadOnlyList<RiskyStep> Steps, int Others);

/// <summary>
/// The shell's policy behind <c>shell.approvePlan</c> for a plan with command steps. The class is decided from the HOST's
/// plan (its tags and resolved admin, read by the shell itself with action.get), never from anything the page sends: the
/// page only names the ticked step numbers, and those are checked here and again by the host.
/// </summary>
public static class PlanWindowPolicy
{
    /// <summary>The error code when a ticked step's command is longer than the host's limit (S-8): refused, never cut.</summary>
    public const string TooLong = "too_long";

    /// <summary>
    /// Checks the ticked set against the plan (every step exists and can run; every step a ticked step needs is ticked) and
    /// classifies it. Error is a short code (bad_ticks) when the set is not one the checklist could produce.
    /// </summary>
    public static (PlanWindow Window, RiskyStepsView? View, string? Error) Classify(JsonObject plan, IReadOnlyList<int> ticked)
    {
        var steps = (plan["steps"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(s => s["n"] is JsonValue v && v.TryGetValue<int>(out _)).ToDictionary(s => s["n"]!.GetValue<int>());
        if (ticked.Count == 0) return (PlanWindow.None, null, "bad_ticks");
        foreach (var n in ticked)
        {
            if (!steps.TryGetValue(n, out var step) || step["refused"] is JsonObject) return (PlanWindow.None, null, "bad_ticks");
            foreach (var need in step["needs"] as JsonArray ?? [])
                if (need is not JsonValue nv || !nv.TryGetValue<int>(out var j) || !ticked.Contains(j)) return (PlanWindow.None, null, "bad_ticks");
        }
        var chosen = ticked.Order().Select(n => steps[n]).ToList();
        // S-8: a command longer than the host's limit is never shown cut: the approval is refused instead.
        if (chosen.Any(s => (Str(s["command"])?.Length ?? 0) > Engine.Actions.ActionService.MaxStepCommand)) return (PlanWindow.None, null, TooLong);
        if (chosen.Any(s => s["admin"] is JsonValue a && a.TryGetValue<bool>(out var admin) && admin)) return (PlanWindow.Admin, null, null);
        var risky = chosen.Where(s => Tags(s).Any(StepTags.Red.Contains)).ToList();
        if (risky.Count == 0) return (PlanWindow.None, null, null);
        var view = new RiskyStepsView([.. risky.Select(s => new RiskyStep(
            s["n"]!.GetValue<int>(),
            PlanView.Clean(Str(s["title"]) ?? Str(s["label"]), 120), // a ready-made change step has a label (§21 review D1)
            RiskyStepsText.RedWords(Tags(s)),
            Tags(s).Contains(StepTags.Danger),
            Command(Str(s["command"]))))], chosen.Count - risky.Count);
        return (PlanWindow.Risky, view, null);
    }

    private static List<string> Tags(JsonObject step) =>
        [.. (step["tags"] as JsonArray ?? []).Select(t => t is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>().Distinct(StringComparer.Ordinal)];

    /// <summary>The exact command for the monospace box: as it will run (line ends as Windows draws them). Never cut:
    /// <see cref="Classify"/> refuses a longer one first.</summary>
    private static string Command(string? text) => (text ?? "").ReplaceLineEndings("\r\n");

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}

/// <summary>
/// The words of "Optimus · Confirm risky steps" (design README "Windows dialogs", final) and the red badge words (the
/// design's CMD_TAGS and CMD_UNDO).
/// </summary>
public static class RiskyStepsText
{
    public const string TitleBar = "Optimus · Confirm risky steps";
    public const string Cancel = "Cancel";
    public const string Run = "Run";
    public const string DangerLine = "Optimus can’t tell in advance what this will delete. It depends on what is on your PC when it runs.";

    public static string Heading(int count) => count == 1 ? "Run this risky step?" : "Run these risky steps?";

    /// <summary>The line under the heading: can't be taken back, may delete more than expected, or both (mixed).</summary>
    public static string Under(RiskyStepsView view)
    {
        var danger = view.Steps.Count(s => s.Danger);
        var tail = danger == view.Steps.Count ? "These steps may delete more than expected."
            : danger == 0 ? "These steps can’t be taken back."
            : "These steps can’t be taken back or may delete more than expected.";
        return "You approved this plan in Optimus. " + tail;
    }

    /// <summary>"The other 3 steps run without asking again." (null when there are none).</summary>
    public static string? Others(int others) => others switch
    {
        0 => null,
        1 => OtherOne,
        _ => $"The other {others} steps run without asking again.",
    };

    /// <summary>The singular (Design v107 HelperPlanWords 6).</summary>
    public const string OtherOne = "The other step runs without asking again.";

    /// <summary>The security tag's badge words (Design System v106): first among a step's red words.</summary>
    public const string SecurityWord = StepBadgeWords.SecurityWord;

    /// <summary>A step's red badge words in order, for every native window (Confirm risky steps, and the administrator
    /// every-step window): "Turns off protection" first (Design v106), then the others in the step's tag order. The one
    /// table lives in Engine (<see cref="StepBadgeWords"/>) so the elevated helper's window uses the same code (§21 P3H).</summary>
    public static IReadOnlyList<string> RedWords(IEnumerable<string> tags) => StepBadgeWords.RedWords(tags);

    /// <summary>A red tag's badge words (the design's table). wipesFree is red for the host's window rule (StepTags.Red) but grey in the design.</summary>
    public static string RedWord(string tag) => StepBadgeWords.RedWord(tag);

    /// <summary>The window's lines in order (tests check the wording here without showing a window).</summary>
    public static IReadOnlyList<DialogLine> Lines(RiskyStepsView view)
    {
        var lines = new List<DialogLine>
        {
            new(DialogLineKind.Heading, Heading(view.Steps.Count)),
            new(DialogLineKind.Notice, Under(view)),
        };
        foreach (var s in view.Steps)
        {
            lines.Add(new(DialogLineKind.StepName, $"{s.N}. {s.Title}"));
            lines.Add(new(DialogLineKind.UndoRed, string.Join(" · ", s.RedWords)));
            if (s.Danger) lines.Add(new(DialogLineKind.UndoRed, DangerLine));
        }
        if (Others(view.Others) is { } others) lines.Add(new(DialogLineKind.Notice, others));
        return lines;
    }
}
