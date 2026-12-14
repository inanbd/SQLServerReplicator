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
}

/// <summary>Creates snapshot and transactional publications with the same defaults SSMS uses.</summary>
public static class PublicationScriptBuilder
{
    private const string TransactionalSchemaOption = "0x000000000803509F";
    private const string SnapshotSchemaOption = "0x000000000803509D";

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
                new ProcCall("sys.sp_addlogreader_agent")
                    .Arg("job_login", request.AgentSecurity.JobLogin)
                    .Secret("job_password", request.AgentSecurity.JobPassword, request.AgentSecurity.PasswordLabel)
                    .Arg("publisher_security_mode", 1));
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

        var snapshotAgent = new ProcCall("sys.sp_addpublication_snapshot").Arg("publication", name);
        request.SnapshotSchedule.ApplyTo(snapshotAgent, onDemandType: 1);
        snapshotAgent
            .Arg("job_login", request.AgentSecurity.JobLogin)
            .Secret("job_password", request.AgentSecurity.JobPassword, request.AgentSecurity.PasswordLabel)
            .Arg("publisher_security_mode", 1);
        yield return StepFactory.Exec(p, db, $"Create the Snapshot Agent ({request.SnapshotSchedule.Describe().ToLowerInvariant()})", snapshotAgent);

        foreach (var (article, articleName) in AssignArticleNames(request.Articles))
        {
            var call = new ProcCall("sys.sp_addarticle")
                .Arg("publication", name)
                .Arg("article", articleName)
                .Arg("source_owner", article.Schema)
                .Arg("source_object", article.Table)
                .Arg("type", "logbased")
                .Arg("description", null)
                .Arg("creation_script", null)
                .Arg("pre_creation_cmd", request.ExistingTableAction switch
                {
                    ExistingTableAction.Truncate => "truncate",
                    ExistingTableAction.Keep => "none",
                    _ => "drop",
                })
                .Raw("schema_option", transactional ? TransactionalSchemaOption : SnapshotSchemaOption)
                .Arg("identityrangemanagementoption", "manual")
                .Arg("destination_table", article.EffectiveDestinationTable)
                .Arg("destination_owner", article.EffectiveDestinationSchema)
                .TrueFalse("vertical_partition", false);

            if (transactional)
            {
                var suffix = article.EffectiveDestinationSchema + article.EffectiveDestinationTable;
                if (suffix.Length <= 100)
                {
                    call.Arg("ins_cmd", $"CALL {TSql.QuoteName("sp_MSins_" + suffix)}")
                        .Arg("del_cmd", $"CALL {TSql.QuoteName("sp_MSdel_" + suffix)}")
                        .Arg("upd_cmd", $"SCALL {TSql.QuoteName("sp_MSupd_" + suffix)}");
                }

                call.Arg("status", 24);
            }

            yield return StepFactory.Exec(p, db, $"Add table {article.Schema}.{article.Table}", call);
        }
    }

    public static ScriptStep StartSnapshot(ScriptTarget publisher, string database, string publication) =>
        StepFactory.Exec(publisher, database, $"Start generating the snapshot for '{publication}'",
            new ProcCall("sys.sp_startpublication_snapshot").Arg("publication", publication));

    /// <summary>Article names must be unique in a publication; tables with the same name in different schemas get a schema prefix.</summary>
    public static IEnumerable<(ArticleSelection Article, string Name)> AssignArticleNames(IEnumerable<ArticleSelection> articles)
    {
        var list = articles.ToList();
        var duplicates = list
            .GroupBy(a => a.Table, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var article in list)
        {
            var name = duplicates.Contains(article.Table) ? $"{article.Schema}_{article.Table}" : article.Table;
            yield return (article, name.Length > 128 ? name[..128] : name);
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
    }
}
