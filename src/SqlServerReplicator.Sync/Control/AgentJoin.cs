using System.Text.Json;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.Sync.Control;

/// <summary>
/// What an agent on another server needs to join its control database: where the database is, how
/// to sign in to it, which agent it is, and its key. The app writes it into the agent's setup
/// package (join.json); the installer hands it to the agent, which keeps it encrypted for its own
/// account and deletes the file. It holds secrets: anyone with the file can act as the agent.
/// </summary>
public sealed record AgentJoin
{
    public const string FileName = "join.json";
    public const int CurrentFormat = 1;

    public int Format { get; init; } = CurrentFormat;
    public required Guid AgentId { get; init; }
    public required string Name { get; init; }
    public required string Address { get; init; }
    public required string Database { get; init; }
    public AuthenticationKind Authentication { get; init; } = AuthenticationKind.Windows;
    public string? UserName { get; init; }
    public string? Password { get; init; }
    public EncryptionMode Encryption { get; init; } = EncryptionMode.Mandatory;
    public bool TrustServerCertificate { get; init; }

    /// <summary>The agent's key (<see cref="AgentKey"/>), base64.</summary>
    public required string Key { get; init; }

    /// <summary>Why the file can't be used; null when it can.</summary>
    public string? Problem
    {
        get
        {
            if (Format != CurrentFormat)
            {
                return "The join file was made by another version of the app. Save the agent package again with this version.";
            }

            if (AgentId == Guid.Empty || string.IsNullOrWhiteSpace(Address) || string.IsNullOrWhiteSpace(Database))
            {
                return "The join file is incomplete.";
            }

            if (Authentication is not (AuthenticationKind.Windows or AuthenticationKind.SqlLogin or AuthenticationKind.EntraPassword or AuthenticationKind.EntraIntegrated))
            {
                return "The agent can't sign in to the control database that way. Use Windows, a SQL login or a Microsoft Entra password.";
            }

            if (Authentication is AuthenticationKind.SqlLogin or AuthenticationKind.EntraPassword && string.IsNullOrEmpty(Password))
            {
                return "The join file has no password for the control database.";
            }

            try
            {
                _ = AgentKey.FromBase64(Key);
            }
            catch (ControlSecurityException)
            {
                return "The join file's agent key isn't valid.";
            }

            return null;
        }
    }

    public ServerRegistration ToServer() => new()
    {
        Id = AgentId,
        DisplayName = Address,
        Address = Address,
        Authentication = Authentication,
        UserName = UserName,
        Password = Password,
        Encryption = Encryption,
        TrustServerCertificate = TrustServerCertificate,
    };

    public string ToJson() => JsonSerializer.Serialize(this, new JsonSerializerOptions(AgentProtocol.Json) { WriteIndented = true });

    public static AgentJoin Parse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<AgentJoin>(json, AgentProtocol.Json) ?? throw new InvalidDataException("The join file is empty.");
        }
        catch (JsonException)
        {
            // Not quoted: the file holds secrets.
            throw new InvalidDataException("The join file can't be read. Save the agent package again.");
        }
    }
}
