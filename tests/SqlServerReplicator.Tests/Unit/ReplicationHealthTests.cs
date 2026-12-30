using SqlServerReplicator.Core.Alerts;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.Tests.Unit;

/// <summary>What the monitor's numbers mean: warning bits, and agents that aren't running although they should be.</summary>
public class ReplicationHealthTests
{
    private const string LogReader = "PUB-Sales-1";
    private const string DistributionAgent = "PUB-Sales-SalesPub-SUB-2";

    private static PublicationStatus Publication(AgentRunState state, ReplicationType type = ReplicationType.Transactional, string name = "SalesPub") => new()
    {
        DistributorServerId = Guid.Empty,
        DistributionDatabase = "distribution",
        Publisher = "PUB",
        PublisherDatabase = "Sales",
        Publication = name,
        Type = type,
        Status = state,
        LogReaderAgentName = LogReader,
    };

    private static SubscriptionStatus Subscription(AgentRunState state, string? agent = DistributionAgent, string publication = "SalesPub", int warnings = 0) => new()
    {
        DistributorServerId = Guid.Empty,
        DistributionDatabase = "distribution",
        Publisher = "PUB",
        PublisherDatabase = "Sales",
        Publication = publication,
        Type = ReplicationType.Transactional,
        Subscriber = "SUB",
        SubscriberDatabase = "Sales_Copy",
        Status = state,
        WarningFlags = warnings,
        AgentName = agent,
    };

    private static ReplicationOverview Overview(IReadOnlyList<PublicationStatus> publications, IReadOnlyList<SubscriptionStatus> subscriptions) =>
        new(publications, subscriptions, [], DateTimeOffset.UnixEpoch);

    [Theory]
    [InlineData(0, null)]
    [InlineData(1, "subscription is close to expiring")]
    [InlineData(2, "latency is above the threshold")]
    [InlineData(8, "merge subscription is close to expiring")]
    [InlineData(16, "merge is slower than its threshold")]
    [InlineData(32, "merge is slower than its threshold")]
    [InlineData(64, "merge is slower than its threshold")]
    [InlineData(128, "merge is slower than its threshold")]
    [InlineData(16 | 64, "merge is slower than its threshold")]
    [InlineData(8 | 16, "merge subscription is close to expiring; merge is slower than its threshold")]
    [InlineData(256, "warning raised by replication monitor")]
    public void Warning_bits_say_what_sql_server_means_by_them(int flags, string? expected) =>
        Assert.Equal(expected, MonitorText.DescribeWarnings(flags));

    [Theory]
    [InlineData(AgentRunState.Succeeded, 0, HealthLevel.Paused)]
    [InlineData(AgentRunState.Idle, 0, HealthLevel.Paused)] // the other agent runs, but nothing reaches it
    [InlineData(AgentRunState.Succeeded, 2, HealthLevel.Warning)]
    [InlineData(AgentRunState.Failed, 0, HealthLevel.Error)]
    [InlineData(AgentRunState.Retrying, 0, HealthLevel.Warning)]
    [InlineData(AgentRunState.Unknown, 0, HealthLevel.Unknown)]
    public void A_stopped_agent_is_never_healthy_and_never_hides_a_problem(AgentRunState state, int warnings, HealthLevel expected) =>
        Assert.Equal(expected, MonitorText.ToHealth(state, warnings, stopped: true));

    [Fact]
    public void An_agent_between_two_scheduled_runs_is_healthy()
    {
        var (publications, subscriptions) = ReplicationMonitor.MarkStoppedAgents(
            [Publication(AgentRunState.Succeeded)], [Subscription(AgentRunState.Succeeded)], new HashSet<string>());

        Assert.Equal(HealthLevel.Healthy, Assert.Single(publications).Health);
        var subscription = Assert.Single(subscriptions);
        Assert.Equal(HealthLevel.Healthy, subscription.Health);
        Assert.Equal("Not running (last run succeeded)", subscription.StateText);
    }

    [Theory]
    [InlineData(AgentRunState.Idle)] // the Log Reader Agent still runs, and the monitor counts it too
    [InlineData(AgentRunState.Succeeded)]
    public void A_stopped_distribution_agent_pauses_its_subscription_and_a_publication_without_other_subscriptions(AgentRunState publicationState)
    {
        var (publications, subscriptions) = ReplicationMonitor.MarkStoppedAgents(
            [Publication(publicationState)], [Subscription(AgentRunState.Succeeded)], new HashSet<string> { DistributionAgent });

        var subscription = Assert.Single(subscriptions);
        Assert.Equal(HealthLevel.Paused, subscription.Health);
        Assert.Equal("Stopped", subscription.StateText);
        var publication = Assert.Single(publications);
        Assert.Equal(HealthLevel.Paused, publication.Health);
        Assert.Equal("Its subscriptions are stopped", publication.StateText);
    }

