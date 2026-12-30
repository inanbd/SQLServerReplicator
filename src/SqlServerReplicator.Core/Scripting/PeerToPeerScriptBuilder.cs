using SqlServerReplicator.Core.Models;

namespace SqlServerReplicator.Core.Scripting;

/// <summary>What happens when the same row was changed on two nodes before they synchronized.</summary>
public enum PeerConflictPolicy
{
    /// <summary>The most recent change wins. Needs SQL Server 2019 CU13 or later on every node.</summary>
    LastWriterWins,

    /// <summary>Keep going; the change from the node with the highest node ID wins. Works on every version.</summary>
    HighestNodeWins,

    /// <summary>Stop delivering changes and report an error so someone can decide.</summary>
    StopAndAlert,
}

/// <summary>How the new nodes get their first copy of the data.</summary>
public enum PeerInitialization
{
    /// <summary>Back up the source database and restore it on every new node (the safest choice).</summary>
    BackupAndRestore,

    /// <summary>The databases already hold the same tables and data; nobody may change data during setup.</summary>
    AlreadyInSync,
}

/// <summary>One database that takes part in a peer-to-peer topology.</summary>
public sealed record PeerNode
{
    public required ScriptTarget Server { get; init; }

    /// <summary>The server's <c>@@SERVERNAME</c>; other nodes use it to deliver changes here.</summary>
    public required string ReplicationName { get; init; }
    public required string Database { get; init; }

    /// <summary>Unique number of the node in the topology (SQL Server calls it the originator ID).</summary>
    public required int NodeId { get; init; }

    /// <summary>How the other nodes' Distribution Agents connect to this node.</summary>
    public ConnectionCredential Connection { get; init; } = ConnectionCredential.Impersonate;

    /// <summary>Run <c>sp_replicationdboption</c>; false when the database already publishes.</summary>
    public bool EnableDatabaseForPublishing { get; init; } = true;

    /// <summary>Create the Log Reader Agent; false when the database already has one.</summary>
    public bool CreateLogReaderAgent { get; init; } = true;

    public string DisplayName => $"{ReplicationName}.{Database}";

    public bool IsSameAs(PeerNode other) =>
        string.Equals(ReplicationName, other.ReplicationName, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Database, other.Database, StringComparison.OrdinalIgnoreCase);
}

public enum DatabaseFileKind
{
    Data,
    Log,

    /// <summary>FILESTREAM, memory-optimized or full-text files, which a plain restore can't place.</summary>
    Other,
}

/// <summary>A file of the source database, used to place the files of a restored copy.</summary>
public sealed record DatabaseFile(string LogicalName, DatabaseFileKind Kind)
{
    public bool IsLog => Kind == DatabaseFileKind.Log;
}

public sealed record PeerToPeerRequest
{
    public required string PublicationName { get; init; }
    public string? Description { get; init; }
    public required IReadOnlyList<ArticleSelection> Articles { get; init; }

    /// <summary>The node that has the data today. New nodes are copied from it.</summary>
    public required PeerNode Source { get; init; }

    /// <summary>False when the source already has the peer-to-peer publication (adding nodes later).</summary>
    public bool CreateSourcePublication { get; init; } = true;
    public required IReadOnlyList<PeerNode> NewNodes { get; init; }

    /// <summary>Nodes that are already in the topology besides the source.</summary>
    public IReadOnlyList<PeerNode> ExistingNodes { get; init; } = [];
    public PeerInitialization Initialization { get; init; } = PeerInitialization.BackupAndRestore;

    /// <summary>
    /// Backup and restore only: a file path the source server can write and every new node's
    /// server can read, such as <c>\\fileserver\share\Sales.bak</c>.
    /// </summary>
    public string? BackupFile { get; init; }

    /// <summary>Backup and restore only: the source database's files, so restored copies get their own file names.</summary>
    public IReadOnlyList<DatabaseFile> SourceFiles { get; init; } = [];
    public PeerConflictPolicy ConflictPolicy { get; init; } = PeerConflictPolicy.HighestNodeWins;
    public AgentSecurity AgentSecurity { get; init; } = AgentSecurity.ServiceAccount;
}

/// <summary>
/// Creates peer-to-peer topologies: every node publishes the same tables under the same publication
/// name and subscribes to every other node, so a change made on any node reaches all of them.
/// </summary>
public static class PeerToPeerScriptBuilder
{
    /// <summary>The first SQL Server 2019 build with last-writer-wins conflict detection (CU13).</summary>
    public static readonly Version LastWriterMinimumVersion = new(15, 0, 4178);

