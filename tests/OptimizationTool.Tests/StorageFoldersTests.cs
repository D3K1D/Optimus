using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OptimizationTool.Engine;
using OptimizationTool.Engine.Agent;
using OptimizationTool.Engine.Storage;

namespace OptimizationTool.Tests;

/// <summary>
/// m9 §20.7 the storage.folders check: the user's own folders and the temporary folder, biggest items first within the time,
/// entry, depth and count bounds; the projection never carries a path; names are aliases unless the task shares names (and
/// then only names that passed the never-store rules and the identity filter). Fake file tree only (§0.7).
/// </summary>
public class StorageFoldersTests
{
    private const long MiB = 1L << 20, GiB = 1L << 30;
    private static readonly IReadOnlyList<LocalIdentity> Ids = IdentityFilter.Local("tester", "FAKE-PC", null);
    private static string Dl => FakeUserFiles.Root + @"\Downloads";

    internal static FakeUserFiles World()
    {
        var fs = new FakeUserFiles();
        foreach (var place in UserPlaces.All.Where(p => p != UserPlaces.Temp)) fs.Place(place);
        fs.Place(UserPlaces.Temp, FakeUserFiles.Root + @"\AppData\Local\Temp");
        fs.File(Dl + @"\Old phone backup 2023\DCIM\photo-a.jpg", 6 * GiB, write: FakeUserFiles.Old);
        fs.File(Dl + @"\Old phone backup 2023\DCIM\photo-b.jpg", 3 * GiB, write: FakeUserFiles.Old);
        fs.File(Dl + @"\Old phone backup 2023\WhatsApp\voice.opus", 700 * MiB);
        fs.File(Dl + @"\setup-installer.exe", 1200 * MiB, write: FakeUserFiles.Recent, access: FakeUserFiles.Recent);
        fs.File(Dl + @"\tester taxes 2025.pdf", 900 * MiB); // names this PC's user: never kept as a name
        fs.File(FakeUserFiles.Root + @"\Videos\Holiday.mp4", 2 * GiB);
        fs.File(FakeUserFiles.Root + @"\AppData\Local\Temp\cache.tmp", 400 * MiB);
        return fs;
    }

    private static async Task<CollectorResult> Collect(FakeUserFiles fs, TimeSpan? budget = null) =>
        await new UserFoldersCollector(fs, () => Ids) { Budget = budget ?? UserFoldersCollector.WalkTime }.CollectAsync(default);

    private static List<JsonObject> Items(CollectorResult r) =>
        r.Facts.Where(f => f.Subject.StartsWith("folders.item.", StringComparison.Ordinal)).Select(f => (JsonObject)f.Value).ToList();

    private static List<ProjectedEvidence> Project(CollectorResult r, bool names, IAliasMap? aliases = null)
    {
        aliases ??= new AliasMap();
        return r.Facts.Select((f, i) => EvidenceProjection.Project(new EvidenceItem($"ev-{i}", f.Subject, UserFoldersCollector.CollectorId, "storage", f.Value.DeepClone(),
            f.Display, "2026-11-27T10:00:00Z"), aliases, new ShareOptions(names), f.Quality, f.Sensitivity)).OfType<ProjectedEvidence>().ToList();
    }

    [Fact]
    public async Task Check_ListsTheBiggestItems_BiggestFirst_AtOneOrTwoLevels()
    {
        var r = await Collect(World());
        Assert.Equal("complete", r.Coverage.Status);
        var items = Items(r);
        var sizes = items.Select(i => (long)i["bytes"]!).ToList();
        Assert.Equal(sizes.OrderDescending(), sizes);
        Assert.All(items, i => Assert.InRange((int)i["depth"]!, 1, UserFoldersCollector.MaxDepth));
        Assert.Equal(["folders.item.01", "folders.item.02"], r.Facts.Where(f => f.Subject.StartsWith("folders.item.", StringComparison.Ordinal)).Take(2).Select(f => f.Subject));
        var top = items[0];
        Assert.Equal("folder", top.Str("kind"));
        Assert.Equal(UserPlaces.Downloads, top.Str("place"));
        Assert.Equal(1, (int)top["depth"]!);
        Assert.Equal(9 * GiB + 700 * MiB, (long)top["bytes"]!);
        Assert.Equal(3, (long)top["files"]!);
        Assert.Equal(FileTypes.Image, top.Str("typeClass"));
        Assert.Equal("Old phone backup 2023", top.Str("name"));
        Assert.Contains(items, i => i.Str("kind") == "folder" && (int)i["depth"]! == 2 && (long)i["bytes"]! == 9 * GiB); // DCIM, one level down
        var installer = items.Single(i => i.Str("name") == "setup-installer.exe");
        Assert.Equal(FileTypes.Installer, installer.Str("typeClass"));
        Assert.Null(installer["files"]);
        Assert.Contains(items, i => i.Str("place") == UserPlaces.Temp && i.Str("typeClass") == FileTypes.Partial);
        // The real path is kept for the host (a targetRef resolves to it), never the projection.
        Assert.Equal(Dl + @"\Old phone backup 2023", top.Str("path"));

        var summary = (JsonObject)r.Facts.Single(f => f.Subject == "folders.summary").Value;
        Assert.True((bool)summary["complete"]!);
        Assert.Equal(7, (int)summary["places"]!);
        var downloads = (JsonObject)r.Facts.Single(f => f.Subject == "folders.summary.downloads").Value;
        Assert.Equal(9 * GiB + 700 * MiB + 1200 * MiB + 900 * MiB, (long)downloads["bytes"]!);
    }

