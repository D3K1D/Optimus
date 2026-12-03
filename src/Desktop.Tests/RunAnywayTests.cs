using System.Text.Json.Nodes;
using OptimizationTool.Desktop.Bridge;

namespace OptimizationTool.Desktop.Tests;

/// <summary>
/// §21 review D4: "Run it anyway…" on a plan paused for an unsigned or invalid program. The page can no longer go on by
/// itself (operation.continue is not forwarded); shell.runAnyway reads the operation and the plan from the host, shows the
/// shell's own "Run this program anyway?" for a step without administrator rights (faked here), and only its Run anyway
/// sends operation.continue {n, confirm:"shell"}. An administrator step gets no shell window: confirm "helper".
/// </summary>
public sealed class RunAnywayTests
{
    private const string Doc = "https://app.optimizationtool.invalid/index.html";
    private const string OpId = "op-c0ffee";
    private const string PlanId = "plan-c0ffee";

    private sealed class FakeHost : IBackend
    {
        public string Status = "unsigned";
        public bool Admin;
        public string OpState = "paused";
        /// <summary>operation.continue's answer for an administrator step: running (the helper's Run anyway) or paused (its Cancel).</summary>
        public string ContinueState = "running";
        public readonly List<(string Method, JsonObject? Params)> Calls = [];

        private static JsonObject Ok(JsonNode r) => new() { ["jsonrpc"] = "2.0", ["id"] = 1, ["result"] = r };

