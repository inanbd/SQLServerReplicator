using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows;
using SqlServerReplicator.App.ViewModels.Wizards;
using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Alerts;
using SqlServerReplicator.Storage;

namespace SqlServerReplicator.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject, IPageViewModel
{
    private readonly AppSettings _settings;
    private readonly ThemeService _theme;
    private readonly OverviewState _overview;
    private readonly WizardLauncher _launcher;
    private readonly DialogService _dialogs;
    private bool _loading;

    public SettingsViewModel(
        AppSettings settings,
        ThemeService theme,
        OverviewState overview,
        AppDatabase database,
        AlertService alerts,
        WizardLauncher launcher,
        SyncAgentService agent,
        DialogService dialogs)
    {
        _settings = settings;
        _theme = theme;
        _overview = overview;
        _launcher = launcher;
        _dialogs = dialogs;
        Alerts = alerts;
        Agent = agent;
        DataFolder = Path.GetDirectoryName(database.DatabasePath) ?? string.Empty;
    }

    /// <summary>For the status of the last alert email.</summary>
    public AlertService Alerts { get; }

    /// <summary>The Sync Agent's state and the outcome of the last install, start or removal.</summary>
    public SyncAgentService Agent { get; }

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

    public string Version => Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.2.0";

    public async Task OnNavigatedToAsync()
    {
        LoadSettings();
        await Agent.RefreshAsync();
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
        _loading = false;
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
    private Task UpdateAgentAsync() => Agent.InstallAsync();

    [RelayCommand]
    private Task StartAgentAsync() => Agent.StartAsync();

    [RelayCommand]
    private async Task RemoveAgentAsync()
    {
        await Agent.RefreshAsync();
        var groups = Agent.Status?.Groups.Count ?? 0;
        var message = groups switch
        {
            0 => "The service and its files are removed from this computer. You can install it again at any time.",
            1 => "Its sync group stops syncing. The databases are left as they are.",
            _ => $"Its {groups} sync groups stop syncing. The databases are left as they are.",
        };
        if (!_dialogs.Confirm("Remove the Sync Agent?", message, "Remove", destructive: true))
        {
            return;
        }

        // With no groups there's nothing worth keeping. Otherwise the user chooses: keeping the groups and
        // their saved sign-ins lets a reinstall carry on where it stopped.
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
    private void OpenDataFolder()
    {
        if (Directory.Exists(DataFolder))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{DataFolder}\"") { UseShellExecute = true });
        }
    }
}
