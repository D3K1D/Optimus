using System.Text.Json.Nodes;
using OptimizationTool.Engine.Actions;
using OptimizationTool.Windows.Actions.Apps;
using OptimizationTool.Windows.Actions.Protection;
using OptimizationTool.Windows.Reliability;
using OptimizationTool.Windows.Tests.Actions.Protection;

namespace OptimizationTool.Windows.Tests.Actions.Apps;

/// <summary>In-memory Uninstall registrations. Reads only.</summary>
internal sealed class FakeUninstallEntries : IUninstallEntries
{
    public readonly Dictionary<string, RawUninstallEntry> Entries = new(StringComparer.OrdinalIgnoreCase);
    public int Reads;
    /// <summary>Called on every read (e.g. to remove the entry after a few polls, or to throw).</summary>
    public Action<int>? OnRead;
    public void Add(RawUninstallEntry e) => Entries[e.Scope + "\\" + e.KeyName] = e;
    public void Remove(string scope, string key) => Entries.Remove(scope + "\\" + key);
    public RawUninstallEntry? Read(string scope, string keyName)
    {
        var n = ++Reads;
        OnRead?.Invoke(n);
        return Entries.TryGetValue(scope + "\\" + keyName, out var e) ? e : null;
    }
}

/// <summary>A fake file system for the uninstaller's file: which files exist, which drives are fixed, which folders are links, contents and signers.</summary>
internal sealed class FakeProgramFiles : IProgramFiles
{
    public readonly List<string> Log = [];
    public readonly HashSet<string> Files = new(StringComparer.OrdinalIgnoreCase);
    public readonly HashSet<char> FixedDrives = ['C'];
    public readonly HashSet<string> Links = new(StringComparer.OrdinalIgnoreCase);
    public readonly Dictionary<string, string> Hashes = new(StringComparer.OrdinalIgnoreCase);
    public readonly Dictionary<string, ProgramSignature> Signers = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<FakePinned> Opened = [];
    public string WindowsFolder => @"C:\Windows";

    public string Expand(string text) => text
        .Replace("%ProgramFiles%", @"C:\Program Files", StringComparison.OrdinalIgnoreCase)
        .Replace("%SystemRoot%", @"C:\Windows", StringComparison.OrdinalIgnoreCase)
        .Replace("%windir%", @"C:\Windows", StringComparison.OrdinalIgnoreCase)
        .Replace("%LOCALAPPDATA%", @"C:\Users\jamie\AppData\Local", StringComparison.OrdinalIgnoreCase);

    public bool IsFixedLocalDrive(string path) => FixedDrives.Contains(char.ToUpperInvariant(path[0]));
    public bool HasReparsePoint(string path) => Links.Any(l => path.StartsWith(l + "\\", StringComparison.OrdinalIgnoreCase) || path.Equals(l, StringComparison.OrdinalIgnoreCase));
    public bool IsRegularFile(string path) => Files.Contains(path);

    public IPinnedFile? OpenPinned(string path)
    {
        if (!Files.Contains(path)) return null;
        Log.Add("open " + path);
        var f = new FakePinned(path, this);
        Opened.Add(f);
        return f;
    }

    public ProgramSignature Signature(string path)
    {
        Log.Add("signature");
        return Signers.TryGetValue(path, out var s) ? s : new ProgramSignature("valid", "Contoso Ltd");
    }

    public string HashOf(string path) => Hashes.TryGetValue(path, out var h) ? h : new string('a', 64);
}

internal sealed class FakePinned(string path, FakeProgramFiles owner) : IPinnedFile
{
    public bool Disposed;
    public string Path => path;
    public string? Sha256() { owner.Log.Add("hash"); return Disposed ? null : owner.HashOf(path); }
    public void Dispose() { if (!Disposed) owner.Log.Add("release"); Disposed = true; }
}

/// <summary>A started uninstaller that never runs anything: Open says whether it "still runs". It has no way to be ended.</summary>
internal sealed class FakeRun : IUninstallerRun
{
    public volatile bool Open = true;
    public bool Disposed;
    public int Polls;
    public bool StillOpen() { Polls++; return Open; }
    public void Dispose() => Disposed = true;
}

/// <summary>Records each start (path, arguments, whether the pinned file was still held) and starts nothing.</summary>
internal sealed class FakeLauncher(FakeProgramFiles files) : IUninstallLauncher
{
    public readonly List<(string Path, string Args, bool Held)> Starts = [];
    public UninstallerStart Next = new("started");
    /// <summary>Thrown by the next start instead of a result (a launcher that reports a refusal as an exception).</summary>
    public Exception? Throw;
    public FakeRun Run = new();
    public UninstallerStart Start(IPinnedFile program, string arguments)
    {
        files.Log.Add("start");
        Starts.Add((program.Path, arguments, program is FakePinned { Disposed: false }));
        if (Throw is { } e) throw e;
        return Next.Status == "started" ? Next with { Run = Run } : Next;
    }
}

public class ProgramUninstallHandlerTests
{
    private const string Studio = @"C:\Program Files\Contoso\unins000.exe";
    private const string Msiexec = @"C:\Windows\System32\msiexec.exe";
    private const string Guid = "{0E2B1A90-1C3D-4F5E-9A8B-7C6D5E4F3A2B}";

    private static FakeProgramFiles Files()
    {
        var f = new FakeProgramFiles();
        foreach (var p in new[]
        {
            Studio, @"C:\Program Files\Contoso Two\uninst.exe", @"C:\Users\jamie\AppData\Local\Contoso\Update.exe", @"C:\Program Files\A.exe",
            @"C:\Program Files\A.exe B\un.exe", @"D:\Games\Contoso\uninstall.exe", @"C:\Linked\Contoso\unins.exe", Msiexec, @"C:\Windows\system32\sdbinst.exe",
            @"C:\Windows\System32\cmd.exe", @"C:\Program Files\Contoso\remove.bat", @"C:\Program Files\Contoso\setup.msi", @"C:\Windows\Contoso\un.exe",
        }) f.Files.Add(p);
        f.Links.Add(@"C:\Linked");
        return f;
    }

