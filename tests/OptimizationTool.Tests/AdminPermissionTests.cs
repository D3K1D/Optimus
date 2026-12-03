using System.Text.Json.Nodes;
using OptimizationTool.Engine;
using OptimizationTool.Engine.Actions;
using OptimizationTool.Engine.Agent;
using OptimizationTool.Transport;

namespace OptimizationTool.Tests;

/// <summary>
/// contracts/m9-ai-powers.md §17.1: administrator rights as a permission. do.admin in the record (absent = false), grant.admin,
/// available.admin (the --enable-admin-actions flag), and the one enforcement rule for AI-requested plans by their resolved
/// privilege, at insert and again at approve, for single changes and fix plans; fix steps blocked only by
/// administrator rights are left out. The broker is a fake: nothing is elevated, nothing touches this PC.
/// </summary>
public sealed class AdminPermissionTests
{
    private static readonly CallContext Bridge = new("bridge-admin", "agent", Environment.ProcessId);

    private sealed record Rig(TestHost Host, FakeSettings Pc, FakeElevation Broker, Client C, string ReportId) : IAsyncDisposable
    {
        public AgentService Agent => Host.Server.Engine.Agent;
        public ActionService Actions => Host.Server.Engine.Actions;
        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }

    /// <summary>A fake broker that applies each administrator step to the fake PC.</summary>
    private static FakeElevation BrokerFor(FakeSettings pc) => new()
    {
        Answer = req =>
        {
            var list = new List<(int, ActionOutcome)>();
            foreach (var s in req.Steps)
            {
                var id = s.Target["id"]!.GetValue<string>();
                pc.Values[id] = s.After["value"]!.GetValue<string>();
                list.Add((s.N, new ActionOutcome("verified", new JsonObject { ["value"] = pc.Values[id] }, "Done, read back.")));
            }
            return new ElevatedResult(list, "rcpt-00000000000000a1", true);
        },
    };

    /// <summary>Settings a, b (user scope) and c (a machine-scope target: administrator), with an in-app provider and a fake CLI.</summary>
    /// <summary>
    /// m9 §20.10: the release switch for this test's hosts (false: the flags gate, the compiled default in these tests), and the
    /// host flags when they differ from what a test body expects (a released host ignores them; the body's flag then means
    /// "administrator rights are available").
    /// </summary>
    private bool _released;
    private bool? _hostFlags;

    private async Task<Rig> Start(bool flag, bool firewall = false)
    {
        var pc = new FakeSettings().Set("a", "off").Set("b", "off").Set("c", "off");
        pc.Privilege["c"] = "admin";
        var broker = BrokerFor(pc);
        var o = AgentSetup.Options(null, new FakeProvider("anthropic_api"));
        var agent = new AgentOptions
        {
            Providers = o.Providers, Credentials = o.Credentials, Project = o.Project, RetryDelay = o.RetryDelay,
            McpExecutablePath = o.McpExecutablePath, CliRunner = new FakeCli(),
        };
        var host = TestHost.StartActions([new FakeActionModule(new FakeSettingHandler(pc))],
            FakeAudit.Modules(new FakeWorld(), new CollectorOptions(), sampler: false), elevation: broker, agent: agent, enableAdmin: _hostFlags ?? flag, enableFirewall: _hostFlags ?? firewall,
            adminReleased: _released);
        var c = await host.ConnectAsync(minor: 5);
        var reportId = await AgentSetup.Report(c);
        await AgentSetup.SetKey(c);
        return new Rig(host, pc, broker, c, reportId);
    }

    /// <summary>m9 §21.11 item 11: the legacy changes value is still accepted on a grant.</summary>
    private static JsonObject GrantOf(string changes, bool? admin, bool checks = false)
    {
        var g = AgentSetup.Grant(checks ? null : []);
        g["changes"] = changes;
        if (admin is not null) g["admin"] = admin;
        return g;
    }

    private static async Task<string> NewTask(Rig r, JsonObject grant) => (await AgentSetup.StartTask(r.C, r.ReportId, grant: grant)).Str("taskId");

    private static JsonObject Set(string id, string value = "on") => new() { ["settingId"] = id, ["value"] = value };

    private static JsonObject RequestC() => new() { ["actionId"] = "setting.set", ["parameters"] = Set("c") };

