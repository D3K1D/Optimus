using System.Text;
using System.Text.RegularExpressions;

namespace OptimizationTool.Engine.Commands;

/// <summary>
/// The command text of a nested <c>powershell -Command "…"</c> (§21 review B7), read into the guard's own parse nodes so
/// the same guard assesses it. The guard has no parser of its own, so this reads only the plain form: commands with
/// bare, single- or double-quoted arguments and switches, joined by <c>|</c>, <c>;</c> and new lines; <c>$env:NAME</c>,
/// <c>$true</c>, <c>$false</c> and <c>$null</c>; and <c>{word}</c> for a native tool (bcdedit's <c>{current}</c>).
/// Anything else (variables, sub-expressions, script blocks, splatting, arrays, redirections, escapes, keywords,
/// comments) is not read: null, and the caller treats the text as unread (Danger at least).
/// </summary>
internal static class StepGuardNested
{
    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "begin", "break", "catch", "class", "continue", "data", "define", "do", "dynamicparam", "else", "elseif", "end", "enum",
        "exit", "filter", "finally", "for", "foreach", "from", "function", "hidden", "if", "in", "param", "process", "return",
        "static", "switch", "throw", "trap", "try", "until", "using", "var", "while", "workflow", "parallel", "sequence", "inlinescript",
        "configuration",
    };

    private static readonly Regex BraceWord = new(@"^\{[A-Za-z0-9_\-]+\}$", RegexOptions.CultureInvariant);
    private static readonly Regex EnvName = new(@"^[A-Za-z0-9_]+", RegexOptions.CultureInvariant);

    private sealed record Token(string Value, bool Quoted, bool DoubleQuoted, string Raw);

    /// <summary>The statements of <paramref name="text"/> (pipelines of commands), or null when it is not the plain form.
    /// <paramref name="env"/>: an environment variable's value as the guard knows it (null: unknown → not read).</summary>
    public static List<PsNode>? Read(string text, Func<string, string?> env)
    {
        var statements = new List<PsNode>();
        var pipeline = new List<PsNode>();
        var command = new List<Token>();
        var i = 0;
        while (true)
        {
            // Between tokens.
            while (i < text.Length && text[i] is ' ' or '\t') i++;
            if (i >= text.Length || text[i] is ';' or '\n' or '\r' or '|')
            {
                var end = i >= text.Length ? '\0' : text[i];
                if (end == '|' && i + 1 < text.Length && text[i + 1] == '|') return null;
                if (command.Count > 0)
                {
                    if (Command(command, pipeline.Count == 0) is not { } node) return null;
                    pipeline.Add(node);
                    command.Clear();
                }
                else if (end == '|')
                {
                    return null; // "| x": a pipe with nothing before it
                }
                if (end != '|')
                {
                    if (pipeline.Count > 0) statements.Add(new PsPipeline([.. pipeline]));
                    pipeline.Clear();
                }
                if (i >= text.Length) break;
                i++;
                if (end == '|')
                {
                    // A pipe must be followed by a command on the same statement.
                    var j = i;
                    while (j < text.Length && text[j] is ' ' or '\t') j++;
                    if (j >= text.Length || text[j] is ';' or '\n' or '\r' or '|') return null;
                }
                continue;
            }
            if (ReadToken(text, ref i, env) is not { } token) return null;
            command.Add(token);
        }
        return statements.Count == 0 ? null : statements;
    }

    private static Token? ReadToken(string text, ref int i, Func<string, string?> env)
    {
        var start = i;
        var sb = new StringBuilder();
        var quoted = false;
        var dq = false;
        if (text[i] == '{')
        {
            var close = text.IndexOf('}', i);
            if (close < 0) return null;
            var word = text[i..(close + 1)];
            var after = close + 1;
            if (!BraceWord.IsMatch(word) || (after < text.Length && !Ends(text[after]))) return null;
            i = after;
            return new Token(word, false, false, word);
        }
        if (text[i] is '#' or '[' or ',') return null;
        while (i < text.Length && !Ends(text[i]))
        {
            var c = text[i];
            switch (c)
            {
                case '\'':
                {
                    quoted = true;
                    i++;
                    while (true)
                    {
                        if (i >= text.Length) return null;
                        if (text[i] == '\'' || text[i] is '‘' or '’' or '‚' or '‛')
                        {
                            if (i + 1 < text.Length && text[i + 1] == text[i]) { sb.Append('\''); i += 2; continue; }
                            i++;
                            break;
                        }
                        sb.Append(text[i++]);
                    }
                    continue;
                }
                case '"' or '“' or '”' or '„':
                {
                    quoted = true;
                    dq = true;
                    i++;
                    while (true)
                    {
                        if (i >= text.Length) return null;
                        var x = text[i];
                        if (x is '"' or '“' or '”' or '„')
                        {
                            if (i + 1 < text.Length && text[i + 1] is '"' or '“' or '”' or '„') { sb.Append('"'); i += 2; continue; }
                            i++;
                            break;
                        }
                        if (x == '`') return null;
                        if (x == '$')
                        {
                            if (Dollar(text, ref i, env, inString: true) is not { } v) return null;
                            sb.Append(v);
                            continue;
                        }
                        sb.Append(x);
                        i++;
                    }
                    continue;
                }
                case '$':
                    if (Dollar(text, ref i, env, inString: false) is not { } value) return null;
                    sb.Append(value);
                    continue;
                case '`' or '(' or ')' or '{' or '}' or '@' or ',' or '&' or '>' or '<':
                    return null;
                default:
                    sb.Append(c);
                    i++;
                    continue;
            }
        }
        return new Token(sb.ToString(), quoted, dq, text[start..i]);
    }

    private static bool Ends(char c) => c is ' ' or '\t' or ';' or '\n' or '\r' or '|';

    /// <summary><c>$env:NAME</c>, <c>${env:NAME}</c>, and as a whole bare word <c>$true</c>, <c>$false</c>, <c>$null</c>.</summary>
    private static string? Dollar(string text, ref int i, Func<string, string?> env, bool inString)
    {
        var rest = text[(i + 1)..];
        if (rest.StartsWith("{env:", StringComparison.OrdinalIgnoreCase))
        {
            var close = rest.IndexOf('}');
            if (close < 0) return null;
            var name = rest[5..close];
            if (name.Length == 0 || env(name) is not { } v) return null;
            i += 1 + close + 1;
            return v;
        }
        if (rest.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
        {
            var m = EnvName.Match(rest[4..]);
            if (!m.Success || env(m.Value) is not { } v) return null;
            i += 1 + 4 + m.Length;
            return v;
        }
        if (inString) return null;
        foreach (var (word, value) in new[] { ("true", "True"), ("false", "False"), ("null", "") })
        {
            if (!rest.StartsWith(word, StringComparison.OrdinalIgnoreCase)) continue;
            var after = 1 + word.Length;
            if (i + after < text.Length && !Ends(text[i + after])) continue;
            i += after;
            return value;
        }
        return null;
    }

    private static PsNode? Command(List<Token> tokens, bool first)
    {
        var name = tokens[0];
        if (name.Value.Length == 0) return null;
        if (name.Quoted || char.IsAsciiDigit(name.Value[0]))
        {
            // A value at the head of a pipeline ('C:\x' | Remove-Item) is an expression; anything after it is not read.
            if (!first || tokens.Count > 1) return null;
            return new PsCommandExpression(new PsString(name.DoubleQuoted ? "DoubleQuoted" : "SingleQuoted", name.Value), []);
        }
        if (name.Value[0] is '-' or '.' && name.Value.Length == 1) return null;
        if (name.Value.StartsWith('-') || Keywords.Contains(name.Value)) return null;
        var elements = new List<PsNode>();
        foreach (var t in tokens.Skip(1))
        {
            if (!t.Quoted && t.Value.Length > 1 && t.Value[0] == '-' && (char.IsAsciiLetter(t.Value[1]) || t.Value[1] == '?'))
            {
                var colon = t.Value.IndexOf(':');
                elements.Add(colon > 0
                    ? new PsParameter(t.Value[1..colon], t.Raw, new PsString("BareWord", t.Value[(colon + 1)..]))
                    : new PsParameter(t.Value[1..], t.Raw, null));
                continue;
            }
            if (!t.Quoted && t.Value.StartsWith("--", StringComparison.Ordinal)) return null; // --% and --
            elements.Add(new PsString(t.Quoted ? (t.DoubleQuoted ? "DoubleQuoted" : "SingleQuoted") : "BareWord", t.Value));
        }
        return new PsCommand("Unknown", new PsString("BareWord", name.Value), elements, []);
    }
}