    private static RawUninstallEntry Entry(string? command, bool expand = false, string key = "Contoso Studio", bool msi = false, string name = "Contoso Studio",
        string? publisher = "Contoso Ltd", bool system = false, bool noRemove = false, string scope = "hklm64") =>
        new(scope, key, name, publisher, "4.2.1", 2048, system, false, null, command, expand, @"C:\Program Files\Contoso", msi, noRemove);

    // ---------------------------------------------------------------- the collector's local-only fields

    [Fact]
    public void The_collector_keeps_the_command_folder_and_product_code_as_local_only_fields()
    {
        var raw = new RawApps([
            Entry("\"" + Studio + "\" /LOG"),
            new("hklm32", Guid, "Fabrikam Reader", "Fabrikam", "2.0", null, false, false, null, "MsiExec.exe /I" + Guid, false, null, true, false),
        ], [], new Dictionary<string, string> { ["hklm64"] = "ok", ["hklm32"] = "ok", ["hkcu"] = "ok", ["packages"] = "ok" });
        var facts = AppsNormalizer.Normalize(raw).Facts.Where(f => f.Subject.StartsWith("apps.installed.", StringComparison.Ordinal) && f.Subject != "apps.installed.summary").ToList();
        var studio = facts.Single(f => f.Value["name"]!.GetValue<string>() == "Contoso Studio");
        Assert.Equal("""{"keyName":"Contoso Studio","command":"\u0022C:\\Program Files\\Contoso\\unins000.exe\u0022 /LOG","expand":false,"installFolder":"C:\\Program Files\\Contoso","productCode":null,"windowsInstaller":false,"noRemove":false}""",
            studio.Value[AppsNormalizer.LocalField]!.ToJsonString());
        Assert.Equal("public", studio.Sensitivity);                       // declared: the paths never leave, so the item still reaches the AI
        var reader = facts.Single(f => f.Value["name"]!.GetValue<string>() == "Fabrikam Reader");
        Assert.Equal(Guid, reader.Value[AppsNormalizer.LocalField]!["productCode"]!.GetValue<string>());
        Assert.Equal("uninstall", AppsNormalizer.LocalField);
    }

    // ---------------------------------------------------------------- the parsing table

    /// <summary>Every form accepted or refused (m9 §20.12 decision (c)). program null = refused with <paramref name="refusal"/>.</summary>
    [Theory]
    // accepted: quoted, quoted with no space before the arguments, unquoted (the one existing .exe prefix), REG_EXPAND_SZ expanded
    [InlineData("\"C:\\Program Files\\Contoso\\unins000.exe\" /LOG", false, Studio, "/LOG", null)]
    [InlineData("\"C:\\Program Files\\Contoso\\unins000.exe\"", false, Studio, "", null)]
    [InlineData("\"C:\\Program Files\\Contoso\\unins000.exe\"/S", false, Studio, "/S", null)]
    [InlineData("C:\\Program Files\\Contoso Two\\uninst.exe /remove x", false, "C:\\Program Files\\Contoso Two\\uninst.exe", "/remove x", null)]
    [InlineData("%LOCALAPPDATA%\\Contoso\\Update.exe --uninstall", true, "C:\\Users\\jamie\\AppData\\Local\\Contoso\\Update.exe", "--uninstall", null)]
    [InlineData("\"%ProgramFiles%\\Contoso\\unins000.exe\" /x", true, Studio, "/x", null)]
    [InlineData("\"C:\\Program Files\\A.exe B\\un.exe\" /x", false, "C:\\Program Files\\A.exe B\\un.exe", "/x", null)]
    // refused: expansion only for REG_EXPAND_SZ
    [InlineData("%LOCALAPPDATA%\\Contoso\\Update.exe --uninstall", false, null, null, "unexpanded")]
    [InlineData("\"%UNKNOWNVAR%\\Contoso\\unins000.exe\"", true, null, null, "unexpanded")]
    // refused: two existing readings of an unquoted path, none, a missing file
    [InlineData("C:\\Program Files\\A.exe B\\un.exe /x", false, null, null, "ambiguous")]
    [InlineData("C:\\Program Files\\Nothing Here\\un.exe /x", false, null, null, "no_program")]
    [InlineData("\"C:\\Program Files\\Contoso\\gone.exe\"", false, null, null, "not_a_file")]
    // refused: shells, script hosts and the other listed programs, by name (with or without a path or .exe)
    [InlineData("RunDll32.EXE C:\\Windows\\x.dll,Uninstall", false, null, null, "refused_name")]
    [InlineData("rundll32 x.dll,Uninstall", false, null, null, "refused_name")]
    [InlineData("cmd /c del x", false, null, null, "refused_name")]
    [InlineData("C:\\Windows\\System32\\cmd.exe /c x", false, null, null, "refused_name")]
    [InlineData("powershell.exe -File x.ps1", false, null, null, "refused_name")]
    [InlineData("pwsh -c x", false, null, null, "refused_name")]
    [InlineData("wscript.exe \"C:\\x.vbs\"", false, null, null, "refused_name")]
    [InlineData("cscript x.js", false, null, null, "refused_name")]
    [InlineData("mshta.exe x.hta", false, null, null, "refused_name")]
    [InlineData("MsiExec.exe /X{0E2B1A90-1C3D-4F5E-9A8B-7C6D5E4F3A2B}", false, null, null, "refused_name")]
    [InlineData("%windir%\\system32\\sdbinst.exe -u \"C:\\x.sdb\"", true, null, null, "refused_name")]
    // §21 review D6: the other interpreters and hosts
    [InlineData("python.exe x.py", false, null, null, "refused_name")]
    [InlineData("\"C:\\Program Files\\Python312\\pythonw.exe\" -c x", false, null, null, "refused_name")]
    [InlineData("py -3 x.py", false, null, null, "refused_name")]
    [InlineData("node x.js", false, null, null, "refused_name")]
    [InlineData("\"C:\\Program Files\\Java\\bin\\javaw.exe\" -jar x.jar", false, null, null, "refused_name")]
    [InlineData("java -jar x.jar", false, null, null, "refused_name")]
    [InlineData("perl x.pl", false, null, null, "refused_name")]
    [InlineData("ruby x.rb", false, null, null, "refused_name")]
    [InlineData("hh.exe x.chm", false, null, null, "refused_name")]
    [InlineData("forfiles /c x", false, null, null, "refused_name")]
    [InlineData("regsvr32 /u /s x.dll", false, null, null, "refused_name")]
    // refused: script, shortcut and installer file types, and anything that is not .exe
    [InlineData("\"C:\\Program Files\\Contoso\\remove.bat\"", false, null, null, "refused_extension")]
    [InlineData("\"C:\\Program Files\\Contoso\\setup.msi\"", false, null, null, "refused_extension")]
    [InlineData("\"C:\\Program Files\\Contoso\\x.ps1\"", false, null, null, "refused_extension")]
    [InlineData("\"C:\\Program Files\\Contoso\\x.lnk\"", false, null, null, "refused_extension")]
    [InlineData("\"C:\\Program Files\\Contoso\\x.vbs\"", false, null, null, "refused_extension")]
    [InlineData("\"C:\\Program Files\\Contoso\\x.cmd\"", false, null, null, "refused_extension")]
    [InlineData("\"C:\\Program Files\\Contoso\\unins000.dll\"", false, null, null, "not_exe")]
    // refused: network, device, relative and unnormalised paths
    [InlineData("\"\\\\server\\share\\un.exe\" /x", false, null, null, "network_path")]
    [InlineData("\\\\server\\share\\un.exe /x", false, null, null, "network_path")]
    [InlineData("\"\\\\?\\C:\\Program Files\\Contoso\\unins000.exe\"", false, null, null, "network_path")]
    [InlineData("\"//server/share/un.exe\"", false, null, null, "network_path")]
    [InlineData("uninst.exe /S", false, null, null, "relative_path")]
    [InlineData("\"Contoso\\unins000.exe\"", false, null, null, "relative_path")]
    [InlineData("\"C:Contoso\\unins000.exe\"", false, null, null, "relative_path")]
    [InlineData("\"C:/Program Files/Contoso/unins000.exe\"", false, null, null, "bad_path")]
    [InlineData("\"C:\\Program Files\\..\\Program Files\\Contoso\\unins000.exe\"", false, null, null, "bad_path")]
    [InlineData("\"C:\\Program Files\\Contoso\\unins000.exe:evil.exe\"", false, null, null, "bad_path")]
    // refused: not a fixed local drive, a link in the path, anything under the Windows folder
    [InlineData("\"D:\\Games\\Contoso\\uninstall.exe\"", false, null, null, "not_fixed_drive")]
    [InlineData("\"C:\\Linked\\Contoso\\unins.exe\"", false, null, null, "link_in_path")]
    [InlineData("\"C:\\Windows\\Contoso\\un.exe\"", false, null, null, "under_windows")]
    // refused: malformed commands
    [InlineData("\"C:\\Program Files\\Contoso\\unins000.exe /x", false, null, null, "unclosed_quote")]
    [InlineData("", false, null, null, "no_command")]
    [InlineData("   ", false, null, null, "no_command")]
    [InlineData("\"C:\\Program Files\\Contoso\\unins000.exe\" \u0007", false, null, null, "control_chars")]
    public void Parsing_table(string command, bool expand, string? program, string? args, string? refusal)
    {
        var parse = UninstallParser.Parse(Entry(command, expand), Files());
        Assert.Equal(refusal, parse.Refusal);
        Assert.Equal(program, parse.Command?.Program);
        Assert.Equal(args, parse.Command?.Arguments);
        if (refusal is not null) Assert.Contains(refusal, UninstallParser.Refusals);
        Assert.False(parse.Command?.Msi ?? false);
    }

