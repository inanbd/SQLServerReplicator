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

    /// <summary>What screen readers hear for the step in the list.</summary>
    public override string ToString() => $"{Description}, {State switch
    {
        StepState.Pending => "waiting",
        StepState.Running => "running",
        StepState.Succeeded => "done",
        StepState.Warning => "warning",
        StepState.Failed => "failed",
        _ => "skipped",
    }}";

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

/// <summary>
/// Runs the reviewed script and shows each step's progress. Final actions follow a successful script,
/// one step each; when one fails the others still run, since each stands on its own.
/// </summary>
public sealed partial class ExecutionStep(
    ScriptExecutionService execution,
    Func<ReplicationScript?> scriptProvider,
    string successTitle,
    string successMessage,
    Func<FinalAction?>? finalAction = null,
    Func<IReadOnlyList<FinalAction>>? finalActions = null) : WizardStep
{
    /// <summary>For wizards whose steps do nothing when their work is done already.</summary>
    public const string RunAgain = "They can safely run again, so fix the cause and run the wizard again.";

    private CancellationTokenSource? _cts;
    private List<(FinalAction Action, ExecutionItem Item)> _finals = [];

    /// <summary>What to do when the script stopped halfway: what it made can be in the way of running the wizard again.</summary>
    public Func<string> FailureAdvice { get; init; } = () => RunAgain;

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

        var actions = (finalActions?.Invoke() ?? []).ToList();
        if (finalAction?.Invoke() is { } single)
        {
            actions.Add(single);
        }

        _finals = actions.Select(a => (a, new ExecutionItem(a.Description, a.Location))).ToList();
        foreach (var (_, item) in _finals)
        {
            Items.Add(item);
        }

        // The steps after the script count too, such as handing a sync group to its agent.
        using var work = execution.Begin();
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
        var scriptSucceeded = result.Succeeded;
        result = await RunFinalsAsync(result);

        Log = result.Log;
        Succeeded = result.Succeeded;
        IsRunning = false;
        IsFinished = true;
        Percent = 100;
        if (result.Succeeded)
        {
            ResultTitle = successTitle;
            ResultMessage = _finals.LastOrDefault(f => f.Action.SuccessMessage is not null).Action?.SuccessMessage ?? successMessage;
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

            // When only the work after the script failed, its own advice says what's left to do.
            ResultMessage = result.ErrorMessage + (scriptSucceeded ? string.Empty : $"\n\nSteps that already ran were not undone. {FailureAdvice()}");
            StatusText = "Stopped because of an error.";
        }

        Wizard?.RefreshCommands();
        Completed?.Invoke(this, result);
    }

    private async Task<ScriptRunResult> RunFinalsAsync(ScriptRunResult result)
    {
        var errors = new List<string>();
        foreach (var (action, item) in _finals)
        {
            if (!result.Succeeded)
            {
                item.State = StepState.Skipped;
                continue;
            }

            if (_cts!.IsCancellationRequested)
            {
                item.State = StepState.Skipped;
                result = result with { Succeeded = false, Cancelled = true };
                continue;
            }

            item.State = StepState.Running;
            StatusText = $"Running step {Items.IndexOf(item) + 1} of {Items.Count}: {item.Description}";
            var started = DateTimeOffset.UtcNow;
            try
            {
                await action.RunAsync(_cts.Token);
                item.State = StepState.Succeeded;
                result = result with { Log = result.Log + $"\n{item.Description}: done" };
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !_cts.IsCancellationRequested)
            {
                item.State = StepState.Failed;
                item.Message = ex.Message;
                errors.Add(_finals.Count == 1 ? $"{ex.Message} {action.FailureAdvice}" : $"{item.Description}: {ex.Message} {action.FailureAdvice}");
                result = result with { Log = result.Log + $"\n{item.Description}: {ex.Message}" };
            }
            catch (OperationCanceledException)
            {
                item.State = StepState.Skipped;
                result = result with { Succeeded = false, Cancelled = true };
            }
            finally
            {
                item.Duration = $"{(DateTimeOffset.UtcNow - started).TotalSeconds:0.0} s";
            }
        }

        return errors.Count == 0 || result.Cancelled
            ? result
            : result with { Succeeded = false, ErrorMessage = string.Join("\n", errors) };
    }

    public void RequestCancel()
    {
        _cts?.Cancel();
        StatusText = "Stopping after the current step…";
    }

    [RelayCommand]
    private void CopyLog() => Clipboard.SetText(Log);
}
