namespace SqlServerReplicator.App.Services;

public enum PageKind
{
    Dashboard,
    Servers,
    Publications,
    Subscriptions,
    Activity,
    Settings,
}

/// <summary>Lets any page ask the main window to show another page.</summary>
public sealed class NavigationService
{
    public event EventHandler<PageKind>? NavigationRequested;

    public void NavigateTo(PageKind page) => NavigationRequested?.Invoke(this, page);
}
