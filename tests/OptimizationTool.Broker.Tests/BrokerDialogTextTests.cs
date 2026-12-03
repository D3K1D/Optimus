using System.Windows.Forms;
using OptimizationTool.Engine.Actions;

namespace OptimizationTool.Broker.Tests;

/// <summary>
/// The helper's "Administrator changes" window (design README "Windows dialogs", v57, v62): words and order
/// from the views, Esc/Enter as Cancel. The windows are built but never shown.
/// </summary>
public sealed class BrokerDialogTextTests
{
    private static BrokerConfirmStep S(int n, string label, string target = "Public network", bool irr = false, bool loss = false, bool repair = false, params string[] badges) =>
        new(n, label, target, [new PlanRow("Firewall on public networks", "Off", "On"), new PlanRow("Profile", "Public", "Public")], badges, irr, loss, repair);

    [Fact]
    public void The_read_window_for_checks_and_commands_together_asks_to_read_and_run_and_keeps_the_commands_lines()
    {
        // Design v108 "Administrator checks", item 0 ("Checks and commands together"): its own heading (2 or more items, no
        // singular); the line under it, the commands' closing line and Run stay as they are.
        var mixed = new BrokerReadView([new("Defender detection history", "Threats Defender found.", null), new(null, "Why", "Get-BitLockerVolume")]);
        Assert.Equal(
        [
            (BrokerLineKind.Heading, "Read and run these as administrator?"),
            (BrokerLineKind.Explanation, "You allowed this in Optimus. Windows asked for permission because these need administrator rights."),
            (BrokerLineKind.StepName, "Defender detection history"),
            (BrokerLineKind.Row, "Threats Defender found."),
            (BrokerLineKind.Command, "Get-BitLockerVolume"),
            (BrokerLineKind.Reason, "Why"),
            (BrokerLineKind.Notice, "They only read. Nothing on your PC is changed. The results go to Optimus and may be shown to the AI you use."),
        ], mixed.Lines().Select(l => (l.Kind, l.Text)));
        Assert.Equal("Run", mixed.AcceptText);
        Assert.Equal("Read and run these as administrator?", BrokerReadView.MixedHeading);
    }

    [Fact]
    public void The_window_reads_heading_explanation_then_each_step()
    {
        var view = new BrokerConfirmView([S(1, "Turn on the public firewall", badges: "Changes network"), S(2, "Check Windows files", "Windows", repair: true, badges: "Takes a while")], false);
        Assert.Equal(
        [
            (BrokerLineKind.Heading, "Make these changes as administrator?"),
            (BrokerLineKind.Explanation, "You approved these in Optimus. Windows asked for permission because they need administrator rights."),
            (BrokerLineKind.StepName, "1. Turn on the public firewall"),
            (BrokerLineKind.Target, "Changes: Public network"),
            (BrokerLineKind.Row, "Firewall on public networks: Off → On"),
            (BrokerLineKind.Row, "Profile: Public"),
            (BrokerLineKind.Badges, "Admin · Changes network"),
            (BrokerLineKind.StepName, "2. Check Windows files"),
            (BrokerLineKind.Target, "Changes: Windows"),
            (BrokerLineKind.Row, "Firewall on public networks: Off → On"),
            (BrokerLineKind.Row, "Profile: Public"),
            (BrokerLineKind.Badges, "Admin · Takes a while"),
            (BrokerLineKind.Note, "This can take a long time. You can keep using your PC, and stop it from Optimus."),
        ], view.Lines().Select(l => (l.Kind, l.Text)));
        Assert.Equal("Optimus · Administrator changes", BrokerConfirmView.TitleBar);
        Assert.Equal(("Cancel", "Apply"), (BrokerConfirmView.CancelText, BrokerConfirmView.ApplyText));
    }

    [Fact]
    public void One_step_has_no_number_and_a_flagged_step_brings_the_red_line_and_the_tick()
    {
        var one = new BrokerConfirmView([S(1, "Empty the Recycle Bin", "Recycle Bin", irr: true, loss: true, badges: ["Can’t be undone", "May lose unsaved work"])], true);
        var lines = one.Lines();
        // design v65: one change has its own heading, then the explanation, then the step's name without a number
        Assert.Equal(
        [
            (BrokerLineKind.Heading, "Make this change as administrator?"),
            (BrokerLineKind.Explanation, "You approved these in Optimus. Windows asked for permission because they need administrator rights."),
            (BrokerLineKind.StepName, "Empty the Recycle Bin"),
        ], lines.Take(3).Select(l => (l.Kind, l.Text)));
        Assert.Equal("Make these changes as administrator?", new BrokerConfirmView([S(1, "A"), S(2, "B")], false).Lines()[0].Text);
        Assert.Equal("Admin · Can’t be undone · May lose unsaved work", lines.Single(l => l.Kind == BrokerLineKind.Badges).Text);
        Assert.Equal((BrokerLineKind.Red, "This can’t be undone. This may lose unsaved work."), (lines[^1].Kind, lines[^1].Text));
        Assert.Equal("I understand this can’t be undone", BrokerConfirmView.TickText);
        Assert.Equal(BrokerConfirmView.FlaggedApplyDelay, one.Delay);

        Assert.Equal("Step 4 can’t be undone.", BrokerConfirmView.RedLine([(1, false, false), (2, false, false), (3, false, false), (4, true, false)]));
        Assert.Equal("Steps 1 and 3 may lose unsaved work.", BrokerConfirmView.RedLine([(1, false, true), (2, false, false), (3, false, true)]));
        Assert.Null(BrokerConfirmView.RedLine([(1, false, false), (2, false, false)]));
        Assert.DoesNotContain(new BrokerConfirmView([S(1, "A"), S(2, "B")], false).Lines(), l => l.Kind == BrokerLineKind.Red);
    }

