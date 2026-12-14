using System.Globalization;
using Microsoft.Data.Sqlite;
using SqlServerReplicator.Core.Abstractions;
using SqlServerReplicator.Core.Models;

namespace SqlServerReplicator.Storage;

public sealed class SqliteServerRepository(AppDatabase database, ICredentialProtector protector) : IServerRepository
{
    public async Task<IReadOnlyList<ServerRegistration>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM servers ORDER BY COALESCE(group_name, ''), display_name COLLATE NOCASE;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var list = new List<ServerRegistration>();
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(Read(reader));
        }

        return list;
    }

    public async Task<ServerRegistration?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM servers WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    public async Task SaveAsync(ServerRegistration server, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO servers (id, display_name, address, authentication, user_name, protected_password, encryption,
                                 trust_server_certificate, group_name, notes, replication_name, version_text, edition_text,
                                 last_connected_utc, created_utc)
            VALUES ($id, $display_name, $address, $authentication, $user_name, $protected_password, $encryption,
                    $trust, $group_name, $notes, $replication_name, $version_text, $edition_text, $last_connected, $created)
            ON CONFLICT(id) DO UPDATE SET
                display_name = excluded.display_name,
                address = excluded.address,
                authentication = excluded.authentication,
                user_name = excluded.user_name,
                protected_password = excluded.protected_password,
                encryption = excluded.encryption,
                trust_server_certificate = excluded.trust_server_certificate,
                group_name = excluded.group_name,
                notes = excluded.notes,
                replication_name = excluded.replication_name,
                version_text = excluded.version_text,
                edition_text = excluded.edition_text,
                last_connected_utc = excluded.last_connected_utc;
            """;
        var p = command.Parameters;
        p.AddWithValue("$id", server.Id.ToString());
        p.AddWithValue("$display_name", server.DisplayName);
        p.AddWithValue("$address", server.Address);
        p.AddWithValue("$authentication", server.Authentication.ToString());
        p.AddWithValue("$user_name", (object?)server.UserName ?? DBNull.Value);
        p.AddWithValue("$protected_password",
            string.IsNullOrEmpty(server.Password) ? DBNull.Value : protector.Protect(server.Password));
        p.AddWithValue("$encryption", server.Encryption.ToString());
        p.AddWithValue("$trust", server.TrustServerCertificate ? 1 : 0);
        p.AddWithValue("$group_name", (object?)Blank(server.Group) ?? DBNull.Value);
        p.AddWithValue("$notes", (object?)Blank(server.Notes) ?? DBNull.Value);
        p.AddWithValue("$replication_name", (object?)server.ReplicationName ?? DBNull.Value);
        p.AddWithValue("$version_text", (object?)server.VersionText ?? DBNull.Value);
        p.AddWithValue("$edition_text", (object?)server.EditionText ?? DBNull.Value);
        p.AddWithValue("$last_connected", server.LastConnectedUtc?.ToString("O", CultureInfo.InvariantCulture) ?? (object)DBNull.Value);
        p.AddWithValue("$created", server.CreatedUtc.ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM servers WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private ServerRegistration Read(SqliteDataReader r)
    {
        string? Text(string column) => r.IsDBNull(r.GetOrdinal(column)) ? null : r.GetString(r.GetOrdinal(column));

        var protectedPassword = Text("protected_password");
        string? password = null;
        if (protectedPassword is not null)
        {
            try
            {
                password = protector.Unprotect(protectedPassword);
            }
            catch (Exception)
            {
                // Encrypted by another Windows user or machine: the user re-enters it when editing the server.
                password = null;
            }
        }

        return new ServerRegistration
        {
            Id = Guid.Parse(Text("id")!),
            DisplayName = Text("display_name") ?? string.Empty,
            Address = Text("address") ?? string.Empty,
            Authentication = Enum.TryParse<AuthenticationKind>(Text("authentication"), out var auth) ? auth : AuthenticationKind.Windows,
            UserName = Text("user_name"),
            Password = password,
            Encryption = Enum.TryParse<EncryptionMode>(Text("encryption"), out var enc) ? enc : EncryptionMode.Mandatory,
            TrustServerCertificate = r.GetInt64(r.GetOrdinal("trust_server_certificate")) != 0,
            Group = Text("group_name"),
            Notes = Text("notes"),
            ReplicationName = Text("replication_name"),
            VersionText = Text("version_text"),
            EditionText = Text("edition_text"),
            LastConnectedUtc = Text("last_connected_utc") is { } last ? DateTimeOffset.Parse(last, CultureInfo.InvariantCulture) : null,
            CreatedUtc = DateTimeOffset.Parse(Text("created_utc")!, CultureInfo.InvariantCulture),
        };
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
