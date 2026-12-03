using System.Text.Json.Nodes;
using OptimizationTool.Engine;
using OptimizationTool.Engine.Agent;
using OptimizationTool.Transport;

namespace OptimizationTool.Tests;

/// <summary>
/// contracts/m9-ai-powers.md §20.5: the first look is a host intent (agent.ask intent first_look). The host writes the request;
/// the user's words, when given, follow on their own "User:" line and are answered first; the stored question carries the
/// words and the intent. Fake providers only: nothing here touches this PC or calls an AI.
/// </summary>
public sealed class FirstLookTests
{
    private const string Look =
        "First look, started by the app after a new report: look over the user's latest report, PC specs and past reports. Tell them the 3 things that matter most, " +
        "and improve the suggestion cards where you can.";

    private static async Task<(TestHost Host, Client C, string ReportId, string TaskId)> Start(FakeProvider provider)
    {
        var host = TestHost.StartAgent(AgentSetup.Options(null, provider));
        var c = await host.ConnectAsync(minor: 5);
        var reportId = await AgentSetup.Report(c);
        await AgentSetup.SetKey(c);
        var taskId = (await AgentSetup.StartTask(c, reportId)).Str("taskId");
        return (host, c, reportId, taskId);
    }

    private static JsonObject AskParams(string taskId, string? text = null)
    {
        var p = new JsonObject { ["idempotencyKey"] = Guid.NewGuid().ToString(), ["taskId"] = taskId, ["intent"] = "first_look" };
        if (text is not null) p["text"] = text;
        return p;
    }

    private static string LastUserText(FakeProvider provider) => provider.Requests.First().Messages.OfType<UserText>().Last().Text;

    private static async Task Idle(TestHost host)
    {
        for (var i = 0; i < 500 && host.Server.Engine.Agent.HasActiveWork; i++) await Task.Delay(10);
    }

    [Fact]
    public async Task FirstLook_WithoutWords_TheHostWritesTheRequest_AndTheQuestionIsEmpty()
    {
        var provider = new FakeProvider("anthropic_api", FakeProvider.Step(FakeProvider.Say("Three things.")));
        var (host, c, _, taskId) = await Start(provider);
        await using var _h = host;
        var turnId = (await c.Call("agent.ask", AskParams(taskId))).Str("turnId");
        var question = await AgentSetup.TaskEvent(c, taskId, "agent.question", p => p.Str("turnId") == turnId);
        SchemaTests.AssertValid("event", question);
        Assert.Equal(("first_look", "", true), (question["payload"].Str("intent"), question["payload"].Str("text"), question["payload"]!["cardId"] is null));
        Assert.Null(question["payload"]!["attemptId"]);

        await AgentSetup.TaskEvent(c, taskId, "agent.message", p => p.Str("turnId") == turnId);
        var prompt = LastUserText(provider);
        Assert.EndsWith("\n" + Look, prompt);
        Assert.DoesNotContain("\nUser:", prompt);
        Assert.DoesNotContain("answer that first", prompt);
        Assert.StartsWith("[prompt-v15]", provider.Requests.First().System); // host-written ask text: the system prompt is unchanged
    }

    [Fact]
    public async Task FirstLook_WithWords_AddsThemOnTheirOwnUserLine_AnswerThatFirst_AndHistoryKeepsThemAcrossRestart()
    {
        var provider = new FakeProvider("anthropic_api", FakeProvider.Step(FakeProvider.Say("First your question, then three things.")));
        var (host, c, _, taskId) = await Start(provider);
        await using var _h = host;
        var turnId = (await c.Call("agent.ask", AskParams(taskId, "  Why is it loud?  "))).Str("turnId");
        var question = await AgentSetup.TaskEvent(c, taskId, "agent.question", p => p.Str("turnId") == turnId);
        SchemaTests.AssertValid("event", question);
        Assert.Equal(("first_look", "Why is it loud?"), (question["payload"].Str("intent"), question["payload"].Str("text")));

        await AgentSetup.TaskEvent(c, taskId, "agent.message", p => p.Str("turnId") == turnId);
        Assert.EndsWith("\n" + Look + "\nThe user also wrote what is below: answer that first.\nUser: Why is it loud?", LastUserText(provider));

        await Idle(host);
        await host.RestartAsync();
        c = await host.ConnectAsync(minor: 5);
        var history = (await c.Call("agent.get", new JsonObject { ["taskId"] = taskId }))["activity"]!.AsArray().Select(e => e!.AsObject()).ToList();
        var stored = history.Single(e => e.Str("type") == "agent.question")["payload"]!;
        Assert.Equal((turnId, "Why is it loud?", "first_look"), (stored.Str("turnId"), stored.Str("text"), stored.Str("intent")));
    }

    [Fact]
    public async Task FirstLook_WithACardReviseOrContext_IsInvalidParams_AndAsksNothing()
    {
        var provider = new FakeProvider("anthropic_api", FakeProvider.Step(FakeProvider.Say("x")));
        var (host, c, reportId, taskId) = await Start(provider);
        await using var _h = host;
        var cardId = (await c.Call("followup.get", new JsonObject { ["reportId"] = reportId }))["card"].Str("id");
        var cases = new (string Field, JsonNode Value)[]
        {
            ("cardId", cardId), ("revise", "plan-0000000000000000"),
            ("context", new JsonObject { ["benchRunId"] = "bench-0000000000000000", ["part"] = "cpu" }),
        };
        foreach (var (field, value) in cases)
        {
            var p = AskParams(taskId, "words");
            p[field] = value.DeepClone();
            var e = await c.Fails("agent.ask", p);
            Assert.Equal((ErrorCodes.InvalidParams, field), (e.Code, e.ErrorData.Str("field")));
        }
        var bogus = AskParams(taskId);
        bogus["intent"] = "look";
        Assert.Equal(ErrorCodes.InvalidParams, (await c.Fails("agent.ask", bogus)).Code);
        Assert.DoesNotContain(c.Events, e => e.Str("type") == "agent.question");
        Assert.Empty(provider.Requests);
    }

    [Fact]
    public async Task FirstLook_HasTheNormalBudgetOf16()
    {
        var forever = new FakeProvider("anthropic_api", [.. Enumerable.Range(0, 40).Select(_ => FakeProvider.Step(FakeProvider.Call(("list_capabilities", new JsonObject()))))]);
        var (host, c, _, taskId) = await Start(forever);
        await using var _h = host;
        var turnId = (await c.Call("agent.ask", AskParams(taskId))).Str("turnId");
        var failed = await AgentSetup.TaskEvent(c, taskId, "agent.turn", p => p.Str("turnId") == turnId && p.Str("status") == "failed");
        Assert.Equal(AgentService.TooManyCommands, failed["payload"].Str("code")); // m9 §21.11 item 8
        Assert.Equal(16, forever.Requests.Count);
    }
}
