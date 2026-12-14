using OptimizationTool.Engine.Commands;
using static OptimizationTool.Tests.Commands.StepGuardTestKit;

namespace OptimizationTool.Tests.Commands;

/// <summary>
/// Readiness round 2's guard items, sg-3.7 and sg-3.8. Every text is a parse fixture (Fixtures/stepguard-texts.txt): parse only,
/// nothing runs.
/// </summary>
public class StepGuardRound2Tests
{
    // ---- F-5: common cmdlets that were danger only because no rule knew them.

    [Theory]
    [InlineData(@"Disable-ScheduledTask -TaskName 'Contoso Updater'", "", "user")]
    [InlineData(@"Start-ScheduledTask -TaskName 'Contoso Updater'", "program", "user")]
    [InlineData(@"Stop-ScheduledTask -TaskName 'Contoso Updater'", "unsaved", "user")]
    [InlineData(@"Unregister-ScheduledTask -TaskName 'Contoso Updater' -Confirm:$false", "deletes", "user")]
    [InlineData(@"Disable-ScheduledTask -TaskPath '\Microsoft\Windows\Defrag\' -TaskName ScheduledDefrag", "", "admin")]
    [InlineData(@"Expand-Archive .\tool.zip -DestinationPath .\tool", "", "user")]
    [InlineData(@"Expand-Archive .\tool.zip", "", "user")]
    [InlineData(@"Expand-Archive C:\Users\jamie\Downloads\tool.zip -DestinationPath C:\tools\tool -Force", "deletes", "user")]
    [InlineData(@"Compress-Archive -Path .\logs -DestinationPath C:\Users\jamie\Desktop\logs.zip", "", "user")]
    [InlineData(@"Compress-Archive -Path .\logs -DestinationPath C:\Users\jamie\Desktop\logs.zip -Update", "deletes", "user")]
    [InlineData(@"Get-AppxPackage *zune* | Remove-AppxPackage", "deletes", "user")]
    [InlineData(@"Remove-AppxPackage Microsoft.ZuneMusic_10.0.0.0_x64__8wekyb3d8bbwe -AllUsers", "deletes", "admin")]
    [InlineData(@"Get-AppxProvisionedPackage -Online | Where-Object DisplayName -like '*Zune*' | Remove-AppxProvisionedPackage -Online", "deletes", "admin")]
    [InlineData(@"Unblock-File -Path C:\Users\jamie\Downloads\tool.ps1", "security", "user")]
    [InlineData(@"Get-ChildItem .\scripts | Unblock-File", "security", "user")]
    [InlineData(@"Set-Clipboard -Value 'done'", "unsaved", "user")] // S-37 (sg-3.9): was no tag
    [InlineData(@"Rename-Computer -NewName GAMING-PC", "restart", "admin")]
    [InlineData(@"Rename-Computer -NewName GAMING-PC -Restart", "restartsNow unsaved", "admin")]
    public void F5_CommonCmdletsHaveARule_NotDanger(string text, string tags, string admin)
    {
        var a = Expect(text, "allowed", null, tags, admin);
        // A task's program then runs on its own, outside the step's job (the grey "Keeps running on its own").
        Assert.Equal(text.StartsWith("Enable-ScheduledTask", StringComparison.Ordinal) || text.StartsWith("Start-ScheduledTask", StringComparison.Ordinal), a.OutsideJob);
    }

    [Fact]
    public void F5_AnArchiveIntoAStartupFolderIsStillAutostartDanger() =>
        Expect(@"Expand-Archive .\a.zip -DestinationPath ""$env:APPDATA\Microsoft\Windows\Start Menu\Programs\Startup""",
            "danger", StepReasons.Autostart);

    [Fact]
    public void F5_AnArchiveDestinationThatIsNotAConstantIsDanger() =>
        Expect(@"Expand-Archive -Path .\a.zip -DestinationPath $dest", "danger", StepReasons.TargetUnknown);

    // ---- R2-1 (sg-3.8): a scheduled task made to run at every sign-in or start is "Starts on its own".

    [Theory]
    [InlineData(@"schtasks /create /tn Updater /tr ""C:\Tools\updater.exe"" /sc onlogon")]
    [InlineData(@"schtasks /create /tn Updater /tr ""C:\Tools\updater.exe"" /sc onstart /ru SYSTEM")]
    [InlineData(@"schtasks.exe /create /sc ONLOGON /tn Updater /tr C:\Tools\updater.exe")]
    public void R2_1_ASignInOrStartTaskIsAutostartDanger(string text)
    {
        var a = Expect(text, "danger", StepReasons.Autostart);
        Assert.True(a.NeedsAdmin);
        Assert.True(a.OutsideJob);
        Assert.Contains(StepTags.Program, a.Tags);
    }

    // S-32 (sg-3.9): a daily task starts on its own too (was: not autostart under sg-3.8).
    [Fact]
    public void R2_1_ADailyTaskIsAutostartToo() =>
        Assert.Equal(StepReasons.Autostart, Assess(@"schtasks /create /tn Cleanup /tr ""C:\Tools\clean.exe"" /sc daily").Reason);

    [Fact]
    public void R2_1_AProtectedTargetInsideTheTaskStillBlocks() =>
        Expect(@"schtasks /create /tn x /tr ""cmd /c rd /s /q C:\Windows"" /sc onlogon", "blockedByTarget", "protected_path");
}
