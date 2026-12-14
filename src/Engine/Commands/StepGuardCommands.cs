using System.Text.RegularExpressions;

namespace OptimizationTool.Engine.Commands;

/// <summary>A command's parameters as a cmdlet would bind them (names, aliases, unique prefixes, positions).</summary>
internal sealed record GuardParam(string Name, string[] Aliases, bool Switch, int? Position);

internal sealed class GuardSpec
{
    private static readonly GuardParam[] Common = Parse(
        "Verbose|vb! Debug|db! WhatIf|wi! Confirm|cf! UseTransaction|usetx! ErrorAction|ea WarningAction|wa InformationAction|infa " +
        "ErrorVariable|ev WarningVariable|wv InformationVariable|iv OutVariable|ov OutBuffer|ob PipelineVariable|pv");

    public GuardSpec(string spec) => Params = [.. Parse(spec), .. Common];

    public IReadOnlyList<GuardParam> Params { get; }

    /// <summary>"Name|alias:position" with "!" for a switch, separated by spaces.</summary>
    private static GuardParam[] Parse(string spec) =>
    [
        .. spec.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(t =>
        {
            var sw = t.EndsWith('!');
            if (sw) t = t[..^1];
            int? pos = null;
            var colon = t.IndexOf(':');
            if (colon > 0) { pos = int.Parse(t[(colon + 1)..], System.Globalization.CultureInfo.InvariantCulture); t = t[..colon]; }
            var names = t.Split('|');
            return new GuardParam(names[0], names[1..], sw, pos);
        }),
    ];

    /// <summary>The parameter a name as written stands for, or null (unknown or ambiguous).</summary>
    public GuardParam? Find(string written)
    {
        var exact = Params.FirstOrDefault(p => p.Name.Equals(written, StringComparison.OrdinalIgnoreCase)
            || p.Aliases.Any(a => a.Equals(written, StringComparison.OrdinalIgnoreCase)));
        if (exact is not null) return exact;
        var prefix = Params.Where(p => p.Name.StartsWith(written, StringComparison.OrdinalIgnoreCase)).ToList();
        return written.Length > 0 && prefix.Count == 1 ? prefix[0] : null;
    }
}

/// <summary>What binding found: values by canonical parameter name (a switch with no value has an empty list), the
/// positional values left over, whether a parameter could not be placed, and whether splatting was used.</summary>
internal sealed class GuardBound
{
    public Dictionary<string, List<PsNode>> Named { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<PsNode> Extra { get; } = [];
    public bool Unknown { get; set; }
    public bool Splat { get; set; }

    public bool Has(string name) => Named.ContainsKey(name);

    public IEnumerable<PsNode> Values(params string[] names) => names.SelectMany(n => Named.TryGetValue(n, out var v) ? v : []);
}

/// <summary>A command being assessed: its resolved name, its parse (absent for a piece of a <c>cmd /c</c> line), its
/// native argument list (null entries are not constant), and its scope.</summary>
internal sealed class GuardCall
{
    public required string Key { get; init; }
    public PsCommand? Ast { get; init; }
    public required List<string?> Argv { get; init; }
    public required GuardScope Scope { get; init; }
    public string? Path { get; init; }
}

internal sealed partial class StepGuardWalk
{
    private enum Use { Delete, Move, Sweep, Write }

    // ---- Command resolution.

    private sealed record Resolved(string Key, bool Native, bool ProgramFile, string? Path);

    private static readonly Regex Extension = new(@"\.([A-Za-z0-9]{1,4})$", RegexOptions.CultureInvariant);

    /// <summary>
    /// A command name as PowerShell would resolve it: a module-qualified cmdlet, a path (or a name with an extension) to a
    /// file, or a bare name through the 5.1 alias table (<c>sc</c> is Set-Content; <c>sc.exe</c> is the service tool).
    /// The key is lower case: a cmdlet's full name, or a file's name without its extension.
    /// </summary>
    private Resolved? ResolveName(string raw)
    {
        var name = raw.Trim();
        if (name.Length == 0) return null;
        var hasSep = name.IndexOfAny(['\\', '/']) >= 0;
        var last = name[(name.LastIndexOfAny(['\\', '/']) + 1)..];
        var ext = Extension.Match(last);
        if (hasSep)
        {
            var isPath = Regex.IsMatch(name, @"^([A-Za-z]:|[\\/.~])", RegexOptions.CultureInvariant) || ext.Success;
            if (!isPath) return new Resolved(last.ToLowerInvariant(), false, false, null); // Module\Cmdlet
            var bare = (ext.Success ? last[..^ext.Length] : last).ToLowerInvariant();
            return new Resolved(bare, true, !StepGuardNativeTools.Known(bare), name.Replace('/', '\\'));
        }
        if (ext.Success)
        {
            var bare = last[..^ext.Length].ToLowerInvariant();
            return new Resolved(bare, true, !StepGuardNativeTools.Known(bare), null);
        }
        var resolved = ResolveAlias(name).ToLowerInvariant();
        var native = !CmdletRules.ContainsKey(resolved);
        return new Resolved(resolved, native, false, null);
    }

    private void Command(PsCommand c, GuardScope s)
    {
        var inner = new GuardScope(s.Input.Present ? s.Input : s.Dollar, s.Input);
        if (c.Name is not PsString) Node(c.Name, inner);
        // bcdedit /set {current} …: a native tool gets the block's text; it never runs as code.
        var toNative = c.Name is PsString ns && ResolveName(ns.Value) is { Native: true } nr
            && (!CmdletShape.IsMatch(nr.Key) || StepGuardNativeTools.KnownAnywhere(nr.Key));
        foreach (var el in c.Elements)
            if (!(toNative && el is PsScriptBlock sb && BraceWord(sb) is not null)) Node(el, inner);
        Redirections(c.Redirections, s);

        Resolved? r = null;
        string? raw = null;
        if (c.Name is PsString str) r = ResolveName(raw = str.Value);
        else if (c.Name is PsScriptBlock) return; // & { … }: its body was walked
        else if (Single(Fold(c.Name, s)) is { } folded) r = ResolveName(raw = folded);
        if (r is null)
        {
            Danger(StepReasons.CommandName);
            TextScan(c.Elements, s);
            foreach (var word in Strings(c.Name)) TextScan(word); // & (Get-Command iex)
            return;
        }
        // §21 final R item 5: a program named without a folder (vendor-tool.exe) is listed by its name; the check finds it
        // on the step's own PATH, as the run does.
        if (r.ProgramFile) ProgramOnPath(r.Path ?? raw);
        else if (r.Path is not null) RecordProgram(r.Path);
        if (DriveFunction.IsMatch(r.Key) || r.Key is "cd.." or "cd\\") cwd = StepGuardPaths.UnknownFolder; // D:, cd.., cd\ (default functions)
        else if (!Resolvable(r)) Danger(StepReasons.CommandName);
        // A bare name without an extension that no rule of the guard knows (vendor-tool, read as a cmdlet by its shape): a
        // file of that name on the step's PATH runs when no cmdlet has the name, so the check looks it up there first.
        if (r.Native && r.Path is null && !r.ProgramFile && raw is not null && !Extension.IsMatch(raw.Trim()) && !DriveFunction.IsMatch(r.Key)
            && r.Key.Equals(raw.Trim(), StringComparison.OrdinalIgnoreCase) // never an alias the 5.1 table resolved
            && r.Key is not ("cd.." or "cd\\") && !StepGuardNativeTools.KnownAnywhere(r.Key) && !BlockedNames.ContainsKey(r.Key) && !functions.Contains(r.Key))
            BareCommand(raw);
        var cmdlet = !r.Native || (r.Path is null && r.Key.Contains('-') && !StepGuardNativeTools.Known(r.Key) && !BlockedNames.ContainsKey(r.Key));
        var call = new GuardCall { Key = r.Key, Ast = c, Argv = cmdlet ? [] : Argv(c, inner), Scope = inner, Path = r.Path };
        if (CmdletRules.TryGetValue(r.Key, out var rule) && !r.Native) rule(this, call);
        else if (cmdlet) CmdletFamily(call, r.Key, asCmdlet: true);
        else Native(call);
    }

    private static readonly Regex DriveFunction = new("^[a-z]:$", RegexOptions.CultureInvariant);
    private static readonly Regex CmdletShape = new(@"^[a-z]+-[a-z0-9_]+$", RegexOptions.CultureInvariant);

    /// <summary>
    /// R1 (§21 review B2): a command name the guard can place. A cmdlet (by its rule, the alias table or its Verb-Noun
    /// shape), a native tool it knows, a program written as a path, or a function whose body this step defines. Anything
    /// else (a bare name of an unknown program, which could be a file the step just downloaded, an alias or a function set
    /// elsewhere) is Danger.
    /// </summary>
    private bool Resolvable(Resolved r) =>
        r.Path is not null || !r.Native || CmdletShape.IsMatch(r.Key) || StepGuardNativeTools.KnownAnywhere(r.Key) || BlockedNames.ContainsKey(r.Key)
        || functions.Contains(r.Key);

