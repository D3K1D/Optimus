using OptimizationTool.Desktop.Bridge;

namespace OptimizationTool.Desktop;

/// <summary>
/// "Run this program anyway?" (§21 review D4; design README "Confirm risky steps", Design v109; words in
/// <see cref="RunAnywayText"/>): the shell's own window for a step without administrator rights that paused on an unsigned
/// or invalid program. The heading, why, "Step 3" and the title, "Program:" and the file name in a read-only monospace box,
/// the trust line, then Cancel and Run anyway. Cancel has focus; Enter and Esc both mean Cancel.
/// </summary>
internal sealed class RunAnywayDialog : Form
{
    private static readonly Color Surface = Color.FromArgb(0x1a, 0x1d, 0x23);
    private static readonly Color Field = Color.FromArgb(0x26, 0x2a, 0x33);
    private static readonly Color Ink = Color.FromArgb(0xee, 0xf1, 0xf6);
    private static readonly Color Muted = Color.FromArgb(0xa2, 0xaa, 0xb8);
    private const int Width_ = 460;

    internal Button RunButton { get; }
    internal Button CancelButton_ { get; }

    public RunAnywayDialog(RunAnywayView view)
    {
        Text = RunAnywayText.TitleBar;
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

        var root = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Surface };
        root.Controls.Add(Line(RunAnywayText.Heading, Ink, 12.5f, bold: true));
        root.Controls.Add(Line(view.Invalid ? RunAnywayText.Invalid : RunAnywayText.Unsigned, Muted));
        root.Controls.Add(Line($"{RunAnywayText.Step(view.N)} {view.Title}", Ink, bold: true));
        root.Controls.Add(Line(RunAnywayText.ProgramLabel, Muted));
        root.Controls.Add(FileBox(view.File));
        root.Controls.Add(Line(RunAnywayText.Trust, Ink));

        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Width = Width_, Margin = new Padding(0, 14, 0, 0), BackColor = Surface };
        CancelButton_ = MakeButton(RunAnywayText.Cancel, DialogResult.Cancel, primary: false);
        RunButton = MakeButton(RunAnywayText.Run, DialogResult.OK, primary: true);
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

    /// <summary>The file name, every character visible: one line that scrolls sideways when it is long.</summary>
    private static TextBox FileBox(string file) => new()
    {
        Text = file,
        ReadOnly = true,
        Multiline = false,
        BorderStyle = BorderStyle.FixedSingle,
        BackColor = Field,
        ForeColor = Ink,
        Font = new Font("Consolas", 9.5f),
        Width = Width_,
        TabStop = false,
    };

    private static Button MakeButton(string text, DialogResult result, bool primary)
    {
        var b = new Button
        {
            Text = text,
            UseMnemonic = false,
            DialogResult = result,
            AutoSize = true,
            MinimumSize = new Size(96, 34),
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
