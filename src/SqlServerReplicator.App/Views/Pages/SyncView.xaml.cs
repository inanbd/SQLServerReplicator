using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace SqlServerReplicator.App.Views.Pages;

public partial class SyncView
{
    public SyncView()
    {
        InitializeComponent();
    }

    /// <summary>
    /// With less room than this, the Engine and Last synced columns would leave no space for the databases' names.
    /// Both are in the details next to the list too.
    /// </summary>
    private const double NarrowListWidth = 580;

    private void OnListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < NarrowListWidth;
        Resources["EngineColumn"] = new GridLength(narrow ? 0 : 100);
        Resources["SyncedColumn"] = new GridLength(narrow ? 0 : 96);
        Resources["NarrowOnly"] = narrow ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The button at the end of a server's line opens the same menu as a right-click on the line, but under the button.</summary>
    private void OnServerMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Parent: FrameworkElement { ContextMenu: { } menu } } button)
        {
            return;
        }

        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.Closed += Closed;
        menu.IsOpen = true;

        static void Closed(object sender, RoutedEventArgs e)
        {
            var menu = (ContextMenu)sender;
            menu.Closed -= Closed;
            menu.ClearValue(ContextMenu.PlacementProperty);
            menu.ClearValue(ContextMenu.PlacementTargetProperty);
        }
    }
}
