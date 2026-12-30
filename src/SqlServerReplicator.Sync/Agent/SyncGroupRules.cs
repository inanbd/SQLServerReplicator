using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;

namespace SqlServerReplicator.Sync.Agent;

/// <summary>
/// What a sync group must look like before an agent runs it. The agent checks every group it is
/// given, and the app checks before it writes a group for an agent on another server, so mistakes
/// show up straight away instead of in the agent's status later.
/// </summary>
public static class SyncGroupRules
{
    public const int MinIntervalSeconds = 5;
    public const int MaxIntervalSeconds = 86_400;

    /// <summary>The most objects a group, or a destination, can name (to take or to leave out).</summary>
    public const int MaxObjectNames = 10_000;

    /// <summary>The longest row filter a destination can have.</summary>
    public const int MaxRowFilterLength = 4_000;

    /// <summary>
    /// The first agent version that knows a destination's own pause, schedule and row filters, follows a
    /// destination moved to another database, and copies only the tables an edit needs.
    /// </summary>
    public const string MinimumEditAgentVersion = "0.6.0";

    private static bool IsName(string? name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 128;

    public static void Validate(SyncGroup group, int minIntervalSeconds = MinIntervalSeconds)
    {
        if (string.IsNullOrWhiteSpace(group.Name))
        {
            throw new AgentRequestException("Give the group a name.");
        }

        if (group.Tables.Count == 0)
        {
            throw new AgentRequestException("Choose at least one table.");
        }

        if (group.IsTwoWay && group.Tables.FirstOrDefault(t => t.IsFiltered) is { } filtered)
        {
            throw new AgentRequestException($"Two-way sync can't filter rows or columns ({filtered.QualifiedName}).");
        }

        if (group.IntervalSeconds < minIntervalSeconds || group.IntervalSeconds > MaxIntervalSeconds)
        {
            throw new AgentRequestException($"Sync every {minIntervalSeconds} seconds to once a day.");
        }

        if (group.RetentionDays is < 1 or > SyncScriptBuilder.MaxRetentionDays)
        {
            throw new AgentRequestException($"Keep changes for 1 to {SyncScriptBuilder.MaxRetentionDays} days.");
        }

        if (group.Members.Select(m => m.Id).Distinct().Count() != group.Members.Count ||
            group.Members.Any(m => m.Index < 1) ||
            group.Members.Select(m => m.Index).Distinct().Count() != group.Members.Count)
        {
            throw new AgentRequestException("Each destination needs its own ID and number.");
        }

        ValidateObjects(group.Objects);
        var databases = new HashSet<(Guid, string)>([(group.SourceServerId, group.SourceDatabase.ToUpperInvariant())]);
        foreach (var member in group.Members)
        {
            if (!databases.Add((member.ServerId, member.Database.ToUpperInvariant())))
            {
                throw new AgentRequestException($"{member.Database} appears twice in the group, or is the source itself.");
            }

            ValidateMember(group, member, minIntervalSeconds);
        }
    }

    private static void ValidateObjects(SyncObjectOptions? objects)
    {
        if (objects is null)
        {
            return;
        }

        var names = objects.Included.Concat(objects.Excluded).ToList();
        if (names.Count > MaxObjectNames)
        {
            throw new AgentRequestException($"Choose at most {MaxObjectNames:N0} objects by name; take every object instead.");
        }

        if (names.FirstOrDefault(n => !n.Kind.IsChosenByName() || !IsName(n.Schema) || !IsName(n.Name)) is { } bad)
        {
            throw new AgentRequestException($"\"{bad.Schema}.{bad.Name}\" isn't a procedure, function, view, type, sequence or synonym name.");
        }
    }

    /// <summary>A destination's own settings: its schedule, its objects and, in one-way groups, its row filters.</summary>
    public static void ValidateMember(SyncGroup group, SyncMember member, int minIntervalSeconds = MinIntervalSeconds)
    {
        if (member.IntervalSeconds is { } interval && (interval < minIntervalSeconds || interval > MaxIntervalSeconds))
        {
            throw new AgentRequestException($"{member.Database}: sync every {minIntervalSeconds} seconds to once a day.");
        }

        ValidateObjects(member.Objects);
        if (member.RowFilters.Count == 0)
        {
            return;
        }

        if (group.IsTwoWay)
        {
            throw new AgentRequestException($"{member.Database}: two-way sync can't filter rows.");
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var filter in member.RowFilters)
        {
            var name = $"{filter.Schema}.{filter.Table}";
            if (!group.Tables.Any(t => t.IsSameTable(filter.Schema, filter.Table)))
            {
                throw new AgentRequestException($"{member.Database} has a row filter for {name}, which the group doesn't sync.");
            }

            if (!seen.Add(name))
            {
                throw new AgentRequestException($"{member.Database} has two row filters for {name}.");
            }

            if (string.IsNullOrWhiteSpace(filter.Filter) || filter.Filter.Length > MaxRowFilterLength)
            {
                throw new AgentRequestException($"{member.Database}: the row filter for {name} must have 1 to {MaxRowFilterLength:N0} characters.");
            }
        }
    }

    /// <summary>A group that already runs can't change direction or source: that needs a new group.</summary>
    public static void CheckChange(SyncGroup? previous, SyncGroup group)
    {
        if (previous is null)
        {
            return;
        }

        if (previous.Direction != group.Direction)
        {
            throw new AgentRequestException("A group can't switch between one-way and two-way sync. Create a new group instead.");
        }

        if (previous.SourceServerId != group.SourceServerId || !string.Equals(previous.SourceDatabase, group.SourceDatabase, StringComparison.OrdinalIgnoreCase))
        {
            throw new AgentRequestException("A group's source can't change. Create a new group instead.");
        }
    }

    /// <summary>A Windows service can't show an interactive sign-in.</summary>
    public static void CheckSignIn(ServerRegistration server)
    {
        if (server.Authentication == AuthenticationKind.EntraInteractive)
        {
            throw new AgentRequestException(
                $"{server.EffectiveName} signs in with an interactive Microsoft Entra sign-in, which a Windows service can't show. " +
                "Use a SQL login, a Microsoft Entra password, or Windows authentication (the agent signs in as its own Windows account).");
        }
    }
}
