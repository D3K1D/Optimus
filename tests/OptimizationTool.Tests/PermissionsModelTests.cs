using System.Text.Json.Nodes;
using OptimizationTool.Engine;
using OptimizationTool.Engine.Agent;
using OptimizationTool.Transport;

namespace OptimizationTool.Tests;

/// <summary>
/// m9 §21.11 item 11 (part M): the permissions model <c>commands</c>. The stored record's migration from every version 1
/// combination (never lowering a grant, idempotent), failing closed on an unknown or corrupt record, the stored-grant
/// migration, each gate reading the new fields, and the removed limits staying gone. Fake providers only: nothing touches
/// this PC.
/// </summary>
public sealed class PermissionsModelTests
{
    private static JsonObject V1(bool specs, bool history, bool names, bool checks, string changes, bool scripts, bool web, bool? admin)
    {
        var d = new JsonObject { ["checks"] = checks, ["changes"] = changes, ["scripts"] = scripts, ["web"] = web };
        if (admin is not null) d["admin"] = admin;
        return new JsonObject
        {
            ["version"] = 1, ["revision"] = 7, ["set"] = true,
            ["see"] = new JsonObject { ["specs"] = specs, ["history"] = history, ["names"] = names }, ["do"] = d,
        };
    }

    private static readonly bool[] Bools = [false, true];

    // ---------------------------------------------------------------- the migration table

    [Fact]
    public void EveryVersion1Combination_Migrates_NeverLowered_AndIdempotent()
    {
        var count = 0;
        foreach (var specs in Bools)
        foreach (var history in Bools)
        foreach (var names in Bools)
        foreach (var checks in Bools)
        foreach (var changes in Permissions.LegacyChangeLevels)
        foreach (var scripts in Bools)
        foreach (var web in Bools)
        foreach (var admin in new bool?[] { null, false, true })
        {
            var stored = V1(specs, history, names, checks, changes, scripts, web, admin);
            var read = Permissions.FromStored(stored);
            if (scripts && changes != "fix")
            {
                // Version 1 itself refused this record (scripts needs fix): it fails closed, never widened to change.
                Assert.Equal(Permissions.Closed(7), read);
                continue;
            }
            count++;
            // The table: checks → checks; ask|fix → change on, off → off; scripts dropped; admin (absent = false), web, see kept.
            Assert.Equal(new Permissions(7, true, specs, history, names, checks, changes != "off", web, admin == true), read);
            // Never lower: everything the user granted in version 1 is still granted (scripts by change).
            Assert.True(!specs || read.Specs);
            Assert.True(!history || read.History);
            Assert.True(!names || read.Names);
            Assert.True(!checks || read.Checks);
            Assert.True(changes == "off" || read.Change);
            Assert.True(!scripts || read.Change);
            Assert.True(!web || read.Web);
            Assert.True(admin != true || read.Admin);
            // Idempotent: what the host writes back reads the same, as version 2 with exactly the design's fields.
            var written = read.ToJson();
            Assert.Equal(read, Permissions.FromStored(written));
            Assert.Equal(read, Permissions.FromStored(Permissions.FromStored(written).ToJson()));
            Assert.Equal(2, (int)written["version"]!);
            Assert.Equal(["checks", "change", "admin", "web"], written["do"]!.AsObject().Select(kv => kv.Key));
            Assert.Equal(["specs", "history", "names"], written["see"]!.AsObject().Select(kv => kv.Key));
            SchemaTests.AssertValidRef("permissions.schema.json#/$defs/record", written);
        }
        Assert.Equal(96 * 4, count); // every valid combination was read: 96 see/checks/web/admin tuples × (off, ask, fix, fix with scripts)
    }

    [Fact]
    public void ARecordWithoutAVersion_ReadsAsVersion1_AndAnAbsentRecordIsTheDefault()
    {
        var noVersion = V1(true, true, false, true, "ask", false, false, null);
        noVersion.Remove("version");
        Assert.Equal(new Permissions(7, true, true, true, false, true, true, false), Permissions.FromStored(noVersion));
        Assert.Equal(Permissions.Default, Permissions.FromStored(null));
        Assert.Equal((true, true, false, true, false, false, false, false),
            (Permissions.Default.Specs, Permissions.Default.History, Permissions.Default.Names, Permissions.Default.Checks, Permissions.Default.Change,
             Permissions.Default.Web, Permissions.Default.Admin, Permissions.Default.Set));
    }

    // ---------------------------------------------------------------- fail closed