    private const int BackupTimeoutSeconds = 4 * 60 * 60;

    public const string UnsupportedFilesMessage =
        "The source database has FILESTREAM, memory-optimized or full-text files, which this app can't place when it restores a copy. " +
        "Copy the database to the new nodes yourself, then choose \"The databases already have the same data\".";

    public static ReplicationScript Build(PeerToPeerRequest request)
    {
        var script = new ReplicationScript(request.CreateSourcePublication
            ? $"Create peer-to-peer topology '{request.PublicationName}'"
            : $"Add {Nodes(request.NewNodes.Count)} to peer-to-peer topology '{request.PublicationName}'");
        script.AddRange(BuildSteps(request));
        return script;
    }

    public static IEnumerable<ScriptStep> BuildSteps(PeerToPeerRequest request)
    {
        Validate(request);
        var steps = new List<ScriptStep>();
        if (request.CreateSourcePublication)
        {
            steps.AddRange(PublicationSteps(request, request.Source));
        }

        var fromBackup = request.Initialization == PeerInitialization.BackupAndRestore;
        if (fromBackup)
        {
            steps.Add(BackupStep(request));
            steps.AddRange(request.NewNodes.Select(node => RestoreStep(request, node)));
        }

        foreach (var node in request.NewNodes)
        {
            steps.AddRange(PublicationSteps(request, node));
        }

        // Every node sends its changes to every other node. Only links that involve a new node are new.
        var all = new List<PeerNode> { request.Source };
        all.AddRange(request.ExistingNodes);
        all.AddRange(request.NewNodes);
        foreach (var from in all)
        {
            foreach (var to in all)
            {
                if (ReferenceEquals(from, to) || !(IsNew(request, from) || IsNew(request, to)))
                {
                    continue;
                }

                var restoredFromThis = fromBackup && ReferenceEquals(from, request.Source) && IsNew(request, to);
                steps.AddRange(SubscriptionSteps(request, from, to, restoredFromThis));
            }
        }

        return steps;
    }

    public static void Validate(PeerToPeerRequest request)
    {
        var nameError = NameRules.ValidatePublicationName(request.PublicationName);
        if (nameError is not null)
        {
            throw new ArgumentException(nameError, nameof(request));
        }

        if (request.Articles.Count == 0)
        {
            throw new ArgumentException("Choose at least one table.", nameof(request));
        }

        if (request.Articles.FirstOrDefault(a => a.IsFiltered) is { } filtered)
        {
            throw new ArgumentException($"Peer-to-peer replication can't filter rows or columns ({filtered.QualifiedName}).", nameof(request));
        }

        if (request.Articles.FirstOrDefault(a =>
                !string.Equals(a.EffectiveDestinationSchema, a.Schema, StringComparison.Ordinal) ||
                !string.Equals(a.EffectiveDestinationTable, a.Table, StringComparison.Ordinal)) is { } renamed)
        {
            throw new ArgumentException($"Peer-to-peer tables must have the same name on every node ({renamed.QualifiedName}).", nameof(request));
        }

        if (request.NewNodes.Count == 0)
        {
            throw new ArgumentException("Add at least one node.", nameof(request));
        }

        var all = new List<PeerNode> { request.Source };
        all.AddRange(request.ExistingNodes);
        all.AddRange(request.NewNodes);
        for (var i = 0; i < all.Count; i++)
        {
            var dbError = NameRules.ValidateDatabaseName(all[i].Database);
            if (dbError is not null)
            {
                throw new ArgumentException(dbError, nameof(request));
            }

            if (all[i].NodeId < 1)
            {
                throw new ArgumentException($"Node {all[i].DisplayName} needs a node ID of 1 or more.", nameof(request));
            }

            for (var j = 0; j < i; j++)
            {
                if (all[i].IsSameAs(all[j]))
                {
                    throw new ArgumentException($"{all[i].DisplayName} is in the topology twice.", nameof(request));
                }

                if (all[i].NodeId == all[j].NodeId)
                {
                    throw new ArgumentException($"{all[i].DisplayName} and {all[j].DisplayName} have the same node ID ({all[i].NodeId}).", nameof(request));
                }
            }
        }

        if (request.Initialization == PeerInitialization.BackupAndRestore)
        {
            if (string.IsNullOrWhiteSpace(request.BackupFile))
            {
                throw new ArgumentException("Choose where to write the backup that the new nodes are restored from.", nameof(request));
            }

            if (!request.SourceFiles.Any(f => f.Kind == DatabaseFileKind.Data) || !request.SourceFiles.Any(f => f.IsLog))
            {
                throw new ArgumentException("The source database's files are needed to restore it on the new nodes.", nameof(request));
            }

            if (request.SourceFiles.Any(f => f.Kind == DatabaseFileKind.Other))
            {
                throw new ArgumentException(UnsupportedFilesMessage, nameof(request));
            }
        }
    }

