using System.Globalization;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.App.ViewModels.Wizards;

public sealed record Choice<T>(T Value, string Title, string Description);

/// <summary>Edits when a replication agent runs.</summary>
public sealed partial class ScheduleEditor : ObservableObject
{
    private readonly Action _changed;

    public ScheduleEditor(string label, ScheduleKind initial, bool allowContinuous, Action changed, int minutes = 15, string dailyAt = "02:00")
    {
        Label = label;
        _changed = changed;
        var options = new List<Choice<ScheduleKind>>();
        if (allowContinuous)
        {
            options.Add(new(ScheduleKind.Continuous, "Continuously", "Changes arrive within seconds. Recommended for transactional replication."));
        }

        options.Add(new(ScheduleKind.EveryMinutes, "Every few minutes", "Runs on a repeating interval."));
        options.Add(new(ScheduleKind.Daily, "Once a day", "Runs at a set time, e.g. outside business hours."));
        options.Add(new(ScheduleKind.OnDemand, "Only when I start it", "Runs only when started from the app or SQL Server Agent."));
        Options = options;
        _kind = options.Any(o => o.Value == initial) ? initial : options[0].Value;
        _intervalMinutes = minutes;
        _dailyAt = dailyAt;
    }

    public string Label { get; }
    public IReadOnlyList<Choice<ScheduleKind>> Options { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowInterval), nameof(ShowDaily))]
    private ScheduleKind _kind;

    [ObservableProperty]
    private int _intervalMinutes;

    [ObservableProperty]
    private string _dailyAt;

    public bool ShowInterval => Kind == ScheduleKind.EveryMinutes;
    public bool ShowDaily => Kind == ScheduleKind.Daily;

    public string? Problem => Kind switch
    {
        ScheduleKind.EveryMinutes when IntervalMinutes is < 1 or > 1440 => $"{Label}: enter an interval between 1 and 1440 minutes.",
        ScheduleKind.Daily when !TryParseTime(out _) => $"{Label}: enter the time as HH:mm, for example 02:30.",
        _ => null,
    };

    public AgentSchedule ToSchedule() => Kind switch
    {
        ScheduleKind.EveryMinutes => AgentSchedule.Every(IntervalMinutes),
        ScheduleKind.Daily => AgentSchedule.DailyAtTime(TryParseTime(out var t) ? t : new TimeOnly(2, 0)),
        ScheduleKind.OnDemand => AgentSchedule.OnDemand,
        _ => AgentSchedule.Continuous,
    };

    private bool TryParseTime(out TimeOnly time) =>
        TimeOnly.TryParseExact(DailyAt?.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    partial void OnKindChanged(ScheduleKind value) => _changed();
    partial void OnIntervalMinutesChanged(int value) => _changed();
    partial void OnDailyAtChanged(string value) => _changed();
}

