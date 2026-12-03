using System.Text;
using System.Text.Json.Nodes;
using OptimizationTool.Transport.Logging;

namespace OptimizationTool.Windows.Commands;

/// <summary>
/// One running powershell.exe worker: its job object (shared with the native tools it runs for), its empty work folder,
/// its environment and its framed channel. Killing it ends the job; disposing it also deletes the folder.
/// </summary>
internal sealed class WorkerSession : IDisposable
{
    private readonly ICommandHost _host;
    private int _disposed;
    private int _killed;

    public ICommandJob Job { get; }
    public ICommandProcess Process { get; }
    public WorkerChannel Channel { get; }
    public string Folder { get; }
    public IReadOnlyDictionary<string, string> Environment { get; }

    private WorkerSession(ICommandHost host, ICommandJob job, ICommandProcess process, WorkerChannel channel, string folder, IReadOnlyDictionary<string, string> environment)
    {
        _host = host;
        Job = job;
        Process = process;
        Channel = channel;
        Folder = folder;
        Environment = environment;
        // A blocking pipe read for the worker's whole life: its own thread, not a pool thread.
        _ = Task.Factory.StartNew(() => Discard(process.Error), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>True while the process has not exited and the session was not killed.</summary>
    public bool Alive => Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _killed) == 0 && Process.ExitCode is null;

    /// <summary>
    /// Starts powershell.exe (<paramref name="powerShell"/>, the verified System32 path) in a new job and work folder, sends
    /// the bootstrap and the nonce, and waits for its hello. Null when anything fails (all of it is undone).
    /// </summary>
    public static async Task<WorkerSession?> StartAsync(ICommandHost host, ICommandJobFactory jobs, string powerShell, TimeSpan timeout, CancellationToken ct)
    {
        string? folder = null;
        ICommandJob? job = null;
        ICommandProcess? process = null;
        var step = "folder"; // the step that failed, for the log
        try
        {
            folder = host.CreateWorkFolder();
            step = "job";
            job = jobs.Create(CommandJobLimits.Default);
            step = "environment";
            var environment = host.Environment(folder);
            step = "launch";
            process = job.Start(new ProcessLaunch(powerShell, WorkerBootstrap.Arguments(), environment, folder, KeepInput: true));
            step = "input";
            if (process.Input is null) throw new InvalidOperationException("The worker has no input.");
            var channel = new WorkerChannel(process.Input, process.Output, WorkerChannel.NewNonce());
            var session = new WorkerSession(host, job, process, channel, folder, environment);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            using var kill = limit.Token.Register(session.Kill); // a blocked pipe read or write ends when the job does
            step = "hello";
            try
            {
                await channel.WriteLineAsync(Convert.ToBase64String(Encoding.UTF8.GetBytes(WorkerBootstrap.Script)), limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
                await channel.WriteLineAsync(channel.Nonce, limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
                var hello = await channel.ReadAsync(limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
                if (hello is not null && Str(hello, "t") == "hello" && hello["v"] is JsonValue v && v.TryGetValue<int>(out var version) && version == WorkerBootstrap.ProtocolVersion)
                    return session;
                AppLog.Current.Warn($"command: worker not started step=hello reason={(hello is null ? "no_frame" : "bad_hello")}", ErrorSites.CommandWorkerUnavailable);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidDataException or ObjectDisposedException)
            {
                var why = ex is OperationCanceledException ? (ct.IsCancellationRequested ? "cancelled" : "timeout") : ex.GetType().Name;
                if (ct.IsCancellationRequested) AppLog.Current.Info($"command: worker not started step=hello reason={why}");
                else AppLog.Current.Warn($"command: worker not started step=hello reason={why}", ErrorSites.CommandWorkerUnavailable);
            }
            session.Dispose();
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var win32 = ex is System.ComponentModel.Win32Exception w ? $" win32={w.NativeErrorCode}" : "";
            AppLog.Current.Warn($"command: worker not started step={step} ex={ex.GetType().Name}{win32}", ErrorSites.CommandWorkerUnavailable);
            process?.Dispose();
            job?.Dispose();
            if (folder is not null) host.DeleteWorkFolder(folder);
            return null;
        }
    }

    public static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static bool Flag(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    /// <summary>Ends the worker and everything in its job (time limit, Stop, a broken frame).</summary>
    public void Kill()
    {
        Interlocked.Exchange(ref _killed, 1);
        if (Volatile.Read(ref _disposed) != 0) return;
        try { Job.Kill(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { Job.Kill(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
        try { Job.Dispose(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
        try { Process.Dispose(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
        _host.DeleteWorkFolder(Folder);
    }

    private static void Discard(Stream stream)
    {
        var buffer = new byte[4096];
        try { while (stream.Read(buffer) > 0) { } }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }
}
