using System.Text;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.Sync.Control;

/// <summary>
/// Writing an agent's settings again after they were changed outside the app: the groups the agent last reported, with
/// the servers from the person's own list. The report isn't signed, and signing what it says makes the agent run it. So
/// an empty or unreadable one is refused, and the person sees every group before the app signs it.
/// </summary>
public sealed record SettingsRepair(IReadOnlyList<SyncGroup> Groups, IReadOnlyList<ServerRegistration> Servers)
{
    /// <summary>What would be written for the agent as it was just read; an <see cref="AgentRequestException"/> says why nothing can be.</summary>
    public static SettingsRepair Plan(RemoteAgentSnapshot snapshot, Func<Guid, ServerRegistration?> findServer)
    {
        if (snapshot.SettingsProblem is null)
        {
            throw new AgentRequestException("The agent's settings are in order again. Nothing had to be written.");
        }

        if (snapshot.Reported is not { } reported)
        {
            throw new AgentRequestException(
                "The agent hasn't reported which sync groups it runs, or its report can't be read, so the app doesn't know what to write. Nothing was changed. " +
                "Try again when the agent runs and has reported, or remove the agent and add it again.");
        }

        if (reported.Groups.Count == 0)
        {
            throw new AgentRequestException(
                "The agent's last report lists no sync groups. Writing its settings again would take away any group it still runs, so nothing was changed. " +
                "If the agent has no sync groups, remove it and add it again.");
        }

        var groups = reported.Groups.Select(g => g.Group).ToList();
        foreach (var group in groups)
        {
            try
            {
                SyncGroupRules.Validate(group);
            }
            catch (AgentRequestException ex)
            {
                throw new AgentRequestException($"The agent's report lists a sync group the agent couldn't run ('{group.Name}'), so nothing was changed: {ex.Message}");
            }
        }

        var servers = new List<ServerRegistration>();
        foreach (var id in groups.SelectMany(g => g.Members.Select(m => m.ServerId).Append(g.SourceServerId)).Distinct())
        {
            if (findServer(id) is not { } server)
            {
                var group = groups.First(g => g.SourceServerId == id || g.Members.Any(m => m.ServerId == id));
                throw new AgentRequestException(
                    $"'{group.Name}' uses a server that isn't in your server list. Add it on the Servers page, or import it from the computer that " +
                    "set the agent up, then try again. Nothing was changed.");
            }

            servers.Add(server);
        }

        return new SettingsRepair(groups, servers);
    }

    /// <summary>
    /// Every group with where its rows come from, where they go and which tables, for the person to check. The names of
    /// the servers come from the person's own list: the report could call any server anything.
    /// </summary>
    public string Describe()
    {
        var text = new StringBuilder();
        foreach (var group in Groups.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            if (text.Length > 0)
            {
                text.Append("\n\n");
            }

            text.Append(OneLine(group.Name)).Append(": ").Append(group.Direction.DisplayName().ToLowerInvariant()).Append(group.IsPaused ? ", paused" : string.Empty)
                .Append("\nFrom ").Append(Place(group.SourceServerId, group.SourceDatabase));
            foreach (var member in group.Members)
            {
                text.Append("\nTo ").Append(Place(member.ServerId, member.Database));
                if (member.RowFilters.Count > 0)
                {
                    text.Append(", only ").Append(string.Join("; ", member.RowFilters.Select(f => OneLine($"{f.Schema}.{f.Table} rows where {f.Filter.Trim()}"))));
                }
            }

            text.Append(group.Tables.Count == 1 ? "\nTable: " : "\nTables: ")
                .Append(string.Join(", ", group.Tables.Select(t => OneLine(t.DescribeFilters() is { Length: > 0 } filters ? $"{t.QualifiedName} ({filters})" : t.QualifiedName))));
        }

        return text.ToString();
    }

    private string Place(Guid serverId, string database) => $"{OneLine(database)} on {Servers.First(s => s.Id == serverId).EffectiveName}";

    /// <summary>A name with line breaks in it could pass for more, or other, groups than there are.</summary>
    private static string OneLine(string text) => string.Concat(text.Select(c => char.IsControl(c) ? ' ' : c));
}
