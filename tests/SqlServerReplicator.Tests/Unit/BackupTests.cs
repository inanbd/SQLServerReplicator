using SqlServerReplicator.Core.Backup;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.Tests.Unit;

public sealed class BackupScheduleTests
{
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    private static DateTimeOffset At(string time) => DateTimeOffset.Parse(time, System.Globalization.CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("2026-03-04T10:15:00Z", "2026-03-04T13:00:00Z")] // Wednesday, every 4 hours from 01:00.
    [InlineData("2026-03-04T13:00:00Z", "2026-03-04T17:00:00Z")]
    [InlineData("2026-03-04T22:00:00Z", "2026-03-05T01:00:00Z")]
    [InlineData("2026-03-07T21:30:00Z", "2026-03-08T01:00:00Z")]
    public void Backups_come_every_few_hours_counted_from_the_time_of_the_full_one(string after, string next) =>
        Assert.Equal(At(next), new BackupSchedule().Next(At(after), TimeZoneInfo.Utc));

    [Fact]
    public void Without_differential_backups_only_the_chosen_days_count()
    {
        var schedule = new BackupSchedule { FullDays = [DayOfWeek.Monday, DayOfWeek.Friday], Time = new TimeOnly(22, 30), DifferentialHours = null };
        Assert.Equal(At("2026-03-06T22:30:00Z"), schedule.Next(At("2026-03-02T22:30:00Z"), TimeZoneInfo.Utc));
        Assert.Equal(At("2026-03-09T22:30:00Z"), schedule.Next(At("2026-03-06T22:31:00Z"), TimeZoneInfo.Utc));
        Assert.True(schedule.IsFullDue(At("2026-03-06T22:30:00Z"), At("2026-03-07T00:00:00Z"), TimeZoneInfo.Utc));
    }

    [Theory]
    [InlineData(null, "2026-03-04T13:00:00Z", true)] // Never made one.
    [InlineData("2026-03-01T01:00:05Z", "2026-03-07T21:00:00Z", false)] // Sunday's; it's Saturday.
    [InlineData("2026-03-01T01:00:05Z", "2026-03-08T01:00:00Z", true)] // Sunday again.
    [InlineData("2026-03-01T01:00:05Z", "2026-03-09T09:00:00Z", true)] // The computer was off on Sunday.
    [InlineData("2026-03-04T15:00:00Z", "2026-03-07T21:00:00Z", false)] // One in between, asked for by hand.
    public void A_full_backup_is_due_when_its_day_came_since_the_last_one(string? lastFull, string now, bool isDue) =>
        Assert.Equal(isDue, new BackupSchedule().IsFullDue(lastFull is null ? null : At(lastFull), At(now), TimeZoneInfo.Utc));

    [Fact]
    public void The_clock_going_forward_or_back_never_skips_or_repeats_a_day()
    {
        // 02:30 doesn't exist on 29 March 2026 in Berlin, and comes twice on 25 October.
        var nightly = new BackupSchedule { FullDays = Enum.GetValues<DayOfWeek>(), Time = new TimeOnly(2, 30), DifferentialHours = null };
        Assert.Equal(At("2026-03-29T03:30:00+02:00"), nightly.Next(At("2026-03-28T12:00:00+01:00"), Berlin));
        Assert.Equal(At("2026-03-30T02:30:00+02:00"), nightly.Next(At("2026-03-29T03:30:00+02:00"), Berlin));
        var first = nightly.Next(At("2026-10-24T12:00:00+02:00"), Berlin);
        Assert.Equal(At("2026-10-25T02:30:00+01:00"), first);
        Assert.Equal(At("2026-10-26T02:30:00+01:00"), nightly.Next(first, Berlin));

        // Hourly backups keep moving through both nights, and never wait more than two hours.
        var hourly = new BackupSchedule { DifferentialHours = 1 };
        foreach (var start in new[] { "2026-03-28T20:00:00+01:00", "2026-10-24T20:00:00+02:00" })
        {
            var time = At(start);
            for (var i = 0; i < 12; i++)
            {
                var next = hourly.Next(time, Berlin);
                Assert.InRange(next - time, TimeSpan.FromMinutes(1), TimeSpan.FromHours(2));
                time = next;
            }
        }
    }

