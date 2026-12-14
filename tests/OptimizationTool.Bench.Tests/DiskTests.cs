using System.Diagnostics;
using OptimizationTool.Bench.Disk;

namespace OptimizationTool.Bench.Tests;

/// <summary>
/// Disk part logic on a fake disk (<see cref="FakeDiskIo"/>), so the result never depends on how fast the test machine's
/// disk is. The same paths on the real disk are in <see cref="DiskLiveTests"/>.
/// </summary>
public class DiskTests
{
    /// <summary>16 MiB file, short phases, no free-space reserve.</summary>
    internal static DiskOptions Tiny(TimeSpan? phase = null) => new(
        MaxBytes: 16L << 20, MinWriteBytes: 4L << 20, WriteTime: phase ?? TimeSpan.FromMilliseconds(400),
        MinReadBytes: 1L << 20, ReadTime: phase ?? TimeSpan.FromMilliseconds(300),
        MinRandIos: 20, RandTime: phase ?? TimeSpan.FromMilliseconds(300), FreeReserveBytes: 0, RepeatTime: TimeSpan.FromMilliseconds(400));

    private static RunCommand Disk(string? folder, string? repeat = null) => new("disk", "1", folder, null, null, repeat);

    [Fact]
    public void Tiny_run_reports_all_phases_and_closes_the_file_after_draining()
    {
        using var dir = new TempFolder();
        var io = new FakeDiskIo();
        var r = new DiskPart(Tiny(), io).Run(Ctx.For(Disk(dir.Path), new EventSink()));
        Assert.Equal(["seqWrite", "seqRead", "rand4k"], r.Subtests.Select(s => s.Id));
        Assert.All(r.Subtests, s => Assert.True(s.Value > 0));
        var info = r.Info.ToDictionary(k => k.Key, k => k.Value);
        Assert.Equal(16L << 20, info["written"]);
        Assert.Equal(FakeDiskIo.Volume, info["volume"]);
        var file = Assert.Single(io.Files);
        Assert.Equal(dir.Path, Path.GetDirectoryName(file.Path));
        Assert.Matches("^ot-bench-[0-9a-f]{32}\\.tmp$", Path.GetFileName(file.Path));
        Assert.True(file.Disposed);
        Assert.Equal(0, file.InFlightAtClose);
    }

    [Fact]
    public void Stop_cancels_in_flight_io_drains_it_and_closes_the_file()
    {
        using var dir = new TempFolder();
        using var cts = new CancellationTokenSource();
        var io = new FakeDiskIo(hangUntilCancelled: true);
        Exception? thrown = null;
        var t = new Thread(() =>
        {
            try { new DiskPart(Tiny(TimeSpan.FromSeconds(30)), io).Run(Ctx.For(Disk(dir.Path), null, cts.Token)); }
            catch (Exception ex) { thrown = ex; }
        });
        t.Start();
        Assert.True(io.IoStarted.Wait(TimeSpan.FromSeconds(10)), "no I/O started");
        var sw = Stopwatch.StartNew();
        cts.Cancel();
        // The fake's I/O ends the moment it is cancelled, so the part has nothing slow left to wait for. The bound is
        // measured from the cancel and stays under the part's own 5 s drain limit, so a missed cancel still fails here.
        Assert.True(t.Join(TimeSpan.FromSeconds(4)), "disk part did not stop after cancel");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(4), sw.Elapsed.ToString());
        Assert.IsAssignableFrom<OperationCanceledException>(thrown);
        var file = Assert.Single(io.Files);
        Assert.True(file.Disposed);
        Assert.Equal(0, file.InFlightAtClose);
    }

    [Fact]
    public void Refuses_when_free_space_would_drop_under_the_reserve()
    {
        using var dir = new TempFolder();
        var io = new FakeDiskIo(freeBytes: 64UL << 20);
        var o = Tiny() with { FreeReserveBytes = 1L << 30 };
        var ex = Assert.Throws<BenchFailedException>(() => new DiskPart(o, io).Run(Ctx.For(Disk(dir.Path))));
        Assert.Equal("needs_space", ex.Reason);
        Assert.Empty(io.Files);
    }

    [Fact]
    public void Missing_minimum_is_too_slow()
    {
        using var dir = new TempFolder();
        var io = new FakeDiskIo();
        var o = Tiny() with { MinWriteBytes = 1L << 40 };
        var ex = Assert.Throws<BenchFailedException>(() => new DiskPart(o, io).Run(Ctx.For(Disk(dir.Path))));
        Assert.Equal("too_slow", ex.Reason);
        Assert.Equal("seqWrite", ex.Subtest);
        Assert.True(Assert.Single(io.Files).Disposed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("relative\\path")]
    [InlineData("C:\\definitely-not-here-ot-bench-0f3c")]
    public void Bad_folder_is_error(string? folder)
    {
        var io = new FakeDiskIo();
        var ex = Assert.Throws<BenchFailedException>(() => new DiskPart(Tiny(), io).Run(Ctx.For(Disk(folder))));
        Assert.Equal("error", ex.Reason);
        Assert.Empty(io.Files);
    }

    [Fact]
    public void Repeat_runs_only_the_asked_subtest()
    {
        using var dir = new TempFolder();
        var io = new FakeDiskIo();
        var r = new DiskPart(Tiny(), io).Run(Ctx.For(Disk(dir.Path, "rand4k")));
        Assert.Equal("rand4k", Assert.Single(r.Subtests).Id);
        var file = Assert.Single(io.Files);
        Assert.True(file.BytesWritten > 0, "the file is still prepared by an (unscored) write");
        Assert.NotEmpty(file.ReadSizes);
        Assert.All(file.ReadSizes, n => Assert.Equal(4096, n)); // only 4 KiB random reads: no sequential read phase
        Assert.True(file.Disposed);
    }

    [Fact]
    public void Open_failure_is_error()
    {
        using var dir = new TempFolder();
        var io = new FakeDiskIo(openFails: true);
        var ex = Assert.Throws<BenchFailedException>(() => new DiskPart(Tiny(), io).Run(Ctx.For(Disk(dir.Path))));
        Assert.Equal("error", ex.Reason);
    }
}

