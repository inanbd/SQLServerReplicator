using Microsoft.Win32;

namespace SqlServerReplicator.App.Services;

/// <summary>
/// Starts the app when the person signs in to Windows, hidden in the notification area. It's an entry
/// under the user's own Run key, so it needs no administrator permission and affects nobody else.
/// </summary>
public static class WindowsStartup
{
    /// <summary>The app was started by Windows at sign-in: it opens in the notification area, without its window.</summary>
    public const string TrayArgument = "--tray";

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "SQL Server Replicator";

    /// <summary>The command Windows runs at sign-in, or null when the app can't tell where it is.</summary>
    public static string? Command => Environment.ProcessPath is { } exe ? $"\"{exe}\" {TrayArgument}" : null;

    /// <summary>Whether Windows starts this copy of the app at sign-in.</summary>
    public static bool IsOn()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string command && string.Equals(command, Command, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
        {
            return false;
        }
    }

    /// <summary>Turns starting at sign-in on or off. Returns false when Windows didn't allow the change.</summary>
    public static bool Set(bool on)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (on && Command is { } command)
            {
                key.SetValue(ValueName, command, RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
        {
            return false;
        }
    }

    /// <summary>Whether this start was Windows starting the app at sign-in.</summary>
    public static bool StartedAtSignIn => Environment.GetCommandLineArgs().Skip(1).Any(a => string.Equals(a, TrayArgument, StringComparison.OrdinalIgnoreCase));
}
