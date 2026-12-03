using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OptimizationTool.Engine.Commands;

/// <summary>
/// Decides whether command text is a free read-only command (contracts/m9-ai-powers.md §21.11 items 1, 2, 7; the
/// researcher's readonly-commands.md §1 and §4) and, if it is, builds the <see cref="CommandSpec"/> that runs. Fail closed:
/// anything not placed is a Change. Blocked here only for control/format characters and <c>\\</c> paths (the rest of the
/// block list is phase 2). Pure and Windows-free: the host and the helper run this same code with the same manifest.
/// <para>Order: characters, the parse (unavailable, <c>\\</c> paths anywhere, errors, script-level features), at most
/// <see cref="MaxStatements"/> statements, then per pipeline element: no call operator, a bareword name resolved through the
/// 5.1 alias table to an allowlisted cmdlet or a native tool by exact file name, parameters bound against the manifest
/// (full names, unique prefixes, aliases, positions), every value a literal or one the host evaluates itself, then the
/// command's own rules (<see cref="CommandRules"/>, <see cref="NativeRules"/>).</para>
/// </summary>
public sealed class CommandClassifier : ICommandClassifier
{
    public const int MaxStatements = 5;
    public const int MaxTextLength = 4096;
    public const int MaxRange = 10_000;
    public const int MaxString = 32_768;
    public const int MaxItems = 10_001;

    public Classification Classify(string text, PsParse parse, ClassifyContext ctx)
    {
        var commands = new List<string>();
        try
        {
            var run = new Run(ctx, commands);
            var spec = run.Go(text, parse);
            return new Classification(CommandVerdict.ReadOnly, null, null, spec, run.Admin, Distinct(commands));
        }
        catch (Refusal r)
        {
            return new Classification(r.Blocked ? CommandVerdict.Blocked : CommandVerdict.Change, r.Reason, r.Detail, null, false, Distinct(commands));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new Classification(CommandVerdict.Change, CommandReasons.Internal, null, null, false, Distinct(commands));
        }
    }

    private static List<string> Distinct(List<string> names) => [.. names.Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>A path Windows would open over the network (UNC, <c>\\?\</c>, <c>\\.\</c>, <c>//</c>, <c>\??\</c>): two
    /// slashes at the start of the text or right after a delimiter (so <c>C:\\x</c>, <c>url=http://</c> count too).</summary>
    public static bool LooksUnc(string s)
    {
        for (var i = 0; i + 1 < s.Length; i++)
        {
            if (s[i] is not ('\\' or '/') || s[i + 1] is not ('\\' or '/')) continue;
            if (i == 0) return true;
            var p = s[i - 1];
            if (!(char.IsLetterOrDigit(p) || p is '.' or '_' or '-' or '$' or '~')) return true;
        }
        return s.Contains(@"\??\", StringComparison.Ordinal) || s.Contains("/??/", StringComparison.Ordinal);
    }

    /// <summary>The first forbidden character's code point, or null: controls other than tab/CR/LF, Unicode format
    /// characters (bidi, zero-width), line/paragraph separators, unpaired surrogates.</summary>
    public static int? ForbiddenCharacter(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '\t' or '\r' or '\n') continue;
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                var cat = CharUnicodeInfo.GetUnicodeCategory(text, i);
                if (cat == UnicodeCategory.Format) return char.ConvertToUtf32(c, text[i + 1]);
                i++;
                continue;
            }
            switch (char.GetUnicodeCategory(c))
            {
                case UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
                    or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Surrogate:
                    return c;
            }
        }
        return null;
    }

    /// <summary>Characters an ANSI program's best-fit conversion turns into a slash or a quote ("WorstFit"): never in a native argument.</summary>
    internal static readonly char[] BestFit =['\uFF02', '\uFF07', '\uFF0F', '\uFF3C', '\u2215', '\u2216', '\u2044', '\u29F5', '\u29F8', '\u29F9', '\uFE68'];

    private sealed class PsNullValue { public static readonly PsNullValue Instance = new(); }

    private sealed class Table : List<KeyValuePair<string, object>>;

    private sealed class Run(ClassifyContext ctx, List<string> commands)
    {
        public bool Admin { get; private set; }

        public CommandSpec Go(string text, PsParse parse)
        {
            if (string.IsNullOrWhiteSpace(text)) throw new Refusal(CommandReasons.Empty);
            if (text.Length > MaxTextLength) throw new Refusal(CommandReasons.TooLarge);
            if (ForbiddenCharacter(text) is { } bad) throw new Refusal(CommandReasons.ForbiddenCharacter, "U+" + bad.ToString("X4", CultureInfo.InvariantCulture), blocked: true);
            var ast = parse.Ast ?? throw new Refusal(CommandReasons.ParserUnavailable);
            foreach (var s in ast.Statements) Unc(s);
            var errors = parse.Errors.Count > 0 ? parse.Errors : ast.Errors;
            if (errors.Count > 0) throw new Refusal(CommandReasons.ParseError, errors[0].Code);
            if (ast.Truncated) throw new Refusal(CommandReasons.TooLarge);
            if (ast.Requirements) throw new Refusal(CommandReasons.Language, "#requires");
            if (ast.Usings > 0) throw new Refusal(CommandReasons.Language, "using");
            if (ast.ParamBlock) throw new Refusal(CommandReasons.Language, "param");
            if (ast.NamedBlocks) throw new Refusal(CommandReasons.Language, "begin/process/end");
            if (ast.Traps) throw new Refusal(CommandReasons.Language, "trap");
            if (ast.Statements.Count == 0) throw new Refusal(CommandReasons.Empty);
            if (ast.Statements.Count > MaxStatements) throw new Refusal(CommandReasons.TooManyStatements, ast.Statements.Count.ToString(CultureInfo.InvariantCulture));
            return new CommandSpec(CommandSpec.CurrentVersion, [.. ast.Statements.Select(Statement)]);
        }

        // ---- \\ paths anywhere in the parse (Blocked wins over everything after the characters).

        /// <summary>
        /// Parameters that take a pattern or a comparison value, never a path or a computer name: a value starting with
        /// <c>\\</c> is fine there (a regex such as <c>'\\d'</c>). Every other parameter and every native argument stays refused.
        /// </summary>
        private static readonly (string Command, string Parameter)[] UncExempt = [("Select-String", "Pattern"), ("Where-Object", "Value")];

        private static bool Exempt(string command, string parameter) =>
            UncExempt.Any(x => x.Command.Equals(command, StringComparison.OrdinalIgnoreCase) && x.Parameter.Equals(parameter, StringComparison.OrdinalIgnoreCase));