    /// <summary>A native command's argument list as PowerShell passes it (null entries: not constant). After <c>--%</c>
    /// the rest is raw text, split as cmd would (with <c>%NAME%</c> expanded).</summary>
    private List<string?> Argv(PsCommand c, GuardScope s)
    {
        var argv = new List<string?>();
        for (var i = 0; i < c.Elements.Count; i++)
        {
            var el = c.Elements[i];
            var stop = el switch
            {
                PsParameter p => p.Text.StartsWith("--%", StringComparison.Ordinal) ? p.Text[3..] : null,
                PsString { Kind: "BareWord" } w => w.Value.StartsWith("--%", StringComparison.Ordinal) ? w.Value[3..] : null,
                _ => null,
            };
            if (stop is not null)
            {
                var rest = stop + string.Concat(c.Elements.Skip(i + 1).Select(x => " " + (x is PsString xs ? xs.Value : x is PsParameter xp ? xp.Text : "")));
                argv.AddRange(StepGuardCmd.Tokens(ExpandPercent(rest) ?? rest, out _).Select(t => (string?)t));
                if (ExpandPercent(rest) is null) argv.Add(null);
                break;
            }
            argv.Add(el switch
            {
                PsParameter { Argument: null } p => p.Text,
                PsParameter p => "-" + p.Name + ":" + Single(Fold(p.Argument, s)),
                PsScriptBlock b => BraceWord(b),
                _ => Single(Fold(el, s)),
            });
        }
        return argv;
    }

    /// <summary><c>{current}</c> written bare: PowerShell passes a script block to a native tool as its text.</summary>
    private static string? BraceWord(PsScriptBlock b) =>
        b.Statements is [PsPipeline { Elements: [PsCommand { Name: PsString { Kind: "BareWord" } w, Elements.Count: 0 }] }] ? "{" + w.Value + "}" : null;

    /// <summary>Strings that name a blocked command, for text the guard cannot parse (another shell's code).</summary>
    private void TextScan(IEnumerable<PsNode> nodes, GuardScope s)
    {
        foreach (var n in nodes)
            if (Fold(n, s) is { } vs)
                foreach (var v in vs) TextScan(v);
    }

    /// <summary>Every constant string under a node.</summary>
    private static IEnumerable<string> Strings(PsNode n) =>
        n is PsString s ? [s.Value] : Children(n).SelectMany(Strings);

    internal void TextScan(string text)
    {
        foreach (var raw in Regex.Split(text, @"[^A-Za-z0-9_\-.]+", RegexOptions.CultureInvariant))
        {
            var w = raw.Trim('.', '-').ToLowerInvariant();
            if (w.EndsWith(".exe", StringComparison.Ordinal) || w.EndsWith(".com", StringComparison.Ordinal)) w = w[..^4];
            if (w.Length == 0) continue;
            var resolved = ResolveAlias(w).ToLowerInvariant();
            if (BlockedNames.TryGetValue(resolved, out var why)) Block(why);
        }
    }

    /// <summary>Commands blocked by their name alone (also looked for in text the guard cannot parse).</summary>
    internal static readonly Dictionary<string, string> BlockedNames = WithHardwareTools(new(StringComparer.OrdinalIgnoreCase)
    {
        ["format-volume"] = StepReasons.Format,
        ["diskpart"] = StepReasons.Diskpart,
        ["clear-disk"] = StepReasons.Disk,
        ["initialize-disk"] = StepReasons.Disk,
        ["remove-partition"] = StepReasons.Disk,
        ["remove-virtualdisk"] = StepReasons.Disk,
        ["remove-storagepool"] = StepReasons.Disk,
        ["remove-physicaldisk"] = StepReasons.Disk,
        ["reset-physicaldisk"] = StepReasons.Disk,
        ["bootrec"] = StepReasons.Boot,
        ["bcdboot"] = StepReasons.Boot,
        ["bootsect"] = StepReasons.Boot,
        ["disable-computerrestore"] = StepReasons.SystemRestore,
        ["remove-computerrestorepoint"] = StepReasons.ShadowCopies,
        ["clear-tpm"] = StepReasons.Tpm,
        ["update-storagefirmware"] = StepReasons.Firmware,
        ["set-securebootuefi"] = StepReasons.Firmware,
        ["format-securebootuefi"] = StepReasons.Firmware,
        ["remove-bitlockerkeyprotector"] = StepReasons.BitLockerRecovery,
        ["sysprep"] = StepReasons.ResetWindows,
        ["systemreset"] = StepReasons.ResetWindows,
        ["resetengine"] = StepReasons.ResetWindows,
        ["invoke-expression"] = StepReasons.RuntimeCode,
        ["add-type"] = StepReasons.RuntimeCode,
        ["set-alias"] = StepReasons.RuntimeCode,
        ["new-alias"] = StepReasons.RuntimeCode,
        ["import-alias"] = StepReasons.RuntimeCode,
        ["hpfirmwareupdrec"] = StepReasons.Firmware,
        ["hpfirmwareupdrec64"] = StepReasons.Firmware,
        ["hpqflash"] = StepReasons.Firmware,
        ["hpqflash64"] = StepReasons.Firmware,
        ["winuptp"] = StepReasons.Firmware,
        ["winuptp64"] = StepReasons.Firmware,
        ["flash64"] = StepReasons.Firmware,
        ["afuwin"] = StepReasons.Firmware,
        ["afuwinx64"] = StepReasons.Firmware,
        ["fptw"] = StepReasons.Firmware,
        ["fptw64"] = StepReasons.Firmware,
        ["h2offt-w"] = StepReasons.Firmware,
        ["h2offt-wx64"] = StepReasons.Firmware,
        ["winphlash"] = StepReasons.Firmware,
        ["winphlash64"] = StepReasons.Firmware,
        ["nvflash"] = StepReasons.Firmware,
        ["nvflash64"] = StepReasons.Firmware,
        ["amdvbflash"] = StepReasons.Firmware,
        ["atiwinflash"] = StepReasons.Firmware,
        ["cctk"] = StepReasons.Firmware,
        ["biosconfigutility"] = StepReasons.Firmware,
        ["biosconfigutility64"] = StepReasons.Firmware,
    });

    private static Dictionary<string, string> WithHardwareTools(Dictionary<string, string> names)
    {
        foreach (var t in StepGuardHardware.BlockedTools) names[t] = StepReasons.Hardware;
        return names;
    }

    // ---- Binding.

    internal GuardBound Bind(GuardCall c, GuardSpec spec)
    {
        var b = new GuardBound();
        if (c.Ast is null) return b;
        var positional = new List<PsNode>();
        var els = c.Ast.Elements;
        for (var i = 0; i < els.Count; i++)
        {
            var el = els[i];
            if (el is PsVariable { Splatted: true }) { b.Splat = true; continue; }
            if (el is not PsParameter p) { positional.Add(el); continue; }
            var param = spec.Find(p.Name);
            if (param is null) { b.Unknown = true; continue; }
            var list = b.Named.TryGetValue(param.Name, out var existing) ? existing : b.Named[param.Name] = [];
            if (p.Argument is not null) list.Add(p.Argument);
            else if (!param.Switch && i + 1 < els.Count && els[i + 1] is not PsParameter) list.Add(els[++i]);
        }
        var slots = spec.Params.Where(p => p.Position is not null && !b.Named.ContainsKey(p.Name)).OrderBy(p => p.Position).ToList();
        var k = 0;
        foreach (var v in positional)
        {
            if (k < slots.Count) b.Named[slots[k++].Name] = [v];
            else b.Extra.Add(v);
        }
        return b;
    }

    /// <summary>Whether a switch is on (present and not <c>:$false</c>), or a parameter is given a value other than false.</summary>
    internal bool On(GuardBound b, GuardScope s, string name)
    {
        if (!b.Named.TryGetValue(name, out var v)) return false;
        if (v.Count == 0) return true;
        var f = Single(Fold(v[0], s));
        return f is null || !(f.Equals("False", StringComparison.OrdinalIgnoreCase) || f == "0");
    }

    /// <summary>The folded constant values of the given parameters; null when one is not constant.</summary>
    internal List<string>? Values(GuardBound b, GuardScope s, params string[] names)
    {
        var all = new List<string>();
        foreach (var n in b.Values(names))
        {
            if (Fold(n, s) is not { } v) return null;
            all.AddRange(v);
        }
        return all;
    }

    // ---- Targets.

    /// <summary>
    /// The targets of a destructive cmdlet: its path parameters and any value binding could not place (conservatively);
    /// with none given, the pipeline input. Not constant → Danger; each constant target goes through <see cref="Target"/>.
    /// </summary>
    private void Targets(GuardCall c, GuardSpec spec, Use use, params string[] pathParams)
    {
        var b = Bind(c, spec);
        var nodes = b.Values(pathParams).Concat(b.Extra).ToList();
        if (b.Splat) Unknown(use);
        if (nodes.Count == 0)
        {
            if (c.Scope.Input.Present)
            {
                if (c.Scope.Input.Paths is { } input) foreach (var v in input) Target(v, use);
                else Unknown(use);
            }
            return;
        }
        foreach (var n in nodes)
        {
            if (Fold(n, c.Scope) is { } vs) foreach (var v in vs) Target(v, use);
            else Unknown(use);
        }
    }

    private void Unknown(Use use)
    {
        if (use == Use.Write) writtenUnknown = true; // S-31: a write the guard can't place may land on any later overwrite
        if (use == Use.Delete) Tag(StepTags.DeletesForGood);
        if (use != Use.Write) Danger(StepReasons.TargetUnknown);
    }

