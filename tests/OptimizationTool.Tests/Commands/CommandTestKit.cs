using System.Text.Json;
using OptimizationTool.Engine.Commands;

namespace OptimizationTool.Tests.Commands;

/// <summary>
/// Drives the classifier from parse fixtures captured once from Windows PowerShell 5.1 (Fixtures/ast-fixtures.json, made by
/// tools/commands/Capture-AstFixtures.ps1 from Fixtures/ast-texts.txt; parse only) or hand-written AST JSON. Never starts PowerShell.
/// </summary>
internal static class CommandTestKit
{
    public static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.FromHours(1));

    public static readonly Dictionary<string, string> Env = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SystemRoot"] = @"C:\Windows", ["windir"] = @"C:\Windows", ["ProgramFiles"] = @"C:\Program Files",
        ["ProgramFiles(x86)"] = @"C:\Program Files (x86)", ["ProgramData"] = @"C:\ProgramData", ["OS"] = "Windows_NT",
        ["PROCESSOR_ARCHITECTURE"] = "AMD64", ["NUMBER_OF_PROCESSORS"] = "8",
        ["USERNAME"] = "jamie", ["USERPROFILE"] = @"C:\Users\jamie", ["Path"] = @"C:\Windows\System32",
    };

    public static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "OptimizationTool.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    private static readonly Lazy<Dictionary<string, string>> Fixtures = new(() =>
    {
        var path = Path.Combine(RepoRoot(), "tests", "OptimizationTool.Tests", "Commands", "Fixtures", "ast-fixtures.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in doc.RootElement.EnumerateArray())
            map[item.GetProperty("text").GetString()!] = item.GetProperty("ast").GetRawText();
        return map;
    });

    public static IReadOnlyDictionary<string, string> AllFixtures => Fixtures.Value;

    /// <summary>The captured parse of <paramref name="text"/> (the test fails if it was not captured).</summary>
    public static PsParse Parse(string text) =>
        Fixtures.Value.TryGetValue(text, out var json) ? PsParse.FromJson(json) : throw new KeyNotFoundException("No fixture for: " + text);

    public static ClassifyContext Context(IReadOnlySet<string>? offered = null) =>
        new(CommandManifest.Default, offered, () => Now, name => Env.TryGetValue(name, out var v) ? v : null, @"C:\Windows");

    public static Classification Classify(string text, IReadOnlySet<string>? offered = null) =>
        new CommandClassifier().Classify(text, Parse(text), Context(offered));

    public static Classification ClassifyJson(string text, string astJson, IReadOnlySet<string>? offered = null) =>
        new CommandClassifier().Classify(text, PsParse.FromJson(astJson), Context(offered));

    // Hand-written AST pieces (format: ParseEmitter's doc comment).
    public static string Root(params string[] statements) =>
        "{\"v\":1,\"statements\":[" + string.Join(',', statements) + "],\"errors\":[],\"requirements\":false,\"usings\":0,\"paramBlock\":false,\"namedBlocks\":false,\"traps\":false,\"truncated\":false}";

    public static string Pipe(params string[] elements) => "{\"t\":\"pipeline\",\"elements\":[" + string.Join(',', elements) + "]}";

    public static string Cmd(string name, params string[] elements) =>
        "{\"t\":\"command\",\"op\":\"Unknown\",\"name\":" + Word(name) + ",\"elements\":[" + string.Join(',', elements) + "],\"redirections\":[]}";

    public static string Word(string value) => "{\"t\":\"string\",\"kind\":\"BareWord\",\"value\":" + JsonSerializer.Serialize(value) + "}";

    public static string Quoted(string value) => "{\"t\":\"string\",\"kind\":\"SingleQuoted\",\"value\":" + JsonSerializer.Serialize(value) + "}";

    public static string Param(string name) => "{\"t\":\"parameter\",\"name\":" + JsonSerializer.Serialize(name) + ",\"text\":" + JsonSerializer.Serialize("-" + name) + ",\"arg\":null}";
}
