using System.Globalization;

namespace OptimizationTool.Desktop.Bridge;

/// <summary>How a dialog line is drawn: the words come from the design; only the look varies.</summary>
public enum DialogLineKind { Heading, AskedBy, Quote, StepName, What, Row, Tradeoff, Badges, Why, Undo, UndoRed, RestorePoint, Notice, FoundBy, Warning, LeftOut, ItemName, ItemMeta, ItemTotal, ItemShow, RowRed }

/// <summary>
/// One line of a native approval dialog, in the order it is shown. <paramref name="Indent"/> is the list level: 0 for every
/// line but the "• …" bullets under "Trade-offs:" (design v67), which are 1 (drawn about 12 px in, with no extra space above).
/// <paramref name="Step"/> and <paramref name="Item"/> (m9 §20.7): an ItemShow line's step and item number (Show in File Explorer).
/// </summary>
public sealed record DialogLine(DialogLineKind Kind, string Text, int Indent = 0, int Step = 0, int Item = 0);

/// <summary>
/// The words and their order in the two shell approval dialogs (design README "Windows dialogs", v57), built only from a
/// <see cref="PlanView"/> (the host's plan, already cleaned). The windows draw these lines as plain labels and add nothing,
/// so tests check the wording and order here without showing a window.
/// </summary>
public static class ApprovalDialogText
{
    public const string PlanTitleBar = "Optimus · Approve a change";
    public const string Decline = "Decline";
    public const string Approve = "Approve";
    public const string Close = "Close";
    public const string RestorePointFirst = "A restore point is made first.";
    /// <summary>m9 §17.3 (Design System v80): the line of a step that does not run.</summary>
    public static string LeftOutByYou(string label) => label + " · Left out by you";
    public static string LeftOutAdminOff(string label) => label + " · Left out: needs administrator rights, which are off.";
    public static string LeftOutAdminUnavailable(string label) => label + " · Left out: needs administrator rights, not available in this version yet.";
    public const string Ended = "This request ended. Nothing was changed.";
    public const string FoundBy = "Found by Optimus:";
    public const string ReadToEnd = "Read to the end to approve";

    public static string AskedBy(string name) => "Asked by " + name;

    /// <summary>"This request ends in 4:52. If it ends, nothing changes." or, once it has ended, "This request ended. Nothing was changed."</summary>
    public static string Expiry(TimeSpan left)
    {
        if (left <= TimeSpan.Zero) return Ended;
        var whole = TimeSpan.FromSeconds(Math.Floor(left.TotalSeconds));
        return string.Create(CultureInfo.InvariantCulture, $"This request ends in {(int)whole.TotalMinutes}:{whole.Seconds:00}. If it ends, nothing changes.");
    }

    /// <summary>"&lt;label&gt;: &lt;before&gt; → &lt;after&gt;", or "&lt;label&gt;: &lt;value&gt;" when they are the same (or there is no after).</summary>
    public static string Row(string label, string before, string after) =>
        after.Length == 0 || before == after ? $"{label}: {before}" : $"{label}: {before} → {after}";

    /// <summary>The step's name, numbered (several steps only: one step has no name, the heading says it).</summary>
    public static string StepName(PlanStepView step) => step.N.ToString(CultureInfo.InvariantCulture) + ". " + step.Label;

    /// <summary>The trade-off line after a step's rows: "Trade-off: &lt;text&gt;".</summary>
    public static string Tradeoff(string text) => PlanView.TradeoffLabel + ": " + text;

    /// <summary>The heading line over several trade-offs (design v66): "Trade-offs:".</summary>
    public const string TradeoffsHeading = "Trade-offs:";

    /// <summary>One of several trade-offs, on its own line under "Trade-offs:": "• &lt;text&gt;".</summary>
    public static string TradeoffBullet(string text) => "• " + text;

    /// <summary>
    /// A step's trade-off lines (design v66), the same for a single change and for every step of a fix: none → no line; one →
    /// "Trade-off: &lt;text&gt;"; two or more → "Trade-offs:" then one "• &lt;text&gt;" line each, in the host's order, each at
    /// indent 1 under the label (design v67); the label itself stays at indent 0, aligned with the step's other lines.
    /// </summary>
    public static IEnumerable<DialogLine> TradeoffLines(IReadOnlyList<string>? tradeoffs)
    {
        var list = (tradeoffs ?? []).Where(t => t.Length > 0).ToList();
        if (list.Count == 1) { yield return new(DialogLineKind.Tradeoff, Tradeoff(list[0])); yield break; }
        if (list.Count == 0) yield break;
        yield return new(DialogLineKind.Tradeoff, TradeoffsHeading);
        foreach (var t in list) yield return new(DialogLineKind.Tradeoff, TradeoffBullet(t), Indent: 1);
    }

