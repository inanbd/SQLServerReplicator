using SqlServerReplicator.Core.Abstractions;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Sync.Control;

namespace SqlServerReplicator.Agent;

/// <summary>
/// How an agent that is managed from another computer reaches its control database. Kept in the
/// agent's settings file; the password and the agent's key are encrypted for the agent's account.
/// </summary>
public sealed record ControlSettings
{
    public required Guid AgentId { get; init; }
    public required string Name { get; init; }
    public required string Address { get; init; }
    public required string Database { get; init; }
    public AuthenticationKind Authentication { get; init; } = AuthenticationKind.Windows;
    public string? UserName { get; init; }
    public string? ProtectedPassword { get; init; }
    public EncryptionMode Encryption { get; init; } = EncryptionMode.Mandatory;
    public bool TrustServerCertificate { get; init; }
    public required string ProtectedKey { get; init; }

    /// <summary>"ReplicatorControl on SQL01", for messages.</summary>
    public string Description => $"{Database} on {Address}";

    public static ControlSettings FromJoin(AgentJoin join, ICredentialProtector protector) => new()
    {
        AgentId = join.AgentId,
        Name = join.Name,
        Address = join.Address,
        Database = join.Database,
        Authentication = join.Authentication,
        UserName = join.UserName,
        ProtectedPassword = string.IsNullOrEmpty(join.Password) ? null : protector.Protect(join.Password),
        Encryption = join.Encryption,
        TrustServerCertificate = join.TrustServerCertificate,
        ProtectedKey = protector.Protect(join.Key),
    };

    public ServerRegistration OpenServer(ICredentialProtector protector) => new()
    {
        Id = AgentId,
        DisplayName = Address,
        Address = Address,
        Authentication = Authentication,
        UserName = UserName,
        Password = ProtectedPassword is null ? null : protector.Unprotect(ProtectedPassword),
        Encryption = Encryption,
        TrustServerCertificate = TrustServerCertificate,
    };

    public AgentKey OpenKey(ICredentialProtector protector) => AgentKey.FromBase64(protector.Unprotect(ProtectedKey));
}
