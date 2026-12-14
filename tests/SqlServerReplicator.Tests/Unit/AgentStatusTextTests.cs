using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.Tests.Unit;

public sealed class AgentStatusTextTests
{
    private static readonly Guid SourceId = Guid.NewGuid();
    private static readonly Guid DestinationId = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 3, 10, 12, 0, 0, TimeSpan.Zero);

    private static SyncGroup Group(bool paused = false, params SyncMember[] members) => new()
    {
        Name = "Orders",
        SourceServerId = SourceId,
        SourceDatabase = "Shop",
        Tables = [new ArticleSelection("dbo", "Orders")],
        Members = members,
        IsPaused = paused,
    };

    private static AgentMemberStatus Member(SyncMemberState state, int failures = 0, bool running = false, string? error = null) => new()
    {
        MemberId = Guid.NewGuid(),
        State = state,
        ConsecutiveFailures = failures,
        IsRunning = running,
        LastError = error,
    };

    [Fact]
    public void One_failure_is_a_warning_and_two_are_an_error()
    {
        var group = Group();
        Assert.Equal(HealthLevel.Healthy, AgentStatusText.Health(group, Member(SyncMemberState.Ready)));
        Assert.Equal(HealthLevel.Warning, AgentStatusText.Health(group, Member(SyncMemberState.Ready, failures: 1)));
        Assert.Equal(HealthLevel.Error, AgentStatusText.Health(group, Member(SyncMemberState.Ready, failures: 2)));
        Assert.Equal(HealthLevel.Error, AgentStatusText.Health(group, Member(SyncMemberState.NeedsReinitialization)));
        Assert.Equal("The last sync failed", AgentStatusText.State(group, Member(SyncMemberState.Ready, failures: 1)));
        Assert.Equal("Must be copied again", AgentStatusText.State(group, Member(SyncMemberState.NeedsReinitialization)));
    }

    [Fact]
    public void Paused_and_waiting_destinations_are_neither_good_nor_bad()
    {
        Assert.Equal(HealthLevel.Unknown, AgentStatusText.Health(Group(paused: true), Member(SyncMemberState.Ready, failures: 3)));
        Assert.Equal("Paused", AgentStatusText.State(Group(paused: true), Member(SyncMemberState.Ready)));
        Assert.Equal(HealthLevel.Unknown, AgentStatusText.Health(Group(), Member(SyncMemberState.Initializing)));
        Assert.Equal("Waiting for its first copy", AgentStatusText.State(Group(), Member(SyncMemberState.Initializing)));

        var copying = Member(SyncMemberState.Initializing, running: true) with { Activity = "Copying dbo.Orders (1 of 1)" };
        Assert.Equal(HealthLevel.Healthy, AgentStatusText.Health(Group(), copying));
        Assert.Equal("Copying dbo.Orders (1 of 1)", AgentStatusText.State(Group(), copying));
    }

    [Fact]
    public void Destinations_name_the_servers_and_carry_the_error()
    {
        var member = new SyncMember { ServerId = DestinationId, Database = "ShopCopy", State = SyncMemberState.Ready };
        var group = Group(false, member);
        var report = Member(SyncMemberState.Ready, failures: 2, error: "Login failed") with { MemberId = member.Id };
        var status = new AgentStatus(
            new AgentInfo { Version = "0.3.0", MachineName = "PC", Account = "SYSTEM", StartedUtc = Now },
            [new AgentGroupStatus(group, [report])],
            [new AgentServer(SourceId, "SQL01", "sql01", AuthenticationKind.SqlLogin, "sync"), new AgentServer(DestinationId, "SQL02", "sql02", AuthenticationKind.Windows, null)]);

        var destination = Assert.Single(AgentStatusText.Destinations(status));
        Assert.Equal(group.Id, destination.GroupId);
        Assert.Equal(member.Id, destination.MemberId);
        Assert.Equal("SQL01 / Shop", destination.Source);
        Assert.Equal("SQL02 / ShopCopy", destination.Destination);
        Assert.Equal(HealthLevel.Error, destination.Health);
        Assert.Equal("Login failed", destination.Error);

        // A member the agent hasn't reported on yet still shows, from the group's own record.
        var quiet = new AgentStatus(status.Agent, [new AgentGroupStatus(group, [])], status.Servers);
        Assert.Equal("Up to date", Assert.Single(AgentStatusText.Destinations(quiet)).StateText);
    }

    [Fact]
    public void Times_are_described_in_plain_words()
    {
        Assert.Equal("never", AgentStatusText.Ago(null, Now));
        Assert.Equal("just now", AgentStatusText.Ago(Now.AddSeconds(-10), Now));
        Assert.Equal("a minute ago", AgentStatusText.Ago(Now.AddSeconds(-70), Now));
        Assert.Equal("25 minutes ago", AgentStatusText.Ago(Now.AddMinutes(-25), Now));
        Assert.Equal("3 hours ago", AgentStatusText.Ago(Now.AddHours(-3), Now));
        Assert.Equal("now", AgentStatusText.Until(Now, Now));
        Assert.Equal("in 20 seconds", AgentStatusText.Until(Now.AddSeconds(20), Now));
        Assert.Equal("in 5 minutes", AgentStatusText.Until(Now.AddMinutes(5), Now));
        Assert.Equal("not scheduled", AgentStatusText.Until(null, Now));
    }
}
