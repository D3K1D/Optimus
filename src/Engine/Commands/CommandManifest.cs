using System.Text.Json;

namespace OptimizationTool.Engine.Commands;

/// <summary>
/// What Windows PowerShell 5.1 itself says about the read-only allowlist: the generated half of the manifest
/// (<c>manifest/ps51-readonly.json</c>, embedded; made by <c>tools/commands/New-CommandManifest.ps1</c> on a clean 5.1 with
/// only the system module folder). Per cmdlet its module and every parameter (names, aliases, positions, sets); the native
/// tools found in System32; the 5.1 alias table. The hand-written half, what each command may do, is
/// <see cref="CommandRules"/>. Missing data fails closed: a command not here is not read-only.
/// </summary>
public sealed class CommandManifest
{
    public const string ResourceName = "ps51-readonly.json";

    public required int Version { get; init; }
    public required string WindowsBuild { get; init; }
    public required string PsVersion { get; init; }
    /// <summary>Cmdlets and functions by name (case-insensitive).</summary>
    public required IReadOnlyDictionary<string, ManifestCommand> Cmdlets { get; init; }
    /// <summary>Allowlisted cmdlets the generator did not find on its PC (not offered anywhere until it is regenerated).</summary>
    public required IReadOnlyList<string> Missing { get; init; }
    /// <summary>Native tools by file name (<c>ipconfig.exe</c>), case-insensitive.</summary>
    public required IReadOnlyDictionary<string, ManifestNative> Natives { get; init; }
    /// <summary>Alias → target command (case-insensitive): the default 5.1 table plus aliases the system modules add.</summary>
    public required IReadOnlyDictionary<string, string> Aliases { get; init; }
    /// <summary>How many aliases are in the default table (before any module was imported).</summary>
    public required int DefaultAliasCount { get; init; }

    private static readonly Lazy<CommandManifest> Embedded = new(() =>
    {
        using var s = typeof(CommandManifest).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("The command manifest is not embedded.");
        using var r = new StreamReader(s);
        return Parse(r.ReadToEnd());
    });

    /// <summary>The manifest shipped in this build.</summary>
    public static CommandManifest Default => Embedded.Value;

    /// <summary>Strict read; a missing or mistyped required field throws (the caller fails closed).</summary>
    public static CommandManifest Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var cmdlets = new Dictionary<string, ManifestCommand>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in root.GetProperty("cmdlets").EnumerateArray())
        {
            var parameters = new List<ManifestParameter>();
            foreach (var p in c.GetProperty("parameters").EnumerateArray())
            {
                var sets = new List<ManifestSet>();
                foreach (var s in p.GetProperty("sets").EnumerateArray())
                {
                    sets.Add(new ManifestSet(
                        s.GetProperty("name").GetString()!,
                        s.TryGetProperty("position", out var pos) ? pos.GetInt32() : null,
                        Flag(s, "mandatory"), Flag(s, "fromPipeline"), Flag(s, "fromPipelineByName"), Flag(s, "remaining")));
                }
                parameters.Add(new ManifestParameter(
                    p.GetProperty("name").GetString()!,
                    [.. p.GetProperty("aliases").EnumerateArray().Select(a => a.GetString()!)],
                    p.GetProperty("type").GetString()!,
                    p.GetProperty("switch").GetBoolean(),
                    p.GetProperty("dynamic").GetBoolean(),
                    sets));
            }
            var name = c.GetProperty("name").GetString()!;
            cmdlets[name] = new ManifestCommand(name, c.GetProperty("module").GetString()!, Str(c, "moduleVersion"),
                c.GetProperty("commandType").GetString()!, Str(c, "defaultSet"), parameters);
        }
        var natives = new Dictionary<string, ManifestNative>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in root.GetProperty("natives").EnumerateArray())
        {
            var name = n.GetProperty("name").GetString()!;
            natives[name] = new ManifestNative(name, n.GetProperty("present").GetBoolean(), Str(n, "version"));
        }
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in root.GetProperty("aliases").EnumerateArray())
            aliases[a.GetProperty("name").GetString()!] = a.GetProperty("target").GetString()!;
        return new CommandManifest
        {
            Version = root.GetProperty("version").GetInt32(),
            WindowsBuild = root.GetProperty("windowsBuild").GetString()!,
            PsVersion = root.GetProperty("psVersion").GetString()!,
            Cmdlets = cmdlets,
            Missing = [.. root.GetProperty("missing").EnumerateArray().Select(m => m.GetString()!)],
            Natives = natives,
            Aliases = aliases,
            DefaultAliasCount = root.GetProperty("defaultAliasCount").GetInt32(),
        };

        static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.GetBoolean();
        static string? Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }
}

/// <summary>One cmdlet or function as 5.1 reported it.</summary>
public sealed record ManifestCommand(string Name, string Module, string? ModuleVersion, string CommandType, string? DefaultSet,
    IReadOnlyList<ManifestParameter> Parameters);

/// <summary>One parameter: full name, aliases, .NET type, switch, dynamic (provider) and the sets it belongs to.</summary>
public sealed record ManifestParameter(string Name, IReadOnlyList<string> Aliases, string Type, bool Switch, bool Dynamic,
    IReadOnlyList<ManifestSet> Sets);

/// <summary>A parameter's membership of one set (<c>__AllParameterSets</c> = every set); Position null = named only.</summary>
public sealed record ManifestSet(string Name, int? Position, bool Mandatory, bool FromPipeline, bool FromPipelineByName, bool Remaining);

/// <summary>A native tool: whether <c>%SystemRoot%\System32\&lt;Name&gt;</c> was there, and its version.</summary>
public sealed record ManifestNative(string Name, bool Present, string? Version);
