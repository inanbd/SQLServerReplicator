namespace SqlServerReplicator.Core.Models;

/// <summary>One entry of a replication agent's history at the distributor.</summary>
public sealed record AgentHistoryEntry(
    DateTimeOffset Time,
    AgentRunState RunStatus,
    string? Comments,
    int? DurationSeconds,
    int? DeliveredCommands,
    int? LatencyMilliseconds,
    string? ErrorText)
{
    public string StatusText => RunStatus switch
    {
        AgentRunState.Started => "Started",
        AgentRunState.Succeeded => "Succeeded",
        AgentRunState.InProgress => "Running",
        AgentRunState.Idle => "Idle",
        AgentRunState.Retrying => "Retrying",
        AgentRunState.Failed => "Failed",
        _ => "—",
    };

    public HealthLevel Health => RunStatus switch
    {
        AgentRunState.Failed => HealthLevel.Error,
        AgentRunState.Retrying => HealthLevel.Warning,
        _ => HealthLevel.Healthy,
    };

    /// <summary>The message to show: the error when there is one, otherwise the agent's comment.</summary>
    public string Message => !string.IsNullOrWhiteSpace(ErrorText) ? ErrorText! : Comments ?? string.Empty;

    /// <summary>What a screen reader says for the entry in a history list.</summary>
    public override string ToString() => $"{StatusText}, {Time.LocalDateTime:g}: {Message}";
}

/// <summary>Commands waiting at the distributor for a transactional subscription.</summary>
public sealed record PendingCommands(long Count, int EstimatedSeconds)
{
    public string Text => Count switch
    {
        0 => "None: the subscriber is up to date",
        1 => $"1 command (about {MonitorText.FormatLatency(EstimatedSeconds)} to apply)",
        _ => $"{Count:N0} commands (about {MonitorText.FormatLatency(EstimatedSeconds)} to apply)",
    };
}

/// <summary>One synchronization of a merge subscription.</summary>
public sealed record MergeSession(
    DateTimeOffset StartTime,
    int DurationSeconds,
    AgentRunState RunStatus,
    int Uploaded,
    int Downloaded,
    int Conflicts)
{
    public string ChangesText => $"↑ {Uploaded:N0}  ↓ {Downloaded:N0}" + (Conflicts > 0 ? $"  · {Conflicts:N0} conflict{(Conflicts == 1 ? string.Empty : "s")}" : string.Empty);
}

/// <summary>What the Subscriptions page shows for the selected subscription.</summary>
public sealed record SubscriptionDetails(
    PendingCommands? Pending,
    IReadOnlyList<AgentHistoryEntry> History,
    IReadOnlyList<MergeSession> Sessions)
{
    public static SubscriptionDetails Empty { get; } = new(null, [], []);
}

/// <summary>How long one tracer token took to reach one subscriber.</summary>
public sealed record TracerTokenSubscriber(string Subscriber, string SubscriberDatabase, int? SubscriberLatencySeconds, int? OverallLatencySeconds)
{
    public bool HasArrived => OverallLatencySeconds is not null;
    public string Location => $"{Subscriber}.{SubscriberDatabase}";
}

/// <summary>
/// A tracer token: a tiny marker written into the publication's log. Timing it from the publisher to the
/// distributor and on to each subscriber measures the real end-to-end delay.
/// </summary>
public sealed record TracerTokenResult(int TokenId, int? DistributorLatencySeconds, IReadOnlyList<TracerTokenSubscriber> Subscribers)
{
    public bool HasReachedDistributor => DistributorLatencySeconds is not null;

    /// <summary>
    /// The token has reached the distributor and every subscriber. <paramref name="expectedSubscribers"/>
    /// guards against reading the history before the distributor has listed them all.
    /// </summary>
    public bool IsComplete(int expectedSubscribers) =>
        HasReachedDistributor && Subscribers.Count >= expectedSubscribers && Subscribers.All(s => s.HasArrived);

    /// <summary>The trip leg by leg, ready to show. Once <paramref name="gaveUp"/>, legs still missing say so.</summary>
    public IReadOnlyList<TracerTokenStep> Describe(string publisher, bool gaveUp)
    {
        var waiting = gaveUp ? "Not arrived" : "On its way…";
        var steps = new List<TracerTokenStep>
        {
            new($"{publisher} → distributor", HasReachedDistributor ? MonitorText.FormatLatency(DistributorLatencySeconds) : waiting, HasReachedDistributor),
        };
        steps.AddRange(Subscribers.Select(s => new TracerTokenStep(
            $"→ {s.Location}",
            s.HasArrived ? $"{MonitorText.FormatLatency(s.OverallLatencySeconds)} in total" : waiting,
            s.HasArrived)));
        return steps;
    }

    /// <summary>One sentence on where the token is, or on what the measurement found.</summary>
    public string Summarize(int expectedSubscribers, TimeSpan elapsed, bool gaveUp)
    {
        var waited = MonitorText.FormatLatency((int)elapsed.TotalSeconds);
        if (IsComplete(expectedSubscribers))
        {
            if (Subscribers.Count == 0)
            {
                return $"Changes reach the distributor in {MonitorText.FormatLatency(DistributorLatencySeconds)}. This publication has no subscribers yet.";
            }

            var slowest = Subscribers.MaxBy(s => s.OverallLatencySeconds)!;
            return Subscribers.Count == 1
                ? $"A change takes {MonitorText.FormatLatency(slowest.OverallLatencySeconds)} to reach the subscriber."
                : $"A change takes up to {MonitorText.FormatLatency(slowest.OverallLatencySeconds)} to reach every subscriber; the slowest is {slowest.Location}.";
        }

        if (!gaveUp)
        {
            return HasReachedDistributor
                ? $"The token reached the distributor and is on its way to the subscribers ({waited} so far)…"
                : $"Waiting for the token to reach the distributor ({waited} so far)…";
        }

        if (!HasReachedDistributor)
        {
            return $"The token hasn't reached the distributor after {waited}. Check that the Log Reader Agent is running; " +
                   "the token arrives once it catches up, and the history keeps it.";
        }

        var missing = Subscribers.Count(s => !s.HasArrived) + Math.Max(0, expectedSubscribers - Subscribers.Count);
        return $"{(missing == 1 ? "1 subscriber hasn't" : $"{missing} subscribers haven't")} received the token after {waited}. " +
               "Check that their Distribution Agents are running; the changes are waiting at the distributor.";
    }
}

/// <summary>One leg of a tracer token's trip.</summary>
public sealed record TracerTokenStep(string Label, string Value, bool HasArrived)
{
    /// <summary>What a screen reader says for the step.</summary>
    public override string ToString() => $"{Label}: {Value}";
}
