using SqlServerReplicator.Core.Alerts;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;

namespace SqlServerReplicator.Core.Setup;

public enum SetupItemKind
{
    Server,
    RemoteAgent,
    SyncGroup,
    Alerts,
}

/// <summary>One thing in a setup file, and what importing it would do (or why it can't be imported).</summary>
public sealed record SetupImportItem
{
    public required SetupItemKind Kind { get; init; }

    /// <summary>Its id in the file; empty for the alert settings.</summary>
    public Guid Id { get; init; }

    public required string Name { get; init; }

    /// <summary>What happens on import, or why it can't be imported.</summary>
    public required string Note { get; init; }

    public bool CanImport { get; init; }
    public bool SelectedByDefault { get; init; }

    /// <summary>Servers from the file that are new here and that this item can't do without.</summary>
    public IReadOnlyList<Guid> NeedsServers { get; init; } = [];

    /// <summary>Something to know before importing it, shown on the Review page.</summary>
    public string? Caution { get; init; }
}

/// <summary>What this app has now, to compare a setup file with.</summary>
public sealed record SetupImportTarget
{
    public IReadOnlyList<ServerRegistration> Servers { get; init; } = [];
    public IReadOnlyList<RemoteAgentRegistration> RemoteAgents { get; init; } = [];

    /// <summary>The groups of the Sync Agent on this computer; null when it can't take groups now.</summary>
    public IReadOnlyList<SyncGroup>? LocalGroups { get; init; }

    /// <summary>Why the Sync Agent on this computer can't take groups, when <see cref="LocalGroups"/> is null.</summary>
    public string? LocalAgentProblem { get; init; }

    /// <summary>The groups every agent here runs, by id, with the agent's name.</summary>
    public IReadOnlyDictionary<Guid, string> RunningGroups { get; init; } = new Dictionary<Guid, string>();

    public AlertPreferences Alerts { get; init; } = new();
}

/// <summary>
/// How a setup file fits this app: which servers are already here (by id, or by address and sign-in),
/// which agents, groups and settings can come in, and the ids they get here.
/// </summary>
public sealed class SetupImportPlan
{
    private readonly Dictionary<Guid, Guid> _serverMap;

    private SetupImportPlan(SetupContent content, IReadOnlyList<SetupImportItem> items, Dictionary<Guid, Guid> serverMap)
    {
        Content = content;
        Items = items;
        _serverMap = serverMap;
    }

    public SetupContent Content { get; }
    public IReadOnlyList<SetupImportItem> Items { get; }

    /// <summary>The id a server from the file has here: an existing server's, or its own when it's new.</summary>
    public Guid MapServer(Guid fileId) => _serverMap.GetValueOrDefault(fileId, fileId);

    public bool IsExistingServer(Guid fileId) => _serverMap.ContainsKey(fileId);

    public ServerRegistration? FileServer(Guid fileId) => Content.Servers.FirstOrDefault(s => s.Id == fileId);

    public RemoteAgentRegistration MapAgent(RemoteAgentRegistration agent) => agent with { ControlServerId = MapServer(agent.ControlServerId) };

    public SyncGroup MapGroup(SyncGroup group) => group with
    {
        SourceServerId = MapServer(group.SourceServerId),
        Members = group.Members.Select(m => m with { ServerId = MapServer(m.ServerId) }).ToList(),
    };

    /// <summary>Why the chosen items can't be imported together, e.g. an agent without the new server it needs.</summary>
    public IReadOnlyList<string> SelectionProblems(IReadOnlyCollection<SetupImportItem> selected)
    {
        var servers = selected.Where(i => i.Kind == SetupItemKind.Server).Select(i => i.Id).ToHashSet();
        var problems = new List<string>();
        foreach (var item in selected)
        {
            foreach (var id in item.NeedsServers.Where(id => !servers.Contains(id)))
            {
                problems.Add($"'{item.Name}' needs the server '{FileServer(id)?.EffectiveName ?? id.ToString()}'. Select that server too.");
            }
        }

        return problems;
    }

