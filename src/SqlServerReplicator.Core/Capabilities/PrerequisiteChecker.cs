using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.Core.Capabilities;

public enum CheckSeverity
{
    Passed,
    Info,
    Warning,
    /// <summary>The task can't continue until this is fixed.</summary>
    Blocker,
}

/// <summary>A readiness check shown to the user, optionally with a fix the app can apply.</summary>
public sealed record PrerequisiteCheck(CheckSeverity Severity, string Title, string? Detail = null, ScriptStep? Fix = null)
{
    public bool IsBlocking => Severity == CheckSeverity.Blocker;

    /// <summary>What screen readers hear for the check in a list (the severity shows as an icon).</summary>
    public override string ToString() =>
        (Severity switch { CheckSeverity.Blocker => "Must be fixed: ", CheckSeverity.Warning => "Warning: ", _ => string.Empty }) +
        Title + (string.IsNullOrWhiteSpace(Detail) ? string.Empty : ". " + Detail);
}

/// <summary>Checks a server and database before replication is set up.</summary>
public static class PrerequisiteChecker
{
    public static IReadOnlyList<PrerequisiteCheck> CheckPublisher(
        ServerInfo server, ScriptTarget target, string? database, ReplicationType type, string registeredAddress)
    {
        var checks = new List<PrerequisiteCheck>();
        AddCommonServerChecks(checks, server, registeredAddress);

        var publish = ReplicationCapabilities.CanPublish(server, type);
        checks.Add(publish.IsSupported
            ? new PrerequisiteCheck(CheckSeverity.Passed, $"{server.Edition} can publish {type.DisplayName().ToLowerInvariant()} replication")
            : new PrerequisiteCheck(CheckSeverity.Blocker, $"This server can't publish {type.DisplayName().ToLowerInvariant()} replication", publish.Reason));

        if (server.UsesRemoteDistributor)
        {
            // The Log Reader and Snapshot Agents run on the distributor, so this server's own
            // SQL Server Agent doesn't matter for publishing.
        }
        else if (server.AgentState == AgentServiceState.Stopped)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, "SQL Server Agent is stopped",
                "Replication agents run as SQL Server Agent jobs. Start the \"SQL Server Agent\" service (SQL Server Configuration Manager or services.msc), set it to start automatically, then check again."));
        }
        else if (server.AgentState == AgentServiceState.Running)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Passed, "SQL Server Agent is running"));
        }
        else if (server.AgentState == AgentServiceState.Unknown)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Warning, "Couldn't check SQL Server Agent",
                "Your login can't see the service status (VIEW SERVER STATE permission). Make sure SQL Server Agent is running."));
        }

        if (!server.Distributor.IsInstalled)
        {
            var distribute = ReplicationCapabilities.CanDistribute(server);
            checks.Add(server.IsSysAdmin && distribute.IsSupported
                ? new PrerequisiteCheck(CheckSeverity.Info, "Distribution will be set up",
                    "This server isn't configured for replication yet. The wizard will make it its own distributor and create the 'distribution' database.")
                : new PrerequisiteCheck(CheckSeverity.Blocker, "Distribution isn't configured",
                    server.IsSysAdmin ? distribute.Reason : "Setting up distribution requires the sysadmin role. Ask an administrator to run the 'Set up distribution' wizard."));
        }
        else if (server.UsesRemoteDistributor)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Info, $"Uses the distributor on {server.Distributor.DistributorServer}",
                "The replication agents run there, so SQL Server Agent must be running on that server. Register it in this app too, so its agents and latency appear on the dashboard."));
        }
        else
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Passed, "Distribution is configured on this server"));
        }

        if (!server.IsSysAdmin)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Warning, "You aren't a sysadmin on this server",
                "You need at least db_owner in the database to publish. Enabling a database for publishing needs sysadmin."));
        }

        if (database is not null)
        {
            var db = server.FindDatabase(database);
            if (db is null)
            {
                checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"Database '{database}' wasn't found"));
            }
            else
            {
                if (!db.IsOnline)
                {
                    checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"Database '{database}' is {db.State.ToLowerInvariant()}", "The database must be online."));
                }

                if (db.IsReadOnly)
                {
                    checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"Database '{database}' is read-only", "A publication database must be writable."));
                }

                if (!db.OwnerIsValid)
                {
                    checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"Database '{database}' has an invalid owner",
                        "Its owner login no longer exists (common after restoring from another server). Replication can't enable publishing until the owner is fixed.",
                        MaintenanceScriptBuilder.FixDatabaseOwner(target, database)));
                }

                if (db.IsSystem)
                {
                    checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, "System databases can't be published"));
                }
            }
        }

        return checks;
    }

    public static IReadOnlyList<PrerequisiteCheck> CheckSubscriber(
        ServerInfo server, ReplicationType type, SubscriptionKind kind, string registeredAddress)
    {
        var checks = new List<PrerequisiteCheck>();
        AddCommonServerChecks(checks, server, registeredAddress);

        var subscribe = ReplicationCapabilities.CanSubscribe(server, type, kind);
        checks.Add(subscribe.IsSupported
            ? new PrerequisiteCheck(CheckSeverity.Passed, $"{ProductNames.ForEdition(server.EngineEdition)} can receive {kind.ToString().ToLowerInvariant()} subscriptions")
            : new PrerequisiteCheck(CheckSeverity.Blocker, "This server can't be a subscriber for this publication", subscribe.Reason));

        if (kind == SubscriptionKind.Pull && server.AgentState == AgentServiceState.Stopped)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, "SQL Server Agent is stopped on the subscriber",
                "Pull subscriptions run their agent on the subscriber. Start SQL Server Agent there first."));
        }

        if (kind == SubscriptionKind.Pull)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Info, "The snapshot folder must be reachable from the subscriber",
                "Pull subscriptions read snapshot files over the network, so the distributor's snapshot folder should be a UNC share (\\\\server\\share) the agent account can read."));
        }

        if (server.IsAzureSqlDatabase)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Info, "Azure SQL Database needs a SQL login for the agent",
                "The distribution agent must connect with SQL authentication, and the publisher must be able to reach the server on port 1433 (check the Azure firewall)."));
        }

        return checks;
    }

    private static void AddCommonServerChecks(List<PrerequisiteCheck> checks, ServerInfo server, string registeredAddress)
    {
        if (server.MajorVersion < ReplicationCapabilities.MinimumSupportedMajorVersion && server.EngineEdition is not (EngineEdition.AzureSqlDatabase or EngineEdition.AzureManagedInstance))
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Warning, $"{server.VersionName} is older than this app supports",
                "SQL Server 2016 or later is recommended. Older versions are out of Microsoft support and may behave differently."));
        }

        if (server.ReplicationInstalled == false)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, "The replication feature isn't installed",
                "Run SQL Server Setup on this server and add the \"SQL Server Replication\" feature to the instance."));
        }

        if (server.ServerNameMismatch && !server.IsAzureSqlDatabase)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, "The server was renamed",
                $"@@SERVERNAME is '{server.ServerName}' but the instance is '{server.PropertyServerName}'. Replication requires them to match: run sp_dropserver '{server.ServerName}'; sp_addserver '{server.PropertyServerName}', 'local'; then restart SQL Server."));
        }
        else if (!server.IsAzureSqlDatabase && !AddressMatchesName(registeredAddress, server.ServerName))
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Info, $"Replication will call this server '{server.ServerName}'",
                $"You connected with '{registeredAddress}', but replication always uses the server's own name. Other servers in the topology must be able to reach it as '{server.ServerName}' (DNS or a client alias)."));
        }
    }

    /// <summary>True when the address the user typed resolves to the same name SQL Server reports.</summary>
    public static bool AddressMatchesName(string address, string serverName)
    {
        static string Normalize(string value)
        {
            var v = value.Trim();
            if (v.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
            {
                v = v[4..];
            }

            var comma = v.IndexOf(',');
            if (comma >= 0)
            {
                v = v[..comma];
            }

            return v.ToUpperInvariant();
        }

        var a = Normalize(address);
        var n = Normalize(serverName);
        if (a == n)
        {
            return true;
        }

        // "host.domain.com\INST" matches "HOST\INST"; "." / "localhost" are local aliases and don't match.
        var aParts = a.Split('\\', 2);
        var nParts = n.Split('\\', 2);
        var aHost = aParts[0].Split('.')[0];
        var nHost = nParts[0];
        var aInstance = aParts.Length > 1 ? aParts[1] : null;
        var nInstance = nParts.Length > 1 ? nParts[1] : null;
        return aHost == nHost && aInstance == nInstance;
    }
}
