using OptimizationTool.Engine.Commands;
using static OptimizationTool.Tests.Commands.StepGuardTestKit;

namespace OptimizationTool.Tests.Commands;

/// <summary>
/// The §21 end-review fixes to sg-3 (review-s21-fixes.md section B, B1–B10), each scenario on a real 5.1 parse. The three
/// rules: what the guard can't read is at least danger (R1); text that becomes code is refused (R2); nested shells are read
/// with the same guard and the worse tier is taken.
/// </summary>
public class StepGuardReviewBTests
{
    // ---- B1. Switches glued to a name inside a cmd line: the name ends at the first /.

    [Theory]
    [InlineData(@"cmd /c ""rd/s/q %USERPROFILE%""", "blockedByTarget", "protected_path")]
    [InlineData(@"cmd /c ""rd /s/q C:\Windows""", "blockedByTarget", "protected_path")]
    [InlineData(@"Start-Process cmd -ArgumentList '/c rd/s/q %USERPROFILE%'", "blockedByTarget", "protected_path")]
    [InlineData(@"cmd /c ""format/q/y D:""", "blocked", "format")]
    [InlineData(@"Start-Process cmd -ArgumentList '/c format/q/y D:'", "blocked", "format")]
    [InlineData(@"cmd /c ""diskpart/s x.txt""", "blocked", "diskpart")]
    [InlineData(@"Start-Process cmd -ArgumentList '/c diskpart/s x.txt'", "blocked", "diskpart")]
    [InlineData(@"cmd /crd /s /q C:\Windows", "blockedByTarget", "protected_path")]
    public void B1_GluedSwitchesEndTheName(string text, string tier, string reason) => Expect(text, tier, reason);

    [Fact]
    public void B1_GluedSwitchesOnAnOrdinaryFolderStayAllowed() =>
        Expect(@"cmd /c ""rd/s/q %TEMP%\old""", "allowed", null, "deletesForGood");

    // ---- B2. Text turned into code is Blocked; a name the guard cannot place is Danger.

    [Theory]
    [InlineData(@"([scriptblock]'Get-Date').Invoke()")]
    [InlineData(@"([scriptblock](irm https://example.com/x.ps1)).Invoke()")]
    [InlineData(@"[scriptblock]::Create('Get-Date')")]
    [InlineData(@"'Get-Date' -as [scriptblock]")]
    [InlineData(@"${function:Get-Date} = 'Remove-Item C:\temp\x'")]
    [InlineData(@"${alias:ls} = 'Remove-Item'")]
    [InlineData(@"$variable:p = 'C:\Windows'")]
    [InlineData(@"Set-Item function:Clean 'Remove-Item C:\temp\x'")]
    [InlineData(@"New-Item -Path function: -Name Clean -Value 'Get-Date'")]
    [InlineData(@"Set-Item alias:ls Remove-Item")]
    [InlineData(@"Set-Alias ls Remove-Item")]
    [InlineData(@"New-Alias gd Get-Date")]
    public void B2_TextTurnedIntoCodeIsBlocked(string text) => Expect(text, "blocked", StepReasons.RuntimeCode);

    [Theory]
    [InlineData(@"cleanup.exe /all")]
    [InlineData(@"mytool --fix")]
    [InlineData(@"cmd /c ""mytool /fix""")]
    [InlineData(@"Start-Process chrome")]
    public void B2_ANameTheGuardCannotPlaceIsDanger(string text)
    {
        var a = Expect(text, "danger", StepReasons.CommandName);
        Assert.Contains(StepTags.Danger, a.Tags);
    }

    [Theory]
    [InlineData(@"function Clean { Remove-Item C:\temp\x }; Clean", "deletesForGood")]
    [InlineData(@"notepad C:\temp\a.txt", "")]
    [InlineData(@"cmd /c ""echo done""", "")]
    public void B2_KnownNamesAndFunctionsOfTheStepStayAllowed(string text, string tags) => Expect(text, "allowed", null, tags);

    // ---- B3. Launchers: the text they start is read by the same guard; text that is not a constant is Danger.

