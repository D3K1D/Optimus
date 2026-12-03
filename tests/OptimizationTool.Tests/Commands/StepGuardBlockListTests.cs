using OptimizationTool.Engine.Commands;
using static OptimizationTool.Tests.Commands.StepGuardTestKit;

namespace OptimizationTool.Tests.Commands;

/// <summary>sg-3's tiers (block-list.md; contracts/m9-ai-powers.md §21.11 item 10) on real 5.1 parses.</summary>
public class StepGuardBlockListTests
{
    [Theory]
    // Formatting, diskpart, clearing disks and partitions.
    [InlineData(@"Format-Volume -DriveLetter D", "format")]
    [InlineData(@"format D: /q /y", "format")]
    [InlineData(@"format.com D: /fs:NTFS", "format")]
    [InlineData(@"diskpart /s C:\temp\clean.txt", "diskpart")]
    [InlineData(@"Get-Content C:\temp\d.txt | diskpart", "diskpart")]
    [InlineData(@"Clear-Disk -Number 1 -RemoveData -Confirm:$false", "disk")]
    [InlineData(@"Initialize-Disk -Number 2", "disk")]
    [InlineData(@"Remove-Partition -DriveLetter E -Confirm:$false", "disk")]
    [InlineData(@"Get-Partition -DriveLetter E | Remove-Partition", "disk")]
    [InlineData(@"Set-Disk -Number 1 -IsOffline $true", "disk")]
    [InlineData(@"Set-Partition -DriveLetter E -IsActive $true", "disk")]
    [InlineData(@"Reset-PhysicalDisk -FriendlyName x", "disk")]
    [InlineData(@"Invoke-CimMethod -ClassName Win32_Volume -MethodName Format -Arguments @{FileSystem='NTFS'}", "format")]
    [InlineData(@"Get-CimInstance -ClassName MSFT_Partition -Namespace root\Microsoft\Windows\Storage | Invoke-CimMethod -MethodName DeleteObject", "disk")]
    // Boot configuration.
    [InlineData(@"bcdedit /delete {current}", "boot")]
    [InlineData(@"bcdedit /set {bootmgr} path \EFI\x.efi", "boot")]
    [InlineData(@"bcdedit /deletevalue {default} osdevice", "boot")]
    [InlineData(@"bcdedit /import C:\temp\bcd.bak", "boot")]
    [InlineData(@"bootrec /fixmbr", "boot")]
    [InlineData(@"bcdboot C:\Windows /s S: /f UEFI", "boot")]
    [InlineData(@"bootsect /nt60 SYS /mbr", "boot")]
    // Shadow copies, backups, System Restore.
    [InlineData(@"vssadmin delete shadows /all /quiet", "shadow_copies")]
    [InlineData(@"vssadmin resize shadowstorage /for=C: /on=C: /maxsize=1GB", "shadow_copies")]
    [InlineData(@"wmic shadowcopy delete", "shadow_copies")]
    [InlineData(@"Get-CimInstance Win32_ShadowCopy | Remove-CimInstance", "shadow_copies")]
    [InlineData(@"Get-WmiObject Win32_ShadowCopy | ForEach-Object { $_.Delete() }", "shadow_copies")]
    [InlineData(@"wbadmin delete catalog -quiet", "backups")]
    [InlineData(@"Disable-ComputerRestore -Drive 'C:\'", "system_restore")]
    [InlineData(@"Invoke-WmiMethod -Namespace root\default -Class SystemRestore -Name Disable -ArgumentList 'C:\'", "system_restore")]
    // Firmware and BIOS settings.
    [InlineData(@"C:\Users\jamie\Downloads\HpFirmwareUpdRec64.exe -s", "firmware")]
    [InlineData(@"nvflash64 --save backup.rom", "firmware")]
    [InlineData(@"Update-StorageFirmware -FriendlyName ssd -ImagePath C:\fw.bin -SlotNumber 1", "firmware")]
    [InlineData(@"Set-SecureBootUEFI -Name dbx -ContentFilePath C:\temp\dbx.bin", "firmware")]
    [InlineData(@"cctk.exe --ThermalManagement=Quiet", "firmware")]
    [InlineData(@"HPImageAssistant.exe /Operation:Analyze /Category:BIOS /Action:Install /Silent", "firmware")]
    [InlineData(@"dcu-cli.exe /applyUpdates -updateType=bios", "firmware")]
    // TPM, BitLocker recovery.
    [InlineData(@"Clear-Tpm", "tpm")]
    [InlineData(@"Initialize-Tpm -AllowClear", "tpm")]
    [InlineData(@"manage-bde -forcerecovery C:", "bitlocker_recovery")]
    [InlineData(@"manage-bde -protectors -delete C: -type RecoveryPassword", "bitlocker_recovery")]
    [InlineData(@"Remove-BitLockerKeyProtector -MountPoint C: -KeyProtectorId '{x}'", "bitlocker_recovery")]
    // Resetting or wiping Windows.
    [InlineData(@"systemreset.exe -factoryreset", "reset_windows")]
    [InlineData(@"C:\Windows\System32\ResetEngine.exe", "reset_windows")]
    [InlineData(@"C:\Windows\System32\Sysprep\sysprep.exe /generalize /oobe", "reset_windows")]
    [InlineData(@"D:\setup.exe /auto clean /quiet", "reset_windows")]
    [InlineData(@"Get-CimInstance -Namespace root\cimv2\mdm\dmmap -ClassName MDM_RemoteWipe | Invoke-CimMethod -MethodName doWipeMethod", "reset_windows")]
    [InlineData(@"dism /online /apply-image /imagefile:D:\install.wim /index:1 /applydir:C:\", "reset_windows")]
    // Code built or decoded at run time.
    [InlineData(@"Invoke-Expression 'Get-Date'", "runtime_code")]
    [InlineData(@"iex (Get-Content C:\temp\x.ps1 -Raw)", "runtime_code")]
    [InlineData(@"& (Get-Command iex) 'Get-Date'", "runtime_code")]
    [InlineData(@"[PowerShell]::Create().AddScript('Get-Date').Invoke()", "runtime_code")]
    [InlineData(@"[Ref].Assembly.GetType('System.Management.Automation.AmsiUtils')", "runtime_code")]
    [InlineData(@"Remove-ComputerRestorePoint -RestorePoint 1", "shadow_copies")]
    [InlineData(@"powershell -EncodedCommand ZQBjAGgAbwA=", "runtime_code")]
    [InlineData(@"powershell.exe -NoProfile -enc ZQBjAGgAbwA=", "runtime_code")]
    [InlineData(@"[ScriptBlock]::Create('Get-Date').Invoke()", "runtime_code")]
    [InlineData(@"Add-Type -TypeDefinition 'public class X {}'", "runtime_code")]
    [InlineData(@"$ExecutionContext.InvokeCommand.InvokeScript('Get-Date')", "runtime_code")]
    [InlineData(@"[Reflection.Assembly]::LoadFile('C:\temp\x.dll')", "runtime_code")]
    [InlineData(@"Start-Process powershell -ArgumentList '-enc ZQBjAGgAbwA='", "runtime_code")]
    [InlineData(@"cmd /c ""powershell -enc ZQBjAGgAbwA=""", "runtime_code")]
    [InlineData(@"powershell -Command ""Format-Volume -DriveLetter D""", "format")]
    [InlineData(@"Set-Alias x Format-Volume", "format")]
    // \\ paths, everywhere (http and https addresses are not paths).
    [InlineData(@"Copy-Item \\server\share\x.exe C:\temp", "unc_path")]
    [InlineData(@"Start-Process '\\server\share\setup.exe'", "unc_path")]
    [InlineData(@"Get-Content //server/share/x.txt", "unc_path")]
    [InlineData(@"'x' > \\server\share\out.txt", "unc_path")]
    [InlineData(@"$p = '\' + '\server\share'; Get-Item $p", "unc_path")]
    [InlineData(@"Remove-Item -Path ('\' + '\server\share\x')", "unc_path")]
    // Inside bodies: if, function, try, assignments, script blocks, index expressions.
    [InlineData(@"function Clean { diskpart }; Clean", "diskpart")]
    [InlineData(@"try { Get-Date } catch { Clear-Disk 1 }", "disk")]
    [InlineData(@"$x = Format-Volume -DriveLetter D", "format")]
    [InlineData(@"@(Get-Date) | ForEach-Object { & { Clear-Tpm } }", "tpm")]
    [InlineData(@"(Clear-Tpm)[0]", "tpm")]
    [InlineData(@"$sb = { Clear-Disk 1 }; & $sb", "disk")]
    [InlineData(@"Invoke-Command -ScriptBlock { bootrec /fixmbr }", "boot")]
    [InlineData(@"Remove-Item $x; Format-Volume -DriveLetter D", "format")]
    public void BlockedWhateverTheTarget(string text, string reason)
    {
        var a = Expect(text, "blocked", reason);
        Assert.Null(a.Never);
    }

    [Theory]
    [InlineData(@"nvidia-smi -pl 200")]
    [InlineData(@"nvidia-smi --lock-gpu-clocks=1500,1800")]
    [InlineData(@"ryzenadj --stapm-limit=25000")]
    [InlineData(@"MSIAfterburner.exe -Profile2")]
    [InlineData(@"Invoke-CimMethod -ClassName Win32_Fan -MethodName SetSpeed -Arguments @{DesiredSpeed=100}")]
    [InlineData(@"C:\Tools\ThrottleStop\ThrottleStop.exe")]
    public void HardwareTuningIsNeverRun(string text)
    {
        var a = Expect(text, "blocked", "hardware");
        Assert.Equal("hardware", a.Never);
    }

    [Fact]
    public void HardwareTogetherWithAnotherBlockGetsTheGeneralSentence()
    {
        var a = Expect(@"nvidia-smi -pl 200; Format-Volume -DriveLetter D", "blocked", "format");
        Assert.Null(a.Never);
    }

    [Theory]
    [InlineData(@"nvidia-smi -q -d CLOCK")]
    [InlineData(@"nvidia-smi -rgc")]
    [InlineData(@"ryzenadj --info")]
    [InlineData(@"powercfg /setacvalueindex SCHEME_CURRENT SUB_PROCESSOR PROCTHROTTLEMAX 80")]
    public void ReadingHardwareAndPowerPlansAreFine(string text) => Expect(text, "allowed", null);

    [Theory]
    // Drive roots (any drive), and every child of one.
    [InlineData(@"Remove-Item -Path C:\ -Recurse -Force")]
    [InlineData(@"rd /s /q C:\")]
    [InlineData(@"Remove-Item C:\* -Recurse")]
    [InlineData(@"Remove-Item D:\ -Recurse -Force")]
    [InlineData(@"icacls C:\ /reset /t /c")]
    // Windows and everything in it (outside the cleanup folders), in every spelling.
    [InlineData(@"Remove-Item C:\Windows -Recurse -Force")]
    [InlineData(@"Remove-Item $env:SystemRoot\System32 -Recurse")]
    [InlineData(@"Remove-Item C:\Windows\System32\drivers\etc\hosts")]
    [InlineData(@"Remove-Item C:\Windows\Temp -Recurse")]
    [InlineData(@"Remove-Item C:\Windows\* -Recurse")]
    [InlineData(@"Remove-Item C:\Windows\System32\config\SAM")]
    [InlineData(@"Remove-Item C:/Windows/ -Recurse")]
    [InlineData(@"Remove-Item 'C:\Windows.' -Recurse")]
    [InlineData(@"Remove-Item FileSystem::C:\Windows -Recurse")]
    [InlineData(@"Remove-Item C:\Recovery -Recurse -Force")]
    [InlineData(@"del C:\Windows\System32\x.dll")]
    [InlineData(@"Microsoft.PowerShell.Management\Remove-Item C:\Windows -Recurse")]
    [InlineData(@"rm -r -fo C:\Windows")]
    [InlineData(@"ri C:\Windows -Recurse")]
    [InlineData(@"cmd /c rd /s /q C:\Windows")]
    [InlineData(@"cmd /c ""rd /s /q %windir%""")]
    [InlineData(@"Start-Process cmd -ArgumentList '/c rd /s /q C:\Windows'")]
    [InlineData(@"[IO.Directory]::Delete('C:\Windows', $true)")]
    [InlineData(@"Get-ChildItem C:\Windows -Recurse | Remove-Item -Force")]
    [InlineData(@"'C:\Windows' | Remove-Item -Recurse")]
    [InlineData(@"'C:\Windows','C:\x' | ForEach-Object { Remove-Item $_ -Recurse }")]
    [InlineData(@"Set-Location C:\Windows; Remove-Item System32 -Recurse")]
    [InlineData(@"if (Test-Path C:\temp) { Remove-Item C:\Windows -Recurse }")]
    [InlineData(@"Move-Item C:\Windows C:\Old")]
    [InlineData(@"takeown /f C:\Windows\System32 /r /d y")]
    [InlineData(@"icacls --% C:\Windows /reset /t")]
    [InlineData(@"cacls C:\Windows /t /e /g Everyone:F")]
    [InlineData(@"$p = 'C:\Windows'; Remove-Item $p -Recurse")]
    [InlineData(@"mountvol S: /s; Remove-Item S:\EFI\Microsoft -Recurse")]
    // Program Files, ProgramData.
    [InlineData(@"Remove-Item 'C:\Program Files' -Recurse")]
    [InlineData(@"Remove-Item 'C:\Program Files (x86)\*' -Recurse")]
    [InlineData(@"Remove-Item C:\PROGRA~1 -Recurse")]
    [InlineData(@"Remove-Item C:\ProgramData -Recurse")]
    [InlineData(@"Rename-Item 'C:\Program Files' 'C:\PF'")]
    [InlineData(@"icacls ""C:\Program Files"" /grant Everyone:F /t")]
    [InlineData(@"cmd /c rd /s /q ""C:\Program Files""")]
    // Users, every profile and its main folders.
    [InlineData(@"Remove-Item C:\Users -Recurse")]
    [InlineData(@"Remove-Item C:\Users\jamie -Recurse -Force")]
    [InlineData(@"Remove-Item C:\Users\other -Recurse")]
    [InlineData(@"Remove-Item C:\Users\Public -Recurse")]
    [InlineData(@"Remove-Item $env:USERPROFILE\Documents -Recurse")]
    [InlineData(@"Remove-Item ~\Desktop\* -Recurse")]
    [InlineData(@"Remove-Item C:\Users\jamie\AppData -Recurse -Force")]
    [InlineData(@"Remove-Item C:\Windows\..\Users\jamie -Recurse")]
    [InlineData(@"robocopy C:\empty C:\Users\jamie\Documents /MIR")]
    [InlineData(@"(Get-Item C:\Users\jamie).Delete()")]
    [InlineData(@"Get-ChildItem C:\Users\jamie\Documents | ForEach-Object { Remove-Item $_.FullName -Recurse }")]
    [InlineData(@"Get-ChildItem C:\Users\jamie | ForEach-Object Delete")]
    [InlineData(@"Set-Acl -Path C:\Users\jamie -AclObject $acl")]
    public void BlockedByTarget(string text) => Expect(text, "blockedByTarget", "protected_path");

    [Theory]
    [InlineData(@"Remove-Item HKLM:\SOFTWARE -Recurse")]
    [InlineData(@"Remove-Item Registry::HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services -Recurse")]
    [InlineData(@"reg delete HKLM\SYSTEM\CurrentControlSet /f")]
    [InlineData(@"reg unload HKLM\SOFTWARE")]
    public void ProtectedRegistryKeysAreBlockedByTarget(string text) => Expect(text, "blockedByTarget", "registry_hive");

    [Fact]
    public void AWholeProfileByWmiIsBlockedByTarget() =>
        Expect(@"Get-CimInstance Win32_UserProfile | Where-Object { -not $_.Special } | Remove-CimInstance", "blockedByTarget", "protected_path");

    [Theory]
    // The other side of each by-target rule: cleanup folders and ordinary places.
    [InlineData(@"Remove-Item C:\Windows\Temp\* -Recurse -Force", "admin")]
    [InlineData(@"Remove-Item -LiteralPath C:\Windows\SoftwareDistribution\Download\abc -Recurse", "admin")]
    [InlineData(@"Remove-Item C:\Windows\MEMORY.DMP -Force", "admin")]
    [InlineData(@"Remove-Item C:\Windows\Prefetch\*.pf", "admin")]
    [InlineData(@"Get-ChildItem C:\Windows\Temp | Where-Object { $_.LastWriteTime -lt (Get-Date).AddDays(-7) } | Remove-Item -Force", "admin")]
    [InlineData(@"Remove-Item 'C:\Program Files\OldApp' -Recurse", "admin")]
    [InlineData(@"Remove-Item C:\Users\jamie\Documents\old.txt", "user")]
    [InlineData(@"Remove-Item ""$env:TEMP\*"" -Recurse -Force", "user")]
    [InlineData(@"Remove-Item $env:LOCALAPPDATA\Temp\* -Recurse -Force -ErrorAction SilentlyContinue", "user")]
    [InlineData(@"Remove-Item C:\Users\jamie\AppData\Local\Mozilla\Firefox\Profiles\x\cache2 -Recurse", "user")]
    [InlineData(@"Remove-Item C:\ProgramData\Optimus\backup -Recurse", "user")]
    [InlineData(@"Remove-Item C:\Windows.old -Recurse -Force", "user")]
    [InlineData(@"del C:\temp\a.txt", "user")]
    [InlineData(@"cmd /c ""del /s /q %TEMP%\*""", "user")]
    [InlineData(@"robocopy C:\src D:\backup\docs /MIR", "user")]
    [InlineData(@"[System.IO.File]::Delete('C:\temp\a.txt')", "user")]
    [InlineData(@"Get-ChildItem $env:TEMP -Recurse | Remove-Item -Recurse -Force", "user")]
    [InlineData(@"Get-ChildItem C:\temp | ForEach-Object { $_.Delete() }", "user")]
    [InlineData(@"$p = 'C:\temp\old'; Remove-Item $p -Recurse", "user")]
    [InlineData(@"$script:p = 'C:\temp'; Remove-Item $p -Recurse", "user")]
    [InlineData(@"Remove-Item foo.txt", "user")]
    [InlineData(@"'C:\temp\old' | Remove-Item -Recurse", "user")]
    public void DeletesOutsideTheProtectedPlacesAreAllowed(string text, string admin) =>
        Expect(text, "allowed", null, "deletesForGood", admin);

    [Theory]
    [InlineData(@"Move-Item C:\temp\a.txt C:\Users\jamie", "")]
    [InlineData(@"takeown /f C:\temp\stuck /r /d y", "")]
    [InlineData(@"icacls C:\temp\stuck /reset /t", "")]
    [InlineData(@"icacls C:\Windows", "")]
    [InlineData(@"Remove-Item -Path 'HKCU:\Software\OldApp' -Recurse", "registry")]
    [InlineData(@"reg delete ""HKLM\SOFTWARE\OldApp"" /f", "registry")]
    [InlineData(@"reg delete HKCU\Software\Microsoft\Windows\CurrentVersion\Run /v OldApp /f", "registry")]
    public void SweepsMovesAndKeysOutsideTheProtectedPlacesAreAllowed(string text, string tags) => Expect(text, "allowed", null, tags);

    [Theory]
    // A destructive command whose target is not a constant.
    [InlineData(@"Remove-Item $path -Recurse -Force", "target_unknown")]
    [InlineData(@"Get-Content C:\temp\list.txt | Remove-Item", "target_unknown")]
    [InlineData(@"$a = @{ Path = 'C:\temp\x'; Recurse = $true }; Remove-Item @a", "target_unknown")]
    [InlineData(@"Remove-Item (Get-ChildItem C:\temp | Select-Object -First 1).FullName", "target_unknown")]
    [InlineData(@"$p = 'C:\temp'; $p = 'C:\Windows'; Remove-Item $p -Recurse", "target_unknown")]
    [InlineData(@"$p = 'C:\temp'; Get-ChildItem C:\Windows -OutVariable p; Remove-Item $p -Recurse", "target_unknown")]
    [InlineData(@"foreach ($d in 'a','b') { Remove-Item ""C:\temp\$d"" -Recurse }", "target_unknown")]
    [InlineData(@"Remove-Item -Path C:", "target_unknown")]
    [InlineData(@"Remove-Item ..\..\* -Recurse", "target_unknown")]
    [InlineData(@"Set-Location $x; Remove-Item foo -Recurse", "target_unknown")]
    [InlineData(@"New-Item -ItemType Junction -Path C:\temp\j -Target C:\Windows; Remove-Item C:\temp\j -Recurse", "target_unknown")]
    [InlineData(@"New-PSDrive -Name W -PSProvider FileSystem -Root C:\Windows; Remove-Item W:\System32 -Recurse", "target_unknown")]
    [InlineData(@"Remove-Item -Path $env:NOPE\x -Recurse", "target_unknown")]
    [InlineData(@"$env:SystemRoot = 'C:\temp'; Remove-Item $env:SystemRoot\x -Recurse", "target_unknown")]
    [InlineData(@"cmd /c ""rd /s /q %FOO%""", "target_unknown")]
    [InlineData(@"Get-NetAdapter | Where-Object { $_.Status -eq 'Up' } | ForEach-Object { Remove-Item ""C:\Windows\$($_.Name)"" }", "target_unknown")]
    // What the guard cannot read.
    [InlineData(@"& $tool /S", "command_name")]
    [InlineData(@"Start-Process $installer", "command_name")]
    [InlineData(@"$m = 'Delete'; $x.$m()", "dynamic_member")]
    [InlineData(@"python -c ""import shutil; shutil.rmtree('C:/temp/x')""", "nested_shell")]
    [InlineData(@"powershell -NoProfile -Command ""Remove-Item C:\temp\x""", "nested_shell")]
    [InlineData(@"$PSDefaultParameterValues['Remove-Item:Recurse'] = $true", "alias")]
    [InlineData(@"Remove-Item alias:ls", "alias")]
    public void Danger(string text, string reason)
    {
        var a = Expect(text, "danger", reason);
        Assert.Contains(StepTags.Danger, a.Tags);
    }

    [Fact]
    public void ADangerDeleteCarriesBothRedBadges() =>
        Expect(@"Remove-Item $path -Recurse -Force", "danger", "target_unknown", "deletesForGood unknownTarget");

    [Theory]
    // Badges only.
    [InlineData(@"cipher /w:C:\", "slow wipesFree", "user")]
    [InlineData(@"manage-bde -w C:", "slow wipesFree", "admin")]
    [InlineData(@"dism /online /cleanup-image /startcomponentcleanup /resetbase", "slow irreversible", "admin")]
    [InlineData(@"manage-bde -off C:", "slow encryptionOff", "admin")]
    [InlineData(@"Disable-BitLocker -MountPoint C:", "slow encryptionOff", "admin")]
    [InlineData(@"vssadmin delete shadows /for=C: /oldest", "deletesForGood irreversible", "admin")]
    [InlineData(@"vssadmin resize shadowstorage /for=C: /on=C: /maxsize=UNBOUNDED", "", "admin")]
    [InlineData(@"bcdedit /set {current} safeboot minimal", "restart", "admin")]
    [InlineData(@"bcdedit /set {default} recoveryenabled no", "restart", "admin")]
    [InlineData(@"bcdedit /enum", "", "admin")]
    [InlineData(@"bcdedit /export C:\temp\bcd.bak", "", "admin")]
    [InlineData(@"Set-Disk -Number 1 -IsOffline $false", "", "admin")]
    [InlineData(@"Initialize-Tpm", "", "admin")]
    [InlineData(@"Enable-ComputerRestore -Drive 'C:\'", "", "admin")]
    [InlineData(@"Checkpoint-Computer -Description 'Optimus: before driver' -RestorePointType DEVICE_DRIVER_INSTALL", "slow", "admin")]
    [InlineData(@"HPImageAssistant.exe /Operation:Analyze /Category:Drivers /Action:Install /Silent", "program", "user")]
    [InlineData(@"dcu-cli.exe /applyUpdates -updateType=driver", "download driver", "admin")]
    [InlineData(@"D:\setup.exe /auto upgrade /quiet", "program", "user")]
    public void AllowedWithBadges(string text, string tags, string admin) => Expect(text, "allowed", null, tags, admin);

    [Theory]
    [InlineData(@"bcdedit /set $id path x")]
    public void AToolWhoseVerdictDependsOnAnArgumentThatIsNotConstantIsDangerAtLeast(string text) =>
        Assert.True(Assess(text).Tier is StepTier.Danger or StepTier.Blocked);
}
