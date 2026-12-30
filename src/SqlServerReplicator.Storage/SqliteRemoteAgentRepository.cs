using System.Text.Json;
using SqlServerReplicator.Core.Abstractions;
using SqlServerReplicator.Core.Sync;

namespace SqlServerReplicator.Storage;

/// <summary>
/// The Sync Agents on other servers this app manages. Their keys and passwords are encrypted. An agent whose secrets this
/// Windows account can't decrypt is loaded without them (an empty key), so the app still starts and the agent can be removed.
/// </summary>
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
                Key = TryUnprotect(reader.GetString(1)) ?? string.Empty,
                Password = reader.IsDBNull(2) ? null : TryUnprotect(reader.GetString(2)),
            });
        }

        return list.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private string? TryUnprotect(string text)
    {
        try
        {
            return protector.Unprotect(text);
        }
        catch (Exception)
        {
            // Encrypted by another Windows user or machine, or before an administrator reset the password.
            return null;
        }
    }

    /// <summary>Saves an agent. Without a key, the secrets already stored are kept: they couldn't be read, and may be readable again later.</summary>
    public async Task SaveAsync(RemoteAgentRegistration agent, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = agent.Key.Length == 0
            ? """
              INSERT INTO remote_agents (id, json, protected_key, protected_password) VALUES ($id, $json, $key, $password)
              ON CONFLICT (id) DO UPDATE SET json = excluded.json;
              """
            : """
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
