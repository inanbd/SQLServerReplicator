using System.Globalization;

namespace SqlServerReplicator.Core.Scripting;

public enum ScheduleKind
{
    /// <summary>The agent starts with SQL Server Agent and keeps running (lowest latency).</summary>
    Continuous,
    /// <summary>The agent runs every N minutes.</summary>
    EveryMinutes,
    /// <summary>The agent runs once a day at a set time.</summary>
    Daily,
    /// <summary>The agent only runs when started manually.</summary>
    OnDemand,
}

/// <summary>When a replication agent runs. Converts to SQL Server Agent schedule arguments.</summary>
public sealed record AgentSchedule(ScheduleKind Kind, int IntervalMinutes = 15, TimeOnly DailyAt = default)
{
    public static AgentSchedule Continuous { get; } = new(ScheduleKind.Continuous);
    public static AgentSchedule OnDemand { get; } = new(ScheduleKind.OnDemand);
    public static AgentSchedule Every(int minutes) => new(ScheduleKind.EveryMinutes, minutes);
    public static AgentSchedule DailyAtTime(TimeOnly time) => new(ScheduleKind.Daily, DailyAt: time);

    public string Describe() => Kind switch
    {
        ScheduleKind.Continuous => "Continuously",
        ScheduleKind.EveryMinutes => IntervalMinutes % 60 == 0
            ? $"Every {IntervalMinutes / 60} hour(s)"
            : $"Every {IntervalMinutes} minutes",
        ScheduleKind.Daily => $"Every day at {DailyAt.ToString("HH:mm", CultureInfo.InvariantCulture)}",
        ScheduleKind.OnDemand => "Only when started manually",
        _ => Kind.ToString(),
    };

    /// <summary>Adds the <c>@frequency_*</c> and <c>@active_*</c> arguments to a call.</summary>
    /// <param name="call">The procedure call.</param>
    /// <param name="onDemandType">The <c>frequency_type</c> value the procedure uses for "on demand".</param>
    internal ProcCall ApplyTo(ProcCall call, int onDemandType)
    {
        var (type, interval, relative, subday, subdayInterval, start) = Kind switch
        {
            ScheduleKind.Continuous => (64, 1, 1, 4, 5, 0),
            ScheduleKind.EveryMinutes => (4, 1, 1, 4, Math.Clamp(IntervalMinutes, 1, 1440), 0),
            ScheduleKind.Daily => (4, 1, 1, 1, 0, DailyAt.Hour * 10000 + DailyAt.Minute * 100 + DailyAt.Second),
            _ => (onDemandType, 0, 0, 0, 0, 0),
        };

        if (Kind == ScheduleKind.EveryMinutes && subdayInterval % 60 == 0 && subdayInterval >= 60)
        {
            // Express whole hours with the hours unit (8) so SQL Server Agent shows them nicely.
            subday = 8;
            subdayInterval /= 60;
        }

        return call
            .Arg("frequency_type", type)
            .Arg("frequency_interval", interval)
            .Arg("frequency_relative_interval", relative)
            .Arg("frequency_recurrence_factor", 0)
            .Arg("frequency_subday", subday)
            .Arg("frequency_subday_interval", subdayInterval)
            .Arg("active_start_time_of_day", start)
            .Arg("active_end_time_of_day", 235959)
            .Arg("active_start_date", 0)
            .Arg("active_end_date", 0);
    }
}

public enum AgentAccountMode
{
    /// <summary>Agents run as the SQL Server Agent service account. Simplest; fine for most single-domain setups.</summary>
    SqlAgentServiceAccount,
    /// <summary>Agents run under a dedicated Windows account (Microsoft's recommended practice).</summary>
    WindowsAccount,
}

/// <summary>The account replication agent jobs run under, and how they sign in to the publisher.</summary>
public sealed record AgentSecurity(AgentAccountMode Mode, string? Login = null, string? Password = null)
{
    public static AgentSecurity ServiceAccount { get; } = new(AgentAccountMode.SqlAgentServiceAccount);

    /// <summary>
    /// How agents that run at the distributor (Log Reader, Snapshot and push Merge Agents) connect to the
    /// publisher. Only matters with a remote distributor; a local distributor is the publisher itself.
    /// </summary>
    public ConnectionCredential PublisherConnection { get; init; } = ConnectionCredential.Impersonate;

    internal string? JobLogin => Mode == AgentAccountMode.WindowsAccount ? Login : null;
    internal string? JobPassword => Mode == AgentAccountMode.WindowsAccount ? Password : null;
    internal string PasswordLabel => $"Password for Windows account '{Login}' that runs the replication agents";

    /// <summary>Adds <c>@publisher_security_mode</c> (and the SQL login, if one is used) to an agent procedure call.</summary>
    internal ProcCall ApplyPublisherConnection(ProcCall call, string publisherName)
    {
        call.Arg("publisher_security_mode", PublisherConnection.SecurityMode);
        if (PublisherConnection.Mode == ConnectionCredentialMode.SqlLogin)
        {
            call.Arg("publisher_login", PublisherConnection.SqlLoginName)
                .Secret("publisher_password", PublisherConnection.SqlPassword,
                    $"Password for SQL login '{PublisherConnection.Login}' on publisher {publisherName}");
        }

        return call;
    }
}

public enum ConnectionCredentialMode
{
    /// <summary>Connect by impersonating the agent's Windows account.</summary>
    ImpersonateAgentAccount,
    /// <summary>Connect with a SQL Server login (required for Azure SQL Database subscribers).</summary>
    SqlLogin,
}

/// <summary>How an agent connects to another server (the subscriber, or the distributor for pull subscriptions).</summary>
public sealed record ConnectionCredential(ConnectionCredentialMode Mode, string? Login = null, string? Password = null)
{
    public static ConnectionCredential Impersonate { get; } = new(ConnectionCredentialMode.ImpersonateAgentAccount);

    internal int SecurityMode => Mode == ConnectionCredentialMode.SqlLogin ? 0 : 1;
    internal string? SqlLoginName => Mode == ConnectionCredentialMode.SqlLogin ? Login : null;
    internal string? SqlPassword => Mode == ConnectionCredentialMode.SqlLogin ? Password ?? string.Empty : null;
}
