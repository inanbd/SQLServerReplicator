using SqlServerReplicator.Core.Backup;
using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.Tests.Unit;

public sealed class BackupSetupTests
{
    private static BackupSetupDatabase Database(string name, bool isNew = true, bool keepsLog = false, bool otherFulls = false, bool otherLogs = false, long size = 1 << 20) =>
        new(name, isNew, keepsLog, size, otherFulls, otherLogs);

    private static BackupSetupServer Server(string name, params BackupSetupDatabase[] databases) => new()
    {
        Target = new ScriptTarget(Guid.NewGuid(), name, name.ToLowerInvariant()),
        ServerName = name,
        DefaultFolder = @"D:\Backup",
        MajorVersion = 16,
        IsSysadmin = true,
        IsOnThisComputer = true,
        Databases = databases,
    };

    private static BackupPlan Plan(IEnumerable<BackupSetupServer> servers, BackupLocation? location = null) => new()
    {
        Name = "Nightly",
        Databases = servers.SelectMany(s => s.Databases.Select(d => new BackupTarget { ServerId = s.Target.ServerId, Database = d.Name })).ToList(),
        Location = location ?? new BackupLocation(),
    };

    private static string[] Titles(IReadOnlyList<PrerequisiteCheck> checks, CheckSeverity severity) => checks.Where(c => c.Severity == severity).Select(c => c.Title).ToArray();

    [Fact]
    public void Each_server_is_tried_out_once_with_a_folder_for_every_database()
    {
        BackupSetupServer[] servers = [Server("SQL01", Database("Shop"), Database("Orders")), Server("SQL02", Database("Shop"))];
        var (script, checks) = BackupSetup.Build(Plan(servers), null, servers, null);
        Assert.Empty(checks);
        Assert.Equal(2, script.Steps.Count);
        Assert.Contains(@"xp_create_subdir N'D:\Backup\Shop'", script.Steps[0].Sql);
        Assert.Contains(@"xp_create_subdir N'D:\Backup\Orders'", script.Steps[0].Sql);
        Assert.Equal("Check that SQL01 can save backups to D:\\Backup\\Shop and make 1 more folder", script.Steps[0].Description);
        Assert.Equal(1, script.Steps[0].Sql.Split("BACKUP DATABASE").Length - 1);
    }

    [Fact]
    public void Windows_sign_in_gets_the_agent_into_the_new_databases_only()
    {
        var server = Server("SQL01", Database("Shop", isNew: false), Database("Orders")) with { AgentAccount = @"NT AUTHORITY\SYSTEM" };
        var plan = Plan([server]);
        var (script, checks) = BackupSetup.Build(plan, null, [server], null);
        Assert.Equal(3, script.Steps.Count); // The folder check, Orders, and the permission for checking backups.
        Assert.Equal("Orders", script.Steps[1].Database);
        Assert.Contains("CREATE ANY DATABASE", script.Steps[2].Sql);
        Assert.Contains("db_backupoperator", Assert.Single(checks).Detail);

        // Later, with the plan where it was: only what's new.
        (script, _) = BackupSetup.Build(plan, plan with { Verify = true }, [server], null);
        Assert.Equal(["master", "Orders"], script.Steps.Select(s => s.Database));
        Assert.DoesNotContain(@"D:\Backup\Shop", script.Steps[0].Sql);

        // Nothing at all when only the schedule changes.
        var settled = server with { Databases = [Database("Shop", isNew: false), Database("Orders", isNew: false)] };
        (script, checks) = BackupSetup.Build(plan with { KeepDays = 30 }, plan, [settled], null);
        Assert.Empty(script.Steps);
        Assert.Empty(checks);

        // Checking backups turned on later needs its permission.
        (script, _) = BackupSetup.Build(plan, plan with { Verify = false }, [settled], null);
        Assert.Contains("CREATE ANY DATABASE", Assert.Single(script.Steps).Sql);
    }

    [Fact]
    public void Another_place_is_tried_out_for_every_database()
    {
        var server = Server("SQL01", Database("Shop", isNew: false));
        var before = Plan([server]);
        var after = before with { Location = new BackupLocation { Storage = BackupStorage.SharedFolder, Path = @"\\nas01\backups" } };
        var (script, checks) = BackupSetup.Build(after, before, [server], null);
        Assert.Contains(@"\\nas01\backups\SQL01\Shop", Assert.Single(script.Steps).Sql);
        Assert.Contains("service account", Assert.Single(checks).Title);
    }

