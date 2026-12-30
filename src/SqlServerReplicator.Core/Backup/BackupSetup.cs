using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.Core.Backup;

/// <summary>A database that goes into a plan, as its server describes it.</summary>
/// <param name="IsNew">It wasn't in the plan before.</param>
/// <param name="KeepsLog">The full or bulk-logged recovery model: the log grows until someone backs it up.</param>
public sealed record BackupSetupDatabase(string Name, bool IsNew, bool KeepsLog, long SizeBytes, bool HasOtherFullBackups, bool HasOtherLogBackups);

/// <summary>A server with databases in a plan.</summary>
public sealed record BackupSetupServer
{
    public required ScriptTarget Target { get; init; }

    /// <summary>What the server calls itself; it's in the folders' names.</summary>
    public required string ServerName { get; init; }
    public string? DefaultFolder { get; init; }
    public bool Compresses { get; init; } = true;
    public int MajorVersion { get; init; }
    public bool IsExpress { get; init; }

    /// <summary>Azure SQL Database and the like, which make their own backups.</summary>
    public bool IsManagedService { get; init; }

    /// <summary>The person's sign-in is a sysadmin. SQL Server lets nobody else make folders and delete files.</summary>
    public bool IsSysadmin { get; init; }

    /// <summary>The server runs on the same computer as the Sync Agent, so the agent gets at its folders too.</summary>
    public bool IsOnThisComputer { get; init; }

    /// <summary>With Windows sign-in: the account the Sync Agent signs in as. Null when it uses the same sign-in as the person.</summary>
    public string? AgentAccount { get; init; }

    /// <summary>Why the Sync Agent can't sign in to the server.</summary>
    public string? SignInProblem { get; init; }
    public IReadOnlyList<BackupSetupDatabase> Databases { get; init; } = [];

    public string Name => Target.DisplayName;
}

/// <summary>What has to happen at the servers before the Sync Agent takes over a plan, and what the person should know.</summary>
public static class BackupSetup
{
    /// <summary>About what fits in one file in the cloud.</summary>
    private const long CloudFileBytes = 195L * 1024 * 1024 * 1024;