    public static TheoryData<string> Corrupt() =>
    [
        "[]", "\"on\"", "true", "7",
        """{"version":3,"revision":2,"set":true,"see":{"specs":true,"history":true,"names":true},"do":{"checks":true,"change":true,"admin":true,"web":true}}""",
        """{"version":"2","revision":2,"set":true,"see":{"specs":true,"history":true,"names":true},"do":{"checks":true,"change":true,"admin":true,"web":true}}""",
        """{"version":2,"revision":2,"set":true,"see":{"specs":true,"history":true,"names":true},"do":{"checks":true,"change":"yes","admin":true,"web":true}}""",
        """{"version":2,"revision":2,"set":true,"see":{"specs":true,"history":true,"names":true},"do":{"checks":true,"change":true,"web":true}}""",
        """{"version":2,"revision":2,"set":true,"see":{"specs":true,"history":true,"names":true},"do":{"checks":true,"changes":"fix","change":true,"admin":true,"web":true}}""",
        """{"version":2,"revision":2,"set":true,"see":{"specs":true,"history":true,"names":true,"secrets":true},"do":{"checks":true,"change":true,"admin":true,"web":true}}""",
        """{"version":2,"revision":2,"set":true,"see":{"specs":true,"history":true,"names":true},"do":{"checks":true,"change":true,"admin":true,"web":true},"extra":1}""",
        """{"version":2,"revision":2,"set":true,"see":{"specs":true,"history":true,"names":true}}""",
        """{"version":1,"revision":2,"set":true,"see":{"specs":true,"history":true,"names":true},"do":{"checks":true,"changes":"always","scripts":false,"web":true}}""",
        """{"version":1,"revision":2,"set":true,"see":{"specs":true,"history":true,"names":true},"do":{"checks":true,"changes":"fix","scripts":"yes","web":true}}""",
        """{"version":1,"revision":2,"set":true,"see":{"specs":true,"history":true,"names":true},"do":{"checks":true,"change":true,"admin":true,"web":true}}""",
        """{"version":1,"revision":2,"set":true,"see":{"specs":true,"history":true},"do":{"checks":true,"changes":"fix","scripts":false,"web":true}}""",
        """{"version":1,"revision":2,"set":true,"see":{"specs":true,"history":true,"names":true},"do":{"checks":true,"changes":"fix","scripts":false,"web":true,"admin":"yes"}}""",
    ];

    [Theory]
    [MemberData(nameof(Corrupt))]
    public void AnUnknownOrCorruptRecord_FailsClosed_AllOff_AndAsksAgain(string json)
    {
        var read = Permissions.FromStored(JsonNode.Parse(json));
        Assert.Equal((false, false, false, false, false, false, false), (read.Specs, read.History, read.Names, read.Checks, read.Change, read.Web, read.Admin));
        Assert.False(read.Set); // the page asks again
        Assert.Equal(json.StartsWith('{') ? 2L : 0L, read.Revision); // the stored revision is kept, so the next save is not stale
        Assert.Equal(read, Permissions.FromStored(read.ToJson()));
    }

    [Fact]
    public async Task OverTheWire_AStoredVersion1RecordIsMigrated_ACorruptOneReadsAllOff_AndTheGrantFollows()
    {
        var provider = new FakeProvider("anthropic_api");
        await using var host = TestHost.StartAgent(AgentSetup.Options(null, provider), [.. FakeAudit.Modules(new FakeWorld(), new CollectorOptions(), sampler: false), new DiagnosticModule()]);
        var c = await host.ConnectAsync(minor: 5);
        var reportId = await AgentSetup.Report(c);
        await AgentSetup.SetKey(c);
        await AgentSetup.Choose(c, "anthropic_api");
        async Task<JsonObject> StartDefault() => await c.Call("agent.start", new JsonObject
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(), ["goal"] = "Help", ["recipientKind"] = "anthropic_api",
            ["scope"] = new JsonObject { ["reportId"] = reportId, ["findingIds"] = null },
        });

        host.Server.Engine.Store.Write(db => Settings.Set(db, Permissions.Key, V1(true, true, false, true, "ask", false, true, null)));
        var got = await c.Call("ai.getPermissions");
        SchemaTests.AssertValid("permissions", got);
        Assert.Equal("""{"version":2,"revision":7,"set":true,"see":{"specs":true,"history":true,"names":false},"do":{"checks":true,"change":true,"admin":false,"web":true}}""",
            got["permissions"]!.ToJsonString());
        var grant = (await StartDefault())["grant"]!;
        Assert.True((bool)grant["checks"]! && (bool)grant["change"]! && (bool)grant["canRequestChanges"]!);
        Assert.NotEmpty(grant["diagnostics"]!.AsArray());
        // The next save starts from the migrated record's revision.
        var saved = await c.Call("ai.setPermissions", new JsonObject
        {
            ["idempotencyKey"] = "k", ["revision"] = 7, ["permissions"] = got["permissions"]!.DeepClone(),
        });
        Assert.Equal(8, (long)saved["permissions"]!["revision"]!);