    private sealed class NoTool : OptimizationTool.Windows.Actions.Repair.IRepairTool
    {
        public (string? Path, string? Problem) Locate(string fileName) => (@"Q:\Windows\System32\" + fileName, null);
        public Task<int> RunAsync(string path, IReadOnlyList<string> arguments, Action<string> onLine, CancellationToken ct) => Task.FromResult(0);
    }

    [Fact]
    public void A_repair_has_nothing_to_undo_so_no_red_line_or_tick_and_its_note_says_it_can_be_stopped()
    {
        var kind = OptimizationTool.Windows.Actions.Repair.RepairKind.Sfc;
        var h = new OptimizationTool.Windows.Actions.Repair.RepairBrokerHandler(kind, new NoTool());
        var r = new ActionResolution(true, new System.Text.Json.Nodes.JsonObject { ["type"] = "repair", ["id"] = "sfc", ["label"] = "Windows files" },
            [], [], [new PlanRow("Windows files", "Not checked now", "Checked")], [], [], null);
        var view = BrokerConfirmView.Build([(1, h, r)]);
        Assert.False(view.NeedsTick);
        var lines = view.Lines();
        Assert.DoesNotContain(lines, l => l.Kind == BrokerLineKind.Red);
        Assert.DoesNotContain(lines, l => l.Text.Contains("undone", StringComparison.Ordinal));
        Assert.Equal((BrokerLineKind.Note, "This can take a long time. You can keep using your PC, and stop it from Optimus."), (lines[^1].Kind, lines[^1].Text));
    }

    [Theory]
    [InlineData(Keys.Enter, true)]
    [InlineData(Keys.Escape, true)]
    [InlineData(Keys.Space, false)]
    public void Esc_and_Enter_cancel(Keys key, bool cancels) => Assert.Equal(cancels, BrokerConfirmWindow.Cancels(key));

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var t = new Thread(() => { try { action(); } catch (Exception ex) { failure = ex; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    [Fact]
    public void The_windows_default_to_cancel_for_both_keys_and_are_titled_as_designed() => RunSta(() =>
    {
        // Built, never shown.
        using var confirm = new BrokerConfirmWindow.ConfirmForm(new BrokerConfirmView([S(1, "Empty the Recycle Bin", irr: true)], true));
        Assert.Equal(BrokerConfirmView.TitleBar, confirm.Text);
        Assert.Same(confirm.CancelButton_, confirm.AcceptButton);
        Assert.Same(confirm.CancelButton_, confirm.CancelButton);
        Assert.False(confirm.ApplyButton.Enabled);
        Assert.False(confirm.TickBox!.Checked);
        Assert.Equal(BrokerConfirmView.TickText, confirm.TickBox.Text);
    });

    [Fact]
    public void Every_command_box_holds_the_whole_command_is_sized_by_measuring_and_can_always_scroll() => RunSta(() =>
    {
        // §21 review C6: no characters-per-line guess; nothing cut. Built, never shown.
        using var font = new System.Drawing.Font("Consolas", 9.5f);
        var oneLine = "Get-Date";
        var wide = string.Concat(Enumerable.Repeat("W", 120)); // wider than its box: wraps where a 58-per-line guess said 3 lines
        var unbroken = string.Concat(Enumerable.Repeat("Remove-Item-C:\\x\\", 400)); // 6800 characters, no space
        var tall = string.Join("\n", Enumerable.Range(1, 30).Select(i => "line " + i));
        Assert.Equal(1, CommandBox.LinesFor(oneLine, font, 470));
        Assert.True(CommandBox.LinesFor(wide, font, 470) > CommandBox.LinesFor(oneLine, font, 470));
        Assert.True(CommandBox.LinesFor(tall, font, 470) >= 30);
        foreach (var text in new[] { oneLine, wide, unbroken, tall })
        {
            using var plan = BrokerPlanWindow.PlanForm.CommandBox(text);
            Assert.Equal(text.ReplaceLineEndings("\r\n"), plan.Text); // every character
            Assert.Equal(ScrollBars.Vertical, plan.ScrollBars); // always scrollable
            Assert.True(plan.WordWrap && plan.ReadOnly && plan.TabStop);
            Assert.True(plan.Height <= CommandBox.MaxLines * plan.Font.Height + 8);
        }
        using var small = BrokerPlanWindow.PlanForm.CommandBox(oneLine);
        using var big = BrokerPlanWindow.PlanForm.CommandBox(wide);
        Assert.True(big.Height > small.Height);
        // The run-anyway window and the read window use the same box.
        using var run = new BrokerPlanWindow.RunAnywayForm(new BrokerRunAnywayView(5, "Install the driver", unbroken, false));
        Assert.Equal(BrokerRunAnywayView.TitleBar, run.Text);
        Assert.Contains(Descendants(run).OfType<TextBox>(), b => b.Text == unbroken && b.ScrollBars == ScrollBars.Vertical);
        Assert.Contains(Descendants(run).OfType<Button>(), b => b.Text == BrokerRunAnywayView.RunText);
        Assert.Same(run.CancelButton, run.AcceptButton); // Enter and Esc both cancel
        using var read = new BrokerReadWindow.ReadForm(new BrokerReadView([new(null, "Why", unbroken)]));
        Assert.Contains(Descendants(read).OfType<TextBox>(), b => b.Text == unbroken && b.ScrollBars == ScrollBars.Vertical);
    });

    private static IEnumerable<Control> Descendants(Control c) => c.Controls.Cast<Control>().SelectMany(x => Descendants(x).Prepend(x));
}
