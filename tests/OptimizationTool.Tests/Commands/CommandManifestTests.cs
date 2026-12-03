using System.Text.RegularExpressions;
using OptimizationTool.Engine.Commands;
using static OptimizationTool.Tests.Commands.CommandTestKit;

namespace OptimizationTool.Tests.Commands;

/// <summary>
/// The manifest's three sources agree: the researcher's tables (readonly-commands.md §2a/§2b, transcribed below), the hand
/// rules (<c>CommandRules</c>, <c>NativeRules</c>), the generator's lists and the generated 5.1 manifest.
/// </summary>
public class CommandManifestTests
{
    /// <summary>readonly-commands.md §2a, the "Allowed (read-only)" column.</summary>
    private static readonly string[] ResearchAllowed =
    [
        "Compare-Object", "ConvertTo-Csv", "ConvertTo-Json", "Format-List", "Format-Table", "Format-Wide", "Get-Acl", "Get-AppLockerPolicy",
        "Get-AppxPackage", "Get-AppxProvisionedPackage", "Get-AuthenticodeSignature", "Get-ChildItem", "Get-CimClass", "Get-CimInstance",
        "Get-Command", "Get-ComputerInfo", "Get-Content", "Get-Counter", "Get-Culture", "Get-Date", "Get-Disk", "Get-DnsClient",
        "Get-DnsClientGlobalSetting", "Get-DnsClientNrptPolicy", "Get-DnsClientServerAddress", "Get-ExecutionPolicy", "Get-FileHash",
        "Get-Help", "Get-HotFix", "Get-Item", "Get-ItemProperty", "Get-ItemPropertyValue", "Get-LocalGroup", "Get-LocalGroupMember",
        "Get-LocalUser", "Get-Module", "Get-MpComputerStatus", "Get-MpPreference", "Get-MpThreat", "Get-MpThreatDetection", "Get-NetAdapter",
        "Get-NetAdapterAdvancedProperty", "Get-NetAdapterBinding", "Get-NetAdapterPowerManagement", "Get-NetAdapterStatistics",
        "Get-NetConnectionProfile", "Get-NetFirewallProfile", "Get-NetFirewallRule", "Get-NetIPAddress", "Get-NetIPConfiguration",
        "Get-NetIPInterface", "Get-NetNeighbor", "Get-NetOffloadGlobalSetting", "Get-NetRoute", "Get-NetTCPConnection", "Get-NetTCPSetting",
        "Get-NetUDPEndpoint", "Get-PSDrive", "Get-Partition", "Get-PhysicalDisk", "Get-PnpDevice", "Get-PnpDeviceProperty", "Get-Process",
        "Get-ProcessMitigation", "Get-ScheduledTask", "Get-ScheduledTaskInfo", "Get-SecureBootPolicy", "Get-Service", "Get-SmbConnection",
        "Get-SmbMapping", "Get-SmbShare", "Get-StartApps", "Get-StoragePool", "Get-StorageReliabilityCounter", "Get-TimeZone", "Get-Tpm",
        "Get-Unique", "Get-Uptime", "Get-VirtualDisk", "Get-Volume", "Get-VpnConnection", "Get-WinEvent", "Get-WinSystemLocale",
        "Get-WindowsCapability", "Get-WindowsDriver", "Get-WindowsEdition", "Get-WindowsOptionalFeature", "Group-Object", "Measure-Object",
        "Out-Null", "Out-String", "Resolve-Path", "Select-Object", "Select-String", "Sort-Object", "Test-Path", "Where-Object", "Write-Output",
    ];

    /// <summary>readonly-commands.md §6, the administrator column: read-only, allowed with Admin (§21 review A9).</summary>
    private static readonly string[] ResearchAdminOnly = ["Get-ComputerRestorePoint"];

    /// <summary>In the "Deny or note" column but allowed there under conditions (traffic per §21.9-4, a forced projection, admin).</summary>
    private static readonly string[] ResearchConditional =
        ["Get-BitLockerVolume", "Get-WmiObject", "Test-NetConnection", "Test-Connection", "Resolve-DnsName", "Confirm-SecureBootUEFI"];

    /// <summary>Named in the allowed column but not a 5.1 command ("Get-Uptime is PS7-only").</summary>
    private static readonly string[] ResearchNotIn51 = ["Get-Uptime"];

    /// <summary>The "Deny or note" column's refusals: never on the list.</summary>
    private static readonly string[] ResearchRefused =
    [
        "Add-Type", "ForEach-Object", "Get-DnsClientCache", "Get-EventLog", "Get-InstalledModule", "Get-Package", "Get-StorageDiagnosticInfo",
        "Get-WindowsUpdateLog", "Invoke-CimMethod", "Invoke-WmiMethod", "New-Object", "Optimize-Volume", "Out-File", "Out-GridView",
        "Out-Printer", "Repair-Volume", "Set-Clipboard", "Tee-Object", "Update-Help",
    ];

    /// <summary>readonly-commands.md §2b, the "Tool" column.</summary>
    private static readonly string[] ResearchNatives =
    [
        "ipconfig.exe", "netsh.exe", "ping.exe", "tracert.exe", "pathping.exe", "nslookup.exe", "arp.exe", "route.exe", "getmac.exe",
        "netstat.exe", "driverquery.exe", "pnputil.exe", "systeminfo.exe", "tasklist.exe", "sc.exe", "schtasks.exe", "powercfg.exe",
        "dism.exe", "sfc.exe", "wevtutil.exe", "fsutil.exe", "bcdedit.exe", "reg.exe", "whoami.exe", "where.exe", "chkdsk.exe",
        "manage-bde.exe", "vssadmin.exe", "w32tm.exe", "gpresult.exe", "tzutil.exe", "nvidia-smi.exe",
    ];

