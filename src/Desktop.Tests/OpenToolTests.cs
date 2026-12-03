using System.Text.Json.Nodes;
using OptimizationTool.Desktop.Bridge;
using OptimizationTool.Transport;

namespace OptimizationTool.Desktop.Tests;

/// <summary>m9 §21 phase 6: shell.openTool {tool} opens only a guide's built-in Windows tools, by exact id (a fake opener here).</summary>
public sealed class OpenToolTests
{
    private const string Doc = "https://app.optimizationtool.invalid/index.html";
    private readonly List<string> _opened = [];
    private long _now = 1_000_000;
    private readonly BridgeDispatcher _dispatcher;

    public OpenToolTests()
    {
        _dispatcher = new BridgeDispatcher(new BridgeRouter(), new NoBackend(), AppLog.Disabled,
            new SettingsLauncher(_ => throw new InvalidOperationException("settings opened")),
            links: SettingsLauncher.ForWebLinks(_ => throw new InvalidOperationException("link opened")),
            tools: SettingsLauncher.ForTools(_opened.Add, () => _now));
    }

    private sealed class NoBackend : IBackend
    {
        public Task<JsonObject> CallAsync(string method, JsonObject? parameters, CancellationToken ct) =>
            throw new InvalidOperationException("forwarded");
    }

    private async Task<JsonNode> Open(string paramsJson) =>
        JsonNode.Parse((await _dispatcher.HandleAsync(
            $$$"""{"type":"rpc","id":4,"method":"shell.openTool","params":{{{paramsJson}}}}""", Doc, true, default))!)!;

    public static TheoryData<string> ToolIds => new(GuidePlaces.Tools.Select(t => t.Id));

    [Theory]
    [MemberData(nameof(ToolIds))]
    public async Task Opens_each_listed_tool_by_id(string id)
    {
        var reply = await Open(new JsonObject { ["tool"] = id }.ToJsonString());
        Assert.True(reply["result"]!["opened"]!.GetValue<bool>());
        Assert.Equal([id], _opened);
    }

    [Theory]
    [InlineData("Device_Manager")]
    [InlineData("device_manager ")]
    [InlineData("regedit")]
    [InlineData("cmd")]
    [InlineData("ms-settings:startupapps")] // a Settings page goes through shell.openSettings
    [InlineData("devmgmt.msc")]
    [InlineData("")]
    public async Task Refuses_anything_else(string id)
    {
        var reply = await Open(new JsonObject { ["tool"] = id }.ToJsonString());
        Assert.Equal(-32602, reply["error"]!["code"]!.GetValue<int>());
        Assert.Empty(_opened);
    }

    [Fact]
    public async Task Refuses_extra_fields_and_is_rate_limited()
    {
        Assert.Equal(-32602, (await Open("""{"tool":"services","x":1}"""))["error"]!["code"]!.GetValue<int>());
        Assert.True((await Open("""{"tool":"services"}"""))["result"]!["opened"]!.GetValue<bool>());
        Assert.Equal("rate_limited", (await Open("""{"tool":"task_manager"}"""))["error"]!["data"]!["reason"]!.GetValue<string>());
        _now += System.Diagnostics.Stopwatch.Frequency * 2;
        Assert.True((await Open("""{"tool":"task_manager"}"""))["result"]!["opened"]!.GetValue<bool>());
        Assert.Equal(["services", "task_manager"], _opened);
    }

    [Fact]
    public void The_allowlist_is_the_settings_pages_then_six_system_tools()
    {
        Assert.Contains(SettingsLauncher.ToolMethod, (IReadOnlySet<string>)BridgeRouter.ShellMethods);
        Assert.Equal(["device_manager", "event_viewer", "disk_management", "task_manager", "services", "reliability_monitor"], GuidePlaces.Tools.Select(t => t.Id));
        Assert.Equal(SettingsPages.All.Select(p => p.Uri).Concat(GuidePlaces.Tools.Select(t => t.Id)), GuidePlaces.Ids);
        Assert.All(GuidePlaces.Tools, t => Assert.DoesNotContain(Path.DirectorySeparatorChar, t.Program));
        Assert.True(GuidePlaces.IsSettingsPage("ms-settings:startupapps"));
        Assert.False(GuidePlaces.IsSettingsPage("services"));
    }
}
