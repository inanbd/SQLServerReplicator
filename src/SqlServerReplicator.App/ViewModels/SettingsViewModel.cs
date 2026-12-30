using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using SqlServerReplicator.App.ViewModels.Wizards;
using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Alerts;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.Storage;

namespace SqlServerReplicator.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject, IPageViewModel
{
    private readonly AppSettings _settings;
    private readonly ThemeService _theme;
    private readonly OverviewState _overview;
    private readonly WizardLauncher _launcher;
    private readonly DialogService _dialogs;
    private readonly AgentPackageService _packages;
    private readonly QuickActions _actions;
    private bool _loading;

    public SettingsViewModel(
        AppSettings settings,
        ThemeService theme,
        OverviewState overview,
        AppDatabase database,
        AlertService alerts,
        WizardLauncher launcher,
        SyncAgentService agent,
        AgentDirectory agents,
        AgentPackageService packages,
        QuickActions actions,
        SetupExportViewModel transfer,
        UpdateService updates,
        AgentUpdateService agentUpdate,
        DialogService dialogs)
    {
        _settings = settings;
        _theme = theme;
        _overview = overview;
        _launcher = launcher;
        _dialogs = dialogs;
        _packages = packages;
        _actions = actions;
        Alerts = alerts;
        Agent = agent;
        Agents = agents;
        Transfer = transfer;
        Updates = updates;
        AgentUpdate = agentUpdate;
        DataFolder = Path.GetDirectoryName(database.DatabasePath) ?? string.Empty;

        // The icon's menu can change it too.
        settings.StartWithWindowsChanged += (_, _) =>
        {
            var loading = _loading;
            _loading = true;
            StartWithWindows = settings.StartWithWindows;
            _loading = loading;
        };
    }

    /// <summary>Opens the app in the notification area at sign-in, so its icon is there whenever the Sync Agent runs.</summary>
    [ObservableProperty]
    private bool _startWithWindows;

    async partial void OnStartWithWindowsChanged(bool value)
    {
        if (!_loading && value != _settings.StartWithWindows)
        {
            await _settings.SetStartWithWindowsAsync(value);
        }
    }

    /// <summary>For the status of the last alert email.</summary>
    public AlertService Alerts { get; }

    /// <summary>The Sync Agent's state and the outcome of the last install, start or removal.</summary>
    public SyncAgentService Agent { get; }

    /// <summary>The Sync Agents on other servers, managed through control databases.</summary>
    public AgentDirectory Agents { get; }

    /// <summary>Saving this app's setup to a file, and importing one.</summary>
    public SetupExportViewModel Transfer { get; }

    /// <summary>New versions of this app: checking, downloading and restarting to apply them.</summary>
    public UpdateService Updates { get; }

