using SqlServerReplicator.Core.Models;

namespace SqlServerReplicator.Core.Scripting;

/// <summary>Which change survives when the same row is changed at the publisher and at a subscriber.</summary>
public enum MergeConflictPolicy
{
    /// <summary>SQL Server's default priority-based resolver: the publisher's change wins.</summary>
    PublisherWins,
    /// <summary>The built-in "Subscriber Always Wins" resolver.</summary>
    SubscriberWins,
}

/// <summary>Settings that only apply to merge publications.</summary>
public sealed record MergeOptions
{
    public static MergeOptions Default { get; } = new();

    /// <summary>
    /// Days a subscription may go without synchronizing before it expires and must be reinitialized.
    /// Change tracking metadata and conflict records are kept for the same time.
    /// </summary>
    public int RetentionDays { get; init; } = 14;

    public MergeConflictPolicy ConflictPolicy { get; init; } = MergeConflictPolicy.PublisherWins;

    /// <summary>Only report a conflict when the same column changed in both places, not just the same row.</summary>
    public bool ColumnLevelTracking { get; init; }

    public const int MinRetentionDays = 1;
    public const int MaxRetentionDays = 365;

    public string DescribePolicy() => ConflictPolicy == MergeConflictPolicy.SubscriberWins
        ? "The subscriber's change wins"
        : "The publisher's change wins";
}

/// <summary>
/// T-SQL for merge replication: publications, articles, push and pull subscriptions, maintenance
/// and conflict handling. Defaults follow what SQL Server Management Studio scripts.
/// </summary>
public static class MergeScriptBuilder
{
    internal const string MergeSchemaOption = "0x000000010C034FD1";
    public const string SubscriberWinsResolver = "Microsoft SQL Server Subscriber Always Wins Conflict Resolver";

    // Identity ranges handed out by automatic identity range management (SSMS defaults).
    internal const int PublisherIdentityRange = 10000;
    internal const int SubscriberIdentityRange = 1000;
    internal const int IdentityRangeThresholdPercent = 80;

    internal static IEnumerable<ScriptStep> PublicationSteps(PublicationRequest request)
    {
        var p = request.Publisher;
        var db = request.Database;
        var name = request.PublicationName;
        var options = request.Merge;

        if (request.EnableDatabaseForPublishing)
        {
            yield return StepFactory.Exec(p, "master", $"Enable database '{db}' for merge publishing",
                new ProcCall("sys.sp_replicationdboption")
                    .Arg("dbname", db)
                    .Arg("optname", "merge publish")
                    .Arg("value", "true"));
        }

        yield return StepFactory.Exec(p, db, $"Create merge publication '{name}'",
            new ProcCall("sys.sp_addmergepublication")
                .Arg("publication", name)
                .Arg("description", request.Description ?? $"Merge publication of database '{db}'.")
                .Arg("sync_mode", "native")
                .Arg("retention", options.RetentionDays)
                .Arg("retention_period_unit", "days")
                .TrueFalse("allow_push", true)
                .TrueFalse("allow_pull", true)
                .TrueFalse("allow_anonymous", false)
                .TrueFalse("enabled_for_internet", false)
                .TrueFalse("snapshot_in_defaultfolder", true)
                .TrueFalse("compress_snapshot", false)
                .TrueFalse("allow_subscription_copy", false)
                .TrueFalse("add_to_active_directory", false)
                .TrueFalse("dynamic_filters", false)
                .TrueFalse("keep_partition_changes", false)
                .Arg("conflict_retention", options.RetentionDays)
                .Arg("conflict_logging", "publisher")
                .Arg("publication_compatibility_level", "100RTM")
                .Arg("replicate_ddl", request.ReplicateSchemaChanges ? 1 : 0));

        yield return PublicationScriptBuilder.SnapshotAgentStep(request);

        foreach (var (article, articleName) in PublicationScriptBuilder.AssignArticleNames(request.Articles))
        {
            yield return AddArticle(p, db, name, article, articleName, request.ExistingTableAction, options);
        }
    }

