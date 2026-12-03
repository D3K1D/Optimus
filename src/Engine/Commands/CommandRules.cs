using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OptimizationTool.Engine.Commands;

/// <summary>A refusal raised while classifying; the first one wins.</summary>
internal sealed class Refusal(string reason, string? detail = null, bool blocked = false) : Exception(reason)
{
    public string Reason { get; } = reason;
    public string? Detail { get; } = detail;
    public bool Blocked { get; } = blocked;

    /// <summary>
    /// An allowlisted command this PC doesn't offer (missing, or not as the manifest knows it): Blocked, never Change, since
    /// no approval can run it here, so it never invites a plan. run_command says to try another way.
    /// </summary>
    public static Refusal NotOffered(string name) => new(CommandReasons.NotOffered, name, blocked: true);
}

/// <summary>One cmdlet's bound parameters (full canonical names → literal values; null = a switch that is on), for its rule.</summary>
internal sealed class Bound(ManifestCommand command, ClassifyContext ctx)
{
    public ManifestCommand Command { get; } = command;
    public ClassifyContext Ctx { get; } = ctx;
    public Dictionary<string, JsonNode?> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool NeedsAdmin { get; set; }
    /// <summary>Elements the rule appends right after this one (a forced projection).</summary>
    public List<SpecElement> Append { get; } = [];

    public bool Has(string name) => Values.ContainsKey(name);

    /// <summary>
    /// A copy with <paramref name="name"/> set to <paramref name="values"/>: a value that arrives through the pipeline,
    /// checked by the rule exactly as if it had been written (§21 review A1).
    /// </summary>
    public Bound With(string name, IReadOnlyList<string> values)
    {
        var copy = new Bound(Command, Ctx);
        foreach (var (k, v) in Values) copy.Values[k] = v?.DeepClone();
        copy.Values[name] = new JsonArray([.. values.Select(s => (JsonNode)JsonValue.Create(s)!)]);
        return copy;
    }

    /// <summary>A switch is on: present without a value, or with $true.</summary>
    public bool On(string name) => Values.TryGetValue(name, out var v) && (v is null || (v is JsonValue j && j.TryGetValue<bool>(out var b) && b));

    /// <summary>The value as strings (a string, a number, or an array of them); anything else refuses.</summary>
    public IReadOnlyList<string> Strings(string name)
    {
        if (!Values.TryGetValue(name, out var v)) return [];
        return Flatten(v, name);
    }

    public static IReadOnlyList<string> Flatten(JsonNode? v, string name)
    {
        switch (v)
        {
            case JsonValue j when j.TryGetValue<string>(out var s): return [s];
            case JsonValue j when j.GetValueKind() == System.Text.Json.JsonValueKind.Number: return [j.ToJsonString()];
            case JsonArray a:
                var list = new List<string>();
                foreach (var x in a) list.AddRange(Flatten(x, name));
                return list;
            default: throw new Refusal(CommandReasons.ParameterValue, name);
        }
    }

    /// <summary>The value as a whole number (a number or a numeric string); null when absent; anything else refuses.</summary>
    public long? Int(string name)
    {
        if (!Values.TryGetValue(name, out var v)) return null;
        if (v is JsonValue j)
        {
            if (j.GetValueKind() == System.Text.Json.JsonValueKind.Number && decimal.TryParse(j.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d == decimal.Truncate(d) && d is >= long.MinValue and <= long.MaxValue)
                return (long)d;
            if (j.TryGetValue<string>(out var s) && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) return l;
        }
        throw new Refusal(CommandReasons.ParameterValue, name);
    }

    public void Range(string name, long min, long max)
    {
        var v = Int(name);
        if (v is not null && (v < min || v > max)) throw new Refusal(CommandReasons.ParameterValue, name);
    }

    public void Require(string name)
    {
        if (!Has(name)) throw new Refusal(CommandReasons.MissingParameter, name);
    }

    public void OneOf(string name, params string[] allowed)
    {
        foreach (var s in Strings(name))
            if (!allowed.Contains(s, StringComparer.OrdinalIgnoreCase)) throw new Refusal(CommandReasons.ParameterValue, name);
    }
}

/// <summary>What one allowlisted cmdlet may do (readonly-commands.md §2a, §3, §6).</summary>
internal sealed record CmdletRule(string Name)
{
    /// <summary>The parameters it may take (full names); null = every parameter except the global denies and <see cref="Deny"/>.</summary>
    public string[]? Allow { get; init; }
    public string[] Deny { get; init; } = [];
    /// <summary>Global denies this cmdlet takes anyway (its target is called ComputerName).</summary>
    public string[] Override { get; init; } = [];
    /// <summary>Parameters that may take a constant hashtable.</summary>
    public string[] Hashtables { get; init; } = [];
    /// <summary>Always needs administrator rights (§6).</summary>
    public bool Admin { get; init; }
    /// <summary>Value rules; throws a <see cref="Refusal"/>, may set NeedsAdmin or append a projection.</summary>
    public Action<Bound>? Check { get; init; }
    /// <summary>
    /// Parameters whose values <see cref="Check"/> guards (a path, key, name, log, class): one that can take pipeline
    /// input is checked like a written one, and refused when the classifier can't know what the pipeline gives it
    /// (§21 review A1).
    /// </summary>
    public string[] Piped { get; init; } = [];
}

/// <summary>
/// The hand-written half of the manifest: per cmdlet what it may do. The generated half (names, parameters, aliases) is
/// <see cref="CommandManifest"/>; a test keeps the two and readonly-commands.md in step.
/// </summary>
internal static class CommandRules
{
    /// <summary>Refused on every cmdlet (§1, §2a), unless a rule overrides it.</summary>
    public static readonly HashSet<string> GlobalDeny = new(StringComparer.OrdinalIgnoreCase)
    {
        "ComputerName", "CimSession", "Session", "Credential", "AsJob", "ThrottleLimit", "OutFile", "FilePath",
        // Common parameters that set variables, buffer, prompt or use transactions.
        "OutVariable", "ErrorVariable", "WarningVariable", "InformationVariable", "PipelineVariable", "OutBuffer", "Debug",
        "UseTransaction",
    };

