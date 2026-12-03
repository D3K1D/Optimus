namespace OptimizationTool.Broker;

/// <summary>
/// The helper's real every-step window for a plan with administrator steps (§21.11 item 11; design README "Windows dialogs",
/// "Administrator steps, every step listed"). Elevated, so unelevated processes can't click it. Shows only
/// <see cref="BrokerPlanView.Lines"/>: the badge line in pieces, the red words (<c>StepBadgeWords.RedWords</c>) in red, a
/// danger step's red line, each exact command in a read-only monospace box. Cancel is the default and Esc and Enter cancel;
/// Run needs a click, with no tick and no delay. Closing it, a stop from the host, or 3 minutes without an answer cancels.
/// Never shown by tests.
/// </summary>
internal sealed class BrokerPlanWindow : IBrokerPlanConfirm, IBrokerRunAnywayConfirm
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    public Task<bool> AskAsync(BrokerPlanView view, CancellationToken ct) => Show(() => new PlanForm(view), f => f.Accepted, ct);

    /// <summary>§21 review D4: "Run this program anyway?" for a paused administrator step (Cancel leaves the step paused).</summary>
    public Task<bool> AskAsync(BrokerRunAnywayView view, CancellationToken ct) => Show(() => new RunAnywayForm(view), f => f.Accepted, ct);

    private static Task<bool> Show<T>(Func<T> make, Func<T, bool> accepted, CancellationToken ct) where T : Form
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Application.EnableVisualStyles();
                using var form = make();
                using var reg = ct.Register(() => { try { form.BeginInvoke(form.Close); } catch (InvalidOperationException) { } });
                Application.Run(form);
                done.TrySetResult(accepted(form) && !ct.IsCancellationRequested);
            }
            catch (Exception) { done.TrySetResult(false); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return done.Task;
    }

    /// <summary>
    /// §21 review D4 (Design v109): title bar, heading, the signature line, "It runs as administrator.", "Step N" and the
    /// step's title (bold), "Program:" and the file name in the monospace box, the trust line; Cancel and Run anyway. Cancel
    /// is the default and Esc and Enter cancel; Run anyway needs a click. Closing it or 3 minutes without an answer cancels.
    /// </summary>
    internal sealed class RunAnywayForm : Form
    {
        private readonly Button _run = new() { Text = BrokerRunAnywayView.RunText, AutoSize = true, UseMnemonic = false };
        private readonly Button _cancel = new() { Text = BrokerRunAnywayView.CancelText, AutoSize = true, DialogResult = DialogResult.Cancel, UseMnemonic = false };
        private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
        private readonly DateTime _shown = DateTime.UtcNow;

        public bool Accepted { get; private set; }

        public RunAnywayForm(BrokerRunAnywayView view)
        {
            Text = BrokerRunAnywayView.TitleBar;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Font = new Font("Segoe UI", 10f);
            Padding = new Padding(16);
            AcceptButton = _cancel; // Enter cancels.
            CancelButton = _cancel; // Esc cancels.

            var root = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Dock = DockStyle.Fill };
            foreach (var line in view.Lines())
                root.Controls.Add(line.Kind switch
                {
                    BrokerPlanLineKind.Heading => (Control)PlanForm.Line(line.Text, bold: true, size: 12f),
                    BrokerPlanLineKind.StepName => PlanForm.Line(line.Text, bold: true, top: 0),
                    BrokerPlanLineKind.Command => PlanForm.CommandBox(line.Text),
                    BrokerPlanLineKind.Notice => PlanForm.Line(line.Text, top: 10),
                    BrokerPlanLineKind.What when line.Text != BrokerRunAnywayView.ProgramLabel => PlanForm.Line(line.Text, top: 10),
                    _ => PlanForm.Line(line.Text),
                });
            var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 12, 0, 0) };
            buttons.Controls.Add(_cancel);
            buttons.Controls.Add(_run);
            root.Controls.Add(buttons);
            Controls.Add(root);
            ActiveControl = _cancel;

            _run.Click += (_, _) => { Accepted = true; Close(); };
            _cancel.Click += (_, _) => Close();
            _timer.Tick += (_, _) => { if (DateTime.UtcNow - _shown > Timeout) Close(); };
            Shown += (_, _) => { _cancel.Focus(); _timer.Start(); };
            FormClosed += (_, _) => _timer.Stop();
        }

        protected override bool ProcessDialogKey(Keys keyData)
        {
            if (BrokerConfirmWindow.Cancels(keyData)) { _cancel.PerformClick(); return true; }
            return base.ProcessDialogKey(keyData);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _timer.Dispose();
            base.Dispose(disposing);
        }
    }

    internal sealed class PlanForm : Form
    {
        private static readonly Color DangerInk = Color.FromArgb(0xb4, 0x23, 0x18);
        private readonly Button _run = new() { Text = BrokerPlanView.RunText, AutoSize = true, UseMnemonic = false };
        private readonly Button _cancel = new() { Text = BrokerPlanView.CancelText, AutoSize = true, DialogResult = DialogResult.Cancel, UseMnemonic = false };
        private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
        private readonly DateTime _shown = DateTime.UtcNow;

        public bool Accepted { get; private set; }

        public PlanForm(BrokerPlanView view)
        {
            Text = BrokerPlanView.TitleBar;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Font = new Font("Segoe UI", 10f);
            Padding = new Padding(16);
            AcceptButton = _cancel; // Enter cancels.
            CancelButton = _cancel; // Esc cancels.

            var root = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Dock = DockStyle.Fill };
            // Up to six steps with their commands: the steps scroll; the heading and the buttons stay in view.
            var list = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoScroll = true, MaximumSize = new Size(500, 460) };
            var steps = view.Steps.ToDictionary(s => s.N);
            foreach (var line in view.Lines())
            {
                switch (line.Kind)
                {
                    case BrokerPlanLineKind.Heading: root.Controls.Add(Line(line.Text, bold: true, size: 12f)); break;
                    case BrokerPlanLineKind.Explanation: root.Controls.Add(Line(line.Text)); break;
                    case BrokerPlanLineKind.Notice: root.Controls.Add(Line(line.Text, top: 8)); break;
                    case BrokerPlanLineKind.StepName: list.Controls.Add(Line(line.Text, bold: true, top: 10)); break;
                    case BrokerPlanLineKind.Badges: list.Controls.Add(Badges(steps[line.Step].Badges)); break;
                    case BrokerPlanLineKind.Red: list.Controls.Add(Line(line.Text, bold: true, color: DangerInk)); break;
                    case BrokerPlanLineKind.Command: list.Controls.Add(CommandBox(line.Text)); break;
                    default: list.Controls.Add(Line(line.Text)); break;
                }
            }
            root.Controls.Add(list);
            var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 12, 0, 0) };
            buttons.Controls.Add(_cancel);
            buttons.Controls.Add(_run);
            root.Controls.Add(buttons);
            Controls.Add(root);
            ActiveControl = _cancel;

            _run.Click += (_, _) => { Accepted = true; Close(); };
            _cancel.Click += (_, _) => Close(); // modeless (Application.Run): a DialogResult alone doesn't close it
            _timer.Tick += (_, _) => { if (DateTime.UtcNow - _shown > Timeout) Close(); };
            Shown += (_, _) => { _cancel.Focus(); _timer.Start(); };
            FormClosed += (_, _) => _timer.Stop();
        }

        protected override bool ProcessDialogKey(Keys keyData)
        {
            if (BrokerConfirmWindow.Cancels(keyData)) { _cancel.PerformClick(); return true; }
            return base.ProcessDialogKey(keyData);
        }

        internal static Label Line(string text, bool bold = false, float size = 10f, Color? color = null, int top = 2)
        {
            var l = new Label
            {
                Text = text, AutoSize = true, MaximumSize = new Size(470, 0), UseMnemonic = false,
                Font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular), Margin = new Padding(0, top, 0, 2),
            };
            if (color is { } c) l.ForeColor = c;
            return l;
        }

        /// <summary>The badge words joined by " · ", the red ones in red (the marker first, then the red words, then the others).</summary>
        private static FlowLayoutPanel Badges(IReadOnlyList<(string Text, bool Red)> badges)
        {
            var panel = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, WrapContents = true, AutoSize = true, MaximumSize = new Size(470, 0), Margin = new Padding(0, 2, 0, 2) };
            for (var i = 0; i < badges.Count; i++)
            {
                var text = badges[i].Text + (i < badges.Count - 1 ? " ·" : "");
                var l = Line(text, bold: badges[i].Red, color: badges[i].Red ? DangerInk : null, top: 0);
                l.Margin = new Padding(0, 0, 2, 0);
                panel.Controls.Add(l);
            }
            return panel;
        }

        /// <summary>The exact command in a read-only monospace box that wraps, measured and always scrollable (§21 review C6).</summary>
        internal static TextBox CommandBox(string text) => global::OptimizationTool.Broker.CommandBox.Create(text, 470, new Padding(0, 6, 0, 2));

        protected override void Dispose(bool disposing)
        {
            if (disposing) _timer.Dispose();
            base.Dispose(disposing);
        }
    }
}
