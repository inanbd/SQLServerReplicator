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
using SqlServerReplicator.Sync.Control;
using SqlServerReplicator.Sync.Mail;

namespace SqlServerReplicator.Agent;

/// <summary>The agent's settings file (agent.json in the data folder), written by the installer.</summary>
public sealed record AgentSettings
{
    /// <summary>Windows accounts (SIDs) allowed to use the agent besides the system and administrators.</summary>
    public IReadOnlyList<string> AllowedUserSids { get; init; } = [];

    /// <summary>The control database the agent is managed through; null when the app on this computer manages it.</summary>
    public ControlSettings? Control { get; init; }

    public const string FileName = "agent.json";

    /// <summary>A join file the installer left for the service to take in (it holds secrets the service encrypts for itself).</summary>
    public const string PendingJoinFileName = "join.pending.json";

    public static AgentSettings Read(string dataFolder)
    {
        var path = Path.Combine(dataFolder, FileName);
        return File.Exists(path)
            ? JsonSerializer.Deserialize<AgentSettings>(File.ReadAllText(path), AgentProtocol.Json) ?? new AgentSettings()
            : new AgentSettings();
    }

    public void Write(string dataFolder)
    {
        // Write next to it and swap, so a crash never leaves half a file.
        var path = Path.Combine(dataFolder, FileName);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this, new JsonSerializerOptions(AgentProtocol.Json) { WriteIndented = true }));
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>
    /// Takes in the join file the installer left, if there is one: the agent is managed through the
    /// control database it names from now on. Its password and key are encrypted for the agent's
    /// account and the file is deleted. Returns the settings to run with and what happened, if anything.
    /// </summary>
    public static (AgentSettings Settings, string? Message) TakeInPendingJoin(string dataFolder, ICredentialProtector protector)
    {
        var settings = Read(dataFolder);
        var pending = Path.Combine(dataFolder, PendingJoinFileName);
        if (!File.Exists(pending))
        {
            return (settings, null);
        }

        try
        {
            var join = AgentJoin.Parse(File.ReadAllText(pending));
            if (join.Problem is { } problem)
            {
                return (settings, $"The agent couldn't use its join file: {problem}");
            }

            settings = settings with { Control = ControlSettings.FromJoin(join, protector) };
            settings.Write(dataFolder);
            return (settings, $"The agent is now managed through {settings.Control.Description} as '{join.Name}'.");
        }
        catch (InvalidDataException ex)
        {
            return (settings, $"The agent couldn't use its join file: {ex.Message}");
        }
        finally
        {
            File.Delete(pending);
        }
    }
}

public static class AgentHost
{
    /// <summary>Puts the agent's services together: the Sync Agent itself and the pipe the app talks to.</summary>
    /// <param name="services">Changes to the services after the defaults are added (tests replace the email sender).</param>
    public static IHost Build(
        AgentOptions options, ICredentialProtector protector, string[]? args = null, Action<ILoggingBuilder>? logging = null,
        Action<IServiceCollection>? services = null)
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
        builder.Services.AddSingleton<IEmailSender, EmailSender>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<SyncAgent>());
        builder.Services.AddHostedService<AgentPipeServer>();
        if (options.Control is not null)
        {
            builder.Services.AddSingleton<ControlLink>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<ControlLink>());
        }

        services?.Invoke(builder.Services);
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
