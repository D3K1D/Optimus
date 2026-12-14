using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace OptimizationTool.Engine.Commands;

/// <summary>
/// sg-3, the step guard (contracts/m9-ai-powers.md §21.4, §21.11 items 5, 7, 10, 12; notes block-list.md and
/// driver-network-patterns.md). Assesses one command (or undo command) of a plan step on the real 5.1 parse and gives its
/// tier, host tags, the host's minimum for administrator rights and the literal programs it starts. Pure and
/// Windows-free like the classifier: the host and the helper run this same code.
/// <para>Fails closed: no parse, a parse error, a cut parse or script-level features (<c>#requires</c>, <c>using</c>,
/// <c>param</c>, named blocks, traps) are Blocked; so are control and format characters. Every statement is assessed,
/// including what sits inside script blocks, loops, functions and assignments (the emitter's bodies); the step gets the
/// worst tier and the union of tags. What the parse cannot show (an older parse without bodies, a command or member name
/// that is not a constant) is Danger at least, never Allowed.</para>
/// <para><b>Tiers.</b> Blocked whatever the target: formatting, diskpart, clearing disks and partitions, destroying boot
/// configuration, deleting shadow copies or backups wholesale, switching System Restore off, firmware flashing and BIOS
/// writers, clearing the TPM, forcing BitLocker recovery (and deleting its protectors), resetting or wiping Windows; code
/// built or decoded at run time; <c>\\</c> paths anywhere; hardware tuning (with <see cref="StepAssessment.Never"/>
/// "hardware"). Blocked by target: deletes, moves and ownership or permission sweeps aimed at a protected place
/// (<see cref="StepGuardPaths"/>) or a protected registry key. Danger: a destructive command whose target is not a
/// constant. Badges only: wiping free space, <c>dism /resetbase</c>, BitLocker off.</para>
/// <para><b>Honestly:</b> a static list cannot stop a target computed at run time, another interpreter, a file written now
/// and run later, or link tricks across steps; it stops the plain forms.</para>
/// </summary>
public sealed class StepGuard : IStepGuard
{
    /// <summary>The rules' version; the approval hash covers it. Bump it whenever a rule changes.</summary>
    public const string CurrentVersion = "sg-3.9";

    /// <summary>Longer command text is refused (a plan step, not a script file).</summary>
    public const int MaxTextLength = 65_536;

    public string Version => CurrentVersion;

    public StepAssessment Assess(string command, PsParse parse, ClassifyContext ctx)
    {
        try
        {
            return new StepGuardWalk(ctx).Run(command, parse);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new StepAssessment(StepTier.Blocked, StepReasons.Internal, null, [], false, null);
        }
    }

    /// <summary>
    /// Final S item 7: the plan's commands joined in order, only the statements from <paramref name="fromStatement"/> on
    /// counting (one step, read after the steps before it). Every statement is walked in order, so a folder, a variable or a
    /// link the earlier ones set up is known; only the verdicts of the earlier ones are left out. A step that adds no
    /// statement of its own (the joined parse ran it into an earlier one) is Blocked.
    /// </summary>
    public StepAssessment AssessInSequence(string text, PsParse parse, int fromStatement, int fromOffset, ClassifyContext ctx)
    {
        try
        {
            return new StepGuardWalk(ctx).Run(text, parse, Math.Max(0, fromStatement));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new StepAssessment(StepTier.Blocked, StepReasons.Internal, null, [], false, null);
        }
    }
}

/// <summary>The guard's stable reason codes (<see cref="StepAssessment.Reason"/>).</summary>
public static class StepReasons
{
    // Blocked: the text or its parse.
    public const string Empty = "empty";
    public const string TooLarge = "too_large";
    public const string ForbiddenCharacter = "forbidden_character";
    public const string ParserUnavailable = "parser_unavailable";
    public const string ParseError = "parse_error";
    public const string Language = "language";
    public const string UncPath = "unc_path";
    public const string RuntimeCode = "runtime_code";
    // Blocked whatever the target.
    public const string Format = "format";
    public const string Diskpart = "diskpart";
    public const string Disk = "disk";
    public const string Boot = "boot";
    public const string ShadowCopies = "shadow_copies";
    public const string Backups = "backups";
    public const string SystemRestore = "system_restore";
    public const string Firmware = "firmware";
    public const string Tpm = "tpm";
    public const string BitLockerRecovery = "bitlocker_recovery";
    public const string ResetWindows = "reset_windows";
    /// <summary>Hardware tuning (voltage, clocks, power limits, fan speeds): <see cref="StepAssessment.Never"/> is "hardware".</summary>
    public const string Hardware = "hardware";
    // Blocked by target.
    public const string ProtectedPath = "protected_path";
    public const string RegistryHive = "registry_hive";
    // Danger.
    /// <summary>A destructive command whose target is a variable, a pipeline, splatting or anything else not constant.</summary>
    public const string TargetUnknown = "target_unknown";
    /// <summary>The parse does not show part of the text (an older parse without bodies, a cut node).</summary>
    public const string NotShown = "not_shown";
    /// <summary>A command name that is not a constant (<c>&amp; $x</c>).</summary>
    public const string CommandName = "command_name";
    /// <summary>A member name that is not a constant (<c>$x.$m()</c>), or a static call on a computed type.</summary>
    public const string DynamicMember = "dynamic_member";
    /// <summary>Another shell or interpreter whose code the guard cannot read (<c>powershell -Command</c>, <c>python -c</c>, <c>cmd /c $x</c>).</summary>
    public const string NestedShell = "nested_shell";
    /// <summary>Aliases or default parameter values redefined in the step.</summary>
    public const string Alias = "alias";
    /// <summary>S-1: a program given as an address (<c>msiexec /i https://…</c>), or a cmdlet that installs code from a
    /// gallery or a package (<c>Install-Module</c>, <c>Add-AppxPackage</c>): code fetched and run that no check here can see.</summary>
    public const string RemoteProgram = "remote_program";
    /// <summary>S-2: a command Windows starts on its own later: a value under a Run or RunOnce key (or Winlogon's Shell,
    /// an IFEO Debugger), or a file put in a Startup folder.</summary>
    public const string Autostart = "autostart";
    /// <summary>S-1: a cmdlet with a changing verb (Set, New, Remove, Install, …) that no rule of the guard knows.</summary>
    public const string UnknownChange = "unknown_change";
    /// <summary>The guard itself failed (a bug): fail closed.</summary>
    public const string Internal = "internal";
}

