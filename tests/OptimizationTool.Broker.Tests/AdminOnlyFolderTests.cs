using System.Security.Principal;
using OptimizationTool.Host.Elevation;
using OptimizationTool.Windows.Security;

namespace OptimizationTool.Broker.Tests;

/// <summary>S-12: the helper starts only from a place only administrators can change. A fake ACL reader stands for the
/// disk; the real reader is only ever pointed at read-only system files and a temp file here (it reads, never sets).</summary>
public class AdminOnlyFolderTests
{
    private const string Exe = @"C:\Program Files\Optimus\OptimizationTool.Broker.exe";
    private static readonly SecurityIdentifier Admins = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier TrustedInstaller = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    private static readonly SecurityIdentifier AuthenticatedUsers = new(WellKnownSidType.AuthenticatedUserSid, null);
    private static readonly SecurityIdentifier CreatorOwner = new(WellKnownSidType.CreatorOwnerSid, null);
    private static readonly SecurityIdentifier Someone = new("S-1-5-21-1-2-3-1001");

    private const uint ReadExecute = 0x1200A9, Modify = 0x1301BF, FullControl = 0x1F01FF, AddSubfolder = 0x4;

    private sealed class FakeReader : IPathSecurityReader
    {
        public readonly Dictionary<string, PathSecurity> Paths = new(StringComparer.OrdinalIgnoreCase);
        public PathSecurity? Read(string path) => Paths.TryGetValue(path, out var s) ? s : null;
    }

    /// <summary>The usual MSI install: C:\ as Windows sets it, Program Files and the install folder inheriting from it.</summary>
    private static FakeReader Installed()
    {
        var r = new FakeReader();
        r.Paths[@"C:\"] = new(false, SystemSid,
        [
            new(Admins, FullControl, true, false), new(SystemSid, FullControl, true, false), new(Users, ReadExecute, true, false),
            new(AuthenticatedUsers, AddSubfolder, true, false), new(AuthenticatedUsers, Modify, true, InheritOnly: true),
        ]);
        PathSecurity programFiles = new(false, TrustedInstaller,
        [
            new(TrustedInstaller, FullControl, true, false), new(SystemSid, Modify, true, false), new(Admins, Modify, true, false),
            new(Users, ReadExecute, true, false), new(CreatorOwner, 0x10000000, true, InheritOnly: true),
        ]);
        r.Paths[@"C:\Program Files"] = programFiles;
        r.Paths[@"C:\Program Files\Optimus"] = programFiles with { Owner = Admins };
        r.Paths[Exe] = programFiles with { Owner = Admins };
        return r;
    }

    [Fact]
    public void TheMsiInstallUnderProgramFilesPasses() => Assert.Null(AdminOnlyFolder.Refusal(Exe, Installed()));

    [Fact]
    public void AFolderTheUserCanWriteIsRefused()
    {
        var r = Installed();
        r.Paths[@"C:\Program Files\Optimus"] = r.Paths[@"C:\Program Files\Optimus"] with
        {
            Entries = [.. r.Paths[@"C:\Program Files\Optimus"].Entries, new AclEntry(Users, Modify, true, false)],
        };
        Assert.Equal(AdminOnlyFolder.Writable, AdminOnlyFolder.Refusal(Exe, r));
    }

    [Fact]
    public void TheHelperFileItselfWritableByTheUserIsRefused()
    {
        var r = Installed();
        r.Paths[Exe] = r.Paths[Exe] with { Entries = [new AclEntry(Admins, FullControl, true, false), new AclEntry(Someone, 0x2, true, false)] };
        Assert.Equal(AdminOnlyFolder.Writable, AdminOnlyFolder.Refusal(Exe, r));
    }

    [Fact]
    public void AFolderOwnedByTheUserIsRefused_AsInASourceBuild()
    {
        var r = Installed();
        r.Paths[@"C:\Program Files\Optimus"] = r.Paths[@"C:\Program Files\Optimus"] with { Owner = Someone };
        Assert.Equal(AdminOnlyFolder.Owner, AdminOnlyFolder.Refusal(Exe, r));
    }

    [Fact]
    public void AJunctionAnywhereOnThePathIsRefused()
    {
        var r = Installed();
        r.Paths[@"C:\Program Files"] = r.Paths[@"C:\Program Files"] with { IsReparsePoint = true };
        Assert.Equal(AdminOnlyFolder.ReparsePoint, AdminOnlyFolder.Refusal(Exe, r));
    }

    [Fact]
    public void AFolderAboveThatLetsTheUserRenameItsEntriesIsRefused()
    {
        var r = Installed();
        r.Paths[@"C:\Program Files"] = r.Paths[@"C:\Program Files"] with
        {
            Entries = [.. r.Paths[@"C:\Program Files"].Entries, new AclEntry(Someone, 0x40 /* delete child */, true, false)],
        };
        Assert.Equal(AdminOnlyFolder.Writable, AdminOnlyFolder.Refusal(Exe, r));
    }

    [Fact]
    public void DenyAndInheritOnlyEntriesGiveNothing_ButAMissingPathOrANetworkPathIsRefused()
    {
        var r = Installed();
        r.Paths[@"C:\Program Files\Optimus"] = r.Paths[@"C:\Program Files\Optimus"] with
        {
            Entries = [.. r.Paths[@"C:\Program Files\Optimus"].Entries, new AclEntry(Someone, FullControl, false, false), new AclEntry(Someone, FullControl, true, InheritOnly: true)],
        };
        Assert.Null(AdminOnlyFolder.Refusal(Exe, r));
        r.Paths.Remove(Exe);
        Assert.Equal(AdminOnlyFolder.Missing, AdminOnlyFolder.Refusal(Exe, r));
        Assert.Equal(AdminOnlyFolder.Network, AdminOnlyFolder.Refusal(@"\\server\share\OptimizationTool.Broker.exe", r));
    }

    [Fact]
    public void TheLauncherStartsNothingFromAnUntrustedFolder()
    {
        var r = Installed();
        r.Paths[@"C:\Program Files\Optimus"] = r.Paths[@"C:\Program Files\Optimus"] with { Owner = Someone };
        // The refusal comes before ShellExecute: no UAC prompt can appear.
        var launch = new ShellExecuteLauncher(r).Launch(Exe, "--pipe p --nonce n");
        Assert.False(launch.Started);
        Assert.False(launch.Cancelled);
        Assert.Equal(ShellExecuteLauncher.UntrustedFolder, launch.Error);
        Assert.Null(launch.Process);
    }

    [Fact]
    public void TheRealReader_ReadsASystemFileAsAdminOnly_AndATempFileAsTheUsers()
    {
        var reader = new WindowsPathSecurityReader();
        var cmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        Assert.Null(AdminOnlyFolder.Refusal(cmd, reader));
        var dir = Directory.CreateTempSubdirectory("optimus-s12-");
        try
        {
            var file = Path.Combine(dir.FullName, "OptimizationTool.Broker.exe");
            File.WriteAllBytes(file, []);
            Assert.NotNull(AdminOnlyFolder.Refusal(file, reader));
        }
        finally { dir.Delete(recursive: true); }
    }
}
