using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;

namespace SqlServerReplicator.Sync.Agent;

/// <summary>Turns what the Sync Agent reports into health and plain words for the app's pages and alerts.</summary>
public static class AgentStatusText
{
    /// <summary>
    /// How a destination is doing. One failed run is a warning (the next run often succeeds);
    /// two in a row, or a destination that must be copied again, is an error. Paused groups and destinations are unknown.
    /// </summary>
    public static HealthLevel Health(SyncGroup group, AgentMemberStatus member)
    {
        if (IsPaused(group, member))
        {
            return HealthLevel.Unknown;
        }

        if (member.State == SyncMemberState.NeedsReinitialization || member.ConsecutiveFailures >= 2)
        {
            return HealthLevel.Error;
        }

        if (member.ConsecutiveFailures == 1)
        {
            return HealthLevel.Warning;
        }

        return member.State == SyncMemberState.Initializing && !member.IsRunning ? HealthLevel.Unknown : HealthLevel.Healthy;
    }

    /// <summary>Where a destination stands, in a few words.</summary>
    public static string State(SyncGroup group, AgentMemberStatus member)
    {
        if (member.IsRunning)
        {
            return member.Activity ?? (member.State == SyncMemberState.Initializing ? "Copying the data" : "Syncing now");
        }

        if (member.State == SyncMemberState.NeedsReinitialization)
        {
            return "Must be copied again";
        }

        if (group.IsPaused)
        {
            return "Paused";
        }

        if (IsPaused(group, member))
        {
            return "Paused (this destination only)";
        }

        return member.State switch
        {
            SyncMemberState.Initializing when member.ConsecutiveFailures > 0 => "The first copy failed",
            SyncMemberState.Initializing => "Waiting for its first copy",
            _ when member.ConsecutiveFailures > 0 => "The last sync failed",
            _ => "Up to date",
        };
    }

    /// <summary>A server's name as the agent knows it, or a placeholder for a server it no longer lists.</summary>
    /// <summary>The group, or just this destination, is paused.</summary>
    public static bool IsPaused(SyncGroup group, AgentMemberStatus member) =>
        group.IsPaused || group.FindMember(member.MemberId)?.IsPaused == true;

    public static string ServerName(AgentStatus status, Guid serverId) =>
        status.Servers.FirstOrDefault(s => s.Id == serverId)?.DisplayName ?? "an unknown server";

    /// <summary>Every destination of every group, for the overview that feeds the dashboard and alerts.</summary>
    /// <param name="agentName">The remote agent that runs the groups; null for the agent on this computer.</param>
    public static IReadOnlyList<SyncDestinationStatus> Destinations(AgentStatus status, string? agentName = null, bool emailedByAgent = false)
    {
        var list = new List<SyncDestinationStatus>();
        foreach (var (group, members) in status.Groups)
        {
            var source = $"{ServerName(status, group.SourceServerId)} / {group.SourceDatabase}";
            foreach (var member in group.Members)
            {
                var report = members.FirstOrDefault(m => m.MemberId == member.Id) ?? new AgentMemberStatus { MemberId = member.Id, State = member.State };
                list.Add(new SyncDestinationStatus(
                    group.Id,
                    member.Id,
                    group.Name,
                    source,
                    $"{ServerName(status, member.ServerId)} / {member.Database}",
                    Health(group, report),
                    State(group, report),
                    report.LastError)
                {
                    AgentName = agentName,
                    EmailedByAgent = emailedByAgent,
                });
            }
        }

        return list;
    }

    /// <summary>"just now", "5 minutes ago", "yesterday at 14:05"…, in the computer's time zone.</summary>
    public static string Ago(DateTimeOffset? time, DateTimeOffset now)
    {
        if (time is not { } value)
        {
            return "never";
        }

        var span = now - value;
        if (span < TimeSpan.FromSeconds(45))
        {
            return "just now";
        }

        if (span < TimeSpan.FromMinutes(90))
        {
            var minutes = Math.Max(1, (int)Math.Round(span.TotalMinutes));
            return minutes == 1 ? "a minute ago" : $"{minutes} minutes ago";
        }

        if (span < TimeSpan.FromHours(24))
        {
            var hours = (int)Math.Round(span.TotalHours);
            return $"{hours} hours ago";
        }

        var local = value.ToLocalTime();
        return local.Date == now.ToLocalTime().Date.AddDays(-1)
            ? $"yesterday at {local:t}"
            : local.ToString("g", System.Globalization.CultureInfo.CurrentCulture);
    }

    /// <summary>"in 25 seconds", "in 3 minutes", "now".</summary>
    public static string Until(DateTimeOffset? time, DateTimeOffset now)
    {
        if (time is not { } value)
        {
            return "not scheduled";
        }

        var span = value - now;
        if (span <= TimeSpan.FromSeconds(1))
        {
            return "now";
        }

        if (span < TimeSpan.FromSeconds(90))
        {
            return $"in {(int)Math.Ceiling(span.TotalSeconds)} seconds";
        }

        if (span < TimeSpan.FromMinutes(90))
        {
            return $"in {(int)Math.Round(span.TotalMinutes)} minutes";
        }

        return $"at {value.ToLocalTime():t}";
    }
}