    /// <summary>One constant target of a delete, move, sweep or write.</summary>
    private void Target(string value, Use use)
    {
        var p = paths.Normalize(value, cwd);
        if (use == Use.Write) Wrote(p);
        switch (p.Kind)
        {
            case GuardPathKind.Registry:
                Tag(StepTags.Registry);
                if (StepGuardPaths.RegistryAdmin(p)) Admin();
                if (StepGuardPaths.RegistryNetwork(p)) Tag(StepTags.Network);
                if (use != Use.Write && StepGuardPaths.RegistryHit(p)) Raise(StepTier.BlockedByTarget, StepReasons.RegistryHive);
                return;
            case GuardPathKind.Other:
                var provider = Regex.Match(value.Trim(), @"^(?:Microsoft\.PowerShell\.Core\\)?(alias|function|variable|env|environment)::?",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (!provider.Success) return;
                var drive = provider.Groups[1].Value.ToLowerInvariant();
                if (drive is "alias" or "function")
                {
                    // Removing one is a shadowing trick (Danger); writing, renaming or copying one makes text a command (R2).
                    if (use == Use.Delete) Danger(StepReasons.Alias);
                    else Block(StepReasons.RuntimeCode);
                }
                else if (use != Use.Delete)
                {
                    if (drive == "variable") varsTainted = true;
                    else envAllTainted = true;
                }
                return;
            case GuardPathKind.Unknown:
                Unknown(use);
                return;
            case GuardPathKind.Scratch:
                if (use == Use.Delete) Tag(StepTags.DeletesForGood);
                if (linksMade && use != Use.Write) Danger(StepReasons.TargetUnknown);
                return;
        }
        if (use == Use.Delete) Tag(StepTags.DeletesForGood);
        // S-2: Windows opens every file in a Startup folder at sign-in, whatever its kind.
        if (use == Use.Write && StepGuardPaths.Autostart(p))
        {
            Tag(StepTags.Program);
            outsideJob = true;
            Danger(StepReasons.Autostart);
        }
        if (paths.IsSystem(p)) Admin();
        if (use != Use.Write && paths.Hit(p)) Raise(StepTier.BlockedByTarget, StepReasons.ProtectedPath);
        else if (linksMade && use != Use.Write) Danger(StepReasons.TargetUnknown);
    }

    /// <summary>Copy-Item and Move-Item -Destination: a write where the file lands (S-2: a Startup folder). Copy-Item
    /// replaces a file already there, and so does Move-Item -Force (S-6).</summary>
    private void Destination(GuardCall c, GuardSpec spec)
    {
        var b = Bind(c, spec);
        if (b.Splat) return;
        var replaces = c.Key == "copy-item" || On(b, c.Scope, "Force");
        foreach (var n in b.Values("Destination"))
            if (Fold(n, c.Scope) is { } vs)
                foreach (var v in vs)
                {
                    if (replaces) Overwrite(v);
                    else Target(v, Use.Write);
                }
    }

    /// <summary>The file a <c>&gt;</c> (replaces it, S-6) or <c>&gt;&gt;</c> (adds to it) redirection writes.</summary>
    private void RedirectTarget(string value, bool append)
    {
        if (append) Target(value, Use.Write);
        else Overwrite(value);
    }

    /// <summary>S-2: a command Windows starts later on its own (a Run value, a Startup file): danger, and the command
    /// itself, when it is known, is read like a scheduled task's (an encoded PowerShell command in it is still blocked).</summary>
    internal void AutostartWrite(string? command, bool known)
    {
        Danger(StepReasons.Autostart);
        if (known && string.IsNullOrWhiteSpace(command)) { Tag(StepTags.Program); return; }
        Launched(known ? command : null, outside: true);
    }

    /// <summary>The paths a Get-ChildItem (its children) or Get-Item gives, when constant; else null.</summary>
    private List<string>? ItemPaths(PsCommand c, string name, GuardScope s)
    {
        var key = name.ToLowerInvariant();
        if (key is not ("get-childitem" or "get-item" or "resolve-path" or "convert-path")) return null;
        var call = new GuardCall { Key = key, Ast = c, Argv = [], Scope = s };
        var b = Bind(call, key == "get-childitem" ? GetChildItemSpec : GetItemSpec);
        if (b.Splat) return null;
        var nodes = b.Values("Path", "LiteralPath").Concat(b.Extra).ToList();
        var values = new List<string>();
        if (nodes.Count == 0) values.Add(".");
        foreach (var n in nodes)
        {
            if (Fold(n, s) is not { } v) return null;
            values.AddRange(v);
        }
        return key == "get-childitem" ? [.. values.Select(v => v.TrimEnd('\\', '/') + @"\*")] : values;
    }

    /// <summary>The value of a one-command pipeline used as an expression: Join-Path, Get-Item and friends with constants.</summary>
    private List<string>? CommandValue(PsCommand c, string name, GuardScope s)
    {
        var key = name.ToLowerInvariant();
        if (key == "join-path")
        {
            var call = new GuardCall { Key = key, Ast = c, Argv = [], Scope = s };
            var b = Bind(call, JoinPathSpec);
            if (b.Splat || b.Unknown) return null;
            var parents = Values(b, s, "Path");
            var children = Values(b, s, "ChildPath", "AdditionalChildPath");
            if (parents is null || children is null || parents.Count == 0) return null;
            return [.. parents.Select(p => CombinePaths([p, .. children.Select(x => x.TrimStart('\\', '/'))]))];
        }
        return ItemPaths(c, name, s);
    }

    // ---- Specs.

    private static readonly GuardSpec RemoveItemSpec = new("Path:0 LiteralPath|PSPath|LP Filter Include Exclude Credential Stream Recurse! Force!");
    private static readonly GuardSpec GetChildItemSpec = new("Path:0 LiteralPath|PSPath|LP Filter:1 Include Exclude Depth Attributes Recurse|s! Force! Name! File! Directory|ad|d! Hidden|ah|h! ReadOnly|ar! System|as! FollowSymlink!");
    private static readonly GuardSpec GetItemSpec = new("Path:0 LiteralPath|PSPath|LP Filter Include Exclude Credential Stream Force! Relative! ErrorAction");
    private static readonly GuardSpec MoveItemSpec = new("Path:0 LiteralPath|PSPath|LP Destination:1 NewName Filter Include Exclude Credential Force! PassThru!");
    private static readonly GuardSpec CopyItemSpec = new("Path:0 LiteralPath|PSPath|LP Destination:1 Filter Include Exclude Credential ToSession FromSession Container! Recurse! Force! PassThru!");
    private static readonly GuardSpec SetAclSpec = new("Path:0 LiteralPath|PSPath|LP InputObject AclObject:1 SecurityDescriptor CentralAccessPolicy Filter Include Exclude ClearCentralAccessPolicy! Passthru!");
    private static readonly GuardSpec LocationSpec = new("Path:0 LiteralPath|PSPath|LP StackName PassThru!");
    private static readonly GuardSpec NewItemSpec = new("Path:0 Name ItemType|Type Value|Target Credential Force!");
    private static readonly GuardSpec ItemPropertySpec = new("Path:0 LiteralPath|PSPath|LP Name:1 Value:2 NewName Destination PropertyType|Type InputObject Filter Include Exclude Credential Force! PassThru!");
    private static readonly GuardSpec ItemValueSpec = new("Path:0 LiteralPath|PSPath|LP Value:1 Filter Include Exclude Credential Stream Encoding Force! PassThru! NoNewline!");
    private static readonly GuardSpec StartProcessSpec = new("FilePath|PSPath:0 ArgumentList|Args:1 Credential|RunAs WorkingDirectory LoadUserProfile|Lup! NoNewWindow|nnw! PassThru! RedirectStandardError|RSE RedirectStandardInput|RSI RedirectStandardOutput|RSO Verb WindowStyle Wait! UseNewEnvironment!");
    private static readonly GuardSpec WebSpec = new("Uri:0 OutFile Method Body:1 Headers ContentType UserAgent WebSession SessionVariable|SV InFile TimeoutSec MaximumRedirection Proxy ProxyCredential Credential CertificateThumbprint Certificate TransferEncoding UseBasicParsing! UseDefaultCredentials! DisableKeepAlive! PassThru! ProxyUseDefaultCredentials!");
    private static readonly GuardSpec JoinPathSpec = new("Path|PSPath:0 ChildPath:1 AdditionalChildPath:2 Resolve! Credential");
    private static readonly GuardSpec ImportModuleSpec = new("Name:0 FullyQualifiedName Assembly ModuleInfo Prefix Function Cmdlet Variable Alias ArgumentList|Args Version|MinimumVersion MaximumVersion RequiredVersion Scope PSSession CimSession CimResourceUri CimNamespace Force! PassThru! AsCustomObject! Global! NoClobber! DisableNameChecking!");
    private static readonly GuardSpec FileRunSpec = new("FilePath|PSPath|Path:0 ScriptBlock|Command InputObject ArgumentList|Args ComputerName|Cn Credential Name");
    private static readonly GuardSpec AliasSpec = new("Name:0 Value:1 Description Option Scope Force! PassThru!");

    // ---- Cmdlet rules.

    private delegate void CmdletRule(StepGuardWalk w, GuardCall c);

    private static readonly Dictionary<string, CmdletRule> CmdletRules = BuildCmdletRules();

    private static Dictionary<string, CmdletRule> BuildCmdletRules()
    {
        var r = new Dictionary<string, CmdletRule>(StringComparer.OrdinalIgnoreCase);
        void Add(CmdletRule rule, params string[] names) { foreach (var n in names) r[n] = rule; }

        foreach (var (name, why) in BlockedNames)
            if (name.Contains('-')) r[name] = (w, _) => w.Block(why);

        // Deleting, moving, sweeping.
        Add((w, c) => w.Targets(c, RemoveItemSpec, Use.Delete, "Path", "LiteralPath"), "remove-item");
        Add((w, c) => w.Targets(c, ItemValueSpec, Use.Delete, "Path", "LiteralPath"), "clear-item");
        Add((w, c) => { w.Targets(c, MoveItemSpec, Use.Move, "Path", "LiteralPath"); w.Destination(c, MoveItemSpec); }, "move-item");
        Add((w, c) => { w.Targets(c, MoveItemSpec, Use.Move, "Path", "LiteralPath"); w.RenameDestination(c); }, "rename-item");
        Add((w, c) => { w.Targets(c, CopyItemSpec, Use.Write, "Path", "LiteralPath"); w.Destination(c, CopyItemSpec); }, "copy-item");
        Add((w, c) => w.Targets(c, SetAclSpec, Use.Sweep, "Path", "LiteralPath"), "set-acl");
        Add((w, c) => w.Targets(c, ItemPropertySpec, Use.Write, "Path", "LiteralPath"),
            "copy-itemproperty", "move-itemproperty", "rename-itemproperty");
        Add((w, c) => w.ItemPropertyWrite(c), "set-itemproperty", "new-itemproperty");
        Add((w, c) => { w.Tag(StepTags.Registry); w.Targets(c, ItemPropertySpec, Use.Write, "Path", "LiteralPath"); },
            "remove-itemproperty", "clear-itemproperty");
        Add((w, c) => w.Targets(c, ItemValueSpec, Use.Write, "Path", "LiteralPath"), "set-item");
        Add((w, c) => w.Tag(StepTags.DeletesForGood), "clear-recyclebin");
        Add((w, c) => w.Targets(c, ItemValueSpec, Use.Delete, "Path", "LiteralPath"), "clear-content");
        Add((w, c) => w.ContentWrite(c), "set-content", "add-content");
        Add((w, c) => w.OutFile(c), "out-file");
        Add((w, c) => w.NewItem(c), "new-item");
        Add((w, c) => w.Location(c), "set-location", "push-location");
        Add((w, _) => w.cwd = StepGuardPaths.UnknownFolder, "pop-location");
        Add((w, _) => w.linksMade = true, "new-psdrive");
        Add((w, c) => w.AliasDefinition(c), "set-alias", "new-alias", "import-alias");

        // Commands that start other code later or elsewhere (§21 review B3).
        Add((w, c) => w.TaskAction(c), "new-scheduledtaskaction");
        Add((w, c) => w.TaskRegister(c), "register-scheduledtask", "set-scheduledtask");
        Add((w, c) => { w.Danger(StepReasons.Alias); w.TextScan(c.Ast!.Elements, c.Scope); }, "set-psbreakpoint");

        // Code built or decoded at run time; other code the step starts.
        Add((w, c) => w.StartProcess(c), "start-process");
        Add((w, c) => w.RunFile(c), "invoke-command", "start-job", "invoke-item");
        Add((w, c) => w.ImportModule(c), "import-module");
        // S-1: code installed from a gallery, a package source or an app package: fetched, then run as the user (or all users).
        Add((w, c) => w.RemoteInstall(c), "install-module", "install-script", "install-package", "install-packageprovider",
            "import-packageprovider", "update-module", "update-script", "save-module", "save-script", "save-package",
            "register-psrepository", "set-psrepository", "register-packagesource", "set-packagesource",
            "add-appxpackage", "add-appxprovisionedpackage", "add-appprovisionedpackage");
        Add((w, c) => w.ExecutionPolicy(c), "set-executionpolicy");

        // F-5 (sg-3.7): common cmdlets that were danger only because no rule knew them.
        Add((w, c) => w.ScheduledTaskState(c), "enable-scheduledtask", "disable-scheduledtask", "start-scheduledtask", "stop-scheduledtask",
            "unregister-scheduledtask");
        Add((w, c) => w.Archive(c), "expand-archive", "compress-archive");
        Add((w, c) => w.AppxRemove(c), "remove-appxpackage", "remove-appxprovisionedpackage", "remove-appprovisionedpackage");
        Add((w, c) => { w.Tag(StepTags.Security); w.Targets(c, UnblockFileSpec, Use.Write, "Path", "LiteralPath"); }, "unblock-file");
        // S-37: an approved step must not leave text on the clipboard for the user to paste later unseen: what the user had
        // copied is replaced (unsaved), a red badge, so the exact command is shown in Windows' own confirm.
        Add((w, _) => w.Tag(StepTags.Unsaved), "set-clipboard");
        Add((w, c) => w.RenameComputer(c), "rename-computer");

        // Restarts, sign-outs, closing programs.
        Add((w, _) => w.Tag(StepTags.RestartsNow, StepTags.Unsaved), "restart-computer");
        Add((w, _) => w.Tag(StepTags.Unsaved), "stop-computer", "stop-process");

        // Services.
        Add((w, _) => { w.Tag(StepTags.Service); w.Admin(); },
            "start-service", "restart-service", "resume-service", "remove-service");
        Add((w, c) => { w.Tag(StepTags.Service); w.Admin(); w.NewService(c); }, "new-service");
        Add((w, c) => w.MpExclusions(c), "add-mppreference");
        Add((w, c) => w.Service(c), "set-service", "stop-service", "suspend-service");
        Add((w, c) => w.MpPreference(c), "set-mppreference");

        // Drivers.
        Add((w, _) => { w.Tag(StepTags.Driver); w.Admin(); },
            "add-windowsdriver", "remove-windowsdriver", "disable-pnpdevice", "enable-pnpdevice");
        Add((w, _) => w.Admin(), "export-windowsdriver");

        // Downloads.
        Add((w, c) => w.Web(c), "invoke-webrequest", "invoke-restmethod");
        Add((w, _) => w.Tag(StepTags.Download), "start-bitstransfer");

        // Restore points, BitLocker, TPM, disks.
        Add((w, _) => { w.Admin(); w.Tag(StepTags.Slow); }, "checkpoint-computer");
        Add((w, _) => w.Admin(), "enable-computerrestore", "suspend-bitlocker", "resume-bitlocker", "backup-bitlockerkeyprotector",
            "add-bitlockerkeyprotector", "lock-bitlocker", "unlock-bitlocker", "enable-bitlockerautounlock", "disable-bitlockerautounlock",
            "clear-bitlockerautounlock", "enable-tpmautoprovisioning", "disable-tpmautoprovisioning",
            "remove-mppreference", "new-localuser", "remove-localuser", "set-localuser", "enable-localuser", "disable-localuser",
            "rename-localuser", "add-localgroupmember", "remove-localgroupmember");
        Add((w, _) => { w.Admin(); w.Tag(StepTags.RestartsNow, StepTags.Unsaved); }, "restore-computer");
        Add((w, _) => { w.Admin(); w.Tag(StepTags.EncryptionOff, StepTags.Slow); }, "disable-bitlocker");
        Add((w, _) => { w.Admin(); w.Tag(StepTags.Slow); }, "enable-bitlocker", "repair-windowsimage", "optimize-volume",
            "enable-windowsoptionalfeature", "disable-windowsoptionalfeature", "add-windowspackage", "remove-windowspackage",
            "add-windowscapability", "remove-windowscapability");
        Add((w, _) => w.Tag(StepTags.Slow), "start-mpscan", "update-mpsignature");
        Add((w, c) => w.Flags(c, StepReasons.Tpm, ("AllowClear", true)), "initialize-tpm");
        Add((w, c) => w.Flags(c, StepReasons.Disk, ("IsOffline", false), ("IsReadOnly", false), ("PartitionStyle", false)), "set-disk");
        Add((w, c) => w.Flags(c, StepReasons.Disk, ("IsOffline", false), ("IsReadOnly", false), ("IsActive", false), ("IsHidden", false),
            ("GptType", false), ("MbrType", false), ("IsShadowCopy", false), ("IsDAX", false)), "set-partition");

        // ForEach-Object Delete: a method called on every input object by name.
        Add((w, c) => w.ForEachMember(c), "foreach-object");

        // WMI and CIM.
        Add((w, c) => w.CimRemove(c), "remove-ciminstance", "remove-wmiobject");
        Add((w, c) => w.CimMethod(c), "invoke-cimmethod", "invoke-wmimethod");
        Add((w, c) => w.CimSet(c), "set-ciminstance", "set-wmiinstance");

        return r;
    }

    private static readonly GuardSpec ScheduledTaskSpec = new("TaskName:0 TaskPath:1 InputObject CimSession ThrottleLimit AsJob! PassThru!");
    private static readonly GuardSpec ExpandArchiveSpec = new("Path:0 LiteralPath|PSPath DestinationPath:1 Force! PassThru!");
    private static readonly GuardSpec CompressArchiveSpec = new("Path:0 LiteralPath|PSPath DestinationPath:1 CompressionLevel Update! Force! PassThru!");
    private static readonly GuardSpec AppxRemoveSpec = new("Package|PackageFullName:0 PackageName User AllUsers! PreserveApplicationData! PreserveRoamableApplicationData! Online! Path WindowsDirectory SystemDrive LogPath ScratchDirectory LogLevel RegionalSettings");
    private static readonly GuardSpec UnblockFileSpec = new("Path:0 LiteralPath|PSPath");
    private static readonly GuardSpec RenameComputerSpec = new("NewName:0 ComputerName DomainCredential LocalCredential WsmanAuthentication Protocol Restart! Force! PassThru!");

    /// <summary>
    /// F-5: Enable- and Start-ScheduledTask make a task's program run, on its trigger or now, outside the step's job (a
    /// program, detached); S-32: Enable-ScheduledTask turns on a task Windows then starts on its own (autostart danger);
    /// Stop-ScheduledTask ends what it is running (unsaved work); Unregister-ScheduledTask removes the
    /// task (deletes); Disable-ScheduledTask only keeps it from starting. A task Windows keeps under \Microsoft\ needs
    /// administrator rights.
    /// </summary>
    private void ScheduledTaskState(GuardCall c)
    {
        switch (c.Key)
        {
            case "enable-scheduledtask": Tag(StepTags.Program); outsideJob = true; Danger(StepReasons.Autostart); break;
            case "start-scheduledtask": Tag(StepTags.Program); outsideJob = true; break;
            case "stop-scheduledtask": Tag(StepTags.Unsaved); break;
            case "unregister-scheduledtask": Tag(StepTags.Deletes); break;
        }
        var b = Bind(c, ScheduledTaskSpec);
        if (Values(b, c.Scope, "TaskPath") is { } taskPaths && taskPaths.Any(p => p.TrimStart('\\').StartsWith("Microsoft\\", StringComparison.OrdinalIgnoreCase)))
            Admin();
        // S-37: turning off Defender's or Windows Update's own tasks switches a protection off. The task's path or name, or
        // (piped in from Get-ScheduledTask) any text of the step, names them.
        if (c.Key == "disable-scheduledtask" && (SecurityTask(Values(b, c.Scope, "TaskPath")) || SecurityTask(Values(b, c.Scope, "TaskName"))
                || (!b.Has("TaskPath") || b.Splat || c.Scope.Input.Present) && strings.Any(s => SecurityTask([s]))))
        {
            Tag(StepTags.Security);
            Admin(); // Windows keeps these under \Microsoft\Windows\
        }
    }

    /// <summary>S-37: a scheduled task of Microsoft Defender or Windows Update (its folder under \Microsoft\Windows\, or its name).</summary>
    internal static bool SecurityTask(IEnumerable<string?>? names) =>
        names is not null && names.Any(n => n is not null && SecurityTaskWords.Any(w => n.Contains(w, StringComparison.OrdinalIgnoreCase)));

    private static readonly string[] SecurityTaskWords = ["Windows Defender", "WindowsUpdate", "UpdateOrchestrator", "WaaSMedic", "Microsoft Defender"];

    /// <summary>
    /// F-5: Expand-Archive and Compress-Archive write where -DestinationPath points (Expand-Archive with none: a folder named
    /// after the archive in the current folder). With -Force (or -Update) they replace what is there (S-6). The archive
    /// itself is only read. A destination that isn't constant is danger.
    /// </summary>
    private void Archive(GuardCall c)
    {
        var expand = c.Key == "expand-archive";
        var b = Bind(c, expand ? ExpandArchiveSpec : CompressArchiveSpec);
        if (b.Splat) { Danger(StepReasons.TargetUnknown); return; }
        var replaces = On(b, c.Scope, "Force") || (!expand && On(b, c.Scope, "Update"));
        List<string>? dest;
        if (b.Has("DestinationPath")) dest = Values(b, c.Scope, "DestinationPath");
        else if (!expand) return; // Compress-Archive can't run without one
        else dest = Values(b, c.Scope, "Path", "LiteralPath") is { Count: > 0 } archives
            ? [.. archives.Select(a => System.IO.Path.GetFileNameWithoutExtension(a.TrimEnd('\\', '/')))]
            : null;
        if (dest is null) { Danger(StepReasons.TargetUnknown); return; }
        foreach (var v in dest)
        {
            if (replaces) Overwrite(v);
            else Target(v, Use.Write);
        }
    }

    /// <summary>F-5: Remove-AppxPackage removes an app (deletes); for every user, or a provisioned package, it needs
    /// administrator rights.</summary>
    private void AppxRemove(GuardCall c)
    {
        Tag(StepTags.Deletes);
        if (c.Key != "remove-appxpackage") { Admin(); return; }
        var b = Bind(c, AppxRemoveSpec);
        if (On(b, c.Scope, "AllUsers") || b.Has("User") || b.Splat) Admin();
    }

    /// <summary>F-5: Rename-Computer needs administrator rights and takes effect at the next restart (-Restart: now).</summary>
    private void RenameComputer(GuardCall c)
    {
        Admin();
        var b = Bind(c, RenameComputerSpec);
        if (On(b, c.Scope, "Restart")) Tag(StepTags.RestartsNow, StepTags.Unsaved);
        else Tag(StepTags.Restart);
    }

    /// <summary>A cmdlet whose named flags make it blocked (any value but false; a switch when present).</summary>
    private void Flags(GuardCall c, string why, params (string Name, bool Switch)[] flags)
    {
        Admin();
        if (c.Ast is null) return;
        var els = c.Ast.Elements;
        if (els.Any(e => e is PsVariable { Splatted: true })) { Danger(StepReasons.TargetUnknown); return; }
        for (var i = 0; i < els.Count; i++)
        {
            if (els[i] is not PsParameter p || p.Name.Length < 3) continue;
            foreach (var (name, sw) in flags)
            {
                if (!name.StartsWith(p.Name, StringComparison.OrdinalIgnoreCase)) continue;
                var value = p.Argument ?? (!sw && i + 1 < els.Count && els[i + 1] is not PsParameter ? els[i + 1] : null);
                var f = value is null ? (sw ? "True" : null) : Single(Fold(value, c.Scope));
                if (f is null && value is not null) { Danger(StepReasons.TargetUnknown); continue; }
                if (f is null || !(f.Equals("False", StringComparison.OrdinalIgnoreCase) || f == "0")) Block(why);
            }
        }
    }

    private static readonly GuardSpec ForEachSpec = new("Process:0 MemberName Begin End RemainingScripts ArgumentList|Args InputObject");

    private void ForEachMember(GuardCall c)
    {
        var b = Bind(c, ForEachSpec);
        foreach (var n in b.Values("Process", "MemberName").Concat(b.Extra))
        {
            if (n is PsScriptBlock) continue;
            if (Single(Fold(n, c.Scope)) is not { } member) { Danger(StepReasons.DynamicMember); continue; }
            Method(member, c.Scope);
            if (member.Equals("Delete", StringComparison.OrdinalIgnoreCase) && !Mentions("win32_shadowcopy") && !Mentions("win32_userprofile"))
            {
                if (c.Scope.Input.Present && c.Scope.Input.Paths is { } input) foreach (var v in input) Target(v, Use.Delete);
                else Unknown(Use.Delete);
            }
        }
    }

    private void NewItem(GuardCall c)
    {
        var b = Bind(c, NewItemSpec);
        var type = Values(b, c.Scope, "ItemType");
        if (type is null || type.Any(t => t.ToLowerInvariant() is "junction" or "symboliclink" or "hardlink")) linksMade = true;
        if (b.Splat) linksMade = true;
        foreach (var n in b.Values("Path"))
        {
            if (Fold(n, c.Scope) is { } vs) foreach (var v in vs) Target(v, Use.Write);
        }
    }

    private void Location(GuardCall c)
    {
        var b = Bind(c, LocationSpec);
        var v = Values(b, c.Scope, "Path", "LiteralPath");
        if (v is not [var one] || b.Splat) { cwd = StepGuardPaths.UnknownFolder; return; }
        cwd = FolderOf(one, cwd);
    }

    /// <summary>Set-Content, Add-Content: a write; a wildcard path overwrites every file it matches (Set-Content), which is a delete.</summary>
    private void ContentWrite(GuardCall c)
    {
        var b = Bind(c, ItemValueSpec);
        if (b.Splat) return;
        foreach (var (n, literal) in b.Values("Path").Select(n => (n, false)).Concat(b.Values("LiteralPath").Select(n => (n, true))))
        {
            if (Fold(n, c.Scope) is not { } vs) continue;
            foreach (var v in vs)
            {
                if (!literal && c.Key == "set-content" && StepGuardPaths.HasWildcard(v)) Target(v, Use.Delete);
                else if (c.Key == "set-content") Overwrite(v); // S-6: replaces the file's content
                else Target(v, Use.Write);
            }
        }
    }

    private static readonly GuardSpec OutFileSpec = new("FilePath|Path:0 LiteralPath|PSPath|LP Encoding:1 InputObject Width Append! Force! NoClobber! NoNewline!");

    /// <summary>Out-File: a write to its file (S-1: no longer a cmdlet the guard leaves unread); without -Append or
    /// -NoClobber it replaces what the file held (S-6).</summary>
    private void OutFile(GuardCall c)
    {
        var b = Bind(c, OutFileSpec);
        if (b.Splat) return;
        var replaces = !On(b, c.Scope, "Append") && !On(b, c.Scope, "NoClobber");
        foreach (var n in b.Values("FilePath", "LiteralPath"))
            if (Fold(n, c.Scope) is { } vs)
                foreach (var v in vs)
                {
                    if (replaces) Overwrite(v);
                    else Target(v, Use.Write);
                }
    }

    /// <summary>
    /// S-6: a write that replaces a file's content if it is there (Set-Content, Out-File, &gt;, Copy-Item -Destination,
    /// [IO.File]::WriteAll*): a write target, and a file outside the step's own folder gets the "deletes" tag, as what it
    /// held is gone. S-follow: only when something is there now (<see cref="ClassifyContext.ItemExists"/>, read-only); a
    /// path with a wildcard, or no way to look, is tagged. A folder counts as there: a copy into it can replace a file.
    /// </summary>
    private void Overwrite(string value)
    {
        var p = paths.Normalize(value, cwd);
        // S-31: the disk is read before the plan runs, so it can't show what an earlier statement or step puts here.
        var planned = WrittenBefore(p);
        Target(value, Use.Write);
        if (p.Kind != GuardPathKind.FileSystem) return;
        if (!planned && ctx.ItemExists is { } exists && p.Segments.Count > 1 && !p.Segments.Any(StepGuardPaths.HasWildcard)
            && !exists(string.Join('\\', p.Segments))) return;
        Tag(StepTags.Deletes);
    }

    /// <summary>
    /// S-31: the places the plan writes, copies, moves or renames something to, in the order they are read. A plan read in
    /// order (<see cref="StepGuard.AssessInSequence"/>) walks the earlier steps too, so their writes count here.
    /// </summary>
    private readonly List<IReadOnlyList<string>> written = [];
    /// <summary>S-31: something was written to a place the guard can't work out; every later overwrite keeps its tag.</summary>
    private bool writtenUnknown;

    private void Wrote(GuardPath p)
    {
        if (p.Kind == GuardPathKind.FileSystem) written.Add(p.Segments);
        else if (p.Kind == GuardPathKind.Unknown) writtenUnknown = true;
    }

    /// <summary>A path (<paramref name="value"/>, or null when it isn't constant) something is moved, copied or renamed to.</summary>
    internal void WroteTo(string? value, string? folder = null)
    {
        if (value is null) writtenUnknown = true;
        else Wrote(paths.Normalize(value, folder ?? cwd));
    }

    /// <summary>S-31: whether an earlier statement (or step) wrote to <paramref name="p"/> or to one of its folders.</summary>
    private bool WrittenBefore(GuardPath p) =>
        writtenUnknown || p.Kind == GuardPathKind.FileSystem && written.Any(w => w.Count <= p.Segments.Count
            && w.Select((s, i) => string.Equals(s, p.Segments[i], StringComparison.OrdinalIgnoreCase)).All(x => x));

    /// <summary>S-31: a rename's new name, which lands in the folder of what is renamed (or where a full path says).</summary>
    internal void RenamedTo(string? source, string? newName)
    {
        if (source is null || newName is null) { writtenUnknown = true; return; }
        if (newName.IndexOfAny(['\\', '/', ':']) >= 0) { WroteTo(newName); return; }
        var p = paths.Normalize(source, cwd);
        if (p.Kind == GuardPathKind.FileSystem && p.Segments.Count > 1)
            written.Add([.. p.Segments.Take(p.Segments.Count - 1), newName]);
        else if (p.Kind == GuardPathKind.Unknown) writtenUnknown = true;
    }

    /// <summary>Rename-Item -NewName (S-31): where the item lands.</summary>
    private void RenameDestination(GuardCall c)
    {
        var b = Bind(c, MoveItemSpec);
        if (b.Splat) { writtenUnknown = true; return; }
        var sources = b.Values("Path", "LiteralPath").Select(n => Fold(n, c.Scope)).ToList();
        var names = b.Values("NewName", "Destination").Select(n => Fold(n, c.Scope)).ToList();
        if (sources.Count == 0 && c.Scope.Input.Paths is { } input) sources = [input];
        if (sources.Count == 0 || names.Count == 0 || sources.Any(x => x is null) || names.Any(x => x is null)) { writtenUnknown = true; return; }
        foreach (var src in sources.SelectMany(x => x!))
            foreach (var name in names.SelectMany(x => x!))
                RenamedTo(src, name);
    }

    private static readonly GuardSpec TaskActionSpec = new("Execute:0 Argument:1 WorkingDirectory:2 Id CimSession ThrottleLimit AsJob!");
    private static readonly GuardSpec TaskRegisterSpec = new("TaskName:0 TaskPath:1 Action:2 Trigger:3 Settings:4 User:5 Password:6 RunLevel Description Principal InputObject Xml Force! CimSession ThrottleLimit AsJob!");
    private static readonly GuardSpec NewServiceSpec = new("Name|ServiceName:0 BinaryPathName|Path:1 DisplayName Description StartupType Credential DependsOn");

    /// <summary>New-ScheduledTaskAction: the program and arguments the task will start, read like a command (§21 review B3).</summary>
    private void TaskAction(GuardCall c)
    {
        taskActionRead = true;
        outsideJob = true;
        Tag(StepTags.Program);
        var b = Bind(c, TaskActionSpec);
        var exe = Single(Values(b, c.Scope, "Execute"));
        var args = Values(b, c.Scope, "Argument");
        var dir = b.Has("WorkingDirectory") ? Values(b, c.Scope, "WorkingDirectory") : [];
        if (exe is null || args is null || dir is null || b.Splat || b.Unknown)
        {
            Danger(StepReasons.NestedShell);
            if (c.Ast is not null) TextScan(c.Ast.Elements, c.Scope);
            return;
        }
        var folder = dir.Count == 0 ? cwd : FolderOf(Single(dir), cwd);
        InFolder(folder, () => CmdPiece([exe, .. args.SelectMany(a => StepGuardCmd.Tokens(a, out _)).Select(t => (string?)t)]));
    }

    /// <summary>Register-ScheduledTask, Set-ScheduledTask: its command is read only through a New-ScheduledTaskAction in the step.</summary>
    private void TaskRegister(GuardCall c)
    {
        outsideJob = true;
        Tag(StepTags.Program);
        var b = Bind(c, TaskRegisterSpec);
        if (b.Has("Xml") || b.Has("InputObject") || b.Splat || b.Unknown || (b.Has("Action") && !taskActionRead) || (c.Key == "register-scheduledtask" && !b.Has("Action")))
            Danger(StepReasons.NestedShell);
    }

    /// <summary>New-Service -BinaryPathName: the command line the service will start.</summary>
    private void NewService(GuardCall c)
    {
        var b = Bind(c, NewServiceSpec);
        if (!b.Has("BinaryPathName") && !b.Splat) return;
        Launched(b.Splat ? null : Single(Values(b, c.Scope, "BinaryPathName")), outside: true);
    }

    /// <summary>A command line another program will start (a task, a service, WMI, the shell): the same guard reads it as a
    /// cmd line and the worse tier is taken; text that is not a constant is Danger (§21 review B3).</summary>
    internal void Launched(string? text, bool outside)
    {
        Tag(StepTags.Program);
        if (outside) outsideJob = true;
        if (text is null)
        {
            Danger(StepReasons.NestedShell);
            return;
        }
        CmdLine(text);
    }

    /// <summary>Set-Alias, New-Alias, Import-Alias: a name made to run another command is Blocked (§21 review B2); a blocked
    /// command named in it gives its own reason.</summary>
    private void AliasDefinition(GuardCall c)
    {
        if (c.Ast is not null)
            foreach (var n in c.Ast.Elements)
                if (Fold(n, c.Scope) is { } vs)
                    foreach (var v in vs) TextScan(v);
        Block(StepReasons.RuntimeCode);
    }

    private void StartProcess(GuardCall c)
    {
        var b = Bind(c, StartProcessSpec);
        if (On(b, c.Scope, "Verb") && Values(b, c.Scope, "Verb") is { } verb && verb.Any(v => v.Equals("RunAs", StringComparison.OrdinalIgnoreCase))) Admin();
        var file = Single(Values(b, c.Scope, "FilePath"));
        if (file is null || b.Splat)
        {
            Danger(StepReasons.CommandName);
            Tag(StepTags.Program);
            TextScan(b.Values("ArgumentList").Concat(b.Extra), c.Scope);
            return;
        }
        if (Regex.IsMatch(file, "^[A-Za-z][A-Za-z0-9+.-]+:(?![\\\\/])", RegexOptions.CultureInvariant)) return; // ms-settings:, https: and other URIs
        var r = ResolveName(file);
        if (r is null) return;
        // -WorkingDirectory: where the program starts, so where its relative paths point (§21 review B5).
        var folder = cwd;
        if (b.Has("WorkingDirectory")) folder = FolderOf(Single(Values(b, c.Scope, "WorkingDirectory")), cwd);
        InFolder(folder, () =>
        {
            Program(r.Path);
            // A bare file name with an extension: the shell also looks in the current folder (a file the step downloaded there).
            // §21 final R item 5: and on the step's PATH; both are listed, the folder's copy checked when it is there.
            if (r.Path is null && Extension.IsMatch(file) && (!StepGuardNativeTools.KnownAnywhere(r.Key) || r.Key == "setup")) ProgramOnPath(file);
            if (r.Path is null && !Resolvable(r)) Danger(StepReasons.CommandName);
            var args = new List<string?>();
            foreach (var n in b.Values("ArgumentList").Concat(b.Extra))
            {
                if (Fold(n, c.Scope) is { } vs) foreach (var v in vs) args.AddRange(StepGuardCmd.Tokens(v, out _));
                else args.Add(null);
            }
            if (!r.Native && CmdletRules.TryGetValue(r.Key, out var rule)) rule(this, new GuardCall { Key = r.Key, Argv = args, Scope = c.Scope });
            else Native(new GuardCall { Key = r.Key, Argv = args, Scope = c.Scope, Path = r.Path });
        });
    }

    /// <summary>Invoke-Command, Start-Job, Invoke-Item: a script block is walked as part of the step; a file is a program.</summary>
    private void RunFile(GuardCall c)
    {
        var b = Bind(c, FileRunSpec);
        var key = c.Key;
        foreach (var n in b.Values("FilePath").Concat(key == "invoke-item" ? b.Extra : []))
        {
            var v = Single(Fold(n, c.Scope));
            if (v is null) { Danger(StepReasons.CommandName); Tag(StepTags.Program); continue; }
            var r = ResolveName(v.Contains('\\') || v.Contains('/') ? v : ".\\" + v);
            if (r is not null) Program(r.Path);
        }
        foreach (var n in b.Values("ScriptBlock"))
            if (n is not PsScriptBlock && Fold(n, c.Scope) is null) Danger(StepReasons.CommandName);
    }

    private void ImportModule(GuardCall c)
    {
        var b = Bind(c, ImportModuleSpec);
        foreach (var n in b.Values("Name").Concat(b.Extra))
        {
            var v = Single(Fold(n, c.Scope));
            if (v is null) { Danger(StepReasons.CommandName); continue; }
            if (v.IndexOfAny(['\\', '/']) >= 0 || Extension.IsMatch(v)) Program(ResolveName(v)?.Path);
        }
        if (b.Has("Assembly")) Block(StepReasons.RuntimeCode);
    }

    private static readonly GuardSpec ScopeSpec = new("Name:0 Scope");
    private static readonly GuardSpec ExecutionPolicySpec = new("ExecutionPolicy:0 Scope:1 Force!");

    /// <summary>S-1: Install-Module, Install-Package, Add-AppxPackage and the like: a download that runs code, danger. Without
    /// -Scope CurrentUser, PowerShellGet installs for all users, which needs administrator rights.</summary>
    private void RemoteInstall(GuardCall c)
    {
        Tag(StepTags.Program, StepTags.Download);
        Danger(StepReasons.RemoteProgram);
        if (c.Key is "add-appxprovisionedpackage" or "add-appprovisionedpackage") { Admin(); return; }
        if (!c.Key.StartsWith("install-", StringComparison.Ordinal) && !c.Key.StartsWith("update-", StringComparison.Ordinal)) return;
        var scope = Single(Values(Bind(c, ScopeSpec), c.Scope, "Scope"));
        if (!"CurrentUser".Equals(scope, StringComparison.OrdinalIgnoreCase)) Admin();
    }

    /// <summary>S-1: Set-ExecutionPolicy lets unsigned scripts run: the security tag, except for the step's own process.
    /// The default scope (LocalMachine) needs administrator rights.</summary>
    private void ExecutionPolicy(GuardCall c)
    {
        var b = Bind(c, ExecutionPolicySpec);
        var scope = b.Has("Scope") ? Single(Values(b, c.Scope, "Scope")) : "LocalMachine";
        if ("Process".Equals(scope, StringComparison.OrdinalIgnoreCase)) return;
        Tag(StepTags.Security);
        if (!"CurrentUser".Equals(scope, StringComparison.OrdinalIgnoreCase)) Admin();
    }

    private void Web(GuardCall c)
    {
        var b = Bind(c, WebSpec);
        if (b.Has("OutFile")) Tag(StepTags.Download);
    }

    // ---- WMI and CIM (block-list.md §1, §5–§9).

    /// <summary>Sensitive classes and their methods → why they are blocked.</summary>
    private static readonly (string Class, string[] Methods, string Why)[] CimMethods =
    [
        ("win32_volume", ["format"], StepReasons.Format),
        ("msft_volume", ["format"], StepReasons.Format),
        ("msft_volume", ["deleteobject"], StepReasons.Disk),
        ("msft_disk", ["clear", "initialize", "convertstyle", "offline"], StepReasons.Disk),
        ("msft_partition", ["deleteobject", "offline"], StepReasons.Disk),
        ("msft_storagepool", ["deleteobject", "removephysicaldisk"], StepReasons.Disk),
        ("msft_virtualdisk", ["deleteobject"], StepReasons.Disk),
        ("msft_physicaldisk", ["reset"], StepReasons.Disk),
        ("msft_physicaldisk", ["updatefirmware"], StepReasons.Firmware),
        ("win32_shadowcopy", ["revert", "delete"], StepReasons.ShadowCopies),
        ("systemrestore", ["disable"], StepReasons.SystemRestore),
        ("win32_tpm", ["clear", "setphysicalpresencerequest"], StepReasons.Tpm),
        ("win32_encryptablevolume", ["deletekeyprotector", "deletekeyprotectors"], StepReasons.BitLockerRecovery),
        ("bcdstore", ["deleteobject", "importstore", "exportstore", "createobject", "copyobject"], StepReasons.Boot),
        ("bcdobject", ["deleteelement", "setbooleanelement", "setintegerelement", "setstringelement", "setobjectelement",
                       "setobjectlistelement", "setdeviceelement", "setfiledeviceelement", "setpartitiondeviceelement",
                       "setqualifiedpartitiondeviceelement", "setvhddeviceelement", "setintegerlistelement"], StepReasons.Boot),
        ("win32_fan", ["setspeed"], StepReasons.Hardware),
        (@"root\dcim\sysman", ["setattribute", "setattributes"], StepReasons.Firmware),
    ];

    /// <summary>Methods blocked whatever object they are called on (block-list.md: ".DeleteObject(", ".ConvertStyle(" anywhere).</summary>
    private static readonly Dictionary<string, string> BlockedMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        ["deleteobject"] = StepReasons.Disk,
        ["convertstyle"] = StepReasons.Disk,
        ["deletekeyprotector"] = StepReasons.BitLockerRecovery,
        ["deletekeyprotectors"] = StepReasons.BitLockerRecovery,
        ["updatefirmware"] = StepReasons.Firmware,
        ["setbiossetting"] = StepReasons.Firmware,
        ["setphysicalpresencerequest"] = StepReasons.Tpm,
    };

