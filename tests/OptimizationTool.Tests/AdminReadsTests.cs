using System.Text.Json.Nodes;
using OptimizationTool.Engine.Actions;
using OptimizationTool.Engine.Agent;
using OptimizationTool.Engine.Commands;
using static OptimizationTool.Tests.AdminChecksTests;

namespace OptimizationTool.Tests;

/// <summary>
/// m9 §21.11 item 6: administrator read requests on the host. run_command answers a read that needs administrator rights
/// with needs_admin; run_command {admin:[{command, why}]} classifies each item and keeps only read-only ones that need
/// administrator rights, in the turn's administrator checks request; the grant is checked at request time and again before
/// the helper starts; the helper's raw output goes through run_command's filter to the trail (admin items) and the AI; the
/// items count as free commands. The helper and the command worker are fakes: nothing is launched, elevated or read.
/// </summary>
public sealed class AdminReadsTests
{
    private const string SecurityLog = "Get-WinEvent -LogName Security -MaxEvents 5";

    private static Task<JsonObject> Admin(Rig r, string taskId, string? turnId, params (string Command, string Why)[] items) =>
        r.Agent.CallToolAsync(taskId, Diagnostics.RunCommand,
            new JsonObject { ["admin"] = new JsonArray([.. items.Select(i => (JsonNode?)new JsonObject { ["command"] = i.Command, ["why"] = i.Why })]) }, "in_app", turnId, default);

    private static Task<JsonObject> Plain(Rig r, string taskId, string command) =>
        r.Agent.CallToolAsync(taskId, Diagnostics.RunCommand, new JsonObject { ["command"] = command, ["why"] = "To look." }, "in_app", null, default);

    private static List<JsonObject> Trail(Rig r, string taskId) =>
        [.. r.C.Events.Where(e => e.Str("stream") == "task:" + taskId && e.Str("type") == AgentService.CommandEvent).Select(e => e["payload"]!.AsObject())];

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The condition did not hold in time.");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task A_read_that_needs_administrator_rights_comes_back_with_needs_admin_telling_the_AI_to_ask()
    {
        await using var r = await Start();
        var taskId = await NewTask(r);
        var result = await Plain(r, taskId, SecurityLog);
        Assert.Equal(("not_run", "readOnly", "needs_admin"), (result.Str("state"), result.Str("classification"), result.Str("reason")));
        Assert.Contains("admin", result.Str("message"), StringComparison.Ordinal);
        SchemaTests.AssertValid("tool-result", result);
        Assert.Empty(r.Reads.Requests);
    }

    [Fact]
    public async Task A_request_with_mixed_items_keeps_only_reads_that_need_admin_and_refuses_the_rest_per_item()
    {
        await using var r = await Start();
        var taskId = await NewTask(r);
        var result = await Admin(r, taskId, null,
            (SecurityLog, "Recent sign-in failures"), ("ipconfig /all", "Adapters"), ("Stop-Service -Name Spooler", "Stop it"), (SecurityLog, "Again"));
        SchemaTests.AssertValid("tool-result", result);
        SchemaTests.AssertValidRef("checks.schema.json#/$defs/adminReadResult", result);
        Assert.Equal("awaiting_user", result.Str("status"));
        var items = result["items"]!.AsArray();
        Assert.Equal([1, 2, 3, 4], items.Select(i => (int)i!["n"]!));
        Assert.Equal("awaiting_user", items[0].Str("state"));
        Assert.Matches("^op-", items[0].Str("operationId"));
        Assert.Equal(("not_run", "readOnly", AgentService.NotAdminReason), (items[1].Str("state"), items[1].Str("classification"), items[1].Str("reason")));
        Assert.Equal(("not_run", "change"), (items[2].Str("state"), items[2].Str("classification")));
        Assert.Equal(("not_run", AgentService.DuplicateReason), (items[3].Str("state"), items[3].Str("reason")));
        // The request lists only the kept command, exactly, with its why (the app's AdminChecks commands).
        var view = await ChecksView(r, RequestOf(r, items[0].Str("operationId")));
        SchemaTests.AssertValid("checks", view);
        var check = Assert.Single(view["checks"]!.AsArray())!;
        Assert.Equal((AdminReads.CommandId, SecurityLog, "Recent sign-in failures", SecurityLog), (check.Str("id"), check.Str("command"), check.Str("why"), check.Str("label")));
        Assert.Empty(r.Reads.Requests); // nothing runs before the user approves
        // Every item counts as one of the task's free commands (a paired window counts per task).
        Assert.Equal(4, (int)r.Store.Read(db => AgentService.LoadTask(db, taskId))["freeCommands"]!["count"]!);
    }

