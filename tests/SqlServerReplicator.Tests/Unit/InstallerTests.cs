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
        var script = File.ReadAllText(Path.Combine(RepositoryRoot(), "build", "pack.ps1"));
        var match = Regex.Match(script, @"^\$packId\s*=\s*'([^']+)'", RegexOptions.Multiline);

        Assert.True(match.Success, "build/pack.ps1 no longer sets $packId = '...' the way this test reads it.");
        Assert.NotEqual(AppDatabase.FolderName, match.Groups[1].Value, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("'--packId', $packId", script);
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "SqlServerReplicator.slnx")))
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException("The repository root (SqlServerReplicator.slnx) wasn't found above the test folder.");
    }
}
