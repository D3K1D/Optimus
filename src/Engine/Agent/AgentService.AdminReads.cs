using System.Globalization;
using System.Text.Json.Nodes;
using OptimizationTool.Engine.Actions;
using OptimizationTool.Engine.Commands;

namespace OptimizationTool.Engine.Agent;

// m9 §21.11 item 6 (contracts/m9-ai-powers.md §17.2, §21.2): administrator read requests. run_command answers a read-only
// command that needs administrator rights with reason needs_admin; the AI then asks with run_command {admin:[{command,
// why}]}. The host expands placeholders and classifies each command as run_command does, keeps only read-only ones that
// need administrator rights (the rest are refused per item with their code), and puts them in the turn's administrator
// checks request (the same request, approval, helper and continuation as §17.2's checks; one Windows prompt). The two
// compiled checks that §6 gives a command form for are entries of this path (Commands.AdminReads.Entries). Results come
// back RAW from the helper and go through run_command's output filter: the one filtered text goes to the trail (admin
// items) and to the AI (get_operation). They count as free commands of the ask and against the command output budget.
public sealed partial class AgentService
{
    /// <summary>Why an item of an administrator read request was not taken (besides run_command's own codes).</summary>
    public const string NotAdminReason = "not_admin", DuplicateReason = "duplicate";

    private sealed record AdminItem(int N, string Command, string Why);

