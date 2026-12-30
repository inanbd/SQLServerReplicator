using Microsoft.Data.SqlClient;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.SqlServer;
using SqlServerReplicator.Sync;

namespace SqlServerReplicator.Tests.Integration;

/// <summary>
/// What a sync must get through without losing rows or drifting apart: runs that fail half way, users writing
/// while a copy commits, tables that point at each other, emptied tables, destinations that start with the
/// data, and column changes that don't work at the first try.
/// </summary>
[Collection(SqlServerFixture.Collection)]
public sealed class SyncRecoveryIntegrationTests(SqlServerFixture sql)
{
    // ---------------------------------------------------------------- Two-way runs that fail half way

    [Fact]
    public async Task A_failed_run_does_not_leave_identity_counters_in_another_range()
    {
        await using var test = await SyncTest.StartAsync(sql, SyncDirection.TwoWay,
            """
            CREATE TABLE dbo.Customers (Id int IDENTITY(1, 1) PRIMARY KEY, Name nvarchar(50) NOT NULL);
            CREATE TABLE dbo.Orders (Id int PRIMARY KEY, CustomerId int NOT NULL REFERENCES dbo.Customers (Id), Amount int NOT NULL);
            INSERT dbo.Customers (Name) VALUES (N'Ada'), (N'Linus');
            INSERT dbo.Orders VALUES (1, 1, 10);
            """, "Customers", "Orders");
        Assert.True((await test.InitializeAsync()).Succeeded);
        await test.AtSourceAsync("ALTER TABLE dbo.Orders ADD CONSTRAINT CK_Amount CHECK (Amount < 1000);");
        await test.AtMemberAsync("INSERT dbo.Customers (Name) VALUES (N'New at member'); UPDATE dbo.Orders SET Amount = 5000 WHERE Id = 1;");

        // The customer goes in at the source, then the order fails and takes it back.
        var failed = await test.SyncAsync();
        Assert.False(failed.Succeeded);
        Assert.Contains("CK_Amount", failed.Error);
        Assert.Equal(2, await test.SourceAsync<int>("SELECT CONVERT(int, IDENT_CURRENT('dbo.Customers'))"));

        // The same after an agent that was killed, or a version before this: the next run looks at the counter.
        await test.AtSourceAsync($"DBCC CHECKIDENT ('dbo.Customers', RESEED, {int.MaxValue - 99_999_999}) WITH NO_INFOMSGS;");
        await test.AtMemberAsync("UPDATE dbo.Orders SET Amount = 50 WHERE Id = 1; DBCC CHECKIDENT ('dbo.Customers', RESEED, 7) WITH NO_INFOMSGS;");
        await test.SyncOkAsync();
        await test.AtSourceAsync("INSERT dbo.Customers (Name) VALUES (N'New at source');");
        await test.AtMemberAsync("INSERT dbo.Customers (Name) VALUES (N'Another at member');");
        Assert.Equal(3, await test.SourceAsync<int>("SELECT Id FROM dbo.Customers WHERE Name = N'New at source'"));
        Assert.Equal(int.MaxValue - 100_000_000 + 2, await test.MemberAsync<int>("SELECT Id FROM dbo.Customers WHERE Name = N'Another at member'"));

        var run = await test.SyncOkAsync();
        Assert.Equal(0, run.Conflicts);
        await test.AssertSameAsync("Customers", "Id, Name");
        await test.AssertSameAsync("Orders", "Id, CustomerId, Amount");
    }

