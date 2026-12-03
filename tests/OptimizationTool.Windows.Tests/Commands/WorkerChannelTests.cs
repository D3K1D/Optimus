using System.Text;
using System.Text.Json.Nodes;
using OptimizationTool.Windows.Commands;

namespace OptimizationTool.Windows.Tests.Commands;

/// <summary>The worker's framing: base64 JSON lines, this session's nonce, anything in the payload survives, bad frames fail closed.</summary>
public sealed class WorkerChannelTests
{
    private const string Nonce = "0123456789abcdef0123456789abcdef";

    private static string Frame(string nonce, JsonNode json) => nonce + " " + Convert.ToBase64String(Encoding.UTF8.GetBytes(json.ToJsonString())) + "\n";

    private static WorkerChannel Reading(string text, out MemoryStream input)
    {
        input = new MemoryStream();
        return new WorkerChannel(input, new MemoryStream(Encoding.ASCII.GetBytes(text)), Nonce);
    }

    [Fact]
    public async Task Frames_round_trip_whatever_the_output_holds()
    {
        var nasty = "line one\nline two\r\n\"quoted\" \\ back\0slash \u001b[31m ESC ‮ bidi é中\U0001F600 " + Nonce + " a nonce inside";
        var text = Frame(Nonce, new JsonObject { ["t"] = "line", ["s"] = nasty });
        var channel = Reading(text, out _);
        var frame = await channel.ReadAsync(CancellationToken.None);
        Assert.NotNull(frame);
        Assert.Equal(nasty, (string?)frame["s"]);
        Assert.Null(await channel.ReadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Lines_without_this_sessions_nonce_are_skipped()
    {
        var text = "WARNING: something the console printed\n"
                   + Frame("ffffffffffffffffffffffffffffffff", new JsonObject { ["t"] = "line", ["s"] = "forged" })
                   + Nonce + "\n" // the nonce alone, no space
                   + "\n"
                   + Frame(Nonce, new JsonObject { ["t"] = "end" }).Replace("\n", "\r\n", StringComparison.Ordinal);
        var channel = Reading(text, out _);
        var frame = await channel.ReadAsync(CancellationToken.None);
        Assert.Equal("end", (string?)frame!["t"]);
    }

    [Fact]
    public async Task A_frame_with_the_nonce_but_bad_base64_or_json_fails_closed()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => Reading(Nonce + " !!!not base64!!!\n", out _).ReadAsync(CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => Reading(Nonce + " " + Convert.ToBase64String("{not json"u8.ToArray()) + "\n", out _).ReadAsync(CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => Reading(Nonce + " " + Convert.ToBase64String("[1,2]"u8.ToArray()) + "\n", out _).ReadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task An_endless_line_is_refused_rather_than_buffered()
    {
        var huge = new MemoryStream(new byte[WorkerChannel.MaxLine + 10]); // no line end
        var channel = new WorkerChannel(new MemoryStream(), huge, Nonce);
        await Assert.ThrowsAsync<InvalidDataException>(() => channel.ReadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Requests_are_one_ascii_line_of_base64_json()
    {
        var input = new MemoryStream();
        var channel = new WorkerChannel(input, new MemoryStream(), Nonce);
        await channel.SendAsync(new JsonObject { ["op"] = "parse", ["text"] = "Get-Date\n# é \"x\"" }, CancellationToken.None);
        var written = Encoding.ASCII.GetString(input.ToArray());
        Assert.EndsWith("\n", written, StringComparison.Ordinal);
        Assert.Single(written.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.All(written, c => Assert.True(c < 128));
        var json = JsonNode.Parse(Convert.FromBase64String(written.TrimEnd('\n')))!;
        Assert.Equal("Get-Date\n# é \"x\"", (string?)json["text"]);
    }

    [Fact]
    public void Nonces_are_random_and_hex()
    {
        var a = WorkerChannel.NewNonce();
        var b = WorkerChannel.NewNonce();
        Assert.NotEqual(a, b);
        Assert.Matches("^[0-9a-f]{32}$", a);
    }
}