    private static JsonObject FixArgs(params string[] ids) => new()
    {
        ["title"] = "Quieter startup", ["why"] = "Settings slow it down.",
        ["steps"] = new JsonArray([.. ids.Select(id => (JsonNode?)new JsonObject { ["actionId"] = "setting.set", ["parameters"] = Set(id) })]),
    };

    private static Task<JsonObject> Plan(Rig r, string planId) => r.C.Call("action.get", new JsonObject { ["planId"] = planId });

    private static JsonObject Perms(string changes = "fix", bool? admin = false)
    {
        var d = new JsonObject { ["checks"] = true, ["change"] = changes != "off", ["web"] = false };
        if (admin is not null) d["admin"] = admin;
        return new JsonObject { ["see"] = new JsonObject { ["specs"] = true, ["history"] = true, ["names"] = false }, ["do"] = d };
    }

    private static async Task<JsonObject> Save(Client c, JsonObject permissions)
    {
        var revision = (long)(await c.Call("ai.getPermissions"))["permissions"]!["revision"]!;
        return await c.Call("ai.setPermissions", new JsonObject { ["idempotencyKey"] = Guid.NewGuid().ToString(), ["revision"] = revision, ["permissions"] = permissions });
    }

    private static void EditGrant(Rig r, string taskId, Action<JsonObject> edit) => r.Host.Server.Engine.Store.Write(db =>
    {
        var task = AgentService.LoadTask(db, taskId);
        edit(task["grant"]!.AsObject());
        db.Exec("UPDATE agent_tasks SET body = $b WHERE task_id = $t", ("$b", Engine.Json.Write(task)), ("$t", taskId));
    });

    /// <summary>Approving a plan whose approve recheck fails: -32013 cancelled, the plan cancelled with not_allowed, nothing written.</summary>
    private static async Task AssertCancelledNotAllowed(Rig r, JsonObject plan, string message)
    {
        var refused = await r.C.Fails("action.approve", Act.ApproveParams(plan, await Act.Nonce(r.C, plan.Str("planId"))));
        Assert.Equal(ErrorCodes.InvalidState, refused.Code);
        Assert.Equal("cancelled", refused.ErrorData.Str("reason"));
        var after = await Plan(r, plan.Str("planId"));
        Assert.Equal("cancelled", after.Str("status"));
        Assert.Equal("not_allowed", after["ineligible"].Str("code"));
        Assert.Equal(message, after["ineligible"].Str("message"));
        SchemaTests.AssertValid("action-plan", after);
        Assert.Equal(0, r.Broker.Calls);
    }

    // ---------------------------------------------------------------- the record, the grant, available.admin