    [Fact]
    public async Task Rows_that_waited_for_a_failed_run_do_not_get_another_ranges_numbers()
    {
        await using var test = await SyncTest.StartAsync(sql, SyncDirection.TwoWay,
            """
            CREATE TABLE dbo.Customers (Id int IDENTITY(1, 1) PRIMARY KEY, Name nvarchar(50) NOT NULL);
            CREATE TABLE dbo.Orders (Id int PRIMARY KEY, Amount int NOT NULL);
            INSERT dbo.Customers (Name) VALUES (N'Ada'), (N'Linus');
            INSERT dbo.Orders VALUES (1, 10);
            """, "Customers", "Orders");
        await test.InitializeOkAsync();
        await test.AtSourceAsync("ALTER TABLE dbo.Orders ADD CONSTRAINT CK_Amount CHECK (Amount < 1000);");
        await test.AtSourceAsync("CREATE TRIGGER dbo.Slow ON dbo.Customers AFTER INSERT AS WAITFOR DELAY '00:00:02';");
        await test.AtMemberAsync("INSERT dbo.Customers (Name) VALUES (N'At member 1'), (N'At member 2'); UPDATE dbo.Orders SET Amount = 5000 WHERE Id = 1;");

        // Users add customers at the source while the run has the member's in, and get in the moment it is undone.
        var failing = test.SyncAsync();
        while (await test.SourceAsync<int>("SELECT COUNT(*) FROM sys.dm_exec_requests WHERE database_id = DB_ID() AND wait_type = 'WAITFOR'") == 0)
        {
            Assert.False(failing.IsCompleted);
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        var users = Enumerable.Range(1, 3).Select(i => test.AtSourceAsync($"INSERT dbo.Customers (Name) VALUES (N'At source {i}');")).ToList();
        Assert.Contains("CK_Amount", (await failing).Error);
        await Task.WhenAll(users);
        Assert.Equal(5, await test.SourceAsync<int>("SELECT MAX(Id) FROM dbo.Customers"));

        await test.AtMemberAsync("UPDATE dbo.Orders SET Amount = 50 WHERE Id = 1; INSERT dbo.Customers (Name) VALUES (N'At member 3');");
        Assert.Equal(0, (await test.SyncOkAsync()).Conflicts);
        Assert.Equal(8, await test.SourceAsync<int>("SELECT COUNT(*) FROM dbo.Customers"));
        await test.AssertSameAsync("Customers", "Id, Name");
    }

    [Fact]
    public async Task A_source_without_numbers_of_its_own_left_is_refused()
    {
        await using var test = await SyncTest.StartAsync(sql, SyncDirection.TwoWay,
            """
            CREATE TABLE dbo.Customers (Id int IDENTITY(2047483640, 1) PRIMARY KEY, Name nvarchar(50) NOT NULL);
            INSERT dbo.Customers (Name) SELECT TOP (10) N'Customer' FROM sys.all_objects;
            """, "Customers");
        await test.InitializeOkAsync();
        var refused = await test.SyncAsync();
        Assert.Contains("dbo.Customers has used up its int identity numbers at the source: the ones after 2047483647", refused.Error);

        // Its counter isn't moved back onto numbers in use.
        await test.AtSourceAsync("INSERT dbo.Customers (Name) VALUES (N'Another');");
        Assert.Equal(2047483650, await test.SourceAsync<int>("SELECT MAX(Id) FROM dbo.Customers"));
    }

    [Fact]
    public async Task A_member_row_without_a_value_the_source_needs_is_named()
    {
        await using var test = await SyncTest.StartAsync(sql, SyncDirection.TwoWay,
            "CREATE TABLE dbo.Orders (Id int PRIMARY KEY, Amount int NOT NULL); INSERT dbo.Orders VALUES (1, 10), (2, 20);", "Orders");
        await test.InitializeOkAsync();
        await test.AtSourceAsync("ALTER TABLE dbo.Orders ADD Region int NULL;");
        await test.AtSourceAsync("UPDATE dbo.Orders SET Region = Id;");
        await test.AtSourceAsync("ALTER TABLE dbo.Orders ALTER COLUMN Region int NOT NULL;");
        await test.AtMemberAsync("INSERT dbo.Orders VALUES (77, 30);");

        var failed = await test.SyncAsync();
        Assert.False(failed.NeedsReinitialization);
        Assert.Contains("'Region'", failed.Error);
        Assert.Contains($"Correct it in {test.Member.Database} (rows without a value: [{{\"Id\":77}}])", failed.Error);

        await test.AtMemberAsync("UPDATE dbo.Orders SET Region = 7 WHERE Id = 77;");
        await test.SyncOkAsync();
        await test.AssertSameAsync("Orders", "Id, Amount, Region");
        Assert.Equal(3, await test.SourceAsync<int>("SELECT COUNT(*) FROM dbo.Orders"));
    }

    [Theory]
    [InlineData(SyncDirection.OneWay)]
    [InlineData(SyncDirection.TwoWay)]
    public async Task Rows_below_a_moved_row_survive_a_cascading_delete(SyncDirection direction)
    {
        await using var test = await SyncTest.StartAsync(sql, direction,
            """
            CREATE TABLE dbo.Customers (Id int PRIMARY KEY, Name nvarchar(50) NOT NULL);
            CREATE TABLE dbo.Orders (Id int PRIMARY KEY, CustomerId int NOT NULL REFERENCES dbo.Customers (Id) ON DELETE CASCADE);
            CREATE TABLE dbo.Lines (Id int PRIMARY KEY, OrderId int NOT NULL REFERENCES dbo.Orders (Id) ON DELETE CASCADE, Product nvarchar(50) NOT NULL);
            INSERT dbo.Customers VALUES (1, N'Ada'), (2, N'Linus');
            INSERT dbo.Orders VALUES (10, 1), (11, 1);
            INSERT dbo.Lines VALUES (100, 10, N'moved'), (101, 10, N'moved'), (110, 11, N'deleted');
            """, ["Customers", "Orders", "Lines"], SyncObjectOptions.Everything);
        await test.InitializeOkAsync();

        const string change = "UPDATE dbo.Orders SET CustomerId = 2 WHERE Id = 10; DELETE dbo.Customers WHERE Id = 1;";
        await (direction == SyncDirection.OneWay ? test.AtSourceAsync(change) : test.AtMemberAsync(change));
        await test.SyncOkAsync();
        Assert.Equal(2, await test.SourceAsync<int>("SELECT COUNT(*) FROM dbo.Lines"));
        await test.AssertSameAsync("Customers", "Id, Name");
        await test.AssertSameAsync("Orders", "Id, CustomerId");
        await test.AssertSameAsync("Lines", "Id, OrderId, Product");
        Assert.Equal(1, await test.MemberAsync<int>("SELECT COUNT(*) FROM dbo.Orders"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_run_that_fails_on_one_side_loses_no_changes_and_no_conflicts(bool atSource)
    {
        await using var test = await SyncTest.StartAsync(sql, SyncDirection.TwoWay,
            """
            CREATE TABLE dbo.Customers (Id int PRIMARY KEY, Name nvarchar(50) NOT NULL, City nvarchar(50) NULL);
            CREATE TABLE dbo.Orders (Id int PRIMARY KEY, Amount int NOT NULL);
            INSERT dbo.Customers VALUES (1, N'Ada', N'London'), (2, N'Linus', N'Helsinki'), (3, N'Grace', NULL);
            INSERT dbo.Orders VALUES (1, 10), (2, 20);
            """, "Customers", "Orders");
        Assert.True((await test.InitializeAsync()).Succeeded);

        // A new column is filled in at the member, customer 2 is changed on both sides, and one side refuses an order.
        await test.AtSourceAsync("ALTER TABLE dbo.Customers ADD Notes nvarchar(50) NULL;");
        await test.AtSourceAsync("UPDATE dbo.Customers SET Notes = N'note' WHERE Id = 3; UPDATE dbo.Customers SET City = N'from the source' WHERE Id = 2; UPDATE dbo.Orders SET Amount = 5001 WHERE Id = 1;");
        await test.AtMemberAsync("UPDATE dbo.Customers SET City = N'from the member' WHERE Id = 1; UPDATE dbo.Customers SET City = N'loser' WHERE Id = 2; UPDATE dbo.Orders SET Amount = 5002 WHERE Id = 2;");
        const string refuse = "ALTER TABLE dbo.Orders WITH NOCHECK ADD CONSTRAINT CK_Amount CHECK (Amount < 1000);";
        const string allow = "ALTER TABLE dbo.Orders DROP CONSTRAINT CK_Amount;";
        await (atSource ? test.AtSourceAsync(refuse) : test.AtMemberAsync(refuse));

        for (var i = 0; i < 2; i++)
        {
            var failed = await test.SyncAsync();
            Assert.False(failed.Succeeded);
            Assert.False(failed.NeedsReinitialization, failed.Error);
        }

        await (atSource ? test.AtSourceAsync(allow) : test.AtMemberAsync(allow));
        await test.SyncOkAsync();
        await test.AssertSameAsync("Customers", "Id, Name, City, Notes");
        await test.AssertSameAsync("Orders", "Id, Amount");
        Assert.Equal("from the member", await test.SourceAsync<string>("SELECT City FROM dbo.Customers WHERE Id = 1"));
        Assert.Equal("from the source", await test.SourceAsync<string>("SELECT City FROM dbo.Customers WHERE Id = 2"));
        Assert.Equal(1, await test.SourceAsync<int>("SELECT COUNT(*) FROM replicator.sync_conflicts WHERE losing_values LIKE N'%loser%'"));
        var idle = await test.SyncOkAsync();
        Assert.Equal((0L, 0L, 0), (idle.RowsToMember, idle.RowsToSource, idle.Conflicts));
    }

    [Fact]
    public async Task What_users_write_while_a_new_copy_commits_reaches_the_source()
    {
        await using var test = await SyncTest.StartAsync(sql, SyncDirection.TwoWay,
            """
            CREATE TABLE dbo.Customers (Id int IDENTITY(1, 1) PRIMARY KEY, Name nvarchar(50) NOT NULL);
            CREATE TABLE dbo.Orders (Id int PRIMARY KEY, Amount int NOT NULL);
            CREATE TABLE dbo.Notes (Id int IDENTITY(1, 1) PRIMARY KEY, Body nvarchar(50) NOT NULL);
            INSERT dbo.Customers (Name) VALUES (N'Ada'), (N'Linus');
            INSERT dbo.Orders VALUES (1, 10), (2, 20);
            """, "Customers", "Orders", "Notes");
        Assert.True((await test.InitializeAsync()).Succeeded);

        // Users write while the copy holds the tables: they wait, and go on the moment it commits.
        var users = new List<Task>();
        var progress = new ImmediateProgress(message =>
        {
            if (users.Count > 0 || !message.Contains("(3 of 3)", StringComparison.Ordinal))
            {
                return;
            }

            users.Add(test.AtMemberAsync("UPDATE dbo.Orders SET Amount = 777 WHERE Id = 2;"));
            users.Add(test.AtMemberAsync("INSERT dbo.Notes (Body) VALUES (N'Into an empty table');"));
            for (var i = 0; i < 4; i++)
            {
                users.Add(test.AtMemberAsync($"INSERT dbo.Customers (Name) VALUES (N'User {i}');"));
            }

            Thread.Sleep(1500);
        });
        var copied = await test.Engine.InitializeAsync(test.Group, test.Member, sql.Servers, progress: progress);
        Assert.True(copied.Succeeded, copied.Error);
        await Task.WhenAll(users);
        Assert.Equal(6, users.Count);

        await test.AtSourceAsync("INSERT dbo.Customers (Name) VALUES (N'New at source');");
        var run = await test.SyncOkAsync();
        Assert.Equal(6, run.RowsToSource);
        Assert.Equal(0, run.Conflicts);
        await test.AssertSameAsync("Customers", "Id, Name");
        await test.AssertSameAsync("Orders", "Id, Amount");
        await test.AssertSameAsync("Notes", "Id, Body");
        Assert.Equal(7, await test.SourceAsync<int>("SELECT COUNT(*) FROM dbo.Customers"));
        Assert.Equal(4, await test.SourceAsync<int>($"SELECT COUNT(*) FROM dbo.Customers WHERE Id > {int.MaxValue - 100_000_000}"));
        Assert.Equal(0, await test.MemberAsync<int>("SELECT COUNT(*) FROM sys.tables WHERE schema_id = SCHEMA_ID('replicator') AND name LIKE 'copy[_]%'"));
    }

    // ---------------------------------------------------------------- Rows that wait for each other

    [Theory]
    [InlineData(SyncDirection.OneWay)]
    [InlineData(SyncDirection.TwoWay)]
    public async Task Tables_that_point_at_each_other_sync(SyncDirection direction)
    {
        await using var test = await SyncTest.StartAsync(sql, direction,
            """
            CREATE TABLE dbo.Departments (Id int IDENTITY(1, 1) PRIMARY KEY, Name nvarchar(50) NOT NULL, ManagerId int NULL);
            CREATE TABLE dbo.Employees (Id int PRIMARY KEY, Name nvarchar(50) NOT NULL, DepartmentId int NOT NULL CONSTRAINT FK_D REFERENCES dbo.Departments (Id));
            CREATE TABLE dbo.Audit (Id int PRIMARY KEY, EmployeeId int NOT NULL CONSTRAINT FK_A REFERENCES dbo.Employees (Id));
            ALTER TABLE dbo.Departments ADD CONSTRAINT FK_M FOREIGN KEY (ManagerId) REFERENCES dbo.Employees (Id);
            INSERT dbo.Departments (Name) VALUES (N'Sales'), (N'IT'), (N'Lab');
            INSERT dbo.Employees VALUES (1, N'Ada', 1), (2, N'Linus', 2);
            UPDATE dbo.Departments SET ManagerId = Id WHERE Id < 3;
            """, ["Audit", "Departments", "Employees"], SyncObjectOptions.Everything);
        await test.InitializeOkAsync();
        if (direction == SyncDirection.OneWay)
        {
            Assert.Equal(3, await test.MemberAsync<int>("SELECT COUNT(*) FROM sys.foreign_keys"));
        }

        Func<string, Task> change = direction == SyncDirection.TwoWay ? test.AtMemberAsync : test.AtSourceAsync;

        // An existing department gets a new manager.
        await change("INSERT dbo.Employees VALUES (50, N'New boss', 3); UPDATE dbo.Departments SET ManagerId = 50 WHERE Id = 3; INSERT dbo.Audit VALUES (1, 50);");
        await test.SyncOkAsync();
        await test.AssertSameAsync("Departments", "Id, Name, ManagerId");
        await test.AssertSameAsync("Employees", "Id, Name, DepartmentId");

        // A new department together with its new manager: each needs the other.
        await change(
            """
            INSERT dbo.Departments (Name) VALUES (N'Legal');
            DECLARE @id int = SCOPE_IDENTITY();
            INSERT dbo.Employees VALUES (60, N'Lawyer', @id);
            UPDATE dbo.Departments SET ManagerId = 60 WHERE Id = @id;
            DELETE dbo.Audit;
            UPDATE dbo.Departments SET ManagerId = NULL WHERE Id = 3;
            DELETE dbo.Employees WHERE Id = 50;
            """);
        await test.SyncOkAsync();
        await test.AssertSameAsync("Departments", "Id, Name, ManagerId");
        await test.AssertSameAsync("Employees", "Id, Name, DepartmentId");
        await test.AssertSameAsync("Audit", "Id, EmployeeId");
        Assert.Equal(60, await test.SourceAsync<int>("SELECT ManagerId FROM dbo.Departments WHERE Name = N'Legal'"));
        if (direction == SyncDirection.TwoWay)
        {
            await test.AtSourceAsync("INSERT dbo.Departments (Name) VALUES (N'Next');");
            Assert.Equal(4, await test.SourceAsync<int>("SELECT Id FROM dbo.Departments WHERE Name = N'Next'"));
        }

        // What nothing can solve still fails, with SQL Server's reason.
        if (direction == SyncDirection.OneWay)
        {
            await test.AtMemberAsync("INSERT dbo.Audit VALUES (9, 2);");
            await test.AtSourceAsync("DELETE dbo.Employees WHERE Id = 1; UPDATE dbo.Departments SET ManagerId = NULL WHERE Id = 2; DELETE dbo.Employees WHERE Id = 2;",
                ignoreErrors: true);
            var failed = await test.SyncAsync();
            Assert.False(failed.Succeeded);
            Assert.Contains("FK_A", failed.Error);
        }
    }

    [Fact]
    public async Task A_unique_value_of_a_deleted_row_can_be_used_again_in_the_same_run()
    {
        await using var test = await SyncTest.StartAsync(sql, SyncDirection.OneWay,
            """
            CREATE TABLE dbo.Customers (Id int IDENTITY(1, 1) PRIMARY KEY, Email varchar(50) NOT NULL CONSTRAINT UQ_Email UNIQUE);
            CREATE TABLE dbo.Orders (Id int PRIMARY KEY, CustomerId int NOT NULL CONSTRAINT FK_C REFERENCES dbo.Customers (Id));
            INSERT dbo.Customers (Email) VALUES ('1@x'), ('2@x'), ('3@x');
            INSERT dbo.Orders VALUES (1, 1), (2, 2);
            """, ["Customers", "Orders"], SyncObjectOptions.Everything);
        await test.InitializeOkAsync();
        Assert.Equal(1, await test.MemberAsync<int>("SELECT COUNT(*) FROM sys.key_constraints WHERE name = 'UQ_Email'"));

        // The order moves to another customer, which also takes the deleted one's address.
        await test.AtSourceAsync("UPDATE dbo.Orders SET CustomerId = 3 WHERE Id = 1; DELETE dbo.Customers WHERE Id = 1; UPDATE dbo.Customers SET Email = '1@x' WHERE Id = 3;");
        await test.SyncOkAsync();
        await test.AssertSameAsync("Customers", "Id, Email");
        await test.AssertSameAsync("Orders", "Id, CustomerId");

        // A new customer gets it.
        await test.AtSourceAsync("UPDATE dbo.Orders SET CustomerId = 3 WHERE Id = 2; DELETE dbo.Customers WHERE Id = 2; INSERT dbo.Customers (Email) VALUES ('2@x');");
        await test.SyncOkAsync();
        await test.AssertSameAsync("Customers", "Id, Email");
        await test.AssertSameAsync("Orders", "Id, CustomerId");
    }

    // ---------------------------------------------------------------- Destinations that start with the data

    [Theory]
    [InlineData(SyncDirection.OneWay)]
    [InlineData(SyncDirection.TwoWay)]
    public async Task A_destination_with_the_data_gets_what_it_lacks_and_everything_since_it_was_added(SyncDirection direction)
    {
        await using var test = await SyncTest.StartAsync(sql, direction,
            """
            CREATE TABLE dbo.Orders (Id int PRIMARY KEY, Note nvarchar(50) NULL, Discount int NULL, Tier int NOT NULL DEFAULT 1);
            CREATE TABLE dbo.Tags (Id int PRIMARY KEY, Label nvarchar(50) NOT NULL);
            INSERT dbo.Orders VALUES (1, N'a', 10, 7), (2, N'b', 20, 7), (3, N'c', NULL, 7);
            INSERT dbo.Tags VALUES (1, N'one'), (2, N'two');
            """, ["Orders", "Tags"], prepareMember: false);

        // A backup from before the columns and the other table were made.
        await test.AtMemberAsync("CREATE TABLE dbo.Orders (Id int PRIMARY KEY, Note nvarchar(50) NULL); INSERT dbo.Orders VALUES (1, N'a'), (2, N'b'), (3, N'c');");
        await test.PrepareMemberAsync(SyncInitialization.AlreadyInSync);
        var version = await sql.Inspector.GetChangeTrackingVersionAsync(sql.Server!, test.Group.SourceDatabase);
        var own = direction == SyncDirection.TwoWay ? await sql.Inspector.GetChangeTrackingVersionAsync(sql.Server!, test.Member.Database) : null;
        Assert.NotNull(version);
        Assert.Equal(direction == SyncDirection.TwoWay, own is not null);
        test.Change(m => m with { Initialization = SyncInitialization.AlreadyInSync, StartVersion = version, OwnStartVersion = own });

        // It takes a while until the agent's first run.
        await test.AtSourceAsync("UPDATE dbo.Orders SET Note = N'overnight' WHERE Id = 1; INSERT dbo.Orders VALUES (4, N'new', 40, 8);");
        if (direction == SyncDirection.TwoWay)
        {
            await test.AtMemberAsync("UPDATE dbo.Orders SET Note = N'member' WHERE Id = 2;");
        }

        // The first try fails after the table was changed.
        await test.AtMemberAsync("CREATE TRIGGER dbo.Refuse ON dbo.Orders AFTER UPDATE, INSERT AS THROW 50000, 'Not now', 1;");
        Assert.Contains("Not now", (await test.InitializeAsync()).Error);
        await test.AtMemberAsync("DROP TRIGGER dbo.Refuse;");
        await test.AtSourceAsync("UPDATE dbo.Orders SET Note = N'between' WHERE Id = 3;");
        await test.InitializeOkAsync();

        await test.AssertSameAsync("Orders", "Id, Note, Discount, Tier");
        await test.AssertSameAsync("Tags", "Id, Label");
        Assert.Equal(direction == SyncDirection.TwoWay ? "member" : "b", await test.SourceAsync<string>("SELECT Note FROM dbo.Orders WHERE Id = 2"));
        Assert.False(await test.MemberAsync<bool>("SELECT is_nullable FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Orders') AND name = 'Tier'"));

        // An edit at a two-way destination doesn't send empty columns up.
        if (direction == SyncDirection.TwoWay)
        {
            await test.AtMemberAsync("UPDATE dbo.Orders SET Note = N'edited' WHERE Id = 1;");
            await test.SyncOkAsync();
            Assert.Equal(10, await test.SourceAsync<int>("SELECT Discount FROM dbo.Orders WHERE Id = 1 AND Tier = 7 AND Note = N'edited'"));
        }
    }

    [Fact]
    public async Task A_destination_moved_to_a_database_with_the_data_starts_from_there()
    {
        const string schema = "CREATE TABLE dbo.Orders (Id int PRIMARY KEY, Note nvarchar(50) NULL); INSERT dbo.Orders VALUES (1, N'a'), (2, N'b');";
        await using var test = await SyncTest.StartAsync(sql, SyncDirection.TwoWay, schema, "Orders");
        await test.InitializeOkAsync();
        for (var i = 0; i < 5; i++)
        {
            await test.AtMemberAsync($"UPDATE dbo.Orders SET Note = N'{i}' WHERE Id = 1;");
        }

        await test.SyncOkAsync();

        // Another database takes the destination's place. The source still has the old one's position, which is further.
        await sql.DropDatabaseAsync(test.Member.Database);
        await sql.ExecAsync($"CREATE DATABASE {TSql.QuoteName(test.Member.Database)};");
        await test.AtMemberAsync("CREATE TABLE dbo.Orders (Id int PRIMARY KEY, Note nvarchar(50) NULL); INSERT dbo.Orders VALUES (1, N'4'), (2, N'b');");
        await test.PrepareMemberAsync(SyncInitialization.AlreadyInSync);
        var version = await sql.Inspector.GetChangeTrackingVersionAsync(sql.Server!, test.Group.SourceDatabase);
        var own = await sql.Inspector.GetChangeTrackingVersionAsync(sql.Server!, test.Member.Database);
        test.Change(m => m with { Initialization = SyncInitialization.AlreadyInSync, StartVersion = version, OwnStartVersion = own });
        await test.AtMemberAsync("UPDATE dbo.Orders SET Note = N'at the member' WHERE Id = 1;");
        await test.AtSourceAsync("UPDATE dbo.Orders SET Note = N'at the source' WHERE Id = 2;");
        await test.InitializeOkAsync();
        await test.AssertSameAsync("Orders", "Id, Note");
        Assert.Equal("at the member", await test.SourceAsync<string>("SELECT Note FROM dbo.Orders WHERE Id = 1"));
        Assert.Equal("at the source", await test.SourceAsync<string>("SELECT Note FROM dbo.Orders WHERE Id = 2"));
    }

    [Fact]
    public async Task The_version_check_is_quick_for_many_tables()
    {
        await using var test = await SyncTest.StartAsync(sql, SyncDirection.OneWay, "CREATE TABLE dbo.Orders (Id int PRIMARY KEY);", "Orders");
        await using var connection = sql.Connections.Create(sql.Server!, test.Group.SourceDatabase);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new SqlCommand(SyncSql.ReadVersions(1500), connection) { CommandTimeout = 15 };
        for (var i = 0; i < 1500; i++)
        {
            command.Parameters.AddWithValue($"@table{i}", "[dbo].[Orders]");
        }

        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        var rows = 0;
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            Assert.Equal(rows++, reader.GetInt32(1));
            Assert.False(reader.IsDBNull(2) || reader.IsDBNull(3) || reader.IsDBNull(4) || reader.IsDBNull(5));
        }

        Assert.Equal(1500, rows);
    }

    [Fact]
    public async Task Stopping_while_the_objects_are_copied_does_not_undo_the_copy()
    {
        await using var test = await SyncTest.StartAsync(sql, SyncDirection.TwoWay,
            """
            CREATE TABLE dbo.Customers (Id int IDENTITY(1, 1) PRIMARY KEY, Name nvarchar(50) NOT NULL);
            CREATE INDEX IX_Name ON dbo.Customers (Name);
            INSERT dbo.Customers (Name) VALUES (N'Ada');
            """, ["Customers"], SyncObjectOptions.Everything);
        await test.AtMemberAsync("CREATE TRIGGER Slow ON DATABASE FOR CREATE_INDEX AS WAITFOR DELAY '00:00:10';");

        using var stop = new CancellationTokenSource();
        var copied = 0;
        var result = await test.Engine.InitializeAsync(test.Group, test.Member, sql.Servers, cancellationToken: stop.Token, copied: () =>
        {
            copied++;
            stop.CancelAfter(1500);
            return Task.CompletedTask;
        });
        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(1, copied);
        Assert.True(result.Objects is null, string.Join("\n", result.Objects?.Failed ?? []));

        await test.AtMemberAsync("DROP TRIGGER Slow ON DATABASE; INSERT dbo.Customers (Name) VALUES (N'Added by a user');");
        var run = await test.SyncOkAsync();
        Assert.Equal(1, run.RowsToSource);
        Assert.True(run.Objects is { Failed.Count: 0 });
        Assert.Equal(1, await test.MemberAsync<int>("SELECT COUNT(*) FROM sys.indexes WHERE name = 'IX_Name'"));

        // Stopping in the middle of a run is not a failure.
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => test.Engine.SyncAsync(test.Group, test.Member, sql.Servers, stop.Token));
    }

    // ---------------------------------------------------------------- Emptied tables

    [Fact]
    public async Task A_table_emptied_with_truncate_is_copied_again()
    {
        await using var test = await SyncTest.StartAsync(sql, SyncDirection.OneWay,
            """
            CREATE TABLE dbo.Lookup (Id int PRIMARY KEY, Value int NOT NULL);
            CREATE TABLE dbo.Other (Id int PRIMARY KEY, Value int NOT NULL);
            INSERT dbo.Lookup VALUES (1, 1), (2, 2), (3, 3);
            INSERT dbo.Other VALUES (1, 1);
            """, "Lookup", "Other");
        await test.InitializeOkAsync();

        // Before anything was changed in the whole database, when it looks like any change to the table's definition.
        await test.AtSourceAsync("CREATE INDEX IX_Value ON dbo.Lookup (Value);");
        var run = await test.SyncOkAsync();
        Assert.Empty(run.TableChanges);
        await test.AtSourceAsync("TRUNCATE TABLE dbo.Lookup;");
        run = await test.SyncOkAsync();
        Assert.Equal(["Copied dbo.Lookup again, because it was emptied with TRUNCATE TABLE at the source"], run.TableChanges);
        Assert.Equal(0, await test.MemberAsync<int>("SELECT COUNT(*) FROM dbo.Lookup"));
        Assert.Empty((await test.SyncOkAsync()).TableChanges);

        await test.AtSourceAsync("INSERT dbo.Lookup VALUES (1, 1), (2, 2);");
        Assert.Equal(2, (await test.SyncOkAsync()).RowsToMember);

        // A nightly reload, with nothing changed since the last run.
        await test.AtSourceAsync("TRUNCATE TABLE dbo.Lookup; INSERT dbo.Lookup VALUES (1, 100);");
        run = await test.SyncOkAsync();
        Assert.Equal(["Copied dbo.Lookup again, because it was emptied with TRUNCATE TABLE at the source"], run.TableChanges);
        await test.AssertSameAsync("Lookup", "Id, Value");
        Assert.Equal(1, await test.MemberAsync<int>("SELECT COUNT(*) FROM dbo.Lookup"));

        // The marks version 0.6 wrote hold less; they stay valid, and the emptied table is still noticed.
        await test.AtMemberAsync("UPDATE replicator.sync_state SET tracking = (SELECT STRING_AGG(LEFT(value, CHARINDEX(':', value + ':') - 1), ',') FROM STRING_SPLIT(tracking, ','));");
        Assert.Empty((await test.SyncOkAsync()).TableChanges);
        Assert.Equal(1, await test.MemberAsync<int>("SELECT COUNT(*) FROM replicator.sync_state WHERE tracking LIKE '%:%'"));
        await test.AtSourceAsync("UPDATE dbo.Other SET Value = 2; TRUNCATE TABLE dbo.Lookup;");
        Assert.Single((await test.SyncOkAsync()).TableChanges);
        Assert.Equal(0, await test.MemberAsync<int>("SELECT COUNT(*) FROM dbo.Lookup"));
    }

    [Fact]
    public async Task A_table_emptied_with_truncate_in_a_two_way_group_needs_a_new_copy()
    {
        await using var test = await SyncTest.StartAsync(sql, SyncDirection.TwoWay,
            "CREATE TABLE dbo.Lookup (Id int PRIMARY KEY, Value int NOT NULL); INSERT dbo.Lookup VALUES (1, 1), (2, 2);", "Lookup");
        await test.InitializeOkAsync();

        // Before anything was changed at the source.
        await test.AtSourceAsync("CREATE INDEX IX_Value ON dbo.Lookup (Value);");
        await test.SyncOkAsync();
        await test.AtMemberAsync("INSERT dbo.Lookup VALUES (3, 3);");
        await test.AtSourceAsync("TRUNCATE TABLE dbo.Lookup;");
        var emptied = await test.SyncAsync();
        Assert.True(emptied.NeedsReinitialization);
        Assert.Contains("was emptied with TRUNCATE TABLE at the source", emptied.Error);
        await test.InitializeOkAsync();
        await test.AtSourceAsync("INSERT dbo.Lookup VALUES (1, 1), (2, 2);");
        await test.SyncOkAsync();
        await test.AtSourceAsync("UPDATE dbo.Lookup SET Value = 3 WHERE Id = 1;");
        await test.SyncOkAsync();

        await test.AtMemberAsync("TRUNCATE TABLE dbo.Lookup;");
        var refused = await test.SyncAsync();
        Assert.True(refused.NeedsReinitialization);
        Assert.Contains("was emptied with TRUNCATE TABLE", refused.Error);
        await test.InitializeOkAsync();
        await test.AssertSameAsync("Lookup", "Id, Value");
        await test.SyncOkAsync();
    }

    // ---------------------------------------------------------------- Column changes that take another try

    [Theory]
    [InlineData(SyncDirection.OneWay)]
    [InlineData(SyncDirection.TwoWay)]
    public async Task Columns_are_filled_in_after_a_run_that_failed(SyncDirection direction)
    {
        await using var test = await SyncTest.StartAsync(sql, direction,
            """
            CREATE TABLE dbo.Orders (Id int PRIMARY KEY, Amount int NOT NULL, Notes text NULL, Extra varchar(20) NULL, Price money NULL, Code int NULL);
            INSERT dbo.Orders VALUES (1, 10, 'first', 'x1', 1.5, 7), (2, 20, 'second', 'x2', 2.5, 8);
            """, "Orders");
        await test.InitializeOkAsync();

        await test.AtSourceAsync(
            """
            ALTER TABLE dbo.Orders ALTER COLUMN Notes varchar(max) NULL;
            ALTER TABLE dbo.Orders ALTER COLUMN Extra ADD SPARSE;
            EXEC sp_rename 'dbo.Orders.Price', 'OldPrice', 'COLUMN';
            ALTER TABLE dbo.Orders ADD Price money NULL, Tier int NULL;
            ALTER TABLE dbo.Orders DROP COLUMN Code;
            ALTER TABLE dbo.Orders ADD Code varchar(10) NULL;
            """);
        await test.AtSourceAsync("UPDATE dbo.Orders SET Tier = Id, Code = 'c' WHERE Id = 1; UPDATE dbo.Orders SET Tier = 5; ALTER TABLE dbo.Orders ALTER COLUMN Tier int NOT NULL;");
        await test.AtMemberAsync("CREATE TRIGGER dbo.Refuse ON dbo.Orders AFTER UPDATE AS THROW 50000, 'Not now', 1;");
        Assert.Contains("Not now", (await test.SyncAsync()).Error);
        Assert.Contains("Not now", (await test.SyncAsync()).Error);
        await test.AtMemberAsync("DROP TRIGGER dbo.Refuse;");

        var run = await test.SyncOkAsync();
        Assert.Contains("Filled in column Notes of dbo.Orders from the source", run.TableChanges);
        await test.AssertSameAsync("Orders", "Id, Amount, CONVERT(varchar(max), Notes) AS Notes, Extra, OldPrice, Price, Code, Tier");
        Assert.Equal(2, await test.MemberAsync<int>("SELECT COUNT(*) FROM dbo.Orders WHERE Price IS NULL AND OldPrice > 1"));
        Assert.False(await test.MemberAsync<bool>("SELECT is_nullable FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Orders') AND name = 'Tier'"));
        Assert.Empty((await test.SyncOkAsync()).TableChanges);
    }

    [Theory]
    [InlineData(SyncDirection.OneWay)]
    [InlineData(SyncDirection.TwoWay)]
    public async Task A_column_narrowed_after_its_rows_were_cleaned_up_follows(SyncDirection direction)
    {
        await using var test = await SyncTest.StartAsync(sql, direction,
            """
            CREATE TABLE dbo.Customers (Id int PRIMARY KEY, Phone nvarchar(50) NULL, Score varchar(10) NULL, City nvarchar(50) NULL);
            CREATE UNIQUE INDEX UQ_Phone ON dbo.Customers (Phone);
            CREATE INDEX IX_City ON dbo.Customers (City);
            INSERT dbo.Customers VALUES (1, N'0123456789 0123456789 ext', 'n/a', NULL), (2, N'555', '5', N'London');
            """, ["Customers"], SyncObjectOptions.Everything);
        await test.InitializeOkAsync();

        await test.AtSourceAsync(
            """
            UPDATE dbo.Customers SET Phone = LEFT(Phone, 20), Score = '0', City = N'' WHERE Id = 1;
            DROP INDEX UQ_Phone ON dbo.Customers;
            DROP INDEX IX_City ON dbo.Customers;
            ALTER TABLE dbo.Customers ALTER COLUMN Phone nvarchar(20) NULL;
            ALTER TABLE dbo.Customers ALTER COLUMN Score int NULL;
            ALTER TABLE dbo.Customers ALTER COLUMN City nvarchar(50) NOT NULL;
            CREATE UNIQUE INDEX UQ_Phone ON dbo.Customers (Phone);
            CREATE INDEX IX_City ON dbo.Customers (City);
            """);
        await test.SyncOkAsync(); // Brings the rows.
        await test.SyncOkAsync(); // Changes the columns.
        await test.AssertSameAsync("Customers", "Id, Phone, Score, City");
        Assert.Equal("int", await test.MemberAsync<string>("SELECT TYPE_NAME(system_type_id) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Customers') AND name = 'Score'"));
        Assert.Equal(40, await test.MemberAsync<int>("SELECT CONVERT(int, max_length) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Customers') AND name = 'Phone'"));
        Assert.False(await test.MemberAsync<bool>("SELECT is_nullable FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Customers') AND name = 'City'"));
        Assert.Equal(2, await test.MemberAsync<int>("SELECT COUNT(*) FROM sys.indexes WHERE name IN ('UQ_Phone', 'IX_City')"));
        Assert.Empty((await test.SyncOkAsync()).TableChanges);

        // Rows of the destination's own that will never fit: it says so, and goes on once they're changed.
        await test.AtMemberAsync(direction == SyncDirection.TwoWay ? "ALTER TABLE dbo.Customers DISABLE CHANGE_TRACKING;" : "SELECT 1;");
        if (direction == SyncDirection.OneWay)
        {
            await test.AtMemberAsync("UPDATE dbo.Customers SET City = N'far too long' WHERE Id = 2;");
            await test.AtSourceAsync("UPDATE dbo.Customers SET City = N'Lon' WHERE Id = 2; DROP INDEX IX_City ON dbo.Customers;");
            await test.SyncOkAsync();
            await test.AtMemberAsync("UPDATE dbo.Customers SET City = N'far too long' WHERE Id = 2;");
            await test.AtSourceAsync("ALTER TABLE dbo.Customers ALTER COLUMN City nvarchar(5) NOT NULL;");
            var refused = await test.SyncAsync();
            Assert.False(refused.Succeeded);
            Assert.False(refused.NeedsReinitialization);
            Assert.Contains("couldn't follow the column changes at the source (Changed column City", refused.Error);
            await test.AtMemberAsync("UPDATE dbo.Customers SET City = N'Lon' WHERE Id = 2;");
            await test.SyncOkAsync();
            Assert.Equal(10, await test.MemberAsync<int>("SELECT CONVERT(int, max_length) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Customers') AND name = 'City'"));
        }
    }

    [Fact]
    public async Task A_member_change_does_not_keep_a_narrowed_column_from_following()
    {
        await using var test = await SyncTest.StartAsync(sql, SyncDirection.TwoWay,
            "CREATE TABLE dbo.Customers (Id int PRIMARY KEY, Phone nvarchar(50) NULL, Name nvarchar(50) NULL); INSERT dbo.Customers VALUES (1, N'0123456789 0123456789 ext', N'Ada'), (2, N'555', N'Linus');",
            "Customers");
        await test.InitializeOkAsync();
        await test.AtSourceAsync("UPDATE dbo.Customers SET Phone = LEFT(Phone, 10) WHERE Id = 1; ALTER TABLE dbo.Customers ALTER COLUMN Phone nvarchar(10) NULL;");
        await test.AtMemberAsync("UPDATE dbo.Customers SET Name = N'Ada L' WHERE Id = 1;");

        // The member's row still has the long number; the source's change of the row wins.
        var run = await test.SyncOkAsync();
        Assert.Equal(1, run.Conflicts);
        Assert.Contains(run.TableChanges, c => c.Contains("couldn't follow the column changes at the source", StringComparison.Ordinal));
        await test.SyncOkAsync();
        await test.AssertSameAsync("Customers", "Id, Phone, Name");
        Assert.Equal(20, await test.MemberAsync<int>("SELECT CONVERT(int, max_length) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Customers') AND name = 'Phone'"));

        // A value only the member has, and that the source has no room for, has to be corrected there.
        await test.AtMemberAsync("UPDATE dbo.Customers SET Phone = N'0123456789', Name = N'0123456789' WHERE Id = 2;");
        await test.AtSourceAsync("ALTER TABLE dbo.Customers ALTER COLUMN Name nvarchar(6) NULL;");
        var failed = await test.SyncAsync();
        Assert.False(failed.NeedsReinitialization);
        Assert.Contains("Name", failed.Error);
        await test.AtMemberAsync("UPDATE dbo.Customers SET Name = N'Linus' WHERE Id = 2;");
        await test.SyncOkAsync();
        await test.AssertSameAsync("Customers", "Id, Phone, Name");
    }

    [Fact]
    public async Task A_table_put_back_after_it_changed_says_to_recreate_the_tables()
    {
        await using var test = await SyncTest.StartAsync(sql, SyncDirection.OneWay,
            """
            CREATE TABLE dbo.A (Id int PRIMARY KEY, Value int NOT NULL); INSERT dbo.A VALUES (1, 1);
            CREATE TABLE dbo.B (Id int PRIMARY KEY, Name nvarchar(5) NOT NULL); INSERT dbo.B VALUES (1, N'short');
            """, "A", "B");
        await test.InitializeOkAsync();
        var both = test.Group.Tables;
        test.ChangeTables([both[0]]);
        await test.SyncOkAsync();
        await test.AtSourceAsync("ALTER TABLE dbo.B ALTER COLUMN Name nvarchar(50) NOT NULL;");
        await test.AtSourceAsync("INSERT dbo.B VALUES (2, N'much longer');");
        test.ChangeTables(both);
        var failed = await test.SyncAsync();
        Assert.Contains("copy the data again with the tables recreated", failed.Error);
        var copied = await test.Engine.InitializeAsync(test.Group, test.Member, sql.Servers, recreateTables: true);
        Assert.True(copied.Succeeded, copied.Error);
        await test.AssertSameAsync("B", "Id, Name");
    }

    [Fact]
    public async Task Columns_follow_with_the_functions_and_views_around_them()
    {
        await using var test = await SyncTest.StartAsync(sql, SyncDirection.OneWay,
            """
            CREATE TABLE dbo.Orders (Id int PRIMARY KEY, Total AS (Qty * Price), Qty int NOT NULL, Price int NOT NULL, Amount decimal(10, 2) NOT NULL);
            INSERT dbo.Orders (Id, Qty, Price, Amount) VALUES (1, 2, 3, 6.00);
            GO
            CREATE FUNCTION dbo.OrderTotal (@id int) RETURNS decimal(12, 2) WITH SCHEMABINDING AS BEGIN RETURN (SELECT Amount FROM dbo.Orders WHERE Id = @id); END;
            GO
            CREATE VIEW dbo.Big WITH SCHEMABINDING AS SELECT Id, dbo.OrderTotal(Id) AS T FROM dbo.Orders WHERE Amount > 1;
            """, ["Orders"], SyncObjectOptions.Everything);
        await test.InitializeOkAsync();
        Assert.Equal(1, await test.MemberAsync<int>("SELECT COUNT(*) FROM dbo.Big"));

        // A column under a function that a view is bound to; a dropped column under a computed one; a new function under two new columns.
        await test.AtSourceAsync("DROP VIEW dbo.Big; DROP FUNCTION dbo.OrderTotal;");
        await test.AtSourceAsync(
            """
            ALTER TABLE dbo.Orders ALTER COLUMN Amount decimal(12, 2) NOT NULL;
            ALTER TABLE dbo.Orders DROP COLUMN Total;
            EXEC sp_rename 'dbo.Orders.Price', 'Gone', 'COLUMN';
            ALTER TABLE dbo.Orders DROP COLUMN Gone;
            ALTER TABLE dbo.Orders ADD UnitPrice int NOT NULL DEFAULT 4;
            """);
        await test.AtSourceAsync("CREATE FUNCTION dbo.NetPrice (@price int) RETURNS int WITH SCHEMABINDING AS BEGIN RETURN @price - 1; END;");
        await test.AtSourceAsync("ALTER TABLE dbo.Orders ADD Total AS (Qty * UnitPrice), Net AS (dbo.NetPrice(UnitPrice)), Low int NOT NULL DEFAULT (dbo.NetPrice(5));");
        await test.AtSourceAsync("CREATE FUNCTION dbo.OrderTotal (@id int) RETURNS decimal(12, 2) WITH SCHEMABINDING AS BEGIN RETURN (SELECT Amount FROM dbo.Orders WHERE Id = @id); END;");
        await test.AtSourceAsync("CREATE VIEW dbo.Big WITH SCHEMABINDING AS SELECT Id, dbo.OrderTotal(Id) AS T FROM dbo.Orders WHERE Amount > 1;");

        var run = await test.SyncOkAsync();
        Assert.True(run.Objects is { Failed.Count: 0 }, string.Join("\n", run.Objects?.Failed ?? []));
        await test.AssertSameAsync("Orders", "Id, Qty, UnitPrice, Amount, Total, Net, Low");
        Assert.Equal(1, await test.MemberAsync<int>("SELECT COUNT(*) FROM dbo.Big"));
        Assert.Empty((await test.SyncOkAsync()).TableChanges);
    }

    [Fact]
    public async Task A_column_change_that_fails_for_now_is_tried_again()
    {
        await using var test = await SyncTest.StartAsync(sql, SyncDirection.OneWay,
            "CREATE TABLE dbo.Customers (Id int PRIMARY KEY, Name nvarchar(50) NOT NULL); INSERT dbo.Customers VALUES (1, N'Ada');", "Customers");
        await test.InitializeOkAsync();
        await test.AtSourceAsync("UPDATE dbo.Customers SET Name = N'Ada L.';");
        await test.SyncOkAsync();
        await test.AtSourceAsync("ALTER TABLE dbo.Customers ALTER COLUMN Name nvarchar(80) NOT NULL; INSERT dbo.Customers VALUES (2, N'Linus');");
        await test.AtMemberAsync("CREATE TRIGGER NoChanges ON DATABASE FOR ALTER_TABLE AS THROW 50000, 'Maintenance', 1;");
        var failed = await test.SyncAsync();
        Assert.False(failed.Succeeded);
        Assert.False(failed.NeedsReinitialization, failed.Error);
        Assert.Contains("Maintenance", failed.Error);
        await test.AtMemberAsync("DROP TRIGGER NoChanges ON DATABASE;");
        Assert.Single((await test.SyncOkAsync()).TableChanges);
        await test.AssertSameAsync("Customers", "Id, Name");
    }

    [Fact]
    public async Task A_missing_table_whose_new_copy_failed_is_copied_by_the_next_run()
    {
        await using var test = await SyncTest.StartAsync(sql, SyncDirection.OneWay,
            """
            CREATE TABLE dbo.A (Id int PRIMARY KEY, Value int NOT NULL); INSERT dbo.A VALUES (1, 1), (2, 2);
            CREATE TABLE dbo.B (Id int PRIMARY KEY, Value int NOT NULL); INSERT dbo.B VALUES (1, 1);
            """, "A", "B");
        await test.InitializeOkAsync();
        await test.AtMemberAsync("DROP TABLE dbo.A;");
        await test.AtMemberAsync("CREATE TRIGGER dbo.Refuse ON dbo.B AFTER UPDATE AS THROW 50000, 'Not now', 1;");
        await test.AtSourceAsync("UPDATE dbo.B SET Value = 2;");
        Assert.Contains("Not now", (await test.SyncAsync()).Error);
        await test.AtMemberAsync("DROP TRIGGER dbo.Refuse;");
        await test.SyncOkAsync();
        await test.AssertSameAsync("A", "Id, Value");
        await test.AssertSameAsync("B", "Id, Value");
    }

    private sealed class ImmediateProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    /// <summary>A source, one member and a group between them, in databases of their own that go away with the test.</summary>
    private sealed class SyncTest(SqlServerFixture sql, SyncDirection direction, IReadOnlyList<ArticleSelection> tables) : IAsyncDisposable
    {
        private readonly string _source = $"ReplTest_Rec_{Guid.NewGuid().ToString("N")[..6]}";
        private string Destination => $"{_source}_M";

        public SyncEngine Engine { get; } = new(sql.Connections);
        public SyncGroup Group { get; private set; } = null!;
        public SyncMember Member => Group.Members[0];

        public static Task<SyncTest> StartAsync(SqlServerFixture sql, SyncDirection direction, string schema, params string[] tables) =>
            StartAsync(sql, direction, schema, tables, objects: null);

        public static async Task<SyncTest> StartAsync(
            SqlServerFixture sql, SyncDirection direction, string schema, string[] tables, SyncObjectOptions? objects = null, bool prepareMember = true)
        {
            sql.RequireServer();
            var test = new SyncTest(sql, direction, tables.Select(t => new ArticleSelection("dbo", t)).ToList());
            try
            {
                await sql.ExecAsync($"CREATE DATABASE {TSql.QuoteName(test._source)};");
                await sql.ExecAsync($"CREATE DATABASE {TSql.QuoteName(test.Destination)};");
                foreach (var batch in schema.ReplaceLineEndings("\n").Split("\nGO\n"))
                {
                    await test.AtSourceAsync(batch);
                }

                await sql.RunAsync(new ReplicationScript("Prepare source", SyncScriptBuilder.PrepareSource(new SyncSourceRequest
                {
                    Server = sql.Target,
                    Database = test._source,
                    Tables = test.Tables,
                    Direction = direction,
                    RetentionDays = 2,
                })));
                if (prepareMember)
                {
                    await test.PrepareMemberAsync(SyncInitialization.CopyData);
                }

                test.Group = new SyncGroup
                {
                    Name = "Recovery test",
                    Direction = direction,
                    SourceServerId = sql.Server!.Id,
                    SourceDatabase = test._source,
                    Tables = test.Tables,
                    Members = [new SyncMember { ServerId = sql.Server.Id, Database = test.Destination }],
                    Objects = objects,
                };
                return test;
            }
            catch
            {
                await test.DisposeAsync();
                throw;
            }
        }

        private IReadOnlyList<ArticleSelection> Tables => tables;

        public async Task PrepareMemberAsync(SyncInitialization initialization)
        {
            await using var connection = sql.Connections.Create(sql.Server!, _source);
            await connection.OpenAsync();
            var schemas = await SyncSchemaReader.ReadAsync(connection, tables.Select(t => (t.Schema, t.Table)).ToList());
            await sql.RunAsync(new ReplicationScript("Prepare destination", SyncScriptBuilder.PrepareDestination(new SyncDestinationRequest
            {
                Server = sql.Target,
                Database = Destination,
                Direction = direction,
                Initialization = initialization,
                Tables = tables.Select(t => new SyncDestinationTable(schemas.Single(s => t.IsSameTable(s.Schema, s.Name)), t)).ToList(),
            })));
        }

        public void Change(Func<SyncMember, SyncMember> change) => Group = Group with { Members = [change(Member)] };

        public void ChangeTables(IReadOnlyList<ArticleSelection> to) => Group = Group with { Tables = to };

        public Task<SyncRunResult> InitializeAsync() => Engine.InitializeAsync(Group, Member, sql.Servers);

        public Task<SyncRunResult> SyncAsync() => Engine.SyncAsync(Group, Member, sql.Servers);

        public async Task<SyncRunResult> InitializeOkAsync()
        {
            var run = await InitializeAsync();
            Assert.True(run.Succeeded, run.Error);
            Assert.True(run.Objects is null || run.Objects.Failed.Count == 0, string.Join("\n", run.Objects?.Failed ?? []));
            return run;
        }

        public async Task<SyncRunResult> SyncOkAsync()
        {
            var run = await SyncAsync();
            Assert.True(run.Succeeded, run.Error);
            return run;
        }

        public async Task AtSourceAsync(string statements, bool ignoreErrors = false)
        {
            try
            {
                await sql.ExecAsync(statements, _source);
            }
            catch (SqlException) when (ignoreErrors)
            {
            }
        }

        public Task AtMemberAsync(string statements) => sql.ExecAsync(statements, Destination);

        public Task AtSourceAsync(string statements) => AtSourceAsync(statements, ignoreErrors: false);

        public Task<T?> SourceAsync<T>(string query) => sql.ScalarAsync<T>(query, _source);

        public Task<T?> MemberAsync<T>(string query) => sql.ScalarAsync<T>(query, Destination);

        public async Task AssertSameAsync(string table, string columns)
        {
            foreach (var (from, to) in new[] { (_source, Destination), (Destination, _source) })
            {
                var rows = await sql.ScalarAsync<string>(
                    $"SELECT (SELECT * FROM (SELECT {columns} FROM {TSql.QuoteName(from)}.dbo.{TSql.QuoteName(table)} EXCEPT SELECT {columns} FROM {TSql.QuoteName(to)}.dbo.{TSql.QuoteName(table)}) AS different FOR JSON PATH)");
                Assert.True(rows is null, $"{table}: rows in {from} that aren't in {to}: {rows}");
            }
        }

        public async ValueTask DisposeAsync()
        {
            await sql.DropDatabaseAsync(Destination);
            await sql.DropDatabaseAsync(_source);
        }
    }
}
