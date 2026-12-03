using OptimizationTool.Engine.Commands;

namespace OptimizationTool.Tests.Commands;

/// <summary>§21 review B4 × C3: a program the guard lists as <c>.\name</c> is resolved against the folder the step runs in.</summary>
public class StepProgramPathTests
{
    private const string Folder = @"C:\ProgramData\OptimizationTool\plan-run\w-0123456789abcdef";

    [Theory]
    [InlineData(@".\setup.exe", Folder + @"\setup.exe")]
    [InlineData(@".\sub\tool.exe", Folder + @"\sub\tool.exe")]
    [InlineData(@"C:\dl\setup.exe", @"C:\dl\setup.exe")] // a full path stays as it is
    public void Resolves_inside_the_steps_folder(string program, string expected) =>
        Assert.Equal(expected, StepProgramPath.Resolve(program, Folder));

    [Theory]
    [InlineData(@".\")]
    [InlineData(@".\..\setup.exe")]
    [InlineData(@".\sub\..\..\setup.exe")]
    [InlineData(@".\.\setup.exe")]
    [InlineData(@".\a\\b.exe")]
    [InlineData(@".\C:\x.exe")]
    [InlineData(@".\setup.exe:stream")]
    [InlineData(@".\*.exe")]
    public void A_path_that_does_not_resolve_inside_the_folder_is_null(string program) => Assert.Null(StepProgramPath.Resolve(program, Folder));

    /// <summary>§21 review 2d: work outside the step's job is the grey detached tag (Design v110), never red; the undo's own too.</summary>
    [Fact]
    public void Work_outside_the_steps_job_is_the_grey_detached_tag()
    {
        var outside = new StepAssessment(StepTier.Allowed, null, null, [StepTags.Program], true, null) { OutsideJob = true };
        var inside = new StepAssessment(StepTier.Allowed, null, null, [StepTags.Service], true, null);
        var view = StepGuardView.Combine(outside, inside);
        Assert.Equal([StepTags.Program, StepTags.Detached, StepTags.Service], view.Tags);
        Assert.Equal([StepTags.Service], view.UndoTags);
        Assert.Equal([StepTags.Detached], StepGuardView.Combine(inside, outside).UndoTags!.Where(t => t == StepTags.Detached));
        Assert.DoesNotContain(StepTags.Detached, StepTags.Red);
        Assert.Empty(StepBadgeWords.RedWords(view.Tags));
        Assert.Equal("Keeps running on its own", StepBadgeWords.GreyWord(StepTags.Detached));
        Assert.DoesNotContain(StepTags.Detached, StepGuardView.Combine(inside, null).Tags);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"relative\folder")]
    public void Without_a_full_folder_a_relative_program_is_null(string? folder) => Assert.Null(StepProgramPath.Resolve(@".\setup.exe", folder));

    // ---------------------------------------------------------------- §21 final R: the one lookup before a step starts

    private static readonly Dictionary<string, string> Env = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PATH"] = @"C:\Windows\system32;C:\Tools;""C:\Vendor Tools""", ["PATHEXT"] = ".COM;.EXE;.BAT;.CMD",
    };

    private static string? E(string name) => Env.TryGetValue(name, out var v) ? v : null;

    private static (StepProgramPath.Lookup Lookup, CommandStepPlanTests.FakeSignatures Files) Open(string[] listed, params string[] present)
    {
        var files = new CommandStepPlanTests.FakeSignatures();
        foreach (var p in present) files.Files[p] = (DateTimeOffset.UnixEpoch, ProgramSignatureResult.Signed);
        return (StepProgramPath.Open(listed, Folder, E, files), files);
    }

    [Fact]
    public void Item3_a_program_missing_when_the_step_starts_refuses_the_step_and_holds_nothing()
    {
        var (lookup, files) = Open([@"C:\dl\a.exe", @".\setup.exe"], @"C:\dl\a.exe");
        Assert.Equal(StepProgramPath.Missing, lookup.Code);
        Assert.Empty(lookup.Programs);
        Assert.False(files.IsHeld(@"C:\dl\a.exe")); // what was held before the refusal is let go
        Assert.Equal(StepProgramPath.Missing, Open([@"C:\dl\gone.exe"]).Lookup.Code);
    }

    [Fact]
    public void Item6_a_relative_program_in_a_subfolder_is_found_inside_the_steps_folder()
    {
        var (lookup, files) = Open([@".\sub\setup.exe"], Folder + @"\sub\setup.exe");
        Assert.True(lookup.Ok);
        Assert.Equal(Folder + @"\sub\setup.exe", Assert.Single(lookup.Programs).Path);
        Assert.True(files.IsHeld(Folder + @"\sub\setup.exe"));
        Assert.Equal(StepProgramPath.Unresolved, Open([@".\..\setup.exe"]).Lookup.Code);
    }

    [Fact]
    public void Item5_a_bare_name_is_found_on_the_steps_PATH_first_match_wins()
    {
        var (lookup, _) = Open(["vendor-tool.exe"], @"C:\Tools\vendor-tool.exe", @"C:\Vendor Tools\vendor-tool.exe");
        Assert.Equal(@"C:\Tools\vendor-tool.exe", Assert.Single(lookup.Programs).Path);
        // Without an extension: .ps1 then PATHEXT, folder by folder.
        Assert.Equal(@"C:\Vendor Tools\vendor-tool.CMD", Assert.Single(Open(["vendor-tool"], @"C:\Vendor Tools\vendor-tool.cmd").Lookup.Programs).Path);
        Assert.Equal(@"C:\Tools\vendor-tool.ps1", Assert.Single(Open(["vendor-tool"], @"C:\Tools\vendor-tool.ps1", @"C:\Tools\vendor-tool.exe").Lookup.Programs).Path);
    }

    [Fact]
    public void Item5_a_bare_name_found_nowhere_is_refused_unless_it_is_a_cmdlet_name()
    {
        Assert.Equal(StepProgramPath.Unresolved, Open(["vendor-tool.exe"]).Lookup.Code);
        Assert.Equal(StepProgramPath.Unresolved, Open(["vendortool"]).Lookup.Code);
        var cmdlet = Open(["vendor-tool", "Set-NetIPInterface"]).Lookup;
        Assert.True(cmdlet.Ok);
        Assert.Empty(cmdlet.Programs);
        Assert.Equal(StepProgramPath.Unresolved, Open(["ven*.exe"]).Lookup.Code);
    }

    [Fact]
    public void Item5_the_folder_copy_of_a_bare_name_is_checked_when_it_is_there()
    {
        // Start-Process and cmd look in the current folder too: the copy there is checked, and the PATH copy as well.
        var both = Open([@"?.\setup.exe", "setup.exe"], Folder + @"\setup.exe", @"C:\Tools\setup.exe").Lookup;
        Assert.Equal([Folder + @"\setup.exe", @"C:\Tools\setup.exe"], both.Programs.Select(p => p.Path));
        var folderOnly = Open([@"?.\setup.exe", "setup.exe"], Folder + @"\setup.exe").Lookup;
        Assert.Equal([Folder + @"\setup.exe"], folderOnly.Programs.Select(p => p.Path));
        Assert.Equal(StepProgramPath.Unresolved, Open([@"?.\setup.exe", "setup.exe"]).Lookup.Code);
    }

    [Fact]
    public void A_locked_program_refuses_the_step()
    {
        var files = new CommandStepPlanTests.FakeSignatures();
        files.Locked.Add(@"C:\Tools\vendor-tool.exe");
        Assert.Equal(StepProgramPath.Locked, StepProgramPath.Open(["vendor-tool.exe"], Folder, E, files).Code);
    }

    [Fact]
    public void Without_a_signature_seam_every_program_is_returned_unheld_and_a_cmdlet_name_is_left_alone()
    {
        var lookup = StepProgramPath.Open([@"C:\dl\a.exe", "vendor-tool.exe", "Set-NetIPInterface"], Folder, E, null);
        Assert.Equal([@"C:\dl\a.exe", @"C:\Windows\system32\vendor-tool.exe"], lookup.Programs.Select(p => p.Path));
        Assert.All(lookup.Programs, p => Assert.Null(p.Held));
    }
}
