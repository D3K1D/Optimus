using System.Text.Json.Nodes;
using OptimizationTool.Engine.Commands;
using OptimizationTool.Windows.Commands;
using static OptimizationTool.Windows.Tests.Commands.CommandWorkerTests;

namespace OptimizationTool.Windows.Tests.Commands;

/// <summary>Native tools on fakes: started by the host from its own System32 path, argv checked again, piped into cmdlets.</summary>
public sealed class NativeToolTests
{
    private static readonly CommandRunLimits Limits = new(TimeSpan.FromSeconds(5), 64 * 1024);
    private const string Ipconfig = FakeCommandWorld.System32 + @"\ipconfig.exe";

    private static SpecElement Native(string name, string? path, params string[] argv) => new(SpecKinds.Native, name, null, [], path, argv);

    private static CommandSpec Spec(params SpecElement[] pipeline) => new(1, [new SpecStatement(pipeline, false)]);

    [Fact]
    public async Task A_native_tool_starts_from_the_hosts_own_system32_path_with_the_exact_argv_in_the_workers_job()
    {
        var world = new FakeCommandWorld { Native = _ => new FakeNativeScript(["", "Windows IP Configuration", "   IPv4 Address. . : 10.0.0.2"], [], 0) };
        var worker = world.Start();
        var seen = new List<string>();
        var r = await worker.RunAsync(Spec(Native("ipconfig.exe", Ipconfig, "/all")), Limits, new SyncProgress(seen), CancellationToken.None);
        Assert.Equal(CommandRunState.Done, r.State);
        Assert.Equal(0, r.ExitCode);
        Assert.Equal("Windows IP Configuration\n   IPv4 Address. . : 10.0.0.2", r.Output);
        Assert.Equal(3, seen.Count);

        var (launch, process, job) = Assert.Single(world.Natives);
        Assert.Equal(Ipconfig, launch.FileName);
        Assert.Equal(new[] { "/all" }, launch.Arguments);
        Assert.False(launch.KeepInput); // stdin at end-of-file
        Assert.Null(process.Input);
        Assert.Same(world.Workers.Last().Job, job);
        Assert.Equal(world.Workers.Last().Launch.WorkingDirectory, launch.WorkingDirectory);
        Assert.Equal(FakeCommandWorld.System32, launch.Environment["PATH"]);
        Assert.Empty(world.RunRequests()); // PowerShell never starts a native tool
    }

    [Fact]
    public async Task A_path_that_is_not_the_hosts_own_resolution_is_refused_before_anything_starts()
    {
        var world = new FakeCommandWorld();
        var worker = world.Start();
        async Task<string?> Code(SpecElement el) => (await worker.RunAsync(Spec(el), Limits, null, CancellationToken.None)).Code;

        Assert.Equal(CommandRunCodes.NativePath, await Code(Native("ipconfig.exe", @"C:\Users\x\Downloads\ipconfig.exe")));
        Assert.Equal(CommandRunCodes.NativePath, await Code(Native("ipconfig.exe", @"C:\Windows\System32\..\Temp\ipconfig.exe")));
        Assert.Equal(CommandRunCodes.NativePath, await Code(Native("ipconfig.exe", @"C:\Windows\SysWOW64\ipconfig.exe")));
        Assert.Equal(CommandRunCodes.NativePath, await Code(Native("ipconfig.exe", "ipconfig.exe"))); // a PATH lookup
        Assert.Equal(CommandRunCodes.NativePath, await Code(Native("ipconfig.exe", @".\ipconfig.exe"))); // the working folder
        Assert.Equal(CommandRunCodes.NativePath, await Code(Native("ipconfig.exe", @"\\server\share\ipconfig.exe")));
        Assert.Equal(CommandRunCodes.NativePath, await Code(Native("ipconfig.exe", null)));
        Assert.Equal(CommandRunCodes.NotOffered, await Code(Native(@"..\ipconfig.exe", Ipconfig)));
        Assert.Equal(CommandRunCodes.NotOffered, await Code(Native("ipconfig", Ipconfig)));
        Assert.Equal(CommandRunCodes.NotOffered, await Code(Native("cmd.exe", FakeCommandWorld.System32 + @"\cmd.exe")));
        Assert.Equal(CommandRunCodes.NotOffered, await Code(Native("powershell.exe", FakeCommandWorld.PowerShell)));
        Assert.Empty(world.Natives);
    }

