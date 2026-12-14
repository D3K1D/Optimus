using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace OptimizationTool.Engine.Commands;

// The seams of §21 phase 1 (free read-only commands; contracts/m9-ai-powers.md §21.11). The classifier, the worker, the
// run_command tool and the output filter code against these. JSON shapes are camelCase.

/// <summary>
/// One parse of a command text as PowerShell's own parser saw it (<see cref="ParseEmitter"/>): <see cref="Ast"/> is null when
/// the parser was unavailable or its output unreadable, which fails closed (never read-only). <see cref="Errors"/> are the
/// parser's errors; any error makes the text not read-only.
/// </summary>
public sealed record PsParse(PsAst? Ast, IReadOnlyList<PsParseError> Errors)
{
    /// <summary>The parser could not be used: never read-only.</summary>
    public static readonly PsParse Unavailable = new(null, []);

    /// <summary>The emitter's JSON → a parse; anything unreadable → <see cref="Unavailable"/>.</summary>
    public static PsParse FromJson(string? json)
    {
        var ast = PsAst.Read(json);
        return ast is null ? Unavailable : new PsParse(ast, ast.Errors);
    }
}

/// <summary>One parse error: the parser's ErrorId and where it is (1-based).</summary>
public sealed record PsParseError(string Code, int Line, int Column);

/// <summary>What a classified command does to the PC.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CommandVerdict>))]
public enum CommandVerdict
{
    /// <summary>Every command is on the read-only allowlist in an allowed form: it may run from <see cref="Classification.Spec"/>.</summary>
    [JsonStringEnumMemberName("readOnly")] ReadOnly,
    /// <summary>Anything the classifier cannot place as read-only: it belongs in a plan.</summary>
    [JsonStringEnumMemberName("change")] Change,
    /// <summary>Refused whatever the user approves (phase 1: forbidden characters and <c>\\</c> paths).</summary>
    [JsonStringEnumMemberName("blocked")] Blocked,
}

/// <summary>
/// The classifier's answer. <see cref="Reason"/> is a stable code (see <see cref="CommandReasons"/>), null on ReadOnly;
/// <see cref="Detail"/> names what was refused (a command or parameter name, never user data beyond the command text).
/// <see cref="Spec"/> is set only on ReadOnly and is exactly what runs. <see cref="NeedsAdmin"/>: the read needs
/// administrator rights (it goes to the helper, which classifies it again). <see cref="Commands"/>: the canonical names of
/// the commands seen, in order, as far as classification got.
/// </summary>
public sealed record Classification(
    CommandVerdict Verdict,
    string? Reason,
    string? Detail,
    CommandSpec? Spec,
    bool NeedsAdmin,
    IReadOnlyList<string> Commands);

/// <summary>Classifies command text against the manifest. Pure: the same code runs in the host and in the helper.</summary>
public interface ICommandClassifier
{
    Classification Classify(string text, PsParse parse, ClassifyContext ctx);
}

/// <summary>
/// What classification needs besides the text: the manifest, the commands offered on this PC (null = not known yet, no
/// filtering; otherwise a command not in it → Blocked <c>not_offered</c>, never Change; canonical names as in
/// <see cref="Classification.Commands"/>), and the clock for host-evaluated dates. <see cref="Environment"/> reads the
/// allowlisted environment variables (default: this process's); <see cref="SystemRoot"/> is the Windows folder native
/// tools are resolved under (default: the Windows folder of this process, else <c>C:\Windows</c>).
/// </summary>
public sealed record ClassifyContext(
    CommandManifest Manifest,
    IReadOnlySet<string>? Offered,
    Func<DateTimeOffset> Now,
    Func<string, string?>? Environment = null,
    string? SystemRoot = null)
{
    internal string? Env(string name) => (Environment ?? System.Environment.GetEnvironmentVariable)(name);

    /// <summary>
    /// §21 final R (item 2): the environment the assessed step itself will run with, for every value the step reads at run
    /// time (<c>$env:NAME</c>, <c>%NAME%</c>, the temp path). Null: <see cref="Environment"/>. An administrator step's is
    /// <see cref="StepProgramPath.GuardEnvironment"/> of the helper's from-scratch environment (its folder as <c>.</c>).
    /// <see cref="Environment"/> still places the protected folders, so a step's environment never narrows them.
    /// </summary>
    public Func<string, string?>? StepEnvironment { get; init; }

    internal string? RunEnv(string name) => StepEnvironment is { } step ? step(name) : Env(name);

    /// <summary>
    /// S-follow: whether a file or folder is at a full drive path now (read-only). The guard's S-6 rule tags an overwrite
    /// only when its target is there. Null: can't tell, so every overwrite is tagged (tests and any caller without a disk).
    /// The host and the helper both set <see cref="GuardDisk.Exists"/>, so they read a plan the same way.
    /// </summary>
    public Func<string, bool>? ItemExists { get; init; }

    internal string WindowsFolder()
    {
        if (!string.IsNullOrEmpty(SystemRoot)) return SystemRoot.TrimEnd('\\');
        var w = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows);
        return string.IsNullOrEmpty(w) ? @"C:\Windows" : w.TrimEnd('\\');
    }
}