    [Fact]
    public async Task The_same_command_asked_again_is_that_operation_and_never_listed_twice()
    {
        await using var r = await Start();
        var taskId = await NewTask(r);
        var first = await Admin(r, taskId, null, ("Get-BitLockerVolume", "Encryption"));
        var again = await Admin(r, taskId, null, ("Get-BitLockerVolume", "Encryption, again"), (SecurityLog, "Sign-ins"));
        Assert.Equal(first["items"]![0].Str("operationId"), again["items"]![0].Str("operationId"));
        // The entry with the same fixed text starts its own request instead of joining one that lists it already.
        var entry = await Check(r, taskId, AdminChecks.Encryption, null);
        var requestId = RequestOf(r, first["items"]![0].Str("operationId"));
        Assert.NotEqual(requestId, RequestOf(r, entry.Str("operationId")));
        var view = await ChecksView(r, requestId, revision: 2);
        Assert.Equal(["Get-BitLockerVolume", SecurityLog], view["checks"]!.AsArray().Select(c => c.Str("command")));
        await Approve(r, requestId, 2);
        await WaitChecks(r, requestId, "complete");
        Assert.True(Assert.Single(r.Reads.Requests).Checks.Count == 2); // the host's own shape check passed (no duplicate text)
    }

    [Fact]
    public async Task Administrator_rights_and_the_flag_are_checked_when_the_AI_asks()
    {
        await using (var r = await Start())
        {
            var taskId = await NewTask(r, AdminGrantOff());
            var result = await Admin(r, taskId, null, (SecurityLog, "Sign-ins"));
            Assert.Equal(ActionService.AdminNotAllowed, result["error"].Str("code"));
        }
        await using (var r = await Start(flag: false))
        {
            var taskId = await NewTask(r);
            Assert.Equal(ActionService.AdminUnavailable, (await Admin(r, taskId, null, (SecurityLog, "Sign-ins")))["error"].Str("code"));
        }
    }

    private static JsonObject AdminGrantOff()
    {
        var g = AgentSetup.Grant(["power.inventory"]);
        g["admin"] = false;
        return g;
    }

    [Fact]
    public async Task The_grant_is_checked_again_before_the_helper_starts()
    {
        await using var r = await Start();
        await SetAdmin(r, true);
        var taskId = await NewTask(r);
        var asked = await Admin(r, taskId, null, (SecurityLog, "Sign-ins"));
        var requestId = RequestOf(r, asked["items"]![0].Str("operationId"));
        r.Agent.BeforeReadLaunch = async _ => await SetAdmin(r, false); // approved, then administrator rights go off
        Assert.Equal("running", (await Approve(r, requestId, 1)).Str("state"));
        Assert.Equal("permissions", (await ChecksView(r, requestId, state: "cancelled")).Str("code"));
        await Until(() => !r.Agent.HasActiveWork);
        Assert.Empty(r.Reads.Requests); // the helper was never started
    }

