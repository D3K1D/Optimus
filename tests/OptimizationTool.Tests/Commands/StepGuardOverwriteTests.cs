using OptimizationTool.Engine.Commands;
using static OptimizationTool.Tests.Commands.StepGuardTestKit;

namespace OptimizationTool.Tests.Commands;

/// <summary>
/// S-follow: S-6's "deletes" tag on an overwrite lands only when something is at the target now. The guard asks
/// <see cref="ClassifyContext.ItemExists"/>; here that looks in a temp folder made for the test (the drive path's
/// letter and colon become a folder in it), read-only. Every text is a parse fixture: nothing runs.
/// </summary>
public sealed class StepGuardOverwriteTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("optimus-sfollow-");

    public void Dispose() => _root.Delete(recursive: true);

    private string Local(string drivePath) => Path.Combine(_root.FullName, drivePath.Replace(":", "", StringComparison.Ordinal));

    private void Make(string drivePath, bool folder = false)
    {
        var local = Local(drivePath);
        if (folder) { Directory.CreateDirectory(local); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        File.WriteAllText(local, "x");
    }

    private List<string> Looked { get; } = [];

    private StepAssessment AssessOnDisk(string text)
    {
        var ctx = Context() with
        {
            ItemExists = p =>
            {
                Looked.Add(p);
                var local = Local(p);
                return File.Exists(local) || Directory.Exists(local);
            },
        };
        return new StepGuard().Assess(text, Parse(text), ctx);
    }

    [Theory]
    [InlineData(@"Set-Content ""$env:USERPROFILE\Documents\thesis.docx"" ''", @"C:\Users\jamie\Documents\thesis.docx")]
    [InlineData(@"'x' | Out-File C:\tools\a.txt", @"C:\tools\a.txt")]
    [InlineData(@"Get-Process > ""$env:USERPROFILE\Documents\procs.txt""", @"C:\Users\jamie\Documents\procs.txt")]
    [InlineData(@"Copy-Item .\new.cfg C:\tools\app.cfg", @"C:\tools\app.cfg")]
    [InlineData(@"Move-Item .\new.cfg C:\tools\app.cfg -Force", @"C:\tools\app.cfg")]
    [InlineData(@"[IO.File]::WriteAllText('C:\tools\app.cfg', 'x')", @"C:\tools\app.cfg")]
    [InlineData(@"[IO.File]::Copy('.\a.cfg', 'C:\tools\app.cfg', $true)", @"C:\tools\app.cfg")]
    public void AnOverwriteIsTaggedOnlyWhenTheFileIsThere(string text, string target)
    {
        var none = AssessOnDisk(text);
        Assert.DoesNotContain(StepTags.Deletes, none.Tags);
        Assert.Equal(StepTier.Allowed, none.Tier);
        Assert.Contains(Looked, p => string.Equals(p, target, StringComparison.OrdinalIgnoreCase));

        Make(target);
        var there = AssessOnDisk(text);
        Assert.Contains(StepTags.Deletes, there.Tags);
        Assert.Equal(StepTier.Allowed, there.Tier);
    }

    [Fact]
    public void ACopyIntoAFolderThatIsThereIsTagged()
    {
        Make(@"C:\tools\app.cfg", folder: true);
        Assert.Contains(StepTags.Deletes, AssessOnDisk(@"Copy-Item .\new.cfg C:\tools\app.cfg").Tags);
    }

    [Fact]
    public void WithNoWayToLookEveryOverwriteIsTaggedAsBefore() =>
        Expect(@"[IO.File]::WriteAllText('C:\tools\app.cfg', 'x')", "allowed", null, "deletes", "user");

    [Fact]
    public void AppendingAndTheStepsOwnFolderNeverLook()
    {
        Assert.Empty(AssessOnDisk(@"Add-Content C:\tools\log.txt 'x'").Tags);
        Assert.Empty(AssessOnDisk(@"Set-Content .\notes.txt 'x'").Tags);
        Assert.Empty(Looked);
    }

    [Fact]
    public void GuardDiskSeesTempFilesAndFoldersAndSaysThereWhenItCantTell()
    {
        var file = Path.Combine(_root.FullName, "a.txt");
        File.WriteAllText(file, "x");
        Assert.True(GuardDisk.Exists(file));
        Assert.True(GuardDisk.Exists(_root.FullName));
        Assert.False(GuardDisk.Exists(Path.Combine(_root.FullName, "missing.txt")));
        Assert.True(GuardDisk.Exists(@"relative\x.txt"));      // not a drive path: can't tell
        Assert.True(GuardDisk.Exists(@"\\server\share\x.txt")); // a network path: never looked up
    }
}
