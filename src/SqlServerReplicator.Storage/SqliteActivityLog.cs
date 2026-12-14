using System.Globalization;
using SqlServerReplicator.Core.Abstractions;
using SqlServerReplicator.Core.Models;

namespace SqlServerReplicator.Storage;

public sealed class SqliteActivityLog(AppDatabase database) : IActivityLog
{
    /// <summary>Older entries beyond this count are removed automatically.</summary>
    public const int MaxEntries = 5000;

    public async Task<long> AddAsync(ActivityEntry entry, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO activity (timestamp_utc, title, outcome, servers, details, script)
            VALUES ($ts, $title, $outcome, $servers, $details, $script);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$ts", entry.Timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$title", entry.Title);
        command.Parameters.AddWithValue("$outcome", entry.Outcome.ToString());
        command.Parameters.AddWithValue("$servers", (object?)entry.Servers ?? DBNull.Value);
        command.Parameters.AddWithValue("$details", (object?)entry.Details ?? DBNull.Value);
        command.Parameters.AddWithValue("$script", (object?)entry.Script ?? DBNull.Value);
        var id = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);

        await AppDatabase.ExecuteAsync(connection,
            $"DELETE FROM activity WHERE id NOT IN (SELECT id FROM activity ORDER BY id DESC LIMIT {MaxEntries});",
            cancellationToken);
        return id;
    }

    public async Task<IReadOnlyList<ActivityEntry>> GetRecentAsync(int count = 200, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, timestamp_utc, title, outcome, servers, details, script FROM activity ORDER BY id DESC LIMIT $count;";
        command.Parameters.AddWithValue("$count", count);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var list = new List<ActivityEntry>();
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new ActivityEntry
            {
                Id = reader.GetInt64(0),
                Timestamp = DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture),
                Title = reader.GetString(2),
                Outcome = Enum.TryParse<ActivityOutcome>(reader.GetString(3), out var outcome) ? outcome : ActivityOutcome.Succeeded,
                Servers = reader.IsDBNull(4) ? null : reader.GetString(4),
                Details = reader.IsDBNull(5) ? null : reader.GetString(5),
                Script = reader.IsDBNull(6) ? null : reader.GetString(6),
            });
        }

        return list;
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await AppDatabase.ExecuteAsync(connection, "DELETE FROM activity;", cancellationToken);
    }
}

public sealed class SqliteSettingsStore(AppDatabase database) : ISettingsStore
{
    public async Task<string?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = $key;";
        command.Parameters.AddWithValue("$key", key);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    public async Task SetAsync(string key, string? value, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO settings (key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value;";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", (object?)value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
