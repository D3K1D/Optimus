using System.Diagnostics;
using OptimizationTool.Engine.Commands;
using OptimizationTool.Windows.Commands;

namespace OptimizationTool.Windows.Tests.Commands;

/// <summary>
/// S-3: "Run this program anyway?" can't be beaten by swapping a junction. Everything happens in a temp folder made here,
/// with junctions made here (mklink /J needs no administrator rights); nothing runs but cmd's mklink, and nothing is
/// elevated. The only real program read is System32's cmd.exe, whose signature is checked, never started.
/// </summary>
public sealed class ProgramHoldTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("optimus-s3-");
    private readonly WindowsProgramSignatures _signatures = new();

    public void Dispose()
    {
        foreach (var d in _root.EnumerateDirectories("*", SearchOption.TopDirectoryOnly))
            if (d.Attributes.HasFlag(FileAttributes.ReparsePoint)) d.Delete(); // the junction itself, never its target's files
        _root.Delete(recursive: true);
    }

    private string Program(string folder)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root.FullName, folder));
        var file = Path.Combine(dir.FullName, "setup.exe");
        File.WriteAllBytes(file, [0x4D, 0x5A, 0, 0]); // not a real program; it is never started
        return file;
    }

    private void Junction(string link, string target)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{Path.Combine(_root.FullName, link)}\" \"{Path.Combine(_root.FullName, target)}\"")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        p.WaitForExit(10_000);
        Assert.True(Directory.Exists(Path.Combine(_root.FullName, link)), "mklink /J failed: " + p.StandardError.ReadToEnd());
    }

    [Fact]
    public void AProgramReachedThroughAJunctionIsRefused_AndNothingStaysHeld()
    {
        Program("signed");
        Junction("pkg", "signed");
        var result = _signatures.Open(Path.Combine(_root.FullName, "pkg", "setup.exe"));
        Assert.Null(result.Held);
        Assert.Equal(HeldProgramResult.Locked, result.Problem);
        // Nothing is held: the junction can be removed at once.
        Directory.Delete(Path.Combine(_root.FullName, "pkg"));
    }

    [Fact]
    public void WhileHeld_TheFoldersOnThePathCantBeSwappedForAJunction()
    {
        var file = Program("pkg");
        var pkg = Path.GetDirectoryName(file)!;
        var result = _signatures.Open(file);
        Assert.Null(result.Problem);
        using (var held = result.Held!)
        {
            Assert.Equal(file, held.Path);
            // The attack: move the real folder aside and put a junction to another program in its place. Both fail.
            Assert.ThrowsAny<IOException>(() => Directory.Move(pkg, pkg + ".old"));
            Assert.ThrowsAny<IOException>(() => Directory.Move(_root.FullName, _root.FullName + ".old"));
            Assert.ThrowsAny<Exception>(() => File.WriteAllBytes(file, [1, 2, 3]));
            Assert.ThrowsAny<Exception>(() => File.Move(file, file + ".old"));
            // Read through the handle: not a signed program.
            Assert.NotEqual(ProgramSignatureResult.Signed, _signatures.Verify(held).Status);
            Assert.Equal(File.GetLastWriteTimeUtc(file), held.LastChanged.UtcDateTime, TimeSpan.FromSeconds(2));
        }
        // Released: the same move now works.
        Directory.Move(pkg, pkg + ".old");
    }

    /// <summary>
    /// F-3: a held folder handle alone (no file open below it) blocks a rename of that folder and of the folder above it.
    /// Windows counts a handle's share mode only when it asks for data access, so an attributes-only handle blocked nothing.
    /// </summary>
    [Fact]
    public void AHeldFolderHandleAloneBlocksARenameOfThatFolder()
    {
        var outer = Directory.CreateDirectory(Path.Combine(_root.FullName, "outer")).FullName;
        var inner = Directory.CreateDirectory(Path.Combine(outer, "inner")).FullName;
        using (var hOuter = OptimizationTool.Windows.Commands.ProgramFiles.OpenNoFollow(outer, directory: true, out var e1))
        using (var hInner = OptimizationTool.Windows.Commands.ProgramFiles.OpenNoFollow(inner, directory: true, out var e2))
        {
            Assert.True(hOuter is not null, "open outer: " + e1);
            Assert.True(hInner is not null, "open inner: " + e2);
            Assert.ThrowsAny<IOException>(() => Directory.Move(inner, inner + ".old"));
            Assert.ThrowsAny<IOException>(() => Directory.Move(outer, outer + ".old"));
            Assert.True(Directory.Exists(inner));
            // Files can still be made in a held folder (it is shared for write): only delete is denied.
            File.WriteAllText(Path.Combine(inner, "note.txt"), "x");
        }
        // Released: the same renames work.
        Directory.Move(inner, inner + ".old");
        Directory.Move(outer, outer + ".old");
        Directory.Move(outer + ".old", outer);
    }

    [Fact]
    public void AMissingProgramOrFolderIsMissing()
    {
        Program("pkg");
        Assert.Equal(HeldProgramResult.Missing, _signatures.Open(Path.Combine(_root.FullName, "pkg", "other.exe")).Problem);
        Assert.Equal(HeldProgramResult.Missing, _signatures.Open(Path.Combine(_root.FullName, "nope", "setup.exe")).Problem);
        Assert.Equal(HeldProgramResult.Missing, _signatures.Open(Path.Combine(_root.FullName, "pkg")).Problem); // a folder, not a program
    }

    [Fact]
    public void AProgramOnADevicePathIsRefused()
    {
        // Only a drive path is held: a program that is there but named by a device path is refused (a network path that
        // reaches a real file takes the same branch; nothing here may touch a real share).
        Assert.Equal(HeldProgramResult.Locked, _signatures.Open(@"\\?\C:\Windows\System32\cmd.exe").Problem);
        Assert.Equal(HeldProgramResult.Locked, _signatures.Open(@"\\.\C:\Windows\System32\cmd.exe").Problem);
    }

    // ---------------------------------------------------------------- F-1: a bare name looked up on the PATH

    /// <summary>A share that can't exist (offline, never a loopback share): a PATH entry as a network folder.</summary>
    private const string NoShare = @"\\nohost\share";

    private static Func<string, string?> Env(params string[] path) =>
        name => name switch { "PATH" => string.Join(";", path), "PATHEXT" => ".EXE", _ => null };

    [Fact]
    public void ANetworkPathWithNoProgramIsMissing_NotLocked()
    {
        Assert.Equal(HeldProgramResult.Missing, _signatures.Open(NoShare + @"\setup.exe").Problem);
    }

    [Fact]
    public void AFolderUnderAJunctionWithNoProgramIsMissing_NotLocked()
    {
        Directory.CreateDirectory(Path.Combine(_root.FullName, "other"));
        Junction("nvm", "other");
        Assert.Equal(HeldProgramResult.Missing, _signatures.Open(Path.Combine(_root.FullName, "nvm", "setup.exe")).Problem);
    }

    [Fact]
    public void ABareNameResolvesPastANetworkEntryAndAJunctionedFolderEarlierOnThePath()
    {
        var real = Program("real");
        Directory.CreateDirectory(Path.Combine(_root.FullName, "other"));
        Junction("nvm", "other");
        var lookup = StepProgramPath.Open(["setup"], null,
            Env(NoShare, Path.Combine(_root.FullName, "nvm"), Path.Combine(_root.FullName, "nvm", "sub"), Path.GetDirectoryName(real)!), _signatures);
        try
        {
            Assert.Null(lookup.Code);
            var found = Assert.Single(lookup.Programs);
            Assert.Equal(real, found.Path, ignoreCase: true); // PATHEXT spells the extension
            Assert.NotNull(found.Held);
        }
        finally { foreach (var f in lookup.Programs) f.Held?.Dispose(); }
    }

    [Fact]
    public void ACmdletNameWithANetworkEntryAndAJunctionedFolderOnThePathFallsThroughAsACmdlet()
    {
        Directory.CreateDirectory(Path.Combine(_root.FullName, "other"));
        Junction("nvm", "other");
        var lookup = StepProgramPath.Open(["Get-Thing"], null, Env(NoShare, Path.Combine(_root.FullName, "nvm")), _signatures);
        Assert.Null(lookup.Code);
        Assert.Empty(lookup.Programs);
    }

    [Fact]
    public void ABareNameWhoseProgramSitsUnderAJunctionIsStillRefused()
    {
        Program("real");
        Junction("nvm", "real");
        var lookup = StepProgramPath.Open(["setup"], null, Env(NoShare, Path.Combine(_root.FullName, "nvm")), _signatures);
        Assert.Equal(StepProgramPath.Locked, lookup.Code);
        Assert.Empty(lookup.Programs);
        Directory.Delete(Path.Combine(_root.FullName, "nvm")); // nothing stays held
    }

    [Fact]
    public void ASignedSystemProgramIsVerifiedThroughItsHandle()
    {
        var cmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var result = _signatures.Open(cmd);
        Assert.Null(result.Problem);
        using var held = result.Held!;
        Assert.Equal(ProgramSignatureResult.Signed, _signatures.Verify(held).Status);
    }
}
