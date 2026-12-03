namespace OptimizationTool.Broker;

/// <summary>
/// §21 review C6: the read-only monospace box that shows an exact command (or a program's file name) in the helper's
/// windows. The user must be able to see every character: the height comes from measuring the wrapped text at the box's
/// own width (not a characters-per-line guess), capped at <see cref="MaxLines"/>, and the box can always scroll
/// vertically, so nothing is ever cut whatever the measure says. It can take focus, so the keyboard can scroll it too.
/// </summary>
internal static class CommandBox
{
    public const int MaxLines = 8;

    public static TextBox Create(string text, int width, Padding margin)
    {
        var font = new Font("Consolas", 9.5f);
        var shown = text.ReplaceLineEndings("\r\n");
        var lines = Math.Min(LinesFor(shown, font, width), MaxLines);
        return new TextBox
        {
            Text = shown, ReadOnly = true, Multiline = true, WordWrap = true, TabStop = true, ScrollBars = ScrollBars.Vertical,
            Font = font, Width = width, Height = lines * font.Height + 8, Margin = margin, BorderStyle = BorderStyle.FixedSingle,
        };
    }

    /// <summary>How many lines the text wraps to inside a box this wide (its border, edit margins and scrollbar taken off).</summary>
    internal static int LinesFor(string text, Font font, int width)
    {
        var inner = Math.Max(1, width - SystemInformation.VerticalScrollBarWidth - 10);
        const TextFormatFlags flags = TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPadding;
        var size = TextRenderer.MeasureText(text.Length == 0 ? " " : text, font, new Size(inner, int.MaxValue), flags);
        var line = TextRenderer.MeasureText("X", font, new Size(inner, int.MaxValue), flags).Height;
        // One line of slack: the edit control's own wrapping can differ from the measure by a word.
        return Math.Max(1, (int)Math.Ceiling(size.Height / (double)Math.Max(1, line)) + (size.Height > line ? 1 : 0));
    }
}
