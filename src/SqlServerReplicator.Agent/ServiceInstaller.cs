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
/// elevated (one UAC prompt): <c>install --allow-user &lt;SID&gt; [--start]</c>, <c>start</c> and
/// <c>uninstall [--remove-data]</c>. With <c>--result &lt;file&gt;</c> the outcome is also written to
/// that file, because the app can't read the output of an elevated process. On another server, the
/// agent package's Install.cmd runs <c>install --join join.json</c>: the agent is then managed
/// through the control database the join file names.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class ServiceInstaller
{
    private static readonly TimeSpan ServiceTimeout = TimeSpan.FromSeconds(60);

    /// <summary>A program that can't run (a file is missing, say) starts all the same, and ends within this time.</summary>
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(3);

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

        // Nothing in the data folder counts, not even the settings read below, when somebody else could have put it there.
        if (AgentDataFolder.Problem(data) is { } untrusted)
        {
            return (6, untrusted);
        }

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

        using var service = Find();
        var settingsBefore = ReadSettings(data);

        // The agent's files go to Program Files, which only administrators can change. Copied before the service stops: the
        // disk may be full, and it stays stopped for a moment only.
        var files = FolderReplacement.Prepare(AppContext.BaseDirectory, InstallFolder);
        Replace(files, service is null ? null : new Installed(service.Status != ServiceControllerStatus.Stopped || args.Contains("--start", StringComparer.OrdinalIgnoreCase)),
            stop: Stop,
            change: () =>
            {
                AgentDataFolder.Secure(data);
                var settings = AgentSettings.Read(data);
                settings = settings with { AllowedUserSids = settings.AllowedUserSids.Concat(allowed).Distinct(StringComparer.OrdinalIgnoreCase).ToList() };
                settings.Write(data);
                if (join is not null)
                {
                    // Only the service's own account can encrypt the secrets for itself: it takes the file in when it starts.
                    File.WriteAllText(Path.Combine(data, AgentSettings.PendingJoinFileName), join.ToJson());
                }

                Register(exists: service is not null);
            },
            start: () => Start(),
            restore: () => RestoreSettings(data, settingsBefore, removeJoin: join is not null));
        if (join is not null)
        {
            try
            {
                // Not before the agent has it: a package that didn't install can be tried again.
                File.Delete(joinPath!);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The package folder may be read-only; the message below says to delete it.
            }
        }

        return join is null
            ? (0, $"{AgentProtocol.ServiceDisplayName} is installed and running.")
            : (0, $"{AgentProtocol.ServiceDisplayName} is installed and running. It's managed through {join.Database} on {join.Address} as " +
                  $"'{join.Name}'. Delete the agent package now: it holds the agent's key.");
    }

    /// <summary>The service that was there before an update. It counts as running when the update came from "Start": then it has to run, in whichever version.</summary>
    internal sealed record Installed(bool WasRunning);

    /// <summary>
    /// Replaces the service's files, makes the other changes and starts it. An update that fails at any step puts the old
    /// version back and starts it again, so the sync groups keep running; the exception says what went wrong. A first
    /// installation that fails after its files are in place leaves them, so the service can be started once the cause is fixed.
    /// </summary>
    /// <param name="before">Null when the service isn't installed yet.</param>
    internal static void Replace(FolderReplacement files, Installed? before, Action stop, Action change, Action start, Action restore)
    {
        var replaced = false;
        try
        {
            if (before is not null)
            {
                stop();
            }

            files.Apply();
            replaced = true;
            change();
            start();
        }
        catch (Exception ex) when (before is not null)
        {
            var problems = new List<string>();
            if (replaced)
            {
                // The new version may be running, or still trying to.
                Try(stop);
            }

            if (files.Undo() is { } left)
            {
                problems.Add(left);
            }

            if (replaced)
            {
                Try(restore);
            }

            if (before.WasRunning)
            {
                Try(start);
            }

            throw new InvalidOperationException($"The Sync Agent wasn't updated. {ex.Message} " +
                (problems.Count > 0 ? $"Going back to the installed version didn't work completely either: {string.Join(" ", problems)}"
                    : before.WasRunning ? "The installed version runs again, with its sync groups."
                    : "The installed version is still there."), ex);

            void Try(Action step)
            {
                try
                {
                    step();
                }
                catch (Exception problem)
                {
                    problems.Add(problem.Message);
                }
            }
        }

        files.Finish();
    }

    /// <summary>Creates the Windows service, or points the one that's there to the installed program.</summary>
    private static void Register(bool exists)
    {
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
    }

    private static byte[]? ReadSettings(string dataFolder)
    {
        var path = Path.Combine(dataFolder, AgentSettings.FileName);
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    /// <summary>Puts the settings file back as it was, and takes away a join file the old version would take in.</summary>
    internal static void RestoreSettings(string dataFolder, byte[]? settings, bool removeJoin)
    {
        var path = Path.Combine(dataFolder, AgentSettings.FileName);
        if (settings is null)
        {
            File.Delete(path);
        }
        else
        {
            File.WriteAllBytes(path, settings);
        }

        if (removeJoin)
        {
            File.Delete(Path.Combine(dataFolder, AgentSettings.PendingJoinFileName));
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
        if (AgentDataFolder.Problem(AgentOptions.DefaultDataFolder) is { } untrusted)
        {
            throw new InvalidOperationException(untrusted); // The service would refuse to start, and couldn't say why.
        }

        if (service.Status == ServiceControllerStatus.StopPending)
        {
            Wait(service, ServiceControllerStatus.Stopped, "stop");
        }

        if (service.Status != ServiceControllerStatus.Running)
        {
            if (service.Status is ServiceControllerStatus.Stopped or ServiceControllerStatus.Paused)
            {
                try
                {
                    service.Start();
                }
                catch (InvalidOperationException ex)
                {
                    throw new InvalidOperationException($"{ex.Message} {ex.InnerException?.Message}".Trim(), ex);
                }
            }

            Wait(service, ServiceControllerStatus.Running, "start");
            Thread.Sleep(SettleTime);
            service.Refresh();
            if (service.Status != ServiceControllerStatus.Running)
            {
                throw new InvalidOperationException($"The service ended again right after it started. {EventLogHint}");
            }
        }

        return (0, $"{AgentProtocol.ServiceDisplayName} is running.");
    }

    private const string EventLogHint = "The Windows Event Log (Application) says why.";

    private static void Wait(ServiceController service, ServiceControllerStatus status, string what)
    {
        try
        {
            service.WaitForStatus(status, ServiceTimeout);
        }
        catch (System.ServiceProcess.TimeoutException ex)
        {
            throw new InvalidOperationException($"The service didn't {what} within {ServiceTimeout.TotalSeconds:0} seconds. {EventLogHint}", ex);
        }
    }

    private static (int, string) Uninstall(string[] args)
    {
        if (Find() is not null)
        {
            Stop();
            Sc("delete", AgentProtocol.ServiceName);
        }

        // The service is gone from here on. A program file that is still in use mustn't keep the data, with its saved sign-ins, there.
        var left = new List<string>();

        if (Directory.Exists(InstallFolder) &&
            !Path.GetFullPath(AppContext.BaseDirectory).StartsWith(Path.GetFullPath(InstallFolder), StringComparison.OrdinalIgnoreCase))
        {
            if (FolderReplacement.Delete(InstallFolder) is { } problem)
            {
                left.Add($"{InstallFolder} couldn't be deleted ({problem})");
            }

            FolderReplacement.DeleteLeftovers(InstallFolder);
            DeleteIfEmpty(Path.GetDirectoryName(InstallFolder));
        }

        if (args.Contains("--remove-data") && Directory.Exists(AgentOptions.DefaultDataFolder))
        {
            if (FolderReplacement.Delete(AgentOptions.DefaultDataFolder) is { } problem)
            {
                left.Add($"{AgentOptions.DefaultDataFolder}, which holds saved sign-ins, couldn't be deleted ({problem})");
            }

            DeleteIfEmpty(Path.GetDirectoryName(AgentOptions.DefaultDataFolder));
        }

        return left.Count == 0
            ? (0, $"{AgentProtocol.ServiceDisplayName} is removed.")
            : (1, $"{AgentProtocol.ServiceDisplayName} is removed, but {string.Join(", and ", left)}. Delete what is left by hand.");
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

        var process = ServiceProcess.IdOf(AgentProtocol.ServiceName);
        if (service.Status != ServiceControllerStatus.StopPending)
        {
            service.Stop();
        }

        Wait(service, ServiceControllerStatus.Stopped, "stop");
        if (process is { } id)
        {
            // Its files are in use until the process has ended too. One that never does shows when they're replaced.
            ServiceProcess.WaitForExit(id, ServiceTimeout);
        }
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
