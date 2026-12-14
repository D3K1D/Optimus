using System.Globalization;
using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OptimizationTool.Desktop.Bridge;

/// <summary>What the shell does with one renderer message.</summary>
public abstract record BridgeDecision
{
    /// <summary>Drop silently (wrong sender). Nothing is posted back.</summary>
    public sealed record Ignore(string Reason) : BridgeDecision;

    /// <summary>Post this bridge message straight back (validation error).</summary>
    public sealed record Reply(string Json, string Reason) : BridgeDecision;

    /// <summary>Forward to the backend and relay the response under the renderer's id.</summary>
    public sealed record Forward(JsonNode Id, string Method, JsonObject? Params) : BridgeDecision;

    /// <summary>Handle inside the shell (never forwarded), e.g. shell.openSettings.</summary>
    public sealed record Shell(JsonNode Id, string Method, JsonObject? Params) : BridgeDecision;
}

/// <summary>
/// Validates renderer → shell messages (contracts/protocol-v1.md §7). Pure: no WebView2, no pipe.
/// </summary>
public sealed class BridgeRouter
{
    public const string AppHost = "app.optimizationtool.invalid";
    public const string AppOrigin = "https://app.optimizationtool.invalid/";
    public const string StartUrl = AppOrigin + "index.html";
    public const int MaxMessageBytes = 256 * 1024;
    /// <summary>Only shell.saveImage may exceed <see cref="MaxMessageBytes"/>: a ≤ 4 MB PNG as base64 plus the envelope.</summary>
    public const int MaxImageMessageBytes = 6 * 1024 * 1024;
    public const int MaxMethodLength = 64;