    /// <summary>
    /// One step that adds a table to a merge publication, with its row and column filters. Tables
    /// with an identity column get automatic identity range management, so inserts at different
    /// servers never produce the same value.
    /// </summary>
    public static ScriptStep AddArticle(
        ScriptTarget publisher,
        string database,
        string publication,
        ArticleSelection article,
        string articleName,
        ExistingTableAction existingTableAction,
        MergeOptions options)
    {
        var add = new ProcCall("sys.sp_addmergearticle")
            .Arg("publication", publication)
            .Arg("article", articleName)
            .Arg("source_owner", article.Schema)
            .Arg("source_object", article.Table)
            .Arg("type", "table")
            .Arg("pre_creation_cmd", existingTableAction switch
            {
                ExistingTableAction.Truncate => "truncate",
                ExistingTableAction.Keep => "none",
                _ => "drop",
            })
            .Raw("schema_option", MergeSchemaOption)
            .Arg("identityrangemanagementoption", article.HasIdentity ? "auto" : "none");
        if (article.HasIdentity)
        {
            add.Arg("pub_identity_range", PublisherIdentityRange)
                .Arg("identity_range", SubscriberIdentityRange)
                .Arg("threshold", IdentityRangeThresholdPercent);
        }

        add.Arg("destination_owner", article.EffectiveDestinationSchema)
            .Arg("destination_object", article.EffectiveDestinationTable)
            .TrueFalse("column_tracking", options.ColumnLevelTracking)
            .TrueFalse("vertical_partition", article.HasColumnFilter);
        if (article.HasRowFilter)
        {
            add.Arg("subset_filterclause", article.RowFilter!.Trim());
        }

        if (options.ConflictPolicy == MergeConflictPolicy.SubscriberWins)
        {
            add.Arg("article_resolver", SubscriberWinsResolver);
        }

        add.TrueFalse("stream_blob_columns", false)
            .Arg("force_invalidate_snapshot", 1);

        var calls = new List<ProcCall> { add };

        // With vertical_partition = true SQL Server keeps only the key and rowguid columns; add the chosen ones.
        if (article.HasColumnFilter)
        {
            foreach (var column in article.Columns!)
            {
                calls.Add(new ProcCall("sys.sp_mergearticlecolumn")
                    .Arg("publication", publication)
                    .Arg("article", articleName)
                    .Arg("column", column)
                    .Arg("operation", "add")
                    .Arg("force_invalidate_snapshot", 1)
                    .Arg("force_reinit_subscription", 1));
            }
        }

        var filters = article.DescribeFilters();
        var description = $"Add table {article.QualifiedName}" + (filters is null ? string.Empty : $" ({filters})");
        return StepFactory.Exec(publisher, database, description, [.. calls]);
    }

    internal static IEnumerable<ScriptStep> PushSubscriptionSteps(SubscriptionRequest r)
    {
        yield return StepFactory.Exec(r.Publisher, r.PublisherDatabase,
            $"Register subscriber {r.SubscriberReplicationName}.{r.SubscriberDatabase} on publication '{r.Publication}'",
            new ProcCall("sys.sp_addmergesubscription")
                .Arg("publication", r.Publication)
                .Arg("subscriber", r.SubscriberReplicationName)
                .Arg("subscriber_db", r.SubscriberDatabase)
                .Arg("subscription_type", "push")
                .Arg("sync_type", SyncType(r.Initialization))
                .Arg("subscriber_type", "local")
                .Arg("subscription_priority", 0)
                .TrueFalse("use_interactive_resolver", false));

        var agent = new ProcCall("sys.sp_addmergepushsubscription_agent")
            .Arg("publication", r.Publication)
            .Arg("subscriber", r.SubscriberReplicationName)
            .Arg("subscriber_db", r.SubscriberDatabase)
            .Arg("job_login", r.AgentSecurity.JobLogin)
            .Secret("job_password", r.AgentSecurity.JobPassword, r.AgentSecurity.PasswordLabel)
            .Arg("subscriber_security_mode", r.SubscriberConnection.SecurityMode);
        if (r.SubscriberConnection.Mode == ConnectionCredentialMode.SqlLogin)
        {
            agent.Arg("subscriber_login", r.SubscriberConnection.SqlLoginName)
                .Secret("subscriber_password", r.SubscriberConnection.SqlPassword,
                    $"Password for SQL login '{r.SubscriberConnection.Login}' on subscriber {r.SubscriberReplicationName}");
        }

        r.AgentSecurity.ApplyPublisherConnection(agent, r.PublisherReplicationName);
        r.Schedule.ApplyTo(agent, onDemandType: 2);

        yield return StepFactory.Exec(r.Publisher, r.PublisherDatabase,
            $"Create the Merge Agent for {r.SubscriberReplicationName} ({r.Schedule.Describe().ToLowerInvariant()})", agent);
    }