        host.Server.Engine.Store.Write(db => Settings.Set(db, Permissions.Key, JsonNode.Parse("""{"version":9,"revision":8,"set":true}""")!));
        var closed = await c.Call("ai.getPermissions");
        SchemaTests.AssertValid("permissions", closed);
        Assert.False((bool)closed["permissions"]!["set"]!);
        Assert.All(new[] { "checks", "change", "admin", "web" }, k => Assert.False((bool)closed["permissions"]!["do"]![k]!));
        Assert.All(new[] { "specs", "history", "names" }, k => Assert.False((bool)closed["permissions"]!["see"]![k]!));
        var off = (await StartDefault())["grant"]!;
        Assert.Empty(off["diagnostics"]!.AsArray());
        Assert.False((bool)off["checks"]! || (bool)off["change"]! || (bool)off["web"]! || (bool)off["admin"]!);
        Assert.False((bool)off["see"]!["specs"]! || (bool)off["see"]!["history"]!);
    }

    // ---------------------------------------------------------------- the stored grant

    [Theory]
    [InlineData("""{"changes":"off"}""", false)]
    [InlineData("""{"changes":"ask"}""", true)]
    [InlineData("""{"changes":"fix","scripts":true}""", true)]
    [InlineData("""{"canRequestChanges":true}""", true)]
    [InlineData("""{"canRequestChanges":false}""", false)]
    [InlineData("""{"changes":"fix","change":false}""", false)]
    [InlineData("""{"change":true}""", true)]
    [InlineData("""{}""", false)]
    public void AStoredGrant_MigratesItsChangeField_AndDropsScripts(string fields, bool change)
    {
        var node = JsonNode.Parse(fields)!.AsObject();
        node["diagnostics"] = new JsonArray("power.inventory");
        node["share"] = new JsonObject { ["names"] = false };
        node["limits"] = new JsonObject { ["scripts"] = 1 };
        node["idleExpirySeconds"] = 900;
        var grant = Grant.FromJson(node);
        Assert.Equal(change, grant.Change);
        Assert.True(grant.Checks); // no checks field: on, as it lists diagnostics
        var written = grant.ToJson();
        Assert.Equal(change, (bool)written["change"]!);
        Assert.False(written.ContainsKey("changes") || written.ContainsKey("scripts") || written["limits"]!.AsObject().ContainsKey("scripts"));
        Assert.Equal(grant, Grant.FromJson(written) with { Diagnostics = grant.Diagnostics });
    }

    [Fact]
    public void AStoredGrantWithChecksOff_HasNoDiagnostics_AndAGivenOneMayNotListAny()
    {
        var stored = Grant.FromJson(JsonNode.Parse("""{"diagnostics":["power.inventory"],"share":{"names":false},"checks":false,"limits":{},"idleExpirySeconds":900}""")!);
        Assert.False(stored.Checks);
        Assert.Empty(stored.Diagnostics);
        Assert.False(Diagnostics.CommandsAllowed(stored));
        var refused = Assert.Throws<RpcError>(() => Grant.Parse(AgentSetup.Grant().Also(g => g["checks"] = false)));
        Assert.Equal("grant.checks", refused.ErrorData!["field"]!.GetValue<string>());
        Assert.False(Grant.Parse(AgentSetup.Grant([]).Also(g => g["checks"] = false)).Checks);
        Assert.True(Grant.Parse(AgentSetup.Grant([]).Also(g => g["checks"] = true)).Checks); // commands without any diagnostic listed
        Assert.True(Grant.Parse(AgentSetup.Grant()).Checks);
        Assert.False(Grant.Parse(AgentSetup.Grant([])).Checks);
    }

    // ---------------------------------------------------------------- each gate reads the new model

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void TheToolOffer_FollowsChecksAndChange(bool checks, bool change)
    {
        var grant = new Grant(checks ? ["power.inventory"] : [], false, new Limits(), 900, change, Checks: checks);
        var names = Diagnostics.Tools(grant, ["power.select_scheme"]).Select(t => t.Name).ToList();
        Assert.Equal(checks, names.Contains(Diagnostics.RunCommand));
        Assert.Equal(checks, Diagnostics.CommandsAllowed(grant));
        foreach (var tool in new[] { Diagnostics.RequestAction, Diagnostics.ProposeFix })
        {
            Assert.Equal(change, names.Contains(tool));
            Assert.Equal(!change, AppGuide.Refused(tool, grant, toolsAvailable: true));
        }
        Assert.Equal(!checks, AppGuide.Refused(Diagnostics.RunCommand, grant, toolsAvailable: true));
        Assert.Equal(!checks, AppGuide.Refused(Diagnostics.RunDiagnostic, grant, toolsAvailable: true));
        // The outcomes are the same in every permission state (needs_scripts is retired with propose_script); the recheck
        // opinions (§21 phase 6) change no status and the spec ties them to Check again, not to checks or change.
        var outcome = Diagnostics.ContextToolSpecs(grant).Single(t => t.Name == Diagnostics.NoteCard).InputSchema["properties"]!["outcome"]!["enum"]!.ToJsonString();
        Assert.Equal("[\"needs_user\",\"nothing_to_fix\",\"looks_fixed\",\"still_happening\"]", outcome);
        Assert.Contains($"checks {(checks ? "on" : "off")}; changes {(change ? "on" : "off")}", AppGuide.PermissionLine(grant), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EachGate_RefusesOnTheNewFields_InTheHost()
    {
        var provider = new FakeProvider("anthropic_api");
        await using var host = TestHost.StartAgent(AgentSetup.Options(null, provider), [.. FakeAudit.Modules(new FakeWorld(), new CollectorOptions(), sampler: false), new DiagnosticModule()]);
        var c = await host.ConnectAsync(minor: 5);
        var reportId = await AgentSetup.Report(c);
        await AgentSetup.SetKey(c);
        var agent = host.Server.Engine.Agent;

        // checks off: run_diagnostic and run_command refused; change off: the two change tools refused.
        var none = (await AgentSetup.StartTask(c, reportId, grant: AgentSetup.Grant([]).Also(g => { g["checks"] = false; g["change"] = false; }))).Str("taskId");
        foreach (var (tool, args) in new (string, JsonObject)[]
        {
            (Diagnostics.RunDiagnostic, new JsonObject { ["diagnosticId"] = "power.inventory" }),
            (Diagnostics.RunCommand, new JsonObject { ["command"] = "Get-Date", ["why"] = "The time." }),
            (Diagnostics.RequestAction, new JsonObject { ["actionId"] = "power.select_scheme" }),
            (Diagnostics.ProposeFix, new JsonObject { ["title"] = "x", ["why"] = "y", ["steps"] = new JsonArray(new JsonObject { ["actionId"] = "power.select_scheme" }) }),
        })
        {
            var res = await agent.CallToolAsync(none, tool, args, "in_app", null, default);
            Assert.True(res["error"]?["code"]?.GetValue<string>() == "not_allowed", $"{tool}: {res.ToJsonString()}");
        }

        // A legacy "ask" grant is change on: propose_fix is no longer refused by the permission (only the plan code decides).
        await c.Call("agent.stop", new JsonObject { ["taskId"] = none });
        var ask = (await AgentSetup.StartTask(c, reportId, grant: AgentSetup.Grant().Also(g => g["changes"] = "ask"))).Str("taskId");
        var fix = await agent.CallToolAsync(ask, Diagnostics.ProposeFix, new JsonObject
        {
            ["title"] = "x", ["why"] = "y", ["steps"] = new JsonArray(new JsonObject { ["actionId"] = "power.select_scheme" }),
        }, "in_app", null, default);
        Assert.NotEqual("This task may not propose multi-step fixes.", fix["error"]?["message"]?.GetValue<string>());
    }

    // ---------------------------------------------------------------- the removed limits stay gone

    [Fact]
    public void TheRemovedLimits_AreGone()
    {
        Assert.DoesNotContain("scripts", new Limits().ToJson().Select(kv => kv.Key));
        Assert.Null(typeof(Limits).GetProperty("Scripts"));
        Assert.Null(typeof(Grant).GetProperty("Scripts"));
        Assert.Null(typeof(Grant).GetProperty("Changes"));
        Assert.Null(typeof(AgentService).GetField("MaxCheckRequestsPerTask"));
        Assert.Null(typeof(AgentService).GetField("ReadCooldown"));
        Assert.Null(typeof(AgentService).GetField("DeclinedBeforeMessage"));
        Assert.Null(typeof(AgentService).GetField("CheckRequestsUsed"));
        Assert.Null(typeof(AgentService).GetMethod("ScriptProposals", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public));
        // The runaway limits that stay are phase 1's (§21.11 item 8): 40 commands per ask, 30 s each, 16/24 round trips per
        // ask and 200 per task. They live in the commands and loop code this part does not change.
        Assert.Equal(16, new Limits().Turns);
    }
}