    public static SetupImportPlan Create(SetupContent content, SetupImportTarget target)
    {
        var items = new List<SetupImportItem>();
        var map = new Dictionary<Guid, Guid>();

        foreach (var server in content.Servers)
        {
            var existing = target.Servers.FirstOrDefault(s => s.Id == server.Id) ?? target.Servers.FirstOrDefault(s => SameSignIn(s, server));
            if (existing is not null)
            {
                map[server.Id] = existing.Id;
                items.Add(new SetupImportItem
                {
                    Kind = SetupItemKind.Server,
                    Id = server.Id,
                    Name = server.EffectiveName,
                    Note = $"Already in your server list as '{existing.EffectiveName}'. It's kept as it is.",
                });
            }
            else if (string.IsNullOrWhiteSpace(server.Address))
            {
                items.Add(new SetupImportItem { Kind = SetupItemKind.Server, Id = server.Id, Name = server.EffectiveName, Note = "It has no address." });
            }
            else
            {
                var missingPassword = server.RequiresPassword && string.IsNullOrEmpty(server.Password);
                items.Add(new SetupImportItem
                {
                    Kind = SetupItemKind.Server,
                    Id = server.Id,
                    Name = server.EffectiveName,
                    Note = missingPassword ? $"{server.Address}. Its password isn't in the file: add it on the Servers page afterwards." : server.Address,
                    CanImport = true,
                    SelectedByDefault = true,
                    Caution = missingPassword ? $"'{server.EffectiveName}' comes without its password. Add it on the Servers page afterwards." : null,
                });
            }
        }

        bool Known(Guid fileServerId) => map.ContainsKey(fileServerId) || content.Servers.Any(s => s.Id == fileServerId && !string.IsNullOrWhiteSpace(s.Address));
        IReadOnlyList<Guid> NewServers(IEnumerable<Guid> ids) => ids.Distinct().Where(id => !map.ContainsKey(id)).ToList();

        foreach (var agent in content.RemoteAgents)
        {
            var control = content.Servers.FirstOrDefault(s => s.Id == agent.ControlServerId);
            var here = target.RemoteAgents.FirstOrDefault(a => a.Id == agent.Id);

            // One whose key this computer can't read is here in name only: the file brings its key back.
            string? problem =
                here is { Key.Length: > 0 } ? "Already in this app."
                : target.RemoteAgents.Any(a => a.Id != agent.Id && string.Equals(a.Name, agent.Name, StringComparison.CurrentCultureIgnoreCase)) ? $"This app has another agent called '{agent.Name}'."
                : agent.Key.Length == 0 ? "Its key is only in the file with the passphrase. Open the file with its passphrase to bring it in."
                : !Known(agent.ControlServerId) ? "The server of its control database isn't in the file."
                : null;
            items.Add(new SetupImportItem
            {
                Kind = SetupItemKind.RemoteAgent,
                Id = agent.Id,
                Name = agent.Name,
                Note = problem ?? $"Managed through {agent.ControlDatabase} on {control?.EffectiveName ?? "its server"}. Both computers can manage it.",
                CanImport = problem is null,
                SelectedByDefault = problem is null,
                NeedsServers = problem is null ? NewServers([agent.ControlServerId]) : [],
            });
        }

        foreach (var group in content.SyncGroups)
        {
            var used = group.Members.Select(m => m.ServerId).Append(group.SourceServerId).ToList();
            string? problem =
                target.RunningGroups.TryGetValue(group.Id, out var agentName) ? $"Already runs on {agentName}."
                : target.LocalGroups is null ? target.LocalAgentProblem ?? "The Sync Agent on this computer can't take groups now."
                : target.LocalGroups.Any(g => string.Equals(g.Name, group.Name, StringComparison.CurrentCultureIgnoreCase)) ? $"The Sync Agent on this computer has another group called '{group.Name}'."
                : used.Any(id => !Known(id)) ? "A server it uses isn't in the file."
                : null;
            items.Add(new SetupImportItem
            {
                Kind = SetupItemKind.SyncGroup,
                Id = group.Id,
                Name = group.Name,
                Note = problem ?? $"Moves to the Sync Agent on this computer and carries on where it is ({Describe(group.Members.Count)}).",
                CanImport = problem is null,

                // Two agents must never run the same group: the user opts in after turning it off on the other computer.
                SelectedByDefault = false,
                NeedsServers = problem is null ? NewServers(used) : [],
                Caution = problem is null
                    ? $"Remove '{group.Name}' from the Sync Agent on the computer it came from first (the databases stay as they are). If both agents run it, they get in each other's way."
                    : null,
            });
        }

        if (content.Alerts is { } alerts)
        {
            var configured = target.Alerts.Email.Host.Length > 0;
            var missingPassword = alerts.Email.SignsIn && string.IsNullOrEmpty(alerts.Email.Password);
            var note = alerts.Email.Host.Length == 0
                ? "Notification settings, without email."
                : $"Email to {alerts.Email.To} through {alerts.Email.Host}.";
            items.Add(new SetupImportItem
            {
                Kind = SetupItemKind.Alerts,
                Name = "Alert settings",
                Note = (configured ? "Replaces your alert settings. " : string.Empty) + note +
                       (missingPassword ? " The email password isn't in the file: enter it in Settings afterwards." : string.Empty),
                CanImport = true,
                SelectedByDefault = !configured,
            });
        }

        return new SetupImportPlan(content, items, map);
    }

    private static string Describe(int destinations) => destinations == 1 ? "1 destination" : $"{destinations} destinations";

    /// <summary>The same server signed in to the same way: same address, sign-in kind and user.</summary>
    private static bool SameSignIn(ServerRegistration a, ServerRegistration b) =>
        string.Equals(a.Address.Trim(), b.Address.Trim(), StringComparison.OrdinalIgnoreCase) &&
        a.Authentication == b.Authentication &&
        string.Equals(a.UserName ?? string.Empty, b.UserName ?? string.Empty, StringComparison.OrdinalIgnoreCase);
}
