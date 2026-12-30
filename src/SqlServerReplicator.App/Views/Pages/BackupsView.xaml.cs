using System.Windows;

namespace SqlServerReplicator.App.Views.Pages;

public partial class BackupsView
{
    public BackupsView()
    {
        InitializeComponent();
    }

    /// <summary>
    /// With less room than this, the Last backup and Next columns would leave no space for the databases' names. Both
    /// are in the details next to the list too.
    /// </summary>
    private const double NarrowListWidth = 580;

    private void OnListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < NarrowListWidth;
        Resources["LastColumn"] = new GridLength(narrow ? 0 : 112);
        Resources["NextColumn"] = new GridLength(narrow ? 0 : 88);
    }
}
