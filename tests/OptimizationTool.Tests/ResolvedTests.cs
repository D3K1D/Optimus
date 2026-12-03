using System.Text.Json.Nodes;
using OptimizationTool.Engine;
using OptimizationTool.Engine.Agent;
using OptimizationTool.Transport;

namespace OptimizationTool.Tests;

/// <summary>
/// contracts/m9-ai-powers.md §20.4 "Resolved": followup.respond option resolved needs the AI's opinion nothing_to_fix on the
/// card's current fix attempt; it records the cross-scan disposition resolved (finding scope, no expiry, by the AI's label,
/// ends on a severity rise); a card without a finding just leaves; threats and highest-severity security findings are
/// refused. Fake audit and fake provider only: nothing here touches this PC or calls an AI.
/// </summary>
public class ResolvedTests
{
    private static (TestHost Host, FakeWorld World) Start(bool threat = false)
    {
        var world = new FakeWorld { FreeGiB = 10, ActiveThreat = threat };
        var modules = FakeAudit.Modules(world, new CollectorOptions(), sampler: false);
        return (TestHost.StartAgent(AgentSetup.Options(null, new FakeProvider("anthropic_api")), modules), world);
    }

    private static async Task<(JsonObject Report, JsonObject Followup)> Scan(Client c)
    {
        var (scan, _) = await c.ScanAsync("audit.full");
        var report = await c.Call("report.get", new JsonObject { ["reportId"] = scan.Str("reportId") });
        return (report, await c.Call("followup.get", new JsonObject { ["reportId"] = scan.Str("reportId") }));
    }

    private static JsonObject Finding(JsonObject report, string ruleId) => report["findings"]!.AsArray().Single(f => f.Str("ruleId") == ruleId)!.AsObject();
    private static string CardOf(JsonObject report, string ruleId) => Ids.Card(report.Str("reportId"), Finding(report, ruleId).Str("id"));
    private static IEnumerable<JsonObject> Visible(JsonObject f) => new[] { f["card"] }.Concat(f["upcoming"]!.AsArray()).OfType<JsonObject>();

    private static void Opinion(TestHost host, string reportId, string cardId, string outcome = "nothing_to_fix", string by = "Claude") =>
        host.Server.Engine.Store.Write(db =>
        {
            var attemptId = FixAttempts.Start(db, "task-resolved", reportId, cardId, null, by);
            FixAttempts.SetOpinion(db, FixAttempts.Get(db, attemptId)!, outcome, by);
            return attemptId;
        });

    private static JsonObject Resolve(JsonObject f, string cardId) =>
        Rpc.Respond(f.Str("reportId"), (long)f["revision"]!, "card", cardId, option: "resolved");

    private static async Task<string> Reason(Client c, JsonObject p)
    {
        var e = await c.Fails("followup.respond", p);
        Assert.Equal(ErrorCodes.InvalidState, e.Code);
        return e.ErrorData.Str("reason");
    }

