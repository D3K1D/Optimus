using System.Text.Json.Nodes;
using OptimizationTool.Engine;
using OptimizationTool.Engine.Agent;
using OptimizationTool.Transport;

namespace OptimizationTool.Tests;

/// <summary>
/// contracts/m9-ai-powers.md §21.11 item 12 (phase 6, Design System Version 100/101): cards the AI makes. add_card's found
/// (caps, plain text, sources as references to what Optimus holds for this task, dropped and counted), explain_card and
/// guide_card (the open allowlist), note_card's looks_fixed / still_happening (opinions that change no status) and the
/// agent.ask intent recheck. Fake providers only: nothing here runs a command, opens a tool or calls an AI.
/// </summary>
public sealed class AiCardsTests
{
    private static async Task<(TestHost Host, Client C, string ReportId, string TaskId, FakeProvider Provider)> Start(FakeProvider? provider = null)
    {
        provider ??= new FakeProvider("anthropic_api");
        var host = TestHost.StartAgent(AgentSetup.Options(null, provider));
        var c = await host.ConnectAsync(minor: 5);
        var reportId = await AgentSetup.Report(c);
        await AgentSetup.SetKey(c);
        var taskId = (await AgentSetup.StartTask(c, reportId)).Str("taskId");
        return (host, c, reportId, taskId, provider);
    }

    private static Task<JsonObject> Tool(TestHost host, string taskId, string tool, JsonObject args) =>
        host.Server.Engine.Agent.CallToolAsync(taskId, tool, args, "in_app", null, default);

    /// <summary>A command the task ran (as run_command stores its trail item), without running anything.</summary>
    private static void Ran(TestHost host, string taskId, string commandId, string command, string output) =>
        host.Server.Engine.Store.Write(db => db.Exec("INSERT INTO agent_commands (command_id, task_id, body) VALUES ($c, $t, $b)", ("$c", commandId), ("$t", taskId),
            ("$b", new JsonObject { ["id"] = commandId, ["command"] = command, ["why"] = "w", ["state"] = "done", ["output"] = output, ["admin"] = false, ["exitCode"] = 0 }.ToJsonString())));

    private static async Task<JsonObject> CardView(Client c, string reportId, string cardId)
    {
        // The AI card is last in the deck: move it to the front, as the UI's focus does.
        var fu = await c.Call("followup.front", new JsonObject { ["reportId"] = reportId, ["cardIds"] = new JsonArray(cardId) });
        SchemaTests.AssertValid("followup", fu);
        return fu["card"]!.AsObject();
    }

    private static JsonObject Found(JsonArray sources) => new()
    {
        ["summary"] = "It closes during each export.​",
        ["facts"] = new JsonArray(new JsonObject { ["label"] = "Crashes", ["value"] = "6 in 7 days", ["tone"] = "bad" }),
        ["meter"] = new JsonObject { ["label"] = "Draw", ["value"] = 520, ["max"] = 550, ["unit"] = "W", ["mark"] = 440, ["markLabel"] = "80%" },
        ["eventsTitle"] = "Crashes",
        ["events"] = new JsonArray(new JsonObject { ["at"] = "Today 11:02", ["text"] = "It stopped", ["tone"] = "bad" }),
        ["sources"] = sources,
        ["next"] = "guide",
    };

    [Fact]
    public async Task AddCard_Found_KeepsOnlyThisTasksSources_CountsTheDrops_AndTheViewShowsOptimussOwnCopy()
    {
        var (host, c, reportId, taskId, _) = await Start();
        await using var _h = host;
        const string other = "task-0123456789abcdef"; // another task's trail item (starting a second task would end this one)
        Ran(host, taskId, "cmd-mine", "Get-CimInstance Win32_VideoController", "Name\nGPU A");
        Ran(host, other, "cmd-theirs", "Get-Process", "secret");
        var evidence = (await c.Call("report.get", new JsonObject { ["reportId"] = reportId }))["evidence"]![0]!.Str("id");

        var added = await Tool(host, taskId, "add_card", new JsonObject
        {
            ["title"] = "Photo app crashes", ["why"] = "Driver.", ["category"] = "performance",
            ["found"] = Found(new JsonArray(
                new JsonObject { ["label"] = "Graphics driver", ["commandId"] = "cmd-mine" },
                new JsonObject { ["label"] = "Theirs", ["commandId"] = "cmd-theirs" },
                new JsonObject { ["label"] = "Made up", ["commandId"] = "cmd-nope" },
                new JsonObject { ["label"] = "No op", ["operationId"] = "op-nope" },
                new JsonObject { ["label"] = "Scan", ["kind"] = "scan", ["evidenceId"] = evidence },
                new JsonObject { ["label"] = "No ev", ["evidenceId"] = "ev-nope" })),
        });
        Assert.True(added.Str("status") == "added", added.ToJsonString());
        Assert.Equal(4, added["droppedSources"]!.GetValue<int>());
        Assert.Null(added["dropped"]);

        var card = await CardView(c, reportId, added.Str("cardId"));
        var found = card["found"]!;
        Assert.Equal("It closes during each export.", found.Str("summary")); // format characters stripped
        Assert.Equal("guide", found.Str("next"));
        Assert.Equal(520, found["meter"]!["value"]!.GetValue<double>());
        var sources = found["sources"]!.AsArray();
        Assert.Equal(2, sources.Count);
        Assert.Equal(("command", "Get-CimInstance Win32_VideoController", "Name\nGPU A"), (sources[0].Str("kind"), sources[0].Str("command"), sources[0].Str("output")));
        Assert.Equal(("scan", evidence), (sources[1].Str("kind"), sources[1].Str("evidenceId")));
        Assert.DoesNotContain("secret", card.ToJsonString());
        Assert.DoesNotContain("cmd-mine", card.ToJsonString()); // references stay inside the host
        Assert.Null(card["explanation"]);
        Assert.Null(card["aiGuide"]);
    }

