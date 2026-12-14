namespace SqlServerReplicator.Core.Alerts;

/// <summary>How the app tells this person about replication problems.</summary>
public sealed record AlertPreferences
{
    /// <summary>Windows notifications from the notification area while the app runs.</summary>
    public bool DesktopNotifications { get; init; } = true;

    public bool IncludeWarnings { get; init; }
    public bool IncludeRecoveries { get; init; } = true;

    /// <summary>Closing the window hides it; the app keeps watching from the notification area.</summary>
    public bool KeepRunningInBackground { get; init; }

    public bool SendEmail { get; init; }
    public EmailSettings Email { get; init; } = new();

    public AlertOptions ToOptions() => new() { IncludeWarnings = IncludeWarnings, IncludeRecoveries = IncludeRecoveries };
}
