using OptimizationTool.Engine.Commands;
using static OptimizationTool.Tests.Commands.StepGuardTestKit;

namespace OptimizationTool.Tests.Commands;

/// <summary>
/// §21 final R: the check and the launch use the same resolver. The guard lists every program a step starts the way the
/// run will find it: relative to the folder the step moved to (item 6), by its bare name for a PATH lookup (item 5), and
/// with the environment the step runs with (item 2). Parse fixtures only; nothing runs.
/// </summary>
public class StepGuardFinalRTests
{
    private const string AdminFolder = @"C:\ProgramData\OptimizationTool\plan-run\w-0123456789abcdef";

    /// <summary>An administrator step's environment as the helper builds it: from scratch, TEMP and TMP its own folder.</summary>
    private static readonly Dictionary<string, string> AdminEnv = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SystemRoot"] = @"C:\Windows", ["PATH"] = @"C:\Windows\system32;C:\Windows\system32\Wbem;C:\Windows\system32\WindowsPowerShell\v1.0",
        ["TEMP"] = AdminFolder, ["TMP"] = AdminFolder, ["USERPROFILE"] = @"C:\Users\jamie", ["ProgramFiles"] = @"C:\Program Files",
    };

    private static StepAssessment AssessAsAdmin(string text) =>
        new StepGuard().Assess(text, Parse(text), Context() with { StepEnvironment = StepProgramPath.GuardEnvironment(AdminEnv, AdminFolder) });

    // ---------------------------------------------------------------- item 6: a relative subfolder is kept

    [Theory]
    [InlineData(@"Set-Location .\sub; & .\setup.exe", @".\sub\setup.exe")]
    [InlineData(@"cd sub; .\setup.exe /S", @".\sub\setup.exe")]
    [InlineData(@"Set-Location .\sub; Set-Location ..; & .\setup.exe", @".\setup.exe")]
    public void Item6_a_program_after_moving_into_a_subfolder_is_listed_in_that_subfolder(string text, string program)
    {
        var a = Assess(text);
        Assert.Equal([program], a.Programs);
        // The host and the helper resolve it with the same resolver, inside the folder the step runs in.
        Assert.Equal(AdminFolder + program[1..], StepProgramPath.Resolve(program, AdminFolder));
    }

    [Fact]
    public void Item6_climbing_out_of_the_steps_folder_is_never_placed()
    {
        var a = Assess(@"Set-Location .\sub; & ..\..\setup.exe");
        Assert.Equal(StepTier.Danger, a.Tier);
        Assert.Empty(a.Programs);
    }

    [Fact]
    public void Item6_a_subfolder_of_the_steps_folder_is_still_the_steps_folder()
    {
        var a = Expect(@"Set-Location .\sub; Remove-Item .\cache -Recurse", "allowed", null);
        Assert.Empty(a.Programs);
    }

    // ---------------------------------------------------------------- item 5: a bare name is listed for the PATH lookup

    [Fact]
    public void Item5_a_program_named_without_a_folder_is_listed_by_its_name_and_its_folder_copy()
    {
        var a = Assess("vendor-tool.exe /S");
        Assert.Equal([@"?.\vendor-tool.exe", "vendor-tool.exe"], a.Programs);
        Assert.Contains(StepTags.Program, a.Tags);
        Assert.Equal([@"?.\vendor-tool.exe", "vendor-tool.exe"], Assess("Start-Process vendor-tool.exe -Wait").Programs);
    }

    [Fact]
    public void Item5_a_hyphenated_bare_name_is_looked_up_before_it_counts_as_a_cmdlet()
    {
        Assert.Equal(["vendor-tool"], Assess("vendor-tool /S").Programs);
        var unknown = Assess("vendortool /S");
        Assert.Equal(["vendortool"], unknown.Programs);
        Assert.Equal(StepTier.Danger, unknown.Tier);
    }

    [Theory]
    [InlineData("sc.exe stop wuauserv")]
    [InlineData("Remove-Item \"$env:TEMP\\*\" -Recurse -Force")]
    public void Item5_known_tools_and_cmdlets_with_rules_list_nothing(string text) => Assert.Empty(Assess(text).Programs);

    // ---------------------------------------------------------------- item 2: the environment the step runs with

    [Theory]
    [InlineData("& \"$env:TEMP\\setup.exe\" /S")]
    [InlineData("Start-Process -FilePath \"$env:TEMP\\setup.exe\" -Wait")]
    public void Item2_an_administrator_steps_TEMP_is_its_own_folder(string text)
    {
        // As the user (the host's own environment) TEMP is the user's temp folder; as administrator it is the step's folder.
        Assert.Equal([@"C:\Users\jamie\AppData\Local\Temp\setup.exe"], Assess(text).Programs);
        var admin = AssessAsAdmin(text);
        Assert.Equal([@".\setup.exe"], admin.Programs);
        Assert.Equal(AdminFolder + @"\setup.exe", StepProgramPath.Resolve(admin.Programs[0], AdminFolder));
    }

    [Fact]
    public void Item2_the_step_environment_reads_values_but_never_narrows_the_protected_places()
    {
        // TEMP read as the step's folder: emptying it is the step's own folder.
        Assert.Equal(StepTier.Allowed, AssessAsAdmin("Remove-Item \"$env:TEMP\\*\" -Recurse -Force").Tier);
        // The places still come from the host's environment (OneDrive is not in the administrator environment).
        var ctx = Context() with { StepEnvironment = StepProgramPath.GuardEnvironment(AdminEnv, AdminFolder) };
        Assert.Equal(@"C:\Users\jamie\OneDrive", ctx.Environment!("OneDrive"));
        Assert.Null(ctx.StepEnvironment!("OneDrive"));
    }

    [Fact]
    public void Item2_the_guard_environment_reads_the_folder_as_dot_and_keeps_every_other_value()
    {
        var env = StepProgramPath.GuardEnvironment(AdminEnv, AdminFolder);
        Assert.Equal(".", env("TEMP"));
        Assert.Equal(".", env("tmp"));
        Assert.Equal(AdminEnv["PATH"], env("PATH"));
        Assert.Null(env("OneDrive"));
        var inside = StepProgramPath.GuardEnvironment(new Dictionary<string, string> { ["X"] = AdminFolder + @"\dl\" }, AdminFolder + @"\");
        Assert.Equal(@".\dl", inside("X"));
    }

    [Fact]
    public async Task Item2_the_helpers_parser_assesses_with_the_step_environment()
    {
        var env = StepProgramPath.GuardEnvironment(AdminEnv, AdminFolder);
        var parser = new WorkerStepParser(new RunCommandTests.FakeWorkers(), stepEnvironment: env);
        await using var session = await parser.OpenAsync(CancellationToken.None);
        Assert.Same(env, session!.Context.StepEnvironment);
        Assert.Null((await new WorkerStepParser(new RunCommandTests.FakeWorkers()).OpenAsync(CancellationToken.None))!.Context.StepEnvironment);
    }

    [Fact]
    public void Item2_the_administrator_guard_environment_is_the_run_environment_with_its_folder_as_dot()
    {
        var env = OptimizationTool.Windows.Commands.WindowsCommandStepRunner.AdministratorGuardEnvironment();
        Assert.Equal(".", env("TEMP"));
        Assert.Equal(".", env("TMP"));
        Assert.Equal(OptimizationTool.Windows.Commands.WindowsCommandStepRunner.AdministratorEnvironment(AdminFolder)["PATH"], env("PATH"));
    }
}
