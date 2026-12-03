using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace OptimizationTool.Desktop.Bridge;

/// <summary>
/// Shell-handled <c>shell.revealItem {planId, n, item}</c> (contracts/m9-ai-powers.md §20.7 "Show in File Explorer"). The page
/// names only the plan, the step (a single change is step 1) and the item number; the shell asks the host for the path
/// stored in that plan through the shell-only <c>files.revealPath</c> (never callable by the renderer), checks it is a plain
/// local path, and opens File Explorer with the item selected (or its folder when the item is no longer there). A path from
/// the page is never accepted. Result: <c>{status: "opened" | "unknown"}</c>; bad params are -32602.
/// </summary>
public sealed class ItemRevealer(Action<string>? reveal = null, Func<long>? nowTicks = null)
{
    public const string Method = "shell.revealItem";
    public const string HostMethod = "files.revealPath";
    public static readonly TimeSpan MinInterval = TimeSpan.FromMilliseconds(500);

    private readonly Action<string> _reveal = reveal ?? RevealWithExplorer;
    private readonly Func<long> _nowTicks = nowTicks ?? Stopwatch.GetTimestamp;
    private readonly Lock _lock = new();
    private long _last = long.MinValue;

    public async Task<string> HandleAsync(JsonNode id, JsonObject? parameters, IBackend backend, AppLog log, CancellationToken ct)
    {
        if (parameters is null || parameters.Count != 3 || Str(parameters["planId"]) is not { Length: > 0 and <= 64 } planId
            || Int(parameters["n"]) is not { } n || n is < 1 or > 6 || Int(parameters["item"]) is not { } item || item is < 1 or > 20)
        {
            log.Warn($"files: refused {Method} reason=invalid_params", ErrorSites.FilesRevealRefused);
            return BridgeMessages.Error(id, -32602, "Invalid params.", new JsonObject { ["field"] = "params" });
        }

        JsonObject response;
        try { response = await backend.CallAsync(HostMethod, new JsonObject { ["planId"] = planId, ["n"] = n, ["item"] = item }, ct); }
        catch (BackendUnavailableException) { return BridgeMessages.Unavailable(id); }
        catch (OperationCanceledException) { return BridgeMessages.Unavailable(id); }

        var stored = response["error"] is null ? Str(response["result"]?["path"]) : null;
        if (stored is null || !PlainLocalPath(stored))
        {
            // Never the path itself (nor the page's planId): whether the host knew the item, its error code, or that the path was refused.
            var reason = response["error"] is not null ? $"unknown_item code={(Int(response["error"]?["code"]) is { } code ? code.ToString(System.Globalization.CultureInfo.InvariantCulture) : "none")}"
                : stored is null ? "no_path" : "not_plain_local";
            log.Warn($"files: {Method} unknown n={n} item={item} reason={reason}", ErrorSites.FilesRevealRefused);
            return BridgeMessages.Result(id, new JsonObject { ["status"] = "unknown" });
        }

        lock (_lock)
        {
            var now = _nowTicks();
            if (_last != long.MinValue && now - _last < MinInterval.TotalSeconds * Stopwatch.Frequency)
                return BridgeMessages.Error(id, -32013, "Too many requests.", new JsonObject { ["reason"] = "rate_limited" });
            _last = now;
        }
        try { _reveal(stored); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // The HRESULT of SHParseDisplayName / SHOpenFolderAndSelectItems rides on the exception (never its message, which may name the item).
            var win32 = ex is System.ComponentModel.Win32Exception w ? $" win32={w.NativeErrorCode}" : $" hr=0x{ex.HResult:X8}";
            log.Warn($"files: {Method} open_failed n={n} item={item} reason={ex.GetType().Name}{win32}", ErrorSites.FilesRevealOpenFailed);
            return BridgeMessages.Error(id, -32013, "Could not open.", new JsonObject { ["reason"] = "open_failed" });
        }
        return BridgeMessages.Result(id, new JsonObject { ["status"] = "opened" });
    }

    /// <summary>"X:\…" with no quote, control character, device or UNC prefix, and no "." or ".." part.</summary>
    internal static bool PlainLocalPath(string p) =>
        p.Length is > 3 and < 260 && char.IsAsciiLetter(p[0]) && p[1] == ':' && p[2] == '\\'
        && !p.Any(c => char.IsControl(c) || c is '"' or '/' or '*' or '?' or '<' or '>' or '|')
        && p[3..].Split('\\').All(s => s.Length > 0 && s != "." && s != "..");

    /// <summary>
    /// SHOpenFolderAndSelectItems (second-delivery answers E1-11: unlike explorer /select it reuses an open File Explorer
    /// window, and no command line is built): the item selected in its folder when it is there; otherwise the folder it was in,
    /// selected in its own parent (the item was moved or put back). On its own STA thread, as the shell expects. Throws
    /// <see cref="InvalidOperationException"/> when the shell can't open it.
    /// </summary>
    internal static void RevealWithExplorer(string path)
    {
        var target = Path.Exists(path) ? path : Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(target)) throw new InvalidOperationException("Nothing to show.");
        var hr = unchecked((int)0x80004005);
        var thread = new Thread(() => hr = OpenAndSelect(target)) { IsBackground = true, Name = "reveal-item" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (hr < 0) throw new InvalidOperationException($"The shell could not show it (0x{hr:x8}).") { HResult = hr };
    }

    private static int OpenAndSelect(string path)
    {
        var hr = SHParseDisplayName(path, 0, out var pidl, 0, out _);
        if (hr < 0) return hr;
        try { return SHOpenFolderAndSelectItems(pidl, 0, 0, 0); } // no child list: the item is selected in its parent folder
        finally { Marshal.FreeCoTaskMem(pidl); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, nint bindContext, out nint pidl, uint attributesIn, out uint attributesOut);

    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(nint folder, uint count, nint children, uint flags);

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    private static int? Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;
}
