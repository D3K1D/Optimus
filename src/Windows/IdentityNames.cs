using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using OptimizationTool.Engine.Actions.Scripts;

namespace OptimizationTool.Windows;

/// <summary>
/// m9 §21 review A5: the names Windows holds beyond the account and PC name, for the command output's name map: the
/// account's full name (NetUserGetInfo level 10), the registered owner and organisation, the Microsoft-account e-mail
/// (the IdentityCRL key names) and the DNS domain and primary DNS suffix. Pure reads; anything unreadable is skipped, so the
/// map falls back to the account and PC names.
/// </summary>
public static class IdentityNames
{
    /// <summary><see cref="ScrubIdentity.Current"/> with the other names added.</summary>
    public static ScrubIdentity Current()
    {
        var identity = ScrubIdentity.Current();
        return identity.WithNames(Safe(FullNames), Safe(Owners), Safe(Emails), Safe(DnsDomains));
    }

    private static List<string?> Safe(Func<IEnumerable<string?>> read)
    {
        try { return [.. read()]; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return []; }
    }

    private static IEnumerable<string?> FullNames()
    {
        if (NetUserGetInfo(null, Environment.UserName, 10, out var buffer) != 0 || buffer == IntPtr.Zero) return [];
        try
        {
            var info = Marshal.PtrToStructure<UserInfo10>(buffer);
            return [info.FullName];
        }
        finally { _ = NetApiBufferFree(buffer); }
    }

    private static IEnumerable<string?> Owners()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        return [key?.GetValue("RegisteredOwner") as string, key?.GetValue("RegisteredOrganization") as string];
    }

    /// <summary>A Microsoft account signed in to Windows leaves a key named after its e-mail here.</summary>
    private static IEnumerable<string?> Emails()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\IdentityCRL\UserExtendedProperties");
        return key is null ? [] : [.. key.GetSubKeyNames().Where(n => n.Contains('@'))];
    }

    private static IEnumerable<string?> DnsDomains()
    {
        var list = new List<string?> { IPGlobalProperties.GetIPGlobalProperties().DomainName };
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters");
        list.Add(key?.GetValue("Domain") as string);
        list.Add(key?.GetValue("NV Domain") as string);
        return list;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct UserInfo10
    {
        public string? Name;
        public string? Comment;
        public string? UserComment;
        public string? FullName;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserGetInfo(string? serverName, string userName, int level, out IntPtr buffer);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);
}
