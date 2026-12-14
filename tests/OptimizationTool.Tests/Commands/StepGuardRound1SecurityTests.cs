using OptimizationTool.Engine.Commands;
using static OptimizationTool.Tests.Commands.StepGuardTestKit;

namespace OptimizationTool.Tests.Commands;

/// <summary>
/// The round-1 security review's guard items (artifacts/readiness/security.md), sg-3.6. Every text is a parse fixture
/// (Fixtures/stepguard-texts.txt): parse only, nothing runs.
/// </summary>
public class StepGuardRound1SecurityTests
{
    // ---- S-1: remote programs and install cmdlets.

    [Theory]
    [InlineData(@"msiexec /i https://x.example/a.msi /qn", "user")]
    [InlineData(@"msiexec.exe /package http://x.example/a.msi", "user")]

    [InlineData(@"Start-Process msiexec -ArgumentList '/i https://x.example/a.msi /qn'", "user")]
    [InlineData(@"Start-Process https://x.example/setup.exe", "user")]
    [InlineData(@"Install-Module X -Scope CurrentUser -Force; Import-Module X", "user")]
    [InlineData(@"Install-Module PcHealthTools", "admin")]
    [InlineData(@"PowerShellGet\Install-Module PcHealthTools -Scope CurrentUser", "user")]
    [InlineData(@"Install-Script Fixer -Scope CurrentUser", "user")]
    [InlineData(@"Install-Package Fixer -Source PSGallery", "admin")]
    [InlineData(@"Install-PackageProvider NuGet -Force", "admin")]
    [InlineData(@"Register-PSRepository -Name Extra -SourceLocation https://x.example/api", "user")]
    [InlineData(@"Save-Module X -Path .\mods", "user")]
    [InlineData(@"Add-AppxPackage -Path https://x.example/a.msix", "user")]
    [InlineData(@"Add-AppxPackage .\a.msix", "user")]
    public void RemoteCodeIsADownloadAndDanger(string text, string admin)
    {
        var a = Expect(text, "danger", StepReasons.RemoteProgram, null, admin);
        Assert.Contains(StepTags.Download, a.Tags);
        Assert.Contains(StepTags.Program, a.Tags);
        Assert.Contains(StepTags.Danger, a.Tags);
    }

    [Fact]
    public void TheTwoReviewCasesComeOutExactly()
    {
        Expect(@"msiexec /i https://x.example/a.msi /qn", "danger", StepReasons.RemoteProgram, "download program unknownTarget", "user");
        Expect(@"Install-Module X -Scope CurrentUser -Force; Import-Module X", "danger", StepReasons.RemoteProgram, "download program unknownTarget", "user");
        // The address is never listed as a file to check: no such file exists here.
        Assert.Empty(Assess(@"msiexec /i https://x.example/a.msi /qn").Programs);
    }

    [Fact]
    public void AnAddressOtherThanHttpIsStillANetworkPath()
    {
        // Only http and https are exempt from the \\ rule; ftp:// stays blocked, and the download is listed too.
        var a = Expect(@"msiexec /i ftp://x.example/a.msi /quiet", "blocked", StepReasons.UncPath);
        Assert.Contains(StepTags.Download, a.Tags);
    }

    [Theory]
    [InlineData(@"Set-ExecutionPolicy Unrestricted", "security", "admin")]
    [InlineData(@"Set-ExecutionPolicy RemoteSigned -Scope CurrentUser -Force", "security", "user")]
    [InlineData(@"Set-ExecutionPolicy Bypass -Scope Process -Force", "", "user")]
    public void ExecutionPolicyIsSecurityOutsideTheStepsOwnProcess(string text, string tags, string admin) =>
        Expect(text, "allowed", null, tags, admin);

    [Theory]
    [InlineData(@"Enable-PSRemoting -Force")]
    [InlineData(@"New-SmbShare -Name x -Path C:\temp")]
    [InlineData(@"Set-WinUserLanguageList en-US -Force")]
    [InlineData(@"Uninstall-Module X")]
    [InlineData(@"Register-ObjectEvent -InputObject $t -EventName Elapsed")]
    public void AnUnknownChangingCmdletIsDanger(string text) =>
        Expect(text, "danger", StepReasons.UnknownChange, "unknownTarget");

    [Theory]
    [InlineData(@"Get-WinUserLanguageList", "")]
    [InlineData(@"Test-NetConnection x.example -Port 443", "")]
    [InlineData(@"Write-Output 'done'; Start-Sleep -Seconds 2", "")]
    [InlineData(@"$o = New-Object System.Collections.ArrayList; Write-Host 'ok'", "")]
    [InlineData(@".\update-tool.exe /quiet", "program")] // a program file whose name has a dash is not a cmdlet
    public void ReadingAndSessionOnlyCmdletsStayAllowed(string text, string tags) =>
        Expect(text, "allowed", null, tags, "user");

    // ---- S-2: Run keys and Startup folders are launched commands.

