using SqlServerReplicator.Core.Models;

namespace SqlServerReplicator.Core.Scripting;

/// <summary>What to do when a destination table already exists at the subscriber.</summary>
public enum ExistingTableAction
{
    /// <summary>Drop and recreate the table (default).</summary>
    DropAndRecreate,
    /// <summary>Keep the table, remove its rows, then load the snapshot.</summary>
    Truncate,
    /// <summary>Keep the table and its data; only add the snapshot rows.</summary>
    Keep,
}

public sealed record PublicationRequest
{
    public required ScriptTarget Publisher { get; init; }
    public required string Database { get; init; }
    public required string PublicationName { get; init; }
    public string? Description { get; init; }
    public ReplicationType Type { get; init; } = ReplicationType.Transactional;
    public required IReadOnlyList<ArticleSelection> Articles { get; init; }

    /// <summary>Run <c>sp_replicationdboption</c>; false when the database already publishes.</summary>
    public bool EnableDatabaseForPublishing { get; init; } = true;

    /// <summary>Create the Log Reader Agent; false when the database already has one.</summary>
    public bool CreateLogReaderAgent { get; init; } = true;
    public AgentSecurity AgentSecurity { get; init; } = AgentSecurity.ServiceAccount;
    public AgentSchedule SnapshotSchedule { get; init; } = AgentSchedule.OnDemand;

    /// <summary>Generate the initial snapshot as the last step.</summary>
    public bool StartSnapshotNow { get; init; } = true;
    public bool ReplicateSchemaChanges { get; init; } = true;
    public ExistingTableAction ExistingTableAction { get; init; } = ExistingTableAction.DropAndRecreate;

    /// <summary>Merge publications only.</summary>
    public MergeOptions Merge { get; init; } = MergeOptions.Default;
}

/// <summary>Creates snapshot, transactional and merge publications with the same defaults SSMS uses.</summary>
public static class PublicationScriptBuilder
{
    public static ReplicationScript Build(PublicationRequest request)
    {
        var script = new ReplicationScript($"Create {request.Type.DisplayName().ToLowerInvariant()} publication '{request.PublicationName}'");
        script.AddRange(BuildSteps(request));
        if (request.StartSnapshotNow)
        {
            script.Add(StartSnapshot(request.Publisher, request.Database, request.PublicationName));
        }

        return script;
    }

    /// <summary>All steps except starting the snapshot (so callers can add subscriptions first).</summary>
    public static IEnumerable<ScriptStep> BuildSteps(PublicationRequest request)
    {
        Validate(request);
        if (request.Type == ReplicationType.Merge)
        {
            foreach (var step in MergeScriptBuilder.PublicationSteps(request))
            {
                yield return step;
            }

            yield break;
        }

        var p = request.Publisher;
        var db = request.Database;
        var name = request.PublicationName;
        var transactional = request.Type == ReplicationType.Transactional;

        if (request.EnableDatabaseForPublishing)
        {
            yield return StepFactory.Exec(p, "master", $"Enable database '{db}' for publishing",
                new ProcCall("sys.sp_replicationdboption")
                    .Arg("dbname", db)
                    .Arg("optname", "publish")
                    .Arg("value", "true"));
        }

        if (transactional && request.CreateLogReaderAgent)
        {
            yield return StepFactory.Exec(p, db, $"Create the Log Reader Agent for '{db}'",
                request.AgentSecurity.ApplyPublisherConnection(
                    new ProcCall("sys.sp_addlogreader_agent")
                        .Arg("job_login", request.AgentSecurity.JobLogin)
                        .Secret("job_password", request.AgentSecurity.JobPassword, request.AgentSecurity.PasswordLabel),
                    p.DisplayName));
        }

        var addPublication = new ProcCall("sys.sp_addpublication")
            .Arg("publication", name)
            .Arg("description", request.Description ?? $"{request.Type.DisplayName()} publication of database '{db}'.")
            .Arg("sync_method", transactional ? "concurrent" : "native")
            .Arg("retention", 0)
            .TrueFalse("allow_push", true)
            .TrueFalse("allow_pull", true)
            .TrueFalse("allow_anonymous", false)
            .TrueFalse("enabled_for_internet", false)
            .TrueFalse("snapshot_in_defaultfolder", true)
            .TrueFalse("compress_snapshot", false)
            .Arg("repl_freq", transactional ? "continuous" : "snapshot")
            .Arg("status", "active")
            .TrueFalse("independent_agent", true)
            .TrueFalse("immediate_sync", true)
            .Arg("replicate_ddl", request.ReplicateSchemaChanges ? 1 : 0);
        yield return StepFactory.Exec(p, db, $"Create publication '{name}'", addPublication);

        yield return SnapshotAgentStep(request);

        foreach (var (article, articleName) in AssignArticleNames(request.Articles))
        {
            yield return ArticleScriptBuilder.AddArticle(p, db, name, request.Type, article, articleName,
                request.ExistingTableAction, publicationIsLive: false);
        }
    }