        public Task<JsonObject> CallAsync(string method, JsonObject? p, CancellationToken ct)
        {
            Calls.Add((method, (JsonObject?)p?.DeepClone()));
            return Task.FromResult(method switch
            {
                "operation.get" => Ok(new JsonObject
                {
                    ["operationId"] = OpId, ["planId"] = PlanId, ["kind"] = "checklist", ["state"] = OpState,
                    ["steps"] = new JsonArray(
                        new JsonObject { ["n"] = 1, ["state"] = "done" },
                        new JsonObject { ["n"] = 2, ["state"] = OpState, ["signature"] = new JsonObject { ["status"] = Status, ["publisher"] = null, ["file"] = "setup.exe" } }),
                }),
                "action.get" => Ok(new JsonObject
                {
                    ["planId"] = PlanId, ["kind"] = "checklist",
                    ["steps"] = new JsonArray(
                        new JsonObject { ["n"] = 1, ["kind"] = "command", ["title"] = "Download it", ["admin"] = false },
                        new JsonObject { ["n"] = 2, ["kind"] = "command", ["title"] = "Install the driver", ["admin"] = Admin }),
                }),
                "operation.continue" => Ok(new JsonObject
                {
                    ["operationId"] = OpId, ["state"] = ContinueState,
                    ["steps"] = new JsonArray(new JsonObject { ["n"] = 1, ["state"] = "done" }, new JsonObject { ["n"] = 2, ["state"] = ContinueState }),
                }),
                _ => new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "x" } },
            });
        }
    }

    private sealed class FakePrompt : IPlanApprovalPrompt
    {
        public bool Run;
        public readonly List<RunAnywayView> Shown = [];
        public Task<PlanDecision> ConfirmAsync(PlanView view, CancellationToken ct) => Task.FromResult(PlanDecision.Decline);
        public Task<bool> ConfirmRunAnywayAsync(RunAnywayView view, CancellationToken ct)
        {
            Shown.Add(view);
            return Task.FromResult(Run);
        }
    }

    private readonly FakeHost _host = new();
    private readonly FakePrompt _prompt = new();
    private readonly BridgeDispatcher _dispatcher;

    public RunAnywayTests()
    {
        _dispatcher = new BridgeDispatcher(new BridgeRouter(), _host, AppLog.Disabled, new SettingsLauncher(_ => { }), approvals: new PlanApproval(_prompt));
    }

    private async Task<JsonNode> Send(string method, string paramsJson)
    {
        var reply = await _dispatcher.HandleAsync($$"""{"type":"rpc","id":1,"method":"{{method}}","params":{{paramsJson}}}""", Doc, true, default);
        return JsonNode.Parse(reply!)!;
    }

    private string[] Methods => [.. _host.Calls.Select(c => c.Method)];

    [Fact]
    public async Task ThePageAlone_CanNotGoOn_OperationContinueIsNotForwarded()
    {
        var reply = await Send("operation.continue", $$"""{"operationId":"{{OpId}}","n":2,"confirm":"shell"}""");
        Assert.Equal(-32012, reply["error"]!["code"]!.GetValue<int>());
        Assert.Empty(_host.Calls);
        Assert.DoesNotContain("operation.continue", (IReadOnlySet<string>)BridgeRouter.DesktopMethods);
        Assert.Contains(PlanApproval.RunAnywayMethod, (IReadOnlySet<string>)BridgeRouter.ShellMethods);
    }

    [Fact]
    public async Task AStepWithoutAdministratorRights_TheShellsWindowDecides_CancelKeepsThePause()
    {
        var reply = await Send(PlanApproval.RunAnywayMethod, $$"""{"operationId":"{{OpId}}"}""");
        Assert.Equal("""{"status":"cancelled"}""", reply["result"]!.ToJsonString());
        Assert.Equal(["operation.get", "action.get"], Methods); // nothing goes on
        var view = Assert.Single(_prompt.Shown);
        Assert.Equal(new RunAnywayView(2, "Install the driver", "setup.exe", false), view);
        Assert.Equal(["Run this program anyway?", "It isn’t signed, so Windows can’t confirm who made it.", "Step 2 Install the driver", "Program:", "setup.exe",
            "Only run it if you trust where it came from."], RunAnywayText.Lines(view).Select(l => l.Text));
        Assert.Equal("Optimus · Confirm risky steps", RunAnywayText.TitleBar);
        Assert.Equal(("Cancel", "Run anyway"), (RunAnywayText.Cancel, RunAnywayText.Run));

        _prompt.Run = true;
        _host.Status = "invalid";
        _host.Calls.Clear();
        reply = await Send(PlanApproval.RunAnywayMethod, $$"""{"operationId":"{{OpId}}"}""");
        Assert.Equal("continued", reply["result"]!["status"]!.GetValue<string>());
        Assert.Equal(OpId, reply["result"]!["operation"]!["operationId"]!.GetValue<string>());
        Assert.Equal(["operation.get", "action.get", "operation.continue"], Methods);
        Assert.Equal($$"""{"operationId":"{{OpId}}","n":2,"confirm":"shell"}""", _host.Calls[2].Params!.ToJsonString());
        Assert.True(_prompt.Shown[^1].Invalid);
        Assert.Equal("Its signature isn’t valid, so it may have been changed after it was signed.", RunAnywayText.Lines(_prompt.Shown[^1])[1].Text);
    }

    [Fact]
    public async Task AnAdministratorStep_HasNoShellWindow_TheHelperConfirms()
    {
        _host.Admin = true;
        var reply = await Send(PlanApproval.RunAnywayMethod, $$"""{"operationId":"{{OpId}}"}""");
        Assert.Equal("continued", reply["result"]!["status"]!.GetValue<string>());
        Assert.Empty(_prompt.Shown);
        Assert.Equal($$"""{"operationId":"{{OpId}}","n":2,"confirm":"helper"}""", _host.Calls[^1].Params!.ToJsonString());

        // The helper's window was cancelled: the host answers with the step paused again, and the page keeps the pause.
        _host.ContinueState = "paused";
        reply = await Send(PlanApproval.RunAnywayMethod, $$"""{"operationId":"{{OpId}}"}""");
        Assert.Equal("cancelled", reply["result"]!["status"]!.GetValue<string>());
        Assert.Equal("paused", reply["result"]!["operation"]!["state"]!.GetValue<string>());
        Assert.Empty(_prompt.Shown);
    }

    [Fact]
    public async Task NotPaused_OrBadParams_NothingIsShownOrSent()
    {
        _host.OpState = "running";
        Assert.Equal("""{"status":"unavailable","error":"not_paused"}""", (await Send(PlanApproval.RunAnywayMethod, $$"""{"operationId":"{{OpId}}"}"""))["result"]!.ToJsonString());
        Assert.Equal(-32602, (await Send(PlanApproval.RunAnywayMethod, $$"""{"operationId":"{{OpId}}","n":2}"""))["error"]!["code"]!.GetValue<int>());
        Assert.Equal(-32602, (await Send(PlanApproval.RunAnywayMethod, """{"operationId":"plan-x"}"""))["error"]!["code"]!.GetValue<int>());
        _host.OpState = "paused";
        _host.Status = "signed";
        Assert.Equal("""{"status":"unavailable","error":"not_paused"}""", (await Send(PlanApproval.RunAnywayMethod, $$"""{"operationId":"{{OpId}}"}"""))["result"]!.ToJsonString());
        Assert.Empty(_prompt.Shown);
        Assert.DoesNotContain("operation.continue", Methods);
    }
}