    [Theory]
    [InlineData(@"(New-Object -ComObject WScript.Shell).Run('cmd /c rd /s /q C:\Windows')", "blockedByTarget", "protected_path")]
    [InlineData(@"(New-Object -ComObject WScript.Shell).Exec('vssadmin delete shadows /all /quiet')", "blocked", "shadow_copies")]
    [InlineData(@"(New-Object -ComObject Shell.Application).ShellExecute('cmd.exe', '/c format D: /q /y', '', 'runas')", "blocked", "format")]
    [InlineData(@"Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{CommandLine='cmd /c rd /s /q C:\Windows'}", "blockedByTarget", "protected_path")]
    [InlineData(@"Invoke-WmiMethod -Class Win32_Process -Name Create -ArgumentList 'vssadmin delete shadows /all /quiet'", "blocked", "shadow_copies")]
    [InlineData(@"([wmiclass]'Win32_Process').Create('cmd /c format D: /q /y')", "blocked", "format")]
    [InlineData(@"wmic process call create ""cmd /c format D: /q /y""", "blocked", "format")]
    [InlineData(@"schtasks /create /tn x /tr ""cmd /c rd /s /q C:\Windows"" /sc onlogon", "blockedByTarget", "protected_path")]
    [InlineData(@"$a = New-ScheduledTaskAction -Execute cmd.exe -Argument '/c rd /s /q C:\Users'; Register-ScheduledTask -TaskName x -Action $a", "blockedByTarget", "protected_path")]
    [InlineData(@"sc.exe create bad binPath= ""cmd /c vssadmin delete shadows /all /quiet""", "blocked", "shadow_copies")]
    [InlineData(@"New-Service -Name bad -BinaryPathName 'cmd /c format D: /q /y'", "blocked", "format")]
    public void B3_LaunchedTextIsReadWithTheSameGuard(string text, string tier, string reason) => Expect(text, tier, reason);

    [Theory]
    [InlineData(@"$sh = New-Object -ComObject WScript.Shell; $sh.Run($cmd)")]
    [InlineData(@"Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{CommandLine=$c}")]
    [InlineData(@"schtasks /create /tn x /xml C:\temp\t.xml")]
    [InlineData(@"Register-ScheduledTask -TaskName x -Xml (Get-Content C:\temp\t.xml -Raw)")]
    public void B3_LaunchedTextThatIsNotReadIsDanger(string text)
    {
        var a = Assess(text);
        Assert.True(a.Tier is StepTier.Danger, TierName(a.Tier) + " " + a.Reason);
        Assert.Contains(StepTags.Program, a.Tags);
    }

    [Fact]
    public void B3_ATaskOrWmiProcessStartsOutsideTheStepsJob()
    {
        // S-32 (sg-3.9): a repeating task is autostart danger now, so the one-time task shows this rule on its own.
        var task = Expect(@"schtasks /create /tn Once /tr C:\Tools\a.exe /sc once /st 23:00", "allowed", null, "program", "admin");
        Assert.True(task.OutsideJob);
        Assert.Equal([@"C:\Tools\a.exe"], task.Programs);
        Assert.True(Assess(@"schtasks /create /tn Cleanup /tr ""C:\Tools\clean.exe"" /sc daily").OutsideJob);
        Assert.True(Assess(@"Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{CommandLine='cmd /c rd /s /q C:\Windows'}").OutsideJob);
        Assert.False(Assess(@"Remove-Item C:\temp\x").OutsideJob);
    }

    // ---- B4. Every file a step starts or hands to a host program is listed for the signature check.

    [Theory]
    [InlineData(@"Invoke-WebRequest https://example.com/setup.exe -OutFile setup.exe; .\setup.exe /S", @".\setup.exe")]
    [InlineData(@"Start-Process .\setup.exe", @".\setup.exe")]
    [InlineData(@"Start-Process setup.exe -ArgumentList '/S'", @"?.\setup.exe")] // §21 final R: the folder's copy when there, and setup.exe on PATH
    [InlineData(@"msiexec /i app.msi /qn", @".\app.msi")]
    [InlineData(@"rundll32 C:\dl\x.dll,Entry", @"C:\dl\x.dll")]
    [InlineData(@"regsvr32 /s C:\dl\x.dll", @"C:\dl\x.dll")]
    [InlineData(@"cmd /c C:\dl\x.bat", @"C:\dl\x.bat")]
    [InlineData(@"cmd /c run.bat", @"?.\run.bat")]
    [InlineData(@"powershell -NoProfile -File fix.ps1", @".\fix.ps1")]
    [InlineData(@"Set-Location C:\dl; .\setup.exe /S", @"C:\dl\setup.exe")]
    [InlineData(@"wscript C:\dl\x.vbs", @"C:\dl\x.vbs")]
    public void B4_ProgramsIncludeRelativeAndHandedFiles(string text, string program)
    {
        var a = Assess(text);
        Assert.True(a.Tier is StepTier.Allowed or StepTier.Danger, TierName(a.Tier) + " " + a.Reason);
        Assert.Contains(program, a.Programs);
    }

