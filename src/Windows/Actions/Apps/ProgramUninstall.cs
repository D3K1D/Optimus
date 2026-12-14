using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OptimizationTool.Engine.Actions;
using OptimizationTool.Transport.Logging;
using OptimizationTool.Windows.Actions.Protection;
using OptimizationTool.Windows.Reliability;

namespace OptimizationTool.Windows.Actions.Apps;

// program.uninstall (contracts/m9-ai-powers.md §20.7, §20.11, §20.12 decisions (c) and (e)). Every touch of the PC goes
// through the seams below: the Uninstall registrations, the program file (its drive, links, the share-read handle, the hash
// and the signer) and the launch as the user. Tests use fakes only; no test starts a real uninstaller or any process.

/// <summary>The Uninstall registrations, read live (the installed-apps collector's reader). Read-only.</summary>
internal interface IUninstallEntries
{
    /// <summary>The registration <paramref name="keyName"/> in <paramref name="scope"/> (hklm64 | hklm32 | hkcu), or null when it is gone.</summary>
    RawUninstallEntry? Read(string scope, string keyName);
}

/// <summary>A Windows Installer product as Windows Installer itself knows it (S-17), never as a registration says.</summary>
internal sealed record MsiProduct(string? Name, string? Publisher);

/// <summary>
/// S-17: Windows Installer's own record of a product code. Read-only. A registration under the Uninstall keys can be
/// written by any program of the user's (HKCU), so its name may hide what <c>msiexec /x {code}</c> really removes.
/// </summary>
internal interface IMsiProducts
{
    /// <summary>The product <paramref name="productCode"/> as installed, or null when Windows Installer has no such product.</summary>
    MsiProduct? Find(string productCode);
}

/// <summary>A program file opened for reading with read sharing only: nobody can change, rename or delete it while it is held.</summary>
internal interface IPinnedFile : IDisposable
{
    string Path { get; }
    /// <summary>SHA-256 (lowercase hex) read through the held handle, or null when it can't be read (too large, an I/O error).</summary>
    string? Sha256();
}

/// <summary>The Authenticode result of a file: valid (with the leaf signer's name), none (unsigned) or invalid.</summary>
internal sealed record ProgramSignature(string Status, string? Signer);

/// <summary>What program.uninstall reads about the uninstaller's file. Read-only.</summary>
internal interface IProgramFiles
{
    /// <summary>The Windows folder (%SystemRoot%), full path without a trailing separator.</summary>
    string WindowsFolder { get; }
    /// <summary>Expands environment variables (ExpandEnvironmentStringsW); used only for a REG_EXPAND_SZ command.</summary>
    string Expand(string text);
    /// <summary>The path is on a fixed local drive (not network, removable, optical or RAM).</summary>
    bool IsFixedLocalDrive(string path);
    /// <summary>The file or any folder above it is a reparse point (a link, junction, mount point or cloud placeholder).</summary>
    bool HasReparsePoint(string path);
    /// <summary>The path names an existing regular file (not a folder, not a device).</summary>
    bool IsRegularFile(string path);
    /// <summary>Opens the file for reading with read sharing only (no write or delete sharing), or null when it can't.</summary>
    IPinnedFile? OpenPinned(string path);
    /// <summary>The file's Authenticode signature (offline).</summary>
    ProgramSignature Signature(string path);
}

/// <summary>A started uninstaller as Optimus sees it. There is deliberately no way to end it: Stop waiting never kills.</summary>
internal interface IUninstallerRun : IDisposable
{
    /// <summary>The started program, or a program it started, is still running (best effort; true when it can't tell).</summary>
    bool StillOpen();
}

/// <summary>Start result: started (with its run) | cancelled (the user said no at Windows' prompt) | failed (with the Win32 error).</summary>
internal sealed record UninstallerStart(string Status, int Error = 0, IUninstallerRun? Run = null);

/// <summary>
/// Starts the pinned program AS THE USER (ShellExecuteExW "open", never through the administrator helper, never "runas"):
/// when its manifest asks for administrator rights, Windows shows its own prompt. The file stays held by the caller until
/// this returns. The only process start of program.uninstall; tests use a fake.
/// </summary>
internal interface IUninstallLauncher
{
    UninstallerStart Start(IPinnedFile program, string arguments);
}

/// <summary>An uninstall command split into the program and its arguments (verbatim), or why it is refused.</summary>
internal sealed record UninstallCommand(string Program, string Arguments, bool Msi, string? ProductCode);

/// <summary>
/// The parser's answer: the command, or a refusal (one of <see cref="UninstallParser.Refusals"/>). UnderWindows: the command's
/// program is an absolute path inside the Windows folder (a Windows component's uninstaller: protected, not just refused).
/// </summary>
internal sealed record UninstallParse(UninstallCommand? Command, string? Refusal, bool UnderWindows = false);

