using System.Collections.Frozen;
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace OptimizationTool.Desktop.Bridge;

/// <summary>
/// Shell-handled <c>shell.openSettings {uri}</c> (protocol-v1.md §9). Opens only the reviewed catalog in
/// contracts/m2-collectors.md §5, by exact case-sensitive match, through the system handler. Never forwarded.
/// </summary>
public sealed class SettingsLauncher
{
    public const string Method = "shell.openSettings";

    /// <summary>
    /// The reviewed pages: exactly the URIs of <see cref="Transport.SettingsPages"/>, the one table the host also sends each
    /// page's English path from (design v59), so the shell's allowlist and the paths can't drift apart.
    /// </summary>
    public static readonly FrozenSet<string> Catalog = Transport.SettingsPages.All.Select(p => p.Uri).ToFrozenSet(StringComparer.Ordinal);

    public const string UrlMethod = "shell.openUrl";

    /// <summary>contracts/onboarding.md: the only web pages the shell opens (exact, case-sensitive).</summary>
    public static readonly FrozenSet<string> WebLinks = new[]
    {
        "https://claude.com/claude-code",
        "https://chatgpt.com/",
        "https://claude.com/download",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// m9 §21.11 item 12 (phase 6): <c>shell.openTool {tool}</c> opens one built-in Windows tool a guide step names, by its id
    /// in <see cref="Transport.GuidePlaces"/> (exact, case-sensitive); the program is the one in the real system folder.
    /// </summary>
    public const string ToolMethod = "shell.openTool";

    /// <summary>The tool ids <c>shell.openTool</c> accepts.</summary>
    public static readonly FrozenSet<string> ToolIds = Transport.GuidePlaces.Tools.Select(t => t.Id).ToFrozenSet(StringComparer.Ordinal);

    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(1);

    private readonly Action<string> _open;
    private readonly Func<long> _nowTicks;
    private readonly Lock _lock = new();
    private long _lastOpenTicks = long.MinValue;
    private readonly string _method;
    private readonly string _param;
    private readonly FrozenSet<string> _allowed;

    /// <param name="open">Opens a catalog URI; defaults to the system handler.</param>
    /// <param name="nowTicks">Monotonic clock in <see cref="Stopwatch"/> ticks; for tests.</param>
    public SettingsLauncher(Action<string>? open = null, Func<long>? nowTicks = null)
        : this(Method, "uri", Catalog, open, nowTicks) { }

    /// <summary><c>shell.openUrl {url}</c>: the same exact-match, rate-limited launcher for the onboarding web links.</summary>
    public static SettingsLauncher ForWebLinks(Action<string>? open = null, Func<long>? nowTicks = null) =>
        new(UrlMethod, "url", WebLinks, open, nowTicks);

    /// <summary><c>shell.openTool {tool}</c>: the same exact-match, rate-limited launcher for the guide's built-in tools.</summary>
    public static SettingsLauncher ForTools(Action<string>? open = null, Func<long>? nowTicks = null) =>
        new(ToolMethod, "tool", ToolIds, open ?? OpenTool, nowTicks);

    private SettingsLauncher(string method, string param, FrozenSet<string> allowed, Action<string>? open, Func<long>? nowTicks)
    {
        _method = method;
        _param = param;
        _allowed = allowed;
        _open = open ?? OpenWithSystem;
        _nowTicks = nowTicks ?? Stopwatch.GetTimestamp;
    }

    /// <summary>Returns the bridge reply for this call.</summary>
    public string Handle(JsonNode id, JsonObject? parameters, AppLog log)
    {
        // Exactly {<param>:"<allowed entry>"}: no extra fields, no normalization.
        if (parameters is null || parameters.Count != 1
            || parameters[_param] is not JsonValue v || !v.TryGetValue<string>(out var uri) || !_allowed.Contains(uri))
        {
            log.Warn($"shell: refused {_method} (not allowed)");
            return BridgeMessages.Error(id, -32602, "Invalid params.", new JsonObject { ["field"] = _param });
        }

        lock (_lock)
        {
            var now = _nowTicks();
            if (_lastOpenTicks != long.MinValue && now - _lastOpenTicks < MinInterval.TotalSeconds * Stopwatch.Frequency)
            {
                log.Warn($"shell: {_method} rate limited");
                return BridgeMessages.Error(id, -32013, "Too many requests.", new JsonObject { ["reason"] = "rate_limited" });
            }
            _lastOpenTicks = now;
        }

        try
        {
            _open(uri);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            log.Warn($"shell: could not open {uri} ({ex.GetType().Name})");
            return BridgeMessages.Error(id, -32013, "Could not open.", new JsonObject { ["reason"] = "open_failed" });
        }
        log.Info($"shell: opened {uri}");
        return BridgeMessages.Result(id, new JsonObject { ["opened"] = true });
    }

    // Only ever called with an allowlisted entry (fixed ms-settings:/windowsdefender: URIs or the five https links), or by
    // SourceOpener with a research source URL it has just re-validated (https, public host).
    internal static void OpenWithSystem(string uri) =>
        Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true })?.Dispose();

    /// <summary>
    /// Only ever called with an allowlisted tool id: its program by full path in the real system folder (never PATH or the
    /// working folder) with its one fixed argument. The caller logs the open and a failure.
    /// </summary>
    internal static void OpenTool(string id)
    {
        var tool = Transport.GuidePlaces.Tool(id) ?? throw new InvalidOperationException("Not a guide tool.");
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, tool.Program)) { UseShellExecute = false, WorkingDirectory = Environment.SystemDirectory };
        if (tool.Argument is not null) info.ArgumentList.Add(tool.Argument);
        Process.Start(info)?.Dispose();
    }
}
