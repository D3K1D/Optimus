using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace OptimizationTool.Host;

/// <summary>Who is on the other end of an accepted pipe connection (protocol §1 "Client identity"). <see cref="Integrity"/>:
/// its token's integrity level RID (0x2000 medium, 0x3000 high, 0x4000 system), null when it could not be read.</summary>
public sealed record ClientInfo(uint ProcessId, SecurityIdentifier? User, uint SessionId, string? ImagePath, uint? Integrity = null);

public static class ClientIdentity
{
    /// <summary>The check itself: same token user SID and same logon session as the host.</summary>
    public static bool IsAllowed(SecurityIdentifier? clientUser, uint clientSession, SecurityIdentifier serverUser, uint serverSession) =>
        clientUser is not null && clientUser.Equals(serverUser) && clientSession == serverSession;

    /// <summary>The integrity level RIDs (S-1-16-RID).</summary>
    public const uint MediumIntegrity = 0x2000, HighIntegrity = 0x3000;

    /// <summary>
    /// S-5: a client at a lower integrity level than the host is refused. When Optimus runs as administrator the host is
    /// elevated (high), and a program at normal integrity (medium) that starts or takes over a genuine OptimizationTool.exe
    /// must not reach the host's approvals, which would then run its steps elevated without a UAC prompt. A client whose
    /// level can't be read is refused unless the host itself is at medium or below. A host at normal integrity sees no change.
    /// </summary>
    public static bool IntegrityAllowed(uint? client, uint server) => client is { } c ? c >= server : server <= MediumIntegrity;

    /// <summary>This process's integrity level RID (medium when it can't be read).</summary>
    public static uint CurrentIntegrity()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return IntegrityOf(identity.AccessToken) ?? MediumIntegrity;
    }

    /// <summary>A token's integrity level RID (TokenIntegrityLevel), or null when it can't be read.</summary>
    internal static uint? IntegrityOf(SafeAccessTokenHandle token)
    {
        GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out var needed);
        if (needed == 0) return null;
        var buffer = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, needed, out _)) return null;
            var sid = new SecurityIdentifier(Marshal.ReadIntPtr(buffer)); // TOKEN_MANDATORY_LABEL.Label.Sid
            var value = sid.Value; // S-1-16-<rid>
            return uint.TryParse(value[(value.LastIndexOf('-') + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var rid)
                && value.StartsWith("S-1-16-", StringComparison.Ordinal) ? rid : null;
        }
        catch (ArgumentException) { return null; }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public static (SecurityIdentifier User, uint Session) Current()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!ProcessIdToSessionId((uint)Environment.ProcessId, out var session)) throw new Win32Exception();
        return (identity.User!, session);
    }

    /// <summary>Reads the client PID from the pipe, then the user SID from that process's token.</summary>
    public static ClientInfo Inspect(NamedPipeServerStream pipe)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid)) throw new Win32Exception();
        if (!ProcessIdToSessionId(pid, out var session)) throw new Win32Exception();

        using var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process.IsInvalid) throw new Win32Exception();

        SecurityIdentifier? user = null;
        uint? integrity = null;
        if (OpenProcessToken(process, TokenQuery, out var token))
        {
            using (token)
            {
                using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
                    user = identity.User;
                integrity = IntegrityOf(token);
            }
        }

        string? image = null;
        var buffer = new char[1024];
        var size = buffer.Length;
        if (QueryFullProcessImageNameW(process, 0, buffer, ref size)) image = new string(buffer, 0, size);
        return new ClientInfo(pid, user, session, image, integrity);
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenIntegrityLevel = 25;

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int infoClass, IntPtr info, uint length, out uint returned);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, [Out] char[] name, ref int size);
}