    internal static ScriptStep SnapshotAgentStep(PublicationRequest request)
    {
        var snapshotAgent = new ProcCall("sys.sp_addpublication_snapshot").Arg("publication", request.PublicationName);
        request.SnapshotSchedule.ApplyTo(snapshotAgent, onDemandType: 1);
        snapshotAgent
            .Arg("job_login", request.AgentSecurity.JobLogin)
            .Secret("job_password", request.AgentSecurity.JobPassword, request.AgentSecurity.PasswordLabel);
        request.AgentSecurity.ApplyPublisherConnection(snapshotAgent, request.Publisher.DisplayName);
        return StepFactory.Exec(request.Publisher, request.Database,
            $"Create the Snapshot Agent ({request.SnapshotSchedule.Describe().ToLowerInvariant()})", snapshotAgent);
    }

    /// <summary>
    /// Starts the Snapshot Agent. When the agent is already generating a snapshot, that run is left
    /// to finish: SQL Server Agent would refuse the request, and it reports the refusal in a way
    /// TRY…CATCH can't handle. The publication records its agent's job; the job's state can be read
    /// when the distributor is this server (with a remote distributor the request is simply sent).
    /// Publishing needs db_owner here but not the right to read Agent's jobs in msdb; without it the
    /// request is simply sent as well, instead of failing the step after the snapshot was started.
    /// </summary>
    public static ScriptStep StartSnapshot(ScriptTarget publisher, string database, string publication)
    {
        var name = TSql.Literal(publication);
        return StepFactory.Build(publisher, database, $"Start generating the snapshot for '{publication}'",
        [
            "DECLARE @job_id uniqueidentifier, @running bit = 0;\n" +
            "IF OBJECT_ID(N'dbo.syspublications') IS NOT NULL\n" +
            $"    SELECT @job_id = CONVERT(uniqueidentifier, snapshot_jobid) FROM dbo.syspublications WHERE name = {name};\n" +
            "IF @job_id IS NULL AND OBJECT_ID(N'dbo.sysmergepublications') IS NOT NULL\n" +
            "    SELECT @job_id = CONVERT(uniqueidentifier, snapshot_jobid) FROM dbo.sysmergepublications\n" +
            $"    WHERE name = {name} AND UPPER(publisher) = UPPER(@@SERVERNAME) AND publisher_db = DB_NAME();\n" +
            "BEGIN TRY\n" +
            $"    IF @job_id IS NOT NULL AND {MaintenanceScriptBuilder.JobIsRunning}\n" +
            "        SET @running = 1;\n" +
            "END TRY\n" +
            "BEGIN CATCH\n" +
            "    SET @running = 0;\n" +
            "END CATCH;\n" +
            "IF @running = 1\n" +
            "    PRINT N'The Snapshot Agent is already generating a snapshot; that run will be used.';\n" +
            "ELSE",
            new ProcCall("sys.sp_startpublication_snapshot").Arg("publication", publication),
        ]);
    }

    /// <summary>Article names must be unique in a publication; tables with the same name in different schemas get a schema prefix.</summary>
    public static IEnumerable<(ArticleSelection Article, string Name)> AssignArticleNames(IEnumerable<ArticleSelection> articles)
    {
        var list = articles.ToList();
        var duplicates = list
            .GroupBy(a => a.Table, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var article in list)
        {
            var name = duplicates.Contains(article.Table)
                ? ArticleScriptBuilder.ChooseQualifiedArticleName(article, taken)
                : ArticleScriptBuilder.ChooseArticleName(article, taken);
            taken.Add(name);
            yield return (article, name);
        }
    }

    private static void Validate(PublicationRequest request)
    {
        if (!request.Type.IsSetupSupported())
        {
            throw new NotSupportedException($"{request.Type.DisplayName()} publications can't be created by this version yet.");
        }

        var nameError = NameRules.ValidatePublicationName(request.PublicationName);
        if (nameError is not null)
        {
            throw new ArgumentException(nameError, nameof(request));
        }

        if (request.Articles.Count == 0)
        {
            throw new ArgumentException("Choose at least one table to publish.", nameof(request));
        }

        if (request.Type == ReplicationType.Merge &&
            request.Merge.RetentionDays is < MergeOptions.MinRetentionDays or > MergeOptions.MaxRetentionDays)
        {
            throw new ArgumentException($"The retention period must be between {MergeOptions.MinRetentionDays} and {MergeOptions.MaxRetentionDays} days.", nameof(request));
        }

        foreach (var article in request.Articles)
        {
            if (FilterRules.ValidateRowFilter(article.RowFilter) is { } error)
            {
                throw new ArgumentException($"{article.QualifiedName}: {error}", nameof(request));
            }
        }
    }
}
