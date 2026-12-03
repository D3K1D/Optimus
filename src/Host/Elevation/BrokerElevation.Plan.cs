using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using OptimizationTool.Engine.Actions;
using OptimizationTool.Engine.Commands;
using OptimizationTool.Transport.Logging;
using OptimizationTool.Windows.Actions.Broker;

namespace OptimizationTool.Host.Elevation;

// §21 phase 3 part H (contracts/m9-ai-powers.md §21.11 items 4, 5, 11, 12): the host side of the helper's plan session. One
// UAC prompt per plan: the helper is launched, verified and sent the plan (every ticked step); it checks the plan itself and
// shows its own every-step window, then answers plan_ready. From then on the run asks for ONE administrator step at a time
// (plan_next n, 0 = the restore point) and reads that step's frames; user-scope steps run in the host between. The one-helper
// exclusion is held for the whole session and released when the helper process exits (bounded by its lifetime). Frames are
// validated here in full: the nonce, the sequence without gaps, the step number asked for, started before output and end.
public sealed partial class BrokerElevation : IAdminPlans
{
    /// <summary>The wait for plan_ready once the plan is sent: the helper's parse (2 minutes) and its window (3), a minute's margin.</summary>
    internal TimeSpan PlanOpenWait { get; init; } = TimeSpan.FromMinutes(6);

