using SqlServerReplicator.App.Services;
using Wpf.Ui.Controls;

namespace SqlServerReplicator.App.ViewModels;

public sealed record NavItem(PageKind Kind, string Title, SymbolRegular Icon, object Page);

public sealed partial class MainViewModel : ObservableObject
{
    public MainViewModel(
        DashboardViewModel dashboard,
        ServersViewModel servers,
        PublicationsViewModel publications,
        SubscriptionsViewModel subscriptions,
        SyncViewModel sync,
        BackupsViewModel backups,
        ActivityViewModel activity,
        SettingsViewModel settings,
        NavigationService navigation,
        ToastService toast,
        OverviewState overview)
    {
        Toast = toast;
        Overview = overview;
        _navigation = navigation;
        NavItems =
        [
            new(PageKind.Dashboard, "Dashboard", SymbolRegular.Board24, dashboard),
            new(PageKind.Servers, "Servers", SymbolRegular.Server24, servers),
            new(PageKind.Publications, "Publications", SymbolRegular.DatabaseArrowRight24, publications),
            new(PageKind.Subscriptions, "Subscriptions", SymbolRegular.ArrowSyncCircle24, subscriptions),
            new(PageKind.Sync, "Sync", SymbolRegular.ArrowSync24, sync),
            new(PageKind.Backups, "Backups", SymbolRegular.DatabaseArrowDown20, backups),
            new(PageKind.Activity, "Activity", SymbolRegular.History24, activity),
        ];
        SettingsItem = new NavItem(PageKind.Settings, "Settings", SymbolRegular.Settings24, settings);
        navigation.NavigationRequested += (_, kind) =>
        {
            if (kind == PageKind.Settings)
            {
                OpenSettings();
            }
            else
            {
                SelectedItem = NavItems.First(n => n.Kind == kind);
            }
        };
        _selectedItem = NavItems[0];
        _currentPage = dashboard;
    }

    private readonly NavigationService _navigation;

    public IReadOnlyList<NavItem> NavItems { get; }
    public NavItem SettingsItem { get; }
    public ToastService Toast { get; }
    public OverviewState Overview { get; }

    [ObservableProperty]
    private NavItem? _selectedItem;

    [ObservableProperty]
    private object? _currentPage;

    [ObservableProperty]
    private bool _isSettingsSelected;

    partial void OnSelectedItemChanged(NavItem? value)
    {
        if (value is not null)
        {
            Show(value);
        }
    }

    private void Show(NavItem item)
    {
        IsSettingsSelected = item == SettingsItem;
        _navigation.Current = item.Kind;
        CurrentPage = item.Page;
        if (item.Page is IPageViewModel page)
        {
            _ = page.OnNavigatedToAsync();
        }
    }

    [RelayCommand]
    private void OpenSettings()
    {
        SelectedItem = null;
        Show(SettingsItem);
    }

    [RelayCommand]
    private void CloseToast() => Toast.IsOpen = false;
}

/// <summary>Pages that refresh their data when shown.</summary>
public interface IPageViewModel
{
    Task OnNavigatedToAsync();
}