    /// <summary>
    /// m9 §20.7 (RemovalWords "Native window list"): "5 items · 12.3 GB", then every item (its name bold, where it is, the facts
    /// line, and a Show in File Explorer button naming the step and the item, as in the card), then one line per left-out item.
    /// The dialog's body scrolls. A put back lists no Show button (its items are in the Recycle Bin).
    /// </summary>
    public static IEnumerable<DialogLine> ItemLines(PlanItemsView items, int step = 1)
    {
        yield return new(DialogLineKind.ItemTotal, items.Total);
        foreach (var i in items.Items)
        {
            yield return new(DialogLineKind.ItemName, i.Name);
            if (i.Where.Length > 0) yield return new(DialogLineKind.ItemMeta, i.Where);
            if (i.Meta.Length > 0) yield return new(DialogLineKind.ItemMeta, i.Meta);
            if (!items.PutBack) yield return new(DialogLineKind.ItemShow, ShowInExplorer, Step: step, Item: i.N);
        }
        foreach (var l in items.LeftOut) yield return new(DialogLineKind.LeftOut, l);
    }

    /// <summary>The heading, then "Asked by …" unless the user started the change from a card (design v62: the line is left out).</summary>
    private static List<DialogLine> Head(PlanView view)
    {
        var lines = new List<DialogLine> { new(DialogLineKind.Heading, view.Title) };
        if (view.RequestedBy is { } by) lines.Add(new(DialogLineKind.AskedBy, AskedBy(by)));
        return lines;
    }

    /// <summary>
    /// "Approve a change", items 1–4 (design v62, v66): the heading, who asked, the AI's reason, every step (its numbered name
    /// when there are several, what it does, rows, its trade-off lines, badges, why, undo sentence unless there is nothing to
    /// undo) and, when a step makes one, the restore-point line.
    /// </summary>
    public static IReadOnlyList<DialogLine> PlanBody(PlanView view)
    {
        if (view.Uninstall is not null) return UninstallBody(view); // m9 §20.7: its own window
        var lines = Head(view);
        if (view.Why is { } why) lines.Add(new(DialogLineKind.Quote, why));
        var single = view.Steps.Count == 1;
        foreach (var s in view.Steps)
        {
            if (!single) lines.Add(new(DialogLineKind.StepName, StepName(s)));
            if (s.What.Length > 0) lines.Add(new(DialogLineKind.What, s.What));
            foreach (var (label, before, after) in s.Rows) lines.Add(new(DialogLineKind.Row, Row(label, before, after)));
            if (s.Items is { } items) lines.AddRange(ItemLines(items, s.N));
            lines.AddRange(TradeoffLines(s.Tradeoffs));
            if (s.Badges.Count > 0) lines.Add(new(DialogLineKind.Badges, string.Join(" · ", s.Badges)));
            if (s.Why is { } stepWhy) lines.Add(new(DialogLineKind.Why, "Why: " + stepWhy));
            if (s.Undo.Length > 0) lines.Add(new(s.UndoRed ? DialogLineKind.UndoRed : DialogLineKind.Undo, s.Undo));
        }
        // m9 §17.3 / Design System v80: one unnumbered, plain (not bold) line per step that does not run, after the steps and
        // before the restore-point line: the steps the user switched off, then those left out for administrator rights.
        foreach (var left in view.LeftOut) lines.Add(new(DialogLineKind.LeftOut, left));
        if (view.Steps.Any(s => s.RestorePoint)) lines.Add(new(DialogLineKind.RestorePoint, RestorePointFirst));
        return lines;
    }

    // ---------------------------------------------------------------- "Uninstall a program" (m9 §20.7, design v96 UninstallChange)

    public const string UninstallTitleBar = "Optimus · Uninstall a program";
    public const string UninstallOpens = "Its own uninstaller opens. Follow its steps there.";
    public const string UninstallMayAskAdmin = "Windows may ask for administrator rights.";
    public const string UninstallRed = "This can’t be undone. To get it back, install it again.";
    public static string UninstallHeading(string name) => $"Uninstall {name}?";