    /// <summary>Whether every node runs a version that supports last-writer-wins conflict detection.</summary>
    public static bool SupportsLastWriterWins(string productVersion) =>
        Version.TryParse(productVersion, out var version) && version >= LastWriterMinimumVersion;

    public static string Describe(this PeerConflictPolicy policy) => policy switch
    {
        PeerConflictPolicy.LastWriterWins => "The most recent change wins",
        PeerConflictPolicy.HighestNodeWins => "The change from the node with the highest node ID wins",
        PeerConflictPolicy.StopAndAlert => "Stop syncing and report an error",
        _ => policy.ToString(),
    };

    /// <summary>Enables the node's database for publishing and creates its publication and articles.</summary>
    private static IEnumerable<ScriptStep> PublicationSteps(PeerToPeerRequest r, PeerNode node)
    {
        var p = node.Server;
        var db = node.Database;
        if (node.EnableDatabaseForPublishing)
        {
            yield return StepFactory.Exec(p, "master", $"Enable database '{db}' on {node.ReplicationName} for publishing",
                new ProcCall("sys.sp_replicationdboption")
                    .Arg("dbname", db)
                    .Arg("optname", "publish")
                    .Arg("value", "true"));
        }

        if (node.CreateLogReaderAgent)
        {
            yield return StepFactory.Exec(p, db, $"Create the Log Reader Agent for {node.DisplayName}",
                r.AgentSecurity.ApplyPublisherConnection(
                    new ProcCall("sys.sp_addlogreader_agent")
                        .Arg("job_login", r.AgentSecurity.JobLogin)
                        .Secret("job_password", r.AgentSecurity.JobPassword, r.AgentSecurity.PasswordLabel),
                    node.DisplayName));
        }

        var publication = new ProcCall("sys.sp_addpublication")
            .Arg("publication", r.PublicationName)
            .Arg("description", r.Description ?? $"Peer-to-peer publication of database '{db}'.")
            .Arg("sync_method", "native")
            .Arg("retention", 0)
            .TrueFalse("allow_push", true)
            .TrueFalse("allow_pull", true)
            .TrueFalse("allow_anonymous", false)
            .TrueFalse("enabled_for_internet", false)
            .TrueFalse("snapshot_in_defaultfolder", true)
            .TrueFalse("compress_snapshot", false)
            .Arg("repl_freq", "continuous")
            .Arg("status", "active")
            .TrueFalse("independent_agent", true)
            .TrueFalse("immediate_sync", true)
            .Arg("replicate_ddl", 1)
            .TrueFalse("enabled_for_p2p", true)
            .TrueFalse("allow_initialize_from_backup", true)
            .TrueFalse("p2p_conflictdetection", true)
            .Arg("p2p_originator_id", node.NodeId)
            .TrueFalse("p2p_continue_onconflict", r.ConflictPolicy != PeerConflictPolicy.StopAndAlert);
        if (r.ConflictPolicy == PeerConflictPolicy.LastWriterWins)
        {
            // Only SQL Server 2019 CU13 and later know this argument; leave it out otherwise.
            publication.Arg("p2p_conflictdetection_policy", "lastwriter");
        }

        yield return StepFactory.Exec(p, db, $"Create publication '{r.PublicationName}' on {node.DisplayName} (node ID {node.NodeId})", publication);

        foreach (var (article, articleName) in PublicationScriptBuilder.AssignArticleNames(r.Articles))
        {
            yield return ArticleScriptBuilder.AddArticle(p, db, r.PublicationName, ReplicationType.PeerToPeer, article, articleName,
                ExistingTableAction.Keep, publicationIsLive: false);
        }
    }