        /// <summary>A command with exempt parameters: its arguments are checked once bound (in <see cref="CmdletElement"/>).</summary>
        private bool HasExemptions(PsCommand c)
        {
            if (c.InvocationOperator != "Unknown" || c.Name is not PsString { Kind: "BareWord" } n) return false;
            var name = n.Value[(n.Value.LastIndexOf('\\') + 1)..];
            for (var hops = 0; hops < 4 && ctx.Manifest.Aliases.TryGetValue(name, out var target); hops++) name = target;
            return UncExempt.Any(x => x.Command.Equals(name, StringComparison.OrdinalIgnoreCase));
        }

        private void Unc(PsNode? n)
        {
            switch (n)
            {
                case null: return;
                case PsCommand c when HasExemptions(c): Unc(c.Name); return;
                case PsString s: CheckUnc(s.Value); return;
                case PsExpandable e: CheckUnc(e.Value); CheckUnc(e.Text); foreach (var x in e.Nested) Unc(x.Expression); return;
                case PsParameter p: CheckUnc(p.Text); Unc(p.Argument); return;
                case PsVariable v: CheckUnc(v.Path); return;
                case PsPipeline p: foreach (var x in p.Elements) Unc(x); return;
                case PsCommand c: Unc(c.Name); foreach (var x in c.Elements) Unc(x); return;
                case PsCommandExpression c: Unc(c.Expression); return;
                case PsArray a: foreach (var x in a.Items) Unc(x); return;
                case PsArrayExpression a: foreach (var x in a.Statements) Unc(x); return;
                case PsSubExpression a: foreach (var x in a.Statements) Unc(x); return;
                case PsParen p: Unc(p.Pipeline); return;
                case PsHashtable h: foreach (var kv in h.Pairs) { Unc(kv.Key); Unc(kv.Value); } return;
                case PsMember m: Unc(m.Target); Unc(m.Member); return;
                case PsInvoke i: Unc(i.Target); Unc(i.Member); foreach (var x in i.Arguments) Unc(x); return;
                case PsConvert c: Unc(c.Child); return;
                case PsBinary b: Unc(b.Left); Unc(b.Right); return;
                case PsUnary u: Unc(u.Child); return;
            }
        }

        private static void CheckUnc(string s)
        {
            if (LooksUnc(s)) throw new Refusal(CommandReasons.UncPath, null, blocked: true);
        }

        // ---- Statements and pipelines.

        private SpecStatement Statement(PsNode s) => s switch
        {
            PsPipeline p => Pipeline(p),
            PsAssignment a => throw new Refusal(CommandReasons.Assignment, a.Operator),
            PsStatement k => throw new Refusal(CommandReasons.Language, k.Kind),
            PsUnknown u => throw new Refusal(CommandReasons.UnknownNode, u.Kind),
            _ => throw new Refusal(CommandReasons.UnknownNode, s.GetType().Name),
        };

        private SpecStatement Pipeline(PsPipeline p)
        {
            var elements = new List<SpecElement>();
            var merge = false;
            var flow = Flow.Unknown;
            for (var i = 0; i < p.Elements.Count; i++)
            {
                var el = p.Elements[i];
                var redirections = el switch { PsCommand c => c.Redirections, PsCommandExpression e => e.Redirections, _ => [] };
                foreach (var r in redirections)
                {
                    switch (r)
                    {
                        case PsMergeRedirection { From: "Error", To: "Output" }: merge = true; break;
                        case PsMergeRedirection m: throw new Refusal(CommandReasons.Redirection, m.From);
                        case PsFileRedirection f: throw new Refusal(CommandReasons.Redirection, f.From);
                        default: throw new Refusal(CommandReasons.UnknownNode, r.GetType().Name);
                    }
                }
                switch (el)
                {
                    case PsCommand c:
                        var (element, appended, next) = Command(c, i, flow);
                        elements.Add(element);
                        elements.AddRange(appended);
                        flow = next;
                        break;
                    case PsCommandExpression e when i == 0:
                        var output = Output(e.Expression);
                        elements.Add(output);
                        flow = Flow.Constant(output.Parameters[0].Value);
                        break;
                    case PsCommandExpression:
                        throw new Refusal(CommandReasons.Pipeline);
                    case PsUnknown u:
                        throw new Refusal(CommandReasons.UnknownNode, u.Kind);
                    default:
                        throw new Refusal(CommandReasons.UnknownNode, el.GetType().Name);
                }
            }
            if (elements.Count == 0) throw new Refusal(CommandReasons.Empty);
            return new SpecStatement(elements, merge);
        }

        /// <summary>An expression at the head of a pipeline, evaluated by the host: <c>Write-Output -InputObject &lt;value&gt;</c>.</summary>
        private SpecElement Output(PsNode expression)
        {
            var cmd = Cmdlet("Write-Output");
            var value = Json(Eval(expression), hashtable: false);
            return new SpecElement(SpecKinds.Cmdlet, cmd.Name, cmd.Module, [new SpecParameter("InputObject", value)]);
        }

        // ---- Commands.

        private (SpecElement Element, List<SpecElement> Appended, Flow Next) Command(PsCommand c, int index, Flow up)
        {
            if (c.InvocationOperator != "Unknown") throw new Refusal(CommandReasons.CallOperator, c.InvocationOperator == "Dot" ? "." : "&");
            if (c.Name is not PsString { Kind: "BareWord" } nameNode) throw new Refusal(CommandReasons.CommandName);
            var raw = nameNode.Value;
            if (raw.Length == 0) throw new Refusal(CommandReasons.CommandName);

            // Module\Name: no alias lookup; the module must be the allowlisted command's own.
            var slash = raw.LastIndexOf('\\');
            if (slash >= 0)
            {
                var module = raw[..slash];
                var name = raw[(slash + 1)..];
                commands.Add(name);
                if (!CommandRules.Cmdlets.ContainsKey(name) || !ctx.Manifest.Cmdlets.TryGetValue(name, out var mc) || !mc.Module.Equals(module, StringComparison.OrdinalIgnoreCase))
                    throw new Refusal(CommandReasons.NotAllowed, raw);
                return CmdletElement(c, Cmdlet(name), index, up);
            }

            // The 5.1 alias table first (sc = Set-Content, where = Where-Object, curl = Invoke-WebRequest).
            var resolved = raw;
            var aliased = false;
            for (var hops = 0; hops < 4 && ctx.Manifest.Aliases.TryGetValue(resolved, out var target); hops++)
            {
                resolved = target;
                aliased = true;
            }
            if (CommandRules.Cmdlets.ContainsKey(resolved))
            {
                commands.Add(resolved);
                return CmdletElement(c, Cmdlet(resolved), index, up);
            }
            if (aliased)
            {
                commands.Add(resolved);
                throw new Refusal(ReasonFor(resolved), resolved);
            }

            // A native tool by exact file name, from System32 only.
            var file = raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? raw : raw + ".exe";
            var bare = file[..^4];
            if (bare.Contains('.') || !NativeRules.Tools.TryGetValue(file, out var rule))
            {
                commands.Add(raw);
                throw new Refusal(ReasonFor(raw), raw);
            }
            var canonical = file.ToLowerInvariant();
            commands.Add(canonical);
            if (!ctx.Manifest.Natives.ContainsKey(canonical)) throw Refusal.NotOffered(canonical);
            if (ctx.Offered is not null && !ctx.Offered.Contains(canonical)) throw Refusal.NotOffered(canonical);
            if (index != 0) throw new Refusal(CommandReasons.Pipeline, canonical); // stdin is closed: a native tool only heads a pipeline
            var argv = Argv(c);
            if (rule(argv)) Admin = true;
            var path = ctx.WindowsFolder() + @"\System32\" + canonical;
            return (new SpecElement(SpecKinds.Native, canonical, null, [], path, argv), [], Flow.Text);
        }

