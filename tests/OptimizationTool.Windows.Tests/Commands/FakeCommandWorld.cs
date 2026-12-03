using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using OptimizationTool.Engine.Commands;
using OptimizationTool.Windows.Commands;

namespace OptimizationTool.Windows.Tests.Commands;

/// <summary>
/// Fakes for the worker's seams: no process is started. A fake powershell.exe is a task on the other end of real in-process
/// anonymous pipes (so blocking reads end only when the other side closes, as with a real process), answering the
/// bootstrap's protocol; fake native tools write lines and exit. A job's Kill ends every fake process in it.
/// </summary>
internal sealed class FakeCommandWorld
{
    public const string System32 = @"C:\Windows\System32";
    public const string PowerShell = System32 + @"\WindowsPowerShell\v1.0\powershell.exe";
    public const string Modules = System32 + @"\WindowsPowerShell\v1.0\Modules";

    /// <summary>A parse with no statements and no errors, as the emitter writes it.</summary>
    public const string EmptyAst = """{"v":1,"statements":[],"errors":[],"requirements":false,"usings":0,"paramBlock":false,"namedBlocks":false,"traps":false,"truncated":false}""";

    public FakeHost Host { get; }
    public FakeJobs Jobs { get; }
    public WorkerOptions Options { get; set; } = new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(10), 1024 * 1024);

    /// <summary>Other processes each new job starts with (what an approved step started and left running).</summary>
    public int JobChildren { get; set; }

    /// <summary>Whether a new fake powershell.exe says hello.</summary>
    public bool Hello { get; set; } = true;
    /// <summary>Called on the describe result's commands before it is sent (to make a command not match).</summary>
    public Action<List<JsonObject>>? MutateDescribe { get; set; }
    public Func<JsonObject, FakeWorker, Task> OnParse { get; set; } = (_, w) => w.SendAsync(new JsonObject { ["t"] = "result", ["ast"] = EmptyAst });
    public Func<JsonObject, FakeWorker, Task> OnRun { get; set; } = async (_, w) =>
    {
        await w.SendAsync(new JsonObject { ["t"] = "line", ["s"] = "ok" });
        await w.SendAsync(End());
    };
    /// <summary>What a fake native tool does (default: one line "native", exit 0).</summary>
    public Func<ProcessLaunch, FakeNativeScript> Native { get; set; } = _ => new FakeNativeScript(["native"], [], 0);

    public ConcurrentQueue<FakeWorker> Workers { get; } = new();
    public ConcurrentQueue<(ProcessLaunch Launch, FakeProcess Process, FakeJob Job)> Natives { get; } = new();

    public FakeCommandWorld()
    {
        Host = new FakeHost();
        Jobs = new FakeJobs(this);
    }

    public static JsonObject End(bool failed = false, bool hadErrors = false, bool truncated = false) =>
        new() { ["t"] = "end", ["failed"] = failed, ["hadErrors"] = hadErrors, ["truncated"] = truncated, ["error"] = null };

    public WindowsCommandWorkerFactory Factory() => new(CommandManifest.Default, Host, Jobs, Options);

    public PowerShellCommandWorker Start() => Assert.IsType<PowerShellCommandWorker>(Factory().Start("task-1"));

    /// <summary>The run requests every fake powershell.exe received, in order.</summary>
    public List<JsonObject> RunRequests() => [.. Workers.SelectMany(w => w.Requests).Where(r => (string?)r["op"] == "run")];

    /// <summary>The describe answer for the shipped manifest: every cmdlet as Get-Command would report it on a matching PC.</summary>
    public List<JsonObject> Describe()
    {
        var list = new List<JsonObject>();
        foreach (var (name, m) in CommandManifest.Default.Cmdlets.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var core = m.Module == WorkerCatalog.CoreModule;
            var ps = new JsonArray();
            foreach (var p in m.Parameters) ps.Add(p.Name);
            list.Add(new JsonObject
            {
                ["name"] = m.Name, ["module"] = m.Module, ["type"] = m.CommandType, ["parameters"] = ps,
                ["base"] = core ? null : Modules + "\\" + m.Module,
                ["path"] = core ? null : Modules + "\\" + m.Module + "\\" + m.Module + ".psd1",
            });
        }
        MutateDescribe?.Invoke(list);
        return list;
    }

    public static async Task Until(Func<bool> condition, int ms = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > ms) throw new TimeoutException("The condition did not become true.");
            await Task.Delay(10);
        }
    }
}

