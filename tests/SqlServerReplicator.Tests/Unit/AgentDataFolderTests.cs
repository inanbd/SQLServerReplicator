using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using SqlServerReplicator.Agent;

namespace SqlServerReplicator.Tests.Unit;

/// <summary>
/// Who the agent's data folder may belong to. The tests don't run as an administrator, so this Windows account stands in
/// for one, or for somebody who isn't.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AgentDataFolderTests : IDisposable
{
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    private static readonly SecurityIdentifier Everyone = new(WellKnownSidType.WorldSid, null);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "replicator-data-folder-" + Guid.NewGuid().ToString("N"));

    public AgentDataFolderTests()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("The Sync Agent runs on Windows only.");
        }

        Directory.CreateDirectory(_root);
    }

    private static SecurityIdentifier Me => WindowsIdentity.GetCurrent().User!;

    private string Parent => Path.Combine(_root, "SQL Server Replicator");

    private string Folder => Path.Combine(Parent, "Agent");

    private static AgentDataFolder.Accounts Accounts(bool trusted) => new(owner => trusted && owner == Owner(Path.GetTempPath(), Me), Me, [LocalSystem, Administrators, Me]);

    // Not Directory.Delete: it needs administrator rights when there's a junction in the folder.
    public void Dispose() => Assert.Null(FolderReplacement.Delete(_root, TimeSpan.FromSeconds(5)));

    [Fact]
    public void A_folder_somebody_else_made_is_refused_untouched_with_what_to_do()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(Folder, "agent.json"), "planted");
        var before = Rules(new DirectoryInfo(Folder).GetAccessControl());

        var problem = AgentDataFolder.Problem(Folder, Accounts(trusted: false));
        Assert.NotNull(problem);
        Assert.Contains($"{Parent} belongs to {Owner(Parent, Me).Translate(typeof(NTAccount)).Value}", problem);
        Assert.Contains($"takeown /F \"{Parent}\" /A /R", problem);
        Assert.Contains($"delete the folder {Parent}", problem);

        Assert.Equal(problem, Assert.Throws<DataFolderException>(() => AgentDataFolder.Secure(Folder, Accounts(trusted: false))).Message);
        Assert.Equal("planted", File.ReadAllText(Path.Combine(Folder, "agent.json")));
        Assert.Equal(before, Rules(new DirectoryInfo(Folder).GetAccessControl()));
    }

    [Fact]
    public void An_administrators_folder_is_taken_over_with_everything_in_it()
    {
        // Installed by an older version: the folder around it lets every user write, and a file has a rule of its own.
        Directory.CreateDirectory(Path.Combine(Folder, "inner"));
        var file = new FileInfo(Path.Combine(Folder, "inner", "agent.db"));
        File.WriteAllText(file.FullName, "groups");
        var loose = file.GetAccessControl();
        loose.AddAccessRule(new FileSystemAccessRule(Everyone, FileSystemRights.FullControl, AccessControlType.Allow));
        file.SetAccessControl(loose);
        var around = new DirectoryInfo(Parent).GetAccessControl();
        around.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(Parent).SetAccessControl(around);

        Assert.Null(AgentDataFolder.Problem(Folder, Accounts(trusted: true)));
        AgentDataFolder.Secure(Folder, Accounts(trusted: true));

        var full = new[] { LocalSystem, Administrators, Me }.Select(a => $"{a}: FullControl").Order(StringComparer.Ordinal).ToList();
        Assert.Equal(full, Rules(new DirectoryInfo(Folder).GetAccessControl()));
        Assert.Equal(full.Append($"{Users}: ReadAndExecute, Synchronize").Order(StringComparer.Ordinal), Rules(new DirectoryInfo(Parent).GetAccessControl()));
        Assert.Equal(full, Rules(file.GetAccessControl()));
        Assert.Empty(file.GetAccessControl().GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)));
        Assert.Equal(Me, Owner(file.FullName, Me));
        Assert.Equal("groups", File.ReadAllText(file.FullName));

        // At every start of the service again.
        AgentDataFolder.Secure(Folder, Accounts(trusted: true));
        Assert.Null(AgentDataFolder.Problem(Folder, Accounts(trusted: true)));
    }

    [Fact]
    public void A_folder_that_is_not_there_yet_is_created_closed()
    {
        Assert.Null(AgentDataFolder.Problem(Folder, Accounts(trusted: true)));
        Assert.False(Directory.Exists(Parent));

        AgentDataFolder.Secure(Folder, Accounts(trusted: true));
        Assert.True(new DirectoryInfo(Folder).GetAccessControl().AreAccessRulesProtected);
        Assert.True(new DirectoryInfo(Parent).GetAccessControl().AreAccessRulesProtected);
        Assert.DoesNotContain(Rules(new DirectoryInfo(Folder).GetAccessControl()), r => r.StartsWith(Users.Value, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Agent")]
    [InlineData(@"Agent\inner")]
    public void A_link_to_another_place_is_refused(string link)
    {
        var target = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(Path.Combine(target, "Agent"));
        var path = Path.TrimEndingDirectorySeparator(Path.Combine(Parent, link));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        CreateJunction(path, target);

        var problem = AgentDataFolder.Problem(Folder, Accounts(trusted: true));
        Assert.StartsWith($"{path} is a link", problem);
        Assert.Throws<DataFolderException>(() => AgentDataFolder.Secure(Folder, Accounts(trusted: true)));
    }

    [Fact]
    public void Administrators_are_told_from_other_accounts()
    {
        Assert.True(LocalAdministrators.Include(Administrators));
        Assert.False(LocalAdministrators.Include(Everyone));
        Assert.False(LocalAdministrators.Include(Users));

        // An account that was deleted: not an administrator any more, whoever it was.
        var gone = new SecurityIdentifier("S-1-5-21-1111111111-2222222222-3333333333-1234");
        Assert.False(LocalAdministrators.Include(gone));
        Assert.Null(LocalAdministrators.Name(gone));

        // Windows lists the group in an administrator's token even while the program doesn't run as one.
        using var identity = WindowsIdentity.GetCurrent();
        Assert.Equal(identity.Claims.Any(c => c.Value == Administrators.Value), LocalAdministrators.Include(identity.User!));
    }

    /// <summary>Anybody can make one; a symbolic link needs a right.</summary>
    internal static void CreateJunction(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    private static SecurityIdentifier Owner(string path, SecurityIdentifier fallback) =>
        (SecurityIdentifier?)(Directory.Exists(path) ? new DirectoryInfo(path).GetAccessControl().GetOwner(typeof(SecurityIdentifier))
            : new FileInfo(path).GetAccessControl().GetOwner(typeof(SecurityIdentifier))) ?? fallback;

    private static List<string> Rules(FileSystemSecurity security) =>
        security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Select(r => $"{r.IdentityReference}: {r.FileSystemRights}").Order(StringComparer.Ordinal).ToList();
}