    [Fact]
    public void AbsentAdmin_ReadsFalse_InAStoredRecordAndAStoredOrGivenGrant()
    {
        var stored = Permissions.FromStored(Engine.Json.Parse("""{"version":1,"revision":4,"set":true,"see":{"specs":true,"history":true,"names":false},"do":{"checks":true,"changes":"fix","scripts":false,"web":false}}"""));
        Assert.Equal((4L, true, true, false), (stored.Revision, stored.Set, stored.Change, stored.Admin)); // version 1 migrated: fix → change
        Assert.False(Permissions.Default.Admin);
        Assert.False((bool)Permissions.Default.ToJson()["do"]!["admin"]!);

        var oldGrant = Grant.FromJson(Engine.Json.Parse("""{"diagnostics":[],"share":{"names":false},"changes":"fix","limits":{},"idleExpirySeconds":900}""")!);
        Assert.False(oldGrant.Admin);
        Assert.False(Grant.Parse(new JsonObject { ["diagnostics"] = new JsonArray() }).Admin);
        Assert.True(Grant.Parse(new JsonObject { ["diagnostics"] = new JsonArray(), ["admin"] = true }).Admin);
        Assert.Equal(ErrorCodes.InvalidParams, Assert.Throws<RpcError>(() => Grant.Parse(new JsonObject { ["diagnostics"] = new JsonArray(), ["admin"] = "yes" })).Code);
        Assert.True((bool)(oldGrant with { Admin = true }).ToJson()["admin"]!);

        // Narrowing administrator rights is a narrowing; turning them on only widens.
        var off = Permissions.Default with { Set = true };
        Assert.True((off with { Admin = true }).NarrowedBy(off));
        Assert.True(off.WidenedBy(off with { Admin = true }));
        Assert.False(off.NarrowedBy(off with { Admin = true }));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SetPermissions_RequiresAdmin_AvailableAdminIsEitherFlag(bool flag, bool firewall)
    {
        // m9 §17.1 review: available.admin is true when either flag enables an administrator action (the firewall's own flag
        // included), so the row is never disabled while an administrator plan is approvable. Checks follow the admin flag only.
        await using var r = await Start(flag, firewall: firewall);
        var before = await r.C.Call("ai.getPermissions");
        SchemaTests.AssertValid("permissions", before);
        Assert.False((bool)before["permissions"]!["do"]!["admin"]!);     // never pre-selected
        Assert.Equal(flag || firewall, (bool)before["available"]!["admin"]!);
        Assert.Equal(flag, r.Actions.AdminChecksEnabled);

        var on = await Save(r.C, Perms(admin: true));
        SchemaTests.AssertValid("permissions", on);
        Assert.True((bool)on["permissions"]!["do"]!["admin"]!);          // stored whatever the flags say
        Assert.Equal(flag || firewall, (bool)on["available"]!["admin"]!);

        var off = await Save(r.C, Perms(admin: false));
        Assert.False((bool)off["permissions"]!["do"]!["admin"]!);
        // An incoming save must carry do.admin: missing, null or not a boolean → -32602 naming it, and nothing changes.
        var revision = (long)off["permissions"]!["revision"]!;
        foreach (var bad in new Func<JsonObject>[] { () => Perms(admin: null), () => Perms(admin: null).Also(p => p["do"]!["admin"] = null), () => Perms(admin: null).Also(p => p["do"]!["admin"] = 1) })
        {
            var refused = await r.C.Fails("ai.setPermissions", new JsonObject { ["idempotencyKey"] = Guid.NewGuid().ToString(), ["revision"] = revision, ["permissions"] = bad() });
            Assert.Equal(ErrorCodes.InvalidParams, refused.Code);
            Assert.Equal("permissions.do.admin", refused.ErrorData.Str("field"));
        }
        Assert.Equal(revision, (long)(await r.C.Call("ai.getPermissions"))["permissions"]!["revision"]!);
    }

    [Fact]
    public async Task TheGrantFollowsTheRecord_WideningUpdatesInApp_NeverAPairedTask_AndNarrowingEndsTasks()
    {
        await using var r = await Start(flag: true);
        await AgentSetup.Choose(r.C, "anthropic_api");
        await Save(r.C, Perms());
        var inApp = (await r.C.Call("agent.start", new JsonObject
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(), ["goal"] = "Help", ["recipientKind"] = "anthropic_api",
            ["scope"] = new JsonObject { ["reportId"] = r.ReportId, ["findingIds"] = null },
        })).Str("taskId");
        Assert.False((bool)(await r.C.Call("agent.get", new JsonObject { ["taskId"] = inApp }))["grant"]!["admin"]!);

        // A paired task's panel grant without admin reads false; it is never widened.
        var pair = await r.Host.Server.Engine.InvokeAsync("agent.pair", new JsonObject { ["client"] = "claude_code" }, Bridge);
        await r.C.Call("agent.approvePairing", new JsonObject { ["pairingId"] = pair.Str("pairingId"), ["approve"] = true });
        var paired = (await AgentSetup.StartTask(r.C, r.ReportId, "claude_code_mcp", GrantOf("fix", admin: null), pair.Str("pairingId"))).Str("taskId");
        var pairedTask = await r.C.Call("agent.get", new JsonObject { ["taskId"] = paired });
        Assert.False((bool)pairedTask["grant"]!["admin"]!);
        SchemaTests.AssertValid("agent-task", pairedTask);

        await Save(r.C, Perms(admin: true));
        var widened = await r.C.Call("agent.get", new JsonObject { ["taskId"] = inApp });
        Assert.Equal("active", widened.Str("status"));
        Assert.True((bool)widened["grant"]!["admin"]!);
        SchemaTests.AssertValid("agent-task", widened);
        var ev = await AgentSetup.TaskEvent(r.C, inApp, "agent.task", p => p["grant"]?["admin"]?.GetValue<bool>() == true);
        SchemaTests.AssertValid("event", ev);
        pairedTask = await r.C.Call("agent.get", new JsonObject { ["taskId"] = paired });
        Assert.Equal("active", pairedTask.Str("status"));
        Assert.False((bool)pairedTask["grant"]!["admin"]!);

        // Turning administrator rights off is a narrowing: every active task ends, its waiting plan is cancelled.
        var plan = await r.Agent.CallToolAsync(inApp, "request_action", RequestC(), "in_app", null, default);
        Assert.Equal("awaiting_user", plan.Str("status"));
        await Save(r.C, Perms(admin: false));
        Assert.Equal("stopped", (await r.C.Call("agent.get", new JsonObject { ["taskId"] = inApp })).Str("status"));
        Assert.Equal("stopped", (await r.C.Call("agent.get", new JsonObject { ["taskId"] = paired })).Str("status"));
        Assert.Equal("cancelled", (await Plan(r, plan.Str("planId"))).Str("status"));
    }