    [Fact]
    public async Task Check_KeepsAtMostFortyItems_AndNothingDeeperThanTwoLevels()
    {
        var fs = new FakeUserFiles().Place(UserPlaces.Downloads);
        for (var i = 0; i < 60; i++) fs.File($@"{Dl}\file-{i:00}.zip", (100 + i) * MiB);
        fs.File(Dl + @"\a\b\c\huge.iso", 50 * GiB); // three levels down: a and a\b are listed, c and the file are not
        var items = Items(await Collect(fs));
        Assert.Equal(UserFoldersCollector.MaxItems, items.Count);
        Assert.Equal(Dl + @"\a", items[0].Str("path"));
        Assert.Equal(Dl + @"\a\b", items[1].Str("path"));
        Assert.Equal(FileTypes.DiskImage, items[0].Str("typeClass"));
        Assert.DoesNotContain(items, i => i.Str("path").EndsWith(@"\c", StringComparison.Ordinal) || i.Str("path").EndsWith(".iso", StringComparison.Ordinal));
        Assert.Equal("file-59.zip", items[2].Str("name"));
    }

    [Fact]
    public async Task Check_CloudAndLinkItems_AreListedAsSuch_AndNeverOpened()
    {
        var fs = new FakeUserFiles().Place(UserPlaces.Downloads).Place(UserPlaces.Documents, extra: FileEntry.Pinned); // Documents in OneDrive
        fs.Folder(Dl + @"\Linked", FileAttributes.ReparsePoint);
        fs.File(Dl + @"\Linked\target.bin", 10 * GiB); // behind the junction: must not be counted
        fs.File(Dl + @"\online-only.mkv", 5 * GiB, FileEntry.RecallOnDataAccess | FileAttributes.ReparsePoint);
        fs.File(Dl + @"\local.mkv", 1 * GiB);
        fs.File(FakeUserFiles.Root + @"\Documents\report.docx", 3 * GiB);
        var r = await Collect(fs);
        Assert.DoesNotContain(fs.Listed, p => p.EndsWith(@"\Linked", StringComparison.Ordinal) || p.EndsWith(@"\Documents", StringComparison.Ordinal));
        var items = Items(r);
        var link = items.Single(i => i.Str("path").EndsWith(@"\Linked", StringComparison.Ordinal));
        Assert.True((bool)link["link"]!);
        Assert.Equal(0, (long)link["bytes"]!);
        var cloud = items.Single(i => i.Str("name") == "online-only.mkv");
        Assert.True((bool)cloud["cloud"]!);
        Assert.False((bool)cloud["link"]!);
        Assert.Equal(0, (long)cloud["bytes"]!);
        var documents = (JsonObject)r.Facts.Single(f => f.Subject == "folders.summary.documents").Value;
        Assert.True((bool)documents["cloud"]!);
        Assert.Null(documents["bytes"]);
        var downloads = (JsonObject)r.Facts.Single(f => f.Subject == "folders.summary.downloads").Value;
        Assert.Equal(1 * GiB, (long)downloads["bytes"]!);
        Assert.Equal(1, (int)downloads["cloudItems"]!);
        Assert.Equal(1, (int)downloads["links"]!);
    }

    [Fact]
    public async Task Check_WindowsCompatibilityJunctions_AreSkippedEntirely_NeverFollowedOrCounted()
    {
        const FileAttributes Legacy = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System;
        var docs = FakeUserFiles.Root + @"\Documents";
        var fs = new FakeUserFiles().Place(UserPlaces.Documents);
        fs.Folder(docs + @"\My Music", Legacy);                 // a legacy junction (to Music): Windows' own, not the user's
        fs.File(docs + @"\My Music\song.flac", 2 * GiB);         // behind it: never read
        fs.Folder(docs + @"\Linked", FileAttributes.ReparsePoint); // a link the user made: shown as a link
        fs.File(docs + @"\notes.docx", 10 * MiB);
        var r = await Collect(fs);
        Assert.DoesNotContain(fs.Listed, p => p.EndsWith(@"\My Music", StringComparison.Ordinal));
        Assert.DoesNotContain(Items(r), i => i.Str("path").EndsWith(@"\My Music", StringComparison.Ordinal));
        var documents = (JsonObject)r.Facts.Single(f => f.Subject == "folders.summary.documents").Value;
        Assert.Equal(1, (int)documents["links"]!);
        Assert.Equal(10 * MiB, (long)documents["bytes"]!);
        Assert.Equal("complete", r.Coverage.Status);
    }

