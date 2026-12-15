using Microsoft.Data.SqlClient;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;

namespace SqlServerReplicator.SqlServer;

/// <summary>A change that lost a two-way sync conflict, as the source's conflict log keeps it.</summary>
public sealed record SyncConflict(
    long Id,
    Guid MemberId,
    string Table,

    /// <summary>The row's primary key as JSON, e.g. <c>{"OrderId":42}</c>.</summary>
    string RowKey,

    /// <summary>True when the source's change won; false when the destination's did.</summary>
    bool SourceWon,

    /// <summary>True when the losing change deleted the row.</summary>
    bool LosingDelete,

    /// <summary>The losing version of the row as JSON; null for a delete.</summary>
    string? LosingValues,
    DateTime DetectedUtc);

/// <summary>Reads and clears the conflict log a two-way sync group keeps in its source database.</summary>
public sealed class SyncConflictReader(ISqlConnectionFactory connections)
{
    /// <summary>The newest conflicts of a group, at most <paramref name="max"/>.</summary>
    public async Task<IReadOnlyList<SyncConflict>> ReadAsync(
        ServerRegistration server, string database, Guid groupId, int max = 1000, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(server, database);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            $"""
            IF OBJECT_ID(N'{SyncSql.ConflictTable}', N'U') IS NOT NULL
                SELECT TOP (@max) id, member_id, table_name, row_key, winner, losing_operation, losing_values, detected_utc
                FROM {SyncSql.ConflictTable}
                WHERE group_id = @group
                ORDER BY id DESC;
            """, connection);
        command.Parameters.Add(new SqlParameter("@max", System.Data.SqlDbType.Int) { Value = max });
        command.Parameters.Add(new SqlParameter("@group", System.Data.SqlDbType.UniqueIdentifier) { Value = groupId });
        var list = new List<SyncConflict>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new SyncConflict(
                reader.GetInt64(0),
                reader.GetGuid(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4) == "S",
                reader.GetString(5) == "D",
                reader.IsDBNull(6) ? null : reader.GetString(6),
                DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc)));
        }

        return list;
    }

    /// <summary>Removes conflicts from the log: the given ones, or all of the group's when <paramref name="ids"/> is null.</summary>
    public async Task<int> DismissAsync(
        ServerRegistration server, string database, Guid groupId, IReadOnlyCollection<long>? ids, CancellationToken cancellationToken = default)
    {
        await using var connection = connections.Create(server, database);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand { Connection = connection };
        command.Parameters.Add(new SqlParameter("@group", System.Data.SqlDbType.UniqueIdentifier) { Value = groupId });
        if (ids is null)
        {
            command.CommandText = $"IF OBJECT_ID(N'{SyncSql.ConflictTable}', N'U') IS NOT NULL DELETE {SyncSql.ConflictTable} WHERE group_id = @group;";
        }
        else
        {
            if (ids.Count == 0)
            {
                return 0;
            }

            // The ids are numbers formatted here, so listing them is safe; STRING_SPLIT would need compatibility level 130.
            command.CommandText =
                $"""
                IF OBJECT_ID(N'{SyncSql.ConflictTable}', N'U') IS NOT NULL
                    DELETE {SyncSql.ConflictTable}
                    WHERE group_id = @group AND id IN ({string.Join(", ", ids.Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)))});
                """;
        }

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
