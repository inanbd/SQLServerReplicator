using Microsoft.Data.SqlClient;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.Core.Sync;

namespace SqlServerReplicator.SqlServer;

/// <summary>Reads what the app needs to know about a SQL Server instance.</summary>
public sealed class ServerInspector(ISqlConnectionFactory connections)
{
    /// <summary>Connects and returns the server's version, edition, replication setup and databases.</summary>
    public async Task<ServerInfo> InspectAsync(ServerRegistration server, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(server);
        await connection.OpenAsync(cancellationToken);

        ServerInfo info;
        await using (var command = new SqlCommand(
            """
            SELECT
                @@SERVERNAME AS server_name,
                CAST(SERVERPROPERTY('ServerName') AS nvarchar(256)) AS property_server_name,
                CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)) AS product_version,
                CAST(SERVERPROPERTY('ProductLevel') AS nvarchar(128)) AS product_level,
                CAST(SERVERPROPERTY('ProductUpdateLevel') AS nvarchar(128)) AS product_update_level,
                CAST(SERVERPROPERTY('Edition') AS nvarchar(128)) AS edition,
                CAST(SERVERPROPERTY('EngineEdition') AS int) AS engine_edition,
                CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(512)) AS default_data_path,
                IS_SRVROLEMEMBER('sysadmin') AS is_sysadmin;
            """, connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            var row = new ColumnMap(reader);
            var version = row.String("product_version") ?? "0.0";
            var engineEdition = (EngineEdition)(row.Int("engine_edition") ?? 0);
            var propertyName = row.String("property_server_name") ?? string.Empty;
            info = new ServerInfo
            {
                ServerName = row.String("server_name") ?? propertyName,
                PropertyServerName = propertyName,
                ProductVersion = version,
                MajorVersion = int.TryParse(version.Split('.')[0], out var major) ? major : 0,
                ProductLevel = row.String("product_level") ?? string.Empty,
                ProductUpdateLevel = row.String("product_update_level"),
                Edition = row.String("edition") ?? ProductNames.ForEdition(engineEdition),
                EngineEdition = engineEdition,
                DefaultDataPath = row.String("default_data_path"),
                IsSysAdmin = row.Int("is_sysadmin") == 1,
            };
        }

        var hasAgent = info.EngineEdition is not (EngineEdition.Express or EngineEdition.AzureSqlDatabase);
        var isAzureDb = info.EngineEdition == EngineEdition.AzureSqlDatabase;

        return info with
        {
            HostPlatform = isAzureDb ? "Azure" : await TryScalarAsync<string>(connection, "SELECT TOP (1) host_platform FROM sys.dm_os_host_info;", cancellationToken),
            AgentState = hasAgent ? await GetAgentStateAsync(connection, cancellationToken) : AgentServiceState.NotAvailable,
            ReplicationInstalled = isAzureDb || !info.IsSysAdmin ? null : await GetReplicationInstalledAsync(connection, cancellationToken),
            Distributor = isAzureDb ? DistributorInfo.None : await GetDistributorAsync(connection, cancellationToken),
            Databases = await GetDatabasesAsync(connection, cancellationToken),
        };
    }

    /// <summary>Lists user tables with the facts needed to decide what can be published.</summary>
    public async Task<IReadOnlyList<TableInfo>> GetTablesAsync(ServerRegistration server, string database, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(server, database);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT
                s.name AS schema_name,
                t.name AS table_name,
                CAST(OBJECTPROPERTY(t.object_id, 'TableHasPrimaryKey') AS bit) AS has_pk,
                ISNULL((SELECT SUM(p.rows) FROM sys.partitions AS p WHERE p.object_id = t.object_id AND p.index_id IN (0, 1)), 0) AS row_count,
                CAST(CASE WHEN t.is_published = 1 OR t.is_replicated = 1 THEN 1 ELSE 0 END AS bit) AS is_published,
                t.is_memory_optimized,
                t.temporal_type,
                t.is_filetable,
                CAST(OBJECTPROPERTY(t.object_id, 'TableHasIdentity') AS bit) AS has_identity,
                CAST(CASE WHEN EXISTS (SELECT 1 FROM sys.columns AS c WHERE c.object_id = t.object_id AND c.is_rowguidcol = 1) THEN 1 ELSE 0 END AS bit) AS has_rowguidcol,
                (SELECT COUNT(*) FROM sys.columns AS c WHERE c.object_id = t.object_id) AS column_count
            FROM sys.tables AS t
            JOIN sys.schemas AS s ON s.schema_id = t.schema_id
            WHERE t.is_ms_shipped = 0
              AND t.is_external = 0
              AND t.name NOT IN (N'sysdiagrams', N'MSreplication_subscriptions', N'MSsubscription_agents',
                                 N'MSreplication_objects', N'MSsavedforeignkeys', N'MSsavedforeignkeycolumns',
                                 N'MSsavedforeignkeyextendedproperties', N'MSsnapshotdeliveryprogress')
              -- The Sync Engine's progress and conflict tables.
              AND NOT (s.name = N'replicator' AND t.name IN (N'sync_state', N'sync_conflicts'))
            ORDER BY s.name, t.name;
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var tables = new List<TableInfo>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new ColumnMap(reader);
            var temporal = row.Int("temporal_type") ?? 0;
            tables.Add(new TableInfo(
                Schema: row.String("schema_name")!,
                Name: row.String("table_name")!,
                HasPrimaryKey: row.Bool("has_pk"),
                RowCount: Convert.ToInt64(row.Value("row_count") ?? 0L, System.Globalization.CultureInfo.InvariantCulture),
                IsPublished: row.Bool("is_published"),
                IsMemoryOptimized: row.Bool("is_memory_optimized"),
                IsTemporal: temporal == 2,
                IsTemporalHistory: temporal == 1,
                IsFileTable: row.Bool("is_filetable"),
                HasIdentity: row.Bool("has_identity"),
                HasRowGuidColumn: row.Bool("has_rowguidcol"),
                ColumnCount: row.Int("column_count") ?? 0));
        }

        return tables;
    }

