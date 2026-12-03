using System.Text.Json;
using System.Text.Json.Nodes;
using OptimizationTool.Engine.Commands;
using static OptimizationTool.Tests.Commands.CommandTestKit;

namespace OptimizationTool.Tests.Commands;

/// <summary>The read-only classifier (§21.11; readonly-commands.md §1, §2a, §2b, §3, §4, §6) on captured 5.1 parses.</summary>
public class CommandClassifierTests
{
    private const string R = "readOnly", C = "change", B = "blocked";

    /// <summary>text, verdict, reason (null on read-only), needs admin.</summary>
    public static TheoryData<string, string, string?, bool> Cases => new()
    {
        // Plain reads, names, prefixes, aliases, positionals.
        { "Get-Process", R, null, false },
        { "Get-Process -Name svchost", R, null, false },
        { "Get-Process svchost", R, null, false },
        { "GET-PROCESS -NAME svchost", R, null, false },
        { "Get-Process -Name svchost # comment", R, null, false },
        { "Get-Process -Name 'a', 'b'", R, null, false },
        { "Get-Process -Name svchost,explorer", R, null, false },
        { "Get-Process -Id 4", R, null, false },
        { "Get-Process -Id 0x10", R, null, false },
        { "Get-Process -Id 1kb", R, null, false },
        { "Get-Process -Name svchost -Verbose", R, null, false },
        { "Get-Process -Name x -ErrorAction:SilentlyContinue", R, null, false },
        { "gci C:\\Windows", R, null, false },
        { "Microsoft.PowerShell.Management\\Get-ChildItem C:\\", R, null, false },
        { "Microsoft.PowerShell.Utility\\Get-ChildItem C:\\", C, CommandReasons.NotAllowed, false },
        { "Get-ChildItem -Path C:\\Windows -Recurse -Depth 2", R, null, false },
        { "Get-ChildItem C:\\Windows -Recurse", C, CommandReasons.MissingParameter, false },
        { "Get-ChildItem -Path C:\\ -Recurse -Depth 5", C, CommandReasons.ParameterValue, false },
        { "Get-ChildItem -Path C:\\ -Directory -Rec -Depth 1", R, null, false },
        { "Get-ChildItem -Recurse:$false C:\\", R, null, false },
        { "Get-ChildItem -Path C:\\ -Filter *.log -File", R, null, false },
        { "Get-ChildItem -ea SilentlyContinue C:\\", R, null, false },
        { "Get-ChildItem -D 1", R, null, false }, // -d is -Directory's own alias: an exact alias wins over prefixes, as in PowerShell
        { "Get-ChildItem -Foo", C, CommandReasons.UnknownParameter, false },
        { "Get-ChildItem -ErrorAction Inquire", C, CommandReasons.ParameterValue, false },
        { "Get-ChildItem -ov x", C, CommandReasons.ParameterDenied, false },
        { "Get-Process -Name svchost -Name x", C, CommandReasons.ParameterValue, false },
        { "Get-Process -Name 'x' -Name:'y'", C, CommandReasons.ParameterValue, false },
        { "Get-Process -Name", C, CommandReasons.MissingValue, false },
        { "Get-Process -Name svchost extra", C, CommandReasons.Positional, false },
        { "Compare-Object a b c", C, CommandReasons.Positional, false },
        { "Write-Output a b c", R, null, false },
        { "Get-Service -ComputerName srv", C, CommandReasons.ParameterDenied, false },
        { "Get-CimInstance -Comp server1 -ClassName Win32_BIOS", C, CommandReasons.ParameterDenied, false },
        { "Get-CimInstance -cn server1 Win32_BIOS", C, CommandReasons.ParameterDenied, false },

        // Call operator, script blocks, ForEach-Object, assignment, redirection, splatting, stop-parsing.
        { "& Get-Process", C, CommandReasons.CallOperator, false },
        { ". Get-Process", C, CommandReasons.CallOperator, false },
        { "& { Get-Process }", C, CommandReasons.CallOperator, false },
        { "& 'Get-Process'", C, CommandReasons.CallOperator, false },
        { "Get-Service | Where-Object { $_.Status -eq 'Running' }", C, CommandReasons.ScriptBlock, false },
        { "Get-Process | Select-Object @{n='x';e={1}}", C, CommandReasons.ScriptBlock, false },
        { "Get-Service | ForEach-Object Stop", C, CommandReasons.NotAllowed, false },
        { "Get-Service | % { $_.Name }", C, CommandReasons.NotAllowed, false },
        { "$x = Get-Process", C, CommandReasons.Assignment, false },
        { "$env:Path = 'x'", C, CommandReasons.Assignment, false },
        { "Get-Process -Name svchost; $x = 1", C, CommandReasons.Assignment, false },
        { "Get-Process > C:\\out.txt", C, CommandReasons.Redirection, false },
        { "Get-Process 2> err.txt", C, CommandReasons.Redirection, false },
        { "Get-Process -Name svchost 2>$null", C, CommandReasons.Redirection, false },
        { "Get-Process 3>&1", C, CommandReasons.Redirection, false },
        { "Get-Process 2>&1", R, null, false },
        { "ipconfig.exe /all 2>&1", R, null, false },
        { "Get-Item @params", C, CommandReasons.Splatting, false },
        { "Get-Process @p", C, CommandReasons.Splatting, false },
        { "Get-Process --% -Name x", C, CommandReasons.StopParsing, false },
        { "ping --% -n 4 x", C, CommandReasons.StopParsing, false },

        // Variables.
        { "Get-Item ${C:\\Windows\\System32\\drivers\\etc\\hosts}", C, CommandReasons.Variable, false },
        { "Get-Item $env:SystemRoot", R, null, false },
        { "Get-ChildItem \"$env:SystemRoot\\System32\"", R, null, false },
        { "Get-Process -Name ${env:ProgramFiles(x86)}", R, null, false },
        { "Get-ChildItem $env:USERPROFILE", C, CommandReasons.Variable, false },
        { "Get-Process -Name \"$env:USERNAME\"", C, CommandReasons.Variable, false },
        { "Get-Process -Name $name", C, CommandReasons.Variable, false },
        { "Get-Process -Name $_", C, CommandReasons.NotLiteral, false },
        { "Get-Process -Name $global:x", C, CommandReasons.Variable, false },
        { "Get-Process -Name $using:x", C, CommandReasons.UnknownNode, false },
        { "Get-Process -Id $a[0]", C, CommandReasons.UnknownNode, false },

        // Methods, members, casts, host-evaluated constants.
        { "[IO.File]::Delete('C:\\x')", C, CommandReasons.MethodCall, false },
        { "(Get-Process).Kill()", C, CommandReasons.MethodCall, false },
        { "[Convert]::FromBase64String('x')", C, CommandReasons.MethodCall, false },
        { "Get-ChildItem -Path ([System.IO.Path]::GetTempPath())", C, CommandReasons.MethodCall, false },
        { "Get-Process -Name ([Environment]::UserName)", C, CommandReasons.NotLiteral, false },
        { "Get-Process -Id ([timespan]::FromMinutes(5).TotalSeconds)", C, CommandReasons.NotLiteral, false },
        { "Get-Process -Id ([System.Diagnostics.Process]'x')", C, CommandReasons.Type, false },
        { "Get-Process -Name (Get-Content x)", C, CommandReasons.NotLiteral, false },
        { "Get-Process -Name \"$(Remove-Item C:\\x)\"", C, CommandReasons.NotLiteral, false },
        { "Get-Process -Name \"a`tb$env:OS\"", C, CommandReasons.NotLiteral, false },
        { "Get-Process -Id (1..100000)", C, CommandReasons.TooLarge, false },
        { "[math]::Round(3.7)", R, null, false },
        { "Get-Process | Select-Object -First ([math]::Round(2.6))", R, null, false },
        { "Get-Process -Id ([int]'4')", R, null, false },
        { "Get-WinEvent -LogName System -MaxEvents (10 * 5)", R, null, false },
        { "Get-Process -Id (2 + 2)", R, null, false },
        { "Get-Process -Id (1..3)", R, null, false },
        { "Get-Date -Date ([datetime]'2026-01-01')", R, null, false },
        { "Get-Date -Date ([datetime]::Today)", R, null, false },
        { "Get-Date -Date (Get-Date).AddHours(-3)", R, null, false },
        { "Get-Date -Date ([datetime]::Now.AddDays(-1))", R, null, false },
        { "Write-Output ('{0}-{1}' -f 'a', 5)", R, null, false },
        { "Write-Output ('a','b' -join ',')", R, null, false },
        { "Get-Process -Name ('svc' + 'host')", R, null, false },
        { "Get-Process -Name \"x$(1+1)\"", R, null, false },
        { "Get-Process -Name \"a${env:OS}b\"", R, null, false },
        { "Get-Process -Name ([string]::Join(',', 'a'))", R, null, false },
        { "Get-Process -Name ([char]65)", R, null, false },
        { "1 + 1", R, null, false },
        { "'abc'", R, null, false },
        { "\"a\" | Select-String a", R, null, false },
        { "Write-Output @'\nhello\n'@", R, null, false },

        // Statements and script-level features.
        { "Get-Date; Get-Date; Get-Date; Get-Date; Get-Date", R, null, false },
        { "Get-Date; Get-Date; Get-Date; Get-Date; Get-Date; Get-Date", C, CommandReasons.TooManyStatements, false },
        { "Get-Date\nGet-TimeZone", R, null, false },
        { "foreach ($p in Get-Process) { $p }", C, CommandReasons.Language, false },
        { "function f { Get-Process }", C, CommandReasons.Language, false },
        { "if ($true) { Get-Process }", C, CommandReasons.Language, false },
        { "try { Get-Process } catch {}", C, CommandReasons.Language, false },
        { "trap { 1 } Get-Process", C, CommandReasons.Language, false },
        { "#requires -Modules Foo\nGet-Process", C, CommandReasons.Language, false },
        { "using module Foo\nGet-Process", C, CommandReasons.ParseError, false },
        { "param($x) Get-Process", C, CommandReasons.Language, false },
        { "begin { Get-Process }", C, CommandReasons.Language, false },
        { "data { 'x' }", C, CommandReasons.Language, false },
        { "while ($true) { }", C, CommandReasons.Language, false },
        { "throw 'x'", C, CommandReasons.Language, false },
        { "Get-Process |", C, CommandReasons.ParseError, false },
        { "Get-Process -Name (", C, CommandReasons.ParseError, false },

        // Aliases: the 5.1 table.
        { "sc query wuauserv", C, CommandReasons.NotAllowed, false },
        { "sc C:\\x.txt 'data'", C, CommandReasons.NotAllowed, false },
        { "where ping", R, null, false },
        { "where Name -eq x", R, null, false },
        { "curl https://example.com", B, CommandReasons.UncPath, false },
        { "rm C:\\x", C, CommandReasons.NotAllowed, false },
        { "kill 4", C, CommandReasons.NotAllowed, false },
        { "start notepad", C, CommandReasons.NestedShell, false },
        { "iex 'Get-Process'", C, CommandReasons.NestedShell, false },

        // Nested shells and launchers.
        { "cmd /c dir", C, CommandReasons.NestedShell, false },
        { "cmd.exe /c dir", C, CommandReasons.NestedShell, false },
        { "powershell -Command Get-Process", C, CommandReasons.NestedShell, false },
        { "pwsh -c Get-Process", C, CommandReasons.NestedShell, false },
        { "Start-Process notepad", C, CommandReasons.NestedShell, false },
        { "Invoke-Expression 'x'", C, CommandReasons.NestedShell, false },
        { "net user", C, CommandReasons.NotAllowed, false },

        // Secrets (§3) and side effects.
        { "Get-Clipboard", C, CommandReasons.Secret, false },
        { "Get-History", C, CommandReasons.Secret, false },
        { "Get-DnsClientCache", C, CommandReasons.Secret, false },
        { "Get-PSReadLineOption", C, CommandReasons.Secret, false },
        { "cmdkey /list", C, CommandReasons.Secret, false },
        { "klist", C, CommandReasons.Secret, false },
        { "ipconfig /displaydns", C, CommandReasons.Secret, false },
        { "tasklist /v", C, CommandReasons.Secret, false },
        { "netsh wlan show profile name=\"Home\" key=clear", C, CommandReasons.Secret, false },
        { "manage-bde -protectors -get C:", C, CommandReasons.Secret, false },
        { "Get-CimInstance -ClassName Win32_Process", C, CommandReasons.Secret, false },
        { "Get-CimInstance -ClassName Win32_Process -Property Name,CommandLine", C, CommandReasons.Secret, false },
        { "Get-CimInstance -ClassName Win32_Environment", C, CommandReasons.Secret, false },
        { "Get-CimInstance -ClassName SoftwareLicensingService", C, CommandReasons.Secret, false },
        { "Get-WinEvent -LogName 'Microsoft-Windows-PowerShell/Operational' -MaxEvents 5", C, CommandReasons.Secret, false },
        { "Get-WinEvent -FilterHashtable @{LogName='Microsoft-Windows-PowerShell/Operational'; Id=4104} -MaxEvents 5", C, CommandReasons.Secret, false },
        { "Get-ItemProperty 'HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon'", C, CommandReasons.Secret, false },
        { "Get-ItemProperty 'HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion'", C, CommandReasons.Secret, false },
        { "Get-ItemProperty 'HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion' -Name DigitalProductId", C, CommandReasons.Secret, false },
        { "Get-Item 'HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion'", C, CommandReasons.Secret, false },
        { "reg query \"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon\" /v DefaultPassword", C, CommandReasons.Secret, false },
        { "reg query \"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\"", C, CommandReasons.Secret, false },
        { "Get-CimInstance -ClassName Win32_Product", C, CommandReasons.SideEffect, false },
        { "Get-WindowsUpdateLog", C, CommandReasons.SideEffect, false },
        { "Test-NetConnection", C, CommandReasons.SideEffect, false },
        { "netsh wlan show wlanreport", C, CommandReasons.SideEffect, false },

        // Registry and file paths.
        { "Get-ItemProperty 'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\*'", R, null, false },
        { "Get-ItemProperty 'HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion' -Name ProductName,CurrentBuild", R, null, false },
        { "Get-ItemPropertyValue -Path 'HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion' -Name ProductName", R, null, false },
        { "Get-ChildItem 'HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Fonts'", R, null, false },
        { "Get-ItemProperty -Path HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run", R, null, false },
        { "Get-ChildItem Registry::HKEY_LOCAL_MACHINE\\SYSTEM\\CurrentControlSet\\Services\\Tcpip", R, null, false },
        { "Get-ChildItem 'HKCU:\\Software\\SimonTatham\\PuTTY\\Sessions'", C, CommandReasons.Registry, false },
        { "Get-ItemProperty 'HKLM:\\SYSTEM\\CurrentControlSet\\Services\\..\\..\\SAM'", C, CommandReasons.Registry, false },
        { "Get-ChildItem -Path HKLM:\\SAM", C, CommandReasons.Registry, false },
        { "Get-ChildItem Cert:\\LocalMachine\\My", R, null, false },
        { "Get-ChildItem Env:", C, CommandReasons.Path, false },
        { "Get-ChildItem Variable:", C, CommandReasons.Path, false },
        { "Get-ChildItem Function:", C, CommandReasons.Path, false },
        { "Get-ChildItem WSMan:\\localhost", C, CommandReasons.Path, false },
        { "Get-Item C:\\x.txt:Zone.Identifier", C, CommandReasons.Path, false },
        { "Get-Item -Path C:\\x -Stream *", C, CommandReasons.ParameterDenied, false },
        { "Get-AuthenticodeSignature C:\\Windows\\explorer.exe", R, null, false },
        { "Get-FileHash C:\\Windows\\notepad.exe -Algorithm SHA256", R, null, false },
        { "Get-Content C:\\Windows\\INF\\setupapi.dev.log -Tail 100", R, null, false },
        { "Get-Content \"$env:SystemRoot\\Logs\\CBS\\CBS.log\" -Tail 50", R, null, false },
        { "Get-Content -Path C:\\Windows\\System32\\drivers\\etc\\hosts -TotalCount 50", R, null, false },
        { "Get-Content C:\\Users\\x\\secret.txt -Tail 10", C, CommandReasons.ParameterValue, false },
        { "Get-Content C:\\Windows\\INF\\setupapi.dev.log", C, CommandReasons.MissingParameter, false },
        { "Get-Content C:\\Windows\\INF\\setupapi.dev.log -Tail 1000", C, CommandReasons.ParameterValue, false },
        { "Get-Content C:\\Windows\\INF\\setupapi.dev.log -Tail 100 -Wait", C, CommandReasons.ParameterDenied, false },
        { "Select-String -Pattern x -Path C:\\x.txt", C, CommandReasons.ParameterDenied, false },

        // \\ paths in every position: blocked.
        { "Test-Path \\\\evil\\share", B, CommandReasons.UncPath, false },
        { "Get-Item '\\\\?\\C:\\Windows'", B, CommandReasons.UncPath, false },
        { "Get-AuthenticodeSignature -FilePath //evil/x.exe", B, CommandReasons.UncPath, false },
        { "Get-ChildItem FileSystem::\\\\evil\\share", B, CommandReasons.UncPath, false },
        { "Get-ChildItem -LiteralPath '\\\\.\\PhysicalDrive0'", B, CommandReasons.UncPath, false },
        { "Get-Item ('\\' + '\\evil\\x')", B, CommandReasons.UncPath, false },
        { "Get-Item -Path \"\\??\\UNC\\evil\\x\"", B, CommandReasons.UncPath, false },
        { "sfc /verifyfile=\\\\evil\\x", B, CommandReasons.UncPath, false },
        { "reg query \\\\evil\\HKLM\\Software", B, CommandReasons.UncPath, false },
        { "Remove-Item \\\\evil\\x", B, CommandReasons.UncPath, false },
        { "certutil -urlcache -f http://x/y z", B, CommandReasons.UncPath, false },

        // CIM.
        { "Get-CimInstance Win32_BIOS", R, null, false },
        { "Get-CimInstance -ClassName Win32_Process -Property Name,ProcessId", R, null, false },
        { "Get-CimInstance -Query 'SELECT Name FROM Win32_Service WHERE State = ''Running'''", R, null, false },
        { "Get-CimInstance -Namespace root\\SecurityCenter2 -ClassName AntiVirusProduct", R, null, false },
        { "Get-WmiObject Win32_BIOS", R, null, false },
        { "Get-WmiObject -Class Win32_Process -Property Name", R, null, false },
        { "Get-WmiObject -List", R, null, false },

        // Events.
        { "Get-WinEvent -LogName System -MaxEvents 20", R, null, false },
        { "Get-WinEvent -LogName Security -MaxEvents 5", R, null, true },
        { "Get-WinEvent -LogName System", C, CommandReasons.MissingParameter, false },
        { "Get-WinEvent -MaxEvents 5", C, CommandReasons.MissingParameter, false },
        { "Get-WinEvent -FilterHashtable @{LogName='System'; Level=2; StartTime=(Get-Date).AddDays(-1)} -MaxEvents 50", R, null, false },
        { "Get-WinEvent -FilterHashtable @{LogName='System'; StartTime=[datetime]::Today} -MaxEvents 10", R, null, false },
        { "Get-WinEvent -FilterHashtable @{LogName='System'; Path='C:\\x.evtx'} -MaxEvents 5", C, CommandReasons.ParameterValue, false },
        { "Get-WinEvent -Path C:\\x.evtx -MaxEvents 5", C, CommandReasons.ParameterDenied, false },
        { "Get-WinEvent -ListLog *", R, null, false },
        { "Get-WinEvent -LogName * -MaxEvents 5", C, CommandReasons.ParameterValue, false },

        // Pipelines and shaping.
        { "Get-Service -Name Spooler | Select-Object -Property Name,Status", R, null, false },
        { "Get-Service | Where-Object Status -eq Running", R, null, false },
        { "Get-Service | Where-Object -Property Status -EQ -Value Running", R, null, false },
        { "Get-Service | Sort-Object -Property Name -Descending | Format-Table -AutoSize", R, null, false },
        { "Get-Process | Group-Object -Property Name -NoElement | Sort-Object Count -Descending | Select-Object -First 10", R, null, false },
        { "Get-HotFix | Sort-Object InstalledOn -Descending | Select-Object -First 5", R, null, false },
        { "Get-ChildItem C:\\Windows | Measure-Object -Property Length -Sum", R, null, false },
        { "Get-NetTCPConnection -State Listen | Select-Object LocalAddress,LocalPort,OwningProcess", R, null, false },
        { "Get-Process -Name svchost | Select-Object -ExpandProperty Id", R, null, false },
        { "Get-NetAdapter | Format-List *", R, null, false },
        { "Get-Process | Out-String -Width 200", R, null, false },
        { "Get-Process | Select-String svc", R, null, false },
        { "Get-Process | ConvertTo-Json -Depth 10", C, CommandReasons.ParameterValue, false },
        { "Get-ChildItem C:\\ | Out-File x.txt", C, CommandReasons.NotAllowed, false },
        { "Get-ChildItem C:\\ | Tee-Object -FilePath x", C, CommandReasons.NotAllowed, false },
        { "Get-ChildItem C:\\ | Export-Csv x.csv", C, CommandReasons.NotAllowed, false },
        { "Get-Process | ipconfig", C, CommandReasons.Pipeline, false },
        { "ipconfig /all | Select-String IPv4", R, null, false },

        // Other cmdlets and their rules.
        { "Get-Help Get-Process -Full", R, null, false },
        { "Get-Help Get-Process -Online", C, CommandReasons.ParameterDenied, false },
        { "Get-Command -Name Get-Process -Syntax", R, null, false },
        { "Get-Module -ListAvailable", R, null, false },
        { "Get-LocalUser", R, null, false },
        { "Get-MpComputerStatus", R, null, false },
        { "Get-PSDrive", R, null, false },
        { "Get-ComputerInfo -Property OsName,CsName", R, null, false },
        { "Get-Date -Format o", R, null, false },
        { "Get-NetIPConfiguration -Detailed", R, null, false },
        { "Get-NetAdapter -Name 'Ethernet ü'", R, null, false },
        { "Get-PnpDevice -PresentOnly -Status ERROR", R, null, false },
        { "Get-ScheduledTask -TaskPath '\\Microsoft\\Windows\\'", R, null, false },
        { "Get-Counter -Counter '\\Processor(_Total)\\% Processor Time' -SampleInterval 1 -MaxSamples 5", R, null, false },
        { "Get-Counter -Continuous", C, CommandReasons.ParameterDenied, false },
        { "Get-NetFirewallRule -PolicyStore ActiveStore", C, CommandReasons.ParameterDenied, false },
        { "Test-NetConnection example.com -Port 443", R, null, false },
        { "Test-NetConnection -ComputerName example.com -TraceRoute", R, null, false },
        { "Test-Connection example.com -Count 2", R, null, false },
        { "Test-Connection example.com -Source evil", C, CommandReasons.ParameterDenied, false },
        { "Resolve-DnsName example.com -Server 1.1.1.1", R, null, false },

        // Administrator reads (§6).
        { "Get-BitLockerVolume", R, null, true },
        { "Get-BitLockerVolume -MountPoint C:", R, null, true },
        { "Get-AppxPackage -AllUsers", R, null, true },
        { "Get-Process -IncludeUserName", R, null, true },
        { "Get-WindowsDriver -Online", R, null, true },
        { "Get-WindowsDriver -Path C:\\mount", C, CommandReasons.ParameterDenied, false },

        // Native tools: allowed and refused forms.
        { "ipconfig", R, null, false },
        { "ipconfig /all", R, null, false },
        { "ipconfig.exe /all", R, null, false },
        { "ipconfig /flushdns", C, CommandReasons.NativeArgument, false },
        { "ipconfig /release", C, CommandReasons.NativeArgument, false },
        { "netsh wlan show profiles", R, null, false },
        { "netsh interface ipv4 show config", R, null, false },
        { "netsh interface show interface", R, null, false },
        { "netsh advfirewall set allprofiles state off", C, CommandReasons.NativeArgument, false },
        { "netsh int ip reset", C, CommandReasons.NativeArgument, false },
        { "netsh -r server wlan show profiles", C, CommandReasons.NativeArgument, false },
        { "netsh", C, CommandReasons.NativeArgument, false },
        { "ping -n 4 8.8.8.8", R, null, false },
        { "ping 8.8.8.8", R, null, false },
        { "ping -n 4 -l 64 example.com", R, null, false },
        { "ping -t 8.8.8.8", C, CommandReasons.NativeArgument, false },
        { "ping -n 100 8.8.8.8", C, CommandReasons.NativeArgument, false },
        { "ping -n 0x4 example.com", C, CommandReasons.NativeArgument, false },
        { "tracert -d -h 20 example.com", R, null, false },
        { "nslookup example.com", R, null, false },
        { "nslookup -type=mx example.com", R, null, false },
        { "nslookup -type=mx example.com 1.1.1.1", R, null, false },
        { "nslookup", C, CommandReasons.NativeArgument, false },
        { "nslookup - 1.1.1.1", C, CommandReasons.NativeArgument, false },
        { "arp -a", R, null, false },
        { "arp -d *", C, CommandReasons.NativeArgument, false },
        { "route print", R, null, false },
        { "route -f", C, CommandReasons.NativeArgument, false },
        { "route delete 0.0.0.0", C, CommandReasons.NativeArgument, false },
        { "getmac /v /fo csv", R, null, false },
        { "netstat -ano", R, null, false },
        { "netstat -b", R, null, true },
        { "netstat -ano 5", C, CommandReasons.NativeArgument, false },
        { "driverquery /v /fo csv", R, null, false },
        { "pnputil /enum-drivers", R, null, false },
        { "pnputil /enum-devices /problem", R, null, false },
        { "pnputil /delete-driver oem1.inf", C, CommandReasons.NativeArgument, false },
        { "systeminfo", R, null, false },
        { "systeminfo /s server", C, CommandReasons.NativeArgument, false },
        { "tasklist /svc", R, null, false },
        { "sc.exe query wuauserv", R, null, false },
        { "sc.exe qc wuauserv", R, null, false },
        { "sc.exe stop wuauserv", C, CommandReasons.NativeArgument, false },
        { "schtasks /query /fo csv /v", R, null, false },
        { "schtasks /create /tn x /tr calc", C, CommandReasons.NativeArgument, false },
        { "powercfg /list", R, null, false },
        { "powercfg /requests", R, null, true },
        { "powercfg /batteryreport", C, CommandReasons.NativeArgument, false },
        { "powercfg /setactive SCHEME_MAX", C, CommandReasons.NativeArgument, false },
        { "dism /online /get-features", R, null, true },
        { "dism /online /cleanup-image /checkhealth", R, null, true },
        { "dism /online /cleanup-image /restorehealth", C, CommandReasons.NativeArgument, false },
        { "sfc /verifyonly", R, null, true },
        { "sfc /scannow", C, CommandReasons.NativeArgument, false },
        { "wevtutil qe System /c:20 /rd:true /f:text", R, null, false },
        { "wevtutil qe Security /c:5", R, null, true },
        { "wevtutil el", R, null, false },
        { "wevtutil qe System /rd:true", C, CommandReasons.MissingParameter, false },
        { "wevtutil cl System", C, CommandReasons.NativeArgument, false },
        { "fsutil fsinfo drives", R, null, false },
        { "fsutil dirty query C:", R, null, true },
        { "fsutil dirty set C:", C, CommandReasons.NativeArgument, false },
        { "bcdedit /enum all", R, null, true },
        { "bcdedit /enum '{current}'", R, null, true },
        { "bcdedit /set '{current}' safeboot minimal", C, CommandReasons.NativeArgument, false },
        { "reg query HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run", R, null, false },
        { "reg query \"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\" /v ProductName", R, null, false },
        { "reg add HKCU\\x /v y /d z", C, CommandReasons.NativeArgument, false },
        { "whoami /all", R, null, false },
        { "where.exe ping", R, null, false },
        { "chkdsk C:", R, null, true },
        { "chkdsk C: /f", C, CommandReasons.NativeArgument, false },
        { "manage-bde -status", R, null, true },
        { "vssadmin list shadows", R, null, true },
        { "vssadmin delete shadows /all", C, CommandReasons.NativeArgument, false },
        { "w32tm /query /status", R, null, false },
        { "w32tm /resync", C, CommandReasons.NativeArgument, false },
        { "gpresult /r", R, null, false },
        { "gpresult /h report.html", C, CommandReasons.NativeArgument, false },
        { "tzutil /g", R, null, false },
        { "nvidia-smi -q", R, null, false },
        { "nvidia-smi --query-gpu=name,temperature.gpu --format=csv", R, null, false },
        { "nvidia-smi -pl 100", C, CommandReasons.NativeArgument, false },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Classifies(string text, string verdict, string? reason, bool admin)
    {
        var c = Classify(text);
        Assert.True(Name(c.Verdict) == verdict && c.Reason == reason,
            $"{text} → {Name(c.Verdict)} {c.Reason} ({c.Detail}); expected {verdict} {reason}");
        Assert.Equal(admin, c.NeedsAdmin);
        Assert.Equal(c.Verdict == CommandVerdict.ReadOnly, c.Spec is not null);
    }

    private static string Name(CommandVerdict v) => v switch
    {
        CommandVerdict.ReadOnly => R,
        CommandVerdict.Change => C,
        _ => B,
    };

    [Fact]
    public void EveryCapturedFixtureIsClassifiedWithoutAnInternalError()
    {
        foreach (var text in AllFixtures.Keys)
        {
            var c = Classify(text);
            Assert.True(c.Reason != CommandReasons.Internal, text);
        }
    }

    // ---- Specs: exactly what runs.

    private static SpecElement Single(string text)
    {
        var c = Classify(text);
        Assert.Equal(CommandVerdict.ReadOnly, c.Verdict);
        return Assert.Single(Assert.Single(c.Spec!.Statements).Pipeline);
    }

    private static JsonNode? Value(SpecElement e, string name) => Assert.Single(e.Parameters, p => p.Name == name).Value;

    [Fact]
    public void PositionalAndPrefixedArgumentsBindToFullNames()
    {
        var e = Single("Get-Process svchost");
        Assert.Equal("Get-Process", e.Name);
        Assert.Equal("Microsoft.PowerShell.Management", e.Module);
        Assert.Equal("svchost", Value(e, "Name")!.GetValue<string>());

        e = Single("Get-ChildItem -Path C:\\ -Directory -Rec -Depth 1");
        Assert.Null(Value(e, "Recurse"));
        Assert.Null(Value(e, "Directory"));
        Assert.Equal(1, Value(e, "Depth")!.GetValue<long>());

        e = Single("Get-ChildItem -ea SilentlyContinue C:\\");
        Assert.Equal("SilentlyContinue", Value(e, "ErrorAction")!.GetValue<string>());
        Assert.Equal("C:\\", Value(e, "Path")!.GetValue<string>());

        e = Single("Get-ChildItem -Recurse:$false C:\\");
        Assert.False(Value(e, "Recurse")!.GetValue<bool>());
    }

    [Fact]
    public void AliasesResolveThroughThe51Table()
    {
        Assert.Equal("Get-ChildItem", Single("gci C:\\Windows").Name);
        var where = Single("where ping");
        Assert.Equal("Where-Object", where.Name);
        Assert.Equal("ping", Value(where, "Property")!.GetValue<string>());

        var sc = Classify("sc query wuauserv");
        Assert.Equal("Set-Content", sc.Detail);
        Assert.Equal(["Set-Content"], sc.Commands);
        var curl = Classify("curl https://example.com");
        Assert.Equal(CommandVerdict.Blocked, curl.Verdict);
        var rm = Classify("rm C:\\x");
        Assert.Equal("Remove-Item", rm.Detail);
        Assert.Equal("Invoke-WebRequest", CommandManifest.Default.Aliases["curl"]);
        Assert.Equal("Invoke-WebRequest", CommandManifest.Default.Aliases["wget"]);
        Assert.Equal("Set-Content", CommandManifest.Default.Aliases["sc"]);
        Assert.Equal("Where-Object", CommandManifest.Default.Aliases["where"]);
    }

    [Fact]
    public void DeniedParametersAreFoundThroughPrefixesAndAliases()
    {
        Assert.Equal("ComputerName", Classify("Get-CimInstance -Comp server1 -ClassName Win32_BIOS").Detail);
        Assert.Equal("ComputerName", Classify("Get-CimInstance -cn server1 Win32_BIOS").Detail);
        Assert.Equal("OutVariable", Classify("Get-ChildItem -ov x").Detail);
    }

    [Fact]
    public void WhereObjectSimplifiedSyntaxBindsPropertyOperatorAndValue()
    {
        var c = Classify("Get-Service | Where-Object Status -eq Running");
        var where = c.Spec!.Statements[0].Pipeline[1];
        Assert.Equal("Status", Value(where, "Property")!.GetValue<string>());
        Assert.Null(Value(where, "EQ"));
        Assert.Equal("Running", Value(where, "Value")!.GetValue<string>());
    }

    [Fact]
    public void RemainingArgumentsBecomeOneArray()
    {
        var e = Single("Write-Output a b c");
        Assert.Equal(["a", "b", "c"], Value(e, "InputObject")!.AsArray().Select(x => x!.GetValue<string>()));
    }

    [Fact]
    public void NativeToolsRunFromSystem32WithAnExactArgv()
    {
        var e = Single("ipconfig /all");
        Assert.Equal(SpecKinds.Native, e.Kind);
        Assert.Equal("ipconfig.exe", e.Name);
        Assert.Equal(@"C:\Windows\System32\ipconfig.exe", e.Path);
        Assert.Equal(["/all"], e.Argv!);
        Assert.Empty(e.Parameters);

        Assert.Equal(["-ano"], Single("netstat -ano").Argv!);
        Assert.Equal(["-type=mx", "example.com"], Single("nslookup -type=mx example.com").Argv!);
        Assert.Equal(["--query-gpu=name,temperature.gpu", "--format=csv"], Single("nvidia-smi --query-gpu=name,temperature.gpu --format=csv").Argv!);
        Assert.Equal(["query", "wuauserv"], Single("sc.exe query wuauserv").Argv!);
        Assert.Equal(["/enum", "{current}"], Single("bcdedit /enum '{current}'").Argv!);
        Assert.Equal("where.exe", Single("where.exe ping").Name);
    }

    [Fact]
    public void MergeErrorsIsKeptAndNativeOutputCanBeShaped()
    {
        var c = Classify("ipconfig.exe /all 2>&1");
        Assert.True(c.Spec!.Statements[0].MergeErrors);
        c = Classify("ipconfig /all | Select-String IPv4");
        Assert.Equal([SpecKinds.Native, SpecKinds.Cmdlet], c.Spec!.Statements[0].Pipeline.Select(p => p.Kind));
        Assert.Equal(["ipconfig.exe", "Select-String"], c.Commands);
    }

    [Fact]
    public void HostEvaluatedConstantsBecomeLiterals()
    {
        Assert.Equal(4, Value(Single("Get-Process -Id (2 + 2)"), "Id")!.GetValue<long>());
        Assert.Equal(16, Value(Single("Get-Process -Id 0x10"), "Id")!.GetValue<long>());
        Assert.Equal(1024, Value(Single("Get-Process -Id 1kb"), "Id")!.GetValue<long>());
        Assert.Equal([1L, 2L, 3L], Value(Single("Get-Process -Id (1..3)"), "Id")!.AsArray().Select(x => x!.GetValue<long>()));
        Assert.Equal(4, Value(Single("Get-Process -Id ([int]'4')"), "Id")!.GetValue<long>());
        Assert.Equal("x2", Value(Single("Get-Process -Name \"x$(1+1)\""), "Name")!.GetValue<string>());
        Assert.Equal("aWindows_NTb", Value(Single("Get-Process -Name \"a${env:OS}b\""), "Name")!.GetValue<string>());
        Assert.Equal(@"C:\Windows\System32", Value(Single("Get-ChildItem \"$env:SystemRoot\\System32\""), "Path")!.GetValue<string>());
        Assert.Equal("svchost", Value(Single("Get-Process -Name ('svc' + 'host')"), "Name")!.GetValue<string>());
        Assert.Equal("A", Value(Single("Get-Process -Name ([char]65)"), "Name")!.GetValue<string>());
        Assert.Equal("a-5", Value(Single("Write-Output ('{0}-{1}' -f 'a', 5)"), "InputObject")!.AsArray().Single()!.GetValue<string>());
        Assert.Equal("a,b", Value(Single("Write-Output ('a','b' -join ',')"), "InputObject")!.AsArray().Single()!.GetValue<string>());
        Assert.Equal(50, Value(Single("Get-WinEvent -LogName System -MaxEvents (10 * 5)"), "MaxEvents")!.GetValue<long>());

        var round = Single("[math]::Round(3.7)");
        Assert.Equal("Write-Output", round.Name);
        Assert.Equal(4.0, Value(round, "InputObject")!.GetValue<double>());
        Assert.Equal(2, Single("1 + 1").Parameters[0].Value!.GetValue<long>());

        DateTimeOffset Date(JsonNode? v) => DateTimeOffset.Parse(v!["$datetime"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(Now.AddHours(-3), Date(Value(Single("Get-Date -Date (Get-Date).AddHours(-3)"), "Date")));
        Assert.Equal(Now.AddDays(-1), Date(Value(Single("Get-Date -Date ([datetime]::Now.AddDays(-1))"), "Date")));
        Assert.Equal(new DateTimeOffset(Now.Date, Now.Offset), Date(Value(Single("Get-Date -Date ([datetime]::Today)"), "Date")));

        var events = Single("Get-WinEvent -FilterHashtable @{LogName='System'; Level=2; StartTime=(Get-Date).AddDays(-1)} -MaxEvents 50");
        var table = Value(events, "FilterHashtable")!.AsObject();
        Assert.Equal("System", table["LogName"]!.GetValue<string>());
        Assert.Equal(2, table["Level"]!.GetValue<long>());
        Assert.Equal(Now.AddDays(-1), Date(table["StartTime"]));
    }

    [Fact]
    public void SecretCarryingObjectsGetAForcedProjection()
    {
        var c = Classify("Get-BitLockerVolume");
        var pipeline = c.Spec!.Statements[0].Pipeline;
        Assert.Equal(["Get-BitLockerVolume", "Select-Object"], pipeline.Select(p => p.Name));
        var props = pipeline[1].Parameters.Single(p => p.Name == "Property").Value!.AsArray().Select(x => x!.GetValue<string>()).ToList();
        Assert.DoesNotContain("KeyProtector", props);
        Assert.Contains("ProtectionStatus", props);

        c = Classify("Get-CimInstance -ClassName Win32_Process -Property Name,ProcessId");
        pipeline = c.Spec!.Statements[0].Pipeline;
        Assert.Equal(["Get-CimInstance", "Select-Object"], pipeline.Select(p => p.Name));
        Assert.Equal(["Name", "ProcessId"], pipeline[1].Parameters[0].Value!.AsArray().Select(x => x!.GetValue<string>()));
    }

    [Fact]
    public void ExpressionsAtThePipelineHeadBecomeWriteOutput()
    {
        var c = Classify("\"a\" | Select-String a");
        Assert.Equal(["Write-Output", "Select-String"], c.Spec!.Statements[0].Pipeline.Select(p => p.Name));
        // Positional Write-Output arguments bind to its remaining-arguments parameter: an array.
        Assert.Equal("hello", Single("Write-Output @'\nhello\n'@").Parameters[0].Value!.AsArray().Single()!.GetValue<string>());
    }

    [Fact]
    public void SeveralStatementsRunInOrder()
    {
        var c = Classify("Get-Date\nGet-TimeZone");
        Assert.Equal(["Get-Date", "Get-TimeZone"], c.Spec!.Statements.Select(s => s.Pipeline[0].Name));
    }

    // ---- Characters (Blocked), offered, unknown nodes, parser failures.

    [Theory]
    [InlineData("Get-Process\u202E")]   // right-to-left override
    [InlineData("Get-Process\u200B")]   // zero-width space
    [InlineData("Get-Process\u0007")]   // bell
    [InlineData("Get-Process\u2028")]   // line separator
    [InlineData("Get-Process\uFEFF")]   // zero-width no-break space
    public void ControlAndFormatCharactersAreBlocked(string text)
    {
        var c = ClassifyJson(text, Root(Pipe(Cmd("Get-Process"))));
        Assert.Equal(CommandVerdict.Blocked, c.Verdict);
        Assert.Equal(CommandReasons.ForbiddenCharacter, c.Reason);
    }

    [Fact]
    public void UnpairedSurrogatesAreBlocked()
    {
        // Not theory data: xunit's serialization would replace a lone surrogate with U+FFFD.
        var c = ClassifyJson("Get-Process" + '\uD800', Root(Pipe(Cmd("Get-Process"))));
        Assert.Equal((CommandVerdict.Blocked, CommandReasons.ForbiddenCharacter), (c.Verdict, c.Reason));
    }

    [Fact]
    public void APrefixOfSeveralParametersIsAmbiguous()
    {
        // -De: Depth and Debug (and -D alone is the exact alias of -Directory, which wins).
        Assert.Equal(CommandReasons.AmbiguousParameter, ClassifyJson("Get-ChildItem -De 1", Root(Pipe(Cmd("Get-ChildItem", Param("De"), Word("1"))))).Reason);
    }

    [Fact]
    public void TabsNewlinesAndLettersOfAnyScriptAreFine()
    {
        Assert.Equal(CommandVerdict.ReadOnly, ClassifyJson("Get-Process\t\r\n", Root(Pipe(Cmd("Get-Process")))).Verdict);
        Assert.Equal(CommandVerdict.ReadOnly, Classify("Get-NetAdapter -Name 'Ethernet ü'").Verdict);
    }

    [Fact]
    public void BestFitSlashesAndQuotesAreRefusedInNativeArguments()
    {
        var c = ClassifyJson("ping x", Root(Pipe(Cmd("ping", Word("\uFF3C\uFF3Cevil")))));
        Assert.Equal(CommandReasons.NativeArgument, c.Reason);
    }

    [Fact]
    public void CommandsNotOfferedOnThisPc_AreBlockedNotOffered_NeverChanges()
    {
        // Not a change: no plan or approval can run a command this PC doesn't offer.
        var offered = new HashSet<string>(["Get-Process", "Select-Object"], StringComparer.OrdinalIgnoreCase);
        Assert.Equal(CommandVerdict.ReadOnly, Classify("Get-Process", offered).Verdict);
        var c = Classify("Get-Service -Name Spooler | Select-Object -Property Name,Status", offered);
        Assert.Equal((CommandVerdict.Blocked, CommandReasons.NotOffered, "Get-Service"), (c.Verdict, c.Reason, c.Detail));
        c = Classify("ipconfig /all", offered);
        Assert.Equal((CommandVerdict.Blocked, CommandReasons.NotOffered, "ipconfig.exe"), (c.Verdict, c.Reason, c.Detail));
        // The forced projection needs Select-Object too.
        c = Classify("Get-BitLockerVolume", new HashSet<string>(["Get-BitLockerVolume"]));
        Assert.Equal((CommandVerdict.Blocked, CommandReasons.NotOffered, "Select-Object"), (c.Verdict, c.Reason, c.Detail));
        // On the allowlist but missing from the manifest's PC (Windows Home has no AppLocker module).
        c = ClassifyJson("Get-AppLockerPolicy -Effective", Root(Pipe(Cmd("Get-AppLockerPolicy", Param("Effective")))));
        Assert.Equal((CommandVerdict.Blocked, CommandReasons.NotOffered, "Get-AppLockerPolicy"), (c.Verdict, c.Reason, c.Detail));
    }

    [Fact]
    public void UnknownNodesAndUnreadableParsesFailClosed()
    {
        var c = ClassifyJson("Get-Process x", Root(Pipe(Cmd("Get-Process", "{\"t\":\"somethingNew\"}"))));
        Assert.Equal((CommandVerdict.Change, CommandReasons.UnknownNode), (c.Verdict, c.Reason));
        c = ClassifyJson("Get-Process", Root("{\"t\":\"unknown\",\"kind\":\"limit\"}"));
        Assert.Equal(CommandReasons.UnknownNode, c.Reason);
        c = new CommandClassifier().Classify("Get-Process", PsParse.Unavailable, Context());
        Assert.Equal((CommandVerdict.Change, CommandReasons.ParserUnavailable), (c.Verdict, c.Reason));
        c = new CommandClassifier().Classify("Get-Process", PsParse.FromJson("{\"v\":1}"), Context());
        Assert.Equal(CommandReasons.ParserUnavailable, c.Reason);
        var truncated = Root(Pipe(Cmd("Get-Process"))).Replace("\"truncated\":false", "\"truncated\":true", StringComparison.Ordinal);
        Assert.Equal(CommandReasons.TooLarge, ClassifyJson("Get-Process", truncated).Reason);
        Assert.Equal(CommandReasons.Empty, ClassifyAs("   ", "Get-Process").Reason);
        Assert.Equal(CommandReasons.TooLarge, ClassifyAs(new string('a', CommandClassifier.MaxTextLength + 1), "Get-Process").Reason);
    }

    private static Classification ClassifyAs(string text, string fixture) =>
        new CommandClassifier().Classify(text, Parse(fixture), Context());

    [Fact]
    public void TheHelperGetsTheSameAnswerFromTheSameCode()
    {
        // The helper re-classifies with the same Engine code and manifest: same text and parse, same spec bytes.
        foreach (var text in new[] { "Get-WinEvent -LogName Security -MaxEvents 5", "dism /online /get-features", "Get-BitLockerVolume" })
        {
            var host = Classify(text);
            var helper = new CommandClassifier().Classify(text, Parse(text), Context());
            Assert.Equal(JsonSerializer.Serialize(host.Spec, JsonSerializerOptions.Web), JsonSerializer.Serialize(helper.Spec, JsonSerializerOptions.Web));
            Assert.True(helper.NeedsAdmin);
        }
    }

    [Fact]
    public void ClassificationAndSpecSerializeCamelCase()
    {
        var c = Classify("ipconfig /all | Select-String IPv4");
        var json = JsonSerializer.Serialize(c, JsonSerializerOptions.Web);
        Assert.Contains("\"verdict\":\"readOnly\"", json, StringComparison.Ordinal);
        Assert.Contains("\"kind\":\"native\"", json, StringComparison.Ordinal);
        Assert.Contains("\"argv\":[\"/all\"]", json, StringComparison.Ordinal);
        Assert.Contains("\"mergeErrors\":false", json, StringComparison.Ordinal);
        Assert.Contains("\"needsAdmin\":false", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"module\":null", json, StringComparison.Ordinal);
        var run = JsonSerializer.Serialize(new CommandRunResult(CommandRunState.TimedOut, null, "", false, null), JsonSerializerOptions.Web);
        Assert.Contains("\"state\":\"timed_out\"", run, StringComparison.Ordinal);
    }

    [Fact]
    public void PatternsAndComparisonValuesMayStartWithTwoBackslashes()
    {
        // Exempt: Select-String -Pattern (named or positional) and the simple Where-Object comparison value.
        var c = ClassifyJson("Get-Process | Select-String -Pattern '\\\\d'", Root(Pipe(Cmd("Get-Process"), Cmd("Select-String", Param("Pattern"), Quoted(@"\\d")))));
        Assert.Equal(CommandVerdict.ReadOnly, c.Verdict);
        Assert.Equal(@"\\d", c.Spec!.Statements[0].Pipeline[1].Parameters.Single(p => p.Name == "Pattern").Value!.GetValue<string>());
        c = ClassifyJson("Get-Process | Select-String '\\\\server'", Root(Pipe(Cmd("Get-Process"), Cmd("Select-String", Quoted(@"\\server")))));
        Assert.Equal(CommandVerdict.ReadOnly, c.Verdict);
        c = ClassifyJson("Get-Service | Where-Object Name -Match '\\\\x'", Root(Pipe(Cmd("Get-Service"), Cmd("Where-Object", Word("Name"), Param("Match"), Quoted(@"\\x")))));
        Assert.Equal(CommandVerdict.ReadOnly, c.Verdict);
        c = ClassifyJson("Get-Service | Where-Object -Property Name -NotLike -Value '//x*'", Root(Pipe(Cmd("Get-Service"), Cmd("Where-Object", Param("Property"), Word("Name"), Param("NotLike"), Param("Value"), Quoted("//x*")))));
        Assert.Equal(CommandVerdict.ReadOnly, c.Verdict);

        // Not exempt: a path, a property name, any other command, native arguments.
        c = ClassifyJson("Select-String -Path '\\\\server\\x' -Pattern 'a'", Root(Pipe(Cmd("Select-String", Param("Path"), Quoted(@"\\server\x"), Param("Pattern"), Quoted("a")))));
        Assert.Equal((CommandVerdict.Blocked, CommandReasons.UncPath), (c.Verdict, c.Reason));
        c = ClassifyJson("Select-String 'a' '\\\\server\\x'", Root(Pipe(Cmd("Select-String", Quoted("a"), Quoted(@"\\server\x")))));
        Assert.Equal((CommandVerdict.Blocked, CommandReasons.UncPath), (c.Verdict, c.Reason));
        c = ClassifyJson("Get-Service | Where-Object -Property '\\\\x' -EQ -Value a", Root(Pipe(Cmd("Get-Service"), Cmd("Where-Object", Param("Property"), Quoted(@"\\x"), Param("EQ"), Param("Value"), Word("a")))));
        Assert.Equal((CommandVerdict.Blocked, CommandReasons.UncPath), (c.Verdict, c.Reason));
        c = ClassifyJson("Get-Process -Name '\\\\x'", Root(Pipe(Cmd("Get-Process", Param("Name"), Quoted(@"\\x")))));
        Assert.Equal((CommandVerdict.Blocked, CommandReasons.UncPath), (c.Verdict, c.Reason));
        c = ClassifyJson("where.exe '\\\\d'", Root(Pipe(Cmd("where.exe", Quoted(@"\\d")))));
        Assert.Equal((CommandVerdict.Blocked, CommandReasons.UncPath), (c.Verdict, c.Reason));
    }

    [Theory]
    [InlineData(@"\\server\share", true)]
    [InlineData(@"//server/share", true)]
    [InlineData(@"\\?\C:\x", true)]
    [InlineData(@"\\.\PhysicalDrive0", true)]
    [InlineData(@"/\server\share", true)]
    [InlineData(@"FileSystem::\\server\x", true)]
    [InlineData(@"/verifyfile=\\server\x", true)]
    [InlineData(@"\??\UNC\server\x", true)]
    [InlineData(@"http://example.com", true)]
    [InlineData(@"C:\Windows\System32", false)]
    [InlineData(@"\Microsoft\Windows\", false)]
    [InlineData(@"a\\b", false)]
    [InlineData(@"..\x", false)]
    public void UncDetection(string s, bool unc) => Assert.Equal(unc, CommandClassifier.LooksUnc(s));
}
