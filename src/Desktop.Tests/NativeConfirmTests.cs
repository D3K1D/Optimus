using System.Text.Json.Nodes;
using OptimizationTool.Desktop.Backend;
using OptimizationTool.Desktop.Bridge;

namespace OptimizationTool.Desktop.Tests;

/// <summary>
/// S-10 (design v114): the two native confirms, pairing an AI and moving the data aside (F-6). Windows' own Yes/No box is
/// behind <see cref="INativeConfirm"/>; these tests use a fake and never show a real dialog.
/// </summary>
public sealed class NativeConfirmTests
{
    private const string Doc = "https://app.optimizationtool.invalid/index.html";

    /// <summary>Answers every confirm with <paramref name="yes"/> and records the texts it was asked.</summary>
    internal sealed class FakeConfirm(bool yes) : INativeConfirm
    {
        public List<string> Asked { get; } = [];
        public Task<bool> ConfirmAsync(string text, CancellationToken ct) { Asked.Add(text); return Task.FromResult(yes); }
    }

    /// <summary>A host with one provider entry; records the calls the shell forwards.</summary>
    private sealed class PairingHost(JsonObject? entry) : IBackend
    {
        public List<string> Calls { get; } = [];
        public Task<JsonObject> CallAsync(string method, JsonObject? parameters, CancellationToken ct)
        {
            Calls.Add(method);
            JsonNode result = method switch
            {
                "provider.list" => new JsonObject { ["providers"] = new JsonArray(entry is null ? [] : [entry.DeepClone()]), ["diagnostics"] = new JsonArray() },
                "agent.approvePairing" => new JsonObject { ["pairingId"] = parameters!["pairingId"]!.DeepClone(), ["status"] = parameters["approve"]!.GetValue<bool>() ? "approved" : "denied" },
                _ => new JsonObject(),
            };
            return Task.FromResult(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["result"] = result });
        }
    }

    private static JsonObject Pending(string pairingId = "pair-0123456789abcdef", string code = "4821", string status = "pending") => new()
    {
        ["kind"] = "claude_code_mcp", ["label"] = "Claude Code", ["mode"] = "native_mcp", ["status"] = status, ["models"] = new JsonArray(),
        ["defaultModel"] = null, ["detail"] = null, ["since"] = "2026-12-01T10:00:00.000Z", ["code"] = code, ["pairingId"] = pairingId,
    };

    private static async Task<JsonNode> Send(BridgeDispatcher d, string method, string paramsJson) =>
        JsonNode.Parse((await d.HandleAsync($$$"""{"type":"rpc","id":5,"method":"{{{method}}}","params":{{{paramsJson}}}}""", Doc, true, default))!)!;

    [Fact]
    public void The_texts_are_the_designs()
    {
        Assert.Equal("Optimus", NativeConfirmText.Title);
        Assert.Equal("Move your Optimus data aside and start fresh? Nothing is deleted.", NativeConfirmText.StartFresh);
        Assert.Equal("Connect Claude to Optimus? Choose Yes only if Claude shows code 4821.", NativeConfirmText.Pairing("Claude", "4821"));
    }

    // ---- F-6: Start fresh

    [Fact]
    public async Task Start_fresh_moves_the_data_only_after_Yes()
    {
        var moves = 0;
        var yes = new FakeConfirm(true);
        var d = new BridgeDispatcher(new BridgeRouter(), new PairingHost(null), AppLog.Disabled,
            setNewerDataAside: () => { moves++; return new JsonObject { ["movedAside"] = true }; }, confirm: yes, newerDataRefused: () => true);
        Assert.Equal("""{"movedAside":true}""", (await Send(d, BackendConnection.SetNewerDataAsideMethod, "{}"))["result"]!.ToJsonString());
        Assert.Equal([NativeConfirmText.StartFresh], yes.Asked);
        Assert.Equal(1, moves);
    }

    [Fact]
    public async Task Start_fresh_No_moves_nothing_and_says_declined()
    {
        var moves = 0;
        var no = new FakeConfirm(false);
        var d = new BridgeDispatcher(new BridgeRouter(), new PairingHost(null), AppLog.Disabled,
            setNewerDataAside: () => { moves++; return new JsonObject { ["movedAside"] = true }; }, confirm: no, newerDataRefused: () => true);
        Assert.Equal("""{"movedAside":false,"reason":"declined"}""", (await Send(d, BackendConnection.SetNewerDataAsideMethod, "{}"))["result"]!.ToJsonString());
        Assert.Single(no.Asked);
        Assert.Equal(0, moves);
    }

    [Fact]
    public async Task Start_fresh_without_a_confirm_is_unavailable_and_moves_nothing()
    {
        var moves = 0;
        var d = new BridgeDispatcher(new BridgeRouter(), new PairingHost(null), AppLog.Disabled,
            setNewerDataAside: () => { moves++; return new JsonObject { ["movedAside"] = true }; });
        Assert.Equal("unavailable", (await Send(d, BackendConnection.SetNewerDataAsideMethod, "{}"))["error"]!["data"]!["reason"]!.GetValue<string>());
        Assert.Equal(0, moves);
    }

    [Theory]
    [InlineData(false)] // the refusal is not in force
    [InlineData(null)]  // nothing tells the shell it is
    public async Task Start_fresh_outside_the_newer_data_refusal_shows_no_box_and_moves_nothing(bool? refused)
    {
        var moves = 0;
        var yes = new FakeConfirm(true);
        var d = new BridgeDispatcher(new BridgeRouter(), new PairingHost(null), AppLog.Disabled,
            setNewerDataAside: () => { moves++; return new JsonObject { ["movedAside"] = true }; }, confirm: yes,
            newerDataRefused: refused is { } r ? () => r : null);
        Assert.Equal("""{"movedAside":false,"reason":"not_newer_data"}""", (await Send(d, BackendConnection.SetNewerDataAsideMethod, "{}"))["result"]!.ToJsonString());
        Assert.Empty(yes.Asked);
        Assert.Equal(0, moves);
    }

    /// <summary>Holds every box open until <see cref="Answer"/>; counts the boxes shown.</summary>
    private sealed class HeldConfirm : INativeConfirm
    {
        private readonly TaskCompletionSource<bool> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Shown;
        public Task<bool> ConfirmAsync(string text, CancellationToken ct) { Interlocked.Increment(ref Shown); return _answer.Task; }
        public void Answer(bool yes) => _answer.TrySetResult(yes);
    }

    [Fact]
    public async Task Only_one_Windows_box_is_open_at_a_time()
    {
        var held = new HeldConfirm();
        var host = new PairingHost(Pending());
        var moves = 0;
        var d = new BridgeDispatcher(new BridgeRouter(), host, AppLog.Disabled, confirm: held,
            setNewerDataAside: () => { moves++; return new JsonObject { ["movedAside"] = true }; }, newerDataRefused: () => true);
        var first = Send(d, "agent.approvePairing", """{"pairingId":"pair-0123456789abcdef","approve":true}""");
        Assert.Equal(1, held.Shown);
        // While it is open, neither a second pairing call nor Start fresh opens another box.
        var second = await Send(d, "agent.approvePairing", """{"pairingId":"pair-0123456789abcdef","approve":true}""");
        Assert.Equal("confirm_open", second["error"]!["data"]!["reason"]!.GetValue<string>());
        var fresh = await Send(d, BackendConnection.SetNewerDataAsideMethod, "{}");
        Assert.Equal("confirm_open", fresh["error"]!["data"]!["reason"]!.GetValue<string>());
        Assert.Equal(1, held.Shown);
        Assert.Equal(0, moves);
        held.Answer(true);
        Assert.Equal("approved", (await first)["result"]!["status"]!.GetValue<string>());
        Assert.Equal(["provider.list", "provider.list", "agent.approvePairing"], host.Calls);
        // Once it is closed, the next call may ask again.
        await Send(d, BackendConnection.SetNewerDataAsideMethod, "{}");
        Assert.Equal(2, held.Shown);
    }

    // ---- Pairing

    [Fact]
    public async Task Pairing_is_approved_only_after_Yes_naming_the_AI_and_its_code_from_the_host()
    {
        var host = new PairingHost(Pending());
        var yes = new FakeConfirm(true);
        var d = new BridgeDispatcher(new BridgeRouter(), host, AppLog.Disabled, confirm: yes);
        var r = await Send(d, "agent.approvePairing", """{"pairingId":"pair-0123456789abcdef","approve":true}""");
        Assert.Equal("approved", r["result"]!["status"]!.GetValue<string>());
        Assert.Equal(["Connect Claude Code to Optimus? Choose Yes only if Claude Code shows code 4821."], yes.Asked);
        Assert.Equal(["provider.list", "agent.approvePairing"], host.Calls);
    }

    [Fact]
    public async Task Pairing_No_denies_it_at_the_host()
    {
        var host = new PairingHost(Pending());
        var d = new BridgeDispatcher(new BridgeRouter(), host, AppLog.Disabled, confirm: new FakeConfirm(false));
        var r = await Send(d, "agent.approvePairing", """{"pairingId":"pair-0123456789abcdef","approve":true}""");
        Assert.Equal("""{"pairingId":"pair-0123456789abcdef","status":"denied"}""", r["result"]!.ToJsonString());
        Assert.Equal(["provider.list", "agent.approvePairing"], host.Calls);
    }

    [Fact]
    public async Task A_denial_needs_no_confirm()
    {
        var host = new PairingHost(Pending());
        var confirm = new FakeConfirm(true);
        var d = new BridgeDispatcher(new BridgeRouter(), host, AppLog.Disabled, confirm: confirm);
        var r = await Send(d, "agent.approvePairing", """{"pairingId":"pair-0123456789abcdef","approve":false}""");
        Assert.Equal("denied", r["result"]!["status"]!.GetValue<string>());
        Assert.Empty(confirm.Asked);
        Assert.Equal(["agent.approvePairing"], host.Calls);
    }

    [Theory]
    [InlineData("pair-ffffffffffffffff", "4821", "pending")] // another pairing
    [InlineData("pair-0123456789abcdef", "4821", "paired")]  // no longer waiting
    [InlineData("pair-0123456789abcdef", "48", "pending")]   // no 4-digit code to show
    public async Task A_pairing_that_is_not_waiting_is_refused_without_a_dialog(string listed, string code, string status)
    {
        var host = new PairingHost(Pending(listed, code, status));
        var confirm = new FakeConfirm(true);
        var d = new BridgeDispatcher(new BridgeRouter(), host, AppLog.Disabled, confirm: confirm);
        var r = await Send(d, "agent.approvePairing", """{"pairingId":"pair-0123456789abcdef","approve":true}""");
        Assert.Equal(-32013, r["error"]!["code"]!.GetValue<int>());
        Assert.Equal("not_pending", r["error"]!["data"]!["reason"]!.GetValue<string>());
        Assert.Empty(confirm.Asked);
        Assert.DoesNotContain("agent.approvePairing", host.Calls);
    }

    [Fact]
    public async Task Pairing_without_a_confirm_is_unavailable()
    {
        var host = new PairingHost(Pending());
        var d = new BridgeDispatcher(new BridgeRouter(), host, AppLog.Disabled);
        var r = await Send(d, "agent.approvePairing", """{"pairingId":"pair-0123456789abcdef","approve":true}""");
        Assert.Equal("unavailable", r["error"]!["data"]!["reason"]!.GetValue<string>());
        Assert.Empty(host.Calls);
    }
}
