using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using OptimizationTool.Engine;
using OptimizationTool.Engine.Actions;
using OptimizationTool.Engine.Actions.Scripts;
using OptimizationTool.Engine.Agent;
using OptimizationTool.Engine.Commands;
using OptimizationTool.Tests.Scripts;

namespace OptimizationTool.Tests.Commands;

/// <summary>
/// m9 §21 phase 2 part P: command steps in plans (checklists). Fakes for the guard, the runner, the signature check, the clock
/// and the restore point: no PowerShell starts, nothing on this PC changes, nothing is elevated.
/// </summary>
public sealed class CommandStepPlanTests
{
    // ---------------------------------------------------------------- fakes

    /// <summary>
    /// The guard, faked by markers in the command text: BLOCK, TARGET (blocked by target), HARDWARE (blocked, never hardware),
    /// DANGER, AUTOSTART (danger with the autostart reason), NESTED (danger with the nested_shell reason), RED (deletesForGood), ADMIN (needs admin), RUN:&lt;path&gt; (starts a program from a literal path). Every
    /// command gets the registry tag, and an undo text "UNDO-NET" adds network.
    /// </summary>
    internal sealed class FakeGuard : IStepGuard
    {
        public string Version { get; set; } = "sg-3-test";
        public ConcurrentQueue<string> Assessed { get; } = new();
        public volatile bool JoinedBlocked;
        /// <summary>Final S item 7: a step read after others (never alone) is danger.</summary>
        public volatile bool JoinedDanger;

        public StepAssessment Assess(string command, PsParse parse, ClassifyContext ctx) => Assess(command, 0);

        /// <summary>Final S item 7: one step read after the ones before it: its own markers from <paramref name="fromOffset"/>,
        /// the joined ones (SETX…USEX, LINK…UNDER) when their second half is in the step.</summary>
        public StepAssessment AssessInSequence(string text, PsParse parse, int fromStatement, int fromOffset, ClassifyContext ctx) => Assess(text, fromOffset);

        private StepAssessment Assess(string joined, int from)
        {
            Assessed.Enqueue(joined);
            var command = joined[from..];
            var tags = new List<string> { StepTags.Registry };
            if (command.Contains("UNDO-NET", StringComparison.Ordinal)) tags.Add(StepTags.Network);
            if (command.Contains("RED", StringComparison.Ordinal)) tags.Add(StepTags.DeletesForGood);
            var programs = new List<string>();
            for (var at = command.IndexOf("RUN:", StringComparison.Ordinal); at >= 0; at = command.IndexOf("RUN:", at + 4, StringComparison.Ordinal))
                programs.Add(command[(at + 4)..].Split(' ', '\n')[0]);
            var runs = programs.FirstOrDefault();
            // Joined texts only: SETX then USEX (a variable set in one step, used in a later one) is blocked by target; LINK then
            // UNDER (a link made, then a delete under it) is danger; JoinedBlocked blocks any joined text.
            bool Both(string a, string b) => joined.IndexOf(a, StringComparison.Ordinal) is var i and >= 0 && joined.IndexOf(b, Math.Max(i + 1, from), StringComparison.Ordinal) > i;
            var tier = command.Contains("HARDWARE", StringComparison.Ordinal) || command.Contains("BLOCK", StringComparison.Ordinal)
                       || (JoinedBlocked && joined.Contains('\n')) ? StepTier.Blocked
                : command.Contains("TARGET", StringComparison.Ordinal) || Both("SETX", "USEX") ? StepTier.BlockedByTarget
                : command.Contains("DANGER", StringComparison.Ordinal) || command.Contains("AUTOSTART", StringComparison.Ordinal) || command.Contains("NESTED", StringComparison.Ordinal)
                  || Both("LINK", "UNDER") || (JoinedDanger && from > 0) ? StepTier.Danger
                : StepTier.Allowed;
            return new StepAssessment(tier, tier is StepTier.Blocked or StepTier.BlockedByTarget ? "test_rule"
                    : tier == StepTier.Danger && command.Contains("AUTOSTART", StringComparison.Ordinal) ? StepReasons.Autostart
                    : tier == StepTier.Danger && command.Contains("NESTED", StringComparison.Ordinal) ? StepReasons.NestedShell : null,
                command.Contains("HARDWARE", StringComparison.Ordinal) ? "hardware" : null, tags, command.Contains("ADMIN", StringComparison.Ordinal), runs)
            {
                Programs = programs,
            };
        }
    }

    internal sealed class FakeRunner : ICommandStepRunner
    {
        public ConcurrentQueue<string> Ran { get; } = new();
        public Func<CommandStepRun, CancellationToken, Task<CommandRunResult>>? Behave { get; set; }
        public Action<CommandStepRun>? OnRun { get; set; }
        public ConcurrentQueue<string> Folders { get; } = new();
        public ConcurrentQueue<string> Removed { get; } = new();
        public ConcurrentQueue<string?> RanIn { get; } = new();
        public bool RefuseFolder { get; set; }
        private int _folders;

        /// <summary>The environment a step runs with (§21 final R: the program check uses its PATH). Never this PC's.</summary>
        public Dictionary<string, string> Environment { get; } = new(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = @"C:\Fake\Windows\system32;C:\Fake\Tools", ["PATHEXT"] = ".COM;.EXE;.BAT;.CMD",
        };

        public IReadOnlyDictionary<string, string>? EnvironmentFor(string folder) => Environment;

        public IPlanFolder CreateFolder()
        {
            if (RefuseFolder) throw new IOException("No folder.");
            var path = @"C:\Fake\OptimusCommands\w-" + Interlocked.Increment(ref _folders);
            Folders.Enqueue(path);
            return new Folder(this, path);
        }

        private sealed class Folder(FakeRunner owner, string path) : IPlanFolder
        {
            public string Path => path;
            public void Dispose() => owner.Removed.Enqueue(path);
        }

        public async Task<CommandRunResult> RunAsync(CommandStepRun run, CancellationToken ct)
        {
            Ran.Enqueue(run.Command);
            RanIn.Enqueue(run.Folder);
            OnRun?.Invoke(run);
            if (Behave is { } b) return await b(run, ct);
            return new CommandRunResult(run.Command.Contains("FAIL", StringComparison.Ordinal) ? CommandRunState.Done : CommandRunState.Done,
                run.Command.Contains("FAIL", StringComparison.Ordinal) ? 1 : 0, "ran " + run.Command + "\nuser jamie here", false, null);
        }
    }

    /// <summary>
    /// The whole-plan parser, faked: no PowerShell. A joined text is parsed line by line from <see cref="Parses"/> (texts with
    /// fixture parses) and the statements concatenated, as the real parser reads lines joined by a line break; anything else
    /// is Unavailable (the fake guard reads markers in the text only).
    /// </summary>
    internal sealed class FakeParser : IStepParser
    {
        public bool Available { get; set; } = true;
        public int Opens;
        public ConcurrentQueue<string> Parsed { get; } = new();
        public Dictionary<string, PsParse> Parses { get; } = new(StringComparer.Ordinal);
        public ClassifyContext Context { get; set; } = Ctx;
        public Action<int>? OnOpen { get; set; }

        public Task<IStepParseSession?> OpenAsync(CancellationToken ct)
        {
            var n = Interlocked.Increment(ref Opens);
            OnOpen?.Invoke(n);
            return Task.FromResult<IStepParseSession?>(Available ? new Session(this) : null);
        }

        private sealed class Session(FakeParser owner) : IStepParseSession
        {
            public ClassifyContext Context => owner.Context;

