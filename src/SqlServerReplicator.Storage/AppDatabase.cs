using Microsoft.Data.Sqlite;

namespace SqlServerReplicator.Storage;

/// <summary>
/// The app's local SQLite database (registered servers, remote Sync Agents, activity history, settings).
/// Stored per Windows user in %LOCALAPPDATA%\SQLServerReplicator.
/// </summary>
public sealed class AppDatabase
{
    private const int CurrentSchemaVersion = 2;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;

    public AppDatabase(string databasePath)
    {
        DatabasePath = databasePath;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
        }.ToString();
    }

    public string DatabasePath { get; }

    /// <summary>
    /// The app's folder in %LOCALAPPDATA%. The installer must not use it for the app's files: Setup.exe
    /// installs into %LOCALAPPDATA%\&lt;package id&gt; and uninstalling deletes that folder.
    /// </summary>
    public const string FolderName = "SQLServerReplicator";

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), FolderName, "replicator.db");

    public async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken = default)
    {
        await EnsureCreatedAsync(cancellationToken);
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private async Task EnsureCreatedAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return;
        }

        await _initLock.WaitAsync(cancellationToken);
        try
        {
            if (_initialized)
            {
                return;
            }

            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);

            var version = Convert.ToInt32(await ScalarAsync(connection, "PRAGMA user_version;", cancellationToken));
            if (version > CurrentSchemaVersion)
            {
                throw new InvalidOperationException(
                    $"The settings database at '{DatabasePath}' was created by a newer version of the app. Update the app to open it.");
            }

            if (version < 1)
            {
                await ExecuteAsync(connection,
                    """
                    PRAGMA journal_mode = WAL;
                    CREATE TABLE IF NOT EXISTS servers (
                        id TEXT PRIMARY KEY,
                        display_name TEXT NOT NULL,
                        address TEXT NOT NULL,
                        authentication TEXT NOT NULL,
                        user_name TEXT NULL,
                        protected_password TEXT NULL,
                        encryption TEXT NOT NULL,
                        trust_server_certificate INTEGER NOT NULL,
                        group_name TEXT NULL,
                        notes TEXT NULL,
                        replication_name TEXT NULL,
                        version_text TEXT NULL,
                        edition_text TEXT NULL,
                        last_connected_utc TEXT NULL,
                        created_utc TEXT NOT NULL
                    );
                    CREATE TABLE IF NOT EXISTS activity (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        timestamp_utc TEXT NOT NULL,
                        title TEXT NOT NULL,
                        outcome TEXT NOT NULL,
                        servers TEXT NULL,
                        details TEXT NULL,
                        script TEXT NULL
                    );
                    CREATE INDEX IF NOT EXISTS ix_activity_timestamp ON activity (timestamp_utc DESC);
                    CREATE TABLE IF NOT EXISTS settings (
                        key TEXT PRIMARY KEY,
                        value TEXT NULL
                    );
                    PRAGMA user_version = 1;
                    """, cancellationToken);
            }

            if (version < 2)
            {
                // Sync Agents on other servers, managed through a control database.
                await ExecuteAsync(connection,
                    """
                    CREATE TABLE IF NOT EXISTS remote_agents (
                        id TEXT PRIMARY KEY,
                        json TEXT NOT NULL,
                        protected_key TEXT NOT NULL,
                        protected_password TEXT NULL
                    );
                    PRAGMA user_version = 2;
                    """, cancellationToken);
            }

            // Future schema changes: add "if (version < 3) { ... PRAGMA user_version = 3; }" here.
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    internal static async Task ExecuteAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<object?> ScalarAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(cancellationToken);
    }
}