    /// <summary>The item list's button (RemovalWords "Native window list", as in the card).</summary>
    public const string ShowInExplorer = "Show in File Explorer";

    // The pinned uninstaller (RemovalWords "Native pinned rows"): "Starts: <path> <arguments>", "Signed by: <signer>" (or
    // "Not signed" / "Signature not valid", in red), "Fingerprint (SHA-256): <64 characters>", after Maker, Version and Size.
    public const string UninstallPathLabel = "Starts";
    public const string UninstallSignerLabel = "Signed by";
    public const string UninstallShaLabel = "Fingerprint (SHA-256)";
    public const string UninstallNotSigned = "Not signed";
    public const string UninstallSignatureInvalid = "Signature not valid";

    /// <summary>
    /// The "Uninstall a program" window's items 1–3 (design README): "Uninstall &lt;name&gt;?", who asked, the AI's reason;
    /// Maker, Version and Size where known, one "&lt;label&gt;: &lt;value&gt;" each; the pinned uninstaller (Starts, Signed by or
    /// the red "Not signed" / "Signature not valid", Fingerprint (SHA-256)); then the two fixed lines. Item 4 (the red block and the tick) is <see cref="RedBlock(PlanView)"/>.
    /// </summary>
    public static IReadOnlyList<DialogLine> UninstallBody(PlanView view)
    {
        var u = view.Uninstall ?? throw new ArgumentException("Not an uninstall plan.", nameof(view));
        var lines = new List<DialogLine> { new(DialogLineKind.Heading, UninstallHeading(u.Name)) };
        if (view.RequestedBy is { } by) lines.Add(new(DialogLineKind.AskedBy, AskedBy(by)));
        if (view.Why is { } why) lines.Add(new(DialogLineKind.Quote, why));
        if (u.Maker is { } maker) lines.Add(new(DialogLineKind.Row, Row("Maker", maker, "")));
        if (u.Version is { } version) lines.Add(new(DialogLineKind.Row, Row("Version", version, "")));
        if (u.Size is { } size) lines.Add(new(DialogLineKind.Row, Row("Size", size, "")));
        lines.Add(new(DialogLineKind.Row, Row(UninstallPathLabel, u.Arguments.Length == 0 ? u.Path : u.Path + " " + u.Arguments, "")));
        lines.Add(u.Signed ? new(DialogLineKind.Row, Row(UninstallSignerLabel, u.Signer, "")) : new(DialogLineKind.RowRed, u.Signer));
        lines.Add(new(DialogLineKind.Row, Row(UninstallShaLabel, u.Sha256, "")));
        lines.Add(new(DialogLineKind.What, UninstallOpens));
        lines.Add(new(DialogLineKind.Notice, UninstallMayAskAdmin));
        return lines;
    }

    /// <summary>
    /// Item 5's red block: "Step 4 can’t be undone." (one step: "This can’t be undone."; several: "Steps 2 and 4", "Steps 1, 2, 4")
    /// and "… may lose unsaved work.", as the card words it. Null when no step is flagged.
    /// </summary>
    public static string? RedBlock(PlanView view) => view.Uninstall is not null
        ? UninstallRed
        : RedBlock(view.Steps.Select(s => (s.N, s.Irreversible, s.DataLoss)).ToList());

    public static string? RedBlock(IReadOnlyList<(int N, bool Irreversible, bool DataLoss)> steps)
    {
        var single = steps.Count == 1;
        var risky = steps.Where(s => s.Irreversible).Select(s => s.N).ToList();
        var lose = steps.Where(s => s.DataLoss).Select(s => s.N).ToList();
        var parts = new List<string>();
        if (risky.Count > 0) parts.Add(StepWord(risky, single) + " can’t be undone.");
        if (lose.Count > 0) parts.Add(StepWord(lose, single) + " may lose unsaved work.");
        return parts.Count == 0 ? null : string.Join(" ", parts);
    }

    private static string StepWord(IReadOnlyList<int> list, bool single)
    {
        if (single) return "This";
        var n = list.Select(i => i.ToString(CultureInfo.InvariantCulture)).ToList();
        return (n.Count == 1 ? "Step " : "Steps ") + string.Join(n.Count == 2 ? " and " : ", ", n);
    }
}