        private static string ReasonFor(string name)
        {
            var bare = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
            if (CommandRules.NestedShells.Contains(name) || CommandRules.NestedShells.Contains(bare)) return CommandReasons.NestedShell;
            if (CommandRules.SecretCommands.Contains(name) || CommandRules.SecretCommands.Contains(bare)) return CommandReasons.Secret;
            if (CommandRules.SideEffectCommands.Contains(name)) return CommandReasons.SideEffect;
            return CommandReasons.NotAllowed;
        }

        /// <summary>An allowlisted cmdlet that is in the manifest and offered on this PC.</summary>
        private ManifestCommand Cmdlet(string name)
        {
            if (!ctx.Manifest.Cmdlets.TryGetValue(name, out var cmd)) throw Refusal.NotOffered(name);
            if (ctx.Offered is not null && !ctx.Offered.Contains(cmd.Name)) throw Refusal.NotOffered(cmd.Name);
            return cmd;
        }

        private static void StopParsing(PsNode el)
        {
            var stop = el switch
            {
                PsParameter p => p.Text.StartsWith("--%", StringComparison.Ordinal) || p.Name == "-%",
                PsString s => s.Value.StartsWith("--%", StringComparison.Ordinal),
                _ => false,
            };
            if (stop) throw new Refusal(CommandReasons.StopParsing);
        }

        private List<string> Argv(PsCommand c)
        {
            var argv = new List<string>();
            foreach (var el in c.Elements)
            {
                StopParsing(el);
                var a = el switch
                {
                    PsParameter p when p.Argument is null => p.Text,
                    PsString s => s.Value,
                    PsNumber n when Regex.IsMatch(n.Text, @"^[0-9]+$", RegexOptions.CultureInvariant) => n.Text,
                    PsExpandable e => Expand(e),
                    PsVariable v => Variable(v) is string s ? s : throw new Refusal(CommandReasons.NativeArgument, v.Path),
                    // PowerShell passes an array literal to a native tool as one argument joined with commas (a,b → "a,b").
                    PsArray arr when arr.Items.All(x => x is PsString) => string.Join(',', arr.Items.Cast<PsString>().Select(x => x.Value)),
                    _ => throw new Refusal(CommandReasons.NativeArgument, el is PsParameter p2 ? p2.Text : null),
                };
                if (a.Length == 0) throw new Refusal(CommandReasons.NativeArgument, "\"\"");
                CheckUnc(a);
                if (a.IndexOfAny(BestFit) >= 0) throw new Refusal(CommandReasons.NativeArgument, "character");
                argv.Add(a);
            }
            return argv;
        }

        // ---- Cmdlet binding.

        private (SpecElement, List<SpecElement>, Flow) CmdletElement(PsCommand c, ManifestCommand cmd, int index, Flow up)
        {
            var rule = CommandRules.Cmdlets[cmd.Name];
            var named = new List<(ManifestParameter P, PsNode? Arg)>();
            var positional = new List<PsNode>();
            for (var i = 0; i < c.Elements.Count; i++)
            {
                var el = c.Elements[i];
                StopParsing(el);
                if (el is not PsParameter p) { positional.Add(el); continue; }
                var mp = Lookup(cmd, p.Name);
                if (named.Any(n => n.P.Name == mp.Name)) throw new Refusal(CommandReasons.ParameterValue, mp.Name);
                if (p.Argument is not null) named.Add((mp, p.Argument));
                else if (mp.Switch) named.Add((mp, null));
                else if (i + 1 < c.Elements.Count && c.Elements[i + 1] is not PsParameter) named.Add((mp, c.Elements[++i]));
                else throw new Refusal(CommandReasons.MissingValue, mp.Name);
            }
            var mapped = Positional(cmd, [.. named.Select(n => n.P)], positional);

            // \\ in any argument but an exempt one is blocked, before anything else about this command.
            foreach (var (p, arg) in named) if (!Exempt(cmd.Name, p.Name)) Unc(arg);
            foreach (var (p, nodes, _) in mapped) if (!Exempt(cmd.Name, p.Name)) foreach (var node in nodes) Unc(node);

            foreach (var (p, _) in named) Permit(rule, p.Name);
            foreach (var (p, _, _) in mapped) Permit(rule, p.Name);

            var b = new Bound(cmd, ctx);
            foreach (var (p, arg) in named)
            {
                if (arg is null) { b.Values[p.Name] = null; continue; }
                var value = Json(Eval(arg), rule.Hashtables.Contains(p.Name, StringComparer.OrdinalIgnoreCase), Exempt(cmd.Name, p.Name));
                if (p.Switch)
                {
                    if (value is not JsonValue j || !j.TryGetValue<bool>(out var on)) throw new Refusal(CommandReasons.ParameterValue, p.Name);
                    b.Values[p.Name] = on ? null : JsonValue.Create(false);
                    continue;
                }
                b.Values[p.Name] = value;
            }
            foreach (var (p, nodes, remaining) in mapped)
            {
                var hashtable = rule.Hashtables.Contains(p.Name, StringComparer.OrdinalIgnoreCase);
                b.Values[p.Name] = remaining
                    ? new JsonArray([.. nodes.Select(n => Json(Eval(n), hashtable, Exempt(cmd.Name, p.Name)))])
                    : Json(Eval(nodes[0]), hashtable, Exempt(cmd.Name, p.Name));
            }
            foreach (var pref in new[] { "ErrorAction", "WarningAction", "InformationAction" })
                if (b.Has(pref)) b.OneOf(pref, CommandRules.Preferences);
            // §21 review A1: a value that can come through the pipeline into a guarded parameter is checked as if written.
            var piped = index > 0 ? PipedValues(cmd, rule, b, up) : [];
            if (piped.Count == 0) rule.Check?.Invoke(b);
            foreach (var (param, values) in piped)
            {
                var probe = b.With(param, values);
                rule.Check?.Invoke(probe);
                if (probe.NeedsAdmin) b.NeedsAdmin = true;
                if (b.Append.Count == 0) b.Append.AddRange(probe.Append);
            }
            if (rule.Admin || b.NeedsAdmin) Admin = true;
            var parameters = b.Values.Select(kv => new SpecParameter(kv.Key, kv.Value)).ToList();
            return (new SpecElement(SpecKinds.Cmdlet, cmd.Name, cmd.Module, parameters), b.Append, Next(cmd.Name, b, up, piped, b.Append.Count > 0));
        }

