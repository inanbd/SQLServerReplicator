using SqlServerReplicator.Core.Models;

namespace SqlServerReplicator.Core.Scripting;

/// <summary>Day-to-day actions: start agents, reinitialize, remove subscriptions and publications.</summary>
public static class MaintenanceScriptBuilder
{
    /// <summary>
    /// Starts a SQL Server Agent job. A job that is already running is left alone, so pressing
    /// "Start" twice is harmless.
    /// </summary>
    public static ReplicationScript StartAgentJob(ScriptTarget server, string jobName, string friendlyAgentName) =>
        new($"Start {friendlyAgentName}",
        [
            StepFactory.Sql(server, "msdb", $"Start job '{jobName}'", FindJob(jobName) + StartFoundJob),
        ]);

    /// <summary>
    /// Stops a SQL Server Agent job and waits (up to a minute) until it has really stopped, because
    /// <c>sp_stop_job</c> only sends the request. A job that is not running is left alone.
    /// </summary>
    public static ReplicationScript StopAgentJob(ScriptTarget server, string jobName, string friendlyAgentName) =>
        new($"Stop {friendlyAgentName}",
        [
            StepFactory.Sql(server, "msdb", $"Stop job '{jobName}'", FindJob(jobName) + StopFoundJob),
        ]);

    /// <summary>
    /// Starts the agent of a pull subscription. Its job lives on the subscriber and is found through
    /// the subscription's metadata in the subscriber database.
    /// </summary>
    public static ReplicationScript StartPullAgent(
        ScriptTarget subscriber, string subscriberDatabase, string publisher, string publisherDatabase, string publication, ReplicationType type) =>
        new($"Start the {type.SubscriptionAgentName()} for '{publication}' on {subscriber.DisplayName}",
        [
            StepFactory.Sql(subscriber, subscriberDatabase, $"Start the {type.SubscriptionAgentName()} of the pull subscription",
                FindPullAgentJob(publisher, publisherDatabase, publication, type) + StartFoundJob),
        ]);

    /// <summary>Stops the agent of a pull subscription (see <see cref="StartPullAgent"/>) and waits for it to end.</summary>
    public static ReplicationScript StopPullAgent(
        ScriptTarget subscriber, string subscriberDatabase, string publisher, string publisherDatabase, string publication, ReplicationType type) =>
        new($"Stop the {type.SubscriptionAgentName()} for '{publication}' on {subscriber.DisplayName}",
        [
            StepFactory.Sql(subscriber, subscriberDatabase, $"Stop the {type.SubscriptionAgentName()} of the pull subscription",
                FindPullAgentJob(publisher, publisherDatabase, publication, type) + StopFoundJob),
        ]);

    /// <summary>Declares <c>@job_id</c> for a pull subscription's agent and raises an error when it has none.</summary>
    private static string FindPullAgentJob(string publisher, string publisherDatabase, string publication, ReplicationType type) =>
        (type == ReplicationType.Merge
            ? MergeScriptBuilder.FindPullAgentJob(publisher, publisherDatabase, publication)
            : "DECLARE @job_id uniqueidentifier = (\n" +
              "    SELECT TOP (1) js.job_id\n" +
              "    FROM dbo.MSsubscription_properties AS sp\n" +
              "    JOIN msdb.dbo.sysjobsteps AS js ON js.step_uid = sp.job_step_uid\n" +
              $"    WHERE UPPER(sp.publisher) = UPPER({TSql.Literal(publisher)}) AND sp.publisher_db = {TSql.Literal(publisherDatabase)} AND sp.publication = {TSql.Literal(publication)});\n") +
        "IF @job_id IS NULL\n" +
        "    RAISERROR(N'The agent job of this pull subscription was not found at the subscriber. It may have been removed.', 16, 1);\n";

    /// <summary>Continues after a statement that declared <c>@job_id</c> and checked it for NULL.</summary>
    private static string StartFoundJob =>
        $"ELSE IF {JobIsRunning}\n" +
        "    PRINT N'The job is already running.';\n" +
        "ELSE\n" +
        "    EXEC msdb.dbo.sp_start_job @job_id = @job_id;";

    private static string StopFoundJob =>
        $"ELSE IF NOT {JobIsRunning}\n" +
        "    PRINT N'The job is not running.';\n" +
        "ELSE\n" +
        "BEGIN\n" +
        Indent(StopJobAndWait, "    ") +
        "END;";

