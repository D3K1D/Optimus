using OptimizationTool.Engine.Commands;
using static OptimizationTool.Tests.Commands.CommandTestKit;

namespace OptimizationTool.Tests.Commands;

/// <summary>
/// The §21 end-review fixes, section A (free read-only commands), on captured 5.1 parses (parse only; nothing runs).
/// Each case names its item.
/// </summary>
public class ReviewAClassifierTests
{
    private const string R = "readOnly", C = "change", B = "blocked";

    /// <summary>text, verdict, reason (null on read-only), needs admin.</summary>
    public static TheoryData<string, string, string?, bool> PipelineCases => new()
    {
        // A1: a value bound from the pipeline is checked as if written.
        { @"'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon' | Get-ItemProperty | Select-Object -ExpandProperty DefaultPassword", C, CommandReasons.Secret, false },
        { @"'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' | Get-ItemProperty -Name DigitalProductId", C, CommandReasons.Secret, false },
        { @"'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' | Get-ItemProperty", C, CommandReasons.Secret, false },
        { @"'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\RunMRU' | Get-ItemProperty", C, CommandReasons.Registry, false },
        { "'Env:' | Get-ChildItem", C, CommandReasons.Path, false },
        { @"'Cert:\CurrentUser\My' | Get-ChildItem", R, null, false }, // the same as written: Cert: reads are allowed
        { @"Write-Output 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon' | Get-Item", C, CommandReasons.Secret, false },
        { "'System' | Get-WinEvent -MaxEvents 5", R, null, false },
        // A1: items whose own path was checked pass on the same items; anything else into a guarded parameter is refused.
        { @"Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall' | Get-ItemProperty", R, null, false },
        { @"Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall' | Sort-Object -Property Name | Get-ItemProperty", R, null, false },
        { @"Get-Item C:\Windows\INF\setupapi.dev.log | Get-Content -Tail 5", R, null, false },
        { @"Get-ChildItem C:\Users -Recurse -Depth 2 | Get-Content -Tail 5", C, CommandReasons.ParameterValue, false },
        { @"Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -Name ProductName | Get-ItemProperty", C, CommandReasons.Pipeline, false },
        { @"Get-ItemPropertyValue 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -Name ProductName | Get-Item", C, CommandReasons.Pipeline, false },
        { @"Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall' | Select-Object -ExpandProperty PSParentPath | Get-ItemProperty", C, CommandReasons.Pipeline, false },
        { @"Get-ChildItem C:\Windows\Logs | Get-WinEvent -MaxEvents 5", C, CommandReasons.Pipeline, false },
        { "Get-Process | Get-ChildItem", C, CommandReasons.Pipeline, false },
        { "ipconfig /all | Get-Item", C, CommandReasons.Pipeline, false },
        // A1: object pipes into parameters nothing guards still work.
        { "Get-ScheduledTask | Get-ScheduledTaskInfo", R, null, false },
        { "Get-PnpDevice -PresentOnly | Get-PnpDeviceProperty", R, null, false },

        // A2: Select-String never after file or registry items.
        { @"Get-ChildItem C:\Users\*\AppData\Roaming\Microsoft\Windows\PowerShell\PSReadLine | Select-String -Pattern .", C, CommandReasons.Pipeline, false },
        { @"Get-ChildItem C:\Users -Recurse -Depth 3 -Filter *.txt | Group-Object -Property Extension | Select-Object -ExpandProperty Group | Select-String -Pattern .", C, CommandReasons.Pipeline, false },
        { @"Get-Item C:\Windows\System32\drivers\etc\hosts | Select-String -Pattern .", C, CommandReasons.Pipeline, false },
        { "Get-Process | Out-String -Stream | Select-String svchost", R, null, false },
        { "ipconfig /all | Select-String IPv4", R, null, false },
        { @"Get-Content C:\Windows\Logs\CBS\CBS.log -Tail 50 | Select-String error", R, null, false },
        { @"Get-ChildItem C:\Windows -Name | Select-String log", R, null, false },

        // A3: a secret property's value without its label.
        { "Get-PhysicalDisk | Select-Object -ExpandProperty SerialNumber", C, CommandReasons.Secret, false },
        { "Get-CimInstance -ClassName Win32_BIOS | Select-Object -ExpandProperty SerialNumber", C, CommandReasons.Secret, false },
        { "Get-PhysicalDisk | Format-Wide -Property SerialNumber", C, CommandReasons.Secret, false },
        { "Get-PhysicalDisk | Format-Table -Property SerialNumber -HideTableHeaders", C, CommandReasons.ParameterDenied, false },
        { "Get-PhysicalDisk | Group-Object -Property SerialNumber", C, CommandReasons.Secret, false },
        { @"Get-ChildItem C:\ | Format-Wide", C, CommandReasons.MissingParameter, false },
        { "Get-PhysicalDisk | Select-Object -ExpandProperty Serial*", C, CommandReasons.ParameterValue, false },
        { "Get-PhysicalDisk | Select-Object -ExpandProperty FriendlyName", R, null, false },
        { "Get-CimInstance -ClassName Win32_BIOS | ConvertTo-Json", R, null, false }, // labelled: the output filter masks it

        // A4: netsh wlan show profile(s) takes name= and interface= only.
        { "netsh wlan show profile Home clear", C, CommandReasons.Secret, false },
        { "netsh wlan show profile name=Home k=clear", C, CommandReasons.Secret, false },
        { "netsh wlan show profiles", R, null, false },
        { "netsh wlan show profile name=Home interface=Wi-Fi", R, null, false },

        // A6: the classic "Windows PowerShell" log, its provider and every other PowerShell log.
        { "Get-WinEvent -LogName 'Windows PowerShell' -MaxEvents 5", C, CommandReasons.Secret, false },
        { "Get-WinEvent -ProviderName PowerShell -MaxEvents 5", C, CommandReasons.Secret, false },
        { "Get-WinEvent -FilterHashtable @{LogName='Windows PowerShell'; Id=800} -MaxEvents 5", C, CommandReasons.Secret, false },
        { "wevtutil qe \"Windows PowerShell\" /c:5", C, CommandReasons.Secret, false },
        { "Get-WinEvent -LogName 'Microsoft-Windows-PowerShell/Admin' -MaxEvents 5", C, CommandReasons.Secret, false },

        // A7: -CacheOnly reads the DNS cache.
        { "Resolve-DnsName example.com -CacheOnly", C, CommandReasons.ParameterDenied, false },
        { "Resolve-DnsName example.com", R, null, false },

        // A8: Get-Command and Get-Help take names, not paths to scripts.
        { @"Get-Command -Name C:\scripts\backup.ps1", C, CommandReasons.Path, false },
        { @"Get-Command -Name .\backup.ps1", C, CommandReasons.Path, false },
        { @"Get-Help -Name C:\scripts\backup.ps1", C, CommandReasons.Path, false },
        { "Get-Command -Name backup.ps1", C, CommandReasons.Path, false },
        { "Get-Command backup.ps1", C, CommandReasons.ParameterDenied, false }, // positional: bound to ArgumentList, refused already
        { "Get-Command -Name *.ps*", C, CommandReasons.Path, false },
        { @"'C:\scripts\backup.ps1' | Get-Command", C, CommandReasons.Path, false },
        { @"Get-Command -Module C:\x\m.psm1", C, CommandReasons.Path, false },
        { @"Get-Command -Name Microsoft.PowerShell.Management\Get-ChildItem", R, null, false },
        { "Get-Command -Name Get-Process", R, null, false },

        // A9: the researcher's end-of-round answers.
        { "Get-SmbConnection", R, null, true },
        { "Get-ComputerRestorePoint", R, null, true },
        { "Get-ComputerRestorePoint -LastStatus", R, null, true },
        { "Get-Counter", C, CommandReasons.MissingParameter, false },
        { "Get-Counter -ListSet Processor", R, null, false },
        { @"'\Processor(_Total)\% Processor Time' | Get-Counter", R, null, false },
        { "fsutil fsinfo volumeinfo C:", R, null, true },
        { "fsutil volume diskfree C:", R, null, true },
        { "fsutil 8dot3name query C:", R, null, true },
        { "fsutil fsinfo drives", R, null, false },
        { "fsutil behavior query disabledeletenotify", R, null, false },
    };

