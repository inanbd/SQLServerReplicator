using System.Windows;
using SqlServerReplicator.Core.Alerts;
using Forms = System.Windows.Forms;

namespace SqlServerReplicator.App.Services;

/// <summary>
/// The app's icon in the Windows notification area. It shows alerts as Windows notifications and
/// keeps the app reachable while its window is hidden.
/// </summary>
public sealed class TrayService : IDisposable
{
    private Forms.NotifyIcon? _icon;

    /// <summary>The person wants the window back (clicked the icon, a notification, or "Open").</summary>
    public event EventHandler? OpenRequested;

    /// <summary>The person chose "Exit" from the icon's menu.</summary>
    public event EventHandler? ExitRequested;

    public void Show()
    {
        if (_icon is not null)
        {
            return;
        }

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open SQL Server Replicator", null, (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty));

        _icon = new Forms.NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "SQL Server Replicator",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                OpenRequested?.Invoke(this, EventArgs.Empty);
            }
        };
        _icon.BalloonTipClicked += (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Shows a Windows notification. Windows 10 and 11 keep it in the notification center.</summary>
    public void Notify(AlertNotification notification)
    {
        Show();
        _icon!.ShowBalloonTip(
            10_000,
            Truncate(notification.Title, 63),
            Truncate(string.IsNullOrWhiteSpace(notification.Message) ? notification.Title : notification.Message, 255),
            notification.Level switch
            {
                AlertLevel.Error => Forms.ToolTipIcon.Error,
                AlertLevel.Warning => Forms.ToolTipIcon.Warning,
                _ => Forms.ToolTipIcon.Info,
            });
    }

    /// <summary>A short status shown when hovering over the icon.</summary>
    public void SetStatus(string status)
    {
        if (_icon is not null)
        {
            _icon.Text = Truncate($"SQL Server Replicator – {status}", 127);
        }
    }

    public void Dispose()
    {
        if (_icon is null)
        {
            return;
        }

        _icon.Visible = false;
        _icon.Dispose();
        _icon = null;
    }

    private static System.Drawing.Icon LoadIcon()
    {
        var resource = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
        if (resource is null)
        {
            return System.Drawing.SystemIcons.Application;
        }

        using var stream = resource.Stream;
        return new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
    }

    private static string Truncate(string text, int length) =>
        text.Length <= length ? text : text[..(length - 1)] + "…";
}