    /// <summary>Common parameters every cmdlet may take (values checked: no Inquire/Suspend, which would prompt).</summary>
    public static readonly HashSet<string> CommonAllowed = new(StringComparer.OrdinalIgnoreCase)
    {
        "Verbose", "ErrorAction", "WarningAction", "InformationAction",
    };

    public static readonly string[] Preferences = ["SilentlyContinue", "Stop", "Continue", "Ignore"];

    /// <summary>Commands kept off the list because they reveal secrets (§3).</summary>
    public static readonly HashSet<string> SecretCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "Get-Clipboard", "Get-History", "Get-PSReadLineOption", "Get-DnsClientCache", "Get-Credential", "Export-PfxCertificate",
        "cmdkey", "vaultcmd", "klist", "doskey",
    };

    /// <summary>Reads with side effects or prompts (§2a).</summary>
    public static readonly HashSet<string> SideEffectCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "Get-WindowsUpdateLog", "Get-StorageDiagnosticInfo", "Get-Package", "Get-InstalledModule", "Repair-Volume", "Optimize-Volume",
    };

    /// <summary>Nested shells and launchers: never read-only (§21.11 item 2, §4).</summary>
    public static readonly HashSet<string> NestedShells = new(StringComparer.OrdinalIgnoreCase)
    {
        "Start-Process", "Invoke-Expression", "Invoke-Command", "Start-Job", "Invoke-Item", "Start-ThreadJob",
        "cmd", "powershell", "pwsh", "powershell_ise", "wsl", "bash", "cscript", "wscript", "mshta", "rundll32", "regsvr32",
        "conhost", "wt", "explorer", "runas",
    };

    private static readonly string[] Comparisons =
    [
        "EQ", "CEQ", "NE", "CNE", "GT", "CGT", "LT", "CLT", "GE", "CGE", "LE", "CLE", "Like", "CLike", "NotLike", "CNotLike",
        "Match", "CMatch", "NotMatch", "CNotMatch", "Contains", "CContains", "NotContains", "CNotContains", "In", "CIn", "NotIn", "CNotIn",
    ];

    private static readonly string[] DismOffline = ["Path", "LogPath", "LogLevel", "ScratchDirectory", "SystemDrive", "WindowsDirectory", "PackagePath", "Source"];

    /// <summary>ConvertTo-Csv's delimiters the output filter reads (comma, semicolon, tab, bar).</summary>
    private static readonly string[] CsvDelimiters = [",", ";", "\t", "|"];

    public static readonly IReadOnlyDictionary<string, CmdletRule> Cmdlets = Build();

    private static Dictionary<string, CmdletRule> Build()
    {
        CmdletRule[] all =
        [
            // System
            new("Get-ComputerInfo") { Allow = ["Property"] },
            new("Get-CimInstance") { Allow = ["ClassName", "Namespace", "Filter", "Property", "KeyOnly", "Shallow", "Query", "QueryDialect", "OperationTimeoutSec"], Piped = ["ClassName", "Namespace", "Filter", "Property", "Query", "QueryDialect", "InputObject", "ResourceUri"], Check = b => Cim.Check(b, "ClassName") },
            new("Get-HotFix") { Allow = ["Id", "Description"] },
            new("Get-TimeZone") { Allow = ["Name", "Id", "ListAvailable"] },
            new("Get-Culture") { Allow = [] },
            new("Get-WinSystemLocale") { Allow = [] },
            new("Get-Date") { Allow = ["Date", "Year", "Month", "Day", "Hour", "Minute", "Second", "Millisecond", "DisplayHint", "Format", "UFormat"] },
            new("Get-ExecutionPolicy") { Allow = ["List", "Scope"] },
            // Without -Counter or -ListSet it samples a fixed set and fails in a non-console runspace (researcher, §21 end answers).
            new("Get-Counter")
            {
                Allow = ["Counter", "SampleInterval", "MaxSamples", "ListSet"], Piped = ["Counter", "ListSet"],
                Check = b =>
                {
                    if (!b.Has("Counter") && !b.Has("ListSet")) throw new Refusal(CommandReasons.MissingParameter, "Counter");
                    b.Range("SampleInterval", 1, 5);
                    b.Range("MaxSamples", 1, 10);
                },
            },
            // Reads the restore points; needs administrator rights (readonly-commands.md §6; §21 review A9).
            new("Get-ComputerRestorePoint") { Allow = ["RestorePoint", "LastStatus"], Admin = true },
            // CIM/WMI
            new("Get-CimClass") { Allow = ["ClassName", "Namespace", "MethodName", "PropertyName", "QualifierName", "OperationTimeoutSec"] },
            new("Get-WmiObject") { Allow = ["Class", "Namespace", "Filter", "Property", "Query", "List"], Check = b => { if (!b.On("List")) Cim.Check(b, "Class"); } },
            // Drivers and devices
            new("Get-PnpDevice") { Allow = ["InstanceId", "Class", "FriendlyName", "Status", "PresentOnly"] },
            new("Get-PnpDeviceProperty") { Allow = ["InstanceId", "KeyName"] },
            new("Get-WindowsDriver") { Allow = ["Online", "Driver", "All"], Admin = true, Check = b => b.Require("Online") },
            // Network
            new("Get-NetAdapter") { Allow = null },
            new("Get-NetAdapterAdvancedProperty") { Allow = null },
            new("Get-NetAdapterBinding") { Allow = null },
            new("Get-NetAdapterPowerManagement") { Allow = null },
            new("Get-NetAdapterStatistics") { Allow = null },
            new("Get-NetIPConfiguration") { Allow = null },
            new("Get-NetIPAddress") { Allow = null },
            new("Get-NetIPInterface") { Allow = null },
            new("Get-NetRoute") { Allow = null },
            new("Get-NetNeighbor") { Allow = null },
            new("Get-NetTCPConnection") { Allow = null },
            new("Get-NetUDPEndpoint") { Allow = null },
            new("Get-NetConnectionProfile") { Allow = null },
            new("Get-NetTCPSetting") { Allow = null },
            new("Get-NetOffloadGlobalSetting") { Allow = null },
            new("Get-NetFirewallProfile") { Allow = null, Deny = ["PolicyStore", "GPOSession"] },
            new("Get-NetFirewallRule") { Allow = null, Deny = ["PolicyStore", "GPOSession"] },
            new("Get-DnsClient") { Allow = null },
            new("Get-DnsClientServerAddress") { Allow = null },
            new("Get-DnsClientGlobalSetting") { Allow = null },
            new("Get-DnsClientNrptPolicy") { Allow = null },
            new("Get-VpnConnection") { Allow = null },
            // Access is denied without administrator rights (researcher, §21 end answers).
            new("Get-SmbConnection") { Allow = null, Admin = true },
            new("Get-SmbMapping") { Allow = null },
            new("Get-SmbShare") { Allow = null },
            // Sends traffic (§21.9-4: any host). A target is required: without one Test-NetConnection contacts a fixed host.
            new("Test-NetConnection")
            {
                Allow = ["ComputerName", "Port", "CommonTCPPort", "TraceRoute", "Hops", "InformationLevel"], Override = ["ComputerName"],
                Check = b => { if (!b.Has("ComputerName")) throw new Refusal(CommandReasons.SideEffect, "ComputerName"); b.Range("Hops", 1, 30); },
            },
            new("Test-Connection")
            {
                Allow = ["ComputerName", "Count", "BufferSize", "Delay", "TimeToLive", "Quiet"], Override = ["ComputerName"],
                Check = b => { b.Require("ComputerName"); b.Range("Count", 1, 4); b.Range("BufferSize", 0, 1472); b.Range("Delay", 1, 5); },
            },
            // -CacheOnly reads the DNS cache, like Get-DnsClientCache (§21 review A7).
            new("Resolve-DnsName") { Allow = null, Deny = ["CacheOnly"] },
            // Storage
            new("Get-Disk") { Allow = null },
            new("Get-Partition") { Allow = null },
            new("Get-Volume") { Allow = null },
            new("Get-PhysicalDisk") { Allow = null },
            new("Get-StoragePool") { Allow = null },
            new("Get-VirtualDisk") { Allow = null },
            new("Get-PSDrive") { Allow = ["Name", "LiteralName", "PSProvider", "Scope"] },
            new("Get-StorageReliabilityCounter") { Allow = null, Admin = true },
            // Files and registry
            new("Get-ChildItem")
            {
                Allow = ["Path", "LiteralPath", "Filter", "Include", "Exclude", "Recurse", "Depth", "Force", "Name", "Attributes", "Directory", "File", "Hidden", "ReadOnly", "System"],
                Check = b =>
                {
                    b.Range("Depth", 0, 3);
                    if (b.On("Recurse") && !b.Has("Depth")) throw new Refusal(CommandReasons.MissingParameter, "Depth");
                    Paths.Check(b, "Path", "LiteralPath");
                },
                Piped = PathParams,
            },
            new("Get-Item") { Allow = ["Path", "LiteralPath", "Filter", "Include", "Exclude", "Force"], Piped = PathParams, Check = b => Paths.Check(b, "Path", "LiteralPath") },
            new("Get-ItemProperty") { Allow = ["Path", "LiteralPath", "Name", "Filter", "Include", "Exclude"], Piped = PathParams, Check = b => Paths.Check(b, "Path", "LiteralPath") },
            new("Get-ItemPropertyValue") { Allow = ["Path", "LiteralPath", "Name", "Filter", "Include", "Exclude"], Piped = PathParams, Check = b => Paths.Check(b, "Path", "LiteralPath") },
            new("Test-Path") { Allow = ["Path", "LiteralPath", "PathType", "IsValid", "Filter", "Include", "Exclude", "OlderThan", "NewerThan"], Piped = PathParams, Check = b => Paths.Check(b, "Path", "LiteralPath") },
            new("Resolve-Path") { Allow = ["Path", "LiteralPath", "Relative"], Piped = PathParams, Check = b => Paths.Check(b, "Path", "LiteralPath") },
            new("Get-Acl") { Allow = ["Path", "LiteralPath", "Filter", "Include", "Exclude"], Piped = PathParams, Check = b => Paths.Check(b, "Path", "LiteralPath") },
            new("Get-FileHash") { Allow = ["Path", "LiteralPath", "Algorithm"], Piped = PathParams, Check = b => Paths.Check(b, "Path", "LiteralPath") },
            new("Get-AuthenticodeSignature") { Allow = ["FilePath", "LiteralPath"], Override = ["FilePath"], Piped = ["FilePath", "LiteralPath"], Check = b => Paths.Check(b, "FilePath", "LiteralPath") },
            // File contents: a fixed list of logs only, with a line cap.
            new("Get-Content") { Allow = ["Path", "LiteralPath", "Tail", "TotalCount", "Encoding", "Raw"], Piped = PathParams, Check = Paths.LogFile },
            // Never after file or registry items (§21 review A2): a file object handed to Select-String is read whole (see CommandClassifier's pipeline).
            new("Select-String") { Allow = ["Pattern", "SimpleMatch", "Context", "NotMatch", "CaseSensitive", "AllMatches", "Quiet", "List"] },
            // Services and processes
            new("Get-Service") { Allow = ["Name", "DisplayName", "DependentServices", "RequiredServices", "Include", "Exclude"] },
            new("Get-Process") { Allow = ["Name", "Id", "Module", "FileVersionInfo", "IncludeUserName"], Check = b => { if (b.On("IncludeUserName")) b.NeedsAdmin = true; } },
            // Scheduled tasks
            new("Get-ScheduledTask") { Allow = ["TaskName", "TaskPath"] },
            new("Get-ScheduledTaskInfo") { Allow = ["TaskName", "TaskPath"] },
            // Event logs
            new("Get-WinEvent")
            {
                Allow = ["LogName", "ListLog", "ListProvider", "ProviderName", "MaxEvents", "FilterHashtable", "FilterXPath", "Oldest", "Force"],
                Hashtables = ["FilterHashtable"], Piped = ["LogName", "ProviderName", "Path"], Check = Events.Check,
            },
            // Security
            new("Get-MpComputerStatus") { Allow = null },
            new("Get-MpPreference") { Allow = null },
            new("Get-MpThreat") { Allow = null },
            new("Get-MpThreatDetection") { Allow = null },
            new("Get-Tpm") { Allow = [] },
            new("Get-SecureBootPolicy") { Allow = [] },
            new("Confirm-SecureBootUEFI") { Allow = [], Admin = true },
            new("Get-AppLockerPolicy")
            {
                Allow = ["Effective", "Local", "Xml"],
                Check = b => { if (!b.On("Effective") && !b.On("Local")) throw new Refusal(CommandReasons.MissingParameter, "Effective"); },
            },
            new("Get-LocalUser") { Allow = ["Name", "SID"] },
            new("Get-LocalGroup") { Allow = ["Name", "SID"] },
            new("Get-LocalGroupMember") { Allow = ["Group", "Member", "Name", "SID"] },
            new("Get-ProcessMitigation") { Allow = ["System", "Name", "Id", "RunningProcesses"] },
            // Returns KeyProtector objects with the recovery password: only through the forced projection (§3).
            new("Get-BitLockerVolume")
            {
                Allow = ["MountPoint"], Admin = true,
                Check = b => b.Append.Add(Projection(b.Ctx, "MountPoint", "VolumeStatus", "ProtectionStatus", "EncryptionPercentage", "EncryptionMethod")),
            },
            // Apps and features
            new("Get-AppxPackage")
            {
                Allow = ["Name", "Publisher", "PackageTypeFilter", "AllUsers", "User"],
                Check = b => { if (b.On("AllUsers") || b.Has("User")) b.NeedsAdmin = true; },
            },
            new("Get-StartApps") { Allow = null },
            new("Get-WindowsOptionalFeature") { Allow = ["Online", "FeatureName"], Admin = true, Check = b => b.Require("Online") },
            new("Get-WindowsCapability") { Allow = ["Online", "Name", "LimitAccess"], Admin = true, Check = b => b.Require("Online") },
            new("Get-WindowsEdition") { Allow = ["Online", "Target"], Admin = true, Check = b => b.Require("Online") },
            new("Get-AppxProvisionedPackage") { Allow = ["Online"], Admin = true, Check = b => b.Require("Online") },
            // Help
            // A script's path would read the script (its text, its help): names only (§21 review A8).
            new("Get-Command")
            {
                Allow = ["Name", "Module", "Syntax", "Noun", "Verb", "CommandType", "ListImported", "TotalCount"], Piped = ["Name", "Module"],
                Check = b => { CommandRules.NotPathShaped(b, "Name"); CommandRules.NotPathShaped(b, "Module"); },
            },
            new("Get-Help")
            {
                Allow = ["Name", "Parameter", "Examples", "Full", "Detailed", "Category", "Component", "Functionality", "Role"], Piped = ["Name"],
                Check = b => CommandRules.NotPathShaped(b, "Name"),
            },
            new("Get-Module") { Allow = ["Name", "ListAvailable", "All"] },
            // Shaping (no script blocks or calculated properties in v1)
            // A secret property's value without its label would get past the output filter (§21 review A3).
            new("Select-Object") { Allow = ["Property", "ExcludeProperty", "ExpandProperty", "First", "Last", "Skip", "Unique", "Index"], Check = b => CommandRules.NoBareSecret(b, "ExpandProperty") },
            new("Where-Object") { Allow = ["Property", "Value", .. Comparisons] },
            new("Sort-Object") { Allow = ["Property", "Descending", "Unique", "CaseSensitive"] },
            new("Group-Object") { Allow = ["Property", "NoElement", "CaseSensitive"], Check = b => CommandRules.NoBareSecret(b, "Property") },
            new("Measure-Object") { Allow = ["Property", "Sum", "Average", "Maximum", "Minimum", "Line", "Word", "Character", "IgnoreWhiteSpace"] },
            new("Format-Table") { Allow = ["Property", "AutoSize", "Wrap", "GroupBy", "Force"], Check = b => CommandRules.NoBareSecret(b, "GroupBy") },
            new("Format-List") { Allow = ["Property", "GroupBy", "Force"], Check = b => CommandRules.NoBareSecret(b, "GroupBy") },
            // Values without labels: only named, non-secret properties.
            new("Format-Wide")
            {
                Allow = ["Property", "AutoSize", "Column", "GroupBy", "Force"],
                Check = b => { b.Require("Property"); CommandRules.NoBareSecret(b, "Property"); CommandRules.NoBareSecret(b, "GroupBy"); },
            },
            new("Out-String") { Allow = ["Width", "Stream"] },
            new("ConvertTo-Json") { Allow = ["Depth", "Compress"], Check = b => b.Range("Depth", 1, 5) },
            // Final S item 8: only the delimiters the output filter reads (CommandOutputFilter.CsvHeader); a space, a quote or
            // the user's own list separator (-UseCulture) would let a secret column through unmasked.
            new("ConvertTo-Csv") { Allow = ["NoTypeInformation", "Delimiter"], Check = b => b.OneOf("Delimiter", CsvDelimiters) },
            new("Get-Unique") { Allow = ["AsString", "OnType"] },
            new("Compare-Object") { Allow = ["ReferenceObject", "DifferenceObject", "Property", "IncludeEqual", "ExcludeDifferent", "SyncWindow", "CaseSensitive", "PassThru"] },
            new("Out-Null") { Allow = [] },
            new("Write-Output") { Allow = ["InputObject", "NoEnumerate"] },
        ];
        var map = new Dictionary<string, CmdletRule>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in all)
        {
            var rule = r.Name.StartsWith("Get-Windows", StringComparison.Ordinal) || r.Name == "Get-AppxProvisionedPackage"
                ? r with { Deny = [.. r.Deny, .. DismOffline] }
                : r;
            map.Add(rule.Name, rule);
        }
        return map;
    }

    /// <summary>A forced <c>Select-Object -Property …</c> appended after a command whose objects carry secrets.</summary>
    public static SpecElement Projection(ClassifyContext ctx, params string[] properties)
    {
        if (ctx.Offered is not null && !ctx.Offered.Contains("Select-Object")) throw Refusal.NotOffered("Select-Object");
        var module = ctx.Manifest.Cmdlets.TryGetValue("Select-Object", out var so) ? so.Module : "Microsoft.PowerShell.Utility";
        return new SpecElement(SpecKinds.Cmdlet, "Select-Object", module,
            [new SpecParameter("Property", new JsonArray([.. properties.Select(p => (JsonNode)JsonValue.Create(p)!)]))]);
    }

    internal static bool HasWildcard(string s) => s.IndexOfAny(['*', '?', '[']) >= 0;

    private static string[] PathParams => ["Path", "LiteralPath"]; // a property: Cmdlets is built before field initializers below run

    /// <summary>
    /// Property names whose values are secrets the output filter masks only next to their label (§21 review A3): serials,
    /// product keys, passwords and recovery keys, tokens, another process's command line, the access point's BSSID.
    /// </summary>
    private static readonly Regex SecretPropertyName = new(
        @"^(?:[A-Za-z]*Ser(?:i)?al(?:Number|No)?|IdentifyingNumber|UUID|[A-Za-z0-9]*ProductKey(?:Default)?|DigitalProductId\d*|ProductId|[A-Za-z]*Pass(?:word|wd|phrase)|[A-Za-z]*Pwd|[A-Za-z]*Secret|[A-Za-z]*Token|KeyProtector|KeyMaterial|CommandLine|Bssid)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public static bool IsSecretProperty(string name)
    {
        try { return SecretPropertyName.IsMatch(name.Trim()); }
        catch (RegexMatchTimeoutException) { return true; }
    }

    /// <summary>
    /// Refuses a secret property (or a wildcard, which may match one) where its value would show without its label:
    /// <c>Select-Object -ExpandProperty</c>, <c>Group-Object -Property</c> (the value becomes the group's Name),
    /// <c>Format-Wide</c>, a <c>-GroupBy</c> heading.
    /// </summary>
    public static void NoBareSecret(Bound b, string param)
    {
        if (!b.Has(param)) return;
        foreach (var name in b.Strings(param))
        {
            if (HasWildcard(name)) throw new Refusal(CommandReasons.ParameterValue, param);
            if (IsSecretProperty(name)) throw new Refusal(CommandReasons.Secret, name);
        }
    }

    private static readonly string[] ScriptExtensions = [".ps1", ".psm1", ".psd1", ".ps1xml", ".cdxml", ".psc1", ".dll"];

    /// <summary>
    /// Refuses a value shaped like a path (a drive or provider colon, a slash, a leading dot, tilde or backslash) or a script
    /// file name (a script's extension, or a wildcard in the extension): Get-Command and Get-Help would read that file
    /// (§21 review A8). A module-qualified name (<c>Module\Command</c>) is fine.
    /// </summary>
    public static void NotPathShaped(Bound b, string param)
    {
        foreach (var raw in b.Strings(param))
        {
            var s = raw.Trim();
            var shaped = s.Contains(':') || s.Contains('/') || s.StartsWith('.') || s.StartsWith('~') || s.StartsWith('\\')
                || ScriptExtensions.Any(e => s.EndsWith(e, StringComparison.OrdinalIgnoreCase));
            var dot = s.LastIndexOf('.');
            if (!shaped && dot >= 0 && dot > s.LastIndexOf('\\') && HasWildcard(s[dot..])) shaped = true;
            if (shaped) throw new Refusal(CommandReasons.Path, param);
        }
    }
}