    [Fact]
    public async Task Resolved_NeedsTheOpinion_IsACrossScanDisposition_ThatRestores_AndEndsOnASeverityRise()
    {
        var (host, world) = Start();
        await using var _ = host;
        var c = await host.ConnectAsync(minor: 5);
        await Rpc.OnboardLocal(c, uses: [], goals: []);
        var (r1, f) = await Scan(c);
        var reportId = r1.Str("reportId");
        var storage = Finding(r1, "storage.system_low");
        var cardId = CardOf(r1, "storage.system_low");
        Assert.Contains(Visible(f), x => x.Str("id") == cardId);
        Assert.All(Visible(f), x => Assert.False((bool)x["resolvable"]!));

        // No attempt, then an attempt whose opinion is needs_user: refused, nothing changes.
        Assert.Equal("no_opinion", await Reason(c, Resolve(f, cardId)));
        Opinion(host, reportId, cardId, "needs_user");
        Assert.Equal("no_opinion", await Reason(c, Resolve(f, cardId)));
        Opinion(host, reportId, cardId);
        f = await c.Call("followup.get", new JsonObject { ["reportId"] = reportId });
        Assert.True((bool)Visible(f).Single(x => x.Str("id") == cardId)["resolvable"]!);
        SchemaTests.AssertValid("followup", f);

        f = await c.Call("followup.respond", Resolve(f, cardId));
        Assert.DoesNotContain(Visible(f), x => x.Str("id") == cardId);
        var decision = f["decisions"]!.AsArray().Single(d => d.Str("cardId") == cardId)!;
        Assert.Equal("resolved", decision.Str("status"));
        Assert.Equal(storage.Str("id"), decision.Str("findingId")); // the full report's Restore goes through finding.clearDisposition
        SchemaTests.AssertValid("followup", f);
        var reread = await c.Call("report.get", new JsonObject { ["reportId"] = reportId });
        var disposition = Finding(reread, "storage.system_low")["disposition"]!;
        Assert.Equal("resolved", disposition.Str("status"));
        Assert.Equal("finding", disposition.Str("scope"));
        Assert.Null(disposition["expiresAt"]);
        Assert.Equal("Claude", disposition.Str("by"));
        Assert.False(Finding(reread, "fw.public_off")["disposition"] is JsonObject);
        SchemaTests.AssertValid("report", reread);

        // finding.setDisposition cannot set it: only the user's acceptance of an AI's conclusion does.
        Assert.Equal("status", (await c.Fails("finding.setDisposition", new JsonObject
        {
            ["idempotencyKey"] = "s1", ["reportId"] = reportId, ["findingId"] = storage.Str("id"), ["status"] = "resolved", ["scope"] = "finding",
        })).ErrorData.Str("field"));

        // get_cards and get_findings show it.
        await AgentSetup.SetKey(c);
        var taskId = (await AgentSetup.StartTask(c, reportId)).Str("taskId");
        var cards = await host.Server.Engine.Agent.CallToolAsync(taskId, "get_cards", null, "in_app", null, default);
        Assert.Equal("resolved", cards["cards"]!.AsArray().Single(x => x.Str("cardId") == cardId)!.Str("status"));
        var findings = await host.Server.Engine.Agent.CallToolAsync(taskId, "get_findings", null, "in_app", null, default);
        var projected = findings["findings"]!.AsArray().Single(x => x.Str("ruleId") == "storage.system_low")!["disposition"]!;
        Assert.Equal("resolved", projected.Str("status"));
        Assert.Equal("Claude", projected.Str("by"));

        // A later scan keeps it out of the cards and lists it as resolved.
        var (r2, f2) = await Scan(c);
        var card2 = CardOf(r2, "storage.system_low");
        Assert.Equal("resolved", Finding(r2, "storage.system_low")["disposition"].Str("status"));
        Assert.Equal("resolved", f2["decisions"]!.AsArray().Single(d => d.Str("cardId") == card2)!.Str("status"));
        Assert.DoesNotContain(Visible(f2), x => x.Str("id") == card2);
        Assert.Equal(2, (int)f2["pendingCount"]!);

        // Restore: the card is back at the front.
        f2 = await c.Call("finding.clearDisposition", new JsonObject
        {
            ["idempotencyKey"] = "c1", ["reportId"] = r2.Str("reportId"), ["findingId"] = Finding(r2, "storage.system_low").Str("id"),
        });
        Assert.Equal(card2, f2["card"].Str("id"));
        var restored = await c.Call("report.get", new JsonObject { ["reportId"] = r2.Str("reportId") });
        Assert.Null(Finding(restored, "storage.system_low")["disposition"]);

        // Resolved again; then the severity rises (medium → high) and it no longer applies.
        Opinion(host, r2.Str("reportId"), card2, by: "ChatGPT");
        f2 = await c.Call("followup.respond", Resolve(f2, card2));
        Assert.Equal("ChatGPT", (await c.Call("report.get", new JsonObject { ["reportId"] = r2.Str("reportId") }))["findings"]!.AsArray()
            .Single(x => x.Str("ruleId") == "storage.system_low")!["disposition"].Str("by"));
        world.FreeGiB = 2;
        var (r3, f3) = await Scan(c);
        Assert.Equal("high", Finding(r3, "storage.system_low").Str("severity"));
        Assert.Null(Finding(r3, "storage.system_low")["disposition"]);
        Assert.Contains(Visible(f3), x => x.Str("id") == CardOf(r3, "storage.system_low"));
    }