    /// <summary>Desktop allowlist (§6, plus events.read from §5). session.hello is shell-only.</summary>
    public static readonly FrozenSet<string> DesktopMethods = new[]
    {
        "onboarding.get", "onboarding.save",
        "inventory.start", "inventory.get", "inventory.cancel",
        "starter.list",
        "scan.start", "scan.get", "scan.cancel",
        "report.get", "report.list", "evidence.get",
        "followup.get", "followup.respond", "followup.front",
        // UI review E/P: the snoozed list and un-snooze.
        "followup.snoozed", "followup.unsnooze",
        "events.read",
        // v1.1 (§9)
        "finding.get", "finding.setDisposition", "finding.clearDisposition",
        "scan.skipCollector", "report.compare",
        // v1.2 (m3-agent.md §4). provider.setKey and provider.setClient (m5) are shell-only (sent by ApiKeyRequest / ClientConnector); agent.pair, agent.pairStatus, tool.call are agent-only.
        "provider.list", "provider.connect", "provider.disconnect",
        "agent.start", "agent.get", "agent.active", "agent.ask", "agent.stop", "agent.cancel", "agent.approvePairing",
        // m9 §21 phase 1: Stop on a running free command (the command trail).
        "agent.stopCommand",
        "review.preview", "review.submit", "review.export", "review.import",
        // v1.3 (m4-actions.md §4). action.challenge and action.approve are shell-only (sent by PlanApproval).
        "action.catalog", "action.preview", "action.get", "action.decline", "action.undo",
        "operation.get", "operation.list", "manual.recheck",
        // v1.5 (m6-benchmark.md §2).
        "bench.capabilities", "bench.start", "bench.get", "bench.cancel", "bench.list", "bench.evidence",
        // m9 §1.2 and §2 (contracts/m9-ai-powers.md §8).
        "ai.getPermissions", "ai.setPermissions", "guide.get", "operation.stop", "operation.recheck",
        // m9 §21.3 "Run it anyway": operation.continue is shell-only since §21 review D4 (the page asks with shell.runAnyway).
        // m9 §6. research.source is shell-only (sent by SourceOpener); the page opens a source with shell.openSource.
        "research.get", "research.start", "research.cancel",
        // m9 §17.3 "Fix for me".
        "action.narrow", "fix.dismiss", "checks.approve", "checks.decline", "checks.list",
        // m9 §20.7 the folder tree on storage cards (read-only).
        "storage.tree",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Renderer-callable methods the shell handles itself (§9). Never forwarded to the backend.</summary>
    public static readonly FrozenSet<string> ShellMethods = new[] { SettingsLauncher.Method, SettingsLauncher.UrlMethod, SettingsLauncher.ToolMethod, ApiKeyRequest.Method, PlanApproval.Method, PlanApproval.RunAnywayMethod, ImageSave.Method,
        ClientConnector.StatusMethod, ClientConnector.RegisterMethod, ClientConnector.UnregisterMethod, ClientConnector.InstallMethod, ClientConnector.OpenMethod, ClientConnector.SignInMethod,
        Backend.BackendConnection.RetryMethod, Backend.BackendConnection.SetNewerDataAsideMethod, SourceOpener.Method, ItemRevealer.Method,
        ProblemReporter.ReportMethod, ProblemReporter.OpenIssueMethod, ProblemReporter.CrashStatusMethod, ProblemReporter.CrashDismissMethod }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly JsonDocumentOptions ParseOptions = new() { MaxDepth = 64 };

    /// <summary>True when <paramref name="uri"/> belongs to exactly https://app.optimizationtool.invalid (default port, no user info).</summary>
    public static bool IsAppOrigin(string? uri)
    {
        if (string.IsNullOrEmpty(uri) || !Uri.TryCreate(uri, UriKind.Absolute, out var u)) return false;
        return u.Scheme == Uri.UriSchemeHttps
            && string.Equals(u.IdnHost, AppHost, StringComparison.Ordinal)
            && u.IsDefaultPort
            && u.UserInfo.Length == 0;
    }

    public BridgeDecision Evaluate(string? json, string? source, bool isTopLevel)
    {
        if (!isTopLevel) return new BridgeDecision.Ignore("frame");
        if (!IsAppOrigin(source)) return new BridgeDecision.Ignore("origin");
        if (json is null) return Invalid(null, "json", "Empty message.");

        // chars >= bytes for UTF-16 → UTF-8 in the worst case direction we care about, so test cheaply first.
        // A large message is parsed only if it can be a shell.saveImage call, and then only that method is accepted.
        var large = json.Length > MaxMessageBytes || Encoding.UTF8.GetByteCount(json) > MaxMessageBytes;
        if (large && (json.Length > MaxImageMessageBytes || Encoding.UTF8.GetByteCount(json) > MaxImageMessageBytes
                      || !json.Contains("\"" + ImageSave.Method + "\"", StringComparison.Ordinal)))
            return Invalid(null, "size", "Message too large.");

        JsonNode? root;
        try { root = JsonNode.Parse(json, documentOptions: ParseOptions); }
        catch (JsonException) { return Invalid(null, "json", "Message is not valid JSON."); }

        if (root is not JsonObject msg) return Invalid(null, "json", "Message must be a JSON object.");

        JsonNode? id = null;
        if (msg["id"] is JsonValue idValue && idValue.GetValueKind() == JsonValueKind.Number)
            id = idValue.DeepClone();

        if (msg["type"] is not JsonValue typeValue || !typeValue.TryGetValue<string>(out var type) || type != "rpc")
            return Invalid(id, "type", "Unsupported message type.");
        if (id is null) return Invalid(null, "id", "Missing numeric id.");

        if (msg["method"] is not JsonValue methodValue || !methodValue.TryGetValue<string>(out var method)
            || method.Length == 0 || method.Length > MaxMethodLength)
            return Invalid(id, "method", "Missing method.");
        if (large && method != ImageSave.Method) return Invalid(null, "size", "Message too large.");

        var isShell = ShellMethods.Contains(method);
        if (!isShell && !DesktopMethods.Contains(method))
            return new BridgeDecision.Reply(
                BridgeMessages.Error(id, -32012, "Method not allowed.",
                    new JsonObject { ["method"] = method, ["clientKind"] = "desktop" }),
                "method_not_allowed");

        JsonObject? parameters = null;
        if (msg.TryGetPropertyValue("params", out var p) && p is not null)
        {
            if (p is not JsonObject po) return Invalid(id, "params", "params must be an object.");
            parameters = (JsonObject)po.DeepClone();
        }

        return isShell
            ? new BridgeDecision.Shell(id, method, parameters)
            : new BridgeDecision.Forward(id, method, parameters);
    }

    private static BridgeDecision.Reply Invalid(JsonNode? id, string field, string message) =>
        new(BridgeMessages.Error(id, -32600, message, new JsonObject { ["field"] = field }), "invalid:" + field);
}

/// <summary>Builders for shell → renderer messages (§7).</summary>
public static class BridgeMessages
{
    public static string Result(JsonNode id, JsonNode? result) =>
        new JsonObject { ["type"] = "rpc.result", ["id"] = id.DeepClone(), ["result"] = result?.DeepClone() }.ToJsonString();

