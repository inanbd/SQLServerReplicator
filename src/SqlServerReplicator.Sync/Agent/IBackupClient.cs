using SqlServerReplicator.Core.Backup;
using SqlServerReplicator.Core.Models;

namespace SqlServerReplicator.Sync.Agent;

/// <summary>
/// What the app can ask about backups. Only of the Sync Agent on this computer: plans don't travel through a control
/// database. Failures are the same as with <see cref="ISyncAgentClient"/>.
/// </summary>
public interface IBackupClient
{
    /// <summary>Creates or replaces a plan. Returns it as saved.</summary>
    Task<BackupPlan> SaveBackupPlanAsync(BackupPlan plan, IEnumerable<ServerRegistration> servers, bool startNow, CancellationToken cancellationToken = default);

    /// <summary>Stops backing up a plan's databases and forgets the plan. The files stay where they are.</summary>
    Task DeleteBackupPlanAsync(Guid planId, CancellationToken cancellationToken = default);

    /// <summary>Pausing also stops the backups that are being made.</summary>
    Task SetBackupPausedAsync(Guid planId, bool paused, CancellationToken cancellationToken = default);

    Task BackUpNowAsync(Guid planId, Guid? targetId = null, bool full = false, CancellationToken cancellationToken = default);

    Task<BackupDetails> GetBackupDetailsAsync(Guid planId, Guid targetId, int runs = 50, CancellationToken cancellationToken = default);
}
