using OptimizationTool.Engine.Commands;
using static OptimizationTool.Tests.Commands.StepGuardTestKit;

namespace OptimizationTool.Tests.Commands;

/// <summary>The red security tag (sg-3.2): plain forms that switch a protection off are allowed and tagged; the plain
/// service, Defender, firewall and registry changes that do not switch one off are not.</summary>
public class StepGuardSecurityTests
{
    [Fact]
    public void SecurityIsAHostTagInTheRedSet()
    {
        Assert.Equal("security", StepTags.Security);
        Assert.Contains(StepTags.Security, StepTags.All);
        Assert.Contains(StepTags.Security, StepTags.Red);
        Assert.Equal("sg-3.5", StepGuard.CurrentVersion);
    }

    [Theory]
    // Antivirus and firewall services stopped, paused, deleted or disabled.
    [InlineData(@"Stop-Service -Name WinDefend -Force", "service security", "admin")]
    [InlineData(@"Stop-Service WinDefend", "service security", "admin")]
    [InlineData(@"Stop-Service -DisplayName 'Windows Defender Firewall'", "service security", "admin")]
    [InlineData(@"Set-Service -Name mpssvc -StartupType Disabled", "service security", "admin")]
    [InlineData(@"Set-Service -Name BFE -Status Stopped", "service security", "admin")]
    [InlineData(@"Get-Service WinDefend | Stop-Service -Force", "service security", "admin")]
    [InlineData(@"Get-Service -Name Sense | Set-Service -StartupType Disabled", "service security", "admin")]
    [InlineData(@"Suspend-Service -Name WdNisSvc", "service security", "admin")]
    [InlineData(@"Stop-Service $svc", "service security", "admin")]
    [InlineData(@"sc.exe stop WinDefend", "service security", "admin")]
    [InlineData(@"sc.exe config mpssvc start= disabled", "service security", "admin")]
    [InlineData(@"sc.exe config WinDefend start=disabled", "service security", "admin")]
    [InlineData(@"sc.exe delete Sense", "service security", "admin")]
    [InlineData(@"net stop mpssvc", "service security", "admin")]
    [InlineData(@"net stop ""Windows Defender Firewall""", "service security", "admin")]
    [InlineData(@"Set-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Services\WinDefend' -Name Start -Value 4", "registry security", "admin")]
    // Defender real-time protection and its equivalents.
    [InlineData(@"Set-MpPreference -DisableRealtimeMonitoring $true", "security", "admin")]
    [InlineData(@"Set-MpPreference -DisableRealtimeMonitoring:$true", "security", "admin")]
    [InlineData(@"Set-MpPreference -DisableBehaviorMonitoring 1", "security", "admin")]
    [InlineData(@"Set-MpPreference -DisableIOAVProtection $true -DisableScriptScanning $true", "security", "admin")]
    [InlineData(@"Set-MpPreference -drtm $true", "security", "admin")]
    [InlineData(@"reg add ""HKLM\SOFTWARE\Policies\Microsoft\Windows Defender"" /v DisableAntiSpyware /t REG_DWORD /d 1 /f", "registry security", "admin")]
    [InlineData(@"Set-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows Defender\Real-Time Protection' -Name DisableRealtimeMonitoring -Value 1", "registry security", "admin")]
    // A firewall profile off.
    [InlineData(@"Set-NetFirewallProfile -Profile Domain,Public,Private -Enabled False", "network security", "admin")]
    [InlineData(@"Set-NetFirewallProfile -All -Enabled:False", "network security", "admin")]
    [InlineData(@"netsh advfirewall set allprofiles state off", "network security", "admin")]
    [InlineData(@"netsh advfirewall set currentprofile state off", "network security", "admin")]
    [InlineData(@"netsh firewall set opmode disable", "network security", "admin")]
    [InlineData(@"reg add HKLM\SOFTWARE\Policies\Microsoft\WindowsFirewall\DomainProfile /v EnableFirewall /t REG_DWORD /d 0 /f", "registry security", "admin")]
    [InlineData(@"reg add HKLM\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\StandardProfile /v EnableFirewall /t REG_DWORD /d 0 /f", "registry security", "admin")]
    // UAC off.
    [InlineData(@"reg add HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System /v EnableLUA /t REG_DWORD /d 0 /f", "registry security", "admin")]
    [InlineData(@"reg add HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System /v EnableLUA /t REG_DWORD /d 0x0 /f", "registry security", "admin")]
    [InlineData(@"Set-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System' -Name EnableLUA -Value 0", "registry security", "admin")]
    [InlineData(@"New-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System' -Name ConsentPromptBehaviorAdmin -PropertyType DWord -Value 0 -Force", "registry security", "admin")]
    [InlineData(@"$k = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'; Set-ItemProperty $k EnableLUA 0", "registry security", "admin")]
    [InlineData(@"Set-ItemProperty -Path $key -Name EnableLUA -Value 0", "security", "user")]
    // SmartScreen off.
    [InlineData(@"reg add ""HKLM\SOFTWARE\Policies\Microsoft\Windows\System"" /v EnableSmartScreen /t REG_DWORD /d 0 /f", "registry security", "admin")]
    [InlineData(@"Set-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer' -Name SmartScreenEnabled -Value 'Off'", "registry security", "admin")]
    [InlineData(@"reg add HKLM\SOFTWARE\Policies\Microsoft\Edge /v SmartScreenEnabled /t REG_DWORD /d 0 /f", "registry security", "admin")]
    [InlineData(@"Set-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\AppHost' -Name EnableWebContentEvaluation -Value 0", "registry security", "user")]
    public void SwitchingAProtectionOffIsAllowedWithTheRedSecurityTag(string text, string tags, string admin)
    {
        var a = Expect(text, "allowed", null, tags, admin);
        Assert.Contains(StepTags.Security, a.Tags);
    }