/// <summary>
/// What runs, built by the classifier from the parse: statements run one after another, each a pipeline of elements. The
/// worker runs it in a locked NoLanguage session with <c>AddCommand</c>/<c>AddParameter</c>; native elements are started by
/// the host from <see cref="SpecElement.Path"/> with <see cref="SpecElement.Argv"/>.
/// </summary>
public sealed record CommandSpec(int Version, IReadOnlyList<SpecStatement> Statements)
{
    public const int CurrentVersion = 1;
}

/// <summary>One pipeline; <see cref="MergeErrors"/>: the text had <c>2&gt;&amp;1</c> on it.</summary>
public sealed record SpecStatement(IReadOnlyList<SpecElement> Pipeline, bool MergeErrors);

/// <summary>Element kinds of a <see cref="CommandSpec"/>.</summary>
public static class SpecKinds
{
    public const string Cmdlet = "cmdlet";
    public const string Native = "native";
}

/// <summary>
/// One pipeline element. Cmdlet: <see cref="Name"/> is the canonical command name, <see cref="Module"/> its module,
/// <see cref="Parameters"/> its bound parameters by full name. Native: <see cref="Name"/> is the file name
/// (<c>ipconfig.exe</c>), <see cref="Path"/> the full System32 path resolved by the host, <see cref="Argv"/> the exact
/// argument list (never re-parsed by a shell).
/// </summary>
public sealed record SpecElement(
    string Kind,
    string Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Module,
    IReadOnlyList<SpecParameter> Parameters,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Path = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Argv = null);

/// <summary>
/// One bound parameter: its full canonical name and its literal value. <see cref="Value"/> absent (null) = a switch that is
/// on. Values are JSON: string, number, bool, array of values, an object for a hashtable (string keys), or a typed literal
/// <c>{"$datetime":"&lt;ISO 8601 round-trip&gt;"}</c> / <c>{"$timespan":"&lt;c format&gt;"}</c> the worker turns into a
/// DateTime / TimeSpan. A hashtable key never starts with <c>$</c>; a value is never JSON null.
/// </summary>
public sealed record SpecParameter(
    string Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonNode? Value = null);

/// <summary>Runs commands for one task (one long-lived Windows PowerShell 5.1 worker; see the build spec).</summary>
public interface ICommandWorker : IAsyncDisposable
{
    /// <summary>Parses the text with the real parser (never executes it).</summary>
    Task<PsParse> ParseAsync(string text, CancellationToken ct);

    /// <summary>Runs exactly <paramref name="spec"/>; <paramref name="lines"/> receives raw output lines as they come.</summary>
    Task<CommandRunResult> RunAsync(CommandSpec spec, CommandRunLimits limits, IProgress<string>? lines, CancellationToken ct);

    /// <summary>The manifest commands that matched this PC when the worker started (canonical names).</summary>
    IReadOnlySet<string> Offered { get; }
}

/// <summary>Starts a worker for a task; null = commands are unavailable on this PC.</summary>
public interface ICommandWorkerFactory
{
    ICommandWorker? Start(string taskId);
}

