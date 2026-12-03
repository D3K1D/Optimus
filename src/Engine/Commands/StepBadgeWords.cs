namespace OptimizationTool.Engine.Commands;

/// <summary>
/// The badge words of a command step on every native window (design README "Windows dialogs"; the design's CMD_TAGS and
/// CMD_UNDO; Design v106 for "Turns off protection"). One table for the shell's "Confirm risky steps" (Desktop
/// RiskyStepsText delegates here) and the helper's administrator every-step window (§21 P3H), so both read the same.
/// </summary>
public static class StepBadgeWords
{
    /// <summary>The security tag's badge words (Design System v106): first among a step's red words.</summary>
    public const string SecurityWord = "Turns off protection";

    /// <summary>A step's red badge words in order: "Turns off protection" first (Design v106), then the others in the step's tag order.</summary>
    public static IReadOnlyList<string> RedWords(IEnumerable<string> tags)
    {
        var red = tags.Where(StepTags.Red.Contains).Distinct(StringComparer.Ordinal).ToList();
        return [.. red.Where(t => t == StepTags.Security).Concat(red.Where(t => t != StepTags.Security)).Select(RedWord)];
    }

    /// <summary>A red tag's badge words (the design's table). wipesFree is red for the host's window rule (StepTags.Red) but grey in the design.</summary>
    public static string RedWord(string tag) => tag switch
    {
        StepTags.DeletesForGood => "Deletes files for good",
        StepTags.RestartsNow => "Restarts the PC",
        StepTags.Unsaved => "May lose unsaved work",
        StepTags.EncryptionOff => "Turns off drive encryption",
        StepTags.Irreversible => "Can’t be undone",
        StepTags.Danger => "Can’t tell what it deletes",
        StepTags.WipesFree => "Wipes free space",
        StepTags.Security => SecurityWord,
        _ => tag,
    };

    /// <summary>A grey tag's badge words (the design's CMD_TAGS); null for a red tag or one the design doesn't draw.</summary>
    public static string? GreyWord(string tag) => tag switch
    {
        StepTags.Deletes => "Deletes files",
        StepTags.Download => "Downloads from the internet",
        StepTags.Driver => "Installs a driver",
        StepTags.Network => "Changes the network",
        StepTags.Offline => "Offline for a moment",
        StepTags.Program => "Runs a program",
        StepTags.Registry => "Edits the registry",
        StepTags.Service => "Changes a service",
        StepTags.Restart => "Restart needed",
        StepTags.SignOut => "Sign-out needed",
        StepTags.Slow => "Takes a while",
        StepTags.Detached => "Keeps running on its own",
        StepTags.WipesFree => "Wipes free space",
        _ => null,
    };

    /// <summary>The undo badge (CMD_UNDO): yes "Can undo", no "Can’t undo", none "Nothing to undo"; the red irreversible tag replaces it.</summary>
    public static string? UndoWord(string? undo) => undo switch
    {
        "yes" => "Can undo",
        "no" => "Can’t undo",
        "none" => "Nothing to undo",
        _ => null,
    };
}
