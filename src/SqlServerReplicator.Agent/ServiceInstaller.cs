using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.ServiceProcess;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.Agent;

/// <summary>
/// Installs, updates, starts and removes the agent's Windows service. The app runs these verbs
/// elevated (one UAC prompt): <c>install --allow-user &lt;SID&gt;</c>, <c>start</c> and
/// <c>uninstall [--remove-data]</c>. With <c>--result &lt;file&gt;</c> the outcome is also written to
/// that file, because the app can't read the output of an elevated process.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class ServiceInstaller
{
    private static readonly TimeSpan ServiceTimeout = TimeSpan.FromSeconds(60);

    public static string InstallFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SQL Server Replicator", "Agent");

    public static string ExecutablePath => Path.Combine(InstallFolder, "SqlServerReplicator.Agent.exe");

    public static int Run(string[] args)
    {
        var result = Values(args, "--result").FirstOrDefault();
        int code;
        string message;
        try
        {
            if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
            {
                (code, message) = (5, "Installing the agent needs administrator rights.");
            }
            else
            {
                (code, message) = args[0] switch
                {
                    "install" => Install(args),
                    "start" => Start(),
                    _ => Uninstall(args),
                };
            }
        }
        catch (Exception ex)
        {
            (code, message) = (1, ex.Message);
        }

        (code == 0 ? Console.Out : Console.Error).WriteLine(message);
        if (result is not null)
        {
            try
            {
                File.WriteAllText(result, message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The console still has it.
            }
        }

        return code;
    }

    private static (int, string) Install(string[] args)
    {
        var allowed = Values(args, "--allow-user");
        var exists = Find() is not null;
        if (exists)
        {
            Stop();
        }

        // Copy the agent's files to Program Files, which only administrators can change.
        var from = Path.GetFullPath(AppContext.BaseDirectory);
        var to = Path.GetFullPath(InstallFolder + Path.DirectorySeparatorChar);
        if (!string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(to);
            foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(to, Path.GetRelativePath(from, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }
        }

        var data = AgentOptions.DefaultDataFolder;
        AgentHost.SecureDataFolder(data);
        var settings = AgentSettings.Read(data);
        settings = settings with { AllowedUserSids = settings.AllowedUserSids.Concat(allowed).Distinct(StringComparer.OrdinalIgnoreCase).ToList() };
        settings.Write(data);

        var binPath = $"\"{ExecutablePath}\"";
        if (exists)
        {
            Sc("config", AgentProtocol.ServiceName, "binPath=", binPath, "start=", "delayed-auto", "obj=", "LocalSystem");
        }
        else
        {
            Sc("create", AgentProtocol.ServiceName, "binPath=", binPath, "start=", "delayed-auto", "obj=", "LocalSystem",
                "DisplayName=", AgentProtocol.ServiceDisplayName);
        }

        Sc("description", AgentProtocol.ServiceName, "Runs the sync groups set up in SQL Server Replicator.");

        // Restart after a crash: after 1 minute, then 1 minute, then 5 minutes; forget failures after a day.
        Sc("failure", AgentProtocol.ServiceName, "reset=", "86400", "actions=", "restart/60000/restart/60000/restart/300000");
        Start();
        return (0, $"{AgentProtocol.ServiceDisplayName} is installed and running.");
    }

    private static (int, string) Start()
    {
        using var service = Find() ?? throw new InvalidOperationException($"{AgentProtocol.ServiceDisplayName} isn't installed.");
        if (service.Status != ServiceControllerStatus.Running)
        {
            if (service.Status is ServiceControllerStatus.Stopped or ServiceControllerStatus.Paused)
            {
                service.Start();
            }

            service.WaitForStatus(ServiceControllerStatus.Running, ServiceTimeout);
        }

        return (0, $"{AgentProtocol.ServiceDisplayName} is running.");
    }

    private static (int, string) Uninstall(string[] args)
    {
        if (Find() is not null)
        {
            Stop();
            Sc("delete", AgentProtocol.ServiceName);
        }

        if (Directory.Exists(InstallFolder) &&
            !Path.GetFullPath(AppContext.BaseDirectory).StartsWith(Path.GetFullPath(InstallFolder), StringComparison.OrdinalIgnoreCase))
        {
            Directory.Delete(InstallFolder, recursive: true);
        }

        if (args.Contains("--remove-data") && Directory.Exists(AgentOptions.DefaultDataFolder))
        {
            Directory.Delete(AgentOptions.DefaultDataFolder, recursive: true);
        }

        return (0, $"{AgentProtocol.ServiceDisplayName} is removed.");
    }

    private static ServiceController? Find() =>
        ServiceController.GetServices().FirstOrDefault(s => string.Equals(s.ServiceName, AgentProtocol.ServiceName, StringComparison.OrdinalIgnoreCase));

    private static void Stop()
    {
        using var service = Find();
        if (service is null || service.Status == ServiceControllerStatus.Stopped)
        {
            return;
        }

        if (service.Status != ServiceControllerStatus.StopPending)
        {
            service.Stop();
        }

        service.WaitForStatus(ServiceControllerStatus.Stopped, ServiceTimeout);
    }

    private static void Sc(params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"sc.exe {arguments[0]} failed ({process.ExitCode}): {output.Trim()}");
        }
    }

    private static IEnumerable<string> Values(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                yield return args[i + 1];
            }
        }
    }
}
