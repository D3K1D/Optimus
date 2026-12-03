using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using OptimizationTool.Transport.Logging;
using OptimizationTool.Windows.Actions.Scripts;

namespace OptimizationTool.Windows.Commands;

/// <summary>The real job objects (readonly-commands.md §5.4). Never used by the non-Live tests.</summary>
internal sealed class WindowsCommandJobFactory : ICommandJobFactory
{
    public ICommandJob Create(CommandJobLimits limits) => WindowsCommandJob.Create(limits);
}

/// <summary>
/// A job object for one worker session: kill on close, die on unhandled exception, no breakaway, a per-process memory
/// limit, an active-process limit, and UI restrictions (no clipboard, desktop switching, other processes' USER handles,
/// system parameters, display settings, global atoms or exiting Windows). Its processes are created suspended with no
/// window, only their three pipe handles inherited, assigned to the job, then resumed.
/// </summary>
internal sealed class WindowsCommandJob : ICommandJob
{
    private readonly SafeJobHandle _job;
    private int _disposed;

    private WindowsCommandJob(SafeJobHandle job) => _job = job;

    public static WindowsCommandJob Create(CommandJobLimits limits)
    {
        var job = JobNative.CreateJobObjectW(IntPtr.Zero, null);
        if (job.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var info = new JobNative.JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JobNative.JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = JobNative.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JobNative.JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION
                                 | (limits.Restricted ? CommandJobNative.JOB_OBJECT_LIMIT_PROCESS_MEMORY | CommandJobNative.JOB_OBJECT_LIMIT_ACTIVE_PROCESS : 0),
                    ActiveProcessLimit = limits.Restricted ? (uint)limits.ActiveProcesses : 0,
                },
                ProcessMemoryLimit = limits.Restricted ? (UIntPtr)(ulong)limits.ProcessMemoryBytes : UIntPtr.Zero,
            };
            if (!JobNative.SetInformationJobObject(job, JobNative.JobObjectExtendedLimitInformation, ref info, (uint)Marshal.SizeOf<JobNative.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (!limits.Restricted) return new WindowsCommandJob(job); // m9 §21.3: an approved step's job (kill on close only)
            var ui = new CommandJobNative.JOBOBJECT_BASIC_UI_RESTRICTIONS { UIRestrictionsClass = CommandJobNative.UiRestrictions };
            if (!CommandJobNative.SetInformationJobObject(job, CommandJobNative.JobObjectBasicUIRestrictions, ref ui, (uint)Marshal.SizeOf<CommandJobNative.JOBOBJECT_BASIC_UI_RESTRICTIONS>()))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return new WindowsCommandJob(job);
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    public ICommandProcess Start(ProcessLaunch launch)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var stdin = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        var stdout = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var stderr = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var attributes = IntPtr.Zero;
        var handleList = IntPtr.Zero;
        var env = IntPtr.Zero;
        var pi = default(JobNative.PROCESS_INFORMATION);
        var created = false;
        try
        {
            var handles = new[]
            {
                stdin.ClientSafePipeHandle.DangerousGetHandle(), stdout.ClientSafePipeHandle.DangerousGetHandle(), stderr.ClientSafePipeHandle.DangerousGetHandle(),
            };
            handleList = Marshal.AllocHGlobal(IntPtr.Size * handles.Length);
            Marshal.Copy(handles, 0, handleList, handles.Length);
            var size = IntPtr.Zero;
            JobNative.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            attributes = Marshal.AllocHGlobal(size);
            if (!JobNative.InitializeProcThreadAttributeList(attributes, 1, 0, ref size)) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (!JobNative.UpdateProcThreadAttribute(attributes, 0, (IntPtr)JobNative.PROC_THREAD_ATTRIBUTE_HANDLE_LIST, handleList,
                    (IntPtr)(IntPtr.Size * handles.Length), IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            env = Marshal.StringToHGlobalUni(ScriptProcess.Block(launch.Environment));
            var si = new JobNative.STARTUPINFOEX
            {
                StartupInfo = new JobNative.STARTUPINFO
                {
                    cb = Marshal.SizeOf<JobNative.STARTUPINFOEX>(), dwFlags = JobNative.STARTF_USESTDHANDLES,
                    hStdInput = handles[0], hStdOutput = handles[1], hStdError = handles[2],
                },
                lpAttributeList = attributes,
            };
            // lpApplicationName is the full path: CreateProcess never searches PATH or the working folder for it.
            var commandLine = PowerShellInterpreter.CommandLine(launch.FileName, launch.Arguments);
            if (!JobNative.CreateProcessW(launch.FileName, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, true,
                    JobNative.CREATE_SUSPENDED | JobNative.CREATE_NO_WINDOW | JobNative.EXTENDED_STARTUPINFO_PRESENT | ScriptNative.CREATE_UNICODE_ENVIRONMENT,
                    env, launch.WorkingDirectory, ref si, out pi))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            created = true;
            if (!JobNative.AssignProcessToJobObject(_job, pi.hProcess)) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (JobNative.ResumeThread(pi.hThread) == uint.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error());
            JobNative.CloseHandle(pi.hThread);
            stdin.DisposeLocalCopyOfClientHandle();
            stdout.DisposeLocalCopyOfClientHandle();
            stderr.DisposeLocalCopyOfClientHandle();
            Stream? input = stdin;
            if (!launch.KeepInput)
            {
                stdin.Dispose(); // the child reads end-of-file
                input = null;
            }
            return new WindowsCommandProcess(pi.hProcess, input, stdout, stderr);
        }
        catch
        {
            if (created && pi.hProcess != IntPtr.Zero) JobNative.TerminateProcess(pi.hProcess, 1);
            if (pi.hThread != IntPtr.Zero) JobNative.CloseHandle(pi.hThread);
            if (pi.hProcess != IntPtr.Zero) JobNative.CloseHandle(pi.hProcess);
            stdin.Dispose();
            stdout.Dispose();
            stderr.Dispose();
            throw;
        }
        finally
        {
            if (attributes != IntPtr.Zero)
            {
                JobNative.DeleteProcThreadAttributeList(attributes);
                Marshal.FreeHGlobal(attributes);
            }
            if (handleList != IntPtr.Zero) Marshal.FreeHGlobal(handleList);
            if (env != IntPtr.Zero) Marshal.FreeHGlobal(env);
        }
    }

    public void Kill()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { JobNative.TerminateJobObject(_job, 1); } catch (Exception ex) when (ex is ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { JobNative.TerminateJobObject(_job, 1); } catch (ObjectDisposedException) { }
        _job.Dispose(); // kill on close
    }

    /// <summary>JOBOBJECT_BASIC_ACCOUNTING_INFORMATION.ActiveProcesses through the job's own handle.</summary>
    public int ActiveProcesses
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0) return 0;
            try
            {
                if (CommandJobNative.QueryInformationJobObject(_job, CommandJobNative.JobObjectBasicAccountingInformation, out var info,
                    (uint)Marshal.SizeOf<CommandJobNative.JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>(), IntPtr.Zero))
                    return (int)Math.Min(info.ActiveProcesses, int.MaxValue);
                // The step stops waiting for what it started (as if nothing were left in the job).
                AppLog.Current.Warn($"command: job process count unreadable win32={Marshal.GetLastWin32Error()}", ErrorSites.CommandJobQuery);
                return 0;
            }
            catch (ObjectDisposedException) { return 0; }
        }
    }
}