    /// <summary>A method called on a WMI/CIM object (by name, through Invoke-CimMethod or as a member call).</summary>
    private void Method(string method, GuardScope s)
    {
        var m = method.ToLowerInvariant();
        if (BlockedMethods.TryGetValue(m, out var why)) Block(why);
        foreach (var (cls, methods, reason2) in CimMethods)
            if (methods.Contains(m) && Mentions(cls)) Block(reason2);
        if (Mentions("win32_encryptablevolume"))
        {
            if (m == "decrypt") { Admin(); Tag(StepTags.EncryptionOff, StepTags.Slow); }
            if (m == "encrypt") { Admin(); Tag(StepTags.Slow); }
        }
        if (m == "restore" && Mentions("systemrestore")) { Admin(); Tag(StepTags.RestartsNow, StepTags.Unsaved); }
        if (m == "create" && Mentions("win32_process")) Tag(StepTags.Program);
        if (m is "delete" && Mentions("win32_userprofile")) Raise(StepTier.BlockedByTarget, StepReasons.ProtectedPath);
        if (m.StartsWith("set", StringComparison.Ordinal) && HardwareClass()) Block(StepReasons.Hardware);
        _ = s;
    }

    private void CimMethod(GuardCall c)
    {
        if (c.Ast is null) return;
        Admin();
        if (HardwareClass()) Block(StepReasons.Hardware);
        var unknown = false;
        var create = false;
        foreach (var el in c.Ast.Elements)
        {
            var node = el is PsParameter p ? p.Argument : el;
            if (node is null) continue;
            if (Fold(node, c.Scope) is { } vs)
                foreach (var v in vs)
                {
                    Method(v, c.Scope);
                    if (v.Equals("Create", StringComparison.OrdinalIgnoreCase)) create = true;
                }
            else if (node is not (PsHashtable or PsScriptBlock)) unknown = true;
        }
        if (unknown || c.Ast.Elements.Any(e => e is PsVariable { Splatted: true })) Danger(StepReasons.TargetUnknown);
        if (create && Mentions("win32_process")) Launched(ProcessCommandLine(c), outside: true);
    }