    /// <param name="before">The plan as it was; null for a new one. Only what's new is set up then.</param>
    /// <param name="secret">The key of a cloud place, to save at each server; null when the servers have it.</param>
    public static (ReplicationScript Script, IReadOnlyList<PrerequisiteCheck> Checks) Build(
        BackupPlan plan, BackupPlan? before, IReadOnlyList<BackupSetupServer> servers, string? secret)
    {
        var location = plan.Location;
        var isMoved = before is null || before.Location != location;
        var verifies = plan.Verify && before is not { Verify: true };
        var script = new ReplicationScript(before is null ? $"Set up the backup plan '{plan.Name}'" : $"Change the backup plan '{plan.Name}'");
        var checks = new List<PrerequisiteCheck>();
        if (BackupRules.Problem(plan) is { } problem)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, problem));
        }

        foreach (var server in servers)
        {
            if (Blocker(server, location) is { } blocker)
            {
                checks.Add(blocker);
                continue;
            }

            var changed = server.Databases.Where(d => isMoved || d.IsNew).ToList();
            if (secret is not null)
            {
                script.Add(BackupSql.SaveCredential(server.Target, location, secret));
            }

            var root = string.IsNullOrWhiteSpace(location.Path) ? server.DefaultFolder! : location.Path.Trim();
            var folders = changed.Select(d => BackupPaths.Folder(location, root, server.ServerName, d.Name)).ToList();
            if (folders.Count > 0 && Longest(folders, changed) is { } length and > BackupPaths.MaxLength)
            {
                checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"{server.Name}: the folder is too long",
                    $"A backup file's path would have {length} characters, and SQL Server takes up to {BackupPaths.MaxLength}. Choose a shorter folder."));
                continue;
            }

            if (folders.Count > 0 && (location.IsCloud || server.IsSysadmin))
            {
                script.Add(BackupSql.Test(server.Target, location, folders, server.Compresses));
            }
            else if (folders.Count > 0)
            {
                checks.Add(new PrerequisiteCheck(CheckSeverity.Warning, $"{server.Name}: your sign-in isn't a sysadmin, so the folders can't be made or tried out from here",
                    $"SQL Server lets only a sysadmin do that. {(server.IsOnThisComputer ? "The Sync Agent tries to make them itself." : "Make them yourself before the first backup:")}\n{List(folders)}"));
            }

            if (server.AgentAccount is { } account)
            {
                foreach (var database in server.Databases.Where(d => d.IsNew))
                {
                    script.Add(BackupSql.GrantAccess(server.Target, database.Name, account));
                }

                if (plan.Verify && (verifies || server.Databases.All(d => d.IsNew)))
                {
                    script.Add(BackupSql.GrantVerify(server.Target, account));
                }
            }
        }

        checks.AddRange(Advice(plan, before, servers.Where(s => Blocker(s, location) is null).ToList(), secret));
        return (script, checks);
    }

    private static PrerequisiteCheck? Blocker(BackupSetupServer server, BackupLocation location) =>
        server.IsManagedService
            ? new PrerequisiteCheck(CheckSeverity.Blocker, $"{server.Name} makes its own backups",
                "It's a cloud service with backups built in. Backup plans are for SQL Server on your own or virtual machines. Go back and leave it out.")
        : server.SignInProblem is { } problem
            ? new PrerequisiteCheck(CheckSeverity.Blocker, $"The Sync Agent can't sign in to {server.Name}", problem)
        : location.Storage == BackupStorage.S3 && server.MajorVersion < BackupRules.S3MajorVersion
            ? new PrerequisiteCheck(CheckSeverity.Blocker, $"{server.Name} is too old for S3 storage",
                "Saving backups to S3 needs SQL Server 2022 or later. Use a folder or Azure Blob Storage, or put its databases in a plan of their own.")
        : location.Storage == BackupStorage.S3 && server.IsExpress
            ? new PrerequisiteCheck(CheckSeverity.Blocker, $"{server.Name} is an Express edition, which can't save backups to S3",
                "Use a folder or Azure Blob Storage, or put its databases in a plan of their own.")
        : location.Storage == BackupStorage.ServerFolder && string.IsNullOrWhiteSpace(location.Path) && server.DefaultFolder is null
            ? new PrerequisiteCheck(CheckSeverity.Blocker, $"{server.Name} doesn't say where its backup folder is", "Go back and enter a folder.")
        : null;

    private static IEnumerable<PrerequisiteCheck> Advice(BackupPlan plan, BackupPlan? before, IReadOnlyList<BackupSetupServer> servers, string? secret)
    {
        var location = plan.Location;
        var databases = servers.SelectMany(s => s.Databases.Select(d => (Server: s, Database: d))).ToList();
        var others = databases.Where(d => d.Database.HasOtherFullBackups).ToList();
        if (others.Count > 0 && plan.Schedule.DifferentialHours is not null)
        {
            yield return new PrerequisiteCheck(CheckSeverity.Warning, $"Another tool makes full backups of {Names(others)}",
                "A differential backup builds on the last full one, whoever made it. So after each full backup of the other tool, this plan makes a full one too, which takes more time and space. " +
                "Stop the other tool's backups, or have it make copy-only ones.");
        }

        var otherLogs = databases.Where(d => d.Database is { HasOtherLogBackups: true, KeepsLog: true }).ToList();
        if (plan.BackUpLog && otherLogs.Count > 0)
        {
            yield return new PrerequisiteCheck(CheckSeverity.Info, $"The log of {Names(otherLogs)} is left to the other tool that backs it up",
                "Two tools would each have only some of the log backups, and neither could restore with them.");
        }

        var growing = databases.Where(d => d.Database is { HasOtherLogBackups: false, KeepsLog: true }).ToList();
        if (!plan.BackUpLog && growing.Count > 0)
        {
            yield return new PrerequisiteCheck(CheckSeverity.Warning, $"The log file of {Names(growing)} grows until something backs it up",
                "These databases use the full or bulk-logged recovery model. Go back and turn on “Back up the log too”, unless another tool takes care of it.");
        }

        if (!location.IsCloud)
        {
            // Someone who isn't a sysadmin, or an account that is only let into the databases, can't have SQL Server delete files.
            var cannotDelete = servers.Where(s => s.AgentAccount is not null || !s.IsSysadmin).ToList();
            var remote = cannotDelete.Where(s => location.Storage == BackupStorage.ServerFolder && !s.IsOnThisComputer).ToList();
            if (remote.Count > 0)
            {
                yield return new PrerequisiteCheck(CheckSeverity.Warning, $"Old backup files on {string.Join(", ", remote.Select(s => s.Name))} can't be deleted",
                    "SQL Server deletes files only for a sysadmin, and the Sync Agent doesn't sign in as one there. The backups are made, but old ones pile up until you delete them. " +
                    "To change that, edit the server on the Servers page to use a SQL login that is a sysadmin, or save to a network folder.");
            }

            if (location.Storage == BackupStorage.SharedFolder)
            {
                yield return new PrerequisiteCheck(CheckSeverity.Info, "SQL Server's own service account writes to the network folder",
                    "Not you, and not the Sync Agent. That account needs to be allowed to change files there" +
                    (cannotDelete.Count > 0 ? ", and so does this computer's account, which deletes old backups." : "."));
            }
        }
        else
        {
            var name = BackupSql.CredentialName(location);
            yield return new PrerequisiteCheck(CheckSeverity.Info, "Old files in the cloud are deleted by the storage, not by this app",
                $"SQL Server can't delete them. Give the {(location.Storage == BackupStorage.AzureBlob ? "storage account a lifecycle rule" : "bucket a lifecycle rule")} that deletes files older than " +
                $"{BackupRules.CloudDays(plan.Schedule, plan.KeepDays)} days, so {plan.KeepDays} days of backups can always be restored.");
            yield return secret is not null
                ? new PrerequisiteCheck(CheckSeverity.Info, "The access key is saved in SQL Server itself",
                    $"As a credential named {name} on each server. SQL Server keeps it encrypted; this app and the Sync Agent don't keep it.")
                : new PrerequisiteCheck(CheckSeverity.Info, "The servers need the access key already",
                    $"You didn't enter one, so each server must have a credential named {name}. The first step finds out.");
            if (before is null || before.Location != location)
            {
                yield return new PrerequisiteCheck(CheckSeverity.Info, $"A small test file, {BackupSql.TestFileName}, stays in the storage", "SQL Server can't take it away again. You can delete it.");
            }

            var large = databases.Where(d => d.Database.SizeBytes > CloudFileBytes).ToList();
            if (large.Count > 0)
            {
                yield return new PrerequisiteCheck(CheckSeverity.Warning, $"{Names(large)} may be too large for the cloud",
                    "One backup file there holds about 195 GB after compression. If a backup doesn't fit, it fails and says so.");
            }
        }

        var accounts = servers.Where(s => s.AgentAccount is not null && s.Databases.Any(d => d.IsNew)).Select(s => s.AgentAccount!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (accounts.Count > 0)
        {
            yield return new PrerequisiteCheck(CheckSeverity.Info, "The Sync Agent is let into the databases it backs up",
                $"It signs in with Windows sign-in as {string.Join(" and ", accounts)}. The script adds that account to db_backupoperator in each database" +
                (plan.Verify ? ", and gives it the CREATE ANY DATABASE permission, which SQL Server wants for checking a backup. Nothing is created." : "."));
        }
    }

    private static int Longest(IReadOnlyList<string> folders, IReadOnlyList<BackupSetupDatabase> databases) =>
        folders.Zip(databases, (folder, database) => BackupPaths.File(folder, database.Name, BackupKind.Differential, DateTimeOffset.UnixEpoch).Length).Max();

    private static string List(IReadOnlyList<string> folders) =>
        string.Join("\n", folders.Take(10)) + (folders.Count > 10 ? $"\n…and {folders.Count - 10} more" : string.Empty);

    private static string Names(IReadOnlyList<(BackupSetupServer Server, BackupSetupDatabase Database)> databases)
    {
        var names = databases.Take(5).Select(d => d.Database.Name).ToList();
        return databases.Count > names.Count ? $"{string.Join(", ", names)} and {databases.Count - names.Count} more" : string.Join(", ", names);
    }
}