    /// <summary>A copy-only full backup, so the database's regular backup chain is not affected.</summary>
    private static ScriptStep BackupStep(PeerToPeerRequest r) =>
        StepFactory.Sql(r.Source.Server, "master", $"Back up {r.Source.DisplayName} to {r.BackupFile}",
            $"BACKUP DATABASE {TSql.QuoteName(r.Source.Database)}\n" +
            $"    TO DISK = {TSql.Literal(r.BackupFile)}\n" +
            "    WITH COPY_ONLY, INIT, FORMAT, CHECKSUM, STATS = 10;") with { TimeoutSeconds = BackupTimeoutSeconds };

    /// <summary>
    /// Restores the source backup as the node's database, with its files in the server's default
    /// folders. Refuses to overwrite a database that already exists.
    /// </summary>
    private static ScriptStep RestoreStep(PeerToPeerRequest r, PeerNode node)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append($"IF DB_ID({TSql.Literal(node.Database)}) IS NOT NULL\n");
        sb.Append($"    THROW 50000, {TSql.Literal($"Database '{node.Database}' already exists on this server. Remove it or choose another node.")}, 1;\n");
        sb.Append("DECLARE @data nvarchar(4000) = CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(4000));\n");
        sb.Append("DECLARE @log nvarchar(4000) = CAST(SERVERPROPERTY('InstanceDefaultLogPath') AS nvarchar(4000));\n");

        var fileBase = SafeFileName(node.Database);
        var moves = new List<string>();
        var dataIndex = 0;
        var logIndex = 0;
        foreach (var (file, i) in r.SourceFiles.Select((f, i) => (f, i)))
        {
            var fileName = file.IsLog
                ? logIndex++ == 0 ? $"{fileBase}_log.ldf" : $"{fileBase}_{SafeFileName(file.LogicalName)}.ldf"
                : dataIndex++ == 0 ? $"{fileBase}.mdf" : $"{fileBase}_{SafeFileName(file.LogicalName)}.ndf";
            sb.Append($"DECLARE @file{i} nvarchar(4000) = {(file.IsLog ? "@log" : "@data")} + {TSql.Literal(fileName)};\n");
            moves.Add($"MOVE {TSql.Literal(file.LogicalName)} TO @file{i}");
        }

        sb.Append($"RESTORE DATABASE {TSql.QuoteName(node.Database)}\n");
        sb.Append($"    FROM DISK = {TSql.Literal(r.BackupFile)}\n");
        sb.Append("    WITH CHECKSUM, RECOVERY, STATS = 10,\n");
        sb.Append("    " + string.Join(",\n    ", moves) + ";\n");