    public static string Error(JsonNode? id, int code, string message, JsonNode? data = null)
    {
        var error = new JsonObject { ["code"] = code, ["message"] = message };
        if (data is not null) error["data"] = data.DeepClone();
        return new JsonObject { ["type"] = "rpc.error", ["id"] = id?.DeepClone(), ["error"] = error }.ToJsonString();
    }

    /// <summary>Maps a raw JSON-RPC response from the backend onto the renderer's id. Only code/message/data are relayed.</summary>
    public static string FromResponse(JsonNode id, JsonObject response)
    {
        if (response["error"] is JsonObject err)
        {
            var code = err["code"] is JsonValue c && c.TryGetValue<int>(out var ci) ? ci : -32603;
            var message = err["message"] is JsonValue m && m.TryGetValue<string>(out var ms) ? ms : "Backend error.";
            return Error(id, code, message, err["data"]);
        }
        return Result(id, response["result"]);
    }

    public static string Unavailable(JsonNode id) =>
        Error(id, -32000, "Backend unavailable.", new JsonObject { ["retryable"] = true });

    public static string Event(JsonNode? notifyParams) =>
        new JsonObject { ["type"] = "event", ["event"] = notifyParams?.DeepClone() }.ToJsonString();

    /// <summary>
    /// The backend's state for the page, with Windows' language (m9 §20.7): <c>windows {language, format}</c>, the display language
    /// (CurrentUICulture) and the regional format the user picked (CurrentCulture), as language tags; the page writes dates,
    /// counts and sizes in <c>format</c>. A tag Windows doesn't name (the invariant culture) is left out. With a
    /// <paramref name="reason"/> (only beside detail "needs_update"), also <c>reason {code, fileVersion, appVersion}</c>: why the
    /// host refused to start (<see cref="OptimizationTool.Desktop.Backend.BackendConnection.StartupReason"/>).
    /// </summary>
    public static string Backend(string state, JsonNode? detail, JsonObject? reason = null) =>
        Backend(state, detail, CultureInfo.CurrentUICulture, CultureInfo.CurrentCulture, reason);

    internal static string Backend(string state, JsonNode? detail, CultureInfo display, CultureInfo format, JsonObject? reason = null)
    {
        var windows = new JsonObject();
        if (display.Name.Length > 0) windows["language"] = display.Name;
        if (format.Name.Length > 0) windows["format"] = format.Name;
        var message = new JsonObject { ["type"] = "backend", ["state"] = state, ["detail"] = detail?.DeepClone(), ["windows"] = windows };
        if (reason is not null && detail is JsonValue d && d.TryGetValue<string>(out var code) && code == "needs_update")
            message["reason"] = reason.DeepClone();
        return message.ToJsonString();
    }
}