    [Fact]
    public void The_schedule_reads_like_a_sentence()
    {
        Assert.Equal("Full every Sunday at 01:00, differential every 4 hours", new BackupSchedule().Describe());
        Assert.Equal("Full every Monday, Thursday at 22:30", new BackupSchedule { FullDays = [DayOfWeek.Thursday, DayOfWeek.Monday], Time = new TimeOnly(22, 30), DifferentialHours = null }.Describe());
        Assert.Equal("Full every day at 01:00, differential every hour", new BackupSchedule { FullDays = Enum.GetValues<DayOfWeek>(), DifferentialHours = 1 }.Describe());
        Assert.Equal("Full every Sunday at 01:00, differential on the other days", new BackupSchedule { DifferentialHours = 24 }.Describe());
    }

    [Fact]
    public void Schedules_are_equal_whatever_order_the_days_are_in()
    {
        var one = new BackupSchedule { FullDays = [DayOfWeek.Monday, DayOfWeek.Friday] };
        Assert.Equal(one, new BackupSchedule { FullDays = [DayOfWeek.Friday, DayOfWeek.Monday] });
        Assert.NotEqual(one, one with { DifferentialHours = 6 });
        Assert.NotNull(new BackupSchedule { FullDays = [] }.Problem);
        Assert.NotNull(new BackupSchedule { DifferentialHours = 5 }.Problem);
    }
}

public sealed class BackupTargetRecordTests
{
    private static readonly DateTimeOffset Wednesday = new(2026, 3, 4, 10, 0, 0, TimeSpan.Zero);
    private static readonly BackupSchedule Schedule = new();

    private static BackupTargetRecord Record() => new() { PlanId = Guid.NewGuid(), TargetId = Guid.NewGuid(), ScheduledFromUtc = Wednesday };

    [Fact]
    public void A_new_database_waits_for_the_plans_next_time_unless_someone_asks()
    {
        Assert.Equal(Wednesday.AddHours(3), Record().NextRun(Schedule, Wednesday.AddMinutes(1), TimeZoneInfo.Utc));
        Assert.True((Record() with { RequestedUtc = Wednesday }).NextRun(Schedule, Wednesday.AddMinutes(1), TimeZoneInfo.Utc) <= Wednesday.AddMinutes(1));
    }

    [Fact]
    public void A_missed_time_is_made_up_once()
    {
        var record = Record() with { LastStartedUtc = Wednesday.AddHours(3), LastFinishedUtc = Wednesday.AddHours(3.1) };
        var now = Wednesday.AddDays(2);
        Assert.Equal(Wednesday.AddHours(7), record.NextRun(Schedule, now, TimeZoneInfo.Utc));
        Assert.True((record with { LastStartedUtc = now }).NextRun(Schedule, now, TimeZoneInfo.Utc) > now);
    }

    [Theory]
    [InlineData(1, 10)]
    [InlineData(2, 20)]
    [InlineData(3, 40)]
    [InlineData(9, 180)] // By then it's the plan's next time.
    public void A_failed_backup_is_tried_again_sooner_than_planned(int failures, int minutes)
    {
        var record = Record() with { LastStartedUtc = Wednesday, LastFinishedUtc = Wednesday, ConsecutiveFailures = failures };
        Assert.Equal(Wednesday.AddMinutes(minutes), record.NextRun(Schedule, Wednesday, TimeZoneInfo.Utc));
    }

    [Fact]
    public void A_clock_that_was_set_back_doesnt_hold_up_the_next_backup()
    {
        var record = Record() with { LastStartedUtc = Wednesday.AddDays(3), LastFinishedUtc = Wednesday.AddDays(3) };
        Assert.Equal(Wednesday.AddHours(3), record.NextRun(Schedule, Wednesday, TimeZoneInfo.Utc));
        Assert.Equal(Wednesday.AddMinutes(10), (record with { ConsecutiveFailures = 1 }).NextRun(Schedule, Wednesday, TimeZoneInfo.Utc));
    }

