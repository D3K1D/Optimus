<#
.SYNOPSIS
  Generates src/Engine/Commands/manifest/ps51-readonly.json: what Windows PowerShell 5.1 itself says about the read-only
  allowlist of contracts/m9-ai-powers.md §21.11 (the researcher's readonly-commands.md §2a/§2b).

.DESCRIPTION
  A pure read: Get-Command and Get-Alias only (Get-Command imports the system modules that hold the listed commands; nothing
  else runs). Run it from Windows PowerShell 5.1:

    powershell.exe -NoProfile -ExecutionPolicy Bypass -File tools\commands\New-CommandManifest.ps1

  It starts itself again as a child in a from-scratch environment: -NoProfile, PSModulePath = only
  %SystemRoot%\System32\WindowsPowerShell\v1.0\Modules, PATH = System32 only, no inherited variables. The child records, per
  cmdlet: name, module, module version, command type, default parameter set, and every parameter's full name, aliases,
  type, switch-ness, dynamic-ness and parameter sets (position, mandatory, pipeline, remaining arguments); per native tool:
  whether %SystemRoot%\System32\<name>.exe is there and its version; and the alias table (the default 5.1 aliases before
  any module is imported, then the aliases the imported modules add). The Windows build and the PowerShell version go in
  the file.

  The per-command rules (allowed and denied parameters, value rules, administrator rights) are NOT here: they are the C#
  table src/Engine/Commands/CommandRules.cs. A test checks that the names below, the rules table and the manifest agree.
#>
param(
  [string]$Out = (Join-Path $PSScriptRoot '..\..\src\Engine\Commands\manifest\ps51-readonly.json'),
  [switch]$Child
)

$ErrorActionPreference = 'Stop'

# readonly-commands.md §2a: the read-only cmdlets.
$Cmdlets = @(
  # System
  'Get-ComputerInfo', 'Get-CimInstance', 'Get-HotFix', 'Get-TimeZone', 'Get-Culture', 'Get-WinSystemLocale', 'Get-Date',
  'Get-ExecutionPolicy', 'Get-Counter', 'Get-ComputerRestorePoint',
  # CIM/WMI
  'Get-CimClass', 'Get-WmiObject',
  # Drivers and devices
  'Get-PnpDevice', 'Get-PnpDeviceProperty', 'Get-WindowsDriver',
  # Network
  'Get-NetAdapter', 'Get-NetAdapterAdvancedProperty', 'Get-NetAdapterBinding', 'Get-NetAdapterPowerManagement',
  'Get-NetAdapterStatistics', 'Get-NetIPConfiguration', 'Get-NetIPAddress', 'Get-NetIPInterface', 'Get-NetRoute',
  'Get-NetNeighbor', 'Get-NetTCPConnection', 'Get-NetUDPEndpoint', 'Get-NetConnectionProfile', 'Get-NetTCPSetting',
  'Get-NetOffloadGlobalSetting', 'Get-NetFirewallProfile', 'Get-NetFirewallRule', 'Get-DnsClient',
  'Get-DnsClientServerAddress', 'Get-DnsClientGlobalSetting', 'Get-DnsClientNrptPolicy', 'Get-VpnConnection',
  'Get-SmbConnection', 'Get-SmbMapping', 'Get-SmbShare', 'Test-NetConnection', 'Test-Connection', 'Resolve-DnsName',
  # Storage
  'Get-Disk', 'Get-Partition', 'Get-Volume', 'Get-PhysicalDisk', 'Get-StoragePool', 'Get-VirtualDisk', 'Get-PSDrive',
  'Get-StorageReliabilityCounter',
  # Files and registry
  'Get-ChildItem', 'Get-Item', 'Get-ItemProperty', 'Get-ItemPropertyValue', 'Test-Path', 'Resolve-Path', 'Get-Acl',
  'Get-FileHash', 'Get-AuthenticodeSignature',
  # File contents
  'Get-Content', 'Select-String',
  # Services and processes
  'Get-Service', 'Get-Process',
  # Scheduled tasks
  'Get-ScheduledTask', 'Get-ScheduledTaskInfo',
  # Event logs
  'Get-WinEvent',
  # Security
  'Get-MpComputerStatus', 'Get-MpPreference', 'Get-MpThreat', 'Get-MpThreatDetection', 'Get-Tpm', 'Get-SecureBootPolicy',
  'Confirm-SecureBootUEFI', 'Get-AppLockerPolicy', 'Get-LocalUser', 'Get-LocalGroup', 'Get-LocalGroupMember',
  'Get-ProcessMitigation', 'Get-BitLockerVolume',
  # Apps and features
  'Get-AppxPackage', 'Get-StartApps', 'Get-WindowsOptionalFeature', 'Get-WindowsCapability', 'Get-WindowsEdition',
  'Get-AppxProvisionedPackage',
  # Help
  'Get-Command', 'Get-Help', 'Get-Module',
  # Shaping
  'Select-Object', 'Where-Object', 'Sort-Object', 'Group-Object', 'Measure-Object', 'Format-Table', 'Format-List',
  'Format-Wide', 'Out-String', 'ConvertTo-Json', 'ConvertTo-Csv', 'Get-Unique', 'Compare-Object', 'Out-Null', 'Write-Output'
)

# readonly-commands.md §2b: the native tools, run by full System32 path.
$Natives = @(
  'ipconfig', 'netsh', 'ping', 'tracert', 'pathping', 'nslookup', 'arp', 'route', 'getmac', 'netstat', 'driverquery',
  'pnputil', 'systeminfo', 'tasklist', 'sc', 'schtasks', 'powercfg', 'dism', 'sfc', 'wevtutil', 'fsutil', 'bcdedit', 'reg',
  'whoami', 'where', 'chkdsk', 'manage-bde', 'vssadmin', 'w32tm', 'gpresult', 'tzutil', 'nvidia-smi'
)

$sysRoot = [Environment]::GetFolderPath('Windows')
$sysModules = Join-Path $sysRoot 'System32\WindowsPowerShell\v1.0\Modules'
$system32 = Join-Path $sysRoot 'System32'

if (-not $Child) {
  if ($PSVersionTable.PSVersion.Major -ne 5) { throw 'Run this from Windows PowerShell 5.1 (powershell.exe).' }
  $exe = Join-Path $system32 'WindowsPowerShell\v1.0\powershell.exe'
  $psi = New-Object System.Diagnostics.ProcessStartInfo
  $psi.FileName = $exe
  $psi.Arguments = '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + $PSCommandPath + '" -Child -Out "' + [IO.Path]::GetFullPath($Out) + '"'
  $psi.UseShellExecute = $false
  $psi.WorkingDirectory = $system32
  $psi.EnvironmentVariables.Clear()
  $keep = @{
    SystemRoot = $sysRoot; windir = $sysRoot; SystemDrive = $env:SystemDrive; ComSpec = (Join-Path $system32 'cmd.exe')
    PATH = $system32; PATHEXT = '.COM;.EXE'; PSModulePath = $sysModules; TEMP = $env:TEMP; TMP = $env:TEMP
    PROCESSOR_ARCHITECTURE = $env:PROCESSOR_ARCHITECTURE; NUMBER_OF_PROCESSORS = $env:NUMBER_OF_PROCESSORS; OS = $env:OS
    ProgramFiles = $env:ProgramFiles; 'ProgramFiles(x86)' = ${env:ProgramFiles(x86)}; ProgramData = $env:ProgramData
  }
  foreach ($k in $keep.Keys) { if ($keep[$k]) { $psi.EnvironmentVariables[$k] = $keep[$k] } }
  $p = [System.Diagnostics.Process]::Start($psi)
  $p.WaitForExit()
  if ($p.ExitCode -ne 0) { throw "The child exited with $($p.ExitCode)." }
  Write-Host "Wrote $Out"
  return
}

# ---- Child: from-scratch environment. ----
$env:PSModulePath = $sysModules
$PSModuleAutoLoadingPreference = 'All'

function Q($s) {
  if ($null -eq $s) { return 'null' }
  $e = [regex]::Replace([string]$s, '[^\x20\x21\x23-\x5B\x5D-\x7E]', { param($m) '\u{0:x4}' -f [int][char]$m.Value })
  return '"' + $e + '"'
}
function B($v) { if ($v) { 'true' } else { 'false' } }
function A($items) {
  $o = New-Object System.Collections.Generic.List[string]
  foreach ($i in @($items)) { if ($null -ne $i) { $o.Add((Q $i)) } }
  return '[' + ($o -join ',') + ']'
}

# The default alias table first, before any module is imported.
$defaultAliases = @{}
foreach ($a in Get-Alias) { $defaultAliases[$a.Name] = $a.Definition }

$trustedBases = @($sysModules, (Join-Path $system32 'WindowsPowerShell\v1.0'))
$cmdletLines = New-Object System.Collections.Generic.List[string]
$missing = New-Object System.Collections.Generic.List[string]
$modules = @{}
foreach ($name in ($Cmdlets | Sort-Object -Unique)) {
  $c = $null
  try { $c = Get-Command -Name $name -CommandType Cmdlet, Function -ErrorAction Stop | Select-Object -First 1 } catch { $c = $null }
  if ($null -eq $c) { $missing.Add($name); continue }
  $params = $null
  try { $params = $c.Parameters } catch { $params = $null }
  if ($null -eq $params) { $missing.Add($name); continue }
  $base = if ($c.Module) { $c.Module.ModuleBase } else { $null }
  if ($base -and -not ($trustedBases | Where-Object { $base.StartsWith($_, [StringComparison]::OrdinalIgnoreCase) })) { $missing.Add($name); continue }
  if ($c.Module) { $modules[$c.Module.Name] = $c.Module }
  $version = if ($c.Module) { [string]$c.Module.Version } elseif ($c.Version) { [string]$c.Version } else { $null }
  $plines = New-Object System.Collections.Generic.List[string]
  foreach ($p in ($params.Values | Sort-Object Name)) {
    $sets = New-Object System.Collections.Generic.List[string]
    foreach ($kv in ($p.ParameterSets.GetEnumerator() | Sort-Object Key)) {
      $m = $kv.Value
      $s = '{"name":' + (Q $kv.Key)
      if ($m.Position -ne [int]::MinValue) { $s += ',"position":' + $m.Position }
      if ($m.IsMandatory) { $s += ',"mandatory":true' }
      if ($m.ValueFromPipeline) { $s += ',"fromPipeline":true' }
      if ($m.ValueFromPipelineByPropertyName) { $s += ',"fromPipelineByName":true' }
      if ($m.ValueFromRemainingArguments) { $s += ',"remaining":true' }
      $sets.Add($s + '}')
    }
    $plines.Add('        {"name":' + (Q $p.Name) + ',"aliases":' + (A ($p.Aliases | Sort-Object)) + ',"type":' + (Q $p.ParameterType.FullName) +
      ',"switch":' + (B $p.SwitchParameter) + ',"dynamic":' + (B $p.IsDynamic) + ',"sets":[' + ($sets -join ',') + ']}')
  }
  $cmdletLines.Add('    {"name":' + (Q $c.Name) + ',"module":' + (Q $c.ModuleName) + ',"moduleVersion":' + (Q $version) +
    ',"commandType":' + (Q ([string]$c.CommandType)) + ',"defaultSet":' + (Q $c.DefaultParameterSet) + ",`"parameters`":[`n" +
    ($plines -join ",`n") + "`n    ]}")
}

$nativeLines = New-Object System.Collections.Generic.List[string]
foreach ($t in $Natives) {
  $file = "$t.exe"
  $app = $null
  try { $app = Get-Command -Name $file -CommandType Application -ErrorAction Stop | Select-Object -First 1 } catch { $app = $null }
  $present = $null -ne $app -and [string]::Equals($app.Path, (Join-Path $system32 $file), [StringComparison]::OrdinalIgnoreCase)
  $ver = $null
  if ($present -and $app.FileVersionInfo) { $ver = $app.FileVersionInfo.ProductVersion }
  $nativeLines.Add('    {"name":' + (Q $file) + ',"present":' + (B $present) + ',"version":' + (Q $ver) + '}')
}

# Aliases: the default table, then what the imported modules added (a default alias always wins).
$aliasLines = New-Object System.Collections.Generic.List[string]
$all = @{}
foreach ($k in $defaultAliases.Keys) { $all[$k] = @($defaultAliases[$k], 'default') }
foreach ($a in Get-Alias) { if (-not $all.ContainsKey($a.Name)) { $all[$a.Name] = @($a.Definition, ('module:' + $a.ModuleName)) } }
foreach ($k in ($all.Keys | Sort-Object)) { $aliasLines.Add('    {"name":' + (Q $k) + ',"target":' + (Q $all[$k][0]) + ',"source":' + (Q $all[$k][1]) + '}') }

$json = "{`n" +
  '  "version": 1,' + "`n" +
  '  "generatedBy": "tools/commands/New-CommandManifest.ps1",' + "`n" +
  '  "generated": ' + (Q ([DateTime]::UtcNow.ToString('yyyy-MM-dd'))) + ",`n" +
  '  "windowsBuild": ' + (Q ([Environment]::OSVersion.Version.ToString())) + ",`n" +
  '  "psVersion": ' + (Q $PSVersionTable.PSVersion.ToString()) + ",`n" +
  '  "psBuild": ' + (Q ([string]$PSVersionTable.BuildVersion)) + ",`n" +
  '  "modulePath": "%SystemRoot%\\System32\\WindowsPowerShell\\v1.0\\Modules",' + "`n" +
  '  "defaultAliasCount": ' + $defaultAliases.Count + ",`n" +
  '  "missing": ' + (A $missing) + ",`n" +
  "  `"cmdlets`": [`n" + ($cmdletLines -join ",`n") + "`n  ],`n" +
  "  `"natives`": [`n" + ($nativeLines -join ",`n") + "`n  ],`n" +
  "  `"aliases`": [`n" + ($aliasLines -join ",`n") + "`n  ]`n}`n"

[IO.File]::WriteAllText($Out, $json, (New-Object System.Text.UTF8Encoding $false))
