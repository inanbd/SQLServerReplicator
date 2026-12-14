using Microsoft.Data.SqlClient;
using SqlServerReplicator.Core.Models;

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
                CAST(OBJECTPROPERTY(t.object_id, 'TableHasIdentity') AS bit) AS has_identity
            FROM sys.tables AS t
            JOIN sys.schemas AS s ON s.schema_id = t.schema_id
            WHERE t.is_ms_shipped = 0
              AND t.is_external = 0
              AND t.name NOT IN (N'sysdiagrams', N'MSreplication_subscriptions', N'MSsubscription_agents',
                                 N'MSreplication_objects', N'MSsavedforeignkeys', N'MSsavedforeignkeycolumns',
                                 N'MSsavedforeignkeyextendedproperties', N'MSsnapshotdeliveryprogress')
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
                HasIdentity: row.Bool("has_identity")));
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
            IF OBJECT_ID(N'dbo.syspublications', N'U') IS NOT NULL
                SELECT p.name, p.description, p.repl_freq, p.immediate_sync, p.allow_push, p.allow_pull,
                       (SELECT COUNT(*) FROM dbo.sysarticles AS a WHERE a.pubid = p.pubid) AS article_count
                FROM dbo.syspublications AS p
                ORDER BY p.name;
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
                    Type: row.Int("repl_freq") == 1 ? ReplicationType.Snapshot : ReplicationType.Transactional,
                    ImmediateSync: row.Bool("immediate_sync"),
                    AllowPush: row.Bool("allow_push"),
                    AllowPull: row.Bool("allow_pull"),
                    ArticleCount: row.Int("article_count") ?? 0));
            }
        }

        var hasTransactional = publications.Any(p => p.Type == ReplicationType.Transactional);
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

    /// <summary>All snapshot and transactional publications on the server.</summary>
    public async Task<IReadOnlyList<PublicationInfo>> GetPublicationsAsync(ServerRegistration server, ServerInfo info, CancellationToken cancellationToken = default)
    {
        var result = new List<PublicationInfo>();
        foreach (var database in info.Databases.Where(d => d.IsPublished && d.IsOnline))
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