    [Fact]
    public async Task AddCard_Found_ASourcesKindIsTheHostsOwn_NeverTheAIs()
    {
        // §21 review D7: the AI calls a command a "file" and an evidence item a "command"; the card shows what Optimus holds.
        var (host, c, reportId, taskId, _) = await Start();
        await using var _h = host;
        Ran(host, taskId, "cmd-mine", "Get-Date", "today");
        var evidence = (await c.Call("report.get", new JsonObject { ["reportId"] = reportId }))["evidence"]![0]!.Str("id");
        var added = await Tool(host, taskId, "add_card", new JsonObject
        {
            ["title"] = "Clock", ["why"] = "W", ["category"] = "misc",
            ["found"] = Found(new JsonArray(
                new JsonObject { ["label"] = "Date", ["kind"] = "file", ["commandId"] = "cmd-mine" },
                new JsonObject { ["label"] = "Scan", ["kind"] = "command", ["evidenceId"] = evidence })),
        });
        Assert.True(added.Str("status") == "added", added.ToJsonString());
        var stored = host.Server.Engine.Store.Read(db => db.Scalar("SELECT state FROM followups WHERE report_id = $r", ("$r", reportId)) as string);
        Assert.DoesNotContain("\"file\"", stored ?? ""); // the AI's kind is not kept
        var sources = (await CardView(c, reportId, added.Str("cardId")))["found"]!["sources"]!.AsArray();
        Assert.Equal(["command", "scan"], sources.Select(s => s.Str("kind")));
    }

    [Fact]
    public async Task AddCard_Found_IsCappedAndPlain()
    {
        var (host, _, _, taskId, _) = await Start();
        await using var _h = host;
        async Task<string?> Refused(JsonObject found)
        {
            var r = await Tool(host, taskId, "add_card", new JsonObject { ["title"] = "T", ["why"] = "W", ["category"] = "misc", ["found"] = found });
            return r["error"]?.Str("code");
        }
        JsonArray Many(int n, Func<int, JsonNode> make) => new([.. Enumerable.Range(0, n).Select(i => (JsonNode?)make(i))]);
        Assert.Equal("invalid_arguments", await Refused(new JsonObject { ["summary"] = new string('a', AiCardSchemas.MaxSummary + 1) }));
        Assert.Equal("invalid_arguments", await Refused(new JsonObject { ["facts"] = Many(7, i => new JsonObject { ["label"] = "L", ["value"] = "V" }) }));
        Assert.Equal("invalid_arguments", await Refused(new JsonObject { ["facts"] = Many(1, i => new JsonObject { ["label"] = "L", ["value"] = new string('v', 81) }) }));
        Assert.Equal("invalid_arguments", await Refused(new JsonObject { ["facts"] = Many(1, i => new JsonObject { ["label"] = "L", ["value"] = "V", ["tone"] = "red" }) }));
        Assert.Equal("invalid_arguments", await Refused(new JsonObject { ["events"] = Many(13, i => new JsonObject { ["at"] = "x", ["text"] = "y" }) }));
        Assert.Equal("invalid_arguments", await Refused(new JsonObject { ["sources"] = Many(13, i => new JsonObject { ["label"] = "x", ["evidenceId"] = "ev-a" }) }));
        Assert.Equal("invalid_arguments", await Refused(new JsonObject { ["sources"] = Many(1, i => new JsonObject { ["label"] = "x", ["evidenceId"] = "ev-a", ["commandId"] = "cmd-a" }) }));
        Assert.Equal("invalid_arguments", await Refused(new JsonObject { ["sources"] = Many(1, i => new JsonObject { ["label"] = "x" }) }));
        Assert.Equal("invalid_arguments", await Refused(new JsonObject { ["meter"] = new JsonObject { ["label"] = "m", ["value"] = 1, ["max"] = 0 } }));
        Assert.Equal("invalid_arguments", await Refused(new JsonObject { ["meter"] = new JsonObject { ["label"] = "m", ["value"] = -1, ["max"] = 5 } }));
        Assert.Equal("invalid_arguments", await Refused(new JsonObject { ["next"] = "script" }));
        Assert.Equal("invalid_arguments", await Refused(new JsonObject { ["html"] = "<b>x</b>" }));
        Assert.Null(await Refused(new JsonObject
        {
            ["facts"] = Many(6, i => new JsonObject { ["label"] = "L" + i, ["value"] = "V" }),
            ["events"] = Many(12, i => new JsonObject { ["at"] = "t", ["text"] = "e" }),
        }));
    }

