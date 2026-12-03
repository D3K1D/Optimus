using System.Text;
using OptimizationTool.Windows.Actions.Files;
using OptimizationTool.Windows.Actions.Protection;

namespace OptimizationTool.Windows.Tests.Actions.Protection;

/// <summary>
/// m9 §20.12 decision (e): the protected places check, on normalised paths only; and decision (a): the progress sink that
/// stops a permanent delete, and the $I record parser used as a put-back cross-check. Pure logic: no file is touched.
/// </summary>
public sealed class FilePlaceTests
{
    private const string Home = @"C:\Users\u";

    private static readonly KnownPlaces Places = new(
        [new("downloads", Home + @"\Downloads"), new("desktop", Home + @"\Desktop"), new("documents", @"C:\Users\u\OneDrive\Documents"),
         new("pictures", Home + @"\Pictures"), new("videos", @"D:\Videos"), new("music", Home + @"\Music"), new("temp", Home + @"\AppData\Local\Temp")],
        [new("windows", @"C:\Windows"), new("programfiles", @"C:\Program Files"), new("programfilesx86", @"C:\Program Files (x86)"),
         new("programdata", @"C:\ProgramData"), new("appdata", Home + @"\AppData\Roaming"), new(ProtectedTargets.LocalAppDataKey, Home + @"\AppData\Local"),
         new(ProtectedTargets.ProfileKey, Home)]);

    [Theory]
    [InlineData(Home + @"\Downloads\setup.exe", "downloads", "")]
    [InlineData(Home + @"\Downloads\Videos to sort\a.mp4", "downloads", "Videos to sort")]
    [InlineData(@"\\?\C:\users\U\downloads\x.zip", "downloads", "")]           // prefix and case are normalised
    [InlineData(@"C:\Users\u\OneDrive\Documents\Taxes\2019.pdf", "documents", "Taxes")] // a redirected known folder counts
    [InlineData(@"D:\Videos\clip.mkv", "videos", "")]
    [InlineData(Home + @"\AppData\Local\Temp\x\y.tmp", "temp", "x")]           // the temporary folder inside local AppData
    public void Allowed_StrictlyInsideAKnownFolderOrTemp(string path, string key, string parts)
    {
        var c = ProtectedTargets.FilePlace(path, Places);
        Assert.True(c.Allowed);
        Assert.Equal(key, c.FolderKey);
        Assert.Equal(parts, string.Join("\\", c.Parts));
    }

    [Theory]
    [InlineData(Home + @"\Downloads")]                 // the known folder itself
    [InlineData(Home + @"\Downloads\")]
    [InlineData(Home + @"\AppData\Local\Temp")]
    [InlineData(Home + @"\notes.txt")]                 // the profile root
    [InlineData(Home + @"\AppData\Roaming\App\x.db")]
    [InlineData(Home + @"\AppData\Local\App\cache")]
    [InlineData(@"C:\Windows\Temp\a.log")]
    [InlineData(@"C:\Program Files\App\app.exe")]
    [InlineData(@"C:\ProgramData\App\x")]
    [InlineData(@"C:\Users\other\Downloads\x.zip")]   // another profile
    [InlineData(@"C:\$Recycle.Bin\S-1-5\$R1.zip")]
    [InlineData(Home + @"\Downloads\System Volume Information\x")]
    [InlineData(Home + @"\Downloads\..\AppData\x")]    // never compared on a raw string
    [InlineData(@"\\server\share\Downloads\x")]
    [InlineData(@"Downloads\x")]
    [InlineData("")]
    [InlineData(null)]
    public void Protected_EverythingElse(string? path)
    {
        var c = ProtectedTargets.FilePlace(path, Places);
        Assert.False(c.Allowed);
        Assert.Equal(Windows.Actions.Protection.Protection.ProtectedCode, c.Refused!.Code);
    }

    [Fact]
    public void AKnownFolderRedirectedIntoARefusedPlace_AllowsNothing()
    {
        var odd = new KnownPlaces([new("downloads", @"C:\Windows\Downloads")], Places.Refused);
        Assert.False(ProtectedTargets.FilePlace(@"C:\Windows\Downloads\x.zip", odd).Allowed);
    }

    // ---------------------------------------------------------------- the progress sink (decision a)

    [Fact]
    public void Sink_CancelsADeleteWindowsWouldNotRecycle_BeforeItHappens()
    {
        var sink = new RecycleSink();
        Assert.Equal(RecycleSink.Cancelled, sink.PreDelete(0x0));
        Assert.Equal(RecycleKind.NotRecyclable, sink.Result(RecycleSink.Cancelled).Kind);

        var ok = new RecycleSink();
        Assert.Equal(0, ok.PreDelete(RecycleSink.RecycleIfPossible | 0x1));
    }

    [Fact]
    public void Sink_ASuccessWithoutABinItem_IsADeleteForGood()
    {
        var sink = new RecycleSink();
        sink.PreDelete(RecycleSink.RecycleIfPossible);
        sink.PostDelete(0, null);
        Assert.Equal(RecycleKind.DeletedForGood, sink.Result(0).Kind);
    }

    [Fact]
    public void Sink_ABinItem_IsMoved_AndFailuresAreClassified()
    {
        var sink = new RecycleSink();
        sink.PreDelete(RecycleSink.RecycleIfPossible);
        sink.PostDelete(0, @"C:\$Recycle.Bin\S-1\$RAB12.zip");
        var moved = sink.Result(0);
        Assert.Equal(RecycleKind.Moved, moved.Kind);
        Assert.Equal(@"C:\$Recycle.Bin\S-1\$RAB12.zip", moved.BinPath);

        RecycleKind After(int hr)
        {
            var s = new RecycleSink();
            s.PreDelete(RecycleSink.RecycleIfPossible);
            s.PostDelete(hr, null);
            return s.Result(hr).Kind;
        }
        Assert.Equal(RecycleKind.InUse, After(unchecked((int)0x80070020)));
        Assert.Equal(RecycleKind.InUse, After(unchecked((int)0x80070005)));
        Assert.Equal(RecycleKind.Gone, After(unchecked((int)0x80070002)));
        Assert.Equal(RecycleKind.Failed, After(unchecked((int)0x80004005)));
        // Nothing reported at all although the operation succeeded: never counted as moved.
        Assert.Equal(RecycleKind.Failed, new RecycleSink().Result(0).Kind);
    }

    // ---------------------------------------------------------------- $I record

    [Fact]
    public void InfoRecord_Version2IsRead_AnythingElseIsNot()
    {
        const string path = @"C:\Users\u\Downloads\b.zip";
        var deleted = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
        var chars = path.Length + 1;
        var bytes = new byte[28 + chars * 2];
        BitConverter.GetBytes(2L).CopyTo(bytes, 0);
        BitConverter.GetBytes(1234L).CopyTo(bytes, 8);
        BitConverter.GetBytes(deleted.ToFileTime()).CopyTo(bytes, 16);
        BitConverter.GetBytes(chars).CopyTo(bytes, 24);
        Encoding.Unicode.GetBytes(path).CopyTo(bytes, 28);

        var r = WindowsRecycleShell.ParseInfo(bytes)!;
        Assert.Equal(path, r.OriginalPath);
        Assert.Equal(1234, r.Size);
        Assert.Equal(deleted, r.DeletedAt);

        var v1 = (byte[])bytes.Clone();
        BitConverter.GetBytes(1L).CopyTo(v1, 0);
        Assert.Null(WindowsRecycleShell.ParseInfo(v1));
        Assert.Null(WindowsRecycleShell.ParseInfo(bytes[..30]));
    }
}
