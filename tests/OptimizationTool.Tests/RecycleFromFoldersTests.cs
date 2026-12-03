using System.Text.Json.Nodes;
using OptimizationTool.Engine.Agent;
using OptimizationTool.Engine.Storage;
using OptimizationTool.Transport;
using OptimizationTool.Windows.Actions.Files;

namespace OptimizationTool.Tests;

/// <summary>
/// m9 §20.7, E1 with E3: files.recycle names items of the storage.folders check exactly as the check stores them (the
/// user-folders collector's evidence, run through run_diagnostic over the in-memory folders), the path stays on this PC
/// (never in the AI's results or report.get), and the card's folder tree marks the items a pending recycle plan on that card
/// would move, until the plan is approved or expires. Fakes only (§0.7): FakeUserFiles for the check and the tree, FakeDisk
/// for the handler; nothing touches this PC.
/// </summary>
public sealed class RecycleFromFoldersTests
{
    private const long MiB = 1L << 20, GiB = 1L << 30;
    private static readonly string Backup = FakeDisk.Downloads + @"\Old phone backup 2023", Installer = FakeDisk.Downloads + @"\setup-installer.exe";

    /// <summary>The same made-up folders on both fakes: the check's file seam and the handler's disk.</summary>
    private static (FakeUserFiles Files, FakeDisk Disk) Folders()
    {
        var fs = new FakeUserFiles();
        fs.Place(UserPlaces.Downloads, FakeDisk.Downloads).Place(UserPlaces.Documents, FakeDisk.Documents).Place(UserPlaces.Temp, FakeDisk.Temp);
        var disk = new FakeDisk();
        foreach (var (path, bytes) in new[] { (Backup + @"\DCIM\photo-a.jpg", 6 * GiB), (Backup + @"\DCIM\photo-b.jpg", 3 * GiB), (Installer, 1200 * MiB), (FakeDisk.Documents + @"\notes.txt", MiB) })
        {
            fs.File(path, bytes, access: FakeUserFiles.Recent);
            disk.File(path, bytes);
        }
        return (fs, disk);
    }

    [Fact]
    public async Task ARecyclePlan_ResolvesFromTheChecksOwnEvidence_AndTheTreeMarksItsItems_WhilePending()
    {
        var (fs, disk) = Folders();
        var time = new ManualTime(DateTimeOffset.UtcNow);
        await using var host = TestHost.StartActions([new FakeActionModule(new RecycleFilesHandler(disk, disk, () => disk.Now))], StorageFoldersTests.Modules(),
            time: time, agent: StorageFoldersTests.Options(fs));
        var c = await host.ConnectAsync();
        var reportId = await AgentSetup.Report(c);
        await AgentSetup.SetKey(c);
        var taskId = (await AgentSetup.StartTask(c, reportId, grant: AgentSetup.Grant([Diagnostics.StorageFolders]).Also(g => g["changes"] = "ask"))).Str("taskId");
        var agent = host.Server.Engine.Agent;

        // The check, through the agent gateway: the user-folders collector's evidence (collector user.folders, folders.item.…).
        var run = await agent.CallToolAsync(taskId, "run_diagnostic", new JsonObject { ["diagnosticId"] = Diagnostics.StorageFolders }, "in_app", null, default);
        var items = run["evidence"]!.AsArray().OfType<JsonObject>().Where(e => e.Str("subject").StartsWith(RecycleFilesHandler.ItemSubject, StringComparison.Ordinal)).ToList();
        Assert.Equal(4, items.Count); // the backup, its DCIM folder, the installer and the notes, biggest first
        var ids = items.Where(e => (long)e["value"]!["depth"]! == 1).Take(2).Select(e => e.Str("id")).ToList(); // the backup and the installer
        var card = (await agent.CallToolAsync(taskId, "add_card", new JsonObject
        {
            ["title"] = "Downloads holds an old phone backup", ["why"] = "They are the biggest items.", ["category"] = "storage",
            ["evidenceIds"] = new JsonArray([.. ids.Select(id => (JsonNode)id)]),
        }, "in_app", null, default)).Str("cardId");

        JsonObject Request() => new()
        {
            ["actionId"] = RecycleFilesHandler.Id, ["cardRef"] = new JsonObject { ["cardId"] = card },
            ["parameters"] = new JsonObject { ["items"] = new JsonArray([.. ids.Select(id => (JsonNode)new JsonObject { ["targetRef"] = new JsonObject { ["evidenceId"] = id } })]) },
        };
        async Task<List<bool>> Marks()
        {
            for (var i = 0; i < 500; i++)
            {
                var level = await c.Call("storage.tree", new JsonObject { ["reportId"] = reportId, ["cardId"] = card });
                if (!(bool)level["counting"]!)
                    return [.. level["items"]!.AsArray().OfType<JsonObject>().OrderBy(r => r.Str("name"), StringComparer.Ordinal).Select(r => (bool)r["remove"]!)];
                await Task.Delay(10);
            }
            throw new TimeoutException("The tree kept counting.");
        }

        Assert.Equal([false, false], await Marks());

        // A pending plan on the card: resolved from the check's evidence, its items marked in the tree.
        var asked = await agent.CallToolAsync(taskId, "request_action", Request(), "in_app", null, default);
        Assert.Equal("awaiting_user", asked.Str("status"));
        var plan = await c.Call("action.get", new JsonObject { ["planId"] = asked.Str("planId") });
        Assert.Equal(card, plan.Str("cardId"));
        Assert.Equal(["Old phone backup 2023", "setup-installer.exe"], plan["itemList"]!["items"]!.AsArray().Select(i => i.Str("name")));
        Assert.Equal("2026-11-20T09:00:00Z", plan["itemList"]!["items"]![1].Str("used")); // the check's lastAccess (09:30), to the hour
        Assert.Equal([true, true], await Marks());

        // The path stays on this PC: never in what the AI is told, nor in the report.
        foreach (var text in new[] { run.ToJsonString(), asked.ToJsonString(), (await c.Call("report.get", new JsonObject { ["reportId"] = reportId })).ToJsonString(),
                     (await c.Call("agent.get", new JsonObject { ["taskId"] = taskId })).ToJsonString() })
            Assert.DoesNotContain(FakeDisk.Home + @"\", text.Replace(@"\\", @"\"), StringComparison.OrdinalIgnoreCase);

        // Expired: no longer marked.
        time.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal([false, false], await Marks());

        // A new pending plan is marked again; once approved (and run) it is not.
        asked = await agent.CallToolAsync(taskId, "request_action", Request(), "in_app", null, default);
        Assert.Equal("awaiting_user", asked.Str("status"));
        Assert.Equal([true, true], await Marks());
        var op = await Act.Approve(c, await c.Call("action.get", new JsonObject { ["planId"] = asked.Str("planId") }));
        Assert.Equal("verified", op.Str("state"));
        Assert.Equal([Backup, Installer], disk.Recycled);
        Assert.Equal([false, false], await Marks());
    }
}