    [Fact]
    public void A_new_schedule_doesnt_ask_for_the_full_backups_it_would_have_made_before()
    {
        var full = BackupRetentionTests.File(BackupKind.Full, Wednesday.AddDays(-3));
        var daily = Schedule with { FullDays = Enum.GetValues<DayOfWeek>() };
        var record = Record() with { LastFull = full };
        Assert.True(record.IsFullDue(daily, Wednesday.AddHours(3), TimeZoneInfo.Utc));
        record = record with { FullsFromUtc = Wednesday };
        Assert.False(record.IsFullDue(daily, Wednesday.AddHours(3), TimeZoneInfo.Utc));
        Assert.True(record.IsFullDue(daily, Wednesday.AddHours(15), TimeZoneInfo.Utc));
        Assert.True((record with { RequestedUtc = Wednesday, FullRequested = true }).IsFullDue(daily, Wednesday, TimeZoneInfo.Utc));
        Assert.True((record with { LastFull = null }).IsFullDue(daily, Wednesday, TimeZoneInfo.Utc));
    }
}

public sealed class BackupRetentionTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 31, 12, 0, 0, TimeSpan.Zero);

    internal static BackupFile File(BackupKind kind, DateTimeOffset time, BackupFile? based = null) => new()
    {
        PlanId = Guid.Empty,
        TargetId = Guid.Empty,
        ServerId = Guid.Empty,
        Database = "Sales",
        Kind = kind,
        Path = $@"D:\Backups\Sales\{kind}_{time:yyyyMMddHHmm}.bak",
        StartedUtc = time,
        FinishedUtc = time.AddMinutes(5),
        SetId = Guid.NewGuid(),
        BaseSetId = based?.SetId,
        SizeBytes = 1024,
    };

    /// <summary>A full backup every Sunday with a differential and a log backup every day after it.</summary>
    private static List<BackupFile> Weeks(int count)
    {
        var files = new List<BackupFile>();
        for (var week = count; week > 0; week--)
        {
            var sunday = new DateTimeOffset(2026, 3, 29, 1, 0, 0, TimeSpan.Zero).AddDays(-7 * (week - 1));
            var full = File(BackupKind.Full, sunday);
            files.Add(full);
            files.Add(File(BackupKind.Log, sunday.AddMinutes(6)));
            for (var day = 1; day < 7 && sunday.AddDays(day) < Now; day++)
            {
                files.Add(File(BackupKind.Differential, sunday.AddDays(day), full));
                files.Add(File(BackupKind.Log, sunday.AddDays(day).AddMinutes(6)));
            }
        }

        return files;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(14)]
    [InlineData(20)]
    public void Every_backup_of_the_days_to_keep_can_still_be_restored(int days)
    {
        var files = Weeks(8);
        var left = files.Except(BackupRetention.Expired(files, days, Now)).ToList();
        var points = RestorePoint.From(left);
        var wanted = files.Where(f => f.Kind != BackupKind.Log && f.FinishedUtc >= Now.AddDays(-days)).ToList();
        Assert.All(wanted, f => Assert.Contains(points, p => p.Latest == f));

        // And no more than a week's worth on top.
        Assert.All(left, f => Assert.True(f.FinishedUtc >= Now.AddDays(-days - 7)));
    }

    [Fact]
    public void Files_go_together_with_the_full_backup_they_need()
    {
        var files = Weeks(4);
        var expired = BackupRetention.Expired(files, 7, Now);
        Assert.NotEmpty(expired);
        var gone = expired.Where(f => f.Kind == BackupKind.Full).Select(f => f.SetId).ToHashSet();
        Assert.All(files.Except(expired).Where(f => f.Kind == BackupKind.Differential), f => Assert.DoesNotContain(f.BaseSetId, gone));
        Assert.All(expired.Where(f => f.Kind == BackupKind.Differential), f => Assert.Contains(f.BaseSetId, gone));
    }

    [Fact]
    public void The_last_good_backup_stays_however_old_it_is()
    {
        var files = Weeks(2);
        var left = files.Except(BackupRetention.Expired(files, 1, Now.AddYears(1))).ToList();
        Assert.Equal(files.Where(f => f.StartedUtc >= new DateTimeOffset(2026, 3, 29, 0, 0, 0, TimeSpan.Zero)), left);
    }

    [Fact]
    public void Nothing_is_deleted_before_a_full_backup_replaces_it()
    {
        var full = File(BackupKind.Full, Now.AddDays(-60));
        Assert.Empty(BackupRetention.Expired([full, File(BackupKind.Differential, Now.AddDays(-50), full)], 14, Now));
        Assert.Empty(BackupRetention.Expired([File(BackupKind.Log, Now.AddDays(-60))], 14, Now));
        Assert.Empty(BackupRetention.Expired([], 14, Now));
    }

    [Fact]
    public void Files_without_the_full_backup_they_needed_go_when_they_are_old()
    {
        var orphan = File(BackupKind.Differential, Now.AddDays(-40), File(BackupKind.Full, Now.AddDays(-45)));
        Assert.Equal([orphan], BackupRetention.Expired([orphan, File(BackupKind.Full, Now.AddDays(-30))], 14, Now));
    }

    [Fact]
    public void Only_backups_whose_files_are_there_can_be_restored()
    {
        var full = File(BackupKind.Full, Now.AddDays(-3));
        var differential = File(BackupKind.Differential, Now.AddDays(-2), full);
        var lost = File(BackupKind.Differential, Now.AddDays(-1), File(BackupKind.Full, Now.AddDays(-9)));
        var points = RestorePoint.From([full, File(BackupKind.Log, Now.AddDays(-2)), lost, differential]);
        Assert.Equal([differential, full], points.Select(p => p.Latest));
        Assert.Equal([full, differential], points[0].Files);
    }
}