/// <summary>CIM/WMI class rules (§2a CIM/WMI row, §3).</summary>
internal static class Cim
{
    private static readonly string[] Cimv2 =
    [
        "Win32_OperatingSystem", "Win32_ComputerSystem", "Win32_Processor", "Win32_PhysicalMemory", "Win32_BIOS", "Win32_BaseBoard",
        "Win32_VideoController", "Win32_DiskDrive", "Win32_LogicalDisk", "Win32_Volume", "Win32_DiskPartition", "Win32_NetworkAdapter",
        "Win32_NetworkAdapterConfiguration", "Win32_PnPEntity", "Win32_PnPSignedDriver", "Win32_SystemDriver", "Win32_Service",
        "Win32_StartupCommand", "Win32_QuickFixEngineering", "Win32_Battery", "Win32_PageFileUsage", "Win32_TimeZone",
        "Win32_ReliabilityRecords", "Win32_ReliabilityStabilityMetrics", "Win32_Process", "SoftwareLicensingProduct",
    ];

    private static readonly Dictionary<string, string[]> Namespaces = new(StringComparer.OrdinalIgnoreCase)
    {
        [@"root\cimv2"] = Cimv2,
        [@"root\cimv2\power"] = ["Win32_PowerPlan", "Win32_PowerSetting"],
        [@"root\SecurityCenter2"] = ["AntiVirusProduct", "FirewallProduct"],
        [@"root\Microsoft\Windows\DeviceGuard"] = ["Win32_DeviceGuard"],
    };

