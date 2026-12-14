using System.Text.Json.Nodes;
using OptimizationTool.Engine.Agent;
using OptimizationTool.Engine.Commands;
using OptimizationTool.Transport;
using static OptimizationTool.Tests.AdminChecksTests;

namespace OptimizationTool.Tests;

/// <summary>
/// UI review item 12: after "Not now" the next answer still said a check was waiting. What the model sees of its
/// administrator requests follows their state now: every ask names them (waiting, declined, expired, cancelled) and stored
/// tool results that said awaiting_user take the ended state. The helper and the model are fakes; nothing is elevated.
/// </summary>
public sealed class AdminRequestContextTests
{
    private const string Defender = Engine.Agent.AdminChecks.DefenderHistory, Disks = Engine.Agent.AdminChecks.StorageHealth;

    private static JsonObject Grant()
    {
        var g = AgentSetup.Grant([Defender, Disks, Engine.Agent.AdminChecks.Encryption, "power.inventory"]);
        g["admin"] = true;
        g["changes"] = "fix";
        return g;
    }

    /// <summary>Asks once and returns the prompt text the model was given (the gated model holds the turn; it is released after).</summary>
    private static async Task<string> PromptOfNextAsk(Rig r, string taskId)
    {
        var before = r.Provider.Requests.Count;
        var turn = (await AgentSetup.Ask(r.C, taskId, "And the startup?")).Str("turnId");
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (r.Provider.Requests.Count == before)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("No model request.");
            await Task.Delay(20);
        }
        var prompt = r.Provider.Requests.Last().Messages.OfType<UserText>().Last().Text;
        r.Release.Release();
        await AgentSetup.TaskEvent(r.C, taskId, "agent.message", p => p.Str("turnId") == turn);
        while (r.Agent.TurnAlive(taskId, turn)) await Task.Delay(20);
        return prompt;
    }

    [Fact]
    public async Task NextAsk_SaysWaiting_ThenDeclined_AfterNotNow()
    {
        await using var r = await Start();
        var taskId = await NewTask(r, Grant());
        var op = (await Check(r, taskId, Disks, null)).Str("operationId");
        var requestId = RequestOf(r, op);

        var waiting = await PromptOfNextAsk(r, taskId);
        Assert.Contains($"{requestId} ({Disks} operation {op}): still waiting for the user's approval", waiting);

        await r.C.Call("checks.decline", new JsonObject { ["requestId"] = requestId });
        var declined = await PromptOfNextAsk(r, taskId);
        Assert.Contains($"{requestId} ({Disks} operation {op}): declined by the user (Not now)", declined);
        Assert.DoesNotContain("still waiting for the user's approval", declined);
        Assert.Contains("never call it pending", declined);
    }

    [Fact]
    public async Task RequestStatesLine_NamesExpiredAndCancelledRequests_AsOver()
    {
        await using var r = await Start();
        var taskId = await NewTask(r, Grant());
        Assert.Null(r.Store.Read(db => AgentService.RequestStatesLine(db, taskId))); // no request yet: no line

        var expiredOp = (await Check(r, taskId, Defender, null)).Str("operationId");
        var expired = RequestOf(r, expiredOp);
        r.Store.Write(db => db.Exec("UPDATE check_requests SET expires_at = '2020-01-01T00:00:00.000Z' WHERE request_id = $r", ("$r", expired)));
        Assert.Equal("expired", (await GetOp(r, taskId, expiredOp)).Str("status")); // lazy expiry, as in the app

        var cancelledOp = (await Check(r, taskId, Disks, null)).Str("operationId");
        var cancelled = RequestOf(r, cancelledOp);
        await r.C.Call("agent.stop", new JsonObject { ["taskId"] = taskId }); // the task ends: its open request is cancelled (task_ended)
        await WaitChecks(r, cancelled, "cancelled");

        var line = r.Store.Read(db => AgentService.RequestStatesLine(db, taskId))!;
        Assert.Contains($"{expired} ({Defender} operation {expiredOp}): expired: the user did not approve it within 10 minutes", line);
        Assert.Contains($"{cancelled} ({Disks} operation {cancelledOp}): cancelled (task_ended)", line);
        Assert.DoesNotContain("still waiting for the user's approval", line);
    }

    [Fact]
    public async Task StoredToolResults_ThatSaidAwaitingUser_TakeTheEndedState()
    {
        await using var r = await Start();
        var taskId = await NewTask(r, Grant());
        var diagnostic = await Check(r, taskId, Disks, null);
        var requestId = RequestOf(r, diagnostic.Str("operationId"));
        // run_command's administrator shape: {status, items: [{n, state, operationId}]} (one item refused, one asked).
        var command = new JsonObject
        {
            ["status"] = "awaiting_user",
            ["items"] = new JsonArray(
                new JsonObject { ["n"] = 1, ["state"] = "not_run", ["reason"] = AgentService.NotAdminReason },
                new JsonObject { ["n"] = 2, ["state"] = "awaiting_user", ["operationId"] = diagnostic.Str("operationId") }),
            ["next"] = "End this answer: Optimus sends you the results when they end.",
        };
        var transcript = new List<ProviderMessage>
        {
            new UserText("Why is startup slow?"),
            new ToolResults([new ToolResult("c1", diagnostic.DeepClone(), false), new ToolResult("c2", command, false)]),
        };

        r.Store.Read(db => { AgentService.RefreshCheckResults(db, taskId, transcript); return 0; });
        Assert.Equal("awaiting_user", ((ToolResults)transcript[1]).Results[0].Content.Str("status")); // still waiting: unchanged

        await r.C.Call("checks.decline", new JsonObject { ["requestId"] = requestId });
        r.Store.Read(db => { AgentService.RefreshCheckResults(db, taskId, transcript); return 0; });
        var results = ((ToolResults)transcript[1]).Results;
        Assert.Equal("declined", results[0].Content.Str("status"));
        Assert.Contains("no longer pending", results[0].Content.Str("next"));
        Assert.Equal("declined", results[1].Content.Str("status"));
        Assert.Equal("declined", results[1].Content["items"]![1].Str("state"));
        Assert.Equal("not_run", results[1].Content["items"]![0].Str("state"));
        Assert.Contains("no longer pending", results[1].Content.Str("next"));
    }

    [Fact]
    public void StateWords_CoverEveryRequestState()
    {
        foreach (var state in AgentService.CheckStates)
            Assert.False(string.IsNullOrWhiteSpace(AgentService.RequestStateWords(state, null)));
        Assert.Equal("declined by the user (Not now)", AgentService.RequestStateWords("declined", "user_declined"));
        Assert.Equal("declined by the user", AgentService.RequestStateWords("declined", "uac_cancelled"));
        Assert.Equal("cancelled (task_ended)", AgentService.RequestStateWords("cancelled", "task_ended"));
    }
}
