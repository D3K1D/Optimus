using System.Text.Json.Serialization;

namespace OptimizationTool.Engine.Commands;

// §21 phase 2 seam (contracts/m9-ai-powers.md §21.11 items 5, 10, 12; notes block-list.md): the guard `sg-3` that
// assesses each command (and undo command) of a plan step. The plan code (steps, approval, run) calls it; the guard
// itself is pure and shared with the helper, like the classifier. Tags are the HOST's, never the AI's: the page and the
// AI can never remove one or lower the tier.

/// <summary>How far a command step may go.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StepTier>))]
public enum StepTier
{
    /// <summary>May be ticked and run after approval, with its badges.</summary>
    [JsonStringEnumMemberName("allowed")] Allowed,
    /// <summary>A destructive command whose target is not a constant (variable, pipeline, splatting): runs only with the
    /// red tag "unknownTarget" ("Can’t tell what it deletes") and its red line; no tick of its own (Design v101).</summary>
    [JsonStringEnumMemberName("danger")] Danger,
    /// <summary>Never runs, whatever the target (block-list.md "blocked whatever the target"), or hardware tuning.</summary>
    [JsonStringEnumMemberName("blocked")] Blocked,
    /// <summary>Never runs at this target (recursive deletes / ownership sweeps on the protected path set).</summary>
    [JsonStringEnumMemberName("blockedByTarget")] BlockedByTarget,
}

/// <summary>
/// The guard's answer for one command text. <see cref="Reason"/>: a stable code when not Allowed (or the block-list
/// entry id). <see cref="Never"/>: "hardware" for hardware tuning (its own never-run sentence), else null.
/// <see cref="Tags"/>: host tags from <see cref="StepTags"/>, ordered and distinct. <see cref="NeedsAdmin"/>: the
/// host's minimum; the AI's own <c>admin</c> may raise it, never lower it. <see cref="RunsProgram"/>: the literal
/// path of a program the step starts, when constant (for the downloaded-installer signature rule), else null.
/// <see cref="Programs"/> (added by part G, additive): every such literal path in the step, in order, the first being
/// <see cref="RunsProgram"/>; a step may start more than one program, and each needs the signature check. Since sg-3.3 the
/// list also holds files handed to a host program (msiexec, rundll32, regsvr32, script hosts, cmd, powershell -File) and
/// paths relative to the step's own folder, written <c>.\name</c>: whoever runs the step resolves those against the folder
/// it runs the step in (the helper's own folder for an administrator step) before the check.
/// </summary>
public sealed record StepAssessment(
    StepTier Tier,
    string? Reason,
    string? Never,
    IReadOnlyList<string> Tags,
    bool NeedsAdmin,
    string? RunsProgram)
{
    public IReadOnlyList<string> Programs { get; init; } = RunsProgram is null ? [] : [RunsProgram];

    /// <summary>(§21 review B3, additive) The step starts something that runs outside its own job and time limit: a process
    /// made through WMI, a scheduled task, a service, or the Windows shell. Stopping the step does not stop it.</summary>
    public bool OutsideJob { get; init; }
}

/// <summary>sg-3. Pure: the same code runs in the host and in the helper. Fails closed: an unavailable or erroring parse is Blocked.</summary>
public interface IStepGuard
{
    /// <summary>The guard's version, covered by the approval hash (§21.11 item 5).</summary>
    string Version { get; }

    StepAssessment Assess(string command, PsParse parse, ClassifyContext ctx);

    /// <summary>
    /// Final S item 7: one step of a plan read after the steps before it. <paramref name="text"/> is the plan's commands up to
    /// and including this step, joined in order with a line break; <paramref name="parse"/> its parse. Only what this step
    /// does counts: its statements start at <paramref name="fromStatement"/> (its text at <paramref name="fromOffset"/>);
    /// what the earlier statements set up (a folder, a variable, a link) is read as context. The default assesses the whole
    /// text (never better than the real answer: every earlier step's tags count too).
    /// </summary>
    StepAssessment AssessInSequence(string text, PsParse parse, int fromStatement, int fromOffset, ClassifyContext ctx) => Assess(text, parse, ctx);
}

/// <summary>The host's step tags (Design v99–v101). Red ones count for the "only risky plans" window rule.</summary>
public static class StepTags
{
    public const string Deletes = "deletes", DeletesForGood = "deletesForGood", Download = "download", Driver = "driver",
        Network = "network", Offline = "offline", Program = "program", Registry = "registry", Service = "service",
        Restart = "restart", RestartsNow = "restartsNow", SignOut = "signout", Unsaved = "unsaved", Slow = "slow",
        WipesFree = "wipesFree", EncryptionOff = "encryptionOff", Irreversible = "irreversible", Danger = "unknownTarget";

    /// <summary>Switches a protection off (antivirus or firewall service, real-time protection, a firewall profile, UAC,
    /// SmartScreen): allowed, but red (coordinator, phase 2 part G). Its badge words come later from the designer.</summary>
    public const string Security = "security";

    /// <summary>
    /// §21 review B3/2d: the step starts work outside its own job (a WMI process, a scheduled task, a service,
    /// Shell.Application), from <see cref="StepAssessment.OutsideJob"/>. Grey (Design v110 "Keeps running on its own"): never
    /// red, never the window; a done step that carries it shows that Optimus can't tell if that part worked.
    /// </summary>
    public const string Detached = "detached";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Deletes, DeletesForGood, Download, Driver, Network, Offline, Program, Registry, Service, Restart, RestartsNow,
        SignOut, Unsaved, Slow, Detached, WipesFree, EncryptionOff, Irreversible, Security, Danger,
    };

    /// <summary>Red badges: a ticked one in a plan without administrator steps → one short native confirmation. Matches the
    /// design's risk badges (CMD_TAGS risk:true): wipesFree is grey there; a wipe that can't be reversed also carries the red irreversible.</summary>
    public static readonly IReadOnlySet<string> Red = new HashSet<string>(StringComparer.Ordinal)
    {
        DeletesForGood, RestartsNow, Unsaved, Danger, EncryptionOff, Irreversible, Security,
    };
}