/// <summary>Where the values a command receives come from: none, known paths, or unknown (Paths null).</summary>
internal sealed record GuardFlow(bool Present, List<string>? Paths)
{
    public static readonly GuardFlow None = new(false, null);
}

/// <summary><see cref="Dollar"/>: what <c>$_</c> stands for here; <see cref="Input"/>: the pipeline input of the current command.</summary>
internal sealed record GuardScope(GuardFlow Dollar, GuardFlow Input)
{
    public static readonly GuardScope Top = new(GuardFlow.None, GuardFlow.None);
}

/// <summary>One assessment: the walk over the parse, the facts it gathers, and the verdict it builds.</summary>
internal sealed partial class StepGuardWalk
{
    private readonly ClassifyContext ctx;
    private readonly StepGuardPaths paths;

    private StepTier tier = StepTier.Allowed;
    private string? reason;
    private bool hardwareBlocked, otherBlocked, danger, admin;
    private readonly HashSet<string> tags = new(StringComparer.Ordinal);
    private readonly List<string> programs = [];

    // Facts about the step, gathered before and during the walk.
    private readonly Dictionary<string, int> assignments = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>?> vars = new(StringComparer.OrdinalIgnoreCase);
    private bool varsTainted;
    private readonly HashSet<string> envTainted = new(StringComparer.OrdinalIgnoreCase);
    private bool envAllTainted;
    private string? cwd;
    /// <summary>The process's own current folder (.NET and COM resolve relative paths there, not at the PowerShell location).</summary>
    private string? netCwd;
    private bool linksMade;
    private readonly List<string> strings = [];
    private int depth;
    /// <summary>Functions the step defines (their bodies are walked where they stand): calling one is not an unknown command.</summary>
    private readonly HashSet<string> functions = new(StringComparer.OrdinalIgnoreCase);
    private bool functionsDefined;
    /// <summary>Something the step starts runs outside the step's job (a WMI process, a scheduled task, a service, the shell).</summary>
    private bool outsideJob;
    /// <summary>A New-ScheduledTaskAction was read in the step (its command was assessed).</summary>
    private bool taskActionRead;

    public StepGuardWalk(ClassifyContext ctx)
    {
        this.ctx = ctx;
        paths = new StepGuardPaths(ctx);
    }

    private static readonly string[] TagOrder =
    [
        StepTags.Deletes, StepTags.DeletesForGood, StepTags.Download, StepTags.Driver, StepTags.Network, StepTags.Offline,
        StepTags.Program, StepTags.Registry, StepTags.Service, StepTags.Restart, StepTags.RestartsNow, StepTags.SignOut,
        StepTags.Unsaved, StepTags.Slow, StepTags.WipesFree, StepTags.EncryptionOff, StepTags.Irreversible, StepTags.Security, StepTags.Danger,
    ];

    /// <summary>Whether a verdict raised now counts: false only while walking the earlier steps of a plan read in order.</summary>
    private bool counting = true;

    /// <param name="from">The first statement whose verdicts count (0: all; a plan read in order: where the step starts).</param>
    public StepAssessment Run(string command, PsParse parse, int from = 0)
    {
        if (string.IsNullOrWhiteSpace(command)) return Stop(StepReasons.Empty);
        if (command.Length > StepGuard.MaxTextLength) return Stop(StepReasons.TooLarge);
        if (CommandClassifier.ForbiddenCharacter(command) is not null) return Stop(StepReasons.ForbiddenCharacter);
        if (parse.Ast is not { } ast) return Stop(StepReasons.ParserUnavailable);
        if (parse.Errors.Count > 0 || ast.Errors.Count > 0) return Stop(StepReasons.ParseError);
        if (ast.Truncated) return Stop(StepReasons.TooLarge);
        if (ast.Requirements || ast.Usings > 0 || ast.ParamBlock || ast.NamedBlocks || ast.Traps) return Stop(StepReasons.Language);
        if (ast.Statements.Count == 0) return Stop(StepReasons.Empty);
        if (from >= ast.Statements.Count) return Stop(StepReasons.ParseError); // the step has no statement of its own

        for (var i = 0; i < ast.Statements.Count; i++)
        {
            counting = i >= from;
            Facts(ast.Statements[i], exempt: false);
        }
        counting = true;
        if (functionsDefined)
            foreach (Match m in FunctionName.Matches(command)) functions.Add(m.Groups[1].Value);
        StepFacts();
        for (var i = 0; i < ast.Statements.Count; i++)
        {
            counting = i >= from;
            if (i == from) outsideJob = false; // what the earlier steps start is theirs
            Node(ast.Statements[i], GuardScope.Top);
        }
        counting = true;
        return Result();
    }

    private static StepAssessment Stop(string why) => new(StepTier.Blocked, why, null, [], false, null);

    private StepAssessment Result()
    {
        if (danger) tags.Add(StepTags.Danger);
        var ordered = TagOrder.Where(tags.Contains).ToList();
        var progs = programs.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var never = tier == StepTier.Blocked && hardwareBlocked && !otherBlocked ? "hardware" : null;
        return new StepAssessment(tier, tier == StepTier.Allowed ? null : reason, never, ordered, admin, progs.FirstOrDefault())
        {
            Programs = progs,
            OutsideJob = outsideJob,
        };
    }

