using System.ComponentModel;
using System.Text;
using System.Text.Json.Nodes;
using OptimizationTool.Engine.Commands;
using OptimizationTool.Transport.Logging;
using OptimizationTool.Windows.Actions.Scripts;

namespace OptimizationTool.Windows.Commands;

/// <summary>The worker's stable codes in <see cref="CommandRunResult.Code"/> (null on a clean run, a time-out or a Stop).</summary>
public static class CommandRunCodes
{
    /// <summary>The worker could not be started or restarted on this PC.</summary>
    public const string WorkerUnavailable = "worker_unavailable";
    /// <summary>The spec is not one this worker runs (version, kinds, shape, an unknown parameter).</summary>
    public const string BadSpec = "bad_spec";
    /// <summary>A command in the spec is not offered on this PC.</summary>
    public const string NotOffered = "not_offered";
    /// <summary>A native tool's path is not the host's own System32 resolution, or the file is not a plain file there.</summary>
    public const string NativePath = "native_path";
    /// <summary>A native tool's argv failed the tool's read-only rules when checked again.</summary>
    public const string NativeArgument = "native_argument";
    /// <summary>Windows refused to start a native tool.</summary>
    public const string LaunchFailed = "launch_failed";
    /// <summary>The worker broke mid-run (it exited, or a frame could not be read); the next command starts a new one.</summary>
    public const string WorkerFailed = "worker_failed";
    /// <summary>PowerShell reported an error (terminating or not); the output says which.</summary>
    public const string CommandError = "command_error";
    /// <summary>A native tool ended with a non-zero exit code.</summary>
    public const string ExitCode = "exit_code";
}

/// <summary>The worker's time limits (tests shorten them).</summary>
internal sealed record WorkerOptions(TimeSpan StartTimeout, TimeSpan DescribeTimeout, TimeSpan ParseTimeout, TimeSpan IdleTimeout, int MaxPipedInputBytes)
{
    public static readonly WorkerOptions Default = new(
        StartTimeout: TimeSpan.FromSeconds(30),
        DescribeTimeout: TimeSpan.FromSeconds(120),
        ParseTimeout: TimeSpan.FromSeconds(20),
        IdleTimeout: TimeSpan.FromMinutes(2),
        MaxPipedInputBytes: 16 * 1024 * 1024);
}

/// <summary>
/// The command worker of one task (§21.11 items 1, 2, 7; readonly-commands.md §5): one long-lived Windows PowerShell 5.1
/// process, one command at a time. <see cref="ParseAsync"/> runs part A's emitter; <see cref="RunAsync"/> checks the spec
/// again (version, offered commands, native paths and argv), then runs each statement: cmdlets in a fresh locked runspace
/// inside the worker, native tools started by the host in the worker's job, a native tool's output fed as pipeline input
/// to the cmdlets after it. A time-out kills the job (<c>timed_out</c>), Stop kills it (<c>stopped</c>); the next request
/// starts a new worker. Two idle minutes or disposal close it. Fails closed: anything unexpected ends the worker and the
/// request fails.
/// </summary>
internal sealed class PowerShellCommandWorker : ICommandWorker
{
    private readonly CommandManifest _manifest;
    private readonly WorkerCatalog _catalog;
    private readonly ICommandHost _host;
    private readonly ICommandJobFactory _jobs;
    private readonly string _powerShell;
    private readonly WorkerOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _life = new();
    private readonly Timer _idle;
    private WorkerSession? _session;
    private int _sessionsStarted;
    private int _disposed;