    // ---------------------------------------------------------------- the matrix: single changes

    public static TheoryData<bool, bool, string, bool> Matrix()
    {
        var data = new TheoryData<bool, bool, string, bool>();
        foreach (var flag in new[] { false, true })
            foreach (var admin in new[] { false, true })
                foreach (var changes in new[] { "off", "ask", "fix" })
                    foreach (var checks in new[] { false, true })
                        data.Add(flag, admin, changes, checks);
        return data;
    }

    /// <summary>The single-change and fix outcome at insert for every admin × changes × checks × flag combination.</summary>
    [Theory]
    [MemberData(nameof(Matrix))]
    public async Task Matrix_AtInsert_SingleAndFix(bool flag, bool admin, string changes, bool checks)
    {
        await using var r = await Start(flag);
        var single = await NewTask(r, GrantOf(changes, admin, checks));
        var asked = await r.Agent.CallToolAsync(single, "request_action", RequestC(), "in_app", null, default);
        SchemaTests.AssertValid("tool-result", asked);
        if (changes == "off")
            Assert.Equal("not_allowed", asked["error"].Str("code"));
        else
        {
            var plan = await Plan(r, asked.Str("planId"));
            SchemaTests.AssertValid("action-plan", plan);
            var (status, code) = !flag ? ("ineligible", ActionService.AdminUnavailable) : !admin ? ("ineligible", ActionService.AdminNotAllowed) : ("awaiting_user", null);
            Assert.Equal(status, plan.Str("status"));
            Assert.Equal(code, plan["ineligible"]?["code"]?.GetValue<string>());
            if (code == ActionService.AdminNotAllowed) Assert.Equal("Administrator rights are switched off under Permissions.", plan["ineligible"].Str("message"));
            Assert.Equal(code, asked["summary"]!["ineligible"]?["code"]?.GetValue<string>());
        }

        var fixTask = await NewTask(r, GrantOf(changes, admin, checks));
        var fix = await r.Agent.CallToolAsync(fixTask, "propose_fix", FixArgs("c", "a"), "in_app", null, default);
        SchemaTests.AssertValid("tool-result", fix);
        if (changes == "off") // m9 §21.11 item 11: one switch, change (a legacy "ask" is change on)
        {
            Assert.Equal("not_allowed", fix["error"].Str("code"));
            return;
        }
        var fixPlan = await Plan(r, fix.Str("planId"));
        SchemaTests.AssertValid("action-plan", fixPlan);
        Assert.Equal("awaiting_user", fixPlan.Str("status"));
        if (flag && admin)
        {
            Assert.Null(fixPlan["leftOut"]);
            Assert.Equal(["a", "c"], fixPlan["steps"]!.AsArray().Select(s => s!["parameters"].Str("settingId")));
            Assert.Equal("admin", fixPlan.Str("privilege"));
            Assert.All(fix["steps"]!.AsArray(), s => Assert.Equal("ok", s.Str("status")));
        }
        else
        {
            var code = flag ? ActionService.AdminNotAllowed : ActionService.AdminUnavailable;   // the flag wins
            Assert.Equal(["a"], fixPlan["steps"]!.AsArray().Select(s => s!["parameters"].Str("settingId")));
            Assert.Equal("none", fixPlan.Str("privilege"));
            var left = Assert.Single(fixPlan["leftOut"]!.AsArray())!;
            Assert.Equal(("setting.set", code), (left.Str("actionId"), left.Str("code")));
            Assert.False(string.IsNullOrEmpty(left.Str("label")));
            Assert.Equal(["ok", "left_out"], fix["steps"]!.AsArray().Select(s => s.Str("status")));
            Assert.Equal(code, fix["steps"]![1]!.Str("code"));
            Assert.Null(fix["steps"]![1]!["n"]);
            Assert.Contains("1 step was left out", fix.Str("summary"));
        }
        Assert.Equal(0, r.Pc.Writes);
        Assert.Equal(0, r.Broker.Calls);
    }