    [Theory]
    [InlineData(@"Set-ItemProperty HKCU:\Software\Microsoft\Windows\CurrentVersion\Run -Name Tool -Value '""C:\Program Files\Tool\tool.exe"" /min'", "program registry unknownTarget", "user")]
    [InlineData(@"New-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce' -Name X -Value 'C:\tools\x.exe' -PropertyType String", "program registry unknownTarget", "admin")]
    [InlineData(@"reg add HKCU\Software\Microsoft\Windows\CurrentVersion\Run /v Tool /d ""C:\tools\x.exe"" /f", "program registry unknownTarget", "user")]
    [InlineData(@"reg add HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run /v Tool /t REG_SZ /d ""C:\tools\x.exe"" /f", "program registry unknownTarget", "admin")]
    [InlineData(@"reg add ""HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\sethc.exe"" /v Debugger /d cmd.exe /f", "program registry unknownTarget", "admin")]
    [InlineData(@"Set-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon' -Name Shell -Value 'explorer.exe, C:\x\y.exe'", "program registry unknownTarget", "admin")]
    public void AValueWindowsStartsLaterIsDanger(string text, string tags, string admin)
    {
        var a = Expect(text, "danger", StepReasons.Autostart, tags, admin);
        Assert.True(a.OutsideJob);
    }

    [Fact]
    public void TheRunValuesCommandIsReadAndListed()
    {
        // The launched program is listed for the signature check, as a scheduled task's is.
        Assert.Contains(@"C:\tools\x.exe", Assess(@"reg add HKCU\Software\Microsoft\Windows\CurrentVersion\Run /v Tool /d ""C:\tools\x.exe"" /f").Programs);
        // A value that is not a constant can't be read: still danger.
        Expect(@"Set-ItemProperty -Path HKCU:\Software\Microsoft\Windows\CurrentVersion\Run -Name Tool -Value $cmd", "danger", StepReasons.Autostart);
        // An encoded PowerShell command is refused inside a Run value too, not only as the step's own command.
        Expect(@"Set-ItemProperty HKCU:\Software\Microsoft\Windows\CurrentVersion\Run -Name Updater -Value 'powershell -w hidden -enc AAAA'", "blocked", StepReasons.RuntimeCode);
    }

    [Theory]
    [InlineData(@"Set-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon' -Name AutoRestartShell -Value 1", "registry", "admin")]
    [InlineData(@"Set-ItemProperty HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced -Name HideFileExt -Value 0", "registry", "user")]
    [InlineData(@"reg add HKCU\Software\Microsoft\Windows\CurrentVersion\Run /f", "registry", "user")]
    [InlineData(@"Remove-ItemProperty -Path HKCU:\Software\Microsoft\Windows\CurrentVersion\Run -Name Updater", "registry", "user")]
    public void OtherRegistryWritesAndRemovingARunValueAreUnchanged(string text, string tags, string admin) =>
        Expect(text, "allowed", null, tags, admin);

    [Theory]
    [InlineData(@"Set-Content ""$env:APPDATA\Microsoft\Windows\Start Menu\Programs\Startup\u.cmd"" 'echo hi'")]
    [InlineData(@"Copy-Item .\tool.lnk ""$env:APPDATA\Microsoft\Windows\Start Menu\Programs\Startup""")]
    [InlineData(@"'start x.exe' > ""C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Startup\a.bat""")]
    [InlineData(@"New-Item -Path ""$env:APPDATA\Microsoft\Windows\Start Menu\Programs\Startup"" -Name a.vbs -Value 'x'")]
    [InlineData(@"Move-Item .\a.exe ""$env:APPDATA\Microsoft\Windows\Start Menu\Programs\Startup\a.exe""")]
    public void AFileWrittenIntoAStartupFolderIsDanger(string text)
    {
        var a = Expect(text, "danger", StepReasons.Autostart);
        Assert.Contains(StepTags.Program, a.Tags);
        Assert.Contains(StepTags.Danger, a.Tags);
    }

    [Theory]
    [InlineData(@"Remove-Item ""$env:APPDATA\Microsoft\Windows\Start Menu\Programs\Startup\old.lnk""", "deletesForGood")]
    [InlineData(@"Set-Content ""$env:APPDATA\Microsoft\Windows\Start Menu\Programs\notes.txt"" 'x'", "deletes")] // S-6
    [InlineData(@"Get-Process > .\procs.txt", "")]
    public void OtherFilesAndRemovingAStartupFileAreNotAutostart(string text, string tags) =>
        Expect(text, "allowed", null, tags, "user");

    // ---- S-6: replacing a file's content is tagged like deleting it.

    [Theory]
    [InlineData(@"Set-Content ""$env:USERPROFILE\Documents\thesis.docx"" ''")]
    [InlineData(@"'x' | Out-File C:\tools\a.txt")]
    [InlineData(@"Get-Process > ""$env:USERPROFILE\Documents\procs.txt""")]
    [InlineData(@"Copy-Item .\new.cfg C:\tools\app.cfg")]
    [InlineData(@"Move-Item .\new.cfg C:\tools\app.cfg -Force")]
    [InlineData(@"[IO.File]::WriteAllText('C:\tools\app.cfg', 'x')")]
    [InlineData(@"[IO.File]::Copy('.\a.cfg', 'C:\tools\app.cfg', $true)")]
    public void ReplacingAFileGetsTheDeletesTag(string text) => Expect(text, "allowed", null, "deletes", "user");

    [Theory]
    [InlineData(@"'x' | Out-File C:\tools\a.txt -Append")]
    [InlineData(@"Get-Process >> ""$env:USERPROFILE\Documents\procs.txt""")]
    [InlineData(@"Move-Item .\new.cfg C:\tools\app.cfg")]
    [InlineData(@"[IO.File]::Copy('.\a.cfg', 'C:\tools\app.cfg')")]
    [InlineData(@"Set-Content .\notes.txt 'x'")]
    [InlineData(@"Add-Content C:\tools\log.txt 'x'")]
    public void AddingToAFileOrWritingInTheStepsFolderIsNotTagged(string text) => Expect(text, "allowed", null, "", "user");
}
