using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SqlServerReplicator.Agent;
using SqlServerReplicator.Storage;

// SQL Server Replicator Agent: runs the sync groups as a Windows service.
//   SqlServerReplicator.Agent.exe                      run (as the service, or in a console for troubleshooting)
//   SqlServerReplicator.Agent.exe install --allow-user <SID> [--result <file>]
//   SqlServerReplicator.Agent.exe install --join <join.json> [--replace]    (managed through a control database)
//   SqlServerReplicator.Agent.exe start [--result <file>]
//   SqlServerReplicator.Agent.exe uninstall [--remove-data] [--result <file>]
if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("The SQL Server Replicator Agent runs on Windows.");
    return 1;
}

if (args.Length > 0 && args[0] is "install" or "start" or "uninstall")
{
    return ServiceInstaller.Run(args);
}

var dataFolder = AgentOptions.DefaultDataFolder;
try
{
    AgentHost.SecureDataFolder(dataFolder);
}
catch (UnauthorizedAccessException)
{
    Console.Error.WriteLine($"The agent needs administrator rights to open {dataFolder}. Run it as an administrator, or start the service.");
    return 5;
}

// The installer can't encrypt for the service's account, so it leaves a join file for the service to take in.
var protector = new DpapiCredentialProtector(DpapiCredentialProtector.AgentPurpose);
var (settings, joined) = AgentSettings.TakeInPendingJoin(dataFolder, protector);
var options = new AgentOptions
{
    DataFolder = dataFolder,
    AllowedUserSids = settings.AllowedUserSids,
    Control = settings.Control,
};
using var host = AgentHost.Build(options, protector, args);
if (joined is not null)
{
    host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("SqlServerReplicator.Agent").LogInformation("{Message}", joined);
}

await host.RunAsync();
return 0;
