using SqlServerReplicator.Core.Models;

namespace SqlServerReplicator.Core.Alerts;

public enum AlertLevel
{
    Recovered,
    Warning,
    Error,
}

/// <summary>Something about replication that is worth telling someone: it broke, it is degraded, or it works again.</summary>
public sealed record ReplicationAlert(AlertLevel Level, string Key, string Title, string Message, DateTimeOffset Time);

/// <summary>What the person wants to hear about.</summary>
public sealed record AlertOptions
{
    /// <summary>Also report warnings (high latency, subscriptions about to expire), not only failures.</summary>
    public bool IncludeWarnings { get; init; }

    /// <summary>Report when something that was reported works again.</summary>
    public bool IncludeRecoveries { get; init; } = true;

    /// <summary>
    /// An item isn't reported again at the same level within this time, so an agent that keeps
    /// failing and retrying doesn't send a stream of notifications. A problem that is still there
    /// when the time is over is reported then.
    /// </summary>
    public TimeSpan QuietPeriod { get; init; } = TimeSpan.FromMinutes(15);
}

/// <summary>
/// Compares each overview with what it has seen before and returns what changed for the worse,
/// or for the better after a reported problem. Items are publications, subscriptions, sync
/// destinations, the Sync Agent and servers that can't be reached. The first overview reports
/// the problems that already exist.
/// </summary>
public sealed class AlertMonitor
{
    // The problems going on now, with the level the person was told about: null while the quiet period keeps one back.
    private readonly Dictionary<string, AlertLevel?> _open = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Key, AlertLevel Level), DateTimeOffset> _lastAnnounced = [];
    private HashSet<string> _retrying = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<ReplicationAlert> Process(ReplicationOverview overview, AlertOptions options, DateTimeOffset now)
    {
        if (overview.RetrievedAt == DateTimeOffset.MinValue)
        {
            return [];
        }

        var alerts = new List<ReplicationAlert>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var retrying = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in Items(overview))
        {
            seen.Add(item.Key);
            if (item.IsRetrying)
            {
                retrying.Add(item.Key);
            }

            Evaluate(item, options, now, alerts);
        }

        _retrying = retrying;

        // A server that couldn't be reached and now can: its problem entry is simply gone.
        foreach (var (key, announced) in _open.Where(o => o.Key.StartsWith(ServerPrefix, StringComparison.Ordinal) && !seen.Contains(o.Key)).ToList())
        {
            _open.Remove(key);
            if (announced is not null && options.IncludeRecoveries)
            {
                var server = key[ServerPrefix.Length..];
                alerts.Add(new ReplicationAlert(AlertLevel.Recovered, key, $"{server} can be reached again", "The app can monitor this server again.", now));
            }
        }

        return alerts;
    }

    private void Evaluate(Item item, AlertOptions options, DateTimeOffset now, List<ReplicationAlert> alerts)
    {
        // An agent that can't reach its server retries for as long as it runs and never "fails",
        // so a retry that is still going at the next refresh counts as a problem.
        AlertLevel? level = item.Health switch
        {
            HealthLevel.Error => AlertLevel.Error,
            _ when item.IsRetrying && _retrying.Contains(item.Key) => AlertLevel.Error,
            HealthLevel.Warning when options.IncludeWarnings => AlertLevel.Warning,
            _ => null,
        };
        var isOpen = _open.TryGetValue(item.Key, out var announced);

        if (level is { } raised)
        {
            // Asked at every look, not only when the problem starts: one the quiet period kept back is reported when
            // that ends, or the last thing the person heard would be that it works.
            if ((announced is null || raised > announced) && IsQuietOver(item.Key, raised, options, now))
            {
                _lastAnnounced[(item.Key, raised)] = now;
                alerts.Add(new ReplicationAlert(raised, item.Key, raised == AlertLevel.Error ? item.ErrorTitle : item.WarningTitle, item.Message, now));
                announced = raised;
            }
            else if (raised < announced)
            {
                // Better, but not fixed: lower the bar so getting worse again is reported.
                announced = raised;
            }

            _open[item.Key] = announced;
            return;
        }

        // Unknown and paused say nothing either way; anything else that isn't reported counts as working.
        if (!isOpen || item.Health is HealthLevel.Unknown or HealthLevel.Paused)
        {
            return;
        }

        _open.Remove(item.Key);
        if (announced is not null && options.IncludeRecoveries)
        {
            alerts.Add(new ReplicationAlert(AlertLevel.Recovered, item.Key, item.RecoveredTitle, item.Message, now));
        }
    }

    /// <summary>Nothing was said about the item at this level for a while. A last time in the future means the clock was set back since.</summary>
    private bool IsQuietOver(string key, AlertLevel level, AlertOptions options, DateTimeOffset now) =>
        !_lastAnnounced.TryGetValue((key, level), out var last) || now < last || now - last >= options.QuietPeriod;

    private const string ServerPrefix = "SERVER|";

    /// <summary>The key of a sync destination's alerts.</summary>
    public static string SyncKey(Guid groupId, Guid memberId) => $"SYNC|{groupId}|{memberId}";

    private const string BackupPrefix = "BACKUP|";

    /// <summary>The key of a database's backup alerts.</summary>
    public static string BackupKey(Guid planId, Guid targetId) => $"{BackupPrefix}{planId}|{targetId}";

    public static bool IsBackup(string key) => key.StartsWith(BackupPrefix, StringComparison.Ordinal);

    /// <summary>The key of a remote Sync Agent's alerts.</summary>
    public static string AgentKey(Guid agentId) => $"AGENT|{agentId}";

    private sealed record Item(string Key, HealthLevel Health, string Title, string ErrorTitle, string WarningTitle, string RecoveredTitle, string Message)
    {
        public bool IsRetrying { get; init; }
    }

    private static IEnumerable<Item> Items(ReplicationOverview overview)
    {
        foreach (var p in overview.Publications)
        {
            var name = $"Publication '{p.Publication}' ({p.Publisher}.{p.PublisherDatabase})";
            var message = p.LogReaderAgentMessage?.ErrorText ?? p.SnapshotAgentMessage?.ErrorText ??
                          (p.LogReaderAgentMessage?.RunStatus == AgentRunState.Failed ? p.LogReaderAgentMessage.Comments : null) ??
                          (p.SnapshotAgentMessage?.RunStatus == AgentRunState.Failed ? p.SnapshotAgentMessage.Comments : null) ??
                          Describe(p.Status, p.WarningFlags);
            yield return new Item("PUBLICATION|" + p.Key, p.Health, name, $"{name} has a problem", $"{name} needs attention", $"{name} works again", message)
            {
                IsRetrying = p.Status == AgentRunState.Retrying,
            };
        }

        foreach (var s in overview.Subscriptions)
        {
            var name = $"Subscription {s.Subscriber}.{s.SubscriberDatabase} to '{s.Publication}'";
            var message = s.LastMessage?.ErrorText ??
                          (s.Status is AgentRunState.Failed or AgentRunState.Retrying ? s.LastMessage?.Comments : null) ??
                          Describe(s.Status, s.WarningFlags);
            yield return new Item("SUBSCRIPTION|" + s.Key, s.Health, name, $"{name} has a problem", $"{name} needs attention", $"{name} works again", message)
            {
                IsRetrying = s.Status == AgentRunState.Retrying,
            };
        }

        foreach (var problem in overview.Problems)
        {
            yield return new Item(ServerPrefix + problem.ServerName, HealthLevel.Error, problem.ServerName,
                $"Can't reach {problem.ServerName}", problem.ServerName, problem.ServerName, problem.Message);
        }

        if (overview.SyncAgent is { } agent)
        {
            yield return new Item("SYNCAGENT", agent.Health, "The Sync Agent", "The Sync Agent isn't working", "The Sync Agent needs attention",
                "The Sync Agent works again", agent.Message);
        }

        foreach (var remote in overview.RemoteAgents)
        {
            var name = $"Sync Agent '{remote.Name}'";
            yield return new Item(AgentKey(remote.AgentId), remote.Health, name, $"{name} isn't working", $"{name} needs attention", $"{name} works again", remote.Message);
        }

        foreach (var sync in overview.Syncs)
        {
            var name = $"Sync '{sync.GroupName}' to {sync.Destination}";
            yield return new Item(SyncKey(sync.GroupId, sync.MemberId), sync.Health, name, $"{name} has a problem", $"{name} needs attention",
                $"{name} works again", sync.Error ?? sync.StateText);
        }

        foreach (var backup in overview.Backups)
        {
            yield return new Item(BackupKey(backup.PlanId, backup.TargetId), backup.Health, $"Backup of {backup.Name}", $"{backup.Name} couldn't be backed up",
                $"The backup of {backup.Name} needs attention", $"{backup.Name} is backed up again", backup.Message ?? backup.StateText);
        }
    }

    private static string Describe(AgentRunState state, int warningFlags) =>
        warningFlags != 0 && state is not AgentRunState.Failed and not AgentRunState.Retrying
            ? char.ToUpperInvariant(MonitorText.DescribeWarnings(warningFlags)![0]) + MonitorText.DescribeWarnings(warningFlags)![1..] + "."
            : state.Describe() + ".";
}
