using System.Text.Json;
using System.Text.Json.Nodes;

namespace OptimizationTool.Transport;

/// <summary>
/// A host that refuses a client for a reason the client can act on answers the client's first request with a JSON-RPC
/// error (-32013, data.reason) and then closes, instead of closing without a word. Today only
/// <see cref="HostElevated"/>: S-5, an Optimus run as administrator refuses clients at normal integrity, and the MCP
/// bridge tells the AI client why. Nothing in the request is acted on; only its id is echoed. Never throws.
/// </summary>
public static class ConnectionRefusal
{
    /// <summary>The host runs elevated (Optimus started as administrator) and the client does not.</summary>
    public const string HostElevated = "host_elevated";

    /// <summary>The JSON-RPC error code of a refusal (the protocol's invalid_state).</summary>
    public const int Code = -32013;

    /// <summary>Reads one request (at most <paramref name="wait"/>), answers it with the refusal, and closes the stream.</summary>
    public static async Task AnswerAndCloseAsync(Stream stream, string reason, string message, TimeSpan wait)
    {
        try
        {
            using var cts = new CancellationTokenSource(wait);
            var frame = await Frame.ReadAsync(stream, cts.Token).ConfigureAwait(false);
            if (frame is not null)
            {
                await Frame.WriteAsync(stream, JsonSerializer.SerializeToUtf8Bytes(Reply(IdOf(frame), reason, message)), cts.Token).ConfigureAwait(false);
                await stream.FlushAsync(cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            try { await stream.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        }
    }

    internal static JsonObject Reply(JsonNode? id, string reason, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = Code, ["message"] = message, ["data"] = new JsonObject { ["reason"] = reason } },
    };

    /// <summary>The request's id when it is a number or a short string; else null.</summary>
    internal static JsonNode? IdOf(byte[] frame)
    {
        try
        {
            return JsonNode.Parse(frame)?["id"] is JsonValue v
                && ((v.TryGetValue<long>(out _)) || (v.TryGetValue<string>(out var s) && s.Length <= 64)) ? v.DeepClone() : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }
}
