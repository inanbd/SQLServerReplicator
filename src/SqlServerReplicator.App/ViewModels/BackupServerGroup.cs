using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.App.ViewModels;

/// <summary>A server on the Backups page, with its databases. It can be folded to one line.</summary>
public sealed partial class BackupServerGroup(Guid serverId, BackupsViewModel page) : ObservableObject
{
    private bool _isOpen;
    private bool _isOpenNarrowed = true;
    private bool _isNarrowed;

    public Guid ServerId { get; } = serverId;

    /// <summary>Every database of the server that is in a plan, also those the search or the filter leaves out.</summary>
    public IReadOnlyList<BackupRow> Rows { get; private set; } = [];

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

    public void Update(IReadOnlyList<BackupRow> rows)
    {
        var before = Summary;
        Rows = rows;
        Name = rows[0].ServerName;
        Summary = SyncServerSummary.Of(rows.Select(r => r.Entry));

        // A problem that comes up, or a first backup that starts, opens the server while the page is on screen.
        if (Summary.StartsOpen && !before.StartsOpen)
        {
            IsOpen = true;
        }

        BackUpAllCommand.NotifyCanExecuteChanged();
    }

    private bool CanBackUpAll => Rows.Any(r => !r.IsPaused);

    [RelayCommand(CanExecute = nameof(CanBackUpAll))]
    private Task BackUpAllAsync() => page.BackUpServerAsync(this);
}