    /// <summary>The CommandLine given to Win32_Process.Create: <c>-Arguments @{CommandLine='…'}</c> or the first item of
    /// <c>-ArgumentList</c>; null when absent or not constant.</summary>
    private string? ProcessCommandLine(GuardCall c)
    {
        var els = c.Ast!.Elements;
        for (var i = 0; i < els.Count; i++)
        {
            PsNode? value = null;
            if (els[i] is PsParameter p && p.Name.Length >= 3 && ("arguments".StartsWith(p.Name, StringComparison.OrdinalIgnoreCase)
                || "argumentlist".StartsWith(p.Name, StringComparison.OrdinalIgnoreCase) || p.Name.Equals("args", StringComparison.OrdinalIgnoreCase)))
                value = p.Argument ?? (i + 1 < els.Count && els[i + 1] is not PsParameter ? els[i + 1] : null);
            else if (els[i] is PsHashtable)
                value = els[i];
            if (value is null) continue;
            if (value is PsHashtable h)
            {
                foreach (var pair in h.Pairs)
                    if (Single(Fold(pair.Key, c.Scope)) is { } k && k.Equals("CommandLine", StringComparison.OrdinalIgnoreCase))
                        return Single(FoldStatement(pair.Value, c.Scope) ?? Fold(pair.Value, c.Scope));
                return null;
            }
            return Fold(value, c.Scope) is [var first, ..] ? first : null;
        }
        return null;
    }

