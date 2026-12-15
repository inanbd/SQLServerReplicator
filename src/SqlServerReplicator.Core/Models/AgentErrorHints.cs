namespace SqlServerReplicator.Core.Models;

/// <summary>Puts a plain explanation, and what to do, in front of replication agent messages that are hard to act on.</summary>
public static class AgentErrorHints
{
    public const string SnapshotFolderDenied =
        "A replication agent was refused access to the snapshot folder. Replication agents use it as the account SQL Server Agent runs as, " +
        "which needs permission to change the folder (and, for pull subscriptions, to read it over the network). " +
        "On the Servers page, select the distributor and choose \"Check snapshot folder\".";

    /// <summary>The message with an explanation in front when one is known; otherwise the message as it is.</summary>
    public static string? Explain(string? message)
    {
        if (string.IsNullOrWhiteSpace(message) || message.StartsWith(SnapshotFolderDenied, StringComparison.Ordinal))
        {
            return message;
        }

        // .NET's wording, from the Snapshot and Distribution Agents: "Access to the path 'C:\...\ReplData\unc\...' is denied."
        if (message.Contains("Access to the path", StringComparison.OrdinalIgnoreCase) && message.Contains("is denied", StringComparison.OrdinalIgnoreCase))
        {
            return $"{SnapshotFolderDenied}\n\nDetails: {message}";
        }

        return message;
    }
}
