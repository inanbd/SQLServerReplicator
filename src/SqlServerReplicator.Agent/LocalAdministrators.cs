using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace SqlServerReplicator.Agent;

/// <summary>Who may administer this computer.</summary>
[SupportedOSPlatform("windows")]
internal static class LocalAdministrators
{
    private static readonly SecurityIdentifier Group = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    /// <summary>
    /// Whether the account is the Administrators group, a member of it, or a member of a group in it. False when Windows
    /// can't tell, for example for an account that was deleted or while its domain can't be reached.
    /// </summary>
    public static bool Include(SecurityIdentifier account)
    {
        if (account == Group)
        {
            return true;
        }

        if (Name(Group) is not { } group)
        {
            return false;
        }

        // Windows calls the group by its translated name, without "BUILTIN".
        group = group[(group.IndexOf('\\') + 1)..];
        return Members(group).Contains(account) ||
               (Name(account) is { } name && GroupsOf(name).Contains(group, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The account's name, such as CONTOSO\ana; null when no account has this ID any more.</summary>
    public static string? Name(SecurityIdentifier account)
    {
        try
        {
            return account.Translate(typeof(NTAccount)).Value;
        }
        catch (SystemException)
        {
            return null;
        }
    }

    private static List<SecurityIdentifier> Members(string group)
    {
        var members = new List<SecurityIdentifier>();
        if (NetLocalGroupGetMembers(null, group, 0, out var buffer, MaxLength, out var read, out _, IntPtr.Zero) == 0)
        {
            for (var i = 0; i < read; i++)
            {
                members.Add(new SecurityIdentifier(Marshal.ReadIntPtr(buffer, i * IntPtr.Size)));
            }
        }

        Free(buffer);
        return members;
    }

    /// <summary>The local groups a user is in, also through a domain group.</summary>
    private static List<string> GroupsOf(string user)
    {
        var groups = new List<string>();
        if (NetUserGetLocalGroups(null, user, 0, IncludeIndirect, out var buffer, MaxLength, out var read, out _) == 0)
        {
            for (var i = 0; i < read; i++)
            {
                groups.Add(Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, i * IntPtr.Size))!);
            }
        }

        Free(buffer);
        return groups;
    }

    private static void Free(IntPtr buffer)
    {
        if (buffer != IntPtr.Zero)
        {
            _ = NetApiBufferFree(buffer);
        }
    }

    private const int MaxLength = -1;
    private const int IncludeIndirect = 1;

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetLocalGroupGetMembers(
        string? server, string group, int level, out IntPtr buffer, int preferredLength, out int read, out int total, IntPtr resume);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserGetLocalGroups(
        string? server, string user, int level, int flags, out IntPtr buffer, int preferredLength, out int read, out int total);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);
}