public sealed class BackupRulesTests
{
    private static readonly Guid Server = Guid.NewGuid();

    private static BackupPlan Plan(params string[] databases) =>
        new() { Name = "Nightly", Databases = databases.Select(d => new BackupTarget { ServerId = Server, Database = d }).ToList() };

    [Fact]
    public void A_plan_needs_a_name_databases_and_days()
    {
        Assert.Null(BackupRules.Problem(Plan("Sales")));
        Assert.NotNull(BackupRules.Problem(Plan()));
        Assert.NotNull(BackupRules.Problem(Plan("Sales") with { Name = " " }));
        Assert.NotNull(BackupRules.Problem(Plan("Sales") with { KeepDays = 0 }));
        Assert.Contains("twice", BackupRules.Problem(Plan("Sales", "SALES")));
        Assert.NotNull(BackupRules.Problem(Plan("Sales") with { Location = new BackupLocation { Storage = BackupStorage.SharedFolder } }));
    }

    [Fact]
    public void A_database_is_only_in_one_plan()
    {
        var plan = Plan("Sales", "Stock");
        Assert.Null(BackupRules.Overlap(plan, [plan, Plan("HR")]));
        Assert.Contains("Stock", BackupRules.Overlap(plan, [plan, Plan("stock") with { Name = "Other" }]));
    }

    [Fact]
    public void A_differential_backup_needs_our_own_full_one()
    {
        var full = BackupRetentionTests.File(BackupKind.Full, DateTimeOffset.UtcNow);
        Assert.Equal((BackupKind.Differential, null), BackupRules.Choose(false, full, false, full.SetId));
        Assert.Equal((BackupKind.Full, null), BackupRules.Choose(true, full, false, full.SetId));
        Assert.Equal((BackupKind.Full, null), BackupRules.Choose(false, null, false, null));
        foreach (var (isMissing, based, word) in new[] { (true, full.SetId, "gone"), (false, null, "restored"), (false, (Guid?)Guid.NewGuid(), "another tool") })
        {
            var (kind, note) = BackupRules.Choose(false, full, isMissing, based);
            Assert.Equal(BackupKind.Full, kind);
            Assert.Contains(word, note);
        }
    }

    [Fact]
    public void A_cloud_rule_keeps_files_long_enough_for_the_differential_backups_that_need_them()
    {
        Assert.Equal(14 + 7 + 1, BackupRules.CloudDays(new BackupSchedule(), 14));
        Assert.Equal(14 + 1 + 1, BackupRules.CloudDays(new BackupSchedule { FullDays = Enum.GetValues<DayOfWeek>() }, 14));
        Assert.Equal(30 + 5 + 1, BackupRules.CloudDays(new BackupSchedule { FullDays = [DayOfWeek.Monday, DayOfWeek.Wednesday] }, 30));
    }

