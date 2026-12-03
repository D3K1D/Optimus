using OptimizationTool.Desktop.Bridge;

namespace OptimizationTool.Desktop;

/// <summary>
/// "Optimus · Confirm risky steps" (m9 §21.11 item 11; design README "Windows dialogs", final words in
/// <see cref="RiskyStepsText"/>): the heading, the line under it, only the red-badge steps (number and title, the red words,
/// a danger step's red line, the exact command in a read-only monospace box), "The other N steps run without asking again.",
/// then Cancel and Run. Cancel has focus; Enter and Esc both mean Cancel, so Run needs a deliberate click. No tick, no delay.
/// </summary>
internal sealed class RiskyStepsDialog : Form
{
    private static readonly Color Surface = Color.FromArgb(0x1a, 0x1d, 0x23);
    private static readonly Color Field = Color.FromArgb(0x26, 0x2a, 0x33);
    private static readonly Color Ink = Color.FromArgb(0xee, 0xf1, 0xf6);
    private static readonly Color Muted = Color.FromArgb(0xa2, 0xaa, 0xb8);
    private static readonly Color DangerInk = Color.FromArgb(0xff, 0x8a, 0x80);
    private const int Width_ = 520;
    private const int MaxContentHeight = 480;

    internal Button RunButton { get; }
    internal Button CancelButton_ { get; }
    internal IReadOnlyList<string> Commands { get; }

    public RiskyStepsDialog(RiskyStepsView view)
    {
        Text = RiskyStepsText.TitleBar;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ShowIcon = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = Surface;
        ForeColor = Ink;
        Font = new Font("Segoe UI", 10f);
        Padding = new Padding(20, 16, 20, 16);
        Commands = [.. view.Steps.Select(s => s.Command)];

        var root = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Surface };
        root.Controls.Add(Line(RiskyStepsText.Heading(view.Steps.Count), Ink, 12.5f, bold: true));
        root.Controls.Add(Line(RiskyStepsText.Under(view), Muted));

        // The steps scroll inside one panel; the other-steps line and the buttons stay in view.
        var list = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Surface };
        foreach (var step in view.Steps)
        {
            list.Controls.Add(Line($"{step.N}. {step.Title}", Ink, bold: true));
            list.Controls.Add(Line(string.Join(" · ", step.RedWords), DangerInk));
            if (step.Danger) list.Controls.Add(Line(RiskyStepsText.DangerLine, DangerInk));
            if (step.Command.Length > 0) list.Controls.Add(CommandBox(step.Command)); // a ready-made change has no command (§21 review D1)
        }
        var scroller = new Panel { AutoScroll = true, Width = Width_ + SystemInformation.VerticalScrollBarWidth, BackColor = Surface };
        scroller.Controls.Add(list);
        scroller.Height = Math.Min(MaxContentHeight, list.PreferredSize.Height + 4);
        root.Controls.Add(scroller);
        if (RiskyStepsText.Others(view.Others) is { } others) root.Controls.Add(Line(others, Muted));

        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Width = Width_, Margin = new Padding(0, 14, 0, 0), BackColor = Surface };
        CancelButton_ = MakeButton(RiskyStepsText.Cancel, DialogResult.Cancel, primary: false);
        RunButton = MakeButton(RiskyStepsText.Run, DialogResult.OK, primary: true);
        buttons.Controls.Add(CancelButton_);
        buttons.Controls.Add(RunButton);
        root.Controls.Add(buttons);
        Controls.Add(root);

        AcceptButton = CancelButton_; // Enter cancels.
        CancelButton = CancelButton_; // Esc cancels.
        ActiveControl = CancelButton_;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        NativeMethods.UseDarkTitleBar(Handle);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        CancelButton_.Focus();
    }

    private static Label Line(string text, Color color, float size = 10f, bool bold = false) => new()
    {
        Text = text,
        UseMnemonic = false,
        AutoSize = true,
        MaximumSize = new Size(Width_, 0),
        ForeColor = color,
        Font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular),
        Margin = new Padding(0, 6, 0, 2),
    };

    private static TextBox CommandBox(string command)
    {
        var lines = Math.Clamp(command.Split('\n').Length, 1, 8);
        return new TextBox
        {
            Text = command,
            ReadOnly = true,
            Multiline = true,
            WordWrap = true,
            ScrollBars = ScrollBars.Vertical,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Field,
            ForeColor = Ink,
            Font = new Font("Consolas", 9.5f),
            Width = Width_,
            Height = 22 + lines * 17,
            TabStop = false,
        };
    }

    private static Button MakeButton(string text, DialogResult result, bool primary)
    {
        var b = new Button
        {
            Text = text,
            UseMnemonic = false,
            DialogResult = result,
            Size = new Size(96, 34),
            FlatStyle = FlatStyle.Flat,
            BackColor = primary ? Ink : Field,
            ForeColor = primary ? Surface : Ink,
            UseVisualStyleBackColor = false,
            Margin = new Padding(8, 0, 0, 0),
        };
        b.FlatAppearance.BorderColor = primary ? Ink : Color.FromArgb(0x6b, 0x73, 0x83);
        return b;
    }
}
