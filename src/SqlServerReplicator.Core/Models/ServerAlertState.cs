namespace SqlServerReplicator.Core.Models;

/// <summary>How a server emails replication alerts today, read before setting them up.</summary>
public sealed record ServerAlertState(
    bool DatabaseMailEnabled,
    string? AgentMailProfile,
    IReadOnlyList<string> MailProfiles,
    IReadOnlyList<string> Operators,
    IReadOnlyList<int> EmailedReplicationMessages)
{
    public static ServerAlertState Unknown { get; } = new(false, null, [], [], []);

    /// <summary>SQL Server Agent already sends mail through a Database Mail profile that still exists.</summary>
    public bool AgentSendsMail =>
        AgentMailProfile is { } profile && MailProfiles.Contains(profile, StringComparer.OrdinalIgnoreCase);
}
