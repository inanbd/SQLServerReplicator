using System.Globalization;
using System.IO;
using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Alerts;
using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.Core.Setup;

namespace SqlServerReplicator.App.ViewModels.Wizards;

/// <summary>
/// Brings a setup file into this app: the file and its passphrase, what to take from it, a review,
/// then one step per server, agent, group or setting.
/// </summary>
public sealed class ImportSetupWizard : WizardViewModel
{
    private readonly ServerCatalog _catalog;
    private readonly AgentDirectory _agents;
    private readonly AppSettings _settings;
    private readonly SetupFileStep _file;
    private readonly SetupItemsStep _items;
    private readonly ReviewStep _review;

    public ImportSetupWizard(
        WizardContext context, string path, string json, SetupFileSummary summary, SetupService setup, AgentDirectory agents, AppSettings settings)
        : base("Import a setup", $"Bring servers, Sync Agents, sync groups and alert settings from {Path.GetFileName(path)} into this app.")
    {
        _catalog = context.Catalog;
        _agents = agents;
        _settings = settings;
        _file = new SetupFileStep(path, json, summary, setup);
        _items = new SetupItemsStep(_file);
        _review = new ReviewStep("Import", BuildAsync, context.Dialogs);
        var execution = new ExecutionStep(context.Execution, () => _review.Script,
            "Setup imported", "Everything you chose is in this app now.", finalActions: Actions);
        Initialize(_file, _items, _review, execution);
    }

    private Task<ReviewContent> BuildAsync()
    {
        var selected = _items.Selected;
        string Names(SetupItemKind kind) =>
            selected.Where(i => i.Kind == kind).Select(i => i.Name).ToList() is { Count: > 0 } names
                ? WizardHelpers.DescribeNames(names)
                : "None";

        var summary = new List<SummaryItem>
        {
            new("From", Path.GetFileName(_file.Path)),
            new("Servers to add", Names(SetupItemKind.Server)),
            new("Sync Agents on other servers", Names(SetupItemKind.RemoteAgent)),
            new("Sync groups for this computer's agent", Names(SetupItemKind.SyncGroup)),
            new("Alert settings", selected.Any(i => i.Kind == SetupItemKind.Alerts) ? "Taken from the file" : "Kept as they are"),
        };
        var checks = selected.Where(i => i.Caution is not null)
            .Select(i => new PrerequisiteCheck(i.Kind == SetupItemKind.SyncGroup ? CheckSeverity.Warning : CheckSeverity.Info, i.Caution!))
            .ToList();

        // Nothing runs on a server: the import only changes this app and the Sync Agent on this computer.
        return Task.FromResult(new ReviewContent(summary, new ReplicationScript($"Import the setup from {Path.GetFileName(_file.Path)}"), checks));
    }