    [Theory]
    [MemberData(nameof(PipelineCases))]
    public void Classifies(string text, string verdict, string? reason, bool admin)
    {
        var c = Classify(text);
        Assert.True(Name(c.Verdict) == verdict && c.Reason == reason,
            $"{text} → {Name(c.Verdict)} {c.Reason} ({c.Detail}); expected {verdict} {reason}");
        Assert.Equal(admin, c.NeedsAdmin);
        Assert.Equal(c.Verdict == CommandVerdict.ReadOnly, c.Spec is not null);
    }

    [Fact]
    public void A1_a_piped_constant_is_not_written_into_the_spec()
    {
        // The value still arrives through the pipeline; the check only probed it.
        var c = Classify("'System' | Get-WinEvent -MaxEvents 5");
        var winEvent = c.Spec!.Statements[0].Pipeline[1];
        Assert.Equal("Get-WinEvent", winEvent.Name);
        Assert.DoesNotContain(winEvent.Parameters, p => p.Name == "LogName");
    }

    [Fact]
    public void A1_hand_written_parse_a_bare_pipe_into_a_registry_read_is_checked()
    {
        // The same as the first case, from a hand-written parse (no captured fixture needed).
        var ast = Root("{\"t\":\"pipeline\",\"elements\":[{\"t\":\"expression\",\"expr\":" + Quoted(@"HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon")
            + ",\"redirections\":[]}," + Cmd("Get-ItemProperty") + "]}");
        var c = ClassifyJson("'…' | Get-ItemProperty", ast);
        Assert.Equal(CommandVerdict.Change, c.Verdict);
        Assert.Equal(CommandReasons.Secret, c.Reason);
    }

