using System.Text.Json.Nodes;
using OptimizationTool.Desktop.Bridge;

namespace OptimizationTool.Desktop.Tests;

/// <summary>
/// m9 §20.7 shell.revealItem and the item list in the native approval: the page names a plan, a step and an item; the shell
/// asks the host (files.revealPath, shell-only) for the stored path and shows it in File Explorer (a fake here: nothing opens).
/// A path from the page is never taken.
/// </summary>
public sealed class ItemRevealerTests
{
    private const string Doc = "https://app.optimizationtool.invalid/index.html";
    private readonly List<string> _revealed = [];
    private long _now = 1_000_000;

    private sealed class Backend(Func<string, JsonObject?, JsonObject> answer) : IBackend
    {
        public List<(string Method, JsonObject? Params)> Calls { get; } = [];
        public Task<JsonObject> CallAsync(string method, JsonObject? parameters, CancellationToken ct)
        {
            Calls.Add((method, parameters));
            return Task.FromResult(answer(method, parameters));
        }
    }

    private static JsonObject Path_(string path) => new() { ["result"] = new JsonObject { ["path"] = path } };

    private async Task<(JsonNode Reply, Backend Backend)> Reveal(Func<string, JsonObject?, JsonObject> answer, string paramsJson = """{"planId":"plan-1","n":1,"item":2}""")
    {
        var backend = new Backend(answer);
        var dispatcher = new BridgeDispatcher(new BridgeRouter(), backend, AppLog.Disabled, reveals: new ItemRevealer(_revealed.Add, () => _now += 10_000_000));
        var reply = await dispatcher.HandleAsync($$$"""{"type":"rpc","id":7,"method":"shell.revealItem","params":{{{paramsJson}}}}""", Doc, true, default);
        return (JsonNode.Parse(reply!)!, backend);
    }

    [Fact]
    public async Task Shows_the_path_stored_in_the_plan()
    {
        var (reply, backend) = await Reveal((_, _) => Path_(@"C:\Users\u\Downloads\a.zip"));
        Assert.Equal("opened", reply["result"]!["status"]!.GetValue<string>());
        Assert.Equal([@"C:\Users\u\Downloads\a.zip"], _revealed);
        var (method, p) = Assert.Single(backend.Calls);
        Assert.Equal(ItemRevealer.HostMethod, method);
        Assert.Equal("""{"planId":"plan-1","n":1,"item":2}""", p!.ToJsonString());
    }

    [Theory]
    [InlineData("""{"planId":"plan-1","n":1,"item":2,"path":"C:\\Windows"}""")]
    [InlineData("""{"path":"C:\\Windows\\System32"}""")]
    [InlineData("""{"planId":"plan-1","n":1,"item":"C:\\x"}""")]
    [InlineData("""{"planId":"plan-1","n":0,"item":1}""")]
    [InlineData("""{"planId":"plan-1","n":1,"item":21}""")]
    public async Task Never_takes_a_path_or_bad_numbers_from_the_page(string paramsJson)
    {
        var (reply, backend) = await Reveal((_, _) => throw new InvalidOperationException("host asked"), paramsJson);
        Assert.Equal(-32602, reply["error"]!["code"]!.GetValue<int>());
        Assert.Empty(backend.Calls);
        Assert.Empty(_revealed);
    }

    [Theory]
    [InlineData(@"\\server\share\x")]
    [InlineData(@"C:\Users\u\..\x")]
    [InlineData("C:\\x\"y")]
    [InlineData("relative\\x")]
    public async Task A_stored_path_that_is_not_plain_and_local_is_not_shown(string stored)
    {
        var (reply, _) = await Reveal((_, _) => Path_(stored));
        Assert.Equal("unknown", reply["result"]!["status"]!.GetValue<string>());
        Assert.Empty(_revealed);
    }

    [Fact]
    public async Task An_unknown_item_is_unknown_and_the_page_cannot_ask_the_host_itself()
    {
        var (reply, _) = await Reveal((_, _) => new JsonObject { ["error"] = new JsonObject { ["code"] = -32001, ["message"] = "Not found." } });
        Assert.Equal("unknown", reply["result"]!["status"]!.GetValue<string>());
        Assert.Contains(ItemRevealer.Method, (IEnumerable<string>)BridgeRouter.ShellMethods);
        Assert.DoesNotContain(ItemRevealer.HostMethod, (IEnumerable<string>)BridgeRouter.DesktopMethods);
        var refused = new BridgeRouter().Evaluate("""{"type":"rpc","id":1,"method":"files.revealPath","params":{"planId":"plan-1","n":1,"item":1}}""", Doc, true);
        Assert.IsType<BridgeDecision.Reply>(refused);
    }

