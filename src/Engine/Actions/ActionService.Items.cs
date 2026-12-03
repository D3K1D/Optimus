using System.Text.Json.Nodes;
using OptimizationTool.Transport.Logging;

namespace OptimizationTool.Engine.Actions;

// Item-list changes (contracts/m9-ai-powers.md §20.7, §20.11, §20.12): files.recycle's items with a state each, put back per
// item or all (action.undo {operationId, items}), Try again (action.preview {retryOf}) and the path the shell shows in File
// Explorer (files.revealPath, shell-only). The handler decides what each item may do; this file only keeps the states.
// The storage card's folder tree (storage.tree) marks the items a pending files.recycle plan on that card would move.
public sealed partial class ActionService : Storage.IRemovalPlans
{
    /// <summary>The item-list action whose pending plans the folder tree marks, and its target type for items to move (not put back).</summary>
    private const string RecycleAction = "files.recycle", RecycleTargetType = "files";

    /// <summary>
    /// m9 §20.7 <see cref="Storage.IRemovalPlans"/>: the full local paths pinned in every files.recycle plan (a single plan, or a
    /// fix's files.recycle steps) bound to <paramref name="cardId"/> of <paramref name="reportId"/> that still waits for the
    /// user: awaiting_user and not past its expiry (read only: the expiry itself is written by the next writer). The card's
    /// report is the plan's attempt's. Paths are normalised as the tree compares them; a path that can't be is skipped.
    /// Local only: the tree turns them into a mark per row, never into a path for the page or the AI.
    /// </summary>
    public IReadOnlyCollection<string> PendingPaths(Db db, string reportId, string cardId)
    {
        var now = _time.GetUtcNow();
        var paths = new List<string>();
        var plans = db.Query("SELECT body FROM action_plans WHERE status = 'awaiting_user' AND card_id = $c",
            r => Json.Parse(r.GetString(0)) as JsonObject, ("$c", cardId)).OfType<JsonObject>();
        foreach (var plan in plans)
        {
            if (plan.Text("status") != "awaiting_user" || now >= Parse(plan.Text("expiresAt"))) continue;
            if (plan["attemptId"]?.GetValue<string>() is not { } attemptId || FixAttempts.Get(db, attemptId)?.ReportId != reportId) continue;
            var targets = IsFix(plan)
                ? StepsOf(plan).Where(s => s["actionId"]?.GetValue<string>() == RecycleAction).Select(s => s["target"] as JsonObject)
                : plan.Text("actionId") == RecycleAction ? [plan["target"] as JsonObject] : [];
            foreach (var target in targets)
            {
                if (target?["type"] is not JsonValue type || !type.TryGetValue<string>(out var t) || t != RecycleTargetType) continue;
                foreach (var item in (target["items"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    if (item["path"] is not JsonValue pv || !pv.TryGetValue<string>(out var path)) continue;
                    try { paths.Add(Storage.UserPlaces.Normalize(path)); }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
                }
            }
        }
        return paths;
    }

    /// <summary>The operation field with the handler's local put-back records (never in a view: <see cref="OperationView"/>).</summary>
    internal const string ItemRecordsField = "itemRecords";

    /// <summary>Item states a put back can be asked for (an earlier refusal may be tried again), and the ones "all" covers.</summary>
    private static readonly string[] PutBackable = ["moved", "nameTaken", "folderGone", "binEmptied"], PutBackAll = ["moved", "nameTaken", "folderGone"];

    /// <summary>The put-back refusals the original operation's items show (design v92), and a restored item.</summary>
    private static readonly string[] PutBackStates = ["restored", "nameTaken", "binEmptied", "folderGone"];

    /// <summary>
    /// m9 §20.7: the evidence each <c>parameters.items[].targetRef</c> names, resolved by <paramref name="resolve"/> (the same rule
    /// as a single targetRef for that caller). Null when there is no such list or it is not one (the handler then refuses it as
    /// invalid). At most 64 are resolved; the handler refuses more than 20 as too_large.
    /// </summary>
    internal static IReadOnlyList<TargetRef>? ItemRefs(JsonObject? parameters, Func<string, TargetEvidence?> resolve)
    {
        if (parameters?["items"] is not JsonArray items || items.Count is 0 or > 64) return null;
        var refs = new List<TargetRef>();
        foreach (var node in items)
        {
            if (node is not JsonObject o || o["targetRef"] is not JsonObject) return null;
            string? id;
            try { id = TargetRefId(o["targetRef"], "items"); }
            catch (RpcError) { return null; }
            refs.Add(new TargetRef(id!, resolve(id!)));
        }
        return refs;
    }

    /// <summary>action.undo's <c>items</c>: item numbers 1–20, at least one, duplicates folded. Null when absent.</summary>
    private static List<int>? UndoItemNumbers(JsonObject p)
    {
        if (p["items"] is null) return null;
        if (p["items"] is not JsonArray a || a.Count is 0 or > 20) throw RpcError.Params("items", "items must be a list of item numbers.");
        var list = new List<int>();
        foreach (var x in a)
        {
            if (x is not JsonValue v || Json.Number(v) is not double d || d != Math.Floor(d) || d is < 1 or > 20)
                throw RpcError.Params("items", "items must be a list of item numbers.");
            if (!list.Contains((int)d)) list.Add((int)d);
        }
        return list;
    }

    /// <summary>The operation's item list as the run starts: the plan's items, each pending, and its left-out items.</summary>
    private static JsonObject StartItems(JsonObject plan)
    {
        var list = plan["itemList"] as JsonObject;
        var items = new JsonArray();
        foreach (var i in (list?["items"] as JsonArray ?? []).OfType<JsonObject>())
            items.Add(new JsonObject { ["n"] = i["n"]?.DeepClone(), ["name"] = i["name"]?.DeepClone(), ["state"] = "pending" });
        return new JsonObject
        {
            ["kind"] = list?["kind"]?.DeepClone() ?? "recycle", ["items"] = items,
            ["leftOut"] = list?["leftOut"]?.DeepClone() ?? new JsonArray(), ["done"] = 0, ["of"] = items.Count,
        };
    }

    private static void SetItemState(JsonObject list, JsonNode? n, string? state)
    {
        if (state is null) return;
        foreach (var i in (list["items"] as JsonArray ?? []).OfType<JsonObject>())
            if (Same(i["n"], n)) i["state"] = state;
        list["done"] = (list["items"] as JsonArray ?? []).OfType<JsonObject>().Count(i => i.Text("state") != "pending");
    }

    /// <summary>One item ended while the run goes on: its state and "n of k" on the operation, with its event.</summary>
    private void ItemDone(string operationId, JsonObject item)
    {
        try
        {
            _store.Write(db =>
            {
                var op = LoadOperation(db, operationId);
                var list = op["itemList"] as JsonObject ?? StartItems(LoadPlan(db, op.Text("planId")));
                SetItemState(list, item["n"], item["state"]?.GetValue<string>());
                op["itemList"] = list;
                op["progress"] = $"{list["done"]} of {list["of"]}";
                SaveOperation(db, op);
                StateEvent(db, op);
            });
        }
        catch (Exception ex)
        {
            // Progress only: the final state is written by Finish.
            AppLog.Current.Warn($"files: item progress not saved op={operationId} reason={ex.GetType().Name}", ErrorSites.FilesItemProgress);
        }
    }

    /// <summary>
    /// In <see cref="Finish"/>: the item states and left-out items on the operation, the handler's records kept apart (out of the
    /// receipt and the observed value), undo while any item is in the bin, and a put back's states on the operation it undid.
    /// Returns whether the operation can be undone.
    /// </summary>
    private bool FinishItems(Db db, JsonObject op, JsonObject plan, ActionOutcome outcome, IActionHandler handler, bool undoable)
    {
        var observed = outcome.Observed;
        if (op["receipt"]?["observed"] is JsonObject shownReceipt) shownReceipt.Remove("records");
        if (op["observed"] is JsonObject shown) shown.Remove("records");
        op[ItemRecordsField] = observed["records"]?.DeepClone() ?? new JsonArray();
        var list = op["itemList"] as JsonObject ?? StartItems(plan);
        foreach (var s in (observed["items"] as JsonArray ?? []).OfType<JsonObject>()) SetItemState(list, s["n"], s["state"]?.GetValue<string>());
        var leftOut = list["leftOut"] as JsonArray ?? [];
        foreach (var l in (observed["leftOut"] as JsonArray ?? []).OfType<JsonObject>()) leftOut.Add(l.DeepClone());
        list["leftOut"] = leftOut;
        op["itemList"] = list;
        var moved = (list["items"] as JsonArray ?? []).OfType<JsonObject>().Any(i => i.Text("state") == "moved");
        if (op.Text("state") == "partial" && moved && handler.SupportsUndo && plan["undo"]?["supported"]?.GetValue<bool>() != false) undoable = true;

        if (plan["undoOf"] is JsonValue u && u.TryGetValue<string>(out var originalId)
            && db.Scalar("SELECT 1 FROM operations WHERE operation_id = $o", ("$o", originalId)) is not null)
        {
            var original = LoadOperation(db, originalId);
            if (original["itemList"] is JsonObject originalList)
            {
                foreach (var s in (observed["items"] as JsonArray ?? []).OfType<JsonObject>())
                    if (s["state"]?.GetValue<string>() is { } st && PutBackStates.Contains(st)) SetItemState(originalList, s["n"], st);
                RefreshUndo(original, originalList);
                SaveOperation(db, original);
                StateEvent(db, original);
            }
        }
        return undoable;
    }

    /// <summary>An item-list operation stays undoable while any of its items can still be put back; then it is undone.</summary>
    private static void RefreshUndo(JsonObject op, JsonObject list)
    {
        if (op["undo"]?["available"]?.GetValue<bool>() != true) return;
        if ((list["items"] as JsonArray ?? []).OfType<JsonObject>().Any(i => PutBackAll.Contains(i.Text("state")))) return;
        op["undo"] = new JsonObject { ["available"] = false, ["reason"] = "undone" };
    }

    /// <summary>
    /// action.undo on an item-list operation (m9 §20.11 "Put back"): a new plan, with its own approval, for the named items
    /// (or every one still in the bin). The handler checks each item; the ones it refuses before anything runs (name taken,
    /// no longer in the bin, folder gone) show that state on the original operation's items at once.
    /// </summary>
    private async Task<JsonObject> UndoItemsAsync(IItemListHandler handler, JsonObject op, JsonObject plan, List<int>? wanted)
    {
        var operationId = op.Text("operationId");
        var actionHandler = (IActionHandler)handler;
        var findingId = plan["findingId"]?.GetValue<string>();
        JsonObject Ineligible(string code, string message)
        {
            AppLog.Current.Warn($"files: put back refused op={operationId} reason={code}", ErrorSites.FilesPutBackRefused);
            return _store.Write(db => InsertPlan(db, actionHandler,
                ActionResolution.Ineligible(code, message), null, findingId is null ? null : FindFinding(db, findingId), RequestedBy.User, operationId));
        }

        if (op.Text("state") is not ("verified" or "partial")) return Ineligible("not_verified", "Only a confirmed change can be undone.");
        if (plan["undo"]?["supported"]?.GetValue<bool>() == false || plan["undoOf"] is JsonValue) return Ineligible("not_supported", "This change cannot be undone.");
        var states = (op["itemList"]?["items"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var all = states.Where(s => PutBackAll.Contains(s.Text("state"))).Select(s => s["n"]!.GetValue<int>()).ToList();
        var can = states.Where(s => PutBackable.Contains(s.Text("state"))).Select(s => s["n"]!.GetValue<int>()).ToList();
        var want = wanted ?? all;
        if (want.Count == 0)
        {
            AppLog.Current.Warn($"files: put back refused op={operationId} reason=not_undoable items=0", ErrorSites.FilesPutBackRefused);
            throw new RpcError(ErrorCodes.InvalidState, "Nothing here can be put back.", new JsonObject { ["reason"] = "not_undoable" });
        }
        foreach (var n in want)
            if (!can.Contains(n))
            {
                AppLog.Current.Warn($"files: put back refused op={operationId} reason=not_undoable n={n}", ErrorSites.FilesPutBackRefused);
                throw new RpcError(ErrorCodes.InvalidState, $"Item {n} can't be put back.", new JsonObject { ["reason"] = "not_undoable", ["n"] = n });
            }

        var records = _store.Read(db => LoadOperation(db, operationId)[ItemRecordsField] as JsonArray ?? []);
        var request = handler.PutBackRequest(plan["target"]!.DeepClone().AsObject(), (JsonArray)records.DeepClone(), want);
        if (request is null) return Ineligible("not_supported", "This change cannot be undone.");
        request = request with { Undo = true }; // engine-set: the handler may move the recorded bin items back
        var created = await CreatePlanAsync(request.ActionId, request.Target, null, findingId, RequestedBy.User, operationId, request).ConfigureAwait(false);
        _store.Write(db =>
        {
            var original = LoadOperation(db, operationId);
            if (original["itemList"] is not JsonObject list) return;
            var changed = false;
            foreach (var l in (created["itemList"]?["leftOut"] as JsonArray ?? []).OfType<JsonObject>())
                if (l["reason"]?.GetValue<string>() is { } reason && PutBackStates.Contains(reason) && l["n"] is JsonValue)
                {
                    SetItemState(list, l["n"], reason);
                    changed = true;
                }
            if (!changed) return;
            SaveOperation(db, original);
            StateEvent(db, original);
        });
        return created;
    }

    /// <summary>
    /// action.preview {retryOf} (m9 §20.11 "Try again"): a new user-started plan for the items of an item-list operation that
    /// were not moved (in use, failed, not reached, or left out because they changed), or for the target of a single change
    /// named by evidence (an uninstall whose program is still installed). Each is checked again from live state; the user
    /// approves the new plan as any other.
    /// </summary>
    private async Task<JsonNode> RetryAsync(JsonObject p, string key, string retryOf) =>
        await IdempotentAsync("action.preview", key, p, async () =>
        {
            var (op, plan) = _store.Read(db =>
            {
                var o = LoadOperation(db, retryOf);
                return (o, LoadPlan(db, o.Text("planId")));
            });
            if (P.Str(p, "actionId", required: false, maxLength: 64) is { } named && named != plan.Text("actionId"))
                throw RpcError.Params("actionId", "retryOf names a different action.");
            // A single change on a target named by evidence (program.uninstall's "Still installed"): a new user plan for the
            // same evidence, resolved again from live state. The earlier plan says where its evidence came from (its task or
            // its finding and report), so the page never needs a report for it.
            if (!IsFix(plan) && !IsChecklist(plan) && Handler(plan.Text("actionId")) is { } single and not IItemListHandler
                && plan["targetRef"]?["evidenceId"]?.GetValue<string>() is { } evidenceId)
            {
                if (plan["undoOf"] is JsonValue || op.Text("state") is not ("completed" or "failed" or "indeterminate"))
                {
                    AppLog.Current.Warn($"action: try again refused op={retryOf} reason=not_retryable state={op.Text("state")}", ErrorSites.FilesRetryRefused);
                    throw RpcError.State("not_retryable", "This change can't be tried again.");
                }
                var evidence = _store.Read(db => PlanEvidence(db, plan, evidenceId));
                return await CreatePlanAsync(single.ActionId, null, null, plan["findingId"]?.GetValue<string>(), RequestedBy.User,
                    undoOf: null, targetRef: new TargetRef(evidenceId, evidence), retryOf: retryOf).ConfigureAwait(false);
            }
            if (IsFix(plan) || Handler(plan.Text("actionId")) is not IItemListHandler handler)
                throw RpcError.Params("retryOf", "Only a change with an item list or a target can be tried again.");
            if (plan["undoOf"] is JsonValue || op.Text("state") is not ("partial" or "failed" or "indeterminate"))
            {
                AppLog.Current.Warn($"files: try again refused op={retryOf} reason=not_retryable state={op.Text("state")}", ErrorSites.FilesRetryRefused);
                throw RpcError.State("not_retryable", "This change can't be tried again.");
            }
            var request = handler.RetryRequest(plan["target"]!.DeepClone().AsObject(), (JsonArray)(op["itemList"]?["items"] as JsonArray ?? []).DeepClone());
            if (request is null)
            {
                AppLog.Current.Warn($"files: try again refused op={retryOf} reason=nothing_to_retry", ErrorSites.FilesRetryRefused);
                throw RpcError.State("nothing_to_retry", "Every item was moved or is no longer there.");
            }
            request = request with { Retry = true }; // engine-set: the target is the earlier plan's own items
            return await CreatePlanAsync(plan.Text("actionId"), null, request.Parameters, plan["findingId"]?.GetValue<string>(), RequestedBy.User,
                undoOf: null, explicitRequest: request, retryOf: retryOf).ConfigureAwait(false);
        }).ConfigureAwait(false);

    /// <summary>
    /// The evidence an earlier plan's targetRef named, found where that plan found it: an AI's plan in its task's own evidence
    /// or its report (checked as released or cited when that plan was made); the desktop's in its finding or report. Null
    /// when it is gone or no longer one item (the new plan is then ineligible unknown_target).
    /// </summary>
    private static TargetEvidence? PlanEvidence(Db db, JsonObject plan, string evidenceId)
    {
        if (plan["requestedBy"]?["taskId"]?.GetValue<string>() is not { } taskId)
            return DesktopEvidence(db, evidenceId, plan["findingId"]?.GetValue<string>(), plan["reportId"]?.GetValue<string>());
        var bodies = db.Query("SELECT body FROM agent_evidence WHERE task_id = $t AND evidence_id = $e",
            r => Json.Parse(r.GetString(0)) as JsonObject, ("$t", taskId), ("$e", evidenceId)).OfType<JsonObject>().ToList();
        var task = db.Query("SELECT body FROM agent_tasks WHERE task_id = $t", r => Json.Parse(r.GetString(0)) as JsonObject, ("$t", taskId)).FirstOrDefault();
        if (task?["scope"]?["reportId"]?.GetValue<string>() is { } reportId)
        {
            try { bodies.AddRange(ReportEvidence(ReportService.Load(db, reportId), evidenceId)); }
            catch (RpcError) { /* an unreadable report has no evidence to name */ }
        }
        return bodies.Count == 1 ? EvidenceOf(bodies[0]) : null;
    }

    /// <summary>
    /// files.revealPath {planId, n, item} (shell-only, m9 §20.7 "Show in File Explorer"): the path stored in the plan for item
    /// <c>item</c> of step <c>n</c> (a single change is step 1). The shell opens File Explorer there; a page never names a path.
    /// </summary>
    public JsonNode RevealPath(JsonObject p)
    {
        var planId = P.Req(p, "planId", 64);
        var n = P.Int(p, "n") ?? 0;
        var item = P.Int(p, "item") ?? 0;
        if (n is < 1 or > FixCaps.Steps) throw RpcError.Params("n", "n must be a step number.");
        if (item is < 1 or > 20) throw RpcError.Params("item", "item must be an item number.");
        return _store.Read(db =>
        {
            var plan = LoadPlan(db, planId);
            var target = IsFix(plan)
                ? StepsOf(plan).FirstOrDefault(s => s["n"]?.GetValue<int>() == n)?["target"] as JsonObject
                : n == 1 && Handler(plan.Text("actionId")) is IItemListHandler ? plan["target"] as JsonObject : null;
            var row = (target?["items"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(i => i["n"] is JsonValue v && v.TryGetValue<int>(out var k) && k == item);
            if (row?["path"] is not JsonValue path || !path.TryGetValue<string>(out var stored)) throw RpcError.NotFound("item", $"{planId}/{n}/{item}");
            return (JsonNode)new JsonObject { ["path"] = stored };
        });
    }
}