/// <summary>Edits the Windows account replication agents run under.</summary>
public sealed partial class AgentAccountEditor(Action changed) : ObservableObject
{
    public IReadOnlyList<Choice<AgentAccountMode>> Options { get; } =
    [
        new(AgentAccountMode.SqlAgentServiceAccount, "SQL Server Agent service account",
            "Simplest. The agents use the account SQL Server Agent runs as. Fine when all servers trust that account."),
        new(AgentAccountMode.WindowsAccount, "A dedicated Windows account",
            "Microsoft's recommended practice. Enter a domain account (DOMAIN\\user) that has access to the servers and the snapshot folder."),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCredentials))]
    private AgentAccountMode _mode = AgentAccountMode.SqlAgentServiceAccount;

    [ObservableProperty]
    private string? _login;

    [ObservableProperty]
    private string? _password;

    public bool ShowCredentials => Mode == AgentAccountMode.WindowsAccount;

    /// <summary>
    /// The publisher's remote distributor, or null. With a remote distributor the Log Reader and Snapshot
    /// Agents run there and sign in to the publisher over the network, so how they sign in can be chosen.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPublisherConnection), nameof(PublisherConnectionHint))]
    private string? _remoteDistributor;

    public bool ShowPublisherConnection => RemoteDistributor is not null;

    public string? PublisherConnectionHint => RemoteDistributor is null
        ? null
        : $"The publisher uses the distributor on {RemoteDistributor}, so the agents sign in to the publisher over the network, separately from the distributor.";

    public ConnectionCredentialEditor PublisherConnection { get; } = new("Connection to the publisher",
        "Needed when the agents on the distributor can't sign in to the publisher with Windows authentication, for example across untrusted domains or with SQL Server on Linux.",
        changed);

    public string? Problem => Mode == AgentAccountMode.WindowsAccount && (string.IsNullOrWhiteSpace(Login) || !Login.Contains('\\'))
        ? "Agent account: enter the Windows account as DOMAIN\\user."
        : Mode == AgentAccountMode.WindowsAccount && string.IsNullOrEmpty(Password)
            ? "Agent account: enter the password for the Windows account."
            : ShowPublisherConnection ? PublisherConnection.Problem : null;

    public AgentSecurity ToSecurity() => (Mode == AgentAccountMode.WindowsAccount
        ? new AgentSecurity(AgentAccountMode.WindowsAccount, Login!.Trim(), Password)
        : AgentSecurity.ServiceAccount) with
    {
        PublisherConnection = ShowPublisherConnection ? PublisherConnection.ToCredential() : ConnectionCredential.Impersonate,
    };

    partial void OnModeChanged(AgentAccountMode value) => changed();
    partial void OnLoginChanged(string? value) => changed();
    partial void OnPasswordChanged(string? value) => changed();
    partial void OnRemoteDistributorChanged(string? value) => changed();
}

/// <summary>Edits how an agent signs in to another server (Windows impersonation or a SQL login).</summary>
public sealed partial class ConnectionCredentialEditor(string label, string sqlLoginReason, Action changed) : ObservableObject
{
    public string Label { get; } = label;

    public IReadOnlyList<Choice<ConnectionCredentialMode>> Options { get; } =
    [
        new(ConnectionCredentialMode.ImpersonateAgentAccount, "Use the agent's Windows account",
            "The agent connects as the account chosen above. No password is stored."),
        new(ConnectionCredentialMode.SqlLogin, "Use a SQL Server login",
            sqlLoginReason),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCredentials))]
    private ConnectionCredentialMode _mode = ConnectionCredentialMode.ImpersonateAgentAccount;

    [ObservableProperty]
    private string? _login;

    [ObservableProperty]
    private string? _password;

    /// <summary>Set when a SQL login is mandatory (e.g. Azure SQL Database subscribers).</summary>
    [ObservableProperty]
    private string? _requiredReason;

    public bool ShowCredentials => Mode == ConnectionCredentialMode.SqlLogin;

    public string? Problem =>
        RequiredReason is not null && Mode != ConnectionCredentialMode.SqlLogin ? $"{Label}: {RequiredReason}" :
        Mode == ConnectionCredentialMode.SqlLogin && string.IsNullOrWhiteSpace(Login) ? $"{Label}: enter the SQL Server login." :
        Mode == ConnectionCredentialMode.SqlLogin && string.IsNullOrEmpty(Password) ? $"{Label}: enter the login's password." :
        null;

    public ConnectionCredential ToCredential() => Mode == ConnectionCredentialMode.SqlLogin
        ? new ConnectionCredential(ConnectionCredentialMode.SqlLogin, Login!.Trim(), Password)
        : ConnectionCredential.Impersonate;

    partial void OnModeChanged(ConnectionCredentialMode value) => changed();
    partial void OnLoginChanged(string? value) => changed();
    partial void OnPasswordChanged(string? value) => changed();

    partial void OnRequiredReasonChanged(string? value)
    {
        if (value is not null)
        {
            Mode = ConnectionCredentialMode.SqlLogin;
        }

        changed();
    }
}