    internal static IEnumerable<ScriptStep> PullSubscriptionSteps(SubscriptionRequest r)
    {
        var subscriber = r.Subscriber!;

        yield return StepFactory.Exec(subscriber, r.SubscriberDatabase,
            $"Create the pull subscription in '{r.SubscriberDatabase}'",
            new ProcCall("sys.sp_addmergepullsubscription")
                .Arg("publisher", r.PublisherReplicationName)
                .Arg("publisher_db", r.PublisherDatabase)
                .Arg("publication", r.Publication)
                .Arg("subscriber_type", "local")
                .Arg("subscription_priority", 0)
                .Arg("sync_type", SyncType(r.Initialization)));

        // The Merge Agent of a pull subscription connects to both the distributor and the publisher.
        var publisherConnection = r.PublisherConnection ?? r.DistributorConnection;
        if (r.DistributorConnection.Mode == ConnectionCredentialMode.SqlLogin || publisherConnection.Mode == ConnectionCredentialMode.SqlLogin)
        {
            // Stored passwords are encrypted with the subscriber database's master key.
            yield return DistributionScriptBuilder.CreateMasterKeyStep(subscriber, r.SubscriberDatabase);
        }

        var agent = new ProcCall("sys.sp_addmergepullsubscription_agent")
            .Arg("publisher", r.PublisherReplicationName)
            .Arg("publisher_db", r.PublisherDatabase)
            .Arg("publication", r.Publication)
            .Arg("distributor", r.DistributorReplicationName)
            .Arg("distributor_security_mode", r.DistributorConnection.SecurityMode);
        if (r.DistributorConnection.Mode == ConnectionCredentialMode.SqlLogin)
        {
            agent.Arg("distributor_login", r.DistributorConnection.SqlLoginName)
                .Secret("distributor_password", r.DistributorConnection.SqlPassword,
                    $"Password for SQL login '{r.DistributorConnection.Login}' on distributor {r.DistributorReplicationName}");
        }

        agent.Arg("publisher_security_mode", publisherConnection.SecurityMode);
        if (publisherConnection.Mode == ConnectionCredentialMode.SqlLogin)
        {
            agent.Arg("publisher_login", publisherConnection.SqlLoginName)
                .Secret("publisher_password", publisherConnection.SqlPassword,
                    $"Password for SQL login '{publisherConnection.Login}' on publisher {r.PublisherReplicationName}");
        }

        agent.TrueFalse("enabled_for_syncmgr", false);
        r.Schedule.ApplyTo(agent, onDemandType: 2);
        agent
            .Arg("job_login", r.AgentSecurity.JobLogin)
            .Secret("job_password", r.AgentSecurity.JobPassword, r.AgentSecurity.PasswordLabel);

        yield return StepFactory.Exec(subscriber, r.SubscriberDatabase,
            $"Create the Merge Agent on {subscriber.DisplayName} ({r.Schedule.Describe().ToLowerInvariant()})", agent);

        yield return StepFactory.Exec(r.Publisher, r.PublisherDatabase,
            $"Register the pull subscription on publication '{r.Publication}'",
            new ProcCall("sys.sp_addmergesubscription")
                .Arg("publication", r.Publication)
                .Arg("subscriber", r.SubscriberReplicationName)
                .Arg("subscriber_db", r.SubscriberDatabase)
                .Arg("subscription_type", "pull")
                .Arg("sync_type", SyncType(r.Initialization))
                .Arg("subscriber_type", "local")
                .Arg("subscription_priority", 0));
    }

    /// <summary>Merge has no "replication support only": "none" means the subscriber already has schema and data.</summary>
    private static string SyncType(InitializationMode mode) =>
        mode == InitializationMode.ReplicationSupportOnly ? "none" : "automatic";

    /// <summary>
    /// Reinitializes a merge subscription. Changes made at the subscriber are uploaded first, so
    /// nothing the subscriber changed is lost; then a new snapshot reloads it.
    /// </summary>
    internal static ReplicationScript Reinitialize(
        ScriptTarget publisher, string publisherDatabase, string publication, string subscriber, string subscriberDatabase) =>
        new($"Reinitialize {subscriber}.{subscriberDatabase} from '{publication}'",
        [
            StepFactory.Exec(publisher, publisherDatabase, $"Mark {subscriber}.{subscriberDatabase} for reinitialization (its changes are uploaded first)",
                new ProcCall("sys.sp_reinitmergesubscription")
                    .Arg("publication", publication)
                    .Arg("subscriber", subscriber)
                    .Arg("subscriber_db", subscriberDatabase)
                    .TrueFalse("upload_first", true)),
            PublicationScriptBuilder.StartSnapshot(publisher, publisherDatabase, publication),
        ]);

