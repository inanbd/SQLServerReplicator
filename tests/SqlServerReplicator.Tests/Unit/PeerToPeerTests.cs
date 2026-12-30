using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.Tests.Unit;

public class PeerToPeerTests
{
    private static readonly IReadOnlyList<DatabaseFile> Files =
        [new("Sales", DatabaseFileKind.Data), new("Sales_log", DatabaseFileKind.Log), new("Sales_archive", DatabaseFileKind.Data)];

    private static PeerNode Node(string server, string database, int id) => new()
    {
        Server = TestData.Target(server),
        ReplicationName = server,
        Database = database,
        NodeId = id,
    };

    private static PeerToPeerRequest Request(params PeerNode[] newNodes) => new()
    {
        PublicationName = "Sales_Peers",
        Articles = [new ArticleSelection("dbo", "Customers"), new ArticleSelection("dbo", "Orders")],
        Source = Node("SQL01", "Sales", 1),
        NewNodes = newNodes.Length > 0 ? newNodes : [Node("SQL02", "Sales", 2)],
        BackupFile = @"\\files\repl\Sales_peer.bak",
        SourceFiles = Files,
        ConflictPolicy = PeerConflictPolicy.LastWriterWins,
    };

    private static List<string> FirstLines(ReplicationScript script) => script.Steps.Select(s => s.Sql.Split('\n')[0]).ToList();

    [Fact]
    public void Topology_from_a_backup_publishes_on_every_node_and_links_them_both_ways()
    {
        var script = PeerToPeerScriptBuilder.Build(Request());

        Assert.Equal(
        [
            "EXEC sys.sp_replicationdboption",
            "EXEC sys.sp_addlogreader_agent",
            "EXEC sys.sp_addpublication",
            "EXEC sys.sp_addarticle",
            "EXEC sys.sp_addarticle",
            "BACKUP DATABASE [Sales]",
            "IF DB_ID(N'Sales') IS NOT NULL",
            "EXEC sys.sp_replicationdboption",
            "EXEC sys.sp_addlogreader_agent",
            "EXEC sys.sp_addpublication",
            "EXEC sys.sp_addarticle",
            "EXEC sys.sp_addarticle",
            "EXEC sys.sp_addsubscription",
            "EXEC sys.sp_addpushsubscription_agent",
            "EXEC sys.sp_addsubscription",
            "EXEC sys.sp_addpushsubscription_agent",
        ], FirstLines(script));
        Assert.Equal(["SQL01", "SQL01", "SQL01", "SQL01", "SQL01", "SQL01", "SQL02", "SQL02", "SQL02", "SQL02", "SQL02", "SQL02", "SQL01", "SQL01", "SQL02", "SQL02"],
            script.Steps.Select(s => s.Target.DisplayName).ToList());

        // The source sends from the backup's position; the new node has nothing to send yet.
        Assert.Contains("@sync_type = N'initialize with backup'", script.Steps[12].Sql);
        Assert.Contains(@"@backupdevicename = N'\\files\repl\Sales_peer.bak'", script.Steps[12].Sql);
        Assert.Contains("@subscriber = N'SQL02'", script.Steps[12].Sql);
        Assert.Contains("@sync_type = N'replication support only'", script.Steps[14].Sql);
        Assert.Contains("@subscriber = N'SQL01'", script.Steps[14].Sql);
        Assert.All(new[] { script.Steps[13], script.Steps[15] }, s => Assert.Contains("@frequency_type = 64", s.Sql));
    }

