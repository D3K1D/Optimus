using System.Globalization;
using System.Text.Json.Nodes;
using OptimizationTool.Engine.Commands;
using OptimizationTool.Transport.Logging;

namespace OptimizationTool.Engine.Agent;

// m9 §21 phase 1 (contracts/m9-ai-powers.md §21.11 items 1, 2, 3, 7, 8, 11): run_command {command, why}, the command trail
// and the runaway limits. Per call: the permission, the limits, the placeholders expanded (before parse, show and hash),
// forbidden characters and the statement cap, the parse by the task's worker, the classifier, then only a read-only verdict
// runs, exactly from its spec. The raw output never leaves the host: the one filtered text goes to the trail and to the AI.
public sealed partial class AgentService
{
    /// <summary>The trail's event on the task stream: one free command's item, each time its state changes.</summary>
    public const string CommandEvent = "agent.command";

    /// <summary>m9 §21.11 item 8: free commands per ask (a paired window, which has no ask, counts per task).</summary>
    public const int MaxCommandsPerAsk = 40;

    /// <summary>m9 §21.11 item 8: one command's time limit; the long reads of the research note get 120 s.</summary>
    public static readonly TimeSpan CommandTimeout = AdminReads.CommandTimeout, LongCommandTimeout = AdminReads.LongCommandTimeout;

    /// <summary>The host's own backstop after the worker's time limit, and the parse's limit (fail closed on either).</summary>
    internal static readonly TimeSpan CommandGrace = TimeSpan.FromSeconds(5), CommandParseTimeout = TimeSpan.FromSeconds(20);

    /// <summary>The raw output a worker may hand back for one command (it is filtered and capped before anyone sees it).</summary>
    public const int MaxRawCommandBytes = 1 << 20;

    /// <summary>
    /// m9 §21 follow-up: what run_command results may send the AI per task, apart from the other tools' totalBytes. When it
    /// is used up, a command still runs and its trail item shows the output, but the AI gets <see cref="OutputBudgetUsed"/>.
    /// </summary>
    public const int MaxCommandOutputBytes = 256 * 1024;

    /// <summary>The result code (in <c>code</c>, with <c>message</c>) of a command whose output no longer fits the budget.</summary>
    public const string OutputBudgetUsed = "output_budget_used";

    /// <summary>The task field that counts the bytes run_command results sent the AI (absent until the first one).</summary>
    internal const string CommandBytesField = "commandBytes";

    /// <summary>The trail items agent.get returns (the newest).</summary>
    public const int MaxTrailItems = 200;

    /// <summary>The trail item states (design v99 CommandTrail).</summary>
    public const string CommandRunning = "running", CommandDone = "done", CommandFailed = "failed", CommandStopped = "stopped";

    /// <summary>The <c>freeCommands.turnId</c> of a paired window's calls (no ask): they count per task.</summary>
    private const string PairedAsk = "";

    private static readonly CommandClassifier Classifier = new();

    /// <summary>One task's command state: its worker (started on the first command), its name map, and the running command.</summary>
    private sealed class CommandSession
    {
        public readonly SemaphoreSlim One = new(1, 1); // one command at a time per task
        public readonly CancellationTokenSource Life = new(); // cancelled when the task ends
        public bool Started; // the factory was asked (under One)
        public ICommandWorker? Worker;
        public PlaceholderMap? Map;
        public bool Ended; // under _gate
        public string? RunningId; // under _gate
        public CancellationTokenSource? RunningStop; // under _gate
    }

    private readonly Dictionary<string, CommandSession> _commandSessions = [];

    private ICommandWorkerFactory CommandWorkers => _options.CommandWorkers ?? UnavailableCommandWorkerFactory.Instance;

    // ---------------------------------------------------------------- run_command