    private bool HardwareClass() => StepGuardHardware.FanVoltageClasses.Any(Mentions);

    private void CimRemove(GuardCall c)
    {
        if (Mentions("win32_shadowcopy")) Block(StepReasons.ShadowCopies);
        else if (Mentions("win32_userprofile")) Raise(StepTier.BlockedByTarget, StepReasons.ProtectedPath);
        else if (Mentions("msft_partition") || Mentions("msft_volume") || Mentions("msft_virtualdisk") || Mentions("msft_storagepool")
            || Mentions("msft_disk") || Mentions("msft_physicaldisk"))
            Block(StepReasons.Disk);
        else if (Mentions("bcdobject") || Mentions("bcdstore")) Block(StepReasons.Boot);
        else
        {
            Tag(StepTags.DeletesForGood);
            Danger(StepReasons.TargetUnknown);
        }
        _ = c;
    }

    private void CimSet(GuardCall c)
    {
        Admin();
        if (HardwareClass()) Block(StepReasons.Hardware);
        if (Mentions("win32_useraccount")) Danger(StepReasons.TargetUnknown);
        _ = c;
    }

    // ---- Member calls.

    private static readonly HashSet<string> RuntimeMembers = new(StringComparer.OrdinalIgnoreCase)
    {
        "NewScriptBlock", "InvokeScript", "ExpandString", "GetDelegateForFunctionPointer", "AddScript", "DefineDynamicAssembly",
    };