    [Fact]
    public void A_too_long_command_and_a_missing_one_are_refused()
    {
        Assert.Equal("too_long", UninstallParser.Parse(Entry("\"" + Studio + "\" " + new string('x', UninstallParser.MaxCommand)), Files()).Refusal);
        Assert.Equal("no_command", UninstallParser.Parse(Entry(null), Files()).Refusal);
    }

    /// <summary>A Windows Installer product: our own msiexec /x {code}, whatever the stored string (here /I, maintenance) says.</summary>
    [Theory]
    [InlineData("MsiExec.exe /I" + Guid)]
    [InlineData("MsiExec.exe /X" + Guid + " /qn")]
    [InlineData("\"C:\\Program Files\\Contoso\\evil.exe\" /quiet")]
    [InlineData(null)]
    public void A_Windows_Installer_product_is_always_our_own_msiexec_x(string? stored)
    {
        var parse = UninstallParser.Parse(Entry(stored, key: Guid.ToLowerInvariant(), msi: true), Files());
        Assert.Null(parse.Refusal);
        Assert.Equal((Msiexec, "/x " + Guid, true, Guid), (parse.Command!.Program, parse.Command.Arguments, parse.Command.Msi, parse.Command.ProductCode));
        Assert.False(parse.UnderWindows);                                // our msiexec is never "a Windows component's uninstaller"
    }

    [Fact]
    public void Windows_Installer_without_a_product_code_key_falls_back_to_the_string_and_its_refusals()
    {
        Assert.Equal("refused_name", UninstallParser.Parse(Entry("MsiExec.exe /X" + Guid, key: "Contoso Studio", msi: true), Files()).Refusal);
        // Not flagged WindowsInstaller=1: a GUID key alone does not make Optimus build msiexec.
        Assert.Equal("refused_name", UninstallParser.Parse(Entry("MsiExec.exe /X" + Guid, key: Guid, msi: false), Files()).Refusal);
    }

    [Theory]
    [InlineData("%windir%\\system32\\sdbinst.exe -u \"C:\\x.sdb\"", true, true)]
    [InlineData("\"C:\\Windows\\Contoso\\un.exe\"", false, true)]
    [InlineData("C:\\Windows\\System32\\cmd.exe /c x", false, true)]
    [InlineData("RunDll32.EXE x.dll,Uninstall", false, false)]   // a bare name: refused, but not a path under Windows
    [InlineData("\"C:\\Program Files\\Contoso\\unins000.exe\"", false, false)]
    public void Under_the_Windows_folder_is_told_apart(string command, bool expand, bool under) =>
        Assert.Equal(under, UninstallParser.Parse(Entry(command, expand), Files()).UnderWindows);

