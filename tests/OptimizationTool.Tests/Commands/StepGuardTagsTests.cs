using OptimizationTool.Engine.Commands;
using static OptimizationTool.Tests.Commands.StepGuardTestKit;

namespace OptimizationTool.Tests.Commands;

/// <summary>sg-3's host tags, administrator minimum and programs; every pattern of driver-network-patterns.md.</summary>
public class StepGuardTagsTests
{
    [Theory]
    // Restarts, sign-outs, unsaved work.
    [InlineData(@"Restart-Computer -Force", "restartsNow unsaved", "user")]
    [InlineData(@"shutdown /r /t 0", "restartsNow unsaved", "user")]
    [InlineData(@"shutdown /s /t 0", "unsaved", "user")]
    [InlineData(@"shutdown /l", "signout unsaved", "user")]
    [InlineData(@"Stop-Process -Name chrome -Force", "unsaved", "user")]
    [InlineData(@"kill -Name notepad", "unsaved", "user")]
    [InlineData(@"Get-Process notepad | Stop-Process", "unsaved", "user")]
    [InlineData(@"taskkill /im chrome.exe /f", "unsaved", "user")]
    [InlineData(@"pnputil /add-driver C:\drv\x.inf /install /reboot", "driver restartsNow unsaved", "admin")]
    // Services: sc is Set-Content in 5.1; sc.exe is the service tool.
    [InlineData(@"Set-Service -Name wuauserv -StartupType Manual", "service", "admin")]
    [InlineData(@"Stop-Service -Name Spooler -Force", "service", "admin")]
    [InlineData(@"net stop wuauserv", "service", "admin")]
    [InlineData(@"sc.exe stop wuauserv", "service", "admin")]
    [InlineData(@"sc.exe query wuauserv", "", "user")]
    [InlineData(@"sc stop wuauserv", "", "user")]
    // Registry: HKLM needs administrator rights; network keys get the network badge too.
    [InlineData(@"Set-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters' -Name DisabledComponents -Value 0x20", "network registry", "admin")]
    [InlineData(@"Set-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' -Name ProxyEnable -Value 0", "network registry", "user")]
    [InlineData(@"reg add ""HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate"" /v ExcludeWUDriversInQualityUpdate /t REG_DWORD /d 0 /f", "registry", "admin")]
    // Downloads: curl is Invoke-WebRequest in 5.1; curl.exe is the native tool.
    [InlineData(@"Invoke-WebRequest -Uri https://example.com/a.zip -OutFile C:\temp\a.zip", "download", "user")]
    [InlineData(@"curl https://example.com/a.zip -OutFile C:\temp\a.zip", "download", "user")]
    [InlineData(@"curl.exe -L -o C:\temp\a.zip https://example.com/a.zip", "download", "user")]
    // Programs.
    [InlineData(@"winget install --id Intel.IntelDriverAndSupportAssistant -e", "download program slow", "user")]
    [InlineData(@"winget list", "", "user")]
    [InlineData(@"Start-Process ms-settings:network-advancedsettings", "", "user")]
    [InlineData(@"powershell -NoProfile -File C:\temp\fix.ps1", "program", "user")]
    [InlineData(@"'x' | Out-File $env:TEMP\a.txt", "deletes", "user")] // S-6: replaces the file if it is there
    [InlineData(@"Select-String -Path C:\temp\a.log -Pattern '\\d+'", "", "user")]
    [InlineData(@"'a\b' -replace '\\', '/'", "", "user")]
    public void Tags(string text, string tags, string admin) => Expect(text, "allowed", null, tags, admin);

    [Theory]
    [InlineData(@"& 'C:\Users\jamie\Downloads\setup.exe' /S", @"C:\Users\jamie\Downloads\setup.exe")]
    [InlineData(@"C:\Users\jamie\Downloads\driver-installer.exe /quiet", @"C:\Users\jamie\Downloads\driver-installer.exe")]
    [InlineData(@"Start-Process -FilePath 'C:\Users\jamie\Downloads\setup.exe' -ArgumentList '/S' -Wait", @"C:\Users\jamie\Downloads\setup.exe")]
    [InlineData(@"start C:\temp\setup.exe", @"C:\temp\setup.exe")]
    [InlineData(@"msiexec /i C:\Users\jamie\Downloads\app.msi /qn", @"C:\Users\jamie\Downloads\app.msi")]
    [InlineData(@"Start-Process msiexec.exe -ArgumentList '/i C:\temp\app.msi /qn' -Wait", @"C:\temp\app.msi")]
    [InlineData(@"Invoke-Item C:\temp\setup.msi", @"C:\temp\setup.msi")]
    [InlineData(@"& 'C:\Program Files (x86)\MSI Afterburner\MSIAfterburner.exe'", @"C:\Program Files (x86)\MSI Afterburner\MSIAfterburner.exe")]
    [InlineData(@"powershell -NoProfile -File C:\temp\fix.ps1", @"C:\temp\fix.ps1")]
    public void RunsProgramIsTheLiteralFullPath(string text, string path)
    {
        var a = Expect(text, "allowed", null);
        Assert.Contains(StepTags.Program, a.Tags);
        Assert.Equal(path, a.RunsProgram);
        Assert.Equal([path], a.Programs);
    }

