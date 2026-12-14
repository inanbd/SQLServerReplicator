using System.Windows;
using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.App.ViewModels.Wizards;

public sealed partial class ExecutionItem(ScriptStep step) : ObservableObject
{
    public string Description { get; } = step.Description;
    public string Location { get; } = $"{step.Target.DisplayName} · {step.Database}";

    [ObservableProperty]
    private StepState _state = StepState.Pending;

    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    private string? _duration;
}

/// <summary>Runs the reviewed script and shows each step's progress.</summary>
public sealed partial class ExecutionStep(
    ScriptExecutionService execution,
    Func<ReplicationScript?> scriptProvider,
    string successTitle,
    string successMessage) : WizardStep
{
    private CancellationTokenSource? _cts;

    public override string Title => "Apply";
    public override string Description => "Applying the changes. You can follow each step below.";

    public ObservableCollection<ExecutionItem> Items { get; } = [];

    [ObservableProperty]
    private bool _isRunning;

    [ObservableProperty]
    private bool _isFinished;

    [ObservableProperty]
    private bool _succeeded;

    [ObservableProperty]
    private bool _wasCancelled;

    [ObservableProperty]
    private double _percent;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private string? _resultTitle;

    [ObservableProperty]
    private string? _resultMessage;

    [ObservableProperty]
    private string _log = string.Empty;

    public event EventHandler<ScriptRunResult>? Completed;

    public override async Task OnEnterAsync()
    {
        var script = scriptProvider();
        if (script is null || IsRunning || IsFinished)
        {
            return;
        }

        Items.Clear();
        foreach (var step in script.Steps)
        {
            Items.Add(new ExecutionItem(step));
        }

        IsRunning = true;
        StatusText = $"Running step 1 of {Items.Count}…";
        Wizard?.RefreshCommands();
        _cts = new CancellationTokenSource();

        var progress = new Progress<StepProgress>(p =>
        {
            var item = Items[p.Index];
            item.State = p.State;
            item.Message = p.Message;
            item.Duration = p.Duration is { } d ? $"{d.TotalSeconds:0.0} s" : null;
            var done = Items.Count(i => i.State is not (StepState.Pending or StepState.Running));
            Percent = Items.Count == 0 ? 100 : done * 100.0 / Items.Count;
            if (p.State == StepState.Running)
            {
                StatusText = $"Running step {p.Index + 1} of {Items.Count}: {item.Description}";
            }
        });

        var result = await execution.RunAsync(script, progress, _cts.Token);
        Log = result.Log;
        Succeeded = result.Succeeded;
        IsRunning = false;
        IsFinished = true;
        Percent = 100;
        if (result.Succeeded)
        {
            ResultTitle = successTitle;
            ResultMessage = successMessage;
            StatusText = "All steps completed.";
        }
        else if (result.Cancelled)
        {
            WasCancelled = true;
            ResultTitle = "Stopped";
            ResultMessage = "You stopped the process. Steps that already ran were not undone; check the Activity page for details.";
            StatusText = "Cancelled.";
        }
        else
        {
            ResultTitle = "Something went wrong";
            ResultMessage = result.ErrorMessage + "\n\nSteps that already ran were not undone. Fix the cause and run the wizard again, or remove the partly created objects from the Publications or Subscriptions page.";
            StatusText = "Stopped because of an error.";
        }

        Wizard?.RefreshCommands();
        Completed?.Invoke(this, result);
    }

    public void RequestCancel()
    {
        _cts?.Cancel();
        StatusText = "Stopping after the current step…";
    }

    [RelayCommand]
    private void CopyLog() => Clipboard.SetText(Log);
}
