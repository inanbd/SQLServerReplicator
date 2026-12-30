namespace SqlServerReplicator.App.Services;

public enum PageKind
{
    Dashboard,
    Servers,
    Publications,
    Subscriptions,
    Sync,
    Backups,
    Activity,
    Settings,
}

/// <summary>Lets any page ask the main window to show another page.</summary>
public sealed class NavigationService
{
    public event EventHandler<PageKind>? NavigationRequested;

    /// <summary>The page on screen, so pages can refresh only while they are shown.</summary>
    public PageKind Current { get; set; } = PageKind.Dashboard;

    public void NavigateTo(PageKind page) => NavigationRequested?.Invoke(this, page);
}