    /// <summary>
    /// True while the job in <c>@job_id</c> is running or has a start request pending. Uses the
    /// current Agent session only, so rows left behind by an Agent restart are not mistaken for
    /// running jobs.
    /// </summary>
    internal const string JobIsRunning =
        "EXISTS (SELECT 1 FROM msdb.dbo.sysjobactivity AS ja\n" +
        "        WHERE ja.job_id = @job_id\n" +
        "          AND ja.session_id = (SELECT MAX(s.session_id) FROM msdb.dbo.syssessions AS s)\n" +
        "          AND ja.run_requested_date IS NOT NULL\n" +
        "          AND ja.stop_execution_date IS NULL)";

    /// <summary>True once the job in <c>@job_id</c> has actually started (a pending job cannot be stopped yet).</summary>
    private const string JobHasStarted =
        "EXISTS (SELECT 1 FROM msdb.dbo.sysjobactivity AS ja\n" +
        "        WHERE ja.job_id = @job_id\n" +
        "          AND ja.session_id = (SELECT MAX(s.session_id) FROM msdb.dbo.syssessions AS s)\n" +
        "          AND ja.start_execution_date IS NOT NULL\n" +
        "          AND ja.stop_execution_date IS NULL)";

    /// <summary>
    /// Stops the job in <c>@job_id</c> and waits up to a minute for it to end. Agent refuses to stop
    /// a job whose start is still pending, so the stop is sent once the job has really started.
    /// </summary>
    private static readonly string StopJobAndWait =
        "DECLARE @waited int = 0, @stop_sent bit = 0;\n" +
        $"WHILE {JobIsRunning} AND @waited < 60\n" +
        "BEGIN\n" +
        $"    IF @stop_sent = 0 AND {JobHasStarted}\n" +
        "    BEGIN\n" +
        "        EXEC msdb.dbo.sp_stop_job @job_id = @job_id;\n" +
        "        SET @stop_sent = 1;\n" +
        "    END;\n" +
        "    WAITFOR DELAY '00:00:01';\n" +
        "    SET @waited += 1;\n" +
        "END;\n" +
        $"IF {JobIsRunning}\n" +
        "    PRINT N'The job was asked to stop and is still finishing its current work.';\n";

    /// <summary>Polls once a second while the job in <c>@job_id</c> runs, for at most the given time.</summary>
    private static string WaitWhileJobRuns(int seconds, string stillRunningMessage) =>
        "DECLARE @waited int = 0;\n" +
        $"WHILE {JobIsRunning} AND @waited < {seconds}\n" +
        "BEGIN\n" +
        "    WAITFOR DELAY '00:00:01';\n" +
        "    SET @waited += 1;\n" +
        "END;\n" +
        $"IF {JobIsRunning}\n" +
        $"    PRINT {TSql.Literal(stillRunningMessage)};\n";

    /// <summary>
    /// Runs in the publication database. SQL Server refuses to remove subscriptions or articles
    /// while the publication's Snapshot Agent is running, so either wait for it to finish (other
    /// subscribers may need that snapshot) or stop it (when the publication is going away).
    /// Does nothing when the agent is idle or lives on another server.
    /// </summary>
    internal static ScriptStep SnapshotAgentGuard(ScriptTarget publisher, string database, string publication, bool stop)
    {
        var literal = TSql.Literal(publication);
        var sql =
            "DECLARE @job_id uniqueidentifier;\n" +
            "IF OBJECT_ID(N'dbo.syspublications', N'U') IS NOT NULL\n" +
            "    SET @job_id = (SELECT TOP (1) j.job_id FROM dbo.syspublications AS p\n" +
            "        JOIN msdb.dbo.sysjobs AS j ON j.job_id = CAST(p.snapshot_jobid AS uniqueidentifier)\n" +
            $"        WHERE p.name = {literal});\n" +
            "IF @job_id IS NULL AND OBJECT_ID(N'dbo.sysmergepublications', N'U') IS NOT NULL\n" +
            "    SET @job_id = (SELECT TOP (1) j.job_id FROM dbo.sysmergepublications AS p\n" +
            "        JOIN msdb.dbo.sysjobs AS j ON j.job_id = CAST(p.snapshot_jobid AS uniqueidentifier)\n" +
            $"        WHERE p.name = {literal} AND UPPER(p.publisher) = UPPER(@@SERVERNAME));\n" +
            $"IF @job_id IS NOT NULL AND {JobIsRunning}\n" +
            "BEGIN\n" +
            (stop
                ? Indent(StopJobAndWait, "    ")
                : "    PRINT N'Waiting for the snapshot that is being generated to finish.';\n" +
                  Indent(WaitWhileJobRuns(120, "The snapshot is still being generated. Try again when it has finished."), "    ")) +
            "END;";
        return StepFactory.Sql(publisher, database,
            stop ? "Stop the Snapshot Agent if it is running" : "Wait for a snapshot that is being generated to finish",
            sql, continueOnError: true);
    }