/// <summary>One process in a <see cref="WindowsCommandJob"/>.</summary>
internal sealed class WindowsCommandProcess(IntPtr process, Stream? input, Stream output, Stream error) : ICommandProcess
{
    private int _disposed;

    public Stream? Input { get; } = input;
    public Stream Output { get; } = output;
    public Stream Error { get; } = error;

    public Task WaitForExitAsync(CancellationToken ct)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handle = new ManualResetEvent(false) { SafeWaitHandle = new SafeWaitHandle(process, ownsHandle: false) };
        var wait = ThreadPool.RegisterWaitForSingleObject(handle, (_, _) => done.TrySetResult(), null, Timeout.Infinite, executeOnlyOnce: true);
        var registration = ct.Register(() => done.TrySetCanceled(ct));
        _ = done.Task.ContinueWith(_ =>
        {
            wait.Unregister(null);
            registration.Dispose();
            handle.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return done.Task;
    }

    public int? ExitCode
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0 || !ScriptNative.GetExitCodeProcess(process, out var code)) return null;
            return code == CommandJobNative.STILL_ACTIVE ? null : unchecked((int)code);
        }
    }

    public void Kill()
    {
        if (Volatile.Read(ref _disposed) == 0) JobNative.TerminateProcess(process, 1);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { Input?.Dispose(); } catch (IOException) { }
        Output.Dispose();
        Error.Dispose();
        JobNative.CloseHandle(process);
    }
}

