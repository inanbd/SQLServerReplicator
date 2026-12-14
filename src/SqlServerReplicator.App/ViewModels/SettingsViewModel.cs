using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using SqlServerReplicator.App.ViewModels.Wizards;
using SqlServerReplicator.App.Services;
using SqlServerReplicator.Storage;

namespace SqlServerReplicator.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject, IPageViewModel
{
    private readonly AppSettings _settings;
    private readonly ThemeService _theme;
    private readonly OverviewState _overview;
    private bool _loading;

    public SettingsViewModel(AppSettings settings, ThemeService theme, OverviewState overview, AppDatabase database)
    {
        _settings = settings;
        _theme = theme;
        _overview = overview;
        DataFolder = Path.GetDirectoryName(database.DatabasePath) ?? string.Empty;
    }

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

    public string Version => Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.1.0";

    public Task OnNavigatedToAsync()
    {
        _loading = true;
        SelectedTheme = _settings.Theme;
        RefreshSeconds = _settings.RefreshSeconds;
        _loading = false;
        return Task.CompletedTask;
    }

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
        if (_loading)
        {
            return;
        }

        _overview.SetAutoRefresh(value);
        await _settings.SetRefreshSecondsAsync(value);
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
