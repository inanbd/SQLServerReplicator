using System.Windows;
using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.App.ViewModels.Wizards;

public sealed partial class ExecutionItem(string description, string location) : ObservableObject
{
    public ExecutionItem(ScriptStep step)
        : this(step.Description, $"{step.Target.DisplayName} · {step.Database}")
    {
    }

    public string Description { get; } = description;
    public string Location { get; } = location;

    [ObservableProperty]
    private StepState _state = StepState.Pending;

    [ObservableProperty]
    private string? _message;

    [ObservableProperty]
    private string? _duration;
}

/// <summary>
/// Work that follows a successful script, shown as one more step, e.g. handing a sync group to the
/// Sync Agent. <paramref name="SuccessMessage"/>, when set, replaces the step's usual success message.
/// </summary>
public sealed record FinalAction(string Description, string Location, Func<CancellationToken, Task> RunAsync, string FailureAdvice, string? SuccessMessage = null);

/// <summary>Runs the reviewed script and shows each step's progress.</summary>
public sealed partial class ExecutionStep(
    ScriptExecutionService execution,
    Func<ReplicationScript?> scriptProvider,
    string successTitle,
    string successMessage,
    Func<FinalAction?>? finalAction = null) : WizardStep
{
    private CancellationTokenSource? _cts;
    private FinalAction? _final;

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

        _final = finalAction?.Invoke();
        var final = _final is null ? null : new ExecutionItem(_final.Description, _final.Location);
        if (final is not null)
        {
            Items.Add(final);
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
        if (final is not null)
        {
            result = await RunFinalAsync(final, result);
        }

        Log = result.Log;
        Succeeded = result.Succeeded;
        IsRunning = false;
        IsFinished = true;
        Percent = 100;
        if (result.Succeeded)
        {
            ResultTitle = successTitle;
            ResultMessage = _final?.SuccessMessage ?? successMessage;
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
            ResultMessage = result.ErrorMessage + (_final is null
                ? "\n\nSteps that already ran were not undone. Fix the cause and run the wizard again, or remove the partly created objects from the Publications or Subscriptions page."
                : "\n\nSteps that already ran were not undone. They can safely run again, so fix the cause and run the wizard again.");
            StatusText = "Stopped because of an error.";
        }

        Wizard?.RefreshCommands();
        Completed?.Invoke(this, result);
    }

    private async Task<ScriptRunResult> RunFinalAsync(ExecutionItem item, ScriptRunResult result)
    {
        if (!result.Succeeded)
        {
            item.State = StepState.Skipped;
            return result;
        }

        item.State = StepState.Running;
        StatusText = $"Running step {Items.Count} of {Items.Count}: {item.Description}";
        var started = DateTimeOffset.UtcNow;
        try
        {
            await _final!.RunAsync(_cts!.Token);
            item.State = StepState.Succeeded;
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_cts!.IsCancellationRequested)
        {
            item.State = StepState.Failed;
            item.Message = ex.Message;
            return result with
            {
                Succeeded = false,
                ErrorMessage = $"{ex.Message} {_final!.FailureAdvice}",
                Log = result.Log + $"\n{item.Description}: {ex.Message}",
            };
        }
        catch (OperationCanceledException)
        {
            item.State = StepState.Skipped;
            return result with { Succeeded = false, Cancelled = true };
        }
        finally
        {
            item.Duration = $"{(DateTimeOffset.UtcNow - started).TotalSeconds:0.0} s";
        }
    }

    public void RequestCancel()
    {
        _cts?.Cancel();
        StatusText = "Stopping after the current step…";
    }

    [RelayCommand]
    private void CopyLog() => Clipboard.SetText(Log);
}
