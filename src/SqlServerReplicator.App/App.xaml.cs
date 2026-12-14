using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using SqlServerReplicator.App.Services;
using SqlServerReplicator.App.ViewModels;
using SqlServerReplicator.App.Views;
using SqlServerReplicator.Core.Abstractions;
using SqlServerReplicator.SqlServer;
using SqlServerReplicator.Storage;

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
        window.Show();

        _services.GetRequiredService<OverviewState>().SetAutoRefresh(settings.RefreshSeconds);
        await _services.GetRequiredService<DashboardViewModel>().OnNavigatedToAsync();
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
        services.AddSingleton<IActivityLog, SqliteActivityLog>();
        services.AddSingleton<ISettingsStore, SqliteSettingsStore>();

        // SQL Server
        services.AddSingleton<ISqlConnectionFactory, SqlConnectionFactory>();
        services.AddSingleton<ServerInspector>();
        services.AddSingleton<ScriptRunner>();
        services.AddSingleton<ReplicationMonitor>();
        services.AddSingleton<ReplicationDetailsReader>();
        services.AddSingleton<ReplicationOverviewService>();
        services.AddSingleton<MergeConflictReader>();

        // App services
        services.AddSingleton<AppSettings>();
        services.AddSingleton<ServerCatalog>();
        services.AddSingleton<OverviewState>();
        services.AddSingleton<ScriptExecutionService>();
        services.AddSingleton<DialogService>();
        services.AddSingleton<ToastService>();
        services.AddSingleton<ThemeService>();
        services.AddSingleton<NavigationService>();
        services.AddSingleton<WizardLauncher>();
        services.AddSingleton<QuickActions>();

        // Pages
        services.AddSingleton<DashboardViewModel>();
        services.AddSingleton<ServersViewModel>();
        services.AddSingleton<PublicationsViewModel>();
        services.AddSingleton<SubscriptionsViewModel>();
        services.AddSingleton<ActivityViewModel>();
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
