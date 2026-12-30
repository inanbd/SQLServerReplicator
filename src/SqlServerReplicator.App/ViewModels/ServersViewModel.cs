using System.ComponentModel;
using System.Windows.Data;
using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.App.ViewModels;

public enum ConnectionState
{
    Unknown,
    Checking,
    Online,
    Offline,
}

public sealed partial class ServerItemViewModel(ServerRegistration registration) : ObservableObject
{
    public ServerRegistration Registration { get; private set; } = registration;
    public string Name => Registration.EffectiveName;
    public string Address => Registration.Address;
    public string GroupName => string.IsNullOrWhiteSpace(Registration.Group) ? "Servers" : Registration.Group!;

    [ObservableProperty]
    private ConnectionState _state;

    [ObservableProperty]
    private ServerInfo? _info;

    [ObservableProperty]
    private string? _error;

    public string Detail => Info is not null
        ? $"{Info.VersionName} · {Info.Edition}"
        : Registration.VersionText is not null ? $"{Registration.VersionText} · {Registration.EditionText}" : "Not checked yet";

    public bool IsChecking => State == ConnectionState.Checking;

    public string StatusText => State switch
    {
        ConnectionState.Checking => "Checking…",
        ConnectionState.Online => "Online",
        ConnectionState.Offline => "Unreachable",
        _ => "Not checked",
    };

    public HealthLevel Health => State switch
    {
        ConnectionState.Online => HealthLevel.Healthy,
        ConnectionState.Offline => HealthLevel.Error,
        _ => HealthLevel.Unknown,
    };

    public string RolesText
    {
        get
        {
            if (Info is null)
            {
                return string.Empty;
            }

            var roles = new List<string>();
            if (Info.IsOwnDistributor || Info.Distributor.LocalDistributionDatabases.Count > 0)
            {
                roles.Add(Info.Distributor.HasRemotePublishers ? "Distributor for other servers too" : "Distributor");
            }
            else if (Info.UsesRemoteDistributor)
            {
                roles.Add($"Uses the distributor on {Info.Distributor.DistributorServer}");
            }

            var published = Info.Databases.Count(d => d.HasAnyPublication);
            if (published > 0)
            {
                roles.Add(published == 1 ? "Publishes 1 database" : $"Publishes {published} databases");
            }

            var subscribed = Info.Databases.Count(d => d.IsSubscribed);
            if (subscribed > 0)
            {
                roles.Add(subscribed == 1 ? "Receives 1 database" : $"Receives {subscribed} databases");
            }

            // SQL Server Agent has its own row next to this one.
            return roles.Count == 0 ? "Not replicating yet" : string.Join(" · ", roles);
        }
    }

    /// <summary>What the server can do, without the version and name, which have their own rows.</summary>
    public string CapabilityText => Info is null ? string.Empty : ServerEditorViewModel.DescribeRoles(Info, includeVersion: false);

    public IReadOnlyList<DatabaseInfo> UserDatabases => Info?.Databases.Where(d => d.IsUserDatabase).ToList() ?? [];

    public bool CanSetUpDistribution => Info is { NeedsDistribution: true } && ReplicationCapabilities.CanDistribute(Info).IsSupported;

    public bool CanStopUsingDistributor => Info?.UsesRemoteDistributor == true;

    /// <summary>Its own snapshots (and those of publishers that use it) are written to its snapshot folder.</summary>
    public bool CanCheckSnapshotFolder => Info?.IsOwnDistributor == true;

    public void Update(ServerRegistration registration)
    {
        Registration = registration;
        OnPropertyChanged(string.Empty);
    }

    partial void OnStateChanged(ConnectionState value)
    {
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(Health));
        OnPropertyChanged(nameof(IsChecking));
    }

    partial void OnInfoChanged(ServerInfo? value)
    {
        OnPropertyChanged(nameof(Detail));
        OnPropertyChanged(nameof(RolesText));
        OnPropertyChanged(nameof(CapabilityText));
        OnPropertyChanged(nameof(UserDatabases));
        OnPropertyChanged(nameof(CanSetUpDistribution));
        OnPropertyChanged(nameof(CanStopUsingDistributor));
        OnPropertyChanged(nameof(CanCheckSnapshotFolder));
    }
}

/// <summary>The registered SQL Server instances, grouped, with their status and roles.</summary>
public sealed partial class ServersViewModel : ObservableObject, IPageViewModel
{
    private readonly ServerCatalog _catalog;
    private readonly WizardLauncher _launcher;
    private readonly DialogService _dialogs;
    private readonly ToastService _toast;
    private readonly OverviewState _overview;
    private readonly QuickActions _actions;
    private readonly ServerInspector _inspector;
    private readonly SnapshotFolderService _snapshotFolders;
    private bool _checkedOnce;