    /// <summary>Declares <c>@job_id</c> and raises a clear error when the job does not exist. Continue with ELSE.</summary>
    private static string FindJob(string jobName) =>
        $"DECLARE @job_id uniqueidentifier = (SELECT job_id FROM msdb.dbo.sysjobs WHERE name = {TSql.Literal(jobName)});\n" +
        "IF @job_id IS NULL\n" +
        $"    RAISERROR(N'The SQL Server Agent job ''%s'' was not found. It may have been removed or renamed.', 16, 1, {TSql.Literal(jobName)});\n";

    private static string Indent(string text, string prefix) =>
        string.Concat(text.Split('\n').Select(line => line.Length == 0 ? "" : prefix + line + "\n"));

    public static ReplicationScript GenerateSnapshot(ScriptTarget publisher, string database, string publication) =>
        new($"Generate a new snapshot for '{publication}'",
        [
            PublicationScriptBuilder.StartSnapshot(publisher, database, publication),
        ]);

    /// <summary>Marks a subscription for reinitialization and generates a fresh snapshot for it.</summary>
    public static ReplicationScript Reinitialize(
        ScriptTarget publisher, string publisherDatabase, string publication, string subscriber, string subscriberDatabase,
        ReplicationType type = ReplicationType.Transactional)
    {
        if (type == ReplicationType.Merge)
        {
            return MergeScriptBuilder.Reinitialize(publisher, publisherDatabase, publication, subscriber, subscriberDatabase);
        }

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
        ScriptTarget? subscriberServer,
        ReplicationType type = ReplicationType.Transactional)
    {
        if (type == ReplicationType.Merge)
        {
            return MergeScriptBuilder.DropSubscription(publisher, publisherReplicationName, publisherDatabase, publication,
                subscriber, subscriberDatabase, kind, subscriberServer);
        }

        var script = new ReplicationScript($"Remove subscription {subscriber}.{subscriberDatabase} from '{publication}'");
        script.Add(SnapshotAgentGuard(publisher, publisherDatabase, publication, stop: false));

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
    /// Removes a publication and all its subscriptions. A running Snapshot Agent is stopped first.
    /// When it was the last transactional
    /// publication in the database, the Log Reader Agent is stopped first (it holds the
    /// database log open and SQL Server refuses to remove it while it runs), and publishing is
    /// switched off for the database when no publications are left.
    /// </summary>
    public static ReplicationScript DropPublication(ScriptTarget publisher, string database, string publication,
        ReplicationType type = ReplicationType.Transactional)
    {
        if (type == ReplicationType.Merge)
        {
            return MergeScriptBuilder.DropPublication(publisher, database, publication);
        }

        var literal = TSql.Literal(publication);
        return new ReplicationScript($"Remove publication '{publication}'",
        [
            SnapshotAgentGuard(publisher, database, publication, stop: true),
            StepFactory.Sql(publisher, database, "Remove all subscriptions to the publication",
                $"IF EXISTS (SELECT 1 FROM dbo.syssubscriptions s JOIN dbo.sysarticles a ON a.artid = s.artid JOIN dbo.syspublications p ON p.pubid = a.pubid WHERE p.name = {literal})\n" +
                $"    EXEC sys.sp_dropsubscription @publication = {literal}, @article = N'all', @subscriber = N'all';"),
            StepFactory.Sql(publisher, database, "Stop the Log Reader Agent if this is the last transactional publication",
                StopLogReaderBeforeLastDrop(literal), continueOnError: true),
            StepFactory.Exec(publisher, database, $"Remove publication '{publication}'",
                new ProcCall("sys.sp_droppublication").Arg("publication", publication)),
            StepFactory.Sql(publisher, database, $"Turn off publishing for '{database}' if no publications are left",
                $"IF NOT EXISTS (SELECT 1 FROM dbo.syspublications)\n    EXEC sys.sp_replicationdboption @dbname = {TSql.Literal(database)}, @optname = N'publish', @value = N'false';"),
        ]);
    }

    /// <summary>
    /// Declares <c>@job_id</c> as the publication database's Log Reader Agent job when that job lives
    /// on this server (a local distributor); otherwise <c>@job_id</c> is NULL. Runs in the publication database.
    /// </summary>
    private const string FindLogReaderJob =
        "DECLARE @agents TABLE (id int, name nvarchar(100), publisher_security_mode smallint, publisher_login sysname NULL,\n" +
        "    publisher_password nvarchar(524) NULL, job_id uniqueidentifier NULL, job_login nvarchar(512) NULL, job_password sysname NULL);\n" +
        "INSERT INTO @agents EXEC sys.sp_helplogreader_agent;\n" +
        "DECLARE @job_id uniqueidentifier = (SELECT TOP (1) a.job_id FROM @agents AS a JOIN msdb.dbo.sysjobs AS j ON j.job_id = a.job_id);\n";

    /// <summary>
    /// Pauses the database's Log Reader Agent for changes that need the transaction log to
    /// themselves. Pair it with <see cref="ResumeLogReader"/>, which runs even if a step in between fails.
    /// </summary>
    internal static ScriptStep PauseLogReader(ScriptTarget publisher, string database) =>
        StepFactory.Sql(publisher, database, "Pause the Log Reader Agent",
            FindLogReaderJob +
            $"IF @job_id IS NOT NULL AND {JobIsRunning}\n" +
            "BEGIN\n" +
            Indent(StopJobAndWait, "    ") +
            "END;", continueOnError: true);

    /// <summary>Starts the database's Log Reader Agent again; runs even after an earlier failure.</summary>
    internal static ScriptStep ResumeLogReader(ScriptTarget publisher, string database) =>
        StepFactory.Sql(publisher, database, "Start the Log Reader Agent again",
            FindLogReaderJob +
            $"IF @job_id IS NOT NULL AND NOT {JobIsRunning}\n" +
            "    EXEC msdb.dbo.sp_start_job @job_id = @job_id;") with { AlwaysRun = true };

    /// <summary>
    /// Runs in the publication database. Finds the database's Log Reader Agent job and stops it,
    /// but only when the publication being removed is the last transactional one and the job lives
    /// on this server (a local distributor). Otherwise it does nothing.
    /// </summary>
    private static string StopLogReaderBeforeLastDrop(string publicationLiteral) =>
        $"IF EXISTS (SELECT 1 FROM dbo.syspublications WHERE name = {publicationLiteral} AND repl_freq = 0)\n" +
        $"   AND NOT EXISTS (SELECT 1 FROM dbo.syspublications WHERE name <> {publicationLiteral} AND repl_freq = 0)\n" +
        "BEGIN\n" +
        Indent(FindLogReaderJob, "    ") +
        $"    IF @job_id IS NOT NULL AND {JobIsRunning}\n" +
        "    BEGIN\n" +
        Indent(StopJobAndWait, "        ") +
        "    END;\n" +
        "END;";

    /// <summary>Changes a database's owner to fix the common "invalid owner" problem that stops the Log Reader Agent.</summary>
    public static ScriptStep FixDatabaseOwner(ScriptTarget server, string database) =>
        StepFactory.Sql(server, "master", $"Make the server's built-in administrator (sa) the owner of '{database}'", SetBuiltInOwner(database));

    /// <summary>
    /// Makes sa the owner, by its fixed SID because the login may have been renamed. ALTER AUTHORIZATION sets the
    /// owner in both places: in master and as the dbo user inside the database, which a restore brings along from
    /// the server the backup was made on.
    /// </summary>
    internal static string SetBuiltInOwner(string database) =>
        $"DECLARE @set_owner nvarchar(max) = {TSql.Literal($"ALTER AUTHORIZATION ON DATABASE::{TSql.QuoteName(database)} TO ")} + QUOTENAME(SUSER_SNAME(0x01)) + N';';\n" +
        "EXEC sys.sp_executesql @set_owner;";
}
