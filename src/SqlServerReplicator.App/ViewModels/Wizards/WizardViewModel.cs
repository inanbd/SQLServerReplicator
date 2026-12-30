using System.ComponentModel;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.App.ViewModels.Wizards;

/// <summary>
/// A guided, step-by-step task. Every wizard ends with a Review step (plain-language summary and the
/// exact T-SQL) and an Execution step (live progress).
/// </summary>
public abstract partial class WizardViewModel : ObservableObject
{
    protected WizardViewModel(string title, string subtitle)
    {
        Title = title;
        Subtitle = subtitle;
    }

    public string Title { get; }
    public string Subtitle { get; }
    public ObservableCollection<WizardStep> Steps { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NextText), nameof(CanGoBack), nameof(IsOnExecution), nameof(ShowCancel))]
    [NotifyCanExecuteChangedFor(nameof(NextCommand), nameof(BackCommand))]
    private WizardStep? _currentStep;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(NextCommand), nameof(BackCommand))]
    private bool _isBusy;

    /// <summary>Raised when the wizard wants its window closed; the argument is the dialog result.</summary>
    public event EventHandler<bool>? CloseRequested;

    /// <summary>Optional action offered after success, e.g. "Add subscribers now".</summary>
    public virtual string? FollowUpText => null;

    public bool ShowFollowUp => FollowUpText is not null && CurrentStep is ExecutionStep { Succeeded: true };

    public bool IsOnExecution => CurrentStep is ExecutionStep;

    public bool ShowCancel => CurrentStep is not ExecutionStep { IsFinished: true };

    public bool CanGoBack => CurrentStep is not null && CurrentStep is not ExecutionStep && Steps.IndexOf(CurrentStep) > 0 && !IsBusy;

    public string NextText => CurrentStep switch
    {
        ExecutionStep { IsFinished: true } => "Close",
        ExecutionStep => "Working…",
        ReviewStep review => review.ActionText,
        _ => "Next",
    };

    /// <summary>The reason Next is disabled, shown next to the button.</summary>
    public string? Problem => CurrentStep?.Problem;

    protected void Initialize(params WizardStep[] steps)
    {
        Steps.Clear();
        for (var i = 0; i < steps.Length; i++)
        {
            steps[i].Number = i + 1;
            steps[i].Wizard = this;
            Steps.Add(steps[i]);
        }
    }

    /// <summary>Call once the window is shown.</summary>
    public async Task StartAsync()
    {
        if (Steps.Count == 0)
        {
            return;
        }

        await GoToAsync(Steps[0]);
    }

    internal void RefreshCommands()
    {
        OnPropertyChanged(nameof(Problem));
        OnPropertyChanged(nameof(NextText));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(ShowFollowUp));
        OnPropertyChanged(nameof(ShowCancel));
        NextCommand.NotifyCanExecuteChanged();
        BackCommand.NotifyCanExecuteChanged();
    }

    private bool CanGoNext() =>
        !IsBusy && CurrentStep is not null && CurrentStep.Problem is null && !CurrentStep.IsLoading &&
        CurrentStep is not ExecutionStep { IsRunning: true };

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private async Task NextAsync()
    {
        if (CurrentStep is ExecutionStep { IsFinished: true } finished)
        {
            CloseRequested?.Invoke(this, finished.Succeeded);
            return;
        }

        if (CurrentStep is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            if (!await CurrentStep.OnLeavingAsync())
            {
                return;
            }

            var index = Steps.IndexOf(CurrentStep);
            if (index < Steps.Count - 1)
            {
                CurrentStep.IsCompleted = true;
                await GoToAsync(Steps[index + 1]);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private async Task BackAsync()
    {
        if (CurrentStep is null)
        {
            return;
        }

        var index = Steps.IndexOf(CurrentStep);
        if (index > 0)
        {
            await GoToAsync(Steps[index - 1]);
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        if (CurrentStep is ExecutionStep { IsRunning: true } running)
        {
            running.RequestCancel();
            return;
        }

        CloseRequested?.Invoke(this, CurrentStep is ExecutionStep { Succeeded: true });
    }

    [RelayCommand]
    private async Task FollowUpAsync()
    {
        CloseRequested?.Invoke(this, true);

        // Let this window's modal loop finish before the next wizard opens.
        await Task.Yield();
        await OnFollowUpAsync();
    }

    protected virtual Task OnFollowUpAsync() => Task.CompletedTask;

    /// <summary>Closes this wizard without changes and then runs <paramref name="next"/>, e.g. to open another wizard.</summary>
    protected async Task CloseAndThenAsync(Func<Task> next)
    {
        CloseRequested?.Invoke(this, false);

        // Let this window's modal loop finish before the next wizard opens.
        await Task.Yield();
        await next();
    }

    private async Task GoToAsync(WizardStep step)
    {
        if (CurrentStep is not null)
        {
            CurrentStep.IsCurrent = false;
        }

        CurrentStep = step;
        step.IsCurrent = true;
        foreach (var later in Steps.Skip(Steps.IndexOf(step)))
        {
            later.IsCompleted = false;
        }

        RefreshCommands();
        await step.EnterAsync();
        RefreshCommands();
    }
}

/// <summary>One page of a wizard.</summary>
public abstract partial class WizardStep : ObservableObject
{
    private static readonly HashSet<string> BookkeepingProperties =
    [
        nameof(Problem), nameof(Number), nameof(IsCurrent), nameof(IsCompleted), nameof(IsLoading), nameof(LoadingText), nameof(Error),
    ];

    public abstract string Title { get; }
    public virtual string Description => string.Empty;

    /// <summary>What screen readers hear for the step in the wizard's list of steps, which has no name of its own.</summary>
    public override string ToString() => $"Step {Number}: {Title}";

    [ObservableProperty]
    private int _number;

    [ObservableProperty]
    private bool _isCurrent;

    [ObservableProperty]
    private bool _isCompleted;

    /// <summary>Why the user can't continue yet, in plain language; null when the step is complete.</summary>
    [ObservableProperty]
    private string? _problem;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string? _loadingText;

    /// <summary>An error while loading data for this step (e.g. a server couldn't be reached).</summary>
    [ObservableProperty]
    private string? _error;

    private int _loads;

    public WizardViewModel? Wizard { get; internal set; }

    internal async Task EnterAsync()
    {
        // What went wrong last time may no longer apply: another server or database can be chosen by now. A step that
        // still can't load its data says so again.
        Error = null;
        Validate();
        await OnEnterAsync();
        Validate();
    }

    public virtual Task OnEnterAsync() => Task.CompletedTask;

    public virtual Task<bool> OnLeavingAsync() => Task.FromResult(true);

    protected virtual string? GetProblem() => null;

    /// <summary>Re-evaluates <see cref="Problem"/>; called automatically when any other property changes.</summary>
    public void Validate()
    {
        Problem = IsLoading ? null : GetProblem();
        Wizard?.RefreshCommands();
    }

    /// <summary>Runs a load operation with a spinner and turns failures into a readable error.</summary>
    protected async Task<bool> LoadAsync(string text, Func<Task> action)
    {
        // Choosing another server while the first one is slow to answer starts a second load. Only the latest one counts.
        var load = ++_loads;
        IsLoading = true;
        LoadingText = text;
        Error = null;
        Wizard?.RefreshCommands();
        try
        {
            await action();
            return true;
        }
        catch (Exception ex)
        {
            if (load == _loads)
            {
                Error = SqlErrorTranslator.ToFriendlyMessage(ex);
            }

            return false;
        }
        finally
        {
            if (load == _loads)
            {
                IsLoading = false;
                Validate();
            }
        }
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is not null && !BookkeepingProperties.Contains(e.PropertyName))
        {
            Validate();
        }
    }
}
