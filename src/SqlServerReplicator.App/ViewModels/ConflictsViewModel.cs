using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.App.ViewModels;

/// <summary>A merge conflict as shown in the list.</summary>
public sealed class ConflictRow(MergeConflict conflict)
{
    public MergeConflict Conflict { get; } = conflict;
    public string Table => Conflict.QualifiedTable;
    public string TypeText => Conflict.TypeText;
    public string Origin => Conflict.OriginDatasource;
    public DateTimeOffset? Time => Conflict.Time;
    public string? Reason => Conflict.Reason;
}

/// <summary>
/// Lists the conflicts merge replication recorded for one publication and lets the user keep the
/// winner (dismiss) or use the losing version instead.
/// </summary>
public sealed partial class ConflictsViewModel : ObservableObject
{
    private readonly MergeConflictReader _reader;
    private readonly QuickActions _actions;
    private readonly ServerRegistration _server;
    private readonly string _database;
    private readonly string _publication;
    private int _detailVersion;

    public ConflictsViewModel(MergeConflictReader reader, QuickActions actions, ServerRegistration server, string database, string publication)
    {
        _reader = reader;
        _actions = actions;
        _server = server;
        _database = database;
        _publication = publication;
    }

    public string WindowTitle => $"Conflicts in '{_publication}'";
    public string Subtitle => $"{_server.EffectiveName} · {_database}";

    public ObservableCollection<ConflictRow> Items { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(KeepCurrentCommand))]
    private ConflictRow? _selected;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UseLosingVersionCommand))]
    private MergeConflictDetail? _detail;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string? _error;

    [ObservableProperty]
    private string? _detailError;

    public string CountText => Items.Count switch
    {
        0 => "No conflicts. Every change was applied everywhere.",
        1 => "1 conflict",
        var n => $"{n} conflicts",
    };

    public bool IsEmpty => Items.Count == 0 && !IsLoading && Error is null;

    /// <summary>Explains what "Use the losing version" can do for the selected conflict.</summary>
    public string? LosingVersionHint => Detail is null
        ? null
        : Detail.CanApplyLosingVersion
            ? "Use the losing version to replace the current row with it; the change is then sent to every subscriber."
            : Detail.Conflict.CanApplyLosingVersion
                ? "The row or its losing version no longer exists, so only dismissing is possible."
                : "For this kind of conflict you can only keep the current data and dismiss it.";

    public async Task LoadAsync()
    {
        IsLoading = true;
        Error = null;
        var selectedKey = Selected?.Conflict is { } c ? (c.RowGuid, c.OriginDatasource, c.Article) : default;
        try
        {
            var conflicts = await Task.Run(() => _reader.GetConflictsAsync(_server, _database, _publication));
            Items.Clear();
            foreach (var conflict in conflicts)
            {
                Items.Add(new ConflictRow(conflict));
            }

            Selected = Items.FirstOrDefault(i => (i.Conflict.RowGuid, i.Conflict.OriginDatasource, i.Conflict.Article) == selectedKey) ?? Items.FirstOrDefault();
        }
        catch (Exception ex)
        {
            Error = SqlErrorTranslator.ToFriendlyMessage(ex);
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(CountText));
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    async partial void OnSelectedChanged(ConflictRow? value)
    {
        var version = ++_detailVersion;
        Detail = null;
        DetailError = null;
        OnPropertyChanged(nameof(LosingVersionHint));
        if (value is null)
        {
            return;
        }

        try
        {
            var detail = await Task.Run(() => _reader.GetDetailAsync(_server, _database, value.Conflict));
            if (version == _detailVersion)
            {
                Detail = detail;
            }
        }
        catch (Exception ex)
        {
            if (version == _detailVersion)
            {
                DetailError = SqlErrorTranslator.ToFriendlyMessage(ex);
            }
        }

        OnPropertyChanged(nameof(LosingVersionHint));
    }

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync();

    private bool CanKeepCurrent() => Selected is not null;

    [RelayCommand(CanExecute = nameof(CanKeepCurrent))]
    private async Task KeepCurrentAsync()
    {
        if (Selected is not { } row)
        {
            return;
        }

        if (await _actions.RunAsync(MergeScriptBuilder.DismissConflict(ScriptTarget.For(_server), _database, row.Conflict),
                "The current data was kept and the conflict dismissed."))
        {
            await LoadAsync();
        }
    }

    private bool CanUseLosingVersion() => Detail?.CanApplyLosingVersion == true;

    [RelayCommand(CanExecute = nameof(CanUseLosingVersion))]
    private async Task UseLosingVersionAsync()
    {
        if (Detail is not { } detail)
        {
            return;
        }

        var changed = detail.Columns.Where(c => c.CanApply && c.Differs).Select(c => c.Column).ToList();
        if (await _actions.RunAsync(MergeScriptBuilder.ApplyLosingVersion(ScriptTarget.For(_server), _database, detail),
                "The losing version is now the current row. It reaches the subscribers at their next synchronization.",
                "Use the losing version?",
                $"The row in {detail.Conflict.QualifiedTable} is replaced with the version from {detail.Conflict.OriginDatasource}" +
                (changed.Count > 0 ? $" (changes {string.Join(", ", changed)})" : string.Empty) +
                ". Merge replication then sends it to every subscriber.",
                "Use losing version"))
        {
            await LoadAsync();
        }
    }
}
