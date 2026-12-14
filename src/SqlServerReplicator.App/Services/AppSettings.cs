using System.Globalization;
using SqlServerReplicator.Core.Abstractions;

namespace SqlServerReplicator.App.Services;

public enum AppTheme
{
    System,
    Light,
    Dark,
}

/// <summary>Typed access to the app's saved preferences.</summary>
public sealed class AppSettings(ISettingsStore store)
{
    private const string ThemeKey = "ui.theme";
    private const string RefreshKey = "monitor.refreshSeconds";

    public AppTheme Theme { get; private set; } = AppTheme.System;
    public int RefreshSeconds { get; private set; } = 30;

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
    }

    public async Task SetThemeAsync(AppTheme theme)
    {
        Theme = theme;
        await store.SetAsync(ThemeKey, theme.ToString());
    }

    public async Task SetRefreshSecondsAsync(int seconds)
    {
        RefreshSeconds = seconds;
        await store.SetAsync(RefreshKey, seconds.ToString(CultureInfo.InvariantCulture));
    }
}