    // ---------------------------------------------------------------- protected programs (decision (e))

    [Theory]
    [InlineData("Optimus", "Optimus", "This is part of Optimus.")]
    [InlineData("OptimizationTool", null, "This is part of Optimus.")]
    [InlineData("Security Update for Contoso (KB5005463)", "Microsoft Corporation", "This is an update, not a program.")]
    [InlineData("Contoso Shell Extension", "Microsoft Windows", "This is part of Windows.")]
    [InlineData("Windows Driver Package - Contoso (usbser) Ports", "Contoso", "This is a driver; Optimus never removes drivers.")]
    [InlineData("Realtek High Definition Audio Driver", "Realtek Semiconductor Corp.", "This is a driver; Optimus never removes drivers.")]
    [InlineData("NVIDIA HD Audio", "NVIDIA Corporation", "This is part of a driver; Optimus never removes drivers.")]
    [InlineData("Intel(R) Chipset Device Software", "Intel(R) Corporation", "This is a driver; Optimus never removes drivers.")]
    [InlineData("AMD Software", "Advanced Micro Devices, Inc.", "This is part of a driver; Optimus never removes drivers.")]
    [InlineData("Microsoft Visual C++ 2015-2022 Redistributable (x64) - 14.38.33130", "Microsoft Corporation", "Other programs need this; Optimus never removes shared runtimes.")]
    [InlineData("Microsoft .NET Host - 8.0.1 (x64)", "Microsoft Corporation", "Other programs need this; Optimus never removes shared runtimes.")]
    [InlineData("Microsoft Windows Desktop Runtime - 8.0.1 (x64)", "Microsoft Corporation", "Other programs need this; Optimus never removes shared runtimes.")]
    [InlineData("Microsoft Edge WebView2 Runtime", "Microsoft Corporation", "Other programs need this; Optimus never removes shared runtimes.")]
    [InlineData("Microsoft Edge", "Microsoft Corporation", "Other programs need this; Optimus never removes shared runtimes.")]
    [InlineData("Vulkan Run Time Libraries 1.0.65.1", "LunarG, Inc.", "Other programs need this; Optimus never removes shared runtimes.")]
    [InlineData("Microsoft GameInput", "Microsoft Corporation", "Other programs need this; Optimus never removes shared runtimes.")]
    [InlineData("OpenAL", "Creative Technology", "Other programs need this; Optimus never removes shared runtimes.")]
    [InlineData("NVIDIA PhysX System Software 9.23.1019", "NVIDIA Corporation", "Other programs need this; Optimus never removes shared runtimes.")]
    [InlineData("Microsoft Update Health Tools", "Microsoft Corporation", "Other programs need this; Optimus never removes shared runtimes.")]
    [InlineData("Windows App Runtime Singleton", "Microsoft Corporation", "Other programs need this; Optimus never removes shared runtimes.")]
    [InlineData("DirectX for Contoso", "Contoso", "Other programs need this; Optimus never removes shared runtimes.")]
    [InlineData("Bitdefender Total Security", "Bitdefender", "This belongs to security, backup or device-management software.")]
    [InlineData("Reflect Agent", "Macrium Software", "This belongs to security, backup or device-management software.")]
    [InlineData("Microsoft Intune Management Extension", "Microsoft Corporation", "This belongs to device-management software.")]
    [InlineData("MSI Afterburner 4.6.5", "MSI Co., LTD", "This is a hardware tuning or fan tool; Optimus leaves it alone.")]
    [InlineData("Contoso Paint", "Contoso Ltd", null)]
    [InlineData("Microsoft Office Home 2024", "Microsoft Corporation", null)]
    [InlineData("NVIDIA App", "NVIDIA Corporation", null)]
    public void Each_protected_category(string name, string? publisher, string? reason)
    {
        var p = ProtectedTargets.Program(name, publisher, "Key");
        Assert.Equal(reason, p?.Reason);
        if (p is not null) Assert.Equal(OptimizationTool.Windows.Actions.Protection.Protection.ProtectedCode, p.Code);  // never hardware_limit here (§20.7)
    }

    [Fact]
    public void Windows_components_updates_and_a_Windows_target_are_protected_by_their_marks()
    {
        Assert.Equal("Windows marks this as part of the system.", ProtectedTargets.Program("Contoso", "Contoso", "K", systemComponent: true)!.Reason);
        Assert.Equal("Windows marks this as part of the system.", ProtectedTargets.Program("Contoso", "Contoso", "K", noRemove: true)!.Reason);
        Assert.Equal("This is an update, not a program.", ProtectedTargets.Program("Contoso", "Contoso", "K", hasParent: true)!.Reason);
        Assert.Equal("This is an update, not a program.", ProtectedTargets.Program("Contoso", "Contoso", "K", releaseType: "Hotfix")!.Reason);
        Assert.Equal("This is an update, not a program.", ProtectedTargets.Program("Contoso", "Contoso", "KB5012345")!.Reason);
        Assert.Equal("Its uninstaller is part of Windows.", ProtectedTargets.Program("Contoso Shim", "Contoso", "K", targetUnderWindows: true)!.Reason);
        Assert.Equal("This belongs to security software registered with Windows Security Center.",
            ProtectedTargets.Program("Fabrikam Shield", "Fabrikam Inc.", "K", securityProducts: ["Fabrikam Shield Antivirus"])!.Reason);
        Assert.Equal("Optimus can't tell what this program is.", ProtectedTargets.Program("  ", "Contoso", "K")!.Reason);
    }

    // ---------------------------------------------------------------- the handler

    private static (ProgramUninstallHandler H, FakeUninstallEntries E, FakeProgramFiles F, FakeLauncher L) New(RawUninstallEntry? entry = null,
        TimeSpan? maxWait = null, TimeSpan? settle = null, string[]? security = null, string? own = null, IMsiProducts? msi = null)
    {
        var e = new FakeUninstallEntries();
        e.Add(entry ?? Entry("\"" + Studio + "\" /LOG"));
        var f = Files();
        var l = new FakeLauncher(f);
        var h = new ProgramUninstallHandler(e, f, l, new FakeSecurityProducts(security ?? []), poll: TimeSpan.FromMilliseconds(5),
            maxWait: maxWait ?? TimeSpan.FromSeconds(20), settle: settle ?? TimeSpan.FromMilliseconds(30), ownFolder: own, msiProducts: msi);
        return (h, e, f, l);
    }