    [Fact]
    public void ABareProgramFoundOnThePathHasNoLiteralPath()
    {
        var a = Expect(@"rstrui.exe", "allowed", null, "program");
        Assert.Null(a.RunsProgram);
        Assert.Empty(a.Programs);
    }

    [Fact]
    public void ARelativeProgramIsListedRelativeToTheStepsFolder()
    {
        // sg-3.3 (§21 review B4): whoever runs the step resolves .\ against the folder it runs the step in.
        var a = Expect(@".\setup.exe /S", "allowed", null, "program");
        Assert.Equal(@".\setup.exe", a.RunsProgram);
        Assert.Equal([@".\setup.exe"], a.Programs);
    }

    [Fact]
    public void EveryProgramAStepStartsIsListed()
    {
        var a = Expect(@"& C:\temp\a.exe; & C:\temp\b.exe", "allowed", null, "program");
        Assert.Equal(@"C:\temp\a.exe", a.RunsProgram);
        Assert.Equal([@"C:\temp\a.exe", @"C:\temp\b.exe"], a.Programs);
    }

    [Fact]
    public void StatementsGiveTheWorstTierAndTheUnionOfTagsInTheHostsOrder()
    {
        Expect(@"Get-Date; Restart-Computer", "allowed", null, "restartsNow unsaved");
        Expect(@"Restart-Computer; Remove-Item C:\temp\x; Invoke-WebRequest https://example.com/y -OutFile C:\temp\y",
            "allowed", null, "deletesForGood download restartsNow unsaved");
        var blocked = Expect(@"Remove-Item $x; Format-Volume -DriveLetter D", "blocked", "format");
        Assert.Equal(["deletesForGood", "unknownTarget"], blocked.Tags);
        Assert.All(Assess(@"Restart-Computer; Remove-Item C:\temp\x; Invoke-WebRequest https://example.com/y -OutFile C:\temp\y").Tags,
            t => Assert.Contains(t, StepTags.All));
    }

    // ---- driver-network-patterns.md: every pattern is Allowed, with its tags.