    private static readonly Regex Wql = new(@"^\s*SELECT\s+(?<props>.+?)\s+FROM\s+(?<cls>[A-Za-z0-9_]+)(?:\s+WHERE\s+(?<where>.*))?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

    public static void Check(Bound b, string classParam)
    {
        if (b.Has("QueryDialect")) b.OneOf("QueryDialect", "WQL");
        var ns = b.Has("Namespace") ? Single(b, "Namespace").Replace('/', '\\').Trim('\\') : @"root\cimv2";
        if (!Namespaces.TryGetValue(ns, out var classes)) throw new Refusal(CommandReasons.ParameterValue, "Namespace");

        string cls;
        IReadOnlyList<string> props = b.Strings("Property");
        var filter = b.Has("Filter") ? Single(b, "Filter") : "";
        if (b.Has("Query"))
        {
            if (b.Has(classParam)) throw new Refusal(CommandReasons.ParameterValue, "Query");
            Match m;
            try { m = Wql.Match(Single(b, "Query")); }
            catch (RegexMatchTimeoutException) { throw new Refusal(CommandReasons.ParameterValue, "Query"); }
            if (!m.Success) throw new Refusal(CommandReasons.ParameterValue, "Query");
            cls = m.Groups["cls"].Value;
            props = [.. m.Groups["props"].Value.Split(',').Select(p => p.Trim())];
            filter = m.Groups["where"].Value;
            if (props.Any(p => !Regex.IsMatch(p, @"^(\*|[A-Za-z0-9_]+)$", RegexOptions.None, TimeSpan.FromMilliseconds(100))))
                throw new Refusal(CommandReasons.ParameterValue, "Query");
        }
        else
        {
            b.Require(classParam);
            cls = Single(b, classParam);
        }
        if (CommandRules.HasWildcard(cls) || cls.Contains('%')) throw new Refusal(CommandReasons.ParameterValue, classParam);
        if (cls.Equals("Win32_Product", StringComparison.OrdinalIgnoreCase)) throw new Refusal(CommandReasons.SideEffect, cls);
        if (cls.Equals("Win32_Environment", StringComparison.OrdinalIgnoreCase) || cls.Equals("SoftwareLicensingService", StringComparison.OrdinalIgnoreCase))
            throw new Refusal(CommandReasons.Secret, cls);
        var allowed = classes.Any(c => c.Equals(cls, StringComparison.OrdinalIgnoreCase))
            || (ns.Equals(@"root\cimv2", StringComparison.OrdinalIgnoreCase) && cls.StartsWith("Win32_PerfFormattedData_", StringComparison.OrdinalIgnoreCase));
        if (!allowed) throw new Refusal(CommandReasons.ParameterValue, cls);

        // Other processes' command lines and licensing keys: only an explicit property list without them, forced again after.
        if (cls.Equals("Win32_Process", StringComparison.OrdinalIgnoreCase))
        {
            if (props.Count == 0 || props.Any(p => p == "*" || CommandRules.HasWildcard(p) || p.Equals("CommandLine", StringComparison.OrdinalIgnoreCase)))
                throw new Refusal(CommandReasons.Secret, "CommandLine");
            if (filter.Contains("CommandLine", StringComparison.OrdinalIgnoreCase)) throw new Refusal(CommandReasons.Secret, "CommandLine");
            b.Append.Add(CommandRules.Projection(b.Ctx, [.. props]));
        }
        if (cls.Equals("SoftwareLicensingProduct", StringComparison.OrdinalIgnoreCase))
        {
            if (props.Count == 0 || props.Any(p => p == "*" || CommandRules.HasWildcard(p) || p.Contains("Key", StringComparison.OrdinalIgnoreCase)
                || p.Contains("InstallationId", StringComparison.OrdinalIgnoreCase)))
                throw new Refusal(CommandReasons.Secret, "Property");
            b.Append.Add(CommandRules.Projection(b.Ctx, [.. props]));
        }
    }

    private static string Single(Bound b, string name)
    {
        var s = b.Strings(name);
        return s.Count == 1 ? s[0] : throw new Refusal(CommandReasons.ParameterValue, name);
    }
}

/// <summary>Get-WinEvent rules (§2a event logs row, §3, §6).</summary>
internal static class Events
{
    private static readonly string[] HashKeys = ["LogName", "ProviderName", "Id", "Level", "StartTime", "EndTime", "Keywords"];

