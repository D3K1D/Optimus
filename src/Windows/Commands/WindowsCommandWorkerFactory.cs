using System.Text.Json.Nodes;
using OptimizationTool.Engine.Commands;
using OptimizationTool.Transport.Logging;

namespace OptimizationTool.Windows.Commands;

/// <summary>
/// Starts the command worker for a task (§21 phase 1; the backlog's "Accepted runtime design"). <see cref="Start"/> blocks
/// until the worker is up (call it off the UI thread): the verified System32 powershell.exe in a new job, the bootstrap's
/// hello, and once per factory the offered check (each manifest cmdlet against the local Get-Command: name, module,
/// parameter names; each native tool against the host's own System32). Null when any of that fails: commands are then
/// unavailable on this PC.
/// </summary>
public sealed class WindowsCommandWorkerFactory : ICommandWorkerFactory
{
    private readonly CommandManifest _manifest;
    private readonly ICommandHost _host;
    private readonly ICommandJobFactory _jobs;
    private readonly WorkerOptions _options;
    private readonly object _lock = new();
    private WorkerCatalog? _catalog;

    /// <param name="manifest">The shipped manifest (<see cref="CommandManifest.Default"/>).</param>
    /// <param name="workRoot">Where the workers' empty work folders are made (default: the user's temp folder).</param>
    public WindowsCommandWorkerFactory(CommandManifest manifest, string? workRoot = null)
        : this(manifest, new WindowsCommandHost(workRoot), new WindowsCommandJobFactory(), WorkerOptions.Default) { }

    internal WindowsCommandWorkerFactory(CommandManifest manifest, ICommandHost host, ICommandJobFactory jobs, WorkerOptions options)
    {
        _manifest = manifest;
        _host = host;
        _jobs = jobs;
        _options = options;
    }

    public ICommandWorker? Start(string taskId)
    {
        lock (_lock)
        {
            try
            {
                var (worker, reason) = Task.Run(StartAsync).GetAwaiter().GetResult();
                if (worker is null)
                    AppLog.Current.Warn($"command: worker unavailable reason={reason} {Counts()}", ErrorSites.CommandWorkerUnavailable);
                return worker;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                AppLog.Current.Warn($"command: worker unavailable reason=start_threw ex={ex.GetType().Name} {Counts()}", ErrorSites.CommandWorkerUnavailable);
                return null;
            }
        }
    }

    /// <summary>
    /// The offered check's counts for the log (never a name): what the manifest lists, what this PC offers and the rest, or
    /// "offered=unknown" before the first check has come back.
    /// </summary>
    private string Counts()
    {
        var listed = _manifest.Cmdlets.Count + _manifest.Natives.Count;
        return _catalog is { } c ? $"listed={listed} offered={c.Offered.Count} notOffered={Math.Max(0, listed - c.Offered.Count)}" : $"listed={listed} offered=unknown";
    }

    /// <summary>The worker, or null with the reason (a fixed key) it could not be started.</summary>
    private async Task<(ICommandWorker? Worker, string Reason)> StartAsync()
    {
        var powerShell = _host.LocatePowerShell();
        if (powerShell is null) return (null, "no_powershell");
        var session = await WorkerSession.StartAsync(_host, _jobs, powerShell, _options.StartTimeout, CancellationToken.None).ConfigureAwait(false);
        if (session is null) return (null, "session_not_started");
        var catalog = _catalog;
        if (catalog is null)
        {
            string? why;
            (catalog, why) = await DescribeAsync(session).ConfigureAwait(false);
            // Get-Command loaded every listed module into this process: start the task's worker lean.
            session.Dispose();
            if (catalog is null) return (null, why ?? "describe_failed");
            _catalog = catalog;
            AppLog.Current.Info($"command: offered check done {Counts()}");
            session = await WorkerSession.StartAsync(_host, _jobs, powerShell, _options.StartTimeout, CancellationToken.None).ConfigureAwait(false);
            if (session is null) return (null, "session_not_restarted");
        }
        return (new PowerShellCommandWorker(_manifest, catalog, _host, _jobs, powerShell, _options, session), "none");
    }

    /// <summary>The offered check: the catalog, or null with why (describe_timeout, describe_broken, describe_shape, required_not_offered).</summary>
    private async Task<(WorkerCatalog? Catalog, string? Why)> DescribeAsync(WorkerSession session)
    {
        using var limit = new CancellationTokenSource(_options.DescribeTimeout);
        using var kill = limit.Token.Register(session.Kill);
        try
        {
            var names = new JsonArray();
            foreach (var n in WorkerCatalog.Names(_manifest)) names.Add(n);
            await session.Channel.SendAsync(new JsonObject { ["op"] = "describe", ["names"] = names }, limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
            var frame = await session.Channel.ReadAsync(limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
            if (frame is null || WorkerSession.Str(frame, "t") != "result") return (null, "describe_broken");
            var local = WorkerCatalog.ReadDescribe(frame);
            if (local is null) return (null, "describe_shape");
            // Null: the commands every run needs are not offered here (Out-String, Write-Output, the Utility module).
            return WorkerCatalog.Compute(_manifest, local, _host.SystemDirectory, _host.IsPlainFile) is { } catalog ? (catalog, null) : (null, "required_not_offered");
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidDataException or ObjectDisposedException)
        {
            return (null, ex is OperationCanceledException ? "describe_timeout" : $"describe_failed ex={ex.GetType().Name}");
        }
    }
}