/// <summary>The real <see cref="ICommandHost"/>.</summary>
internal sealed class WindowsCommandHost(string? workRoot = null) : ICommandHost
{
    private readonly string _root = workRoot ?? Path.Combine(Path.GetTempPath(), "OptimusCommands");

    public string SystemDirectory => PowerShellInterpreter.SystemDirectory;

    public string? LocatePowerShell() => PowerShellInterpreter.Locate().Path;

    public bool IsPlainFile(string path) => NativeTools.IsDirectSystemFile(path, SystemDirectory, NativeTools.OwnAttributes);

    public string CreateWorkFolder()
    {
        Directory.CreateDirectory(_root);
        var folder = Path.Combine(_root, "w-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant());
        Directory.CreateDirectory(folder);
        if (Directory.EnumerateFileSystemEntries(folder).Any()) throw new IOException("The work folder is not empty.");
        return folder;
    }

    public void DeleteWorkFolder(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public IReadOnlyDictionary<string, string> Environment(string workFolder) => WorkerBootstrap.Environment(PowerShellInterpreter.Environment(workFolder), SystemDirectory);
}

internal static class CommandJobNative
{
    public const uint JOB_OBJECT_LIMIT_ACTIVE_PROCESS = 0x00000008, JOB_OBJECT_LIMIT_PROCESS_MEMORY = 0x00000100;
    public const int JobObjectBasicUIRestrictions = 4;
    public const uint STILL_ACTIVE = 259;

    // JOB_OBJECT_UILIMIT_*: HANDLES, READCLIPBOARD, WRITECLIPBOARD, SYSTEMPARAMETERS, DISPLAYSETTINGS, GLOBALATOMS, DESKTOP, EXITWINDOWS.
    public const uint UiRestrictions = 0x0001 | 0x0002 | 0x0004 | 0x0008 | 0x0010 | 0x0020 | 0x0040 | 0x0080;

    [StructLayout(LayoutKind.Sequential)]
    public struct JOBOBJECT_BASIC_UI_RESTRICTIONS
    {
        public uint UIRestrictionsClass;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetInformationJobObject(SafeJobHandle hJob, int infoClass, ref JOBOBJECT_BASIC_UI_RESTRICTIONS info, uint length);

    public const int JobObjectBasicAccountingInformation = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct JOBOBJECT_BASIC_ACCOUNTING_INFORMATION
    {
        public long TotalUserTime;
        public long TotalKernelTime;
        public long ThisPeriodTotalUserTime;
        public long ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount;
        public uint TotalProcesses;
        public uint ActiveProcesses;
        public uint TotalTerminatedProcesses;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool QueryInformationJobObject(SafeJobHandle hJob, int infoClass, out JOBOBJECT_BASIC_ACCOUNTING_INFORMATION info, uint length, IntPtr returnLength);
}