    [Fact]
    public async Task ExplainAndGuide_GoOnACardOfTheTask_OpenOnlyFromTheAllowlist_AndAppearInTheView()
    {
        var (host, c, reportId, taskId, _) = await Start();
        await using var _h = host;
        var cardId = (await Tool(host, taskId, "add_card", new JsonObject { ["title"] = "Screen sleeps", ["why"] = "W", ["category"] = "diagnostics" })).Str("cardId");
        JsonObject Ref(string id) => new() { ["cardId"] = id };

        var explained = await Tool(host, taskId, "explain_card", new JsonObject { ["cardRef"] = Ref(cardId), ["text"] = "First.\n\nSecond." });
        Assert.Equal("explained", explained.Str("status"));
        Assert.Equal("invalid_arguments", (await Tool(host, taskId, "explain_card", new JsonObject { ["cardRef"] = Ref("card-0000000000000000"), ["text"] = "x" }))["error"].Str("code"));
        Assert.Equal("invalid_arguments", (await Tool(host, taskId, "explain_card", new JsonObject { ["cardRef"] = Ref(cardId), ["text"] = new string('a', AiCardSchemas.MaxExplain + 1) }))["error"].Str("code"));

        JsonObject Guide(params JsonObject[] steps) => new() { ["cardRef"] = Ref(cardId), ["title"] = "You do this one.", ["intro"] = "About a minute.", ["steps"] = new JsonArray([.. steps]) };
        foreach (var bad in new[] { "regedit", "ms-settings:", "cmd", "Device_Manager", "https://example.com/" })
            Assert.Equal("invalid_arguments", (await Tool(host, taskId, "guide_card", Guide(new JsonObject { ["text"] = "Open it", ["open"] = bad })))["error"].Str("code"));
        Assert.Equal("invalid_arguments", (await Tool(host, taskId, "guide_card", Guide([.. Enumerable.Range(0, 9).Select(i => new JsonObject { ["text"] = "s" })])))["error"].Str("code"));
        Assert.Equal("invalid_arguments", (await Tool(host, taskId, "guide_card", Guide()))["error"].Str("code"));
        // S-9: no approval here, so nothing to run: a command line or web address in the text is refused, pointing to propose_fix.
        var run = await Tool(host, taskId, "guide_card", Guide(new JsonObject { ["text"] = "Press Win+R", ["detail"] = "Paste pwsh -NoProfile and press Enter." }));
        Assert.Equal("invalid_arguments", run["error"].Str("code"));
        Assert.Contains("propose_fix", run.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal("invalid_arguments", (await Tool(host, taskId, "explain_card", new JsonObject { ["cardRef"] = Ref(cardId), ["text"] = "See https://example.test/x." }))["error"].Str("code"));
        Assert.Equal("invalid_arguments", (await Tool(host, taskId, "add_card", new JsonObject { ["title"] = "Fix it", ["why"] = "Run cmd /c ver", ["category"] = "diagnostics" }))["error"].Str("code"));
        Assert.Equal("guided", (await Tool(host, taskId, "guide_card", Guide(
            new JsonObject { ["text"] = "Open Device Manager.", ["open"] = "device_manager" },
            new JsonObject { ["text"] = "Open power settings.", ["open"] = "ms-settings:powersleep", ["detail"] = "If there is none, skip." },
            new JsonObject { ["text"] = "Untick it." }))).Str("status"));

        var card = await CardView(c, reportId, cardId);
        Assert.Equal("First.\n\nSecond.", card["explanation"].Str("text"));
        Assert.Null(card["explanation"]!["taskId"]);
        Assert.Null(card["explanation"]!["tainted"]);
        var guide = card["aiGuide"]!;
        Assert.Equal(["device_manager", "ms-settings:powersleep"], guide["steps"]!.AsArray().Select(s => s!["open"]?.GetValue<string>()).OfType<string>());
        Assert.Null(guide["recheck"]);
    }

    [Fact]
    public async Task LooksFixed_And_StillHappening_AreOpinions_TheyChangeNoStatus()
    {
        var (host, c, reportId, taskId, _) = await Start();
        await using var _h = host;
        var cardId = (await Tool(host, taskId, "add_card", new JsonObject { ["title"] = "Screen sleeps", ["why"] = "W", ["category"] = "diagnostics" })).Str("cardId");
        await Tool(host, taskId, "guide_card", new JsonObject
        {
            ["cardRef"] = new JsonObject { ["cardId"] = cardId }, ["title"] = "You do this one.", ["intro"] = "Quick.", ["steps"] = new JsonArray(new JsonObject { ["text"] = "Do it." }),
        });
        foreach (var outcome in new[] { "still_happening", "looks_fixed" })
        {
            var noted = await Tool(host, taskId, "note_card", new JsonObject { ["cardId"] = cardId, ["text"] = "Looked again.", ["outcome"] = outcome });
            Assert.Equal("noted", noted.Str("status"));
            var card = await CardView(c, reportId, cardId);
            Assert.Equal(outcome, card["aiGuide"]!["recheck"].Str("outcome"));
            Assert.Null(card["fix"]); // no attempt, no fix state
            Assert.False(card["resolvable"]!.GetValue<bool>());
            Assert.Null(host.Server.Engine.Store.Read(db => FixAttempts.Current(db, cardId)));
            var listed = (await Tool(host, taskId, "get_cards", new JsonObject()))["cards"]!.AsArray().Single(x => x.Str("cardId") == cardId)!;
            Assert.Equal("open", listed.Str("status"));
        }
        // A new guide clears the old opinion.
        await Tool(host, taskId, "guide_card", new JsonObject
        {
            ["cardRef"] = new JsonObject { ["cardId"] = cardId }, ["title"] = "Try this.", ["intro"] = "Quick.", ["steps"] = new JsonArray(new JsonObject { ["text"] = "Do it again." }),
        });
        Assert.Null((await CardView(c, reportId, cardId))["aiGuide"]!["recheck"]);
        Assert.Equal("invalid_arguments", (await Tool(host, taskId, "note_card", new JsonObject { ["cardId"] = cardId, ["text"] = "x", ["outcome"] = "fixed" }))["error"].Str("code"));
    }

    [Fact]
    public async Task AskIntentRecheck_NeedsACard_AndTheHostWritesTheRequest()
    {
        var provider = new FakeProvider("anthropic_api", FakeProvider.Step(FakeProvider.Say("Looked again.")));
        var (host, c, _, taskId, _) = await Start(provider);
        await using var _h = host;
        var cardId = (await Tool(host, taskId, "add_card", new JsonObject { ["title"] = "Screen sleeps", ["why"] = "W", ["category"] = "diagnostics" })).Str("cardId");
        var e = await c.Fails("agent.ask", new JsonObject { ["idempotencyKey"] = Guid.NewGuid().ToString(), ["taskId"] = taskId, ["intent"] = "recheck" });
        Assert.Equal((ErrorCodes.InvalidParams, "cardId"), (e.Code, e.ErrorData.Str("field")));

        var turnId = (await c.Call("agent.ask", new JsonObject { ["idempotencyKey"] = Guid.NewGuid().ToString(), ["taskId"] = taskId, ["intent"] = "recheck", ["cardId"] = cardId })).Str("turnId");
        var question = await AgentSetup.TaskEvent(c, taskId, "agent.question", p => p.Str("turnId") == turnId);
        SchemaTests.AssertValid("event", question);
        Assert.Equal(("recheck", cardId), (question["payload"].Str("intent"), question["payload"].Str("cardId")));
        await AgentSetup.TaskEvent(c, taskId, "agent.message", p => p.Str("turnId") == turnId);
        var prompt = provider.Requests.First().Messages.OfType<UserText>().Last().Text;
        Assert.Contains($"asks you to look again", prompt);
        Assert.Contains("looks_fixed or still_happening", prompt);
        Assert.Contains(provider.Requests.First().Tools, t => t.Name == "guide_card");
        Assert.Contains(provider.Requests.First().Tools, t => t.Name == "explain_card");
    }
}
