namespace SqlServerReplicator.Core.Sync;

/// <summary>
/// A Sync Agent on another server that this app manages through a control database. The app keeps
/// the agent's key (to sign its settings) and the sign-in made for it (to save its package again).
/// Both are secrets: the app's store encrypts them.
/// </summary>
public sealed record RemoteAgentRegistration
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Name { get; init; }

    /// <summary>The registered server that holds the control database.</summary>
    public required Guid ControlServerId { get; init; }
    public required string ControlDatabase { get; init; }

    /// <summary>The address the agent uses to reach the control server; null when it's the address the app uses.</summary>
    public string? AgentAddress { get; init; }

    public ControlSignIn SignIn { get; init; }

    /// <summary>The Windows account, SQL login or contained user the agent signs in as.</summary>
    public string Principal { get; init; } = string.Empty;

    /// <summary>The password made for a SQL login or contained user; null for a Windows account.</summary>
    public string? Password { get; init; }

    /// <summary>The agent's key (32 bytes, base64); empty when this Windows account can't decrypt the stored one.</summary>
    public required string Key { get; init; }

    /// <summary>The agent emails its own alerts, with this app's email settings.</summary>
    public bool EmailAlerts { get; init; }

    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
}
