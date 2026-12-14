using SqlServerReplicator.Core.Models;

namespace SqlServerReplicator.Tests.Unit;

public class MonitoringDetailsTests
{
    private static TracerTokenSubscriber Arrived(string subscriber, int overall) => new(subscriber, "Db", overall - 1, overall);
    private static TracerTokenSubscriber Waiting(string subscriber) => new(subscriber, "Db", null, null);

    [Fact]
    public void Token_is_complete_once_every_expected_subscriber_has_it()
    {
        var token = new TracerTokenResult(1, 2, [Arrived("A", 3), Arrived("B", 5)]);

        Assert.True(token.IsComplete(2));
        Assert.False(token.IsComplete(3));
    }

    [Fact]
    public void Token_still_travelling_is_not_complete()
    {
        Assert.False(new TracerTokenResult(1, null, []).IsComplete(0));
        Assert.False(new TracerTokenResult(1, 2, [Arrived("A", 3), Waiting("B")]).IsComplete(2));
    }

    [Fact]
    public void Publication_without_subscribers_is_measured_up_to_the_distributor()
    {
        var token = new TracerTokenResult(1, 4, []);

        Assert.True(token.IsComplete(0));
        Assert.Contains("reach the distributor in 4 s", token.Summarize(0, TimeSpan.FromSeconds(6), gaveUp: false));
        Assert.Contains("no subscribers", token.Summarize(0, TimeSpan.FromSeconds(6), gaveUp: false));
    }

    [Fact]
    public void Summary_names_the_slowest_subscriber()
    {
        var token = new TracerTokenResult(1, 2, [Arrived("FAST", 3), Arrived("SLOW", 75)]);

        var summary = token.Summarize(2, TimeSpan.FromSeconds(80), gaveUp: false);

        Assert.Contains("up to 1 min 15 s", summary);
        Assert.Contains("SLOW.Db", summary);
    }

    [Fact]
    public void Summary_for_one_subscriber_gives_its_delay()
    {
        var token = new TracerTokenResult(1, 1, [Arrived("ONLY", 2)]);

        Assert.Equal("A change takes 2 s to reach the subscriber.", token.Summarize(1, TimeSpan.FromSeconds(4), gaveUp: false));
    }

    [Fact]
    public void Token_stuck_before_the_distributor_points_at_the_log_reader()
    {
        var token = new TracerTokenResult(1, null, []);

        Assert.Contains("Waiting for the token to reach the distributor", token.Summarize(1, TimeSpan.FromSeconds(10), gaveUp: false));
        Assert.Contains("Log Reader Agent", token.Summarize(1, TimeSpan.FromSeconds(90), gaveUp: true));
    }

    [Fact]
    public void Token_stuck_at_the_distributor_counts_the_subscribers_still_waiting()
    {
        var token = new TracerTokenResult(1, 2, [Arrived("A", 3), Waiting("B")]);

        Assert.Contains("on its way to the subscribers", token.Summarize(3, TimeSpan.FromSeconds(10), gaveUp: false));
        var summary = token.Summarize(3, TimeSpan.FromSeconds(90), gaveUp: true);
        Assert.StartsWith("2 subscribers haven't received the token after 1 min 30 s.", summary);
        Assert.Contains("Distribution Agents", summary);
    }

    [Fact]
    public void Steps_show_each_leg_and_what_is_missing()
    {
        var token = new TracerTokenResult(1, 2, [Arrived("A", 3), Waiting("B")]);

        var travelling = token.Describe("PUB", gaveUp: false);
        var final = token.Describe("PUB", gaveUp: true);

        Assert.Equal(["PUB → distributor", "→ A.Db", "→ B.Db"], travelling.Select(s => s.Label));
        Assert.Equal(["2 s", "3 s in total", "On its way…"], travelling.Select(s => s.Value));
        Assert.Equal([true, true, false], travelling.Select(s => s.HasArrived));
        Assert.Equal("Not arrived", final[2].Value);
    }

    [Theory]
    [InlineData(0, 0, "None: the subscriber is up to date")]
    [InlineData(1, 0, "1 command (about < 1 s to apply)")]
    [InlineData(12500, 125, "12,500 commands (about 2 min 5 s to apply)")]
    public void Pending_commands_read_naturally(long count, int seconds, string expected)
    {
        var previous = Thread.CurrentThread.CurrentCulture;
        Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        try
        {
            Assert.Equal(expected, new PendingCommands(count, seconds).Text);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    [Fact]
    public void History_entry_shows_the_error_before_the_comment()
    {
        var failed = new AgentHistoryEntry(DateTime.Now, AgentRunState.Failed, "Retrying", null, null, null, "Login failed");
        var fine = new AgentHistoryEntry(DateTime.Now, AgentRunState.Idle, "No replicated transactions are available.", null, null, null, null);

        Assert.Equal("Login failed", failed.Message);
        Assert.Equal(HealthLevel.Error, failed.Health);
        Assert.Equal("No replicated transactions are available.", fine.Message);
        Assert.Equal(HealthLevel.Healthy, fine.Health);
    }

    [Fact]
    public void Merge_session_lists_changes_both_ways_and_conflicts()
    {
        var quiet = new MergeSession(DateTime.Now, 3, AgentRunState.Succeeded, 2, 1, 0);
        var conflicted = new MergeSession(DateTime.Now, 3, AgentRunState.Succeeded, 2, 1, 1);

        Assert.Equal("↑ 2  ↓ 1", quiet.ChangesText);
        Assert.EndsWith("1 conflict", conflicted.ChangesText);
    }
}
