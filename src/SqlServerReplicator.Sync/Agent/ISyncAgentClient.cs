using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;

namespace SqlServerReplicator.Sync.Agent;

/// <summary>
/// What the app can ask of a Sync Agent, wherever it runs: on this computer (over the local pipe)
/// or on another server (through the control database). Failures are
/// <see cref="AgentUnavailableException"/> (the agent can't be reached) or
/// <see cref="AgentRequestException"/> (it was reached and the request was refused).
/// </summary>
public interface ISyncAgentClient
{
    Task<AgentStatus> GetStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates or replaces a group and starts syncing it. An edit passes the group it started from as
    /// <paramref name="editedFrom"/>: what others changed since is kept, and the edit is refused when both changed the same thing.
    /// Returns the group as saved.
    /// </summary>
    Task<SyncGroup> SaveGroupAsync(
        SyncGroup group, IEnumerable<ServerRegistration> servers, CancellationToken cancellationToken = default, SyncGroup? editedFrom = null);

    /// <summary>Stops syncing a group and forgets it. The databases are left as they are.</summary>
    Task DeleteGroupAsync(Guid groupId, CancellationToken cancellationToken = default);

    /// <summary>Runs a group's destinations (or one of them) now instead of waiting for the next run.</summary>
    Task SyncNowAsync(Guid groupId, Guid? memberId = null, CancellationToken cancellationToken = default);

    /// <summary>Copies all the data to a destination again on its next run.</summary>
    Task ReinitializeAsync(Guid groupId, Guid memberId, bool recreateTables, CancellationToken cancellationToken = default);

    Task SetPausedAsync(Guid groupId, bool paused, CancellationToken cancellationToken = default);

    /// <summary>The latest runs that copied data, moved changes or failed, newest first.</summary>
    Task<IReadOnlyList<SyncRunResult>> GetHistoryAsync(Guid groupId, Guid? memberId = null, int count = 50, CancellationToken cancellationToken = default);

    /// <summary>Updates the sign-in details of a server the agent uses (after the user changed them in the app).</summary>
    Task UpdateServerAsync(ServerRegistration server, CancellationToken cancellationToken = default);
}