    [Fact]
    public void A_publication_with_another_subscription_that_works_is_not_paused()
    {
        var (publications, subscriptions) = ReplicationMonitor.MarkStoppedAgents(
            [Publication(AgentRunState.Idle)],
            [Subscription(AgentRunState.Succeeded), Subscription(AgentRunState.Succeeded, "PUB-Sales-SalesPub-SUB2-3")], // the second one runs on a schedule
            new HashSet<string> { DistributionAgent });

        Assert.Equal(HealthLevel.Healthy, Assert.Single(publications).Health);
        Assert.Equal([HealthLevel.Paused, HealthLevel.Healthy], subscriptions.Select(s => s.Health));
    }

    [Fact]
    public void A_stopped_log_reader_pauses_the_transactional_publications_of_its_database_only()
    {
        var (publications, subscriptions) = ReplicationMonitor.MarkStoppedAgents(
            [Publication(AgentRunState.Idle), Publication(AgentRunState.Succeeded, ReplicationType.Snapshot, "Nightly")],
            [Subscription(AgentRunState.Idle), Subscription(AgentRunState.Succeeded, "PUB-Sales-Nightly-SUB-4", "Nightly")],
            new HashSet<string> { LogReader });

        Assert.Equal([HealthLevel.Paused, HealthLevel.Healthy], publications.Select(p => p.Health));
        Assert.Equal("No new changes: the Log Reader Agent is stopped", publications[0].StateText);
        Assert.Equal([HealthLevel.Paused, HealthLevel.Healthy], subscriptions.Select(s => s.Health));
        Assert.Equal("No new changes: the Log Reader Agent is stopped", subscriptions[0].StateText);
    }

    [Fact]
    public void Both_agents_stopped_are_both_mentioned()
    {
        var (publications, subscriptions) = ReplicationMonitor.MarkStoppedAgents(
            [Publication(AgentRunState.Succeeded)], [Subscription(AgentRunState.Succeeded)], new HashSet<string> { DistributionAgent, LogReader });

        Assert.Equal("Its subscriptions and the Log Reader Agent are stopped", Assert.Single(publications).StateText);
        Assert.Equal("Stopped, and so is the Log Reader Agent", Assert.Single(subscriptions).StateText);
    }

    [Fact]
    public void A_failed_agent_that_stopped_still_shows_its_failure()
    {
        var (publications, subscriptions) = ReplicationMonitor.MarkStoppedAgents(
            [Publication(AgentRunState.Failed)], [Subscription(AgentRunState.Failed)], new HashSet<string> { DistributionAgent });

        Assert.Equal((HealthLevel.Error, AgentRunState.Failed.Describe()), (publications[0].Health, publications[0].StateText));
        var subscription = Assert.Single(subscriptions);
        Assert.Equal(HealthLevel.Error, subscription.Health);
        Assert.Equal(AgentRunState.Failed.Describe(), subscription.StateText);
    }

    [Fact]
    public void Pausing_sends_no_alert_and_doesnt_say_that_a_problem_is_solved()
    {
        var monitor = new AlertMonitor();
        var options = new AlertOptions { IncludeWarnings = true };
        ReplicationOverview With(SubscriptionStatus subscription) => Overview([], [subscription]);

        Assert.Empty(monitor.Process(With(Subscription(AgentRunState.Idle)), options, DateTimeOffset.UnixEpoch));
        Assert.Empty(monitor.Process(With(Subscription(AgentRunState.Succeeded) with { AgentStopped = true }), options, DateTimeOffset.UnixEpoch.AddMinutes(1)));
        Assert.Single(monitor.Process(With(Subscription(AgentRunState.Failed)), options, DateTimeOffset.UnixEpoch.AddMinutes(2)));
        Assert.Empty(monitor.Process(With(Subscription(AgentRunState.Succeeded) with { AgentStopped = true }), options, DateTimeOffset.UnixEpoch.AddMinutes(3)));
    }

    [Fact]
    public void The_dashboard_doesnt_say_all_is_well_while_something_is_paused()
    {
        var running = Subscription(AgentRunState.Idle);
        var paused = Subscription(AgentRunState.Succeeded) with { AgentStopped = true };

        var some = Overview([], [running, paused]).Summarize();
        Assert.Equal(HealthLevel.Paused, some.Health);
        Assert.Equal("Running, with 1 paused", some.Headline);
        Assert.Equal((1, 0, 0, 1), (some.Healthy, some.Warnings, some.Errors, some.Paused));

        Assert.Equal("Replication is paused", Overview([], [paused]).Summarize().Headline);
        Assert.Equal("Running, with 1 warning", Overview([], [paused, Subscription(AgentRunState.Idle, warnings: 2)]).Summarize().Headline);
        Assert.Equal("2 problems need your attention", (Overview([], [paused, Subscription(AgentRunState.Failed)]) with
        {
            Problems = [new MonitorProblem(Guid.Empty, "SQL01", "The server can't be reached.")],
        }).Summarize().Headline);
        Assert.Equal((HealthLevel.Healthy, "Everything is running smoothly"), Summary(Overview([], [running])));
        Assert.Equal((HealthLevel.Unknown, "No replication yet"), Summary(ReplicationOverview.Empty));

        static (HealthLevel, string) Summary(ReplicationOverview overview) => (overview.Summarize().Health, overview.Summarize().Headline);
    }
}
