using System.Text.Json.Nodes;
using OptimizationTool.Engine;
using OptimizationTool.Engine.Actions;
using OptimizationTool.Windows.Actions.Files;

namespace OptimizationTool.Tests;

/// <summary>
/// files.recycle through the engine (m9 §20.7, §20.11): items named by evidence of "Biggest folders and files" in a report,
/// the plan's item list, the operation's per-item states and "n of k", partial, put back per item and all (with the
/// refusals shown on the original items), Try again (retryOf), a fix step, and files.revealPath answering only from the plan.
/// The real handler runs over the in-memory disk; nothing touches this PC.
/// </summary>
public sealed class RecycleEngineTests
{
    private static readonly string[] Paths = [FakeDisk.Downloads + @"\a.zip", FakeDisk.Downloads + @"\Videos to sort\open.mp4", @"C:\Windows\x.dll"];

    private static IReadOnlyList<IAuditModule> Folders(params string[] paths) =>
    [
        new FakeModule("storage", [new FakeCollector(RecycleFilesHandler.EvidenceCollector, "storage", _ => Task.FromResult(new CollectorResult(
            [.. paths.Select((p, i) => new Fact(RecycleFilesHandler.ItemSubject + i, "Synthetic source", "measured", new JsonObject { ["path"] = p }, "An item.", null))],
            new CoverageReceipt("complete", paths.Length, null))), "Biggest folders and files")], []),
    ];

    private static async Task<(FakeDisk Disk, TestHost Host, Client C, string ReportId, List<string> Ids)> Start(string[]? paths = null)
    {
        paths ??= Paths;
        var disk = new FakeDisk();
        foreach (var p in paths) if (!disk.Entries.ContainsKey(p)) disk.File(p, 100);
        var host = TestHost.StartActions([new FakeActionModule(new RecycleFilesHandler(disk, disk, () => disk.Now))], Folders(paths));
        var c = await host.ConnectAsync(minor: 3);
        var (scan, _) = await c.ScanAsync("audit.full");
        var reportId = scan.Str("reportId");
        var report = await c.Call("report.get", new JsonObject { ["reportId"] = reportId });
        var ids = paths.Select((_, i) => report["evidence"]!.AsArray().Single(e => e.Str("subject") == RecycleFilesHandler.ItemSubject + i).Str("id")).ToList();
        return (disk, host, c, reportId, ids);
    }

    private static JsonObject Items(IEnumerable<string> ids) => new()
    {
        ["items"] = new JsonArray([.. ids.Select(id => (JsonNode)new JsonObject { ["targetRef"] = new JsonObject { ["evidenceId"] = id } })]),
    };

    private static Task<JsonObject> Preview(Client c, string reportId, IEnumerable<string> ids) => c.Call("action.preview", new JsonObject
    {
        ["idempotencyKey"] = Guid.NewGuid().ToString(), ["actionId"] = RecycleFilesHandler.Id, ["reportId"] = reportId, ["parameters"] = Items(ids),
    });

    private static List<string> States(JsonNode? op) => [.. op!["itemList"]!["items"]!.AsArray().Select(i => i.Str("state"))];

    [Fact]
    public async Task Plan_ListsTheItemsAndTheLeftOut_AndTheOperationReportsEachItem()
    {
        var (disk, host, c, reportId, ids) = await Start();
        await using var _ = host;
        disk.RecycleAs[Paths[1]] = RecycleKind.InUse;

        var plan = await Preview(c, reportId, ids);
        Assert.Equal("awaiting_user", plan.Str("status"));
        Assert.Equal(["a.zip", "open.mp4"], plan["itemList"]!["items"]!.AsArray().Select(i => i.Str("name")));
        Assert.Equal("Downloads › Videos to sort", plan["itemList"]!["items"]![1].Str("place"));
        Assert.Equal("x.dll", plan["itemList"]!["leftOut"]![0].Str("name"));
        Assert.Equal("protected", plan["itemList"]!["leftOut"]![0].Str("reason"));
        Assert.Empty(plan["flags"]!.AsArray());
        Assert.True(plan["undo"]!["supported"]!.GetValue<bool>());
        Assert.Equal(RecycleFilesHandler.UndoLine, plan["undo"].Str("conditions"));
        // The item list is bound by the plan hash.
        var tampered = (JsonObject)plan.DeepClone();
        tampered["itemList"]!["items"]![0]!["name"] = "other.zip";
        Assert.NotEqual(ActionService.Hash(tampered), plan.Str("planHash"));

        var op = await Act.Approve(c, plan);
        Assert.Equal("partial", op.Str("state"));
        Assert.Equal(["moved", "inuse"], States(op));
        Assert.Equal(2, op["itemList"]!["done"]!.GetValue<int>());
        Assert.Equal(2, op["itemList"]!["of"]!.GetValue<int>());
        Assert.Equal("protected", op["itemList"]!["leftOut"]![0].Str("reason"));
        Assert.True(op["undo"]!["available"]!.GetValue<bool>());
        Assert.Equal("partial", op["error"].Str("code"));
        Assert.Null(op[ActionService.ItemRecordsField]);
        Assert.DoesNotContain("$Recycle.Bin", op.ToJsonString());
        var final = await c.Call("action.get", new JsonObject { ["planId"] = plan.Str("planId") });
        Assert.Equal("partial", final.Str("status"));

        // "n of k" while it runs: one event per item.
        var events = await c.Call("events.read", new JsonObject { ["stream"] = "user", ["afterSeq"] = 0, ["limit"] = 200 });
        var progress = events["events"]!.AsArray().Where(e => e!.Str("type") == "operation.state" && e!["payload"]!.Str("operationId") == op.Str("operationId"))
            .Select(e => e!["payload"]?["progress"]?.GetValue<string>()).OfType<string>().ToList();
        Assert.Equal(["1 of 2", "2 of 2"], progress);
        SchemaTests.AssertValid("action-plan", plan.DeepClone());
        SchemaTests.AssertValid("operation", op.DeepClone());
        foreach (var e in events["events"]!.AsArray()) SchemaTests.AssertValid("event", e!.DeepClone());
    }

