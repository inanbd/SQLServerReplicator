using System.Text.RegularExpressions;
using SqlServerReplicator.Storage;

namespace SqlServerReplicator.Tests.Unit;

public class InstallerTests
{
    /// <summary>
    /// Setup.exe installs into %LOCALAPPDATA%\&lt;package id&gt; and uninstalling deletes that folder. If the id
    /// matched the app's data folder (Windows ignores case), uninstalling would delete the user's servers and settings.
    /// </summary>
    [Fact]
    public void The_installer_never_installs_into_the_apps_data_folder()
    {
        var script = File.ReadAllText(Repository.PathOf("build", "pack.ps1"));
        var match = Regex.Match(script, @"^\$packId\s*=\s*'([^']+)'", RegexOptions.Multiline);

        Assert.True(match.Success, "build/pack.ps1 no longer sets $packId = '...' the way this test reads it.");
        Assert.NotEqual(AppDatabase.FolderName, match.Groups[1].Value, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("'--packId', $packId", script);
    }

    /// <summary>
    /// Found on Windows: 0.4.1 shipped the agent with its own .NET runtime. Copying a build that uses the computer's
    /// runtime over it left hostfxr.dll behind, so the new agent took itself for self-contained and never started.
    /// </summary>
    [Fact]
    public void Installing_the_agent_leaves_only_the_new_versions_files()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("The Sync Agent's installer runs on Windows only.");
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "replicator-install-test-" + Guid.NewGuid().ToString("N"));
        var from = Path.Combine(root, "new");
        var to = Path.Combine(root, "Program Files", "Agent");
        try
        {
            Write(from, "SqlServerReplicator.Agent.exe", "new");
            Write(from, "SqlServerReplicator.Agent.dll", "new");
            Write(Path.Combine(from, "runtimes", "win-x64", "native"), "Microsoft.Data.SqlClient.SNI.dll", "new");
            Write(to, "SqlServerReplicator.Agent.exe", "old");
            Write(to, "hostfxr.dll", "old");
            Write(to, "System.Private.CoreLib.dll", "old");
            Write(Path.Combine(to, "runtimes", "win-x64", "native"), "Microsoft.Data.SqlClient.SNI.dll", "old");
            Write(Path.Combine(to, "de"), "Old.resources.dll", "old");
            File.SetAttributes(Path.Combine(to, "hostfxr.dll"), FileAttributes.ReadOnly);

            Agent.ServiceInstaller.CopyFolder(from, to);

            var left = Directory.EnumerateFiles(to, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(to, f)).Order(StringComparer.Ordinal);
            Assert.Equal(
                ["SqlServerReplicator.Agent.dll", "SqlServerReplicator.Agent.exe", Path.Combine("runtimes", "win-x64", "native", "Microsoft.Data.SqlClient.SNI.dll")],
                left);
            Assert.Equal("new", File.ReadAllText(Path.Combine(to, "SqlServerReplicator.Agent.exe")));
            Assert.False(Directory.Exists(Path.Combine(to, "de")));

            // Copying onto itself, or into a folder inside the source, deletes nothing.
            Agent.ServiceInstaller.CopyFolder(to, to);
            Assert.Equal(3, Directory.EnumerateFiles(to, "*", SearchOption.AllDirectories).Count());
        }
        finally
        {
            if (Directory.Exists(root))
            {
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(root, recursive: true);
            }
        }

        static void Write(string folder, string name, string content)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, name), content);
        }
    }
}
