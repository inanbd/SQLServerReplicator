using System.Windows;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace SqlServerReplicator.App.Services;

public sealed class ThemeService
{
    private Window? _watched;

    public void Apply(AppTheme theme, Window? mainWindow)
    {
        if (_watched is not null)
        {
            SystemThemeWatcher.UnWatch(_watched);
            _watched = null;
        }

        if (theme == AppTheme.System)
        {
            var system = ApplicationThemeManager.GetSystemTheme();
            var dark = system is SystemTheme.Dark or SystemTheme.HCBlack or SystemTheme.Glow or SystemTheme.CapturedMotion;
            ApplicationThemeManager.Apply(dark ? ApplicationTheme.Dark : ApplicationTheme.Light, WindowBackdropType.Mica, true);
            if (mainWindow is not null)
            {
                SystemThemeWatcher.Watch(mainWindow, WindowBackdropType.Mica, true);
                _watched = mainWindow;
            }
        }
        else
        {
            ApplicationThemeManager.Apply(theme == AppTheme.Dark ? ApplicationTheme.Dark : ApplicationTheme.Light, WindowBackdropType.Mica, true);
        }
    }
}