    [Fact]
    public async Task Check_LastUsed_IsKeptToTheHourOnly()
    {
        // Windows writes last access lazily, up to about an hour late: never a finer time than the hour.
        var fs = new FakeUserFiles().Place(UserPlaces.Downloads);
        fs.File(Dl + @"\a.zip", 10 * MiB, access: new DateTime(2026, 11, 20, 9, 47, 31, DateTimeKind.Utc));
        var item = Items(await Collect(fs)).Single();
        Assert.Equal("2026-11-20T09:00:00Z", item.Str("lastAccess"));
        Assert.Equal("2023-04-12T10:00:00Z", item.Str("lastWrite"));
    }

    [Fact]
    public async Task Check_StopsAtItsTimeBound_AndSaysTheFiguresAreALowerBound()
    {
        var fs = new FakeUserFiles().Place(UserPlaces.Downloads);
        for (var i = 0; i < 40; i++) fs.File($@"{Dl}\folder-{i:00}\data.bin", 10 * MiB);
        fs.ListDelay = TimeSpan.FromMilliseconds(15);
        var r = await Collect(fs, TimeSpan.FromMilliseconds(120));
        Assert.Equal("partial", r.Coverage.Status);
        Assert.False((bool)((JsonObject)r.Facts.Single(f => f.Subject == "folders.summary").Value)["complete"]!);
        Assert.InRange(fs.Listed.Count, 1, 30); // stopped well before every folder was read
        Assert.Contains(Items(r), i => (bool)i["atLeast"]!);
    }

