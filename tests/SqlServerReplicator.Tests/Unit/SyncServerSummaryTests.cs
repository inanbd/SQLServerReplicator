using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.Tests.Unit;

public sealed class SyncServerSummaryTests
{
    private static SyncListEntry Destination(
        string database, SyncMemberState state = SyncMemberState.Ready, int failures = 0, bool paused = false, bool memberPaused = false, bool running = false)
    {
        var member = new SyncMember { ServerId = Guid.NewGuid(), Database = $"{database}Copy", IsPaused = memberPaused };
        var group = new SyncGroup
        {
            Name = $"{database} sync",
            SourceServerId = Guid.NewGuid(),
            SourceDatabase = database,
            Tables = [new ArticleSelection("dbo", "Orders")],
            Members = [member],
            IsPaused = paused,
        };
        return SyncListEntry.Of(group, new AgentMemberStatus { MemberId = member.Id, State = state, ConsecutiveFailures = failures, IsRunning = running });
    }

    [Fact]
    public void A_healthy_server_stays_folded_and_says_so()
    {
        var summary = SyncServerSummary.Of([Destination("Shop"), Destination("Stock"), Destination("Staff", running: true)]);

        Assert.Equal("3 databases", summary.CountText);
        Assert.Equal(new HealthBadge(HealthLevel.Healthy, "Healthy"), summary.Badge);
        Assert.Equal("3 healthy", summary.Detail);
        Assert.False(summary.StartsOpen);
    }

    [Fact]
    public void The_badge_shows_the_worst_and_the_detail_shows_everything()
    {
        var summary = SyncServerSummary.Of(
        [
            Destination("Shop", SyncMemberState.NeedsReinitialization),
            Destination("Stock", failures: 1),
            Destination("Staff", failures: 1),
            Destination("Archive", paused: true),
            Destination("New", SyncMemberState.Initializing),
            Destination("Web"),
        ]);

        Assert.Equal(new HealthBadge(HealthLevel.Error, "1 error"), summary.Badge);
        Assert.Equal("1 error, 2 warnings, 1 not started, 1 paused, 1 healthy", summary.Detail);
        Assert.True(summary.StartsOpen);
    }

    [Fact]
    public void Only_problems_and_first_copies_open_a_server()
    {
        Assert.True(SyncServerSummary.Of([Destination("Shop", failures: 1)]).StartsOpen);
        Assert.True(SyncServerSummary.Of([Destination("Shop", SyncMemberState.Initializing)]).StartsOpen);
        Assert.True(SyncServerSummary.Of([Destination("Shop", SyncMemberState.Initializing, running: true)]).StartsOpen);

        // Paused on purpose isn't a problem, whatever it would be otherwise.
        Assert.False(SyncServerSummary.Of([Destination("Shop", failures: 3, paused: true)]).StartsOpen);
        Assert.False(SyncServerSummary.Of([Destination("Shop", SyncMemberState.Initializing, memberPaused: true)]).StartsOpen);
    }

    [Fact]
    public void Servers_with_errors_come_before_those_with_warnings_and_the_rest()
    {
        var error = SyncServerSummary.Of([Destination("A", failures: 2), Destination("B")]);
        var warning = SyncServerSummary.Of([Destination("A", failures: 1), Destination("B", failures: 1)]);
        var paused = SyncServerSummary.Of([Destination("A", paused: true)]);
        var healthy = SyncServerSummary.Of([Destination("A")]);

        Assert.True(error.Rank < warning.Rank);
        Assert.True(warning.Rank < healthy.Rank);
        Assert.Equal(healthy.Rank, paused.Rank);
    }

    [Fact]
    public void Paused_says_how_many_unless_it_is_all()
    {
        Assert.Equal("Paused", SyncServerSummary.Of([Destination("A", paused: true), Destination("B", memberPaused: true)]).Badge.Text);
        Assert.Equal("1 paused", SyncServerSummary.Of([Destination("A", paused: true), Destination("B")]).Badge.Text);
    }

    [Fact]
    public void Databases_are_counted_once_however_many_destinations_they_have()
    {
        Assert.Equal("1 database", SyncServerSummary.Of([Destination("Shop")]).CountText);
        Assert.Equal("1 database, 2 destinations", SyncServerSummary.Of([Destination("Shop"), Destination("SHOP")]).CountText);
        Assert.Equal("2 databases, 3 destinations", SyncServerSummary.Of([Destination("Shop"), Destination("Shop"), Destination("Stock")]).CountText);
    }

    [Fact]
    public void Databases_on_SQL_Server_replication_count_like_the_others()
    {
        var summary = SyncServerSummary.Of([Destination("Shop"), new SyncListEntry("Sales", HealthLevel.Error), new SyncListEntry("Stock", HealthLevel.Unknown)]);

        Assert.Equal("3 databases", summary.CountText);
        Assert.Equal("1 error, 1 not started, 1 healthy", summary.Detail);

        // Its agent hasn't run yet: nothing is being copied that could be followed.
        Assert.False(SyncServerSummary.Of([new SyncListEntry("Stock", HealthLevel.Unknown)]).StartsOpen);
    }

    [Fact]
    public void The_filter_picks_by_health()
    {
        HealthLevel[] all = [HealthLevel.Healthy, HealthLevel.Warning, HealthLevel.Error, HealthLevel.Unknown, HealthLevel.Paused];

        Assert.Equal(all, all.Where(h => SyncListFilter.All.Shows(h)));
        Assert.Equal([HealthLevel.Warning, HealthLevel.Error], all.Where(h => SyncListFilter.NeedsAttention.Shows(h)));
        Assert.Equal([HealthLevel.Paused], all.Where(h => SyncListFilter.Paused.Shows(h)));
    }

    [Fact]
    public void Names_are_ordered_with_numbers_by_value()
    {
        string[] names = ["store-1-10", "north-2", "STORE-1-9", "store-1-2", "office"];
        Assert.Equal(["north-2", "office", "store-1-2", "STORE-1-9", "store-1-10"], names.Order(SyncList.Names));
    }
}