internal sealed record FakeNativeScript(IReadOnlyList<string> Stdout, IReadOnlyList<string> Stderr, int ExitCode, bool Hang = false);

internal sealed class FakeHost : ICommandHost
{
    public string SystemDirectory => FakeCommandWorld.System32;
    public string? PowerShellPath { get; set; } = FakeCommandWorld.PowerShell;
    /// <summary>Files that are NOT plain files (missing or behind a reparse point).</summary>
    public HashSet<string> NotPlain { get; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentQueue<string> Created { get; } = new();
    public ConcurrentQueue<string> Deleted { get; } = new();
    private int _n;

    public string? LocatePowerShell() => PowerShellPath;
    public bool IsPlainFile(string path) => !NotPlain.Contains(path);

    public string CreateWorkFolder()
    {
        var f = @"C:\Fake\OptimusCommands\w-" + Interlocked.Increment(ref _n);
        Created.Enqueue(f);
        return f;
    }

    public void DeleteWorkFolder(string folder) => Deleted.Enqueue(folder);

    public IReadOnlyDictionary<string, string> Environment(string workFolder) =>
        WorkerBootstrap.Environment(new Dictionary<string, string> { ["SystemRoot"] = @"C:\Windows", ["PATH"] = @"C:\Users\x\bin;C:\Windows\System32", ["TEMP"] = workFolder }, SystemDirectory);
}

internal sealed class FakeJobs(FakeCommandWorld world) : ICommandJobFactory
{
    public ConcurrentQueue<FakeJob> Created { get; } = new();
    public bool Refuse { get; set; }

    public ICommandJob Create(CommandJobLimits limits)
    {
        if (Refuse) throw new System.ComponentModel.Win32Exception(5);
        var job = new FakeJob(world, limits);
        Created.Enqueue(job);
        return job;
    }
}

internal sealed class FakeJob(FakeCommandWorld world, CommandJobLimits limits) : ICommandJob
{
    private readonly List<FakeProcess> _processes = [];
    public CommandJobLimits Limits { get; } = limits;
    public int Kills;
    public bool Disposed;
    public bool RefuseStart { get; set; }

    public ICommandProcess Start(ProcessLaunch launch)
    {
        if (Disposed) throw new ObjectDisposedException(nameof(FakeJob));
        if (RefuseStart) throw new System.ComponentModel.Win32Exception(1816);
        var p = new FakeProcess(launch.KeepInput);
        lock (_processes) _processes.Add(p);
        if (launch.FileName == FakeCommandWorld.PowerShell)
        {
            var w = new FakeWorker(world, p, launch, this);
            world.Workers.Enqueue(w);
            w.Run();
        }
        else
        {
            world.Natives.Enqueue((launch, p, this));
            var script = world.Native(launch);
            _ = Task.Run(async () =>
            {
                try
                {
                    // Native tools write in the console's OEM code page.
                    foreach (var l in script.Stdout) await p.WriteOutAsync(l, NativeTools.OutputEncoding());
                    foreach (var l in script.Stderr) await p.WriteErrAsync(l, NativeTools.OutputEncoding());
                    if (!script.Hang) p.Exit(script.ExitCode);
                }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            });
        }
        return p;
    }

    public void Kill()
    {
        Interlocked.Increment(ref Kills);
        Volatile.Write(ref Children, 0);
        lock (_processes) foreach (var p in _processes) p.Exit(1);
    }

    public void Dispose()
    {
        Disposed = true;
        Kill();
    }

    /// <summary>Processes a step started that are not fake processes of this world (an installer left running): ended by Kill.</summary>
    public int Children = world.JobChildren;

    public int ActiveProcesses
    {
        get
        {
            lock (_processes) return _processes.Count(p => !p.HasExited) + Volatile.Read(ref Children);
        }
    }
}

/// <summary>A fake process on real anonymous pipes: the host reads Output/Error and writes Input; the fake does the opposite.</summary>
internal sealed class FakeProcess : ICommandProcess
{
    private readonly AnonymousPipeServerStream? _in;
    private readonly AnonymousPipeServerStream _out = new(PipeDirection.In);
    private readonly AnonymousPipeServerStream _err = new(PipeDirection.In);
    private readonly AnonymousPipeClientStream? _inReader;
    private readonly AnonymousPipeClientStream _outWriter;
    private readonly AnonymousPipeClientStream _errWriter;
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _lock = new();
    private int? _code;
    public int Kills;