        // ---- What flows down a pipeline (§21 review A1, A2).

        private enum FlowKind { Constant, Text, Items, Unknown }

        /// <summary>
        /// What one element passes to the next: constants (their text, or null when not text), text (strings and formatted
        /// output), items whose paths the classifier checked (<see cref="Values"/>: those paths), or objects it can't see into.
        /// <see cref="FromItems"/>: file or registry items from an item emitter may still be among them (passed on, grouped
        /// or expanded); only text output clears it.
        /// </summary>
        private sealed record Flow(FlowKind Kind, IReadOnlyList<string>? Values = null, bool FromItems = false)
        {
            public static readonly Flow Unknown = new(FlowKind.Unknown);
            public static readonly Flow Text = new(FlowKind.Text);

            public static Flow Constant(JsonNode? value)
            {
                try { return new(FlowKind.Constant, Bound.Flatten(value, "InputObject")); }
                catch (Refusal) { return new(FlowKind.Constant); }
            }
        }

        /// <summary>Commands whose output objects are the items at their own checked path (or its children).</summary>
        private static readonly HashSet<string> ItemEmitters = new(StringComparer.OrdinalIgnoreCase)
        {
            "Get-ChildItem", "Get-Item", "Resolve-Path", "Get-Acl", "Get-FileHash", "Get-AuthenticodeSignature",
        };

        /// <summary>Commands whose output is text (strings or format records).</summary>
        private static readonly HashSet<string> TextEmitters = new(StringComparer.OrdinalIgnoreCase)
        {
            "Out-String", "ConvertTo-Json", "ConvertTo-Csv", "Format-Table", "Format-List", "Format-Wide", "Get-Content",
        };

        /// <summary>Commands that pass their input objects on unchanged.</summary>
        private static readonly HashSet<string> PassThrough = new(StringComparer.OrdinalIgnoreCase) { "Where-Object", "Sort-Object", "Get-Unique" };

        /// <summary>
        /// Every property an item emitter's objects can carry (file, folder, registry key, certificate and store, PathInfo,
        /// ACL, hash, signature, and the provider's PS* notes): a parameter bound by property name can only take one of these.
        /// </summary>
        private static readonly HashSet<string> ItemProperties = new(StringComparer.OrdinalIgnoreCase)
        {
            "PSPath", "PSParentPath", "PSChildName", "PSDrive", "PSProvider", "PSIsContainer", "Name", "FullName", "BaseName",
            "Extension", "Length", "Directory", "DirectoryName", "Parent", "Root", "Exists", "Attributes", "Mode", "IsReadOnly",
            "LinkType", "Target", "VersionInfo", "CreationTime", "CreationTimeUtc", "LastAccessTime", "LastAccessTimeUtc",
            "LastWriteTime", "LastWriteTimeUtc", "SubKeyCount", "ValueCount", "View", "Handle", "Property", "Path", "ProviderPath",
            "Drive", "Provider", "Owner", "Group", "Access", "Sddl", "AccessToString", "AuditToString", "Algorithm", "Hash",
            "SignerCertificate", "TimeStamperCertificate", "Status", "StatusMessage", "SignatureType", "IsOSBinary", "Thumbprint",
            "Subject", "Issuer", "NotAfter", "NotBefore", "SerialNumber", "FriendlyName", "HasPrivateKey", "PrivateKey", "PublicKey",
            "RawData", "Version", "SignatureAlgorithm", "Extensions", "IssuerName", "SubjectName", "Archived", "EnhancedKeyUsageList",
            "DnsNameList", "SendAsTrustedIssuer", "EnrollmentPolicyEndPoint", "EnrollmentServerEndPoint", "PolicyId", "Location",
            "StoreNames", "Certificates",
        };

        /// <summary>The properties text can carry: a string's Length, and Get-Content's notes on each line.</summary>
        private static readonly HashSet<string> TextProperties = new(StringComparer.OrdinalIgnoreCase)
        {
            "Length", "PSPath", "PSParentPath", "PSChildName", "PSDrive", "PSProvider", "ReadCount",
        };

        private static readonly string[] TextTypes =
        [
            "System.String", "System.String[]", "System.Object", "System.Object[]", "System.Management.Automation.PSObject",
            "System.Management.Automation.PSObject[]",
        ];

        private static bool IsPathParameter(string name) => name is "Path" or "LiteralPath" or "FilePath";

        /// <summary>
        /// The values the pipeline can bind to this cmdlet's guarded or refused parameters, to check as if written. A
        /// guarded parameter (<see cref="CmdletRule.Piped"/>) takes a constant's text, or the checked paths of upstream items;
        /// a refused parameter (denied, or not on the cmdlet's list; InputObject aside) may not be bound at all; anything the
        /// classifier can't see (text into a path, objects of other commands) is refused. Select-String takes nothing that may
        /// hold file or registry items: a file object handed to it is read whole (A2).
        /// </summary>
        private static List<(string Param, IReadOnlyList<string> Values)> PipedValues(ManifestCommand cmd, CmdletRule rule, Bound b, Flow up)
        {
            var probes = new List<(string, IReadOnlyList<string>)>();
            if (cmd.Name.Equals("Select-String", StringComparison.OrdinalIgnoreCase))
            {
                // Every object binds to InputObject (any object, by value, first), so Path and LiteralPath stay unbound; but a
                // file object there is read whole. File objects come only from an item emitter (Get-ChildItem, Get-Item).
                if (up.Kind == FlowKind.Items || up.FromItems) throw new Refusal(CommandReasons.Pipeline, "Select-String");
                return probes;
            }
            foreach (var p in cmd.Parameters)
            {
                if (b.Has(p.Name)) continue;
                var byValue = p.Sets.Any(s => s.FromPipeline);
                var byName = p.Sets.Any(s => s.FromPipelineByName);
                if (!byValue && !byName) continue;
                var guarded = rule.Piped.Contains(p.Name, StringComparer.OrdinalIgnoreCase);
                var allowed = Allowed(rule, p.Name);
                if (allowed && !guarded) continue;
                if (!guarded && p.Name.Equals("InputObject", StringComparison.OrdinalIgnoreCase)) continue;
                var text = byValue && TextTypes.Contains(p.Type, StringComparer.OrdinalIgnoreCase);
                bool Named(HashSet<string> props) => byName && (props.Contains(p.Name) || p.Aliases.Any(props.Contains));
                IReadOnlyList<string>? values = null;
                switch (up.Kind)
                {
                    case FlowKind.Constant:
                        if (!text) continue; // a constant has no properties to bind by name
                        values = up.Values;
                        break;
                    case FlowKind.Items:
                        // By name from the items' own properties; by value only as the item's own path (string conversion).
                        if (!Named(ItemProperties) && !(guarded && text)) continue;
                        if (IsPathParameter(p.Name)) values = up.Values;
                        break;
                    case FlowKind.Text:
                        if (!Named(TextProperties) && !text) continue;
                        break;
                }
                if (!allowed || values is null) throw new Refusal(CommandReasons.Pipeline, p.Name);
                probes.Add((p.Name, values));
            }
            return probes;
        }

