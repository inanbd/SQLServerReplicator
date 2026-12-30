using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace SqlServerReplicator.Agent;

/// <summary>The agent's data folder belongs to somebody who could change what the agent does. The message says what to do.</summary>
internal sealed class DataFolderException(string message) : Exception(message);

/// <summary>
/// Keeps the agent's data folder to the system and the administrators: it holds the servers' passwords (encrypted for the
/// system account, but there's no reason to show them) and says what the service does. Everybody may create folders in
/// ProgramData, and whoever owns a folder can always give themselves access again. So the owner counts as much as the
/// access rules, of the folder, the one around it and everything in it.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class AgentDataFolder
{
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);

    /// <summary>Whose folders are accepted, who owns them from then on and who can open them. Tests use other accounts: they don't run as an administrator.</summary>
    internal sealed record Accounts(Func<SecurityIdentifier, bool> IsTrusted, SecurityIdentifier Owner, IReadOnlyList<SecurityIdentifier> FullControl);

    private static readonly Accounts Default = new(IsAdministrator, Administrators, [LocalSystem, Administrators]);

    /// <summary>
    /// Why the folder can't be used as it is, with what to do about it; null when it can, or doesn't exist yet. Changes nothing.
    /// </summary>
    public static string? Problem(string folder, Accounts? accounts = null)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var parent = Path.GetDirectoryName(folder)!;
        var known = new Dictionary<SecurityIdentifier, bool>();
        try
        {
            foreach (var item in new FileSystemInfo[] { new DirectoryInfo(parent) }.Concat(Everything(new DirectoryInfo(folder))).Where(i => i.Exists))
            {
                if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    return $"{item.FullName} is a link to another place, where the agent can't keep its data safe. Nothing was changed. " +
                           "Delete the link, or put a real folder in its place, and try again.";
                }

                SecurityIdentifier? owner;
                try
                {
                    owner = Owner(item);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    continue; // Gone since it was listed: a running agent creates and deletes files here.
                }

                if (owner is null || !(known.TryGetValue(owner, out var trusted) ? trusted : known[owner] = (accounts ?? Default).IsTrusted(owner)))
                {
                    var who = owner is null ? "nobody" : LocalAdministrators.Name(owner) ?? $"an account that no longer exists ({owner})";
                    return $"{item.FullName} belongs to {who}, not to an administrator of this computer. Its owner could change what the Sync Agent does. {Advice(parent)}";
                }
            }
        }
        catch (UnauthorizedAccessException) when (Environment.IsPrivilegedProcess)
        {
            return $"{folder} is closed to the administrators of this computer, so the Sync Agent can't tell who can change it. {Advice(parent)}";
        }

        return null;
    }

    /// <summary>
    /// Creates the folder, or takes it over from an administrator: from now on it and everything in it belongs to the
    /// administrators, and only they and the system can open it. Throws a <see cref="DataFolderException"/>, and leaves the
    /// folder alone, when it belongs to somebody else.
    /// </summary>
    public static void Secure(string folder, Accounts? accounts = null)
    {
        accounts ??= Default;
        var directory = new DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)));

        // First the folder around it: once only administrators can write there, nobody can put another folder in its place.
        TakeOver(directory.Parent!, Rules(accounts, othersMayLook: true));
        TakeOver(directory, Rules(accounts, othersMayLook: false));
        foreach (var item in Everything(directory).Skip(1))
        {
            // Nothing of its own: the access rules come from the folder.
            if (item is DirectoryInfo inner)
            {
                var security = new DirectorySecurity();
                security.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
                security.SetOwner(accounts.Owner);
                inner.SetAccessControl(security);
            }
            else
            {
                var security = new FileSecurity();
                security.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
                security.SetOwner(accounts.Owner);
                ((FileInfo)item).SetAccessControl(security);
            }
        }

        void TakeOver(DirectoryInfo target, DirectorySecurity security)
        {
            if (!target.Exists)
            {
                target.Create(security);
                target.Refresh();
            }

            // Also after creating it: somebody else may have been first.
            if (Problem(folder, accounts) is { } problem)
            {
                throw new DataFolderException(problem);
            }

            target.SetAccessControl(security);
        }
    }

    private static DirectorySecurity Rules(Accounts accounts, bool othersMayLook)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var account in accounts.FullControl)
        {
            security.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        }

        if (othersMayLook)
        {
            security.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        }

        security.SetOwner(accounts.Owner);
        return security;
    }

    private static string Advice(string parent) =>
        "Nothing was changed. If you know the folder and trust what is in it, give it to the administrators: open a command prompt as an administrator and run " +
        $"takeown /F \"{parent}\" /A /R, then try again. If you don't know where it comes from, delete the folder {parent} (with any sync groups and saved " +
        "sign-ins the agent keeps there) and install the agent again.";

    /// <summary>The administrators, the system, or somebody who may act as an administrator anyway.</summary>
    private static bool IsAdministrator(SecurityIdentifier account)
    {
        if (account == LocalSystem || account == Administrators)
        {
            return true;
        }

        using var current = WindowsIdentity.GetCurrent();
        return (Environment.IsPrivilegedProcess && account == current.User) || LocalAdministrators.Include(account);
    }

    private static SecurityIdentifier? Owner(FileSystemInfo item)
    {
        ObjectSecurity security = item is DirectoryInfo directory
            ? directory.GetAccessControl(AccessControlSections.Owner)
            : ((FileInfo)item).GetAccessControl(AccessControlSections.Owner);
        return (SecurityIdentifier?)security.GetOwner(typeof(SecurityIdentifier));
    }

    /// <summary>The folder and everything in it. Links aren't followed.</summary>
    private static IEnumerable<FileSystemInfo> Everything(DirectoryInfo folder)
    {
        yield return folder;
        if (!folder.Exists || folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            yield break;
        }

        foreach (var item in folder.GetFileSystemInfos())
        {
            if (item is DirectoryInfo inner)
            {
                foreach (var deeper in Everything(inner))
                {
                    yield return deeper;
                }
            }
            else
            {
                yield return item;
            }
        }
    }
}