        // The copy still belongs to the source's owner, a login this server may not have, and then the Log Reader Agent
        // can't work as dbo (error 15517). A failed RESTORE doesn't end the batch, so look before changing anything.
        sb.Append($"IF DATABASEPROPERTYEX({TSql.Literal(node.Database)}, 'Status') = N'ONLINE'\n");
        sb.Append("BEGIN\n");
        sb.Append(string.Concat(MaintenanceScriptBuilder.SetBuiltInOwner(node.Database).Split('\n').Select(line => "    " + line + "\n")));
        sb.Append("END;");
        return StepFactory.Sql(node.Server, "master", $"Restore the backup as {node.DisplayName}", sb.ToString())
            with { TimeoutSeconds = BackupTimeoutSeconds };
    }

    /// <summary>A push subscription from one node to another, with its Distribution Agent running continuously.</summary>
    private static IEnumerable<ScriptStep> SubscriptionSteps(PeerToPeerRequest r, PeerNode from, PeerNode to, bool restoredFromThis)
    {
        var subscription = new ProcCall("sys.sp_addsubscription")
            .Arg("publication", r.PublicationName)
            .Arg("subscriber", to.ReplicationName)
            .Arg("destination_db", to.Database)
            .Arg("subscription_type", "Push");
        if (restoredFromThis)
        {
            // Changes made at the source after the backup are sent from the backup's position in the log.
            subscription.Arg("sync_type", "initialize with backup")
                .Arg("backupdevicetype", "disk")
                .Arg("backupdevicename", r.BackupFile);
        }
        else
        {
            subscription.Arg("sync_type", "replication support only");
        }

        subscription.Arg("article", "all")
            .Arg("update_mode", "read only")
            .Arg("subscriber_type", 0);
        yield return StepFactory.Exec(from.Server, from.Database, $"Send changes from {from.DisplayName} to {to.DisplayName}", subscription);

        var agent = new ProcCall("sys.sp_addpushsubscription_agent")
            .Arg("publication", r.PublicationName)
            .Arg("subscriber", to.ReplicationName)
            .Arg("subscriber_db", to.Database)
            .Arg("job_login", r.AgentSecurity.JobLogin)
            .Secret("job_password", r.AgentSecurity.JobPassword, r.AgentSecurity.PasswordLabel)
            .Arg("subscriber_security_mode", to.Connection.SecurityMode);
        if (to.Connection.Mode == ConnectionCredentialMode.SqlLogin)
        {
            agent.Arg("subscriber_login", to.Connection.SqlLoginName)
                .Secret("subscriber_password", to.Connection.SqlPassword,
                    $"Password for SQL login '{to.Connection.Login}' on {to.ReplicationName}");
        }

        AgentSchedule.Continuous.ApplyTo(agent, onDemandType: 2);
        agent.Arg("dts_package_location", "Distributor");
        yield return StepFactory.Exec(from.Server, from.Database, $"Create the Distribution Agent from {from.DisplayName} to {to.DisplayName}", agent);
    }

    /// <summary>
    /// Takes a node out of a topology: the other nodes stop sending to it, then its own publication
    /// and the agents that send its changes are removed. The data in the node's database stays.
    /// Peers whose server is unknown (<c>Server</c> is null) can't be changed and keep trying to
    /// deliver to the node until their subscription is removed there.
    /// </summary>
    public static ReplicationScript RemoveNode(
        ScriptTarget server, string replicationName, string database, string publication,
        IReadOnlyList<(PeerLink Peer, ScriptTarget? Server)> peers)
    {
        var script = new ReplicationScript($"Remove {replicationName}.{database} from peer-to-peer topology '{publication}'");
        var pub = TSql.Literal(publication);
        foreach (var (peer, peerServer) in peers)
        {
            if (peerServer is null)
            {
                continue;
            }

            script.Add(StepFactory.Sql(peerServer, peer.Database, $"Stop sending changes from {peer.DisplayName} to {replicationName}.{database}",
                "IF EXISTS (SELECT 1 FROM dbo.syssubscriptions AS s\n" +
                "           JOIN dbo.sysarticles AS a ON a.artid = s.artid\n" +
                "           JOIN dbo.syspublications AS p ON p.pubid = a.pubid\n" +
                $"           WHERE p.name = {pub} AND UPPER(s.srvname) = UPPER({TSql.Literal(replicationName)}) AND s.dest_db = {TSql.Literal(database)})\n" +
                $"    EXEC sys.sp_dropsubscription @publication = {pub}, @article = N'all', @subscriber = {TSql.Literal(replicationName)}, @destination_db = {TSql.Literal(database)};"));
        }

        script.AddRange(MaintenanceScriptBuilder.DropPublication(server, database, publication, ReplicationType.PeerToPeer).Steps);

        // Both sides of every link keep a note of the subscription; remove those too.
        foreach (var (peer, peerServer) in peers)
        {
            script.Add(StepFactory.Exec(server, database, $"Clean up what {database} kept about changes from {peer.DisplayName}",
                new ProcCall("sys.sp_subscription_cleanup")
                    .Arg("publisher", peer.Server)
                    .Arg("publisher_db", peer.Database)
                    .Arg("publication", publication)) with { ContinueOnError = true });
            if (peerServer is not null)
            {
                script.Add(StepFactory.Exec(peerServer, peer.Database, $"Clean up what {peer.DisplayName} kept about changes from {database}",
                    new ProcCall("sys.sp_subscription_cleanup")
                        .Arg("publisher", replicationName)
                        .Arg("publisher_db", database)
                        .Arg("publication", publication)) with { ContinueOnError = true });
            }
        }

        return script;
    }

    private static bool IsNew(PeerToPeerRequest r, PeerNode node) => r.NewNodes.Any(n => ReferenceEquals(n, node));

    private static string Nodes(int count) => count == 1 ? "1 node" : $"{count} nodes";

    /// <summary>Keeps letters, digits, '_' and '-' so the name is a valid file name on Windows and Linux.</summary>
    public static string SafeFileName(string name)
    {
        var chars = name.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray();
        return new string(chars);
    }
}
