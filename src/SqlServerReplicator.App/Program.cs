using Velopack;

namespace SqlServerReplicator.App;

/// <summary>Starts the app. Velopack goes first: during install, update and uninstall it runs its steps here and exits.</summary>
public static class Program
{
    /// <summary>The version the app was just updated to, when this start follows "Restart to update".</summary>
    public static string? UpdatedTo { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        VelopackApp.Build()
            .SetArgs(args)
            .OnRestarted(version => UpdatedTo = version.ToString())
            .Run();

        Services.AccessibleNames.Register();
        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
