using System.Text.Json;
using System.Text.Json.Serialization;
using SqlServerReplicator.Core.Backup;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;

namespace SqlServerReplicator.Sync.Agent;

/// <summary>
/// How the app and the Sync Agent talk: over a local named pipe, one request per connection, each
/// message one line of JSON. The pipe only accepts the computer's administrators, the account the
/// agent runs as and the user who installed it, and never accepts clients from the network.
/// </summary>
public static class AgentProtocol
{
    /// <summary>Bumped when a request or reply changes in a way an older app or agent can't read.</summary>
    public const int Version = 1;

    public const string PipeName = "SQLServerReplicator.Agent.v1";

    /// <summary>The Windows service's name, for sc.exe and the Services console.</summary>
    public const string ServiceName = "SQLServerReplicatorAgent";

    public const string ServiceDisplayName = "SQL Server Replicator Agent";

    /// <summary>Requests and replies larger than this are refused, so a broken client can't exhaust memory.</summary>
    public const int MaxMessageLength = 16 * 1024 * 1024;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static class Operations
    {
        public const string Hello = "hello";
        public const string Status = "status";
        public const string SaveGroup = "save-group";
        public const string DeleteGroup = "delete-group";
        public const string SyncNow = "sync-now";
        public const string Reinitialize = "reinitialize";
        public const string SetPaused = "set-paused";
        public const string History = "history";
        public const string UpdateServer = "update-server";
        public const string SaveBackupPlan = "save-backup-plan";
        public const string DeleteBackupPlan = "delete-backup-plan";
        public const string SetBackupPaused = "set-backup-paused";
        public const string BackUpNow = "back-up-now";
        public const string BackupDetails = "backup-details";
    }
}

public sealed record AgentRequest(string Operation, JsonElement? Payload = null);

public sealed record AgentResponse(bool Ok, string? Error = null, JsonElement? Payload = null);

/// <summary>Who and what the agent is.</summary>
public sealed record AgentInfo
{
    public required string Version { get; init; }
    public int ProtocolVersion { get; init; } = AgentProtocol.Version;
    public required string MachineName { get; init; }

    /// <summary>The Windows account the agent runs as; Windows sign-ins to SQL Server use it.</summary>
    public required string Account { get; init; }
    public required DateTimeOffset StartedUtc { get; init; }

    /// <summary>
    /// Where the agent takes its settings from when it's managed from another computer, e.g.
    /// "ReplicatorControl on SQL01"; null when the app on this computer manages it.
    /// </summary>
    public string? ManagedBy { get; init; }
}

/// <summary>A server the agent connects to, without its password.</summary>
public sealed record AgentServer(Guid Id, string DisplayName, string Address, AuthenticationKind Authentication, string? UserName);

/// <summary>Where one destination of a group stands.</summary>
public sealed record AgentMemberStatus
{
    public required Guid MemberId { get; init; }
    public SyncMemberState State { get; init; }
    public bool IsRunning { get; init; }

    /// <summary>What a run in progress is doing, e.g. "Copying dbo.Orders (2 of 5)".</summary>
    public string? Activity { get; init; }
    public DateTimeOffset? LastRunUtc { get; init; }
    public DateTimeOffset? LastSuccessUtc { get; init; }

    /// <summary>The last run's error; null once a run succeeds.</summary>
    public string? LastError { get; init; }
    public int ConsecutiveFailures { get; init; }
    public DateTimeOffset? NextRunUtc { get; init; }
    public long RowsToMember { get; init; }
    public long RowsToSource { get; init; }
    public long Conflicts { get; init; }

    /// <summary>Where the destination's copied procedures, views and other objects stand; null when the group copies none.</summary>
    public SyncObjectStatus? Objects { get; init; }
}

public sealed record AgentGroupStatus(SyncGroup Group, IReadOnlyList<AgentMemberStatus> Members);

public sealed record AgentStatus(AgentInfo Agent, IReadOnlyList<AgentGroupStatus> Groups, IReadOnlyList<AgentServer> Servers)
{
    /// <summary>The backup plans; null from an agent that doesn't make backups, or that is asked through a control database.</summary>
    public IReadOnlyList<BackupPlanStatus>? Backups { get; init; }
}

/// <summary>
/// Creates or replaces a group. The servers it uses travel with it, passwords included, because the
/// agent keeps its own copy (it runs as another Windows account and can't read the app's).
/// A server without a password keeps the one the agent already has.
/// </summary>
/// <param name="EditedFrom">The group as it was when the edit started, so what changed since is kept; null replaces the group as a whole.</param>
public sealed record SaveGroupRequest(SyncGroup Group, IReadOnlyList<ServerRegistration> Servers, SyncGroup? EditedFrom = null);

public sealed record GroupRequest(Guid GroupId);

public sealed record SyncNowRequest(Guid GroupId, Guid? MemberId = null);

public sealed record ReinitializeRequest(Guid GroupId, Guid MemberId, bool RecreateTables);

public sealed record SetPausedRequest(Guid GroupId, bool Paused);

public sealed record HistoryRequest(Guid GroupId, Guid? MemberId = null, int Count = 50);

/// <summary>Creates or replaces a backup plan. As with sync groups, the servers it uses travel with it.</summary>
/// <param name="StartNow">Databases that are new in the plan get their first backup at once, not at the plan's next time.</param>
public sealed record SaveBackupPlanRequest(BackupPlan Plan, IReadOnlyList<ServerRegistration> Servers, bool StartNow);

public sealed record BackupPlanRequest(Guid PlanId);

public sealed record SetBackupPausedRequest(Guid PlanId, bool Paused);

/// <param name="TargetId">One database; null for all of the plan's.</param>
/// <param name="Full">Make a full backup even if a differential one would do.</param>
public sealed record BackUpNowRequest(Guid PlanId, Guid? TargetId, bool Full);

public sealed record BackupDetailsRequest(Guid PlanId, Guid TargetId, int Runs = 50);
