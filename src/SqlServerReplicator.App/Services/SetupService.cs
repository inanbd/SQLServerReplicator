using System.IO;
using System.Reflection;
using SqlServerReplicator.Core.Setup;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.App.Services;

/// <summary>
/// Moves this app's setup between computers: servers, Sync Agents on other servers, the groups of
/// the Sync Agent on this computer and the alert settings, in a setup file.
/// </summary>
public sealed class SetupService(ServerCatalog catalog, AgentDirectory agents, AppSettings settings)
{
    public const string FileFilter = "SQL Server Replicator setups (*.replicator.json)|*.replicator.json|JSON files (*.json)|*.json";

    public static string AppVersion => Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "unknown";

    /// <summary>The groups of the agent on this computer, from its last check; empty when it doesn't run groups for this app.</summary>
    public IReadOnlyList<AgentGroupStatus> LocalGroups =>
        agents.Local.IsAvailable ? agents.Local.Status?.Groups ?? [] : [];

    /// <summary>What an export holds: every server, and the other parts asked for.</summary>
    public async Task<SetupContent> GatherAsync(bool remoteAgents, bool localGroups, bool alerts)
    {
        if (localGroups)
        {
            await agents.Local.RefreshAsync();
        }

        return new SetupContent
        {
            Servers = catalog.Servers.Select(s => s.Clone()).ToList(),
            RemoteAgents = remoteAgents ? agents.Remote.Select(a => a.Registration).ToList() : [],
            SyncGroups = localGroups ? LocalGroups.Select(ForMove).ToList() : [],
            Alerts = alerts ? settings.Alerts : null,
        };
    }

    /// <summary>
    /// A group as the agent runs it, ready to move to another agent: destinations that are in sync
    /// carry on from where they are; the others start as they were set up.
    /// </summary>
    public static SyncGroup ForMove(AgentGroupStatus status) => status.Group with
    {
        Members = status.Group.Members
            .Select(m => status.Members.FirstOrDefault(s => s.MemberId == m.Id)?.State == SyncMemberState.Ready
                ? m with { Initialization = SyncInitialization.Resume }
                : m)
            .ToList(),
    };

    public static async Task WriteAsync(string path, SetupContent content, string? passphrase)
    {
        // Deriving the passphrase's key takes a moment on purpose: keep it off the UI thread.
        var json = await Task.Run(() => SetupFile.Write(content, passphrase, Environment.MachineName, AppVersion));
        var temporary = path + ".partial";
        await File.WriteAllTextAsync(temporary, json);
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>This app as it is now, to plan an import against.</summary>
    public async Task<SetupImportTarget> GetTargetAsync()
    {
        await agents.RefreshAsync();
        var local = agents.Local;
        var running = new Dictionary<Guid, string>();
        foreach (var agent in agents.All)
        {
            foreach (var group in agent.Status?.Groups ?? [])
            {
                running.TryAdd(group.Group.Id, agent.RemoteId is null ? "the Sync Agent on this computer" : $"the Sync Agent '{agent.Name}'");
            }
        }

        return new SetupImportTarget
        {
            Servers = catalog.Servers.ToList(),
            RemoteAgents = agents.Remote.Select(a => a.Registration).ToList(),
            LocalGroups = local.IsAvailable ? local.Status?.Groups.Select(g => g.Group).ToList() ?? [] : null,
            LocalAgentProblem = local.Info?.ManagedBy is { } managedBy
                ? $"The Sync Agent on this computer is managed through {managedBy}. Give it groups from the computer that manages it."
                : "The Sync Agent on this computer isn't running. Install or start it in Settings, then import again.",
            RunningGroups = running,
            Alerts = settings.Alerts,
        };
    }
}
