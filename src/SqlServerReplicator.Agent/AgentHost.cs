using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SqlServerReplicator.Core.Abstractions;
using SqlServerReplicator.SqlServer;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.Agent;

/// <summary>The agent's settings file (agent.json in the data folder), written by the installer.</summary>
public sealed record AgentSettings
{
    /// <summary>Windows accounts (SIDs) allowed to use the agent besides the system and administrators.</summary>
    public IReadOnlyList<string> AllowedUserSids { get; init; } = [];

    public const string FileName = "agent.json";

    public static AgentSettings Read(string dataFolder)
    {
        var path = Path.Combine(dataFolder, FileName);
        return File.Exists(path)
            ? JsonSerializer.Deserialize<AgentSettings>(File.ReadAllText(path), AgentProtocol.Json) ?? new AgentSettings()
            : new AgentSettings();
    }

    public void Write(string dataFolder) =>
        File.WriteAllText(Path.Combine(dataFolder, FileName), JsonSerializer.Serialize(this, new JsonSerializerOptions(AgentProtocol.Json) { WriteIndented = true }));
}

public static class AgentHost
{
    /// <summary>Puts the agent's services together: the Sync Agent itself and the pipe the app talks to.</summary>
    public static IHost Build(AgentOptions options, ICredentialProtector protector, string[]? args = null, Action<ILoggingBuilder>? logging = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
            ApplicationName = AgentProtocol.ServiceDisplayName,
        });
        builder.Services.AddWindowsService(o => o.ServiceName = AgentProtocol.ServiceName);
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(30));
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(protector);
        builder.Services.AddSingleton(new AgentStore(options.DatabasePath, protector));
        builder.Services.AddSingleton<ISqlConnectionFactory, SqlConnectionFactory>();
        builder.Services.AddSingleton<SyncAgent>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<SyncAgent>());
        builder.Services.AddHostedService<AgentPipeServer>();
        logging?.Invoke(builder.Logging);
        return builder.Build();
    }

    /// <summary>
    /// Creates the data folder so that only the system and the administrators can open it: it holds
    /// the servers' passwords (encrypted for the system account, but there's no reason to show them).
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static void SecureDataFolder(string folder)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
        {
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        }

        var directory = new DirectoryInfo(folder);
        if (!directory.Exists)
        {
            directory.Create(security);
        }
        else
        {
            directory.SetAccessControl(security);
        }
    }
}