            public Task<PsParse> ParseAsync(string text, CancellationToken ct)
            {
                owner.Parsed.Enqueue(text);
                var parts = text.Split('\n').Select(l => owner.Parses.TryGetValue(l, out var p) ? p : null).ToList();
                if (parts.Any(p => p?.Ast is null)) return Task.FromResult(PsParse.Unavailable);
                var first = parts[0]!.Ast!;
                return Task.FromResult(new PsParse(first with { Statements = [.. parts.SelectMany(p => p!.Ast!.Statements)] }, []));
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    internal sealed class FakeZones : IDownloadZones
    {
        public ConcurrentDictionary<string, int> Zones { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int? ZoneOf(string path) => Zones.TryGetValue(path, out var z) ? z : null;
    }

    internal sealed class FakeSignatures : IProgramSignatures
    {
        public ConcurrentDictionary<string, (DateTimeOffset Changed, string Status)> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, int> Holding { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentBag<string> Locked { get; } = [];
        public int Verified;

        public HeldProgramResult Open(string path)
        {
            if (Locked.Contains(path)) return new HeldProgramResult(null, HeldProgramResult.Locked);
            if (!Files.TryGetValue(path, out var f)) return new HeldProgramResult(null, HeldProgramResult.Missing);
            Holding.AddOrUpdate(path, 1, (_, n) => n + 1);
            return new HeldProgramResult(new Held(this, path, f.Changed), null);
        }

        public ProgramSignatureResult Verify(IHeldProgram held)
        {
            Interlocked.Increment(ref Verified);
            Assert.True(IsHeld(held.Path), "the check reads a held file");
            var status = Files[held.Path].Status;
            return new ProgramSignatureResult(status, status == ProgramSignatureResult.Signed ? "Contoso Ltd" : null);
        }

        public bool IsHeld(string path) => Holding.TryGetValue(path, out var n) && n > 0;

        private sealed class Held(FakeSignatures owner, string path, DateTimeOffset changed) : IHeldProgram
        {
            private int _disposed;
            public string Path => path;
            public DateTimeOffset LastChanged => changed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.Holding.AddOrUpdate(path, 0, (_, n) => n - 1);
            }
        }
    }

    private static readonly DateTimeOffset T0 = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    private sealed record Rig(TestHost Host, Client C, FakeGuard Guard, FakeRunner Runner, FakeSignatures Signatures, FakeRestorePoint RestorePoint, ManualTime Clock,
        FakeParser Parser, FakeZones Zones) : IAsyncDisposable
    {
        public ActionService Actions => Host.Server.Engine.Actions;
        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }

    private static async Task<Rig> Start(bool runner = true, bool guard = true, bool restorePoint = true, AgentOptions? agent = null, bool withModules = false,
        IStepGuard? realGuard = null, IActionHandler[]? extra = null)
    {
        var pc = new FakeSettings().Set("a", "off").Set("b", "off");
        var g = new FakeGuard();
        var run = new FakeRunner();
        var sig = new FakeSignatures();
        var parser = new FakeParser();
        var zones = new FakeZones();
        var rp = new FakeRestorePoint { Available = restorePoint };
        var clock = new ManualTime(T0);
        var host = TestHost.StartActions([new FakeActionModule([new FakeSettingHandler(pc), new FakeSettingHandler(pc, "service.disable", privilege: "admin"), .. extra ?? []])],
            withModules ? FakeAudit.Modules(new FakeWorld(), new CollectorOptions(), sampler: false) : null,
            time: clock, agent: agent, scripts: new ScriptOptions { RestorePoint = rp },
            commandSteps: new CommandStepOptions
            {
                Guard = realGuard ?? (guard ? g : null), Runner = runner ? run : null, Signatures = sig, Parser = parser, Zones = zones,
                Map = () => PlaceholderMap.FromIdentity(new ScrubIdentity(["jamie"], ["DESKTOP-K7Q2"], [@"C:\Users\jamie"])),
                PauseLimit = TimeSpan.FromSeconds(20),
            });
        return new Rig(host, await host.ConnectAsync(minor: 3), g, run, sig, rp, clock, parser, zones);
    }

    private static readonly ClassifyContext Ctx = new(CommandManifest.Default, null, () => T0);

    internal static FixStepRequest Cmd(string command, string? undoCommand = null, bool admin = false, int[]? needs = null, string title = "A step") =>
        new("", null, null, null)
        {
            Command = new CommandStepInput(title, "Changes something.", command, undoCommand, undoCommand is null ? "no" : "yes", admin,
                PsParse.Unavailable, undoCommand is null ? null : PsParse.Unavailable, Ctx, null),
            Needs = needs ?? [],
        };

    private static FixStepRequest Change(string id, int[]? needs = null, string actionId = "setting.set") =>
        new(actionId, new JsonObject { ["settingId"] = id, ["value"] = "on" }, null, null) { Needs = needs ?? [] };

    private static Task<JsonObject> Propose(Rig r, params FixStepRequest[] steps) =>
        r.Actions.CreateFixAsync("Fix the network", "The adapter is stuck.", "Claude", steps, null, RequestedBy.User);

    /// <summary>operation.continue as the shell sends it after a native confirmation (§21 review D4).</summary>
    internal static JsonObject Go(JsonObject op, int n, string confirm) => new() { ["operationId"] = op.Str("operationId"), ["n"] = n, ["confirm"] = confirm };

    private static JsonObject TickedParams(JsonObject plan, int[] ticked, bool restorePoint = false) => new()
    {
        ["planId"] = plan.Str("planId"), ["ticked"] = new JsonArray([.. ticked.Select(n => (JsonNode?)n)]), ["restorePoint"] = restorePoint,
    };

    private static async Task<JsonObject> Approve(Rig r, JsonObject plan, int[] ticked, bool restorePoint = false)
    {
        var nonce = (await r.C.Call("action.challenge", TickedParams(plan, ticked, restorePoint))).Str("nonce");
        var p = TickedParams(plan, ticked, restorePoint);
        p["planHash"] = plan.Str("planHash");
        p["nonce"] = nonce;
        return await r.C.Call("action.approve", p);
    }

    private static async Task<JsonObject> Ended(Rig r, string operationId, params string[] states)
    {
        states = states.Length == 0 ? ["done", "partial", "failed", "stopped"] : states;
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            var op = await r.C.Call("operation.get", new JsonObject { ["operationId"] = operationId });
            if (states.Contains(op.Str("state"))) return op;
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Operation stayed {op.Str("state")}.");
            await Task.Delay(10);
        }
    }

    private static async Task Until(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The condition did not become true.");
            await Task.Delay(10);
        }
    }

    private static string[] States(JsonObject op) => [.. op["steps"]!.AsArray().Select(s => s.Str("state"))];

    private static JsonObject StepOf(JsonObject plan, int n) => plan["steps"]!.AsArray().OfType<JsonObject>().Single(s => (int)s["n"]! == n);

    // ---------------------------------------------------------------- shapes

    [Fact]
    public async Task Shape_AChecklistKeepsTheAIsOrder_WithTheHostsTagsTierAndAdmin_OverTheCommandAndItsUndo()
    {
        await using var r = await Start();
        var plan = await Propose(r,
            Cmd("Disable-NetAdapter -Name Wi-Fi", "Enable-NetAdapter UNDO-NET"),
            Change("a"),
            Cmd("Remove-Item C:\\temp\\x RED"),
            Cmd("Remove-Item $x DANGER"));
        Assert.Equal("checklist", plan.Str("kind"));
        Assert.Equal("awaiting_user", plan.Str("status"));
        Assert.Equal(["command", "change", "command", "command"], plan["steps"]!.AsArray().Select(s => s.Str("kind")));
        Assert.Equal([1, 2, 3, 4], plan["steps"]!.AsArray().Select(s => (int)s!["n"]!));

        var first = StepOf(plan, 1);
        Assert.Equal("Disable-NetAdapter -Name Wi-Fi", first.Str("command")); // shown exactly as it will run
        Assert.Equal(["registry", "network"], first["tags"]!.AsArray().Select(t => t!.GetValue<string>())); // the undo command's tags too
        Assert.Equal("allowed", first.Str("tier"));
        Assert.False((bool)first["admin"]!);
        Assert.Equal(ActionService.Sha256("Disable-NetAdapter -Name Wi-Fi"), first.Str("commandSha256"));
        Assert.Equal(ActionService.Sha256("Enable-NetAdapter UNDO-NET"), first.Str("undoSha256"));
        Assert.Null(first["refused"]);
        Assert.Equal("change", StepOf(plan, 2).Str("kind"));
        Assert.Contains("deletesForGood", StepOf(plan, 3)["tags"]!.AsArray().Select(t => t!.GetValue<string>()));
        Assert.Equal("danger", StepOf(plan, 4).Str("tier"));
        Assert.Contains("unknownTarget", StepOf(plan, 4)["tags"]!.AsArray().Select(t => t!.GetValue<string>()));
        Assert.Equal(4, (int)plan["runnable"]!);
        Assert.Equal("sg-3-test", plan.Str("guardVersion"));
        Assert.True((bool)plan["restorePoint"]!["available"]!);
        Assert.Equal(ActionService.HashChecklist(plan), plan.Str("planHash"));
        Assert.Equal("Disable-NetAdapter -Name Wi-Fi", r.Guard.Assessed.First());
        Assert.Contains("Enable-NetAdapter UNDO-NET", r.Guard.Assessed);
        SchemaTests.AssertValid("action-plan", plan);
    }

    [Fact]
    public async Task Shape_Round2_ADangerStepCarriesTheGuardsReason_AndAnOverLongCommandIsNeverTooLong()
    {
        await using var r = await Start();
        var plan = await Propose(r,
            Cmd("Set-ItemProperty Run AUTOSTART"),
            Cmd("Remove-Item $x DANGER"),
            Cmd("Get-Date"),
            new FixStepRequest("", null, null, null)
            {
                Command = new CommandStepInput("Long", "Prints a lot.", "Write-Output x", null, "no", false, PsParse.Unavailable, null, Ctx, CommandReasons.TooLarge),
                Needs = [],
            });
        // Design v113 item 5: the reason the design has words for; any other danger keeps the old badge (no reason).
        Assert.Equal(("danger", "autostart"), (StepOf(plan, 1).Str("tier"), StepOf(plan, 1).Str("dangerReason")));
        Assert.Equal("danger", StepOf(plan, 2).Str("tier"));
        Assert.Null(StepOf(plan, 2)["dangerReason"]);
        Assert.Null(StepOf(plan, 3)["dangerReason"]);
        Assert.Equal("tooLong", StepOf(plan, 4).Str("never"));
        Assert.Equal(CommandReasons.TooLarge, StepOf(plan, 4)["refused"]!.Str("code"));
        SchemaTests.AssertValid("action-plan", plan);
    }

    [Fact]
    public async Task S37_ADangerReasonWithoutItsOwnWordsReadsAsAnUnknownChange_NotAsDeleting()
    {
        await using var r = await Start();
        var plan = await Propose(r, Cmd("powershell -Command $x NESTED"), Cmd("Remove-Item $x DANGER"));
        Assert.Equal(("danger", "unknown_change"), (StepOf(plan, 1).Str("tier"), StepOf(plan, 1).Str("dangerReason")));
        Assert.Null(StepOf(plan, 2)["dangerReason"]); // an unknown target keeps "Can't tell what it deletes"
        foreach (var why in new[] { StepReasons.NotShown, StepReasons.CommandName, StepReasons.DynamicMember, StepReasons.NestedShell, StepReasons.Alias })
            Assert.Equal(StepReasons.UnknownChange, ActionService.DangerReason(View(why)));
        Assert.Null(ActionService.DangerReason(View(StepReasons.TargetUnknown)));
        Assert.Equal(StepReasons.Autostart, ActionService.DangerReason(View(StepReasons.Autostart)));

        static StepGuardView View(string reason) =>
            StepGuardView.Combine(new StepAssessment(StepTier.Danger, reason, null, [StepTags.Danger], false, null), null);
    }