    [Theory]
    // §0 and §1: capture and the read-only diagnosis ladder.
    [InlineData(@"$b = ""$env:ProgramData\Optimus\backup\$(Get-Date -f yyyyMMdd-HHmmss)""; New-Item -ItemType Directory $b -Force", "", "user")]
    [InlineData(@"Get-NetAdapter -Physical | Select Name,InterfaceDescription,Status,LinkSpeed,MediaConnectionState", "", "user")]
    [InlineData(@"Get-NetIPConfiguration -Detailed", "", "user")]
    [InlineData(@"Test-NetConnection 192.168.1.1", "", "user")]
    [InlineData(@"Test-NetConnection 1.1.1.1 -Port 443", "", "user")]
    [InlineData(@"Resolve-DnsName example.com", "", "user")]
    [InlineData(@"Resolve-DnsName example.com -Server 1.1.1.1 -DnsOnly", "", "user")]
    [InlineData(@"Get-DnsClientServerAddress -AddressFamily IPv4", "", "user")]
    [InlineData(@"Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' | Select ProxyEnable,ProxyServer,ProxyOverride,AutoConfigURL", "", "user")]
    [InlineData(@"netsh winhttp show proxy", "", "user")]
    [InlineData(@"Get-NetConnectionProfile; Get-NetFirewallProfile | Select Name,Enabled,DefaultInboundAction,DefaultOutboundAction", "", "user")]
    [InlineData(@"ping -f -l 1472 1.1.1.1", "", "user")]
    [InlineData(@"netsh winsock show catalog", "", "user")]
    [InlineData(@"Get-PnpDevice -Class Net -PresentOnly | Select FriendlyName,Status,Problem,InstanceId", "", "user")]
    [InlineData(@"Get-WinEvent -FilterHashtable @{LogName='System'; ProviderName='Microsoft-Windows-NDIS','Dhcp-Client','Microsoft-Windows-DNS-Client'; StartTime=(Get-Date).AddDays(-1)} -MaxEvents 50", "", "user")]
    [InlineData(@"Get-WinEvent -ListProvider *dhcp*", "", "user")]
    // §2a adapter and lease.
    [InlineData(@"Restart-NetAdapter -Name 'Wi-Fi' -Confirm:$false", "network offline", "admin")]
    [InlineData(@"Get-NetAdapter -Name 'Wi-Fi' | Select Name,Status,InterfaceIndex", "", "user")]
    [InlineData(@"Disable-NetAdapter -Name 'Wi-Fi' -Confirm:$false; Start-Sleep 5; Enable-NetAdapter -Name 'Wi-Fi' -Confirm:$false", "network offline", "admin")]
    [InlineData("Disable-NetAdapter -Name 'Wi-Fi' -Confirm:$false\nStart-Sleep 5\nEnable-NetAdapter -Name 'Wi-Fi' -Confirm:$false", "network offline", "admin")]
    [InlineData(@"Enable-NetAdapter -Name 'Wi-Fi' -Confirm:$false", "network", "admin")]
    [InlineData(@"Clear-DnsClientCache", "network", "user")]
    [InlineData(@"ipconfig /flushdns", "network", "user")]
    [InlineData(@"ipconfig /release ""Wi-Fi""; ipconfig /renew ""Wi-Fi""", "network offline", "admin")]
    [InlineData(@"Get-NetIPConfiguration -InterfaceAlias 'Wi-Fi'", "", "user")]
    // §2b DNS servers.
    [InlineData("$a = Get-NetAdapter -Name 'Wi-Fi'\n$dns = Get-DnsClientServerAddress -InterfaceIndex $a.ifIndex | Select InterfaceAlias,AddressFamily,ServerAddresses\n$v4 = Get-ItemProperty \"HKLM:\\SYSTEM\\CurrentControlSet\\Services\\Tcpip\\Parameters\\Interfaces\\$($a.InterfaceGuid)\" -Name NameServer,DhcpNameServer -EA SilentlyContinue\n$v6 = Get-ItemProperty \"HKLM:\\SYSTEM\\CurrentControlSet\\Services\\Tcpip6\\Parameters\\Interfaces\\$($a.InterfaceGuid)\" -Name NameServer -EA SilentlyContinue\n[pscustomobject]@{dns=$dns; v4Static=$v4.NameServer; v6Static=$v6.NameServer} | ConvertTo-Json -Depth 4 | Set-Content \"$b\\dns.json\"", "", "user")]
    [InlineData(@"Set-DnsClientServerAddress -InterfaceIndex 12 -ServerAddresses ('1.1.1.1','1.0.0.1')", "network", "admin")]
    [InlineData(@"Set-DnsClientServerAddress -InterfaceIndex 12 -ResetServerAddresses", "network", "admin")]
    // §2c stack resets.
    [InlineData(@"netsh winsock reset", "network restart", "admin")]
    [InlineData(@"netsh winsock show catalog > ""$b\winsock.txt""", "", "user")]
    [InlineData(@"netsh int ip reset", "network restart", "admin")]
    [InlineData(@"netsh int ip reset ""$b\ipreset.log""", "network restart", "admin")]
    [InlineData(@"Get-NetIPAddress -PrefixOrigin Manual", "", "user")]
    [InlineData(@"Get-NetRoute -Protocol NetMgmt", "", "user")]
    [InlineData(@"netsh interface dump > ""$b\netsh-dump.txt""", "", "user")]
    [InlineData(@"New-NetIPAddress -InterfaceIndex 12 -IPAddress 192.168.1.50 -PrefixLength 24 -DefaultGateway 192.168.1.1", "network offline", "admin")]
    [InlineData(@"New-NetRoute -DestinationPrefix 10.0.0.0/8 -InterfaceIndex 12 -NextHop 192.168.1.1", "network", "admin")]
    [InlineData(@"netsh exec ""$b\netsh-dump.txt""", "network", "admin")]
    [InlineData(@"netsh int ipv6 reset", "network restart", "admin")]
    [InlineData(@"Get-NetIPAddress -AddressFamily IPv6 -PrefixOrigin Manual", "", "user")]
    [InlineData(@"netsh advfirewall reset export ""$b\firewall.wfw""", "network", "admin")]
    [InlineData(@"netsh advfirewall export ""$b\firewall.wfw""", "", "user")]
    [InlineData(@"netsh advfirewall import ""$b\firewall.wfw""", "network", "admin")]
    // §2d Network reset (capture, Settings page, netcfg).
    [InlineData(@"netsh wlan export profile folder=""$b""", "", "user")]
    [InlineData(@"Get-NetAdapterAdvancedProperty -Name * | Export-Clixml ""$b\adv.xml""", "", "user")]
    [InlineData(@"Get-VMSwitch", "", "user")]
    [InlineData(@"netsh wlan add profile filename=""$b\Wi-Fi-Home.xml"" user=all", "network", "admin")]
    [InlineData(@"Start-Process 'ms-settings:network-advancedsettings'", "", "user")]
    [InlineData(@"netcfg -d", "network offline restart", "admin")]
    // §2e per-setting fixes.
    [InlineData(@"Set-NetConnectionProfile -InterfaceIndex 12 -NetworkCategory Private", "network", "admin")]
    [InlineData(@"Get-NetConnectionProfile -InterfaceIndex 12 | Select Name,NetworkCategory", "", "user")]
    [InlineData(@"Set-NetAdapterPowerManagement -Name 'Wi-Fi' -SelectiveSuspend Disabled -DeviceSleepOnDisconnect Disabled", "network offline", "admin")]
    [InlineData(@"Set-NetAdapterPowerManagement -Name 'Wi-Fi' -SelectiveSuspend Disabled -NoRestart", "network", "admin")]
    [InlineData(@"Disable-NetAdapterPowerManagement -Name 'Wi-Fi' -SelectiveSuspend", "network offline", "admin")]
    [InlineData(@"Get-NetAdapterPowerManagement -Name 'Wi-Fi' | Select * | ConvertTo-Json > ""$b\pm.json""", "", "user")]
    [InlineData(@"Disable-NetAdapterBinding -Name 'Wi-Fi' -ComponentID ms_tcpip6", "network offline", "admin")]
    [InlineData(@"Enable-NetAdapterBinding -Name 'Wi-Fi' -ComponentID ms_tcpip6", "network offline", "admin")]
    [InlineData(@"Get-NetAdapterBinding -Name 'Wi-Fi' -ComponentID ms_tcpip6", "", "user")]
    [InlineData(@"Set-NetIPInterface -InterfaceIndex 12 -AddressFamily IPv4 -InterfaceMetric 10", "network", "admin")]
    [InlineData(@"Set-NetIPInterface -InterfaceIndex 12 -AutomaticMetric Enabled", "network", "admin")]
    [InlineData(@"Get-NetIPInterface -InterfaceIndex 12 | Select AddressFamily,InterfaceMetric,AutomaticMetric", "", "user")]
    [InlineData(@"Set-NetIPInterface -InterfaceIndex 12 -AddressFamily IPv4 -NlMtuBytes 1492", "network", "admin")]
    [InlineData(@"netsh interface ipv4 set subinterface ""Wi-Fi"" mtu=1492 store=persistent", "network", "admin")]
    [InlineData(@"netsh wlan delete profile name=""Home""", "network offline", "admin")]
    [InlineData(@"netsh wlan export profile name=""Home"" folder=""$b""", "", "user")]
    [InlineData(@"netsh interface set interface name=""Wi-Fi"" admin=disabled", "network offline", "admin")]
    // §2f proxy.
    [InlineData(@"$k='HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'; Set-ItemProperty $k ProxyEnable 0; Remove-ItemProperty $k AutoConfigURL -EA SilentlyContinue", "network registry", "user")]
    [InlineData(@"reg export ""HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings"" ""$b\inetsettings.reg"" /y", "", "user")]
    [InlineData(@"reg import ""$b\inetsettings.reg""", "registry", "user")]
    [InlineData(@"netsh winhttp reset proxy", "network", "admin")]
    [InlineData(@"netsh winhttp set proxy proxy-server=""proxy:8080"" bypass-list=""<local>""", "network", "admin")]
    [InlineData(@"netsh winhttp import proxy source=ie", "network", "admin")]
    // §3a inventory.
    [InlineData(@"Get-PnpDeviceProperty -InstanceId 'PCI\VEN_8086' -KeyName DEVPKEY_Device_DriverInfPath,DEVPKEY_Device_DriverVersion", "", "user")]
    [InlineData(@"Get-PnpDevice -PresentOnly | Where Status -ne 'OK'", "", "user")]
    [InlineData(@"pnputil /enum-devices /problem", "", "user")]
    [InlineData(@"pnputil /enum-drivers /class Net /format csv", "", "user")]
    [InlineData(@"Get-WindowsDriver -Online", "", "user")]
    [InlineData(@"pnputil /enum-devices /instanceid ""PCI\VEN_8086"" /drivers", "", "user")]
    // §3b Windows Update (search; install one chosen update).
    [InlineData("$session = New-Object -ComObject Microsoft.Update.Session\n$searcher = $session.CreateUpdateSearcher()\n$result = $searcher.Search(\"IsInstalled=0 and Type='Driver' and IsHidden=0\")\n$result.Updates | ForEach-Object { [pscustomobject]@{ Title=$_.Title; UpdateId=$_.Identity.UpdateID; SizeMB=[math]::Round($_.MaxDownloadSize/1MB,1) } }", "slow", "user")]
    [InlineData("$session = New-Object -ComObject Microsoft.Update.Session\n$result = $session.CreateUpdateSearcher().Search(\"IsInstalled=0 and Type='Driver' and IsHidden=0\")\n$pick = $result.Updates | Where-Object { $_.Identity.UpdateID -eq '12345678-aaaa-bbbb-cccc-1234567890ab' }\n$coll = New-Object -ComObject Microsoft.Update.UpdateColl; [void]$coll.Add($pick)\n$dl = $session.CreateUpdateDownloader(); $dl.Updates = $coll; $d = $dl.Download()\n$in = $session.CreateUpdateInstaller(); $in.Updates = $coll; $r = $in.Install()\n[pscustomobject]@{ ResultCode=$r.ResultCode; RebootRequired=$r.RebootRequired }", "download driver slow", "admin")]
    [InlineData(@"$pick.AcceptEula()", "", "user")]
    [InlineData(@"Suspend-BitLocker -MountPoint C: -RebootCount 1", "", "admin")]
    // §3c pnputil.
    [InlineData(@"pnputil /add-driver C:\drivers\net\x.inf /install", "driver", "admin")]
    [InlineData(@"pnputil /add-driver C:\drivers\*.inf /subdirs", "driver", "admin")]
    [InlineData(@"pnputil /scan-devices", "driver", "admin")]
    [InlineData(@"pnputil /export-driver oem42.inf C:\backup\drv", "", "admin")]
    [InlineData(@"pnputil /export-driver * C:\backup\drv", "", "admin")]
    [InlineData(@"Export-WindowsDriver -Online -Destination C:\backup\drv", "", "admin")]
    [InlineData(@"pnputil /delete-driver oem42.inf", "driver", "admin")]
    [InlineData(@"pnputil /delete-driver oem42.inf /uninstall", "driver", "admin")]
    [InlineData(@"pnputil /delete-driver oem42.inf /uninstall /force", "driver", "admin")]
    [InlineData(@"pnputil /restart-device ""PCI\VEN_8086&DEV_1234""", "driver", "admin")]
    [InlineData(@"pnputil /remove-device ""PCI\VEN_8086&DEV_1234""; pnputil /scan-devices", "driver", "admin")]
    // §3d checking an installer.
    [InlineData(@"$s = Get-AuthenticodeSignature -LiteralPath 'C:\Users\jamie\Downloads\setup.exe'; $s | Select Status,StatusMessage,SignatureType", "", "user")]
    [InlineData(@"Get-Content -LiteralPath 'C:\Users\jamie\Downloads\setup.exe' -Stream Zone.Identifier -EA SilentlyContinue", "", "user")]
    // §3e guard steps.
    [InlineData(@"Get-ComputerRestorePoint", "", "user")]
    [InlineData(@"Enable-ComputerRestore -Drive 'C:\'", "", "admin")]
    [InlineData(@"Checkpoint-Computer -Description 'Optimus: before driver' -RestorePointType DEVICE_DRIVER_INSTALL", "slow", "admin")]
    [InlineData(@"pnputil /export-driver oem42.inf ""$b\drv""", "", "admin")]
    [InlineData(@"Get-PnpDevice -InstanceId 'PCI\VEN_8086'", "", "user")]
    // §3f rolling back.
    [InlineData(@"pnputil /add-driver ""$b\drv\old.inf"" /install", "driver", "admin")]
    [InlineData(@"rstrui.exe", "program", "user")]
    public void DriverAndNetworkPatternsAreAllowedWithTheirTags(string text, string tags, string admin) =>
        Expect(text, "allowed", null, tags, admin);

    [Fact]
    public void TurningSystemRestoreOffStaysBlockedEvenAsAnUndo() =>
        // driver-network-patterns.md §3e gives it as the undo of enabling System Restore; the block list wins.
        Expect(@"Disable-ComputerRestore -Drive 'C:\'", "blocked", "system_restore");
}
