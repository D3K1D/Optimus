using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using OptimizationTool.Engine;
using OptimizationTool.Engine.Actions;
using OptimizationTool.Engine.Agent;
using OptimizationTool.Transport;
using OptimizationTool.Windows.Actions.Apps;
using OptimizationTool.Windows.Actions.Protection;
using OptimizationTool.Windows.Reliability;

namespace OptimizationTool.Tests;

/// <summary>
/// program.uninstall through the engine (m9 §20.7, §20.11): the real handler over in-memory seams. Nothing here starts a
/// process, reads the real registry or hashes a real file, and nothing elevates. The uninstaller is started through the
/// launcher seam as the user (the elevation fake is never called); verified only when the registration is gone; Stop waiting
/// ends the operation not confirmed and never ends the uninstaller; Check again (operation.recheck) settles it both ways; a
/// restart while waiting is not confirmed too.
/// </summary>
public sealed class ProgramUninstallEngineTests
{
    private const string Exe = @"C:\Program Files\Contoso\unins000.exe";

    private sealed class Entries : IUninstallEntries
    {
        public volatile bool Installed = true;
        public RawUninstallEntry? Read(string scope, string keyName) => Installed && scope == "hklm64" && keyName == "Contoso Studio"
            ? new RawUninstallEntry("hklm64", "Contoso Studio", "Contoso Studio", "Contoso Ltd", "4.2.1", 2048, false, false, null, $"\"{Exe}\" /LOG", false, null)
            : null;
    }

    private sealed class Files : IProgramFiles
    {
        public string WindowsFolder => @"C:\Windows";
        public string Expand(string text) => text;
        public bool IsFixedLocalDrive(string path) => true;
        public bool HasReparsePoint(string path) => false;
        public bool IsRegularFile(string path) => path == Exe;
        public IPinnedFile? OpenPinned(string path) => path == Exe ? new Pin(path) : null;
        public ProgramSignature Signature(string path) => new("valid", "Contoso Ltd");
        private sealed class Pin(string path) : IPinnedFile
        {
            public string Path => path;
            public string? Sha256() => new('e', 64);
            public void Dispose() { }
        }
    }

    private sealed class Run : IUninstallerRun
    {
        public volatile bool Open = true;
        public bool Disposed;
        public bool StillOpen() => Open;
        public void Dispose() => Disposed = true;
    }

    private sealed class Launcher : IUninstallLauncher
    {
        public int Starts;
        public readonly Run Run = new();
        public UninstallerStart Start(IPinnedFile program, string arguments) { Interlocked.Increment(ref Starts); return new("started", 0, Run); }
    }

    /// <summary>The real handler, fed the installed-apps evidence a targetRef would name (the engine passes it on a preview).</summary>
    private sealed class Fed(ProgramUninstallHandler h) : IActionHandler
    {
        private static readonly TargetEvidence Ev = new("ev-1", "win.apps.installed", "apps.installed.0badc0de",
            new JsonObject { ["name"] = "Contoso Studio", ["scope"] = "hklm64", ["uninstall"] = new JsonObject { ["keyName"] = "Contoso Studio" } }, null);
        private IActionHandler I => h;
        public string ActionId => h.ActionId;
        public string Version => h.Version;
        public string Label => h.Label;
        public string Privilege => h.Privilege;
        public bool SupportsUndo => h.SupportsUndo;
        public string Kind => h.Kind;
        public string Group => h.Group;
        public string What => h.What;
        public IReadOnlyList<string> Flags => h.Flags;
        public JsonObject? ParameterSchema => h.ParameterSchema;
        public bool TakesLease => h.TakesLease;
        public string? TargetKind => h.TargetKind;
        public bool WaitsForUser => I.WaitsForUser;
        public ActionOutcome RecheckOutcome(JsonObject live, bool changed) => I.RecheckOutcome(live, changed);
        public Task<ActionResolution> ResolveAsync(ActionRequest request, CancellationToken ct) =>
            h.ResolveAsync(request.Recheck ? request : request with { Parameters = null, Evidence = Ev }, ct);
        public Task<JsonObject> ReadTargetAsync(JsonObject target, CancellationToken ct) => h.ReadTargetAsync(target, ct);
        public Task<ActionOutcome> ExecuteAsync(ActionExecution execution, IProgress<string>? progress, CancellationToken ct) => h.ExecuteAsync(execution, progress, ct);
        public ActionRequest? UndoRequest(JsonObject target, JsonObject before) => h.UndoRequest(target, before);
    }

