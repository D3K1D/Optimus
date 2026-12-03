using System.Text.Json.Nodes;
using OptimizationTool.Engine;

namespace OptimizationTool.Tests;

/// <summary>
/// contracts/m9-ai-powers.md §20.3: cards that ask the user a question carry <c>question: true</c> in followup.get (the card
/// and the upcoming ones). The "ends in a question" cases live in ui/fixtures/question-cases.json, which the fixture's own
/// test reads too, so the host and the fixture answer every case alike.
/// </summary>
public class QuestionCardTests
{
    private static JsonArray Cases()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "OptimizationTool.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var doc = JsonNode.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "ui", "fixtures", "question-cases.json")))!;
        return doc["cases"]!.AsArray();
    }

    [Fact]
    public void EndsInQuestion_AnswersEverySharedCase()
    {
        var cases = Cases();
        Assert.True(cases.Count >= 30);
        foreach (var c in cases)
        {
            var text = c!["text"]?.GetValue<string>();
            Assert.True(Followups.EndsInQuestion(text) == c["question"]!.GetValue<bool>(), $"case {JsonValue.Create(text)?.ToJsonString() ?? "null"}");
        }
    }

    [Fact]
    public void ReportCardsAskInTheirText_AiCardsInTheirTitleOrReason()
    {
        Assert.True(Followups.IsQuestion(new JsonObject { ["origin"] = "report", ["title"] = "Firewall", ["text"] = "Did you turn it off yourself?" }));
        Assert.False(Followups.IsQuestion(new JsonObject { ["origin"] = "report", ["title"] = "Is it off?", ["text"] = "The firewall is off." }));
        Assert.True(Followups.IsQuestion(new JsonObject { ["origin"] = "ai", ["title"] = "Do you still use this app?", ["text"] = "It starts with Windows.", ["why"] = "It starts with Windows." }));
        Assert.True(Followups.IsQuestion(new JsonObject { ["origin"] = "ai", ["title"] = "Startup app", ["text"] = "x", ["why"] = "Do you still use it?" }));
        // A check-up card: its reason is its text.
        Assert.True(Followups.IsQuestion(new JsonObject { ["origin"] = "ai", ["title"] = "Known issue", ["text"] = "Did the last update fail?" }));
        Assert.False(Followups.IsQuestion(new JsonObject { ["origin"] = "ai", ["title"] = "Startup app", ["text"] = "It starts with Windows.", ["why"] = "It starts with Windows." }));
    }

    [Fact]
    public async Task FollowupViews_CarryQuestion()
    {
        var world = new FakeWorld { FreeGiB = 10 };
        await using var host = TestHost.StartAgent(AgentSetup.Options(null, new FakeProvider("anthropic_api")), FakeAudit.Modules(world, new CollectorOptions(), sampler: false));
        var c = await host.ConnectAsync(minor: 4);
        await Rpc.OnboardLocal(c, uses: [], goals: []);
        var (scan, _) = await c.ScanAsync("audit.full");
        var reportId = scan.Str("reportId");
        var store = host.Server.Engine.Store;
        var before = await c.Call("followup.get", new JsonObject { ["reportId"] = reportId });
        foreach (var card in new[] { before["card"]! }.Concat(before["upcoming"]!.AsArray()))
            Assert.Equal(Followups.EndsInQuestion(card!.Str("text")), (bool)card!["question"]!); // a report card asks in its text
        // Two AI cards at the end of the queue, the first one asking; the report cards ahead of them are ignored.
        store.Write(db => Followups.AddAiCard(db, reportId, "task-q", "Do you still use App A?", "It starts with Windows.", "performance", [], [], "Claude"));
        store.Write(db => Followups.AddAiCard(db, reportId, "task-q", "App B starts with Windows", "It starts with Windows.", "performance", [], [], "Claude"));
        var f = await c.Call("followup.get", new JsonObject { ["reportId"] = reportId });
        while (f["card"] is JsonObject first && first["origin"]?.GetValue<string>() != "ai")
            f = await c.Call("followup.respond", Rpc.Respond(reportId, (long)f["revision"]!, "card", first.Str("id"), option: "ignore"));
        SchemaTests.AssertValid("followup", f);
        Assert.True((bool)f["card"]!["question"]!);
        Assert.False((bool)f["upcoming"]![0]!["question"]!);
    }
}
