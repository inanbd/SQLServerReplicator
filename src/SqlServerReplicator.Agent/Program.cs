using Microsoft.Extensions.Hosting;
using SqlServerReplicator.Agent;
using SqlServerReplicator.Storage;

// SQL Server Replicator Agent: runs the sync groups as a Windows service.
//   SqlServerReplicator.Agent.exe                      run (as the service, or in a console for troubleshooting)
//   SqlServerReplicator.Agent.exe install --allow-user <SID> [--result <file>]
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

var options = new AgentOptions
{
    DataFolder = dataFolder,
    AllowedUserSids = AgentSettings.Read(dataFolder).AllowedUserSids,
};
using var host = AgentHost.Build(options, new DpapiCredentialProtector(DpapiCredentialProtector.AgentPurpose), args);
await host.RunAsync();
return 0;