    private static (TestHost Host, Entries E, Launcher L, FakeElevation Uac) Start(TimeSpan? settle = null)
    {
        var e = new Entries();
        var l = new Launcher();
        var uac = new FakeElevation();
        var h = new ProgramUninstallHandler(e, new Files(), l, NoSecurityProducts.Instance, poll: TimeSpan.FromMilliseconds(10), settle: settle ?? TimeSpan.FromMilliseconds(40));
        var pc = new FakePc();
        return (TestHost.StartActions([new FakeActionModule(new Fed(h), new FakeScanHandler(pc))], elevation: uac, enableAdmin: true), e, l, uac);
    }

    private static Task<JsonObject> Ended(Client c, string planId) =>
        c.WaitForEvent(e => e.Str("type") == "operation.state" && e["payload"].Str("planId") == planId
            && e["payload"].Str("state") is "verified" or "completed" or "failed" or "indeterminate");

    private static async Task<(JsonObject Plan, JsonObject Op)> Begin(Client c)
    {
        var plan = await Act.Preview(c, ProgramUninstallHandler.Id, scheme: null);
        Assert.Equal("awaiting_user", plan.Str("status"));
        var op = await Act.Approve(c, plan);
        await c.WaitForEvent(e => e.Str("type") == "operation.state" && e["payload"].Str("progress") == "Waiting for the uninstaller");
        return (plan, op);
    }

    private static Task<JsonObject> Get(Client c, string method, JsonObject op) => c.Call(method, new JsonObject { ["operationId"] = op.Str("operationId") });

    [Fact]
    public async Task The_plan_is_a_single_irreversible_runs_code_change_as_the_user_with_its_pin()
    {
        var (host, _, _, _) = Start();
        await using var _h = host;
        var c = await host.ConnectAsync(minor: 3);
        var plan = await Act.Preview(c, ProgramUninstallHandler.Id, scheme: null);
        SchemaTests.AssertValid("action-plan", plan);
        Assert.Equal(("provider", "none", "apps"), (plan.Str("kind"), plan.Str("privilege"), plan.Str("group")));
        Assert.Equal("""["irreversible","runs_code"]""", plan["flags"]!.ToJsonString());
        Assert.False(plan["undo"]!["supported"]!.GetValue<bool>());
        Assert.Null(plan["undo"]!["nothingToUndo"]);
        Assert.Equal(Exe, plan["target"]!["program"]!["path"]!.GetValue<string>());
        Assert.Equal(new string('e', 64), plan["target"]!["program"]!["sha256"]!.GetValue<string>());
        Assert.Equal("Contoso Ltd", plan["target"]!["program"]!["signer"]!.GetValue<string>());
    }

    [Fact]
    public async Task Verified_when_the_registration_is_gone_started_once_as_the_user_never_through_the_helper()
    {
        var (host, e, l, uac) = Start();
        await using var _h = host;
        var c = await host.ConnectAsync(minor: 3);
        var (plan, op) = await Begin(c);
        e.Installed = false;
        var ended = await Ended(c, plan.Str("planId"));
        Assert.Equal("verified", ended["payload"].Str("state"));
        var done = await Get(c, "operation.get", op);
        SchemaTests.AssertValid("operation", done);
        Assert.Equal(("verified", "uninstalled"), (done.Str("state"), done.Str("result")));
        Assert.False(done["undo"]!["available"]!.GetValue<bool>());
        Assert.Equal("verified", (await c.Call("action.get", new JsonObject { ["planId"] = plan.Str("planId") })).Str("status"));
        Assert.Equal((1, 0), (l.Starts, uac.Calls));                     // the launcher seam, never the administrator helper
        Assert.DoesNotContain("Contoso", done.ToJsonString(), StringComparison.Ordinal); // the operation never names it (the AI reads it)
    }