    [Fact]
    public async Task Projection_NeverCarriesAPath_WithNamesSharedOrNot()
    {
        var r = await Collect(World());
        foreach (var names in new[] { false, true })
        {
            var projected = Project(r, names);
            Assert.Equal(r.Facts.Count, projected.Count);
            var text = string.Join("\n", projected.Select(p => (p.Value).ToJsonString() + p.Display + p.Subject));
            Assert.DoesNotContain("FakeProfile", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(@":\", text, StringComparison.Ordinal);
            Assert.DoesNotContain("aliasKey", text, StringComparison.Ordinal);
            Assert.DoesNotContain("tester", text, StringComparison.OrdinalIgnoreCase);
            Assert.All(projected, p => Assert.Null(p.Value["path"]));
        }
    }

    [Fact]
    public async Task Projection_UsesAliases_UnlessNamesAreShared()
    {
        var r = await Collect(World());
        var off = Project(r, names: false).Where(p => p.Subject.StartsWith("folders.item.", StringComparison.Ordinal)).ToList();
        Assert.All(off, p => Assert.Matches("^(Folder|File) [A-Z]{1,3}$", p.Value.Str("name")));
        Assert.All(off, p => Assert.Null(p.Value["untrustedFields"]));
        Assert.Equal(off.Count, off.Select(p => p.Value.Str("name")).Distinct().Count()); // one alias per item, never shared
        Assert.StartsWith("Folder A in Downloads: 9.7 GiB in 3 files, last changed 2023-04-12", off[0].Display);

        var on = Project(r, names: true).Where(p => p.Subject.StartsWith("folders.item.", StringComparison.Ordinal)).ToList();
        Assert.Equal("Old phone backup 2023", on[0].Value.Str("name"));
        Assert.Contains("name", on[0].Value["untrustedFields"]!.AsArray().Select(x => (string)x!));
        Assert.Equal("downloads", on[0].Value.Str("place"));
        Assert.Equal(1L, (long)on[0].Value["depth"]!);
        Assert.Equal("image", on[0].Value.Str("typeClass"));
        Assert.Equal(9916.0, (double)on[0].Value["sizeMiB"]!); // 9 GiB + 700 MiB
        Assert.Equal("2023-04-12", on[0].Value.Str("lastChanged"));
        // A name that names this PC's user was never kept: an alias even with names shared.
        var taxes = on.Single(p => p.Value.Str("typeClass") == "document");
        Assert.Matches("^File [A-Z]{1,3}$", taxes.Value.Str("name"));
    }

    [Theory]
    [InlineData("Old phone backup 2023", true)]
    [InlineData("setup-installer.exe", true)]
    [InlineData("tester-notes.txt", false)]          // this PC's user
    [InlineData("FAKE-PC backup", false)]            // this PC's name
    [InlineData("WD-WCC4E1234567.bin", false)]       // a serial
    [InlineData("a\\b", false)]
    [InlineData("john@example.com.txt", false)]
    public void ShareableName_FollowsTheNeverStoreRulesAndTheIdentityFilter(string name, bool kept) =>
        Assert.Equal(kept ? name : null, UserFoldersCollector.ShareableName(name, IdentityFilter.Prepare(Ids)));

    [Fact]
    public async Task Projection_LastUsed_OnlyWhereWindowsRecordsIt()
    {
        var fs = World();
        Assert.All(Project(await Collect(fs), true).Where(p => p.Subject.StartsWith("folders.item.", StringComparison.Ordinal)), p => Assert.NotNull(p.Value["lastUsed"]));
        fs.LastAccessRecorded = false;
        var r = await Collect(fs);
        Assert.All(Project(r, true).Where(p => p.Subject.StartsWith("folders.item.", StringComparison.Ordinal)), p => Assert.Null(p.Value["lastUsed"]));
        Assert.False((bool)Project(r, true).Single(p => p.Subject == "folders.summary").Value["lastUsedRecorded"]!);
    }

    // ---------------------------------------------------------------- the check through the agent gateway

    internal static AgentOptions Options(IUserFiles? files, FakeProvider? provider = null) => new()
    {
        Providers = [provider ?? new FakeProvider("anthropic_api")], Credentials = new MemoryCredentialStore(), Project = null, // the real projection
        RetryDelay = TimeSpan.FromMilliseconds(20), UserFiles = files, LocalIdentities = () => Ids,
    };

    internal static IReadOnlyList<IAuditModule> Modules() => [.. FakeAudit.Modules(new FakeWorld { FreeGiB = 10 }, new CollectorOptions(), sampler: false)];

    [Fact]
    public async Task Check_IsOffered_WithTheDesignsName_OnlyWhenTheFileSeamExists()
    {
        await using (var host = TestHost.StartAgent(Options(World()), Modules()))
        {
            var c = await host.ConnectAsync();
            var list = await c.Call("provider.list");
            var entry = list["diagnostics"]!.AsArray().Single(d => d.Str("id") == Diagnostics.StorageFolders)!;
            Assert.Equal("Biggest folders and files", entry.Str("label"));
            Assert.Equal("The biggest folders and files in your own folders.", entry.Str("summary"));
            Assert.Equal("user", entry.Str("tier"));
            SchemaTests.AssertValid("provider-list", list);
        }
        await using (var host = TestHost.StartAgent(Options(null), Modules()))
        {
            var c = await host.ConnectAsync();
            Assert.DoesNotContain((await c.Call("provider.list"))["diagnostics"]!.AsArray(), d => d.Str("id") == Diagnostics.StorageFolders);
        }
    }

    [Fact]
    public async Task Check_RunsAsADiagnostic_AndReleasesNoPath()
    {
        await using var host = TestHost.StartAgent(Options(World()), Modules());
        var c = await host.ConnectAsync();
        var reportId = await AgentSetup.Report(c);
        await AgentSetup.SetKey(c);
        var taskId = (await AgentSetup.StartTask(c, reportId, grant: AgentSetup.Grant([Diagnostics.StorageFolders]))).Str("taskId");
        var result = await host.Server.Engine.Agent.CallToolAsync(taskId, "run_diagnostic", new JsonObject { ["diagnosticId"] = Diagnostics.StorageFolders }, "in_app", null, default);
        Assert.Null(result["error"]);
        Assert.Equal("complete", result.Str("status"));
        var evidence = result["evidence"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Equal("folders.summary", evidence[0].Str("subject"));
        Assert.Contains(evidence, e => e.Str("subject") == "folders.item.01" && e["value"].Str("name") == "Folder A");
        var text = (result).ToJsonString();
        Assert.DoesNotContain("FakeProfile", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Old phone", text, StringComparison.Ordinal); // names are not shared in this grant
        // The UI's view of the task shows the same projected evidence.
        var view = await c.Call("agent.get", new JsonObject { ["taskId"] = taskId });
        Assert.DoesNotContain("FakeProfile", (view).ToJsonString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Check_InTheScan_NeverRuns()
    {
        var fs = World();
        await using var host = TestHost.StartAgent(Options(fs), Modules());
        var c = await host.ConnectAsync();
        var reportId = await AgentSetup.Report(c);
        Assert.Empty(fs.Listed);
        var report = await c.Call("report.get", new JsonObject { ["reportId"] = reportId });
        Assert.DoesNotContain(report["evidence"]!.AsArray(), e => e.Str("collectorId") == UserFoldersCollector.CollectorId);
    }

    internal static readonly Regex NodeId = new("^nd-[0-9a-f]{20}$");
}
