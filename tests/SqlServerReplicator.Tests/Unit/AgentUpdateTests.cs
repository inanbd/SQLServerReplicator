using SqlServerReplicator.Core.Updates;

namespace SqlServerReplicator.Tests.Unit;

/// <summary>When the Sync Agent on this computer is updated along with the app.</summary>
public class AgentUpdateTests
{
    [Theory]
    [InlineData("0.7.0", "0.6.1", false, true)]
    [InlineData("0.7.0", "0.7.0", false, false)]
    [InlineData("0.7.0", "0.10.0", false, false)] // Versions, not text.
    [InlineData("0.7.0", "0.7.0", true, true)]
    [InlineData("0.7.0", "0.8.0", true, false)] // Another copy of the app brought a newer one: the app is what's old.
    [InlineData("0.7.0", null, false, false)]
    [InlineData("0.7.0", null, true, true)]
    [InlineData(null, "0.6.1", true, false)]
    public void An_older_agent_and_one_that_speaks_another_protocol_need_it(string? bundled, string? installed, bool speaksAnotherProtocol, bool needed) =>
        Assert.Equal(needed, AgentUpdate.IsNeeded(bundled, installed, speaksAnotherProtocol));

    [Fact]
    public void The_app_starts_it_once_per_version()
    {
        Assert.True(Starts());
        Assert.True(Starts(askedFor: "0.6.1"));
        Assert.False(Starts(askedFor: "0.7.0"));
    }

    [Fact]
    public void The_app_leaves_it_alone_when_its_time_has_not_come()
    {
        Assert.False(Starts(installed: "0.7.0"));
        Assert.False(Starts(installed: "0.8.0"));
        Assert.False(Starts(installed: null));
        Assert.False(Starts(bundled: null));
        Assert.False(Starts(appUpdatesItself: false)); // A build folder.
        Assert.False(Starts(agentRuns: false)); // Someone stopped it.
        Assert.False(Starts(newerAppReady: true)); // The next version brings a newer agent.
    }

    private static bool Starts(
        string? bundled = "0.7.0", string? installed = "0.6.1", bool appUpdatesItself = true, bool agentRuns = true, bool newerAppReady = false, string? askedFor = null) =>
        AgentUpdate.StartsByItself(bundled, installed, appUpdatesItself, agentRuns, newerAppReady, askedFor);
}
