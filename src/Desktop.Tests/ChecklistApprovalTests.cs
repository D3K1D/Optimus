using System.Text.Json.Nodes;
using OptimizationTool.Desktop.Bridge;

namespace OptimizationTool.Desktop.Tests;

/// <summary>
/// m9 §21.11 item 11, "only risky plans": shell.approvePlan for a plan with command steps. The shell classifies from the
/// host's own plan (tags, resolved admin), never from the page; a red-badge step opens "Confirm risky steps" (faked here),
/// Cancel leaves the plan waiting, and the ticks travel to action.challenge and action.approve.
/// </summary>
public sealed class ChecklistApprovalTests
{
    private const string Doc = "https://app.optimizationtool.invalid/index.html";
    private const string PlanId = "plan-c0ffee";
    private const string Hash = "5e1c7a";
    private static readonly DateTimeOffset T0 = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeHost _host = new();
    private readonly FakePrompt _prompt = new();
    private readonly BridgeDispatcher _dispatcher;
    private long _ticks = 1_000_000;

    public ChecklistApprovalTests()
    {
        _dispatcher = new BridgeDispatcher(new BridgeRouter(), _host, AppLog.Disabled,
            new SettingsLauncher(_ => { }), approvals: new PlanApproval(_prompt, () => _ticks += 100_000_000, () => T0));
    }

    private static JsonObject Step(int n, string command, string[]? tags = null, bool admin = false, int[]? needs = null, bool refused = false) => new()
    {
        ["n"] = n, ["kind"] = "command", ["title"] = "Step " + n, ["what"] = "Does a thing.", ["command"] = command,
        ["tags"] = new JsonArray([.. (tags ?? ["registry"]).Select(t => (JsonNode?)t)]), ["admin"] = admin,
        ["needs"] = new JsonArray([.. (needs ?? []).Select(x => (JsonNode?)x)]),
        ["refused"] = refused ? new JsonObject { ["code"] = "test_rule", ["message"] = "Never." } : null,
    };

    private static JsonObject Plan(params JsonObject[] steps) => new()
    {
        ["planId"] = PlanId, ["kind"] = "checklist", ["planHash"] = Hash, ["status"] = "awaiting_user", ["expiresAt"] = T0.AddMinutes(5).ToString("O"),
        ["restorePoint"] = new JsonObject { ["available"] = true, ["reason"] = null },
        ["steps"] = new JsonArray([.. steps]),
    };

    private sealed class FakeHost : IBackend
    {
        public JsonObject Current = Plan(Step(1, "Set-A"));
        /// <summary>action.approve answers this error instead (the host's refusal at approval).</summary>
        public JsonObject? ApproveError;
        public readonly List<(string Method, JsonObject? Params)> Calls = [];

        private static JsonObject Ok(JsonNode r) => new() { ["jsonrpc"] = "2.0", ["id"] = 1, ["result"] = r };