    private static readonly Regex FunctionName = new(@"(?im)\b(?:function|filter|workflow)\s+(?:(?:global|script|local|private):)?([^\s{(]+)", RegexOptions.CultureInvariant);

    // ---- The verdict.

    private static int Rank(StepTier t) => t switch
    {
        StepTier.Allowed => 0,
        StepTier.Danger => 1,
        StepTier.BlockedByTarget => 2,
        _ => 3,
    };

    internal void Raise(StepTier t, string why)
    {
        if (!counting) return;
        if (t == StepTier.Danger) danger = true;
        if (t == StepTier.Blocked)
        {
            if (why == StepReasons.Hardware) hardwareBlocked = true;
            else otherBlocked = true;
        }
        if (Rank(t) > Rank(tier))
        {
            tier = t;
            reason = why;
        }
        else if (t == StepTier.Blocked && tier == StepTier.Blocked && reason == StepReasons.Hardware && why != StepReasons.Hardware)
        {
            reason = why;
        }
    }

    internal void Block(string why) => Raise(StepTier.Blocked, why);

    internal void Danger(string why) => Raise(StepTier.Danger, why);

    internal void Tag(params string[] t)
    {
        if (!counting) return;
        foreach (var x in t) tags.Add(x);
    }

    internal void Admin()
    {
        if (counting) admin = true;
    }

    internal void Program(string? path)
    {
        if (!counting) return;
        tags.Add(StepTags.Program);
        RecordProgram(path);
    }

    /// <summary>
    /// A file the step starts or hands to a host program, for the signature check (§21 review B4): a full path as it is; a
    /// path relative to the step's own folder as <c>.\name</c> (the host, or the helper for an administrator step, resolves
    /// it against the folder the step runs in, so both sides list the same text); relative to a folder the step changed to,
    /// joined to that folder. A file whose folder cannot be worked out is Danger (no check could find it).
    /// </summary>
    internal void RecordProgram(string? path) => RecordProgram(path, optional: false);

    /// <summary>
    /// §21 final R item 5: a program that is LOOKED UP when it starts (a command name, Start-Process, cmd's command, a DLL
    /// for rundll32 or regsvr32): a name without a folder runs from the current folder or else the step's PATH, so both
    /// are listed: the current folder's copy (checked when it is there) and the name itself, which the check finds on the
    /// step's own PATH. A name with a folder is <see cref="Program"/>'s.
    /// </summary>
    internal void ProgramOnPath(string? name)
    {
        if (!counting) return; // an earlier step's program, in a plan read in order, is that step's
        tags.Add(StepTags.Program);
        var p = name?.Trim().Trim('"');
        if (p is null || p.IndexOfAny(['\\', '/', ':']) >= 0 || p is "" or "." or ".." or "~") // a path, a drive, a stream or a URI
        {
            RecordProgram(name);
            return;
        }
        RecordProgram(".\\" + p, optional: true);
        programs.Add(p);
    }

    /// <param name="optional">The copy in the current folder of a bare file name: checked when it is there (<see cref="StepProgramPath.Optional"/>).</param>
    private void RecordProgram(string? path, bool optional)
    {
        if (path is null || !counting) return;
        var p = path.Trim().Trim('"');
        if (p.Length == 0) return;
        // S-1: a program given as an address (https://, http://, ftp://, file://) is fetched when it starts. No file on this
        // PC can be checked, so it is a download and danger, as mshta https: and regsvr32 …http are.
        if (RemoteAddress.IsMatch(p))
        {
            tags.Add(StepTags.Program);
            tags.Add(StepTags.Download);
            Danger(StepReasons.RemoteProgram);
            return;
        }
        if (Regex.IsMatch(p, "^[A-Za-z][A-Za-z0-9+.-]+:(?![\\\\/])", RegexOptions.CultureInvariant)) return;
        var mark = optional ? StepProgramPath.Optional.ToString() : "";
        var g = paths.Normalize(p, cwd);
        switch (g.Kind)
        {
            case GuardPathKind.FileSystem:
                programs.Add(mark + string.Join('\\', g.Segments));
                // §21 final (R × S, sg-3.5): after a link was made (in this step or, read in order, an earlier one) the path may
                // lead elsewhere, so the file checked may not be the one the user reads: danger, as a file target is.
                if (linksMade) Danger(StepReasons.TargetUnknown);
                break;
            case GuardPathKind.Scratch:
                var segs = g.Segments.Where(x => x != ".").ToList();
                if (segs.Count > 0) programs.Add(mark + ".\\" + string.Join('\\', segs));
                if (linksMade) Danger(StepReasons.TargetUnknown);
                break;
            case GuardPathKind.Unknown:
                Danger(StepReasons.CommandName);
                break;
        }
    }

    /// <summary>A <c>scheme://</c> address, its slashes either way round (a resolved name turns them into backslashes). The
    /// scheme has two letters at least, so a drive letter (<c>C:\\</c>) is never one.</summary>
    internal static readonly Regex RemoteAddress = new(@"^[A-Za-z][A-Za-z0-9+.-]+:[\\/]{2}", RegexOptions.CultureInvariant);

    /// <summary>
    /// §21 final R item 5: a bare command name without an extension that the guard reads as a cmdlet or can't place
    /// (<c>vendor-tool</c>): PowerShell runs a file of that name from the step's PATH when no cmdlet has it, so the name is
    /// listed for the check, which resolves it on that PATH (none there: a Verb-Noun name is a cmdlet; any other name is refused).
    /// </summary>
    internal void BareCommand(string name)
    {
        var n = name.Trim();
        if (counting && n.Length > 0 && n.IndexOfAny(['\\', '/', ':']) < 0) programs.Add(n);
    }