    [Fact]
    public async Task PutBack_PerItemAndAll_WithItsOwnApproval_AndTheRefusalsShowOnTheItems()
    {
        var (disk, host, c, reportId, ids) = await Start([FakeDisk.Downloads + @"\a.zip", FakeDisk.Downloads + @"\b.zip", FakeDisk.Downloads + @"\c.zip"]);
        await using var _ = host;
        var op = await Act.Approve(c, await Preview(c, reportId, ids));
        Assert.Equal("verified", op.Str("state"));
        var operationId = op.Str("operationId");

        // Put back item 1: a plan to approve; the original item reads restored afterwards.
        var one = await c.Call("action.undo", new JsonObject { ["idempotencyKey"] = Guid.NewGuid().ToString(), ["operationId"] = operationId, ["items"] = new JsonArray(1) });
        Assert.Equal("awaiting_user", one.Str("status"));
        Assert.Equal(operationId, one.Str("undoOf"));
        Assert.Equal("putBack", one["itemList"].Str("kind"));
        Assert.False(one["undo"]!["supported"]!.GetValue<bool>());
        var back = await Act.Approve(c, one);
        Assert.Equal("verified", back.Str("state"));
        Assert.Equal(["restored"], States(back));
        Assert.True(disk.Entries.ContainsKey(FakeDisk.Downloads + @"\a.zip"));
        var original = await c.Call("operation.get", new JsonObject { ["operationId"] = operationId });
        Assert.Equal(["restored", "moved", "moved"], States(original));
        Assert.True(original["undo"]!["available"]!.GetValue<bool>());

        // A restored item can't be put back again; something new named b.zip refuses item 2 (shown on it at once).
        Assert.Equal("not_undoable", (await c.Fails("action.undo", new JsonObject { ["idempotencyKey"] = Guid.NewGuid().ToString(), ["operationId"] = operationId, ["items"] = new JsonArray(1) })).ErrorData.Str("reason"));
        disk.File(FakeDisk.Downloads + @"\b.zip");
        var taken = await c.Call("action.undo", new JsonObject { ["idempotencyKey"] = Guid.NewGuid().ToString(), ["operationId"] = operationId, ["items"] = new JsonArray(2) });
        Assert.Equal("ineligible", taken.Str("status"));
        Assert.Equal("name_taken", taken["ineligible"].Str("code"));
        original = await c.Call("operation.get", new JsonObject { ["operationId"] = operationId });
        Assert.Equal(["restored", "nameTaken", "moved"], States(original));

        // Put all back: every item still in the bin (2 is refused again and left out, 3 goes); then nothing is left.
        var all = await c.Call("action.undo", new JsonObject { ["idempotencyKey"] = Guid.NewGuid().ToString(), ["operationId"] = operationId });
        Assert.Equal("awaiting_user", all.Str("status"));
        Assert.Equal("nameTaken", all["itemList"]!["leftOut"]![0].Str("reason"));
        await Act.Approve(c, all);
        disk.Entries.Remove(FakeDisk.Downloads + @"\b.zip");
        var last = await c.Call("action.undo", new JsonObject { ["idempotencyKey"] = Guid.NewGuid().ToString(), ["operationId"] = operationId, ["items"] = new JsonArray(2) });
        await Act.Approve(c, last);
        original = await c.Call("operation.get", new JsonObject { ["operationId"] = operationId });
        Assert.Equal(["restored", "restored", "restored"], States(original));
        Assert.False(original["undo"]!["available"]!.GetValue<bool>());
        Assert.Equal("undone", original["undo"].Str("reason"));
        SchemaTests.AssertValid("operation", original.DeepClone());
        SchemaTests.AssertValid("action-plan", taken.DeepClone());

        // items is only for an item-list change.
        Assert.Equal(-32602, (await c.Fails("action.undo", new JsonObject { ["idempotencyKey"] = Guid.NewGuid().ToString(), ["operationId"] = operationId, ["items"] = new JsonArray(0) })).Code);
    }

