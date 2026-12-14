using System.Text.Json.Nodes;
using OptimizationTool.Engine;
using OptimizationTool.Engine.Agent;
using OptimizationTool.Engine.Storage;
using OptimizationTool.Transport;

namespace OptimizationTool.Tests;

/// <summary>
/// m9 §20.7 storage.tree {reportId, cardId, node?}: one level at a time under a storage card's subject, biggest first, sizes
/// counted in the background (counting, then a re-poll), at most 25 rows and "N more", the items a pending plan on the card
/// would remove marked, opaque node IDs bound to the report and the card, links and cloud items shown but never opened.
/// Fake file tree only (§0.7).
/// </summary>
public class StorageTreeTests
{
    private const long MiB = 1L << 20, GiB = 1L << 30;
    private static string Dl => FakeUserFiles.Root + @"\Downloads";

    private sealed class FakeRemovals(params string[] paths) : IRemovalPlans
    {
        public List<(string ReportId, string CardId)> Asked { get; } = [];
        public IReadOnlyCollection<string> PendingPaths(Db db, string reportId, string cardId) { lock (Asked) Asked.Add((reportId, cardId)); return paths; }
    }

    /// <summary>The fake tree with one folder that cannot be read (a count under it stops short: a lower bound).</summary>
    private sealed class OneUnreadable(FakeUserFiles inner, string unreadable) : IUserFiles
    {
        public IReadOnlyList<UserPlace> Places() => inner.Places();
        public IEnumerable<FileEntry> List(string folder) =>
            string.Equals(folder, unreadable, StringComparison.OrdinalIgnoreCase) ? throw new UnauthorizedAccessException("denied") : inner.List(folder);
        public FileEntry? Stat(string path) => inner.Stat(path);
        public bool LastAccessRecorded => inner.LastAccessRecorded;
    }

    private static async Task<(TestHost Host, Client C, string ReportId, string CardId)> Start(IUserFiles? fs)
    {
        var host = TestHost.StartAgent(StorageFoldersTests.Options(fs), StorageFoldersTests.Modules());
        var c = await host.ConnectAsync();
        var reportId = await AgentSetup.Report(c);
        var f = await c.Call("followup.get", new JsonObject { ["reportId"] = reportId });
        var card = new[] { f["card"] }.Concat(f["upcoming"]!.AsArray()).OfType<JsonObject>().First(x => x.Str("category") == "storage");
        return (host, c, reportId, card.Str("id"));
    }

    private static JsonObject P(string reportId, string cardId, string? node = null)
    {
        var p = new JsonObject { ["reportId"] = reportId, ["cardId"] = cardId };
        if (node is not null) p["node"] = node;
        return p;
    }

    /// <summary>Asks again until nothing on the level is counting (the page's re-poll).</summary>
    private static async Task<JsonObject> Settled(Client c, JsonObject p)
    {
        for (var i = 0; i < 500; i++)
        {
            var r = await c.Call("storage.tree", (JsonObject)p.DeepClone());
            SchemaTests.AssertValidRef("storage-tree.schema.json#/$defs/result", r);
            if (!(bool)r["counting"]!) return r;
            Assert.Equal(FolderTreeService.RetryAfterMs, (int)r["retryAfterMs"]!);
            await Task.Delay(10);
        }
        throw new TimeoutException("The tree kept counting.");
    }

    private static JsonObject Row(JsonObject level, string name) => level["items"]!.AsArray().OfType<JsonObject>().Single(i => i.Str("name") == name);

