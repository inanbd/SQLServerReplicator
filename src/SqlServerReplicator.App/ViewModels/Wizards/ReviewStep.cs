using System.IO;
using System.Windows;
using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.App.ViewModels.Wizards;

public sealed record SummaryItem(string Label, string Value)
{
    /// <summary>What screen readers hear for the line in the summary.</summary>
    public override string ToString() => $"{Label}: {Value}";
}

public sealed record ReviewContent(IReadOnlyList<SummaryItem> Summary, ReplicationScript Script, IReadOnlyList<PrerequisiteCheck> Checks);

/// <summary>Shows what will happen in plain language, any problems found, and the exact T-SQL.</summary>
public sealed partial class ReviewStep(string actionText, Func<Task<ReviewContent>> build, DialogService dialogs) : WizardStep
{
    public override string Title => "Review";
    public override string Description => "Check the summary below. Nothing changes on your servers until you click the button.";

    /// <summary>Text for the button that starts the work, e.g. "Create publication".</summary>
    public string ActionText { get; } = actionText;

    public ObservableCollection<SummaryItem> Summary { get; } = [];
    public ObservableCollection<PrerequisiteCheck> Checks { get; } = [];

    [ObservableProperty]
    private string _scriptText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasScript))]
    private int _stepCount;

    /// <summary>False when nothing runs on a server, e.g. an import that only changes this app.</summary>
    public bool HasScript => StepCount > 0;

    [ObservableProperty]
    private int _serverCount;

    public ReplicationScript? Script { get; private set; }

    public override async Task OnEnterAsync()
    {
        Script = null;
        Summary.Clear();
        Checks.Clear();
        ScriptText = string.Empty;
        await LoadAsync("Preparing the plan…", async () =>
        {
            var content = await build();
            Script = content.Script;
            foreach (var item in content.Summary)
            {
                Summary.Add(item);
            }

            foreach (var check in content.Checks.Where(c => c.Severity != CheckSeverity.Passed))
            {
                Checks.Add(check);
            }

            ScriptText = content.Script.ToDisplayText();
            StepCount = content.Script.Steps.Count;
            ServerCount = content.Script.Servers.Count();
        });
    }

    protected override string? GetProblem()
    {
        if (Error is not null || Script is null)
        {
            return "The plan couldn't be prepared. Go back and check your choices.";
        }

        return Checks.Any(c => c.IsBlocking) ? "Fix the problems marked in red, then go back and try again." : null;
    }

    [RelayCommand]
    private void CopyScript()
    {
        if (Script is not null)
        {
            Clipboard.SetText(Script.ToDisplayText());
        }
    }

    [RelayCommand]
    private void SaveScript()
    {
        if (Script is null)
        {
            return;
        }

        var path = dialogs.AskSaveFile("replication-script.sql", "SQL script (*.sql)|*.sql|All files (*.*)|*.*");
        if (path is not null)
        {
            File.WriteAllText(path, Script.ToSqlCmdScript());
        }
    }
}
