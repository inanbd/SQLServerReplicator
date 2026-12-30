using System.Globalization;
using System.Text.Json;
using SqlServerReplicator.Core.Abstractions;
using SqlServerReplicator.Core.Alerts;

namespace SqlServerReplicator.App.Services;

public enum AppTheme
{
    System,
    Light,
    Dark,
}

/// <summary>Typed access to the app's saved preferences.</summary>
public sealed class AppSettings(ISettingsStore store, ICredentialProtector protector)
{
    private const string ThemeKey = "ui.theme";
    private const string RefreshKey = "monitor.refreshSeconds";
    private const string AlertsKey = "alerts";
    private const string EmailPasswordKey = "alerts.email.password";
    private const string UpdateSourceKey = "updates.source";
    private const string UpdateCheckKey = "updates.checkAutomatically";
    private const string StartWithWindowsKey = "app.startWithWindows";
    private const string TrayHintKey = "app.trayHintShown";
    private const string UndeliveredKey = "agents.undelivered";
    private const string AgentUpdateKey = "agents.updateAskedFor";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    /// <summary>Raised after the alert preferences are saved.</summary>
    public event EventHandler? AlertsChanged;

    /// <summary>Raised after "Start with Windows" is turned on or off.</summary>
    public event EventHandler? StartWithWindowsChanged;

    public AlertPreferences Alerts { get; private set; } = new();

    public AppTheme Theme { get; private set; } = AppTheme.System;
    public int RefreshSeconds { get; private set; } = 30;

    /// <summary>The web address or folder updates come from; null to use the one the installer was built with.</summary>
    public string? UpdateSource { get; private set; }

    /// <summary>Whether the app looks for updates by itself: soon after it starts, then twice a day.</summary>
    public bool CheckForUpdatesAutomatically { get; private set; } = true;

    /// <summary>
    /// Whether the app opens in the notification area when the person signs in to Windows, so its icon
    /// is there whenever the Sync Agent runs.
    /// </summary>
    public bool StartWithWindows { get; private set; }

    /// <summary>
    /// Whether "Start with Windows" was ever set. Until it is, the app turns it on by itself once the
    /// Sync Agent is installed on this computer.
    /// </summary>
    public bool StartWithWindowsChosen { get; private set; }

    /// <summary>Whether the app already explained, once, that closing its window leaves it in the notification area.</summary>
    public bool TrayHintShown { get; private set; }

    /// <summary>
    /// Changes the Sync Agents still have to get, because they couldn't be reached when the change was made: an agent
    /// and what changed, e.g. a server's id. Only the fact is kept; what's delivered later is the current value.
    /// </summary>
    public IReadOnlyCollection<string> UndeliveredAgentChanges { get; private set; } = [];

    /// <summary>The version the app last tried to bring this computer's Sync Agent to by itself. It tries once per version.</summary>
    public string? AgentUpdateAskedFor { get; private set; }

    public async Task LoadAsync()
    {
        if (Enum.TryParse<AppTheme>(await store.GetAsync(ThemeKey), out var theme))
        {
            Theme = theme;
        }

        if (int.TryParse(await store.GetAsync(RefreshKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0)
        {
            RefreshSeconds = seconds;
        }

        Alerts = await LoadAlertsAsync();
        UpdateSource = await store.GetAsync(UpdateSourceKey) is { Length: > 0 } source ? source : null;
        CheckForUpdatesAutomatically = await store.GetAsync(UpdateCheckKey) is not "false";
        var startWithWindows = await store.GetAsync(StartWithWindowsKey);
        StartWithWindowsChosen = startWithWindows is "true" or "false";
        StartWithWindows = startWithWindows is "true";
        TrayHintShown = await store.GetAsync(TrayHintKey) is "true";
        AgentUpdateAskedFor = await store.GetAsync(AgentUpdateKey);
        UndeliveredAgentChanges = (await store.GetAsync(UndeliveredKey))?.Split('\n', StringSplitOptions.RemoveEmptyEntries) ?? [];
    }

    private async Task<AlertPreferences> LoadAlertsAsync()
    {
        AlertPreferences alerts;
        try
        {
            alerts = await store.GetAsync(AlertsKey) is { } json ? JsonSerializer.Deserialize<AlertPreferences>(json, Json) ?? new() : new();
        }
        catch (JsonException)
        {
            alerts = new();
        }

        string? password = null;
        if (await store.GetAsync(EmailPasswordKey) is { Length: > 0 } protectedPassword)
        {
            try
            {
                password = protector.Unprotect(protectedPassword);
            }
            catch (Exception)
            {
                // Saved by another Windows account or computer: the person enters it again.
            }
        }

        return alerts with { Email = alerts.Email with { Password = password } };
    }

    /// <summary>Saves the preferences. The mail password is stored encrypted, apart from the rest.</summary>
    public async Task SetAlertsAsync(AlertPreferences alerts)
    {
        Alerts = alerts;
        await store.SetAsync(AlertsKey, JsonSerializer.Serialize(alerts with { Email = alerts.Email with { Password = null } }, Json));
        await store.SetAsync(EmailPasswordKey, string.IsNullOrEmpty(alerts.Email.Password) ? null : protector.Protect(alerts.Email.Password));
        AlertsChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task SetThemeAsync(AppTheme theme)
    {
        Theme = theme;
        await store.SetAsync(ThemeKey, theme.ToString());
    }

    public async Task SetUpdateSourceAsync(string? source)
    {
        UpdateSource = string.IsNullOrWhiteSpace(source) ? null : source.Trim();
        await store.SetAsync(UpdateSourceKey, UpdateSource);
    }

    public async Task SetCheckForUpdatesAutomaticallyAsync(bool check)
    {
        CheckForUpdatesAutomatically = check;
        await store.SetAsync(UpdateCheckKey, check ? "true" : "false");
    }

    public async Task SetStartWithWindowsAsync(bool start)
    {
        StartWithWindows = start;
        StartWithWindowsChosen = true;
        await store.SetAsync(StartWithWindowsKey, start ? "true" : "false");
        StartWithWindowsChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task SetTrayHintShownAsync()
    {
        TrayHintShown = true;
        await store.SetAsync(TrayHintKey, "true");
    }

    public async Task SetAgentUpdateAskedForAsync(string version)
    {
        AgentUpdateAskedFor = version;
        await store.SetAsync(AgentUpdateKey, version);
    }

    /// <summary>Remembers that an agent has to get a change later, or that it got it.</summary>
    public async Task SetUndeliveredAsync(string change, bool undelivered)
    {
        if (UndeliveredAgentChanges.Contains(change) == undelivered)
        {
            return;
        }

        UndeliveredAgentChanges = undelivered ? [.. UndeliveredAgentChanges, change] : UndeliveredAgentChanges.Where(c => c != change).ToList();
        await store.SetAsync(UndeliveredKey, UndeliveredAgentChanges.Count == 0 ? null : string.Join('\n', UndeliveredAgentChanges));
    }

    public async Task SetRefreshSecondsAsync(int seconds)
    {
        RefreshSeconds = seconds;
        await store.SetAsync(RefreshKey, seconds.ToString(CultureInfo.InvariantCulture));
    }
}
