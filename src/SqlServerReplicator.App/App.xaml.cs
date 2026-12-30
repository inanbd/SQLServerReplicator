using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using SqlServerReplicator.App.Services;
using SqlServerReplicator.App.ViewModels;
using SqlServerReplicator.App.Views;
using SqlServerReplicator.Core.Abstractions;
using SqlServerReplicator.SqlServer;
using SqlServerReplicator.Storage;
using SqlServerReplicator.Sync.Mail;

namespace SqlServerReplicator.App;

public partial class App : Application
{
    private ServiceProvider? _services;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, args) => args.SetObserved();

        var services = new ServiceCollection();
        ConfigureServices(services);
        _services = services.BuildServiceProvider();

        var settings = _services.GetRequiredService<AppSettings>();
        try
        {
            await settings.LoadAsync();
            await _services.GetRequiredService<ServerCatalog>().LoadAsync();
            await _services.GetRequiredService<AgentDirectory>().LoadAsync();
        }
        catch (Exception ex)
        {
            MessageWindow.Show(null, "SQL Server Replicator can't start",
                $"The app's settings couldn't be loaded.\n\n{ex.Message}", MessageKind.Error, "Close", null, false);
            Shutdown(1);
            return;
        }

        var window = _services.GetRequiredService<MainWindow>();
        MainWindow = window;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        _services.GetRequiredService<ThemeService>().Apply(settings.Theme, window);
        SetUpBackgroundWatching(window);

        _services.GetRequiredService<OverviewState>().SetAutoRefresh(settings.RefreshSeconds);
        SetUpUpdates(window);
        await _services.GetRequiredService<DashboardViewModel>().OnNavigatedToAsync();
    }

    private void SetUpUpdates(MainWindow window)
    {
        var services = _services!;
        var updates = services.GetRequiredService<UpdateService>();
        var presence = services.GetRequiredService<TrayPresence>();
        updates.ExitRequested += (_, _) => presence.Exit();
        updates.StartAutomaticChecks();
        services.GetRequiredService<AgentUpdateService>().Start(window);
        if (Program.UpdatedTo is { } version)
        {
            services.GetRequiredService<ToastService>().Show("Updated", $"SQL Server Replicator is now version {version}.");
        }
    }

    /// <summary>
    /// The notification-area icon shows alerts and stays while the Sync Agent runs on this computer; with
    /// it, closing the window only hides it (see <see cref="TrayPresence"/>). "Start with Windows" starts
    /// the app hidden, and starting it again while it runs brings the window forward.
    /// </summary>
    private void SetUpBackgroundWatching(MainWindow window)
    {
        var services = _services!;
        services.GetRequiredService<AlertService>();
        var presence = services.GetRequiredService<TrayPresence>();

        // Signing out or shutting Windows down must close the app, not hide it.
        SessionEnding += (_, _) => presence.AllowClose();
        presence.Start(window, hidden: WindowsStartup.StartedAtSignIn);
        Program.Instance?.OnShowRequested(() => Dispatcher.BeginInvoke(presence.ShowWindow));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _services?.Dispose();
        base.OnExit(e);
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        // Storage
        services.AddSingleton(_ => new AppDatabase(AppDatabase.DefaultPath));
        services.AddSingleton<ICredentialProtector, DpapiCredentialProtector>();
        services.AddSingleton<IServerRepository, SqliteServerRepository>();
        services.AddSingleton<SqliteRemoteAgentRepository>();
        services.AddSingleton<IActivityLog, SqliteActivityLog>();
        services.AddSingleton<ISettingsStore, SqliteSettingsStore>();

        // SQL Server
        services.AddSingleton<ISqlConnectionFactory, SqlConnectionFactory>();
        services.AddSingleton<ServerInspector>();
        services.AddSingleton<ScriptRunner>();
        services.AddSingleton<ReplicationMonitor>();
        services.AddSingleton<ReplicationDetailsReader>();
        services.AddSingleton<SnapshotFolderChecker>();
        services.AddSingleton<ReplicationOverviewService>();
        services.AddSingleton<MergeConflictReader>();
        services.AddSingleton<SyncConflictReader>();
        services.AddSingleton<BackupReader>();

        // App services
        services.AddSingleton<AppSettings>();
        services.AddSingleton<ServerCatalog>();
        services.AddSingleton<SyncAgentService>();
        services.AddSingleton<AgentDirectory>();
        services.AddSingleton<AgentPackageService>();
        services.AddSingleton<SetupService>();
        services.AddSingleton<OverviewState>();
        services.AddSingleton<ScriptExecutionService>();
        services.AddSingleton<DialogService>();
        services.AddSingleton<ToastService>();
        services.AddSingleton<ThemeService>();
        services.AddSingleton<NavigationService>();
        services.AddSingleton<WizardLauncher>();
        services.AddSingleton<QuickActions>();
        services.AddSingleton<EmailSender>();
        services.AddSingleton<TrayService>();
        services.AddSingleton<TrayPresence>();
        services.AddSingleton<AlertService>();
        services.AddSingleton<UpdateService>();
        services.AddSingleton<AgentUpdateService>();
        services.AddSingleton<SnapshotFolderService>();

        // Pages
        services.AddSingleton<DashboardViewModel>();
        services.AddSingleton<ServersViewModel>();
        services.AddSingleton<PublicationsViewModel>();
        services.AddSingleton<SubscriptionsViewModel>();
        services.AddSingleton<SyncViewModel>();
        services.AddSingleton<BackupsViewModel>();
        services.AddSingleton<ActivityViewModel>();
        services.AddSingleton<SetupExportViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<MainWindow>();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        MessageWindow.Show(MainWindow, "Something went wrong",
            $"{SqlErrorTranslator.ToFriendlyMessage(e.Exception)}\n\nThe app will keep running. If this keeps happening, check the Activity page and your server connections.",
            MessageKind.Error, "OK", null, false);
    }
}