    public static void Check(Bound b)
    {
        if (b.Has("ListLog") || b.Has("ListProvider"))
        {
            if (b.Has("LogName") || b.Has("ProviderName") || b.Has("FilterHashtable") || b.Has("MaxEvents"))
                throw new Refusal(CommandReasons.ParameterValue, "ListLog");
            return;
        }
        b.Require("MaxEvents");
        b.Range("MaxEvents", 1, 200);
        // Without a log Get-WinEvent reads every log (PowerShell/Operational included).
        if (!b.Has("LogName") && !b.Has("ProviderName") && !b.Has("FilterHashtable")) throw new Refusal(CommandReasons.MissingParameter, "LogName");
        foreach (var log in b.Strings("LogName")) Log(b, log, "LogName");
        foreach (var p in b.Strings("ProviderName")) Provider(p, "ProviderName");
        if (b.Values.TryGetValue("FilterHashtable", out var v))
        {
            var tables = v is JsonArray a ? a.ToList() : [v];
            foreach (var t in tables)
            {
                if (t is not JsonObject o || o.Count == 0) throw new Refusal(CommandReasons.ParameterValue, "FilterHashtable");
                if (!o.Any(kv => kv.Key.Equals("LogName", StringComparison.OrdinalIgnoreCase) || kv.Key.Equals("ProviderName", StringComparison.OrdinalIgnoreCase)))
                    throw new Refusal(CommandReasons.MissingParameter, "FilterHashtable.LogName");
                foreach (var (key, value) in o)
                {
                    var k = HashKeys.FirstOrDefault(h => h.Equals(key, StringComparison.OrdinalIgnoreCase))
                        ?? throw new Refusal(CommandReasons.ParameterValue, "FilterHashtable." + key);
                    if (k == "LogName") foreach (var log in Bound.Flatten(value, "FilterHashtable.LogName")) Log(b, log, "FilterHashtable.LogName");
                    if (k == "ProviderName") foreach (var p in Bound.Flatten(value, "FilterHashtable.ProviderName")) Provider(p, "FilterHashtable.ProviderName");
                    if (value is JsonObject typed && !(typed.Count == 1 && typed.ContainsKey("$datetime") && k is "StartTime" or "EndTime"))
                        throw new Refusal(CommandReasons.ParameterValue, "FilterHashtable." + key);
                }
            }
        }
    }