    [Fact]
    public async Task Resolved_IsRefused_OnAThreat_AndOnAHighestSeveritySecurityFinding()
    {
        var (host, _) = Start(threat: true);
        await using var _h = host;
        var c = await host.ConnectAsync(minor: 5);
        await Rpc.OnboardLocal(c, uses: [], goals: []);
        var (report, f) = await Scan(c);
        var reportId = report.Str("reportId");

        var threat = CardOf(report, "av.active_threat");
        Opinion(host, reportId, threat);
        f = await c.Call("followup.get", new JsonObject { ["reportId"] = reportId });
        Assert.False((bool)Visible(f).Single(x => x.Str("id") == threat)["resolvable"]!);
        Assert.Equal("threat", await Reason(c, Resolve(f, threat)));

        // The public firewall finding (security, high) raised to the highest severity in the stored report.
        var fw = CardOf(report, "fw.public_off");
        Opinion(host, reportId, fw);
        f = await c.Call("followup.get", new JsonObject { ["reportId"] = reportId });
        Assert.True((bool)Visible(f).Single(x => x.Str("id") == fw)["resolvable"]!); // high: allowed
        host.Server.Engine.Store.Write(db =>
        {
            var body = (JsonObject)JsonNode.Parse((string)db.Scalar("SELECT body FROM reports WHERE report_id = $r", ("$r", reportId))!)!;
            body["findings"]!.AsArray().Single(x => x.Str("ruleId") == "fw.public_off")!["severity"] = "critical";
            db.Exec("UPDATE reports SET body = $b WHERE report_id = $r", ("$b", body.ToJsonString()), ("$r", reportId));
            return 0;
        });
        f = await c.Call("followup.get", new JsonObject { ["reportId"] = reportId });
        Assert.False((bool)Visible(f).Single(x => x.Str("id") == fw)["resolvable"]!);
        Assert.Equal("highest_severity", await Reason(c, Resolve(f, fw)));

        // Nothing was recorded.
        var reread = await c.Call("report.get", new JsonObject { ["reportId"] = reportId });
        Assert.All(reread["findings"]!.AsArray(), x => Assert.Null(x!["disposition"]));
        Assert.Contains(Visible(f), x => x.Str("id") == threat);
    }

    [Fact]
    public async Task BringingBack_AResolvedCard_MakesItAPlainCard_WithoutTheOpinionOrTheNote()
    {
        // Design v96: clearDisposition of a resolved finding ends the card's attempt and clears its opinion and note (as fix.dismiss).
        var (host, _) = Start();
        await using var _h = host;
        var c = await host.ConnectAsync(minor: 5);
        await Rpc.OnboardLocal(c, uses: [], goals: []);
        var (report, f) = await Scan(c);
        var reportId = report.Str("reportId");
        var findingId = Finding(report, "storage.system_low").Str("id");
        var cardId = CardOf(report, "storage.system_low");
        Opinion(host, reportId, cardId);
        Assert.True(host.Server.Engine.Store.Write(db => Followups.NoteCard(db, reportId, cardId, "Fine as it is.", "task-resolved", "Claude")));
        f = await c.Call("followup.get", new JsonObject { ["reportId"] = reportId });
        var before = Visible(f).Single(x => x.Str("id") == cardId);
        Assert.True((bool)before["resolvable"]!);
        Assert.Equal("Fine as it is.", before.Str("note"));
        Assert.NotNull(before["fix"]); // the opinion's panel shows before
        await c.Call("followup.respond", Resolve(f, cardId));

        f = await c.Call("finding.clearDisposition", new JsonObject { ["idempotencyKey"] = Guid.NewGuid().ToString(), ["reportId"] = reportId, ["findingId"] = findingId });
        var back = f["card"]!.AsObject();
        Assert.Equal(cardId, back.Str("id"));
        Assert.False((bool)back["resolvable"]!);
        Assert.Null(back["fix"]); // no "nothing to fix" panel
        Assert.Null(back["note"]);
        Assert.Null(back["noteBy"]);
        SchemaTests.AssertValid("followup", f);
        Assert.Equal("no_opinion", await Reason(c, Resolve(f, cardId)));
    }

