using SqlServerReplicator.App.ViewModels;

namespace SqlServerReplicator.App.Views;

public partial class MainWindow
{
    public MainWindow(MainViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
