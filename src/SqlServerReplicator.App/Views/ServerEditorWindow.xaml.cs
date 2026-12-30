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

            // The result sits at the bottom of the form, below the fold on smaller screens: show it, with its actions.
            if (e.PropertyName is nameof(ServerEditorViewModel.TestMessage) or nameof(ServerEditorViewModel.CanTrustCertificate) && editor.TestMessage is not null)
            {
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => TestResult.BringIntoView());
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
            _ => (Wpf.Ui.Controls.SymbolRegular.Info24, "AccentTextFillColorPrimaryBrush", "SystemFillColorNeutralBackgroundBrush"),
        };
        TestIcon.SetResourceReference(Control.ForegroundProperty, icon);
        TestResult.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, background);
    }
}