    public PowerShellCommandWorker(CommandManifest manifest, WorkerCatalog catalog, ICommandHost host, ICommandJobFactory jobs, string powerShell,
        WorkerOptions options, WorkerSession? first)
    {
        _manifest = manifest;
        _catalog = catalog;
        _host = host;
        _jobs = jobs;
        _powerShell = powerShell;
        _options = options;
        _session = first;
        if (first is not null) _sessionsStarted = 1;
        _idle = new Timer(_ => OnIdle(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        if (first is not null) ArmIdle();
    }

    public IReadOnlySet<string> Offered => _catalog.Offered;

    /// <summary>How many powershell.exe workers this task has started (tests).</summary>
    internal int SessionsStarted => Volatile.Read(ref _sessionsStarted);

    /// <summary>True while a worker process is up (tests).</summary>
    internal bool HasSession => _session is not null;

    /// <summary>The current worker process, if any (tests).</summary>
    internal WorkerSession? CurrentSession => _session;

    public async Task<PsParse> ParseAsync(string text, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (Volatile.Read(ref _disposed) != 0) return ParseUnavailable("disposed");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = await EnsureAsync(ct).ConfigureAwait(false);
            if (session is null) return ParseUnavailable("worker_unavailable");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, _life.Token);
            limit.CancelAfter(_options.ParseTimeout);
            using var kill = limit.Token.Register(session.Kill);
            try
            {
                await session.Channel.SendAsync(new JsonObject { ["op"] = "parse", ["text"] = text }, limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
                while (true)
                {
                    var frame = await session.Channel.ReadAsync(limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
                    if (frame is null) break;
                    var t = WorkerSession.Str(frame, "t");
                    if (t == "result") return PsParse.FromJson(WorkerSession.Str(frame, "ast"));
                    if (t == "error") return ParseUnavailable("error_frame code=" + FrameCode(frame));
                    if (t != "line") break; // anything else is out of protocol
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidDataException or ObjectDisposedException)
            {
                CloseSession();
                ct.ThrowIfCancellationRequested();
                return ParseUnavailable(ex is OperationCanceledException ? (_life.IsCancellationRequested ? "disposed" : "timeout") : "worker_failed ex=" + ex.GetType().Name);
            }
            CloseSession();
            return ParseUnavailable("out_of_protocol");
        }
        finally
        {
            ArmIdle();
            _gate.Release();
        }
    }

    public async Task<CommandRunResult> RunAsync(CommandSpec spec, CommandRunLimits limits, IProgress<string>? lines, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(limits);
        if (Volatile.Read(ref _disposed) != 0) return NotStarted(CommandRunCodes.WorkerUnavailable, "worker");
        if (limits.Timeout <= TimeSpan.Zero && limits.Timeout != Timeout.InfiniteTimeSpan) return NotStarted(CommandRunCodes.BadSpec, "limits");
        var (plan, refusal, kind) = Plan(spec);
        if (plan is null) return NotStarted(refusal!, kind ?? "spec");
        try { await _gate.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return Stopped("waiting"); }
        var output = new OutputBuffer(Math.Max(0, limits.MaxOutputBytes), lines);
        try
        {
            if (ct.IsCancellationRequested) return Stopped("waiting");
            var session = await EnsureAsync(ct).ConfigureAwait(false);
            if (session is null)
            {
                return ct.IsCancellationRequested || _life.IsCancellationRequested
                    ? Stopped("starting")
                    : NotStarted(CommandRunCodes.WorkerUnavailable, "worker");
            }
            using var timeout = new CancellationTokenSource(limits.Timeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token, _life.Token);
            using var kill = linked.Token.Register(session.Kill); // a blocked pipe ends with the job
            try
            {
                var exit = 0;
                string? code = null;
                foreach (var statement in plan)
                {
                    var (e, c) = await RunStatementAsync(session, statement, output, linked.Token).ConfigureAwait(false);
                    if (e != 0) (exit, code) = (e, c);
                    if (output.Full) break;
                }
                return new CommandRunResult(exit == 0 ? CommandRunState.Done : CommandRunState.Failed, exit, output.Text, output.Truncated, exit == 0 ? null : code);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidDataException or ObjectDisposedException or WorkerGoneException)
            {
                CloseSession();
                if (ct.IsCancellationRequested || _life.IsCancellationRequested)
                    return Stopped("running", output);
                if (timeout.IsCancellationRequested)
                {
                    AppLog.Current.Warn($"command: run timed out reason=timed_out limitMs={(long)limits.Timeout.TotalMilliseconds} statements={plan.Count} truncated={YesNo(output.Truncated)}",
                        ErrorSites.CommandTimedOut);
                    return new CommandRunResult(CommandRunState.TimedOut, null, output.Text, output.Truncated, null);
                }
                AppLog.Current.Warn($"command: run failed reason={CommandRunCodes.WorkerFailed} ex={ex.GetType().Name}", ErrorSites.CommandRunFailed);
                return new CommandRunResult(CommandRunState.Failed, null, output.Text, output.Truncated, CommandRunCodes.WorkerFailed);
            }
            catch (LaunchFailedException ex)
            {
                var inner = ex.InnerException;
                var win32 = inner is Win32Exception w ? $" win32={w.NativeErrorCode}" : "";
                AppLog.Current.Warn($"command: run failed reason={CommandRunCodes.LaunchFailed} kind=native ex={inner?.GetType().Name ?? "none"}{win32}", ErrorSites.CommandRunFailed);
                return new CommandRunResult(CommandRunState.Failed, null, output.Text, output.Truncated, CommandRunCodes.LaunchFailed);
            }
        }
        finally
        {
            ArmIdle();
            _gate.Release();
        }
    }

    /// <summary>A refusal before anything ran: its code and the kind of element that failed (never its name or values).</summary>
    private static CommandRunResult NotStarted(string code, string kind)
    {
        AppLog.Current.Warn($"command: not started reason={code} kind={kind}", ErrorSites.CommandNotStarted);
        return new(CommandRunState.NotStarted, null, "", false, code);
    }

    /// <summary>Stop (the user's, or the task's end): an Info line, never a fault.</summary>
    private static CommandRunResult Stopped(string when, OutputBuffer? output = null)
    {
        AppLog.Current.Info($"command: run stopped when={when}");
        return new CommandRunResult(CommandRunState.Stopped, null, output?.Text ?? "", output?.Truncated ?? false, null);
    }

    /// <summary>The parse could not be had (fail closed: the classifier then refuses): why, as a fixed key.</summary>
    private static PsParse ParseUnavailable(string why)
    {
        AppLog.Current.Warn($"command: parse unavailable reason={why}", ErrorSites.CommandParseUnavailable);
        return PsParse.Unavailable;
    }

    /// <summary>An error frame's code (the bootstrap's own: bad_request, unknown_op, failed), else "other". Never its message.</summary>
    private static string FrameCode(JsonObject frame) =>
        WorkerSession.Str(frame, "code") is "bad_request" or "unknown_op" or "failed" ? WorkerSession.Str(frame, "code")! : "other";

    private static string YesNo(bool b) => b ? "yes" : "no";

    // ---- The spec, checked again before anything starts.

    /// <summary>One statement as it will run: an optional native head (with its resolved path) and the cmdlets after it.</summary>
    private sealed record PlannedStatement(SpecElement? Native, string? NativePath, IReadOnlyList<SpecElement> Cmdlets, bool MergeErrors);

    /// <summary>The plan, or the refusal code and the kind of element it is about (spec, statement, element, native, cmdlet, parameter).</summary>
    private (List<PlannedStatement>? Plan, string? Code, string? Kind) Plan(CommandSpec spec)
    {
        if (spec.Version != CommandSpec.CurrentVersion || spec.Statements is null || spec.Statements.Count == 0) return (null, CommandRunCodes.BadSpec, "spec");
        var plan = new List<PlannedStatement>();
        foreach (var s in spec.Statements)
        {
            if (s?.Pipeline is null || s.Pipeline.Count == 0) return (null, CommandRunCodes.BadSpec, "statement");
            SpecElement? native = null;
            string? nativePath = null;
            var cmdlets = new List<SpecElement>();
            for (var i = 0; i < s.Pipeline.Count; i++)
            {
                var el = s.Pipeline[i];
                if (el is null) return (null, CommandRunCodes.BadSpec, "element");
                switch (el.Kind)
                {
                    case SpecKinds.Native:
                        if (i != 0) return (null, CommandRunCodes.BadSpec, "native"); // a native tool only heads a pipeline
                        var (path, code) = NativeTools.Resolve(el, _catalog.Offered, _host);
                        if (path is null) return (null, code, "native");
                        (native, nativePath) = (el, path);
                        break;
                    case SpecKinds.Cmdlet:
                        var (problem, kind) = CheckCmdlet(el);
                        if (problem is not null) return (null, problem, kind);
                        cmdlets.Add(el);
                        break;
                    default:
                        return (null, CommandRunCodes.BadSpec, "element");
                }
            }
            plan.Add(new PlannedStatement(native, nativePath, cmdlets, s.MergeErrors));
        }
        return (plan, null, null);
    }

    private (string? Code, string? Kind) CheckCmdlet(SpecElement el)
    {
        if (!_catalog.Offered.Contains(el.Name) || !_catalog.CmdletModules.TryGetValue(el.Name, out var module)) return (CommandRunCodes.NotOffered, "cmdlet");
        if (el.Module is null || !el.Module.Equals(module, StringComparison.OrdinalIgnoreCase)) return (CommandRunCodes.NotOffered, "cmdlet");
        if (!_manifest.Cmdlets.TryGetValue(el.Name, out var m) || el.Path is not null || el.Argv is not null || el.Parameters is null) return (CommandRunCodes.BadSpec, "cmdlet");
        foreach (var p in el.Parameters)
        {
            if (p is null || !m.Parameters.Any(x => x.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase))) return (CommandRunCodes.BadSpec, "parameter");
        }
        return (null, null);
    }

    // ---- Running.

    private async Task<(int Exit, string? Code)> RunStatementAsync(WorkerSession session, PlannedStatement s, OutputBuffer output, CancellationToken ct)
    {
        if (s.Native is null) return await RunCmdletsAsync(session, s.Cmdlets, s.MergeErrors, null, output, ct).ConfigureAwait(false);
        if (s.Cmdlets.Count == 0)
        {
            var alone = await RunNativeAsync(session, s.NativePath!, s.Native.Argv!, piped: null, output, ct).ConfigureAwait(false);
            return alone.Exit == 0 || alone.Cut ? (0, null) : (alone.Exit, CommandRunCodes.ExitCode);
        }
        var piped = new PipedInput(_options.MaxPipedInputBytes, s.MergeErrors);
        var native = await RunNativeAsync(session, s.NativePath!, s.Native.Argv!, piped, output, ct).ConfigureAwait(false);
        if (piped.Cut) output.MarkTruncated();
        var (exit, code) = await RunCmdletsAsync(session, s.Cmdlets, s.MergeErrors, piped.Lines, output, ct).ConfigureAwait(false);
        return native.Exit != 0 && !native.Cut ? (native.Exit, CommandRunCodes.ExitCode) : (exit, code);
    }

    /// <summary>Cmdlets in a fresh locked runspace in the worker; <paramref name="input"/> = a native tool's lines.</summary>
    private async Task<(int Exit, string? Code)> RunCmdletsAsync(WorkerSession session, IReadOnlyList<SpecElement> cmdlets, bool merge, IReadOnlyList<string>? input,
        OutputBuffer output, CancellationToken ct)
    {
        if (output.Full) return (0, null);
        await session.Channel.SendAsync(Request(cmdlets, merge, input, output.Remaining), ct).WaitAsync(ct).ConfigureAwait(false);
        while (true)
        {
            var frame = await session.Channel.ReadAsync(ct).WaitAsync(ct).ConfigureAwait(false) ?? throw new WorkerGoneException();
            switch (WorkerSession.Str(frame, "t"))
            {
                case "line":
                    output.Add(WorkerSession.Str(frame, "s") ?? "");
                    break;
                case "end":
                    if (WorkerSession.Flag(frame, "truncated")) output.MarkFull();
                    return WorkerSession.Flag(frame, "failed") || WorkerSession.Flag(frame, "hadErrors") ? (1, CommandRunCodes.CommandError) : (0, null);
                case "error":
                    AppLog.Current.Warn($"command: run failed reason={CommandRunCodes.WorkerFailed} kind=error_frame code={FrameCode(frame)}", ErrorSites.CommandRunFailed);
                    return (1, CommandRunCodes.WorkerFailed);
                default:
                    throw new WorkerGoneException();
            }
        }
    }

    internal JsonObject Request(IReadOnlyList<SpecElement> cmdlets, bool merge, IReadOnlyList<string>? input, int maxBytes)
    {
        var modules = WorkerCatalog.Closure(cmdlets.Select(c => _catalog.CmdletModules[c.Name]));
        var paths = new JsonArray();
        foreach (var m in modules) // in import order
            if (_catalog.ModulePaths.TryGetValue(m, out var path)) paths.Add(path);
        var visible = new HashSet<string>(modules, StringComparer.OrdinalIgnoreCase) { WorkerCatalog.CoreModule };
        var publicNames = new JsonArray();
        foreach (var (name, module) in _catalog.CmdletModules.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            if (visible.Contains(module)) publicNames.Add(module + "\\" + name);
        var pipeline = new JsonArray();
        foreach (var c in cmdlets)
        {
            var ps = new JsonArray();
            foreach (var p in c.Parameters)
            {
                var o = new JsonObject { ["name"] = p.Name };
                if (p.Value is not null) o["value"] = p.Value.DeepClone();
                ps.Add(o);
            }
            pipeline.Add(new JsonObject { ["command"] = _catalog.CmdletModules[c.Name] + "\\" + c.Name, ["params"] = ps });
        }
        JsonNode? inputNode = null;
        if (input is not null)
        {
            var a = new JsonArray();
            foreach (var l in input) a.Add(l);
            inputNode = a;
        }
        return new JsonObject
        {
            ["op"] = "run", ["modules"] = paths, ["public"] = publicNames, ["pipeline"] = pipeline, ["merge"] = merge, ["input"] = inputNode,
            ["maxBytes"] = maxBytes, ["width"] = WorkerBootstrap.Width,
        };
    }

    private sealed record NativeOutcome(int Exit, bool Cut);

    /// <summary>
    /// Starts a native tool in the session's job by its resolved full path with the exact argv, stdin at end-of-file, the
    /// session's environment and folder. Alone: its lines go to the output (killed at the cap). Piped: collected for the
    /// cmdlets after it (stderr too with <c>2&gt;&amp;1</c>, else to the output), killed at the piped-input cap.
    /// </summary>
    private static async Task<NativeOutcome> RunNativeAsync(WorkerSession session, string path, IReadOnlyList<string> argv, PipedInput? piped, OutputBuffer output, CancellationToken ct)
    {
        ICommandProcess process;
        try { process = session.Job.Start(new ProcessLaunch(path, argv, session.Environment, session.Folder, KeepInput: false)); }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException) { throw new LaunchFailedException(ex); }
        using (process)
        {
            var cut = 0;
            void Cut() { if (Interlocked.Exchange(ref cut, 1) == 0) process.Kill(); }
            void OnOut(string line)
            {
                if (piped is null) { if (!output.Add(line)) Cut(); }
                else if (!piped.Add(line)) Cut();
            }
            void OnErr(string line)
            {
                if (piped is not null && piped.MergeErrors) { if (!piped.Add(line)) Cut(); }
                else if (!output.Add(line)) Cut();
            }
            var encoding = NativeTools.OutputEncoding();
            var outTask = Task.Run(() => ScriptProcess.DrainAsync(process.Output, encoding, OnOut), CancellationToken.None);
            var errTask = Task.Run(() => ScriptProcess.DrainAsync(process.Error, encoding, OnErr), CancellationToken.None);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            try { await Task.WhenAll(outTask, errTask).WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); }
            catch (TimeoutException) { AppLog.Current.Debug("command: native tool output still open 5 s after it exited"); }
            var wasCut = Volatile.Read(ref cut) != 0;
            if (wasCut)
            {
                // Sizes only: which cap ended the tool (the output's, or the piped input's for the cmdlets after it).
                if (piped is { Cut: true }) AppLog.Current.Info($"command: native tool ended at the piped-input cap capBytes={piped.MaxBytes} usedBytes={piped.UsedBytes}");
                else AppLog.Current.Info($"command: native tool ended at the output cap remainingBytes={output.Remaining}");
            }
            return new NativeOutcome(process.ExitCode ?? -1, wasCut);
        }
    }

    // ---- The session's life.

    private async Task<WorkerSession?> EnsureAsync(CancellationToken ct)
    {
        if (_session is { Alive: true }) return _session;
        CloseSession();
        if (Volatile.Read(ref _disposed) != 0) return null;
        using var life = CancellationTokenSource.CreateLinkedTokenSource(ct, _life.Token);
        // A new worker after the first: the last one timed out, was stopped, broke or closed when idle.
        var respawn = Volatile.Read(ref _sessionsStarted) > 0;
        var session = await WorkerSession.StartAsync(_host, _jobs, _powerShell, _options.StartTimeout, life.Token).ConfigureAwait(false);
        if (session is null) return null;
        if (respawn) AppLog.Current.Info($"command: worker respawned sessions={Volatile.Read(ref _sessionsStarted) + 1}");
        if (Volatile.Read(ref _disposed) != 0)
        {
            session.Dispose();
            return null;
        }
        Interlocked.Increment(ref _sessionsStarted);
        _session = session;
        return session;
    }

    private void CloseSession()
    {
        var s = Interlocked.Exchange(ref _session, null);
        s?.Dispose();
    }

    private void ArmIdle()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { _idle.Change(_options.IdleTimeout, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Two minutes without a request: close the worker (the next request starts a new one).</summary>
    private void OnIdle()
    {
        if (!_gate.Wait(0)) return; // busy: the request re-arms the timer when it ends
        try
        {
            if (_session is not null) AppLog.Current.Info($"command: worker closed when idle idleMs={(long)_options.IdleTimeout.TotalMilliseconds}");
            CloseSession();
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _life.CancelAsync().ConfigureAwait(false); // a running request ends as stopped
        var entered = await _gate.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        if (!entered) AppLog.Current.Warn("command: closing the worker: a request still held it after 10 s; closed anyway", ErrorSites.CommandWorkerClose);
        try
        {
            await _idle.DisposeAsync().ConfigureAwait(false);
            CloseSession();
        }
        finally
        {
            if (entered) _gate.Release();
        }
    }

    private sealed class WorkerGoneException : Exception;

    private sealed class LaunchFailedException(Exception inner) : Exception("A native tool could not be started.", inner);

    /// <summary>A native tool's lines on their way into the cmdlets, capped.</summary>
    private sealed class PipedInput(int maxBytes, bool mergeErrors)
    {
        private readonly object _lock = new();
        private readonly List<string> _lines = [];
        private long _used;

        public int MaxBytes => maxBytes;
        public long UsedBytes { get { lock (_lock) return _used; } }

        public bool MergeErrors { get; } = mergeErrors;
        public bool Cut { get; private set; }

        public IReadOnlyList<string> Lines
        {
            get { lock (_lock) return [.. _lines]; }
        }

        public bool Add(string line)
        {
            lock (_lock)
            {
                if (Cut) return false;
                var n = Encoding.UTF8.GetByteCount(line) + 1L;
                if (_used + n > maxBytes) { Cut = true; return false; }
                _used += n;
                _lines.Add(line);
                return true;
            }
        }
    }
}

/// <summary>
/// The run's raw output, capped in UTF-8 bytes (one byte per line end); each accepted line is reported as it comes. Leading
/// and trailing blank lines are left out of <see cref="Text"/> (Out-String's padding).
/// </summary>
internal sealed class OutputBuffer(int maxBytes, IProgress<string>? lines)
{
    private readonly object _lock = new();
    private readonly List<string> _lines = [];
    private long _used;
    private bool _truncated;
    private bool _full;

    /// <summary>Something was left out (here, in the worker, or of a native tool's piped output).</summary>
    public bool Truncated { get { lock (_lock) return _truncated; } }

    /// <summary>No more room: a line was refused here, or the worker cut its output at the cap.</summary>
    public bool Full { get { lock (_lock) return _full; } }

    public int Remaining { get { lock (_lock) return (int)Math.Max(0, maxBytes - _used); } }

    public bool Add(string line)
    {
        lock (_lock)
        {
            if (_full) return false;
            var n = Encoding.UTF8.GetByteCount(line) + 1L;
            if (_used + n > maxBytes)
            {
                _truncated = _full = true;
                return false;
            }
            _used += n;
            _lines.Add(line);
        }
        lines?.Report(line);
        return true;
    }

    public void MarkTruncated()
    {
        lock (_lock) _truncated = true;
    }

    public void MarkFull()
    {
        lock (_lock) _truncated = _full = true;
    }

    public string Text
    {
        get
        {
            lock (_lock)
            {
                var first = 0;
                var last = _lines.Count - 1;
                while (first <= last && string.IsNullOrWhiteSpace(_lines[first])) first++;
                while (last >= first && string.IsNullOrWhiteSpace(_lines[last])) last--;
                return first > last ? "" : string.Join('\n', _lines.Skip(first).Take(last - first + 1));
            }
        }
    }
}