        private static bool Allowed(CmdletRule rule, string name)
        {
            try { Permit(rule, name); return true; }
            catch (Refusal) { return false; }
        }

        /// <summary>What this cmdlet passes on (see <see cref="Flow"/>).</summary>
        private static Flow Next(string name, Bound b, Flow up, List<(string Param, IReadOnlyList<string> Values)> piped, bool projected)
        {
            var unknown = new Flow(FlowKind.Unknown, null, up.FromItems || up.Kind == FlowKind.Items);
            if (projected) return unknown;
            if (name.Equals("Write-Output", StringComparison.OrdinalIgnoreCase))
                return b.Values.TryGetValue("InputObject", out var v) ? Flow.Constant(v) : up;
            if (PassThrough.Contains(name)) return up;
            if (name.Equals("Select-Object", StringComparison.OrdinalIgnoreCase))
                return b.Has("ExpandProperty") || (b.Has("Property") && up.Kind != FlowKind.Items) ? unknown : up;
            if (TextEmitters.Contains(name)) return Flow.Text;
            if (!ItemEmitters.Contains(name)) return unknown;
            if (b.On("Name") || b.On("Relative")) return Flow.Text; // names or relative paths: strings, not the items
            var targets = new List<string>();
            try
            {
                foreach (var p in new[] { "Path", "LiteralPath", "FilePath" }) targets.AddRange(b.Strings(p));
            }
            catch (Refusal) { return unknown with { FromItems = true }; }
            if (targets.Count == 0) targets.AddRange(piped.Where(x => IsPathParameter(x.Param)).SelectMany(x => x.Values));
            return targets.Count == 0 ? unknown with { FromItems = true } : new Flow(FlowKind.Items, targets, true);
        }

        private static void Permit(CmdletRule rule, string name)
        {
            if (CommandRules.CommonAllowed.Contains(name)) return;
            if (CommandRules.GlobalDeny.Contains(name) && !rule.Override.Contains(name, StringComparer.OrdinalIgnoreCase))
                throw new Refusal(CommandReasons.ParameterDenied, name);
            if (rule.Deny.Contains(name, StringComparer.OrdinalIgnoreCase)) throw new Refusal(CommandReasons.ParameterDenied, name);
            if (rule.Allow is not null && !rule.Allow.Contains(name, StringComparer.OrdinalIgnoreCase)) throw new Refusal(CommandReasons.ParameterDenied, name);
        }