    [Fact]
    public async Task A_tool_that_is_not_a_plain_file_in_system32_is_refused()
    {
        var world = new FakeCommandWorld();
        var worker = world.Start();
        world.Host.NotPlain.Add(Ipconfig); // replaced by a link after the worker started
        var r = await worker.RunAsync(Spec(Native("ipconfig.exe", Ipconfig)), Limits, null, CancellationToken.None);
        Assert.Equal(CommandRunCodes.NativePath, r.Code);
        Assert.Empty(world.Natives);
    }

    // ---- the strict file rule (no link or reparse point followed), through its attributes seam

    private const string Sys = @"C:\Windows\System32";

    /// <summary>A plain C:\, C:\Windows, System32 and ipconfig.exe; <paramref name="item"/> gets <paramref name="attributes"/> (null = missing).</summary>
    private static Func<string, FileAttributes?> Disk(string? item = null, FileAttributes? attributes = null)
    {
        var items = new Dictionary<string, FileAttributes?>(StringComparer.OrdinalIgnoreCase)
        {
            [@"C:\"] = FileAttributes.Directory | FileAttributes.Hidden | FileAttributes.System,
            [@"C:\Windows"] = FileAttributes.Directory,
            [Sys] = FileAttributes.Directory,
            [Sys + @"\ipconfig.exe"] = FileAttributes.Archive,
        };
        if (item is not null) items[item] = attributes;
        return p => items.TryGetValue(p, out var a) ? a : null;
    }

    [Fact]
    public void A_plain_file_directly_in_system32_passes()
    {
        Assert.True(NativeTools.IsDirectSystemFile(Ipconfig, Sys, Disk()));
        Assert.True(NativeTools.IsDirectSystemFile(Ipconfig, Sys + @"\", Disk()));
    }

    [Theory]
    [InlineData(Sys + @"\ipconfig.exe", FileAttributes.Archive | FileAttributes.ReparsePoint)] // the file is a symbolic link
    [InlineData(Sys + @"\ipconfig.exe", FileAttributes.Directory)] // a folder named like the tool
    [InlineData(Sys + @"\ipconfig.exe", null)] // missing
    [InlineData(Sys, FileAttributes.Directory | FileAttributes.ReparsePoint)] // System32 is a junction
    [InlineData(@"C:\Windows", FileAttributes.Directory | FileAttributes.ReparsePoint)] // a folder above it is a junction
    [InlineData(@"C:\Windows", null)] // a folder on the path can't be read
    [InlineData(@"C:\", FileAttributes.Directory | FileAttributes.ReparsePoint)] // even the root
    [InlineData(Sys, FileAttributes.Archive)] // "System32" is a file
    public void A_link_or_reparse_point_anywhere_on_the_path_or_a_missing_item_refuses(string item, FileAttributes? attributes) =>
        Assert.False(NativeTools.IsDirectSystemFile(Ipconfig, Sys, Disk(item, attributes)));

    [Theory]
    [InlineData(Sys + @"\drivers\ipconfig.exe")] // not directly in System32
    [InlineData(@"C:\Windows\SysWOW64\ipconfig.exe")]
    [InlineData(Sys + @"\..\System32\ipconfig.exe")] // not written as its full path
    [InlineData(@"C:\Windows\SYSTEM~1\ipconfig.exe")] // a short name
    [InlineData(Sys + @"\ipconfig.exe:evil")] // a stream
    [InlineData(Sys + @"\ipconfig.exe.")]
    [InlineData(Sys + @"\ipconfig.com")]
    [InlineData(@"\\?\C:\Windows\System32\ipconfig.exe")]
    [InlineData(@"\\server\share\System32\ipconfig.exe")]
    [InlineData(@"System32\ipconfig.exe")]
    public void Only_a_bare_exe_directly_in_system32_by_its_full_path_passes(string path) =>
        Assert.False(NativeTools.IsDirectSystemFile(path, Sys, p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? FileAttributes.Archive : FileAttributes.Directory));

    [Theory]
    [InlineData(@"C:\Windows\SysWOW64")] // not System32
    [InlineData(@"C:\Users\x\System32\..\System32")]
    [InlineData(@"\\server\share\System32")]
    [InlineData(@"Windows\System32")]
    public void The_system_directory_must_be_the_real_system32(string systemDirectory) =>
        Assert.False(NativeTools.IsDirectSystemFile(Path.Combine(systemDirectory, "ipconfig.exe"), systemDirectory, _ => FileAttributes.Directory));

    [Fact]
    public void The_real_attributes_seam_never_follows_and_never_throws()
    {
        Assert.Null(NativeTools.OwnAttributes(Path.Combine(Path.GetTempPath(), "ot-missing-" + Guid.NewGuid().ToString("N"), "x.exe")));
        Assert.Null(NativeTools.OwnAttributes("bad\0path"));
        Assert.True(NativeTools.OwnAttributes(Environment.SystemDirectory)?.HasFlag(FileAttributes.Directory));
    }

    [Fact]
    [Trait("Category", "Live")]
    public void Live_the_real_system32_tools_pass_the_strict_rule() // a pure read of attributes
    {
        var host = new WindowsCommandHost();
        Assert.True(host.IsPlainFile(Path.Combine(Environment.SystemDirectory, "ipconfig.exe")));
        Assert.False(host.IsPlainFile(Path.Combine(Environment.SystemDirectory, "drivers")));
        Assert.False(host.IsPlainFile(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")));
    }

    [Fact]
    public async Task The_argv_is_checked_again_with_the_classifiers_rules()
    {
        var world = new FakeCommandWorld();
        var worker = world.Start();
        async Task<string?> Code(SpecElement el) => (await worker.RunAsync(Spec(el), Limits, null, CancellationToken.None)).Code;
        string sys(string f) => FakeCommandWorld.System32 + "\\" + f;

        Assert.Equal(CommandRunCodes.NativeArgument, await Code(Native("ipconfig.exe", Ipconfig, "/release")));
        Assert.Equal(CommandRunCodes.NativeArgument, await Code(Native("ipconfig.exe", Ipconfig, "/displaydns")));
        Assert.Equal(CommandRunCodes.NativeArgument, await Code(Native("netsh.exe", sys("netsh.exe"), "wlan", "show", "profile", "name=x", "key=clear")));
        Assert.Equal(CommandRunCodes.NativeArgument, await Code(Native("netsh.exe", sys("netsh.exe"), "interface", "set", "interface", "x", "disable")));
        Assert.Equal(CommandRunCodes.NativeArgument, await Code(Native("ping.exe", sys("ping.exe"), "-t", "example.com")));
        Assert.Equal(CommandRunCodes.NativeArgument, await Code(Native("sc.exe", sys("sc.exe"), "stop", "Winmgmt")));
        Assert.Equal(CommandRunCodes.NativeArgument, await Code(Native("where.exe", sys("where.exe"), "/r", @"\\server\share", "x")));
        Assert.Equal(CommandRunCodes.NativeArgument, await Code(Native("tzutil.exe", sys("tzutil.exe"), "/g\u202e")));
        Assert.Equal(CommandRunCodes.NativeArgument, await Code(Native("tzutil.exe", sys("tzutil.exe"), "")));
        Assert.Equal(CommandRunCodes.NativeArgument, await Code(new SpecElement(SpecKinds.Native, "tzutil.exe", null, [], sys("tzutil.exe"), null)));
        Assert.Empty(world.Natives);

        Assert.Equal(CommandRunState.Done, (await worker.RunAsync(Spec(Native("tzutil.exe", sys("tzutil.exe"), "/g")), Limits, null, CancellationToken.None)).State);
        Assert.Single(world.Natives);
    }

    [Fact]
    public async Task A_native_tool_only_heads_a_pipeline()
    {
        var world = new FakeCommandWorld();
        var worker = world.Start();
        var r = await worker.RunAsync(Spec(GetDate(), Native("ipconfig.exe", Ipconfig)), Limits, null, CancellationToken.None);
        Assert.Equal(CommandRunCodes.BadSpec, r.Code);
    }

    [Fact]
    public async Task Piped_native_output_is_the_input_of_the_cmdlets_in_the_locked_runspace()
    {
        var world = new FakeCommandWorld
        {
            Native = _ => new FakeNativeScript(["Windows IP Configuration", "   IPv4 Address. . : 10.0.0.2", "   \u00e9 other"], ["a warning on stderr"], 0),
            OnRun = async (req, w) =>
            {
                foreach (var l in (JsonArray)req["input"]!)
                    if (((string)l!).Contains("IPv4", StringComparison.Ordinal)) await w.SendAsync(new JsonObject { ["t"] = "line", ["s"] = (string)l! });
                await w.SendAsync(FakeCommandWorld.End());
            },
        };
        var worker = world.Start();
        var selectString = new SpecElement(SpecKinds.Cmdlet, "Select-String", "Microsoft.PowerShell.Utility", [new SpecParameter("Pattern", JsonValue.Create("IPv4"))]);
        var r = await worker.RunAsync(Spec(Native("ipconfig.exe", Ipconfig), selectString), Limits, null, CancellationToken.None);
        Assert.Equal(CommandRunState.Done, r.State);
        var req = Assert.Single(world.RunRequests());
        Assert.Equal(new[] { "Windows IP Configuration", "   IPv4 Address. . : 10.0.0.2", "   \u00e9 other" }, ((JsonArray)req["input"]!).Select(x => (string)x!));
        Assert.Equal("Microsoft.PowerShell.Utility\\Select-String", (string?)req["pipeline"]![0]!["command"]);
        Assert.Single((JsonArray)req["pipeline"]!);
        // stderr without 2>&1 shows in the output (as a console would), not in the pipeline.
        Assert.Equal("a warning on stderr\n   IPv4 Address. . : 10.0.0.2", r.Output);
    }

    [Fact]
    public async Task With_2_to_1_the_native_tools_stderr_goes_into_the_pipeline_too()
    {
        var world = new FakeCommandWorld { Native = _ => new FakeNativeScript(["out"], ["err"], 0) };
        var worker = world.Start();
        var spec = new CommandSpec(1, [new SpecStatement([Native("ipconfig.exe", Ipconfig), new SpecElement(SpecKinds.Cmdlet, "Out-String", "Microsoft.PowerShell.Utility", [])], true)]);
        var r = await worker.RunAsync(spec, Limits, null, CancellationToken.None);
        var req = Assert.Single(world.RunRequests());
        Assert.Equal(new[] { "err", "out" }, ((JsonArray)req["input"]!).Select(x => (string)x!).Order(StringComparer.Ordinal));
        Assert.True((bool)req["merge"]!);
        Assert.Equal("ok", r.Output);
    }

    [Fact]
    public async Task A_non_zero_exit_fails_the_run_with_the_tools_code()
    {
        var world = new FakeCommandWorld { Native = _ => new FakeNativeScript(["Ping request could not find host"], [], 1) };
        var worker = world.Start();
        var r = await worker.RunAsync(Spec(Native("ping.exe", FakeCommandWorld.System32 + @"\ping.exe", "-n", "1", "nohost")), Limits, null, CancellationToken.None);
        Assert.Equal(CommandRunState.Failed, r.State);
        Assert.Equal(1, r.ExitCode);
        Assert.Equal(CommandRunCodes.ExitCode, r.Code);
        Assert.Equal("Ping request could not find host", r.Output);
    }

    [Fact]
    public async Task A_native_tool_past_the_output_cap_is_killed_and_the_output_truncated()
    {
        var lines = Enumerable.Range(0, 500).Select(i => "line " + i).ToArray();
        var world = new FakeCommandWorld { Native = _ => new FakeNativeScript(lines, [], 0, Hang: true) };
        var worker = world.Start();
        var r = await worker.RunAsync(Spec(Native("ipconfig.exe", Ipconfig)), Limits with { MaxOutputBytes = 100 }, null, CancellationToken.None);
        Assert.Equal(CommandRunState.Done, r.State);
        Assert.True(r.Truncated);
        Assert.True(r.Output.Length < 100);
        Assert.StartsWith("line 0\nline 1", r.Output, StringComparison.Ordinal);
        Assert.Equal(1, world.Natives.Single().Process.Kills);
        Assert.True(worker.HasSession); // only the tool was killed, not the worker
    }

    [Fact]
    public async Task Piped_input_past_its_cap_is_cut_and_the_result_marked_truncated()
    {
        var lines = Enumerable.Range(0, 500).Select(i => "line " + i).ToArray();
        var world = new FakeCommandWorld { Native = _ => new FakeNativeScript(lines, [], 0, Hang: true) };
        world.Options = world.Options with { MaxPipedInputBytes = 50 };
        var worker = world.Start();
        var r = await worker.RunAsync(Spec(Native("ipconfig.exe", Ipconfig), GetDate(null)), Limits, null, CancellationToken.None);
        Assert.True(r.Truncated);
        var req = Assert.Single(world.RunRequests());
        Assert.True(((JsonArray)req["input"]!).Count < 10);
    }

    [Fact]
    public async Task A_native_tool_that_hangs_times_out_with_the_whole_job()
    {
        var world = new FakeCommandWorld { Native = _ => new FakeNativeScript(["first"], [], 0, Hang: true) };
        var worker = world.Start();
        var r = await worker.RunAsync(Spec(Native("ipconfig.exe", Ipconfig)), Limits with { Timeout = TimeSpan.FromMilliseconds(300) }, null, CancellationToken.None);
        Assert.Equal(CommandRunState.TimedOut, r.State);
        Assert.Equal("first", r.Output);
        Assert.True(world.Natives.Single().Process.HasExited);
        Assert.True(world.Workers.Last().Job.Disposed);
        Assert.False(worker.HasSession);
    }

    [Fact]
    public async Task Windows_refusing_the_tool_fails_the_run()
    {
        var world = new FakeCommandWorld();
        var worker = world.Start();
        world.Workers.Last().Job.RefuseStart = true;
        var r = await worker.RunAsync(Spec(Native("ipconfig.exe", Ipconfig)), Limits, null, CancellationToken.None);
        Assert.Equal(CommandRunState.Failed, r.State);
        Assert.Equal(CommandRunCodes.LaunchFailed, r.Code);
    }

    [Fact]
    public void The_argv_rules_are_the_classifiers_own()
    {
        Assert.Null(NativeArgvRules.Check("ipconfig.exe", ["/all"]));
        Assert.Equal(CommandReasons.Secret, NativeArgvRules.Check("ipconfig.exe", ["/displaydns"]));
        Assert.Equal(CommandReasons.NativeArgument, NativeArgvRules.Check("ipconfig.exe", ["/renew"]));
        Assert.Equal(CommandReasons.UncPath, NativeArgvRules.Check("where.exe", ["/r", @"\\evil\x", "y"]));
        Assert.Equal(CommandReasons.NativeArgument, NativeArgvRules.Check("where.exe", ["\uFF3C\uFF3Cevil"]));
        Assert.Equal(CommandReasons.NotAllowed, NativeArgvRules.Check("cmd.exe", ["/c", "dir"]));
        Assert.True(NativeArgvRules.IsKnown("netsh.exe"));
        Assert.False(NativeArgvRules.IsKnown("net.exe"));
    }
}
