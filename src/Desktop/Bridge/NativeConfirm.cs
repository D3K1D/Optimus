namespace OptimizationTool.Desktop.Bridge;

/// <summary>
/// S-10 (design v114, "Native confirms"): Windows' own Yes/No box, titled "Optimus", with No as the default button. Used
/// only where a forged click in the page would do real harm: pairing an AI and moving the data aside (F-6). True only for
/// an explicit Yes; No, Esc and closing are false. Production: <c>WinFormsNativeConfirm</c>; tests use a fake.
/// </summary>
public interface INativeConfirm
{
    Task<bool> ConfirmAsync(string text, CancellationToken ct);
}

/// <summary>The native confirms' words (design v114, RoundTwo README "Native confirms").</summary>
public static class NativeConfirmText
{
    public const string Title = "Optimus";

    /// <summary>F-6: replaces the in-page confirm, so the user confirms once.</summary>
    public const string StartFresh = "Move your Optimus data aside and start fresh? Nothing is deleted.";

    /// <summary>Pairing an AI: its name (the provider's label) and the 4-digit code the AI shows.</summary>
    public static string Pairing(string ai, string code) => $"Connect {ai} to Optimus? Choose Yes only if {ai} shows code {code}.";
}
