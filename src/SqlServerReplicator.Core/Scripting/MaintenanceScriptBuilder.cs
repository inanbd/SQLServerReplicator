using SqlServerReplicator.Core.Models;

namespace SqlServerReplicator.Core.Scripting;

/// <summary>Day-to-day actions: start agents, reinitialize, remove subscriptions and publications.</summary>
public static class MaintenanceScriptBuilder
{
    public static ReplicationScript StartAgentJob(ScriptTarget server, string jobName, string friendlyAgentName) =>
        new($"Start {friendlyAgentName}",
        [
            StepFactory.Exec(server, "msdb", $"Start job '{jobName}'",
                new ProcCall("msdb.dbo.sp_start_job").Arg("job_name", jobName)),
        ]);

    public static ReplicationScript StopAgentJob(ScriptTarget server, string jobName, string friendlyAgentName) =>
        new($"Stop {friendlyAgentName}",
        [
            StepFactory.Exec(server, "msdb", $"Stop job '{jobName}'",
                new ProcCall("msdb.dbo.sp_stop_job").Arg("job_name", jobName)),
        ]);

    public static ReplicationScript GenerateSnapshot(ScriptTarget publisher, string database, string publication) =>
        new($"Generate a new snapshot for '{publication}'",
        [
            PublicationScriptBuilder.StartSnapshot(publisher, database, publication),
        ]);

    /// <summary>Marks a subscription for reinitialization and generates a fresh snapshot for it.</summary>
    public static ReplicationScript Reinitialize(
        ScriptTarget publisher, string publisherDatabase, string publication, string subscriber, string subscriberDatabase)
    {
        return new ReplicationScript($"Reinitialize {subscriber}.{subscriberDatabase} from '{publication}'",
        [
            StepFactory.Exec(publisher, publisherDatabase, $"Mark {subscriber}.{subscriberDatabase} for reinitialization",
                new ProcCall("sys.sp_reinitsubscription")
                    .Arg("publication", publication)
                    .Arg("article", "all")
                    .Arg("subscriber", subscriber)
                    .Arg("destination_db", subscriberDatabase)),
            PublicationScriptBuilder.StartSnapshot(publisher, publisherDatabase, publication),
        ]);
    }

    /// <summary>Removes a subscription. For pull subscriptions, or to clean up a push subscriber, pass the subscriber server.</summary>
    public static ReplicationScript DropSubscription(
        ScriptTarget publisher,
        string publisherReplicationName,
        string publisherDatabase,
        string publication,
        string subscriber,
        string subscriberDatabase,
        SubscriptionKind kind,
        ScriptTarget? subscriberServer)
    {
        var script = new ReplicationScript($"Remove subscription {subscriber}.{subscriberDatabase} from '{publication}'");

        if (kind == SubscriptionKind.Pull && subscriberServer is not null)
        {
            script.Add(StepFactory.Exec(subscriberServer, subscriberDatabase, "Remove the pull subscription at the subscriber",
                new ProcCall("sys.sp_droppullsubscription")
                    .Arg("publisher", publisherReplicationName)
                    .Arg("publisher_db", publisherDatabase)
                    .Arg("publication", publication)));
        }

        script.Add(StepFactory.Exec(publisher, publisherDatabase, "Remove the subscription at the publisher",
            new ProcCall("sys.sp_dropsubscription")
                .Arg("publication", publication)
                .Arg("article", "all")
                .Arg("subscriber", subscriber)
                .Arg("destination_db", subscriberDatabase)));

        if (kind == SubscriptionKind.Push && subscriberServer is not null)
        {
            script.Add(StepFactory.Exec(subscriberServer, subscriberDatabase, "Clean up replication metadata at the subscriber",
                new ProcCall("sys.sp_subscription_cleanup")
                    .Arg("publisher", publisherReplicationName)
                    .Arg("publisher_db", publisherDatabase)
                    .Arg("publication", publication)) with { ContinueOnError = true });
        }

        return script;
    }

    /// <summary>
    /// Removes a publication and all its subscriptions. When it was the last publication in the
    /// database, publishing is switched off for the database too.
    /// </summary>
    public static ReplicationScript DropPublication(ScriptTarget publisher, string database, string publication)
    {
        var literal = TSql.Literal(publication);
        return new ReplicationScript($"Remove publication '{publication}'",
        [
            StepFactory.Sql(publisher, database, "Remove all subscriptions to the publication",
                $"IF EXISTS (SELECT 1 FROM dbo.syssubscriptions s JOIN dbo.sysarticles a ON a.artid = s.artid JOIN dbo.syspublications p ON p.pubid = a.pubid WHERE p.name = {literal})\n" +
                $"    EXEC sys.sp_dropsubscription @publication = {literal}, @article = N'all', @subscriber = N'all';"),
            StepFactory.Exec(publisher, database, $"Remove publication '{publication}'",
                new ProcCall("sys.sp_droppublication").Arg("publication", publication)),
            StepFactory.Sql(publisher, database, $"Turn off publishing for '{database}' if no publications are left",
                $"IF NOT EXISTS (SELECT 1 FROM dbo.syspublications)\n    EXEC sys.sp_replicationdboption @dbname = {TSql.Literal(database)}, @optname = N'publish', @value = N'false';"),
        ]);
    }

    /// <summary>Changes a database's owner to fix the common "invalid owner" problem that blocks publishing.</summary>
    public static ScriptStep FixDatabaseOwner(ScriptTarget server, string database, string newOwner = "sa") =>
        StepFactory.Sql(server, "master", $"Change the owner of '{database}' to '{newOwner}'",
            $"ALTER AUTHORIZATION ON DATABASE::{TSql.QuoteName(database)} TO {TSql.QuoteName(newOwner)};");
}