    private static void Log(Bound b, string log, string param)
    {
        if (CommandRules.HasWildcard(log)) throw new Refusal(CommandReasons.ParameterValue, param);
        if (IsPowerShellLog(log)) throw new Refusal(CommandReasons.Secret, log);
        if (log.Equals("Security", StringComparison.OrdinalIgnoreCase)) b.NeedsAdmin = true;
    }

    private static void Provider(string p, string param)
    {
        if (CommandRules.HasWildcard(p)) throw new Refusal(CommandReasons.ParameterValue, param);
        if (IsPowerShellLog(p)) throw new Refusal(CommandReasons.Secret, p);
    }

    /// <summary>
    /// A PowerShell log or provider: Microsoft-Windows-PowerShell/Operational and /Admin, PowerShellCore/Operational, the
    /// classic "Windows PowerShell" log and its "PowerShell" provider (events 400, 403, 600 and 800 carry the full command
    /// line, §21 review A6). Any name with PowerShell in it.
    /// </summary>
    public static bool IsPowerShellLog(string name) => name.Contains("PowerShell", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Path rules for the file and registry cmdlets (§2a files row, §3 registry and file contents).</summary>
internal static class Paths
{
    public enum Kind { FileSystem, Registry, Certificate }

    private const string Hklm = "HKEY_LOCAL_MACHINE";
    private const string Hkcu = "HKEY_CURRENT_USER";

    /// <summary>Registry keys reads may start under (normalized, no trailing backslash).</summary>
    public static readonly string[] RegistryPrefixes =
    [
        Hklm + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
        Hklm + @"\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
        Hkcu + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
        Hklm + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
        Hklm + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce",
        Hklm + @"\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run",
        Hklm + @"\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce",
        Hkcu + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
        Hkcu + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce",
        Hklm + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved",
        Hkcu + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved",
        Hklm + @"\SYSTEM\CurrentControlSet\Services",
        Hklm + @"\SOFTWARE\Policies",
        Hkcu + @"\SOFTWARE\Policies",
        Hklm + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies",
        Hkcu + @"\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies",
        Guarded,
    ];

    /// <summary>Allowed, but its own values include a decodable product key and its children hold secrets.</summary>
    public const string Guarded = Hklm + @"\SOFTWARE\Microsoft\Windows NT\CurrentVersion";

    /// <summary>Subtrees under the prefixes that hold secrets (§3): auto-logon password, product keys.</summary>
    public static readonly string[] RegistryDenied =
    [
        Guarded + @"\Winlogon", Guarded + @"\SoftwareProtectionPlatform", Guarded + @"\DefaultProductKey", Guarded + @"\DefaultProductKey2",
    ];

    /// <summary>Value names that hold secrets (§3).</summary>
    public static readonly string[] SecretValues = ["DigitalProductId", "DigitalProductId4", "DefaultPassword", "AltDefaultPassword", "BackupProductKeyDefault"];

    /// <summary>The logs Get-Content may read (§2a file contents), relative to the Windows folder.</summary>
    public static readonly string[] Logs = [@"INF\setupapi.dev.log", @"Logs\CBS\CBS.log", @"Logs\DISM\dism.log", @"System32\drivers\etc\hosts"];

    private static readonly Regex Drive = new(@"^(?<d>[A-Za-z][A-Za-z0-9_]*):(?<rest>.*)$", RegexOptions.CultureInvariant | RegexOptions.Singleline);

    public static void Check(Bound b, params string[] pathParams)
    {
        foreach (var param in pathParams)
            foreach (var p in b.Strings(param))
            {
                var (kind, norm) = Classify(p, param);
                if (kind == Kind.Registry) Registry(b, norm, param);
            }
    }

    /// <summary>Which provider a path is for, and its normalized form; refuses other providers, drives and stream syntax.</summary>
    public static (Kind Kind, string Normalized) Classify(string raw, string param)
    {
        var p = raw.Trim();
        var sep = p.IndexOf("::", StringComparison.Ordinal);
        if (sep >= 0)
        {
            var provider = p[..sep];
            var slash = provider.LastIndexOf('\\');
            if (slash >= 0)
            {
                if (!provider[..slash].Equals("Microsoft.PowerShell.Core", StringComparison.OrdinalIgnoreCase)) throw new Refusal(CommandReasons.Path, param);
                provider = provider[(slash + 1)..];
            }
            var rest = p[(sep + 2)..];
            if (provider.Equals("FileSystem", StringComparison.OrdinalIgnoreCase)) return (Kind.FileSystem, FileSystem(rest, param));
            if (provider.Equals("Registry", StringComparison.OrdinalIgnoreCase)) return (Kind.Registry, RegistryKey(rest, param));
            if (provider.Equals("Certificate", StringComparison.OrdinalIgnoreCase)) return (Kind.Certificate, rest);
            throw new Refusal(CommandReasons.Path, provider);
        }
        var m = Drive.Match(p);
        if (m.Success)
        {
            var d = m.Groups["d"].Value;
            if (d.Length == 1) return (Kind.FileSystem, FileSystem(p, param));
            if (d.Equals("HKLM", StringComparison.OrdinalIgnoreCase)) return (Kind.Registry, RegistryKey(Hklm + "\\" + m.Groups["rest"].Value, param));
            if (d.Equals("HKCU", StringComparison.OrdinalIgnoreCase)) return (Kind.Registry, RegistryKey(Hkcu + "\\" + m.Groups["rest"].Value, param));
            if (d.Equals("Cert", StringComparison.OrdinalIgnoreCase)) return (Kind.Certificate, p);
            // Env:, Variable:, Function:, Alias:, WSMan: and any other drive.
            throw new Refusal(CommandReasons.Path, d + ":");
        }
        return (Kind.FileSystem, FileSystem(p, param));
    }

    private static string FileSystem(string p, string param)
    {
        // A colon is only a drive letter's (index 1); anything else is a stream or another provider's syntax.
        for (var i = 0; i < p.Length; i++)
            if (p[i] == ':' && i != 1) throw new Refusal(CommandReasons.Path, param);
        if (p.Length >= 2 && p[1] == ':' && !char.IsAsciiLetter(p[0])) throw new Refusal(CommandReasons.Path, param);
        return p;
    }

    /// <summary>A registry path → <c>HKEY_…\a\b</c> (no empty or "." segments); "..", other hives → refused.</summary>
    public static string RegistryKey(string raw, string param)
    {
        var parts = raw.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).Where(s => s != ".").ToList();
        if (parts.Count == 0 || parts.Any(s => s == "..")) throw new Refusal(CommandReasons.Registry, param);
        parts[0] = parts[0].ToUpperInvariant() switch
        {
            "HKLM" or "HKLM:" or Hklm => Hklm,
            "HKCU" or "HKCU:" or Hkcu => Hkcu,
            _ => throw new Refusal(CommandReasons.Registry, parts[0]),
        };
        return string.Join('\\', parts);
    }

    private static bool Under(string path, string prefix) =>
        path.Equals(prefix, StringComparison.OrdinalIgnoreCase) || path.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>The registry rule for a cmdlet (or <c>reg query</c>, <paramref name="cmdlet"/> "reg").</summary>
    public static void Registry(Bound b, string key, string param) =>
        RegistryRule(key, b.Command.Name, b.Strings("Name"), param);

    public static void RegistryRule(string key, string reader, IReadOnlyList<string> valueNames, string param, bool listsValues = false)
    {
        var prefix = RegistryPrefixes.FirstOrDefault(p => Under(key, p)) ?? throw new Refusal(CommandReasons.Registry, key);
        if (RegistryDenied.Any(d => Under(key, d))) throw new Refusal(CommandReasons.Secret, key);
        if (prefix != Guarded) return;
        if (CommandRules.HasWildcard(key)) throw new Refusal(CommandReasons.Registry, key);
        if (!key.Equals(Guarded, StringComparison.OrdinalIgnoreCase)) return;
        // The guarded key itself: only named values that are not secrets (its listing shows every value and child).
        var named = reader is "Get-ItemProperty" or "Get-ItemPropertyValue" or "reg";
        if (reader == "Test-Path") return;
        if (!named || listsValues || valueNames.Count == 0 || valueNames.Any(n => CommandRules.HasWildcard(n) || SecretValues.Contains(n, StringComparer.OrdinalIgnoreCase)))
            throw new Refusal(CommandReasons.Secret, key);
        _ = param;
    }

    /// <summary>Get-Content: one of the fixed logs, with -Tail or -TotalCount ≤ 500, never -Encoding Byte.</summary>
    public static void LogFile(Bound b)
    {
        var paths = b.Strings("Path").Concat(b.Strings("LiteralPath")).ToList();
        if (paths.Count != 1) throw new Refusal(CommandReasons.MissingParameter, "Path");
        var (kind, norm) = Classify(paths[0], "Path");
        var windows = b.Ctx.WindowsFolder();
        var full = norm.Replace('/', '\\');
        if (kind != Kind.FileSystem || CommandRules.HasWildcard(full)
            || !Logs.Any(l => full.Equals(windows + "\\" + l, StringComparison.OrdinalIgnoreCase)))
            throw new Refusal(CommandReasons.ParameterValue, "Path");
        if (!b.Has("Tail") && !b.Has("TotalCount")) throw new Refusal(CommandReasons.MissingParameter, "Tail");
        b.Range("Tail", 0, 500);
        b.Range("TotalCount", 0, 500);
        if (b.Has("Encoding") && b.Strings("Encoding").Any(e => e.Equals("Byte", StringComparison.OrdinalIgnoreCase)))
            throw new Refusal(CommandReasons.ParameterValue, "Encoding");
    }
}