/// <summary>
/// The m9 §20.12 parsing rules (the design note's (c)): a Windows Installer product is always our own
/// <c>%SystemRoot%\System32\msiexec.exe /x {code}</c> (the stored string and any quiet string are ignored); otherwise the
/// stored command, expanded only when it is REG_EXPAND_SZ, must name a plain .exe on a fixed local drive by an absolute,
/// normalised path: quoted, or unquoted when exactly one ".exe" prefix is an existing file. Refused: shells, script hosts
/// and the other listed programs by name, script and shortcut file types, anything that is not .exe, network, device and
/// relative paths, anything still holding '%', links anywhere in the path, and anything under the Windows folder.
/// </summary>
internal static class UninstallParser
{
    public const int MaxCommand = 2048;

    /// <summary>Every refusal the parser can give (all of them are the ineligible code <c>unsupported</c>).</summary>
    public static readonly IReadOnlyList<string> Refusals =
    [
        "no_command", "too_long", "control_chars", "unclosed_quote", "unexpanded", "network_path", "relative_path", "bad_path",
        "refused_extension", "not_exe", "refused_name", "under_windows", "not_fixed_drive", "link_in_path", "not_a_file", "no_program", "ambiguous",
    ];

    /// <summary>Programs never started as an uninstaller, by file name without ".exe" (case-insensitive).</summary>
    public static readonly IReadOnlyList<string> RefusedNames =
    [
        "cmd", "powershell", "pwsh", "powershell_ise", "wscript", "cscript", "mshta", "rundll32", "regsvr32", "msbuild", "conhost", "explorer",
        "sdbinst", "msiexec", "wmic", "schtasks", "reg", "regedit", "bash", "wsl", "certutil", "bitsadmin", "installutil", "regasm", "regsvcs",
        "forfiles", "pcalua", "hh", "control", "mmc", "start",
        // §21 review D6: the other interpreters and hosts that run a script or code handed to them.
        "python", "pythonw", "py", "pyw", "node", "java", "javaw", "perl", "wperl", "ruby", "rubyw",
    ];

    /// <summary>Script, shortcut and other non-program file types (refused with their own reason; anything else but .exe is not_exe).</summary>
    public static readonly IReadOnlyList<string> RefusedExtensions =
    [
        ".bat", ".cmd", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".ps1", ".psm1", ".lnk", ".url", ".hta", ".scr", ".com", ".pif", ".msi", ".msc", ".cpl", ".reg", ".inf",
    ];

    private static readonly Regex ProductCode = new(@"^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}$", RegexOptions.CultureInvariant);
    private static readonly Regex DrivePath = new(@"^[A-Za-z]:\\", RegexOptions.CultureInvariant);

    /// <summary>Our own Windows Installer command for a product code: msiexec.exe in System32 with "/x {code}".</summary>
    public static UninstallCommand Msi(string windowsFolder, string productCode) =>
        new(System.IO.Path.Combine(windowsFolder, "System32", "msiexec.exe"), "/x " + productCode.ToUpperInvariant(), true, productCode.ToUpperInvariant());

    public static UninstallParse Parse(RawUninstallEntry entry, IProgramFiles files)
    {
        var windows = files.WindowsFolder.TrimEnd('\\');
        // 1. A Windows Installer product: our own msiexec /x, whatever the stored string says (often /I, which only opens maintenance).
        if (entry.WindowsInstaller && ProductCode.IsMatch(entry.KeyName))
        {
            var msi = Msi(windows, entry.KeyName);
            return Plain(msi.Program, files, windows, msiexec: true) is { } refusal ? new(null, refusal) : new(msi, null);
        }

        var raw = entry.UninstallString;
        if (string.IsNullOrWhiteSpace(raw)) return new(null, "no_command");
        if (raw.Length > MaxCommand) return new(null, "too_long");
        // 2. Expansion only for REG_EXPAND_SZ.
        var command = (entry.UninstallExpand ? files.Expand(raw) : raw).Trim();
        if (command.Length == 0) return new(null, "no_command");
        if (command.Length > MaxCommand) return new(null, "too_long");
        if (command.Any(c => char.IsControl(c) && c != '\t')) return new(null, "control_chars");

        // 3. Program and arguments: a quoted first token, or the one existing ".exe" prefix.
        if (command[0] == '"')
        {
            var close = command.IndexOf('"', 1);
            if (close < 0) return new(null, "unclosed_quote");
            var path = command[1..close];
            var args = command[(close + 1)..].TrimStart(' ', '\t');
            var under = UnderWindows(path, windows);
            return Plain(path, files, windows) is { } refusal ? new(null, refusal, under) : new(new(path, args, false, null), null, under);
        }

        var candidates = new List<int>();
        for (var i = 4; i <= command.Length; i++)
            if (command[..i].EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && (i == command.Length || command[i] is ' ' or '\t')) candidates.Add(i);
        if (candidates.Count == 0)
        {
            // No ".exe" anywhere: say what the first token is (a script, a shortcut, a bare name, …).
            var first = command.Split([' ', '\t'], 2)[0];
            return new(null, Plain(first, files, windows) ?? "no_program", UnderWindows(first, windows));
        }
        var existing = new List<int>();
        string? firstRefusal = null;
        foreach (var end in candidates)
        {
            var refusal = Plain(command[..end], files, windows);
            if (refusal is null) existing.Add(end);
            else firstRefusal ??= refusal;
        }
        var underFirst = UnderWindows(command[..candidates[0]], windows);
        if (existing.Count > 1) return new(null, "ambiguous", underFirst);
        if (existing.Count == 0) return new(null, firstRefusal is "not_a_file" ? "no_program" : firstRefusal ?? "no_program", underFirst);
        var at = existing[0];
        return new(new(command[..at], command[at..].TrimStart(' ', '\t'), false, null), null, UnderWindows(command[..at], windows));
    }