    /// <summary>The wait for each frame of a step: its time limit (10 minutes) and the helper's margins (the pause is not counted).</summary>
    internal TimeSpan PlanFrameWait { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>The wait for plan_end once the plan ended (plan_done sent).</summary>
    internal TimeSpan PlanEndWait { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The exclusion's bound for a plan session (see the one-helper exclusion above): the helper extends its budget per phase,
    /// at most the restore point (10 + 2 minutes) and per administrator step the wait for the host's next frame (45 + 2), the
    /// step (10), the pause (31) and a margin (3).
    /// </summary>
    public static TimeSpan PlanLifetime(AdminPlanRequest request) =>
        Bound(TimeSpan.FromMinutes((request.RestorePoint ? 12 : 0) + 91 * request.Steps.Count(s => s.Admin) + 47));

    public async Task<AdminPlanOpen> OpenAsync(AdminPlanRequest request, CancellationToken stop)
    {
        // The host's own shape check (the helper's strict parse, on a placeholder nonce) before anything is launched.
        if (BrokerPlanRequest.Parse(BrokerPlanRequest.From(new string('0', 64), request).ToJson()) is null) return PlanRefused("bad_request");
        if (!File.Exists(_brokerPath)) return PlanRefused("broker_missing");
        try { await _one.WaitAsync(stop).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new(null, ReadStopped); }
        var life = new HelperLife();
        var bound = PlanLifetime(request);
        var kept = false;
        try
        {
            var nonce = BrokerProtocol.NewNonce();
            if (!_usedNonces.Add(nonce)) return PlanRefused("nonce_reuse");
            // A Stop that came while another helper held the exclusion launches nothing.
            var (opened, refusal) = await OpenAsync(BrokerProtocol.NewPipeName(), nonce, life, CancellationToken.None,
                () => stop.IsCancellationRequested ? ReadStopped : null).ConfigureAwait(false);
            if (refusal is not null) return new(null, refusal) { Ended = life.Ended };
            var session = new PlanSession(this, opened!, nonce, life, bound);
            var code = await session.OpenAsync(BrokerPlanRequest.From(nonce, request), stop, request.WindowShown).ConfigureAwait(false);
            if (code is null)
            {
                kept = true; // the session releases the exclusion when it ends
                return new(session, null);
            }
            await session.ClosePipeAsync().ConfigureAwait(false);
            // A not-started exit that proved the code was logged with its exit (not started after request); this is the session's end.
            var notOpened = $"broker: plan session not opened {Why(code)} steps={request.Steps.Count} admin={request.Steps.Count(s => s.Admin)}";
            if (AdminFailCases.UserCancelled(code)) AppLog.Current.Info(notOpened, ErrorSites.BrokerPlanNotOpened);
            else AppLog.Current.Warn(notOpened, ErrorSites.BrokerPlanNotOpened);
            return new(null, code) { Ended = life.Ended };
        }
        finally
        {
            if (!kept) Release(life, bound);
        }
    }

    /// <summary>A plan refused by the host before anything was launched: logged with the caller's line.</summary>
    private static AdminPlanOpen PlanRefused(string code,
        [System.Runtime.CompilerServices.CallerFilePath] string file = "", [System.Runtime.CompilerServices.CallerLineNumber] int line = 0,
        [System.Runtime.CompilerServices.CallerMemberName] string member = "")
    {
        AppLog.Current.Write(LogLevel.Warn, $"broker: plan refused {Why(code)}", ErrorSites.BrokerPlanRefused, null, file, line, member);
        return new(null, code);
    }

    /// <summary>One open plan session: the verified pipe, the launch's nonce and the helper's frames in sequence.</summary>
    private sealed class PlanSession(BrokerElevation owner, NamedPipeServerStream pipe, string nonce, HelperLife life, TimeSpan bound) : IAdminPlanSession
    {
        private readonly SemaphoreSlim _write = new(1, 1);
        private readonly SemaphoreSlim _step = new(1, 1);
        private int _seq;
        private int _stopSent;
        private int _disposed;
        private bool _ended;
        private bool _broken;
        private string? _endCode;

        public Task Ended => life.Ended ?? Unobservable;

        /// <summary>Sends the plan and waits for plan_ready. Null: open; else why not (nothing ran: the helper runs nothing before plan_next).</summary>
        public async Task<string?> OpenAsync(BrokerPlanRequest request, CancellationToken stop, Action? windowShown = null)
        {
            life.RequestSent = true; // from here the helper may have the request (it runs nothing before plan_next)
            if (!await WriteAsync(request.ToJson()).ConfigureAwait(false)) return await NoAnswerCodeAsync("broker_timeout").ConfigureAwait(false);
            // The helper has the plan: it checks it and shows its own window next (the run's waiting line follows).
            try { windowShown?.Invoke(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                AppLog.Current.Warn($"broker: plan callback threw what=window_shown ex={ex.GetType().Name}", ErrorSites.BrokerPlanCallback);
            }
            using var onStop = stop.Register(SendStop);
            var (f, why) = await ReadAsync(owner.PlanOpenWait).ConfigureAwait(false);
            if (f is { Kind: "ready" }) return null;
            if (f is { Kind: "session_end" }) return f.Code ?? (f.State == "declined" ? "broker_cancelled" : f.State);
            _broken = true;
            return await NoAnswerCodeAsync(why ?? "bad_response").ConfigureAwait(false);
        }

        /// <summary>No ready and no end frame: the helper's exit code when it proves nothing was written, else <paramref name="fallback"/>.</summary>
        private async Task<string> NoAnswerCodeAsync(string fallback)
        {
            await ClosePipeAsync().ConfigureAwait(false); // a helper still waiting sees the host gone and exits
            if (await owner.NothingWrittenAsync(life).ConfigureAwait(false) is not { } exit) return fallback;
            LogNotStartedAfterRequest("plan ", exit); // the exit proved nothing was run
            return exit.Code;
        }

        public Task<AdminStepResult> RunAsync(int n, AdminStepPause pause, CancellationToken stop) => RunAsync(n, pause, null, stop);

        public async Task<AdminStepResult> RunAsync(int n, AdminStepPause pause, Action? started, CancellationToken stop)
        {
            await _step.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (_ended || _broken || Volatile.Read(ref _disposed) != 0) return AdminStepResult.NotStarted(_endCode ?? "interrupted");
                // Stop ends the session (the helper ends it after the step): no later step is asked for, so none can be lost.
                if (stop.IsCancellationRequested || Volatile.Read(ref _stopSent) != 0) return AdminStepResult.NotStarted("stopped");
                if (!await WriteAsync(BrokerPlanCommands.Next(nonce, n)).ConfigureAwait(false)) return Lost("interrupted");
                using var onStop = stop.Register(SendStop);
                var isStarted = false;
                var output = new StringBuilder();
                var truncated = false;
                while (true)
                {
                    var (f, _) = await ReadAsync(owner.PlanFrameWait).ConfigureAwait(false);
                    switch (f)
                    {
                        case { Kind: "started" } when f.N == n && !isStarted:
                            isStarted = true;
                            try { started?.Invoke(); }
                            catch (Exception ex) { AppLog.Current.Warn($"broker: plan callback threw what=started n={n} ex={ex.GetType().Name}", ErrorSites.BrokerPlanCallback); } // ignored
                            break;
                        case { Kind: "output" } when f.N == n && isStarted:
                            if (output.Length + f.Text!.Length <= BrokerPlanFrames.MaxStepOutputChars) output.Append(f.Text);
                            else truncated = true;
                            break;
                        case { Kind: "paused" } when f.N == n && !isStarted && n > 0:
                            bool go;
                            try { go = await pause(f.Signature!, f.Signatures).ConfigureAwait(false); }
                            catch (Exception) { go = false; }
                            if (go && !stop.IsCancellationRequested)
                            {
                                if (!await WriteAsync(BrokerPlanCommands.Continue(nonce, n)).ConfigureAwait(false)) return Lost("interrupted");
                            }
                            else SendStop();
                            break;
                        case { Kind: "end" } when f.N == n:
                            // Only a step that never started may end without its started frame (not started, or skipped at the pause).
                            if (!isStarted && f.State is not ("not_started" or "skipped")) return Broken(n, isStarted);
                            return new AdminStepResult(f.State!, f.ExitCode, output.ToString(), truncated || f.Truncated, f.Code, f.Signatures)
                            {
                                RestorePoint = n == 0 ? f.RestorePoint : null,
                            };
                        case { Kind: "session_end" }:
                            // The helper ended the session before this step's end: what it was doing can't be told once it started.
                            return isStarted ? Lost(f.Code ?? "interrupted") : AdminStepResult.NotStarted(f.Code ?? f.State!);
                        default:
                            return Broken(n, isStarted);
                    }
                }
            }
            finally { _step.Release(); }
        }

        /// <summary>A frame out of place, a gap, a lost pipe or a wait run out: Stop is sent and the step's result is unknown.</summary>
        private AdminStepResult Broken(int n, bool started)
        {
            _broken = true;
            SendStop();
            AppLog.Current.Warn($"broker: plan frames broke off n={n} started={(started ? "yes" : "no")} result=unknown", ErrorSites.BrokerPlanBroken);
            return Lost("interrupted");
        }

        /// <summary>The helper or the pipe went away (or broke off) once the step may have started: Optimus can't tell how far it got.</summary>
        private static AdminStepResult Lost(string code) => new("lost", null, "", false, code, []);

        /// <summary>The next helper frame within <paramref name="wait"/>: (frame, null) or (null, why). The sequence must have no gap.</summary>
        private async Task<(BrokerPlanFrames.Parsed? Frame, string? Why)> ReadAsync(TimeSpan wait)
        {
            using var limit = new CancellationTokenSource(wait);
            JsonNode? node;
            try { node = await BrokerProtocol.ReadAsync(pipe, limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { _broken = true; return (null, "broker_timeout"); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException) { _broken = true; return (null, "bad_response"); }
            if (BrokerPlanFrames.Parse(node, nonce) is not { } f || f.Seq != _seq + 1)
            {
                _broken = true;
                return (null, "bad_response");
            }
            _seq = f.Seq;
            if (f.Kind == "session_end")
            {
                _ended = true;
                _endCode = f.Code ?? f.State;
            }
            return (f, null);
        }

        /// <summary>One host frame, bounded (10 s); false when it could not be written.</summary>
        private async Task<bool> WriteAsync(JsonObject frame)
        {
            await _write.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await BrokerProtocol.WriteAsync(pipe, frame, limit.Token).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or InvalidDataException)
            {
                _broken = true;
                return false;
            }
            finally { _write.Release(); }
        }

        /// <summary>Stop, once: the helper ends every process of the step and the session.</summary>
        private void SendStop()
        {
            if (Interlocked.Exchange(ref _stopSent, 1) != 0) return;
            _ = Task.Run(() => WriteAsync(BrokerStop.ToJson(nonce)));
        }

        public async Task ClosePipeAsync()
        {
            try { await pipe.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        }

        /// <summary>The plan ended: plan_done, the helper's plan_end (briefly), the pipe closed; the exclusion follows the process.</summary>
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            await _step.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                // After Stop the helper is already ending the session (its plan_end may be waiting to be read; it reads no
                // further frame), so plan_done is not sent then: only its end is read.
                if (!_ended && !_broken && (Volatile.Read(ref _stopSent) != 0 || await WriteAsync(BrokerPlanCommands.Done(nonce)).ConfigureAwait(false)))
                    while (!_ended && !_broken) await ReadAsync(owner.PlanEndWait).ConfigureAwait(false);
                await ClosePipeAsync().ConfigureAwait(false);
            }
            finally
            {
                _step.Release();
                owner.Release(life, bound);
            }
        }
    }
}