    private void Invoke(PsInvoke i, string member, GuardScope s)
    {
        var m = member.ToLowerInvariant();
        if (RuntimeMembers.Contains(m)) Block(StepReasons.RuntimeCode);
        if (i.Static)
        {
            if (i.Target is not PsType t)
            {
                Danger(StepReasons.DynamicMember);
                return;
            }
            if (TypeIs(t.Name, "ScriptBlock") || TypeIs(t.Name, "Management.Automation.ScriptBlock"))
            {
                if (m == "create") Block(StepReasons.RuntimeCode);
                return;
            }
            if ((TypeIs(t.Name, "Reflection.Assembly") || TypeIs(t.Name, "AppDomain")) && m.StartsWith("load", StringComparison.Ordinal)) Block(StepReasons.RuntimeCode);
            if (TypeIs(t.Name, "Runtime.InteropServices.Marshal")) Block(StepReasons.RuntimeCode);
            if (TypeIs(t.Name, "IO.Directory") || TypeIs(t.Name, "IO.File") || TypeIs(t.Name, "Microsoft.VisualBasic.FileIO.FileSystem"))
            {
                if (m is "delete" or "deletedirectory" or "deletefile") DeleteArg(i, s, Use.Delete);
                else if (m is "move" or "movedirectory" or "movefile")
                {
                    DeleteArg(i, s, Use.Move);
                    if (i.Arguments.Count > 1) InFolder(netCwd, () => WroteTo(Single(Fold(i.Arguments[1], s))));
                }
                else if (m is "writealltext" or "writealllines" or "writeallbytes") OverwriteArg(i, s, 0);
                else if (m == "replace") OverwriteArg(i, s, 1);
                else if (m is "copy" or "copyfile" && i.Arguments.Count > 2 && Single(Fold(i.Arguments[2], s)) is not ("False" or "0")) OverwriteArg(i, s, 1);
                else if (m == "setcurrentdirectory")
                    netCwd = FolderOf(i.Arguments.Count == 1 ? Single(Fold(i.Arguments[0], s)) : null, netCwd);
            }
            if ((TypeIs(t.Name, "Microsoft.Win32.RegistryKey") || TypeIs(t.Name, "Win32.RegistryKey")) && m.StartsWith("open", StringComparison.Ordinal)) Tag(StepTags.Registry);
            if (TypeIs(t.Name, "Environment") && m == "setenvironmentvariable")
            {
                if (i.Arguments.Count > 0 && Single(Fold(i.Arguments[0], s)) is { } name) envTainted.Add(name);
                else envAllTainted = true;
                if (i.Arguments.Count > 2 && Single(Fold(i.Arguments[2], s)) is { } target && target.Equals("Machine", StringComparison.OrdinalIgnoreCase)) Admin();
            }
            return;
        }

        Method(m, s);
        switch (m)
        {
            case "delete":
                if (Receiver(i.Target, s) is { } paths2) foreach (var p in paths2) Target(p, Use.Delete);
                else if (!Mentions("win32_shadowcopy") && !Mentions("win32_userprofile")) Unknown(Use.Delete);
                break;
            case "deletefolder" or "deletefile":
                DeleteArg(i, s, Use.Delete);
                break;
            case "run" or "exec" when Mentions("wscript.shell"):
                // WScript.Shell: the text is a command line started by the shell (§21 review B3).
                Launched(i.Arguments.Count > 0 ? Single(Fold(i.Arguments[0], s)) : null, outside: false);
                break;
            case "shellexecute" when Mentions("shell.application"):
                ShellExecute(i, s);
                break;
            case "create" when Mentions("win32_process"):
                Launched(i.Arguments.Count > 0 ? Single(Fold(i.Arguments[0], s)) : null, outside: true);
                break;
            case "moveto" or "movefolder" or "movefile":
                if (Receiver(i.Target, s) is { } moved) foreach (var p in moved) Target(p, Use.Move);
                break;
            case "downloadfile" or "downloadfileasync" or "downloadfiletaskasync" or "downloadstring" or "downloaddata":
                Tag(StepTags.Download);
                break;
            case "deletesubkeytree" or "deletesubkey" or "deletevalue" or "setvalue" or "createsubkey":
                Tag(StepTags.Registry);
                if (Mentions("localmachine") || Mentions("hklm") || Mentions("hkey_local_machine")) Admin();
                if (m is "deletesubkeytree" or "deletesubkey")
                {
                    // The same target rules as Remove-Item and reg delete (§21 review B9).
                    var key = RegistryReceiver(i.Target, s);
                    var sub = i.Arguments.Count > 0 ? Single(Fold(i.Arguments[0], s)) : null;
                    if (key is null || sub is null) Unknown(Use.Delete);
                    else Target(key + "\\" + sub.TrimStart('\\'), Use.Delete);
                }
                break;
            case "createupdatedownloader":
                Tag(StepTags.Download, StepTags.Slow);
                break;
            case "createupdateinstaller":
                Admin();
                Tag(StepTags.Slow);
                if (strings.Any(x => x.Contains("type='driver'", StringComparison.Ordinal))) Tag(StepTags.Driver);
                break;
            case "createupdatesearcher":
                Tag(StepTags.Slow);
                break;
        }
    }

