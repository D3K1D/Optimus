using System.Text.Json.Nodes;
using OptimizationTool.Desktop.Bridge;

namespace OptimizationTool.Desktop.Tests;

/// <summary>
/// m9 §20.7: the native "Uninstall a program" window (design README, page UninstallChange) built from a program.uninstall
/// plan: its title bar, heading, who asked, Maker / Version / Size, the pinned uninstaller (RemovalWords "Native pinned rows"),
/// the two fixed lines, the red block and the tick. No window is shown.
/// </summary>
public sealed class UninstallApprovalTextTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
    private const string Sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    internal static JsonObject Plan(string signature = "valid", string? signer = "Contoso Ltd", string path = @"C:\Program Files\Contoso\unins000.exe",
        string args = "/LOG", string sha = Sha, long? size = 2_097_152, string? publisher = "Contoso Ltd") => new()
    {
        ["planId"] = "plan-0123456789abcdef", ["actionId"] = "program.uninstall", ["kind"] = "provider", ["label"] = "Uninstall a program",
        ["what"] = "Opens a program's own uninstaller as you, as Windows Settings does; you follow its steps. To get the program back, install it again.",
        ["target"] = new JsonObject
        {
            ["type"] = "program", ["id"] = @"hklm64\Contoso Studio", ["scope"] = "hklm64", ["keyName"] = "Contoso Studio", ["label"] = "Contoso Studio",
            ["publisher"] = publisher, ["version"] = "4.2.1", ["sizeBytes"] = size,
            ["program"] = new JsonObject { ["path"] = path, ["arguments"] = args, ["signer"] = signer, ["signature"] = signature, ["sha256"] = sha, ["msi"] = false, ["productCode"] = null },
        },
        ["rows"] = new JsonArray(new JsonObject { ["label"] = "Program", ["before"] = "Contoso Studio", ["after"] = "Uninstalled" }),
        ["context"] = new JsonArray(new JsonArray("Maker", "Contoso Ltd")), ["tradeoffs"] = new JsonArray(),
        ["privilege"] = "none", ["flags"] = new JsonArray("irreversible", "runs_code"), ["undo"] = new JsonObject { ["supported"] = false, ["conditions"] = null },
        ["requestedBy"] = new JsonObject { ["kind"] = "claude_code" }, ["expiresAt"] = T0.AddMinutes(5).ToString("O"),
        ["why"] = new JsonObject { ["text"] = "It takes 6 GB and you said you don't use it.", ["by"] = "Claude" },
    };

    [Fact]
    public void The_window_has_the_designed_words_in_order_and_the_pinned_uninstaller()
    {
        var view = PlanView.From(Plan())!;
        Assert.NotNull(view.Uninstall);
        Assert.True(view.NeedsTick);
        Assert.Equal("Optimus · Uninstall a program", ApprovalDialogText.UninstallTitleBar);
        Assert.Equal(
        [
            "Uninstall Contoso Studio?", "Asked by Claude", "From Claude: It takes 6 GB and you said you don't use it.",
            "Maker: Contoso Ltd", "Version: 4.2.1", "Size: 2 MB",
            @"Starts: C:\Program Files\Contoso\unins000.exe /LOG", "Signed by: Contoso Ltd", "Fingerprint (SHA-256): " + Sha,
            "Its own uninstaller opens. Follow its steps there.", "Windows may ask for administrator rights.",
        ], ApprovalDialogText.PlanBody(view).Select(l => l.Text));
        Assert.Equal("This can’t be undone. To get it back, install it again.", ApprovalDialogText.RedBlock(view));
        Assert.Equal("I understand this can’t be undone", PlanView.TickText);
        Assert.Equal(PlanView.FlaggedApproveDelay, view.Delay);
    }

    [Fact]
    public void Unknown_values_are_left_out_and_an_unsigned_uninstaller_says_so()
    {
        var view = PlanView.From(Plan(signature: "none", signer: null, size: null, publisher: null, args: ""))!;
        var lines = ApprovalDialogText.PlanBody(view).Select(l => l.Text).ToList();
        Assert.DoesNotContain(lines, l => l.StartsWith("Maker", StringComparison.Ordinal) || l.StartsWith("Size", StringComparison.Ordinal));
        Assert.Contains(@"Starts: C:\Program Files\Contoso\unins000.exe", lines);
        // Not signed or not valid: the value alone, in red (RemovalWords), never "Signed by".
        Assert.Contains(ApprovalDialogText.PlanBody(view), l => (l.Kind, l.Text) == (DialogLineKind.RowRed, "Not signed"));
        Assert.DoesNotContain(lines, l => l.StartsWith("Signed by", StringComparison.Ordinal));
        Assert.Contains(ApprovalDialogText.PlanBody(PlanView.From(Plan(signature: "invalid"))!), l => (l.Kind, l.Text) == (DialogLineKind.RowRed, "Signature not valid"));
        Assert.Contains(ApprovalDialogText.PlanBody(PlanView.From(Plan())!), l => (l.Kind, l.Text) == (DialogLineKind.Row, "Signed by: Contoso Ltd"));
    }

    [Theory]
    [InlineData(@"C:\Program Files\Contoso\un  ins.exe", Sha)]     // cleaning would change the path: never shown differently
    [InlineData("", Sha)]
    [InlineData(@"C:\Program Files\Contoso\unins000.exe", "not-a-hash")]
    public void A_pin_the_window_cannot_show_exactly_refuses_the_window(string path, string sha) =>
        Assert.Null(PlanView.From(Plan(path: path, sha: sha)));

    [Fact]
    public void Other_plans_keep_the_change_window()
    {
        var plan = Plan();
        plan["actionId"] = "app.uninstall_store";
        var view = PlanView.From(plan)!;
        Assert.Null(view.Uninstall);
        Assert.Equal("Uninstall a program", ApprovalDialogText.PlanBody(view)[0].Text);
    }
}