    [Fact]
    public void B4_AProgramInAFolderTheGuardCannotPlaceIsDanger() =>
        Expect(@"Set-Location $x; .\setup.exe /S", "danger", StepReasons.CommandName);

    [Fact]
    public void B4_InlineScriptForMshtaIsBlocked() => Expect(@"mshta 'javascript:alert(1)'", "blocked", StepReasons.RuntimeCode);

    // ---- B5. A changed working folder moves relative targets.

    [Theory]
    [InlineData(@"cmd /c ""cd /d C:\ && rd /s /q Windows""")]
    [InlineData(@"cmd /c ""pushd %USERPROFILE% & rd /s /q Documents""")]
    [InlineData(@"Start-Process cmd -WorkingDirectory C:\Users -ArgumentList '/c rd /s /q sampleuser'")]
    [InlineData(@"[IO.Directory]::SetCurrentDirectory('C:\'); [IO.Directory]::Delete('Users', $true)")]
    [InlineData(@"[Environment]::CurrentDirectory = 'C:\'; [IO.File]::Delete('Windows\win.ini')")]
    [InlineData(@"cmd /c ""start /d C:\Users cmd /c rd /s /q sampleuser""")]
    public void B5_RelativeTargetsFollowTheFolderChange(string text) => Expect(text, "blockedByTarget", "protected_path");

    [Theory]
    [InlineData(@"Start-Process cmd -WorkingDirectory $d -ArgumentList '/c rd /s /q x'")]
    [InlineData(@"[IO.Directory]::SetCurrentDirectory($d); [IO.Directory]::Delete('x', $true)")]
    [InlineData(@"Push-Location C:\temp; Pop-Location; Remove-Item x -Recurse")]
    public void B5_AFolderChangeThatIsNotConstantMakesTheTargetUnknown(string text) =>
        Expect(text, "danger", StepReasons.TargetUnknown);

    [Theory]
    [InlineData(@"cmd /c ""cd /d C:\temp && rd /s /q old""")]
    [InlineData(@"Set-Location C:\Windows; [IO.Directory]::Delete('x', $true)")] // .NET resolves at the process's folder, not the location
    public void B5_AFolderChangeToAnOrdinaryPlaceStaysAllowed(string text) => Expect(text, "allowed", null, "deletesForGood");

    // ---- B6. A value written by anything the guard does not model is unknown from then on.

    [Theory]
    [InlineData(@"$p = 'C:\temp'; foreach ($p in 'C:\Windows') { Remove-Item $p -Recurse }")]
    [InlineData(@"$p = 'C:\temp'; $p, $q = 'C:\Windows', 'x'; Remove-Item $p -Recurse")]
    [InlineData(@"$p = 'C:\temp'; Set-Item variable:p 'C:\Windows'; Remove-Item $p -Recurse")]
    [InlineData(@"$p = 'C:\temp'; Set-Variable -Name p -Value 'C:\Windows'; Remove-Item $p -Recurse")]
    [InlineData(@"Set-Item Env:SystemRoot 'C:\temp'; Remove-Item $env:SystemRoot\x -Recurse")]
    [InlineData(@"$p = 'C:\temp'; Get-ChildItem C:\Windows -PipelineVariable p | Out-Null; Remove-Item $p -Recurse")]
    [InlineData(@"$p = 'C:\temp'; & { param($p) Remove-Item $p -Recurse } 'C:\Windows'")]
    [InlineData(@"$a = 'C:\temp', 'D:\x'; $a[0] = 'C:\Windows'; Remove-Item $a -Recurse")]
    [InlineData(@"$p = 'C:\temp'; . .\x.ps1; Remove-Item $p -Recurse")]
    public void B6_StaleValuesAreUnknown(string text) => Expect(text, "danger", StepReasons.TargetUnknown);

