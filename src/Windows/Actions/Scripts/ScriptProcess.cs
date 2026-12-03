using System.Text;

namespace OptimizationTool.Windows.Actions.Scripts;

/// <summary>
/// Shared pieces of a PowerShell child process (command steps, the locked worker): its environment block, the encoding it
/// writes to a pipe and the bounded draining of its output streams.
/// </summary>
internal static class ScriptProcess
{
    /// <summary>A Unicode environment block: NAME=value pairs sorted by name, each NUL-ended, a final NUL.</summary>
    internal static string Block(IReadOnlyDictionary<string, string> environment)
    {
        var sb = new StringBuilder();
        foreach (var (name, value) in environment.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            if (name.Length > 0 && !name.Contains('=') && !name.Contains('\0') && !value.Contains('\0'))
                sb.Append(name).Append('=').Append(value).Append('\0');
        return sb.Append('\0').ToString();
    }

    /// <summary>The console encoding a child writes to a pipe (the OEM code page), else UTF-8.</summary>
    internal static Encoding OutputEncoding()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding((int)ScriptNative.GetOEMCP());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return new UTF8Encoding(false); }
    }

    /// <summary>
    /// Drains one stream continuously into lines (CR dropped, at most <paramref name="maxLine"/> characters each; a longer
    /// line is split), so a chatty or hostile script can neither block on a full pipe nor grow one line without bound.
    /// </summary>
    internal static async Task DrainAsync(Stream stream, Encoding encoding, Action<string> onLine, int maxLine = 4096)
    {
        var decoder = encoding.GetDecoder();
        var bytes = new byte[4096];
        var chars = new char[encoding.GetMaxCharCount(bytes.Length)];
        var line = new StringBuilder();
        try
        {
            int read;
            while ((read = await stream.ReadAsync(bytes).ConfigureAwait(false)) > 0)
            {
                var n = decoder.GetChars(bytes, 0, read, chars, 0);
                for (var i = 0; i < n; i++)
                {
                    var c = chars[i];
                    if (c == '\n') { onLine(line.ToString()); line.Clear(); continue; }
                    if (c == '\r') continue;
                    line.Append(c);
                    if (line.Length >= maxLine) { onLine(line.ToString()); line.Clear(); }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        if (line.Length > 0) onLine(line.ToString());
    }
}
