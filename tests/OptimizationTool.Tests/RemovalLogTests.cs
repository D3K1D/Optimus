using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using OptimizationTool.Engine;
using OptimizationTool.Engine.Actions;
using OptimizationTool.Engine.Agent;
using OptimizationTool.Engine.Storage;
using OptimizationTool.Transport.Logging;
using OptimizationTool.Windows.Actions.Apps;
using OptimizationTool.Windows.Actions.Files;
using OptimizationTool.Windows.Actions.Protection;
using OptimizationTool.Windows.Reliability;

namespace OptimizationTool.Tests;

/// <summary>
/// Developer-log lines of the three removal actions (m9 §20.7): files.recycle (move, put back, Try again), program.uninstall
/// (parser refusals, protection, pin, launch, waiting, Check again, restart) and storage.folders / storage.tree (counts, refusals,
/// the node table, partial). Each line is checked by its text and site, and no line may carry a path, a file or folder name, a
/// program's name or publisher, or anything from an uninstall command: the fakes are fed such values on purpose ("jamie", a
/// profile path, "Contoso Jamie Tools"), and the scrubber knows no names, so a leak would show. Fakes and temp folders only:
/// nothing is recycled, restored or uninstalled on this PC.
/// </summary>
[Collection(AppLogCurrentCollection.Name)]
public sealed class RemovalLogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ot-tests", "removallog-" + Guid.NewGuid().ToString("N"));
    private readonly StringWriter _echo = new();

    /// <summary>Words that must never be in the log (names, paths, command text the fakes hold).</summary>
    private static readonly string[] Private =
    [
        "jamie", "Contoso", "Fabrikam", "unins000", "unins-", "SECRET", "taxes", "Old phone", "WhatsApp", "FakeProfile", "Downloads", "$R", "$I", "Recycle.Bin",
        @":\", @"\\", ".zip", ".pdf", ".exe", ".bat", ".dll",
    ];

    public RemovalLogTests()
    {
        Directory.CreateDirectory(_dir);
        AppLog.Open("host", null, devLog: false, _echo, makeCurrent: true, scrubber: LogScrubber.None);
    }

    public void Dispose()
    {
        AppLog.Open("none", null, devLog: false, makeCurrent: true);
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string[] Lines()
    {
        lock (_echo) return _echo.ToString().Split('\n');
    }

    /// <summary>The one line of <paramref name="site"/> holding <paramref name="text"/>, at <paramref name="level"/>.</summary>
    private string AssertLine(string site, string text, string level = "WARN")
    {
        var line = Assert.Single(Lines(), l => l.Contains("[" + site + "]", StringComparison.Ordinal) && l.Contains(text, StringComparison.Ordinal));
        Assert.Contains($" {level} ", line, StringComparison.Ordinal);
        return line;
    }

    private void AssertNoSite(string site) => Assert.DoesNotContain(Lines(), l => l.Contains("[" + site + "]", StringComparison.Ordinal));

    /// <summary>No path, name, program, publisher or command text, and nothing that identifies the PC or its user.</summary>
    private void AssertClean()
    {
        // Only the message part: "@src/..." locations carry the code's own file names (".cs"), which is expected.
        var log = string.Join("\n", Lines().Select(l => l.Split(" @src/")[0]));
        foreach (var bad in Private.Concat([_dir, Path.GetTempPath().TrimEnd('\\'), Environment.UserName, Environment.MachineName]))
            Assert.DoesNotContain(bad, log, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task Eventually(Func<bool> done)
    {
        for (var i = 0; i < 400 && !done(); i++) await Task.Delay(25);
    }

    // ================================================================ files.recycle: the handler

    private const string Mine = FakeDisk.Downloads + @"\jamie taxes 2025.pdf", Backup = FakeDisk.Downloads + @"\Old phone backup jamie.zip";

    private static (FakeDisk Disk, RecycleFilesHandler H) Recycler(IRecycleShell? shell = null)
    {
        var disk = new FakeDisk();
        return (disk, new RecycleFilesHandler(disk, shell ?? disk, () => disk.Now));
    }

    private static ActionExecution Exec(ActionResolution r) => new("plan-1", "h", r.Target, r.Before, r.After, null);

    [Fact]
    public void A_delete_for_good_logs_a_Warn_with_its_item_and_HRESULT_and_the_end_line_counts()
    {
        var (disk, h) = Recycler();
        disk.File(Mine, 1234);
        disk.File(Backup, 10);
        disk.RecycleAs[Backup] = RecycleKind.DeletedForGood;
        var o = h.Execute(Exec(h.Resolve(FakeDisk.Request(Mine, Backup))), null, CancellationToken.None);
        Assert.Equal("deleted_permanently", o.Code);
        AssertLine(ErrorSites.FilesDeletedPermanently, "files: item deleted permanently reason=deleted_permanently n=2 bytes=10 hr=0x00000000");
        AssertLine(ErrorSites.FilesRunEnded, "files: recycle ended state=indeterminate reason=deleted_permanently done=1 of=2 leftOut=0 bytes=1234", "INFO");
        AssertClean();
    }

    [Fact]
    public void A_sink_refusal_logs_noRecycleBin_and_a_failure_logs_its_HRESULT()
    {
        var (disk, h) = Recycler();
        disk.File(Mine);
        disk.File(Backup);
        disk.RecycleAs[Mine] = RecycleKind.NotRecyclable;
        disk.RecycleAs[Backup] = RecycleKind.Failed;
        var o = h.Execute(Exec(h.Resolve(FakeDisk.Request(Mine, Backup))), null, CancellationToken.None);
        Assert.Equal("failed", o.State);
        AssertLine(ErrorSites.FilesNotRecyclable, "files: recycle refused by the sink reason=noRecycleBin n=1 hr=0x80004005");
        AssertLine(ErrorSites.FilesRecycleFailed, "files: recycle failed reason=failed kind=Failed n=2 hr=0x80004005");
        AssertLine(ErrorSites.FilesRunEnded, "files: recycle ended state=failed reason=not_moved done=0 of=2 leftOut=1 bytes=0", "INFO");
        AssertClean();
    }

    [Fact]
    public void A_completed_recycle_logs_one_Info_with_counts_and_no_Warn()
    {
        var (disk, h) = Recycler();
        disk.File(Mine, 700);
        disk.File(Backup, 300);
        var o = h.Execute(Exec(h.Resolve(FakeDisk.Request(Mine, Backup))), null, CancellationToken.None);
        Assert.Equal("verified", o.State);
        AssertLine(ErrorSites.FilesRunEnded, "files: recycle ended state=verified reason=none done=2 of=2 leftOut=0 bytes=1000", "INFO");
        Assert.DoesNotContain(Lines(), l => l.Contains(" WARN ", StringComparison.Ordinal));
        AssertClean();
    }

    /// <summary>The bin's writer, failing every put back with access denied (the fake disk never fails one).</summary>
    private sealed class FailingPutBack(FakeDisk disk) : IRecycleShell
    {
        public RecycleAttempt Recycle(string path, Func<string?, bool> atDelete) => disk.Recycle(path, atDelete);
        public BinInfoRecord? ReadInfo(string binPath) => disk.ReadInfo(binPath);
        public ShellBinEntry? ShellEntry(string binPath) => disk.ShellEntry(binPath);
        public PutBackAttempt PutBack(string binPath, string originalPath, bool createParent, Func<bool> beforeMove) => new(PutBackKind.Failed, unchecked((int)0x80070005));
    }

    [Fact]
    public void A_put_back_that_fails_logs_its_HRESULT_and_a_put_back_that_works_logs_its_end()
    {
        var disk = new FakeDisk();
        var failing = new RecycleFilesHandler(disk, new FailingPutBack(disk), () => disk.Now);
        var working = new RecycleFilesHandler(disk, disk, () => disk.Now);
        disk.File(Mine, 50);
        disk.File(Backup, 70);
        var r = working.Resolve(FakeDisk.Request(Mine, Backup));
        var moved = working.Execute(Exec(r), null, CancellationToken.None);
        ActionResolution PutBack(RecycleFilesHandler h, int n) =>
            h.Resolve(h.PutBackRequest(r.Target, moved.Observed["records"]!.AsArray(), [n])! with { Undo = true });

        var o = failing.Execute(Exec(PutBack(failing, 1)), null, CancellationToken.None);
        Assert.Equal("failed", o.State);
        AssertLine(ErrorSites.FilesPutBackFailed, "files: put back failed reason=failed kind=Failed n=1 hr=0x80070005");
        AssertLine(ErrorSites.FilesRunEnded, "files: put back ended state=failed reason=not_put_back done=0 of=1 leftOut=0 bytes=0", "INFO");

        Assert.Equal("verified", working.Execute(Exec(PutBack(working, 2)), null, CancellationToken.None).State);
        AssertLine(ErrorSites.FilesRunEnded, "files: put back ended state=verified reason=none done=1 of=1 leftOut=0 bytes=70", "INFO");
        AssertClean();
    }

    // ================================================================ files.recycle: the real readers on a temp folder (nothing moved)

    [Fact]
    public void Native_an_unreadable_folder_and_a_missing_bin_record_log_their_exception_type_only()
    {
        var folder = Path.Combine(_dir, "jamie", "Old phone backup");
        Assert.Null(new WindowsRecycleFileSystem().Scan(folder, 10));
        AssertLine(ErrorSites.FilesScanUnreadable, "files: folder scan unreadable reason=DirectoryNotFoundException hr=0x80070003 seen=0");

        var bin = Path.Combine(_dir, "$Rjamie.pdf");
        File.WriteAllText(bin, "x");
        Assert.Null(new WindowsRecycleShell().ReadInfo(bin));
        AssertLine(ErrorSites.FilesBinRecord, "files: bin record unreadable reason=FileNotFoundException hr=0x80070002");
        AssertClean();
    }

    [Fact]
    public void Native_a_put_back_whose_folder_cannot_be_made_logs_the_exception_type_and_moves_nothing()
    {
        var bin = Path.Combine(_dir, "$Rjamie.pdf");
        File.WriteAllText(bin, "x");
        var blocker = Path.Combine(_dir, "jamie.txt");
        File.WriteAllText(blocker, "a file where a folder would be");
        var attempt = new WindowsRecycleShell().PutBack(bin, Path.Combine(blocker, "sub", "jamie taxes.pdf"), createParent: true, () => true);
        Assert.Equal(PutBackKind.Failed, attempt.Kind);
        Assert.True(File.Exists(bin));
        AssertLine(ErrorSites.FilesPutBackException, "files: put back threw reason=IOException hr=0x");
        AssertClean();
    }

    // ================================================================ files.recycle: through the engine

    private static IReadOnlyList<IAuditModule> Folders(params string[] paths) =>
    [
        new FakeModule("storage", [new FakeCollector(RecycleFilesHandler.EvidenceCollector, "storage", _ => Task.FromResult(new CollectorResult(
            [.. paths.Select((p, i) => new Fact(RecycleFilesHandler.ItemSubject + i, "Synthetic source", "measured", new JsonObject { ["path"] = p }, "An item.", null))],
            new CoverageReceipt("complete", paths.Length, null))), "Biggest folders and files")], []),
    ];

    private static async Task<(FakeDisk Disk, TestHost Host, Client C, string ReportId, List<string> Ids)> RecycleHost(string[] paths, Func<RecycleFilesHandler, IActionHandler>? wrap = null)
    {
        var disk = new FakeDisk();
        foreach (var p in paths) if (!disk.Entries.ContainsKey(p)) disk.File(p, 100);
        var handler = new RecycleFilesHandler(disk, disk, () => disk.Now);
        var host = TestHost.StartActions([new FakeActionModule(wrap?.Invoke(handler) ?? handler)], Folders(paths));
        var c = await host.ConnectAsync(minor: 3);
        var (scan, _) = await c.ScanAsync("audit.full");
        var reportId = scan.Str("reportId");
        var report = await c.Call("report.get", new JsonObject { ["reportId"] = reportId });
        var ids = paths.Select((_, i) => report["evidence"]!.AsArray().Single(e => e.Str("subject") == RecycleFilesHandler.ItemSubject + i).Str("id")).ToList();
        return (disk, host, c, reportId, ids);
    }

    private static Task<JsonObject> RecyclePreview(Client c, string reportId, IEnumerable<string> ids) => c.Call("action.preview", new JsonObject
    {
        ["idempotencyKey"] = Guid.NewGuid().ToString(), ["actionId"] = RecycleFilesHandler.Id, ["reportId"] = reportId,
        ["parameters"] = new JsonObject { ["items"] = new JsonArray([.. ids.Select(id => (JsonNode)new JsonObject { ["targetRef"] = new JsonObject { ["evidenceId"] = id } })]) },
    });

    private static JsonObject Key(JsonObject p)
    {
        p["idempotencyKey"] = Guid.NewGuid().ToString();
        return p;
    }

    [Fact]
    public async Task Engine_put_back_refusals_log_not_verified_and_not_undoable()
    {
        var (disk, host, c, reportId, ids) = await RecycleHost([Mine, Backup]);
        await using (host)
        {
            // Nothing moved (both in use): failed, so put back is ineligible not_verified.
            disk.RecycleAs[Mine] = RecycleKind.InUse;
            disk.RecycleAs[Backup] = RecycleKind.InUse;
            var failed = await Act.Approve(c, await RecyclePreview(c, reportId, ids));
            Assert.Equal("failed", failed.Str("state"));
            var refused = await c.Call("action.undo", Key(new JsonObject { ["operationId"] = failed.Str("operationId") }));
            Assert.Equal("not_verified", refused["ineligible"].Str("code"));
            AssertLine(ErrorSites.FilesPutBackRefused, $"files: put back refused op={failed.Str("operationId")} reason=not_verified");

            // Moved, then item 1 put back: asking for item 1 again is not_undoable.
            disk.RecycleAs.Clear();
            var moved = await Act.Approve(c, await RecyclePreview(c, reportId, ids));
            Assert.Equal("verified", moved.Str("state"));
            var operationId = moved.Str("operationId");
            await Act.Approve(c, await c.Call("action.undo", Key(new JsonObject { ["operationId"] = operationId, ["items"] = new JsonArray(1) })));
            Assert.Equal("not_undoable", (await c.Fails("action.undo", Key(new JsonObject { ["operationId"] = operationId, ["items"] = new JsonArray(1) }))).ErrorData.Str("reason"));
            AssertLine(ErrorSites.FilesPutBackRefused, $"files: put back refused op={operationId} reason=not_undoable n=1");
        }
        AssertClean();
    }

    [Fact]
    public async Task Engine_try_again_refusals_log_not_retryable_and_nothing_to_retry()
    {
        var (disk, host, c, reportId, ids) = await RecycleHost([Mine]);
        await using (host)
        {
            var verified = await Act.Approve(c, await RecyclePreview(c, reportId, ids));
            Assert.Equal("not_retryable", (await c.Fails("action.preview", Key(new JsonObject { ["retryOf"] = verified.Str("operationId") }))).ErrorData.Str("reason"));
            AssertLine(ErrorSites.FilesRetryRefused, $"files: try again refused op={verified.Str("operationId")} reason=not_retryable state=verified");

            // Deleted for good: indeterminate, and nothing is left that could be tried again.
            disk.File(Mine, 100);
            disk.RecycleAs[Mine] = RecycleKind.DeletedForGood;
            var deleted = await Act.Approve(c, await RecyclePreview(c, reportId, ids));
            Assert.Equal("indeterminate", deleted.Str("state"));
            Assert.Equal("nothing_to_retry", (await c.Fails("action.preview", Key(new JsonObject { ["retryOf"] = deleted.Str("operationId") }))).ErrorData.Str("reason"));
            AssertLine(ErrorSites.FilesRetryRefused, $"files: try again refused op={deleted.Str("operationId")} reason=nothing_to_retry");
        }
        AssertClean();
    }

    /// <summary>files.recycle whose per-item report the engine can't store (a state that is not text): progress only.</summary>
    private sealed class GarbledProgress(RecycleFilesHandler h) : IActionHandler, IItemListHandler
    {
        public string ActionId => h.ActionId;
        public string Version => h.Version;
        public string Label => h.Label;
        public string Privilege => h.Privilege;
        public bool SupportsUndo => h.SupportsUndo;
        public string Kind => h.Kind;
        public string Group => h.Group;
        public string What => h.What;
        public IReadOnlyList<string> Flags => h.Flags;
        public JsonObject? ParameterSchema => h.ParameterSchema;
        public bool TakesLease => h.TakesLease;
        public string? TargetKind => h.TargetKind;
        public Task<ActionResolution> ResolveAsync(ActionRequest request, CancellationToken ct) => h.ResolveAsync(request, ct);
        public Task<JsonObject> ReadTargetAsync(JsonObject target, CancellationToken ct) => h.ReadTargetAsync(target, ct);
        public Task<ActionOutcome> ExecuteAsync(ActionExecution execution, IProgress<string>? progress, CancellationToken ct) =>
            h.ExecuteAsync(execution with { ItemDone = item => execution.ItemDone?.Invoke(new JsonObject { ["n"] = item["n"]?.DeepClone(), ["state"] = 5 }) }, progress, ct);
        public ActionRequest? UndoRequest(JsonObject target, JsonObject before) => h.UndoRequest(target, before);
        public ActionRequest? PutBackRequest(JsonObject target, JsonArray records, IReadOnlyList<int>? wanted) => h.PutBackRequest(target, records, wanted);
        public ActionRequest? RetryRequest(JsonObject target, JsonArray items) => h.RetryRequest(target, items);
    }

    [Fact]
    public async Task Engine_an_item_progress_that_cannot_be_saved_logs_its_exception_type_and_the_run_still_ends()
    {
        var (_, host, c, reportId, ids) = await RecycleHost([Mine], h => new GarbledProgress(h));
        await using (host)
        {
            var op = await Act.Approve(c, await RecyclePreview(c, reportId, ids));
            Assert.Equal("verified", op.Str("state"));
            AssertLine(ErrorSites.FilesItemProgress, $"files: item progress not saved op={op.Str("operationId")} reason=InvalidOperationException");
        }
        AssertClean();
    }

    // ================================================================ program.uninstall: the handler

    private const string Exe = @"C:\Users\jamie\AppData\Local\Contoso Jamie Tools\unins000.exe";
    private const string KeyName = "Contoso Jamie Tools_is1";

    private sealed class Entries : IUninstallEntries
    {
        public RawUninstallEntry? Entry = Program($"\"{Exe}\" /SECRET=jamie@contoso.test");
        public Func<int, bool>? Throws;
        public Func<int, bool>? Gone;
        public int Reads;
        public RawUninstallEntry? Read(string scope, string keyName)
        {
            var n = Interlocked.Increment(ref Reads);
            if (Throws?.Invoke(n) == true) throw new IOException(@"C:\Users\jamie\NTUSER.DAT is locked by Contoso Jamie Tools");
            return Gone?.Invoke(n) == true ? null : Entry;
        }
    }

    private static RawUninstallEntry Program(string? command, string publisher = "Jamie Doe Software", bool expand = false) =>
        new("hkcu", KeyName, "Contoso Jamie Tools", publisher, "9.9.9-jamie", 2048, false, false, null, command, expand, @"C:\Users\jamie\AppData\Local\Contoso Jamie Tools");

    private sealed class Files : IProgramFiles
    {
        public readonly HashSet<string> Existing = new(StringComparer.OrdinalIgnoreCase)
        {
            Exe, @"C:\Program Files\A.exe", @"C:\Program Files\A.exe B\un.exe", @"D:\Jamie\un.exe", @"C:\Linked\Jamie\un.exe", @"C:\Windows\Jamie\un.exe",
        };
        public string Hash = new('e', 64);
        public ProgramSignature Signer = new("valid", "Jamie Doe Software");
        public bool Unopenable;
        public string WindowsFolder => @"C:\Windows";
        public string Expand(string text) => text;
        public bool IsFixedLocalDrive(string path) => char.ToUpperInvariant(path[0]) == 'C';
        public bool HasReparsePoint(string path) => path.StartsWith(@"C:\Linked", StringComparison.OrdinalIgnoreCase);
        public bool IsRegularFile(string path) => Existing.Contains(path);
        public IPinnedFile? OpenPinned(string path) => Unopenable || !Existing.Contains(path) ? null : new Pin(path, this);
        public ProgramSignature Signature(string path) => Signer;
        private sealed class Pin(string path, Files owner) : IPinnedFile
        {
            public string Path => path;
            public string? Sha256() => owner.Hash;
            public void Dispose() { }
        }
    }

    private sealed class Run : IUninstallerRun
    {
        public volatile bool Open = true;
        public bool StillOpen() => Open;
        public void Dispose() { }
    }

    private sealed class Launcher : IUninstallLauncher
    {
        public UninstallerStart Next = new("started");
        public Exception? Throw;
        public readonly Run Run = new();
        public UninstallerStart Start(IPinnedFile program, string arguments)
        {
            if (Throw is not null) throw Throw;
            return Next.Status == "started" ? Next with { Run = Run } : Next;
        }
    }

    private static readonly TargetEvidence Ev = new("ev-1", ProgramUninstallHandler.CollectorId, "apps.installed.0badc0de",
        new JsonObject { ["name"] = "Contoso Jamie Tools", ["scope"] = "hkcu", ["uninstall"] = new JsonObject { ["keyName"] = KeyName } }, null);

    private static ActionRequest Fresh() => new(ProgramUninstallHandler.Id, null, null, null) { Evidence = Ev };
    private static JsonObject Rt(JsonObject o) => (JsonObject)JsonNode.Parse(o.ToJsonString())!;
    private static ActionExecution UExec(ActionResolution r) => new("plan-1", "hash", Rt(r.Target), Rt(r.Before), Rt(r.After), null);

    private static (ProgramUninstallHandler H, Entries E, Files F, Launcher L) Uninstaller(TimeSpan? maxWait = null, TimeSpan? settle = null, string? own = null)
    {
        var e = new Entries();
        var f = new Files();
        var l = new Launcher();
        return (new ProgramUninstallHandler(e, f, l, NoSecurityProducts.Instance, poll: TimeSpan.FromMilliseconds(5),
            maxWait: maxWait ?? TimeSpan.FromSeconds(20), settle: settle ?? TimeSpan.FromMilliseconds(30), ownFolder: own), e, f, l);
    }

    public static TheoryData<string, bool, string> Refusals => new()
    {
        { "", false, "no_command" },
        { $"\"{Exe}\" " + new string('x', UninstallParser.MaxCommand), false, "too_long" },
        { $"\"{Exe}\" /SECRET \u0007", false, "control_chars" },
        { $"\"{Exe} /SECRET", false, "unclosed_quote" },
        { @"%LOCALAPPDATA%\Contoso Jamie Tools\unins000.exe /SECRET", false, "unexpanded" },
        { @"""\\jamie-pc\share\unins000.exe"" /SECRET", false, "network_path" },
        { "unins000.exe /SECRET=jamie", false, "relative_path" },
        { @"""C:/Users/jamie/unins000.exe""", false, "bad_path" },
        { @"cmd /c del C:\Users\jamie\SECRET", false, "refused_name" },
        { @"""C:\Users\jamie\unins000.bat""", false, "refused_extension" },
        { @"""C:\Users\jamie\unins000.dll""", false, "not_exe" },
        { @"""D:\Jamie\un.exe"" /SECRET", false, "not_fixed_drive" },
        { @"""C:\Linked\Jamie\un.exe"" /SECRET", false, "link_in_path" },
        { @"""C:\Users\jamie\unins-gone.exe""", false, "not_a_file" },
        { @"C:\Program Files\Nothing Jamie\unins.exe /SECRET", false, "no_program" },
        { @"C:\Program Files\A.exe B\un.exe /SECRET", false, "ambiguous" },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public void Uninstall_each_parser_refusal_logs_its_key(string command, bool expand, string key)
    {
        var (h, e, _, _) = Uninstaller();
        e.Entry = Program(command, expand: expand);
        var r = h.Resolve(Fresh());
        Assert.Equal("unsupported", r.IneligibleCode);
        AssertLine(ErrorSites.UninstallCommandRefused, $"uninstall: command refused reason={key} msi=no expand=no");
        AssertClean();
    }

    [Fact]
    public void Uninstall_every_parser_key_is_covered_and_under_windows_logs_as_protected()
    {
        Assert.Equal(UninstallParser.Refusals.Order(), Refusals.Select(r => (string)r[2]).Append("under_windows").Order());
        var (h, e, _, _) = Uninstaller();
        e.Entry = Program(@"""C:\Windows\Jamie\un.exe"" /SECRET");
        Assert.Equal("protected", h.Resolve(Fresh()).IneligibleCode);
        AssertLine(ErrorSites.UninstallProtected, "uninstall: protected reason=protected category=windows_uninstaller command=under_windows");
        AssertClean();
    }

    [Fact]
    public void Uninstall_protected_logs_the_category_never_the_program()
    {
        var (h, e, _, _) = Uninstaller();
        e.Entry = Program($"\"{Exe}\"", publisher: "Microsoft Windows");
        Assert.Equal("protected", h.Resolve(Fresh()).IneligibleCode);
        AssertLine(ErrorSites.UninstallProtected, "uninstall: protected reason=protected category=windows command=ok");

        var (own, _, _, _) = Uninstaller(own: @"C:\Users\jamie\AppData\Local\Contoso Jamie Tools");
        Assert.Equal("protected", own.Resolve(Fresh()).IneligibleCode);
        AssertLine(ErrorSites.UninstallProtected, "uninstall: protected reason=protected category=optimus");
        AssertClean();
    }

    [Fact]
    public void Uninstall_read_failures_at_preview_log_the_exception_type_and_never_its_message()
    {
        var (h, e, f, _) = Uninstaller();
        e.Throws = _ => true;
        Assert.Equal("read_failed", h.Resolve(Fresh()).IneligibleCode);
        AssertLine(ErrorSites.UninstallReadFailed, "uninstall: registration read failed reason=read_failed scope=hkcu ex=IOException");

        e.Throws = null;
        f.Unopenable = true;
        Assert.Equal("read_failed", h.Resolve(Fresh()).IneligibleCode);
        AssertLine(ErrorSites.UninstallReadFailed, "uninstall: uninstaller unreadable reason=read_failed opened=no");
        AssertClean();
    }

    [Fact]
    public async Task Uninstall_a_pin_mismatch_logs_which_part_at_the_recheck_and_at_the_start()
    {
        var (h, _, f, _) = Uninstaller();
        var r = h.Resolve(Fresh());
        Assert.True(r.Eligible, r.IneligibleMessage);
        f.Hash = new string('f', 64);
        Assert.Equal("changed_since", h.Resolve(new ActionRequest(ProgramUninstallHandler.Id, Rt(r.Target), null, null) { Recheck = true }).IneligibleCode);
        AssertLine(ErrorSites.UninstallPinMismatch, "uninstall: pin mismatch at recheck reason=changed_since parts=sha256");

        Assert.Equal("changed_since", (await h.ExecuteCoreAsync(UExec(r), null, CancellationToken.None)).Code);
        AssertLine(ErrorSites.UninstallPinMismatch, "uninstall: pin mismatch at start reason=changed_since part=sha256");

        f.Hash = new string('e', 64);
        f.Signer = new ProgramSignature("invalid", "Jamie Doe Software");
        Assert.Equal("changed_since", (await h.ExecuteCoreAsync(UExec(r), null, CancellationToken.None)).Code);
        AssertLine(ErrorSites.UninstallPinMismatch, "uninstall: pin mismatch at start reason=changed_since part=signature signature=invalid was=valid");
        AssertClean();
    }

    [Fact]
    public async Task Uninstall_not_started_logs_the_cause_and_its_Win32_error()
    {
        var (h, _, f, l) = Uninstaller();
        var r = h.Resolve(Fresh());

        l.Next = new UninstallerStart("cancelled", 1223);
        Assert.Equal("uac_cancelled", (await h.ExecuteCoreAsync(UExec(r), null, CancellationToken.None)).Code);
        AssertLine(ErrorSites.UninstallNotStarted, "uninstall: not started reason=uac_cancelled win32=1223");

        l.Next = new UninstallerStart("failed", 193);
        Assert.Equal("not_started", (await h.ExecuteCoreAsync(UExec(r), null, CancellationToken.None)).Code);
        AssertLine(ErrorSites.UninstallNotStarted, "uninstall: not started reason=not_started status=failed win32=193");

        l.Throw = new System.ComponentModel.Win32Exception(2, @"C:\Users\jamie\unins000.exe was not found");
        Assert.Equal("not_started", (await h.ExecuteCoreAsync(UExec(r), null, CancellationToken.None)).Code);
        AssertLine(ErrorSites.UninstallNotStarted, "status=failed win32=2 ex=Win32Exception");

        l.Throw = null;
        using (var cts = new CancellationTokenSource())
        {
            await cts.CancelAsync();
            Assert.Equal("cancelled", (await h.ExecuteCoreAsync(UExec(r), null, cts.Token)).Code);
        }
        AssertLine(ErrorSites.UninstallNotStarted, "uninstall: not started reason=cancelled");

        f.Unopenable = true;
        Assert.Equal("not_started", (await h.ExecuteCoreAsync(UExec(r), null, CancellationToken.None)).Code);
        AssertLine(ErrorSites.UninstallNotStarted, "uninstall: not started reason=not_started cause=not_opened");
        AssertClean();
    }

    [Fact]
    public async Task Uninstall_stop_waiting_and_the_time_limit_log_not_confirmed_with_their_cause()
    {
        var (h, _, _, _) = Uninstaller();
        var r = h.Resolve(Fresh());
        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(60)))
            Assert.Equal(ProgramUninstallHandler.NotConfirmed, (await h.ExecuteCoreAsync(UExec(r), null, cts.Token)).Code);
        AssertLine(ErrorSites.UninstallNotConfirmed, "uninstall: stopped waiting reason=not_confirmed cause=stop ms=");

        var (limited, _, _, _) = Uninstaller(maxWait: TimeSpan.FromMilliseconds(40));
        Assert.Equal(ProgramUninstallHandler.NotConfirmed, (await limited.ExecuteCoreAsync(UExec(limited.Resolve(Fresh())), null, CancellationToken.None)).Code);
        AssertLine(ErrorSites.UninstallNotConfirmed, "uninstall: stopped waiting reason=not_confirmed cause=max_wait ms=");
        AssertClean();
    }

    [Fact]
    public async Task Uninstall_still_installed_after_the_settle_logs_a_Warn()
    {
        var (h, _, _, l) = Uninstaller();
        var r = h.Resolve(Fresh());
        l.Run.Open = false;
        Assert.Equal("completed", (await h.ExecuteCoreAsync(UExec(r), null, CancellationToken.None)).State);
        AssertLine(ErrorSites.UninstallStillInstalled, "uninstall: still installed after the uninstaller closed reason=still_installed ms=");
        AssertClean();
    }

    [Fact]
    public async Task Uninstall_a_read_that_throws_while_waiting_is_logged_and_gone_ends_with_an_Info()
    {
        var (h, e, _, _) = Uninstaller();
        var r = h.Resolve(Fresh());
        var at = e.Reads;
        e.Throws = n => n == at + 2;
        e.Gone = n => n > at + 3;
        Assert.Equal("verified", (await h.ExecuteCoreAsync(UExec(r), null, CancellationToken.None)).State);
        AssertLine(ErrorSites.UninstallPollRead, "uninstall: registration read failed while waiting reason=IOException scope=hkcu");
        AssertLine(ErrorSites.UninstallEnded, "uninstall: done result=uninstalled ms=", "INFO");
        AssertClean();
    }

    // ================================================================ program.uninstall: Check again and a restart (engine)

    private sealed class EngineEntries : IUninstallEntries
    {
        public volatile bool Installed = true;
        public RawUninstallEntry? Read(string scope, string keyName) => Installed && scope == "hkcu" && keyName == KeyName ? Program($"\"{Exe}\" /SECRET") : null;
    }

    /// <summary>The real handler, fed the installed-apps evidence a targetRef would name.</summary>
    private sealed class Fed(ProgramUninstallHandler h) : IActionHandler
    {
        private IActionHandler I => h;
        public string ActionId => h.ActionId;
        public string Version => h.Version;
        public string Label => h.Label;
        public string Privilege => h.Privilege;
        public bool SupportsUndo => h.SupportsUndo;
        public string Kind => h.Kind;
        public string Group => h.Group;
        public string What => h.What;
        public IReadOnlyList<string> Flags => h.Flags;
        public JsonObject? ParameterSchema => h.ParameterSchema;
        public bool TakesLease => h.TakesLease;
        public string? TargetKind => h.TargetKind;
        public bool WaitsForUser => I.WaitsForUser;
        public ActionOutcome RecheckOutcome(JsonObject live, bool changed) => I.RecheckOutcome(live, changed);
        public Task<ActionResolution> ResolveAsync(ActionRequest request, CancellationToken ct) =>
            h.ResolveAsync(request.Recheck ? request : request with { Parameters = null, Evidence = Ev }, ct);
        public Task<JsonObject> ReadTargetAsync(JsonObject target, CancellationToken ct) => h.ReadTargetAsync(target, ct);
        public Task<ActionOutcome> ExecuteAsync(ActionExecution execution, IProgress<string>? progress, CancellationToken ct) => h.ExecuteAsync(execution, progress, ct);
        public ActionRequest? UndoRequest(JsonObject target, JsonObject before) => h.UndoRequest(target, before);
    }

    private static (TestHost Host, EngineEntries E) UninstallHost()
    {
        var e = new EngineEntries();
        var h = new ProgramUninstallHandler(e, new Files(), new Launcher(), NoSecurityProducts.Instance, poll: TimeSpan.FromMilliseconds(10), settle: TimeSpan.FromMilliseconds(40));
        return (TestHost.StartActions([new FakeActionModule(new Fed(h), new FakeScanHandler(new FakePc()))], elevation: new FakeElevation(), enableAdmin: true), e);
    }

    private static Task<JsonObject> Ended(Client c, string planId) =>
        c.WaitForEvent(e => e.Str("type") == "operation.state" && e["payload"].Str("planId") == planId
            && e["payload"].Str("state") is "verified" or "completed" or "failed" or "indeterminate");

    private static async Task<(JsonObject Plan, JsonObject Op)> Begin(Client c)
    {
        var plan = await Act.Preview(c, ProgramUninstallHandler.Id, scheme: null);
        Assert.Equal("awaiting_user", plan.Str("status"));
        var op = await Act.Approve(c, plan);
        await c.WaitForEvent(e => e.Str("type") == "operation.state" && e["payload"].Str("progress") == "Waiting for the uninstaller");
        return (plan, op);
    }

    private static JsonObject Op(JsonObject op) => new() { ["operationId"] = op.Str("operationId") };

    [Fact]
    public async Task Check_again_logs_its_outcome_and_a_refusal()
    {
        var (host, _) = UninstallHost();
        await using (host)
        {
            var c = await host.ConnectAsync(minor: 3);
            var (plan, op) = await Begin(c);
            await c.Call("operation.stop", Op(op));
            await Ended(c, plan.Str("planId"));
            AssertLine(ErrorSites.UninstallNotConfirmed, "uninstall: stopped waiting reason=not_confirmed cause=stop");
            Assert.Equal("completed", (await c.Call("operation.recheck", Op(op))).Str("state"));
            AssertLine(ErrorSites.ActionCheckAgain, $"action: check again {op.Str("operationId")} ended state=completed", "INFO");
            Assert.Equal("not_recheckable", (await c.Fails("operation.recheck", Op(op))).ErrorData.Str("reason"));
            AssertLine(ErrorSites.ActionCheckAgain, $"action: check again {op.Str("operationId")} refused reason=not_recheckable state=completed");
        }
        AssertClean();
    }

    [Fact]
    public async Task A_restart_while_waiting_logs_not_confirmed()
    {
        var (host, e) = UninstallHost();
        await using (host)
        {
            var c = await host.ConnectAsync(minor: 3);
            var (plan, op) = await Begin(c);
            e.Installed = false;
            await Ended(c, plan.Str("planId"));
            await host.StopAsync();
            using (var conn = new SqliteConnection($"Data Source={Path.Combine(host.DataDir, Store.FileName)};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    UPDATE operations SET state = 'attempted', body = json_set(body, '$.state', 'attempted', '$.receipt', json('null'), '$.error', json('null')) WHERE operation_id = $o;
                    DELETE FROM operation_steps WHERE operation_id = $o AND state NOT IN ('prepared', 'attempted');
                    UPDATE action_plans SET status = 'running', body = json_set(body, '$.status', 'running') WHERE plan_id = $p;
                    """;
                cmd.Parameters.AddWithValue("$o", op.Str("operationId"));
                cmd.Parameters.AddWithValue("$p", plan.Str("planId"));
                cmd.ExecuteNonQuery();
            }
            e.Installed = true;
            await host.RestartAsync();
            var c2 = await host.ConnectAsync(minor: 3);
            Assert.Equal("indeterminate", (await c2.Call("operation.get", Op(op))).Str("state"));
            AssertLine(ErrorSites.ActionReconcileNotConfirmed, $"action: reconcile {op.Str("operationId")} waiting action reason=not_confirmed was=");
        }
        AssertClean();
    }

    // ================================================================ storage.tree and storage.folders

    /// <summary>The fake tree, with folders that can't be read and items that are gone.</summary>
    private sealed class Flaky(FakeUserFiles inner) : IUserFiles
    {
        public readonly HashSet<string> Unreadable = new(StringComparer.OrdinalIgnoreCase), Gone = new(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyList<UserPlace> Places() => inner.Places();
        public IEnumerable<FileEntry> List(string folder)
        {
            lock (Unreadable)
                if (Unreadable.Contains(folder)) throw new UnauthorizedAccessException($"Access to {folder} (jamie) is denied.");
            return inner.List(folder);
        }
        public FileEntry? Stat(string path)
        {
            lock (Unreadable) if (Gone.Contains(path)) return null;
            return inner.Stat(path);
        }
        public bool LastAccessRecorded => inner.LastAccessRecorded;
    }

    private static string Dl => FakeUserFiles.Root + @"\Downloads";

    private static FakeUserFiles JamiesFolders()
    {
        var fs = StorageFoldersTests.World();
        fs.File(Dl + @"\jamie taxes 2025.pdf", 1L << 20);
        fs.File(Dl + @"\Old phone backup 2023\WhatsApp\jamie voice.opus", 1L << 20);
        return fs;
    }

    private static async Task<(TestHost Host, Client C, string ReportId, string CardId)> TreeHost(IUserFiles fs)
    {
        var host = TestHost.StartAgent(StorageFoldersTests.Options(fs), StorageFoldersTests.Modules());
        var c = await host.ConnectAsync();
        var reportId = await AgentSetup.Report(c);
        var f = await c.Call("followup.get", new JsonObject { ["reportId"] = reportId });
        var card = new[] { f["card"] }.Concat(f["upcoming"]!.AsArray()).OfType<JsonObject>().First(x => x.Str("category") == "storage");
        return (host, c, reportId, card.Str("id"));
    }

    private static JsonObject TreeP(string reportId, string cardId, string? node = null)
    {
        var p = new JsonObject { ["reportId"] = reportId, ["cardId"] = cardId };
        if (node is not null) p["node"] = node;
        return p;
    }

    private static async Task<JsonObject> Settled(Client c, JsonObject p)
    {
        for (var i = 0; i < 500; i++)
        {
            var r = await c.Call("storage.tree", (JsonObject)p.DeepClone());
            if (!(bool)r["counting"]!) return r;
            await Task.Delay(10);
        }
        throw new TimeoutException("The tree kept counting.");
    }

    private static string RowId(JsonObject level, string name) => level["items"]!.AsArray().OfType<JsonObject>().Single(i => i.Str("name") == name).Str("id");

    [Fact]
    public async Task Tree_node_gone_and_unreadable_are_logged_by_node_id_only()
    {
        var fs = new Flaky(JamiesFolders());
        var (host, c, reportId, cardId) = await TreeHost(fs);
        await using (host)
        {
            var top = await Settled(c, TreeP(reportId, cardId));
            var downloads = RowId(top, "Downloads");
            var videos = RowId(top, "Videos");
            lock (fs.Unreadable) fs.Unreadable.Add(Dl);
            Assert.Equal("unreadable", (await c.Fails("storage.tree", TreeP(reportId, cardId, downloads))).ErrorData.Str("reason"));
            AssertLine(ErrorSites.StorageTreeRefused, $"storage: tree refused reason=unreadable node={downloads} ex=UnauthorizedAccessException hr=0x80070005");

            lock (fs.Unreadable) fs.Gone.Add(FakeUserFiles.Root + @"\Videos");
            Assert.Equal("node_gone", (await c.Fails("storage.tree", TreeP(reportId, cardId, videos))).ErrorData.Str("reason"));
            AssertLine(ErrorSites.StorageTreeRefused, $"storage: tree refused reason=node_gone node={videos}");
        }
        AssertClean();
    }

    [Fact]
    public async Task Tree_a_count_that_meets_an_unreadable_folder_logs_counts_only()
    {
        var fs = new Flaky(JamiesFolders());
        fs.Unreadable.Add(Dl + @"\Old phone backup 2023\WhatsApp");
        var (host, c, reportId, cardId) = await TreeHost(fs);
        await using (host)
        {
            var top = await Settled(c, TreeP(reportId, cardId));
            Assert.True((bool)top["items"]!.AsArray().OfType<JsonObject>().Single(i => i.Str("name") == "Downloads")["atLeast"]!);
            AssertLine(ErrorSites.StorageCountStopped, "storage: count stopped early reason=unreadable bytes=");
            AssertNoSite(ErrorSites.StorageNodesCleared);
        }
        AssertClean();
    }

    [Fact]
    public async Task Tree_a_full_node_table_logs_once_when_it_is_cleared()
    {
        var inner = new FakeUserFiles().Place(UserPlaces.Downloads);
        for (var i = 0; i < 20_001; i++) inner.File($@"{Dl}\jamie-{i:00000}.zip", 1);
        var (host, c, reportId, cardId) = await TreeHost(inner);
        await using (host)
        {
            var top = await Settled(c, TreeP(reportId, cardId));
            await c.Call("storage.tree", TreeP(reportId, cardId, RowId(top, "Downloads")));
            AssertLine(ErrorSites.StorageNodesCleared, "storage: node table full, cleared nodes=20000 max=20000");
        }
        AssertClean();
    }

    [Fact]
    public async Task Folders_check_ending_partial_logs_counts_only()
    {
        var fs = new Flaky(JamiesFolders());
        fs.Unreadable.Add(Dl + @"\Old phone backup 2023\WhatsApp");
        var r = await new UserFoldersCollector(fs, () => IdentityFilter.Local("jamie", "JAMIE-PC", null)).CollectAsync(default);
        Assert.Equal("partial", r.Coverage.Status);
        AssertLine(ErrorSites.StorageFoldersPartial, "storage: folders read partial places=7 partial=1 items=");

        var full = await new UserFoldersCollector(JamiesFolders(), () => IdentityFilter.Local("jamie", "JAMIE-PC", null)).CollectAsync(default);
        Assert.Equal("complete", full.Coverage.Status);
        Assert.Single(Lines(), l => l.Contains("[" + ErrorSites.StorageFoldersPartial + "]", StringComparison.Ordinal));
        AssertClean();
    }
}