    /// <summary>An absolute drive path inside the Windows folder (the command's own path, compared after normalisation).</summary>
    internal static bool UnderWindows(string path, string windows)
    {
        if (!DrivePath.IsMatch(path) || path.Contains('/')) return false;
        try
        {
            var full = System.IO.Path.GetFullPath(path);
            return full.StartsWith(windows + "\\", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    /// <summary>Null when <paramref name="path"/> is a plain local program file Optimus may start, else the refusal.</summary>
    private static string? Plain(string path, IProgramFiles files, string windows, bool msiexec = false)
    {
        if (path.Length == 0) return "no_program";
        if (path.Contains('%')) return "unexpanded";
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal) || path.StartsWith(@"\/", StringComparison.Ordinal)
            || path.StartsWith(@"/\", StringComparison.Ordinal)) return "network_path";
        if (path.Contains('/')) return "bad_path";
        if (!DrivePath.IsMatch(path)) return path.IndexOfAny(['\\', ':']) < 0 ? NameOrType(path) ?? "relative_path" : "relative_path";
        if (path.IndexOfAny(['"', '<', '>', '|', '?', '*']) >= 0 || path.IndexOf(':', 2) >= 0) return "bad_path";
        string full;
        try { full = System.IO.Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return "bad_path"; }
        // Only the normalised spelling: no "..", ".\", doubled separators, trailing dots or spaces.
        if (!string.Equals(full, path, StringComparison.Ordinal)) return "bad_path";
        if (NameOrType(full) is { } refused && !msiexec) return refused;
        if (!msiexec && full.StartsWith(windows + "\\", StringComparison.OrdinalIgnoreCase)) return "under_windows";
        if (!files.IsFixedLocalDrive(full)) return "not_fixed_drive";
        if (files.HasReparsePoint(full)) return "link_in_path";
        if (!files.IsRegularFile(full)) return "not_a_file";
        return null;
    }

    private static string? NameOrType(string path)
    {
        // The name first ("cmd" and "cmd.exe" alike), then the file type.
        var file = System.IO.Path.GetFileName(path).TrimEnd(' ', '.').ToLowerInvariant();
        var name = file.EndsWith(".exe", StringComparison.Ordinal) ? file[..^4] : file;
        if (RefusedNames.Contains(name)) return "refused_name";
        var ext = System.IO.Path.GetExtension(file);
        if (RefusedExtensions.Contains(ext)) return "refused_extension";
        return ext == ".exe" ? null : "not_exe";
    }
}

/// <summary>
/// program.uninstall {targetRef} (contracts/m9-ai-powers.md §20.7): starts one classic desktop program's own uninstaller as
/// the user, exactly once, and waits while the user clicks through it. The target is installed-apps evidence
/// (<c>apps.installed.*</c>, its local-only registration); the registration is read again live and the command parsed by
/// <see cref="UninstallParser"/>. The program file is pinned in the plan (path, signer, SHA-256) and, at the run, held open
/// with read sharing only from hashing until the process has started. No elevation by Optimus and never the helper: a
/// program that needs administrator rights gets Windows' own prompt. Flags runs_code and irreversible; no undo.
/// Verified only when the registration is gone (looked at every 2 seconds for up to 30 minutes), never because a process
/// ended; the uninstaller closed and the program still there is <c>completed</c> ("still installed"). Stop waiting (and the
/// 30 minutes) end the operation <c>indeterminate</c> / <c>not_confirmed</c> and never touch the uninstaller; Check again
/// (operation.recheck) reads the registration once more. Messages and receipts never name the program (the AI reads them);
/// the plan's target and rows do.
/// </summary>
internal sealed class ProgramUninstallHandler(IUninstallEntries entries, IProgramFiles files, IUninstallLauncher launcher,
    ISecurityProducts? products = null, TimeSpan? poll = null, TimeSpan? maxWait = null, TimeSpan? settle = null, TimeProvider? time = null,
    string? ownFolder = null, IMsiProducts? msiProducts = null) : IActionHandler
{
    public const string Id = "program.uninstall";
    public const string CollectorId = "win.apps.installed";
    public const string ManualUri = "ms-settings:appsfeatures";
    public const string NotConfirmed = "not_confirmed";
    /// <summary>
    /// The operation error's reason (m9 §20.7), under its code: not_started + not_opened (Optimus couldn't open the pinned file) |
    /// start_failed (Windows didn't start it; error.win32 when Windows gave a number); not_confirmed + stopped_waiting (Stop
    /// waiting) | wait_timed_out (the 30 minutes ran out).
    /// </summary>
    public const string NotOpened = "not_opened", StartFailed = "start_failed", StoppedWaiting = "stopped_waiting", WaitTimedOut = "wait_timed_out";
    /// <summary>The registration is looked at this often while the uninstaller is open.</summary>
    internal static readonly TimeSpan DefaultPoll = TimeSpan.FromSeconds(2);
    /// <summary>The longest wait for the user to finish the uninstaller (then: not confirmed, Check again).</summary>
    internal static readonly TimeSpan DefaultMaxWait = TimeSpan.FromMinutes(30);
    /// <summary>After the uninstaller and what it started have closed, the registration gets this long to disappear.</summary>
    internal static readonly TimeSpan DefaultSettle = TimeSpan.FromSeconds(6);

    private readonly TimeSpan _poll = poll ?? DefaultPoll, _maxWait = maxWait ?? DefaultMaxWait, _settle = settle ?? DefaultSettle;
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    private static readonly Regex Scope = new("^(hklm64|hklm32|hkcu)$", RegexOptions.CultureInvariant);
    private static readonly Regex Sha = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);

    public string ActionId => Id;
    public string Version => "1.0.0";
    public string Label => "Uninstall a program";
    public string Privilege => "none";
    public bool SupportsUndo => false;
    public string Kind => "provider";
    public string Group => "apps";
    public string What => "Opens a program's own uninstaller as you, as Windows Settings does; you follow its steps. To get the program back, install it again.";
    public IReadOnlyList<string> Flags => [ActionFlags.Irreversible, ActionFlags.RunsCode];
    public JsonObject? ParameterSchema => null;
    public bool TakesLease => false;
    public string? TargetKind => "installed program (from installed apps)";
    public bool WaitsForUser => true;

    /// <summary>S-35: Windows Installer's name is missing or isn't the registration's: refused as an uninstaller Optimus doesn't start.</summary>
    private static ActionResolution MsiNameRefused(string reason)
    {
        AppLog.Current.Warn($"uninstall: command refused reason={reason}", ErrorSites.UninstallCommandRefused);
        return ActionResolution.Ineligible("unsupported", UnsupportedMessage, ManualUri);
    }

    /// <summary>S-35: two program names read as the same: case, and runs of spaces or control characters, aside.</summary>
    internal static bool SameName(string? a, string? b)
    {
        static string N(string? s) => string.Join(' ', (s ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => new string([.. w.Where(ch => !char.IsControl(ch))])).Where(w => w.Length > 0));
        var x = N(a);
        return x.Length > 0 && string.Equals(x, N(b), StringComparison.OrdinalIgnoreCase);
    }

    public const string UnsupportedMessage = "Its uninstaller isn't a plain program Optimus can start. Uninstall it in Windows Settings.";

    public Task<ActionResolution> ResolveAsync(ActionRequest request, CancellationToken ct) => Task.Run(() => Resolve(request), ct);

    public Task<JsonObject> ReadTargetAsync(JsonObject target, CancellationToken ct) => Task.Run(() =>
    {
        var t = FromTarget(target) ?? throw new ArgumentException("Not a program target.", nameof(target));
        return State(entries.Read(t.Scope, t.KeyName) is not null);
    }, ct);

    public ActionRequest? UndoRequest(JsonObject target, JsonObject before) => null;

    internal ActionResolution Resolve(ActionRequest request)
    {
        if (request.ActionId != Id) return ActionResolution.Ineligible("wrong_action", "This request is for a different action.");
        if (request.Parameters is { Count: > 0 }) return ActionResolution.Ineligible("invalid_arguments", "This change takes no parameters.");
        if (request.Undo) return ActionResolution.Ineligible("not_supported", "Uninstalling can't be undone; install the program again.", ManualUri);

        // The registration: this handler's own plan target (the approval's recheck), or the local fields of installed-apps evidence.
        string scope, keyName;
        Pinned? pinned = null;
        if (request.Recheck)
        {
            if (request.Target is null || FromTarget(request.Target) is not { } t) return Unknown();
            (scope, keyName, pinned) = (t.Scope, t.KeyName, t.Pin);
        }
        else
        {
            var ev = request.Evidence;
            if (ev is null || ev.CollectorId != CollectorId || !ev.Subject.StartsWith("apps.installed.", StringComparison.Ordinal) || ev.Subject == "apps.installed.summary") return Unknown();
            if (Str(ev.Value["scope"]) is not { } s || !Scope.IsMatch(s)) return Unknown();
            if (ev.Value[AppsNormalizer.LocalField] is not JsonObject local || Str(local["keyName"]) is not { Length: > 0 and <= 255 } k || k.Any(char.IsControl) || k.Contains('\\')) return Unknown();
            (scope, keyName) = (s, k);
        }

        RawUninstallEntry? entry;
        try { entry = entries.Read(scope, keyName); }
        catch (Exception ex)
        {
            AppLog.Current.Warn($"uninstall: registration read failed reason=read_failed scope={scope} ex={ex.GetType().Name}", ErrorSites.UninstallReadFailed);
            return ActionResolution.Ineligible("read_failed", "Windows didn't list your programs.", ManualUri);
        }
        if (entry is null) return ActionResolution.Ineligible("not_found", "That program isn't installed any more. Check again.", ManualUri);

        var parse = UninstallParser.Parse(entry, files);
        var own = ownFolder is { Length: > 0 } of && (Under(entry.InstallLocation, of) || parse.Command is { } c0 && Under(c0.Program, of));
        if (own)
        {
            AppLog.Current.Warn("uninstall: protected reason=protected category=optimus", ErrorSites.UninstallProtected);
            return ActionResolution.Ineligible(Protection.Protection.ProtectedCode, "This is part of Optimus.", ManualUri) with { IneligibleCategory = "optimus" };
        }
        if (ProtectedTargets.Program(entry.DisplayName, entry.Publisher, entry.KeyName, entry.SystemComponent, entry.NoRemove, entry.HasParent, entry.ReleaseType,
                parse.UnderWindows, (products ?? NoSecurityProducts.Instance).Names()) is { } prot)
        {
            AppLog.Current.Warn($"uninstall: protected reason={prot.Code} category={ProtectedCategory(prot.Reason)} command={parse.Refusal ?? "ok"}", ErrorSites.UninstallProtected);
            return ActionResolution.Ineligible(Protection.Protection.ProtectedCode, prot.Reason, ManualUri) with { IneligibleCategory = ProtectedCategory(prot.Reason) };
        }
        // S-17: a Windows Installer uninstall removes what the product code names, whatever the registration calls it. Check it
        // is installed, and run the protection check on Windows Installer's own name and publisher too. S-35: Windows
        // Installer's name must be there and match the registration's, and it is the name the user is shown.
        string? msiName = null;
        if (msiProducts is not null && parse.Command is { Msi: true, ProductCode: { } productCode })
        {
            MsiProduct? product;
            try { product = msiProducts.Find(productCode); }
            catch (Exception ex)
            {
                AppLog.Current.Warn($"uninstall: Windows Installer read failed reason=read_failed ex={ex.GetType().Name}", ErrorSites.UninstallReadFailed);
                return ActionResolution.Ineligible("read_failed", "Windows didn't list your programs.", ManualUri);
            }
            if (product is null)
            {
                AppLog.Current.Warn("uninstall: refused reason=msi_not_installed", ErrorSites.UninstallCommandRefused);
                return ActionResolution.Ineligible("not_found", "That program isn't installed any more. Check again.", ManualUri);
            }
            if (string.IsNullOrWhiteSpace(product.Name))
                return MsiNameRefused("msi_name_empty");
            if (ProtectedTargets.Program(product.Name, product.Publisher, entry.KeyName,
                    securityProducts: (products ?? NoSecurityProducts.Instance).Names()) is { } msiProt)
            {
                AppLog.Current.Warn($"uninstall: protected reason={msiProt.Code} category={ProtectedCategory(msiProt.Reason)} source=msi", ErrorSites.UninstallProtected);
                return ActionResolution.Ineligible(Protection.Protection.ProtectedCode, msiProt.Reason, ManualUri) with { IneligibleCategory = ProtectedCategory(msiProt.Reason) };
            }
            if (!SameName(product.Name, entry.DisplayName))
                return MsiNameRefused("msi_name_mismatch");
            msiName = product.Name;
        }
        if (parse.Command is not { } command)
        {
            AppLog.Current.Warn($"uninstall: command refused reason={parse.Refusal ?? "none"} msi={(entry.WindowsInstaller ? "yes" : "no")} expand={(entry.UninstallExpand ? "yes" : "no")}",
                ErrorSites.UninstallCommandRefused);
            return ActionResolution.Ineligible("unsupported", UnsupportedMessage, ManualUri);
        }

        // The pin: hash through a read-shared handle, signer while it is held.
        string sha;
        ProgramSignature signature;
        using (var file = files.OpenPinned(command.Program))
        {
            if (file is null || file.Sha256() is not { } h || !Sha.IsMatch(h))
            {
                AppLog.Current.Warn($"uninstall: uninstaller unreadable reason=read_failed opened={(file is null ? "no" : "yes")}", ErrorSites.UninstallReadFailed);
                return ActionResolution.Ineligible("read_failed", "Optimus couldn't read the uninstaller.", ManualUri);
            }
            sha = h;
            signature = files.Signature(command.Program);
        }
        var pin = new Pinned(command.Program, command.Arguments, Clean(signature.Signer, 120), SignatureStatus(signature.Status), sha, command.Msi, command.ProductCode);
        if (pinned is not null && pinned != pin)
        {
            AppLog.Current.Warn($"uninstall: pin mismatch at recheck reason=changed_since {PinDiff(pinned, pin)}", ErrorSites.UninstallPinMismatch);
            return ActionResolution.Ineligible("changed_since", "The uninstaller changed since the preview. Preview again.", ManualUri);
        }

        var label = Clean(msiName ?? entry.DisplayName, 100) ?? keyName;
        var publisher = Clean(entry.Publisher, 80);
        var version = Clean(entry.Version, 40);
        long? bytes = entry.EstimatedSizeKb is { } kb ? kb * 1024L : null;
        var context = new List<KeyValuePair<string, string>>();
        if (publisher is not null) context.Add(new("Maker", publisher));
        if (version is not null) context.Add(new("Version", version));
        if (bytes is { } b) context.Add(new("Size", AppsNormalizer.Size(b)));
        return new ActionResolution(
            Eligible: true,
            Target: new JsonObject
            {
                ["type"] = "program", ["id"] = $"{scope}\\{keyName}", ["scope"] = scope, ["keyName"] = keyName, ["label"] = label,
                ["publisher"] = publisher, ["version"] = version, ["sizeBytes"] = bytes,
                ["program"] = new JsonObject
                {
                    ["path"] = pin.Path, ["arguments"] = pin.Arguments, ["signer"] = pin.Signer, ["signature"] = pin.Signature, ["sha256"] = pin.Sha256,
                    ["msi"] = pin.Msi, ["productCode"] = pin.ProductCode,
                },
            },
            Before: State(true), After: State(false),
            Rows: [new PlanRow("Program", label, "Uninstalled")],
            Context: context,
            Tradeoffs: [],
            UndoConditions: null,
            Resources: ["uninstall:program", $"appreg:{scope}\\{keyName.ToLowerInvariant()}"]);
    }

    public Task<ActionOutcome> ExecuteAsync(ActionExecution execution, IProgress<string>? progress, CancellationToken ct) => ExecuteCoreAsync(execution, progress, ct);

    internal async Task<ActionOutcome> ExecuteCoreAsync(ActionExecution ex, IProgress<string>? progress, CancellationToken ct)
    {
        if (FromTarget(ex.Target) is not { } t) return new ActionOutcome("failed", new JsonObject(), "Nothing was started.", "invalid_arguments");
        var pin = t.Pin;
        UninstallerStart start;
        // Held with read sharing only from the hash until the process has started (§20.12): the file can't be swapped in between.
        string? threw = null;
        using (var file = files.OpenPinned(pin.Path))
        {
            if (file is null)
            {
                AppLog.Current.Warn("uninstall: not started reason=not_started cause=not_opened", ErrorSites.UninstallNotStarted);
                return NotStarted("not_started", "Optimus couldn't open the uninstaller. Nothing was started.") with { Reason = NotOpened };
            }
            if (file.Sha256() != pin.Sha256)
            {
                AppLog.Current.Warn("uninstall: pin mismatch at start reason=changed_since part=sha256", ErrorSites.UninstallPinMismatch);
                return NotStarted("changed_since", "The uninstaller changed since it was approved. Nothing was started.");
            }
            var signature = files.Signature(pin.Path);
            if (Clean(signature.Signer, 120) != pin.Signer || SignatureStatus(signature.Status) != pin.Signature)
            {
                AppLog.Current.Warn($"uninstall: pin mismatch at start reason=changed_since part=signature signature={SignatureStatus(signature.Status)} was={SignatureStatus(pin.Signature)}",
                    ErrorSites.UninstallPinMismatch);
                return NotStarted("changed_since", "The uninstaller changed since it was approved. Nothing was started.");
            }
            if (ct.IsCancellationRequested)
            {
                AppLog.Current.Warn("uninstall: not started reason=cancelled", ErrorSites.UninstallNotStarted);
                return NotStarted("cancelled", "Stopped before it started. Nothing was started.");
            }
            try { start = launcher.Start(file, pin.Arguments); }
            catch (System.ComponentModel.Win32Exception e)
            {
                threw = e.GetType().Name;
                start = new UninstallerStart("failed", e.NativeErrorCode);
            }
            catch (Exception e)
            {
                threw = e.GetType().Name;
                start = new UninstallerStart("failed", e.HResult);
            }
        }
        // A No at Windows' prompt comes back as ERROR_CANCELLED (1223), however the launcher reports it.
        if (start.Status == "cancelled" || start.Error is ErrorCancelled or HResultCancelled)
        {
            // Which way the No came back: the launcher's own cancelled, its failed start with 1223, or an exception carrying it.
            var from = threw is not null ? "exception" : start.Status == "cancelled" ? "cancelled" : "failed_start";
            AppLog.Current.Warn($"uninstall: not started reason=uac_cancelled win32={start.Error} from={from}{(threw is null ? "" : " ex=" + threw)}", ErrorSites.UninstallNotStarted);
            return NotStarted("uac_cancelled", "Windows' prompt was cancelled. Nothing was started.");
        }
        if (start.Status != "started")
        {
            AppLog.Current.Warn($"uninstall: not started reason=not_started status={start.Status} win32={start.Error}{(threw is null ? "" : " ex=" + threw)}",
                ErrorSites.UninstallNotStarted);
            return NotStarted("not_started", "The uninstaller couldn't start. Nothing was changed.", start.Error == 0 ? null : $"Win32 error {start.Error}")
                with { Reason = StartFailed, Win32 = start.Error == 0 ? null : start.Error };
        }

        using var run = start.Run;
        progress?.Report("Waiting for the uninstaller");
        var began = _time.GetUtcNow();
        DateTimeOffset? closedAt = null;
        while (true)
        {
            var present = Present(t);
            if (present == false)
            {
                AppLog.Current.Info($"uninstall: done result=uninstalled ms={Ms(_time.GetUtcNow() - began)}", ErrorSites.UninstallEnded);
                return Gone();
            }
            if (ct.IsCancellationRequested)
            {
                AppLog.Current.Warn($"uninstall: stopped waiting reason={NotConfirmed} cause=stop ms={Ms(_time.GetUtcNow() - began)}", ErrorSites.UninstallNotConfirmed);
                return Unconfirmed("Optimus stopped waiting; the uninstaller was left open.") with { Reason = StoppedWaiting };
            }
            var now = _time.GetUtcNow();
            if (now - began >= _maxWait)
            {
                AppLog.Current.Warn($"uninstall: stopped waiting reason={NotConfirmed} cause=max_wait ms={Ms(now - began)}", ErrorSites.UninstallNotConfirmed);
                return Unconfirmed("Optimus stopped waiting after 30 minutes; the uninstaller was left open.") with { Reason = WaitTimedOut };
            }
            var open = true;
            try { open = run?.StillOpen() ?? true; }
            catch (Exception) { open = true; }
            if (open) closedAt = null;
            else
            {
                closedAt ??= now;
                if (present == true && now - closedAt.Value >= _settle)
                {
                    AppLog.Current.Warn($"uninstall: still installed after the uninstaller closed reason=still_installed ms={Ms(now - began)} settleMs={Ms(now - closedAt.Value)}",
                        ErrorSites.UninstallStillInstalled);
                    return StillInstalled();
                }
            }
            try { await Task.Delay(_poll, _time, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { /* Stop waiting: one last look, then not confirmed */ }
        }
    }

    /// <summary>ERROR_CANCELLED, and the same as an HRESULT: the user said No at Windows' prompt.</summary>
    internal const int ErrorCancelled = 1223, HResultCancelled = unchecked((int)0x800704C7);

    /// <summary>true = the registration is there, false = gone, null = it couldn't be read just now.</summary>
    private bool? Present(Target t)
    {
        try { return entries.Read(t.Scope, t.KeyName) is not null; }
        catch (Exception ex)
        {
            AppLog.Current.Warn($"uninstall: registration read failed while waiting reason={ex.GetType().Name} scope={t.Scope}", ErrorSites.UninstallPollRead);
            return null;
        }
    }

    // ---------------------------------------------------------------- developer log (codes and counts only: never a name, path or command)

    private static string Ms(TimeSpan t) => ((long)t.TotalMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Which parts of the pin differ (names only: never the values).</summary>
    private static string PinDiff(Pinned was, Pinned now)
    {
        var parts = new List<string>();
        if (!string.Equals(was.Path, now.Path, StringComparison.Ordinal)) parts.Add("path");
        if (!string.Equals(was.Arguments, now.Arguments, StringComparison.Ordinal)) parts.Add("arguments");
        if (was.Signer != now.Signer || was.Signature != now.Signature) parts.Add("signature");
        if (was.Sha256 != now.Sha256) parts.Add("sha256");
        if (was.Msi != now.Msi || was.ProductCode != now.ProductCode) parts.Add("msi");
        return "parts=" + (parts.Count == 0 ? "none" : string.Join(',', parts));
    }

    /// <summary>A protected program's category, as a code (the reason sentences are fixed; never the program's own name).</summary>
    internal static string ProtectedCategory(string reason) => reason switch
    {
        "Optimus can't tell what this program is." => "no_name",
        "This is part of Optimus." => "optimus",
        "Windows marks this as part of the system." => "system_component",
        "This is an update, not a program." => "update",
        "This is part of Windows." => "windows",
        "Its uninstaller is part of Windows." => "windows_uninstaller",
        "Other programs need this; Optimus never removes shared runtimes." => "runtime",
        "This belongs to security, backup or device-management software." => "security_backup_management",
        "This belongs to security software registered with Windows Security Center." => "security_center",
        "This belongs to device-management software." => "management",
        _ when reason.Contains("driver", StringComparison.Ordinal) => "driver",
        _ when reason.Contains("hardware", StringComparison.Ordinal) => "hardware",
        _ => "other",
    };

    /// <summary>Check again (operation.recheck): gone → verified ("uninstalled"), still there → completed ("still installed").</summary>
    public ActionOutcome RecheckOutcome(JsonObject live, bool changed) => changed ? Gone() : StillInstalled();

    private static ActionOutcome Gone() =>
        new("verified", new JsonObject { ["installed"] = false, ["result"] = "uninstalled" },
            "The program is no longer in Windows' list of installed programs: it is uninstalled. To get it back, install it again.");

    internal static ActionOutcome StillInstalled() =>
        new("completed", new JsonObject { ["installed"] = true, ["result"] = "still_installed" }, "The uninstaller closed, but the program is still installed.");

    internal static ActionOutcome Unconfirmed(string message) =>
        new("indeterminate", new JsonObject { ["installed"] = true, ["result"] = NotConfirmed }, "Not confirmed: Optimus stopped waiting. Check again reads whether the program is gone.", NotConfirmed, message);

    private static ActionOutcome NotStarted(string code, string message, string? detail = null) =>
        new("failed", new JsonObject { ["installed"] = true, ["result"] = "not_started" }, message, code, detail ?? message);

    private static JsonObject State(bool installed) => new() { ["installed"] = installed };

    // ---------------------------------------------------------------- target

    internal sealed record Pinned(string Path, string Arguments, string? Signer, string Signature, string Sha256, bool Msi, string? ProductCode);
    internal sealed record Target(string Scope, string KeyName, Pinned Pin);

    internal static Target? FromTarget(JsonObject t)
    {
        if (Str(t["type"]) != "program" || Str(t["scope"]) is not { } scope || !Scope.IsMatch(scope)) return null;
        if (Str(t["keyName"]) is not { Length: > 0 and <= 255 } key || key.Any(char.IsControl) || key.Contains('\\')) return null;
        if (Str(t["id"]) != $"{scope}\\{key}" || t["program"] is not JsonObject p) return null;
        if (Str(p["path"]) is not { Length: > 3 and <= 1024 } path || Str(p["arguments"]) is not { Length: <= UninstallParser.MaxCommand } args) return null;
        if (Str(p["sha256"]) is not { } sha || !Sha.IsMatch(sha) || Str(p["signature"]) is not { } signature || signature is not ("valid" or "none" or "invalid")) return null;
        if (p["msi"] is not JsonValue mv || !mv.TryGetValue<bool>(out var msi)) return null;
        return new(scope, key, new Pinned(path, args, Str(p["signer"]), signature, sha, msi, Str(p["productCode"])));
    }

    private static string SignatureStatus(string status) => status switch { "valid" => "valid", "invalid" => "invalid", _ => "none" };

    private static bool Under(string? path, string folder)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var full = System.IO.Path.GetFullPath(path.Trim().Trim('"')).TrimEnd('\\');
            var root = System.IO.Path.GetFullPath(folder).TrimEnd('\\');
            return full.Equals(root, StringComparison.OrdinalIgnoreCase) || full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    private static string? Clean(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return t.Length == 0 ? null : t.Length > max ? t[..max] : t;
    }

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static ActionResolution Unknown() =>
        ActionResolution.Ineligible(ActionService.UnknownTarget, "Optimus can't match that target to one installed program.");
}
