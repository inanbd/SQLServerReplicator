using System.ComponentModel;
using System.Windows;
using SqlServerReplicator.App.Services;
using SqlServerReplicator.App.ViewModels.Wizards;

namespace SqlServerReplicator.App.Views;

/// <summary>Hosts any <see cref="WizardViewModel"/>: step rail on the left, the current step on the right.</summary>
public partial class WizardWindow
{
    private readonly WizardViewModel _wizard;
    private bool _closeRequested;

    public WizardWindow(WizardViewModel wizard)
    {
        _wizard = wizard;
        DataContext = wizard;
        InitializeComponent();
        wizard.CloseRequested += OnCloseRequested;
        Loaded += OnLoaded;
        Closing += OnClosing;
        Closed += (_, _) => wizard.CloseRequested -= OnCloseRequested;
    }

    /// <summary>True when the wizard applied its changes successfully, however the window was closed.</summary>
    public bool Succeeded => _wizard.CurrentStep is ExecutionStep { Succeeded: true };

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await _wizard.StartAsync();
        }
        catch (Exception ex)
        {
            MessageWindow.Show(this, "The wizard couldn't start", ex.Message, MessageKind.Error, "OK", null, false);
            Close();
        }
    }

    private void OnCloseRequested(object? sender, bool result)
    {
        _closeRequested = true;
        DialogResult = result;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_wizard.CurrentStep is ExecutionStep { IsRunning: true })
        {
            e.Cancel = true;
            MessageWindow.Show(this, "Still working",
                "Changes are being applied. Wait for the current step to finish, or click Cancel to stop after it.",
                MessageKind.Info, "OK", null, false);
            return;
        }

        if (!_closeRequested && _wizard.CurrentStep is not ExecutionStep && _wizard.CurrentStep?.Number > 1 &&
            !MessageWindow.Show(this, "Close the wizard?", "Your choices will be lost. Nothing has been changed on your servers.",
                MessageKind.Question, "Close", "Keep going", false))
        {
            e.Cancel = true;
        }
    }
}