    /// <summary>A .NET or COM delete or move: its first argument, a relative one resolved at the process's own folder.</summary>
    /// <summary>S-6: a .NET call that replaces the file named by its argument <paramref name="index"/>.</summary>
    private void OverwriteArg(PsInvoke i, GuardScope s, int index)
    {
        if (i.Arguments.Count <= index) return;
        if (Fold(i.Arguments[index], s) is { } vs) InFolder(netCwd, () => { foreach (var v in vs) Overwrite(v); });
    }

    private void DeleteArg(PsInvoke i, GuardScope s, Use use)
    {
        if (i.Arguments.Count == 0) return;
        if (Fold(i.Arguments[0], s) is { } vs) InFolder(netCwd, () => { foreach (var v in vs) Target(v, use); });
        else Unknown(use);
    }

    /// <summary>Shell.Application ShellExecute(file, args, folder, verb): read like a command started in that folder.</summary>
    private void ShellExecute(PsInvoke i, GuardScope s)
    {
        outsideJob = true;
        Tag(StepTags.Program);
        string? Arg(int k) => i.Arguments.Count > k ? Single(Fold(i.Arguments[k], s)) : "";
        var file = Arg(0);
        var args = Arg(1);
        var dir = Arg(2);
        if (Arg(3) is { } verb && verb.Equals("runas", StringComparison.OrdinalIgnoreCase)) Admin();
        if (string.IsNullOrEmpty(file) || args is null || dir is null)
        {
            Danger(StepReasons.NestedShell);
            TextScan(i.Arguments, s);
            return;
        }
        InFolder(dir.Length == 0 ? netCwd : FolderOf(dir, netCwd),
            () => CmdPiece([file, .. StepGuardCmd.Tokens(args, out _).Select(t => (string?)t)]));
    }

    /// <summary>The key a .NET registry object stands for (<c>[Microsoft.Win32.Registry]::LocalMachine</c>,
    /// <c>.OpenSubKey('x')</c>, <c>[Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine', …)</c>), or null.</summary>
    private string? RegistryReceiver(PsNode node, GuardScope s)
    {
        static string? Hive(string name) => name.ToLowerInvariant() switch
        {
            "localmachine" => "HKLM",
            "currentuser" => "HKCU",
            "classesroot" => "HKCR",
            "users" => "HKU",
            "currentconfig" => "HKCC",
            _ => null,
        };
        static bool RegistryType(string t, string name) => TypeIs(t, "Microsoft.Win32." + name) || TypeIs(t, "Win32." + name) || TypeIs(t, name);
        switch (node)
        {
            case PsMember { Static: true, Target: PsType t, Member: PsString m } when RegistryType(t.Name, "Registry"):
                return Hive(m.Value);
            case PsInvoke { Static: true, Target: PsType t, Member: PsString m, Arguments.Count: > 0 } inv
                when RegistryType(t.Name, "RegistryKey") && m.Value.Equals("OpenBaseKey", StringComparison.OrdinalIgnoreCase):
                return Single(Fold(inv.Arguments[0], s)) is { } h ? Hive(h) : null;
            case PsInvoke { Static: false, Member: PsString m, Arguments.Count: > 0 } inv
                when m.Value.ToLowerInvariant() is "opensubkey" or "createsubkey":
                return RegistryReceiver(inv.Target, s) is { } parent && Single(Fold(inv.Arguments[0], s)) is { } sub
                    ? parent + "\\" + sub.Trim('\\') : null;
            case PsParen { Pipeline: PsPipeline { Elements: [PsCommandExpression { Expression: var e }] } }:
                return RegistryReceiver(e, s);
            default:
                return null;
        }
    }

    /// <summary>What an object a method is called on stands for, when that is a constant path: <c>(Get-Item p)</c>,
    /// <c>$_</c> of a constant Get-ChildItem, <c>[IO.DirectoryInfo]::new(p)</c>.</summary>
    private List<string>? Receiver(PsNode target, GuardScope s) => target switch
    {
        PsParen p => FoldStatement(p.Pipeline, s),
        PsVariable { Drive: null } v when Bare(v.Path).ToLowerInvariant() is "_" or "psitem" => s.Dollar.Present ? s.Dollar.Paths : null,
        PsVariable v => Fold(v, s),
        PsInvoke { Static: true, Target: PsType t, Member: PsString { Value: var m }, Arguments: [var a] }
            when m.Equals("new", StringComparison.OrdinalIgnoreCase) && (TypeIs(t.Name, "IO.DirectoryInfo") || TypeIs(t.Name, "IO.FileInfo")) => Fold(a, s),
        _ => null,
    };
}