    public FakeProcess(bool keepInput)
    {
        if (keepInput)
        {
            _in = new AnonymousPipeServerStream(PipeDirection.Out);
            _inReader = new AnonymousPipeClientStream(PipeDirection.In, _in.ClientSafePipeHandle);
        }
        _outWriter = new AnonymousPipeClientStream(PipeDirection.Out, _out.ClientSafePipeHandle);
        _errWriter = new AnonymousPipeClientStream(PipeDirection.Out, _err.ClientSafePipeHandle);
    }

    public Stream? Input => _in;
    public Stream Output => _out;
    public Stream Error => _err;
    public Stream? InputReader => _inReader;
    public bool HasExited => _exited.Task.IsCompleted;

    public int? ExitCode { get { lock (_lock) return _code; } }

    public Task WaitForExitAsync(CancellationToken ct) => _exited.Task.WaitAsync(ct);

    public async Task WriteOutAsync(string line, Encoding? encoding = null) => await Write(_outWriter, line, encoding);
    public async Task WriteErrAsync(string line, Encoding? encoding = null) => await Write(_errWriter, line, encoding);

    private static async Task Write(Stream s, string line, Encoding? encoding)
    {
        var bytes = (encoding ?? Encoding.UTF8).GetBytes(line + "\n");
        await s.WriteAsync(bytes);
        await s.FlushAsync();
    }

    public void Kill()
    {
        Interlocked.Increment(ref Kills);
        Exit(1);
    }

    /// <summary>Ends the fake: its output pipes close (the host reads end-of-file).</summary>
    public void Exit(int code)
    {
        lock (_lock)
        {
            if (_code is not null) return;
            _code = code;
        }
        try { _outWriter.Dispose(); } catch (IOException) { }
        try { _errWriter.Dispose(); } catch (IOException) { }
        _exited.TrySetResult();
    }

    public void Dispose()
    {
        Exit(-1);
        try { _in?.Dispose(); } catch (IOException) { }
        _out.Dispose();
        _err.Dispose();
    }
}

/// <summary>A fake powershell.exe speaking the bootstrap's protocol.</summary>
internal sealed class FakeWorker(FakeCommandWorld world, FakeProcess process, ProcessLaunch launch, FakeJob job)
{
    private readonly SemaphoreSlim _write = new(1, 1);

    public FakeProcess Process { get; } = process;
    public ProcessLaunch Launch { get; } = launch;
    public FakeJob Job { get; } = job;
    public string? Bootstrap { get; private set; }
    public string? Nonce { get; private set; }
    public ConcurrentQueue<JsonObject> Requests { get; } = new();

    public void Run() => _ = Task.Factory.StartNew(LoopAsync, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

    private async Task LoopAsync()
    {
        try
        {
            using var reader = new StreamReader(Process.InputReader!, Encoding.ASCII);
            var b = await reader.ReadLineAsync();
            if (b is null) return;
            Bootstrap = Encoding.UTF8.GetString(Convert.FromBase64String(b));
            Nonce = await reader.ReadLineAsync();
            if (!world.Hello) return; // never answers: the host's start timeout ends it
            await SendAsync(new JsonObject { ["t"] = "hello", ["v"] = 1, ["ps"] = "5.1.26100.1" });
            while (await reader.ReadLineAsync() is { } line)
            {
                if (Process.HasExited) return;
                var request = (JsonObject)JsonNode.Parse(Convert.FromBase64String(line))!;
                Requests.Enqueue(request);
                switch ((string?)request["op"])
                {
                    case "parse": await world.OnParse(request, this); break;
                    case "describe":
                        var commands = new JsonArray();
                        foreach (var c in world.Describe()) commands.Add(c);
                        await SendAsync(new JsonObject { ["t"] = "result", ["commands"] = commands });
                        break;
                    case "run": await world.OnRun(request, this); break;
                    default: await SendAsync(new JsonObject { ["t"] = "error", ["code"] = "unknown_op" }); break;
                }
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    public Task SendAsync(JsonObject frame) => SendRawAsync(Nonce + " " + Convert.ToBase64String(Encoding.UTF8.GetBytes(frame.ToJsonString())));

    public async Task SendRawAsync(string line)
    {
        await _write.WaitAsync();
        try { await Process.WriteOutAsync(line); }
        finally { _write.Release(); }
    }

    /// <summary>The fake powershell.exe dies (a crash, or the job killed).</summary>
    public void Exit() => Process.Exit(1);
}
