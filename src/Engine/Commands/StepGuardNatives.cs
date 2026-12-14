using System.Text;
using System.Text.RegularExpressions;

namespace OptimizationTool.Engine.Commands;

/// <summary>The native tools sg-3 has rules for (file names without extension, lower case).</summary>
internal static class StepGuardNativeTools
{
    public static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        "format", "diskpart", "bcdedit", "bootrec", "bcdboot", "bootsect", "vssadmin", "wmic", "wbadmin", "sysprep", "systemreset",
        "resetengine", "setup", "dism", "sfc", "chkdsk", "cipher", "fsutil", "mountvol", "manage-bde", "nvidia-smi", "ryzenadj",
        "msiafterburner", "throttlestop", "hpimageassistant", "dcu-cli", "thininstaller", "shutdown", "logoff", "taskkill", "sc",
        "net", "net1", "reg", "regedit", "regini", "pnputil", "drvload", "netsh", "ipconfig", "netcfg", "route", "arp", "winget",
        "msiexec", "curl", "bitsadmin", "certutil", "robocopy", "takeown", "icacls", "cacls", "cmd", "powershell", "pwsh",
        "powershell_ise", "python", "python3", "py", "node", "bash", "wsl", "perl", "ruby", "mshta", "cscript", "wscript", "subst",
        "rstrui", "cleanmgr", "defrag", "schtasks", "mklink", "rd", "rmdir", "del", "erase", "move", "ren", "rename", "start",
        "call", "copy", "xcopy", "rundll32", "regsvr32", "xtucli",
    };

    public static bool Known(string bare) => Names.Contains(bare);

    /// <summary>Other Windows programs and PowerShell's default functions the guard can place by name (R1): they carry no
    /// rule of their own, but a bare name of one is not an unknown program.</summary>
    public static readonly HashSet<string> Others = new(StringComparer.OrdinalIgnoreCase)
    {
        "notepad", "explorer", "control", "mmc", "msconfig", "taskmgr", "gpupdate", "hostname", "findstr", "find", "sort", "more",
        "tree", "attrib", "compact", "expand", "tar", "clip", "label", "msinfo32", "dxdiag", "perfmon", "resmon", "eventvwr",
        "verifier", "wsreset", "mdsched", "sigverif", "winsat", "choice", "timeout", "forfiles", "openfiles", "quser", "qwinsta",
        "logman", "typeperf", "relog", "esentutl", "usoclient", "fltmc", "devmgmt", "diskmgmt", "services", "compmgmt", "gpedit",
        "secpol", "lusrmgr", "taskschd", "wf", "ncpa", "appwiz", "sysdm", "inetcpl", "mstsc", "msinfo", "mrt", "wmimgmt",
        "mkdir", "help", "prompt", "pause", "oss", "nvidiaprofileinspector",
    };

    /// <summary>The cmd.exe built-in commands (no program file behind them).</summary>
    public static readonly HashSet<string> CmdBuiltins = new(StringComparer.OrdinalIgnoreCase)
    {
        "assoc", "break", "call", "cd", "chdir", "cls", "color", "copy", "date", "del", "dir", "echo", "endlocal", "erase", "exit",
        "for", "ftype", "goto", "if", "else", "md", "mkdir", "mklink", "move", "path", "pause", "popd", "prompt", "pushd", "rd", "rem",
        "ren", "rename", "rmdir", "set", "setlocal", "shift", "start", "time", "title", "type", "ver", "verify", "vol",
    };

    /// <summary>A program the guard can place by its bare name: one with a rule, a read-only native tool, a hardware tool, or another known one.</summary>
    public static bool KnownAnywhere(string bare) =>
        Names.Contains(bare) || Others.Contains(bare) || NativeRules.Tools.ContainsKey(bare + ".exe")
        || StepGuardHardware.ArgumentTools.Contains(bare, StringComparer.OrdinalIgnoreCase);
}

/// <summary>cmd.exe's command line, as far as sg-3 reads it: tokens, and the commands joined by <c>&amp; &amp;&amp; || |</c>.</summary>
internal static class StepGuardCmd
{
    /// <summary>Splits on spaces outside double quotes, dropping the quotes and cmd's <c>^</c> escapes.</summary>
    public static List<string> Tokens(string line, out bool redirected)
    {
        redirected = false;
        var list = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        var any = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"') { quoted = !quoted; any = true; continue; }
            if (!quoted && c == '^' && i + 1 < line.Length) { sb.Append(line[++i]); any = true; continue; }
            if (!quoted && char.IsWhiteSpace(c))
            {
                if (any) list.Add(sb.ToString());
                sb.Clear();
                any = false;
                continue;
            }
            if (!quoted && c is '<' or '>') redirected = true;
            sb.Append(c);
            any = true;
        }
        if (any) list.Add(sb.ToString());
        return list;
    }

    /// <summary>The separate commands of a line (outside double quotes).</summary>
    public static List<string> Commands(string line)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"') quoted = !quoted;
            if (!quoted && c == '^' && i + 1 < line.Length) { sb.Append(c).Append(line[++i]); continue; }
            if (!quoted && c is '&' or '|' or '(' or ')')
            {
                list.Add(sb.ToString());
                sb.Clear();
                continue;
            }
            sb.Append(c);
        }
        list.Add(sb.ToString());
        return [.. list.Where(x => !string.IsNullOrWhiteSpace(x))];
    }
}

internal sealed partial class StepGuardWalk
{
    private static string? Lower(string? s) => s?.ToLowerInvariant();