    [Fact]
    public async Task TryAgain_IsANewUserPlanForTheItemsNotMoved()
    {
        var (disk, host, c, reportId, ids) = await Start();
        await using var _ = host;
        disk.RecycleAs[Paths[1]] = RecycleKind.InUse;
        var plan = await Preview(c, reportId, ids);
        var op = await Act.Approve(c, plan);
        Assert.Equal("partial", op.Str("state"));

        disk.RecycleAs.Clear(); // the program using it was closed
        var retry = await c.Call("action.preview", new JsonObject { ["idempotencyKey"] = Guid.NewGuid().ToString(), ["retryOf"] = op.Str("operationId") });
        Assert.Equal("awaiting_user", retry.Str("status"));
        Assert.Equal(op.Str("operationId"), retry.Str("retryOf"));
        Assert.Equal("user", retry["requestedBy"].Str("kind"));
        Assert.Equal(["open.mp4"], retry["itemList"]!["items"]!.AsArray().Select(i => i.Str("name")));
        SchemaTests.AssertValid("action-plan", retry.DeepClone());
        var again = await Act.Approve(c, retry);
        Assert.Equal("verified", again.Str("state"));

        // Nothing left to try; a verified change or another kind can't be retried.
        Assert.Equal("not_retryable", (await c.Fails("action.preview", new JsonObject { ["idempotencyKey"] = Guid.NewGuid().ToString(), ["retryOf"] = again.Str("operationId") })).ErrorData.Str("reason"));
        Assert.Equal(-32602, (await c.Fails("action.preview", new JsonObject { ["idempotencyKey"] = Guid.NewGuid().ToString(), ["retryOf"] = op.Str("operationId"), ["actionId"] = "power.select_scheme" })).Code);
    }

    [Fact]
    public async Task AllRefused_IsIneligibleWithTheCode_AndUnknownEvidenceIsUnknownTarget()
    {
        var (_, host, c, reportId, ids) = await Start();
        await using var __ = host;
        var blocked = await Preview(c, reportId, [ids[2]]);
        Assert.Equal("ineligible", blocked.Str("status"));
        Assert.Equal("protected", blocked["ineligible"].Str("code"));
        Assert.Equal("protected", blocked["itemList"]!["leftOut"]![0].Str("reason"));

        var unknown = await Preview(c, reportId, [ids[0], "ev-0000000000000000"]);
        Assert.Equal("unknown_target", unknown["ineligible"].Str("code"));
    }

    [Fact]
    public async Task RevealPath_AnswersOnlyFromThePlan()
    {
        var (_, host, c, reportId, ids) = await Start();
        await using var __ = host;
        var plan = await Preview(c, reportId, ids);
        var got = await c.Call("files.revealPath", new JsonObject { ["planId"] = plan.Str("planId"), ["n"] = 1, ["item"] = 2 });
        Assert.Equal(Paths[1], got.Str("path"));
        Assert.Equal(-32001, (await c.Fails("files.revealPath", new JsonObject { ["planId"] = plan.Str("planId"), ["n"] = 1, ["item"] = 3 })).Code); // the left-out one has no path
        Assert.Equal(-32602, (await c.Fails("files.revealPath", new JsonObject { ["planId"] = plan.Str("planId"), ["n"] = 1, ["item"] = 0 })).Code);
        Assert.Contains("files.revealPath", AuditEngine.DesktopMethods);
    }

    [Fact]
    public async Task AFixStep_CarriesTheItemList_AndRuns()
    {
        var (disk, host, c, _, _) = await Start([FakeDisk.Downloads + @"\a.zip"]);
        await using var __ = host;
        var actions = host.Server.Engine.Actions;
        var ev = FakeDisk.Evidence("ev-1", FakeDisk.Downloads + @"\a.zip");
        var fix = await actions.CreateFixAsync("Make room", "Old downloads.", "Claude",
            [new FixStepRequest(RecycleFilesHandler.Id, FakeDisk.Parameters(1), null, null) { ItemRefs = [new TargetRef("ev-1", ev)] }], null, RequestedBy.User);
        Assert.Equal("awaiting_user", fix.Str("status"));
        Assert.Equal("a.zip", fix["steps"]![0]!["itemList"]!["items"]![0].Str("name"));
        Assert.Equal(FakeDisk.Downloads + @"\a.zip",
            (await c.Call("files.revealPath", new JsonObject { ["planId"] = fix.Str("planId"), ["n"] = 1, ["item"] = 1 })).Str("path"));
        SchemaTests.AssertValid("action-plan", fix.DeepClone());
        await Act.Approve(c, fix);
        var final = await c.WaitForEvent(e => e.Str("type") == "operation.state" && e["payload"].Str("planId") == fix.Str("planId") && e["payload"]!["step"] is null
            && e["payload"].Str("state") is "verified" or "failed" or "indeterminate" or "partial");
        Assert.Equal("verified", final["payload"].Str("state"));
        Assert.False(disk.Entries.ContainsKey(FakeDisk.Downloads + @"\a.zip"));
    }
}
