namespace SqlServerReplicator.Core.Capabilities;

/// <summary>Whether a server can take a role, and if not, why in plain language.</summary>
public sealed record Capability(bool IsSupported, string? Reason = null, bool AvailableWithSyncEngine = false)
{
    public static Capability Yes { get; } = new(true);
    public static Capability No(string reason, bool syncEngine = false) => new(false, reason, syncEngine);
}
