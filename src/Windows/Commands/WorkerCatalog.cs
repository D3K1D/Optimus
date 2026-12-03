using System.Text.Json.Nodes;
using OptimizationTool.Engine.Commands;

namespace OptimizationTool.Windows.Commands;

/// <summary>One command as the local Get-Command reported it (the worker's <c>describe</c>).</summary>
internal sealed record LocalCommand(string Name, string Module, string? ModuleBase, string? ModulePath, string CommandType, IReadOnlyList<string> Parameters);

/// <summary>
/// What this PC offers (§21.11 item 1; the backlog's "Accepted runtime design"): the manifest cmdlets whose local
/// Get-Command matches by name, module and parameter names, from a module under the System32 PowerShell folder; and the
/// manifest's native tools the classifier knows that are plain files in the host's own System32. Plus where each offered
/// cmdlet's module is, so a run imports it by full path. Anything that does not match is not offered (fail closed).
/// </summary>
internal sealed class WorkerCatalog
{
    /// <summary>The snap-in of the core commands (present in every runspace, no module folder).</summary>
    public const string CoreModule = "Microsoft.PowerShell.Core";
    public const string UtilityModule = "Microsoft.PowerShell.Utility";
    public const string ManagementModule = "Microsoft.PowerShell.Management";

    /// <summary>
    /// Modules whose own script code calls commands of other allowlisted modules (found by scanning their .psm1/.ps1 files on
    /// Windows 11 26200): with autoloading off, a run that imports the first imports these too. Get-NetIPConfiguration calls
    /// New-CimSession and Get-NetAdapter; BitLocker and Storage call Get-CimInstance.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string[]> Dependencies = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["BitLocker"] = ["CimCmdlets", "Storage"],
        ["Storage"] = ["CimCmdlets"],
        ["NetTCPIP"] = ["CimCmdlets", "DnsClient", "NetAdapter", "NetConnection", "NetSecurity"],
    };

    /// <summary>
    /// The modules a run of commands from <paramref name="modules"/> imports, in import order: Utility and Management first,
    /// then each module after its dependencies (with autoloading off, a module whose own load code calls another module's
    /// command fails to export anything when that module is not loaded yet). Never Core.
    /// </summary>
    public static IReadOnlyList<string> Closure(IEnumerable<string> modules)
    {
        var order = new List<string> { UtilityModule, ManagementModule };
        var done = new HashSet<string>(order, StringComparer.OrdinalIgnoreCase) { CoreModule };
        void Visit(string m, int depth)
        {
            if (depth > 8 || done.Contains(m)) return;
            if (Dependencies.TryGetValue(m, out var deps)) foreach (var d in deps) Visit(d, depth + 1);
            if (done.Add(m)) order.Add(m);
        }
        foreach (var m in modules.Order(StringComparer.OrdinalIgnoreCase)) Visit(m, 0);
        return order;
    }

    /// <summary>Commands every run needs: the appended formatter, and the head of a host-evaluated expression.</summary>
    public static readonly string[] Required = ["Out-String", "Write-Output"];

    public required IReadOnlySet<string> Offered { get; init; }
    /// <summary>Offered cmdlet name → its module name.</summary>
    public required IReadOnlyDictionary<string, string> CmdletModules { get; init; }
    /// <summary>Module name → the module's own file as Get-Command loaded it (full path under the System32 PowerShell folder), for every module an offered cmdlet comes from.</summary>
    public required IReadOnlyDictionary<string, string> ModulePaths { get; init; }

    /// <summary>The names to describe: every manifest cmdlet.</summary>
    public static IReadOnlyList<string> Names(CommandManifest manifest) => [.. manifest.Cmdlets.Keys.Order(StringComparer.Ordinal)];

    /// <summary>The describe result's commands; null when the frame is not shaped as expected.</summary>
    public static IReadOnlyList<LocalCommand>? ReadDescribe(JsonObject frame)
    {
        if (frame["commands"] is not JsonArray commands) return null;
        var list = new List<LocalCommand>();
        foreach (var c in commands)
        {
            if (c is not JsonObject o) return null;
            var name = Str(o, "name");
            var module = Str(o, "module");
            if (name is null || module is null || o["parameters"] is not JsonArray ps) return null;
            var parameters = new List<string>();
            foreach (var p in ps)
            {
                if (p is not JsonValue v || !v.TryGetValue<string>(out var s)) return null;
                parameters.Add(s);
            }
            list.Add(new LocalCommand(name, module, Str(o, "base"), Str(o, "path"), Str(o, "type") ?? "", parameters));
        }
        return list;

        static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    }

    /// <summary>
    /// The pure comparison. Null when the commands every run needs (<see cref="Required"/>) are not offered: then nothing
    /// can run and the worker is unavailable.
    /// </summary>
    public static WorkerCatalog? Compute(CommandManifest manifest, IReadOnlyList<LocalCommand> local, string systemDirectory, Func<string, bool> isPlainFile)
    {
        var psFolder = WorkerBootstrap.PowerShellFolder(systemDirectory).TrimEnd('\\') + "\\";
        var byName = new Dictionary<string, LocalCommand>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in local) byName.TryAdd(c.Name, c);

        var offered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cmdletModules = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var modulePaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, m) in manifest.Cmdlets)
        {
            if (!byName.TryGetValue(name, out var c)) continue;
            if (!c.Name.Equals(m.Name, StringComparison.OrdinalIgnoreCase) || !c.Module.Equals(m.Module, StringComparison.OrdinalIgnoreCase)) continue;
            if (c.CommandType is not ("Cmdlet" or "Function")) continue;
            if (!SameNames(m.Parameters.Select(p => p.Name), c.Parameters)) continue;
            string? path = null;
            if (m.Module.Equals(CoreModule, StringComparison.OrdinalIgnoreCase))
            {
                if (c.ModuleBase is not null && !Under(c.ModuleBase, psFolder)) continue;
            }
            else
            {
                if (c.ModuleBase is null || !Under(c.ModuleBase, psFolder) || c.ModulePath is null || !Under(c.ModulePath, psFolder)) continue;
                path = c.ModulePath;
                if (modulePaths.TryGetValue(m.Module, out var known) && !known.Equals(path, StringComparison.OrdinalIgnoreCase)) continue;
            }
            offered.Add(m.Name);
            cmdletModules[m.Name] = m.Module;
            if (path is not null) modulePaths[m.Module] = path;
        }
        if (Required.Any(r => !offered.Contains(r))) return null;
        if (!modulePaths.ContainsKey(UtilityModule)) return null;
        // Management's format data serves Microsoft's own views (Get-Location); it is imported even when none of its cmdlets is offered.
        if (!modulePaths.ContainsKey(ManagementModule))
        {
            var management = Path.Combine(WorkerBootstrap.ModuleFolder(systemDirectory), ManagementModule, ManagementModule + ".psd1");
            modulePaths[ManagementModule] = management;
        }

        foreach (var (name, n) in manifest.Natives)
        {
            if (!n.Present || !NativeArgvRules.IsKnown(name)) continue;
            if (!NativeTools.IsBareExe(name)) continue;
            if (isPlainFile(Path.Combine(systemDirectory, name))) offered.Add(name.ToLowerInvariant());
        }
        return new WorkerCatalog { Offered = offered, CmdletModules = cmdletModules, ModulePaths = modulePaths };
    }

    private static bool SameNames(IEnumerable<string> expected, IEnumerable<string> actual)
    {
        var a = new HashSet<string>(expected, StringComparer.OrdinalIgnoreCase);
        var b = new HashSet<string>(actual, StringComparer.OrdinalIgnoreCase);
        return a.SetEquals(b);
    }

    private static bool Under(string path, string folder)
    {
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        return (full.TrimEnd('\\') + "\\").StartsWith(folder, StringComparison.OrdinalIgnoreCase) && !full.Contains("..", StringComparison.Ordinal);
    }
}