    private sealed class FakeBin : OptimizationTool.Windows.Actions.Cleanup.IRecycleBin
    {
        public int Emptied;
        public OptimizationTool.Windows.Actions.Cleanup.RecycleBinInfo? Query() => new(3, 4096);
        public int Empty() { Emptied++; return 0; }
    }

    /// <summary>
    /// §21 review D1: a ready-made change inside a checklist carries the red tags of its handler's flags, so the window rule
    /// sees it. Get-Date plus cleanup.empty_recycle_bin: the bin step reads irreversible and unsaved (red), never no tags.
    /// </summary>
    [Fact]
    public async Task ChangeStep_CarriesTheRedTagsOfItsHandlersFlags_SoTheWindowRuleSeesIt()
    {
        var bin = new FakeBin();
        await using var r = await Start(extra: [new OptimizationTool.Windows.Actions.Cleanup.EmptyRecycleBinHandler(bin)]);
        var plan = await Propose(r, Cmd("Get-Date"), new FixStepRequest("cleanup.empty_recycle_bin", null, null, null));
        var change = StepOf(plan, 2);
        Assert.Equal("change", change.Str("kind"));
        Assert.Null(change["refused"]);
        var tags = change["tags"]!.AsArray().Select(t => t!.GetValue<string>()).ToList();
        Assert.Equal([StepTags.Irreversible, StepTags.Unsaved], tags);
        Assert.All(tags, t => Assert.Contains(t, StepTags.Red));
        Assert.Equal(["Can’t be undone", "May lose unsaved work"], StepBadgeWords.RedWords(tags));
        Assert.Equal(ActionService.HashChecklist(plan), plan.Str("planHash")); // the tags are inside the hashed plan
        Assert.Equal(0, bin.Emptied);
        SchemaTests.AssertValid("action-plan", plan);
    }

    [Fact]
    public void ChangeTags_MapEveryFlag_RedOnlyForIrreversibleAndDataLoss()
    {
        var step = new JsonObject { ["flags"] = OptimizationTool.Engine.Json.Array(ActionFlags.All) };
        var tags = ActionService.ChangeTags(step).Select(t => t!.GetValue<string>()).ToList();
        Assert.Equal([StepTags.Irreversible, StepTags.Unsaved, StepTags.Program, StepTags.Restart, StepTags.SignOut, StepTags.Network, StepTags.Slow], tags);
        Assert.Equal([StepTags.Irreversible, StepTags.Unsaved], tags.Where(StepTags.Red.Contains));
        Assert.Empty(ActionService.ChangeTags(new JsonObject { ["flags"] = new JsonArray() }));
    }

    [Fact]
    public async Task Shape_RefusedSteps_TheirDependants_AdminSteps_AndAPlanWhereNothingRuns()
    {
        await using var r = await Start();
        var plan = await Propose(r,
            Cmd("Set-Fan HARDWARE"),
            Cmd("Remove-Item C:\\Windows -Recurse TARGET"),
            Cmd("Set-Thing", needs: [1]),
            Cmd("Set-Other ADMIN"),
            Cmd("Set-Fine", admin: true),
            Change("a", actionId: "service.disable"),
            Cmd("Set-Ok"));
        // More than 6 steps is too large (the dialog cap); keep to six.
        Assert.Equal("ineligible", plan.Str("status"));
        Assert.Equal("too_large", plan["ineligible"].Str("code"));

        plan = await Propose(r,
            Cmd("Set-Fan HARDWARE"),
            Cmd("Remove-Item C:\\Windows -Recurse TARGET"),
            Cmd("Set-Thing", needs: [1]),
            Cmd("Set-Other ADMIN"),
            Cmd("Set-Fine", admin: true),
            Cmd("Set-Ok"));
        Assert.Equal("awaiting_user", plan.Str("status"));
        Assert.Equal("hardware", StepOf(plan, 1).Str("never"));
        Assert.Equal("test_rule", StepOf(plan, 1)["refused"].Str("code"));
        Assert.Equal(ChecklistWords.Hardware, StepOf(plan, 1)["refused"].Str("message"));
        Assert.Equal("blockedByTarget", StepOf(plan, 2).Str("tier"));
        Assert.Equal(ChecklistWords.BlockedByTarget, StepOf(plan, 2)["refused"].Str("message"));
        Assert.Equal(ActionService.NeedsRefused, StepOf(plan, 3)["refused"].Str("code"));
        Assert.True((bool)StepOf(plan, 4)["admin"]!); // the guard's minimum
        // §21 P3H: administrator command steps need the helper's plan session; without administrator actions they are refused.
        Assert.Equal(ActionService.AdminUnavailable, StepOf(plan, 4)["refused"].Str("code"));
        Assert.Equal(ActionService.AdminUnavailable, StepOf(plan, 5)["refused"].Str("code")); // the AI's flag
        Assert.Null(StepOf(plan, 6)["refused"]);
        Assert.Equal(1, (int)plan["runnable"]!);

        // A ready-made administrator change in a plan with commands stays refused (only administrator COMMAND steps run in the helper).
        var mixed = await Propose(r, Change("a", actionId: "service.disable"), Cmd("Set-Ok"));
        Assert.Equal(ActionService.AdminStepsLater, StepOf(mixed, 1)["refused"].Str("code"));

        var none = await Propose(r, Cmd("BLOCK one"), Cmd("Set-Thing", needs: [1]));
        Assert.Equal("ineligible", none.Str("status"));
        Assert.Equal(ActionService.NothingRuns, none["ineligible"].Str("code"));
        Assert.Equal(2, none["steps"]!.AsArray().Count); // kept, so the checklist can show them
        Assert.Equal(2, none["ineligible"]!["steps"]!.AsArray().Count);
        Assert.Equal("ineligible", (await r.C.Fails("action.challenge", TickedParams(none, [1]))).ErrorData.Str("reason"));
        Assert.Empty(r.Runner.Ran);
    }

    [Fact]
    public async Task Shape_WithoutTheGuard_TheFailClosedStubRefusesEveryCommand_AndWithoutARunnerTheyAreUnavailable()
    {
        await using (var r = await Start(guard: false))
        {
            var plan = await Propose(r, Cmd("Get-Date"));
            Assert.Equal("ineligible", plan.Str("status"));
            Assert.Equal(FailClosedStepGuard.Reason, StepOf(plan, 1)["refused"].Str("code"));
            Assert.Equal("sg-3-unavailable", plan.Str("guardVersion"));
        }
        await using (var r = await Start(runner: false))
        {
            var plan = await Propose(r, Cmd("Get-Date"));
            Assert.Equal("unavailable", StepOf(plan, 1)["refused"].Str("code"));
        }
    }

    // ---------------------------------------------------------------- hash

    [Fact]
    public async Task Hash_CoversTheTickedCommandsBytes_TheUndoBytes_TheGuardVersion_AndTheRestorePointTick()
    {
        await using var r = await Start();
        var plan = await Propose(r, Cmd("Set-A", "Undo-A"), Cmd("Set-B", "Undo-B"), Cmd("Set-C"));
        var both = ActionService.TickedHash(plan, [1, 2], false, "sg-3-test");
        Assert.Equal(both, ActionService.TickedHash(plan, [2, 1], false, "sg-3-test")); // the set, in step order
        Assert.NotEqual(both, ActionService.TickedHash(plan, [1, 3], false, "sg-3-test"));
        Assert.NotEqual(both, ActionService.TickedHash(plan, [1, 2], true, "sg-3-test"));
        Assert.NotEqual(both, ActionService.TickedHash(plan, [1, 2], false, "sg-3-other"));

        var changedUndo = (JsonObject)plan.DeepClone();
        StepOf(changedUndo, 2)["undoCommand"] = "Undo-B ";
        Assert.NotEqual(both, ActionService.TickedHash(changedUndo, [1, 2], false, "sg-3-test"));
        Assert.Equal(ActionService.TickedHash(plan, [1, 3], false, "sg-3-test"), ActionService.TickedHash(changedUndo, [1, 3], false, "sg-3-test")); // step 2 unticked: its bytes do not count
        var changedCommand = (JsonObject)plan.DeepClone();
        StepOf(changedCommand, 1)["command"] = "Set-A\u00a0";
        Assert.NotEqual(both, ActionService.TickedHash(changedCommand, [1, 2], false, "sg-3-test"));
        Assert.NotEqual(plan.Str("planHash"), ActionService.HashChecklist(changedCommand));

        // The operation records the approval hash; a guard version change before approval makes the plan stale.
        var op = await Approve(r, plan, [1, 2]);
        Assert.Null(op["approvalHash"]); // never sent to the app
        await Ended(r, op.Str("operationId"));
        var stored = r.Host.Server.Engine.Store.Read(db => db.Scalar("SELECT body FROM operations WHERE operation_id = $o", ("$o", op.Str("operationId"))) as string)!;
        Assert.Equal(both, JsonNode.Parse(stored)!.Str("approvalHash"));

        var later = await Propose(r, Cmd("Set-D"));
        var nonce = (await r.C.Call("action.challenge", TickedParams(later, [1]))).Str("nonce");
        r.Guard.Version = "sg-3-next";
        var p = TickedParams(later, [1]);
        p["planHash"] = later.Str("planHash");
        p["nonce"] = nonce;
        Assert.Equal("stale_plan", (await r.C.Fails("action.approve", p)).ErrorData.Str("reason"));
    }

    // ---------------------------------------------------------------- approval: ticks and needs