    private async Task<JsonObject> RunCommandAsync(string taskId, string invocationId, JsonObject? rawArgs, string origin, string? turnId, CancellationToken ct)
    {
        // m9 §21.11 item 6: an administrator read request {admin:[{command, why}]} goes its own way (AgentService.AdminReads.cs).
        if (rawArgs?["admin"] is not null) return await AdminReadCallAsync(taskId, invocationId, rawArgs, origin, turnId, ct).ConfigureAwait(false);
        const string tool = Diagnostics.RunCommand;
        var commandId = "cmd-" + Ids.RandomHex();
        JsonObject WithId(JsonObject r)
        {
            r["commandId"] = commandId; // m9 §21 (design v100 sources): every run_command result has an id
            return r;
        }

        // Phase 1: the task, the arguments, the permission and the per-ask limit, in one transaction.
        JsonObject? early = null;
        var stopAsk = false;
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
            if (CommandPermission(grant) is { } refused)
            {
                ToolEvent(db, taskId, invocationId, turnId, tool, args, "denied", 0, [], origin);
                early = ToolError("not_allowed", refused);
                return null;
            }
            // m9 §21.11 item 8: 40 free commands per ask; every valid call counts (refused verdicts too), so a loop ends.
            var ask = turnId ?? PairedAsk;
            var used = task["freeCommands"] is JsonObject fc && fc["turnId"]?.GetValue<string>() == ask && fc["count"] is JsonValue cv && cv.TryGetValue<int>(out var n) ? n : 0;
            if (used >= MaxCommandsPerAsk)
            {
                // Runaway protection: per ask in-app or headless; per task in a paired window (no ask).
                AppLog.Current.Warn($"command: task {taskId} refused reason={TooManyCommands} scope={(turnId is null ? "paired_window" : "ask")} used={used}", ErrorSites.CommandAskStopped);
                ToolEvent(db, taskId, invocationId, turnId, tool, args, "error", 0, [], origin);
                early = ToolError(TooManyCommands, turnId is null ? CommandWords.TooManyInTask : CommandWords.TooManyInAsk);
                stopAsk = turnId is not null;
                return null;
            }
            task["freeCommands"] = new JsonObject { ["turnId"] = ask, ["count"] = used + 1 };
            Touch(task);
            SaveTask(db, task);
            ToolEvent(db, taskId, invocationId, turnId, tool, args, "running", 0, [], origin);
            return new Prepared(task, grant, args);
        });
        if (stopAsk) StopAsk(taskId, TooManyCommands);
        if (prepared is null) return WithId(early!);

        var command = prepared.Args.Text("command");
        var why = prepared.Args.Text("why");
        var session = SessionOf(taskId);
        var map = MapOf(session);

        // 3. Placeholders back to real values, before the text is parsed, shown or hashed (design v99: commands shown as run).
        string text;
        try { text = CommandOutputFilter.Instance.Expand(command, map); }
        catch (PlaceholderExpansionException e)
        {
            return WithId(ReleaseCommand(taskId, invocationId, turnId, prepared.Args, origin, NotRun(null, e.Code, null, map)));
        }

        // 4. Control and format characters (tab, CR and LF aside) are refused before anything parses the text.
        if (CommandClassifier.ForbiddenCharacter(text) is { } bad)
            return WithId(ReleaseCommand(taskId, invocationId, turnId, prepared.Args, origin,
                NotRun(CommandVerdict.Blocked, CommandReasons.ForbiddenCharacter, "U+" + bad.ToString("X4", CultureInfo.InvariantCulture), map)));

        JsonObject body;
        var clock = DeadlineOf(taskId); // m9 §21 follow-up: a headless run's deadline stops while a command waits, parses and runs
        clock?.Pause();
        try
        {
            await session.One.WaitAsync(ct).ConfigureAwait(false); // one at a time per task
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
            if (worker is null) // fail closed: nothing can be classified or run on this PC
                return WithId(Finish(taskId, invocationId, turnId, tool, prepared.Args, origin, ToolError("unavailable", CommandWords.Unavailable)));

            // 5. The worker's real parser, then the classifier (the same code the helper runs).
            var parse = await ParseAsync(worker, text, session, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
                return WithId(Finish(taskId, invocationId, turnId, tool, prepared.Args, origin, ToolError("cancelled", "The call was cancelled.")));
            if (parse.Ast is { } ast && ast.Statements.Count > CommandClassifier.MaxStatements)
                return WithId(ReleaseCommand(taskId, invocationId, turnId, prepared.Args, origin,
                    NotRun(CommandVerdict.Change, CommandReasons.TooManyStatements, ast.Statements.Count.ToString(CultureInfo.InvariantCulture), map)));
            var verdict = Classifier.Classify(text, parse, new ClassifyContext(CommandManifest.Default, worker.Offered, Now));

            // 6. Only a read-only verdict that needs no administrator rights runs (phase 2 proposes changes; phase 3 admin reads).
            if (verdict.Verdict != CommandVerdict.ReadOnly || verdict.Spec is null)
                return WithId(ReleaseCommand(taskId, invocationId, turnId, prepared.Args, origin,
                    NotRun(verdict.Verdict, verdict.Reason ?? CommandReasons.Internal, verdict.Detail, map)));
            if (verdict.NeedsAdmin)
                return WithId(ReleaseCommand(taskId, invocationId, turnId, prepared.Args, origin, NotRun(CommandVerdict.ReadOnly, CommandWords.NeedsAdminReason, null, map)));

            body = await RunSpecAsync(taskId, commandId, turnId, text, why, worker, verdict.Spec, session, map, prepared.Grant, ct).ConfigureAwait(false);
        }
        finally
        {
            session.One.Release();
            clock?.Resume();
        }

        if (ct.IsCancellationRequested) // agent.cancel or the task's end: the trail says stopped; the ask ends
            return WithId(Finish(taskId, invocationId, turnId, tool, prepared.Args, origin, ToolError("cancelled", "The call was cancelled.")));
        return WithId(ReleaseCommand(taskId, invocationId, turnId, prepared.Args, origin, body));
    }

    /// <summary>m9 §21 phase 1: the permission run_command needs; null when allowed. Phase 2 swaps this for the <c>commands</c> model.</summary>
    private static string? CommandPermission(Grant grant) => Diagnostics.CommandsAllowed(grant) ? null : CommandWords.NotAllowed;

    /// <summary>The task's command state, made on first use.</summary>
    private CommandSession SessionOf(string taskId)
    {
        lock (_gate)
        {
            if (!_commandSessions.TryGetValue(taskId, out var s)) _commandSessions[taskId] = s = new CommandSession();
            return s;
        }
    }

    /// <summary>The worker, started lazily on the first command (under <see cref="CommandSession.One"/>); null = unavailable.</summary>
    private ICommandWorker? StartWorker(CommandSession session, string taskId)
    {
        if (!session.Started)
        {
            session.Started = true;
            try { session.Worker = CommandWorkers.Start(taskId); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                session.Worker = null; // a factory that throws is unavailable
                AppLog.Current.Warn($"command: task {taskId} worker unavailable reason=factory_threw ex={ex.GetType().Name}", ErrorSites.CommandWorkerUnavailable);
            }
        }
        return session.Worker;
    }

    /// <summary>
    /// The task's two-way name map (§21.11 item 3), built once: the user, PC and domain names, the profile folder, and this
    /// PC's own adapter hardware addresses (shown; every other device's is masked).
    /// </summary>
    private PlaceholderMap MapOf(CommandSession session)
    {
        lock (_gate) if (session.Map is { } built) return built;
        var map = BuildMap();
        lock (_gate) return session.Map ??= map;
    }

    /// <summary>A new name map from this PC's identity and own adapter addresses (empty when they can't be read).</summary>
    private PlaceholderMap BuildMap()
    {
        PlaceholderMap map;
        try
        {
            var (identity, domain) = _options.CommandIdentity?.Invoke() ?? (Engine.Actions.Scripts.ScrubIdentity.Current(), (string?)null);
            IEnumerable<string?> macs;
            try { macs = [.. _options.OwnMacs?.Invoke() ?? []]; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                macs = []; // no provable own address: every one masked
                AppLog.Current.Warn($"command: own adapter addresses unreadable (every address masked) ex={ex.GetType().Name}", ErrorSites.CommandIdentityUnreadable);
            }
            map = PlaceholderMap.FromIdentity(identity, domain, macs);
        }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException or System.Security.SecurityException)
        {
            AppLog.Current.Warn($"command: identity unreadable (empty name map) ex={ex.GetType().Name}", ErrorSites.CommandIdentityUnreadable);
            map = PlaceholderMap.Empty;
        }
        return map;
    }

    private static async Task<PsParse> ParseAsync(ICommandWorker worker, string text, CommandSession session, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, session.Life.Token);
        limit.CancelAfter(CommandParseTimeout);
        try
        {
            if (await worker.ParseAsync(text, limit.Token).ConfigureAwait(false) is { } parsed) return parsed;
            AppLog.Current.Warn("command: parse unavailable reason=no_parse", ErrorSites.CommandParseUnavailable);
            return PsParse.Unavailable;
        }
        catch (OperationCanceledException)
        {
            // fail closed: never read-only. The call's own cancel or the task's end is no fault.
            if (!ct.IsCancellationRequested && !session.Life.IsCancellationRequested)
                AppLog.Current.Warn($"command: parse unavailable reason=timeout limitMs={(long)CommandParseTimeout.TotalMilliseconds}", ErrorSites.CommandParseUnavailable);
            return PsParse.Unavailable;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Current.Warn($"command: parse unavailable reason=worker_threw ex={ex.GetType().Name}", ErrorSites.CommandParseUnavailable);
            return PsParse.Unavailable;
        }
    }

    /// <summary>
    /// Runs a read-only spec: the trail item goes live (running), the worker runs exactly the spec under its limits, and the
    /// raw output becomes the one filtered text the trail and the AI both get. Returns the AI's result body.
    /// </summary>
    private async Task<JsonObject> RunSpecAsync(string taskId, string commandId, string? turnId, string text, string why, ICommandWorker worker, CommandSpec spec,
        CommandSession session, PlaceholderMap map, Grant grant, CancellationToken ct)
    {
        var item = new JsonObject
        {
            ["id"] = commandId, ["turnId"] = turnId, ["command"] = text, ["why"] = why, ["state"] = CommandRunning, ["output"] = "",
            ["admin"] = false, ["exitCode"] = null, ["at"] = Time.Format(Now()),
        };
        _store.Write(db =>
        {
            db.Exec("INSERT INTO agent_commands (command_id, task_id, body) VALUES ($c, $t, $b)", ("$c", commandId), ("$t", taskId), ("$b", Json.Write(item)));
            db.AppendEvent(Stream(taskId), CommandEvent, (JsonObject)item.DeepClone());
        });

        var timeout = TimeoutFor(spec);
        using var stop = new CancellationTokenSource();
        using var run = CancellationTokenSource.CreateLinkedTokenSource(ct, stop.Token, session.Life.Token);
        run.CancelAfter(timeout + CommandGrace);
        lock (_gate)
        {
            session.RunningId = commandId;
            session.RunningStop = stop;
        }
        CommandRunResult result;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            result = await worker.RunAsync(spec, new CommandRunLimits(timeout, MaxRawCommandBytes), null, run.Token).ConfigureAwait(false)
                ?? new CommandRunResult(CommandRunState.Failed, null, "", false, "internal");
        }
        catch (OperationCanceledException)
        {
            var stopped = stop.IsCancellationRequested || ct.IsCancellationRequested || session.Life.IsCancellationRequested;
            // Not stopped: the host's own backstop fired (the worker did not end the run at its time limit).
            if (!stopped)
                AppLog.Current.Warn($"command: {commandId} timed out reason=backstop limitMs={(long)(timeout + CommandGrace).TotalMilliseconds}", ErrorSites.CommandTimedOut);
            result = new CommandRunResult(stopped ? CommandRunState.Stopped : CommandRunState.TimedOut, null, "", false, null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Current.Warn($"command: {commandId} failed reason=internal worker threw ex={ex.GetType().Name}", ErrorSites.CommandRunFailed);
            result = new CommandRunResult(CommandRunState.Failed, null, "", false, "internal"); // the worker broke: no output
        }
        finally
        {
            lock (_gate)
            {
                session.RunningId = null;
                session.RunningStop = null;
            }
        }

        // 7. The one filtered text (names to placeholders, secrets and neighbours' MACs masked), sized to fit one result.
        var filtered = FilterFor(result.Output ?? "", map, grant);
        var state = result.State switch
        {
            CommandRunState.Done when result.ExitCode is null or 0 => CommandDone,
            CommandRunState.Stopped => CommandStopped,
            _ => CommandFailed,
        };
        item["state"] = state;
        item["output"] = filtered.Text;
        item["exitCode"] = result.ExitCode;
        _store.Write(db =>
        {
            db.Exec("UPDATE agent_commands SET body = $b WHERE command_id = $c", ("$b", Json.Write(item)), ("$c", commandId));
            db.AppendEvent(Stream(taskId), CommandEvent, (JsonObject)item.DeepClone());
        });

        var body = new JsonObject
        {
            ["state"] = state, ["exitCode"] = result.ExitCode, ["output"] = filtered.Text, ["omittedLines"] = filtered.OmittedLines,
            ["masked"] = filtered.MaskedSecrets, ["truncated"] = filtered.Truncated || result.Truncated,
        };
        var code = result.State switch
        {
            CommandRunState.TimedOut => "timed_out",
            CommandRunState.NotStarted => "not_started",
            _ => result.Code is { } c && c.Length <= 40 && c.All(ch => ch is >= 'a' and <= 'z' or '_') ? c : null,
        };
        if (code is not null) body["code"] = code;
        if (AppLog.Current.DevEnabled)
            AppLog.Current.Debug(string.Create(CultureInfo.InvariantCulture,
                $"command: {commandId} ended state={state} reason={code ?? "none"} exit={(result.ExitCode is { } x ? x.ToString(CultureInfo.InvariantCulture) : "none")} statements={spec.Statements.Count} chars={(result.Output ?? "").Length} truncated={(filtered.Truncated || result.Truncated ? "yes" : "no")} ms={(long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds}"));
        return body;
    }

    /// <summary>
    /// The filtered output with the default caps (16 KiB, 400 lines), or tighter ones when that would not fit the task's
    /// result size: the same text then goes to the trail and to the AI.
    /// </summary>
    private static FilteredOutput FilterFor(string raw, PlaceholderMap map, Grant grant)
    {
        var caps = OutputCaps.Default;
        var filtered = CommandOutputFilter.Instance.Filter(raw, map, caps);
        var room = grant.Limits.ResultBytes - 1024; // the rest of the result: its other fields and the untrusted marker
        for (var i = 0; i < 4; i++)
        {
            var size = Bytes(JsonValue.Create(filtered.Text));
            if (size <= room) break;
            var chars = (int)(caps.MaxChars * (double)room / size * 0.95);
            if (chars < caps.MaxLineChars + 64) break; // too small to hold anything: the result is refused as too large
            caps = caps with { MaxChars = chars };
            filtered = CommandOutputFilter.Instance.Filter(raw, map, caps);
        }
        return filtered;
    }

    /// <summary>The research note's long reads (Get-ComputerInfo, pathping, DISM /ScanHealth, powercfg /energy) get 120 s (shared with the helper).</summary>
    internal static TimeSpan TimeoutFor(CommandSpec spec) => AdminReads.TimeoutFor(spec);

    /// <summary>
    /// A command that did not run: the verdict, the reason code and a short message. <paramref name="detail"/> comes from the
    /// command (which now holds real values), so it goes through the same filter as output.
    /// </summary>
    private static JsonObject NotRun(CommandVerdict? verdict, string reason, string? detail, PlaceholderMap map)
    {
        var body = new JsonObject { ["state"] = "not_run" };
        // Not offered on this PC: no verdict at all (it is neither a change to plan nor a refusal of the command's meaning).
        if (reason == CommandReasons.NotOffered) verdict = null;
        if (verdict is { } v) body["classification"] = v switch { CommandVerdict.ReadOnly => "readOnly", CommandVerdict.Blocked => "blocked", _ => "change" };
        body["reason"] = reason;
        if (!string.IsNullOrEmpty(detail))
        {
            var clean = CommandOutputFilter.Instance.Filter(detail, map, new OutputCaps(256, 3, 128)).Text.ReplaceLineEndings(" ").Trim();
            if (clean.Length > 0) body["detail"] = clean;
        }
        body["message"] = CommandWords.NotRun(verdict, reason);
        // The classification and the reason code only: never the command, its detail (it names what the AI wrote) or a name.
        if (reason == CommandReasons.NotOffered) AppLog.Current.Info("command: not run reason=not_offered names=1");
        else AppLog.Current.Debug($"command: not run classification={body["classification"]?.GetValue<string>() ?? "none"} reason={SafeCode(reason, "other")}");
        return body;
    }

    /// <summary>Phase 3: the task again, the grant again, then the result through the usual cap, budget and record.</summary>
    private JsonObject ReleaseCommand(string taskId, string invocationId, string? turnId, JsonObject args, string origin, JsonObject body) => _store.Write(db =>
    {
        var task = LoadLive(db, taskId);
        if (InactiveCode(task) is { } inactive)
        {
            EndCommands(taskId); // a worker started in the race with the task's end goes now
            ToolEvent(db, taskId, invocationId, turnId, Diagnostics.RunCommand, args, "error", 0, [], origin);
            return ToolError(inactive, $"The task is {task.Text("status")}.");
        }
        var grant = GrantOf(task);
        if (GrantRefusal(db, taskId, grant, Diagnostics.RunCommand, args) is { } refused)
        {
            ToolEvent(db, taskId, invocationId, turnId, Diagnostics.RunCommand, args, "denied", 0, [], origin);
            return ToolError("not_allowed", refused);
        }
        return Release(db, task, grant, invocationId, turnId, Diagnostics.RunCommand, args, origin, WithinCommandBudget(task, body), "");
    });

    /// <summary>The bytes run_command results sent the AI in this task (its own budget, <see cref="MaxCommandOutputBytes"/>).</summary>
    internal static long CommandBytesUsed(JsonObject task) => task[CommandBytesField] is JsonValue v && v.TryGetValue<long>(out var n) ? n : 0;

    /// <summary>
    /// The body as the AI gets it: unchanged while it fits what is left of the task's command output budget; otherwise the
    /// output is left out and <see cref="OutputBudgetUsed"/> says why (the trail item already holds the output).
    /// </summary>
    private static JsonObject WithinCommandBudget(JsonObject task, JsonObject body)
    {
        if (body["output"] is null || CommandBytesUsed(task) + Bytes(body) <= MaxCommandOutputBytes) return body;
        AppLog.Current.Info($"command: task {task.Text("taskId")} output not sent reason={OutputBudgetUsed} used={CommandBytesUsed(task)} size={Bytes(body)} budget={MaxCommandOutputBytes}");
        return new JsonObject
        {
            ["state"] = body["state"]?.DeepClone(), ["exitCode"] = body["exitCode"]?.DeepClone(),
            ["code"] = OutputBudgetUsed, ["message"] = CommandWords.OutputBudget,
        };
    }

    /// <summary>
    /// Runaway protection stopped the running ask (<paramref name="code"/>): a headless run is killed at once and ends with
    /// that code; the in-app loop ends on the tool's error code itself.
    /// </summary>
    private void StopAsk(string taskId, string code)
    {
        Action? kill;
        lock (_gate)
        {
            if (!_asking.TryGetValue(taskId, out var run)) return;
            run.StopCode ??= code;
            kill = run.Stop;
        }
        AppLog.Current.Info($"command: task {taskId} ask stopped reason={code} run={(kill is null ? "in_app" : "headless")}");
        if (kill is not null) _ = Task.Run(kill); // off this thread: cancellation can run continuations inline
    }

    /// <summary>The runaway code that stopped this run, or null.</summary>
    private string? StopCodeOf(AskRun? run)
    {
        if (run is null) return null;
        lock (_gate) return run.StopCode;
    }

    // ---------------------------------------------------------------- the trail: Stop, the task's items, the end

    /// <summary>
    /// agent.stopCommand {taskId, commandId} → {taskId, commandId, stopped}: cancels the worker run of that command when it
    /// is the task's running one (its trail item ends stopped and the AI gets state stopped); otherwise stopped false.
    /// </summary>
    public JsonNode StopCommand(JsonObject p)
    {
        var taskId = P.Req(p, "taskId", 64);
        var commandId = P.Req(p, "commandId", 64);
        _store.Read(db => LoadTask(db, taskId)); // not_found for an unknown task
        CancellationTokenSource? stop = null;
        lock (_gate)
            if (_commandSessions.TryGetValue(taskId, out var s) && s.RunningId == commandId) stop = s.RunningStop;
        var stopped = false;
        if (stop is not null)
        {
            try { stop.Cancel(); stopped = true; }
            catch (ObjectDisposedException) { } // it ended just now
        }
        return new JsonObject { ["taskId"] = taskId, ["commandId"] = commandId, ["stopped"] = stopped };
    }

    /// <summary>
    /// The task's trail items in run order (the newest <see cref="MaxTrailItems"/>). An item still "running" with no live run
    /// (the host stopped mid-command) reads as stopped.
    /// </summary>
    private JsonArray CommandTrail(Db db, string taskId)
    {
        var items = db.Query("SELECT body FROM agent_commands WHERE task_id = $t ORDER BY rowid DESC LIMIT $n",
            r => Json.Parse(r.GetString(0)) as JsonObject, ("$t", taskId), ("$n", MaxTrailItems)).OfType<JsonObject>().ToList();
        items.Reverse();
        string? running;
        lock (_gate) running = _commandSessions.TryGetValue(taskId, out var s) ? s.RunningId : null;
        var admin = RunningAdminTrail(db, taskId); // m9 §21.11 item 6: command items the helper is running now
        foreach (var item in items)
            if (item.Text("state") == CommandRunning && item.Text("id") != running && !admin.Contains(item.Text("id"))) item["state"] = CommandStopped;
        return new JsonArray([.. items]);
    }

    /// <summary>
    /// The task ended (or the host stops): its running command is cancelled and its worker disposed once the command is
    /// out. Idempotent; never blocks the caller (it may hold the store lock).
    /// </summary>
    private void EndCommands(string taskId)
    {
        CommandSession? session;
        lock (_gate)
        {
            if (!_commandSessions.Remove(taskId, out session)) return;
            session.Ended = true;
        }
        Track(Task.Run(() => DisposeSessionAsync(session)));
    }

    private void EndAllCommands()
    {
        string[] ids;
        lock (_gate) ids = [.. _commandSessions.Keys];
        foreach (var id in ids) EndCommands(id);
    }

    private static async Task DisposeSessionAsync(CommandSession session)
    {
        try { await session.Life.CancelAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { }
        await session.One.WaitAsync().ConfigureAwait(false); // the running command (if any) has handed back
        try
        {
            if (session.Worker is { } worker) await worker.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A worker that fails to close is gone with the task anyway.
            AppLog.Current.Warn($"command: closing the worker failed ex={ex.GetType().Name}", ErrorSites.CommandWorkerClose);
        }
        finally
        {
            session.Worker = null;
            session.One.Release();
        }
    }
}

