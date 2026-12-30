using System.Windows;
using SqlServerReplicator.App.Services;
using Wpf.Ui.Controls;

namespace SqlServerReplicator.App.Views;

/// <summary>A simple, theme-aware message or confirmation dialog.</summary>
public partial class MessageWindow
{
    private MessageWindow()
    {
        InitializeComponent();

        // A long message can be scrolled with the keyboard too; a short one is no stop for the Tab key.
        Loaded += (_, _) => MessageScroll.Focusable = MessageScroll.ScrollableHeight > 0;
    }

    public static bool Show(Window? owner, string title, string message, MessageKind kind, string primaryText, string? cancelText, bool destructive)
    {
        var window = new MessageWindow { Title = title };
        window.TitleBarControl.Title = title;
        window.HeadingText.Text = title;
        window.MessageText.Text = message;
        window.PrimaryButton.Content = primaryText;
        window.PrimaryButton.Appearance = destructive ? ControlAppearance.Danger : ControlAppearance.Primary;
        if (cancelText is null)
        {
            window.CancelButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            window.CancelButton.Content = cancelText;
        }

        (window.KindIcon.Symbol, var brushKey) = kind switch
        {
            MessageKind.Warning => (SymbolRegular.Warning24, "SystemFillColorCautionBrush"),
            MessageKind.Error => (SymbolRegular.ErrorCircle24, "SystemFillColorCriticalBrush"),
            MessageKind.Question => (SymbolRegular.QuestionCircle24, "AccentTextFillColorPrimaryBrush"),
            _ => (SymbolRegular.Info24, "AccentTextFillColorPrimaryBrush"),
        };
        window.KindIcon.SetResourceReference(ForegroundProperty, brushKey);

        if (owner is { IsVisible: true })
        {
            window.Owner = owner;
        }
        else
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        return window.ShowDialog() == true;
    }

    private void OnPrimary(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