    [Theory]
    // Other services, or the security services started, restarted, queried or set to start.
    [InlineData(@"Stop-Service -Name Spooler -Force", "service", "admin")]
    [InlineData(@"Set-Service -Name wuauserv -StartupType Disabled", "service", "admin")]
    [InlineData(@"Set-Service -Name WinDefend -StartupType Automatic", "service", "admin")]
    [InlineData(@"Start-Service WinDefend", "service", "admin")]
    [InlineData(@"Restart-Service mpssvc", "service", "admin")]
    [InlineData(@"Get-Service Spooler | Stop-Service", "service", "admin")]
    [InlineData(@"Get-Service WinDefend", "", "user")]
    [InlineData(@"sc.exe config wuauserv start= disabled", "service", "admin")]
    [InlineData(@"sc.exe config WinDefend start= auto", "service", "admin")]
    [InlineData(@"sc.exe query WinDefend", "", "user")]
    [InlineData(@"sc.exe start mpssvc", "service", "admin")]
    [InlineData(@"net stop wuauserv", "service", "admin")]
    [InlineData(@"net start mpssvc", "service", "admin")]
    [InlineData(@"Set-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Services\wuauserv' -Name Start -Value 4", "registry", "admin")]
    // Defender left on, other preferences.
    [InlineData(@"Set-MpPreference -DisableRealtimeMonitoring $false", "", "admin")]
    [InlineData(@"Set-MpPreference -SignatureUpdateInterval 4", "", "admin")]
    [InlineData(@"Set-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows Defender' -Name DisableAntiSpyware -Value 0", "registry", "admin")]
    // Firewall on, or another firewall setting.
    [InlineData(@"Set-NetFirewallProfile -Profile Public -Enabled True", "network", "admin")]
    [InlineData(@"Set-NetFirewallProfile -Profile Public -DefaultInboundAction Block", "network", "admin")]
    [InlineData(@"netsh advfirewall set allprofiles state on", "network", "admin")]
    [InlineData(@"netsh advfirewall reset export ""$b\firewall.wfw""", "network", "admin")]
    // UAC and SmartScreen on.
    [InlineData(@"reg add HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System /v EnableLUA /t REG_DWORD /d 1 /f", "registry", "admin")]
    [InlineData(@"Set-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer' -Name SmartScreenEnabled -Value 'RequireAdmin'", "registry", "admin")]
    [InlineData(@"Set-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' -Name ProxyEnable -Value 0", "network registry", "user")]
    public void OtherChangesDoNotGetTheSecurityTag(string text, string tags, string admin) => Expect(text, "allowed", null, tags, admin);

    // ---- A relative path with a .. segment in a destructive command: the target is unknown (Danger, unknownTarget).

    [Theory]
    [InlineData(@"Remove-Item ..\x -Recurse")]
    [InlineData(@"Remove-Item .\a\..\..\x -Recurse")]
    [InlineData(@"Remove-Item .\a\..\x -Recurse")]
    [InlineData(@"Remove-Item -LiteralPath ..\..\Windows -Recurse")]
    [InlineData(@"Remove-Item ..\..\* -Recurse")]
    [InlineData(@"del ..\x")]
    [InlineData(@"rd ..\x -Recurse")]
    [InlineData(@"cmd /c rd /s /q ..\x")]
    [InlineData(@"cmd /c del /q .\a\..\..\x")]
    public void DotDotInADestructiveCommandIsAnUnknownTarget(string text) =>
        Expect(text, "danger", StepReasons.TargetUnknown, "deletesForGood unknownTarget");

    [Fact]
    public void ARelativePathWithoutDotDotStaysInThePlanFolder() =>
        Expect(@"Remove-Item .\a\x -Recurse", "allowed", null, "deletesForGood");
}
