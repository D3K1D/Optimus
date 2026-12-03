using System.Text.Json.Nodes;
using OptimizationTool.Desktop.Bridge;

namespace OptimizationTool.Desktop.Tests;

/// <summary>
/// m9 §20.7 Show in File Explorer: every refusal and failure of shell.revealItem logs one Warn with its site, its numbers and a
/// reason, and never the stored path, its file name, the page's plan text or an exception message. The log is a private
/// instance (not AppLog.Current) with a scrubber that knows no names, so a leak would show. Nothing opens (a fake reveal).
/// </summary>
public sealed class ItemRevealerLogTests
{
    private const string Doc = "https://app.optimizationtool.invalid/index.html";
    private const string Stored = @"C:\Users\jamie\Downloads\jamie taxes 2025.pdf";
    private readonly StringWriter _echo = new();
    private readonly AppLog _log;
    private long _now = 1_000_000;

    public ItemRevealerLogTests() => _log = AppLog.Open("desktop", null, devLog: false, _echo, makeCurrent: false, scrubber: LogScrubber.None);

    private sealed class Backend(Func<JsonObject> answer) : IBackend
    {
        public Task<JsonObject> CallAsync(string method, JsonObject? parameters, CancellationToken ct) => Task.FromResult(answer());
    }

    private async Task<JsonNode> Reveal(Func<JsonObject> answer, Action<string> reveal, string paramsJson = """{"planId":"plan-jamie","n":1,"item":2}""")
    {
        var dispatcher = new BridgeDispatcher(new BridgeRouter(), new Backend(answer), _log, reveals: new ItemRevealer(reveal, () => _now += 10_000_000));
        var reply = await dispatcher.HandleAsync($$$"""{"type":"rpc","id":7,"method":"shell.revealItem","params":{{{paramsJson}}}}""", Doc, true, default);
        return JsonNode.Parse(reply!)!;
    }

    private static JsonObject Path_(string path) => new() { ["result"] = new JsonObject { ["path"] = path } };

    private string Line(string site, string text)
    {
        var lines = _echo.ToString().Split('\n');
        var line = Assert.Single(lines, l => l.Contains("[" + site + "]", StringComparison.Ordinal) && l.Contains(text, StringComparison.Ordinal));
        Assert.Contains(" WARN ", line, StringComparison.Ordinal);
        return line;
    }

    private void AssertClean()
    {
        var log = string.Join("\n", _echo.ToString().Split('\n').Select(l => l.Split(" @src/")[0]));
        foreach (var bad in new[] { "jamie", "taxes", "Downloads", @":\", @"\\", ".pdf", "denied", Environment.UserName, Environment.MachineName })
            Assert.DoesNotContain(bad, log, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Bad_params_are_logged_without_the_page_text()
    {
        var reply = await Reveal(() => Path_(Stored), _ => { }, """{"planId":"plan-jamie","n":1,"item":2,"path":"C:\\Users\\jamie\\x"}""");
        Assert.Equal(-32602, reply["error"]!["code"]!.GetValue<int>());
        Line(ErrorSites.FilesRevealRefused, "files: refused shell.revealItem reason=invalid_params");
        AssertClean();
    }

    [Fact]
    public async Task An_unknown_item_and_a_stored_path_that_is_not_plain_are_logged_by_number_only()
    {
        var unknown = await Reveal(() => new JsonObject { ["error"] = new JsonObject { ["code"] = -32001, ["message"] = "Not found: plan-jamie" } }, _ => { });
        Assert.Equal("unknown", unknown["result"]!["status"]!.GetValue<string>());
        Line(ErrorSites.FilesRevealRefused, "files: shell.revealItem unknown n=1 item=2 reason=unknown_item code=-32001");

        var unc = await Reveal(() => Path_(@"\\jamie-pc\share\jamie taxes 2025.pdf"), _ => { });
        Assert.Equal("unknown", unc["result"]!["status"]!.GetValue<string>());
        Line(ErrorSites.FilesRevealRefused, "files: shell.revealItem unknown n=1 item=2 reason=not_plain_local");

        await Reveal(() => new JsonObject { ["result"] = new JsonObject() }, _ => { });
        Line(ErrorSites.FilesRevealRefused, "files: shell.revealItem unknown n=1 item=2 reason=no_path");
        AssertClean();
    }

    [Fact]
    public async Task A_File_Explorer_that_cannot_open_logs_the_type_and_Win32_error_only()
    {
        var reply = await Reveal(() => Path_(Stored), p => throw new System.ComponentModel.Win32Exception(5, $"Access to {p} is denied."));
        Assert.Equal("open_failed", reply["error"]!["data"]!["reason"]!.GetValue<string>());
        Line(ErrorSites.FilesRevealOpenFailed, "files: shell.revealItem open_failed n=1 item=2 reason=Win32Exception win32=5");
        AssertClean();
    }
}