    internal static ReplicationScript DropSubscription(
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
        script.Add(MaintenanceScriptBuilder.SnapshotAgentGuard(publisher, publisherDatabase, publication, stop: false));

        if (kind == SubscriptionKind.Pull && subscriberServer is not null)
        {
            // Also removes the Merge Agent job and the merge triggers and tables at the subscriber.
            script.Add(StepFactory.Exec(subscriberServer, subscriberDatabase, "Remove the pull subscription at the subscriber",
                new ProcCall("sys.sp_dropmergepullsubscription")
                    .Arg("publication", publication)
                    .Arg("publisher", publisherReplicationName)
                    .Arg("publisher_db", publisherDatabase)));
        }

        script.Add(StepFactory.Exec(publisher, publisherDatabase, "Remove the subscription at the publisher",
            new ProcCall("sys.sp_dropmergesubscription")
                .Arg("publication", publication)
                .Arg("subscriber", subscriber)
                .Arg("subscriber_db", subscriberDatabase)
                .Arg("subscription_type", kind == SubscriptionKind.Pull ? "pull" : "push")));

        if (kind == SubscriptionKind.Push && subscriberServer is not null)
        {
            script.Add(StepFactory.Exec(subscriberServer, subscriberDatabase, "Remove merge triggers and tracking tables at the subscriber",
                new ProcCall("sys.sp_mergesubscription_cleanup")
                    .Arg("publisher", publisherReplicationName)
                    .Arg("publisher_db", publisherDatabase)
                    .Arg("publication", publication)) with { ContinueOnError = true });
        }

        return script;
    }

    /// <summary>Removes a merge publication, its subscriptions and its Snapshot Agent.</summary>
    internal static ReplicationScript DropPublication(ScriptTarget publisher, string database, string publication)
    {
        var literal = TSql.Literal(publication);
        return new ReplicationScript($"Remove publication '{publication}'",
        [
            MaintenanceScriptBuilder.SnapshotAgentGuard(publisher, database, publication, stop: true),
            StepFactory.Sql(publisher, database, "Remove all subscriptions to the publication",
                "DECLARE @subscriber sysname, @subscriber_db sysname, @type nvarchar(4);\n" +
                "DECLARE subscriptions CURSOR LOCAL FAST_FORWARD FOR\n" +
                "    SELECT s.subscriber_server, s.db_name, CASE s.subscription_type WHEN 1 THEN N'pull' ELSE N'push' END\n" +
                "    FROM dbo.sysmergesubscriptions AS s\n" +
                "    JOIN dbo.sysmergepublications AS p ON p.pubid = s.pubid\n" +
                // The publisher's own row has subid = pubid.
                $"    WHERE p.name = {literal} AND s.subid <> s.pubid;\n" +
                "OPEN subscriptions;\n" +
                "FETCH NEXT FROM subscriptions INTO @subscriber, @subscriber_db, @type;\n" +
                "WHILE @@FETCH_STATUS = 0\n" +
                "BEGIN\n" +
                $"    EXEC sys.sp_dropmergesubscription @publication = {literal}, @subscriber = @subscriber, @subscriber_db = @subscriber_db, @subscription_type = @type;\n" +
                "    FETCH NEXT FROM subscriptions INTO @subscriber, @subscriber_db, @type;\n" +
                "END;\n" +
                "CLOSE subscriptions;\n" +
                "DEALLOCATE subscriptions;"),
            StepFactory.Exec(publisher, database, $"Remove publication '{publication}'",
                new ProcCall("sys.sp_dropmergepublication").Arg("publication", publication)),
            StepFactory.Sql(publisher, "master", "Turn off merge publishing for the database if it has no other merge publications",
                $"IF NOT EXISTS (SELECT 1 FROM {TSql.QuoteName(database)}.dbo.sysmergepublications)\n" +
                $"    EXEC sys.sp_replicationdboption @dbname = {TSql.Literal(database)}, @optname = N'merge publish', @value = N'false';"),
        ]);
    }

    /// <summary>Keeps the row as it is and removes the conflict record.</summary>
    public static ReplicationScript DismissConflict(ScriptTarget publisher, string database, MergeConflict conflict) =>
        new($"Dismiss the conflict on {conflict.QualifiedTable}",
        [
            StepFactory.Sql(publisher, database, $"Keep the current row of {conflict.QualifiedTable} and remove the conflict record",
                $"SET XACT_ABORT ON;\nBEGIN TRANSACTION;\n{DeleteConflictRecord(conflict)}\nCOMMIT TRANSACTION;"),
        ]);