    [Fact]
    public async Task DriveCard_TopLevel_IsTheUsersOwnFolders_CountedInTheBackground_BiggestFirst()
    {
        var fs = StorageFoldersTests.World();
        fs.Gate = new ManualResetEventSlim(false); // the counts wait until the first answer is in
        var (host, c, reportId, cardId) = await Start(fs);
        await using var _ = host;

        var first = await c.Call("storage.tree", P(reportId, cardId));
        SchemaTests.AssertValidRef("storage-tree.schema.json#/$defs/result", first);
        Assert.True((bool)first["counting"]!);
        Assert.Equal("counting", first.Str("state"));
        Assert.Null(first["total"]); // nothing found yet: no figure, never "0 bytes"
        Assert.Equal(FolderTreeService.RetryAfterMs, (int)first["retryAfterMs"]!);
        Assert.All(first["items"]!.AsArray().OfType<JsonObject>(), i => Assert.True((bool)i["counting"]!));
        Assert.Equal(["Desktop", "Documents", "Downloads", "Music", "Pictures", "Temporary files", "Videos"],
            first["items"]!.AsArray().Select(i => i.Str("name")).Order(StringComparer.Ordinal));

        fs.Gate.Set();
        var done = await Settled(c, P(reportId, cardId));
        var names = done["items"]!.AsArray().Select(i => i.Str("name")).ToList();
        Assert.Equal("Downloads", names[0]);
        Assert.Equal("Videos", names[1]);
        Assert.Equal("Temporary files", names[2]);
        var downloads = Row(done, "Downloads");
        Assert.Equal(9 * GiB + 700 * MiB + 1200 * MiB + 900 * MiB, (long)downloads["bytes"]!);
        Assert.Equal(5, (long)downloads["files"]!);
        Assert.True((bool)downloads["expandable"]!);
        Assert.Equal(done["items"]!.AsArray().Sum(i => (long?)i!["bytes"] ?? 0), (long)done["total"]!);
        Assert.Equal("complete", done.Str("state"));
        Assert.Null(done["more"]);
        Assert.Null(done["retryAfterMs"]);

        // One level down: files are known at once, folders counted (DCIM and WhatsApp were counted with Downloads).
        var level = await Settled(c, P(reportId, cardId, downloads.Str("id")));
        Assert.Equal(["Old phone backup 2023", "setup-installer.exe", "tester taxes 2025.pdf"], level["items"]!.AsArray().Select(i => i.Str("name")));
        var backup = Row(level, "Old phone backup 2023");
        Assert.Equal("folder", backup.Str("kind"));
        var inner = await c.Call("storage.tree", P(reportId, cardId, backup.Str("id")));
        Assert.False((bool)inner["counting"]!); // counted on the way, so opening it is instant
        Assert.Equal(["DCIM", "WhatsApp"], inner["items"]!.AsArray().Select(i => i.Str("name")));
        var file = Row(level, "setup-installer.exe");
        Assert.Equal("file", file.Str("kind"));
        Assert.Null(file["files"]);
        Assert.False((bool)file["expandable"]!);
    }

    [Fact]
    public async Task LongLevel_IsCappedAt25_WithNMore()
    {
        var fs = new FakeUserFiles().Place(UserPlaces.Downloads);
        for (var i = 0; i < 30; i++) fs.File($@"{Dl}\file-{i:00}.zip", (i + 1) * MiB);
        var (host, c, reportId, cardId) = await Start(fs);
        await using var _ = host;
        var top = await Settled(c, P(reportId, cardId));
        var level = await Settled(c, P(reportId, cardId, Row(top, "Downloads").Str("id")));
        var items = level["items"]!.AsArray().OfType<JsonObject>().ToList();
        Assert.Equal(FolderTreeService.MaxItems, items.Count);
        Assert.Equal("file-29.zip", items[0].Str("name"));
        Assert.Equal(5, (int)level["more"]!["count"]!);
        Assert.Equal((1 + 2 + 3 + 4 + 5) * MiB, (long)level["more"]!["bytes"]!);
        Assert.Equal(Enumerable.Range(1, 30).Sum(i => i * MiB), (long)level["total"]!);
    }

