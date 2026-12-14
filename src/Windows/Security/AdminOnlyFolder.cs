using System.Security.AccessControl;
using System.Security.Principal;

namespace OptimizationTool.Windows.Security;

/// <summary>One access entry of a file or folder: who, the rights mask, allow or deny, and whether it only passes down to
/// children (inherit-only entries, such as CREATOR OWNER's, give nothing on the object itself).</summary>
public sealed record AclEntry(SecurityIdentifier? Sid, uint Mask, bool Allow, bool InheritOnly);

/// <summary>A file's or folder's owner and access entries, and whether it is a reparse point (a junction or a link).</summary>
public sealed record PathSecurity(bool IsReparsePoint, SecurityIdentifier? Owner, IReadOnlyList<AclEntry> Entries);

/// <summary>Reads a path's security (production: <see cref="WindowsPathSecurityReader"/>; tests: a fake).</summary>
public interface IPathSecurityReader
{
    /// <summary>The path's security, or null when nothing is there.</summary>
    PathSecurity? Read(string path);
}

/// <summary>
/// S-12: whether the elevated helper (OptimizationTool.Broker.exe) sits in a place only administrators can change. UAC runs
/// the helper, and every DLL beside it, with administrator rights, so a helper in a folder the user can write (a source
/// build's bin folder, an unzipped copy) would let same-user malware swap a file before the user approves UAC. The MSI
/// install under Program Files passes. The host checks before it asks UAC; the helper checks again when it starts.
/// <para>The rule: the helper and its folder are no reparse point, are owned by Administrators, SYSTEM or TrustedInstaller,
/// and give nobody else any right to write, add, delete or change permissions. Each folder above them is no reparse point,
/// has such an owner, and gives nobody else a right to rename or replace what is in it (delete, delete child, change
/// permissions or owner, full control). Deny entries and inherit-only entries are ignored.</para>
/// </summary>
public static class AdminOnlyFolder
{
    public const string Missing = "missing", Network = "network", ReparsePoint = "reparse_point", Owner = "owner", Writable = "writable";

    private static readonly SecurityIdentifier Admins = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier TrustedInstaller = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    // File and folder rights.
    private const uint WriteData = 0x2, AppendData = 0x4, WriteEa = 0x10, DeleteChild = 0x40, WriteAttributes = 0x100,
        Delete = 0x10000, WriteDac = 0x40000, WriteOwner = 0x80000, GenericAll = 0x10000000, GenericWrite = 0x40000000;

    /// <summary>Any change to the object itself or what it holds.</summary>
    private const uint AnyWrite = WriteData | AppendData | WriteEa | DeleteChild | WriteAttributes | Delete | WriteDac | WriteOwner | GenericAll | GenericWrite;

    /// <summary>What lets someone rename or replace an entry of a folder above.</summary>
    private const uint Replace = DeleteChild | Delete | WriteDac | WriteOwner | GenericAll;

    private static bool Trusted(SecurityIdentifier? sid) =>
        sid is not null && (sid.Equals(Admins) || sid.Equals(SystemSid) || sid.Equals(TrustedInstaller));

    /// <summary>Null when <paramref name="programPath"/> and the folders above it are administrator-only; otherwise the
    /// first reason found (<see cref="Missing"/>, <see cref="Network"/>, <see cref="ReparsePoint"/>, <see cref="Owner"/>,
    /// <see cref="Writable"/>).</summary>
    public static string? Refusal(string programPath, IPathSecurityReader reader)
    {
        string full;
        try { full = Path.GetFullPath(programPath); }
        catch (ArgumentException) { return Missing; }
        if (full.StartsWith(@"\\", StringComparison.Ordinal)) return Network;
        var mask = AnyWrite;
        for (var path = full; !string.IsNullOrEmpty(path); path = Path.GetDirectoryName(path))
        {
            if (reader.Read(path) is not { } s) return Missing;
            if (s.IsReparsePoint) return ReparsePoint;
            if (!Trusted(s.Owner)) return Owner;
            if (s.Entries.Any(e => e.Allow && !e.InheritOnly && !Trusted(e.Sid) && (e.Mask & mask) != 0)) return Writable;
            // The program and its own folder: no write at all; the folders above: nothing that renames or replaces.
            if (!string.Equals(path, full, StringComparison.OrdinalIgnoreCase)) mask = Replace;
        }
        return null;
    }
}

/// <summary>The real <see cref="IPathSecurityReader"/>: attributes and the security descriptor (owner and DACL), read only.</summary>
public sealed class WindowsPathSecurityReader : IPathSecurityReader
{
    public PathSecurity? Read(string path)
    {
        try
        {
            FileSystemSecurity security;
            FileAttributes attributes;
            if (Directory.Exists(path))
            {
                var d = new DirectoryInfo(path);
                attributes = d.Attributes;
                security = d.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            }
            else if (File.Exists(path))
            {
                var f = new FileInfo(path);
                attributes = f.Attributes;
                security = f.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            }
            else return null;
            var entries = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .OfType<FileSystemAccessRule>()
                .Select(r => new AclEntry(r.IdentityReference as SecurityIdentifier, unchecked((uint)r.FileSystemRights),
                    r.AccessControlType == AccessControlType.Allow, r.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)))
                .ToList();
            return new PathSecurity(attributes.HasFlag(FileAttributes.ReparsePoint), security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier, entries);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or IdentityNotMappedException)
        {
            return new PathSecurity(false, null, []); // unreadable: no trusted owner, refused
        }
    }
}
