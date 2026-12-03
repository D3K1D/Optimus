using System.Text.Json.Nodes;
using OptimizationTool.Engine.Actions;
using OptimizationTool.Windows.Actions.Files;
using OptimizationTool.Windows.Actions.Protection;

namespace OptimizationTool.Tests;

/// <summary>
/// files.recycle's handler (m9 §20.7, §20.11, §20.12) over the in-memory disk (<see cref="FakeDisk"/>): the item list, every
/// pre-check, every left-out reason, left out versus all blocked, the pin, partial, the permanent-delete stop, put back and its
/// three refusals, and Try again. Nothing here touches a real file or the real Recycle Bin.
/// </summary>
public sealed class RecycleHandlerTests
{
    private static (FakeDisk Disk, RecycleFilesHandler H) Make()
    {
        var disk = new FakeDisk();
        return (disk, new RecycleFilesHandler(disk, disk, () => disk.Now));
    }

    private static ActionExecution Exec(ActionResolution r) => new("plan-1", "h", r.Target, r.Before, r.After, null);

    private static List<string?> States(ActionOutcome o) => o.Observed["items"]!.AsArray().Select(i => i!["state"]!.GetValue<string>()).ToList<string?>();

    private static List<(string Name, string Reason)> LeftOut(JsonNode? list) =>
        [.. (list?["leftOut"] as JsonArray ?? []).Select(l => (l!["name"]!.GetValue<string>(), l["reason"]!.GetValue<string>()))];

    /// <summary>m9 §20.7 (RemovalWords "Place"): known folders by Windows' display name in the user's language; English only when Windows gave none.</summary>
    [Fact]
    public void Plan_NamesTheKnownFolderAsWindowsShowsIt_InTheUsersLanguage()
    {
        var (disk, h) = Make();
        disk.Known = disk.Known with { Names = new Dictionary<string, string> { ["downloads"] = "Téléchargements", ["temp"] = "Temp" } };
        disk.File(FakeDisk.Downloads + @"\Videos to sort\holiday.mp4", 860);
        disk.File(FakeDisk.Documents + @"\Projects\a\b\Phone\old.zip", 10);
        var r = h.Resolve(new ActionRequest(RecycleFilesHandler.Id, null, FakeDisk.Parameters(2), null)
        {
            Items = [FakeDisk.Evidence("ev-1", FakeDisk.Downloads + @"\Videos to sort\holiday.mp4"), FakeDisk.Evidence("ev-2", FakeDisk.Documents + @"\Projects\a\b\Phone\old.zip")],
        });
        Assert.True(r.Eligible, r.IneligibleMessage);
        var items = r.ItemList!["items"]!.AsArray();
        Assert.Equal("Téléchargements › Videos to sort", items[0]!["place"]!.GetValue<string>());
        Assert.Equal("Documents › Projects › … › Phone", items[1]!["place"]!.GetValue<string>());   // no name from Windows: English
        // The temp folder keeps the design's words whatever Windows calls it.
        Assert.Equal(RecycleFilesHandler.TempPlace, RecycleFilesHandler.PlaceText(new PlaceCheck(null, "temp", FakeDisk.Temp, []), disk.Known.Names));
    }