    /// <summary>
    /// Replaces the winning row with the losing version and removes the conflict record. The update
    /// is an ordinary change at the publisher, so merge replication sends it to every subscriber.
    /// </summary>
    public static ReplicationScript ApplyLosingVersion(ScriptTarget publisher, string database, MergeConflictDetail detail)
    {
        if (!detail.CanApplyLosingVersion)
        {
            throw new InvalidOperationException("Only update conflicts whose two versions both still exist can be reversed.");
        }

        var conflict = detail.Conflict;
        var target = $"{TSql.QuoteName(conflict.SourceSchema)}.{TSql.QuoteName(conflict.SourceTable)}";
        var conflictTable = $"dbo.{TSql.QuoteName(conflict.ConflictTable!)}";
        var rowGuid = TSql.QuoteName(detail.RowGuidColumn);
        var columns = detail.Columns.Where(c => c.CanApply).Select(c => TSql.QuoteName(c.Column)).ToList();
        var update =
            "SET XACT_ABORT ON;\n" +
            "BEGIN TRANSACTION;\n" +
            "UPDATE t SET\n" +
            string.Join(",\n", columns.Select(c => $"    t.{c} = c.{c}")) + "\n" +
            $"FROM {target} AS t\n" +
            $"JOIN {conflictTable} AS c ON c.{rowGuid} = t.{rowGuid}\n" +
            $"WHERE t.{rowGuid} = {GuidLiteral(conflict.RowGuid)}" +
            (conflict.OriginDatasourceId is { } origin ? $" AND c.origin_datasource_id = {GuidLiteral(origin)}" : string.Empty) + ";\n" +
            "IF @@ROWCOUNT <> 1\n" +
            "BEGIN\n" +
            "    ROLLBACK TRANSACTION;\n" +
            "    RAISERROR(N'The row or its losing version no longer exists; nothing was changed.', 16, 1);\n" +
            "    RETURN;\n" +
            "END;";
        return new ReplicationScript($"Use the losing version of the row in {conflict.QualifiedTable}",
        [
            StepFactory.Build(publisher, database, $"Replace the row in {conflict.QualifiedTable} with the losing version and remove the conflict record",
                [update, DeleteConflictRecord(conflict), "COMMIT TRANSACTION;"]),
        ]);
    }

    /// <summary>
    /// What sp_deletemergeconflictrow is for, without its two faults: it can't delete from a table with a persisted
    /// computed column (error 1934, because of the SET options it was made with), and it also deletes the losing
    /// versions of other subscribers whose changes to the same row lost. Delete conflicts have no conflict table.
    /// </summary>
    private static string DeleteConflictRecord(MergeConflict conflict)
    {
        var row = GuidLiteral(conflict.RowGuid);
        var source = $"{TSql.QuoteName(conflict.SourceSchema)}.{TSql.QuoteName(conflict.SourceTable)}";
        var losingVersion = conflict.ConflictTable is not { } table ? string.Empty
            : $"DELETE dbo.{TSql.QuoteName(table)} WHERE $ROWGUID = {row}" +
              (conflict.OriginDatasourceId is { } origin ? $" AND origin_datasource_id = {GuidLiteral(origin)}" : string.Empty) + ";\n";
        return losingVersion +
               $"DELETE dbo.MSmerge_conflicts_info\nWHERE rowguid = {row} AND origin_datasource = {TSql.Literal(conflict.OriginDatasource)}\n" +
               $"  AND tablenick IN (SELECT nickname FROM dbo.sysmergearticles WHERE objid = OBJECT_ID({TSql.Literal(source)}));";
    }

    private static string GuidLiteral(Guid value) => $"'{value:D}'";

    /// <summary>
    /// Declares <c>@job_id</c> for a pull subscription's Merge Agent, found through the subscriber
    /// database's own metadata (the distributor only knows a placeholder for pull agents).
    /// </summary>
    internal static string FindPullAgentJob(string publisher, string publisherDatabase, string publication) =>
        "DECLARE @job_id uniqueidentifier = (\n" +
        "    SELECT TOP (1) j.job_id\n" +
        "    FROM dbo.MSmerge_replinfo AS r\n" +
        "    JOIN dbo.sysmergesubscriptions AS s ON s.subid = r.repid\n" +
        "    JOIN dbo.sysmergepublications AS p ON p.pubid = s.pubid\n" +
        "    JOIN msdb.dbo.sysjobs AS j ON j.job_id = CAST(r.merge_jobid AS uniqueidentifier)\n" +
        $"    WHERE p.name = {TSql.Literal(publication)} AND UPPER(p.publisher) = UPPER({TSql.Literal(publisher)}) AND p.publisher_db = {TSql.Literal(publisherDatabase)});\n";
}