    [Fact]
    public async Task The_helpers_raw_output_is_filtered_once_and_the_same_text_goes_to_the_trail_as_admin_items_and_to_the_AI()
    {
        await using var r = await Start();
        var taskId = await NewTask(r);
        var asked = await Admin(r, taskId, null, (SecurityLog, "Recent sign-in failures"));
        var operationId = asked["items"]![0].Str("operationId");
        var trailId = asked["items"]![0].Str("commandId");
        var requestId = RequestOf(r, operationId);
        r.Reads.CommandRun = _ => new CommandRunResult(CommandRunState.Done, 0, "4625 An account failed to log on: jamie on DESKTOP-K7Q2\nC:\\Users\\jamie\\x", false, null);
        var started = new TaskCompletionSource();
        r.Reads.Script = async (req, _) =>
        {
            req.Started?.Invoke(); // after Run in the helper's window
            started.SetResult();
            await Task.Delay(50);
            return r.Reads.AllOk(req);
        };
        await Approve(r, requestId, 1);
        await WaitChecks(r, requestId, "complete");
        await started.Task;

        // What reached the helper: the exact command and its why, at the command path's version, no window.
        var sent = Assert.Single(Assert.Single(r.Reads.Requests).Checks);
        Assert.Equal((AdminReads.CommandId, AdminReads.Version, (int?)null, SecurityLog, "Recent sign-in failures"), (sent.Id, sent.HandlerVersion, sent.WindowDays, sent.Command, sent.Why));

        var op = await GetOp(r, taskId, operationId);
        SchemaTests.AssertValid("tool-result", op);
        Assert.Equal(("complete", "command", "done"), (op.Str("status"), op.Str("kind"), op["result"].Str("state")));
        var output = op["result"].Str("output");
        Assert.DoesNotContain("jamie", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DESKTOP-K7Q2", output, StringComparison.OrdinalIgnoreCase);

        // The trail: the admin item went live after the helper's Run, then ended with the same filtered text.
        await Until(() => Trail(r, taskId).Count(t => t.Str("id") == trailId) >= 2);
        var items = Trail(r, taskId).Where(t => t.Str("id") == trailId).ToList();
        Assert.All(items, t => SchemaTests.AssertValidRef("agent-task.schema.json#/$defs/command", t));
        Assert.Equal(("running", true), (items[0].Str("state"), (bool)items[0]["admin"]!));
        Assert.Equal((SecurityLog, "Recent sign-in failures"), (items[^1].Str("command"), items[^1].Str("why")));
        Assert.Equal(("done", output), (items[^1].Str("state"), items[^1].Str("output")));
        var stored = (await r.C.Call("agent.get", new JsonObject { ["taskId"] = taskId }))["commands"]!.AsArray();
        Assert.Equal(output, stored.Single(c => c.Str("id") == trailId).Str("output"));
        // The raw text is never stored.
        Assert.DoesNotContain("jamie", r.Store.Read(db => string.Join("\n", db.Query("SELECT COALESCE(result, '') FROM agent_operations", x => x.GetString(0)))), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Items_count_against_the_asks_40_free_commands_and_the_rest_are_refused_per_item()
    {
        await using var r = await Start();
        var taskId = await NewTask(r);
        for (var i = 0; i < AgentService.MaxCommandsPerAsk - 1; i++) Assert.Equal("done", (await Plain(r, taskId, "ipconfig /all")).Str("state"));
        var result = await Admin(r, taskId, null, (SecurityLog, "Sign-ins"), ("Get-BitLockerVolume", "Encryption"));
        var items = result["items"]!.AsArray();
        Assert.Equal("awaiting_user", items[0].Str("state"));
        Assert.Equal(("not_run", AgentService.TooManyCommands), (items[1].Str("state"), items[1].Str("reason")));
        Assert.Equal(AgentService.TooManyCommands, (await Admin(r, taskId, null, ("Get-BitLockerVolume", "Encryption")))["error"].Str("code"));
    }

    [Fact]
    public async Task The_two_compiled_checks_that_became_entries_send_their_fixed_command_and_come_back_as_command_output()
    {
        await using var r = await Start();
        var taskId = await NewTask(r);
        var disks = await Check(r, taskId, AdminChecks.StorageHealth, null);
        var bitlocker = await Check(r, taskId, AdminChecks.Encryption, null);
        var requestId = RequestOf(r, disks.Str("operationId"));
        var view = await ChecksView(r, requestId, revision: 2);
        Assert.Equal(
            [(AdminChecks.StorageHealth, "Disk health", AdminReads.Entries[0].Command, "Your drives’ own health reports and warnings."),
             (AdminChecks.Encryption, "Drive encryption status", "Get-BitLockerVolume", "Whether BitLocker protects each drive.")],
            view["checks"]!.AsArray().Select(c => (c.Str("id"), c.Str("label"), c.Str("command"), c.Str("why"))));
        await Approve(r, requestId, 2);
        await WaitChecks(r, requestId, "complete");
        var sent = Assert.Single(r.Reads.Requests).Checks;
        Assert.Equal([AdminReads.Entries[0].Command, "Get-BitLockerVolume"], sent.Select(c => c.Command));
        Assert.All(sent, c => Assert.Equal((AdminReads.Version, (string?)null), (c.HandlerVersion, c.Why)));
        var op = await GetOp(r, taskId, bitlocker.Str("operationId"));
        Assert.Equal(("command", AdminChecks.Encryption), (op.Str("kind"), op.Str("diagnosticId")));
        Assert.Empty(r.Store.Read(db => db.Query("SELECT evidence_id FROM agent_evidence WHERE task_id = $t", x => x.GetString(0), ("$t", taskId)))); // no evidence
    }

    [Fact]
    public async Task A_command_item_the_helper_did_not_run_ends_its_live_trail_item()
    {
        await using var r = await Start();
        var taskId = await NewTask(r);
        var asked = await Admin(r, taskId, null, (SecurityLog, "Sign-ins"), ("Get-BitLockerVolume", "Encryption"));
        var requestId = RequestOf(r, asked["items"]![0].Str("operationId"));
        r.Reads.Script = (req, _) =>
        {
            req.Started?.Invoke();
            return Task.FromResult(new ElevatedReadResult("stopped", "stopped",
                [CommandOk(1, new CommandRunResult(CommandRunState.Done, 0, "ok", false, null)),
                 new ElevatedCheckResult(2, "cancelled", "stopped", new ElevatedReadCoverage(false, 0, 0), [])], true));
        };
        await Approve(r, requestId, 1);
        await WaitChecks(r, requestId, "cancelled");
        var second = asked["items"]![1].Str("commandId");
        await Until(() => Trail(r, taskId).Any(t => t.Str("id") == second && t.Str("state") == "stopped"));
        Assert.Equal("cancelled", (await GetOp(r, taskId, asked["items"]![1].Str("operationId"))).Str("status"));
    }
}
