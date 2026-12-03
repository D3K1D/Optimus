using System.Text.Json;

namespace OptimizationTool.Engine.Commands;

/// <summary>
/// The parse of one command text as emitted by <see cref="ParseEmitter"/> (the JSON format is written down there).
/// <see cref="Statements"/> are the script's top-level statements. The flags mark script-level features the classifier
/// refuses outright: <c>#requires</c> (<see cref="Requirements"/>), <c>using</c> statements, a <c>param</c> block, named
/// blocks (<c>begin</c>/<c>process</c>/<c>end</c>/<c>dynamicparam</c>), traps, and output cut by the emitter's caps.
/// </summary>
public sealed record PsAst(
    int Version,
    IReadOnlyList<PsNode> Statements,
    IReadOnlyList<PsParseError> Errors,
    bool Requirements,
    int Usings,
    bool ParamBlock,
    bool NamedBlocks,
    bool Traps,
    bool Truncated)
{
    public const int CurrentVersion = 1;

    /// <summary>
    /// Strict read of the emitter's JSON. Unknown fields are ignored; a missing or mistyped required field, an unexpected
    /// version, or nesting past the cap → null (fail closed). A node whose <c>t</c> is not known here becomes
    /// <see cref="PsUnknown"/>, which the classifier refuses.
    /// </summary>
    public static PsAst? Read(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 256 });
            return PsAstReader.Root(doc.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }
}

/// <summary>A node of the parse. Statements, pipeline elements, redirections and expressions share this base.</summary>
public abstract record PsNode;

// Statements.
/// <summary>A pipeline (PipelineAst): its elements are <see cref="PsCommand"/> or <see cref="PsCommandExpression"/>.</summary>
public sealed record PsPipeline(IReadOnlyList<PsNode> Elements) : PsNode;
// Bodies (Left/Right, Statements, Children, Location) were added for the step guard after part A's fixtures were captured:
// null = not emitted (older JSON), which the guard treats as unseen. The classifier refuses these nodes whatever they hold.

/// <summary>An assignment statement (any operator): <see cref="Left"/> an expression, <see cref="Right"/> a statement.</summary>
public sealed record PsAssignment(string Operator, PsNode? Left = null, PsNode? Right = null) : PsNode;
/// <summary>Any other statement (loops, if, function, try, trap, data, configuration, using, throw, …), by AST type name;
/// <see cref="Statements"/>: everything under it (ParseEmitter's "Bodies").</summary>
public sealed record PsStatement(string Kind, IReadOnlyList<PsNode>? Statements = null) : PsNode;

// Pipeline elements.
/// <summary>A command (CommandAst). <see cref="InvocationOperator"/>: <c>Unknown</c> (none), <c>Ampersand</c> or <c>Dot</c>.</summary>
public sealed record PsCommand(string InvocationOperator, PsNode Name, IReadOnlyList<PsNode> Elements, IReadOnlyList<PsNode> Redirections) : PsNode;
/// <summary>An expression used as a pipeline element (CommandExpressionAst).</summary>
public sealed record PsCommandExpression(PsNode Expression, IReadOnlyList<PsNode> Redirections) : PsNode;
/// <summary>A parameter (CommandParameterAst) as written (name without the dash); <see cref="Argument"/>: <c>-Name:value</c>.</summary>
public sealed record PsParameter(string Name, string Text, PsNode? Argument) : PsNode;
/// <summary><c>&gt;</c>, <c>&gt;&gt;</c>, <c>2&gt;</c> … to a file (<see cref="Location"/>: the target expression).</summary>
public sealed record PsFileRedirection(string From, bool Append, PsNode? Location = null) : PsNode;
/// <summary><c>2&gt;&amp;1</c> and the like.</summary>
public sealed record PsMergeRedirection(string From, string To) : PsNode;