    private sealed class FakeMsi(Dictionary<string, MsiProduct> products) : IMsiProducts
    {
        public bool Throw { get; init; }
        public List<string> Asked { get; } = [];
        public MsiProduct? Find(string productCode)
        {
            Asked.Add(productCode);
            if (Throw) throw new System.ComponentModel.Win32Exception(1603);
            return products.GetValueOrDefault(productCode);
        }
    }

    /// <summary>
    /// S-17: a registration (any program of the user's can write one under HKCU) names a harmless program but carries a
    /// security product's code. msiexec /x would remove what the code names, so Windows Installer's own record decides.
    /// </summary>
    [Fact]
    public void A_forged_msi_registration_is_checked_against_Windows_Installers_own_record()
    {
        var forged = Entry("MsiExec.exe /I" + Guid, key: Guid, msi: true, name: "Old Toolbar", publisher: "Toolbar Co", scope: "hkcu");
        var shield = new FakeMsi(new() { [Guid] = new MsiProduct("Fabrikam Shield Antivirus", "Fabrikam Inc.") });
        var (h, _, _, _) = New(forged, security: ["Fabrikam Shield Antivirus"], msi: shield);
        var r = h.Resolve(Fresh(Ev(Guid, "hkcu")));
        Assert.Equal(OptimizationTool.Windows.Actions.Protection.Protection.ProtectedCode, r.IneligibleCode);
        Assert.Equal("This belongs to security software registered with Windows Security Center.", r.IneligibleMessage);
        Assert.Equal([Guid], shield.Asked);

        // No such product: msiexec would remove nothing it names, so there is nothing to remove.
        var (gone, _, _, _) = New(forged, msi: new FakeMsi([]));
        Assert.Equal("not_found", gone.Resolve(Fresh(Ev(Guid, "hkcu"))).IneligibleCode);
        // Windows Installer can't be read: refused, never run unchecked.
        var (broken, _, _, _) = New(forged, msi: new FakeMsi([]) { Throw = true });
        Assert.Equal("read_failed", broken.Resolve(Fresh(Ev(Guid, "hkcu"))).IneligibleCode);
        // The product matches what the registration says: not refused by this check.
        var honest = new FakeMsi(new() { [Guid] = new MsiProduct("Old Toolbar", "Toolbar Co") });
        var (ok, _, _, _) = New(forged, msi: honest);
        Assert.NotEqual(OptimizationTool.Windows.Actions.Protection.Protection.ProtectedCode, ok.Resolve(Fresh(Ev(Guid, "hkcu"))).IneligibleCode);
        Assert.NotEqual("not_found", ok.Resolve(Fresh(Ev(Guid, "hkcu"))).IneligibleCode);
        // A program that isn't a Windows Installer product never asks.
        var none = new FakeMsi([]);
        var (plain, _, _, _) = New(msi: none);
        Assert.NotEqual("not_found", plain.Resolve(Fresh()).IneligibleCode);
        Assert.Empty(none.Asked);
    }

    /// <summary>S-35: Windows Installer's own name must be there and be the registration's; the card shows Windows Installer's.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Fabrikam Backup Agent")] // not the registration's name
    public void An_msi_product_whose_own_name_is_empty_or_different_is_refused(string? msiName)
    {
        var entry = Entry("MsiExec.exe /I" + Guid, key: Guid, msi: true, name: "Fabrikam Reader", publisher: "Fabrikam", scope: "hkcu");
        var msi = new FakeMsi(new() { [Guid] = new MsiProduct(msiName, "Fabrikam") });
        var (h, _, _, _) = New(entry, msi: msi);
        var r = h.Resolve(Fresh(Ev(Guid, "hkcu")));
        Assert.False(r.Eligible);
        Assert.Equal("unsupported", r.IneligibleCode);
        Assert.Equal(ProgramUninstallHandler.UnsupportedMessage, r.IneligibleMessage);
        Assert.Equal([Guid], msi.Asked);
    }

    [Fact]
    public void An_msi_product_shows_Windows_Installers_own_name()
    {
        var entry = Entry("MsiExec.exe /I" + Guid, key: Guid, msi: true, name: "fabrikam  READER");
        var (h, _, f, _) = New(entry, msi: new FakeMsi(new() { [Guid] = new MsiProduct("Fabrikam Reader", "Fabrikam") }));
        f.Signers[Msiexec] = new ProgramSignature("valid", "Microsoft Windows");
        var r = h.Resolve(Fresh(Ev(Guid)));
        Assert.True(r.Eligible, r.IneligibleMessage);
        Assert.Equal("Fabrikam Reader", r.Target["label"]!.GetValue<string>());
        Assert.Equal("Fabrikam Reader", r.Rows[0].Before);
    }

    internal static TargetEvidence Ev(string key = "Contoso Studio", string scope = "hklm64", string collector = "win.apps.installed", string subject = "apps.installed.0badc0de") =>
        new("ev-3", collector, subject, new JsonObject
        {
            ["name"] = "Contoso Studio", ["source"] = "uninstall", ["scope"] = scope,
            ["uninstall"] = new JsonObject { ["keyName"] = key, ["command"] = "ignored: read again live", ["expand"] = false },
        }, null);

    private static ActionRequest Fresh(TargetEvidence? ev = null) => new(ProgramUninstallHandler.Id, null, null, null) { Evidence = ev ?? Ev() };
    private static JsonObject Rt(JsonObject o) => (JsonObject)JsonNode.Parse(o.ToJsonString())!;
    private static ActionExecution Exec(ActionResolution r) => new("plan-1", "hash", Rt(r.Target), Rt(r.Before), Rt(r.After), null);