    [Fact]
    public async Task PendingPlanItems_AreMarked_ByPathIdentity()
    {
        var fs = StorageFoldersTests.World();
        var (host, c, reportId, cardId) = await Start(fs);
        await using var _ = host;
        var removals = new FakeRemovals(Dl.ToUpperInvariant() + @"\SETUP-INSTALLER.EXE\", Dl + @"\Old phone backup 2023");
        host.Server.Engine.Tree.Removals = removals;
        var top = await Settled(c, P(reportId, cardId));
        Assert.All(top["items"]!.AsArray().OfType<JsonObject>(), i => Assert.False((bool)i["remove"]!));
        var level = await Settled(c, P(reportId, cardId, Row(top, "Downloads").Str("id")));
        Assert.True((bool)Row(level, "setup-installer.exe")["remove"]!);
        Assert.True((bool)Row(level, "Old phone backup 2023")["remove"]!);
        Assert.False((bool)Row(level, "tester taxes 2025.pdf")["remove"]!);
        Assert.Contains((reportId, cardId), removals.Asked);
    }

    [Fact]
    public async Task NodeIds_AreOpaque_AndBoundToTheReportAndTheCard()
    {
        var (host, c, reportId, cardId) = await Start(StorageFoldersTests.World());
        await using var _ = host;
        var top = await Settled(c, P(reportId, cardId));
        var text = (top).ToJsonString();
        Assert.DoesNotContain("FakeProfile", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@":\", text, StringComparison.Ordinal);
        Assert.All(top["items"]!.AsArray(), i => Assert.Matches(StorageFoldersTests.NodeId, i.Str("id")));
        var id = Row(top, "Downloads").Str("id");

        // Never a path, an unknown id, or an id under another card.
        Assert.Equal(ErrorCodes.InvalidParams, (await c.Fails("storage.tree", P(reportId, cardId, Dl))).Code);
        Assert.Equal(ErrorCodes.InvalidParams, (await c.Fails("storage.tree", P(reportId, cardId, "nd-00000000000000000000"))).Code);
        Assert.Equal(ErrorCodes.NotFound, (await c.Fails("storage.tree", P(reportId, "card-0000000000000000", id))).Code);
        Assert.Equal(ErrorCodes.InvalidParams, (await c.Fails("storage.tree", new JsonObject { ["reportId"] = reportId, ["cardId"] = cardId, ["path"] = Dl })).Code);

        // After a restart the ids are unknown: the page starts again from the top.
        await host.RestartAsync();
        var c2 = await host.ConnectAsync();
        Assert.Equal(ErrorCodes.InvalidParams, (await c2.Fails("storage.tree", P(reportId, cardId, id))).Code);
        var again = await Settled(c2, P(reportId, cardId));
        Assert.NotEqual(id, Row(again, "Downloads").Str("id"));
    }

    [Fact]
    public async Task LinksAndCloudItems_AreShown_ButNeverOpenedOrCounted()
    {
        var fs = new FakeUserFiles().Place(UserPlaces.Downloads).Place(UserPlaces.Documents, extra: FileEntry.Pinned);
        fs.Folder(Dl + @"\Linked", FileAttributes.ReparsePoint);
        fs.File(Dl + @"\Linked\target.bin", 10 * GiB);
        fs.File(Dl + @"\online-only.mkv", 5 * GiB, FileEntry.RecallOnDataAccess | FileAttributes.ReparsePoint);
        fs.File(Dl + @"\local.mkv", 1 * GiB);
        // Windows' own compatibility junction: not the user's, so not even listed.
        fs.Folder(Dl + @"\My Videos", FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System);
        var (host, c, reportId, cardId) = await Start(fs);
        await using var _ = host;
        var top = await Settled(c, P(reportId, cardId));
        var documents = Row(top, "Documents");
        Assert.True((bool)documents["cloud"]!);
        Assert.False((bool)documents["expandable"]!);
        Assert.Null(documents["bytes"]);
        Assert.Equal(1 * GiB, (long)Row(top, "Downloads")["bytes"]!);
        Assert.Equal("node_not_folder", (await c.Fails("storage.tree", P(reportId, cardId, documents.Str("id")))).ErrorData.Str("reason"));

        var level = await Settled(c, P(reportId, cardId, Row(top, "Downloads").Str("id")));
        var link = Row(level, "Linked");
        Assert.True((bool)link["link"]!);
        Assert.False((bool)link["expandable"]!);
        Assert.Null(link["bytes"]);
        var online = Row(level, "online-only.mkv");
        Assert.True((bool)online["cloud"]!);
        Assert.Equal(0, (long)online["bytes"]!);
        Assert.Equal("node_not_folder", (await c.Fails("storage.tree", P(reportId, cardId, link.Str("id")))).ErrorData.Str("reason"));
        Assert.DoesNotContain(fs.Listed, p => p.EndsWith(@"\Linked", StringComparison.Ordinal) || p.EndsWith(@"\Documents", StringComparison.Ordinal));
        Assert.DoesNotContain(level["items"]!.AsArray(), i => i.Str("name") == "My Videos");
    }

    /// <summary>
    /// UI review C: a drive card for a drive that holds none of the user's folders showed "What's inside · 0 bytes". Nothing
    /// was ever measured there (the subject is the user's folders on that drive, and there are none): state none, total null.
    /// </summary>
    [Fact]
    public async Task DriveCard_ForADriveWithNoneOfTheUsersFolders_HasNothingToMeasure_NotZeroBytes()
    {
        var fs = new FakeUserFiles().Place(UserPlaces.Downloads, @"Q:\Elsewhere\Downloads").Place(UserPlaces.Documents, @"Q:\Elsewhere\Documents");
        fs.File(@"Q:\Elsewhere\Downloads\big.iso", 4 * GiB);
        var (host, c, reportId, cardId) = await Start(fs); // the fake volume fact is drive C:
        await using var _ = host;
        var top = await c.Call("storage.tree", P(reportId, cardId));
        SchemaTests.AssertValidRef("storage-tree.schema.json#/$defs/result", top);
        Assert.Equal("none", top.Str("state"));
        Assert.Null(top["total"]);
        Assert.False((bool)top["counting"]!);
        Assert.Empty(top["items"]!.AsArray());
        Assert.Null(top["retryAfterMs"]);
        Assert.Empty(fs.Listed); // nothing was opened or counted
    }

    [Fact]
    public async Task ACountThatCannotReadAFolderInside_MarksTheLevelPartial()
    {
        var fs = StorageFoldersTests.World();
        var (host, c, reportId, cardId) = await Start(new OneUnreadable(fs, Dl + @"\Old phone backup 2023"));
        await using var _ = host;
        var top = await Settled(c, P(reportId, cardId));
        Assert.Equal("partial", top.Str("state"));
        Assert.True((bool)Row(top, "Downloads")["atLeast"]!);
        Assert.False((bool)Row(top, "Videos")["atLeast"]!);
        Assert.Equal(top["items"]!.AsArray().Sum(i => (long?)i!["bytes"] ?? 0), (long)top["total"]!); // at least this much
    }

    [Theory]
    [InlineData("""{"id":"ev-1","subject":"volume.e","value":{"letter":"E","freeBytes":1}}""", "E")]
    [InlineData("""{"id":"ev-1","subject":"volume.d","value":{"freeGiB":10}}""", "D")]
    [InlineData("""{"id":"ev-1","value":{"letter":"f"}}""", "F")]
    [InlineData("""{"id":"ev-1","subject":"apps.installed.0a1b2c3d","value":{"name":"A game","sizeBytes":155583488000}}""", null)]
    [InlineData("""{"id":"ev-1","subject":"volume.summary","value":{}}""", null)]
    [InlineData("""{"id":"ev-2","subject":"volume.e","value":{"letter":"E"}}""", null)] // not cited by the card
    public void TheDriveIsTheOneTheCardsEvidenceNames_ElseNone(string evidence, string? letter)
    {
        // A storage card that cites no drive (the large-apps card cites installed apps) used to fall back to the system
        // drive's folders: its What's inside then counted something else than its title (UI review, card 10).
        var report = new JsonObject { ["evidence"] = new JsonArray(JsonNode.Parse(evidence)) };
        Assert.Equal(letter, FolderTreeService.DriveOf(report, ["ev-1"]));
    }

    [Fact]
    public void ACountThatHitsItsTimeBound_IsALowerBound_WhichTheTreeShowsAsAtLeast()
    {
        var fs = new FakeUserFiles().Place(UserPlaces.Downloads);
        for (var i = 0; i < 20; i++) fs.File($@"{Dl}\folder-{i:00}\data.bin", 10 * MiB);
        fs.ListDelay = TimeSpan.FromMilliseconds(15);
        var totals = FolderWalk.Walk(fs, Dl, new WalkBudget(TimeSpan.FromMilliseconds(60), FolderTreeService.CountEntries));
        Assert.False(totals.Complete);                     // the tree row: done, not complete → atLeast
        Assert.InRange(totals.Bytes, 0, 19 * 10 * MiB);
        Assert.True(FolderWalk.Walk(fs, Dl, new WalkBudget(TimeSpan.FromSeconds(30), FolderTreeService.CountEntries)).Complete);
    }

    [Fact]
    public async Task AiCard_CitingTheCheck_OpensOnItsOwnItems()
    {
        var fs = StorageFoldersTests.World();
        var (host, c, reportId, _) = await Start(fs);
        await using var __ = host;
        await AgentSetup.SetKey(c);
        var taskId = (await AgentSetup.StartTask(c, reportId, grant: AgentSetup.Grant([Diagnostics.StorageFolders]))).Str("taskId");
        var agent = host.Server.Engine.Agent;
        var run = await agent.CallToolAsync(taskId, "run_diagnostic", new JsonObject { ["diagnosticId"] = Diagnostics.StorageFolders }, "in_app", null, default);
        var item = run["evidence"]!.AsArray().OfType<JsonObject>().First(e => e.Str("subject") == "folders.item.01");
        var added = await agent.CallToolAsync(taskId, "add_card", new JsonObject
        {
            ["title"] = "Downloads holds an old phone backup", ["why"] = "It is the biggest item.", ["category"] = "storage",
            ["evidenceIds"] = new JsonArray(item.Str("id")),
        }, "in_app", null, default);
        var aiCard = added.Str("cardId");
        Assert.StartsWith("card-", aiCard);

        var top = await Settled(c, P(reportId, aiCard));
        var only = Assert.Single(top["items"]!.AsArray().OfType<JsonObject>());
        Assert.Equal("Old phone backup 2023", only.Str("name")); // the real name, on this PC only
        Assert.Equal(9 * GiB + 700 * MiB, (long)only["bytes"]!);
        var inside = await Settled(c, P(reportId, aiCard, only.Str("id")));
        Assert.Equal(["DCIM", "WhatsApp"], inside["items"]!.AsArray().Select(i => i.Str("name")));
    }

    [Fact]
    public async Task OtherCards_AndNoFileSeam_AreRefused()
    {
        var (host, c, reportId, cardId) = await Start(null);
        await using var _ = host;
        Assert.Equal("unavailable", (await c.Fails("storage.tree", P(reportId, cardId))).ErrorData.Str("reason"));

        var (host2, c2, reportId2, _) = await Start(StorageFoldersTests.World());
        await using var __ = host2;
        var f = await c2.Call("followup.get", new JsonObject { ["reportId"] = reportId2 });
        var other = new[] { f["card"] }.Concat(f["upcoming"]!.AsArray()).OfType<JsonObject>().First(x => x.Str("category") != "storage");
        var refused = await c2.Fails("storage.tree", P(reportId2, other.Str("id")));
        Assert.Equal(ErrorCodes.InvalidState, refused.Code);
        Assert.Equal("not_storage_card", refused.ErrorData.Str("reason"));
        Assert.Equal(ErrorCodes.NotFound, (await c2.Fails("storage.tree", P("report-0000000000000000", other.Str("id")))).Code);
    }
}