    [Fact]
    public void Plan_ListsEveryItemWithItsPlaceSizeAndDates_AndBindsPathIdentitySizeAndTime()
    {
        var (disk, h) = Make();
        disk.Folder(FakeDisk.Downloads + @"\Old phone backup 2023");
        disk.File(FakeDisk.Downloads + @"\Old phone backup 2023\a.jpg", 600);
        disk.File(FakeDisk.Downloads + @"\Old phone backup 2023\sub\b.jpg", 400);
        disk.File(FakeDisk.Downloads + @"\Videos to sort\holiday.mp4", 860);
        var request = new ActionRequest(RecycleFilesHandler.Id, null, FakeDisk.Parameters(2), null)
        {
            Items = [FakeDisk.Evidence("ev-1", FakeDisk.Downloads + @"\Old phone backup 2023", lastAccess: "2024-04-02T00:00:00Z"), FakeDisk.Evidence("ev-2", FakeDisk.Downloads + @"\Videos to sort\holiday.mp4")],
        };

        var r = h.Resolve(request);

        Assert.True(r.Eligible, r.IneligibleMessage);
        var items = r.ItemList!["items"]!.AsArray();
        Assert.Equal("recycle", r.ItemList["kind"]!.GetValue<string>());
        Assert.Equal(2, items.Count);
        Assert.Equal("Old phone backup 2023", items[0]!["name"]!.GetValue<string>());
        Assert.Equal("folder", items[0]!["kind"]!.GetValue<string>());
        Assert.Equal("Downloads", items[0]!["place"]!.GetValue<string>());
        Assert.Equal(1000, items[0]!["size"]!.GetValue<long>());
        Assert.Equal(2, items[0]!["files"]!.GetValue<int>());
        Assert.Equal("2024-04-02T00:00:00Z", items[0]!["used"]!.GetValue<string>());
        Assert.StartsWith("2024-03-14T10:00:00", items[0]!["changed"]!.GetValue<string>());
        Assert.Equal("Downloads › Videos to sort", items[1]!["place"]!.GetValue<string>());
        Assert.Null(items[1]!["files"]);
        Assert.Null(items[1]!["used"]);
        Assert.Equal(1860, r.ItemList["totalBytes"]!.GetValue<long>());
        Assert.Empty(r.ItemList["leftOut"]!.AsArray());
        // The display list never carries a path; the target pins each item.
        Assert.DoesNotContain(@"C:\", r.ItemList.ToJsonString());
        var pinned = r.Target["items"]![0]!;
        Assert.Equal(FakeDisk.Downloads + @"\Old phone backup 2023", pinned["path"]!.GetValue<string>());
        Assert.NotNull(pinned["fileId"]);
        Assert.Equal("ev-1", pinned["ref"]!.GetValue<string>());
        Assert.Equal(RecycleFilesHandler.UndoLine, r.UndoConditions);
        Assert.Empty(r.Flags ?? []);
        Assert.Contains("recycle_bin:user", r.Resources!);
        Assert.Contains("file:" + (FakeDisk.Downloads + @"\Videos to sort\holiday.mp4").ToLowerInvariant(), r.Resources!);
        Assert.Single(r.Rows);
    }

    [Theory]
    [InlineData(FakeDisk.Downloads)]                       // the known folder itself
    [InlineData(FakeDisk.Home + @"\notes.txt")]            // the profile root
    [InlineData(FakeDisk.Home + @"\AppData\Roaming\App\cache.db")]
    [InlineData(@"C:\Windows\Temp\x.log")]
    [InlineData(@"C:\Program Files\App\app.exe")]
    [InlineData(@"C:\Users\other\Downloads\x.zip")]        // another user's files
    public void OutsideTheAllowedPlaces_IsProtected_AndAllBlockedMakesThePlanIneligible(string path)
    {
        var (disk, h) = Make();
        if (!disk.Entries.ContainsKey(path)) disk.File(path);
        var r = h.Resolve(FakeDisk.Request(path));
        Assert.False(r.Eligible);
        Assert.Equal("protected", r.IneligibleCode);
        Assert.Equal(RecycleFilesHandler.ProtectedSentence, r.IneligibleMessage);
        Assert.Equal("protected", LeftOut(r.ItemList).Single().Reason);
    }

    [Fact]
    public void TheTemporaryFolder_IsAllowed()
    {
        var (disk, h) = Make();
        disk.File(FakeDisk.Temp + @"\setup.tmp", 50);
        var r = h.Resolve(FakeDisk.Request(FakeDisk.Temp + @"\setup.tmp"));
        Assert.True(r.Eligible);
        Assert.Equal(RecycleFilesHandler.TempPlace, r.ItemList!["items"]![0]!["place"]!.GetValue<string>());
    }

    [Fact]
    public void SomeBlocked_AreLeftOutWithTheirReason_AndTheRestCanGo()
    {
        var (disk, h) = Make();
        disk.File(FakeDisk.Downloads + @"\ok.zip");
        disk.File(@"C:\Windows\x.dll");
        disk.File(FakeDisk.Downloads + @"\Shortcut to Projects").Attributes = FileAttributes.ReparsePoint;
        disk.File(FakeDisk.Documents + @"\Camera roll\p.jpg").Attributes = (FileAttributes)0x400000;

        var r = h.Resolve(FakeDisk.Request(FakeDisk.Downloads + @"\ok.zip", @"C:\Windows\x.dll", FakeDisk.Downloads + @"\Shortcut to Projects", FakeDisk.Documents + @"\Camera roll\p.jpg"));

        Assert.True(r.Eligible);
        Assert.Single(r.ItemList!["items"]!.AsArray());
        Assert.Equal([("x.dll", "protected"), ("Shortcut to Projects", "unsafe"), ("p.jpg", "cloud")], LeftOut(r.ItemList));
        Assert.Single(r.Target["items"]!.AsArray());
    }

    [Fact]
    public void Cloud_SyncRootPlaceholderAncestorAndDescendant_AreAllCloud()
    {
        var (disk, h) = Make();
        disk.SyncRoots.Add(FakeDisk.Documents);
        disk.File(FakeDisk.Documents + @"\synced.docx");
        disk.Folder(FakeDisk.Downloads + @"\Cloudy").Attributes = FileAttributes.Offline;
        disk.File(FakeDisk.Downloads + @"\Cloudy\in.txt");
        disk.Folder(FakeDisk.Downloads + @"\Mixed");
        disk.File(FakeDisk.Downloads + @"\Mixed\ph.txt").Attributes = (FileAttributes)0x400000;

        var r = h.Resolve(FakeDisk.Request(FakeDisk.Documents + @"\synced.docx", FakeDisk.Downloads + @"\Cloudy\in.txt", FakeDisk.Downloads + @"\Mixed"));

        Assert.False(r.Eligible);
        Assert.Equal("cloud_synced", r.IneligibleCode);
        Assert.Equal(RecycleFilesHandler.CloudSentence, r.IneligibleMessage);
        Assert.All(LeftOut(r.ItemList), l => Assert.Equal("cloud", l.Reason));
    }

    public static TheoryData<string> UnsafeCases => ["link", "ancestor link", "link inside", "system", "hard links", "long path", "inside another item"];

    [Theory]
    [MemberData(nameof(UnsafeCases))]
    public void Unsafe_ItemsAreLeftOutWithTheOneGeneralReason(string kind)
    {
        var (disk, h) = Make();
        disk.File(FakeDisk.Downloads + @"\fine.bin");
        var bad = FakeDisk.Downloads + @"\bad.bin";
        var extra = new List<string>();
        switch (kind)
        {
            case "link": disk.File(bad).Attributes = FileAttributes.ReparsePoint; break;
            case "ancestor link":
                disk.Folder(FakeDisk.Downloads + @"\Junction").Attributes = FileAttributes.ReparsePoint;
                bad = FakeDisk.Downloads + @"\Junction\bad.bin";
                disk.File(bad);
                break;
            case "link inside":
                bad = FakeDisk.Downloads + @"\Proj";
                disk.Folder(bad);
                disk.Folder(bad + @"\node_modules\x").Attributes = FileAttributes.ReparsePoint;
                break;
            case "system": disk.File(bad).Attributes = FileAttributes.System; break;
            case "hard links": disk.File(bad).Links = 2; break;
            case "long path":
                bad = FakeDisk.Downloads + "\\" + new string('a', 248 - FakeDisk.Downloads.Length - 1);
                disk.File(bad);
                break;
            case "inside another item":
                disk.Folder(FakeDisk.Downloads + @"\Outer");
                disk.File(FakeDisk.Downloads + @"\Outer\bad.bin");
                extra.Add(FakeDisk.Downloads + @"\Outer");
                bad = FakeDisk.Downloads + @"\Outer\bad.bin";
                break;
        }
        var r = h.Resolve(FakeDisk.Request([FakeDisk.Downloads + @"\fine.bin", .. extra, bad]));
        Assert.True(r.Eligible);
        Assert.Equal("unsafe", LeftOut(r.ItemList).Single().Reason);

        // All unsafe → ineligible unsafe_item.
        var only = h.Resolve(FakeDisk.Request(bad));
        if (kind != "inside another item")
        {
            Assert.False(only.Eligible);
            Assert.Equal("unsafe_item", only.IneligibleCode);
        }
    }

    public static TheoryData<string> BinCases => ["removable", "network", "subst", "fat32", "bin off", "policy off", "too big", "bin unknown", "no volume"];

    [Theory]
    [MemberData(nameof(BinCases))]
    public void NoRecycleBin_EachPreCheckRefusesBeforeAnyWrite(string kind)
    {
        var (disk, h) = Make();
        disk.File(FakeDisk.Downloads + @"\big.iso", 3L << 30);
        switch (kind)
        {
            case "removable": disk.Vol = disk.Vol! with { DriveType = "removable" }; break;
            case "network": disk.Vol = disk.Vol! with { DriveType = "remote" }; break;
            case "subst": disk.Vol = disk.Vol! with { Substituted = true }; break;
            case "fat32": disk.Vol = disk.Vol! with { FileSystem = "FAT32" }; break;
            case "bin off": disk.BinNow = disk.BinNow! with { NukeOnDelete = true }; break;
            case "policy off": disk.BinNow = disk.BinNow! with { PolicyOff = true }; break;
            case "too big": disk.BinNow = new BinFacts(false, 4096, false, 2L << 30); break; // 4 GB bin, 2 GB used, 3 GB item
            case "bin unknown": disk.BinNow = disk.BinNow! with { UsedBytes = null }; break;
            case "no volume": disk.Vol = null; break;
        }
        var r = h.Resolve(FakeDisk.Request(FakeDisk.Downloads + @"\big.iso"));
        Assert.False(r.Eligible);
        Assert.Equal("no_recycle_bin", r.IneligibleCode);
        Assert.Equal(RecycleFilesHandler.NoBinSentence, r.IneligibleMessage);
        Assert.Empty(disk.Recycled);
    }

    [Fact]
    public void BinRoom_CountsTheItemsBeforeIt_AndMissingCapacityUsesWindowsDefault()
    {
        var (disk, h) = Make();
        // No MaxCapacity value on a 60 GiB drive: 10% of the first 40 GiB + 5% of the other 20 = 5 GiB (a flat 5% would be 3 GiB).
        disk.Vol = disk.Vol! with { TotalBytes = 60L << 30 };
        disk.BinNow = new BinFacts(false, null, false, 0);
        disk.File(FakeDisk.Downloads + @"\a.iso", (45L << 30) / 10); // 4.5 GiB
        disk.File(FakeDisk.Downloads + @"\b.iso", 1L << 30);
        var r = h.Resolve(FakeDisk.Request(FakeDisk.Downloads + @"\a.iso", FakeDisk.Downloads + @"\b.iso"));
        Assert.True(r.Eligible);
        Assert.Equal([("b.iso", "noRecycleBin")], LeftOut(r.ItemList));
    }

    [Theory]
    [InlineData(953_852L, 49_740L)]     // two drives measured in the research: formula and registry agreed to the MiB
    [InlineData(1_907_727L, 97_434L)]
    [InlineData(40_960L, 4_096L)]       // 40 GiB: 10%
    [InlineData(30_720L, 3_072L)]       // a small drive: 10%
    [InlineData(0L, 0L)]
    public void DefaultBinSize_IsTenPercentOfTheFirst40GiB_PlusFivePercentOfTheRest(long driveMiB, long binMiB) =>
        Assert.Equal(binMiB, RecycleFilesHandler.DefaultBinMb(driveMiB << 20));

    [Fact]
    public void BinRoom_ThePolicySizeWins_AndABinOfSizeZeroHoldsNothing()
    {
        var (disk, h) = Make();
        disk.File(FakeDisk.Downloads + @"\big.iso", 6L << 30);
        disk.File(FakeDisk.Downloads + @"\empty.txt", 0);
        // RecycleBinSize by policy: 1% of 500 GiB = 5 GiB, although the drive's own value (about 48.8 GiB) would hold it.
        disk.BinNow = new BinFacts(false, 50_000, false, 0, PolicyPercent: 1);
        Assert.Equal("no_recycle_bin", h.Resolve(FakeDisk.Request(FakeDisk.Downloads + @"\big.iso")).IneligibleCode);
        Assert.Equal(5L << 30, RecycleFilesHandler.BinCapacityBytes(disk.BinNow, disk.Vol!));
        // A bin of size 0 deletes everything for good: even an empty file is left out.
        disk.BinNow = new BinFacts(false, 0, false, 0);
        Assert.Equal("no_recycle_bin", h.Resolve(FakeDisk.Request(FakeDisk.Downloads + @"\empty.txt")).IneligibleCode);
        disk.BinNow = new BinFacts(false, 50_000, false, 0, PolicyPercent: 0);
        Assert.Equal("no_recycle_bin", h.Resolve(FakeDisk.Request(FakeDisk.Downloads + @"\empty.txt")).IneligibleCode);
        Assert.Empty(disk.Recycled);
    }

    [Fact]
    public void ThePreChecksRunAgainRightBeforeEachWrite_SoAnItemThatNoLongerFitsIsLeftOut_NeverSentToWindows()
    {
        var (disk, h) = Make();
        disk.File(FakeDisk.Downloads + @"\a.iso", 2L << 30);
        var r = h.Resolve(FakeDisk.Request(FakeDisk.Downloads + @"\a.iso"));
        Assert.True(r.Eligible);
        disk.BinNow = new BinFacts(false, 4096, false, 3L << 30); // the bin filled up after approval: 1 GiB left
        var o = h.Execute(Exec(r), null, CancellationToken.None);
        Assert.Equal(["leftOut"], States(o));
        Assert.Equal("noRecycleBin", o.Observed["leftOut"]![0]!["reason"]!.GetValue<string>());
        Assert.Empty(disk.Recycled);
    }

    [Fact]
    public void EachItemIsItsOwnOperation_WithTheNukeWarningAsTheSecondLine()
    {
        // One IFileOperation per item: a cancel in PreDeleteItem cancels everything still pending in that operation.
        var (disk, h) = Make();
        disk.File(FakeDisk.Downloads + @"\a.zip");
        disk.File(FakeDisk.Downloads + @"\b.zip");
        disk.RecycleAs[FakeDisk.Downloads + @"\a.zip"] = RecycleKind.NotRecyclable;
        var r = h.Resolve(FakeDisk.Request(FakeDisk.Downloads + @"\a.zip", FakeDisk.Downloads + @"\b.zip"));
        Assert.Equal(["leftOut", "moved"], States(h.Execute(Exec(r), null, CancellationToken.None)));
        Assert.Equal([FakeDisk.Downloads + @"\a.zip", FakeDisk.Downloads + @"\b.zip"], disk.Recycled);
        Assert.Equal(0x4000u, WindowsRecycleShell.FOF_WANTNUKEWARNING);
        // Exactly: recycle on delete, an undo record, no questions or error UI, stop at the first error, warn before a permanent delete.
        Assert.Equal(0x00080000u | 0x20000000u | 0x10u | 0x4u | 0x400u | 0x00100000u | 0x4000u | 0x40u, WindowsRecycleShell.RecycleFlags);
    }

    [Fact]
    public void Parameters_AreCheckedAndMoreThanTwentyIsTooLarge()
    {
        var (disk, h) = Make();
        disk.File(FakeDisk.Downloads + @"\a.zip");
        var tooMany = new ActionRequest(RecycleFilesHandler.Id, null, FakeDisk.Parameters(21), null)
        {
            Items = [.. Enumerable.Range(1, 21).Select(i => FakeDisk.Evidence("ev-" + i, FakeDisk.Downloads + @"\a.zip"))],
        };
        Assert.Equal("too_large", h.Resolve(tooMany).IneligibleCode);
        Assert.Equal("invalid_arguments", h.Resolve(new ActionRequest(RecycleFilesHandler.Id, null, new JsonObject { ["items"] = new JsonArray() }, null)).IneligibleCode);
        Assert.Equal("invalid_arguments", h.Resolve(new ActionRequest(RecycleFilesHandler.Id, null, new JsonObject { ["path"] = @"C:\x" }, null)).IneligibleCode);
        // Evidence from another check, or none from the engine: unknown target. A raw target is never trusted.
        Assert.Equal(ActionService.UnknownTarget, h.Resolve(new ActionRequest(RecycleFilesHandler.Id, null, FakeDisk.Parameters(1), null)
        {
            Items = [FakeDisk.Evidence("ev-1", FakeDisk.Downloads + @"\a.zip", collector: "win.startup")],
        }).IneligibleCode);
        // The check's own summary facts, and the check's diagnostic ID used as a collector, are not items either.
        Assert.Equal(ActionService.UnknownTarget, h.Resolve(new ActionRequest(RecycleFilesHandler.Id, null, FakeDisk.Parameters(1), null)
        {
            Items = [FakeDisk.Evidence("ev-1", FakeDisk.Downloads + @"\a.zip", subject: "folders.summary.downloads")],
        }).IneligibleCode);
        Assert.Equal(ActionService.UnknownTarget, h.Resolve(new ActionRequest(RecycleFilesHandler.Id, null, FakeDisk.Parameters(1), null)
        {
            Items = [FakeDisk.Evidence("ev-1", FakeDisk.Downloads + @"\a.zip", collector: "storage.folders")],
        }).IneligibleCode);
        Assert.Equal(ActionService.UnknownTarget, h.Resolve(new ActionRequest(RecycleFilesHandler.Id, new JsonObject { ["type"] = "files" }, FakeDisk.Parameters(1), null)).IneligibleCode);
    }

    [Fact]
    public void Execute_MovesEachItemInOrder_ReportsEach_AndRecordsWhereItWent()
    {
        var (disk, h) = Make();
        disk.File(FakeDisk.Downloads + @"\a.zip", 10);
        disk.Folder(FakeDisk.Downloads + @"\Mods");
        disk.File(FakeDisk.Downloads + @"\Mods\m.pak", 20);
        var r = h.Resolve(FakeDisk.Request(FakeDisk.Downloads + @"\a.zip", FakeDisk.Downloads + @"\Mods"));
        var progress = new List<string>();
        var done = new List<JsonObject>();
        var o = h.Execute(Exec(r) with { ItemDone = done.Add }, new SyncProgress(progress.Add), CancellationToken.None);

        Assert.Equal("verified", o.State);
        Assert.Equal(RecycleFilesHandler.DoneText, o.ReceiptText);
        Assert.Equal(["moved", "moved"], States(o));
        Assert.Equal(["1 of 2", "2 of 2"], progress);
        Assert.Equal(2, done.Count);
        Assert.Equal([FakeDisk.Downloads + @"\a.zip", FakeDisk.Downloads + @"\Mods"], disk.Recycled);
        Assert.False(disk.Entries.ContainsKey(FakeDisk.Downloads + @"\Mods\m.pak"));
        var record = o.Observed["records"]![1]!;
        Assert.StartsWith(FakeDisk.BinDir + @"\$R", record["bin"]!.GetValue<string>());
        Assert.Equal(20, record["size"]!.GetValue<long>());
        Assert.Equal("downloads", record["known"]!.GetValue<string>());
    }

    [Fact]
    public void Execute_SomeInUse_IsPartial_NoneMoved_IsFailed()
    {
        var (disk, h) = Make();
        disk.File(FakeDisk.Downloads + @"\a.zip");
        disk.File(FakeDisk.Downloads + @"\open.mp4");
        disk.RecycleAs[FakeDisk.Downloads + @"\open.mp4"] = RecycleKind.InUse;
        var r = h.Resolve(FakeDisk.Request(FakeDisk.Downloads + @"\a.zip", FakeDisk.Downloads + @"\open.mp4"));
        var o = h.Execute(Exec(r), null, CancellationToken.None);
        Assert.Equal("partial", o.State);
        Assert.Equal("partial", o.Code);
        Assert.Equal(["moved", "inuse"], States(o));

        var (disk2, h2) = Make();
        disk2.File(FakeDisk.Downloads + @"\open.mp4");
        disk2.RecycleAs[FakeDisk.Downloads + @"\open.mp4"] = RecycleKind.InUse;
        var none = h2.Execute(Exec(h2.Resolve(FakeDisk.Request(FakeDisk.Downloads + @"\open.mp4"))), null, CancellationToken.None);
        Assert.Equal("failed", none.State);
        Assert.Equal("in_use", none.Code);
        Assert.Equal(RecycleFilesHandler.NoneText, none.ReceiptText);
    }

    [Fact]
    public void Execute_ADeleteForGood_IsReportedAsThat_NeverVerified_AndEndsTheRun()
    {
        var (disk, h) = Make();
        disk.File(FakeDisk.Downloads + @"\a.zip");
        disk.File(FakeDisk.Downloads + @"\b.zip");
        disk.File(FakeDisk.Downloads + @"\c.zip");
        disk.RecycleAs[FakeDisk.Downloads + @"\b.zip"] = RecycleKind.DeletedForGood;
        var r = h.Resolve(FakeDisk.Request(FakeDisk.Downloads + @"\a.zip", FakeDisk.Downloads + @"\b.zip", FakeDisk.Downloads + @"\c.zip"));
        var o = h.Execute(Exec(r), null, CancellationToken.None);
        Assert.Equal("indeterminate", o.State);
        Assert.Equal("deleted_permanently", o.Code);
        Assert.Equal(["moved", "deleted", "notRun"], States(o));
        Assert.Equal(2, disk.Recycled.Count); // c.zip never tried
        Assert.True(disk.Entries.ContainsKey(FakeDisk.Downloads + @"\c.zip"));
    }

    [Fact]
    public void Execute_AnItemWindowsWouldNotRecycle_IsLeftOut_AndTheNextStillGoes()
    {
        var (disk, h) = Make();
        disk.File(FakeDisk.Downloads + @"\a.zip");
        disk.File(FakeDisk.Downloads + @"\b.zip");
        disk.RecycleAs[FakeDisk.Downloads + @"\a.zip"] = RecycleKind.NotRecyclable;
        var o = h.Execute(Exec(h.Resolve(FakeDisk.Request(FakeDisk.Downloads + @"\a.zip", FakeDisk.Downloads + @"\b.zip"))), null, CancellationToken.None);
        Assert.Equal("partial", o.State);
        Assert.Equal(["leftOut", "moved"], States(o));
        Assert.Equal([("a.zip", "noRecycleBin")], LeftOut(o.Observed));
    }

    [Fact]
    public void Pin_AChangeBeforeTheWrite_LeavesThatItemOut_AndNothingLeftIsStale()
    {
        var (disk, h) = Make();
        disk.File(FakeDisk.Downloads + @"\a.zip", 10);
        disk.File(FakeDisk.Downloads + @"\b.zip", 10);
        var r = h.Resolve(FakeDisk.Request(FakeDisk.Downloads + @"\a.zip", FakeDisk.Downloads + @"\b.zip"));
        disk.Entries[FakeDisk.Downloads + @"\a.zip"].Size = 11; // grew after the preview

        // The approval recheck: one item still holds its pin → the plan as approved, unchanged.
        var recheck = h.Resolve(new ActionRequest(RecycleFilesHandler.Id, r.Target, FakeDisk.Parameters(2), null) { Recheck = true });
        Assert.True(recheck.Eligible);
        Assert.True(JsonNode.DeepEquals(recheck.Target, r.Target));
        Assert.True(JsonNode.DeepEquals(recheck.Before, r.Before) && JsonNode.DeepEquals(recheck.After, r.After));

        var o = h.Execute(Exec(r), null, CancellationToken.None);
        Assert.Equal(["leftOut", "moved"], States(o));
        Assert.Equal([("a.zip", "unsafe")], LeftOut(o.Observed));
        Assert.True(disk.Entries.ContainsKey(FakeDisk.Downloads + @"\a.zip"));

        // A replaced file (same name, new identity) and a vanished one: nothing left → stale at approval, stale_plan at run.
        var (disk2, h2) = Make();
        disk2.File(FakeDisk.Downloads + @"\a.zip");
        disk2.File(FakeDisk.Downloads + @"\b.zip");
        var r2 = h2.Resolve(FakeDisk.Request(FakeDisk.Downloads + @"\a.zip", FakeDisk.Downloads + @"\b.zip"));
        disk2.Entries.Remove(FakeDisk.Downloads + @"\a.zip");
        disk2.File(FakeDisk.Downloads + @"\a.zip");
        disk2.Entries.Remove(FakeDisk.Downloads + @"\b.zip");
        Assert.Equal("stale_plan", h2.Resolve(new ActionRequest(RecycleFilesHandler.Id, r2.Target, null, null) { Recheck = true }).IneligibleCode);
        var o2 = h2.Execute(Exec(r2), null, CancellationToken.None);
        Assert.Equal("failed", o2.State);
        Assert.Equal("stale_plan", o2.Code);
        Assert.Equal(["leftOut", "gone"], States(o2));
        Assert.Empty(disk2.Recycled);
    }

    [Fact]
    public void AtTheDelete_ASwappedFile_IsStoppedInPreDeleteItem_AndLeftOut()
    {
        // §21 review D2: the file is replaced after the last check, right before Windows removes it.
        var (disk, h) = Make();
        disk.File(FakeDisk.Downloads + @"\a.zip");
        disk.File(FakeDisk.Downloads + @"\b.zip");
        var r = h.Resolve(FakeDisk.Request(FakeDisk.Downloads + @"\a.zip", FakeDisk.Downloads + @"\b.zip"));
        Assert.True(r.Eligible);
        disk.BeforeDelete = p => { if (p.EndsWith(@"\a.zip", StringComparison.OrdinalIgnoreCase)) { disk.Entries.Remove(p); disk.File(p); } };
        var o = h.Execute(Exec(r), null, CancellationToken.None);
        Assert.Equal(["leftOut", "moved"], States(o));
        Assert.Equal([("a.zip", "unsafe")], LeftOut(o.Observed));
        Assert.True(disk.Entries.ContainsKey(FakeDisk.Downloads + @"\a.zip")); // never moved
    }

    [Fact]
    public void AtTheDelete_ALinkOnTheWay_OrAnotherItem_IsStopped()
    {
        // A folder on the way became a link (junction) between the last check and the delete.
        var (disk, h) = Make();
        disk.File(FakeDisk.Downloads + @"\Sub\a.zip");
        var r = h.Resolve(FakeDisk.Request(FakeDisk.Downloads + @"\Sub\a.zip"));
        disk.BeforeDelete = _ => disk.Entries[FakeDisk.Downloads + @"\Sub"].Attributes |= FileAttributes.ReparsePoint;
        Assert.Equal(["leftOut"], States(h.Execute(Exec(r), null, CancellationToken.None)));
        Assert.True(disk.Entries.ContainsKey(FakeDisk.Downloads + @"\Sub\a.zip"));

        // The path now resolves elsewhere (a link in the path).
        var (disk2, h2) = Make();
        disk2.File(FakeDisk.Downloads + @"\a.zip");
        disk2.File(FakeDisk.Documents + @"\a.zip");
        var r2 = h2.Resolve(FakeDisk.Request(FakeDisk.Downloads + @"\a.zip"));
        disk2.BeforeDelete = p => disk2.Aliases[p] = FakeDisk.Documents + @"\a.zip";
        Assert.Equal(["leftOut"], States(h2.Execute(Exec(r2), null, CancellationToken.None)));

        // Windows names an item that is not the checked one (or none).
        var (disk3, h3) = Make();
        disk3.File(FakeDisk.Downloads + @"\a.zip");
        var r3 = h3.Resolve(FakeDisk.Request(FakeDisk.Downloads + @"\a.zip"));
        disk3.DeleteNames = _ => FakeDisk.Documents + @"\other.zip";
        Assert.Equal(["leftOut"], States(h3.Execute(Exec(r3), null, CancellationToken.None)));
        disk3.DeleteNames = _ => null;
        Assert.Equal(["leftOut"], States(h3.Execute(Exec(r3), null, CancellationToken.None)));
        Assert.True(disk3.Entries.ContainsKey(FakeDisk.Downloads + @"\a.zip"));

        // A folder's own contents named by Windows pass; a link inside does not.
        var (disk4, h4) = Make();
        disk4.Folder(FakeDisk.Downloads + @"\Mods");
        disk4.File(FakeDisk.Downloads + @"\Mods\m.pak");
        var r4 = h4.Resolve(FakeDisk.Request(FakeDisk.Downloads + @"\Mods"));
        disk4.DeleteNames = _ => FakeDisk.Downloads + @"\Mods\m.pak";
        Assert.Equal(["moved"], States(h4.Execute(Exec(r4), null, CancellationToken.None)));
    }

    [Fact]
    public void ReadTarget_NeverReadsBackAsDone()
    {
        var (disk, h) = Make();
        disk.File(FakeDisk.Downloads + @"\a.zip");
        var r = h.Resolve(FakeDisk.Request(FakeDisk.Downloads + @"\a.zip"));
        Assert.True(JsonNode.DeepEquals(h.ReadTarget(r.Target), r.Before));
        h.Execute(Exec(r), null, CancellationToken.None);
        Assert.False(JsonNode.DeepEquals(h.ReadTarget(r.Target), r.After));
    }

    // ---------------------------------------------------------------- put back

    private static (FakeDisk Disk, RecycleFilesHandler H, ActionResolution Plan, ActionOutcome Moved) MovedTwo()
    {
        var (disk, h) = Make();
        disk.File(FakeDisk.Downloads + @"\Videos to sort\a.mp4", 10);
        disk.File(FakeDisk.Downloads + @"\b.zip", 20);
        var r = h.Resolve(FakeDisk.Request(FakeDisk.Downloads + @"\Videos to sort\a.mp4", FakeDisk.Downloads + @"\b.zip"));
        var o = h.Execute(Exec(r), null, CancellationToken.None);
        Assert.Equal("verified", o.State);
        return (disk, h, r, o);
    }

    private static ActionResolution PutBackPlan(RecycleFilesHandler h, ActionResolution plan, ActionOutcome moved, params int[] items) =>
        h.Resolve(h.PutBackRequest(plan.Target, moved.Observed["records"]!.AsArray(), items.Length == 0 ? null : items)! with { Undo = true });

    [Fact]
    public void PutBack_MovesTheRecordedItemBack_PerItemOrAll()
    {
        var (disk, h, plan, moved) = MovedTwo();
        var one = PutBackPlan(h, plan, moved, 2);
        Assert.True(one.Eligible);
        Assert.Equal("putBack", one.ItemList!["kind"]!.GetValue<string>());
        Assert.Equal(2, one.Target["items"]!.AsArray().Single()!["n"]!.GetValue<int>());
        Assert.Equal(false, one.UndoSupported);

        var o = h.Execute(Exec(one), null, CancellationToken.None);
        Assert.Equal("verified", o.State);
        Assert.Equal(["restored"], States(o));
        Assert.True(disk.Entries.ContainsKey(FakeDisk.Downloads + @"\b.zip"));

        var rest = PutBackPlan(h, plan, moved);
        Assert.Equal([("b.zip", "binEmptied")], LeftOut(rest.ItemList)); // b is back already: no longer in the bin
        Assert.Equal(["restored"], States(h.Execute(Exec(rest), null, CancellationToken.None)));
        Assert.True(disk.Entries.ContainsKey(FakeDisk.Downloads + @"\Videos to sort\a.mp4"));
    }

    [Fact]
    public void PutBack_ALinkMadeInTheFolderChainRightBeforeTheMove_MovesNothing()
    {
        // §21 review D3: the folder chain is checked for links again right before the move, after the plan's checks.
        var (disk, h, plan, moved) = MovedTwo();
        var r = PutBackPlan(h, plan, moved, 1);
        Assert.True(r.Eligible);
        var bin = moved.Observed["records"]![0]!["bin"]!.GetValue<string>();
        disk.BeforeMove = _ => disk.Entries[FakeDisk.Downloads + @"\Videos to sort"].Attributes |= FileAttributes.ReparsePoint;
        var o = h.Execute(Exec(r), null, CancellationToken.None);
        Assert.Equal(["leftOut"], States(o));
        Assert.Equal([("a.mp4", "unsafe")], LeftOut(o.Observed));
        Assert.True(disk.Entries.ContainsKey(bin)); // still in the bin
        Assert.False(disk.Entries.ContainsKey(FakeDisk.Downloads + @"\Videos to sort\a.mp4"));

        // The parent now resolves elsewhere (a link on the way): nothing moves either.
        var (disk2, h2, plan2, moved2) = MovedTwo();
        var r2 = PutBackPlan(h2, plan2, moved2, 1);
        disk2.BeforeMove = _ => disk2.Aliases[FakeDisk.Downloads + @"\Videos to sort"] = FakeDisk.Documents;
        Assert.Equal(["leftOut"], States(h2.Execute(Exec(r2), null, CancellationToken.None)));
    }

    [Fact]
    public void PutBack_ANameThatIsTaken_IsRefused_NeverReplacedOrRenamed()
    {
        var (disk, h, plan, moved) = MovedTwo();
        var newer = disk.File(FakeDisk.Downloads + @"\b.zip", 5);
        var r = PutBackPlan(h, plan, moved, 2);
        Assert.False(r.Eligible);
        Assert.Equal("name_taken", r.IneligibleCode);
        Assert.Equal([("b.zip", "nameTaken")], LeftOut(r.ItemList));
        Assert.Empty(disk.PutBacks);
        Assert.Same(newer, disk.Entries[FakeDisk.Downloads + @"\b.zip"]);
    }

    [Fact]
    public void PutBack_NoLongerInTheBin_IsBinEmptied()
    {
        var (disk, h, plan, moved) = MovedTwo();
        disk.Entries.Remove(moved.Observed["records"]![0]!["bin"]!.GetValue<string>());
        var r = PutBackPlan(h, plan, moved, 1);
        Assert.Equal("bin_emptied", r.IneligibleCode);
        Assert.Equal([("a.mp4", "binEmptied")], LeftOut(r.ItemList));
    }

    [Fact]
    public void PutBack_AGoneFolder_IsMadeAgainOnlyInsideTheSameKnownFolder()
    {
        var (disk, h, plan, moved) = MovedTwo();
        disk.Entries.Remove(FakeDisk.Downloads + @"\Videos to sort");
        var r = PutBackPlan(h, plan, moved, 1);
        Assert.True(r.Eligible);
        Assert.Equal(["restored"], States(h.Execute(Exec(r), null, CancellationToken.None)));
        Assert.True(disk.Entries.ContainsKey(FakeDisk.Downloads + @"\Videos to sort\a.mp4"));

        // The known folder itself is gone: the folder it came from can't be made again.
        var (disk2, h2, plan2, moved2) = MovedTwo();
        foreach (var k in disk2.Entries.Keys.Where(k => k.StartsWith(FakeDisk.Downloads, StringComparison.OrdinalIgnoreCase)).ToList()) disk2.Entries.Remove(k);
        var gone = PutBackPlan(h2, plan2, moved2, 1);
        Assert.Equal("folder_gone", gone.IneligibleCode);
        Assert.Equal([("a.mp4", "folderGone")], LeftOut(gone.ItemList));
    }

    [Theory]
    [InlineData("info path")]
    [InlineData("info missing")]
    [InlineData("info size")]
    [InlineData("shell from")]
    [InlineData("shell date")]
    [InlineData("shell date 3 s")]
    [InlineData("bin size")]
    public void PutBack_RefusesWhenTheCrossChecksDisagree(string kind)
    {
        var (disk, h, plan, moved) = MovedTwo();
        var bin = moved.Observed["records"]![1]!["bin"]!.GetValue<string>();
        switch (kind)
        {
            case "info path": disk.Infos[bin] = disk.Infos[bin] with { OriginalPath = FakeDisk.Downloads + @"\other.zip" }; break;
            case "info missing": disk.Infos.Remove(bin); break;
            case "info size": disk.Infos[bin] = disk.Infos[bin] with { Size = 21 }; break;
            case "shell from": disk.Shell[bin] = disk.Shell[bin] with { DeletedFrom = FakeDisk.Documents }; break;
            case "shell date": disk.Shell[bin] = disk.Shell[bin] with { DeletedAt = disk.Now.AddHours(1) }; break;
            case "shell date 3 s": disk.Shell[bin] = disk.Shell[bin] with { DeletedAt = disk.Now.AddSeconds(-3) }; break;
            case "bin size": disk.Entries[bin].Size = 999; break;
        }
        var r = PutBackPlan(h, plan, moved, 2);
        Assert.False(r.Eligible);
        Assert.Equal("unsafe_item", r.IneligibleCode);
        Assert.Empty(disk.PutBacks);
    }

    [Fact]
    public void PutBack_TheShellsDateIsTheInfoTimeCutToWholeSeconds_ComparedInUtc()
    {
        var (disk, h, plan, moved) = MovedTwo();
        var bin = moved.Observed["records"]![1]!["bin"]!.GetValue<string>();
        var deleted = disk.Now.AddMilliseconds(1458);
        disk.Infos[bin] = disk.Infos[bin] with { DeletedAt = deleted };
        // The shell shows 00:00:01 for 00:00:01.458, and in another offset it is still the same moment.
        disk.Shell[bin] = disk.Shell[bin] with { DeletedAt = new DateTimeOffset(disk.Now.AddSeconds(1).UtcDateTime).ToOffset(TimeSpan.FromHours(-5)) };
        Assert.True(PutBackPlan(h, plan, moved, 2).Eligible);
        Assert.Equal(TimeSpan.FromSeconds(2), RecycleFilesHandler.ShellTimeTolerance);
    }

    [Fact]
    public void PutBack_AFoldersInfoSizeIsTheFoldersTotal()
    {
        var (disk, h) = Make();
        disk.File(FakeDisk.Downloads + @"\Mods\a.pak", 30);
        disk.File(FakeDisk.Downloads + @"\Mods\sub\b.pak", 12);
        var plan = h.Resolve(FakeDisk.Request(FakeDisk.Downloads + @"\Mods"));
        var moved = h.Execute(Exec(plan), null, CancellationToken.None);
        var bin = moved.Observed["records"]![0]!["bin"]!.GetValue<string>();
        Assert.Equal(42, disk.Infos[bin].Size);
        Assert.True(PutBackPlan(h, plan, moved, 1).Eligible);
        disk.Infos[bin] = disk.Infos[bin] with { Size = 30 }; // only one file's size: not this folder
        Assert.Equal("unsafe_item", PutBackPlan(h, plan, moved, 1).IneligibleCode);
    }

    [Fact]
    public void BinRecord_IsReadAsVersionTwo_WithItsTimeInUtc()
    {
        var path = @"C:\Users\u\Downloads\Mods";
        var when = new DateTime(2026, 11, 30, 0, 39, 31, 458, DateTimeKind.Utc);
        var chars = path.Length + 1;
        var bytes = new byte[28 + chars * 2];
        BitConverter.GetBytes(2L).CopyTo(bytes, 0);
        BitConverter.GetBytes(2_973_972_077L).CopyTo(bytes, 8);
        BitConverter.GetBytes(when.ToFileTimeUtc()).CopyTo(bytes, 16);
        BitConverter.GetBytes(chars).CopyTo(bytes, 24);
        System.Text.Encoding.Unicode.GetBytes(path).CopyTo(bytes, 28);
        var record = WindowsRecycleShell.ParseInfo(bytes)!;
        Assert.Equal((path, 2_973_972_077L), (record.OriginalPath, record.Size));
        Assert.Equal(when, record.DeletedAt.UtcDateTime);
        Assert.Equal(TimeSpan.Zero, record.DeletedAt.Offset);
        BitConverter.GetBytes(1L).CopyTo(bytes, 0); // version 1 (older Windows): not read
        Assert.Null(WindowsRecycleShell.ParseInfo(bytes));
    }

    [Fact]
    public void PutBack_ARefusalAtRunTime_IsTheItemsState()
    {
        var (disk, h, plan, moved) = MovedTwo();
        var r = PutBackPlan(h, plan, moved);
        disk.File(FakeDisk.Downloads + @"\b.zip"); // taken between approval and the write
        var o = h.Execute(Exec(r), null, CancellationToken.None);
        Assert.Equal("partial", o.State);
        Assert.Equal(["restored", "nameTaken"], States(o));
    }

    // ---------------------------------------------------------------- Try again

    [Fact]
    public void Retry_TakesOnlyTheItemsNotMoved_AndPinsThemAgain()
    {
        var (disk, h) = Make();
        disk.File(FakeDisk.Downloads + @"\a.zip");
        disk.File(FakeDisk.Downloads + @"\open.mp4", 100);
        disk.File(FakeDisk.Downloads + @"\gone.zip");
        disk.RecycleAs[FakeDisk.Downloads + @"\open.mp4"] = RecycleKind.InUse;
        var r = h.Resolve(FakeDisk.Request(FakeDisk.Downloads + @"\a.zip", FakeDisk.Downloads + @"\open.mp4", FakeDisk.Downloads + @"\gone.zip"));
        disk.Entries.Remove(FakeDisk.Downloads + @"\gone.zip");
        var o = h.Execute(Exec(r), null, CancellationToken.None);
        Assert.Equal(["moved", "inuse", "gone"], States(o));

        var retry = h.RetryRequest(r.Target, o.Observed["items"]!.AsArray())!;
        Assert.Single(retry.Target!["items"]!.AsArray());
        Assert.Equal("ev-2", retry.Parameters!["items"]![0]!["targetRef"]!["evidenceId"]!.GetValue<string>());

        disk.Entries[FakeDisk.Downloads + @"\open.mp4"].Size = 120; // it was still being written: pinned again
        disk.RecycleAs.Clear();
        var again = h.Resolve(retry with { Retry = true });
        Assert.True(again.Eligible);
        Assert.Equal(120, again.Target["items"]![0]!["size"]!.GetValue<long>());
        Assert.Equal(1, again.Target["items"]![0]!["n"]!.GetValue<int>());

        // A different file under the same name is not the item that was planned.
        disk.Entries.Remove(FakeDisk.Downloads + @"\open.mp4");
        disk.File(FakeDisk.Downloads + @"\open.mp4");
        Assert.Equal("unsafe_item", h.Resolve(retry with { Retry = true }).IneligibleCode);
        Assert.Null(h.RetryRequest(r.Target, new JsonArray(new JsonObject { ["n"] = 1, ["state"] = "moved" })));
    }

    private sealed class SyncProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }
}