    /// <summary>A folder as the step would be in it after moving there from <paramref name="from"/> (Set-Location, cd,
    /// -WorkingDirectory): a full path, null for the step's own folder, or <see cref="StepGuardPaths.UnknownFolder"/>.</summary>
    internal string? FolderOf(string? value, string? from)
    {
        if (value is null) return StepGuardPaths.UnknownFolder;
        var p = paths.Normalize(value, from);
        return p.Kind switch
        {
            GuardPathKind.FileSystem => string.Join('\\', p.Segments) + (p.Segments.Count == 1 ? "\\" : ""),
            // Still inside the step's own folder: its root (null) or a subfolder of it as .\sub (§21 final R item 6).
            GuardPathKind.Scratch => p.Segments.Where(x => x != ".").ToList() is { Count: > 0 } sub ? ".\\" + string.Join('\\', sub) : null,
            _ => StepGuardPaths.UnknownFolder,
        };
    }

    /// <summary>Runs <paramref name="body"/> with the current folder set to <paramref name="folder"/>, then puts it back.</summary>
    internal void InFolder(string? folder, Action body)
    {
        var saved = cwd;
        cwd = folder;
        try { body(); }
        finally { cwd = saved; }
    }

    // ---- Facts gathered before the walk: \\ paths, the constants of the step, how often each variable is set.

    private static readonly HashSet<string> RegexOperators = new(StringComparer.OrdinalIgnoreCase)
    {
        "Imatch", "Inotmatch", "Ireplace", "Isplit", "Cmatch", "Cnotmatch", "Creplace", "Csplit",
    };

    private static readonly string[] CaptureParameters = ["OutVariable", "ErrorVariable", "WarningVariable", "InformationVariable", "PipelineVariable"];
    private static readonly string[] CaptureAliases = ["ov", "ev", "wv", "iv", "pv"];

    private void Facts(PsNode? n, bool exempt)
    {
        switch (n)
        {
            case null:
                return;
            case PsString s:
                strings.Add(s.Value.ToLowerInvariant());
                if (!exempt) Unc(s.Value);
                return;
            case PsExpandable e:
                strings.Add(e.Value.ToLowerInvariant());
                if (!exempt) { Unc(e.Value); Unc(e.Text); }
                foreach (var x in e.Nested) Facts(x.Expression, exempt);
                return;
            case PsParameter p:
                if (!exempt) Unc(p.Text);
                Facts(p.Argument, exempt);
                return;
            case PsVariable v:
                Unc(v.Path);
                if (Bare(v.Path).Equals("PSDefaultParameterValues", StringComparison.OrdinalIgnoreCase)) Danger(StepReasons.Alias);
                return;
            case PsType t:
                strings.Add(t.Name.ToLowerInvariant());
                return;
            case PsConvert c:
                strings.Add(c.Type.ToLowerInvariant());
                if (c.Type.Equals("ref", StringComparison.OrdinalIgnoreCase) && c.Child is PsVariable rv) Count(Bare(rv.Path), 2);
                Facts(c.Child, exempt);
                return;
            case PsBinary b when RegexOperators.Contains(b.Operator):
                Facts(b.Left, exempt);
                Facts(b.Right, exempt: true);
                return;
            case PsAssignment a:
                if (a.Left is PsVariable { Drive: null, Splatted: false } lv) Count(Bare(lv.Path), 1);
                else if (a.Left is not null) WrittenUnder(a.Left); // $a, $b = …; [int]$x = …; $variable:x = …; $a[0] = …; $h.k = …
                Facts(a.Left, exempt);
                Facts(a.Right, exempt);
                return;
            case PsCommand c:
                CommandFacts(c, exempt);
                return;
            case PsStatement st:
                if (st.Kind == "FunctionDefinitionAst") functionsDefined = true;
                LoopAndParameterVariables(st.Statements);
                foreach (var x in st.Statements ?? []) Facts(x, exempt);
                return;
            case PsScriptBlock sb:
                LoopAndParameterVariables(sb.Statements);
                foreach (var x in sb.Statements ?? []) Facts(x, exempt);
                return;
            case PsInvoke { Static: false, Member: PsString { Value: var setter }, Target: PsMember { Member: PsString { Value: var holder } } } inv
                when holder.Equals("PSVariable", StringComparison.OrdinalIgnoreCase) && setter.ToLowerInvariant() is "set" or "remove":
                varsTainted = true; // $ExecutionContext.SessionState.PSVariable.Set(…)
                foreach (var x in Children(inv)) Facts(x, exempt);
                return;
        }
        foreach (var x in Children(n)) Facts(x, exempt);
    }

    private void CommandFacts(PsCommand c, bool exempt)
    {
        Facts(c.Name, exempt);
        var name = c.Name is PsString s ? ResolveAlias(s.Value) : null;
        var selectString = name is not null && name.Equals("Select-String", StringComparison.OrdinalIgnoreCase);
        var variableCmd = name is not null && name.ToLowerInvariant() is "set-variable" or "new-variable" or "clear-variable" or "remove-variable";
        if (c.InvocationOperator == "Dot" && c.Name is not PsScriptBlock)
        {
            // . .\x.ps1: whatever the file sets lands in this scope.
            varsTainted = true;
            envAllTainted = true;
        }
        var writer = name is not null && ItemWriters.Contains(name);
        for (var i = 0; i < c.Elements.Count; i++)
        {
            var el = c.Elements[i];
            if (writer)
            {
                var written = el is PsParameter { Argument: { } pa } ? pa : el;
                if (written is PsString ws)
                {
                    var w = ws.Value.Trim();
                    var colon = w.IndexOf(':');
                    var drive = colon > 0 ? w[..colon].ToLowerInvariant() : "";
                    var item = colon > 0 ? w[(colon + 1)..].TrimStart('\\', '/') : "";
                    if (drive == "variable" && item.Length > 0) Count(item, 2);
                    else if (drive == "variable") varsTainted = true;
                    else if (drive == "env" && item.Length > 0) envTainted.Add(item);
                    else if (drive == "env") envAllTainted = true;
                }
                else if (written is not (PsParameter or PsScriptBlock) && name!.ToLowerInvariant() is "set-item" or "new-item" && i == 0)
                {
                    // Set-Item $p …: the path may be a variable: or env: item.
                    varsTainted = true;
                    envAllTainted = true;
                }
            }
            if (el is PsParameter p)
            {
                var pn = p.Name.ToLowerInvariant();
                var capture = pn.Length >= 2 && (CaptureAliases.Contains(pn) || CaptureParameters.Any(x => pn.Length >= 4 && x.StartsWith(p.Name, StringComparison.OrdinalIgnoreCase)));
                var pattern = selectString && "pattern".StartsWith(pn, StringComparison.Ordinal) && pn.Length > 0;
                PsNode? value = p.Argument;
                if (value is null && (capture || pattern) && i + 1 < c.Elements.Count && c.Elements[i + 1] is not PsParameter)
                {
                    value = c.Elements[++i];
                }
                if (!exempt) Unc(p.Text);
                if (capture) Captured(value);
                Facts(value, exempt || pattern);
                continue;
            }
            if (variableCmd) Captured(el);
            Facts(el, exempt || (el is PsString hs && ScriptHostSwitch(name, hs.Value)));
        }
        foreach (var r in c.Redirections) Facts(r, exempt);
    }