    [Fact]
    public async Task Resolved_IsRefused_OnAnAiCard_ThatPointsAtAThreat_OrAHighestSeveritySecurityFinding()
    {
        var (host, _) = Start(threat: true);
        await using var _h = host;
        var c = await host.ConnectAsync(minor: 5);
        await Rpc.OnboardLocal(c, uses: [], goals: []);
        var (report, f) = await Scan(c);
        var reportId = report.Str("reportId");
        var store = host.Server.Engine.Store;
        var threatId = Finding(report, "av.active_threat").Str("id");
        var fwId = Finding(report, "fw.public_off").Str("id");
        var storageId = Finding(report, "storage.system_low").Str("id");
        // An AI card naming the threat among other findings, and one naming the firewall finding raised to the highest severity.
        var onThreat = store.Write(db => Followups.AddAiCard(db, reportId, "task-ai-1", "Check this file", "It looks fine.", "security", [storageId, threatId], [], "Claude"))!;
        var onCritical = store.Write(db => Followups.AddAiCard(db, reportId, "task-ai-2", "Firewall", "It looks fine.", "security", [fwId], [], "Claude"))!;
        store.Write(db =>
        {
            var body = (JsonObject)JsonNode.Parse((string)db.Scalar("SELECT body FROM reports WHERE report_id = $r", ("$r", reportId))!)!;
            body["findings"]!.AsArray().Single(x => x.Str("ruleId") == "fw.public_off")!["severity"] = "critical";
            db.Exec("UPDATE reports SET body = $b WHERE report_id = $r", ("$b", body.ToJsonString()), ("$r", reportId));
            return 0;
        });
        Opinion(host, reportId, onThreat);
        Opinion(host, reportId, onCritical);
        f = await c.Call("followup.get", new JsonObject { ["reportId"] = reportId });
        while (!Visible(f).Any(x => x.Str("id") == onThreat) || !Visible(f).Any(x => x.Str("id") == onCritical))
            f = await c.Call("followup.respond", Rpc.Respond(reportId, (long)f["revision"]!, "card", f["card"].Str("id"), option: "ignore"));

        Assert.False((bool)Visible(f).Single(x => x.Str("id") == onThreat)["resolvable"]!);
        Assert.Equal("threat", await Reason(c, Resolve(f, onThreat)));
        Assert.False((bool)Visible(f).Single(x => x.Str("id") == onCritical)["resolvable"]!);
        Assert.Equal("highest_severity", await Reason(c, Resolve(f, onCritical)));

        // Both stay, and nothing was recorded.
        f = await c.Call("followup.get", new JsonObject { ["reportId"] = reportId });
        Assert.Contains(Visible(f), x => x.Str("id") == onThreat);
        Assert.Contains(Visible(f), x => x.Str("id") == onCritical);
        Assert.DoesNotContain(f["decisions"]!.AsArray(), d => d.Str("cardId") == onThreat || d.Str("cardId") == onCritical);
        var reread = await c.Call("report.get", new JsonObject { ["reportId"] = reportId });
        Assert.DoesNotContain(reread["findings"]!.AsArray(), x => x!["disposition"]?.Str("status") == "resolved");
    }

