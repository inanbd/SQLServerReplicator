using System.Windows;
using System.Windows.Input;
using SqlServerReplicator.App.ViewModels;

namespace SqlServerReplicator.App.Views;

public partial class SyncConflictsWindow
{
    public SyncConflictsWindow(SyncConflictsViewModel conflicts)
    {
        DataContext = conflicts;
        InitializeComponent();
        CommandBindings.Add(new CommandBinding(SystemCommands.CloseWindowCommand, (_, _) => Close()));
        Loaded += async (_, _) => await conflicts.LoadAsync();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