        /// <summary>A parameter as written → the manifest's parameter: an exact name or alias, else a unique prefix of names and aliases.</summary>
        internal static ManifestParameter Lookup(ManifestCommand cmd, string name)
        {
            if (name.Length == 0) throw new Refusal(CommandReasons.UnknownParameter, "-");
            var exact = cmd.Parameters.Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
                || p.Aliases.Any(a => a.Equals(name, StringComparison.OrdinalIgnoreCase))).ToList();
            if (exact.Count == 1) return exact[0];
            if (exact.Count > 1) throw new Refusal(CommandReasons.AmbiguousParameter, name);
            var prefix = cmd.Parameters.Where(p => p.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)
                || p.Aliases.Any(a => a.StartsWith(name, StringComparison.OrdinalIgnoreCase))).ToList();
            return prefix.Count switch
            {
                1 => prefix[0],
                0 => throw new Refusal(CommandReasons.UnknownParameter, name),
                _ => throw new Refusal(CommandReasons.AmbiguousParameter, name),
            };
        }

        private const string AllSets = "__AllParameterSets";

        /// <summary>
        /// Positional arguments → parameters. For every parameter set compatible with the named parameters, the unbound
        /// positional parameters in position order take the arguments (the rest go to a remaining-arguments parameter);
        /// a set that would give an argument to a script-block parameter is dropped. All surviving sets must agree, else
        /// the default set decides, else the binding is ambiguous.
        /// </summary>
        private static List<(ManifestParameter P, List<PsNode> Nodes, bool Remaining)> Positional(ManifestCommand cmd, List<ManifestParameter> bound, List<PsNode> args)
        {
            if (args.Count == 0) return [];
            var sets = cmd.Parameters.SelectMany(p => p.Sets.Select(s => s.Name)).Where(n => n != AllSets).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (sets.Count == 0) sets = [AllSets];
            var candidates = sets.Where(s => bound.All(p => p.Sets.Any(x => x.Name == s || x.Name == AllSets))).ToList();
            var maps = new List<(string Set, List<(ManifestParameter P, List<PsNode> Nodes, bool Remaining)> Map)>();
            foreach (var set in candidates)
            {
                ManifestSet? In(ManifestParameter p) => p.Sets.FirstOrDefault(x => x.Name == set) ?? p.Sets.FirstOrDefault(x => x.Name == AllSets);
                var free = cmd.Parameters.Where(p => !bound.Contains(p)).ToList();
                var positions = free.Where(p => In(p)?.Position is not null).OrderBy(p => In(p)!.Position).ToList();
                var map = new List<(ManifestParameter P, List<PsNode> Nodes, bool Remaining)>();
                var ok = true;
                for (var k = 0; k < args.Count && ok; k++)
                {
                    if (k < positions.Count) { map.Add((positions[k], [args[k]], In(positions[k])!.Remaining)); continue; }
                    var rest = map.FindIndex(m => m.Remaining);
                    if (rest >= 0) { map[rest].Nodes.Add(args[k]); continue; }
                    var extra = free.FirstOrDefault(p => In(p)?.Remaining == true && map.All(m => m.P != p));
                    if (extra is null) { ok = false; break; }
                    map.Add((extra, [args[k]], true));
                }
                if (!ok || map.Any(m => m.P.Type.Contains("ScriptBlock", StringComparison.Ordinal))) continue;
                maps.Add((set, map));
            }
            if (maps.Count == 0) throw new Refusal(CommandReasons.Positional, args.Count.ToString(CultureInfo.InvariantCulture));
            static string Sig(List<(ManifestParameter P, List<PsNode> Nodes, bool Remaining)> m) => string.Join('|', m.Select(x => x.P.Name + ":" + x.Nodes.Count));
            if (maps.Select(m => Sig(m.Map)).Distinct().Count() == 1) return maps[0].Map;
            var def = maps.FirstOrDefault(m => m.Set.Equals(cmd.DefaultSet, StringComparison.OrdinalIgnoreCase));
            return def.Map ?? throw new Refusal(CommandReasons.Positional, "ambiguous");
        }

        // ---- Values: literals, and the few things the host evaluates itself (NoLanguage takes literals only).

        private object Eval(PsNode n) => n switch
        {
            PsString s => Str(s.Value),
            PsExpandable e => Str(Expand(e)),
            PsNumber num => Number(num),
            PsArray a => Items(a.Items.Select(Eval)),
            PsVariable v => Variable(v),
            PsParen p => StatementValue(p.Pipeline),
            PsSubExpression s when s.Statements.Count == 1 => StatementValue(s.Statements[0]),
            PsArrayExpression s when s.Statements.Count == 0 => new List<object>(),
            PsArrayExpression s when s.Statements.Count == 1 => StatementValue(s.Statements[0]) is List<object> l ? l : [StatementValue(s.Statements[0])],
            PsHashtable h => Hashtable(h),
            PsMember m => Member(m),
            PsInvoke i => Invoke(i),
            PsConvert c => Cast(c.Type, Eval(c.Child)),
            PsType t => throw new Refusal(CommandReasons.Type, t.Name),
            PsScriptBlock => throw new Refusal(CommandReasons.ScriptBlock),
            PsBinary b => Binary(b),
            PsUnary u => Unary(u),
            PsUnknown u => throw new Refusal(CommandReasons.UnknownNode, u.Kind),
            PsAssignment a => throw new Refusal(CommandReasons.Assignment, a.Operator),
            PsStatement k => throw new Refusal(CommandReasons.Language, k.Kind),
            PsSubExpression or PsArrayExpression => throw new Refusal(CommandReasons.NotLiteral),
            _ => throw new Refusal(CommandReasons.NotLiteral, n.GetType().Name),
        };

        private static string Str(string s) => s.Length <= MaxString ? s : throw new Refusal(CommandReasons.TooLarge);

        private static List<object> Items(IEnumerable<object> items)
        {
            var list = new List<object>();
            foreach (var x in items)
            {
                list.Add(x);
                if (list.Count > MaxItems) throw new Refusal(CommandReasons.TooLarge);
            }
            return list;
        }

        private static object Number(PsNumber n)
        {
            var inv = CultureInfo.InvariantCulture;
            return n.Type switch
            {
                "Int32" or "Int64" when long.TryParse(n.Value, NumberStyles.Integer, inv, out var l) => l,
                "Double" when double.TryParse(n.Value, NumberStyles.Float, inv, out var d) && double.IsFinite(d) => d,
                "Decimal" when decimal.TryParse(n.Value, NumberStyles.Float, inv, out var m) => m,
                _ => throw new Refusal(CommandReasons.NotLiteral, n.Text),
            };
        }

        private static readonly string[] EnvAllowed =
            ["SystemRoot", "windir", "ProgramFiles", "ProgramFiles(x86)", "ProgramData", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS", "OS"];

        private object Variable(PsVariable v)
        {
            if (v.Splatted) throw new Refusal(CommandReasons.Splatting, "@" + v.Path);
            if (v.Drive is not null)
            {
                // $env: only for a short list; ${C:\file}, $function:, $variable: … read through providers.
                if (!v.Drive.Equals("env", StringComparison.OrdinalIgnoreCase)) throw new Refusal(CommandReasons.Variable, v.Path);
                var name = v.Path[(v.Path.IndexOf(':') + 1)..];
                var allowed = EnvAllowed.FirstOrDefault(e => e.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? throw new Refusal(CommandReasons.Variable, v.Path);
                var value = ctx.Env(allowed);
                return string.IsNullOrEmpty(value) ? throw new Refusal(CommandReasons.NotLiteral, v.Path) : Str(value);
            }
            if (!v.Unscoped) throw new Refusal(CommandReasons.Variable, v.Path);
            return v.Path.ToLowerInvariant() switch
            {
                "true" => true,
                "false" => false,
                "null" => PsNullValue.Instance,
                // Allowlisted, but outside a script block they have no value the host can turn into a literal.
                "_" or "psitem" => throw new Refusal(CommandReasons.NotLiteral, "$" + v.Path),
                _ => throw new Refusal(CommandReasons.Variable, v.Path),
            };
        }

        /// <summary>A one-statement value: an expression, or <c>Get-Date</c> with no arguments (the host's clock).</summary>
        private object StatementValue(PsNode stmt)
        {
            if (stmt is PsAssignment a) throw new Refusal(CommandReasons.Assignment, a.Operator);
            if (stmt is not PsPipeline { Elements.Count: 1 } p) throw new Refusal(CommandReasons.NotLiteral);
            return p.Elements[0] switch
            {
                PsCommandExpression { Redirections.Count: 0 } e => Eval(e.Expression),
                PsCommand { InvocationOperator: "Unknown", Elements.Count: 0, Redirections.Count: 0, Name: PsString { Kind: "BareWord" } name }
                    when name.Value.Equals("Get-Date", StringComparison.OrdinalIgnoreCase) => ctx.Now(),
                PsCommand c => throw new Refusal(CommandReasons.NotLiteral, (c.Name as PsString)?.Value),
                _ => throw new Refusal(CommandReasons.NotLiteral),
            };
        }

        private Table Hashtable(PsHashtable h)
        {
            var table = new Table();
            foreach (var pair in h.Pairs)
            {
                if (Eval(pair.Key) is not string key || key.Length == 0 || key.StartsWith('$')) throw new Refusal(CommandReasons.ParameterValue, "key");
                if (table.Any(kv => kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase))) throw new Refusal(CommandReasons.ParameterValue, key);
                table.Add(new(key, StatementValue(pair.Value)));
            }
            return table;
        }

        private static string Normalize(string type)
        {
            var t = type.Trim().ToLowerInvariant();
            if (t.StartsWith("system.", StringComparison.Ordinal)) t = t["system.".Length..];
            return t switch { "int32" => "int", "int64" => "long", "boolean" => "bool", _ => t };
        }

        private object Member(PsMember m)
        {
            var name = (m.Member as PsString)?.Value ?? throw new Refusal(CommandReasons.NotLiteral);
            if (m.Static)
            {
                if (m.Target is PsType t && Normalize(t.Name) == "datetime")
                {
                    var now = ctx.Now();
                    switch (name.ToLowerInvariant())
                    {
                        case "now": return now;
                        case "utcnow": return now.ToUniversalTime();
                        case "today": return new DateTimeOffset(now.Date, now.Offset);
                    }
                }
                throw new Refusal(CommandReasons.NotLiteral, name);
            }
            if (Eval(m.Target) is DateTimeOffset d && name.Equals("Date", StringComparison.OrdinalIgnoreCase)) return new DateTimeOffset(d.Date, d.Offset);
            throw new Refusal(CommandReasons.NotLiteral, name);
        }

        private object Invoke(PsInvoke i)
        {
            var name = (i.Member as PsString)?.Value ?? throw new Refusal(CommandReasons.MethodCall);
            var method = name.ToLowerInvariant();
            if (i.Static)
            {
                var type = i.Target is PsType t ? Normalize(t.Name) : throw new Refusal(CommandReasons.MethodCall, name);
                var args = i.Arguments.Select(Eval).ToList();
                switch (type, method, args.Count)
                {
                    case ("math", "round", 1): return Math.Round(Dbl(args[0]));
                    case ("math", "round", 2): return Math.Round(Dbl(args[0]), (int)Math.Clamp(Lng(args[1]), 0, 15));
                    case ("math", "floor", 1): return Math.Floor(Dbl(args[0]));
                    case ("math", "ceiling", 1): return Math.Ceiling(Dbl(args[0]));
                    case ("math", "abs", 1): return args[0] is long l ? Math.Abs(l) : Math.Abs(Dbl(args[0]));
                    case ("math", "min", 2): return Math.Min(Dbl(args[0]), Dbl(args[1]));
                    case ("math", "max", 2): return Math.Max(Dbl(args[0]), Dbl(args[1]));
                    case ("math", "pow", 2): return Finite(Math.Pow(Dbl(args[0]), Dbl(args[1])));
                    case ("timespan", "fromseconds", 1): return Span(TimeSpan.FromSeconds, args[0]);
                    case ("timespan", "fromminutes", 1): return Span(TimeSpan.FromMinutes, args[0]);
                    case ("timespan", "fromhours", 1): return Span(TimeSpan.FromHours, args[0]);
                    case ("timespan", "fromdays", 1): return Span(TimeSpan.FromDays, args[0]);
                    case ("string", "join", 2): return Str(string.Join(Text(args[0]), args[1] is List<object> list ? list.Select(Text) : [Text(args[1])]));
                    case ("string", "isnullorempty", 1): return args[0] is PsNullValue || (args[0] is string s && s.Length == 0);
                }
                throw new Refusal(CommandReasons.MethodCall, type + "::" + name);
            }
            if (method is not ("adddays" or "addhours" or "addminutes" or "addseconds") || i.Arguments.Count != 1)
                throw new Refusal(CommandReasons.MethodCall, name);
            if (Eval(i.Target) is DateTimeOffset d)
            {
                var n = Dbl(Eval(i.Arguments[0]));
                try
                {
                    switch (method)
                    {
                        case "adddays": return d.AddDays(n);
                        case "addhours": return d.AddHours(n);
                        case "addminutes": return d.AddMinutes(n);
                        case "addseconds": return d.AddSeconds(n);
                    }
                }
                catch (ArgumentOutOfRangeException) { throw new Refusal(CommandReasons.ParameterValue, name); }
            }
            throw new Refusal(CommandReasons.MethodCall, name);
        }

        private static TimeSpan Span(Func<double, TimeSpan> f, object v)
        {
            try { return f(Dbl(v)); }
            catch (Exception ex) when (ex is OverflowException or ArgumentException) { throw new Refusal(CommandReasons.ParameterValue); }
        }

        private static double Finite(double d) => double.IsFinite(d) ? d : throw new Refusal(CommandReasons.ParameterValue);

        private static double Dbl(object v) => v switch
        {
            long l => l,
            double d => d,
            decimal m => (double)m,
            string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
            _ => throw new Refusal(CommandReasons.NotLiteral),
        };

        private static long Lng(object v) => v switch
        {
            long l => l,
            _ => throw new Refusal(CommandReasons.NotLiteral),
        };

        private static object Cast(string type, object v)
        {
            var inv = CultureInfo.InvariantCulture;
            try
            {
                switch (Normalize(type))
                {
                    case "int" or "long":
                        long r = v switch
                        {
                            long l => l,
                            double d => checked((long)Math.Round(d, MidpointRounding.ToEven)),
                            decimal m => (long)Math.Round(m, MidpointRounding.ToEven),
                            bool b => b ? 1 : 0,
                            string s when long.TryParse(s.Trim(), NumberStyles.Integer, inv, out var l) => l,
                            _ => throw new Refusal(CommandReasons.ParameterValue, type),
                        };
                        if (Normalize(type) == "int" && r is < int.MinValue or > int.MaxValue) throw new Refusal(CommandReasons.ParameterValue, type);
                        return r;
                    case "double": return Finite(Dbl(v));
                    case "decimal": return v is decimal dm ? dm : (decimal)Dbl(v);
                    case "bool":
                        return v switch
                        {
                            bool b => b,
                            long l => l != 0,
                            double d => d != 0,
                            string s => s.Length > 0,
                            _ => throw new Refusal(CommandReasons.ParameterValue, type),
                        };
                    case "string": return Text(v);
                    case "char":
                        return v switch
                        {
                            string { Length: 1 } s => s,
                            long l when l is >= 0 and <= 0xFFFF => ((char)l).ToString(),
                            _ => throw new Refusal(CommandReasons.ParameterValue, type),
                        };
                    case "datetime":
                        return v switch
                        {
                            DateTimeOffset d => d,
                            string s => DateTimeOffset.Parse(s, inv, DateTimeStyles.AssumeLocal),
                            _ => throw new Refusal(CommandReasons.ParameterValue, type),
                        };
                    case "timespan":
                        return v switch
                        {
                            TimeSpan t => t,
                            string s => TimeSpan.Parse(s, inv),
                            _ => throw new Refusal(CommandReasons.ParameterValue, type),
                        };
                    case "version":
                        return v is string vs ? Version.Parse(vs).ToString() : throw new Refusal(CommandReasons.ParameterValue, type);
                }
            }
            catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException) { throw new Refusal(CommandReasons.ParameterValue, type); }
            throw new Refusal(CommandReasons.Type, type);
        }

        /// <summary>A value as PowerShell would put it in a string; dates are refused (their text depends on the culture).</summary>
        private static string Text(object v) => v switch
        {
            string s => s,
            long l => l.ToString(CultureInfo.InvariantCulture),
            double d => d.ToString("R", CultureInfo.InvariantCulture),
            decimal m => m.ToString(CultureInfo.InvariantCulture),
            bool b => b ? "True" : "False",
            List<object> list => Str(string.Join(' ', list.Select(Text))),
            _ => throw new Refusal(CommandReasons.NotLiteral),
        };

        private object Binary(PsBinary b)
        {
            var left = Eval(b.Left);
            var right = Eval(b.Right);
            switch (b.Operator)
            {
                case "Plus" when left is string s: return Str(s + Text(right));
                case "Plus" when left is List<object> l: return Items(right is List<object> r ? l.Concat(r) : l.Append(right));
                case "Plus" when left is DateTimeOffset d && right is TimeSpan t: return d + t;
                case "Minus" when left is DateTimeOffset d && right is TimeSpan t: return d - t;
                case "Plus" or "Minus" or "Multiply" or "Divide" or "Rem" when IsNumber(left) && IsNumber(right): return Arithmetic(b.Operator, left, right);
                case "DotDot":
                    var from = Lng(Cast("long", left));
                    var to = Lng(Cast("long", right));
                    if (Math.Abs(from) > MaxRange || Math.Abs(to) > MaxRange) throw new Refusal(CommandReasons.TooLarge);
                    var step = from <= to ? 1 : -1;
                    var range = new List<object>();
                    for (var x = from; x != to + step; x += step) range.Add(x);
                    return range;
                case "Join" when right is string sep: return Str(string.Join(sep, left is List<object> items ? items.Select(Text) : [Text(left)]));
                case "Format" when left is string format:
                    var args = (right is List<object> fa ? fa : [right]).ToList();
                    if (args.Any(a => a is not (string or long))) throw new Refusal(CommandReasons.NotLiteral, "-f");
                    try { return Str(string.Format(CultureInfo.InvariantCulture, format, [.. args])); }
                    catch (FormatException) { throw new Refusal(CommandReasons.ParameterValue, "-f"); }
            }
            throw new Refusal(CommandReasons.NotLiteral, b.Operator);
        }

        private static bool IsNumber(object v) => v is long or double or decimal;

        private static object Arithmetic(string op, object a, object b)
        {
            if (a is long x && b is long y)
            {
                try
                {
                    switch (op)
                    {
                        case "Plus": return checked(x + y);
                        case "Minus": return checked(x - y);
                        case "Multiply": return checked(x * y);
                        case "Rem": return y == 0 ? throw new Refusal(CommandReasons.ParameterValue, "0") : x % y;
                        case "Divide":
                            if (y == 0) throw new Refusal(CommandReasons.ParameterValue, "0");
                            return x % y == 0 ? x / y : (double)x / y;
                    }
                }
                catch (OverflowException) { return Arithmetic(op, (double)x, (double)y); }
            }
            if (a is decimal || b is decimal)
            {
                try
                {
                    var (m, n) = (a is decimal am ? am : (decimal)Dbl(a), b is decimal bm ? bm : (decimal)Dbl(b));
                    if (op is "Divide" or "Rem" && n == 0) throw new Refusal(CommandReasons.ParameterValue, "0");
                    return op switch { "Plus" => m + n, "Minus" => m - n, "Multiply" => m * n, "Divide" => m / n, _ => m % n };
                }
                catch (OverflowException) { throw new Refusal(CommandReasons.ParameterValue); }
            }
            var (p, q) = (Dbl(a), Dbl(b));
            if (op is "Divide" or "Rem" && q == 0) throw new Refusal(CommandReasons.ParameterValue, "0");
            return Finite(op switch { "Plus" => p + q, "Minus" => p - q, "Multiply" => p * q, "Divide" => p / q, _ => p % q });
        }

        private object Unary(PsUnary u)
        {
            var v = Eval(u.Child);
            switch (u.Operator)
            {
                case "Minus" when v is long l: return checked(-l);
                case "Minus" when v is double d: return -d;
                case "Minus" when v is decimal m: return -m;
                case "Plus" when IsNumber(v): return v;
                case "Comma": return new List<object> { v };
                case "Join": return Str(string.Concat(v is List<object> items ? items.Select(Text) : [Text(v)]));
            }
            throw new Refusal(CommandReasons.NotLiteral, u.Operator);
        }

        private static readonly char[] Quotes = ['"', '\u201C', '\u201D', '\u201E'];

        /// <summary>
        /// A double-quoted string with nested expressions, rebuilt from its source text: the literal parts must hold no
        /// backtick escapes or quotes (so they are exactly what PowerShell would use), each nested expression must evaluate.
        /// </summary>
        private string Expand(PsExpandable e)
        {
            var t = e.Text;
            if (e.Kind != "DoubleQuoted" || t.Length < 2 || !Quotes.Contains(t[0]) || !Quotes.Contains(t[^1])) throw new Refusal(CommandReasons.NotLiteral, "string");
            var sb = new StringBuilder();
            var pos = 1;
            foreach (var n in e.Nested.OrderBy(n => n.Start))
            {
                if (n.Start < pos || n.End > t.Length - 1 || n.End < n.Start) throw new Refusal(CommandReasons.NotLiteral, "string");
                sb.Append(Literal(t[pos..n.Start]));
                sb.Append(Text(Eval(n.Expression)));
                pos = n.End;
            }
            sb.Append(Literal(t[pos..^1]));
            return Str(sb.ToString());

            static string Literal(string s) => s.IndexOf('`') >= 0 || s.IndexOfAny(Quotes) >= 0 ? throw new Refusal(CommandReasons.NotLiteral, "string") : s;
        }

        /// <summary>A value → the spec's JSON. Strings are checked for <c>\\</c> paths again (after evaluation).</summary>
        private static JsonNode Json(object v, bool hashtable, bool unc = false) => v switch
        {
            string s => !unc && LooksUnc(s) ? throw new Refusal(CommandReasons.UncPath, null, blocked: true) : JsonValue.Create(Str(s)),
            long l => JsonValue.Create(l),
            double d => JsonValue.Create(Finite(d)),
            decimal m => JsonValue.Create(m),
            bool b => JsonValue.Create(b),
            DateTimeOffset d => new JsonObject { ["$datetime"] = d.ToString("o", CultureInfo.InvariantCulture) },
            TimeSpan t => new JsonObject { ["$timespan"] = t.ToString("c", CultureInfo.InvariantCulture) },
            List<object> list => new JsonArray([.. list.Select(x => Json(x, hashtable, unc))]),
            Table table when hashtable => TableJson(table),
            Table => throw new Refusal(CommandReasons.ParameterValue, "hashtable"),
            PsNullValue => throw new Refusal(CommandReasons.NotLiteral, "$null"),
            _ => throw new Refusal(CommandReasons.NotLiteral),
        };

        private static JsonObject TableJson(Table table)
        {
            var o = new JsonObject();
            foreach (var (k, v) in table) o[k] = Json(v, hashtable: false);
            return o;
        }
    }
}
