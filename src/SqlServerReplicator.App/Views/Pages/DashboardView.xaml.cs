using System.Windows;

namespace SqlServerReplicator.App.Views.Pages;

public partial class DashboardView
{
    public DashboardView()
    {
        InitializeComponent();
    }

    /// <summary>With less room than this, six numbers next to each other would be cut off.</summary>
    private const double NarrowNumbersWidth = 1000;

    private void OnNumbersSizeChanged(object sender, SizeChangedEventArgs e) => Numbers.Columns = e.NewSize.Width < NarrowNumbersWidth ? 3 : 6;
}