    [Fact]
    public async Task Needs_TheHostRefusesATickedStepWithoutTheStepItNeeds_AndTheApprovalMustMatchTheChallenge()
    {
        await using var r = await Start();
        var plan = await Propose(r, Cmd("Download RUN:x"), Cmd("Install", needs: [1]), Cmd("BLOCK it"));
        var e = await r.C.Fails("action.challenge", TickedParams(plan, [2]));
        Assert.Equal(-32602, e.Code);
        Assert.Equal("needs", e.ErrorData.Str("reason"));
        Assert.Equal("refused", (await r.C.Fails("action.challenge", TickedParams(plan, [1, 3]))).ErrorData.Str("reason"));
        Assert.Equal("unknown_step", (await r.C.Fails("action.challenge", TickedParams(plan, [9]))).ErrorData.Str("reason"));
        Assert.Equal("ticked", (await r.C.Fails("action.challenge", new JsonObject { ["planId"] = plan.Str("planId") })).ErrorData.Str("field"));

        // The approve must name the challenged ticks.
        var nonce = (await r.C.Call("action.challenge", TickedParams(plan, [1, 2]))).Str("nonce");
        var other = TickedParams(plan, [1]);
        other["planHash"] = plan.Str("planHash");
        other["nonce"] = nonce;
        Assert.Equal("invalid_nonce", (await r.C.Fails("action.approve", other)).ErrorData.Str("reason"));
        Assert.Empty(r.Runner.Ran);

        // A restore point only when the plan offers one.
        await using var noRp = await Start(restorePoint: false);
        var p2 = await Propose(noRp, Cmd("Set-A"));
        Assert.Equal("restorePoint", (await noRp.C.Fails("action.challenge", TickedParams(p2, [1], restorePoint: true))).ErrorData.Str("field"));
    }

    // ---------------------------------------------------------------- run

    [Fact]
    public async Task Run_ExactlyTheTickedSteps_InOrder_WithTheOneFilteredOutput()
    {
        await using var r = await Start();
        var plan = await Propose(r, Cmd("Step-One"), Cmd("Step-Two"), Change("a"), Cmd("Step-Four"));
        var op = await Approve(r, plan, [1, 3, 4]);
        Assert.Equal("checklist", op.Str("kind"));
        var done = await Ended(r, op.Str("operationId"));
        Assert.Equal("done", done.Str("state"));
        Assert.Equal(["Step-One", "Step-Four"], r.Runner.Ran);
        Assert.Equal(["done", "notTicked", "verified", "done"], States(done));
        var first = done["steps"]!.AsArray()[0]!;
        Assert.Equal(0, (int)first["exitCode"]!);
        Assert.Contains("<user>", first.Str("output")); // the same filter: the user's name is a placeholder
        Assert.DoesNotContain("jamie", first.Str("output"));
        var stored = await r.C.Call("action.get", new JsonObject { ["planId"] = plan.Str("planId") });
        Assert.Equal("done", stored.Str("status"));
        SchemaTests.AssertValid("operation", done);
        SchemaTests.AssertValid("action-plan", stored);
    }

    [Fact]
    public async Task Folder_EveryStepOfARunWorksInOneFreshScratchFolder_RemovedAtTheEnd_AndWithoutOneNothingRuns()
    {
        await using var r = await Start();
        var plan = await Propose(r, Cmd("Step-One"), Cmd("Step-Two"));
        var done = await Ended(r, (await Approve(r, plan, [1, 2])).Str("operationId"));
        Assert.Equal("done", done.Str("state"));
        var folder = Assert.Single(r.Runner.Folders);
        Assert.Equal([folder, folder], r.Runner.RanIn); // one folder per plan, the same for each step
        Assert.Equal([folder], r.Runner.Removed);

        // The next plan gets a new one.
        var next = await Propose(r, Cmd("Step-Three"));
        await Ended(r, (await Approve(r, next, [1])).Str("operationId"));
        Assert.Equal(2, r.Runner.Folders.Count);
        Assert.NotEqual(folder, r.Runner.RanIn.Last());
        Assert.Equal(2, r.Runner.Removed.Count);

        // A plan of catalog changes only needs none.
        var changes = await Propose(r, Change("a"), Cmd("Step-Four"));
        await Ended(r, (await Approve(r, changes, [1])).Str("operationId"));
        Assert.Equal(2, r.Runner.Folders.Count);

        // No folder: nothing runs.
        r.Runner.RefuseFolder = true;
        var refused = await Propose(r, Cmd("Never"));
        var failed = await Ended(r, (await Approve(r, refused, [1])).Str("operationId"));
        Assert.Equal("failed", failed.Str("state"));
        Assert.Equal(ActionService.FolderUnavailable, failed["error"].Str("code"));
        Assert.Equal(["skipped"], States(failed));
        Assert.DoesNotContain("Never", r.Runner.Ran);
        SchemaTests.AssertValid("operation", failed);
    }

    [Fact]
    public async Task Run_AFailedStepStopsTheRest_PartialOrFailed()
    {
        await using var r = await Start();
        var plan = await Propose(r, Cmd("Step-One"), Cmd("Step-FAIL"), Cmd("Step-Three"));
        var partial = await Ended(r, (await Approve(r, plan, [1, 2, 3])).Str("operationId"));
        Assert.Equal("partial", partial.Str("state"));
        Assert.Equal(["done", "failed", "skipped"], States(partial));
        Assert.Equal("exit_code", partial["steps"]!.AsArray()[1]!["error"].Str("code"));
        Assert.Equal(2, (int)partial["error"]!["n"]!);
        Assert.DoesNotContain("Step-Three", r.Runner.Ran);

        var failing = await Propose(r, Cmd("First-FAIL"), Cmd("Never"));
        var failed = await Ended(r, (await Approve(r, failing, [1, 2])).Str("operationId"));
        Assert.Equal("failed", failed.Str("state"));
        Assert.Equal(["failed", "skipped"], States(failed));
        Assert.DoesNotContain("Never", r.Runner.Ran);
    }

    [Fact]
    public async Task Run_AFailingRestorePointRunsNothing_AndAMadeOneRunsFirst()
    {
        await using var r = await Start();
        r.RestorePoint.Result = "failed";
        var plan = await Propose(r, Cmd("Step-One"));
        var failed = await Ended(r, (await Approve(r, plan, [1], restorePoint: true)).Str("operationId"));
        Assert.Equal("failed", failed.Str("state"));
        Assert.Equal("no_restore_point", failed["error"].Str("code"));
        Assert.Equal("failed", failed["restorePoint"].Str("result"));
        Assert.Equal(["skipped"], States(failed));
        Assert.Empty(r.Runner.Ran);

        r.RestorePoint.Result = "created";
        var again = await Propose(r, Cmd("Step-One"));
        var done = await Ended(r, (await Approve(r, again, [1], restorePoint: true)).Str("operationId"));
        Assert.Equal("done", done.Str("state"));
        Assert.Equal("created", done["restorePoint"].Str("result"));
        Assert.Equal(2, r.RestorePoint.Calls);
    }

    [Fact]
    public async Task Run_StopEndsTheRunningStep_AndNothingAfterIt()
    {
        await using var r = await Start();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        r.Runner.Behave = async (run, ct) =>
        {
            if (run.Command != "Slow") return new CommandRunResult(CommandRunState.Done, 0, "", false, null);
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { return new CommandRunResult(CommandRunState.Stopped, null, "", false, null); }
            return new CommandRunResult(CommandRunState.Done, 0, "", false, null);
        };
        var plan = await Propose(r, Cmd("Slow"), Cmd("After"));
        var op = await Approve(r, plan, [1, 2]);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await r.C.Call("operation.stop", new JsonObject { ["operationId"] = op.Str("operationId") });
        var stopped = await Ended(r, op.Str("operationId"));
        Assert.Equal("stopped", stopped.Str("state"));
        Assert.Equal(["failed", "skipped"], States(stopped));
        Assert.Equal("stopped", stopped["steps"]!.AsArray()[0]!["error"].Str("code"));
        Assert.DoesNotContain("After", r.Runner.Ran);
    }

    // ---------------------------------------------------------------- the downloaded-installer rule

    [Fact]
    public async Task Signature_AnUnsignedFileChangedAfterApproval_PausesThePlan_RunItAnywayContinues_AndTheFileIsHeldWhileItRuns()
    {
        await using var r = await Start();
        const string setup = @"C:\Users\jamie\Downloads\setup.exe";
        var heldDuringRun = false;
        r.Runner.OnRun = run => { if (run.Command.Contains("RUN:", StringComparison.Ordinal)) heldDuringRun = r.Signatures.IsHeld(setup); };
        var plan = await Propose(r, Cmd("Invoke-WebRequest -OutFile x"), Cmd($"Start-Process RUN:{setup}", needs: [1]));
        // The download step "writes" the file after the approval (the host's own clock at approval is T0).
        r.Runner.Behave = (run, _) =>
        {
            if (run.Command.StartsWith("Invoke-WebRequest", StringComparison.Ordinal))
                r.Signatures.Files[setup] = (T0.AddMinutes(1), ProgramSignatureResult.Unsigned);
            return Task.FromResult(new CommandRunResult(CommandRunState.Done, 0, "", false, null));
        };
        var op = await Approve(r, plan, [1, 2]);
        var paused = await Ended(r, op.Str("operationId"), "paused");
        Assert.Equal(["done", "paused"], States(paused));
        Assert.Equal("unsigned", paused["steps"]!.AsArray()[1]!["signature"].Str("status"));
        Assert.Equal("setup.exe", paused["steps"]!.AsArray()[1]!["signature"].Str("file"));
        Assert.Equal("paused", (await r.C.Call("action.get", new JsonObject { ["planId"] = plan.Str("planId") })).Str("status"));
        Assert.True(r.Signatures.IsHeld(setup)); // held from the check, through the pause
        Assert.Single(r.Runner.Ran);

        // §21 review D4: the host goes on only with the native confirmation that fits its own step (the shell's, for a
        // step without administrator rights); the wrong step or the helper's word is refused, and nothing runs.
        Assert.Equal("not_confirmed", (await r.C.Fails("operation.continue", Go(op, 2, "helper"))).ErrorData.Str("reason"));
        Assert.Equal("not_paused", (await r.C.Fails("operation.continue", Go(op, 1, "shell"))).ErrorData.Str("reason"));
        await r.C.Fails("operation.continue", new JsonObject { ["operationId"] = op.Str("operationId") }); // no n, no confirm
        Assert.Single(r.Runner.Ran);
        await r.C.Call("operation.continue", Go(op, 2, "shell"));
        var done = await Ended(r, op.Str("operationId"));
        Assert.Equal("done", done.Str("state"));
        Assert.True(heldDuringRun);
        Assert.False(r.Signatures.IsHeld(setup)); // released once the step ended
        Assert.Equal("not_paused", (await r.C.Fails("operation.continue", Go(op, 2, "shell"))).ErrorData.Str("reason"));
    }

