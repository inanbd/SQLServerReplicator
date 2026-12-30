using System.Text.Json;
using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.App.ViewModels;

/// <summary>A column of a losing change.</summary>
public sealed record SyncConflictValue(string Column, string? Value)
{
    /// <summary>What a screen reader says for the value, as the window shows it.</summary>
    public override string ToString() => $"{Column}: {Value ?? "NULL"}";
}

/// <summary>A two-way sync conflict as shown in the list.</summary>
public sealed class SyncConflictRow(SyncConflict conflict, string destination)
{
    public SyncConflict Conflict { get; } = conflict;
    public string Table => Conflict.Table;
    public string KeyText => Describe(Conflict.RowKey);
    public string Destination { get; } = destination;
    public DateTime Time => Conflict.DetectedUtc;

    public string Outcome => Conflict.SourceWon
        ? $"Changed at the source and at {Destination}; the source's change won."
        : $"Changed at the source and at {Destination}; the destination's change won.";

    public string LosingText => Conflict.LosingDelete
        ? $"The losing change deleted the row (at {(Conflict.SourceWon ? Destination : "the source")})."
        : $"The losing version of the row (from {(Conflict.SourceWon ? Destination : "the source")}):";

    public IReadOnlyList<SyncConflictValue> LosingValues => Parse(Conflict.LosingValues);

    /// <summary>"OrderId = 42, Line = 1" from the key's JSON.</summary>
    private static string Describe(string json) =>
        string.Join(", ", Parse(json).Select(v => $"{v.Column} = {v.Value ?? "NULL"}"));

    private static IReadOnlyList<SyncConflictValue> Parse(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.EnumerateObject()
                .Select(p => new SyncConflictValue(p.Name, p.Value.ValueKind switch
                {
                    JsonValueKind.Null => null,
                    JsonValueKind.String => p.Value.GetString(),
                    _ => p.Value.GetRawText(),
                }))
                .ToList();
        }
        catch (JsonException)
        {
            return [new SyncConflictValue("(row)", json)];
        }
    }
}

/// <summary>
/// The losing changes a two-way sync group logged at its source. The winning version is already in
/// every database; the user reviews the losers and dismisses them.
/// </summary>
public sealed partial class SyncConflictsViewModel : ObservableObject
{
    private readonly SyncConflictReader _reader;
    private readonly ServerRegistration _source;
    private readonly SyncGroup _group;
    private readonly IReadOnlyDictionary<Guid, string> _destinations;
    private readonly DialogService _dialogs;

    public SyncConflictsViewModel(DialogService dialogs, SyncConflictReader reader, ServerRegistration source, SyncGroup group, IReadOnlyList<SyncDestinationRow> destinations)
    {
        _dialogs = dialogs;
        _reader = reader;
        _source = source;
        _group = group;
        _destinations = destinations.ToDictionary(d => d.Member.Id, d => d.Name);
    }

    public string WindowTitle => $"Conflicts in '{_group.Name}'";
    public string Subtitle => $"Kept in {_source.EffectiveName} · {_group.SourceDatabase}";
    public string PolicyText => $"Rule: {_group.ConflictPolicy.DisplayName().ToLowerInvariant()}.";

    public ObservableCollection<SyncConflictRow> Items { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DismissCommand))]
    private SyncConflictRow? _selected;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string? _error;

    public bool IsEmpty => !IsLoading && Error is null && Items.Count == 0;

    public string CountText => Items.Count switch
    {
        0 => "No conflicts",
        1 => "1 conflict",
        1000 => "The newest 1,000 conflicts",
        var n => $"{n} conflicts",
    };

    [RelayCommand]
    public async Task LoadAsync()
    {
        IsLoading = true;
        Error = null;
        try
        {
            var conflicts = await Task.Run(() => _reader.ReadAsync(_source, _group.SourceDatabase, _group.Id));
            var selectedId = Selected?.Conflict.Id;
            Items.Clear();
            foreach (var conflict in conflicts)
            {
                Items.Add(new SyncConflictRow(conflict, _destinations.GetValueOrDefault(conflict.MemberId) ?? "a removed destination"));
            }

            Selected = Items.FirstOrDefault(i => i.Conflict.Id == selectedId) ?? Items.FirstOrDefault();
        }
        catch (Exception ex)
        {
            Error = SqlErrorTranslator.ToFriendlyMessage(ex);
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(CountText));
        }
    }

    private bool CanDismiss() => Selected is not null;

    /// <summary>Keeps the current data and removes the conflict from the list.</summary>
    [RelayCommand(CanExecute = nameof(CanDismiss))]
    private Task DismissAsync() => Selected is { } row ? RemoveAsync([row.Conflict.Id]) : Task.CompletedTask;

    [RelayCommand]
    private Task DismissAllAsync() =>
        _dialogs.Confirm("Clear the list of conflicts?",
            $"This deletes every conflict logged for '{_group.Name}', including any that aren't shown here. The changes that lost can't be looked up afterwards. " +
            "The data in your databases stays as it is.",
            "Clear the list", destructive: true)
            ? RemoveAsync(null)
            : Task.CompletedTask;

    private async Task RemoveAsync(IReadOnlyCollection<long>? ids)
    {
        try
        {
            var index = Selected is null ? 0 : Items.IndexOf(Selected);
            await Task.Run(() => _reader.DismissAsync(_source, _group.SourceDatabase, _group.Id, ids));
            await LoadAsync();
            Selected = Items.Count == 0 ? null : Items[Math.Min(index, Items.Count - 1)];
        }
        catch (Exception ex)
        {
            Error = SqlErrorTranslator.ToFriendlyMessage(ex);
        }
    }
}
