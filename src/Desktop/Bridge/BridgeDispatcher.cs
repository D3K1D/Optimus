using System.Text.Json.Nodes;

namespace OptimizationTool.Desktop.Bridge;

/// <summary>The backend as the bridge sees it.</summary>
public interface IBackend
{
    /// <summary>Returns the raw JSON-RPC response (result or error). Throws <see cref="BackendUnavailableException"/> when there is no ready connection or it dropped mid-call.</summary>
    Task<JsonObject> CallAsync(string method, JsonObject? parameters, CancellationToken ct);
}

public sealed class BackendUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Turns one renderer message into the bridge message to post back (or null). Testable without WebView2.
/// </summary>
public sealed class BridgeDispatcher(BridgeRouter router, IBackend backend, AppLog log,
    SettingsLauncher? settings = null, ApiKeyRequest? apiKeys = null, PlanApproval? approvals = null,
    ClientConnector? clients = null, SettingsLauncher? links = null, ImageSave? images = null, Action? retryBackend = null,
    SourceOpener? sources = null, ProblemReporter? problems = null, ItemRevealer? reveals = null, SettingsLauncher? tools = null,
    Func<JsonObject>? setNewerDataAside = null, INativeConfirm? confirm = null, Func<bool>? newerDataRefused = null)
{
    public const int MaxInFlight = 64;
    private readonly SettingsLauncher _settings = settings ?? new SettingsLauncher();
    private readonly SettingsLauncher _links = links ?? SettingsLauncher.ForWebLinks();
    private readonly SettingsLauncher _tools = tools ?? SettingsLauncher.ForTools();
    private readonly SourceOpener _sources = sources ?? new SourceOpener();
    private readonly ProblemReporter _problems = problems ?? new ProblemReporter();
    private readonly ItemRevealer _reveals = reveals ?? new ItemRevealer();
    private int _inFlight;
    private int _confirmOpen; // S-33: 1 while a native Yes/No box is open; a second one is refused, never queued

    public async Task<string?> HandleAsync(string? json, string? source, bool isTopLevel, CancellationToken ct)
    {
        var decision = router.Evaluate(json, source, isTopLevel);
        switch (decision)
        {
            case BridgeDecision.Ignore ignore:
                log.Warn($"bridge: ignored message ({ignore.Reason})");
                return null;
            case BridgeDecision.Reply reply:
                log.Warn($"bridge: rejected message ({reply.Reason})");
                return reply.Json;
            case BridgeDecision.Shell shell when shell.Method == SettingsLauncher.Method:
                return _settings.Handle(shell.Id, shell.Params, log);
            case BridgeDecision.Shell shell when shell.Method == SettingsLauncher.UrlMethod:
                return _links.Handle(shell.Id, shell.Params, log);
            case BridgeDecision.Shell shell when shell.Method == SettingsLauncher.ToolMethod: // m9 §21 phase 6: a guide step's built-in tool
                return _tools.Handle(shell.Id, shell.Params, log);
            case BridgeDecision.Shell shell when shell.Method == ApiKeyRequest.Method:
                return apiKeys is null
                    ? BridgeMessages.Error(shell.Id, -32013, "Not available.", new JsonObject { ["reason"] = "unavailable" })
                    : await apiKeys.HandleAsync(shell.Id, shell.Params, backend, log, ct);
            case BridgeDecision.Shell shell when shell.Method == PlanApproval.Method:
                return approvals is null
                    ? BridgeMessages.Error(shell.Id, -32013, "Not available.", new JsonObject { ["reason"] = "unavailable" })
                    : await approvals.HandleAsync(shell.Id, shell.Params, backend, log, ct);
            case BridgeDecision.Shell shell when shell.Method == PlanApproval.RunAnywayMethod: // §21 review D4: only a native confirmation goes on
                return approvals is null
                    ? BridgeMessages.Error(shell.Id, -32013, "Not available.", new JsonObject { ["reason"] = "unavailable" })
                    : await approvals.HandleRunAnywayAsync(shell.Id, shell.Params, backend, log, ct);
            case BridgeDecision.Shell shell when shell.Method == ImageSave.Method:
                return images is null
                    ? BridgeMessages.Error(shell.Id, -32013, "Not available.", new JsonObject { ["reason"] = "unavailable" })
                    : await images.HandleAsync(shell.Id, shell.Params, log, ct);
            case BridgeDecision.Shell shell when ClientConnector.Methods.Contains(shell.Method):
                return clients is null
                    ? BridgeMessages.Error(shell.Id, -32013, "Not available.", new JsonObject { ["reason"] = "unavailable" })
                    : await clients.HandleAsync(shell.Method, shell.Id, shell.Params, log, ct, backend);
            case BridgeDecision.Shell shell when ProblemReporter.Methods.Contains(shell.Method):
                return _problems.Handle(shell.Method, shell.Id, shell.Params, log);
            case BridgeDecision.Shell shell when shell.Method == ItemRevealer.Method: // m9 §20.7: the path comes from the plan, never the page
                return await _reveals.HandleAsync(shell.Id, shell.Params, backend, log, ct);
            case BridgeDecision.Shell shell when shell.Method == SourceOpener.Method:
                return await _sources.HandleAsync(shell.Id, shell.Params, backend, log, ct);
            case BridgeDecision.Shell shell when shell.Method == Backend.BackendConnection.RetryMethod:
                return RetryBackend(shell);
            case BridgeDecision.Shell shell when shell.Method == Backend.BackendConnection.SetNewerDataAsideMethod:
                return await SetNewerDataAsideAsync(shell, ct);
            case BridgeDecision.Forward fwd when fwd.Method == ApprovePairingMethod: // S-10: Windows asks before an AI is connected
                return await ApprovePairingAsync(fwd, ct);
            case BridgeDecision.Forward fwd:
                return await ForwardAsync(fwd, ct);
            default:
                return null;
        }
    }

    /// <summary><c>shell.retryBackend {}</c> → <c>{retrying:true}</c>: the "Try again" on the startup screen (protocol-v1 §7).</summary>
    private string RetryBackend(BridgeDecision.Shell shell)
    {
        if (shell.Params is { Count: > 0 })
        {
            log.Warn("shell: refused shell.retryBackend (invalid params)");
            return BridgeMessages.Error(shell.Id, -32602, "Invalid params.", new JsonObject { ["field"] = "params" });
        }
        if (retryBackend is null)
            return BridgeMessages.Error(shell.Id, -32013, "Not available.", new JsonObject { ["reason"] = "unavailable" });
        log.Info("shell: backend retry requested by the page");
        retryBackend();
        return BridgeMessages.Result(shell.Id, new JsonObject { ["retrying"] = true });
    }

    /// <summary>
    /// <c>shell.setNewerDataAside {}</c> (F-6) → <c>{movedAside, reason?}</c>: the page calls it only after the user's explicit
    /// OK on the "newer data" screen. The shell checks that the refusal is in force and moves the set aside itself
    /// (<see cref="Backend.BackendConnection.SetNewerDataAside"/>); nothing is deleted.
    /// </summary>
    private async Task<string> SetNewerDataAsideAsync(BridgeDecision.Shell shell, CancellationToken ct)
    {
        if (shell.Params is { Count: > 0 })
        {
            log.Warn("shell: refused shell.setNewerDataAside (invalid params)");
            return BridgeMessages.Error(shell.Id, -32602, "Invalid params.", new JsonObject { ["field"] = "params" });
        }
        if (setNewerDataAside is null || confirm is null)
            return BridgeMessages.Error(shell.Id, -32013, "Not available.", new JsonObject { ["reason"] = "unavailable" });
        // S-33: the box shows only while the newer-data refusal is in force, so the page can't open it out of context.
        if (newerDataRefused?.Invoke() != true)
        {
            log.Warn("shell: refused shell.setNewerDataAside (no newer-data refusal in force)");
            return BridgeMessages.Result(shell.Id, new JsonObject { ["movedAside"] = false, ["reason"] = "not_newer_data" });
        }
        // S-10 (design v114): Windows' own Yes/No box replaces the page's confirm, so a forged click can't move the data.
        var yes = await ConfirmOnceAsync(confirm, NativeConfirmText.StartFresh, ct);
        if (yes is null) return ConfirmOpen(shell.Id, "shell.setNewerDataAside");
        if (yes != true)
        {
            log.Info("shell: moving the newer data set aside was declined at the Windows confirm");
            return BridgeMessages.Result(shell.Id, new JsonObject { ["movedAside"] = false, ["reason"] = "declined" });
        }
        log.Info("shell: the page asked to move the newer data set aside");
        return BridgeMessages.Result(shell.Id, setNewerDataAside());
    }

    /// <summary>The renderer's pairing approval (m3-agent §4), forwarded only after Windows' own confirm.</summary>
    public const string ApprovePairingMethod = "agent.approvePairing";

    /// <summary>
    /// S-10 (design v114): <c>agent.approvePairing {pairingId, approve:true}</c> goes on only after Windows' Yes/No box names
    /// the AI and the code it shows (both read from the host's own <c>provider.list</c>, never from the page). S-33: a No
    /// denies the pairing (forwarded as <c>approve:false</c>, so the host answers <c>status:"denied"</c>). A denial
    /// (approve false) or malformed params go straight to the host, which decides them. A pairing that is no longer waiting
    /// is refused as <c>not_pending</c>; a call while a native box is already open is refused as <c>confirm_open</c>.
    /// </summary>
    private async Task<string> ApprovePairingAsync(BridgeDecision.Forward fwd, CancellationToken ct)
    {
        if (fwd.Params?["approve"] is not JsonValue av || !av.TryGetValue<bool>(out var approve) || !approve
            || fwd.Params["pairingId"] is not JsonValue pv || !pv.TryGetValue<string>(out var pairingId))
            return await ForwardAsync(fwd, ct);
        if (confirm is null)
            return BridgeMessages.Error(fwd.Id, -32013, "Not available.", new JsonObject { ["reason"] = "unavailable" });
        JsonObject response;
        try { response = await backend.CallAsync("provider.list", null, ct); }
        catch (BackendUnavailableException) { return BridgeMessages.Unavailable(fwd.Id); }
        var entry = (response["result"]?["providers"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(p =>
            p["pairingId"] is JsonValue id && id.TryGetValue<string>(out var s) && s == pairingId
            && p["status"] is JsonValue st && st.TryGetValue<string>(out var status) && status == "pending");
        var code = entry?["code"] is JsonValue cv && cv.TryGetValue<string>(out var c) && c.Length == 4 && c.All(char.IsAsciiDigit) ? c : null;
        var label = entry?["label"] is JsonValue lv && lv.TryGetValue<string>(out var l) ? Plain(l) : null;
        if (code is null || string.IsNullOrEmpty(label))
        {
            log.Warn("shell: refused agent.approvePairing (the pairing is not waiting)");
            return BridgeMessages.Error(fwd.Id, -32013, "The pairing is not pending.", new JsonObject { ["reason"] = "not_pending" });
        }
        var yes = await ConfirmOnceAsync(confirm, NativeConfirmText.Pairing(label, code), ct);
        if (yes is null) return ConfirmOpen(fwd.Id, ApprovePairingMethod);
        if (yes != true)
        {
            log.Info("shell: pairing was not confirmed at the Windows confirm; denying it");
            return await ForwardAsync(fwd with { Params = new JsonObject { ["pairingId"] = pairingId, ["approve"] = false } }, ct);
        }
        return await ForwardAsync(fwd, ct);

        // The label as shown in a message box: one line, no control characters, at most 40 characters.
        static string Plain(string s)
        {
            var t = new string([.. s.Where(ch => !char.IsControl(ch))]).Trim();
            return t.Length > 40 ? t[..40].TrimEnd() : t;
        }
    }

    /// <summary>S-33: shows one native Yes/No box at a time. Null when another box is already open (nothing shown).</summary>
    private async Task<bool?> ConfirmOnceAsync(INativeConfirm box, string text, CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _confirmOpen, 1, 0) != 0) return null;
        try { return await box.ConfirmAsync(text, ct); }
        finally { Volatile.Write(ref _confirmOpen, 0); }
    }

    private string ConfirmOpen(JsonNode id, string method)
    {
        log.Warn($"shell: refused {method} (a Windows confirm is already open)");
        return BridgeMessages.Error(id, -32013, "A confirm is already open.", new JsonObject { ["reason"] = "confirm_open" });
    }

    private async Task<string> ForwardAsync(BridgeDecision.Forward fwd, CancellationToken ct)
    {
        if (Interlocked.Increment(ref _inFlight) > MaxInFlight)
        {
            Interlocked.Decrement(ref _inFlight);
            log.Warn($"bridge: too many calls in flight, refused {fwd.Method}");
            return BridgeMessages.Unavailable(fwd.Id);
        }
        try
        {
            var response = await backend.CallAsync(fwd.Method, fwd.Params, ct);
            return BridgeMessages.FromResponse(fwd.Id, response);
        }
        catch (BackendUnavailableException)
        {
            log.Info($"bridge: {fwd.Method} id={fwd.Id.ToJsonString()} failed, backend unavailable (retryable)");
            return BridgeMessages.Unavailable(fwd.Id);
        }
        catch (OperationCanceledException)
        {
            return BridgeMessages.Unavailable(fwd.Id);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }
}