/// <summary>
/// The disk part on this machine's real disk, inside a temp test folder: delete-on-close, real stop latency and real
/// throughput minimums. Excluded from CI (slow shared runners miss the minimums); run on a dev PC.
/// </summary>
[Trait("Category", "Live")]
public class DiskLiveTests
{
    private static RunCommand Disk(string? folder, string? repeat = null) => new("disk", "1", folder, null, null, repeat);

    [Fact]
    public void Tiny_run_reports_all_phases_and_leaves_no_file()
    {
        using var dir = new TempFolder();
        var r = new DiskPart(DiskTests.Tiny()).Run(Ctx.For(Disk(dir.Path), new EventSink()));
        Assert.Equal(["seqWrite", "seqRead", "rand4k"], r.Subtests.Select(s => s.Id));
        Assert.All(r.Subtests, s => Assert.True(s.Value > 0));
        var info = r.Info.ToDictionary(k => k.Key, k => k.Value);
        Assert.Equal(16L << 20, info["written"]);
        Assert.Matches("^[A-Z]:", (string)info["volume"]);
        Assert.Empty(Directory.EnumerateFileSystemEntries(dir.Path));
    }

    [Fact]
    public void File_exists_only_while_the_handle_is_open()
    {
        using var dir = new TempFolder();
        using var cts = new CancellationTokenSource();
        var sawFile = false;
        var part = new DiskPart(DiskTests.Tiny(TimeSpan.FromSeconds(5)));
        var t = new Thread(() =>
        {
            try { part.Run(Ctx.For(Disk(dir.Path), null, cts.Token)); }
            catch (OperationCanceledException) { }
        });
        t.Start();
        var until = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < until && !sawFile)
        {
            sawFile = Directory.EnumerateFiles(dir.Path, "ot-bench-*.tmp").Any();
            Thread.Sleep(10);
        }
        var sw = Stopwatch.StartNew();
        cts.Cancel();
        Assert.True(t.Join(TimeSpan.FromSeconds(1)), "disk part did not stop within 1 s");
        Assert.True(sawFile);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1));
        Assert.Empty(Directory.EnumerateFileSystemEntries(dir.Path));
    }

    [Fact]
    public void Repeat_runs_only_the_asked_subtest()
    {
        using var dir = new TempFolder();
        var r = new DiskPart(DiskTests.Tiny()).Run(Ctx.For(Disk(dir.Path, "rand4k")));
        Assert.Equal("rand4k", Assert.Single(r.Subtests).Id);
        Assert.Empty(Directory.EnumerateFileSystemEntries(dir.Path));
    }
}

/// <summary>
/// In-memory stand-in for the disk: every I/O takes about one timer tick (or, with hangUntilCancelled, waits until the
/// part cancels it) and is recorded. Nothing is written to disk.
/// </summary>
internal sealed class FakeDiskIo(ulong freeBytes = 1UL << 40, bool hangUntilCancelled = false, bool openFails = false) : IDiskIo
{
    public const string Volume = "T:";
    private readonly Lock _lock = new();
    private readonly List<FakeDiskFile> _files = [];
    public readonly ManualResetEventSlim IoStarted = new(false);

    public IReadOnlyList<FakeDiskFile> Files { get { lock (_lock) return [.. _files]; } }

    public string? VolumeOf(string folder) => Volume;

    public bool TryGetFreeBytes(string folder, out ulong free)
    {
        free = freeBytes;
        return true;
    }

    public IDiskFile? Create(string path)
    {
        if (openFails) return null;
        var f = new FakeDiskFile(path, hangUntilCancelled, IoStarted);
        lock (_lock) _files.Add(f);
        return f;
    }
}

internal sealed class FakeDiskFile(string path, bool hangUntilCancelled, ManualResetEventSlim ioStarted) : IDiskFile
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<int> _reads = new();
    private int _inFlight;
    private long _written;

    public string Path { get; } = path;
    public int SectorAlignment => 4096;
    public bool Disposed { get; private set; }
    /// <summary>Operations still running when the part closed the file; must be 0 (the part drains before closing).</summary>
    public int InFlightAtClose { get; private set; } = -1;
    public long BytesWritten => Interlocked.Read(ref _written);
    public IReadOnlyCollection<int> ReadSizes => [.. _reads];

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, long offset, CancellationToken ct)
    {
        await Io(ct);
        Interlocked.Add(ref _written, buffer.Length);
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, long offset, CancellationToken ct)
    {
        await Io(ct);
        _reads.Enqueue(buffer.Length);
        return buffer.Length;
    }

    private async Task Io(CancellationToken ct)
    {
        Interlocked.Increment(ref _inFlight);
        try
        {
            ioStarted.Set();
            await Task.Delay(hangUntilCancelled ? Timeout.Infinite : 1, ct).ConfigureAwait(false);
        }
        finally { Interlocked.Decrement(ref _inFlight); }
    }

    public void Dispose()
    {
        InFlightAtClose = Volatile.Read(ref _inFlight);
        Disposed = true;
    }
}