    [Fact]
    public async Task Resolved_OnACardWithoutAFinding_JustRemovesIt()
    {
        var (host, _) = Start();
        await using var _h = host;
        var c = await host.ConnectAsync(minor: 5);
        await Rpc.OnboardLocal(c, uses: [], goals: []);
        var (report, f) = await Scan(c);
        var reportId = report.Str("reportId");
        var store = host.Server.Engine.Store;
        var ai = store.Write(db => Followups.AddAiCard(db, reportId, "task-ai", "App A starts with Windows", "It starts with Windows.", "performance", [], [], "Claude"))!;
        var checkup = store.Write(db => Followups.UpsertCheckupCard(db, reportId, "k1", "bug", "A known issue", "Updates fail on some PCs.", "diagnostics",
            new JsonArray(new JsonObject { ["sourceId"] = "src-0000000000000000", ["title"] = "Source", ["domain"] = "example.com" }), "Claude", 8, "2026-11-27T00:00:00Z"))!;
        f = await c.Call("followup.get", new JsonObject { ["reportId"] = reportId });
        while (!Visible(f).Any(x => x.Str("id") == ai))
            f = await c.Call("followup.respond", Rpc.Respond(reportId, (long)f["revision"]!, "card", f["card"].Str("id"), option: "ignore"));

        Assert.Equal("no_opinion", await Reason(c, Resolve(f, ai)));
        Opinion(host, reportId, ai);
        Opinion(host, reportId, checkup);
        f = await c.Call("followup.get", new JsonObject { ["reportId"] = reportId });
        Assert.True((bool)Visible(f).Single(x => x.Str("id") == ai)["resolvable"]!);
        f = await c.Call("followup.respond", Resolve(f, ai));
        f = await c.Call("followup.respond", Resolve(f, checkup));
        foreach (var id in new[] { ai, checkup })
        {
            var d = f["decisions"]!.AsArray().Single(x => x.Str("cardId") == id)!;
            Assert.Equal("ignored", d.Str("status")); // as Ignore does: no disposition, restorable in this report
            Assert.Null(d["findingId"]);
        }
        Assert.DoesNotContain(Visible(f), x => x.Str("id") == ai || x.Str("id") == checkup);
        SchemaTests.AssertValid("followup", f);
        var reread = await c.Call("report.get", new JsonObject { ["reportId"] = reportId });
        Assert.DoesNotContain(reread["findings"]!.AsArray(), x => x!["disposition"]?.Str("status") == "resolved");
    }

    [Fact]
    public void IsThreat_FollowsTheResearchVetoList()
    {
        var report = new JsonObject
        {
            ["evidence"] = new JsonArray(
                new JsonObject { ["id"] = "ev-1", ["value"] = new JsonObject { ["resourceFiles"] = new JsonArray("C:\\Users\\x\\Downloads\\Bad.exe") } },
                new JsonObject { ["id"] = "ev-2", ["value"] = new JsonObject { ["image"] = "C:\\Program Files\\Tool\\bad.EXE" } },
                new JsonObject { ["id"] = "ev-3", ["value"] = new JsonObject { ["payload"] = "\"C:\\Apps\\good.exe\" --start" , ["image"] = "C:\\Apps\\good.exe" } },
                new JsonObject { ["id"] = "ev-4", ["value"] = new JsonObject { ["payload"] = "C:\\Temp\\bad.exe" } }),
        };
        JsonObject F(string rule, params string[] ev) => new() { ["ruleId"] = rule, ["evidenceIds"] = new JsonArray(ev.Select(e => (JsonNode?)e).ToArray()) };
        Assert.True(ResearchPolicy.IsThreat(report, F("av.active_threat")));
        Assert.True(ResearchPolicy.IsThreat(report, F("x.rule", "ev-1")));         // the threat record itself
        Assert.True(ResearchPolicy.IsThreat(report, F("startup.many_entries", "ev-2"))); // the file a threat record names (any case)
        Assert.True(ResearchPolicy.IsThreat(report, F("startup.many_entries", "ev-4")));
        Assert.False(ResearchPolicy.IsThreat(report, F("startup.many_entries", "ev-3")));
        Assert.False(ResearchPolicy.IsThreat(report, F("storage.system_low")));
    }
}