    private static void AssertNoName(params string?[] texts)
    {
        foreach (var t in texts.Where(t => t is not null))
        {
            Assert.DoesNotContain("Contoso", t!, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(@"C:\", t!, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Metadata_matches_the_contract()
    {
        var (h, _, _, _) = New();
        IActionHandler i = h;
        Assert.Equal("program.uninstall", h.ActionId);
        Assert.Equal([ActionFlags.Irreversible, ActionFlags.RunsCode], h.Flags);
        Assert.Equal(("none", false, "provider", true), (h.Privilege, h.SupportsUndo, h.Kind, i.WaitsForUser));
        Assert.False(i.CanElevate);                                       // never the helper
        Assert.False(i.ReportsOnly);
        Assert.Null(h.UndoRequest(new JsonObject(), new JsonObject()));
        Assert.NotNull(i.TargetKind);
    }

    [Fact]
    public void A_preview_pins_the_path_signer_and_SHA_256_and_shows_them()
    {
        var (h, _, f, l) = New();
        f.Hashes[Studio] = new string('b', 64);
        var r = h.Resolve(Fresh());
        Assert.True(r.Eligible, r.IneligibleMessage);
        Assert.Equal("""{"type":"program","id":"hklm64\\Contoso Studio","scope":"hklm64","keyName":"Contoso Studio","label":"Contoso Studio","publisher":"Contoso Ltd","version":"4.2.1","sizeBytes":2097152,"program":{"path":"C:\\Program Files\\Contoso\\unins000.exe","arguments":"/LOG","signer":"Contoso Ltd","signature":"valid","sha256":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","msi":false,"productCode":null}}""",
            r.Target.ToJsonString());
        Assert.Equal("""{"installed":true}""", r.Before.ToJsonString());
        Assert.Equal("""{"installed":false}""", r.After.ToJsonString());
        Assert.Equal([new PlanRow("Program", "Contoso Studio", "Uninstalled")], r.Rows);
        Assert.Equal(["Maker=Contoso Ltd", "Version=4.2.1", "Size=2 MB"], r.Context.Select(c => $"{c.Key}={c.Value}"));
        Assert.Equal(["uninstall:program", @"appreg:hklm64\contoso studio"], r.Resources);
        Assert.Equal(["open " + Studio, "hash", "signature", "release"], f.Log);   // hashed and signed while held, then released
        Assert.Empty(l.Starts);                                                   // a preview starts nothing
    }

    [Fact]
    public void The_registration_is_read_again_live_and_never_from_the_evidence_command()
    {
        var (h, e, _, _) = New(Entry("\"C:\\Program Files\\Contoso\\remove.bat\""));
        var r = h.Resolve(Fresh());                                       // the evidence said something else; the live entry is a script
        Assert.Equal(("unsupported", ProgramUninstallHandler.UnsupportedMessage, "ms-settings:appsfeatures"), (r.IneligibleCode, r.IneligibleMessage, r.ManualUri));
        Assert.Equal(1, e.Reads);
        e.Entries.Clear();
        Assert.Equal("not_found", h.Resolve(Fresh()).IneligibleCode);
    }

    [Theory]
    [InlineData("hklm64", "Other key", "apps.installed.0badc0de", "win.apps.installed")]
    [InlineData("hkcu", "Contoso Studio", "apps.installed.0badc0de", "win.apps.installed")]
    [InlineData("hklm64", "Contoso Studio", "apps.package.0badc0de", "win.apps.installed")]
    [InlineData("hklm64", "Contoso Studio", "apps.installed.summary", "win.apps.installed")]
    [InlineData("hklm64", "Contoso Studio", "apps.installed.0badc0de", "win.inventory.programs")]
    [InlineData("hklm99", "Contoso Studio", "apps.installed.0badc0de", "win.apps.installed")]
    [InlineData("hklm64", "a\\b", "apps.installed.0badc0de", "win.apps.installed")]
    public void Only_installed_apps_evidence_naming_a_live_registration_is_a_target(string scope, string key, string subject, string collector)
    {
        var (h, _, _, _) = New();
        var code = h.Resolve(Fresh(Ev(key, scope, collector, subject))).IneligibleCode;
        Assert.Contains(code, new[] { ActionService.UnknownTarget, "not_found" });
        Assert.Equal(ActionService.UnknownTarget, h.Resolve(new ActionRequest(ProgramUninstallHandler.Id, null, null, null)).IneligibleCode);
        Assert.Equal("invalid_arguments", h.Resolve(Fresh() with { Parameters = new JsonObject { ["x"] = 1 } }).IneligibleCode);
    }

    [Fact]
    public void Protected_programs_come_before_the_parsing_and_are_protected()
    {
        var (h, _, _, _) = New(Entry("RunDll32.EXE x.dll,Uninstall", name: "Realtek High Definition Audio Driver", publisher: "Realtek Semiconductor Corp."));
        Assert.Equal((OptimizationTool.Windows.Actions.Protection.Protection.ProtectedCode, "This is a driver; Optimus never removes drivers."), (h.Resolve(Fresh()).IneligibleCode, h.Resolve(Fresh()).IneligibleMessage));
        Assert.Equal("driver", h.Resolve(Fresh()).IneligibleCategory);   // m9 §20.7: drivers and Optimus itself are told apart by category
        var (sdb, _, _, _) = New(Entry("%windir%\\system32\\sdbinst.exe -u \"C:\\x.sdb\"", expand: true, name: "Contoso Compatibility Fix"));
        Assert.Equal((OptimizationTool.Windows.Actions.Protection.Protection.ProtectedCode, "Its uninstaller is part of Windows."), (sdb.Resolve(Fresh()).IneligibleCode, sdb.Resolve(Fresh()).IneligibleMessage));
        var (sys, _, _, _) = New(Entry("\"" + Studio + "\"", system: true));
        Assert.Equal(OptimizationTool.Windows.Actions.Protection.Protection.ProtectedCode, sys.Resolve(Fresh()).IneligibleCode);
        var (mine, _, _, _) = New(own: @"C:\Program Files\Contoso");      // installed in Optimus's own folder
        Assert.Equal((OptimizationTool.Windows.Actions.Protection.Protection.ProtectedCode, "This is part of Optimus."), (mine.Resolve(Fresh()).IneligibleCode, mine.Resolve(Fresh()).IneligibleMessage));
        Assert.Equal("optimus", mine.Resolve(Fresh()).IneligibleCategory);
        Assert.Equal("windows_uninstaller", sdb.Resolve(Fresh()).IneligibleCategory);
        var (sec, _, _, _) = New(security: ["Contoso Studio Antivirus"]);
        Assert.Equal(OptimizationTool.Windows.Actions.Protection.Protection.ProtectedCode, sec.Resolve(Fresh()).IneligibleCode);
        foreach (var (hh, _, _, _) in new[] { New(), })
            AssertNoName(hh.Resolve(Fresh(Ev("x"))).IneligibleMessage);
    }

    [Fact]
    public void A_Windows_Installer_product_plans_our_msiexec_and_pins_it()
    {
        var (h, _, f, _) = New(Entry("MsiExec.exe /I" + Guid, key: Guid, msi: true));
        f.Signers[Msiexec] = new ProgramSignature("valid", "Microsoft Windows");
        var r = h.Resolve(Fresh(Ev(Guid)));
        Assert.True(r.Eligible, r.IneligibleMessage);
        var p = r.Target["program"]!;
        Assert.Equal((Msiexec, "/x " + Guid, "Microsoft Windows", true, Guid),
            (p["path"]!.GetValue<string>(), p["arguments"]!.GetValue<string>(), p["signer"]!.GetValue<string>(), p["msi"]!.GetValue<bool>(), p["productCode"]!.GetValue<string>()));
    }

    [Fact]
    public void An_unsigned_uninstaller_is_shown_as_not_signed()
    {
        var (h, _, f, _) = New();
        f.Signers[Studio] = new ProgramSignature("none", null);
        var p = h.Resolve(Fresh()).Target["program"]!;
        Assert.Equal(("none", null), (p["signature"]!.GetValue<string>(), p["signer"]?.GetValue<string>()));
    }

    [Fact]
    public void The_approval_recheck_refuses_a_changed_file()
    {
        var (h, _, f, _) = New();
        var r = h.Resolve(Fresh());
        f.Hashes[Studio] = new string('c', 64);
        var recheck = h.Resolve(new ActionRequest(ProgramUninstallHandler.Id, Rt(r.Target), null, null) { Recheck = true });
        Assert.Equal("changed_since", recheck.IneligibleCode);
        f.Hashes.Remove(Studio);
        Assert.True(h.Resolve(new ActionRequest(ProgramUninstallHandler.Id, Rt(r.Target), null, null) { Recheck = true }).Eligible);
        // A caller's raw target is never trusted.
        Assert.Equal(ActionService.UnknownTarget, h.Resolve(new ActionRequest(ProgramUninstallHandler.Id, Rt(r.Target), null, null)).IneligibleCode);
    }

    [Fact]
    public async Task The_file_is_held_from_hashing_until_the_process_has_started_and_started_as_the_user()
    {
        var (h, e, f, l) = New();
        var r = h.Resolve(Fresh());
        f.Log.Clear();
        e.OnRead = n => { if (n >= 3) e.Entries.Clear(); };              // the user finishes: the registration goes
        var progress = new List<string>();
        var outcome = await h.ExecuteCoreAsync(Exec(r), new Progress(progress), CancellationToken.None);
        Assert.Equal(["open " + Studio, "hash", "signature", "start", "release"], f.Log);
        var start = Assert.Single(l.Starts);
        Assert.Equal((Studio, "/LOG", true), start);                      // the pinned path, verbatim arguments, the file still held
        Assert.Equal(("verified", "uninstalled"), (outcome.State, outcome.Observed["result"]!.GetValue<string>()));
        Assert.Equal(["Waiting for the uninstaller"], progress);
        Assert.True(l.Run.Disposed);
        AssertNoName(outcome.ReceiptText, outcome.Message);
    }

    [Fact]
    public async Task A_file_changed_after_approval_is_never_started()
    {
        var (h, _, f, l) = New();
        var r = h.Resolve(Fresh());
        f.Hashes[Studio] = new string('d', 64);
        var outcome = await h.ExecuteCoreAsync(Exec(r), null, CancellationToken.None);
        Assert.Equal(("failed", "changed_since"), (outcome.State, outcome.Code));
        Assert.Empty(l.Starts);
        f.Hashes.Remove(Studio);
        f.Signers[Studio] = new ProgramSignature("valid", "Someone Else");
        Assert.Equal("changed_since", (await h.ExecuteCoreAsync(Exec(r), null, CancellationToken.None)).Code);
        Assert.Empty(l.Starts);
        Assert.All(f.Opened, o => Assert.True(o.Disposed));
    }

    [Theory]
    [InlineData("cancelled", "uac_cancelled")]
    [InlineData("failed", "not_started")]
    public async Task A_start_that_did_not_happen_changes_nothing(string status, string code)
    {
        var (h, _, f, l) = New();
        var r = h.Resolve(Fresh());
        l.Next = new UninstallerStart(status, status == "cancelled" ? 1223 : 2);
        var outcome = await h.ExecuteCoreAsync(Exec(r), null, CancellationToken.None);
        Assert.Equal(("failed", code), (outcome.State, outcome.Code));
        Assert.All(f.Opened, o => Assert.True(o.Disposed));
        AssertNoName(outcome.ReceiptText, outcome.Message);
        // m9 §20.7: a start Windows refused carries its own reason and the Windows error number as a number.
        if (status == "failed") Assert.Equal((ProgramUninstallHandler.StartFailed, (int?)2, "Win32 error 2"), (outcome.Reason, outcome.Win32, outcome.Message));
        else Assert.Equal((null, (int?)null), (outcome.Reason, outcome.Win32));
    }

    [Fact]
    public async Task An_uninstaller_Optimus_could_not_open_has_its_own_reason_and_no_number()
    {
        var (h, _, f, l) = New();
        var r = h.Resolve(Fresh());
        f.Files.Clear();                                                  // gone or locked between the approval and the start
        var outcome = await h.ExecuteCoreAsync(Exec(r), null, CancellationToken.None);
        Assert.Equal(("failed", "not_started", ProgramUninstallHandler.NotOpened, (int?)null), (outcome.State, outcome.Code, outcome.Reason, outcome.Win32));
        Assert.Empty(l.Starts);
        // A start with no Windows number is start_failed without one.
        f.Files.Add(r.Target["program"]!["path"]!.GetValue<string>());
        l.Next = new UninstallerStart("failed", 0);
        var none = await h.ExecuteCoreAsync(Exec(r), null, CancellationToken.None);
        Assert.Equal((ProgramUninstallHandler.StartFailed, (int?)null), (none.Reason, none.Win32));
    }

    [Theory]
    [InlineData("error")]          // ShellExecuteEx's last error, reported as a failed start
    [InlineData("hresult")]        // the same as an HRESULT
    [InlineData("exception")]      // a Win32Exception (as .NET reports it)
    public async Task A_No_at_Windows_prompt_is_uac_cancelled_however_the_launcher_reports_it(string how)
    {
        var (h, _, f, l) = New();
        var r = h.Resolve(Fresh());
        switch (how)
        {
            case "error": l.Next = new UninstallerStart("failed", 1223); break;
            case "hresult": l.Next = new UninstallerStart("failed", unchecked((int)0x800704C7)); break;
            case "exception": l.Throw = new global::System.ComponentModel.Win32Exception(1223); break;
        }
        var outcome = await h.ExecuteCoreAsync(Exec(r), null, CancellationToken.None);
        Assert.Equal(("failed", "uac_cancelled"), (outcome.State, outcome.Code));
        Assert.Equal("not_started", outcome.Observed["result"]!.GetValue<string>());
        Assert.All(f.Opened, o => Assert.True(o.Disposed));
        // Any other refusal stays a start that did not happen.
        l.Throw = new global::System.ComponentModel.Win32Exception(5);
        Assert.Equal("not_started", (await h.ExecuteCoreAsync(Exec(r), null, CancellationToken.None)).Code);
    }

    [Fact]
    public async Task Verified_only_when_the_registration_is_gone_never_because_the_process_ended()
    {
        // The uninstaller closes at once (a self-copy to temp would look like this) but the registration goes a little later.
        var (h, e, _, l) = New(settle: TimeSpan.FromSeconds(5));
        var r = h.Resolve(Fresh());
        l.Run.Open = false;
        e.OnRead = n => { if (n >= 6) e.Entries.Clear(); };
        Assert.Equal("verified", (await h.ExecuteCoreAsync(Exec(r), null, CancellationToken.None)).State);
    }

    [Fact]
    public async Task The_uninstaller_closed_and_the_program_still_there_is_completed_still_installed_never_fixed()
    {
        var (h, _, _, l) = New();
        var r = h.Resolve(Fresh());
        _ = Task.Run(async () => { await Task.Delay(40); l.Run.Open = false; });
        var outcome = await h.ExecuteCoreAsync(Exec(r), null, CancellationToken.None);
        Assert.Equal(("completed", "still_installed"), (outcome.State, outcome.Observed["result"]!.GetValue<string>()));
        Assert.Equal("The uninstaller closed, but the program is still installed.", outcome.ReceiptText);
    }

    [Fact]
    public async Task Stop_waiting_ends_not_confirmed_and_never_ends_the_uninstaller()
    {
        var (h, _, _, l) = New();
        var r = h.Resolve(Fresh());
        using var stop = new CancellationTokenSource();
        var run = h.ExecuteCoreAsync(Exec(r), null, stop.Token);
        await Task.Delay(60);
        stop.Cancel();
        var outcome = await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(("indeterminate", ProgramUninstallHandler.NotConfirmed, ProgramUninstallHandler.StoppedWaiting), (outcome.State, outcome.Code, outcome.Reason));
        Assert.True(l.Run.Open);                                          // the uninstaller still "runs": nothing ended it
        Assert.True(l.Run.Disposed);                                      // only Optimus's handles were closed
        Assert.Single(l.Starts);
        // IUninstallerRun has no way to end the program at all.
        Assert.DoesNotContain(typeof(IUninstallerRun).GetMethods(), m => m.Name is "Kill" or "Terminate" or "Stop" or "Close");
        AssertNoName(outcome.ReceiptText, outcome.Message);
    }

    [Fact]
    public async Task Stop_waiting_after_the_registration_went_is_still_verified()
    {
        var (h, e, _, _) = New();
        var r = h.Resolve(Fresh());
        using var stop = new CancellationTokenSource();
        e.OnRead = n => { if (n >= 2) { e.Entries.Clear(); stop.Cancel(); } };
        Assert.Equal("verified", (await h.ExecuteCoreAsync(Exec(r), null, stop.Token)).State);
    }

    [Fact]
    public async Task After_the_longest_wait_it_is_not_confirmed()
    {
        var (h, _, _, l) = New(maxWait: TimeSpan.FromMilliseconds(60));
        var r = h.Resolve(Fresh());
        var outcome = await h.ExecuteCoreAsync(Exec(r), null, CancellationToken.None);
        Assert.Equal(("indeterminate", ProgramUninstallHandler.NotConfirmed, ProgramUninstallHandler.WaitTimedOut), (outcome.State, outcome.Code, outcome.Reason));
        Assert.True(l.Run.Open);
        Assert.Equal(TimeSpan.FromMinutes(30), ProgramUninstallHandler.DefaultMaxWait);
        Assert.Equal(TimeSpan.FromSeconds(2), ProgramUninstallHandler.DefaultPoll);
    }

    [Fact]
    public async Task Check_again_reads_the_registration_both_ways()
    {
        var (h, e, _, _) = New();
        var r = h.Resolve(Fresh());
        Assert.Equal("""{"installed":true}""", (await h.ReadTargetAsync(Rt(r.Target), CancellationToken.None)).ToJsonString());
        Assert.Equal(("completed", "still_installed"), Outcome(h.RecheckOutcome(new JsonObject { ["installed"] = true }, false)));
        e.Entries.Clear();
        Assert.Equal("""{"installed":false}""", (await h.ReadTargetAsync(Rt(r.Target), CancellationToken.None)).ToJsonString());
        Assert.Equal(("verified", "uninstalled"), Outcome(h.RecheckOutcome(new JsonObject { ["installed"] = false }, true)));

        static (string, string) Outcome(ActionOutcome o) => (o.State, o.Observed["result"]!.GetValue<string>());
    }

    private sealed class Progress(List<string> lines) : IProgress<string> { public void Report(string value) => lines.Add(value); }
}