    [Fact]
    public async Task UserStartedPreviewsAndUndo_AreUnaffected()
    {
        await using var r = await Start(flag: true);
        await NewTask(r, GrantOf("fix", admin: false)); // an active task without administrator rights changes nothing for the user
        var preview = await r.C.Call("action.preview", new JsonObject
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(), ["actionId"] = "setting.set", ["parameters"] = Set("c"),
        });
        Assert.Equal(("awaiting_user", "admin"), (preview.Str("status"), preview.Str("privilege")));
        var op = await Act.Approve(r.C, preview);
        Assert.Equal("verified", op.Str("state"));
        var undo = await r.C.Call("action.undo", new JsonObject { ["idempotencyKey"] = Guid.NewGuid().ToString(), ["operationId"] = op.Str("operationId") });
        Assert.Equal("awaiting_user", undo.Str("status"));
        Assert.Equal("verified", (await Act.Approve(r.C, undo)).Str("state"));
        // The user's own fix (no task) with an administrator step is a whole plan, never reduced.
        var own = await r.Actions.CreateFixAsync("t", "w", "Claude", [new FixStepRequest("setting.set", Set("a"), null, null), new FixStepRequest("setting.set", Set("c"), null, null)],
            null, RequestedBy.User);
        Assert.Equal("awaiting_user", own.Str("status"));
        Assert.Null(own["leftOut"]);
        Assert.Equal(2, own["steps"]!.AsArray().Count);
    }

    // ---------------------------------------------------------------- approve recheck

    [Fact]
    public async Task Approve_RechecksAdmin_SingleAndFix_PlansFromBeforeTheUpgradeAreCancelledNotAllowed()
    {
        await using var r = await Start(flag: true);
        // A plan proposed with administrator rights runs when they hold at approve.
        var ok = await NewTask(r, GrantOf("fix", admin: true));
        var okPlan = await Plan(r, (await r.Agent.CallToolAsync(ok, "request_action", RequestC(), "in_app", null, default)).Str("planId"));
        Assert.Equal("verified", (await Act.Approve(r.C, okPlan)).Str("state"));
        Assert.Equal(1, r.Broker.Calls);
        r.Pc.Values["c"] = "off";
        r.Broker.Calls = 0;

        // A pending plan stored before the upgrade: its task's grant has no admin field at all.
        var single = await NewTask(r, GrantOf("fix", admin: true));
        var singlePlan = await Plan(r, (await r.Agent.CallToolAsync(single, "request_action", RequestC(), "in_app", null, default)).Str("planId"));
        EditGrant(r, single, g => g.Remove("admin"));
        await AssertCancelledNotAllowed(r, singlePlan, ActionService.AdminNotAllowedMessage);
        Assert.Equal("off", r.Pc.Values["c"]);

        // A fix whose administrator rights went away between the dialog and the approve.
        var fixTask = await NewTask(r, GrantOf("fix", admin: true));
        var fixPlan = await Plan(r, (await r.Agent.CallToolAsync(fixTask, "propose_fix", FixArgs("a", "c"), "in_app", null, default)).Str("planId"));
        Assert.Equal("admin", fixPlan.Str("privilege"));
        EditGrant(r, fixTask, g => g["admin"] = false);
        await AssertCancelledNotAllowed(r, fixPlan, ActionService.AdminNotAllowedMessage);
        Assert.Equal(0, r.Pc.Writes);

        // A fix without administrator steps is unaffected by the grant's administrator rights.
        var userFixTask = await NewTask(r, GrantOf("fix", admin: false));
        var userFix = await Plan(r, (await r.Agent.CallToolAsync(userFixTask, "propose_fix", FixArgs("a", "b"), "in_app", null, default)).Str("planId"));
        var started = await Act.Approve(r.C, userFix);
        Assert.Equal("fix", started.Str("kind"));
    }

    // ---------------------------------------------------------------- left out

    [Fact]
    public async Task LeftOut_IsBoundByTheHash_AllBlockedIsIneligible_AndAnotherIneligibleStepKeepsTheWholePlanIneligible()
    {
        await using var r = await Start(flag: true);
        var t1 = await NewTask(r, GrantOf("fix", admin: false));
        var reduced = await Plan(r, (await r.Agent.CallToolAsync(t1, "propose_fix", FixArgs("c", "a", "b"), "in_app", null, default)).Str("planId"));
        Assert.Equal(["a", "b"], reduced["steps"]!.AsArray().Select(s => s!["parameters"].Str("settingId")));
        Assert.Equal(ActionService.HashFix(reduced), reduced.Str("planHash"));
        var tampered = (JsonObject)reduced.DeepClone();
        tampered["leftOut"]![0]!["code"] = ActionService.AdminUnavailable;
        Assert.NotEqual(reduced.Str("planHash"), ActionService.HashFix(tampered));
        // The reduced plan approves and runs only its own steps.
        var op = await Act.Approve(r.C, reduced);
        await r.C.WaitForEvent(e => e.Str("type") == "operation.state" && e["payload"].Str("operationId") == op.Str("operationId") && e["payload"]!["step"] is null
            && e["payload"].Str("state") == "verified");
        Assert.Equal(("on", "on", "off"), (r.Pc.Values["a"], r.Pc.Values["b"], r.Pc.Values["c"]));
        Assert.Equal(0, r.Broker.Calls);

        // Every step blocked by administrator rights: ineligible with that code, nothing left out.
        var t2 = await NewTask(r, GrantOf("fix", admin: false));
        var all = await r.Agent.CallToolAsync(t2, "propose_fix", FixArgs("c"), "in_app", null, default);
        Assert.Equal("ineligible", all.Str("status"));
        Assert.Equal(ActionService.AdminNotAllowed, all["steps"]![0]!.Str("code"));
        var allPlan = await Plan(r, all.Str("planId"));
        Assert.Equal(ActionService.AdminNotAllowed, allPlan["ineligible"].Str("code"));
        Assert.Null(allPlan["leftOut"]);
        SchemaTests.AssertValid("action-plan", allPlan);

        // A step that can't be made for another reason (already set here): the whole plan stays ineligible, nothing left out.
        var t3 = await NewTask(r, GrantOf("fix", admin: false));
        var mixed = await r.Agent.CallToolAsync(t3, "propose_fix", FixArgs("c", "a", "a"), "in_app", null, default);
        Assert.Equal("ineligible", mixed.Str("status"));
        var mixedPlan = await Plan(r, mixed.Str("planId"));
        Assert.Null(mixedPlan["leftOut"]);
        var codes = mixedPlan["ineligible"]!["steps"]!.AsArray().Select(s => s.Str("code")).ToList();
        Assert.Contains("already_set", codes); // a was set on by the run above
        Assert.Contains(ActionService.AdminNotAllowed, codes);
        Assert.DoesNotContain(mixed["steps"]!.AsArray(), s => s.Str("status") == "left_out");
        SchemaTests.AssertValid("tool-result", mixed);
    }

    // ---------------------------------------------------------------- m9 §20.10: the release switch

    [Fact]
    public void TheSwitch_ResolvesTheFlags_OrIgnoresThem()
    {
        // false: today's gating (each flag gates its own); true: everything on, whatever the flags say.
        foreach (var a in new[] { false, true })
            foreach (var fw in new[] { false, true })
            {
                Assert.Equal(new AdminGates(false, a, fw), AdminRights.Resolve(a, fw, released: false));
                Assert.Equal(new AdminGates(true, true, true), AdminRights.Resolve(a, fw, released: true));
            }
        // null takes the compiled switch.
        Assert.Equal(AdminRights.AdminRightsReleased, AdminRights.Resolve(false, false).Released);
        Assert.Equal(AdminRights.Resolve(false, false, AdminRights.AdminRightsReleased), AdminRights.Resolve(false, false));
    }

    /// <summary>Runs <paramref name="body"/> on released hosts whose flags are all off, then all on (accepted and ignored).</summary>
    private async Task Released(Func<Task> body)
    {
        _released = true;
        foreach (var flags in new[] { false, true })
        {
            _hostFlags = flags;
            await body();
        }
    }

    [Fact]
    public Task Released_AvailableAdminIsTrue_AndChecksFollow_WhateverTheFlags() =>
        Released(async () =>
        {
            await SetPermissions_RequiresAdmin_AvailableAdminIsEitherFlag(flag: true, firewall: false);
            await using var r = await Start(flag: false);
            Assert.True(r.Actions.AdminActionsEnabled);
            Assert.True(r.Actions.AdminChecksEnabled);
            Assert.True((bool)(await r.C.Call("ai.getPermissions"))["available"]!["admin"]!);
            // The administrator catalog entries are requestable (none disabled as admin_unavailable).
            Assert.Contains("setting.set", r.Actions.RequestableIds);
        });

    [Fact]
    public Task Released_Matrix_AtInsert_SingleAndFix_AsIfTheFlagWereOn() =>
        Released(async () =>
        {
            foreach (var admin in new[] { false, true })
                foreach (var changes in new[] { "ask", "fix" })
                    await Matrix_AtInsert_SingleAndFix(flag: true, admin, changes, checks: false);
        });

    [Fact]
    public Task Released_Approve_StillRechecksTheGrant() =>
        Released(() => Approve_RechecksAdmin_SingleAndFix_PlansFromBeforeTheUpgradeAreCancelledNotAllowed());

    [Fact]
    public async Task NotReleased_TheFlagsStillGate_AndTheGuideSaysNotAvailable()
    {
        _released = false;
        _hostFlags = false;
        await using var r = await Start(flag: false);
        Assert.False((bool)(await r.C.Call("ai.getPermissions"))["available"]!["admin"]!);
        var task = await NewTask(r, GrantOf("fix", admin: true));
        var plan = await Plan(r, (await r.Agent.CallToolAsync(task, "request_action", RequestC(), "in_app", null, default)).Str("planId"));
        Assert.Equal(ActionService.AdminUnavailable, plan["ineligible"].Str("code"));
        var guide = await r.Agent.CallToolAsync(task, "get_app_guide", new JsonObject { ["topic"] = "permissions" }, "in_app", null, default);
        Assert.Contains("Administrator rights: not available in this version.", guide.Str("text"));
        var fixing = await r.Agent.CallToolAsync(task, "get_app_guide", new JsonObject { ["topic"] = "fixing" }, "in_app", null, default);
        Assert.Contains("Administrator rights: not available in this version.", fixing.Str("text"));
    }

    [Fact]
    public async Task Released_TheGuideNeverSaysNotAvailable_AndSaysWhatAdministratorRightsAllow()
    {
        _released = true;
        _hostFlags = false;
        await using var r = await Start(flag: false);
        var on = await NewTask(r, GrantOf("fix", admin: true));
        var permissions = await r.Agent.CallToolAsync(on, "get_app_guide", new JsonObject { ["topic"] = "permissions" }, "in_app", null, default);
        Assert.Contains("Administrator rights: on.", permissions.Str("text"));
        var fixing = (await r.Agent.CallToolAsync(on, "get_app_guide", new JsonObject { ["topic"] = "fixing" }, "in_app", null, default)).Str("text");
        Assert.Contains("Administrator rights are on: you may propose administrator changes", fixing);
        Assert.DoesNotContain("not available in this version", fixing + permissions.Str("text"));
        var off = await NewTask(r, GrantOf("fix", admin: false));
        var offText = (await r.Agent.CallToolAsync(off, "get_app_guide", new JsonObject { ["topic"] = "fixing" }, "in_app", null, default)).Str("text");
        Assert.Contains("point the user to Permissions", offText);
        Assert.Equal(0, r.Broker.Calls); // nothing is ever elevated in these tests
    }
}