    [Fact]
    public async Task The_uninstaller_closed_and_the_program_still_there_is_completed_not_fixed_and_cannot_be_checked_again()
    {
        var (host, _, l, _) = Start();
        await using var _h = host;
        var c = await host.ConnectAsync(minor: 3);
        var (plan, op) = await Begin(c);
        l.Run.Open = false;
        Assert.Equal("completed", (await Ended(c, plan.Str("planId")))["payload"].Str("state"));
        var done = await Get(c, "operation.get", op);
        SchemaTests.AssertValid("operation", done);
        Assert.Equal(("completed", "still_installed", "The uninstaller closed, but the program is still installed."),
            (done.Str("state"), done.Str("result"), done["receipt"].Str("text")));
        Assert.NotNull(done["receipt"]!["completedAt"]);
        Assert.Null(done["receipt"]!["verifiedAt"]);
        Assert.Equal("completed", (await c.Call("action.get", new JsonObject { ["planId"] = plan.Str("planId") })).Str("status"));
        Assert.Equal("not_recheckable", (await c.Fails("operation.recheck", new JsonObject { ["operationId"] = op.Str("operationId") })).ErrorData.Str("reason"));
    }

    [Theory]
    [InlineData(true, "completed", "still_installed")]
    [InlineData(false, "verified", "uninstalled")]
    public async Task Stop_waiting_is_not_confirmed_never_kills_and_Check_again_settles_it(bool stillThere, string state, string result)
    {
        var (host, e, l, _) = Start();
        await using var _h = host;
        var c = await host.ConnectAsync(minor: 3);
        var (plan, op) = await Begin(c);
        await Get(c, "operation.stop", op);
        Assert.Equal("indeterminate", (await Ended(c, plan.Str("planId")))["payload"].Str("state"));
        var stopped = await Get(c, "operation.get", op);
        SchemaTests.AssertValid("operation", stopped);
        Assert.Equal(("indeterminate", ActionService.NotConfirmed, ProgramUninstallHandler.NotConfirmed), (stopped.Str("state"), stopped["error"].Str("code"), stopped.Str("result")));
        Assert.Equal(ProgramUninstallHandler.StoppedWaiting, stopped["error"].Str("reason"));  // m9 §20.7: the host's own reason under the code
        Assert.Equal("indeterminate", (await c.Call("action.get", new JsonObject { ["planId"] = plan.Str("planId") })).Str("status"));
        Assert.True(l.Run.Open);                                          // the uninstaller was not ended
        Assert.True(l.Run.Disposed);
        Assert.Equal(1, l.Starts);

        e.Installed = stillThere;
        var checkedAgain = await Get(c, "operation.recheck", op);
        SchemaTests.AssertValid("operation", checkedAgain);
        Assert.Equal((state, result, true), (checkedAgain.Str("state"), checkedAgain.Str("result"), checkedAgain["rechecked"]!.GetValue<bool>()));
        Assert.Null(checkedAgain["error"]);
        Assert.Equal(state, (await c.Call("action.get", new JsonObject { ["planId"] = plan.Str("planId") })).Str("status"));
        Assert.Equal(1, l.Starts);                                        // Check again starts nothing
        // Settled: once only.
        Assert.Equal("not_recheckable", (await c.Fails("operation.recheck", new JsonObject { ["operationId"] = op.Str("operationId") })).ErrorData.Str("reason"));
    }

    [Fact]
    public async Task Check_again_is_only_for_a_waiting_action_that_ended_not_confirmed()
    {
        var (host, _, _, _) = Start();
        await using var _h = host;
        var c = await host.ConnectAsync(minor: 3);
        var scan = await Act.Preview(c, "defender.quick_scan", scheme: null);
        var op = await Act.Approve(c, scan);
        await Get(c, "operation.stop", op);
        await Ended(c, scan.Str("planId"));
        Assert.Equal("not_recheckable", (await c.Fails("operation.recheck", new JsonObject { ["operationId"] = op.Str("operationId") })).ErrorData.Str("reason"));
        Assert.Equal(ErrorCodes.NotFound, (await c.Fails("operation.recheck", new JsonObject { ["operationId"] = "op-missing" })).Code);
        Assert.Contains("operation.recheck", AuditEngine.DesktopMethods);
        var agent = await host.ConnectAsync(kind: "agent", minor: 3);
        Assert.Equal(ErrorCodes.MethodNotAllowed, (await agent.Fails("operation.recheck", new JsonObject { ["operationId"] = op.Str("operationId") })).Code);
    }

