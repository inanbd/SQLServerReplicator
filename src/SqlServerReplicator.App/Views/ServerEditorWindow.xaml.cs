using System.Windows;
using System.Windows.Controls;
using SqlServerReplicator.App.ViewModels;

namespace SqlServerReplicator.App.Views;

public partial class ServerEditorWindow
{
    private readonly ServerEditorViewModel _editor;

    public ServerEditorWindow(ServerEditorViewModel editor)
    {
        _editor = editor;
        DataContext = editor;
        InitializeComponent();
        editor.CloseRequested += OnCloseRequested;
        editor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ServerEditorViewModel.TestSucceeded))
            {
                UpdateTestIcon();
            }
        };
        Loaded += (_, _) => AddressBox.Focus();
        Closed += (_, _) => editor.CloseRequested -= OnCloseRequested;
    }

    private void OnCloseRequested(object? sender, bool result) => DialogResult = result;

    private void UpdateTestIcon()
    {
        (TestIcon.Symbol, var icon, var background) = _editor.TestSucceeded switch
        {
            true => (Wpf.Ui.Controls.SymbolRegular.CheckmarkCircle24, "SystemFillColorSuccessBrush", "SystemFillColorSuccessBackgroundBrush"),
            false => (Wpf.Ui.Controls.SymbolRegular.DismissCircle24, "SystemFillColorCriticalBrush", "SystemFillColorCriticalBackgroundBrush"),
            _ => (Wpf.Ui.Controls.SymbolRegular.Info24, "SystemAccentColorPrimaryBrush", "SystemFillColorNeutralBackgroundBrush"),
        };
        TestIcon.SetResourceReference(Control.ForegroundProperty, icon);
        TestResult.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, background);
    }
}