    [Fact]
    public async Task Signature_ARelativeProgram_IsCheckedInThePlansScratchFolder()
    {
        // §21 review B4 × C3: the guard lists .\setup.exe; the host checks it where the user step runs, its scratch folder.
        await using var r = await Start();
        var plan = await Propose(r, Cmd("Invoke-WebRequest -OutFile x"), Cmd(@"Start-Process RUN:.\setup.exe", needs: [1]));
        string? setup = null;
        r.Runner.Behave = (run, _) =>
        {
            if (run.Command.StartsWith("Invoke-WebRequest", StringComparison.Ordinal))
            {
                setup = run.Folder + @"\setup.exe";
                r.Signatures.Files[setup] = (T0.AddMinutes(1), ProgramSignatureResult.Unsigned);
            }
            return Task.FromResult(new CommandRunResult(CommandRunState.Done, 0, "", false, null));
        };
        var op = await Approve(r, plan, [1, 2]);
        var paused = await Ended(r, op.Str("operationId"), "paused");
        Assert.Equal(["done", "paused"], States(paused));
        Assert.Equal("setup.exe", paused["steps"]!.AsArray()[1]!["signature"].Str("file"));
        Assert.StartsWith(@"C:\Fake\OptimusCommands\w-", setup);
        Assert.True(r.Signatures.IsHeld(setup!));
        await r.C.Call("operation.stop", new JsonObject { ["operationId"] = op.Str("operationId") });
        await Ended(r, op.Str("operationId"));
    }

    // ---------------------------------------------------------------- §21 final R: the check and the launch use the same resolver

    [Fact]
    public async Task FinalR_Item3_AProgramDownloadedAndStartedInOneStep_FailsTheStepBeforeAnythingRuns()
    {
        await using var r = await Start();
        var plan = await Propose(r, Cmd(@"Invoke-WebRequest -OutFile .\setup.exe; Start-Process RUN:.\setup.exe"));
        var op = await Ended(r, (await Approve(r, plan, [1])).Str("operationId"));
        Assert.Equal(["failed"], States(op));
        Assert.Equal("program_missing", op["steps"]!.AsArray()[0]!["error"].Str("code"));
        Assert.Empty(r.Runner.Ran);
    }

    [Fact]
    public async Task FinalR_Item5_ABareProgramIsFoundOnTheStepsPath_AndChecked()
    {
        await using var r = await Start();
        const string tool = @"C:\Fake\Tools\vendor-tool.exe";
        r.Signatures.Files[tool] = (T0.AddMinutes(1), ProgramSignatureResult.Unsigned);
        var plan = await Propose(r, Cmd("RUN:vendor-tool.exe /S"));
        var op = await Approve(r, plan, [1]);
        var paused = await Ended(r, op.Str("operationId"), "paused");
        Assert.Equal("vendor-tool.exe", paused["steps"]!.AsArray()[0]!["signature"].Str("file"));
        Assert.True(r.Signatures.IsHeld(tool));
        Assert.Empty(r.Runner.Ran);
        await r.C.Call("operation.stop", new JsonObject { ["operationId"] = op.Str("operationId") });
        await Ended(r, op.Str("operationId"));
    }

    [Fact]
    public async Task FinalR_Item5_ABareProgramFoundNowhere_NeverRuns()
    {
        await using var r = await Start();
        var plan = await Propose(r, Cmd("RUN:vendor-tool.exe /S"));
        var op = await Ended(r, (await Approve(r, plan, [1])).Str("operationId"));
        Assert.Equal("program_unresolved", op["steps"]!.AsArray()[0]!["error"].Str("code"));
        Assert.Empty(r.Runner.Ran);
    }

    [Fact]
    public async Task FinalR_Item6_AProgramInASubfolderIsCheckedThere()
    {
        await using var r = await Start();
        var plan = await Propose(r, Cmd("Invoke-WebRequest -OutFile sub"), Cmd(@"RUN:.\sub\setup.exe", needs: [1]));
        string? setup = null;
        r.Runner.Behave = (run, _) =>
        {
            if (run.Command.StartsWith("Invoke-WebRequest", StringComparison.Ordinal))
            {
                setup = run.Folder + @"\sub\setup.exe";
                r.Signatures.Files[setup] = (T0.AddMinutes(1), ProgramSignatureResult.Unsigned);
            }
            return Task.FromResult(new CommandRunResult(CommandRunState.Done, 0, "", false, null));
        };
        var op = await Approve(r, plan, [1, 2]);
        var paused = await Ended(r, op.Str("operationId"), "paused");
        Assert.Equal(["done", "paused"], States(paused));
        Assert.True(r.Signatures.IsHeld(setup!));
        await r.C.Call("operation.stop", new JsonObject { ["operationId"] = op.Str("operationId") });
        await Ended(r, op.Str("operationId"));
    }

    [Fact]
    public async Task Signature_ARelativeProgramThatDoesNotResolve_NeverRuns()
    {
        await using var r = await Start();
        var plan = await Propose(r, Cmd(@"Start-Process RUN:.\..\setup.exe"));
        var op = await Ended(r, (await Approve(r, plan, [1])).Str("operationId"));
        Assert.Equal(["failed"], States(op));
        Assert.Equal("program_unresolved", op["steps"]!.AsArray()[0]!["error"].Str("code"));
        Assert.Empty(r.Runner.Ran);
    }

    [Fact]
    public async Task Signature_StopThePlanFromThePause_NeverRunsTheProgram()
    {
        await using var r = await Start();
        const string setup = @"C:\dl\setup.exe";
        r.Signatures.Files[setup] = (T0.AddMinutes(5), ProgramSignatureResult.Invalid); // changed "after" approval at T0
        var plan = await Propose(r, Cmd($"Start-Process RUN:{setup}"), Cmd("After"));
        var op = await Approve(r, plan, [1, 2]);
        await Ended(r, op.Str("operationId"), "paused");
        await r.C.Call("operation.stop", new JsonObject { ["operationId"] = op.Str("operationId") });
        var stopped = await Ended(r, op.Str("operationId"));
        Assert.Equal("stopped", stopped.Str("state"));
        Assert.Equal(["skipped", "skipped"], States(stopped));
        Assert.Empty(r.Runner.Ran);
        Assert.False(r.Signatures.IsHeld(setup));
    }

    [Fact]
    public async Task Signature_APreExistingProgramIsNotChecked_AndASignedNewOneShowsItsSigner()
    {
        await using var r = await Start();
        const string old = @"C:\Tools\tool.exe", fresh = @"C:\dl\new.exe"; // (the fake guard ends a path at a space)
        r.Signatures.Files[old] = (T0.AddDays(-30), ProgramSignatureResult.Unsigned);
        r.Signatures.Files[fresh] = (T0.AddMinutes(1), ProgramSignatureResult.Signed);
        var plan = await Propose(r, Cmd($"Start-Process RUN:{old}"), Cmd($"Start-Process RUN:{fresh}"), Cmd("Start-Process RUN:C:\\missing.exe"));
        var done = await Ended(r, (await Approve(r, plan, [1, 2, 3])).Str("operationId"));
        Assert.Equal(["done", "done", "failed"], States(done));
        Assert.Equal(1, r.Signatures.Verified); // only the new file
        Assert.Null(done["steps"]!.AsArray()[0]!["signature"]);
        Assert.Equal(new JsonObject { ["status"] = "signed", ["publisher"] = "Contoso Ltd", ["file"] = "new.exe" }.ToJsonString(),
            done["steps"]!.AsArray()[1]!["signature"]!.ToJsonString());
        // §21 final R item 3: a program missing when its step starts fails the step before anything runs.
        Assert.Equal("program_missing", done["steps"]!.AsArray()[2]!["error"].Str("code"));
        Assert.Equal(2, r.Runner.Ran.Count);
    }

