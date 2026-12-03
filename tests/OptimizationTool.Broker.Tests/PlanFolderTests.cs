using System.Text.Json.Nodes;
using OptimizationTool.Engine.Commands;
using OptimizationTool.Windows.Actions.Broker;

namespace OptimizationTool.Broker.Tests;

/// <summary>
/// §21 phase 3 part H and review C3: the helper's own administrator folder (PlanFolderTrust) and its plan records in the
/// protected journal. Real folders under this test's own temp folder; their Windows security is a fake (<see cref="FakeTrustedFs"/>):
/// no ACL, owner or link is made on this PC.
/// </summary>
public sealed class PlanFolderTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "ot-planfolder-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTrustedFs _fs = new();
    private string ProgramData => Path.Combine(_temp, "programdata");
    private string App => Path.Combine(ProgramData, "OptimizationTool");
    private string RunRoot => Path.Combine(App, "plan-run");
    private const string HostFolder = @"C:\Users\u\AppData\Local\Temp\OptimusCommands\w-0123456789abcdef";
    private string Expected => Path.Combine(RunRoot, "w-0123456789abcdef");

    public PlanFolderTests()
    {
        Directory.CreateDirectory(ProgramData);
        _fs.Set(ProgramData, FakeTrustedFs.SystemFolder);
    }

    public void Dispose()
    {
        try { Directory.Delete(_temp, true); } catch (IOException) { }
    }

    private IHeldWorkFolder? Create(string host = HostFolder) => PlanFolderTrust.CreateRunFolder(_fs, ProgramData, RunRoot, host);

    [Fact]
    public void The_administrator_steps_get_a_new_admins_only_folder_named_after_the_hosts_held_and_removed_at_the_end()
    {
        // §21 review C3: never the host's folder in the user's temp folder; a new folder of the helper's trusted chain.
        var held = Create();
        Assert.NotNull(held);
        Assert.Equal(Expected, held.Path);
        Assert.DoesNotContain("OptimusCommands", held.Path, StringComparison.OrdinalIgnoreCase);
        Assert.Equal([App, RunRoot, Expected], _fs.Created); // each made new, with its security at creation
        Assert.True(TrustPolicy.IsTrustedFolder(_fs.FactsOf(Expected)!)); // only SYSTEM and Administrators can write
        Assert.True(_fs.IsHeld(ProgramData) && _fs.IsHeld(App) && _fs.IsHeld(RunRoot) && _fs.IsHeld(Expected));
        Assert.Empty(Directory.EnumerateFileSystemEntries(held.Path));
        File.WriteAllText(Path.Combine(held.Path, "left-behind.txt"), "x"); // what a step wrote
        held.Dispose();
        Assert.False(Directory.Exists(Expected));
        Assert.False(_fs.IsHeld(ProgramData) || _fs.IsHeld(App) || _fs.IsHeld(RunRoot) || _fs.IsHeld(Expected));
        held.Dispose(); // twice is harmless
        // The next session makes its own again.
        using var again = Create();
        Assert.Equal(Expected, again!.Path);
    }

    [Fact]
    public void A_bad_name_an_existing_folder_or_an_untrusted_chain_gives_no_folder_and_nothing_stays_held()
    {
        void Refused(string host)
        {
            Assert.Null(Create(host));
            Assert.False(_fs.IsHeld(ProgramData) || _fs.IsHeld(App) || _fs.IsHeld(RunRoot) || _fs.IsHeld(Expected));
        }
        // Not the host's name shape.
        Refused(@"C:\Temp\OptimusCommands\w-0123456789ABCDEF");
        Refused(@"C:\Temp\OptimusCommands\w-01234567");
        Refused(@"C:\Temp\OptimusCommands\..");
        Refused("");
        Assert.Empty(_fs.Created);
        // Already there (an earlier session's leftover or anything else): never adopted.
        using (Create()) { }
        Directory.CreateDirectory(Expected);
        _fs.Set(Expected, FakeTrustedFs.TrustedFolder);
        Refused(HostFolder);
        Directory.Delete(Expected);
        // The trust root isn't a system folder.
        _fs.Set(ProgramData, FakeTrustedFs.UserFolder);
        Refused(HostFolder);
        _fs.Set(ProgramData, FakeTrustedFs.SystemFolder);
        // A folder of the chain a normal user made (planted files inside) is moved aside and a new one is made; one that
        // can't be moved aside gives nothing.
        _fs.Set(RunRoot, FakeTrustedFs.UserFolder);
        File.WriteAllText(Path.Combine(RunRoot, "planted.dll"), "x");
        _fs.BlockRetire.Add(RunRoot);
        Refused(HostFolder);
        _fs.BlockRetire.Clear();
        using var fresh = Create();
        Assert.NotNull(fresh);
        Assert.False(File.Exists(Path.Combine(RunRoot, "planted.dll")));
        Assert.Contains(_fs.Retired, r => Path.GetFileName(r).StartsWith("plan-run.untrusted-", StringComparison.Ordinal));
        Assert.Empty(Directory.EnumerateFileSystemEntries(fresh.Path));
    }
    [Fact]
    public void The_protected_journal_writes_plan_records_apart_from_session_records_and_finds_a_seen_operation()
    {
        var @base = Path.Combine(_temp, "programdata");
        Directory.CreateDirectory(@base);
        _fs.Set(@base, FakeTrustedFs.SystemFolder);
        var root = Path.Combine(@base, "OptimizationTool", "journal");
        using var j = new ProtectedJournal(@base, root, Kit.User, _fs);
        var plan = PlanKit.Plan();
        var at = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);
        Assert.False(j.SeenPlan(plan.OperationId));
        var id = j.BeginPlan(plan, at);
        j.PlanStep(id, 0, null, at);
        j.PlanStepEnd(id, 0, "done", null, at);
        j.PlanStep(id, 1, ChecklistHashes.Sha256(PlanKit.StopSpooler), at);
        j.PlanStepEnd(id, 1, "done", 0, at);
        j.EndPlan(id, "complete", at);

        JsonObject Read(string name) => BrokerJournalFiles.Authentic(root, name, j.Key(), _ => { }) ?? throw new InvalidDataException(name);
        var begin = Read(id + ".plan.json");
        Assert.Equal((plan.OperationId, plan.ApprovalHash, PlanGuard.V, true), (begin["operationId"]!.GetValue<string>(), begin["approvalHash"]!.GetValue<string>(),
            begin["guardVersion"]!.GetValue<string>(), begin["restorePoint"]!.GetValue<bool>()));
        Assert.Equal(Kit.User.Value, begin["userSid"]!.GetValue<string>());
        var steps = begin["steps"]!.AsArray();
        Assert.Equal([1, 2, 3, 4], steps.Select(s => s!["n"]!.GetValue<int>()));
        // The exact commands by their SHA-256 only; a ready-made change has none.
        Assert.Equal(ChecklistHashes.Sha256(PlanKit.StopSpooler), steps[0]!["command"]!.GetValue<string>());
        Assert.Equal(ChecklistHashes.Sha256(PlanKit.StartSpooler), steps[0]!["undoCommand"]!.GetValue<string>());
        Assert.Null(steps[3]!["command"]);
        Assert.DoesNotContain(PlanKit.StopSpooler, File.ReadAllText(Path.Combine(root, id + ".plan.json")));
        Assert.Equal(ChecklistHashes.Sha256(PlanKit.StopSpooler), Read(id + ".plan-1.json")["command"]!.GetValue<string>());
        Assert.Equal(0, Read(id + ".plan-1-end.json")["exitCode"]!.GetValue<int>());
        Assert.Equal("done", Read(id + ".plan-0-end.json")["state"]!.GetValue<string>());
        Assert.Equal("complete", Read(id + ".plan-end.json")["state"]!.GetValue<string>());
        Assert.Empty(Directory.EnumerateFiles(root, "rcpt-*.session.json")); // the host's session enumeration is untouched

        // Seen once journalled; another operation is not; a record the helper didn't write proves nothing.
        Assert.True(j.SeenPlan(plan.OperationId));
        Assert.False(j.SeenPlan("op-0000000000000002"));
        File.WriteAllText(Path.Combine(root, "rcpt-00000000000000ff.plan.json"), new JsonObject { ["operationId"] = "op-0000000000000003" }.ToJsonString());
        Assert.False(j.SeenPlan("op-0000000000000003"));
    }
}
