using System.IO.Compression;
using System.Text;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;

namespace SqlServerReplicator.Sync.Control;

/// <summary>
/// The setup package of a Sync Agent on another server: the agent's program under Agent\, its join
/// file (where its control database is, how it signs in, its key), Install.cmd, Uninstall.cmd and a
/// read-me. Anyone with the package can act as the agent.
/// </summary>
public static class AgentPackage
{
    /// <summary>The join file for an agent, from its registration and the server that holds its control database.</summary>
    public static AgentJoin CreateJoin(RemoteAgentRegistration registration, ServerRegistration server) =>
        new()
        {
            AgentId = registration.Id,
            Name = registration.Name,
            Address = registration.AgentAddress ?? server.Address,
            Database = registration.ControlDatabase,
            Authentication = registration.SignIn == ControlSignIn.WindowsAccount ? AuthenticationKind.Windows : AuthenticationKind.SqlLogin,
            UserName = registration.SignIn == ControlSignIn.WindowsAccount ? null : registration.Principal,
            Password = registration.SignIn == ControlSignIn.WindowsAccount ? null : registration.Password,
            Encryption = server.Encryption,
            TrustServerCertificate = server.TrustServerCertificate,

            // A package without the key would install an agent nobody can manage.
            Key = AgentKey.Of(registration).ToBase64(),
        };

    /// <summary>Writes the package: the agent's files under Agent\, then join.json, the scripts and a read-me.</summary>
    public static void Write(string path, string agentFolder, AgentJoin join)
    {
        var temporary = path + ".partial";
        try
        {
            using (var zip = ZipFile.Open(temporary, ZipArchiveMode.Create))
            {
                foreach (var file in Directory.EnumerateFiles(agentFolder, "*", SearchOption.AllDirectories))
                {
                    var relative = Path.GetRelativePath(agentFolder, file).Replace('\\', '/');
                    if (relative.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    zip.CreateEntryFromFile(file, "Agent/" + relative, CompressionLevel.Optimal);
                }

                var selfContained = File.Exists(Path.Combine(agentFolder, "hostfxr.dll")) || File.Exists(Path.Combine(agentFolder, "coreclr.dll"));
                AddText(zip, AgentJoin.FileName, join.ToJson());
                AddText(zip, "Install.cmd", InstallScript);
                AddText(zip, "Uninstall.cmd", UninstallScript);
                AddText(zip, "README.txt", ReadMe(join, selfContained));
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static void AddText(ZipArchive zip, string name, string text)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));

        // Windows batch files and Notepad both want CRLF.
        writer.Write(text.ReplaceLineEndings("\r\n"));
    }

    public const string InstallScript =
        """
        @echo off
        rem Installs the SQL Server Replicator Sync Agent on this server and connects it to its control database.
        rem Run it as an administrator. Add --replace to replace sync groups the agent on this server already runs.
        "%~dp0Agent\SqlServerReplicator.Agent.exe" install --join "%~dp0join.json" %*
        set code=%errorlevel%
        if "%code%"=="5" echo Right-click Install.cmd and choose "Run as administrator".
        echo.
        pause
        exit /b %code%
        """;

    public const string UninstallScript =
        """
        @echo off
        rem Removes the SQL Server Replicator Sync Agent from this server, with its local data.
        rem Its settings stay in the control database until the agent is removed in the app.
        "%~dp0Agent\SqlServerReplicator.Agent.exe" uninstall --remove-data %*
        set code=%errorlevel%
        if "%code%"=="5" echo Right-click Uninstall.cmd and choose "Run as administrator".
        echo.
        pause
        exit /b %code%
        """;

    public static string ReadMe(AgentJoin join, bool selfContained) =>
        $"""
        SQL Server Replicator Sync Agent: {join.Name}
        =========================================

        This package installs the Sync Agent '{join.Name}' as a Windows service on the server
        it should run on. The agent is managed from SQL Server Replicator through the control
        database {join.Database} on {join.Address}. It needs no open ports of its own: it signs
        in to that database to fetch its settings and report back.

        To install
          1. Unzip the package on the server.
          2. Right-click Install.cmd and choose "Run as administrator".
          3. Delete the package (the zip and the unzipped folder). It holds the agent's
             password and key: anyone with them can act as the agent.

        The app shows the agent as running within a minute. Its sync groups are set up from
        the app (New sync group, then choose '{join.Name}').

        Good to know
          - The agent runs as the server's system account. Servers that use Windows sign-in
            see it as the computer's domain account (DOMAIN\SERVER$).
          - If the agent on this server already runs sync groups of its own, Install.cmd
            stops and explains. Run "Install.cmd --replace" to replace them.
          - Uninstall.cmd removes the service and its local data. Remove the agent in the app
            (Settings, Sync Agents on other servers) as well.
          - The agent's log is in the Windows Event Log (Application, source
            SQL Server Replicator Agent).
        {(selfContained ? string.Empty : "\n  - The agent needs the .NET 10 Runtime on the server: https://dotnet.microsoft.com/download/dotnet/10.0\n")}
        """;
}