    /// <summary>Every variable written through an assignment target the guard does not fold (§21 review B6): never folded.</summary>
    private void WrittenUnder(PsNode left)
    {
        if (left is PsVariable v)
        {
            if (v.Drive is null || v.Drive.Equals("variable", StringComparison.OrdinalIgnoreCase)) Count(Bare(v.Path[(v.Drive is null ? 0 : v.Path.IndexOf(':') + 1)..]), 2);
            return;
        }
        foreach (var x in Children(left)) WrittenUnder(x);
    }

    /// <summary>A variable standing alone in a statement's or script block's body is a loop variable (<c>foreach ($p in …)</c>)
    /// or a parameter (<c>param($p)</c>, <c>function f($p)</c>): set by the loop or the caller, never folded.</summary>
    private void LoopAndParameterVariables(IReadOnlyList<PsNode>? body)
    {
        foreach (var x in body ?? [])
            if (x is PsVariable { Drive: null } v) Count(Bare(v.Path), 2);
    }

    /// <summary>Commands that write items: a <c>variable:</c> or <c>env:</c> path given to one makes that value unknown.</summary>
    private static readonly HashSet<string> ItemWriters = new(StringComparer.OrdinalIgnoreCase)
    {
        "set-item", "new-item", "set-content", "add-content", "clear-item", "clear-content", "copy-item", "move-item", "rename-item",
    };

    /// <summary>A variable set by -OutVariable, Set-Variable, [ref] and the like: never folded.</summary>
    private void Captured(PsNode? n)
    {
        if (n is PsString s) Count(Bare(s.Value.TrimStart('+')), 2);
        else if (n is not null) varsTainted = true;
    }

    private void Count(string name, int by) => assignments[name] = assignments.GetValueOrDefault(name) + by;

    /// <summary>A variable path without its scope (<c>script:x</c> → <c>x</c>).</summary>
    internal static string Bare(string path)
    {
        var colon = path.IndexOf(':');
        if (colon < 0) return path;
        var scope = path[..colon].ToLowerInvariant();
        return scope is "global" or "local" or "script" or "private" or "using" or "variable" ? path[(colon + 1)..] : path;
    }

    /// <summary>
    /// Final S item 9: a Windows script host's own switch (<c>cscript //nologo</c>, <c>wscript //B //T:30 //E:vbscript</c>):
    /// two slashes, a word, and an optional <c>:value</c> without any slash. The host reads it as an option, never as a
    /// path; anything else (<c>//server/share/x.vbs</c>, <c>\\server\x</c>) is still a network path.
    /// </summary>
    internal static bool ScriptHostSwitch(string? program, string arg) =>
        program is not null && Path.GetFileNameWithoutExtension(program.Trim().Trim('"')).ToLowerInvariant() is "cscript" or "wscript"
        && Regex.IsMatch(arg, "^//[A-Za-z]+(?::[A-Za-z0-9._-]*)?$", RegexOptions.CultureInvariant);

