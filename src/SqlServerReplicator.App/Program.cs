using Velopack;

namespace SqlServerReplicator.App;

/// <summary>Starts the app. Velopack goes first: during install, update and uninstall it runs its steps here and exits.</summary>
public static class Program
{
    /// <summary>The version the app was just updated to, when this start follows "Restart to update".</summary>
    public static string? UpdatedTo { get; private set; }

    /// <summary>This copy's hold on being the only one running for this Windows sign-in.</summary>
    public static Services.SingleInstance? Instance { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        VelopackApp.Build()
            .SetArgs(args)

            // Applying a waiting update closes every copy of the app, also one that is changing a server right now. Opening
            // the app again must only bring that one forward; the update waits for a start with no copy running.
            .SetAutoApplyOnStartup(!Services.SingleInstance.IsRunning())
            .OnBeforeUninstallFastCallback(_ => Services.WindowsStartup.Set(false))
            .OnRestarted(version => UpdatedTo = version.ToString())
            .Run();

        using var instance = Services.SingleInstance.Acquire();
        if (!instance.IsFirst)
        {
            // Opening the app again brings the running copy forward. At sign-in, the running copy is enough.
            if (!Services.WindowsStartup.StartedAtSignIn)
            {
                instance.ShowRunningCopy();
            }

            return;
        }

        Instance = instance;
        Services.AccessibleNames.Register();
        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
