using System.Text.Json;
using SqlServerReplicator.Core.Abstractions;
using SqlServerReplicator.Core.Sync;

namespace SqlServerReplicator.Storage;

/// <summary>The Sync Agents on other servers this app manages. Their keys and passwords are encrypted.</summary>
public sealed class SqliteRemoteAgentRepository(AppDatabase database, ICredentialProtector protector)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<RemoteAgentRegistration>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT json, protected_key, protected_password FROM remote_agents;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var list = new List<RemoteAgentRegistration>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var agent = JsonSerializer.Deserialize<RemoteAgentRegistration>(reader.GetString(0), Json)!;
            list.Add(agent with
            {
                Key = protector.Unprotect(reader.GetString(1)),
                Password = reader.IsDBNull(2) ? null : protector.Unprotect(reader.GetString(2)),
            });
        }

        return list.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public async Task SaveAsync(RemoteAgentRegistration agent, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO remote_agents (id, json, protected_key, protected_password) VALUES ($id, $json, $key, $password)
            ON CONFLICT (id) DO UPDATE SET json = excluded.json, protected_key = excluded.protected_key, protected_password = excluded.protected_password;
            """;
        command.Parameters.AddWithValue("$id", agent.Id.ToString());
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(agent with { Key = string.Empty, Password = null }, Json));
        command.Parameters.AddWithValue("$key", protector.Protect(agent.Key));
        command.Parameters.AddWithValue("$password", string.IsNullOrEmpty(agent.Password) ? DBNull.Value : protector.Protect(agent.Password));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM remote_agents WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