    /// <summary>Returns the publications in a database and whether it already has a Log Reader Agent.</summary>
    public async Task<PublishingState> GetPublishingStateAsync(ServerRegistration server, string database, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(server, database);
        await connection.OpenAsync(cancellationToken);

        var publications = new List<PublicationInfo>();
        await using (var command = new SqlCommand(
            """
            DECLARE @publications TABLE (name sysname, description nvarchar(255) NULL, repl_freq int, immediate_sync bit,
                                         allow_push bit, allow_pull bit, article_count int, is_merge bit, is_p2p bit);
            -- options bit 0x1 marks a peer-to-peer publication.
            IF OBJECT_ID(N'dbo.syspublications', N'U') IS NOT NULL
                INSERT INTO @publications
                SELECT p.name, p.description, p.repl_freq, p.immediate_sync, p.allow_push, p.allow_pull,
                       (SELECT COUNT(*) FROM dbo.sysarticles AS a WHERE a.pubid = p.pubid), 0,
                       CAST(p.options & 1 AS bit)
                FROM dbo.syspublications AS p;
            -- Subscriber databases list the merge publications they receive too; keep this server's own.
            IF OBJECT_ID(N'dbo.sysmergepublications', N'U') IS NOT NULL
                INSERT INTO @publications
                SELECT p.name, p.description, 0, 1, p.allow_push, p.allow_pull,
                       (SELECT COUNT(*) FROM dbo.sysmergearticles AS a WHERE a.pubid = p.pubid), 1, 0
                FROM dbo.sysmergepublications AS p
                WHERE UPPER(p.publisher) = UPPER(@@SERVERNAME) AND p.publisher_db = DB_NAME();
            SELECT * FROM @publications ORDER BY name;
            """, connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = new ColumnMap(reader);
                publications.Add(new PublicationInfo(
                    PublisherDatabase: database,
                    Name: row.String("name")!,
                    Description: row.String("description"),
                    Type: row.Bool("is_merge") ? ReplicationType.Merge
                        : row.Bool("is_p2p") ? ReplicationType.PeerToPeer
                        : row.Int("repl_freq") == 1 ? ReplicationType.Snapshot
                        : ReplicationType.Transactional,
                    ImmediateSync: row.Bool("immediate_sync"),
                    AllowPush: row.Bool("allow_push"),
                    AllowPull: row.Bool("allow_pull"),
                    ArticleCount: row.Int("article_count") ?? 0));
            }
        }

        var hasTransactional = publications.Any(p => p.Type is ReplicationType.Transactional or ReplicationType.PeerToPeer);
        bool logReaderExists;
        try
        {
            await using var command = new SqlCommand("EXEC sys.sp_helplogreader_agent;", connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            logReaderExists = await reader.ReadAsync(cancellationToken);
        }
        catch (SqlException)
        {
            // The procedure fails when the database isn't enabled for publishing or the distributor is unreachable.
            logReaderExists = hasTransactional;
        }

        return new PublishingState(logReaderExists || hasTransactional, publications);
    }

    /// <summary>The articles (tables) of a snapshot or transactional publication, with their filters.</summary>
    public async Task<IReadOnlyList<ArticleInfo>> GetArticlesAsync(ServerRegistration server, string database, string publication, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(server, database);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT a.artid, a.name, OBJECT_SCHEMA_NAME(a.objid) AS source_schema, OBJECT_NAME(a.objid) AS source_table,
                   a.dest_owner, a.dest_table, CAST(a.filter_clause AS nvarchar(max)) AS filter_clause,
                   (SELECT COUNT(*) FROM dbo.syssubscriptions AS s WHERE s.artid = a.artid AND s.srvid >= 0) AS subscription_count,
                   (SELECT COUNT(*) FROM sys.columns AS c WHERE c.object_id = a.objid) AS table_columns,
                   CAST(CASE WHEN OBJECTPROPERTY(a.objid, 'IsUserTable') = 0 THEN 0 ELSE 1 END AS int) AS is_table
            FROM dbo.sysarticles AS a
            JOIN dbo.syspublications AS p ON p.pubid = a.pubid
            WHERE p.name = @publication
            ORDER BY source_schema, source_table;

            -- SQL Server replicates a rowversion column with every article, but doesn't list it.
            SELECT a.artid, c.name
            FROM dbo.sysarticles AS a
            JOIN dbo.syspublications AS p ON p.pubid = a.pubid
            JOIN sys.columns AS c ON c.object_id = a.objid
            WHERE p.name = @publication
              AND (c.system_type_id = TYPE_ID('timestamp') OR EXISTS (SELECT 1 FROM dbo.sysarticlecolumns AS ac WHERE ac.artid = a.artid AND ac.colid = c.column_id))
            ORDER BY a.artid, c.column_id;
            """, connection);
        command.Parameters.Add(new SqlParameter("@publication", System.Data.SqlDbType.NVarChar, 128) { Value = publication });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        var rows = new List<(int Id, string Name, string Schema, string Table, string? DestSchema, string? DestTable, string? Filter, int Subscriptions, int TableColumns, bool IsTable)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new ColumnMap(reader);
            rows.Add((row.Int("artid") ?? 0, row.String("name")!, row.String("source_schema") ?? "dbo", row.String("source_table") ?? row.String("name")!,
                row.String("dest_owner"), row.String("dest_table"), row.String("filter_clause"), row.Int("subscription_count") ?? 0, row.Int("table_columns") ?? 0,
                row.Int("is_table") != 0));
        }

        var columns = new Dictionary<int, List<string>>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetInt32(0);
            if (!columns.TryGetValue(id, out var list))
            {
                columns[id] = list = [];
            }

            list.Add(reader.GetString(1));
        }

        return rows.Select(r =>
        {
            var published = columns.GetValueOrDefault(r.Id) ?? [];
            return new ArticleInfo(
                Name: r.Name,
                SourceSchema: r.Schema,
                SourceTable: r.Table,
                DestinationSchema: string.IsNullOrEmpty(r.DestSchema) ? r.Schema : r.DestSchema,
                DestinationTable: string.IsNullOrEmpty(r.DestTable) ? r.Table : r.DestTable,
                RowFilter: string.IsNullOrWhiteSpace(r.Filter) ? null : r.Filter.Trim(),
                Columns: published.Count > 0 && published.Count < r.TableColumns ? published : null,
                SubscriptionCount: r.Subscriptions,
                IsTable: r.IsTable);
        }).ToList();
    }

    /// <summary>The files of a database, so a restored copy can get its own file names.</summary>
    public async Task<IReadOnlyList<DatabaseFile>> GetDatabaseFilesAsync(ServerRegistration server, string database, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(server, "master");
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            "SELECT name, type FROM sys.master_files WHERE database_id = DB_ID(@db) ORDER BY file_id;", connection);
        command.Parameters.Add(new SqlParameter("@db", System.Data.SqlDbType.NVarChar, 128) { Value = database });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var files = new List<DatabaseFile>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var kind = Convert.ToInt32(reader.GetValue(1)) switch
            {
                0 => DatabaseFileKind.Data,
                1 => DatabaseFileKind.Log,
                _ => DatabaseFileKind.Other,
            };
            files.Add(new DatabaseFile(reader.GetString(0), kind));
        }

        return files;
    }

    /// <summary>The server's default backup folder, or null when it can't be read.</summary>
    public async Task<string?> GetDefaultBackupFolderAsync(ServerRegistration server, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(server, "master");
        await connection.OpenAsync(cancellationToken);
        return await TryScalarAsync<string>(connection,
            "SELECT CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(4000));", cancellationToken);
    }

    /// <summary>The distribution databases a distributor hosts and the publishers it serves.</summary>
    public async Task<DistributorDetails> GetDistributorDetailsAsync(ServerRegistration server, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(server, "master");
        await connection.OpenAsync(cancellationToken);
        var serverName = await TryScalarAsync<string>(connection, "SELECT @@SERVERNAME;", cancellationToken) ?? server.Address;

        var databases = new List<string>();
        await using (var command = new SqlCommand("SELECT name FROM sys.databases WHERE is_distributor = 1 ORDER BY name;", connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                databases.Add(reader.GetString(0));
            }
        }

        var publishers = new List<DistributorPublisher>();
        await using (var command = new SqlCommand(
            """
            IF OBJECT_ID(N'msdb.dbo.MSdistpublishers', N'U') IS NOT NULL
                SELECT name, distribution_db, working_directory, active FROM msdb.dbo.MSdistpublishers ORDER BY name;
            """, connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = new ColumnMap(reader);
                publishers.Add(new DistributorPublisher(
                    row.String("name") ?? string.Empty,
                    row.String("distribution_db") ?? string.Empty,
                    row.String("working_directory"),
                    row.Bool("active")));
            }
        }

        return new DistributorDetails(serverName, databases, publishers);
    }

    /// <summary>
    /// Whether <paramref name="password"/> is the distributor's administrative password (the password of its
    /// <c>distributor_admin</c> login), checked without changing anything. Null when the login doesn't exist
    /// or the check isn't allowed (it needs the sysadmin role).
    /// </summary>
    public async Task<bool?> CheckDistributorPasswordAsync(ServerRegistration server, string password, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(server, "master");
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            "SELECT PWDCOMPARE(@password, password_hash) FROM sys.sql_logins WHERE name = N'distributor_admin';", connection);
        command.Parameters.Add(new SqlParameter("@password", System.Data.SqlDbType.NVarChar, 128) { Value = password });
        try
        {
            var value = await command.ExecuteScalarAsync(cancellationToken);
            return value is null or DBNull ? null : Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture) == 1;
        }
        catch (SqlException)
        {
            return null;
        }
    }

    /// <summary>
    /// How the server emails alerts today: whether Database Mail is on, the profile SQL Server Agent
    /// sends with, the operators, and which replication messages already email someone.
    /// </summary>
    public async Task<ServerAlertState> GetServerAlertStateAsync(ServerRegistration server, CancellationToken cancellationToken = default)
    {
        const string sql =
            """
            SET NOCOUNT ON;
            DECLARE @profile nvarchar(256);
            BEGIN TRY
                EXEC master.dbo.xp_instance_regread N'HKEY_LOCAL_MACHINE', N'SOFTWARE\Microsoft\MSSQLServer\SQLServerAgent',
                    N'DatabaseMailProfile', @profile OUTPUT, N'no_output';
            END TRY
            BEGIN CATCH
                SET @profile = NULL;
            END CATCH;
            SELECT CONVERT(int, value_in_use) AS mail_on, NULLIF(@profile, N'') AS agent_profile
            FROM sys.configurations WHERE name = N'Database Mail XPs';
            SELECT name FROM msdb.dbo.sysmail_profile ORDER BY name;
            SELECT name FROM msdb.dbo.sysoperators ORDER BY name;
            SELECT DISTINCT a.message_id
            FROM msdb.dbo.sysalerts AS a
            JOIN msdb.dbo.sysnotifications AS n ON n.alert_id = a.id AND n.notification_method & 1 = 1
            JOIN msdb.dbo.sysoperators AS o ON o.id = n.operator_id AND o.enabled = 1
            WHERE a.enabled = 1 AND a.message_id BETWEEN 14150 AND 20599;
            """;
        await using var connection = connections.Create(server, "master");
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 60 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var mailOn = false;
        string? agentProfile = null;
        if (await reader.ReadAsync(cancellationToken))
        {
            mailOn = !reader.IsDBNull(0) && reader.GetInt32(0) == 1;
            agentProfile = reader.IsDBNull(1) ? null : reader.GetString(1);
        }

        var profiles = await ReadStringsAsync(reader, cancellationToken);
        var operators = await ReadStringsAsync(reader, cancellationToken);
        var messages = new List<int>();
        if (await reader.NextResultAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                messages.Add(reader.GetInt32(0));
            }
        }

        return new ServerAlertState(mailOn, agentProfile, profiles, operators, messages);

        static async Task<IReadOnlyList<string>> ReadStringsAsync(SqlDataReader reader, CancellationToken ct)
        {
            var values = new List<string>();
            if (await reader.NextResultAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    values.Add(reader.GetString(0));
                }
            }

            return values;
        }
    }

    /// <summary>
    /// The definitions of tables the Sync Engine will sync, and the foreign keys among them. Tables
    /// that don't exist are left out.
    /// </summary>
    public async Task<(IReadOnlyList<SyncTableSchema> Tables, IReadOnlyList<TableDependency> Dependencies)> GetSyncSchemaAsync(
        ServerRegistration server, string database, IReadOnlyList<(string Schema, string Table)> tables, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(server, database);
        await connection.OpenAsync(cancellationToken);
        var schemas = await SyncSchemaReader.ReadAsync(connection, tables, cancellationToken: cancellationToken);
        var dependencies = await SyncSchemaReader.ReadDependenciesAsync(connection, tables, cancellationToken: cancellationToken);
        return (schemas, dependencies);
    }

    /// <summary>A database's current Change Tracking version: changes made from now on have a later one. Null when it's off.</summary>
    public async Task<long?> GetChangeTrackingVersionAsync(ServerRegistration server, string database, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(server, database);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT CHANGE_TRACKING_CURRENT_VERSION();", connection);
        return await command.ExecuteScalarAsync(cancellationToken) as long?;
    }

    /// <summary>
    /// The procedures, functions, views, types, sequences and synonyms of a database, and the
    /// indexes, constraints and triggers of the given tables, for the Sync Engine's objects choice.
    /// </summary>
    public async Task<SyncObjectCatalog> GetSyncObjectsAsync(
        ServerRegistration server, string database, IReadOnlyList<(string Schema, string Table)> tables, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(server, database);
        await connection.OpenAsync(cancellationToken);
        return await SyncObjectReader.ReadAsync(connection, tables, cancellationToken);
    }

    /// <summary>Whether a system procedure has a parameter, to use options that only newer versions offer.</summary>
    public async Task<bool> HasProcedureParameterAsync(ServerRegistration server, string procedure, string parameter, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(server, "master");
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            "SELECT COUNT(*) FROM sys.all_parameters WHERE object_id = OBJECT_ID(@procedure) AND name = @parameter;", connection);
        command.Parameters.Add(new SqlParameter("@procedure", System.Data.SqlDbType.NVarChar, 256) { Value = procedure });
        command.Parameters.Add(new SqlParameter("@parameter", System.Data.SqlDbType.NVarChar, 128) { Value = parameter.StartsWith('@') ? parameter : "@" + parameter });
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture) > 0;
    }

    /// <summary>
    /// A peer-to-peer publication as one node sees it: its node ID, conflict settings, and the
    /// nodes it sends changes to. Null when the publication isn't a peer-to-peer publication.
    /// </summary>
    public async Task<PeerTopology?> GetPeerTopologyAsync(ServerRegistration server, string database, string publication, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(server, database);
        await connection.OpenAsync(cancellationToken);
        int nodeId, options;
        await using (var command = new SqlCommand(
            "SELECT originator_id, options FROM dbo.syspublications WHERE name = @publication AND options & 1 = 1;", connection))
        {
            command.Parameters.Add(new SqlParameter("@publication", System.Data.SqlDbType.NVarChar, 128) { Value = publication });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            var row = new ColumnMap(reader);
            nodeId = row.Int("originator_id") ?? 0;
            options = row.Int("options") ?? 0;
        }

        var peers = new List<PeerLink>();
        await using (var command = new SqlCommand(
            """
            SELECT DISTINCT s.srvname, s.dest_db
            FROM dbo.syssubscriptions AS s
            JOIN dbo.sysarticles AS a ON a.artid = s.artid
            JOIN dbo.syspublications AS p ON p.pubid = a.pubid
            WHERE p.name = @publication AND s.srvid >= 0
            ORDER BY s.srvname, s.dest_db;
            """, connection))
        {
            command.Parameters.Add(new SqlParameter("@publication", System.Data.SqlDbType.NVarChar, 128) { Value = publication });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                peers.Add(new PeerLink(reader.GetString(0), reader.GetString(1)));
            }
        }

        // Node IDs must never be reused, so new nodes start above every ID this topology has seen.
        var highest = await TryScalarAsync<int?>(connection,
            "SELECT MAX(originator_id) FROM dbo.MSpeer_originatorid_history;", cancellationToken) ?? nodeId;

        // options: 0x10 = continue after a conflict, 0x100 = the most recent change wins.
        return new PeerTopology(nodeId, (options & 0x10) != 0, (options & 0x100) != 0, peers)
        {
            HighestNodeIdUsed = Math.Max(highest, nodeId),
        };
    }

    /// <summary>The columns of a table, in table order.</summary>
    public async Task<IReadOnlyList<ColumnInfo>> GetColumnsAsync(ServerRegistration server, string database, string schema, string table, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(server, database);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT c.name, TYPE_NAME(c.user_type_id) AS type_name, c.max_length, c.precision, c.scale, c.is_nullable, c.is_identity, c.is_computed,
                   CAST(CASE WHEN c.default_object_id <> 0 THEN 1 ELSE 0 END AS bit) AS has_default,
                   CAST(CASE WHEN EXISTS (SELECT 1 FROM sys.index_columns AS ic JOIN sys.indexes AS i ON i.object_id = ic.object_id AND i.index_id = ic.index_id
                                          WHERE i.is_primary_key = 1 AND ic.object_id = c.object_id AND ic.column_id = c.column_id)
                        THEN 1 ELSE 0 END AS bit) AS is_pk
            FROM sys.columns AS c
            WHERE c.object_id = OBJECT_ID(QUOTENAME(@schema) + N'.' + QUOTENAME(@table))
            ORDER BY c.column_id;
            """, connection);
        command.Parameters.Add(new SqlParameter("@schema", System.Data.SqlDbType.NVarChar, 128) { Value = schema });
        command.Parameters.Add(new SqlParameter("@table", System.Data.SqlDbType.NVarChar, 128) { Value = table });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var list = new List<ColumnInfo>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new ColumnMap(reader);
            list.Add(new ColumnInfo(
                Name: row.String("name")!,
                TypeName: DescribeType(row.String("type_name") ?? "?", row.Int("max_length") ?? 0, row.Int("precision") ?? 0, row.Int("scale") ?? 0),
                IsNullable: row.Bool("is_nullable"),
                IsPrimaryKey: row.Bool("is_pk"),
                IsIdentity: row.Bool("is_identity"),
                IsComputed: row.Bool("is_computed"),
                HasDefault: row.Bool("has_default")));
        }