/// <summary>
/// The words run_command gives the AI (the design's trail and the failWord('tooManyCommands') are the user's words).
/// </summary>
internal static class CommandWords
{
    public const string NotAllowed = "This task may not run commands.";
    public const string Unavailable = "Commands can't run on this PC now.";
    /// <summary>too_many_commands in an ask (in-app or headless): the ask ends with it.</summary>
    public static readonly string TooManyInAsk =
        $"Command limit reached: this question has used its {AgentService.MaxCommandsPerAsk} commands, so no more can run for it. Answer with what you have.";

    /// <summary>too_many_commands in a paired window (Claude Code over MCP, no ask): the limit is per task.</summary>
    public static readonly string TooManyInTask =
        $"Command limit reached: this task has used its {AgentService.MaxCommandsPerAsk} commands, so no more can run in it. Answer with what you have; the user can start a new task in Optimus.";
    public const string OutputBudget = "The command ran, but the output budget for this task is used up, so its output isn't shown to you. The user can still see it.";

    /// <summary>
    /// The reason code of a read-only command that needs administrator rights: the AI asks for it with run_command
    /// {admin:[{command, why}]} (m9 §21.11 item 6).
    /// </summary>
    public const string NeedsAdminReason = "needs_admin";

    /// <summary>m9 §21.11 item 6: an administrator read request's item that reads without administrator rights (run it as a free command).</summary>
    public const string NotAdmin = "Not asked: this read needs no administrator rights. Run it with run_command {command, why}.";

