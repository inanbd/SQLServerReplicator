namespace SqlServerReplicator.Core.Models;

/// <summary>How the app signs in to a SQL Server instance.</summary>
public enum AuthenticationKind
{
    /// <summary>Windows (integrated) authentication with the current Windows account.</summary>
    Windows,
    /// <summary>SQL Server login and password.</summary>
    SqlLogin,
    /// <summary>Microsoft Entra ID, interactive sign-in (browser / account picker).</summary>
    EntraInteractive,
    /// <summary>Microsoft Entra ID with the signed-in Windows account (domain-joined / hybrid machines).</summary>
    EntraIntegrated,
    /// <summary>Microsoft Entra ID with a user name and password.</summary>
    EntraPassword,
}

/// <summary>Connection encryption setting, mirroring the SqlClient "Encrypt" keyword.</summary>
public enum EncryptionMode
{
    Optional,
    Mandatory,
    Strict,
}

/// <summary>
/// A SQL Server instance the user registered in the app. The password is only held in memory;
/// the storage layer encrypts it before it is written to disk.
/// </summary>
public sealed class ServerRegistration
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Friendly name shown in the UI, e.g. "Sales production".</summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>Network address: <c>host</c>, <c>host\instance</c>, <c>host,port</c> or an Azure FQDN.</summary>
    public string Address { get; set; } = string.Empty;

    public AuthenticationKind Authentication { get; set; } = AuthenticationKind.Windows;
    public string? UserName { get; set; }
    public string? Password { get; set; }
    public EncryptionMode Encryption { get; set; } = EncryptionMode.Mandatory;
    public bool TrustServerCertificate { get; set; }

    /// <summary>Optional group used to organize servers (e.g. "Production", "Branch offices").</summary>
    public string? Group { get; set; }
    public string? Notes { get; set; }

    // Facts cached from the last successful connection, so lists render without connecting.
    /// <summary>The name SQL Server knows itself by (<c>@@SERVERNAME</c>); replication must use this name.</summary>
    public string? ReplicationName { get; set; }
    public string? VersionText { get; set; }
    public string? EditionText { get; set; }
    public DateTimeOffset? LastConnectedUtc { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;

    public string EffectiveName => string.IsNullOrWhiteSpace(DisplayName) ? Address : DisplayName;

    public bool RequiresPassword =>
        Authentication is AuthenticationKind.SqlLogin or AuthenticationKind.EntraPassword;

    public bool UsesUserName =>
        Authentication is AuthenticationKind.SqlLogin or AuthenticationKind.EntraPassword or AuthenticationKind.EntraInteractive;

    public ServerRegistration Clone() => (ServerRegistration)MemberwiseClone();

    public override string ToString() => EffectiveName;
}