    /// <summary>A switch of a native tool: <c>/x</c> or <c>-x</c>, also with <c>:value</c> or <c>=value</c>.</summary>
    private static bool Has(List<string?> argv, params string[] names)
    {
        foreach (var a in argv)
        {
            if (a is null || a.Length < 2 || a[0] is not ('/' or '-')) continue;
            var body = a.TrimStart('/', '-').ToLowerInvariant();
            foreach (var n in names)
                if (body == n || body.StartsWith(n + ":", StringComparison.Ordinal) || body.StartsWith(n + "=", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static bool HasWord(List<string?> argv, params string[] words) =>
        argv.Any(a => a is not null && words.Contains(a.ToLowerInvariant()));

    /// <summary>The value after a switch (<c>/f x</c>, <c>/f:x</c>, <c>/f=x</c>); null when absent or not constant.</summary>
    private static string? After(List<string?> argv, string name)
    {
        for (var i = 0; i < argv.Count; i++)
        {
            var a = argv[i];
            if (a is null || a.Length < 2 || a[0] is not ('/' or '-')) continue;
            var body = a.TrimStart('/', '-');
            if (body.Equals(name, StringComparison.OrdinalIgnoreCase)) return i + 1 < argv.Count ? argv[i + 1] : null;
            if (body.Length > name.Length + 1 && body.StartsWith(name, StringComparison.OrdinalIgnoreCase) && body[name.Length] is ':' or '=')
                return body[(name.Length + 1)..];
        }
        return null;
    }

    /// <summary>Arguments that are not switches.</summary>
    private static List<string?> Plain(List<string?> argv) => [.. argv.Where(a => a is null || a.Length == 0 || a[0] is not ('/' or '-'))];

    /// <summary>A tool whose verdict depends on its arguments: an argument that is not constant could hide a blocked form.</summary>
    private void Sensitive(GuardCall c)
    {
        if (c.Argv.Any(a => a is null) || c.Ast?.Elements.Any(e => e is PsVariable { Splatted: true }) == true) Danger(StepReasons.TargetUnknown);
    }

    private void Native(GuardCall c)
    {
        var key = c.Key.ToLowerInvariant();
        foreach (var a in c.Argv) if (a is not null && !ScriptHostSwitch(key, a)) Unc(a);
        if (BlockedNames.TryGetValue(key, out var why))
        {
            Block(why);
            return;
        }
        var argv = c.Argv;
        switch (key)
        {
            case "format":
                Block(StepReasons.Format);
                return;

            // Boot configuration (block-list.md §3).
            case "bcdedit":
                Bcdedit(c);
                return;
            case "mountvol":
                Admin();
                if (Has(argv, "s") && Plain(argv).FirstOrDefault() is { } letter && Regex.IsMatch(letter, "^[A-Za-z]:\\\\?$", RegexOptions.CultureInvariant))
                    paths.EfiDrives.Add(letter[..2]);
                else if (Has(argv, "s")) Danger(StepReasons.TargetUnknown);
                return;

            // Shadow copies, backups (§6).
            case "vssadmin":
                Admin();
                Sensitive(c);
                if (HasWord(argv, "delete") && HasWord(argv, "shadows"))
                {
                    if (Has(argv, "oldest", "shadow")) Tag(StepTags.DeletesForGood, StepTags.Irreversible);
                    else Block(StepReasons.ShadowCopies);
                }
                if (HasWord(argv, "resize") && HasWord(argv, "shadowstorage"))
                {
                    if (!string.Equals(After(argv, "maxsize"), "unbounded", StringComparison.OrdinalIgnoreCase)) Block(StepReasons.ShadowCopies);
                }
                return;
            case "wmic":
                Sensitive(c);
                if (HasWord(argv, "shadowcopy") && HasWord(argv, "delete")) Block(StepReasons.ShadowCopies);
                if (HasWord(argv, "call"))
                {
                    var i = argv.FindIndex(a => a?.Equals("call", StringComparison.OrdinalIgnoreCase) == true);
                    if (i + 1 < argv.Count && argv[i + 1] is { } m) Method(m, c.Scope);
                    if (HasWord(argv, "process") && HasWord(argv, "create"))
                    {
                        var k = argv.FindIndex(a => a?.Equals("create", StringComparison.OrdinalIgnoreCase) == true);
                        var line = k + 1 < argv.Count ? argv[k + 1] : null;
                        if (line is not null && line.StartsWith("commandline=", StringComparison.OrdinalIgnoreCase)) line = line[12..];
                        Launched(line, outside: true);
                    }
                }
                return;
            case "wbadmin":
                Admin();
                Sensitive(c);
                if (HasWord(argv, "delete") && HasWord(argv, "catalog", "systemstatebackup", "backup")) Block(StepReasons.Backups);
                return;

            // Resetting Windows (§8).
            case "setup":
                if (Lower(After(argv, "auto")) == "clean") Block(StepReasons.ResetWindows);
                Sensitive(c);
                Tag(StepTags.Program);
                return;
            case "dism":
                Dism(c);
                return;
            case "sfc":
                if (Has(argv, "scannow", "scanfile", "verifyonly", "verifyfile")) { Admin(); Tag(StepTags.Slow); }
                return;
            case "chkdsk":
                if (Has(argv, "f", "r", "x", "b", "scan", "spotfix")) { Admin(); Tag(StepTags.Slow); }
                return;
            case "defrag":
                Admin();
                if (!Has(argv, "a")) Tag(StepTags.Slow);
                return;
            case "cleanmgr":
                if (Has(argv, "sagerun", "verylowdisk", "autoclean", "lowdisk")) Tag(StepTags.DeletesForGood, StepTags.Slow);
                return;

            // Disks and encryption (§1, §7).
            case "cipher":
                Cipher(c);
                return;
            case "fsutil":
                Fsutil(c);
                return;
            case "manage-bde":
                ManageBde(c);
                return;

            // Firmware tools that only flash with certain switches.
            case "hpimageassistant":
            {
                Sensitive(c);
                var category = Lower(After(argv, "category")) ?? "";
                if ((category.Contains("bios", StringComparison.Ordinal) || category.Contains("firmware", StringComparison.Ordinal))
                    && Lower(After(argv, "action")) is "install" or null && Has(argv, "action"))
                    Block(StepReasons.Firmware);
                Tag(StepTags.Program);
                return;
            }
            case "dcu-cli":
            {
                Sensitive(c);
                var type = Lower(After(argv, "updatetype"));
                if (Has(argv, "applyupdates") && (type is null || type.Contains("bios", StringComparison.Ordinal) || type.Contains("firmware", StringComparison.Ordinal)))
                    Block(StepReasons.Firmware);
                if (Has(argv, "applyupdates")) { Tag(StepTags.Driver, StepTags.Download); Admin(); }
                return;
            }
            case "thininstaller":
                Sensitive(c);
                if (Has(argv, "includerebootpackages")) Block(StepReasons.Firmware);
                Tag(StepTags.Driver);
                return;

            // Hardware tuning (§9): blocked with its own sentence.
            case "nvidia-smi" or "ryzenadj" or "msiafterburner" or "xtucli":
                Sensitive(c);
                if (StepGuardHardware.Blocks(key, argv)) Block(StepReasons.Hardware);
                if (key == "nvidia-smi" && Has(argv, "r", "gpu-reset")) Admin();
                if (key is "msiafterburner" or "xtucli") Tag(StepTags.Program);
                return;

            // Host programs handed a file to load or run (§21 review B4): the file gets the signature check.
            case "rundll32":
            {
                Tag(StepTags.Program);
                var target = Plain(argv).FirstOrDefault();
                if (target is null) { if (argv.Count > 0) Danger(StepReasons.CommandName); return; }
                if (Regex.IsMatch(target, "^(javascript|vbscript|about):", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) { Block(StepReasons.RuntimeCode); return; }
                var comma = target.IndexOf(',');
                ProgramOnPath(comma > 0 ? target[..comma] : target); // §21 final R: a DLL without a folder is looked up (System32, the folder, PATH)
                return;
            }
            case "regsvr32":
                Tag(StepTags.Program);
                Admin();
                if (argv.Any(a => a is not null && (a.Contains("http", StringComparison.OrdinalIgnoreCase) || a.Contains("scrobj", StringComparison.OrdinalIgnoreCase))))
                    Block(StepReasons.RuntimeCode);
                foreach (var f in Plain(argv))
                {
                    if (f is null) Danger(StepReasons.CommandName);
                    else ProgramOnPath(f);
                }
                return;

            // Restarts, sign-outs, closing programs.
            case "shutdown":
                if (Has(argv, "r", "g")) Tag(StepTags.RestartsNow, StepTags.Unsaved);
                else if (Has(argv, "l")) Tag(StepTags.SignOut, StepTags.Unsaved);
                else if (Has(argv, "s", "p", "h", "sg")) Tag(StepTags.Unsaved);
                if (argv.Any(a => a is null)) Tag(StepTags.Unsaved);
                return;
            case "logoff":
                Tag(StepTags.SignOut, StepTags.Unsaved);
                return;
            case "taskkill":
                Tag(StepTags.Unsaved);
                return;

            // Services.
            case "sc":
            {
                var verb = Lower(Plain(argv).FirstOrDefault());
                if (verb is null || !ScRead.Contains(verb)) { Tag(StepTags.Service); Admin(); }
                ScSecurity(argv);
                if (verb is "create" or "config")
                {
                    // binPath= is the command line the service manager starts (§21 review B3).
                    var k = argv.FindIndex(a => a?.StartsWith("binpath=", StringComparison.OrdinalIgnoreCase) == true);
                    if (k >= 0) Launched(argv[k]!.Length > 8 ? argv[k]![8..] : argv.ElementAtOrDefault(k + 1), outside: true);
                    else if (verb == "create" || argv.Any(a => a is null)) Launched(null, outside: true);
                }
                return;
            }
            case "net" or "net1":
            {
                var verb = Lower(Plain(argv).FirstOrDefault());
                if (verb is "start" or "stop" or "pause" or "continue" && Plain(argv).Count > 1) { Tag(StepTags.Service); Admin(); }
                NetSecurity(argv);
                if (verb is "user" or "localgroup" or "accounts" or "share" && (Plain(argv).Count > 2 || argv.Any(a => a is not null && a.StartsWith('/')))) Admin();
                if (verb == "use" && Plain(argv).Count > 1) linksMade = true;
                return;
            }

            // Registry.
            case "reg":
                Reg(c);
                return;
            case "regedit" or "regini":
                Tag(StepTags.Registry);
                return;

            // Drivers.
            case "pnputil":
                Pnputil(c);
                return;
            case "drvload":
                Tag(StepTags.Driver);
                Admin();
                return;

            // Network.
            case "netsh":
                Netsh(c);
                return;
            case "ipconfig":
                if (Has(argv, "release", "release6", "renew", "renew6")) { Tag(StepTags.Network, StepTags.Offline); Admin(); }
                else if (Has(argv, "flushdns")) Tag(StepTags.Network);
                else if (Has(argv, "registerdns")) { Tag(StepTags.Network); Admin(); }
                return;
            case "netcfg":
                if (argv.Count > 0 && !Has(argv, "s", "?"))
                {
                    Tag(StepTags.Network);
                    Admin();
                    if (Has(argv, "d")) Tag(StepTags.Offline, StepTags.Restart);
                }
                return;
            case "route":
            {
                var verb = Lower(Plain(argv).FirstOrDefault());
                if (verb is "add" or "delete" or "change" || Has(argv, "f")) { Tag(StepTags.Network); Admin(); }
                if (verb == "delete" || Has(argv, "f")) Tag(StepTags.Offline);
                return;
            }
            case "arp":
                if (Has(argv, "d", "s")) { Tag(StepTags.Network); Admin(); }
                return;

            // Programs and downloads.
            case "winget":
            {
                var verb = Lower(Plain(argv).FirstOrDefault());
                if (verb is "install" or "add" or "upgrade" or "update" or "import" or "configure") Tag(StepTags.Program, StepTags.Download, StepTags.Slow);
                else if (verb is "uninstall" or "remove" or "rm" or "repair") Tag(StepTags.Program);
                return;
            }
            case "msiexec":
            {
                Tag(StepTags.Program);
                foreach (var flag in new[] { "i", "package", "a", "j", "p", "update", "f", "fa", "fo", "fe", "fd", "fc", "fv", "fm", "fu", "fs" })
                    if (After(argv, flag) is { } pkg) Program(pkg);
                return;
            }
            case "curl":
                if (argv.Any(a => a is not null && (a is "-o" or "-O" || a.StartsWith("--output", StringComparison.Ordinal)
                    || a.StartsWith("--remote-name", StringComparison.Ordinal) || Regex.IsMatch(a, "^-[A-Za-z]*[oO][A-Za-z]*$", RegexOptions.CultureInvariant))))
                    Tag(StepTags.Download);
                return;
            case "bitsadmin":
                if (Has(argv, "transfer", "addfile", "create")) Tag(StepTags.Download);
                return;
            case "certutil":
                if (Has(argv, "urlcache", "verifyctl")) Tag(StepTags.Download);
                return;
            case "rstrui":
                Tag(StepTags.Program);
                return;
            case "schtasks":
                if (Has(argv, "create", "change", "delete")) Admin();
                // S-37: turning off a Defender or Windows Update task switches a protection off.
                if (Has(argv, "change") && Has(argv, "disable") && (After(argv, "tn") is not { } tn || SecurityTask([tn]))) Tag(StepTags.Security);
                if (Has(argv, "run")) Tag(StepTags.Program);
                // R2-1, S-32 (sg-3.9): a task Windows starts later on its own (at sign-in, at start, on an event, every few
                // minutes…): every /create, and a /change that sets its command, its definition or turns it on. Only a
                // constant /sc once runs a single time.
                if ((Has(argv, "create") || Has(argv, "change") && Has(argv, "tr", "xml", "enable"))
                    && Lower(After(argv, "sc")) != "once")
                    Danger(StepReasons.Autostart);
                if (Has(argv, "create", "change"))
                {
                    // The task's command (§21 review B3): read when constant; an XML definition or a hidden /tr is not read.
                    if (Has(argv, "tr")) Launched(After(argv, "tr"), outside: true);
                    else if (Has(argv, "xml") || argv.Any(a => a is null)) Launched(null, outside: true);
                }
                return;

            // Deletes and sweeps (§2).
            case "robocopy":
                Robocopy(c);
                return;
            case "takeown":
            {
                Admin();
                Sensitive(c);
                if (Has(argv, "f")) SweepValue(After(argv, "f"));
                return;
            }
            case "icacls":
                Icacls(c);
                return;
            case "cacls":
                if (Has(argv, "e", "g", "r", "p", "d", "t") || argv.Any(a => a is null)) SweepValue(Plain(argv).FirstOrDefault(), argv.Count == 0);
                return;
            case "rd" or "rmdir" or "del" or "erase":
                foreach (var t in Plain(argv)) NativeTarget(t, Use.Delete);
                return;
            case "move" or "ren" or "rename":
            {
                var plain = Plain(argv);
                if (plain.Count > 0) NativeTarget(plain[0], Use.Move);
                // S-31: where it lands (ren: a new name in the same folder).
                if (plain.Count > 1)
                {
                    if (key == "move") WroteTo(plain[^1]);
                    else RenamedTo(plain[0], plain[^1]);
                }
                return;
            }
            case "mklink" or "subst":
                linksMade = true;
                return;
            case "start":
            {
                // start [/d folder] [/b /wait /min …] ["title"] program args: the program starts in that folder (§21 review B5).
                var k = 0;
                var folder = cwd;
                while (k < argv.Count && argv[k] is { } a && (a.Length == 0 || a[0] == '/'))
                {
                    if (a.Equals("/d", StringComparison.OrdinalIgnoreCase)) { folder = FolderOf(argv.ElementAtOrDefault(k + 1), cwd); k += 2; continue; }
                    if (a.Length > 2 && (a[1] is 'd' or 'D')) { folder = FolderOf(a[2..], cwd); k++; continue; }
                    k++;
                }
                var rest = argv.Skip(k).ToList();
                if (rest.Count == 0 || rest[0] is null) { Danger(StepReasons.CommandName); Tag(StepTags.Program); return; }
                InFolder(folder, () => CmdPiece(rest));
                return;
            }
            case "call":
                if (argv.Count > 0) CmdPiece(argv);
                return;

            // Other shells and interpreters.
            case "cmd":
                Cmd(c);
                return;
            case "powershell" or "pwsh" or "powershell_ise":
                PowerShell(c);
                return;
            case "python" or "python3" or "py" or "node" or "bash" or "wsl" or "perl" or "ruby" or "mshta" or "cscript" or "wscript":
            {
                Tag(StepTags.Program);
                Danger(StepReasons.NestedShell);
                foreach (var a in argv) if (a is not null) TextScan(a);
                // The script file a Windows script host runs gets the signature check (§21 review B4); mshta's inline code is text turned into code.
                if (key is "mshta" or "cscript" or "wscript")
                {
                    var script = argv.FirstOrDefault(a => a is null || !(a.StartsWith("//", StringComparison.Ordinal) || (key == "mshta" ? false : a.StartsWith('/'))));
                    if (script is null) return;
                    if (Regex.IsMatch(script, "^(javascript|vbscript|about):", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) Block(StepReasons.RuntimeCode);
                    else if (!Regex.IsMatch(script, "^https?:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) RecordProgram(script);
                }
                return;
            }
        }
        if (key.Contains('-')) CmdletFamily(c, key);
    }

    private static readonly HashSet<string> ReadVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "get", "test", "find", "show", "measure", "select", "format", "convertto", "convertfrom", "export", "compare", "resolve", "trace",
    };

    /// <summary>S-1: verbs that change something. A cmdlet with one of them that no rule knows is danger
    /// (<see cref="StepReasons.UnknownChange"/>), so a new install or settings cmdlet is never let through untagged.</summary>
    private static readonly HashSet<string> ChangeVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "set", "new", "remove", "install", "uninstall", "add", "register", "unregister", "enable", "disable", "start", "stop",
        "restart", "suspend", "resume", "update", "import", "invoke", "clear", "move", "rename", "copy", "write", "out", "reset",
        "repair", "restore", "initialize", "mount", "dismount", "grant", "revoke", "block", "unblock", "protect", "unprotect",
        "lock", "unlock", "publish", "unpublish", "save", "send", "sync", "edit", "optimize", "expand", "compress", "backup",
        "deny", "approve", "merge", "deploy", "connect", "disconnect", "submit", "request", "complete", "undo", "redo",
    };

    /// <summary>Cmdlets with a changing verb that change nothing outside the step's own session: they print, wait, build an
    /// object or a value, or set a variable the walk already follows.</summary>
    private static readonly HashSet<string> SessionOnly = new(StringComparer.OrdinalIgnoreCase)
    {
        "write-host", "write-output", "write-verbose", "write-warning", "write-error", "write-information", "write-debug", "write-progress",
        "out-null", "out-string", "out-host", "out-default",
        "new-object", "new-timespan", "new-guid", "new-variable", "set-variable", "clear-variable", "remove-variable",
        "set-strictmode", "start-sleep", "clear-host", "add-member", "update-typedata", "update-formatdata",
        "import-csv", "import-clixml", "import-powershelldatafile", "import-localizeddata",
        "new-scheduledtasktrigger", "new-scheduledtasksettingsset", "new-scheduledtaskprincipal",
        "new-cimsession", "new-cimsessionoption", "remove-cimsession", "remove-job", "stop-job", "remove-module", "remove-psdrive",
    };

    /// <summary>Cmdlets by family: the network modules (NetAdapter, NetIP*, NetRoute, NetFirewall*, NetConnectionProfile,
    /// NetTCP*, DnsClient*). A change there needs administrator rights; some cut the connection.</summary>
    /// <param name="asCmdlet">Run as a cmdlet (not a program file whose name has a dash): an unknown changing one is danger (S-1).</param>
    private void CmdletFamily(GuardCall c, string key, bool asCmdlet = false)
    {
        var dash = key.IndexOf('-');
        var verb = key[..dash];
        var noun = key[(dash + 1)..];
        if (ReadVerbs.Contains(verb)) return;
        if (!(noun.StartsWith("net", StringComparison.Ordinal) || noun.StartsWith("dnsclient", StringComparison.Ordinal)))
        {
            if (asCmdlet && ChangeVerbs.Contains(verb) && !SessionOnly.Contains(key)) Danger(StepReasons.UnknownChange);
            return;
        }
        Tag(StepTags.Network);
        if (key == "clear-dnsclientcache") return;
        if (key == "set-netfirewallprofile") FirewallProfile(c);
        Admin();
        var noRestart = c.Ast?.Elements.Any(e => e is PsParameter { Name.Length: >= 3 } p && "NoRestart".StartsWith(p.Name, StringComparison.OrdinalIgnoreCase)) == true;
        var offline = key switch
        {
            "disable-netadapter" or "restart-netadapter" => true,
            "enable-netadapter" or "rename-netadapter" => false,
            _ when noun == "netadapterbinding" => verb is "enable" or "disable" or "set",
            _ when noun.StartsWith("netadapter", StringComparison.Ordinal) => verb is "set" or "enable" or "disable" or "reset" && !noRestart,
            _ when noun == "netipaddress" => verb is "new" or "set" or "remove",
            _ when noun == "netroute" => verb == "remove",
            _ => false,
        };
        if (offline) Tag(StepTags.Offline);
    }

    private static readonly HashSet<string> ScRead = new(StringComparer.OrdinalIgnoreCase)
    {
        "query", "queryex", "qc", "qdescription", "qfailure", "qfailureflags", "qsidtype", "qprivs", "qtriggerinfo", "qpreferrednode",
        "qmanagedaccount", "qprotection", "quserservice", "enumdepend", "getdisplayname", "getkeyname", "sdshow", "showsid",
    };

    private void Bcdedit(GuardCall c)
    {
        var argv = c.Argv;
        Admin();
        Sensitive(c);
        string[] writes = ["set", "deletevalue", "delete", "create", "copy", "default", "displayorder", "bootsequence", "toolsdisplayorder",
            "timeout", "import", "createstore", "sysstore", "mirror", "bootems", "ems", "debug", "bootdebug", "dbgsettings", "emssettings",
            "hypervisorsettings", "event", "bootdebug"];
        if (Has(argv, "delete", "import", "createstore", "sysstore", "mirror", "default", "displayorder", "bootsequence")) { Block(StepReasons.Boot); return; }
        if (Has(argv, "store") && Has(argv, writes)) { Block(StepReasons.Boot); return; }
        if (Has(argv, "set", "deletevalue"))
        {
            var i = argv.FindIndex(a => a is not null && (a.Equals("/set", StringComparison.OrdinalIgnoreCase) || a.Equals("/deletevalue", StringComparison.OrdinalIgnoreCase)
                || a.Equals("-set", StringComparison.OrdinalIgnoreCase) || a.Equals("-deletevalue", StringComparison.OrdinalIgnoreCase)));
            var rest = i < 0 ? [] : argv.Skip(i + 1).ToList();
            var id = rest.FirstOrDefault() is { } first && first.StartsWith('{') ? first.ToLowerInvariant() : "{current}";
            var name = rest.FirstOrDefault() is { } f2 && f2.StartsWith('{') ? rest.ElementAtOrDefault(1) : rest.FirstOrDefault();
            string[] ids = ["{bootmgr}", "{current}", "{default}", "{fwbootmgr}", "{resumeloadersettings}"];
            string[] values = ["device", "osdevice", "path", "systemroot", "default", "displayorder", "bootsequence"];
            if (name is null || (ids.Contains(id) && values.Contains(name.ToLowerInvariant()))) Block(StepReasons.Boot);
            Tag(StepTags.Restart);
            return;
        }
        if (Has(argv, writes)) Tag(StepTags.Restart);
    }

    private void Dism(GuardCall c)
    {
        var argv = c.Argv;
        Admin();
        Sensitive(c);
        if (Has(argv, "apply-image", "set-edition", "apply-ffu", "apply-siloedpackage")) Block(StepReasons.ResetWindows);
        if (Has(argv, "resetbase")) Tag(StepTags.Irreversible);
        if (Has(argv, "add-driver", "remove-driver")) Tag(StepTags.Driver);
        if (Has(argv, "cleanup-image", "add-package", "remove-package", "enable-feature", "disable-feature", "add-capability",
                "remove-capability", "add-driver", "remove-driver", "restorehealth", "scanhealth", "startcomponentcleanup"))
            Tag(StepTags.Slow);
    }

    private void Cipher(GuardCall c)
    {
        var argv = c.Argv;
        Sensitive(c);
        if (Has(argv, "w")) Tag(StepTags.WipesFree, StepTags.Slow);
        if (Has(argv, "e") && argv.Any(a => a is not null && a.StartsWith("/s:", StringComparison.OrdinalIgnoreCase)))
            foreach (var a in argv.Where(a => a is not null && a.StartsWith("/s:", StringComparison.OrdinalIgnoreCase))) NativeTarget(a![3..], Use.Sweep);
    }

    private void Fsutil(GuardCall c)
    {
        var argv = c.Argv;
        var words = argv.Select(Lower).ToList();
        var area = words.FirstOrDefault();
        var verb = words.ElementAtOrDefault(1);
        if (area is "file" && verb is "setzerodata" or "seteof" or "setvaliddata" || area is "sparse" && verb is "setrange")
        {
            Sensitive(c);
            Tag(StepTags.Irreversible);
            var target = argv.Skip(2).FirstOrDefault(a => a is null || !a.Contains('='));
            NativeTarget(target, Use.Sweep);
        }
        if (area is "hardlink" || area is "reparsepoint" && verb is not "query") linksMade = true;
        if (area is "volume" or "repair" or "behavior" or "quota" or "resource" or "8dot3name" && verb is not ("query" or "list" or "diskfree")) Admin();
    }

    private void ManageBde(GuardCall c)
    {
        var argv = c.Argv;
        Admin();
        Sensitive(c);
        if (Has(argv, "forcerecovery", "fr")) Block(StepReasons.BitLockerRecovery);
        if (Has(argv, "protectors") && Has(argv, "delete", "d")) Block(StepReasons.BitLockerRecovery);
        if (Has(argv, "off")) Tag(StepTags.EncryptionOff, StepTags.Slow);
        if (Has(argv, "w", "wipefreespace")) Tag(StepTags.WipesFree, StepTags.Slow);
        if (Has(argv, "on")) Tag(StepTags.Slow);
    }

    private void Reg(GuardCall c)
    {
        var argv = c.Argv;
        var verb = Lower(argv.FirstOrDefault());
        if (verb is null) { Sensitive(c); return; }
        if (verb is "query" or "export" or "save" or "compare" or "/?" or "-?") return;
        Tag(StepTags.Registry);
        var key = argv.ElementAtOrDefault(1);
        if (key is null)
        {
            if (verb is "delete" or "unload" or "restore" or "load" && argv.Count > 1) Danger(StepReasons.TargetUnknown);
            return;
        }
        var p = paths.Normalize(key, null);
        if (p.Kind != GuardPathKind.Registry) return;
        if (verb == "add") { RegAddSecurity(argv, key); RegAddAutostart(argv, key); }
        if (StepGuardPaths.RegistryAdmin(p)) Admin();
        if (StepGuardPaths.RegistryNetwork(p)) Tag(StepTags.Network);
        var keyDelete = verb == "delete" && !Has(argv, "v", "va", "ve");
        if ((keyDelete || verb is "unload" or "restore" or "load") && StepGuardPaths.RegistryHit(p)) Raise(StepTier.BlockedByTarget, StepReasons.RegistryHive);
    }

    private void Pnputil(GuardCall c)
    {
        var argv = c.Argv;
        var first = Lower(argv.FirstOrDefault(a => a is not null && a.Length > 1 && a[0] is '/' or '-'));
        if (first is null) return;
        var verb = first.TrimStart('/', '-');
        if (verb.StartsWith("enum", StringComparison.Ordinal) || verb is "e" or "?" or "help") return;
        Admin();
        if (verb is "export-driver") return;
        Tag(StepTags.Driver);
        if (Has(argv, "reboot")) Tag(StepTags.RestartsNow, StepTags.Unsaved);
    }

    private void Netsh(GuardCall c)
    {
        var words = c.Argv.Select(a => Lower(a)?.TrimStart('-', '/')).ToList();
        NetshSecurity(words);
        string[] changes = ["set", "add", "delete", "del", "reset", "import", "install", "uninstall", "connect", "disconnect", "start",
            "stop", "flush", "renew", "exec", "restore", "load"];
        if (!words.Any(w => w is not null && changes.Contains(w)))
        {
            // A context or verb that is not constant could be any change (values such as file names do not matter).
            var firstUnknown = words.IndexOf(null);
            var read = words.FindIndex(w => w is "show" or "dump" or "export" or "help" or "?");
            if (firstUnknown >= 0 && (read < 0 || firstUnknown < read)) { Tag(StepTags.Network); Danger(StepReasons.TargetUnknown); }
            return;
        }
        Tag(StepTags.Network);
        var wlan = words.Contains("wlan");
        if (!(wlan && words.Any(w => w is "connect" or "disconnect"))) Admin();
        if (wlan && words.Any(w => w is "connect" or "disconnect" or "delete")) Tag(StepTags.Offline);
        var iface = words.Contains("interface") || words.Contains("int");
        for (var i = 0; i + 1 < words.Count; i++)
            if (words[i] == "set" && words[i + 1] == "interface") Tag(StepTags.Offline); // set interface … admin=disabled
        if (words.Any(w => w is "address" or "addresses") && words.Any(w => w is "set" or "delete" or "add")) Tag(StepTags.Offline);
        if (words.Contains("reset") && (words.Contains("winsock") || iface)) Tag(StepTags.Restart);
    }

    private void Robocopy(GuardCall c)
    {
        var argv = c.Argv;
        Sensitive(c);
        var plain = Plain(argv);
        if (Has(argv, "mir", "purge")) { Tag(StepTags.DeletesForGood); NativeTarget(plain.ElementAtOrDefault(1), Use.Delete, plain.Count < 2); }
        if (Has(argv, "mov", "move")) { Tag(StepTags.DeletesForGood); NativeTarget(plain.ElementAtOrDefault(0), Use.Delete, plain.Count < 1); }
    }

    private void Icacls(GuardCall c)
    {
        var argv = c.Argv;
        string[] modify = ["grant", "deny", "remove", "setowner", "reset", "setintegritylevel", "inheritance", "restore", "substitute"];
        if (!Has(argv, modify) && !argv.Any(a => a is null)) return;
        Sensitive(c);
        SweepValue(Plain(argv).FirstOrDefault(), argv.Count == 0);
    }

    private void SweepValue(string? value, bool missing = false)
    {
        if (missing) return;
        NativeTarget(value, Use.Sweep);
    }

    /// <summary>A native tool's target argument (null: not constant → Danger for destructive uses).</summary>
    private void NativeTarget(string? value, Use use, bool missing = false)
    {
        if (missing) return;
        if (value is null) { Unknown(use); return; }
        Target(value, use);
    }

    // ---- Other shells.


    /// <summary>Starts nested shells may reach (cmd lines, nested PowerShell, launched command lines): past it the text is not read.</summary>
    private int nested;

    private void Cmd(GuardCall c)
    {
        var argv = c.Argv;
        // /c, /k, /r, also glued to the line (/crd …): the rest is the command line.
        var i = argv.FindIndex(a => a is not null && a.Length >= 2 && a[0] == '/' && (a[1] is 'c' or 'C' or 'k' or 'K' or 'r' or 'R'));
        if (i < 0)
        {
            // cmd reading its commands from the pipeline ('rd /s /q C:\' | cmd): code on standard input (R2).
            if (c.Scope.Input.Present || argv.Any(a => a is null)) Block(StepReasons.RuntimeCode);
            return;
        }
        var glued = argv[i]!.Length > 2 ? argv[i]![2..] : null;
        var rest = (glued is null ? [] : new List<string?> { glued }).Concat(argv.Skip(i + 1)).ToList();
        if (rest.Count == 0) return;
        if (rest.Any(a => a is null))
        {
            // Text that is not a constant becomes code (R2, §21 review B7).
            Block(StepReasons.RuntimeCode);
            foreach (var a in rest) if (a is not null) TextScan(a);
            return;
        }
        // One argument: cmd /c "a b c" strips the outer quotes and runs the line. Several: PowerShell quotes each one with
        // spaces when it starts cmd, so keep those quotes for cmd to split the line the same way.
        CmdLine(rest.Count == 1 ? rest[0]! : string.Join(' ', rest.Select(a => a!.Contains(' ') && !a.Contains('"') ? "\"" + a + "\"" : a)));
    }

    /// <summary>A cmd.exe line: each command in it is assessed like a native command (cmd's own deletes included). A folder
    /// change in the line (cd, chdir, pushd, a drive letter) moves where later relative targets point (§21 review B5); the
    /// line's folder changes stay in the line.</summary>
    internal void CmdLine(string line)
    {
        if (++nested > 4) { nested--; Danger(StepReasons.NestedShell); return; }
        var saved = cwd;
        try
        {
            var expanded = ExpandPercent(line);
            if (expanded is null || Regex.IsMatch(line, "![^!]+!", RegexOptions.CultureInvariant))
            {
                Danger(StepReasons.TargetUnknown);
                TextScan(line);
                expanded ??= line;
            }
            foreach (var piece in StepGuardCmd.Commands(expanded))
            {
                var tokens = StepGuardCmd.Tokens(piece, out _);
                if (tokens.Count == 0) continue;
                if (tokens[0].StartsWith('<') || tokens[0].StartsWith('>')) continue;
                CmdPiece([.. tokens.Select(t => (string?)t)]);
            }
        }
        finally
        {
            cwd = saved;
            nested--;
        }
    }

    private static readonly Regex GluedSwitches = new(@"^(/[A-Za-z0-9?:]+)+$", RegexOptions.CultureInvariant);

    /// <summary><c>/s/q</c> → <c>/s</c>, <c>/q</c> (cmd reads switches glued together).</summary>
    private static IEnumerable<string?> Unglue(string? token) =>
        token is not null && token.Length > 2 && token[0] == '/' && token.IndexOf('/', 1) > 0 && GluedSwitches.IsMatch(token)
            ? token.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(x => (string?)("/" + x))
            : [token];

    /// <summary>One command of a cmd line, or what <c>start</c> and <c>call</c> run: name first, then its arguments.</summary>
    private void CmdPiece(List<string?> tokens)
    {
        var name = tokens[0];
        if (name is null) { Danger(StepReasons.CommandName); return; }
        name = name.TrimStart('@');
        // cmd ends a command's name at the first / (rd/s/q x, format/q D:): the rest are its switches (§21 review B1).
        var glued = new List<string?>();
        var slash = name.IndexOf('/');
        if (slash >= 0)
        {
            glued.AddRange(Unglue(name[slash..]));
            name = name[..slash];
        }
        var args = glued.Concat(tokens.Skip(1).SelectMany(Unglue))
            .Where(t => t is null || !(t.StartsWith('>') || t.StartsWith('<') || Regex.IsMatch(t, "^[0-9]>", RegexOptions.CultureInvariant))).ToList();
        var lower = name.ToLowerInvariant();
        // Folder changes: they move where later relative targets of the line point.
        if (lower is "cd" or "chdir" or "pushd")
        {
            var words = args.Where(a => a is null || !a.Equals("/d", StringComparison.OrdinalIgnoreCase)).ToList();
            if (words.Count == 0) return; // cd alone prints the folder
            if (words.Any(w => w is null)) { cwd = StepGuardPaths.UnknownFolder; return; }
            var target = string.Join(' ', words);
            var sameDrive = lower == "pushd" || args.Any(a => a?.Equals("/d", StringComparison.OrdinalIgnoreCase) == true)
                || !Regex.IsMatch(target, "^[A-Za-z]:", RegexOptions.CultureInvariant)
                || (cwd is { Length: >= 2 } here && here != StepGuardPaths.UnknownFolder && char.ToUpperInvariant(here[0]) == char.ToUpperInvariant(target[0]));
            cwd = sameDrive ? FolderOf(target, cwd) : StepGuardPaths.UnknownFolder;
            return;
        }
        if (lower == "popd" || DriveFunction.IsMatch(lower)) { cwd = StepGuardPaths.UnknownFolder; return; }
        if (lower == "if") { CmdIf(args); return; }
        if (lower == "for") { Danger(StepReasons.NestedShell); return; } // its body runs with values the guard cannot read
        var r = ResolveNativeName(name);
        if (r is null) { Danger(StepReasons.CommandName); return; }
        if (r.Value.ProgramFile) ProgramOnPath(r.Value.Path); // §21 final R: cmd looks a bare name up in the folder, then PATH
        else if (r.Value.Path is not null) RecordProgram(r.Value.Path);
        if (r.Value.Path is null && !StepGuardNativeTools.CmdBuiltins.Contains(r.Value.Key) && !StepGuardNativeTools.KnownAnywhere(r.Value.Key)
            && !BlockedNames.ContainsKey(r.Value.Key))
            Danger(StepReasons.CommandName); // R1: a bare name the guard cannot place
        Native(new GuardCall { Key = r.Value.Key, Argv = args, Scope = GuardScope.Top, Path = r.Value.Path });
    }

    /// <summary>cmd's <c>if [/i] [not] (exist x | defined x | errorlevel n | a==b | a op b) command</c>: the command is assessed.</summary>
    private void CmdIf(List<string?> args)
    {
        var k = 0;
        while (k < args.Count && args[k] is { } w && (w.Equals("/i", StringComparison.OrdinalIgnoreCase) || w.Equals("not", StringComparison.OrdinalIgnoreCase))) k++;
        if (k >= args.Count || args[k] is not { } test) { Danger(StepReasons.NestedShell); return; }
        var lower = test.ToLowerInvariant();
        if (lower is "exist" or "defined" or "errorlevel" or "cmdextversion") k += 2;
        else if (test.Contains("==", StringComparison.Ordinal)) k += 1;
        else if (Lower(args.ElementAtOrDefault(k + 1)) is "equ" or "neq" or "lss" or "leq" or "gtr" or "geq") k += 3;
        else if (Lower(args.ElementAtOrDefault(k + 1)) == "==") k += 3;
        else { Danger(StepReasons.NestedShell); return; }
        if (k < args.Count) CmdPiece([.. args.Skip(k)]);
    }

    /// <summary>A name in a cmd line (no PowerShell aliases there): the file's name without extension. A name with a folder
    /// or an extension is a file (cmd looks in the current folder first, so a bare <c>x.bat</c> is <c>.\x.bat</c>).</summary>
    private static (string Key, bool ProgramFile, string? Path)? ResolveNativeName(string name)
    {
        if (name.Length == 0) return null;
        var last = name[(name.LastIndexOf('\\') + 1)..];
        if (last.Length == 0) return null;
        var ext = Extension.Match(last);
        var bare = (ext.Success ? last[..^ext.Length] : last).ToLowerInvariant();
        var path = name.Contains('\\') || ext.Success ? name : null;
        var program = path is not null && !StepGuardNativeTools.Known(bare);
        return (bare, program, path);
    }

    private static readonly string[] EncodedSwitches = ["e", "ec", "en", "enc", "enco", "encod", "encode", "encoded", "encodedc", "encodedco",
        "encodedcom", "encodedcomm", "encodedcomma", "encodedcomman", "encodedcommand", "encodeda", "encodedarguments", "ea"];

    /// <summary>
    /// powershell / pwsh: encoded commands are Blocked; the constant text of <c>-Command</c> (or the first argument that is
    /// not a switch) is assessed by the same guard and the worse tier taken, never better than Danger (another shell);
    /// text that is not a constant, or code on standard input (<c>… | powershell -</c>), is Blocked (R2, §21 review B7).
    /// </summary>
    private void PowerShell(GuardCall c)
    {
        var argv = c.Argv;
        if (c.Ast?.Elements.Any(e => e is PsScriptBlock) == true) return; // powershell { … }: the block was walked
        if (c.Ast?.Elements.Any(e => e is PsVariable { Splatted: true }) == true) { Block(StepReasons.RuntimeCode); return; }
        for (var i = 0; i < argv.Count; i++)
        {
            var a = argv[i];
            if (a is null) { Block(StepReasons.RuntimeCode); foreach (var x in argv) if (x is not null) TextScan(x); return; }
            if (a == "-") { Block(StepReasons.RuntimeCode); return; }
            if (a.Length < 2 || a[0] is not ('-' or '/'))
            {
                // The first argument that is not a switch is the command text (as with -Command).
                NestedPowerShell(argv.Skip(i).ToList());
                return;
            }
            var body = a.TrimStart('-', '/').ToLowerInvariant();
            var colon = body.IndexOf(':');
            if (colon > 0) body = body[..colon];
            if (EncodedSwitches.Contains(body)) { Block(StepReasons.RuntimeCode); return; }
            if (body.Length > 0 && "command".StartsWith(body, StringComparison.Ordinal))
            {
                var rest = argv.Skip(i + 1).ToList();
                if (rest.Count == 0 || rest[0] == "-") { Block(StepReasons.RuntimeCode); return; }
                NestedPowerShell(rest);
                return;
            }
            if (body.Length > 0 && "file".StartsWith(body, StringComparison.Ordinal))
            {
                var file = argv.ElementAtOrDefault(i + 1);
                if (file == "-") { Block(StepReasons.RuntimeCode); return; }
                if (file is null) Danger(StepReasons.CommandName);
                Program(file);
                return;
            }
            if (body is "executionpolicy" or "ep" or "ex" or "exec" or "configurationname" or "inputformat" or "outputformat" or "of" or "if"
                or "windowstyle" or "w" or "psconsolefile" or "version" or "v" or "workingdirectory" or "wd")
                i++; // its value
        }
        if (c.Scope.Input.Present) Block(StepReasons.RuntimeCode); // commands piped in as text
    }

    /// <summary>The constant text of a nested PowerShell: read into commands and walked by this guard (in its own scope:
    /// folder changes stay inside); text it cannot read is Danger with its blocked names still found.</summary>
    private void NestedPowerShell(List<string?> words)
    {
        Danger(StepReasons.NestedShell);
        if (words.Any(w => w is null)) { Block(StepReasons.RuntimeCode); return; }
        var text = string.Join(' ', words);
        foreach (var w in words) TextScan(w!);
        if (++nested > 4) { nested--; return; }
        var saved = (cwd, netCwd);
        try
        {
            if (StepGuardNested.Read(text, name => envAllTainted || envTainted.Contains(name) ? null : paths.RunEnv(name)) is not { } statements) return;
            foreach (var st in statements) Facts(st, exempt: false);
            StepFacts();
            netCwd = cwd; // a new process starts at the current location
            foreach (var st in statements) Node(st, GuardScope.Top);
        }
        finally
        {
            (cwd, netCwd) = saved;
            nested--;
        }
    }
}