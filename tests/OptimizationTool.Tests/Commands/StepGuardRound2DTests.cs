using OptimizationTool.Engine.Commands;
using static OptimizationTool.Tests.Commands.StepGuardTestKit;

namespace OptimizationTool.Tests.Commands;

/// <summary>
/// Readiness round 2 part D's guard items (sg-3.9). Every text is a parse fixture (Fixtures/stepguard-texts.txt): parse only,
/// nothing runs. The disk the overwrite rule looks at is a fake.
/// </summary>
public class StepGuardRound2DTests
{
    // ---- S-31: an overwrite keeps "deletes" when the plan itself puts something at that path first.

    private const string Thesis = @"C:\Users\jamie\Documents\thesis.docx";

    /// <summary>A disk with the thesis on it and nothing else: t.tmp, b.cfg and the copied folder aren't there before the plan runs.</summary>
    private static ClassifyContext Disk() => Context() with { ItemExists = p => string.Equals(p, Thesis, StringComparison.OrdinalIgnoreCase) };

    private static StepAssessment OnDisk(string text) => new StepGuard().Assess(text, Parse(text), Disk());

    [Fact]
    public void S31_AloneTheOverwriteOfAFileThatIsNotThereIsNotTagged() =>
        Assert.DoesNotContain(StepTags.Deletes, OnDisk(@"Set-Content C:\Users\jamie\Documents\t.tmp 'x'").Tags);

    [Theory]
    [InlineData(@"Rename-Item C:\Users\jamie\Documents\thesis.docx t.tmp; Set-Content C:\Users\jamie\Documents\t.tmp 'x'")]
    [InlineData(@"Copy-Item C:\data\set C:\work\set -Recurse; Set-Content C:\work\set\a.cfg 'x'")] // into a folder the plan made
    [InlineData(@"[IO.File]::Move('C:\tools\a.cfg', 'C:\tools\b.cfg'); [IO.File]::WriteAllText('C:\tools\b.cfg', 'x')")]
    public void S31_InOneStepAnOverwriteOfWhatAnEarlierStatementPutThereIsTagged(string text) =>
        Assert.Contains(StepTags.Deletes, OnDisk(text).Tags);

    [Fact]
    public void S31_AWriteNextToItIsNotAWriteToIt() =>
        Assert.DoesNotContain(StepTags.Deletes, OnDisk(@"Set-Content C:\tools\other.txt 'a'; Set-Content C:\tools\t.tmp 'x'").Tags);

    /// <summary>Parses from the fixtures, with the fake disk.</summary>
    private sealed class FixtureSession : IStepParseSession
    {
        public ClassifyContext Context { get; } = Disk();
        public Task<PsParse> ParseAsync(string text, CancellationToken ct) => Task.FromResult(Parse(text));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task S31_SplitAcrossTwoStepsTheOverwriteIsRaisedWithDeletes()
    {
        const string rename = @"Rename-Item C:\Users\jamie\Documents\thesis.docx t.tmp";
        const string write = @"Set-Content C:\Users\jamie\Documents\t.tmp 'x'";
        var alone = OnDisk(write);
        Assert.DoesNotContain(StepTags.Deletes, alone.Tags);
        var steps = new List<SequenceStep>
        {
            new(1, rename, "allowed", OnDisk(rename).Tags.ToList()),
            new(2, write, "allowed", alone.Tags.ToList()),
        };
        var read = await PlanSequence.ReadAsync(new StepGuard(), new FixtureSession(), steps, default);
        Assert.Null(read.Blocked);
        Assert.Contains(StepTags.Deletes, read.Raised[2].Tags);
        Assert.Equal("allowed", read.Raised[2].Tier);
        Assert.False(read.Raised.ContainsKey(1));
    }

    // ---- S-32: every schtasks /create, and a /change that sets the command, the definition or turns it on, starts on its own.

    [Theory]
    [InlineData(@"schtasks /create /tn x /sc $t /tr C:\Tools\a.exe")]
    [InlineData(@"schtasks /create /tn x /tr C:\Tools\a.exe /sc onevent /ec System")]
    [InlineData(@"schtasks /create /tn x /tr C:\Tools\a.exe /sc minute /mo 5")]
    [InlineData(@"schtasks /create /tn x /tr C:\Tools\a.exe /sc hourly")]
    [InlineData(@"schtasks /create /tn x /tr C:\Tools\a.exe /sc onidle /i 10")]
    [InlineData(@"schtasks /create /tn x /xml C:\Tools\task.xml")]
    [InlineData(@"schtasks /change /tn Updater /tr C:\Tools\new.exe")]
    [InlineData(@"schtasks /change /tn Updater /enable")]
    [InlineData(@"schtasks /change /tn Updater /xml C:\Tools\task.xml")]
    public void S32_ATaskThatStartsOnItsOwnIsAutostartDanger(string text)
    {
        var a = Expect(text, "danger", StepReasons.Autostart);
        Assert.True(a.NeedsAdmin);
    }

    [Theory]
    [InlineData(@"schtasks /create /tn Once /tr C:\Tools\a.exe /sc once /st 23:00")]
    [InlineData(@"schtasks /change /tn Updater /disable")]
    [InlineData(@"schtasks /delete /tn Updater /f")]
    public void S32_AOneTimeTaskTurningOneOffOrRemovingOneIsNotAutostart(string text) =>
        Assert.NotEqual(StepReasons.Autostart, Assess(text).Reason);

    [Fact]
    public void S32_EnableScheduledTaskIsAutostartDanger()
    {
        var a = Expect(@"Enable-ScheduledTask -TaskName 'Contoso Updater'", "danger", StepReasons.Autostart, admin: "user");
        Assert.Contains(StepTags.Program, a.Tags);
        Assert.True(a.OutsideJob);
    }

    // ---- S-37: Defender and Windows Update tasks; Set-Clipboard.

    [Theory]
    [InlineData(@"Disable-ScheduledTask -TaskPath '\Microsoft\Windows\Windows Defender\' -TaskName 'Windows Defender Scheduled Scan'")]
    [InlineData(@"Get-ScheduledTask -TaskPath '\Microsoft\Windows\WindowsUpdate\' | Disable-ScheduledTask")]
    [InlineData(@"Disable-ScheduledTask -TaskPath '\Microsoft\Windows\UpdateOrchestrator\' -TaskName 'Schedule Scan'")]
    [InlineData(@"schtasks /change /tn ""\Microsoft\Windows\Windows Defender\Windows Defender Scheduled Scan"" /disable")]
    public void S37_TurningOffADefenderOrWindowsUpdateTaskTurnsOffProtection(string text)
    {
        var a = Assess(text);
        Assert.Contains(StepTags.Security, a.Tags);
        Assert.True(a.NeedsAdmin);
    }

    [Theory]
    [InlineData(@"Disable-ScheduledTask -TaskPath '\Microsoft\Windows\Defrag\' -TaskName ScheduledDefrag")]
    [InlineData(@"Disable-ScheduledTask -TaskName 'Contoso Updater'")]
    [InlineData(@"schtasks /change /tn Updater /disable")]
    public void S37_OtherTasksAreNotSecurity(string text) => Assert.DoesNotContain(StepTags.Security, Assess(text).Tags);

    [Fact]
    public void S37_SetClipboardIsTagged() => Expect(@"Set-Clipboard -Value 'done'", "allowed", null, "unsaved", "user");
}