    /// <summary>run_command {admin:[{command, why}]} (m9 §21.11 item 6).</summary>
    private async Task<JsonObject> AdminReadCallAsync(string taskId, string invocationId, JsonObject? rawArgs, string origin, string? turnId, CancellationToken ct)
    {
        const string tool = Diagnostics.RunCommand;
        var commandId = "cmd-" + Ids.RandomHex();
        JsonObject WithId(JsonObject r)
        {
            r["commandId"] = commandId;
            return r;
        }

        // Phase 1: the task, the arguments, the permissions (commands and administrator rights) and the per-ask limit.
        JsonObject? early = null;
        var stopAsk = false;
        var allowed = 0;
        var prepared = _store.Write(db =>
        {
            var task = LoadLive(db, taskId);
            if (InactiveCode(task) is { } inactive)
            {
                ToolEvent(db, taskId, invocationId, turnId, tool, [], "error", 0, [], origin);
                early = ToolError(inactive, $"The task is {task.Text("status")}.");
                return null;
            }
            var grant = GrantOf(task);
            var (args, error) = Diagnostics.Validate(tool, rawArgs, grant);
            if (args is null)
            {
                Touch(task);
                SaveTask(db, task);
                ToolEvent(db, taskId, invocationId, turnId, tool, [], "denied", 0, [], origin);
                early = ToolError("invalid_arguments", error!);
                return null;
            }
            Prepared? Refuse(string code, string message)
            {
                ToolEvent(db, taskId, invocationId, turnId, tool, args, "denied", 0, [], origin);
                early = ToolError(code, message);
                return null;
            }
            // grant.admin is checked here, at request time, and again before the helper starts (CheckRecheck).
            if (CommandPermission(grant) is { } refused) return Refuse("not_allowed", refused);
            if (!AdminChecksAvailable) return Refuse(ActionService.AdminUnavailable, AdminUnavailableMessage);
            if (!grant.Admin) return Refuse(ActionService.AdminNotAllowed, ActionService.AdminNotAllowedMessage);
            // m9 §21.11 item 8: each item is one of the ask's 40 free commands (refused ones too, so a loop ends).
            var ask = turnId ?? PairedAsk;
            var used = task["freeCommands"] is JsonObject fc && fc["turnId"]?.GetValue<string>() == ask && fc["count"] is JsonValue cv && cv.TryGetValue<int>(out var n) ? n : 0;
            if (used >= MaxCommandsPerAsk)
            {
                ToolEvent(db, taskId, invocationId, turnId, tool, args, "error", 0, [], origin);
                early = ToolError(TooManyCommands, turnId is null ? CommandWords.TooManyInTask : CommandWords.TooManyInAsk);
                stopAsk = turnId is not null;
                return null;
            }
            var items = (JsonArray)args["admin"]!;
            allowed = Math.Min(items.Count, MaxCommandsPerAsk - used);
            task["freeCommands"] = new JsonObject { ["turnId"] = ask, ["count"] = used + allowed };
            Touch(task);
            SaveTask(db, task);
            ToolEvent(db, taskId, invocationId, turnId, tool, args, "running", 0, [], origin);
            return new Prepared(task, grant, args);
        });
        if (stopAsk) StopAsk(taskId, TooManyCommands);
        if (prepared is null) return WithId(early!);

        var requested = ((JsonArray)prepared.Args["admin"]!).Select((x, i) => new AdminItem(i + 1, x!.Text("command"), x!.Text("why"))).ToList();
        var outcome = new SortedDictionary<int, JsonObject>();
        foreach (var item in requested.Skip(allowed))
            outcome[item.N] = AdminRefusal(item.N, null, TooManyCommands, turnId is null ? CommandWords.TooManyInTask : CommandWords.TooManyInAsk);

        // Phase 2: each command expanded, parsed by the task's worker and classified (one at a time, as run_command).
        var session = SessionOf(taskId);
        var map = MapOf(session);
        var kept = new List<AdminItem>();
        var clock = DeadlineOf(taskId);
        clock?.Pause();
        try
        {
            await session.One.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            clock?.Resume();
            return WithId(Finish(taskId, invocationId, turnId, tool, prepared.Args, origin, ToolError("cancelled", "The call was cancelled.")));
        }
        try
        {
            bool ended;
            lock (_gate) ended = session.Ended;
            if (ended || _store.Read(db => LoadTask(db, taskId).Text("status")) != "active")
            {
                EndCommands(taskId);
                return WithId(Finish(taskId, invocationId, turnId, tool, prepared.Args, origin, ToolError("revoked", "The task ended.")));
            }
            var worker = StartWorker(session, taskId);
            if (worker is null)
                return WithId(Finish(taskId, invocationId, turnId, tool, prepared.Args, origin, ToolError("unavailable", CommandWords.Unavailable)));
            foreach (var item in requested.Take(allowed))
            {
                var (text, refusal) = await ClassifyAdminAsync(worker, item, session, map, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                    return WithId(Finish(taskId, invocationId, turnId, tool, prepared.Args, origin, ToolError("cancelled", "The call was cancelled.")));
                if (refusal is null && kept.Any(k => k.Command == text)) refusal = AdminRefusal(item.N, null, DuplicateReason, CommandWords.Duplicate);
                if (refusal is not null) outcome[item.N] = refusal;
                else kept.Add(item with { Command = text! });
            }
        }
        finally
        {
            session.One.Release();
            clock?.Resume();
        }

        // Phase 3: the task and the grant again, then the kept commands join the turn's open request (or start one).
        return WithId(_store.Write(db =>
        {
            var task = LoadLive(db, taskId);
            if (InactiveCode(task) is { } inactive)
            {
                ToolEvent(db, taskId, invocationId, turnId, tool, prepared.Args, "error", 0, [], origin);
                return ToolError(inactive, $"The task is {task.Text("status")}.");
            }
            var grant = GrantOf(task);
            if (CommandPermission(grant) is { } refused || !grant.Admin || !AdminChecksAvailable)
            {
                ToolEvent(db, taskId, invocationId, turnId, tool, prepared.Args, "denied", 0, [], origin);
                return !AdminChecksAvailable ? ToolError(ActionService.AdminUnavailable, AdminUnavailableMessage)
                    : !grant.Admin ? ToolError(ActionService.AdminNotAllowed, ActionService.AdminNotAllowedMessage)
                    : ToolError("not_allowed", CommandWords.NotAllowed);
            }
            if (kept.Count > 0)
            {
                ExpireDueChecks(db);
                foreach (var (n, operationId, trailId, state) in JoinRequest(db, task, turnId, [.. kept]))
                    outcome[n] = new JsonObject { ["n"] = n, ["state"] = state, ["operationId"] = operationId, ["commandId"] = trailId };
                Touch(task);
                SaveTask(db, task);
            }
            var body = new JsonObject
            {
                ["status"] = kept.Count > 0 ? "awaiting_user" : "not_run",
                ["items"] = new JsonArray([.. outcome.Values]),
            };
            if (kept.Count > 0)
                body["next"] = turnId is null
                    ? "The user approves administrator reads in Optimus, then Windows asks. Poll get_operation with each operationId."
                    : "The user approves administrator reads in Optimus, then Windows asks. End this answer: Optimus sends you the results when they end.";
            return Release(db, task, grant, invocationId, turnId, tool, prepared.Args, origin, body, "");
        }));
    }

    /// <summary>
    /// One item: placeholders back to real values, forbidden characters, the worker's parse, the statement cap and the
    /// classifier. Returns the real text to keep, or the item's refusal (run_command's codes; a read-only command that needs
    /// no administrator rights is <see cref="NotAdminReason"/>).
    /// </summary>
    private async Task<(string? Text, JsonObject? Refusal)> ClassifyAdminAsync(ICommandWorker worker, AdminItem item, CommandSession session, PlaceholderMap map, CancellationToken ct)
    {
        JsonObject Refused(JsonObject notRun)
        {
            notRun["n"] = item.N;
            return notRun;
        }
        string text;
        try { text = CommandOutputFilter.Instance.Expand(item.Command, map); }
        catch (PlaceholderExpansionException e) { return (null, Refused(NotRun(null, e.Code, null, map))); }
        if (CommandClassifier.ForbiddenCharacter(text) is { } bad)
            return (null, Refused(NotRun(CommandVerdict.Blocked, CommandReasons.ForbiddenCharacter, "U+" + bad.ToString("X4", CultureInfo.InvariantCulture), map)));
        var parse = await ParseAsync(worker, text, session, ct).ConfigureAwait(false);
        if (parse.Ast is { } ast && ast.Statements.Count > CommandClassifier.MaxStatements)
            return (null, Refused(NotRun(CommandVerdict.Change, CommandReasons.TooManyStatements, ast.Statements.Count.ToString(CultureInfo.InvariantCulture), map)));
        var verdict = Classifier.Classify(text, parse, new ClassifyContext(CommandManifest.Default, worker.Offered, Now));
        if (verdict.Verdict != CommandVerdict.ReadOnly || verdict.Spec is null)
            return (null, Refused(NotRun(verdict.Verdict, verdict.Reason ?? CommandReasons.Internal, verdict.Detail, map)));
        if (!verdict.NeedsAdmin) return (null, AdminRefusal(item.N, CommandVerdict.ReadOnly, NotAdminReason, CommandWords.NotAdmin));
        return (text, null);
    }

    private static JsonObject AdminRefusal(int n, CommandVerdict? verdict, string reason, string message)
    {
        var body = new JsonObject { ["n"] = n, ["state"] = "not_run" };
        if (verdict == CommandVerdict.ReadOnly) body["classification"] = "readOnly";
        body["reason"] = reason;
        body["message"] = message;
        return body;
    }

    /// <summary>
    /// The kept commands join this turn's open request when they all fit (a paired window: the task's open request),
    /// otherwise they start a new one; each is one operation and one admin_read_items row. Returns (n, operationId, trailId).
    /// </summary>
    private List<(int N, string OperationId, string TrailId, string State)> JoinRequest(Db db, JsonObject task, string? turnId, List<AdminItem> kept)
    {
        var taskId = task.Text("taskId");
        // The same command already waiting or running in this task is that operation, uncharged (one item per command text:
        // the helper refuses a request that lists a command twice).
        var made = new List<(int, string, string, string)>();
        var existing = TaskRequests(db, taskId, "awaiting_user", "running").SelectMany(q => Ops(db, q.RequestId)).Where(o => o.IsCommand).ToList();
        foreach (var item in kept.ToList())
            if (existing.FirstOrDefault(o => o.Command == item.Command) is { } same)
            {
                made.Add((item.N, same.OperationId, same.TrailId!, same.Status));
                kept.Remove(item);
            }
        if (kept.Count == 0) return made;
        var open = TaskRequests(db, taskId, "awaiting_user");
        var join = open.LastOrDefault(q => !q.Frozen && (turnId is null || q.TurnId == turnId)
            && Ops(db, q.RequestId).Count + kept.Count <= AdminChecks.MaxChecksPerRequest);
        CheckRequest request;
        if (join is not null)
        {
            db.Exec("UPDATE check_requests SET revision = revision + 1 WHERE request_id = $r", ("$r", join.RequestId));
            request = join with { Revision = join.Revision + 1 };
        }
        else request = NewRequest(db, taskId, turnId);
        foreach (var item in kept)
        {
            var (operationId, trailId) = AddCommandOp(db, request, AdminReads.CommandId, item.Command, item.Why);
            made.Add((item.N, operationId, trailId, "awaiting_user"));
        }
        EmitChecks(db, request);
        return made;
    }

    /// <summary>A new request for this turn (and its fix attempt), as run_diagnostic starts one.</summary>
    private CheckRequest NewRequest(Db db, string taskId, string? turnId)
    {
        var attempt = FixAttempts.OfTurn(db, turnId) is { } a && a.TaskId == taskId ? a : null;
        var request = new CheckRequest("chk-" + Ids.RandomHex(), taskId, turnId, attempt?.Id, attempt?.CardId, 1, "awaiting_user", null, false,
            db.Now(), Time.Format(Now() + CheckRequestWait));
        db.Exec($"INSERT INTO check_requests ({RequestColumns}) VALUES ($r, $t, $turn, $a, $c, 1, 'awaiting_user', NULL, 0, $n, $e)",
            ("$r", request.RequestId), ("$t", taskId), ("$turn", turnId), ("$a", request.AttemptId), ("$c", request.CardId), ("$n", request.CreatedAt), ("$e", request.ExpiresAt));
        return request;
    }

    /// <summary>One command item of a request: its operation (check_id "command" or the entry's id) and its exact text and why.</summary>
    private static (string OperationId, string TrailId) AddCommandOp(Db db, CheckRequest request, string checkId, string command, string why)
    {
        var operationId = "op-" + Ids.RandomHex();
        var trailId = "cmd-" + Ids.RandomHex();
        var n = Ops(db, request.RequestId).Count + 1;
        db.Exec("""
            INSERT INTO agent_operations (operation_id, task_id, status, created_at, request_id, check_id, n, check_window)
            VALUES ($o, $t, 'awaiting_user', $c, $r, $id, $n, NULL)
            """, ("$o", operationId), ("$t", request.TaskId), ("$c", db.Now()), ("$r", request.RequestId), ("$id", checkId), ("$n", n));
        db.Exec("INSERT INTO admin_read_items (operation_id, command, why, trail_id) VALUES ($o, $c, $w, $i)",
            ("$o", operationId), ("$c", command), ("$w", why), ("$i", trailId));
        return (operationId, trailId);
    }

    // ---------------------------------------------------------------- the trail's admin items

    /// <summary>A command item's trail item (design v99 CommandTrail, <c>admin: true</c>): the exact command as run, the filtered output.</summary>
    private static JsonObject AdminTrailItem(CheckOp op, string? turnId, string state, string output, int? exitCode, string at) => new()
    {
        ["id"] = op.TrailId, ["turnId"] = turnId, ["command"] = op.Command, ["why"] = op.Why, ["state"] = state, ["output"] = output,
        ["admin"] = true, ["exitCode"] = exitCode, ["at"] = at,
    };

    /// <summary>The helper said it started reading (after its own window's Run): the command items go live on the trail.</summary>
    private void StartAdminTrail(string requestId) => _store.Write(db =>
    {
        if (LoadRequest(db, requestId) is not { State: "running" } q) return;
        foreach (var op in Ops(db, requestId).Where(o => o.IsCommand && o.Status == "running"))
        {
            var item = AdminTrailItem(op, q.TurnId, CommandRunning, "", null, Time.Format(Now()));
            db.Exec("INSERT OR IGNORE INTO agent_commands (command_id, task_id, body) VALUES ($c, $t, $b)", ("$c", op.TrailId), ("$t", q.TaskId), ("$b", Json.Write(item)));
            db.AppendEvent(Stream(q.TaskId), CommandEvent, item);
        }
    });

    /// <summary>A command item's trail item ends (only one that went live and is still running).</summary>
    private static void FinishAdminTrail(Db db, string taskId, CheckOp op, string state, string output, int? exitCode)
    {
        if (!op.IsCommand) return;
        var body = db.Query("SELECT body FROM agent_commands WHERE command_id = $c AND task_id = $t", r => Json.Parse(r.GetString(0)) as JsonObject,
            ("$c", op.TrailId), ("$t", taskId)).FirstOrDefault();
        if (body is null || body.Text("state") != CommandRunning) return;
        body["state"] = state;
        body["output"] = output;
        body["exitCode"] = exitCode;
        db.Exec("UPDATE agent_commands SET body = $b WHERE command_id = $c", ("$b", Json.Write(body)), ("$c", op.TrailId));
        db.AppendEvent(Stream(taskId), CommandEvent, (JsonObject)body.DeepClone());
    }

    /// <summary>The trail ids of this task's command items the helper is running now (they read as running, not stopped).</summary>
    private static HashSet<string> RunningAdminTrail(Db db, string taskId) =>
        [.. db.Query("""
            SELECT i.trail_id FROM admin_read_items i JOIN agent_operations o ON o.operation_id = i.operation_id
            WHERE o.task_id = $t AND o.status = 'running'
            """, r => r.GetString(0), ("$t", taskId))];

    // ---------------------------------------------------------------- intake

    /// <summary>
    /// A command item's ok result: the RAW output through run_command's filter (names to placeholders, secrets and
    /// neighbours' addresses masked, capped to fit one result); the one filtered text goes to the trail and to the AI.
    /// The raw text is never stored.
    /// </summary>
    private static JsonObject CommandIntake(Db db, CheckRequest q, CheckOp op, JsonObject item, PlaceholderMap map, Grant grant)
    {
        var raw = item.Text("output");
        var filtered = FilterFor(raw, map, grant);
        var run = item.Text("run");
        int? exitCode = item["exitCode"] is JsonValue ev && ev.TryGetValue<int>(out var e) ? e : null;
        var state = run switch
        {
            "done" when exitCode is null or 0 => CommandDone,
            "stopped" => CommandStopped,
            _ => CommandFailed,
        };
        FinishAdminTrail(db, q.TaskId, op, state, filtered.Text, exitCode);
        var meta = new JsonObject
        {
            ["kind"] = "command", ["diagnosticId"] = op.CheckId, ["state"] = state, ["exitCode"] = exitCode, ["output"] = filtered.Text,
            ["omittedLines"] = filtered.OmittedLines, ["masked"] = filtered.MaskedSecrets,
            ["truncated"] = filtered.Truncated || item["truncated"]?.GetValue<bool>() == true,
        };
        var code = run switch { "timed_out" => "timed_out", "not_started" => "not_started", _ => item["code"]?.GetValue<string>() };
        if (code is not null) meta["code"] = SafeCode(code, "other");
        return meta;
    }

    /// <summary>get_operation for a command item: its state; complete → the filtered output, within the task's command output budget.</summary>
    private JsonObject CommandOperationView(Db db, string taskId, CheckOp op)
    {
        var view = new JsonObject { ["operationId"] = op.OperationId, ["status"] = op.Status, ["diagnosticId"] = op.CheckId, ["kind"] = "command" };
        if (op.Status == "complete" && op.Result is { } meta)
        {
            var result = new JsonObject();
            foreach (var key in new[] { "state", "exitCode", "output", "omittedLines", "masked", "truncated", "code" })
                if (meta.ContainsKey(key)) result[key] = meta[key]?.DeepClone();
            view["result"] = WithinCommandBudget(LoadTask(db, taskId), result);
        }
        else if (op.Result?["code"] is JsonValue code) view["code"] = code.DeepClone();
        return view;
    }

    /// <summary>The task's name map for filtering a command item's output (its command session's, or a fresh one).</summary>
    private PlaceholderMap CommandMap(string taskId)
    {
        CommandSession? session;
        lock (_gate) _commandSessions.TryGetValue(taskId, out session);
        return session is null ? BuildMap() : MapOf(session);
    }
}
