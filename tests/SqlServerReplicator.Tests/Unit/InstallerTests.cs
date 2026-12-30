using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using SqlServerReplicator.Storage;

namespace SqlServerReplicator.Tests.Unit;

public sealed class InstallerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "replicator-install-test-" + Guid.NewGuid().ToString("N"));

    private string New => Path.Combine(_root, "new");

    private string Installed => Path.Combine(_root, "Program Files", "Agent");

    public void Dispose() => Assert.Null(Agent.FolderReplacement.Delete(_root, TimeSpan.FromSeconds(5)));

    private static void Write(string folder, string name, string content)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, name), content);
    }

    /// <summary>What's in a folder, e.g. "a.dll=old, de\\b.dll=old".</summary>
    private static string Contents(string folder) =>
        !Directory.Exists(folder) ? "(none)" : string.Join(", ", Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(f => $"{Path.GetRelativePath(folder, f)}={File.ReadAllText(f)}").Order(StringComparer.Ordinal));

    /// <summary>Everything next to the installed folder, to see that no copies stay behind.</summary>
    private IEnumerable<string> Beside() => Directory.GetDirectories(Path.GetDirectoryName(Installed)!).Select(d => Path.GetFileName(d)!).Order(StringComparer.Ordinal);

    private void WriteBothVersions()
    {
        Write(New, "a.dll", "new");
        Write(New, "b.dll", "new");
        Write(Path.Combine(New, "added"), "c.dll", "new");
        Write(Installed, "a.dll", "old");
        Write(Installed, "b.dll", "old");
        Write(Path.Combine(Installed, "removed"), "d.dll", "old");
    }

    private const string OldFiles = @"a.dll=old, b.dll=old, removed\d.dll=old";
    private const string NewFiles = @"a.dll=new, added\c.dll=new, b.dll=new";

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

        var (root, from, to) = (_root, New, Installed);
        Write(from, "SqlServerReplicator.Agent.exe", "new");
        Write(from, "SqlServerReplicator.Agent.dll", "new");
        Write(Path.Combine(from, "runtimes", "win-x64", "native"), "Microsoft.Data.SqlClient.SNI.dll", "new");
        Write(to, "SqlServerReplicator.Agent.exe", "old");
        Write(to, "hostfxr.dll", "old");
        Write(to, "System.Private.CoreLib.dll", "old");
        Write(Path.Combine(to, "runtimes", "win-x64", "native"), "Microsoft.Data.SqlClient.SNI.dll", "old");
        Write(Path.Combine(to, "de"), "Old.resources.dll", "old");
        File.SetAttributes(Path.Combine(to, "hostfxr.dll"), FileAttributes.ReadOnly);

        var files = Agent.FolderReplacement.Prepare(from, to);
        Assert.Equal("old", File.ReadAllText(Path.Combine(to, "SqlServerReplicator.Agent.exe"))); // Not before the service has stopped.
        files.Apply();
        files.Finish();

        var left = Directory.EnumerateFiles(to, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(to, f)).Order(StringComparer.Ordinal);
        Assert.Equal(
            ["SqlServerReplicator.Agent.dll", "SqlServerReplicator.Agent.exe", Path.Combine("runtimes", "win-x64", "native", "Microsoft.Data.SqlClient.SNI.dll")],
            left);
        Assert.Equal("new", File.ReadAllText(Path.Combine(to, "SqlServerReplicator.Agent.exe")));
        Assert.False(Directory.Exists(Path.Combine(to, "de")));

        Assert.Equal([to], Directory.GetDirectories(Path.GetDirectoryName(to)!));

        // Run from where it's installed, there's nothing to replace; from inside that folder, it would delete itself.
        var same = Agent.FolderReplacement.Prepare(to, to);
        same.Apply();
        same.Finish();
        Assert.Equal(3, Directory.EnumerateFiles(to, "*", SearchOption.AllDirectories).Count());
        Assert.Throws<InvalidOperationException>(() => Agent.FolderReplacement.Prepare(Path.Combine(to, "runtimes"), to));
        Assert.Throws<InvalidOperationException>(() => Agent.FolderReplacement.Prepare(root, to));
    }

    [Fact]
    public void A_file_that_stays_locked_puts_every_old_file_back()
    {
        SkipOffWindows();
        WriteBothVersions();
        var files = Agent.FolderReplacement.Prepare(New, Installed, TimeSpan.FromMilliseconds(500));
        using (File.Open(Path.Combine(Installed, "b.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = Assert.Throws<IOException>(files.Apply);
            Assert.Contains(Path.Combine(Installed, "b.dll"), error.Message);
            Assert.Contains("Close the program that uses it", error.Message);
        }

        Assert.Equal(OldFiles, Contents(Installed));
        Assert.Equal(["Agent"], Beside());
    }

    [Fact]
    public async Task A_file_that_is_locked_for_a_moment_is_waited_for()
    {
        SkipOffWindows();
        WriteBothVersions();
        var files = Agent.FolderReplacement.Prepare(New, Installed, TimeSpan.FromSeconds(20));
        var scanner = File.Open(Path.Combine(Installed, "b.dll"), FileMode.Open, FileAccess.Read, FileShare.Read);
        var apply = Task.Run(files.Apply, TestContext.Current.CancellationToken);
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.False(apply.IsCompleted);
        await scanner.DisposeAsync();
        await apply;
        files.Finish();

        Assert.Equal(NewFiles, Contents(Installed));
        Assert.Equal(["Agent"], Beside());
    }

    [Fact]
    public void A_file_another_program_has_loaded_is_moved_aside_and_deleted_by_the_next_update()
    {
        SkipOffWindows();
        WriteBothVersions();

        // Like a DLL Event Viewer took its texts from: it can be moved, but not overwritten or, here, deleted.
        using (var loaded = File.Open(Path.Combine(Installed, "b.dll"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            var files = Agent.FolderReplacement.Prepare(New, Installed, TimeSpan.Zero);
            files.Apply();
            Assert.Equal(NewFiles, Contents(Installed));
            files.Finish();
            Assert.Equal(NewFiles, Contents(Installed));
        }

        Write(Path.Combine(_root, "Program Files", "Agent.old"), "left.dll", "older");
        var next = Agent.FolderReplacement.Prepare(New, Installed);
        next.Apply();
        next.Finish();
        Assert.Equal(["Agent"], Beside());
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void An_update_that_cannot_start_the_new_version_goes_back_to_the_old_one()
    {
        SkipOffWindows();
        WriteBothVersions();
        var steps = new List<string>();
        var error = Assert.Throws<InvalidOperationException>(() => Agent.ServiceInstaller.Replace(
            Agent.FolderReplacement.Prepare(New, Installed), new Agent.ServiceInstaller.Installed(WasRunning: true),
            stop: () => steps.Add("stop"),
            change: () => steps.Add("change"),
            start: () =>
            {
                steps.Add($"start {Contents(Installed)}");
                if (steps.Count(s => s.StartsWith("start", StringComparison.Ordinal)) == 1)
                {
                    throw new InvalidOperationException("The service ended again right after it started.");
                }
            },
            restore: () => steps.Add("restore")));

        Assert.Equal(["stop", "change", $"start {NewFiles}", "stop", "restore", $"start {OldFiles}"], steps);
        Assert.Equal("The Sync Agent wasn't updated. The service ended again right after it started. The installed version runs again, with its sync groups.", error.Message);
        Assert.Equal(["Agent"], Beside());
    }

    [Theory]
    [InlineData("stop", true, "stop, start")] // It may be stopping all the same, so it's started again.
    [InlineData("stop", false, "stop")] // It didn't run before, so it doesn't now.
    [InlineData("change", true, "stop, change, stop, restore, start")]
    [InlineData("change", false, "stop, change, stop, restore")]
    [SupportedOSPlatform("windows")]
    public void Any_step_that_fails_leaves_the_old_version_as_it_was(string failing, bool wasRunning, string expected)
    {
        SkipOffWindows();
        WriteBothVersions();
        var steps = new List<string>();
        Action Step(string name) => () =>
        {
            steps.Add(name);
            if (name == failing && steps.Count(s => s == name) == 1)
            {
                throw new InvalidOperationException("No.");
            }
        };

        var error = Assert.Throws<InvalidOperationException>(() => Agent.ServiceInstaller.Replace(
            Agent.FolderReplacement.Prepare(New, Installed), new Agent.ServiceInstaller.Installed(wasRunning),
            Step("stop"), Step("change"), Step("start"), Step("restore")));

        Assert.StartsWith("The Sync Agent wasn't updated. No.", error.Message);
        Assert.Equal(expected, string.Join(", ", steps));
        Assert.Equal(OldFiles, Contents(Installed));
        Assert.Equal(["Agent"], Beside());
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void A_locked_file_leaves_the_service_running_the_old_version()
    {
        SkipOffWindows();
        WriteBothVersions();
        var steps = new List<string>();
        using (File.Open(Path.Combine(Installed, "a.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = Assert.Throws<InvalidOperationException>(() => Agent.ServiceInstaller.Replace(
                Agent.FolderReplacement.Prepare(New, Installed, TimeSpan.Zero), new Agent.ServiceInstaller.Installed(WasRunning: true),
                () => steps.Add("stop"), () => steps.Add("change"), () => steps.Add("start"), () => steps.Add("restore")));
            Assert.Contains("a.dll", error.Message);
        }

        Assert.Equal(["stop", "start"], steps);
        Assert.Equal(OldFiles, Contents(Installed));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void A_first_installation_that_does_not_start_can_be_started_later()
    {
        SkipOffWindows();
        Write(New, "a.dll", "new");
        var error = Assert.Throws<InvalidOperationException>(() => Agent.ServiceInstaller.Replace(
            Agent.FolderReplacement.Prepare(New, Installed), before: null, stop: () => Assert.Fail("Nothing runs yet."),
            change: () => { }, start: () => throw new InvalidOperationException(".NET is missing."), restore: () => Assert.Fail("Nothing to go back to.")));
        Assert.Equal(".NET is missing.", error.Message);
        Assert.Equal("a.dll=new", Contents(Installed));
        Assert.Equal(["Agent"], Beside());
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Going_back_restores_the_settings_and_takes_the_join_file_away()
    {
        SkipOffWindows();
        var (settings, join) = (Path.Combine(_root, Agent.AgentSettings.FileName), Path.Combine(_root, Agent.AgentSettings.PendingJoinFileName));
        Write(_root, Agent.AgentSettings.FileName, "changed");
        Write(_root, Agent.AgentSettings.PendingJoinFileName, "join");

        Agent.ServiceInstaller.RestoreSettings(_root, "before"u8.ToArray(), removeJoin: false);
        Assert.Equal("before", File.ReadAllText(settings));
        Assert.True(File.Exists(join));

        Agent.ServiceInstaller.RestoreSettings(_root, null, removeJoin: true);
        Assert.False(File.Exists(settings));
        Assert.False(File.Exists(join));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void A_folder_is_deleted_as_far_as_possible_and_links_in_it_are_not_followed()
    {
        SkipOffWindows();
        WriteBothVersions();
        Write(Path.Combine(_root, "elsewhere"), "keep.txt", "keep");
        AgentDataFolderTests.CreateJunction(Path.Combine(Installed, "link"), Path.Combine(_root, "elsewhere"));
        using (File.Open(Path.Combine(Installed, "b.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Contains("b.dll", Agent.FolderReplacement.Delete(Installed, TimeSpan.Zero));
            Assert.Equal(["b.dll"], Directory.GetFileSystemEntries(Installed).Select(Path.GetFileName));
        }

        Assert.Null(Agent.FolderReplacement.Delete(Installed, TimeSpan.Zero));
        Assert.False(Directory.Exists(Installed));
        Assert.Equal("keep.txt=keep", Contents(Path.Combine(_root, "elsewhere")));
    }

    [Fact]
    public void A_services_process_is_found_and_waited_for()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows services exist on Windows only.");
            return;
        }

        // Only looked at: the event log service runs on every Windows.
        Assert.NotNull(Agent.ServiceProcess.IdOf("EventLog"));
        Assert.Null(Agent.ServiceProcess.IdOf("SqlServerReplicator.NoSuchService"));

        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c exit") { CreateNoWindow = true })!;
        Assert.True(Agent.ServiceProcess.WaitForExit(process.Id, TimeSpan.FromSeconds(20)));
        Assert.False(Agent.ServiceProcess.WaitForExit(Environment.ProcessId, TimeSpan.FromMilliseconds(200)));
    }

    private static void SkipOffWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("The Sync Agent's installer runs on Windows only.");
        }
    }
}
