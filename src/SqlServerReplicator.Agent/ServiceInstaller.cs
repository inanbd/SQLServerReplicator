using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Data.Sqlite;
using SqlServerReplicator.Sync.Agent;
using SqlServerReplicator.Sync.Control;

namespace SqlServerReplicator.Agent;

/// <summary>
/// Installs, updates, starts and removes the agent's Windows service. The app runs these verbs
/// elevated (one UAC prompt): <c>install --allow-user &lt;SID&gt;</c>, <c>start</c> and
/// <c>uninstall [--remove-data]</c>. With <c>--result &lt;file&gt;</c> the outcome is also written to
/// that file, because the app can't read the output of an elevated process. On another server, the
/// agent package's Install.cmd runs <c>install --join join.json</c>: the agent is then managed
/// through the control database the join file names.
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
        var data = AgentOptions.DefaultDataFolder;

        // Check the join file before anything changes.
        var joinPath = Values(args, "--join").FirstOrDefault();
        AgentJoin? join = null;
        if (joinPath is not null)
        {
            if (!File.Exists(joinPath))
            {
                return (2, $"There's no join file at {joinPath}. Run Install.cmd from the folder of the agent package.");
            }

            join = AgentJoin.Parse(File.ReadAllText(joinPath));
            if (join.Problem is { } problem)
            {
                return (2, problem);
            }

            var current = AgentSettings.Read(data).Control;
            var groups = CountGroups(data);
            if (current?.AgentId != join.AgentId && groups > 0 && !args.Contains("--replace", StringComparer.OrdinalIgnoreCase))
            {
                var origin = current is null ? "set up in the app on this computer" : $"managed through {current.Description}";
                return (3,
                    $"The Sync Agent on this computer already runs {groups} sync group(s) {origin}. Installing this package replaces them " +
                    $"with the ones managed through {join.Database} on {join.Address}. To go ahead, run Install.cmd --replace.");
            }
        }

        var exists = Find() is not null;
        if (exists)
        {
            Stop();
        }

        // Copy the agent's files to Program Files, which only administrators can change.
        CopyFolder(AppContext.BaseDirectory, InstallFolder);

        AgentHost.SecureDataFolder(data);
        var settings = AgentSettings.Read(data);
        settings = settings with { AllowedUserSids = settings.AllowedUserSids.Concat(allowed).Distinct(StringComparer.OrdinalIgnoreCase).ToList() };
        settings.Write(data);
        if (join is not null)
        {
            // Only the service's own account can encrypt the secrets for itself: it takes the file in when it starts.
            File.WriteAllText(Path.Combine(data, AgentSettings.PendingJoinFileName), join.ToJson());
            try
            {
                File.Delete(joinPath!);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The package folder may be read-only; the message below says to delete it.
            }
        }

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
        return join is null
            ? (0, $"{AgentProtocol.ServiceDisplayName} is installed and running.")
            : (0, $"{AgentProtocol.ServiceDisplayName} is installed and running. It's managed through {join.Database} on {join.Address} as " +
                  $"'{join.Name}'. Delete the agent package now: it holds the agent's key.");
    }

    /// <summary>
    /// Makes <paramref name="to"/> hold exactly the files of <paramref name="from"/>: copies them, then deletes what an
    /// older version left behind. Leftovers aren't harmless: a version that shipped its own .NET runtime leaves
    /// hostfxr.dll, and a version that uses the computer's runtime then takes itself for self-contained and won't
    /// start. The folder holds only the agent's program files; its data is in ProgramData. Nothing is deleted when
    /// one folder is inside the other.
    /// </summary>
    internal static void CopyFolder(string from, string to)
    {
        from = Path.GetFullPath(from).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        to = Path.GetFullPath(to).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Directory.CreateDirectory(to);
        var files = Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(from, f)).ToList();
        foreach (var file in files)
        {
            var target = Path.Combine(to, file);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(from, file), target, overwrite: true);
        }

        if (from.StartsWith(to, StringComparison.OrdinalIgnoreCase) || to.StartsWith(from, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var keep = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
        foreach (var old in Directory.EnumerateFiles(to, "*", SearchOption.AllDirectories).ToList())
        {
            if (!keep.Contains(Path.GetRelativePath(to, old)))
            {
                File.SetAttributes(old, FileAttributes.Normal);
                File.Delete(old);
            }
        }

        // Deepest first, so a folder emptied by deleting its subfolders goes too.
        foreach (var folder in Directory.EnumerateDirectories(to, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length).ToList())
        {
            if (!Directory.EnumerateFileSystemEntries(folder).Any())
            {
                Directory.Delete(folder);
            }
        }
    }

    /// <summary>How many sync groups the agent on this computer has.</summary>
    private static int CountGroups(string dataFolder)
    {
        var path = Path.Combine(dataFolder, "agent.db");
        if (!File.Exists(path))
        {
            return 0;
        }

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'groups';";
        if (Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 0)
        {
            return 0;
        }

        command.CommandText = "SELECT COUNT(*) FROM groups;";
        return Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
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
            DeleteIfEmpty(Path.GetDirectoryName(InstallFolder));
        }

        if (args.Contains("--remove-data") && Directory.Exists(AgentOptions.DefaultDataFolder))
        {
            Directory.Delete(AgentOptions.DefaultDataFolder, recursive: true);
            DeleteIfEmpty(Path.GetDirectoryName(AgentOptions.DefaultDataFolder));
        }

        return (0, $"{AgentProtocol.ServiceDisplayName} is removed.");
    }

    /// <summary>
    /// The "SQL Server Replicator" folders that hold the agent's folders in Program Files and ProgramData: removed with
    /// the agent unless something else is kept there.
    /// </summary>
    private static void DeleteIfEmpty(string? folder)
    {
        try
        {
            if (folder is not null && Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
            {
                Directory.Delete(folder);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An empty folder left behind is harmless.
        }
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