    [Fact]
    public void A_cloud_key_is_saved_at_every_server_and_hidden()
    {
        BackupSetupServer[] servers = [Server("SQL01", Database("Shop")), Server("SQL02", Database("Shop"))];
        var location = new BackupLocation { Storage = BackupStorage.AzureBlob, Path = "https://acme.blob.core.windows.net/backups/sql" };
        var (script, checks) = BackupSetup.Build(Plan(servers, location), null, servers, "sv=1&sig=secret");
        Assert.Equal(4, script.Steps.Count);
        Assert.DoesNotContain("sig=secret", script.ToDisplayText());
        Assert.DoesNotContain("xp_create_subdir", script.ToDisplayText());
        Assert.Contains("22 days", checks.Single(c => c.Title.StartsWith("Old files", StringComparison.Ordinal)).Detail); // 14 kept, a week between full ones, and one to be safe.
        Assert.Contains("https://acme.blob.core.windows.net/backups ", checks.Single(c => c.Title.StartsWith("The access key is saved", StringComparison.Ordinal)).Detail);

        (script, checks) = BackupSetup.Build(Plan(servers, location), null, servers, null);
        Assert.Equal(2, script.Steps.Count);
        Assert.Contains(checks, c => c.Title == "The servers need the access key already");
    }

    [Fact]
    public void Servers_that_cant_do_it_are_named_and_left_out_of_the_script()
    {
        var s3 = new BackupLocation { Storage = BackupStorage.S3, Path = "s3://acme.s3.amazonaws.com" };
        BackupSetupServer[] servers =
        [
            Server("OLD", Database("A")) with { MajorVersion = 15 },
            Server("EXPRESS", Database("A")) with { IsExpress = true },
            Server("AZURE", Database("A")) with { IsManagedService = true },
            Server("NOLOGIN", Database("A")) with { SignInProblem = "It can't." },
            Server("GOOD", Database("A")),
        ];
        var (script, checks) = BackupSetup.Build(Plan(servers, s3), null, servers, null);
        Assert.Equal("GOOD", Assert.Single(script.Steps).Target.DisplayName);
        Assert.Equal(
            ["OLD is too old for S3 storage", "EXPRESS is an Express edition, which can't save backups to S3", "AZURE makes its own backups", "The Sync Agent can't sign in to NOLOGIN"],
            Titles(checks, CheckSeverity.Blocker));

        var homeless = Server("SQL01", Database("A")) with { DefaultFolder = null };
        Assert.Equal(["SQL01 doesn't say where its backup folder is"], Titles(BackupSetup.Build(Plan([homeless]), null, [homeless], null).Checks, CheckSeverity.Blocker));

        var deep = Server("SQL01", Database("A"));
        var plan = Plan([deep], new BackupLocation { Path = @"D:\" + new string('x', 230) });
        Assert.Equal(["SQL01: the folder is too long"], Titles(BackupSetup.Build(plan, null, [deep], null).Checks, CheckSeverity.Blocker));
    }

    [Fact]
    public void Other_tools_and_growing_logs_are_pointed_out()
    {
        var server = Server("SQL01", Database("Shop", keepsLog: true, otherFulls: true), Database("Orders", keepsLog: true, otherLogs: true), Database("Simple"));
        var plan = Plan([server]);
        var checks = BackupSetup.Build(plan, null, [server], null).Checks;
        Assert.Equal(["Another tool makes full backups of Shop"], Titles(checks, CheckSeverity.Warning));
        Assert.Equal(["The log of Orders is left to the other tool that backs it up"], Titles(checks, CheckSeverity.Info));

        checks = BackupSetup.Build(plan with { BackUpLog = false, Schedule = new BackupSchedule { DifferentialHours = null } }, null, [server], null).Checks;
        Assert.Equal(["The log file of Shop grows until something backs it up"], checks.Select(c => c.Title));
    }

    [Fact]
    public void Without_the_sysadmin_role_the_limits_are_said()
    {
        var server = Server("SQL01", Database("Shop")) with { IsSysadmin = false };
        var (script, checks) = BackupSetup.Build(Plan([server]), null, [server], null);
        Assert.Empty(script.Steps);
        Assert.Contains("The Sync Agent tries to make them itself", Assert.Single(checks).Detail);

        var remote = server with { IsOnThisComputer = false };
        (_, checks) = BackupSetup.Build(Plan([remote]), null, [remote], null);
        Assert.Contains(@"D:\Backup\Shop", checks[0].Detail);
        Assert.Equal("Old backup files on SQL01 can't be deleted", checks[1].Title);

        // The person is a sysadmin, but the agent signs in as this computer.
        var domain = Server("SQL01", Database("Shop")) with { IsOnThisComputer = false, AgentAccount = @"ACME\PC1$" };
        Assert.Equal(["Old backup files on SQL01 can't be deleted"], Titles(BackupSetup.Build(Plan([domain]), null, [domain], null).Checks, CheckSeverity.Warning));
    }

    [Theory]
    [InlineData(1, "1 hour")]
    [InlineData(4, "4 hours")]
    [InlineData(24, "1 day")]
    [InlineData(null, "3 days")]
    public void What_can_be_lost_follows_from_the_schedule(int? hours, string expected) =>
        Assert.Equal(expected, new BackupSchedule { FullDays = [DayOfWeek.Sunday, DayOfWeek.Wednesday, DayOfWeek.Friday], DifferentialHours = hours }.LossText);
}