    [Fact]
    public async Task Signature_EveryProgramOfAStepIsChecked_EachUnsignedOnePausesInTurn_AndAllAreHeldWhileItRuns()
    {
        await using var r = await Start();
        const string signedNew = @"C:\dl\helper.exe", unsigned = @"C:\dl\setup.exe", invalid = @"C:\dl\driver.exe";
        r.Signatures.Files[signedNew] = (T0.AddMinutes(1), ProgramSignatureResult.Signed);
        r.Signatures.Files[unsigned] = (T0.AddMinutes(1), ProgramSignatureResult.Unsigned);
        r.Signatures.Files[invalid] = (T0.AddMinutes(1), ProgramSignatureResult.Invalid);
        var heldDuringRun = false;
        r.Runner.OnRun = _ => heldDuringRun = r.Signatures.IsHeld(signedNew) && r.Signatures.IsHeld(unsigned) && r.Signatures.IsHeld(invalid);
        var plan = await Propose(r, Cmd($"Start-Process RUN:{signedNew} -Wait; Start-Process RUN:{unsigned} -Wait; Start-Process RUN:{invalid}"));
        var step = StepOf(plan, 1);
        Assert.Equal([signedNew, unsigned, invalid], step["programs"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Equal(signedNew, step.Str("runsProgram")); // the first, for the page
        SchemaTests.AssertValid("action-plan", plan);

        var op = await Approve(r, plan, [1]);
        var first = await Ended(r, op.Str("operationId"), "paused");
        var s1 = first["steps"]!.AsArray()[0]!;
        Assert.Equal("setup.exe", s1["signature"].Str("file")); // the first file that needs the user
        Assert.Equal(["signed", "unsigned", "invalid"], s1["signatures"]!.AsArray().Select(x => x.Str("status")));
        Assert.True(r.Signatures.IsHeld(signedNew) && r.Signatures.IsHeld(unsigned) && r.Signatures.IsHeld(invalid));
        await r.C.Call("operation.continue", Go(op, 1, "shell"));

        // The next unsigned or invalid file pauses again: each one is the user's own decision.
        await Until(async () =>
        {
            var again = await r.C.Call("operation.get", new JsonObject { ["operationId"] = op.Str("operationId") });
            return again.Str("state") == "paused" && again["steps"]!.AsArray()[0]!["signature"].Str("file") == "driver.exe";
        });
        Assert.Empty(r.Runner.Ran);
        await r.C.Call("operation.continue", Go(op, 1, "shell"));
        var done = await Ended(r, op.Str("operationId"));
        Assert.Equal("done", done.Str("state"));
        Assert.True(heldDuringRun);
        Assert.False(r.Signatures.IsHeld(signedNew) || r.Signatures.IsHeld(unsigned) || r.Signatures.IsHeld(invalid));
        Assert.Equal(3, r.Signatures.Verified);
        SchemaTests.AssertValid("operation", done);
    }

    [Fact]
    public async Task Signature_AProgramMarkedAsFromTheWeb_IsCheckedWhateverItsTimes_IntranetAndUnmarkedOnesAreNot()
    {
        await using var r = await Start();
        const string backdated = @"C:\dl\backdated.exe", untrusted = @"C:\dl\untrusted.exe", intranet = @"C:\share\tool.exe", plain = @"C:\Tools\old.exe";
        foreach (var f in new[] { backdated, untrusted, intranet, plain }) r.Signatures.Files[f] = (T0.AddYears(-3), ProgramSignatureResult.Signed);
        r.Signatures.Files[backdated] = (T0.AddYears(-3), ProgramSignatureResult.Unsigned);
        r.Zones.Zones[backdated] = DownloadZone.Internet;
        r.Zones.Zones[untrusted] = DownloadZone.Untrusted;
        r.Zones.Zones[intranet] = 1;
        var plan = await Propose(r, Cmd($"Start-Process RUN:{intranet} ; Start-Process RUN:{plain} ; Start-Process RUN:{untrusted} ; Start-Process RUN:{backdated}"));
        var op = await Approve(r, plan, [1]);
        var paused = await Ended(r, op.Str("operationId"), "paused");
        var step = paused["steps"]!.AsArray()[0]!;
        Assert.Equal("backdated.exe", step["signature"].Str("file")); // an old time doesn't hide a download
        Assert.Equal(["untrusted.exe", "backdated.exe"], step["signatures"]!.AsArray().Select(s => s.Str("file")));
        Assert.Equal(2, r.Signatures.Verified);
        await r.C.Call("operation.stop", new JsonObject { ["operationId"] = op.Str("operationId") });
        Assert.Equal("stopped", (await Ended(r, op.Str("operationId"))).Str("state"));
        Assert.Empty(r.Runner.Ran);
    }

    [Theory]
    [InlineData("[ZoneTransfer]\r\nZoneId=3\r\nReferrerUrl=https://example.com/\r\n", 3)]
    [InlineData("\uFEFF[ZoneTransfer]\nZoneId = 4\n", 4)]
    [InlineData("[ZoneTransfer]\r\nZoneId=2\r\n", 2)]
    [InlineData("[Other]\r\nZoneId=3\r\n", null)]
    [InlineData("[ZoneTransfer]\r\nZoneId=x\r\n", null)]
    [InlineData("", null)]
    public void Signature_TheZoneIdentifierText_IsParsed(string text, int? zone)
    {
        Assert.Equal(zone, DownloadZone.Parse(text));
        Assert.Equal(zone is 3 or 4, DownloadZone.FromWeb(DownloadZone.Parse(text)));
    }

    [Fact]
    public async Task Signature_ALockedSecondProgram_FailsTheStep_AndReleasesTheFirst()
    {
        await using var r = await Start();
        const string a = @"C:\dl\a.exe", b = @"C:\dl\b.exe";
        r.Signatures.Files[a] = (T0.AddMinutes(1), ProgramSignatureResult.Signed);
        r.Signatures.Locked.Add(b);
        var plan = await Propose(r, Cmd($"Start-Process RUN:{a} ; Start-Process RUN:{b}"));
        var failed = await Ended(r, (await Approve(r, plan, [1])).Str("operationId"));
        Assert.Equal("program_locked", failed["steps"]!.AsArray()[0]!["error"].Str("code"));
        Assert.Empty(r.Runner.Ran);
        Assert.False(r.Signatures.IsHeld(a));
    }

    [Fact]
    public async Task Signature_TheUndoCommandsProgramsAreCheckedWhenTheUndoRuns()
    {
        await using var r = await Start();
        const string remover = @"C:\dl\remover.exe";
        var plan = await Propose(r, Cmd("Set-A", $"Start-Process RUN:{remover}"));
        Assert.Equal([remover], StepOf(plan, 1)["undoPrograms"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Empty(StepOf(plan, 1)["programs"]!.AsArray());
        var op = await Ended(r, (await Approve(r, plan, [1])).Str("operationId"));
        var undo = await r.C.Call("action.undo", new JsonObject { ["idempotencyKey"] = Guid.NewGuid().ToString(), ["operationId"] = op.Str("operationId") });
        Assert.Equal([remover], StepOf(undo, 1)["programs"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Equal(remover, StepOf(undo, 1).Str("runsProgram"));
        r.Signatures.Files[remover] = (r.Clock.GetUtcNow().AddMinutes(1), ProgramSignatureResult.Unsigned);
        var paused = await Ended(r, (await Approve(r, undo, [1])).Str("operationId"), "paused");
        Assert.Equal("remover.exe", paused["steps"]!.AsArray()[0]!["signature"].Str("file"));
    }

    // ---------------------------------------------------------------- the whole plan in order

    private static async Task<JsonObject> ApproveFails(Rig r, JsonObject plan, int[] ticked)
    {
        var nonce = (await r.C.Call("action.challenge", TickedParams(plan, ticked))).Str("nonce");
        var p = TickedParams(plan, ticked);
        p["planHash"] = plan.Str("planHash");
        p["nonce"] = nonce;
        return (JsonObject)(await r.C.Fails("action.approve", p)).ErrorData!;
    }

    /// <summary>§21 P3H item 5: a plan refused for the whole plan in order when it was proposed: its ineligible object.</summary>
    private static JsonObject InSequence(JsonObject plan)
    {
        Assert.Equal("ineligible", plan.Str("status"));
        var inel = (JsonObject)plan["ineligible"]!;
        Assert.Equal(ActionService.BlockedInSequence, inel.Str("code"));
        SchemaTests.AssertValid("action-plan", plan);
        return inel;
    }

    [Fact]
    public async Task Sequence_TheCommandsJoinedInOrder_WorseThanEachAlone_AreRefusedWhenProposed_NamingTheFirstStep_ForTheAI()
    {
        await using var r = await Start();
        // Step 1 sets a variable, step 3 uses it: each alone is allowed, together they are blocked by target. §21 P3H item 5:
        // checked when the AI proposes it, so the plan is not proposed and the AI learns the step and what got worse.
        var plan = await Propose(r, Cmd("Set-Thing SETX"), Change("a"), Cmd("Get-Other"), Cmd("Remove-Item USEX"));
        Assert.All(plan["steps"]!.AsArray().Where(s => s.Str("kind") == "command"), s => Assert.Equal("allowed", s.Str("tier")));
        var data = InSequence(plan);
        Assert.Equal(4, (int)data["n"]!);
        Assert.Equal("step 4: blockedByTarget", data.Str("detail"));
        Assert.Contains("Set-Thing SETX\nGet-Other\nRemove-Item USEX", r.Parser.Parsed); // the commands that can run, joined in order
        var summary = ActionService.ChecklistSummary(plan, s => s);
        Assert.Equal(ActionService.BlockedInSequence, summary.Str("code"));
        Assert.Equal(4, (int)summary["n"]!);
        Assert.Equal("step 4: blockedByTarget", summary.Str("detail"));
        Assert.Equal("ineligible", (await r.C.Fails("action.challenge", TickedParams(plan, [3, 4]))).ErrorData.Str("reason"));
        Assert.Empty(r.Runner.Ran);

        // Without the step that sets it, the plan is fine.
        var fine = await Propose(r, Cmd("Get-Other"), Cmd("Remove-Item USEX"));
        Assert.Equal("done", (await Ended(r, (await Approve(r, fine, [1, 2])).Str("operationId"))).Str("state"));

        // Final S item 7: a step that becomes danger read in order (a link made in one step, a delete under it in the next) is
        // raised, not refused: it carries the danger tier and its red tag, and keeps its own.
        var linked = await Propose(r, Cmd("New-Item LINK"), Cmd("Remove-Item UNDER"));
        Assert.Equal("awaiting_user", linked.Str("status"));
        Assert.Equal(("danger", "allowed"), (StepOf(linked, 2).Str("tier"), StepOf(linked, 2).Str("ownTier")));
        Assert.Contains(StepTags.Danger, StepOf(linked, 2)["tags"]!.AsArray().Select(t => t!.GetValue<string>()));

        // At approval too: what only the approval's check finds (the guard changed meanwhile) refuses it, naming the step.
        var later = await Propose(r, Cmd("Step-One"), Cmd("Step-Two"));
        var opens = r.Parser.Opens;
        r.Parser.OnOpen = n => { if (n == opens + 1) r.Guard.JoinedBlocked = true; };
        var refused = await ApproveFails(r, later, [1, 2]);
        Assert.Equal(ActionService.BlockedInSequence, refused.Str("reason"));
        Assert.Equal(2, (int)refused["n"]!);
        r.Guard.JoinedBlocked = false;
        r.Parser.OnOpen = null;

        // When a single step is already as bad, the joined text adds nothing: allowed (the step carries its own badge).
        var already = await Propose(r, Cmd("New-Item LINK"), Cmd("Remove-Item $x DANGER UNDER"));
        Assert.Equal("danger", StepOf(already, 2).Str("tier"));
        Assert.Equal("done", (await Ended(r, (await Approve(r, already, [1, 2])).Str("operationId"))).Str("state"));
    }

    [Fact]
    public async Task Sequence_EachStepIsComparedWithItself_SoAnUnrelatedDangerStepNeverHidesANewDanger()
    {
        await using var r = await Start();
        // Final S item 7: step 1 is a danger step of its own; step 3 deletes through the link step 2 made. The plan's worst tier
        // and its tags already hold danger and unknownTarget, but step 3's own badges don't: step 3 is raised.
        var plan = await Propose(r, Cmd("Remove-Item DANGER"), Cmd("New-Item LINK"), Cmd("Remove-Item UNDER"));
        Assert.Equal("awaiting_user", plan.Str("status"));
        Assert.Equal(["danger", "allowed", "danger"], plan["steps"]!.AsArray().Select(s => s.Str("tier")));
        var raised = StepOf(plan, 3);
        Assert.Equal([StepTags.Registry, StepTags.Danger], raised["tags"]!.AsArray().Select(t => t!.GetValue<string>()));
        Assert.Equal("allowed", raised.Str("ownTier"));
        Assert.Equal([StepTags.Registry], raised["ownTags"]!.AsArray().Select(t => t!.GetValue<string>()));
        // Inside the plan hash (so inside the approval hash): the same plan without the raise hashes differently.
        var unraised = (JsonObject)plan.DeepClone();
        var s3 = unraised["steps"]!.AsArray().OfType<JsonObject>().Single(s => (int)s["n"]! == 3);
        s3["tier"] = "allowed";
        s3["tags"] = new JsonArray(StepTags.Registry);
        Assert.Equal(plan.Str("planHash"), ActionService.HashChecklist(plan));
        Assert.NotEqual(plan.Str("planHash"), ActionService.HashChecklist(unraised));
        // The AI's view shows the raised badges too.
        var summary = ActionService.ChecklistSummary(plan, s => s);
        Assert.Equal("danger", summary["steps"]![2]!.Str("tier"));
        Assert.Empty(r.Runner.Ran);

        // A raise the plan doesn't show (the guard changed after the plan was made) refuses the approval, naming the step.
        var unseen = await Propose(r, Cmd("Step-One"), Cmd("Step-Two"));
        Assert.Null(StepOf(unseen, 2)["ownTier"]);
        r.Guard.JoinedDanger = true;
        var notShown = await ApproveFails(r, unseen, [1, 2]);
        Assert.Equal((ActionService.BlockedInSequence, 2, "step 2: danger"), (notShown.Str("reason"), (int)notShown["n"]!, notShown.Str("detail")));
        r.Guard.JoinedDanger = false;

        // The same at approval when only the approval's check finds it (the guard changed meanwhile): nothing is bound.
        var later = await Propose(r, Cmd("Remove-Item DANGER"), Cmd("Step-Two"), Cmd("Step-Three"));
        var opens = r.Parser.Opens;
        r.Parser.OnOpen = n => { if (n == opens + 1) r.Guard.JoinedBlocked = true; };
        var atApproval = await ApproveFails(r, later, [1, 2, 3]);
        Assert.Equal((ActionService.BlockedInSequence, 2), (atApproval.Str("reason"), (int)atApproval["n"]!));
        r.Guard.JoinedBlocked = false;
        r.Parser.OnOpen = null;
        Assert.Empty(r.Runner.Ran);

        // A step whose own badges already say so adds nothing: approved and run.
        var already = await Propose(r, Cmd("Remove-Item DANGER"), Cmd("New-Item LINK"), Cmd("Remove-Item UNDER DANGER"));
        Assert.Equal("done", (await Ended(r, (await Approve(r, already, [1, 2, 3])).Str("operationId"))).Str("state"));
    }

    [Fact]
    public async Task Sequence_IsCheckedAgainBeforeTheRun_AndWithoutAParserSeveralCommandsCantBeApproved()
    {
        await using var r = await Start();
        // The proposal's and the approval's checks pass; the run's own check (a third parser session) finds it worse: nothing runs.
        r.Parser.OnOpen = n => { if (n == 3) r.Guard.JoinedBlocked = true; };
        var plan = await Propose(r, Cmd("Step-One"), Cmd("Step-Two"));
        var failed = await Ended(r, (await Approve(r, plan, [1, 2])).Str("operationId"));
        Assert.Equal("failed", failed.Str("state"));
        Assert.Equal(ActionService.BlockedInSequence, failed["error"].Str("code"));
        Assert.Equal(2, (int)failed["error"]!["n"]!);
        Assert.Equal(["skipped", "skipped"], States(failed));
        Assert.Empty(r.Runner.Ran);
        Assert.Empty(r.Runner.Folders);
        SchemaTests.AssertValid("operation", failed);

        // No parser: two ticked commands are refused, one alone is fine.
        r.Guard.JoinedBlocked = false;
        r.Parser.OnOpen = null;
        r.Parser.Available = false;
        var two = await Propose(r, Cmd("Step-One"), Cmd("Step-Two"));
        Assert.Equal(ActionService.SequenceParserUnavailable, (await ApproveFails(r, two, [1, 2])).Str("reason"));
        Assert.Equal("done", (await Ended(r, (await Approve(r, two, [2])).Str("operationId"))).Str("state"));
    }

    [Fact]
    public async Task Sequence_WithTheRealGuard_ACdOrAVariableOrALinkFromAnEarlierStep_IsCaught()
    {
        // Each step's parse is one statement of a fixture captured from Windows PowerShell 5.1 (no PowerShell here).
        static PsParse Part(string fixture, int i)
        {
            var p = StepGuardTestKit.Parse(fixture);
            return new PsParse(p.Ast! with { Statements = [p.Ast!.Statements[i]] }, []);
        }
        const string cd = @"Set-Location C:\Windows; Remove-Item System32 -Recurse";
        const string variable = @"$p = 'C:\Windows'; Remove-Item $p -Recurse";
        const string link = @"New-Item -ItemType Junction -Path C:\temp\j -Target C:\Windows; Remove-Item C:\temp\j -Recurse";
        var steps = new (string Text, PsParse Parse)[]
        {
            (@"Set-Location C:\Windows", Part(cd, 0)), (@"Remove-Item System32 -Recurse", Part(cd, 1)),
            (@"$p = 'C:\Windows'", Part(variable, 0)), (@"Remove-Item $p -Recurse", Part(variable, 1)),
            (@"New-Item -ItemType Junction -Path C:\temp\j -Target C:\Windows", Part(link, 0)), (@"Remove-Item C:\temp\j -Recurse", Part(link, 1)),
            (@"Remove-Item foo.txt", StepGuardTestKit.Parse("Remove-Item foo.txt")),
        };
        await using var r = await Start(realGuard: new StepGuard());
        r.Parser.Context = StepGuardTestKit.Context();
        foreach (var (text, parse) in steps) r.Parser.Parses[text] = parse;
        FixStepRequest Real(string text) => new("", null, null, null)
        {
            Command = new CommandStepInput("A step", "Changes something.", text, null, "no", false, r.Parser.Parses[text], null, StepGuardTestKit.Context(), null),
        };

        // A cd in step 1, a relative delete in step 2: alone it is the plan's scratch folder; after the cd it is System32.
        var cdPlan = await Propose(r, Real(@"Set-Location C:\Windows"), Real(@"Remove-Item System32 -Recurse"));
        Assert.Equal(["allowed", "allowed"], cdPlan["steps"]!.AsArray().Select(s => s.Str("tier")));
        var cdRefused = InSequence(cdPlan); // §21 P3H item 5: caught when proposed
        Assert.Equal("step 2: blockedByTarget", cdRefused.Str("detail"));

        // A variable set in step 1 and used in step 3: alone it is an unknown target (danger); together the Windows folder.
        var varPlan = await Propose(r, Real(@"$p = 'C:\Windows'"), Real("Remove-Item foo.txt"), Real(@"Remove-Item $p -Recurse"));
        Assert.Equal("danger", StepOf(varPlan, 3).Str("tier"));
        var varRefused = InSequence(varPlan);
        Assert.Equal(3, (int)varRefused["n"]!);

        // A junction made in step 1 and deleted through in step 2: the red "can't tell what it deletes" only together. Final S
        // item 7: step 2 is raised (danger, unknownTarget), shown, in the plan hash; its own tier and tags are kept.
        var linkPlan = await Propose(r, Real(@"New-Item -ItemType Junction -Path C:\temp\j -Target C:\Windows"), Real(@"Remove-Item C:\temp\j -Recurse"));
        Assert.Equal("awaiting_user", linkPlan.Str("status"));
        var through = StepOf(linkPlan, 2);
        Assert.Equal(("danger", "allowed"), (through.Str("tier"), through.Str("ownTier")));
        Assert.Contains("unknownTarget", through["tags"]!.AsArray().Select(t => t!.GetValue<string>()));
        Assert.DoesNotContain("unknownTarget", through["ownTags"]!.AsArray().Select(t => t!.GetValue<string>()));
        Assert.Null(StepOf(linkPlan, 1)["ownTier"]); // step 1 alone is what it is
        SchemaTests.AssertValid("action-plan", linkPlan);

        // Final S item 7: an unrelated danger step first (its own unknown target) no longer hides the delete through the link.
        var hidden = await Propose(r, Real(@"Remove-Item $p -Recurse"), Real(@"New-Item -ItemType Junction -Path C:\temp\j -Target C:\Windows"),
            Real(@"Remove-Item C:\temp\j -Recurse"));
        Assert.Equal(["danger", "allowed", "danger"], hidden["steps"]!.AsArray().Select(s => s.Str("tier")));
        Assert.Equal("allowed", StepOf(hidden, 3).Str("ownTier"));
        // Approved and run: the joined check at approval and before the run finds nothing the steps don't show.
        Assert.Equal("done", (await Ended(r, (await Approve(r, hidden, [1, 2, 3])).Str("operationId"))).Str("state"));

        // Harmless together: approved and run.
        var fine = await Propose(r, Real("Remove-Item foo.txt"), Real(@"Set-Location C:\Windows"));
        Assert.Equal("done", (await Ended(r, (await Approve(r, fine, [1, 2])).Str("operationId"))).Str("state"));
    }

    // ---------------------------------------------------------------- undo

    [Fact]
    public async Task Undo_TheUndoCommandsRunInReverseOrder_AsANewChecklist_AndTheStepsReadUndone()
    {
        await using var r = await Start();
        var plan = await Propose(r, Cmd("Set-A", "Undo-A"), Cmd("Set-B", "Undo-B"), Cmd("Set-C"));
        var op = await Ended(r, (await Approve(r, plan, [1, 2, 3])).Str("operationId"));
        Assert.True((bool)op["undo"]!["available"]!);
        Assert.Equal("not_supported", op["steps"]!.AsArray()[2]!["undo"].Str("reason")); // undo "no"
        Assert.Equal("not_undoable", (await r.C.Fails("action.undo", new JsonObject
        {
            ["idempotencyKey"] = Guid.NewGuid().ToString(), ["operationId"] = op.Str("operationId"), ["steps"] = new JsonArray(3),
        })).ErrorData.Str("reason"));

        var undo = await r.C.Call("action.undo", new JsonObject { ["idempotencyKey"] = Guid.NewGuid().ToString(), ["operationId"] = op.Str("operationId") });
        Assert.Equal("checklist", undo.Str("kind"));
        Assert.Equal(op.Str("operationId"), undo.Str("undoOf"));
        Assert.Equal(["Undo-B", "Undo-A"], undo["steps"]!.AsArray().Select(s => s.Str("command")));
        Assert.Equal("user", undo["requestedBy"].Str("kind"));

        var undone = await Ended(r, (await Approve(r, undo, [1, 2])).Str("operationId"));
        Assert.Equal("done", undone.Str("state"));
        Assert.Equal(["Set-A", "Set-B", "Set-C", "Undo-B", "Undo-A"], r.Runner.Ran);
        var original = await r.C.Call("operation.get", new JsonObject { ["operationId"] = op.Str("operationId") });
        Assert.Equal(["undone", "undone", "done"], States(original));
        Assert.False((bool)original["undo"]!["available"]!);
    }

    // ---------------------------------------------------------------- restart

    [Fact]
    public async Task Restart_ARunningChecklistIsNeverResumed_TheRunningStepFailsInterrupted()
    {
        await using var r = await Start();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        r.Runner.Behave = async (run, ct) =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            return new CommandRunResult(CommandRunState.Stopped, null, "", false, null);
        };
        var plan = await Propose(r, Cmd("Long"), Cmd("Next"));
        var op = await Approve(r, plan, [1, 2]);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // A crash: the rows are what was committed; the reconcile reads them.
        r.Host.Server.Engine.Store.Write(db => db.Exec("UPDATE operations SET state = 'running' WHERE operation_id = $o", ("$o", op.Str("operationId"))));
        r.Actions.ReconcileChecklists();
        var after = await r.C.Call("operation.get", new JsonObject { ["operationId"] = op.Str("operationId") });
        Assert.Equal("failed", after.Str("state"));
        Assert.Equal(["failed", "skipped"], States(after));
        Assert.Equal("interrupted", after["steps"]!.AsArray()[0]!["error"].Str("code"));
        Assert.True((bool)after["reconciled"]!);
    }

    // ---------------------------------------------------------------- the agent side: placeholders before the guard, the display and the hash

    [Fact]
    public async Task Agent_PlaceholdersAreExpandedBeforeTheGuardTheDisplayAndTheHash_AndTheAIGetsNoRealName()
    {
        var workers = new RunCommandTests.FakeWorkers();
        var o = AgentSetup.Options(null, new FakeProvider("anthropic_api"));
        var agent = new AgentOptions
        {
            Providers = o.Providers, Credentials = o.Credentials, Project = o.Project, RetryDelay = o.RetryDelay, McpExecutablePath = o.McpExecutablePath,
            CommandWorkers = workers, CommandIdentity = () => (new ScrubIdentity(["jamie"], ["DESKTOP-K7Q2"], [@"C:\Users\jamie"]), null),
        };
        await using var r = await Start(agent: agent, withModules: true);
        var reportId = await AgentSetup.Report(r.C);
        await AgentSetup.SetKey(r.C);
        var grant = AgentSetup.Grant([]);
        grant["changes"] = "fix";
        var taskId = (await AgentSetup.StartTask(r.C, reportId, grant: grant)).Str("taskId");
        var args = new JsonObject
        {
            ["title"] = "Clear a folder", ["why"] = "It is full.",
            ["steps"] = new JsonArray(
                new JsonObject { ["kind"] = "command", ["title"] = "Clear it", ["what"] = "Removes old files.", ["command"] = "Remove-Item C:\\Users\\<user>\\old RED", ["undo"] = "no", ["admin"] = false },
                new JsonObject { ["kind"] = "command", ["title"] = "Masked", ["what"] = "Uses a secret.", ["command"] = "Set-Key <secret>", ["undo"] = "none", ["admin"] = false, ["needs"] = new JsonArray(1) }),
        };
        var result = await r.Host.Server.Engine.Agent.CallToolAsync(taskId, "propose_fix", args, "in_app", null, default);
        Assert.Equal("awaiting_user", result.Str("status"));
        Assert.DoesNotContain("jamie", result.ToJsonString()); // the AI never gets the expanded command back
        Assert.Equal("refused", result["steps"]!.AsArray()[1].Str("status"));
        Assert.Equal(PlaceholderExpansionException.MaskedValue, result["steps"]!.AsArray()[1].Str("code"));
        Assert.Contains("deletesForGood", result["steps"]!.AsArray()[0]!["tags"]!.AsArray().Select(t => t!.GetValue<string>()));
        SchemaTests.AssertValid("tool-result", result);

        var plan = await r.C.Call("action.get", new JsonObject { ["planId"] = result.Str("planId") });
        Assert.Equal("Remove-Item C:\\Users\\jamie\\old RED", StepOf(plan, 1).Str("command")); // shown as it will run
        Assert.Equal(ActionService.Sha256("Remove-Item C:\\Users\\jamie\\old RED"), StepOf(plan, 1).Str("commandSha256"));
        Assert.Contains("Remove-Item C:\\Users\\jamie\\old RED", r.Guard.Assessed); // the guard saw the real text
        Assert.Contains("Remove-Item C:\\Users\\jamie\\old RED", workers.Of(taskId).Parsed); // and so did the parser
        Assert.Equal(ActionService.HashChecklist(plan), plan.Str("planHash"));
    }

    [Fact]
    public async Task Agent_S8_ACommandThatGrowsPastTheLimitWhenExpanded_IsRefused()
    {
        var workers = new RunCommandTests.FakeWorkers();
        var o = AgentSetup.Options(null, new FakeProvider("anthropic_api"));
        var agent = new AgentOptions
        {
            Providers = o.Providers, Credentials = o.Credentials, Project = o.Project, RetryDelay = o.RetryDelay, McpExecutablePath = o.McpExecutablePath,
            CommandWorkers = workers, CommandIdentity = () => (new ScrubIdentity(["jamie"], ["DESKTOP-K7Q2"], [@"C:\Users\jamie"]), null),
        };
        await using var r = await Start(agent: agent, withModules: true);
        var reportId = await AgentSetup.Report(r.C);
        await AgentSetup.SetKey(r.C);
        var grant = AgentSetup.Grant([]);
        grant["changes"] = "fix";
        var taskId = (await AgentSetup.StartTask(r.C, reportId, grant: grant)).Str("taskId");
        // Under the limit as written (<pc> is 4 characters), far over it once <pc> becomes DESKTOP-K7Q2.
        var written = "Write-Output '" + string.Join(" ", Enumerable.Repeat("<pc>", 800)) + "'";
        Assert.True(written.Length <= Diagnostics.MaxStepCommand);
        var args = new JsonObject
        {
            ["title"] = "Print the name", ["why"] = "To check it.",
            ["steps"] = new JsonArray(
                new JsonObject { ["kind"] = "command", ["title"] = "Short", ["what"] = "Prints the date.", ["command"] = "Get-Date", ["undo"] = "none", ["admin"] = false },
                new JsonObject { ["kind"] = "command", ["title"] = "Long", ["what"] = "Prints the name.", ["command"] = written, ["undo"] = "none", ["admin"] = false }),
        };
        var result = await r.Host.Server.Engine.Agent.CallToolAsync(taskId, "propose_fix", args, "in_app", null, default);
        Assert.Equal("refused", result["steps"]!.AsArray()[1].Str("status"));
        Assert.Equal(CommandReasons.TooLarge, result["steps"]!.AsArray()[1].Str("code"));
        Assert.NotEqual("refused", result["steps"]!.AsArray()[0].Str("status"));
        Assert.DoesNotContain(workers.Of(taskId).Parsed, p => p.Contains("DESKTOP-K7Q2", StringComparison.Ordinal)); // never parsed
    }
}