    /// <summary>A path Windows would open over the network: refused everywhere (http and https addresses aside).</summary>
    internal void Unc(string s)
    {
        if (s.Length < 2) return;
        var t = Regex.Replace(s, "https?://", "https:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (CommandClassifier.LooksUnc(t)) Block(StepReasons.UncPath);
    }

    /// <summary>Words that only appear when switching off the checks on code run at run time (AMSI, lockdown policy); kept from the old ScriptGuard.</summary>
    private static readonly string[] BypassWords = ["amsiutils", "amsiinitfailed", "amsiscanbuffer", "amsicontext", "__pslockdownpolicy"];

    /// <summary>Rules on the whole step's constants: wiping through the MDM bridge, NVML/NVAPI setters, BIOS writers, AMSI bypasses.</summary>
    private void StepFacts()
    {
        foreach (var s in strings)
        {
            if (BypassWords.Any(w => s.Contains(w, StringComparison.Ordinal))) Block(StepReasons.RuntimeCode);
            if (s.Contains("mdm_remotewipe", StringComparison.Ordinal) || s.Contains(@"mdm\dmmap", StringComparison.Ordinal)
                || s.StartsWith("dowipe", StringComparison.Ordinal))
                Block(StepReasons.ResetWindows);
            if (StepGuardHardware.SetterText(s)) Block(StepReasons.Hardware);
            if (s.Contains("lenovo_setbiossetting", StringComparison.Ordinal) || s.Contains("lenovo_savebiossettings", StringComparison.Ordinal)
                || s.Contains(@"root\hp\instrumentedbios", StringComparison.Ordinal) && strings.Any(x => x == "setbiossetting"))
                Block(StepReasons.Firmware);
        }
    }

    /// <summary>A WMI/CIM class (or namespace) named anywhere in the step.</summary>
    internal bool Mentions(string lowerName) => strings.Any(s => s.Contains(lowerName, StringComparison.Ordinal));

    internal static IEnumerable<PsNode> Children(PsNode n) => n switch
    {
        PsPipeline p => p.Elements,
        PsAssignment a => new[] { a.Left, a.Right }.OfType<PsNode>(),
        PsStatement s => s.Statements ?? [],
        PsCommand c => [c.Name, .. c.Elements, .. c.Redirections],
        PsCommandExpression e => [e.Expression, .. e.Redirections],
        PsParameter p => p.Argument is null ? [] : [p.Argument],
        PsFileRedirection f => f.Location is null ? [] : [f.Location],
        PsExpandable e => e.Nested.Select(x => x.Expression),
        PsArray a => a.Items,
        PsArrayExpression a => a.Statements,
        PsSubExpression a => a.Statements,
        PsParen p => [p.Pipeline],
        PsHashtable h => h.Pairs.SelectMany(kv => new[] { kv.Key, kv.Value }),
        PsMember m => [m.Target, m.Member],
        PsInvoke i => [i.Target, i.Member, .. i.Arguments],
        PsConvert c => [c.Child],
        PsScriptBlock b => b.Statements ?? [],
        PsBinary b => [b.Left, b.Right],
        PsUnary u => [u.Child],
        PsUnknown u => u.Children ?? [],
        _ => [],
    };

    // ---- The walk.

    private void Node(PsNode? n, GuardScope s)
    {
        if (n is null) return;
        if (++depth > 256)
        {
            depth--;
            Danger(StepReasons.NotShown);
            return;
        }
        try
        {
            switch (n)
            {
                case PsPipeline p: Pipeline(p, s); break;
                case PsAssignment a: Assignment(a, s); break;
                case PsStatement st:
                    if (st.Statements is null) Danger(StepReasons.NotShown);
                    else foreach (var x in st.Statements) Node(x, s);
                    break;
                case PsUnknown u:
                    if (u.Children is null) Danger(StepReasons.NotShown);
                    else foreach (var x in u.Children) Node(x, s);
                    break;
                case PsScriptBlock b:
                    if (b.Statements is null) Danger(StepReasons.NotShown);
                    else foreach (var x in b.Statements) Node(x, s);
                    break;
                case PsCommand c: Command(c, s); break;
                case PsCommandExpression e:
                    Node(e.Expression, s);
                    Redirections(e.Redirections, s);
                    break;
                case PsFileRedirection f:
                    if (f.Location is null) Danger(StepReasons.NotShown);
                    else
                    {
                        Node(f.Location, s);
                        // S-2: the file a > or >> writes is a write target like Set-Content's.
                        if (Fold(f.Location, s) is { } written) foreach (var v in written) RedirectTarget(v, f.Append);
                    }
                    break;
                case PsMember m:
                    Node(m.Target, s);
                    if (m.Member is not PsString) { Danger(StepReasons.DynamicMember); Node(m.Member, s); }
                    break;
                case PsConvert cv:
                    // [scriptblock]'text', [scriptblock](irm …): text turned into code (R2). A script block literal is walked.
                    if (IsScriptBlockType(cv.Type) && cv.Child is not PsScriptBlock) Block(StepReasons.RuntimeCode);
                    Node(cv.Child, s);
                    break;
                case PsBinary { Operator: "As" } asb:
                    if (asb.Right is PsType at && IsScriptBlockType(at.Name) || Single(Fold(asb.Right, s)) is { } an && IsScriptBlockType(an))
                        Block(StepReasons.RuntimeCode);
                    Node(asb.Left, s);
                    Node(asb.Right, s);
                    break;
                case PsInvoke i:
                    Node(i.Target, s);
                    foreach (var x in i.Arguments) Node(x, s);
                    if (i.Member is PsString ms) Invoke(i, ms.Value, s);
                    else { Danger(StepReasons.DynamicMember); Node(i.Member, s); }
                    break;
                default:
                    foreach (var x in Children(n)) Node(x, s);
                    break;
            }
        }
        finally
        {
            depth--;
        }
    }

    private void Redirections(IReadOnlyList<PsNode> list, GuardScope s)
    {
        foreach (var r in list) Node(r, s);
    }

    private void Assignment(PsAssignment a, GuardScope s)
    {
        if (a.Left is null || a.Right is null)
        {
            Danger(StepReasons.NotShown);
            return;
        }
        Node(a.Left, s);
        Node(a.Right, s);
        switch (a.Left)
        {
            case PsVariable { Drive: { } drive } ev when drive.Equals("env", StringComparison.OrdinalIgnoreCase):
                envTainted.Add(ev.Path[(ev.Path.IndexOf(':') + 1)..]);
                break;
            case PsVariable fv when fv.Drive?.ToLowerInvariant() is "function" or "alias" or "variable"
                || fv.Path.StartsWith("variable:", StringComparison.OrdinalIgnoreCase):
                // ${function:x} = 'text', $alias:ls = …, $variable:p = …: text becomes a command or a value the guard can't follow (R2).
                Block(StepReasons.RuntimeCode);
                break;
            case PsMember { Static: true, Target: PsType t, Member: PsString { Value: var m } }
                when TypeIs(t.Name, "Environment") && m.Equals("CurrentDirectory", StringComparison.OrdinalIgnoreCase):
                netCwd = FolderOf(Single(FoldStatement(a.Right, s)), netCwd);
                break;
            case PsVariable { Drive: null } v:
                var name = Bare(v.Path);
                vars[name] = a.Operator == "Equals" && assignments.GetValueOrDefault(name) == 1 ? FoldStatement(a.Right, s) : null;
                break;
        }
    }

    private void Pipeline(PsPipeline p, GuardScope s)
    {
        for (var i = 0; i < p.Elements.Count; i++)
        {
            var el = p.Elements[i];
            if (el is PsCommand c)
            {
                var input = i == 0 ? GuardFlow.None : Upstream(p, i, s);
                Command(c, new GuardScope(s.Dollar, input));
            }
            else
            {
                Node(el, s);
            }
        }
    }

    private static readonly HashSet<string> Filters = new(StringComparer.OrdinalIgnoreCase)
    {
        "Where-Object", "Select-Object", "Sort-Object", "Tee-Object",
    };

    /// <summary>
    /// What flows into element <paramref name="i"/> (block-list.md §0.5): the folded path of a constant
    /// <c>Get-ChildItem</c> (its children) or <c>Get-Item</c> before it, or constant values at the head
    /// (<c>'C:\x' | Remove-Item</c>), filters skipped; anything else is unknown.
    /// </summary>
    private GuardFlow Upstream(PsPipeline p, int i, GuardScope s)
    {
        for (var j = i - 1; j >= 0; j--)
        {
            if (p.Elements[j] is PsCommandExpression { Redirections.Count: 0 } head) return new GuardFlow(true, Fold(head.Expression, s));
            if (p.Elements[j] is not PsCommand c || c.Name is not PsString n) return new GuardFlow(true, null);
            var name = ResolveAlias(n.Value);
            if (Filters.Contains(name)) continue;
            var items = ItemPaths(c, name, s);
            return new GuardFlow(true, items);
        }
        return new GuardFlow(true, null);
    }

    // ---- Folding constants (block-list.md §0.2).

    /// <summary>The constant values of an expression (several for an array), or null when any part is not constant.</summary>
    internal List<string>? Fold(PsNode? n, GuardScope s)
    {
        var r = FoldCore(n, s);
        if (r is not null && n is not PsString)
            foreach (var v in r) Unc(v);
        return r;
    }

    private List<string>? FoldCore(PsNode? n, GuardScope s)
    {
        switch (n)
        {
            case PsString x: return [x.Value];
            case PsNumber x: return [x.Value];
            case PsExpandable e: return Expand(e, s) is { } expanded ? [expanded] : null;
            case PsVariable v: return Variable(v, s);
            case PsArray a:
            {
                var all = new List<string>();
                foreach (var item in a.Items)
                {
                    if (Fold(item, s) is not { } part) return null;
                    all.AddRange(part);
                }
                return all;
            }
            case PsParen p: return FoldStatement(p.Pipeline, s);
            case PsSubExpression { Statements.Count: 1 } sub: return FoldStatement(sub.Statements[0], s);
            case PsArrayExpression { Statements.Count: 1 } arr: return FoldStatement(arr.Statements[0], s);
            case PsConvert c when !c.Type.Equals("scriptblock", StringComparison.OrdinalIgnoreCase): return Fold(c.Child, s);
            case PsBinary { Operator: "Plus" } b:
            {
                if (Single(Fold(b.Left, s)) is not { } l || Single(Fold(b.Right, s)) is not { } r) return null;
                return [l + r];
            }
            case PsBinary { Operator: "Join" } b:
            {
                if (Fold(b.Left, s) is not { } l || Single(Fold(b.Right, s)) is not { } sep) return null;
                return [string.Join(sep, l)];
            }
            case PsUnary { Operator: "Join" } u:
                return Fold(u.Child, s) is { } parts ? [string.Concat(parts)] : null;
            case PsMember m: return Member(m, s);
            case PsInvoke i: return InvokeValue(i, s);
            default: return null;
        }
    }

    internal static string? Single(List<string>? v) => v is null ? null : v.Count == 1 ? v[0] : string.Join(',', v);

    /// <summary>A statement's constant value: an expression (the right side of <c>$x = 'a'</c> is one), or a one-command pipeline.</summary>
    internal List<string>? FoldStatement(PsNode? stmt, GuardScope s)
    {
        if (stmt is PsCommandExpression { Redirections.Count: 0 } direct) return Fold(direct.Expression, s);
        if (stmt is not PsPipeline { Elements.Count: 1 } p) return null;
        return p.Elements[0] switch
        {
            PsCommandExpression { Redirections.Count: 0 } e => Fold(e.Expression, s),
            PsCommand { InvocationOperator: "Unknown", Name: PsString n } c => CommandValue(c, ResolveAlias(n.Value), s),
            _ => null,
        };
    }

    private List<string>? Variable(PsVariable v, GuardScope s)
    {
        if (v.Splatted) return null;
        if (v.Drive is not null)
        {
            if (!v.Drive.Equals("env", StringComparison.OrdinalIgnoreCase)) return null;
            var name = v.Path[(v.Path.IndexOf(':') + 1)..];
            if (envAllTainted || envTainted.Contains(name)) return null;
            return paths.RunEnv(name) is { } value ? [value] : null;
        }
        var bare = Bare(v.Path);
        switch (bare.ToLowerInvariant())
        {
            case "true": return ["True"];
            case "false": return ["False"];
            case "null": return [""];
            case "home": return paths.RunEnv("USERPROFILE") is { } h ? [h] : null;
            case "pshome": return [ctx.WindowsFolder() + @"\System32\WindowsPowerShell\v1.0"];
            case "_" or "psitem": return s.Dollar.Present ? s.Dollar.Paths?.ToList() : null;
        }
        if (varsTainted) return null;
        return vars.TryGetValue(bare, out var known) && known is not null ? [.. known] : null;
    }

    private static readonly HashSet<string> ItemPathMembers = new(StringComparer.OrdinalIgnoreCase)
    {
        "FullName", "PSPath", "Path", "LocalPath", "ProviderPath",
    };

    private List<string>? Member(PsMember m, GuardScope s)
    {
        if (m.Member is not PsString name) return null;
        if (!m.Static)
        {
            if (m.Target is PsVariable { Drive: null } v && Bare(v.Path).ToLowerInvariant() is "_" or "psitem" && ItemPathMembers.Contains(name.Value))
                return s.Dollar.Present ? s.Dollar.Paths?.ToList() : null;
            if (m.Target is PsParen && ItemPathMembers.Contains(name.Value)) return Fold(m.Target, s);
            return null;
        }
        if (m.Target is PsType t && TypeIs(t.Name, "Environment") && name.Value.Equals("SystemDirectory", StringComparison.OrdinalIgnoreCase))
            return [ctx.WindowsFolder() + @"\System32"];
        return null;
    }

    private List<string>? InvokeValue(PsInvoke i, GuardScope s)
    {
        if (!i.Static || i.Target is not PsType t || i.Member is not PsString m) return null;
        var args = new List<string>();
        foreach (var a in i.Arguments)
        {
            if (Single(Fold(a, s)) is not { } v) return null;
            args.Add(v);
        }
        var member = m.Value.ToLowerInvariant();
        if (TypeIs(t.Name, "Environment"))
        {
            if (member == "getfolderpath" && args.Count == 1) return FolderPath(args[0]) is { } f ? [f] : null;
            if (member == "expandenvironmentvariables" && args.Count == 1) return ExpandPercent(args[0]) is { } x ? [x] : null;
        }
        if (TypeIs(t.Name, "IO.Path"))
        {
            if (member == "combine" && args.Count >= 1) return [CombinePaths(args)];
            if (member == "gettemppath" && args.Count == 0) return (paths.RunEnv("TMP") ?? paths.RunEnv("TEMP")) is { } tmp ? [tmp] : null;
            if (member == "getfullpath" && args.Count == 1) return [args[0]];
        }
        return null;
    }

    private static string CombinePaths(List<string> parts)
    {
        var r = parts[0];
        foreach (var p in parts.Skip(1))
            r = Regex.IsMatch(p, @"^([A-Za-z]:)?[\\/]", RegexOptions.CultureInvariant) ? p : r.TrimEnd('\\', '/') + "\\" + p;
        return r;
    }

    private string? FolderPath(string name)
    {
        var profile = paths.Env("USERPROFILE");
        return name.ToLowerInvariant() switch
        {
            "userprofile" => profile,
            "desktop" or "desktopdirectory" => profile is null ? null : profile + @"\Desktop",
            "mydocuments" or "personal" => profile is null ? null : profile + @"\Documents",
            "mymusic" => profile is null ? null : profile + @"\Music",
            "mypictures" => profile is null ? null : profile + @"\Pictures",
            "myvideos" => profile is null ? null : profile + @"\Videos",
            "applicationdata" => paths.Env("APPDATA"),
            "localapplicationdata" => paths.Env("LOCALAPPDATA"),
            "commonapplicationdata" => paths.Env("ProgramData"),
            "programfiles" => paths.Env("ProgramFiles"),
            "programfilesx86" => paths.Env("ProgramFiles(x86)"),
            "windows" => ctx.WindowsFolder(),
            "system" => ctx.WindowsFolder() + @"\System32",
            _ => null,
        };
    }

    internal static bool IsScriptBlockType(string written) =>
        TypeIs(written, "ScriptBlock") || TypeIs(written, "Management.Automation.ScriptBlock");

    internal static bool TypeIs(string written, string name)
    {
        var w = written.Trim('[', ']');
        if (w.StartsWith("System.", StringComparison.OrdinalIgnoreCase)) w = w[7..];
        return w.Equals(name, StringComparison.OrdinalIgnoreCase);
    }

    private static readonly char[] Quotes = ['"', '“', '”', '„'];

    /// <summary>A double-quoted string with nested expressions, rebuilt from its source text (escapes decoded).</summary>
    private string? Expand(PsExpandable e, GuardScope s)
    {
        if (e.Nested.Count == 0) return e.Value;
        var t = e.Text;
        // "…" has its quotes in the text; a bareword argument ($env:TEMP\x) has none.
        int first, end;
        if (e.Kind == "DoubleQuoted" && t.Length >= 2 && Quotes.Contains(t[0]) && Quotes.Contains(t[^1])) (first, end) = (1, t.Length - 1);
        else if (e.Kind == "BareWord") (first, end) = (0, t.Length);
        else return null;
        var sb = new StringBuilder();
        var pos = first;
        foreach (var n in e.Nested.OrderBy(n => n.Start))
        {
            if (n.Start < pos || n.End > end || n.End < n.Start) return null;
            sb.Append(Unescape(t[pos..n.Start]));
            if (Single(Fold(n.Expression, s)) is not { } v) return null;
            sb.Append(v);
            pos = n.End;
        }
        sb.Append(Unescape(t[pos..end]));
        return sb.ToString();
    }

    private static string Unescape(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '`' && i + 1 < s.Length)
            {
                var x = s[++i];
                sb.Append(x switch { '0' => '\0', 'a' => '\a', 'b' => '\b', 'f' => '\f', 'n' => '\n', 'r' => '\r', 't' => '\t', 'v' => '\v', _ => x });
                continue;
            }
            if (Quotes.Contains(c) && i + 1 < s.Length && Quotes.Contains(s[i + 1])) i++;
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary><c>%NAME%</c> expanded from the environment (cmd's rule); null when a name is unknown or was changed in the step.</summary>
    internal string? ExpandPercent(string s)
    {
        var unknown = false;
        var r = Regex.Replace(s, "%([^%]+)%", m =>
        {
            var name = m.Groups[1].Value;
            if (envAllTainted || envTainted.Contains(name) || paths.RunEnv(name) is not { } v) { unknown = true; return m.Value; }
            return v;
        }, RegexOptions.CultureInvariant);
        return unknown ? null : r;
    }

    internal string ResolveAlias(string name)
    {
        var resolved = name;
        for (var hops = 0; hops < 4 && ctx.Manifest.Aliases.TryGetValue(resolved, out var target); hops++) resolved = target;
        return resolved;
    }
}
