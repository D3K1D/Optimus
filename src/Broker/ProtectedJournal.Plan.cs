using System.Text.Json.Nodes;
using OptimizationTool.Windows.Actions.Broker;

namespace OptimizationTool.Broker;

// §21 phase 3 part H: the plan session's records in the protected journal. <id>.plan.json after Run in the helper's window
// (every ticked step: number, kind, administrator or not, and the SHA-256 of each exact command), <id>.plan-<n>.json before
// administrator step n starts (0 = the restore point), <id>.plan-<n>-end.json after it ended, <id>.plan-end.json at the
// session's end. None matches the host's "rcpt-*.session.json" enumeration (BrokerJournalFiles.Read).
internal sealed partial class ProtectedJournal : IBrokerPlanJournal
{
    /// <summary>Whether an authentic plan record of this operation exists (a session runs once per operation).</summary>
    public bool SeenPlan(string operationId)
    {
        var key = Key();
        foreach (var file in Directory.EnumerateFiles(Root, "rcpt-*.plan.json").Take(5000))
            if (BrokerJournalFiles.Authentic(Root, Path.GetFileName(file), key, Reject) is { } o && o["operationId"] is JsonValue v
                && v.TryGetValue<string>(out var id) && id == operationId) return true;
        return false;
    }

    public string BeginPlan(BrokerPlanRequest request, DateTimeOffset at)
    {
        var id = BrokerProtocol.NewReceiptId();
        Create(id + ".plan.json", new JsonObject
        {
            ["receiptId"] = id, ["planId"] = request.PlanId, ["operationId"] = request.OperationId, ["planHash"] = request.PlanHash,
            ["approvalHash"] = request.ApprovalHash, ["guardVersion"] = request.GuardVersion, ["restorePoint"] = request.RestorePoint,
            ["at"] = At(at), ["userSid"] = UserSid,
            ["steps"] = new JsonArray([.. request.Steps.Select(s => (JsonNode?)new JsonObject
            {
                ["n"] = s.N, ["kind"] = s.Kind, ["admin"] = s.Admin,
                ["command"] = s.Command is { } c ? Engine.Commands.ChecklistHashes.Sha256(c) : null,
                ["undoCommand"] = s.UndoCommand is { } u ? Engine.Commands.ChecklistHashes.Sha256(u) : null,
            })]),
        });
        return id;
    }

    public void PlanStep(string receiptId, int n, string? commandSha256, DateTimeOffset at) =>
        Create($"{receiptId}.plan-{n}.json", new JsonObject { ["receiptId"] = receiptId, ["n"] = n, ["command"] = commandSha256, ["at"] = At(at) });

    public void PlanStepEnd(string receiptId, int n, string state, int? exitCode, DateTimeOffset at) =>
        Create($"{receiptId}.plan-{n}-end.json", new JsonObject { ["receiptId"] = receiptId, ["n"] = n, ["state"] = state, ["exitCode"] = exitCode, ["at"] = At(at) });

    public void EndPlan(string receiptId, string state, DateTimeOffset at) =>
        Create(receiptId + ".plan-end.json", new JsonObject { ["receiptId"] = receiptId, ["state"] = state, ["at"] = At(at) });
}