// Expressions.
/// <summary>A constant string; <see cref="Kind"/> is PowerShell's StringConstantType (BareWord, SingleQuoted, DoubleQuoted, …).</summary>
public sealed record PsString(string Kind, string Value) : PsNode;
/// <summary>A string with nested expressions; <see cref="Text"/> is the source text with quotes, offsets are into it.</summary>
public sealed record PsExpandable(string Kind, string Value, string Text, IReadOnlyList<PsNested> Nested) : PsNode;
/// <summary>One nested expression of an expandable string: [Start, End) in the string's source text.</summary>
public sealed record PsNested(int Start, int End, PsNode Expression);
/// <summary>A number constant: its .NET type name (Int32, Int64, Double, Decimal), invariant value text and source text.</summary>
public sealed record PsNumber(string Type, string Value, string Text) : PsNode;
/// <summary><c>a, b, c</c>.</summary>
public sealed record PsArray(IReadOnlyList<PsNode> Items) : PsNode;
/// <summary><c>@( … )</c>.</summary>
public sealed record PsArrayExpression(IReadOnlyList<PsNode> Statements) : PsNode;
/// <summary><c>$( … )</c>.</summary>
public sealed record PsSubExpression(IReadOnlyList<PsNode> Statements) : PsNode;
/// <summary><c>( … )</c>: one pipeline or assignment.</summary>
public sealed record PsParen(PsNode Pipeline) : PsNode;
/// <summary><c>@{ k = v }</c>: keys are expressions, values statements.</summary>
public sealed record PsHashtable(IReadOnlyList<PsPair> Pairs) : PsNode;
public sealed record PsPair(PsNode Key, PsNode Value);
/// <summary>A variable: <see cref="Path"/> as written (<c>env:SystemRoot</c>, <c>C:\x</c>), <see cref="Drive"/> when drive-qualified.</summary>
public sealed record PsVariable(string Path, string? Drive, bool Unscoped, bool Splatted) : PsNode;
/// <summary>A property read (<c>x.Name</c>, <c>[t]::Name</c>).</summary>
public sealed record PsMember(bool Static, PsNode Target, PsNode Member) : PsNode;
/// <summary>A method call (<c>x.M(…)</c>, <c>[t]::M(…)</c>).</summary>
public sealed record PsInvoke(bool Static, PsNode Target, PsNode Member, IReadOnlyList<PsNode> Arguments) : PsNode;
/// <summary>A type literal <c>[name]</c>; <see cref="Name"/> as written (TypeName.FullName).</summary>
public sealed record PsType(string Name) : PsNode;
/// <summary>A cast <c>[type]child</c>.</summary>
public sealed record PsConvert(string Type, PsNode Child) : PsNode;
/// <summary>A script block literal (never read-only in v1); <see cref="Statements"/>: its body (every named block).</summary>
public sealed record PsScriptBlock(IReadOnlyList<PsNode>? Statements = null) : PsNode;
/// <summary>A binary operator (<see cref="Operator"/> is PowerShell's TokenKind name: Plus, DotDot, Join, Format, …).</summary>
public sealed record PsBinary(string Operator, PsNode Left, PsNode Right) : PsNode;
/// <summary>A unary operator (TokenKind name: Minus, Comma, Not, …).</summary>
public sealed record PsUnary(string Operator, PsNode Child) : PsNode;
/// <summary>Any node the emitter or this reader does not model, or a cap (<c>depth</c>, <c>limit</c>): always refused by
/// the classifier. <see cref="Children"/>: what is under it, when the emitter could show it.</summary>
public sealed record PsUnknown(string Kind, IReadOnlyList<PsNode>? Children = null) : PsNode;

internal static class PsAstReader
{
    public static PsAst Root(JsonElement e)
    {
        Obj(e);
        var version = Int(e, "v");
        if (version != PsAst.CurrentVersion) throw new FormatException("version");
        var statements = List(e, "statements", Node);
        var errors = List(e, "errors", x => new PsParseError(Str(x, "code"), Int(x, "line"), Int(x, "column")));
        return new PsAst(version, statements, errors, Bool(e, "requirements"), Int(e, "usings"), Bool(e, "paramBlock"),
            Bool(e, "namedBlocks"), Bool(e, "traps"), Bool(e, "truncated"));
    }