    [Fact]
    public void A_restored_node_gets_an_owner_that_exists_there()
    {
        var sql = PeerToPeerScriptBuilder.Build(Request()).Steps.Single(s => s.Sql.Contains("RESTORE DATABASE [Sales]")).Sql;

        // Only once the restore worked: its failure doesn't end the batch.
        var restored = sql.IndexOf("IF DATABASEPROPERTYEX(N'Sales', 'Status') = N'ONLINE'\nBEGIN\n", StringComparison.Ordinal);
        Assert.True(restored > sql.IndexOf("RESTORE DATABASE [Sales]", StringComparison.Ordinal));
        Assert.True(sql.IndexOf("ALTER AUTHORIZATION ON DATABASE::[Sales] TO ' + QUOTENAME(SUSER_SNAME(0x01))", StringComparison.Ordinal) > restored);
        Assert.EndsWith("END;", sql);
    }

    [Fact]
    public void Each_node_gets_its_own_id_and_the_conflict_policy()
    {
        var script = PeerToPeerScriptBuilder.Build(Request());
        var publications = script.Steps.Where(s => s.Sql.StartsWith("EXEC sys.sp_addpublication", StringComparison.Ordinal)).Select(s => s.Sql).ToList();

        Assert.Equal(2, publications.Count);
        Assert.Contains("@p2p_originator_id = 1", publications[0]);
        Assert.Contains("@p2p_originator_id = 2", publications[1]);
        Assert.All(publications, sql =>
        {
            Assert.Contains("@publication = N'Sales_Peers'", sql);
            Assert.Contains("@enabled_for_p2p = N'true'", sql);
            Assert.Contains("@allow_initialize_from_backup = N'true'", sql);
            Assert.Contains("@p2p_conflictdetection = N'true'", sql);
            Assert.Contains("@p2p_continue_onconflict = N'true'", sql);
            Assert.Contains("@p2p_conflictdetection_policy = N'lastwriter'", sql);
            Assert.Contains("@replicate_ddl = 1", sql);
        });
    }

    [Theory]
    [InlineData(PeerConflictPolicy.HighestNodeWins, "true")]
    [InlineData(PeerConflictPolicy.StopAndAlert, "false")]
    public void Older_policies_leave_out_the_last_writer_argument(PeerConflictPolicy policy, string continueOnConflict)
    {
        var sql = PeerToPeerScriptBuilder.Build(Request() with { ConflictPolicy = policy }).Steps[2].Sql;

        Assert.Contains($"@p2p_continue_onconflict = N'{continueOnConflict}'", sql);
        Assert.DoesNotContain("p2p_conflictdetection_policy", sql);
    }

    [Fact]
    public void Articles_keep_the_tables_on_every_node_and_use_the_replication_procedures()
    {
        var article = PeerToPeerScriptBuilder.Build(Request()).Steps[3].Sql;

        Assert.Contains("@pre_creation_cmd = N'none'", article);
        Assert.Contains("@ins_cmd = N'CALL [sp_MSins_dboCustomers]'", article);
        Assert.Contains("@status = 24", article);
        Assert.Contains("@identityrangemanagementoption = N'manual'", article);
    }

    [Fact]
    public void Backup_is_copy_only_and_the_restore_places_every_file_in_the_default_folders()
    {
        var steps = PeerToPeerScriptBuilder.Build(Request(Node("SQL02", "Sales Copy", 2))).Steps;
        var backup = steps[5];
        var restore = steps[6];

        Assert.Contains("WITH COPY_ONLY, INIT, FORMAT, CHECKSUM", backup.Sql);
        Assert.True(backup.TimeoutSeconds >= 3600);
        Assert.Equal("master", restore.Database);
        Assert.Contains("THROW 50000", restore.Sql);
        Assert.Contains("SERVERPROPERTY('InstanceDefaultDataPath')", restore.Sql);
        Assert.Contains("DECLARE @file0 nvarchar(4000) = @data + N'Sales_Copy.mdf';", restore.Sql);
        Assert.Contains("DECLARE @file1 nvarchar(4000) = @log + N'Sales_Copy_log.ldf';", restore.Sql);
        Assert.Contains("DECLARE @file2 nvarchar(4000) = @data + N'Sales_Copy_Sales_archive.ndf';", restore.Sql);
        Assert.Contains("RESTORE DATABASE [Sales Copy]", restore.Sql);
        Assert.Contains("MOVE N'Sales' TO @file0", restore.Sql);
        Assert.Contains("MOVE N'Sales_log' TO @file1", restore.Sql);
        Assert.Contains("MOVE N'Sales_archive' TO @file2", restore.Sql);
    }

