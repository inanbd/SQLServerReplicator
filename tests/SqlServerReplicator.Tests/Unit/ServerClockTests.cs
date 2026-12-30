using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.Tests.Unit;

/// <summary>Replication's own times are the server's local ones; <see cref="ServerClock"/> says which moment they mean.</summary>
public class ServerClockTests
{
    // Eastern time: UTC-5 in winter and UTC-4 from March 8 until November 1, 2026 at 2:00.
    private const string Eastern = "Eastern Standard Time";
    private static readonly DateTimeOffset Winter = new(2026, 12, 29, 12, 0, 0, TimeSpan.FromHours(-5));

    [Fact]
    public void A_time_belongs_to_the_servers_zone_not_to_this_computers()
    {
        var clock = new ServerClock(new DateTimeOffset(2026, 12, 29, 17, 0, 0, TimeSpan.FromHours(9)), "Tokyo Standard Time");

        Assert.Equal(new DateTimeOffset(2026, 12, 29, 7, 55, 0, TimeSpan.Zero), clock.At(new DateTime(2026, 12, 29, 16, 55, 0))!.Value.ToUniversalTime());
        Assert.Equal(new DateTimeOffset(2026, 12, 29, 7, 55, 0, TimeSpan.Zero), clock.At(new DateTime(2026, 12, 29, 16, 55, 0, DateTimeKind.Local)));
        Assert.Null(clock.At(null));
    }

    [Fact]
    public void A_time_from_before_the_clocks_changed_keeps_the_offset_of_then()
    {
        var clock = new ServerClock(Winter, Eastern);

        Assert.Equal(TimeSpan.FromHours(-5), clock.At(new DateTime(2026, 12, 29, 11, 0, 0))!.Value.Offset);
        Assert.Equal(TimeSpan.FromHours(-4), clock.At(new DateTime(2026, 10, 30, 11, 0, 0))!.Value.Offset);
    }

    [Fact]
    public void The_hour_that_comes_twice_is_the_latest_one_that_has_been()
    {
        var recorded = new DateTime(2026, 11, 1, 1, 30, 0);

        // Still in the first of the two hours, so the second 1:30 is yet to come.
        Assert.Equal(TimeSpan.FromHours(-4), new ServerClock(new DateTimeOffset(2026, 11, 1, 1, 45, 0, TimeSpan.FromHours(-4)), Eastern).At(recorded)!.Value.Offset);
        Assert.Equal(TimeSpan.FromHours(-5), new ServerClock(new DateTimeOffset(2026, 11, 1, 1, 45, 0, TimeSpan.FromHours(-5)), Eastern).At(recorded)!.Value.Offset);
        Assert.Equal(TimeSpan.FromHours(-5), new ServerClock(Winter, Eastern).At(recorded)!.Value.Offset);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("No Such Time")]
    [InlineData("Tokyo Standard Time")] // a name that doesn't fit the server's clock
    public void Without_a_usable_zone_the_servers_present_offset_is_used(string? zone)
    {
        var clock = new ServerClock(Winter, zone);

        Assert.Equal(TimeSpan.FromHours(-5), clock.At(new DateTime(2026, 12, 29, 11, 0, 0))!.Value.Offset);
        Assert.Equal(TimeSpan.FromHours(-5), clock.At(new DateTime(2026, 10, 30, 11, 0, 0))!.Value.Offset);
    }

    [Fact]
    public void The_registry_may_leave_rubbish_after_the_name()
    {
        var clock = new ServerClock(Winter, Eastern + "\0dard Time\0");

        Assert.Equal(TimeSpan.FromHours(-4), clock.At(new DateTime(2026, 10, 30, 11, 0, 0))!.Value.Offset);
    }
}