    private IReadOnlyList<FinalAction> Actions()
    {
        var plan = _file.Plan ?? throw new InvalidOperationException("The file isn't open. Go back and try again.");
        var selected = _items.Selected;
        var actions = new List<FinalAction>();

        foreach (var item in selected.Where(i => i.Kind == SetupItemKind.Server))
        {
            var server = plan.FileServer(item.Id)!.Clone();
            actions.Add(new FinalAction($"Add the server {server.EffectiveName}", "Server list",
                async _ => await _catalog.SaveAsync(server),
                "Add it on the Servers page instead."));
        }

        foreach (var item in selected.Where(i => i.Kind == SetupItemKind.RemoteAgent))
        {
            var agent = plan.MapAgent(plan.Content.RemoteAgents.First(a => a.Id == item.Id));
            actions.Add(new FinalAction($"Add the Sync Agent '{agent.Name}'", $"Managed through {agent.ControlDatabase}",
                async cancellationToken =>
                {
                    var handle = await _agents.AddAsync(agent);
                    await handle.RefreshAsync(cancellationToken);
                },
                "Import the file again to retry."));
        }

        foreach (var item in selected.Where(i => i.Kind == SetupItemKind.SyncGroup))
        {
            var group = plan.MapGroup(plan.Content.SyncGroups.First(g => g.Id == item.Id));
            actions.Add(new FinalAction($"Hand the sync group '{group.Name}' to the Sync Agent", _agents.Local.Location,
                async cancellationToken =>
                {
                    var servers = group.Members.Select(m => m.ServerId).Append(group.SourceServerId).Distinct()
                        .Select(id => _catalog.Find(id) ?? throw new InvalidOperationException("A server the group uses isn't in your server list."))
                        .ToList();
                    await _agents.Local.Client.SaveGroupAsync(group, servers, cancellationToken);
                },
                "Check the Sync Agent in Settings, then import the group again."));
        }

        if (selected.Any(i => i.Kind == SetupItemKind.Alerts) && plan.Content.Alerts is { } alerts)
        {
            actions.Add(new FinalAction("Use the alert settings from the file", "Settings",
                async _ => await _settings.SetAlertsAsync(Merge(_settings.Alerts, alerts)),
                "Change them in Settings instead."));
        }

        var notes = new List<string> { "Everything you chose is in this app now." };
        if (selected.Any(i => i.Kind == SetupItemKind.Server && plan.FileServer(i.Id) is { RequiresPassword: true, Password: null or "" }))
        {
            notes.Add("Some servers came without their passwords: add them on the Servers page.");
        }

        if (selected.Any(i => i.Kind == SetupItemKind.RemoteAgent))
        {
            notes.Add("The Sync Agents on other servers are listed in Settings.");
        }

        if (selected.Any(i => i.Kind == SetupItemKind.SyncGroup))
        {
            notes.Add("The moved sync groups carry on where they were; follow them on the Sync page.");
        }

        if (actions.Count > 0)
        {
            actions[^1] = actions[^1] with { SuccessMessage = string.Join(" ", notes) };
        }

        return actions;
    }

    /// <summary>The file's alert settings, keeping what belongs to this computer and a password the file leaves out.</summary>
    private static AlertPreferences Merge(AlertPreferences current, AlertPreferences file)
    {
        var password = file.Email.Password;
        if (string.IsNullOrEmpty(password) &&
            string.Equals(file.Email.Host, current.Email.Host, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(file.Email.UserName ?? string.Empty, current.Email.UserName ?? string.Empty, StringComparison.OrdinalIgnoreCase))
        {
            password = current.Email.Password;
        }

        return file with
        {
            KeepRunningInBackground = current.KeepRunningInBackground,
            Email = file.Email with { Password = password },
        };
    }
}

/// <summary>The file: what's in it, and its passphrase when it holds passwords and keys.</summary>
public sealed partial class SetupFileStep : WizardStep
{
    private readonly string _json;
    private readonly SetupService _setup;

    public SetupFileStep(string path, string json, SetupFileSummary summary, SetupService setup)
    {
        Path = path;
        _json = json;
        _setup = setup;
        Summary = summary;
    }

    public override string Title => "File";

    public override string Description => "Check that this is the setup you mean to import. Nothing changes until the last step.";

    public string Path { get; }

    public SetupFileSummary Summary { get; }

    public string SavedText =>
        $"Saved {Summary.ExportedUtc.ToLocalTime().ToString("f", CultureInfo.CurrentCulture)} on {Summary.ExportedFrom}, with version {Summary.AppVersion} of the app.";

    public string ContentsText
    {
        get
        {
            var parts = new List<string> { Count(Summary.Servers, "server", "servers") };
            if (Summary.RemoteAgents > 0)
            {
                parts.Add(Count(Summary.RemoteAgents, "Sync Agent on another server", "Sync Agents on other servers"));
            }

            if (Summary.SyncGroups > 0)
            {
                parts.Add(Count(Summary.SyncGroups, "sync group", "sync groups"));
            }

            if (Summary.HasAlerts)
            {
                parts.Add("alert settings");
            }

            return string.Join(" · ", parts);
        }
    }