    [Fact]
    public void Databases_already_in_sync_need_no_backup()
    {
        var script = PeerToPeerScriptBuilder.Build(Request() with { Initialization = PeerInitialization.AlreadyInSync, BackupFile = null, SourceFiles = [] });

        Assert.DoesNotContain(script.Steps, s => s.Sql.Contains("BACKUP") || s.Sql.Contains("RESTORE"));
        var subscriptions = script.Steps.Where(s => s.Sql.StartsWith("EXEC sys.sp_addsubscription", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, subscriptions.Count);
        Assert.All(subscriptions, s => Assert.Contains("@sync_type = N'replication support only'", s.Sql));
    }

    [Fact]
    public void Three_nodes_are_fully_connected()
    {
        var script = PeerToPeerScriptBuilder.Build(Request(Node("SQL02", "Sales", 2), Node("SQL03", "Sales", 3)));
        var links = script.Steps
            .Where(s => s.Sql.StartsWith("EXEC sys.sp_addsubscription", StringComparison.Ordinal))
            .Select(s => (From: s.Target.DisplayName, To: s.Sql.Contains("@subscriber = N'SQL01'") ? "SQL01" : s.Sql.Contains("@subscriber = N'SQL02'") ? "SQL02" : "SQL03",
                Backup: s.Sql.Contains("initialize with backup")))
            .ToList();

        Assert.Equal(6, links.Count);
        Assert.Equal(6, links.Select(l => (l.From, l.To)).Distinct().Count());
        Assert.Equal(2, links.Count(l => l.Backup));
        Assert.All(links.Where(l => l.Backup), l => Assert.Equal("SQL01", l.From));
        Assert.Equal(2, script.Steps.Count(s => s.Sql.StartsWith("IF DB_ID(", StringComparison.Ordinal)));
    }

    [Fact]
    public void Adding_a_node_links_it_to_every_existing_node_only()
    {
        var request = Request(Node("SQL04", "Sales", 4)) with
        {
            CreateSourcePublication = false,
            ExistingNodes = [Node("SQL02", "Sales", 2)],
        };
        var script = PeerToPeerScriptBuilder.Build(request);

        Assert.StartsWith("Add 1 node", script.Title);
        var publications = script.Steps.Where(s => s.Sql.StartsWith("EXEC sys.sp_addpublication", StringComparison.Ordinal)).ToList();
        Assert.Equal("SQL04", Assert.Single(publications).Target.DisplayName);
        var links = script.Steps.Where(s => s.Sql.StartsWith("EXEC sys.sp_addsubscription", StringComparison.Ordinal)).ToList();
        Assert.Equal(4, links.Count);
        Assert.All(links, l => Assert.True(l.Target.DisplayName == "SQL04" || l.Sql.Contains("@subscriber = N'SQL04'")));
    }

    [Fact]
    public void Existing_publishing_and_log_reader_are_reused()
    {
        var request = Request() with { Source = Node("SQL01", "Sales", 1) with { EnableDatabaseForPublishing = false, CreateLogReaderAgent = false } };
        var steps = PeerToPeerScriptBuilder.Build(request).Steps;

        Assert.Equal("EXEC sys.sp_addpublication", steps[0].Sql.Split('\n')[0]);
    }

    [Fact]
    public void Nodes_can_use_a_sql_login_and_passwords_stay_out_of_the_text()
    {
        var node = Node("SQL02", "Sales", 2) with { Connection = new ConnectionCredential(ConnectionCredentialMode.SqlLogin, "repl", "S3cret!") };
        var script = PeerToPeerScriptBuilder.Build(Request(node));
        var agent = script.Steps.First(s => s.Sql.StartsWith("EXEC sys.sp_addpushsubscription_agent", StringComparison.Ordinal) && s.Sql.Contains("N'SQL02'"));

        Assert.Contains("@subscriber_security_mode = 0", agent.Sql);
        Assert.Contains("@subscriber_login = N'repl'", agent.Sql);
        Assert.DoesNotContain("S3cret!", script.ToDisplayText());
        Assert.Contains(agent.Secrets, s => s.Value == "S3cret!");
    }

    public static TheoryData<string, PeerToPeerRequest> InvalidRequests => new()
    {
        { "filter", Request() with { Articles = [new ArticleSelection("dbo", "Customers") { RowFilter = "[Id] > 1" }] } },
        { "renamed", Request() with { Articles = [new ArticleSelection("dbo", "Customers", DestinationTable: "Clients")] } },
        { "no nodes", Request() with { NewNodes = [] } },
        { "no tables", Request() with { Articles = [] } },
        { "same id", Request(Node("SQL02", "Sales", 1)) },
        { "twice", Request(Node("SQL01", "Sales", 2)) },
        { "no backup file", Request() with { BackupFile = " " } },
        { "no files", Request() with { SourceFiles = [] } },
        { "filestream", Request() with { SourceFiles = [.. Files, new DatabaseFile("Docs", DatabaseFileKind.Other)] } },
        { "bad name", Request() with { PublicationName = "Bad'Name]" } },
    };

    [Theory]
    [MemberData(nameof(InvalidRequests))]
    public void Invalid_requests_are_rejected(string because, PeerToPeerRequest request)
    {
        Assert.NotNull(because);
        Assert.Throws<ArgumentException>(() => PeerToPeerScriptBuilder.Build(request));
    }

    [Theory]
    [InlineData("15.0.4178.1", true)]
    [InlineData("15.0.4153.1", false)]
    [InlineData("16.0.1000.6", true)]
    [InlineData("17.0.1000.7", true)]
    [InlineData("13.0.6300.2", false)]
    [InlineData("", false)]
    public void Last_writer_wins_needs_sql_server_2019_cu13(string version, bool expected) =>
        Assert.Equal(expected, PeerToPeerScriptBuilder.SupportsLastWriterWins(version));

    [Fact]
    public void Removing_a_node_unlinks_it_everywhere_it_can()
    {
        var node = TestData.Target("SQL02");
        var peer = TestData.Target("SQL01");
        var script = PeerToPeerScriptBuilder.RemoveNode(node, "SQL02", "Sales", "Sales_Peers",
        [
            (new PeerLink("SQL01", "Sales"), peer),
            (new PeerLink("SQL03", "Sales"), null),
        ]);

        // The registered peer stops sending first; the unregistered one can't be changed.
        Assert.Equal("SQL01", script.Steps[0].Target.DisplayName);
        Assert.Contains("EXEC sys.sp_dropsubscription @publication = N'Sales_Peers', @article = N'all', @subscriber = N'SQL02', @destination_db = N'Sales';", script.Steps[0].Sql);
        Assert.DoesNotContain(script.Steps, s => s.Target.DisplayName == "SQL03");
        Assert.Contains(script.Steps, s => s.Target == node && s.Sql.Contains("sp_droppublication"));
        Assert.Contains(script.Steps, s => s.Target == node && s.Sql.Contains("@optname = N'publish', @value = N'false'"));

        var cleanups = script.Steps.Where(s => s.Sql.Contains("sp_subscription_cleanup")).ToList();
        Assert.Equal(3, cleanups.Count);
        Assert.All(cleanups, s => Assert.True(s.ContinueOnError));
        Assert.Contains(cleanups, s => s.Target == peer && s.Sql.Contains("@publisher = N'SQL02'"));
        Assert.Contains(cleanups, s => s.Target == node && s.Sql.Contains("@publisher = N'SQL03'"));
    }
}