    // ---------------------------------------------------------------- the native approval's item list

    private static JsonObject RecyclePlan() => JsonNode.Parse("""
        {"planId":"plan-1","actionId":"files.recycle","label":"Move to the Recycle Bin","kind":"setting","what":"Moves the listed files.",
         "expiresAt":"2099-01-01T00:00:00Z","privilege":"none","flags":[],"rows":[{"label":"Items","before":"2 items","after":"In the Recycle Bin"}],
         "context":[],"tradeoffs":[],"undo":{"supported":true,"conditions":"You can put them back from the Recycle Bin."},"requestedBy":{"kind":"user"},
         "itemList":{"kind":"recycle","totalBytes":10307921510,"items":[
           {"n":1,"name":"Old phone backup 2023","kind":"folder","place":"Downloads","size":10307921510,"files":1204,"changed":"2024-03-14T12:00:00Z","used":"2024-04-02T12:00:00Z"},
           {"n":2,"name":"invoice-scan.pdf","kind":"file","place":"Downloads › Scans","size":2202010,"files":null,"changed":"2025-02-01T12:00:00Z","used":null}],
          "leftOut":[{"name":"Camera roll","reason":"cloud"},{"name":"Shortcut to Projects","reason":"unsafe"}]}}
        """)!.AsObject();

    [Fact]
    public void Approval_lists_every_item_with_the_designs_words()
    {
        var view = PlanView.From(RecyclePlan())!;
        Assert.Equal("Move 2 items to the Recycle Bin?", view.Title);
        Assert.Contains(PlanItemsView.RecycleBadge, view.Steps[0].Badges);
        var lines = ApprovalDialogText.PlanBody(view).Select(l => (l.Kind, l.Text)).ToList();
        Assert.Contains((DialogLineKind.ItemTotal, "2 items · 9.6 GB"), lines);
        Assert.Contains((DialogLineKind.ItemName, "Old phone backup 2023"), lines);
        Assert.Contains((DialogLineKind.ItemMeta, "Downloads › Scans"), lines);
        Assert.Contains(lines, l => l.Kind == DialogLineKind.ItemMeta && l.Text.StartsWith("9.6 GB · 1,204 files · Changed ", StringComparison.Ordinal) && l.Text.Contains("Last used", StringComparison.Ordinal));
        Assert.Contains((DialogLineKind.LeftOut, "Camera roll · Left out: kept in OneDrive or another cloud folder"), lines);
        Assert.Contains((DialogLineKind.LeftOut, "Shortcut to Projects · Left out: Optimus can’t move it safely"), lines);
        Assert.Contains((DialogLineKind.Undo, "You can put them back from the Recycle Bin."), lines);
        Assert.DoesNotContain(lines, l => l.Kind == DialogLineKind.Row); // the list replaces the summary row
        // RemovalWords "Native window list": a Show in File Explorer after each item's facts, naming its step and item.
        var shows = ApprovalDialogText.PlanBody(view).Where(l => l.Kind == DialogLineKind.ItemShow).ToList();
        Assert.Equal([(1, 1), (1, 2)], shows.Select(l => (l.Step, l.Item)));
        Assert.All(shows, l => Assert.Equal("Show in File Explorer", l.Text));
        Assert.Equal("plan-1", view.PlanId);
    }

    [Fact]
    public void A_put_back_lists_no_Show_button()
    {
        var plan = RecyclePlan();
        plan["itemList"]!["kind"] = "putBack";
        Assert.DoesNotContain(ApprovalDialogText.PlanBody(PlanView.From(plan)!), l => l.Kind == DialogLineKind.ItemShow);
    }

    [Fact]
    public void More_than_twenty_items_or_a_malformed_list_refuses_the_view()
    {
        var plan = RecyclePlan();
        var items = plan["itemList"]!["items"]!.AsArray();
        for (var i = 3; i <= 21; i++) items.Add(new JsonObject { ["n"] = i, ["name"] = "f" + i, ["place"] = "Downloads", ["size"] = 1 });
        Assert.Null(PlanView.From(plan));
        var bad = RecyclePlan();
        bad["itemList"]!["items"]![0]!["name"] = "";
        Assert.Null(PlanView.From(bad));
    }
}
