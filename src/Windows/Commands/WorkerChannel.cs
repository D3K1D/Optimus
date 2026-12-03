using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OptimizationTool.Windows.Commands;

/// <summary>
/// The worker's framing (<see cref="WorkerBootstrap"/>): one ASCII line per message. Host → worker: base64 of UTF-8 JSON.
/// Worker → host: <c>&lt;nonce&gt; &lt;base64 of UTF-8 JSON&gt;</c>. Robust to output containing anything: payloads are base64,
/// a line without this session's nonce is skipped, an over-long line or bad base64/JSON ends the session (fail closed).
/// </summary>
internal sealed class WorkerChannel(Stream input, Stream output, string nonce)
{
    /// <summary>The longest frame line the host accepts (a full parse or a big run request is far below this).</summary>
    public const int MaxLine = 64 * 1024 * 1024;

    private readonly byte[] _prefix = Encoding.ASCII.GetBytes(nonce + " ");
    private readonly byte[] _buffer = new byte[64 * 1024];
    private readonly MemoryStream _line = new();
    private int _start;
    private int _end;

    public string Nonce { get; } = nonce;

    /// <summary>A new random nonce (hex, 32 characters).</summary>
    public static string NewNonce() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    /// <summary>Writes one raw ASCII line (the bootstrap and the nonce lines).</summary>
    public async Task WriteLineAsync(string ascii, CancellationToken ct)
    {
        var bytes = Encoding.ASCII.GetBytes(ascii + "\n");
        await input.WriteAsync(bytes, ct).ConfigureAwait(false);
        await input.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Encodes one request.</summary>
    public static string Encode(JsonNode request) => Convert.ToBase64String(Encoding.UTF8.GetBytes(request.ToJsonString()));

    public Task SendAsync(JsonNode request, CancellationToken ct) => WriteLineAsync(Encode(request), ct);

    /// <summary>The next frame from this session, or null at end of stream. Throws <see cref="InvalidDataException"/> on a bad frame.</summary>
    public async Task<JsonObject?> ReadAsync(CancellationToken ct)
    {
        while (true)
        {
            var line = await ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null) return null;
            var frame = Decode(line);
            if (frame is not null) return frame;
        }
    }

    /// <summary>A frame line → its JSON; null when the line is not this session's (no nonce prefix).</summary>
    internal JsonObject? Decode(byte[] line)
    {
        if (line.Length < _prefix.Length || !line.AsSpan(0, _prefix.Length).SequenceEqual(_prefix)) return null;
        try
        {
            var payload = Convert.FromBase64String(Encoding.ASCII.GetString(line, _prefix.Length, line.Length - _prefix.Length));
            return JsonNode.Parse(payload) as JsonObject ?? throw new InvalidDataException("A frame is not a JSON object.");
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
        {
            throw new InvalidDataException("A frame could not be read.", ex);
        }
    }

    /// <summary>One line without its CR/LF; null at end of stream.</summary>
    private async Task<byte[]?> ReadLineAsync(CancellationToken ct)
    {
        _line.SetLength(0);
        while (true)
        {
            if (_start == _end)
            {
                _start = 0;
                _end = await output.ReadAsync(_buffer, ct).ConfigureAwait(false);
                if (_end == 0) return _line.Length > 0 ? Finish() : null;
            }
            var i = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
            if (i < 0)
            {
                Append(_start, _end - _start);
                _start = _end;
                continue;
            }
            Append(_start, i - _start);
            _start = i + 1;
            return Finish();
        }

        void Append(int offset, int count)
        {
            if (_line.Length + count > MaxLine) throw new InvalidDataException("A frame is too long.");
            _line.Write(_buffer, offset, count);
        }

        byte[] Finish()
        {
            var bytes = _line.ToArray();
            return bytes.Length > 0 && bytes[^1] == (byte)'\r' ? bytes[..^1] : bytes;
        }
    }
}
