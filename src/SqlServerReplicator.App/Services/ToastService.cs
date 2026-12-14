using System.Windows.Threading;

namespace SqlServerReplicator.App.Services;

public enum ToastKind
{
    Success,
    Info,
    Warning,
    Error,
}

/// <summary>Short notifications shown in the corner of the main window.</summary>
public sealed partial class ToastService : ObservableObject
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(6) };

    public ToastService()
    {
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            IsOpen = false;
        };
    }

    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _message = string.Empty;

    [ObservableProperty]
    private Wpf.Ui.Controls.InfoBarSeverity _severity = Wpf.Ui.Controls.InfoBarSeverity.Success;

    public void Show(string title, string message, ToastKind kind = ToastKind.Success)
    {
        Title = title;
        Message = message;
        Severity = kind switch
        {
            ToastKind.Info => Wpf.Ui.Controls.InfoBarSeverity.Informational,
            ToastKind.Warning => Wpf.Ui.Controls.InfoBarSeverity.Warning,
            ToastKind.Error => Wpf.Ui.Controls.InfoBarSeverity.Error,
            _ => Wpf.Ui.Controls.InfoBarSeverity.Success,
        };
        IsOpen = true;
        _timer.Stop();
        _timer.Interval = TimeSpan.FromSeconds(kind == ToastKind.Error ? 12 : 6);
        _timer.Start();
    }
}