    /// <summary>The Sync Agent's part of the update, which follows the app's by itself.</summary>
    public AgentUpdateService AgentUpdate { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdateSourceProblem))]
    private string _updateSourceText = string.Empty;

    [ObservableProperty]
    private bool _checkForUpdatesAutomatically;

    [ObservableProperty]
    private string? _updateSourceMessage;

    public string? UpdateSourceProblem => Core.Updates.UpdateSource.Problem(UpdateSourceText);

    public string UpdateSourceHint => UpdateService.BuiltInSource is { } builtIn
        ? $"Leave it empty to use the location this copy was installed with: {builtIn}"
        : $"The web address or folder new releases are published to, for example {Core.Updates.UpdateSource.Example}.";

    public IReadOnlyList<Choice<EmailSecurity>> SecurityOptions { get; } =
    [
        new(EmailSecurity.Auto, "Automatic", "Encrypts whenever the server offers it."),
        new(EmailSecurity.StartTls, "STARTTLS (usually port 587)", string.Empty),
        new(EmailSecurity.SslOnConnect, "SSL/TLS (usually port 465)", string.Empty),
        new(EmailSecurity.None, "None (trusted relay only)", string.Empty),
    ];

    [ObservableProperty]
    private bool _desktopNotifications;

    [ObservableProperty]
    private bool _includeWarnings;

    [ObservableProperty]
    private bool _includeRecoveries;

    [ObservableProperty]
    private bool _keepRunningInBackground;

    [ObservableProperty]
    private bool _sendEmail;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmailProblem))]
    private string _emailHost = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmailProblem))]
    private string _emailPort = "587";

    [ObservableProperty]
    private EmailSecurity _emailSecurity;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmailProblem))]
    private string? _emailUserName;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmailProblem))]
    private string? _emailPassword;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmailProblem))]
    private string _emailFrom = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmailProblem))]
    private string _emailTo = string.Empty;

    /// <summary>What happened to the last save or test of the email settings.</summary>
    [ObservableProperty]
    private string? _emailMessage;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendTestEmailCommand))]
    private bool _isSendingTestEmail;

    /// <summary>Alerts are found during status refreshes, so they need automatic refresh.</summary>
    public bool AutoRefreshOff => RefreshSeconds == 0;

    public string? EmailProblem => ReadEmailFields() is { } settings ? settings.Problem : "The port must be a number from 1 to 65535.";

    private EmailSettings? ReadEmailFields() =>
        int.TryParse(EmailPort, NumberStyles.Integer, CultureInfo.CurrentCulture, out var port)
            ? new EmailSettings
            {
                Host = EmailHost.Trim(),
                Port = port,
                Security = EmailSecurity,
                UserName = string.IsNullOrWhiteSpace(EmailUserName) ? null : EmailUserName.Trim(),
                Password = EmailPassword,
                From = EmailFrom.Trim(),
                To = EmailTo.Trim(),
            }
            : null;

    public IReadOnlyList<Choice<AppTheme>> Themes { get; } =
    [
        new(AppTheme.System, "Use Windows setting", string.Empty),
        new(AppTheme.Light, "Light", string.Empty),
        new(AppTheme.Dark, "Dark", string.Empty),
    ];

    public IReadOnlyList<Choice<int>> RefreshIntervals { get; } =
    [
        new(15, "Every 15 seconds", string.Empty),
        new(30, "Every 30 seconds", string.Empty),
        new(60, "Every minute", string.Empty),
        new(300, "Every 5 minutes", string.Empty),
        new(0, "Only when I click Refresh", string.Empty),
    ];

    [ObservableProperty]
    private AppTheme _selectedTheme;

    [ObservableProperty]
    private int _refreshSeconds;

    public string DataFolder { get; }

    public string Version => SetupService.AppVersion;

    public async Task OnNavigatedToAsync()
    {
        LoadSettings();
        await Agents.RefreshAsync();
        Transfer.Refresh();
    }

    private void LoadSettings()
    {
        _loading = true;
        SelectedTheme = _settings.Theme;
        RefreshSeconds = _settings.RefreshSeconds;
        var alerts = _settings.Alerts;
        DesktopNotifications = alerts.DesktopNotifications;
        IncludeWarnings = alerts.IncludeWarnings;
        IncludeRecoveries = alerts.IncludeRecoveries;
        KeepRunningInBackground = alerts.KeepRunningInBackground;
        SendEmail = alerts.SendEmail;
        EmailHost = alerts.Email.Host;
        EmailPort = alerts.Email.Port.ToString(CultureInfo.CurrentCulture);
        EmailSecurity = alerts.Email.Security;
        EmailUserName = alerts.Email.UserName;
        EmailPassword = alerts.Email.Password;
        EmailFrom = alerts.Email.From;
        EmailTo = alerts.Email.To;
        EmailMessage = null;
        UpdateSourceText = _settings.UpdateSource ?? UpdateService.BuiltInSource ?? string.Empty;
        UpdateSourceMessage = null;
        CheckForUpdatesAutomatically = _settings.CheckForUpdatesAutomatically;
        StartWithWindows = _settings.StartWithWindows;
        _loading = false;
    }

    async partial void OnCheckForUpdatesAutomaticallyChanged(bool value)
    {
        if (!_loading)
        {
            await Updates.SetAutomaticAsync(value);
        }
    }

    [RelayCommand]
    private async Task SaveUpdateSourceAsync()
    {
        if (UpdateSourceProblem is { } problem)
        {
            UpdateSourceMessage = problem;
            return;
        }

        var text = UpdateSourceText.Trim();
        var source = text.Length == 0 || text == UpdateService.BuiltInSource ? null : text;
        await Updates.SetSourceAsync(source);
        UpdateSourceText = Updates.Source ?? string.Empty;
        UpdateSourceMessage = Updates.Source is null ? "Saved. With no location, the app doesn't look for updates." : "Saved.";
    }

    [RelayCommand]
    private Task CheckForUpdatesAsync() => Updates.CheckAsync(quiet: false);

    [RelayCommand]
    private void RestartToUpdate()
    {
        if (_dialogs.Confirm("Restart to update",
                $"SQL Server Replicator closes, updates to version {Updates.AvailableVersion} and opens again. Replication keeps running while it does." +
                (Agent.IsServiceRunning ? "\n\nIt then updates the Sync Agent on this computer: Windows asks for administrator permission, and sync groups carry on after a moment." : string.Empty),
                "Restart now") && !Updates.RestartToUpdate())
        {
            _dialogs.ShowMessage("Still working", "The app is making changes on your servers. Wait until it's done, then restart it to update.");
        }
    }

    partial void OnDesktopNotificationsChanged(bool value) => SaveToggles();

    partial void OnIncludeWarningsChanged(bool value) => SaveToggles();

    partial void OnIncludeRecoveriesChanged(bool value) => SaveToggles();

    partial void OnKeepRunningInBackgroundChanged(bool value) => SaveToggles();

    partial void OnSendEmailChanged(bool value)
    {
        if (!_loading && value && _settings.Alerts.Email.Problem is { } problem)
        {
            EmailMessage = $"Fill in the email settings below and save them. {problem}";
        }

        SaveToggles();
    }

    /// <summary>Switches take effect at once; the email fields wait for "Save" so half-typed values aren't used.</summary>
    private async void SaveToggles()
    {
        if (_loading)
        {
            return;
        }

        await _settings.SetAlertsAsync(_settings.Alerts with
        {
            DesktopNotifications = DesktopNotifications,
            IncludeWarnings = IncludeWarnings,
            IncludeRecoveries = IncludeRecoveries,
            KeepRunningInBackground = KeepRunningInBackground,
            SendEmail = SendEmail,
        });
    }

    [RelayCommand]
    private async Task SaveEmailAsync()
    {
        if (ReadEmailFields() is not { } email || email.Problem is not null)
        {
            EmailMessage = EmailProblem;
            return;
        }

        await _settings.SetAlertsAsync(_settings.Alerts with { Email = email });
        EmailMessage = SendEmail
            ? $"Saved. Alerts will be emailed to {string.Join(", ", email.Recipients)}."
            : "Saved. Turn on \u201cEmail alerts from this app\u201d to use them.";
    }

    private bool CanSendTestEmail() => !IsSendingTestEmail;

    [RelayCommand(CanExecute = nameof(CanSendTestEmail))]
    private async Task SendTestEmailAsync()
    {
        if (ReadEmailFields() is not { } email || email.Problem is not null)
        {
            EmailMessage = EmailProblem;
            return;
        }

        IsSendingTestEmail = true;
        EmailMessage = "Sending…";
        try
        {
            var error = await Alerts.SendTestEmailAsync(email);
            EmailMessage = error is null
                ? $"Test email sent to {string.Join(", ", email.Recipients)}. If it doesn't arrive, check the spam folder."
                : $"The test email couldn't be sent. {error}";
        }
        finally
        {
            IsSendingTestEmail = false;
        }
    }

    [RelayCommand]
    private void ShowTestNotification() => Alerts.ShowTestNotification();

    [RelayCommand]
    private Task SetUpServerAlertsAsync() => _launcher.SetUpServerAlertsAsync();

    async partial void OnSelectedThemeChanged(AppTheme value)
    {
        if (_loading)
        {
            return;
        }

        _theme.Apply(value, Application.Current.MainWindow);
        await _settings.SetThemeAsync(value);
    }

    async partial void OnRefreshSecondsChanged(int value)
    {
        OnPropertyChanged(nameof(AutoRefreshOff));
        if (_loading)
        {
            return;
        }

        _overview.SetAutoRefresh(value);
        await _settings.SetRefreshSecondsAsync(value);
    }

    [RelayCommand]
    private Task CheckAgentAsync() => Agent.RefreshAsync();

    [RelayCommand]
    private Task InstallAgentAsync() => Agent.InstallAsync();

    [RelayCommand]
    private Task ReinstallAgentAsync() => Agent.InstallAsync();

    [RelayCommand]
    private Task FinishUpdateAsync() => AgentUpdate.FinishAsync();

    [RelayCommand]
    private Task StartAgentAsync() => Agent.StartAsync();

    [RelayCommand]
    private async Task RemoveAgentAsync()
    {
        await Agent.RefreshAsync();
        int? groups = Agent.Status?.Groups.Count;
        var message = groups switch
        {
            null => "The agent doesn't answer now, so the app can't tell whether it has sync groups. Any it has stop syncing. The databases are left as they are.",
            0 => "The service and its files are removed from this computer. You can install it again at any time.",
            1 => "Its sync group stops syncing. The databases are left as they are.",
            _ => $"Its {groups} sync groups stop syncing. The databases are left as they are.",
        };
        if (!_dialogs.Confirm("Remove the Sync Agent?", message, "Remove", destructive: true))
        {
            return;
        }

        // With no groups there's nothing worth keeping. Otherwise, and when the agent can't say, the user chooses:
        // keeping the groups and their saved sign-ins lets a reinstall carry on where it stopped.
        var removeData = groups == 0 || _dialogs.Choose(
            "Also delete the sync groups?",
            "Delete the agent's sync groups and the sign-ins it saved for them? Keep them to pick up where you left off after installing the agent again.",
            "Delete them",
            "Keep them",
            destructive: true);
        await Agent.RemoveAsync(removeData);
        await _overview.RefreshAsync();
    }

    [RelayCommand]
    private Task AddRemoteAgentAsync() => _launcher.AddRemoteAgentAsync();

    [RelayCommand]
    private Task CheckRemoteAgentAsync(RemoteAgentHandle agent) => agent.RefreshAsync();

    [RelayCommand]
    private Task SaveAgentPackageAsync(RemoteAgentHandle agent) => _packages.SaveAsync(agent);

    /// <summary>Turns the agent's own alert emails on or off; they use this app's email settings.</summary>
    [RelayCommand]
    private async Task ToggleAgentEmailAsync(RemoteAgentHandle agent)
    {
        var on = !agent.EmailAlerts;
        if (on && _settings.Alerts.Email.Problem is { } problem)
        {
            agent.ShowRegistration();
            _dialogs.ShowMessage("Fill in the email settings first",
                $"The agent sends its alerts with this app's email settings, under Alerts below. {problem}", MessageKind.Warning);
            return;
        }

        await Agents.SetEmailAlertsAsync(agent, on);
    }

    [RelayCommand]
    private async Task RepairAgentAsync(RemoteAgentHandle agent)
    {
        if (await Agents.PlanRepairAsync(agent) is not { } repair)
        {
            return; // The agent's message says why.
        }

        if (_dialogs.Confirm("Write the agent's settings again?",
                $"The settings of '{agent.Name}' in its control database were changed outside this app, so the agent ignores them and keeps its last good settings. " +
                "The app writes them again, signed with the agent's key, from the agent's last report. Whoever changed the settings may have changed that " +
                $"report too, so check that these are your sync groups. {agent.LastReportText}.\n\n{repair.Describe()}",
                repair.Groups.Count == 1 ? "Write this group again" : $"Write these {repair.Groups.Count} groups again"))
        {
            await Agents.RepairAsync(agent, repair);
        }
    }

    [RelayCommand]
    private async Task RemoveRemoteAgentAsync(RemoteAgentHandle agent)
    {
        await agent.RefreshAsync();
        var registration = agent.Registration;
        var server = agent.ControlServer;
        var groups = agent.Status?.Groups.Count ?? 0;
        var message = groups switch
        {
            0 => string.Empty,
            1 => "Its sync group stops syncing; the databases are left as they are. ",
            _ => $"Its {groups} sync groups stop syncing; the databases are left as they are. ",
        };
        message += server is null
            ? "The server that holds its control database isn't in your list any more, so the agent is only removed from this app."
            : $"Its settings, status and sign-in are removed from {registration.ControlDatabase}.";
        message += " To remove the service from its server too, run Uninstall.cmd from the agent's package there.";
        if (!_dialogs.Confirm($"Remove the Sync Agent '{agent.Name}'?", message, "Remove", destructive: true))
        {
            return;
        }

        if (server is null)
        {
            await Agents.ForgetAsync(agent);
            await _overview.RefreshAsync();
            return;
        }

        // Groups first: an agent that's no longer registered keeps running the settings it last had.
        var stopped = await Agents.StopAllAsync(agent);
        if (!stopped && !_dialogs.Confirm($"'{agent.Name}' hasn't stopped its groups",
                (!agent.HasKey
                    ? "This computer can't read the agent's key, so it can't tell the agent to stop. "
                    : agent.IsLate || !agent.HasReported
                    ? "The agent isn't running, so it couldn't be told to stop. "
                    : "The agent didn't pick up the change within a minute. ") +
                "If it runs while it's removed, it keeps syncing its groups until you run Uninstall.cmd on its server. Remove it anyway?",
                "Remove anyway", destructive: true))
        {
            return;
        }

        // The agent's database user (and SQL login) goes too, unless another agent signs in the same way.
        var shared = Agents.Remote.Any(a => a != agent && a.Registration.ControlServerId == registration.ControlServerId &&
                                            string.Equals(a.Registration.ControlDatabase, registration.ControlDatabase, StringComparison.OrdinalIgnoreCase) &&
                                            string.Equals(a.Registration.Principal, registration.Principal, StringComparison.OrdinalIgnoreCase));
        var user = shared || registration.Principal.Length == 0 ? null : registration.Principal;
        var script = new ReplicationScript($"Remove the Sync Agent '{agent.Name}'",
            ControlScriptBuilder.RemoveAgent(ScriptTarget.For(server), registration.ControlDatabase, registration.Id, user,
                dropSqlLogin: user is not null && registration.SignIn == ControlSignIn.SqlLogin));
        if (!await _actions.RunAsync(script, $"'{agent.Name}' was removed from {registration.ControlDatabase}.") &&
            !_dialogs.Confirm("Remove it from this app anyway?",
                $"'{agent.Name}' is still registered in {registration.ControlDatabase}. Remove it from this app anyway? You can't manage it from here afterwards.",
                "Remove from this app", destructive: true))
        {
            return;
        }

        await Agents.ForgetAsync(agent);
        await _overview.RefreshAsync();
    }

    [RelayCommand]
    private void OpenDataFolder()
    {
        if (Directory.Exists(DataFolder))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{DataFolder}\"") { UseShellExecute = true });
        }
    }
}
