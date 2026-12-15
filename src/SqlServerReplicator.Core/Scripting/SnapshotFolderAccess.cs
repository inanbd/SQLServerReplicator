namespace SqlServerReplicator.Core.Scripting;

/// <summary>
/// The Snapshot Agent writes each snapshot into the distributor's snapshot folder as the account SQL Server Agent runs
/// as (NT Service\SQLSERVERAGENT on a default installation). SQL Server only finds out it can't when a snapshot fails
/// with "Access to the path ... is denied", which a default SQL Server 2025 installation does for its own ReplData
/// folder. Neither SQL Server nor the app can read the folder's permissions, so the check does what the Snapshot Agent
/// does: a one-off SQL Server Agent job makes a folder and a file where snapshots go, as that same account.
/// </summary>
public static class SnapshotFolderAccess
{
    /// <summary>The check job's name starts with this, so a job left behind by a lost connection is easy to recognize.</summary>
    public const string JobPrefix = "SQL Server Replicator snapshot folder check ";

    private static readonly char[] Awkward = ['"', '%', '&', '|', '<', '>', '^'];

    /// <summary>Why the folder can't be checked with a command; null when it can.</summary>
    public static string? Unsupported(string folder) =>
        string.IsNullOrWhiteSpace(folder) ? "There is no snapshot folder to check."
        : folder.IndexOfAny(Awkward) >= 0 ? "The folder's name has characters (\" % & | < > ^) that can't be passed to a command, so it wasn't checked."
        : null;

    /// <summary>
    /// What the check job runs: makes a folder with a file in it under "unc", where the Snapshot Agent puts each
    /// publication's snapshots, then removes them. It fails, with Windows' reason, if the account can't.
    /// </summary>
    public static string CheckCommand(string folder, Guid id)
    {
        if (Unsupported(folder) is { } problem)
        {
            throw new ArgumentException(problem, nameof(folder));
        }

        var probe = $@"{folder.Trim().TrimEnd('\\', '/')}\unc\replicator-check-{id:N}";
        return $"cmd.exe /c md \"{probe}\" && echo ok> \"{probe}\\check.txt\" && rd /s /q \"{probe}\"";
    }

    /// <summary>
    /// The arguments for icacls.exe that let <paramref name="account"/> make and change files and folders in the folder
    /// and everything under it (Modify, inherited), which is what the Snapshot Agent needs.
    /// </summary>
    public static string GrantArguments(string folder, string account)
    {
        var path = folder.Trim().TrimEnd('\\', '/');
        if (path.EndsWith(':'))
        {
            path += @"\."; // A drive's root: "C:\" would end in \" and break the quoting.
        }

        return $"\"{path}\" /grant \"{account}:(OI)(CI)M\"";
    }

    /// <summary>The command to run, as an administrator on the distributor, to fix the folder by hand.</summary>
    public static string GrantCommand(string folder, string account) => "icacls " + GrantArguments(folder, account);

    /// <summary>A local drive path (C:\...), as opposed to a share; icacls on this computer can only fix those for the service account.</summary>
    public static bool IsLocalPath(string folder) =>
        folder.Trim() is { Length: >= 3 } path && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/';
}