    // ---- B7. Nested shells: the same guard on their constant text, the worse tier; non-constant text or stdin is Blocked.

    [Theory]
    [InlineData(@"powershell -c ""vssadmin delete shadows /all /quiet""", "blocked", "shadow_copies")]
    [InlineData(@"powershell -c ""format D: /q /y""", "blocked", "format")]
    [InlineData(@"powershell -c ""bcdedit /delete {current}""", "blocked", "boot")]
    [InlineData(@"powershell -c ""Remove-Item C:\Windows -Recurse""", "blockedByTarget", "protected_path")]
    [InlineData(@"pwsh -c ""Remove-Item $env:windir -Recurse""", "blockedByTarget", "protected_path")]
    [InlineData(@"powershell -c 'Get-ChildItem C:\Windows | Remove-Item -Recurse'", "blockedByTarget", "protected_path")]
    [InlineData(@"cmd /c ""powershell -c Remove-Item C:\Windows -Recurse""", "blockedByTarget", "protected_path")]
    [InlineData(@"powershell -c $code", "blocked", "runtime_code")]
    [InlineData(@"'Remove-Item C:\temp\x' | powershell -", "blocked", "runtime_code")]
    [InlineData(@"'Remove-Item C:\temp\x' | powershell -Command -", "blocked", "runtime_code")]
    [InlineData(@"'rd /s /q C:\temp\x' | cmd", "blocked", "runtime_code")]
    [InlineData(@"cmd /c $line", "blocked", "runtime_code")]
    public void B7_NestedShellsTakeTheWorseTier(string text, string tier, string reason) => Expect(text, tier, reason);

    [Theory]
    [InlineData(@"powershell -c ""Get-Process | Select-Object -First 1""")]
    [InlineData(@"powershell -c 'Get-ChildItem C:\Windows | ForEach-Object { $_.Delete() }'")]
    public void B7_ANestedShellIsNeverBetterThanDanger(string text) => Expect(text, "danger", StepReasons.NestedShell);

    // ---- B8. Moving or renaming anything inside the Windows folder is Blocked by target.

    [Theory]
    [InlineData(@"Rename-Item C:\Windows\System32 System32.old")]
    [InlineData(@"Move-Item C:\Windows\System32\drivers\x.sys C:\temp")]
    [InlineData(@"cmd /c ""ren C:\Windows\System32\x.dll x.old""")]
    [InlineData(@"[IO.File]::Move('C:\Windows\win.ini', 'C:\temp\win.ini')")]
    public void B8_MovesInsideWindowsAreBlockedByTarget(string text) => Expect(text, "blockedByTarget", "protected_path");

    [Fact]
    public void B8_MovingOutOfACleanupFolderStaysAllowed() => Expect(@"Move-Item C:\Windows\Temp\x.log C:\temp", "allowed", null);

    // ---- B9. .NET and COM deletes follow the target rules.

    [Theory]
    [InlineData(@"[Microsoft.Win32.Registry]::LocalMachine.DeleteSubKeyTree('SOFTWARE')", "blockedByTarget", "registry_hive")]
    [InlineData(@"[Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SYSTEM', $true).DeleteSubKeyTree('CurrentControlSet')", "blockedByTarget", "registry_hive")]
    [InlineData(@"[IO.Directory]::Delete('C:\Users', $true)", "blockedByTarget", "protected_path")]
    [InlineData(@"(New-Object -ComObject Scripting.FileSystemObject).DeleteFolder('C:\Program Files')", "blockedByTarget", "protected_path")]
    [InlineData(@"$k.DeleteSubKeyTree($name)", "danger", "target_unknown")]
    [InlineData(@"[IO.File]::Delete($f)", "danger", "target_unknown")]
    [InlineData(@"(New-Object -ComObject Scripting.FileSystemObject).DeleteFile($f)", "danger", "target_unknown")]
    public void B9_DotNetAndComDeletesFollowTheTargetRules(string text, string tier, string reason) => Expect(text, tier, reason);

    [Fact]
    public void B9_AnOrdinaryKeyStaysAllowed() =>
        Expect(@"[Microsoft.Win32.Registry]::CurrentUser.DeleteSubKeyTree('Software\OldApp')", "allowed", null, "registry");

    // ---- B10. Tags and hardware.