    /// <summary>Get-PhysicalDisk | ConvertTo-Csv followed by <paramref name="args"/> (hand-written parse, no fixture needed).</summary>
    private static Classification Csv(params string[] args) =>
        ClassifyJson("Get-PhysicalDisk | ConvertTo-Csv …", Root(Pipe(Cmd("Get-PhysicalDisk"), Cmd("ConvertTo-Csv", args))));

    private static string DoubleQuoted(string value) =>
        "{\"t\":\"string\",\"kind\":\"DoubleQuoted\",\"value\":" + System.Text.Json.JsonSerializer.Serialize(value) + "}";

    [Fact]
    public void Final_S_item_8_ConvertTo_Csv_takes_only_the_delimiters_the_output_filter_reads()
    {
        // A space (or any delimiter the filter can't read) would let a serial number through unmasked: refused.
        foreach (var refused in new[] { " ", "\"", "x", "\n", "::" })
        {
            var c = Csv(Param("NoTypeInformation"), Param("Delimiter"), Quoted(refused));
            Assert.True((CommandVerdict.Change, CommandReasons.ParameterValue) == (c.Verdict, c.Reason), $"'{refused}' → {c.Verdict} {c.Reason}");
        }
        // -UseCulture's delimiter is the user's own list separator, which the classifier can't see: refused.
        Assert.Equal(CommandVerdict.Change, Csv(Param("UseCulture")).Verdict);
        // The ones it reads: comma, semicolon, tab, bar; and none at all.
        foreach (var ok in new[] { Quoted(","), Quoted(";"), DoubleQuoted("\t"), Quoted("|") })
            Assert.Equal(CommandVerdict.ReadOnly, Csv(Param("NoTypeInformation"), Param("Delimiter"), ok).Verdict);
        Assert.Equal(CommandVerdict.ReadOnly, Csv(Param("NoTypeInformation")).Verdict);
    }

    private static string Name(CommandVerdict v) => v switch
    {
        CommandVerdict.ReadOnly => R,
        CommandVerdict.Change => C,
        _ => B,
    };
}