    public ServersViewModel(ServerCatalog catalog, WizardLauncher launcher, DialogService dialogs, ToastService toast, OverviewState overview, QuickActions actions,
        ServerInspector inspector, SnapshotFolderService snapshotFolders)
    {
        _inspector = inspector;
        _snapshotFolders = snapshotFolders;
        _catalog = catalog;
        _launcher = launcher;
        _dialogs = dialogs;
        _toast = toast;
        _overview = overview;
        _actions = actions;
        View = CollectionViewSource.GetDefaultView(Items);
        View.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ServerItemViewModel.GroupName)));
        View.Filter = o => o is ServerItemViewModel s && (string.IsNullOrWhiteSpace(SearchText) ||
                                                           s.Name.Contains(SearchText, StringComparison.OrdinalIgnoreCase) ||
                                                           s.Address.Contains(SearchText, StringComparison.OrdinalIgnoreCase));
        catalog.Changed += (_, _) => Sync();
        Sync();
    }

    public ObservableCollection<ServerItemViewModel> Items { get; } = [];
    public ICollectionView View { get; }

    [ObservableProperty]
    private ServerItemViewModel? _selected;

    [ObservableProperty]
    private string? _searchText;

    public bool IsEmpty => Items.Count == 0;

    partial void OnSearchTextChanged(string? value) => View.Refresh();

    public async Task OnNavigatedToAsync()
    {
        if (!_checkedOnce)
        {
            _checkedOnce = true;
            await CheckAllAsync();
        }
        else
        {
            await CheckChangedAsync();
        }
    }

    /// <summary>
    /// Checks the servers again whose facts are out of date: running a script on a server drops them, because it can
    /// change its roles. Without this the page would go on showing, and deciding by, how the server was before.
    /// </summary>
    private Task CheckChangedAsync() => Task.WhenAll(Items
        .Where(i => i.State == ConnectionState.Online && _catalog.GetCachedInfo(i.Registration.Id) is null)
        .ToList()
        .Select(CheckAsync));

    /// <summary>Runs a wizard opened from this page, then shows what it changed.</summary>
    private async Task RunWizardAsync(Task<bool> wizard)
    {
        await wizard;
        await CheckChangedAsync();
    }

    private void Sync()
    {
        var wasEmpty = Items.Count == 0;
        foreach (var removed in Items.Where(i => _catalog.Find(i.Registration.Id) is null).ToList())
        {
            Items.Remove(removed);
        }

        foreach (var server in _catalog.Servers)
        {
            var existing = Items.FirstOrDefault(i => i.Registration.Id == server.Id);
            if (existing is null)
            {
                Items.Add(new ServerItemViewModel(server) { Info = _catalog.GetCachedInfo(server.Id) });
            }
            else
            {
                existing.Update(server);
            }
        }

        View.Refresh();
        Selected ??= ListSelection.Restore<ServerItemViewModel>(View, wasEmpty, _ => false);
        OnPropertyChanged(nameof(IsEmpty));
    }

    [RelayCommand]
    private async Task CheckAllAsync()
    {
        using var gate = new SemaphoreSlim(4);
        await Task.WhenAll(Items.ToList().Select(async item =>
        {
            await gate.WaitAsync();
            try
            {
                await CheckAsync(item);
            }
            finally
            {
                gate.Release();
            }
        }));
    }

    [RelayCommand]
    private async Task CheckAsync(ServerItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        item.State = ConnectionState.Checking;
        item.Error = null;
        try
        {
            item.Info = await _catalog.InspectAsync(item.Registration);
            item.State = ConnectionState.Online;
        }
        catch (Exception ex)
        {
            item.State = ConnectionState.Offline;
            item.Error = SqlErrorTranslator.ToFriendlyMessage(ex);
        }
    }

    [RelayCommand]
    private async Task AddAsync()
    {
        var server = await _launcher.AddServerAsync();
        if (server is not null)
        {
            var item = Items.FirstOrDefault(i => i.Registration.Id == server.Id);
            SearchText = string.Empty; // The new server has to be in the list, whatever was searched for before.
            Selected = item;
            await CheckAsync(item);
            _toast.Show("Server added", $"{server.EffectiveName} was added.");
            await _overview.RefreshAsync();
        }
    }

    [RelayCommand]
    private async Task EditAsync(ServerItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        if (await _launcher.EditServerAsync(item.Registration) is not null)
        {
            await CheckAsync(Items.FirstOrDefault(i => i.Registration.Id == item.Registration.Id));
        }
    }

    [RelayCommand]
    private async Task RemoveAsync(ServerItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        if (!_dialogs.Confirm("Remove server",
                $"Remove {item.Name} from this app?\n\nThis only removes it from the list. Replication on the server keeps running and nothing on the server is changed.",
                "Remove"))
        {
            return;
        }

        await _catalog.RemoveAsync(item.Registration);
        _toast.Show("Server removed", $"{item.Name} was removed from the list.", ToastKind.Info);
        await _overview.RefreshAsync();
    }

    [RelayCommand]
    private Task SetUpDistributionAsync(ServerItemViewModel? item) => RunWizardAsync(_launcher.SetUpDistributionAsync(item?.Registration));

    /// <summary>Has SQL Server Agent on this server email when replication fails.</summary>
    [RelayCommand]
    private Task SetUpEmailAlertsAsync(ServerItemViewModel? item) => RunWizardAsync(_launcher.SetUpServerAlertsAsync(item?.Registration));

    /// <summary>Stops a publisher from using its remote distributor, for example to move it to another one.</summary>
    [RelayCommand]
    private async Task StopUsingDistributorAsync(ServerItemViewModel? item)
    {
        if (item?.Info is not { UsesRemoteDistributor: true } info)
        {
            return;
        }

        var distributorName = info.Distributor.DistributorServer!;
        var published = info.Databases.Where(d => d.HasAnyPublication).Select(d => d.Name).ToList();
        if (published.Count > 0)
        {
            _dialogs.ShowError("Remove the publications first",
                $"{item.Name} still publishes {string.Join(", ", published)} through the distributor on {distributorName}. " +
                "Remove those publications on the Publications page, then try again.");
            return;
        }

        var distributor = _catalog.FindByName(distributorName);
        var message =
            $"{item.Name} will no longer use the distributor on {distributorName}, and can't publish until distribution is set up again." +
            (distributor is null
                ? $"\n\n{distributorName} isn't registered in this app, so it keeps {info.ServerName} in its list of publishers. Remove it there with sp_dropdistpublisher."
                : string.Empty);
        if (await _actions.RunAsync(
                RemoteDistributorScriptBuilder.Disconnect(ScriptTarget.For(item.Registration), info.ServerName,
                    distributor is null ? null : ScriptTarget.For(distributor), distributorName),
                $"{item.Name} no longer uses the distributor on {distributorName}.",
                $"Stop using the distributor on {distributorName}?",
                message,
                "Stop using it"))
        {
            await CheckAsync(item);
        }
    }

    /// <summary>Checks that the Snapshot Agent can write to the distributor's snapshot folder, and fixes it when it can.</summary>
    [RelayCommand]
    private async Task CheckSnapshotFolderAsync(ServerItemViewModel? item)
    {
        if (item?.Info is not { IsOwnDistributor: true } info)
        {
            return;
        }

        try
        {
            var details = await Task.Run(() => _inspector.GetDistributorDetailsAsync(item.Registration));
            if (details.DefaultSnapshotFolder is not { Length: > 0 } folder)
            {
                _dialogs.ShowMessage("No snapshot folder", $"{item.Name} has no snapshot folder recorded for its publishers.");
                return;
            }

            _toast.Show("Checking the snapshot folder", $"SQL Server Agent on {item.Name} tries to write to {folder}.", ToastKind.Info);
            var result = await _snapshotFolders.EnsureAsync(item.Registration, info, folder);
            _toast.Show("Snapshot folder", result);
        }
        catch (Exception ex)
        {
            _dialogs.ShowError("Snapshots can't be written", ex is SnapshotFolderException ? ex.Message : SqlErrorTranslator.ToFriendlyMessage(ex));
        }
    }

    [RelayCommand]
    private Task ReplicateFromAsync(ServerItemViewModel? item) => RunWizardAsync(_launcher.ReplicateDatabasesAsync(item?.Registration));

    [RelayCommand]
    private Task NewPublicationAsync(ServerItemViewModel? item) => RunWizardAsync(_launcher.NewPublicationAsync(item?.Registration));

    [RelayCommand]
    private Task NewSyncGroupAsync(ServerItemViewModel? item) => RunWizardAsync(_launcher.NewSyncGroupAsync(item?.Registration));
}