    private static PsNode Node(JsonElement e)
    {
        Obj(e);
        var t = Str(e, "t");
        return t switch
        {
            "pipeline" => new PsPipeline(List(e, "elements", Node)),
            "assign" => new PsAssignment(Str(e, "op"), OptNode(e, "left"), OptNode(e, "right")),
            "statement" => new PsStatement(Str(e, "kind"), OptList(e, "statements")),
            "command" => new PsCommand(Str(e, "op"), Node(Get(e, "name")), List(e, "elements", Node), List(e, "redirections", Node)),
            "expression" => new PsCommandExpression(Node(Get(e, "expr")), List(e, "redirections", Node)),
            "parameter" => new PsParameter(Str(e, "name"), Str(e, "text"), OptNode(e, "arg")),
            "fileRedirection" => new PsFileRedirection(Str(e, "from"), Bool(e, "append"), OptNode(e, "location")),
            "mergeRedirection" => new PsMergeRedirection(Str(e, "from"), Str(e, "to")),
            "string" => new PsString(Str(e, "kind"), Str(e, "value")),
            "expandable" => new PsExpandable(Str(e, "kind"), Str(e, "value"), Str(e, "text"),
                List(e, "nested", x => new PsNested(Int(x, "start"), Int(x, "end"), Node(Get(x, "expr"))))),
            "number" => new PsNumber(Str(e, "type"), Str(e, "value"), Str(e, "text")),
            "array" => new PsArray(List(e, "items", Node)),
            "arrayExpr" => new PsArrayExpression(List(e, "statements", Node)),
            "subExpr" => new PsSubExpression(List(e, "statements", Node)),
            "paren" => new PsParen(Node(Get(e, "pipeline"))),
            "hashtable" => new PsHashtable(List(e, "pairs", x => new PsPair(Node(Get(x, "key")), Node(Get(x, "value"))))),
            "variable" => new PsVariable(Str(e, "path"), OptStr(e, "drive"), Bool(e, "unscoped"), Bool(e, "splatted")),
            "member" => new PsMember(Bool(e, "static"), Node(Get(e, "target")), Node(Get(e, "member"))),
            "invoke" => new PsInvoke(Bool(e, "static"), Node(Get(e, "target")), Node(Get(e, "member")), List(e, "args", Node)),
            "type" => new PsType(Str(e, "name")),
            "convert" => new PsConvert(Str(e, "type"), Node(Get(e, "child"))),
            "scriptBlock" => new PsScriptBlock(OptList(e, "statements")),
            "binary" => new PsBinary(Str(e, "op"), Node(Get(e, "left")), Node(Get(e, "right"))),
            "unary" => new PsUnary(Str(e, "op"), Node(Get(e, "child"))),
            "unknown" => new PsUnknown(Str(e, "kind"), OptList(e, "children")),
            _ => new PsUnknown("t:" + t),
        };
    }

    /// <summary>An optional list of nodes (added fields): absent or null → null; present but not an array → unreadable.</summary>
    private static List<PsNode>? OptList(JsonElement e, string name) =>
        !e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null ? null : List(e, name, Node);

    private static void Obj(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) throw new FormatException("object");
    }

    private static JsonElement Get(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v : throw new FormatException(name);

    private static string Str(JsonElement e, string name)
    {
        var v = Get(e, name);
        return v.ValueKind == JsonValueKind.String ? v.GetString()! : throw new FormatException(name);
    }

    private static string? OptStr(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        return v.ValueKind == JsonValueKind.String ? v.GetString() : throw new FormatException(name);
    }

    private static PsNode? OptNode(JsonElement e, string name) =>
        !e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null ? null : Node(v);

    private static int Int(JsonElement e, string name)
    {
        var v = Get(e, name);
        return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : throw new FormatException(name);
    }

    private static bool Bool(JsonElement e, string name)
    {
        var v = Get(e, name);
        return v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => throw new FormatException(name) };
    }

    private static List<T> List<T>(JsonElement e, string name, Func<JsonElement, T> item)
    {
        var v = Get(e, name);
        if (v.ValueKind != JsonValueKind.Array) throw new FormatException(name);
        var list = new List<T>(v.GetArrayLength());
        foreach (var x in v.EnumerateArray()) list.Add(item(x));
        return list;
    }
}
