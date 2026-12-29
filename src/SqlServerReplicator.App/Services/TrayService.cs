using System.Windows;
using SqlServerReplicator.Core.Alerts;
using Forms = System.Windows.Forms;

namespace SqlServerReplicator.App.Services;

/// <summary>
/// The app's icon in the Windows notification area. It shows while the Sync Agent runs on this
/// computer, shows alerts as Windows notifications, and keeps the app reachable while its window is hidden.
/// </summary>
public sealed class TrayService : IDisposable
{
    private const string AppName = "SQL Server Replicator";

    private Forms.NotifyIcon? _icon;
    private Forms.ToolStripMenuItem? _status;
    private Forms.ToolStripMenuItem? _startAgent;
    private Forms.ToolStripMenuItem? _startWithWindows;
    private Forms.ToolStripMenuItem? _exit;
    private string _statusText = string.Empty;
    private string _agentText = string.Empty;
    private bool _agentStopped;
    private bool _agentRuns;
    private bool _startsWithWindows;

    /// <summary>The person wants the window back (clicked the icon, a notification, or "Open").</summary>
    public event EventHandler? OpenRequested;

    /// <summary>The person chose "Sync groups" from the icon's menu.</summary>
    public event EventHandler? SyncPageRequested;

    /// <summary>The person chose "Start the Sync Agent" from the icon's menu.</summary>
    public event EventHandler? StartAgentRequested;

    /// <summary>The person ticked or unticked "Start with Windows" in the icon's menu.</summary>
    public event EventHandler? StartWithWindowsToggled;

    /// <summary>The person chose "Exit" from the icon's menu.</summary>
    public event EventHandler? ExitRequested;

    public bool IsShown => _icon is not null;

    public void Show()
    {
        if (_icon is not null)
        {
            return;
        }

        var menu = new Forms.ContextMenuStrip();
        var open = new Forms.ToolStripMenuItem("Open SQL Server Replicator", null, (_, _) => OpenRequested?.Invoke(this, EventArgs.Empty));
        open.Font = new System.Drawing.Font(open.Font, System.Drawing.FontStyle.Bold);
        menu.Items.Add(open);
        menu.Items.Add("Sync groups", null, (_, _) => SyncPageRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add(new Forms.ToolStripSeparator());
        _status = new Forms.ToolStripMenuItem(_agentText) { Enabled = false, Visible = _agentText.Length > 0 };
        menu.Items.Add(_status);
        _startAgent = new Forms.ToolStripMenuItem("Start the Sync Agent", null, (_, _) => StartAgentRequested?.Invoke(this, EventArgs.Empty)) { Visible = _agentStopped };
        menu.Items.Add(_startAgent);
        _startWithWindows = new Forms.ToolStripMenuItem("Start with Windows", null, (_, _) => StartWithWindowsToggled?.Invoke(this, EventArgs.Empty))
        {
            Checked = _startsWithWindows,
        };
        menu.Items.Add(_startWithWindows);
        menu.Items.Add(new Forms.ToolStripSeparator());
        _exit = new Forms.ToolStripMenuItem(ExitText, null, (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add(_exit);

        _icon = new Forms.NotifyIcon
        {
            Icon = LoadIcon(),
            Text = Tooltip(),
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

    /// <summary>How replication is doing in a few words, shown when hovering over the icon.</summary>
    public void SetStatus(string status)
    {
        _statusText = status;
        if (_icon is not null)
        {
            _icon.Text = Tooltip();
        }
    }

    /// <summary>
    /// The Sync Agent's state, shown in the icon's menu (empty to leave it out). While the service is stopped
    /// the menu offers to start it; while it runs, "Exit" says that it keeps running.
    /// </summary>
    public void SetAgentStatus(string text, bool stopped, bool runs)
    {
        _agentText = text;
        _agentStopped = stopped;
        _agentRuns = runs;
        if (_status is not null)
        {
            _status.Text = text;
            _status.Visible = text.Length > 0;
        }

        if (_startAgent is not null)
        {
            _startAgent.Visible = stopped;
        }

        if (_exit is not null)
        {
            _exit.Text = ExitText;
        }
    }

    public void SetStartWithWindows(bool on)
    {
        _startsWithWindows = on;
        if (_startWithWindows is not null)
        {
            _startWithWindows.Checked = on;
        }
    }

    /// <summary>Takes the icon out of the notification area.</summary>
    public void Hide()
    {
        if (_icon is null)
        {
            return;
        }

        _icon.Visible = false;
        _icon.ContextMenuStrip?.Dispose();
        _icon.Dispose();
        _icon = null;
        _status = null;
        _startAgent = null;
        _startWithWindows = null;
        _exit = null;
    }

    public void Dispose() => Hide();

    private string ExitText => _agentRuns ? "Exit (the Sync Agent keeps running)" : "Exit";

    private string Tooltip() => Truncate(_statusText.Length == 0 ? AppName : $"{AppName} – {_statusText}", 127);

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