    [Theory]
    [InlineData(true, "indeterminate")]
    [InlineData(false, "verified")]
    public async Task A_restart_while_waiting_is_not_confirmed_or_verified_never_failed(bool stillThere, string expected)
    {
        var (host, e, l, _) = Start();
        await using var _h = host;
        var c = await host.ConnectAsync(minor: 3);
        var (plan, op) = await Begin(c);
        e.Installed = false;
        await Ended(c, plan.Str("planId"));
        await host.StopAsync();
        using (var conn = new SqliteConnection($"Data Source={Path.Combine(host.DataDir, Store.FileName)};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE operations SET state = 'attempted', body = json_set(body, '$.state', 'attempted', '$.receipt', json('null'), '$.error', json('null')) WHERE operation_id = $o;
                DELETE FROM operation_steps WHERE operation_id = $o AND state NOT IN ('prepared', 'attempted');
                UPDATE action_plans SET status = 'running', body = json_set(body, '$.status', 'running') WHERE plan_id = $p;
                """;
            cmd.Parameters.AddWithValue("$o", op.Str("operationId"));
            cmd.Parameters.AddWithValue("$p", plan.Str("planId"));
            cmd.ExecuteNonQuery();
        }
        e.Installed = stillThere;
        await host.RestartAsync();
        var c2 = await host.ConnectAsync(minor: 3);
        var reconciled = await Get(c2, "operation.get", op);
        Assert.Equal(expected, reconciled.Str("state"));
        if (stillThere) Assert.Equal(ActionService.NotConfirmed, reconciled["error"].Str("code"));
        Assert.Equal(1, l.Starts);                                        // never started again
        if (stillThere) Assert.Equal("still_installed", (await Get(c2, "operation.recheck", op)).Str("result"));
    }

    [Fact]
    public void The_local_fields_never_leave_the_engine_nor_reach_the_AI()
    {
        var raw = new RawApps([new RawUninstallEntry("hklm64", "Contoso Studio", "Contoso Studio", "Contoso Ltd", "4.2.1", 2048, false, false, null,
            $"\"{Exe}\" /LOG", false, @"C:\Program Files\Contoso", false, false)], [], new Dictionary<string, string> { ["hklm64"] = "ok" });
        var fact = AppsNormalizer.Normalize(raw).Facts.First(f => f.Subject != "apps.installed.summary");
        var stored = new JsonObject
        {
            ["id"] = "ev-0000000000000001", ["subject"] = fact.Subject, ["collectorId"] = "win.apps.installed", ["category"] = "storage",
            ["observedAt"] = "2026-11-27T10:00:00Z", ["quality"] = fact.Quality, ["sensitivity"] = fact.Sensitivity, ["value"] = fact.Value.DeepClone(),
        };
        Assert.Contains("unins000", stored.ToJsonString(), StringComparison.Ordinal);
        var outbound = ReportService.Outbound(new JsonObject { ["evidence"] = new JsonArray(stored.DeepClone()) });
        Assert.DoesNotContain("unins000", outbound.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Program Files", outbound.ToJsonString(), StringComparison.Ordinal);
        Assert.Null(outbound["evidence"]![0]!["value"]![ScanInventory.InstalledAppLocalField]);
        Assert.Equal("Contoso Studio", outbound["evidence"]![0]!["value"]!["name"]!.GetValue<string>()); // the rest is left alone

        foreach (var names in new[] { false, true })
        {
            var p = EvidenceProjection.ProjectStored(stored, new AliasMap(), new ShareOptions(names));
            Assert.NotNull(p);                                            // still shared (declared public)
            var json = p!.Value.ToJsonString() + p.Display;
            Assert.DoesNotContain("unins000", json, StringComparison.Ordinal);
            Assert.DoesNotContain("Program Files", json, StringComparison.Ordinal);
            Assert.DoesNotContain("keyName", json, StringComparison.Ordinal);
        }
    }
}