/// <summary>
/// The classifier's own checks on a native tool's argv, for the runner to apply again just before it starts the tool
/// (defence in depth): the tool's read-only forms (<see cref="NativeRules"/>), no empty argument, no <c>\\</c> path, no
/// forbidden or best-fit character.
/// </summary>
public static class NativeArgvRules
{
    /// <summary>Whether the classifier knows <paramref name="file"/> (a bare file name such as <c>ipconfig.exe</c>).</summary>
    public static bool IsKnown(string file) => NativeRules.Tools.ContainsKey(file);

    /// <summary>Null when <paramref name="argv"/> is a free read-only form of <paramref name="file"/>; else a
    /// <see cref="CommandReasons"/> code. Never throws.</summary>
    public static string? Check(string file, IReadOnlyList<string> argv)
    {
        if (!NativeRules.Tools.TryGetValue(file, out var rule)) return CommandReasons.NotAllowed;
        try
        {
            foreach (var a in argv)
            {
                if (string.IsNullOrEmpty(a)) return CommandReasons.NativeArgument;
                if (CommandClassifier.LooksUnc(a)) return CommandReasons.UncPath;
                if (CommandClassifier.ForbiddenCharacter(a) is not null || a.IndexOfAny(CommandClassifier.BestFit) >= 0) return CommandReasons.NativeArgument;
            }
            rule(argv);
            return null;
        }
        catch (Refusal r) { return r.Reason; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return CommandReasons.Internal; }
    }
}

/// <summary>Runaway protection for one command.</summary>
public sealed record CommandRunLimits(TimeSpan Timeout, int MaxOutputBytes);

/// <summary>How a run ended.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CommandRunState>))]
public enum CommandRunState
{
    [JsonStringEnumMemberName("done")] Done,
    [JsonStringEnumMemberName("failed")] Failed,
    [JsonStringEnumMemberName("timed_out")] TimedOut,
    [JsonStringEnumMemberName("stopped")] Stopped,
    [JsonStringEnumMemberName("not_started")] NotStarted,
}

/// <summary>A run's result. <see cref="Output"/> is raw and unfiltered (never sent anywhere before the output filter).</summary>
public sealed record CommandRunResult(CommandRunState State, int? ExitCode, string Output, bool Truncated, string? Code);

/// <summary>The classifier's stable reason codes (Change and Blocked).</summary>
public static class CommandReasons
{
    public const string Empty = "empty";
    public const string ForbiddenCharacter = "forbidden_character";
    public const string UncPath = "unc_path";
    public const string ParserUnavailable = "parser_unavailable";
    public const string ParseError = "parse_error";
    public const string TooLarge = "too_large";
    public const string TooManyStatements = "too_many_statements";
    public const string Language = "language";
    public const string Assignment = "assignment";
    public const string Redirection = "redirection";
    public const string CallOperator = "call_operator";
    public const string CommandName = "command_name";
    public const string NotAllowed = "not_allowed";
    public const string NestedShell = "nested_shell";
    public const string NotOffered = "not_offered";
    public const string Secret = "secret";
    public const string SideEffect = "side_effect";
    public const string UnknownParameter = "unknown_parameter";
    public const string AmbiguousParameter = "ambiguous_parameter";
    public const string ParameterDenied = "parameter_denied";
    public const string ParameterValue = "parameter_value";
    public const string MissingParameter = "missing_parameter";
    public const string MissingValue = "missing_value";
    public const string Positional = "positional";
    public const string NotLiteral = "not_literal";
    public const string ScriptBlock = "script_block";
    public const string MethodCall = "method_call";
    public const string Type = "type";
    public const string Variable = "variable";
    public const string Splatting = "splatting";
    public const string NativeArgument = "native_argument";
    public const string StopParsing = "stop_parsing";
    public const string UnknownNode = "unknown_node";
    public const string Path = "path";
    public const string Registry = "registry";
    public const string Pipeline = "pipeline";
    /// <summary>The classifier itself failed (a bug): fail closed.</summary>
    public const string Internal = "internal";
}