        public Task<JsonObject> CallAsync(string method, JsonObject? p, CancellationToken ct)
        {
            Calls.Add((method, (JsonObject?)p?.DeepClone()));
            return Task.FromResult(method switch
            {
                "action.get" => Ok(Current.DeepClone()),
                "action.challenge" => Ok(new JsonObject { ["nonce"] = "n-1", ["expiresAt"] = "x" }),
                "action.approve" when ApproveError is { } e => new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["error"] = e.DeepClone() },
                "action.approve" => Ok(new JsonObject { ["operationId"] = "op-1", ["planId"] = PlanId, ["state"] = "running" }),
                _ => new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "x" } },
            });
        }
    }

    private sealed class FakePrompt : IPlanApprovalPrompt
    {
        public bool Run = true;
        public readonly List<RiskyStepsView> Risky = [];
        public int Plain;

        public Task<PlanDecision> ConfirmAsync(PlanView view, CancellationToken ct)
        {
            Plain++;
            return Task.FromResult(PlanDecision.Approve);
        }

        public Task<bool> ConfirmRiskyAsync(RiskyStepsView view, CancellationToken ct)
        {
            Risky.Add(view);
            return Task.FromResult(Run);
        }
    }

    private async Task<JsonNode> Approve(string paramsJson)
    {
        var reply = await _dispatcher.HandleAsync($$"""{"type":"rpc","id":1,"method":"shell.approvePlan","params":{{paramsJson}}}""", Doc, true, default);
        return JsonNode.Parse(reply!)!;
    }

    private string[] Methods => [.. _host.Calls.Select(c => c.Method)];

    [Fact]
    public async Task NoRedStep_TheChecklistClickIsTheApproval_AndTheTicksAreBoundIntoChallengeAndApprove()
    {
        _host.Current = Plan(Step(1, "Set-A"), Step(2, "Set-B", needs: [1]), Step(3, "Set-C"));
        var reply = await Approve($$"""{"planId":"{{PlanId}}","ticked":[2,1],"restorePoint":true}""");
        Assert.Equal("""{"status":"approved","operationId":"op-1"}""", reply["result"]!.ToJsonString());
        Assert.Empty(_prompt.Risky);
        Assert.Equal(0, _prompt.Plain); // no "Approve a change" window for a checklist
        Assert.Equal(["action.get", "action.get", "action.challenge", "action.approve"], Methods);
        var challenge = _host.Calls[2].Params!;
        Assert.Equal("[1,2]", challenge["ticked"]!.ToJsonString());
        Assert.True((bool)challenge["restorePoint"]!);
        var approve = _host.Calls[3].Params!;
        Assert.Equal(Hash, approve["planHash"]!.GetValue<string>());
        Assert.Equal("[1,2]", approve["ticked"]!.ToJsonString());
    }

    [Fact]
    public async Task ARedStep_OpensConfirmRiskySteps_WithOnlyTheRedSteps_AndCancelLeavesThePlanWaiting()
    {
        _host.Current = Plan(Step(1, "Remove-Item C:\\x -Recurse", ["deletes", "deletesForGood"]), Step(2, "Set-B"), Step(3, "Remove-Item $x", ["unknownTarget"]), Step(4, "Set-D"));
        _prompt.Run = false;
        var reply = await Approve($$"""{"planId":"{{PlanId}}","ticked":[1,2,3]}""");
        Assert.Equal("""{"status":"cancelled"}""", reply["result"]!.ToJsonString());
        Assert.DoesNotContain("action.decline", Methods); // the plan keeps waiting
        Assert.DoesNotContain("action.challenge", Methods);
        var view = Assert.Single(_prompt.Risky);
        Assert.Equal([1, 3], view.Steps.Select(s => s.N));
        Assert.Equal(1, view.Others); // step 2 (step 4 is not ticked)
        Assert.Equal(["Deletes files for good"], view.Steps[0].RedWords);
        Assert.True(view.Steps[1].Danger);
        Assert.Equal("Remove-Item C:\\x -Recurse", view.Steps[0].Command); // exactly as it will run

        var lines = RiskyStepsText.Lines(view).Select(l => l.Text).ToList();
        Assert.Equal("Run these risky steps?", lines[0]);
        Assert.Equal("You approved this plan in Optimus. These steps can’t be taken back or may delete more than expected.", lines[1]);
        Assert.Contains(RiskyStepsText.DangerLine, lines);
        Assert.Equal(RiskyStepsText.OtherOne, lines[^1]);

        _prompt.Run = true;
        _host.Calls.Clear();
        var approved = await Approve($$"""{"planId":"{{PlanId}}","ticked":[1,2,3,4]}""");
        Assert.Equal("approved", approved["result"]!["status"]!.GetValue<string>());
        Assert.Equal("The other 2 steps run without asking again.", RiskyStepsText.Others(_prompt.Risky[^1].Others));
    }

    [Fact]
    public async Task ThePageCanNotDowngradeTheWindow_OrTickWhatTheHostRefused_OrSkipANeed()
    {
        // The page sends numbers only; whatever it believes about a step, the shell reads the host's tags and admin.
        _host.Current = Plan(Step(1, "Restart-Computer", ["restartsNow"]), Step(2, "Set-B", needs: [1]), Step(3, "BLOCK", refused: true), Step(4, "Set-Admin", admin: true));
        await Approve($$"""{"planId":"{{PlanId}}","ticked":[1],"kind":"plain"}"""); // unknown key refused before anything
        Assert.Empty(_host.Calls);
        Assert.Equal("bad_ticks", (await Approve($$"""{"planId":"{{PlanId}}","ticked":[2]}"""))["result"]!["error"]!.GetValue<string>());
        Assert.Equal("bad_ticks", (await Approve($$"""{"planId":"{{PlanId}}","ticked":[3]}"""))["result"]!["error"]!.GetValue<string>());
        Assert.Empty(_prompt.Risky);
        Assert.DoesNotContain("action.challenge", Methods);

        // A checklist needs its ticks; another plan never takes them.
        Assert.Equal("not_ticked", (await Approve($$"""{"planId":"{{PlanId}}"}"""))["result"]!["error"]!.GetValue<string>());
        _host.Current = new JsonObject
        {
            ["planId"] = PlanId, ["kind"] = "setting", ["planHash"] = Hash, ["status"] = "awaiting_user", ["expiresAt"] = T0.AddMinutes(5).ToString("O"),
        };
        Assert.Equal("not_checklist", (await Approve($$"""{"planId":"{{PlanId}}","ticked":[1]}"""))["result"]!["error"]!.GetValue<string>());
        var bad = await Approve($$"""{"planId":"{{PlanId}}","ticked":[1,1]}""");
        Assert.Equal(-32602, bad["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task AnAdministratorStep_HasNoShellWindow_TheHelperListsEveryStep_AndTheApprovalGoesOn()
    {
        // §21 phase 3 H, window policy (a): a ticked administrator step means one UAC prompt and the helper's own every-step
        // window after the approval, so the shell shows nothing, not even "Confirm risky steps" for a red step beside it.
        _host.Current = Plan(Step(1, "Restart-Computer", ["restartsNow"]), Step(2, "pnputil /add-driver x.inf", ["driver"], admin: true));
        Assert.Equal(PlanWindow.Admin, PlanWindowPolicy.Classify(_host.Current, [1, 2]).Window);
        var reply = await Approve($$"""{"planId":"{{PlanId}}","ticked":[1,2],"restorePoint":true}""");
        Assert.Equal("""{"status":"approved","operationId":"op-1"}""", reply["result"]!.ToJsonString());
        Assert.Empty(_prompt.Risky);
        Assert.Equal(0, _prompt.Plain);
        Assert.Equal(["action.get", "action.get", "action.challenge", "action.approve"], Methods);
        Assert.Equal("[1,2]", _host.Calls[3].Params!["ticked"]!.ToJsonString());
        Assert.True((bool)_host.Calls[3].Params!["restorePoint"]!);
    }

    [Fact]
    public async Task ARefusedSequence_PassesTheStepAndTheDetailToThePage()
    {
        // §21 P3H item 5: the host refuses the whole plan in order at approval (-32013 blocked_in_sequence, n, detail).
        _host.Current = Plan(Step(1, "Set-A"), Step(2, "Set-B"));
        _host.ApproveError = new JsonObject
        {
            ["code"] = -32013, ["message"] = "x",
            ["data"] = new JsonObject { ["reason"] = "blocked_in_sequence", ["n"] = 2, ["detail"] = "step 2: deletes what step 1 pointed at" },
        };
        var reply = await Approve($$"""{"planId":"{{PlanId}}","ticked":[1,2]}""");
        Assert.Equal("""{"status":"unavailable","error":"blocked_in_sequence","n":2,"detail":"step 2: deletes what step 1 pointed at"}""", reply["result"]!.ToJsonString());

        // n out of range and a detail with control characters are left out.
        _host.ApproveError = new JsonObject
        {
            ["code"] = -32013, ["message"] = "x",
            ["data"] = new JsonObject { ["reason"] = "blocked_in_sequence", ["n"] = 99, ["detail"] = "a\u0007b" },
        };
        reply = await Approve($$"""{"planId":"{{PlanId}}","ticked":[1,2]}""");
        Assert.Equal("""{"status":"unavailable","error":"blocked_in_sequence"}""", reply["result"]!.ToJsonString());
    }

    [Fact]
    public void Classify_IsDecidedFromTheHostsTags()
    {
        var plan = Plan(Step(1, "a", ["registry"]), Step(2, "b", ["unsaved"]), Step(3, "c", ["encryptionOff", "irreversible"]));
        Assert.Equal(PlanWindow.None, PlanWindowPolicy.Classify(plan, [1]).Window);
        var (window, view, error) = PlanWindowPolicy.Classify(plan, [1, 2, 3]);
        Assert.Null(error);
        Assert.Equal(PlanWindow.Risky, window);
        Assert.Equal(["Turns off drive encryption", "Can’t be undone"], view!.Steps[1].RedWords);
        Assert.Equal("You approved this plan in Optimus. These steps can’t be taken back.", RiskyStepsText.Under(view));
        Assert.Equal("Run this risky step?", RiskyStepsText.Heading(1));
        Assert.Equal("Optimus · Confirm risky steps", RiskyStepsText.TitleBar);
    }

    [Fact]
    public async Task AReadyMadeChangeWithRedFlags_NeedsConfirmRiskySteps_NotJustTheClick()
    {
        // §21 review D1: Get-Date plus cleanup.empty_recycle_bin. The change step's tags come from its flags (the host's
        // ActionService.ChangeTags), so the bin is never emptied on the checklist click alone.
        var change = new JsonObject
        {
            ["n"] = 2, ["kind"] = "change", ["actionId"] = "cleanup.empty_recycle_bin", ["label"] = "Empty the Recycle Bin", ["admin"] = false,
            ["flags"] = new JsonArray("irreversible", "data_loss"), ["needs"] = new JsonArray(), ["refused"] = null,
        };
        change["tags"] = Engine.Actions.ActionService.ChangeTags(change);
        _host.Current = Plan(Step(1, "Get-Date", []), change);
        Assert.Equal(PlanWindow.None, PlanWindowPolicy.Classify(_host.Current, [1]).Window);
        _prompt.Run = false;
        var reply = await Approve($$"""{"planId":"{{PlanId}}","ticked":[1,2]}""");
        Assert.Equal("""{"status":"cancelled"}""", reply["result"]!.ToJsonString());
        Assert.DoesNotContain("action.approve", Methods);
        var view = Assert.Single(_prompt.Risky);
        var step = Assert.Single(view.Steps);
        Assert.Equal(2, step.N);
        Assert.Equal("Empty the Recycle Bin", step.Title);
        Assert.Equal(["Can’t be undone", "May lose unsaved work"], step.RedWords);
        Assert.Equal("", step.Command); // no command box for a ready-made change
        Assert.Equal(1, view.Others);
    }

    [Fact]
    public void Classify_TurnsOffProtectionComesFirstAmongTheRedWords()
    {
        // Design v106: no new sentence; "Turns off protection" leads the step's red words, joined by " · ".
        var plan = Plan(Step(1, "a", ["service", "security"]), Step(2, "b", ["deletesForGood", "unsaved", "security"]), Step(3, "c", ["service"]));
        var (window, view, _) = PlanWindowPolicy.Classify(plan, [1, 2, 3]);
        Assert.Equal(PlanWindow.Risky, window);
        Assert.Equal(["Turns off protection"], view!.Steps[0].RedWords);
        Assert.Equal(["Turns off protection", "Deletes files for good", "May lose unsaved work"], view.Steps[1].RedWords);
        Assert.Equal(1, view.Others);
        Assert.Contains(RiskyStepsText.Lines(view), l => l.Text == "Turns off protection · Deletes files for good · May lose unsaved work");
        Assert.Equal(["Turns off protection", "Can’t be undone"], RiskyStepsText.RedWords(["irreversible", "registry", "security"]));
    }

    [Fact]
    public async Task S8_ACommandLongerThanTheLimit_IsRefused_NeverShownCut()
    {
        var max = Engine.Actions.ActionService.MaxStepCommand;
        var full = "Remove-Item C:\\x " + new string('a', max) + " TAIL";
        Assert.Equal((PlanWindow.None, (RiskyStepsView?)null, PlanWindowPolicy.TooLong), PlanWindowPolicy.Classify(Plan(Step(1, full, ["deletesForGood"])), [1]));
        // A grey step too: no window would show it, but it is still not the text the host checked.
        Assert.Equal(PlanWindowPolicy.TooLong, PlanWindowPolicy.Classify(Plan(Step(1, full, ["registry"])), [1]).Error);
        // Exactly at the limit: shown whole.
        var atLimit = "Remove-Item " + new string('b', max - "Remove-Item ".Length);
        var (window, view, error) = PlanWindowPolicy.Classify(Plan(Step(1, atLimit, ["deletesForGood"])), [1]);
        Assert.Null(error);
        Assert.Equal(PlanWindow.Risky, window);
        Assert.Equal(atLimit, view!.Steps[0].Command);

        _host.Current = Plan(Step(1, full, ["deletesForGood"]));
        var reply = await Approve($$"""{"planId":"{{PlanId}}","ticked":[1]}""");
        Assert.Equal("""{"status":"error","error":"too_long"}""", reply["result"]!.ToJsonString());
        Assert.Empty(_prompt.Risky);
        Assert.DoesNotContain("action.approve", Methods);
    }
}