        return list;
    }

    /// <summary>
    /// Checks a row filter against the table without running it (<c>sp_describe_first_result_set</c>
    /// only compiles the query). Returns SQL Server's error message, or <c>null</c> when it is valid.
    /// </summary>
    public async Task<string?> ValidateRowFilterAsync(ServerRegistration server, string database, string schema, string table, string filter, CancellationToken cancellationToken = default)
    {
        if (FilterRules.ValidateRowFilter(filter) is { } ruleError)
        {
            return ruleError;
        }

        await using var connection = connections.Create(server, database);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("EXEC sys.sp_describe_first_result_set @tsql = @query;", connection);
        var query = $"SELECT 1 AS ok FROM {TSql.QuoteName(schema)}.{TSql.QuoteName(table)} WHERE ({filter.Trim()})";
        command.Parameters.Add(new SqlParameter("@query", System.Data.SqlDbType.NVarChar, -1) { Value = query });
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
            }

            return null;
        }
        catch (SqlException ex)
        {
            return ex.Message;
        }
    }

    private static string DescribeType(string type, int maxLength, int precision, int scale) => type switch
    {
        "nvarchar" or "nchar" => maxLength == -1 ? $"{type}(max)" : $"{type}({maxLength / 2})",
        "varchar" or "char" or "varbinary" or "binary" => maxLength == -1 ? $"{type}(max)" : $"{type}({maxLength})",
        "decimal" or "numeric" => $"{type}({precision},{scale})",
        "datetime2" or "time" or "datetimeoffset" => $"{type}({scale})",
        _ => type,
    };

    /// <summary>All snapshot and transactional publications on the server.</summary>
    public async Task<IReadOnlyList<PublicationInfo>> GetPublicationsAsync(ServerRegistration server, ServerInfo info, CancellationToken cancellationToken = default)
    {
        var result = new List<PublicationInfo>();
        foreach (var database in info.Databases.Where(d => d.HasAnyPublication && d.IsOnline))
        {
            var state = await GetPublishingStateAsync(server, database.Name, cancellationToken);
            result.AddRange(state.Publications);
        }

        return result;
    }

    private static async Task<AgentServiceState> GetAgentStateAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var status = await TryScalarAsync<string>(connection,
            "SELECT TOP (1) status_desc FROM sys.dm_server_services WHERE servicename LIKE N'SQL Server Agent%';", cancellationToken);
        if (status is not null)
        {
            return status.Equals("Running", StringComparison.OrdinalIgnoreCase) ? AgentServiceState.Running : AgentServiceState.Stopped;
        }

        // Without VIEW SERVER STATE, fall back to looking for Agent's own sessions.
        var sessions = await TryScalarAsync<int?>(connection,
            "SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE program_name LIKE N'SQLAgent - %';", cancellationToken);
        return sessions > 0 ? AgentServiceState.Running : AgentServiceState.Unknown;
    }

    private static async Task<bool?> GetReplicationInstalledAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        var value = await TryScalarAsync<int?>(connection,
            """
            DECLARE @installed int;
            EXEC master.dbo.xp_instance_regread N'HKEY_LOCAL_MACHINE', N'SOFTWARE\Microsoft\MSSQLServer\Replication', N'IsInstalled', @installed OUTPUT, N'no_output';
            SELECT @installed;
            """, cancellationToken);
        return value is null ? null : value == 1;
    }

    private static async Task<DistributorInfo> GetDistributorAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            bool installed = false, hasDb = false, isPublisher = false, hasRemote = false;
            string? distributor = null;
            await using (var command = new SqlCommand("EXEC sys.sp_get_distributor;", connection))
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                if (await reader.ReadAsync(cancellationToken))
                {
                    installed = Convert.ToBoolean(reader.GetValue(0));
                    distributor = reader.IsDBNull(1) ? null : reader.GetString(1);
                    hasDb = Convert.ToBoolean(reader.GetValue(2));
                    isPublisher = Convert.ToBoolean(reader.GetValue(3));
                    hasRemote = Convert.ToBoolean(reader.GetValue(4));
                }
            }

            var databases = new List<string>();
            await using (var command = new SqlCommand("SELECT name FROM sys.databases WHERE is_distributor = 1 ORDER BY name;", connection))
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    databases.Add(reader.GetString(0));
                }
            }

            return new DistributorInfo(installed, distributor, hasDb, isPublisher, hasRemote, databases);
        }
        catch (SqlException)
        {
            return DistributorInfo.None;
        }
    }

    private static async Task<IReadOnlyList<DatabaseInfo>> GetDatabasesAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT
                d.name, d.database_id,
                CAST(CASE WHEN d.database_id <= 4 THEN 1 ELSE 0 END AS bit) AS is_system,
                d.state_desc, d.recovery_model_desc, d.is_read_only,
                d.is_published, d.is_merge_published, d.is_subscribed, d.is_distributor,
                CAST(CASE WHEN SUSER_SNAME(d.owner_sid) IS NULL THEN 0 ELSE 1 END AS bit) AS owner_valid,
                d.compatibility_level
            FROM sys.databases AS d
            ORDER BY d.name;
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var list = new List<DatabaseInfo>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new ColumnMap(reader);
            list.Add(new DatabaseInfo(
                Name: row.String("name")!,
                DatabaseId: row.Int("database_id") ?? 0,
                IsSystem: row.Bool("is_system"),
                State: row.String("state_desc") ?? "UNKNOWN",
                RecoveryModel: row.String("recovery_model_desc") ?? string.Empty,
                IsReadOnly: row.Bool("is_read_only"),
                IsPublished: row.Bool("is_published"),
                IsMergePublished: row.Bool("is_merge_published"),
                IsSubscribed: row.Bool("is_subscribed"),
                IsDistributor: row.Bool("is_distributor"),
                OwnerIsValid: row.Bool("owner_valid"),
                CompatibilityLevel: row.Int("compatibility_level") ?? 0));
        }

        return list;
    }

    /// <summary>
    /// The server's details with a closer look at who owns <paramref name="database"/>. The list of databases only
    /// knows the owner master has; after a restore that is whoever restored it, while the dbo user inside still is
    /// the owner from the other server. The Log Reader Agent works as dbo, so that login has to exist here too.
    /// (Two different logins that both exist are fine.)
    /// </summary>
    public async Task<ServerInfo> CheckDatabaseOwnerAsync(ServerRegistration server, ServerInfo info, string database, CancellationToken cancellationToken = default)
    {
        if (info.FindDatabase(database) is not { IsOnline: true, OwnerIsValid: true } known)
        {
            return info;
        }

        await using var connection = connections.Create(server, known.Name);
        await connection.OpenAsync(cancellationToken);
        var orphaned = await TryScalarAsync<int>(connection,
            "SELECT COUNT(*) FROM sys.database_principals WHERE name = N'dbo' AND sid IS NOT NULL AND SUSER_SNAME(sid) IS NULL;", cancellationToken) > 0;
        return !orphaned ? info : info with
        {
            Databases = info.Databases.Select(d => ReferenceEquals(d, known) ? d with { OwnerIsValid = false } : d).ToList(),
        };
    }

    private static async Task<T?> TryScalarAsync<T>(SqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        try
        {
            await using var command = new SqlCommand(sql, connection);
            var value = await command.ExecuteScalarAsync(cancellationToken);
            if (value is null or DBNull)
            {
                return default;
            }

            var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
            return (T)Convert.ChangeType(value, target, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (SqlException)
        {
            return default;
        }
    }
}