    private static SortedSet<string> Set(IEnumerable<string> names) => new(names, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void RulesMatchTheResearchTables()
    {
        var expected = Set(ResearchAllowed.Concat(ResearchConditional).Concat(ResearchAdminOnly).Except(ResearchNotIn51));
        Assert.Equal(expected, Set(CommandRules.Cmdlets.Keys));
        Assert.Equal(Set(ResearchNatives), Set(NativeRules.Tools.Keys));
        foreach (var refused in ResearchRefused) Assert.False(CommandRules.Cmdlets.ContainsKey(refused), refused);
        foreach (var admin in ResearchAdminOnly) Assert.True(CommandRules.Cmdlets[admin].Admin, admin);
    }

    [Fact]
    public void TheGeneratedManifestCoversTheRules()
    {
        var m = CommandManifest.Default;
        Assert.Equal(Set(CommandRules.Cmdlets.Keys), Set(m.Cmdlets.Keys.Concat(m.Missing)));
        Assert.Equal(Set(NativeRules.Tools.Keys), Set(m.Natives.Keys));
        Assert.StartsWith("5.1.", m.PsVersion, StringComparison.Ordinal);
        Assert.StartsWith("10.0.", m.WindowsBuild, StringComparison.Ordinal);
        Assert.True(m.DefaultAliasCount >= 150);
        // Every rule's own parameter names exist on the command (a typo would silently refuse it).
        foreach (var (name, rule) in CommandRules.Cmdlets)
        {
            if (!m.Cmdlets.TryGetValue(name, out var cmd)) continue;
            foreach (var p in (rule.Allow ?? []).Concat(rule.Override).Concat(rule.Hashtables))
                Assert.True(cmd.Parameters.Any(x => x.Name.Equals(p, StringComparison.OrdinalIgnoreCase)), $"{name} -{p}");
        }
    }

    [Fact]
    public void TheGeneratorListsTheSameNames()
    {
        var script = File.ReadAllText(Path.Combine(RepoRoot(), "tools", "commands", "New-CommandManifest.ps1"));
        static IEnumerable<string> List(string script, string variable)
        {
            var start = script.IndexOf("$" + variable + " = @(", StringComparison.Ordinal);
            var end = script.IndexOf("\n)", start, StringComparison.Ordinal);
            var body = string.Join('\n', script[start..end].Split('\n').Where(l => !l.TrimStart().StartsWith('#')));
            return Regex.Matches(body, "'([^']+)'").Select(m => m.Groups[1].Value);
        }
        Assert.Equal(Set(CommandRules.Cmdlets.Keys), Set(List(script, "Cmdlets")));
        Assert.Equal(Set(NativeRules.Tools.Keys), Set(List(script, "Natives").Select(n => n + ".exe")));
    }

    /// <summary>
    /// Re-reads the researcher's note itself when OPTIMUS_RESEARCH_NOTES names the notes folder (it is not in the repo):
    /// the transcription above must still match its tables.
    /// </summary>
    [Fact]
    public void TheTranscriptionMatchesTheNoteWhenItIsAvailable()
    {
        var folder = Environment.GetEnvironmentVariable("OPTIMUS_RESEARCH_NOTES");
        var path = folder is null ? null : Path.Combine(folder, "readonly-commands.md");
        if (path is null || !File.Exists(path)) return;
        var md = File.ReadAllText(path);
        string Section(string from, string to) => md[md.IndexOf(from, StringComparison.Ordinal)..md.IndexOf(to, StringComparison.Ordinal)];
        var verbs = "Get|Test|Resolve|Confirm|Select|Where|Sort|Group|Measure|Format|Out|ConvertTo|Compare|Write|Invoke|Set|New|Remove|Start|Update|Export|Repair|Optimize|ForEach|Tee|Add";
        var allowed = new List<string>();
        var noted = new List<string>();
        foreach (var line in Section("## 2a.", "## 2b.").Split('\n').Where(l => l.StartsWith("| **", StringComparison.Ordinal)))
        {
            var cols = line.Split(" | ");
            allowed.AddRange(Regex.Matches(cols[1], "`((?:" + verbs + ")-[A-Za-z]+)").Select(m => m.Groups[1].Value));
            // The note column may itself hold " | " (a pipeline), so take everything after the allowed column.
            noted.AddRange(Regex.Matches(string.Join(" | ", cols.Skip(2)), "`((?:" + verbs + ")-[A-Za-z]+)").Select(m => m.Groups[1].Value));
        }
        Assert.Equal(Set(ResearchAllowed), Set(allowed));
        Assert.Subset(Set(ResearchConditional.Concat(ResearchRefused)), Set(noted.Except(allowed, StringComparer.OrdinalIgnoreCase)));
        var natives = Section("## 2b.", "## 3.").Split('\n')
            .Select(l => Regex.Match(l, @"^\| `([a-z0-9\-.]+)`(?: / `([a-z0-9\-.]+)`)?"))
            .Where(m => m.Success)
            .SelectMany(m => new[] { m.Groups[1].Value, m.Groups[2].Value }.Where(v => v.Length > 0))
            .Select(n => n.EndsWith(".exe", StringComparison.Ordinal) ? n : n + ".exe");
        Assert.Equal(Set(ResearchNatives), Set(natives));
    }
}