    /// <summary>m9 §21.11 item 6: the same command twice in one administrator read request.</summary>
    public const string Duplicate = "Not asked: the same command is already in this request.";

    public static string NotRun(CommandVerdict? verdict, string reason) => reason switch
    {
        NeedsAdminReason => "Not run: this read needs administrator rights. Ask for it with run_command {admin: [{command, why}]}: the user approves it in Optimus and Windows asks first.",
        PlaceholderExpansionException.MaskedValue => "Not run: the command holds a masked value (such as <secret> or <mac1>), which can't be turned back into the real one.",
        PlaceholderExpansionException.UnknownPlaceholder => "Not run: the command holds a placeholder this PC doesn't have.",
        PlaceholderExpansionException.UnsafeValue => "Not run: the name behind a placeholder holds a quote, a backtick or $, so it can't go into a command. Use another form, such as a wildcard or an ID.",
        PlaceholderExpansionException.Timeout => "Not run: the placeholders couldn't be read in time.",
        CommandReasons.ForbiddenCharacter => "Not run: the command holds a control or formatting character.",
        CommandReasons.NotOffered => "Not run: this command isn't available on this PC. Try another way, such as a similar read-only command or another tool.",
        CommandReasons.TooManyStatements => $"Not run: more than {CommandClassifier.MaxStatements} statements.",
        _ => verdict == CommandVerdict.Blocked
            ? $"Not run: Optimus refuses this command ({reason})."
            : $"Not run: this command is not on the read-only list ({reason}). Changes can't be run this way.",
    };
}