    [Theory]
    [InlineData(BackupStorage.ServerFolder, null, true)]
    [InlineData(BackupStorage.ServerFolder, @"D:\Backups", true)]
    [InlineData(BackupStorage.ServerFolder, "/var/opt/mssql/backup", true)]
    [InlineData(BackupStorage.ServerFolder, @"\\nas01\backups", false)]
    [InlineData(BackupStorage.ServerFolder, "Backups", false)]
    [InlineData(BackupStorage.SharedFolder, @"\\nas01\backups", true)]
    [InlineData(BackupStorage.SharedFolder, @"\\nas01", false)]
    [InlineData(BackupStorage.SharedFolder, @"D:\Backups", false)]
    [InlineData(BackupStorage.SharedFolder, null, false)]
    [InlineData(BackupStorage.AzureBlob, "https://myaccount.blob.core.windows.net/backups", true)]
    [InlineData(BackupStorage.AzureBlob, "https://myaccount.blob.core.windows.net", false)]
    [InlineData(BackupStorage.AzureBlob, "https://myaccount.blob.core.windows.net/backups?sv=2024&sig=abc", false)]
    [InlineData(BackupStorage.AzureBlob, "http://myaccount.blob.core.windows.net/backups", false)]
    [InlineData(BackupStorage.S3, "s3://my-bucket.s3.eu-west-1.amazonaws.com", true)]
    [InlineData(BackupStorage.S3, "s3://minio.example.com:9000/backups/sql", true)]
    [InlineData(BackupStorage.S3, "https://my-bucket.s3.amazonaws.com", false)]
    [InlineData(BackupStorage.S3, null, false)]
    public void Places_are_checked_before_they_are_used(BackupStorage storage, string? path, bool isFine) =>
        Assert.Equal(isFine, BackupPaths.Problem(new BackupLocation { Storage = storage, Path = path }) is null);