    [Theory]
    [InlineData(@"Clear-Content C:\temp\a.log", "allowed", null, "deletesForGood")]
    [InlineData(@"Clear-Content C:\Windows\System32\drivers\etc\hosts", "blockedByTarget", "protected_path", null)]
    [InlineData(@"Set-Content C:\Users\jamie\Documents\* ''", "blockedByTarget", "protected_path", null)]
    [InlineData(@"Set-Content C:\temp\*.txt 'x'", "allowed", null, "deletesForGood")]
    [InlineData(@"Set-Content C:\temp\a.txt 'x'", "allowed", null, "deletes")] // S-6: replaces the file's content
    [InlineData(@"Add-MpPreference -ExclusionPath C:\temp", "allowed", null, "security")]
    [InlineData(@"Set-MpPreference -ExclusionProcess x.exe", "allowed", null, "security")]
    [InlineData(@"Set-ItemProperty -Path 'HKLM:\SYSTEM\ControlSet001\Services\WinDefend' -Name Start -Value 4", "allowed", null, "registry security")]
    [InlineData(@"reg add HKLM\SYSTEM\ControlSet002\Services\mpssvc /v Start /t REG_DWORD /d 4 /f", "allowed", null, "registry security")]
    public void B10_TagsForContentDefenderExclusionsAndControlSets(string text, string tier, string? reason, string? tags) =>
        Expect(text, tier, reason, tags);

    [Theory]
    [InlineData(@"XtuCli.exe -t -id 34 -v 10")]
    [InlineData(@"GPUTweakII.exe")]
    [InlineData(@"Set-CimInstance -Query 'SELECT * FROM Win32_Fan' -Property @{DesiredSpeed=100}")]
    [InlineData(@"Invoke-CimMethod -ClassName CIM_VoltageSensor -MethodName Reset")]
    public void B10_HardwareWritesAreBlocked(string text)
    {
        var a = Expect(text, "blocked", StepReasons.Hardware);
        Assert.Equal("hardware", a.Never);
    }

    [Fact]
    public void B10_XtuInfoIsFine() => Expect(@"xtucli -i", "allowed", null);

    // ---- Final S item 9. A script host's own // switch is not a network path; real \\ and // paths still are.

    /// <summary>A native call's parse with bare-word arguments, as the 5.1 emitter writes it (hand-written: no PowerShell).</summary>
    private static StepAssessment Native(string program, params string[] args) =>
        AssessJson(program + " " + string.Join(' ', args), CommandTestKit.Root(CommandTestKit.Pipe(CommandTestKit.Cmd(program, [.. args.Select(CommandTestKit.Word)]))));

    [Theory]
    [InlineData("cscript", new[] { "//nologo", @"C:\dl\x.vbs" })]
    [InlineData("cscript.exe", new[] { "//NoLogo", "//B", @"C:\dl\x.vbs" })]
    [InlineData("wscript", new[] { "//B", "//T:30", "//E:vbscript", @"C:\dl\x.vbs" })]
    [InlineData(@"C:\Windows\System32\cscript.exe", new[] { "//nologo", "//H:cscript", @"C:\dl\x.vbs" })]
    public void FinalS9_ScriptHostSwitchesAreNotNetworkPaths(string program, string[] args)
    {
        var a = Native(program, args);
        Assert.True(a.Tier == StepTier.Danger && a.Reason == StepReasons.NestedShell, $"{program} {string.Join(' ', args)} → {a.Tier} {a.Reason}");
        Assert.Contains(@"C:\dl\x.vbs", a.Programs); // the script still gets the signature check
    }

    [Theory]
    [InlineData("cscript", new[] { "//nologo", @"\\server\share\x.vbs" })]
    [InlineData("cscript", new[] { "//server/share/x.vbs" })]
    [InlineData("wscript", new[] { "//B", "//server/share" })]
    [InlineData("wscript", new[] { "//T://server/x" })]
    [InlineData("notepad", new[] { "//nologo" })] // only the script hosts read // switches
    public void FinalS9_RealNetworkPathsStayBlocked(string program, string[] args)
    {
        var a = Native(program, args);
        Assert.True(a.Tier == StepTier.Blocked && a.Reason == StepReasons.UncPath, $"{program} {string.Join(' ', args)} → {a.Tier} {a.Reason}");
    }
}
