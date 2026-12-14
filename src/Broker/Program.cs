// One-shot elevated helper for administrator actions (contracts/m4-actions.md §5, m9-ai-powers.md §3.5).
// Launched only by the host (BrokerElevation) through UAC with exactly: --pipe <name> --nonce <hex>.
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using OptimizationTool.Broker;
using OptimizationTool.Windows.Actions.Broker;

// Load DLLs only from System32 (plus the app's own managed assemblies, which the runtime binds itself).
BrokerNative.SetDefaultDllDirectories(0x00000800 /* LOAD_LIBRARY_SEARCH_SYSTEM32 */);
BrokerNative.SetDllDirectoryW("");

if (BrokerArgs.Parse(args) is not { } parsed) return BrokerExit.BadArguments;

// S-12: the host checked before asking UAC; checked again here, before anything is read. A helper whose file or folders
// someone other than administrators can change exits SetupFailed (nothing read or written).
if (OptimizationTool.Windows.Security.AdminOnlyFolder.Refusal(Environment.ProcessPath ?? "", new OptimizationTool.Windows.Security.WindowsPathSecurityReader()) is not null)
    return BrokerExit.SetupFailed;

// UAC + the broker's own window (3 min) + up to 6 steps; a restore point can take several minutes. Once the steps are
// known the session sets the rest of the budget (a repair tool's own deadline, up to 90 minutes, plus margins).
using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(15));
// m9 §20.12: a failure before any request is read exits SetupFailed (nothing read or written), so the host can end its
// wait at once and say so, instead of an unknown result.
NamedPipeClientStream pipe;
PeerInfo self, server;
try
{
    // Identification only: the host can see who we are but can't impersonate the elevated token.
    pipe = new NamedPipeClientStream(".", parsed.Pipe, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
    await pipe.ConnectAsync(10_000, budget.Token);
    self = PeerIdentity.Self();
    server = PeerIdentity.Server(pipe);
}
catch (Exception)
{
    return BrokerExit.SetupFailed;
}
using var connected = pipe;
var sessionStarted = false; // until the session runs, nothing was read: an exception before it is SetupFailed
try
{
    // m9 §13 R1: the journal is a trusted chain from %ProgramData%, held while the broker runs.
    var files = new WindowsTrustedFileSystem(self.User!);
    using var journal = new ProtectedJournal(TrustedChain.ProgramData, BrokerJournalFiles.DefaultRoot, self.User!, files);
    // m9 §17.2: administrator checks read through WMI only (no write, no method outside the allowlist).
    using var wmi = new OptimizationTool.Windows.Actions.Broker.Reads.WindowsReadWmi();
    var planWindow = new BrokerPlanWindow();
    var session = new BrokerSession(new BrokerSessionOptions(
        parsed.Nonce,
        Path.Combine(AppContext.BaseDirectory, "OptimizationTool.Host.exe"),
        self,
        BrokerRegistry.Create(),
        journal,
        new FileNonceLedger(journal),
        new BrokerConfirmWindow())
    {
        ExtendBudget = rest => { try { budget.CancelAfter(rest + TimeSpan.FromMinutes(1)); } catch (ObjectDisposedException) { } },
        // m9 §17.2: administrator checks, shown in the helper's own window and read by its compiled adapters.
        // m9 §21.11 item 6: command items are parsed, classified and run by part B's locked worker, started from this
        // elevated process (the same bootstrap, manifest and classifier as the host's), only once a request has one.
        Reads = new BrokerReadOptions(OptimizationTool.Windows.Actions.Broker.Reads.BrokerReads.Create(wmi), new BrokerReadWindow(), journal)
        {
            // §21 review C4: the elevated read worker's folders are in a trusted chain under %ProgramData% (only
            // administrators can write to it), held while the worker runs; never the user's %TEMP%\OptimusCommands.
            Commands = new OptimizationTool.Windows.Commands.WindowsCommandWorkerFactory(OptimizationTool.Engine.Commands.CommandManifest.Default, PlanFolderTrust.ReadRoot),
            HoldWorkRoot = () => TrustedChain.Open(files, TrustedChain.ProgramData, PlanFolderTrust.ReadRoot),
        },
        // §21 phase 3 H: a plan with administrator steps. The helper's own guard (the same sg-3 as the host's) and a parser
        // of its own, whose worker folders are made in a trusted chain under %ProgramData% (held while it parses); the same
        // approved-step runner as the host's (System32 PowerShell 5.1, a job), in the plan's scratch folder once that is
        // checked and held; the downloaded-installer rule's seams; the restore point; its every-step window and journal.
        Plans = new BrokerPlanOptions(
            new OptimizationTool.Engine.Commands.StepGuard(),
            // §21 final R item 2: the steps are assessed with the environment they run with (their folder as TEMP and TMP).
            new OptimizationTool.Engine.Commands.WorkerStepParser(
                new OptimizationTool.Windows.Commands.WindowsCommandWorkerFactory(OptimizationTool.Engine.Commands.CommandManifest.Default, PlanFolderTrust.ParseRoot),
                stepEnvironment: OptimizationTool.Windows.Commands.WindowsCommandStepRunner.AdministratorGuardEnvironment()),
            // §21 review C1: each administrator step's environment is built from scratch (System32 module path only).
            OptimizationTool.Windows.Commands.WindowsCommandStepRunner.ForAdministrator(),
            new OptimizationTool.Windows.Commands.WindowsProgramSignatures(),
            new OptimizationTool.Windows.Commands.WindowsDownloadZones(),
            new OptimizationTool.Windows.Actions.RestorePoint.WindowsRestorePointSystem(),
            planWindow,
            journal,
            // §21 review C3: the administrator steps' folder (working folder and TEMP) is the helper's own, new, under
            // %ProgramData% where only administrators can write; named after the host's scratch folder.
            folder => PlanFolderTrust.CreateRunFolder(files, TrustedChain.ProgramData, PlanFolderTrust.RunRoot, folder))
        {
            RunAnyway = planWindow, // §21 review D4: "Run it anyway" on an administrator step is confirmed here
            HoldWorkRoot = () => TrustedChain.Open(files, TrustedChain.ProgramData, PlanFolderTrust.ParseRoot),
        },
    });
    sessionStarted = true;
    var result = await session.RunAsync(connected, server, budget.Token);
    // m9 §17.2: a check that didn't return is still running on its own thread; leave at once (no disposal of the WMI
    // connection it uses), which ends the stuck work with the process.
    if (result.Code == "timeout") Environment.Exit(BrokerExit.NothingWritten);
    // §21 phase 3 H: a write (a plan's restore point) that didn't return in time is still running on its own thread: leave at once.
    if (result.Code == "write_timeout") Environment.Exit(BrokerExit.Wrote);
    // m9 §20.12: an unverified server gets no answer; its own exit code tells the host nothing was read or written.
    return BrokerExit.Of(result.Code, result.Wrote);
}
catch (Exception)
{
    return sessionStarted ? BrokerExit.Exception : BrokerExit.SetupFailed;
}

namespace OptimizationTool.Broker
{
    /// <summary>Strict argument parsing: exactly "--pipe NAME --nonce HEX", both well-formed.</summary>
    public sealed record BrokerArgs(string Pipe, string Nonce)
    {
        public static BrokerArgs? Parse(string[] args)
        {
            if (args.Length != 4 || args[0] != "--pipe" || args[2] != "--nonce") return null;
            if (!BrokerProtocol.IsValidPipeName(args[1]) || !BrokerProtocol.IsValidNonce(args[3])) return null;
            return new BrokerArgs(args[1], args[3]);
        }
    }

    internal static class BrokerNative
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetDefaultDllDirectories(uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetDllDirectoryW(string path);
    }
}
