using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.Tests.Unit;

public class ScheduleTests
{
    private static string Render(AgentSchedule schedule, int onDemandType) =>
        StepFactory.Exec(TestData.Target(), "db", "test", schedule.ApplyTo(new ProcCall("sp_test"), onDemandType)).Sql;

    [Fact]
    public void Continuous_starts_with_SQL_Server_Agent()
    {
        var sql = Render(AgentSchedule.Continuous, 2);

        Assert.Contains("@frequency_type = 64", sql);
    }

    [Fact]
    public void Every_few_minutes_uses_the_minutes_unit()
    {
        var sql = Render(AgentSchedule.Every(15), 2);

        Assert.Contains("@frequency_type = 4", sql);
        Assert.Contains("@frequency_subday = 4", sql);
        Assert.Contains("@frequency_subday_interval = 15", sql);
    }

    [Fact]
    public void Whole_hours_use_the_hours_unit()
    {
        var sql = Render(AgentSchedule.Every(120), 2);

        Assert.Contains("@frequency_subday = 8", sql);
        Assert.Contains("@frequency_subday_interval = 2", sql);
        Assert.Equal("Every 2 hour(s)", AgentSchedule.Every(120).Describe());
    }

    [Fact]
    public void Daily_runs_once_at_the_given_time()
    {
        var sql = Render(AgentSchedule.DailyAtTime(new TimeOnly(2, 30)), 2);

        Assert.Contains("@frequency_type = 4", sql);
        Assert.Contains("@frequency_subday = 1", sql);
        Assert.Contains("@active_start_time_of_day = 23000", sql);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void On_demand_uses_the_procedure_specific_frequency_type(int onDemandType)
    {
        var sql = Render(AgentSchedule.OnDemand, onDemandType);

        Assert.Contains($"@frequency_type = {onDemandType},", sql);
    }

    [Fact]
    public void Interval_is_clamped_to_a_day()
    {
        Assert.Contains("@frequency_subday_interval = 24", Render(AgentSchedule.Every(5000), 2));
    }
}