    [Fact]
    public void Files_get_a_folder_per_database_and_per_server_where_servers_share_a_place()
    {
        var time = new DateTimeOffset(2026, 3, 4, 13, 0, 7, TimeSpan.Zero);
        var own = BackupPaths.Folder(new BackupLocation(), @"C:\SQL\Backup\", @"SQL01\PROD", "Sales");
        Assert.Equal(@"C:\SQL\Backup\Sales", own);
        Assert.Equal(@"C:\SQL\Backup\Sales\Sales_full_20260304_130007.bak", BackupPaths.File(own, "Sales", BackupKind.Full, time));
        Assert.Equal(@"C:\SQL\Backup\Sales\Sales_log_20260304_130007.trn", BackupPaths.File(own, "Sales", BackupKind.Log, time));

        var share = new BackupLocation { Storage = BackupStorage.SharedFolder, Path = @"\\nas01\backups" };
        Assert.StartsWith(@"\\nas01\backups\SQL01_PROD-", BackupPaths.Folder(share, share.Path!, @"SQL01\PROD", "Sales"));
        Assert.EndsWith(@"\Sales", BackupPaths.Folder(share, share.Path!, @"SQL01\PROD", "Sales"));

        var cloud = new BackupLocation { Storage = BackupStorage.S3, Path = "s3://b.s3.amazonaws.com/sql/" };
        Assert.Equal("s3://b.s3.amazonaws.com/sql/SQL01/Sales", BackupPaths.Folder(cloud, cloud.Path!, "SQL01", "Sales"));
        Assert.Equal("/var/opt/mssql/data/Sales", BackupPaths.Folder(new BackupLocation(), "/var/opt/mssql/data", "linux1", "Sales"));
    }

    [Fact]
    public void Names_that_look_alike_once_made_safe_dont_share_a_folder()
    {
        Assert.Equal("Sales_2026", BackupPaths.Name("Sales_2026"));
        var names = new[] { "Sales 2026", "Sales/2026", "Sales.2026", "Sales_2026", "Verkäufe", "Verkoufe" }.Select(BackupPaths.Name).ToList();
        Assert.Equal(names.Count, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(names, n => Assert.All(n, c => Assert.True(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')));
        Assert.True(BackupPaths.Name(new string('x', 128)).Length < 70);
        Assert.Equal(BackupPaths.Name("My Shop"), BackupPaths.Name("My Shop"));
    }
}

public sealed class BackupSqlTests
{
    private static readonly ScriptTarget Server = new(Guid.NewGuid(), "SQL01", "sql01");

    [Fact]
    public void Each_place_gets_the_options_it_takes()
    {
        var local = BackupSql.Backup("Sales", BackupKind.Differential, new BackupLocation(), @"D:\B\x.bak", compress: true);
        Assert.Contains("BACKUP DATABASE [Sales]", local);
        Assert.Contains(@"TO DISK = N'D:\B\x.bak'", local);
        Assert.Contains("DIFFERENTIAL, FORMAT, INIT, CHECKSUM, COMPRESSION", local);
        Assert.Contains("NO_COMPRESSION", BackupSql.Backup("Sales", BackupKind.Full, new BackupLocation(), "x", compress: false));
        Assert.StartsWith("BACKUP LOG [Sales]", BackupSql.Backup("Sales", BackupKind.Log, new BackupLocation(), "x", compress: true));

        var azure = BackupSql.Backup("Sales", BackupKind.Full, new BackupLocation { Storage = BackupStorage.AzureBlob }, "https://a.blob.core.windows.net/b/x.bak", compress: true);
        Assert.Contains("TO URL = N'https://a.blob.core.windows.net/b/x.bak'", azure);
        Assert.Contains("MAXTRANSFERSIZE = 4194304", azure);
        Assert.DoesNotContain(" INIT", azure);

        var s3 = new BackupLocation { Storage = BackupStorage.S3, Region = "eu-west-1" };
        Assert.Contains("""BACKUP_OPTIONS = N'{"s3": {"region":"eu-west-1"}}'""", BackupSql.Backup("Sales", BackupKind.Full, s3, "s3://b/x", compress: true));
        Assert.DoesNotContain("MAXTRANSFERSIZE", BackupSql.Backup("Sales", BackupKind.Full, s3, "s3://b/x", compress: false));
        Assert.DoesNotContain("BACKUP_OPTIONS", BackupSql.Backup("Sales", BackupKind.Full, s3 with { Region = "us-east-1" }, "s3://b/x", compress: true));
    }

    [Fact]
    public void Names_and_paths_with_quotes_stay_names_and_paths()
    {
        var sql = BackupSql.Backup("O'Brien]; DROP", BackupKind.Full, new BackupLocation(), @"D:\O'Brien\x.bak", compress: true);
        Assert.Contains("[O'Brien]]; DROP]", sql);
        Assert.Contains(@"N'D:\O''Brien\x.bak'", sql);
    }

    [Fact]
    public void A_cloud_key_is_never_shown()
    {
        var azure = new BackupLocation { Storage = BackupStorage.AzureBlob, Path = "https://acc.blob.core.windows.net/backups/sql" };
        var step = BackupSql.SaveCredential(Server, azure, " ?sv=2024&sig=TopSecret ");
        Assert.DoesNotContain("TopSecret", step.Sql);
        Assert.DoesNotContain("TopSecret", step.DisplaySql);
        Assert.Equal("sv=2024&sig=TopSecret", Assert.Single(step.Secrets).Value);
        Assert.Contains("https://acc.blob.core.windows.net/backups'", step.Sql);
        Assert.Contains("SHARED ACCESS SIGNATURE", step.Sql);
        Assert.Contains("S3 Access Key", BackupSql.SaveCredential(Server, new BackupLocation { Storage = BackupStorage.S3, Path = "s3://b.s3.amazonaws.com" }, "id:key").Sql);
    }

    [Fact]
    public void A_restore_makes_a_new_database_with_its_own_files()
    {
        var full = BackupRetentionTests.File(BackupKind.Full, DateTimeOffset.UtcNow.AddDays(-1));
        var differential = BackupRetentionTests.File(BackupKind.Differential, DateTimeOffset.UtcNow, full);
        BackupFileEntry[] files = [new("Sales", "D", 1), new("Sales_log", "L", 1), new("Archive", "D", 1), new("Docs", "S", 1)];
        BackupFileEntry[] later = [.. files, new("Added", "D", 1)];
        var script = BackupSql.Restore(Server, new RestorePoint(full, differential), "Sales copy", files, later);

        Assert.Equal(3, script.Steps.Count);
        var first = script.Steps[0].Sql;
        var name = BackupPaths.Name("Sales copy");
        Assert.Contains("IF DB_ID(N'Sales copy') IS NOT NULL", first);
        Assert.Contains("NORECOVERY", first);
        Assert.Contains($"@data + N'{name}.mdf'", first);
        Assert.Contains($"@log + N'{name}_log.ldf'", first);
        Assert.Contains($"@data + N'{name}_Archive.ndf'", first);
        Assert.Contains($"@data + N'{name}_Docs'", first);
        Assert.DoesNotContain("REPLACE", first);

        var second = script.Steps[1].Sql;
        Assert.Contains("MOVE N'Added'", second);
        Assert.DoesNotContain("MOVE N'Sales'", second);
        Assert.Contains("WITH CHECKSUM, RECOVERY", second);
        Assert.All(script.Steps.Take(2), s => Assert.Equal(0, s.TimeoutSeconds));

        var single = BackupSql.Restore(Server, new RestorePoint(full, null), "Copy", files, []);
        Assert.Equal(2, single.Steps.Count);
        Assert.DoesNotContain("NORECOVERY", single.Steps[0].Sql);
    }

    [Fact]
    public void Only_editions_that_can_compress_do()
    {
        Assert.True(BackupSql.Compresses(EngineEdition.Standard, "Standard Edition (64-bit)"));
        Assert.True(BackupSql.Compresses(EngineEdition.Enterprise, "Developer Edition (64-bit)"));
        Assert.False(BackupSql.Compresses(EngineEdition.Express, "Express Edition (64-bit)"));
        Assert.False(BackupSql.Compresses(EngineEdition.Standard, "Web Edition (64-bit)"));
    }

    [Theory]
    [InlineData(@"Cannot open backup device 'D:\x.bak'. Operating system error 5(Access is denied.).", "isn't allowed")]
    [InlineData(@"Cannot open backup device '\\nas\x.bak'. Operating system error 53(The network path was not found.).", "network folder")]
    [InlineData(@"Cannot open backup device 'D:\no\x.bak'. Operating system error 3(The system cannot find the path specified.).", "folder doesn't exist")]
    [InlineData("Write on \"D:\\x.bak\" failed: 112(There is not enough space on the disk.) Operating system error 112(There is not enough space on the disk.)", "full")]
    [InlineData("Backup to URL received an exception from the remote endpoint. Exception Message: The remote server returned an error: (403) Forbidden..", "key")]
    public void Backup_errors_say_what_to_do(string message, string hint) => Assert.Contains(hint, SqlErrorTranslator.BackupHint(message));

    [Theory]
    [InlineData(0, "1 KB")]
    [InlineData(5 * 1024 * 1024, "5 MB")]
    [InlineData(3_650_722_202, "3.4 GB")]
    public void Sizes_are_easy_to_read(long bytes, string text) => Assert.Equal(text, BackupText.Size(bytes));
}

public sealed class BackupStatusTextTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 4, 10, 0, 0, TimeSpan.Zero); // A Wednesday.
    private static readonly BackupTarget Shop = new() { ServerId = Guid.NewGuid(), Database = "Shop" };
    private static readonly BackupPlan Plan = new() { Name = "Nightly", Databases = [Shop] };
    private static readonly BackupTargetStatus Waiting = new() { TargetId = Shop.Id };

    [Fact]
    public void A_database_is_healthy_only_once_it_has_a_backup_and_the_last_one_worked()
    {
        var good = Waiting with { LastSuccessUtc = Now };
        Check(Waiting, HealthLevel.Unknown, "Waiting for its first backup");
        Check(Waiting with { IsRunning = true, Activity = "Full backup, 35%" }, HealthLevel.Healthy, "Full backup, 35%");
        Check(good, HealthLevel.Healthy, "Backed up");
        Check(good with { IsWaiting = true }, HealthLevel.Healthy, "Waiting for its turn");
        Check(good with { Warning = "Not checked" }, HealthLevel.Warning, "Backed up, with a warning");
        Check(good with { LastError = "The disk is full." }, HealthLevel.Error, "The last backup failed");
        Check(Waiting with { LastError = "The disk is full." }, HealthLevel.Error, "The first backup failed");

        // Trying again doesn't make it right yet.
        Check(good with { LastError = "The disk is full.", IsRunning = true }, HealthLevel.Error, "Backing up");

        Assert.Equal(HealthLevel.Paused, BackupStatusText.Health(Plan with { IsPaused = true }, good with { LastError = "The disk is full." }));

        static void Check(BackupTargetStatus status, HealthLevel health, string state)
        {
            Assert.Equal(health, BackupStatusText.Health(Plan, status));
            Assert.Equal(state, BackupStatusText.State(Plan, status));
        }
    }

    [Theory]
    [InlineData("2026-03-04T10:05:00Z", "in 5 minutes")]
    [InlineData("2026-03-04T17:00:00Z", "at 17:00")]
    [InlineData("2026-03-05T01:00:00Z", "tomorrow at 01:00")]
    [InlineData("2026-03-08T01:00:00Z", "Sunday at 01:00")]
    [InlineData("2026-03-11T10:00:00Z", "on 03/11/2026 at 10:00")]
    [InlineData("2026-03-04T09:00:00Z", "now")]
    public void The_next_backup_is_told_with_its_day(string time, string expected)
    {
        var before = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        try
        {
            Assert.Equal(expected, BackupStatusText.When(DateTimeOffset.Parse(time, System.Globalization.CultureInfo.InvariantCulture), Now, TimeZoneInfo.Utc));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = before;
        }
    }

    [Theory]
    [InlineData(null, "never")]
    [InlineData("2026-03-04T08:00:00Z", "2 hours ago")]
    [InlineData("2026-03-01T01:00:00Z", "Sun 01:00")]
    [InlineData("2026-02-20T01:00:00Z", "02/20/2026")]
    public void The_last_backup_fits_in_a_list(string? time, string expected)
    {
        var before = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        try
        {
            DateTimeOffset? last = time is null ? null : DateTimeOffset.Parse(time, System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(expected, BackupStatusText.Last(last, Now, TimeZoneInfo.Utc));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void The_overview_lists_every_database_even_one_the_agent_hasnt_got_to()
    {
        var other = new BackupTarget { ServerId = Shop.ServerId, Database = "Orders" };
        var status = new AgentStatus(
            new AgentInfo { Version = "0.8.0", MachineName = "PC1", Account = "SYSTEM", StartedUtc = Now }, [],
            [new AgentServer(Shop.ServerId, "SQL01", "sql01", AuthenticationKind.Windows, null)])
        {
            Backups = [new BackupPlanStatus(Plan with { Databases = [Shop, other] }, [Waiting with { LastSuccessUtc = Now, LastError = "The disk is full." }])],
        };

        var databases = BackupStatusText.Databases(status);
        Assert.Equal(["Shop on SQL01", "Orders on SQL01"], databases.Select(d => d.Name));
        Assert.Equal([HealthLevel.Error, HealthLevel.Unknown], databases.Select(d => d.Health));
        Assert.Equal("The disk is full.", databases[0].Message);
        Assert.Empty(BackupStatusText.Databases(status with { Backups = null }));
    }

    [Fact]
    public void A_run_says_what_it_made()
    {
        BackupFile File(BackupKind kind, string? note = null) => new()
        {
            PlanId = Plan.Id, TargetId = Shop.Id, ServerId = Shop.ServerId, Database = "Shop", Kind = kind, Path = @"D:\x.bak", StartedUtc = Now, FinishedUtc = Now,
            SizeBytes = 1536 * 1024, Note = note,
        };
        var run = new BackupRun { PlanId = Plan.Id, TargetId = Shop.Id, StartedUtc = Now, FinishedUtc = Now, Files = [File(BackupKind.Differential), File(BackupKind.Log)] };
        Assert.Equal("Differential and log, 3 MB.", BackupStatusText.Describe(run));
        Assert.Equal("Full, 1.5 MB. A note. A warning.", BackupStatusText.Describe(run with { Files = [File(BackupKind.Full, "A note.")], Warning = "A warning." }));
        Assert.Equal("No space.", BackupStatusText.Describe(run with { Files = [], Error = "No space." }));
    }
}
