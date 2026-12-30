using SqlServerReplicator.Core.Alerts;
using SqlServerReplicator.Sync.Mail;

namespace SqlServerReplicator.App.Services;

/// <summary>
/// Watches each status refresh for changes worth telling someone about, and passes them on as
/// Windows notifications and emails, as the person chose in Settings.
/// </summary>
public sealed partial class AlertService : ObservableObject
{
    private readonly OverviewState _overview;
    private readonly AppSettings _settings;
    private readonly TrayService _tray;
    private readonly EmailSender _email;
    private readonly AlertMonitor _monitor = new();
    private DateTimeOffset _lastProcessed = DateTimeOffset.MinValue;
    private bool _first = true;

    public AlertService(OverviewState overview, AppSettings settings, TrayService tray, EmailSender email)
    {
        _overview = overview;
        _settings = settings;
        _tray = tray;
        _email = email;
        overview.Updated += async (_, _) => await OnUpdatedAsync();
    }

    /// <summary>The outcome of the last alert email, for the Settings page.</summary>
    [ObservableProperty]
    private string? _lastEmailStatus;

    [ObservableProperty]
    private bool _lastEmailFailed;

    private async Task OnUpdatedAsync()
    {
        var overview = _overview.Current;

        // A refresh that timed out keeps the previous data; looking at it twice would count a retry twice.
        if (overview.RetrievedAt == DateTimeOffset.MinValue || overview.RetrievedAt == _lastProcessed)
        {
            return;
        }

        _lastProcessed = overview.RetrievedAt;
        var preferences = _settings.Alerts;
        var alerts = _monitor.Process(overview, preferences.ToOptions(), DateTimeOffset.Now);
        var first = _first;
        _first = false;
        UpdateTrayStatus(overview);
        if (alerts.Count == 0)
        {
            return;
        }

        if (preferences.DesktopNotifications)
        {
            foreach (var notification in AlertText.ForDesktop(alerts))
            {
                _tray.Notify(notification);
            }
        }

        // Problems that already existed when the app started were most likely emailed by its previous run.
        // Agents on other servers that email their own alerts already told everyone about their destinations.
        var emailedByAgents = overview.Syncs.Where(s => s.EmailedByAgent).Select(s => AlertMonitor.SyncKey(s.GroupId, s.MemberId)).ToHashSet();
        var toEmail = alerts.Where(a => !emailedByAgents.Contains(a.Key)).ToList();
        if (preferences.SendEmail && preferences.Email.Problem is null && !first && toEmail.Count > 0)
        {
            await SendAsync(preferences.Email, AlertText.ForEmail(toEmail, Environment.MachineName), $"Alert email sent: {AlertText.Headline(toEmail)}");
        }
    }

    /// <summary>Sends the "Send test email" message with settings that may not be saved yet. Returns the error, or null.</summary>
    public async Task<string?> SendTestEmailAsync(EmailSettings settings) =>
        await SendAsync(settings, AlertText.TestEmail(Environment.MachineName), "Test email sent");

    /// <summary>Shows a sample Windows notification.</summary>
    public void ShowTestNotification() =>
        _tray.Notify(new AlertNotification(AlertLevel.Warning, "Replication alerts are on",
            "Notifications like this one appear when replication fails, and again when it works."));

    private async Task<string?> SendAsync(EmailSettings settings, AlertEmail email, string success)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            await Task.Run(() => _email.SendAsync(settings, email, timeout.Token));
            LastEmailFailed = false;
            LastEmailStatus = $"{success} at {DateTime.Now:t}.";
            return null;
        }
        catch (Exception ex)
        {
            var reason = EmailSender.Describe(ex);
            LastEmailFailed = true;
            LastEmailStatus = $"The email at {DateTime.Now:t} couldn't be sent. {reason}";
            return reason;
        }
    }

    private void UpdateTrayStatus(ReplicationOverview overview)
    {
        var problems = overview.Publications.Count(p => p.Health == HealthLevel.Error) +
                       overview.Subscriptions.Count(s => s.Health == HealthLevel.Error) +
                       overview.Syncs.Count(s => s.Health == HealthLevel.Error) +
                       overview.Backups.Count(b => b.Health == HealthLevel.Error) +
                       (overview.SyncAgent?.Health == HealthLevel.Error ? 1 : 0) +
                       overview.RemoteAgents.Count(a => a.Health == HealthLevel.Error) +
                       overview.Problems.Count;
        _tray.SetStatus(problems switch
        {
            0 => "replication is working",
            1 => "1 problem",
            _ => $"{problems} problems",
        });
    }
}
