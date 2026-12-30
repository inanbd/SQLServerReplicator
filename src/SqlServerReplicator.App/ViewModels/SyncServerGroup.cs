using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.App.ViewModels;

/// <summary>A source server on the Sync page, with the databases that sync from it. It can be folded to one line.</summary>
public sealed partial class SyncServerGroup(string key, SyncViewModel page) : ObservableObject
{
    private bool _isOpen;
    private bool _isOpenNarrowed = true;
    private bool _isNarrowed;

    public string Key { get; } = key;

    /// <summary>Every destination that syncs from the server, also those the search or the filter leaves out.</summary>
    public IReadOnlyList<SyncListRow> Rows { get; private set; } = [];

    /// <summary>Those of the Sync Engine. The server's menu is about them: SQL Server's own agents are started and stopped one by one.</summary>
    public IReadOnlyList<SyncDestinationRow> EngineRows { get; private set; } = [];
    public bool HasEngineRows => EngineRows.Count > 0;

    /// <summary>The server also has databases that SQL Server's own replication takes care of, so the menu says it leaves them out.</summary>
    public bool HasBoth => EngineRows.Count > 0 && EngineRows.Count < Rows.Count;

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SpokenName))]
    private SyncServerSummary _summary = new();

    /// <summary>What a screen reader says for the heading.</summary>
    public string SpokenName => $"{Name}, {Summary.CountText}, {Summary.Detail}";

    public override string ToString() => SpokenName;

    /// <summary>
    /// The databases are shown. While the list is searched or filtered, that's kept apart: every server then opens to
    /// show what was found, and is as it was before when the search is cleared.
    /// </summary>
    public bool IsExpanded
    {
        get => _isNarrowed ? _isOpenNarrowed : _isOpen;
        set
        {
            if (value == IsExpanded)
            {
                return;
            }

            if (_isNarrowed)
            {
                _isOpenNarrowed = value;
            }
            else
            {
                _isOpen = value;
            }

            OnPropertyChanged();
            page.NotifyExpanded();
        }
    }

    /// <summary>Whether the server is open when the list isn't searched or filtered.</summary>
    public bool IsOpen
    {
        get => _isOpen;
        set
        {
            _isOpen = value;
            OnPropertyChanged(nameof(IsExpanded));
        }
    }

    public void SetNarrowed(bool narrowed)
    {
        _isNarrowed = narrowed;
        _isOpenNarrowed = true;
        OnPropertyChanged(nameof(IsExpanded));
    }

    public void Update(IReadOnlyList<SyncListRow> rows)
    {
        var before = Summary;
        Rows = rows;
        EngineRows = rows.OfType<SyncDestinationRow>().ToList();
        Name = rows[0].SourceServer;
        Summary = SyncServerSummary.Of(rows.Select(r => r.Entry));
        OnPropertyChanged(nameof(HasEngineRows));
        OnPropertyChanged(nameof(HasBoth));

        // A problem that comes up, or a first copy that starts, opens the server while the page is on screen.
        if (Summary.StartsOpen && !before.StartsOpen)
        {
            IsOpen = true;
        }

        SyncAllCommand.NotifyCanExecuteChanged();
        PauseAllCommand.NotifyCanExecuteChanged();
        ResumeAllCommand.NotifyCanExecuteChanged();
    }

    private bool CanSyncAll => EngineRows.Any(r => !r.IsPaused && !r.IsMemberPaused);
    private bool CanPauseAll => EngineRows.Any(r => !r.IsPaused);
    private bool CanResumeAll => EngineRows.Any(r => r.IsPaused || r.IsMemberPaused);

    [RelayCommand(CanExecute = nameof(CanSyncAll))]
    private Task SyncAllAsync() => page.SyncServerAsync(this);

    [RelayCommand(CanExecute = nameof(CanPauseAll))]
    private Task PauseAllAsync() => page.PauseServerAsync(this);

    [RelayCommand(CanExecute = nameof(CanResumeAll))]
    private Task ResumeAllAsync() => page.ResumeServerAsync(this);
}
