using System.IO;
using System.Windows;
using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Abstractions;

namespace SqlServerReplicator.App.ViewModels;

/// <summary>History of every change the app made, with the exact script that ran.</summary>
public sealed partial class ActivityViewModel(IActivityLog log, DialogService dialogs) : ObservableObject, IPageViewModel
{
    public ObservableCollection<ActivityEntry> Entries { get; } = [];

    [ObservableProperty]
    private ActivityEntry? _selected;

    public bool IsEmpty => Entries.Count == 0;

    public async Task OnNavigatedToAsync() => await RefreshAsync();

    [RelayCommand]
    private async Task RefreshAsync()
    {
        var selectedId = Selected?.Id;
        var entries = await log.GetRecentAsync(500);
        Entries.Clear();
        foreach (var entry in entries)
        {
            Entries.Add(entry);
        }

        Selected = Entries.FirstOrDefault(e => e.Id == selectedId) ?? Entries.FirstOrDefault();
        OnPropertyChanged(nameof(IsEmpty));
    }

    [RelayCommand]
    private void CopyScript()
    {
        if (Selected?.Script is { } script)
        {
            Clipboard.SetText(script);
        }
    }

    [RelayCommand]
    private void SaveScript()
    {
        if (Selected?.Script is not { } script)
        {
            return;
        }

        var path = dialogs.AskSaveFile($"activity-{Selected.Timestamp.LocalDateTime:yyyyMMdd-HHmmss}.sql", "SQL script (*.sql)|*.sql|All files (*.*)|*.*");
        if (path is not null)
        {
            File.WriteAllText(path, script);
        }
    }

    [RelayCommand]
    private async Task ClearAsync()
    {
        if (!dialogs.Confirm("Clear history", "Delete the whole activity history from this computer? Your servers aren't affected.", "Clear history", destructive: true))
        {
            return;
        }

        await log.ClearAsync();
        await RefreshAsync();
    }
}