    public bool HasSecrets => Summary.HasSecrets;

    [ObservableProperty]
    private string _passphrase = string.Empty;

    /// <summary>Import without the file's passwords and keys (agents on other servers then can't come in).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AsksPassphrase))]
    private bool _skipSecrets;

    public bool AsksPassphrase => HasSecrets && !SkipSecrets;

    /// <summary>How the file fits this app; made when the user moves on.</summary>
    public SetupImportPlan? Plan { get; private set; }

    partial void OnPassphraseChanged(string value) => Error = null;

    partial void OnSkipSecretsChanged(bool value) => Error = null;

    public override async Task<bool> OnLeavingAsync()
    {
        var passphrase = AsksPassphrase ? Passphrase : null;
        Plan = null;
        return await LoadAsync(passphrase is null ? "Reading the file…" : "Opening the passwords and keys…", async () =>
        {
            var content = await Task.Run(() => SetupFile.Read(_json, passphrase));
            var target = await _setup.GetTargetAsync();
            Plan = SetupImportPlan.Create(content, target);
        });
    }

    protected override string? GetProblem()
    {
        if (Error is not null)
        {
            return Error;
        }

        return AsksPassphrase && Passphrase.Length == 0
            ? "Enter the passphrase the file was saved with, or import it without passwords and keys."
            : null;
    }

    private static string Count(int count, string one, string many) => count == 1 ? $"1 {one}" : $"{count} {many}";
}

/// <summary>One thing from the file, to take or leave.</summary>
public sealed partial class SetupItemChoice(SetupImportItem item, Action changed) : ObservableObject
{
    public SetupImportItem Item { get; } = item;
    public string Name => Item.Name;
    public string Note => Item.Note;
    public bool CanImport => Item.CanImport;

    /// <summary>What screen readers hear for it in its list.</summary>
    public override string ToString() => $"{Name}, {Note}";

    [ObservableProperty]
    private bool _isSelected = item.CanImport && item.SelectedByDefault;

    partial void OnIsSelectedChanged(bool value) => changed();
}

/// <summary>Choose what to take from the file.</summary>
public sealed partial class SetupItemsStep(SetupFileStep file) : WizardStep
{
    private SetupImportPlan? _shown;

    public override string Title => "Choose";

    public override string Description => "Choose what to bring into this app. Things that are already here stay as they are.";

    public ObservableCollection<SetupItemChoice> Servers { get; } = [];
    public ObservableCollection<SetupItemChoice> Agents { get; } = [];
    public ObservableCollection<SetupItemChoice> Groups { get; } = [];
    public ObservableCollection<SetupItemChoice> Settings { get; } = [];

    public IReadOnlyList<SetupImportItem> Selected =>
        Servers.Concat(Agents).Concat(Groups).Concat(Settings).Where(c => c.IsSelected && c.CanImport).Select(c => c.Item).ToList();

    public override Task OnEnterAsync()
    {
        if (file.Plan is { } plan && !ReferenceEquals(plan, _shown))
        {
            _shown = plan;
            foreach (var list in new[] { Servers, Agents, Groups, Settings })
            {
                list.Clear();
            }

            foreach (var item in plan.Items)
            {
                var list = item.Kind switch
                {
                    SetupItemKind.Server => Servers,
                    SetupItemKind.RemoteAgent => Agents,
                    SetupItemKind.SyncGroup => Groups,
                    _ => Settings,
                };
                list.Add(new SetupItemChoice(item, Validate));
            }
        }

        return Task.CompletedTask;
    }

    protected override string? GetProblem()
    {
        var selected = Selected;
        if (selected.Count == 0)
        {
            return "Choose at least one thing to import.";
        }

        return _shown?.SelectionProblems(selected).FirstOrDefault();
    }
}
