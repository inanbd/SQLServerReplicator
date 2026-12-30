using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.SqlServer;
using SqlServerReplicator.Sync;

namespace SqlServerReplicator.Tests.Integration;

/// <summary>
/// Two-way sync between a source and its members. The first member is on the second test server
/// when there is one, so changes also cross servers (and, on the test machines, time zones).
/// </summary>
[Collection(SqlServerFixture.Collection)]
public sealed class TwoWaySyncIntegrationTests(SqlServerFixture sql)
{
    private const int MemberOneStart = int.MaxValue - 100_000_000 + 1;
    private const int MemberTwoStart = int.MaxValue - 200_000_000 + 1;

    private const string SourceSchema =
        """
        CREATE TABLE dbo.Customers (Id int IDENTITY(1, 1) PRIMARY KEY, Name nvarchar(100) NOT NULL, City nvarchar(50) NULL);
        CREATE TABLE dbo.Orders (Id bigint IDENTITY(1, 1) PRIMARY KEY, CustomerId int NOT NULL REFERENCES dbo.Customers (Id), Amount decimal(10, 2) NOT NULL);
        CREATE TABLE dbo.Tags (Code varchar(10) PRIMARY KEY, Label nvarchar(50) NULL, Spot geography NULL);

        INSERT dbo.Customers (Name, City) VALUES (N'Ada', N'London'), (N'Linus', N'Helsinki');
        INSERT dbo.Orders (CustomerId, Amount) VALUES (1, 10), (2, 20);
        INSERT dbo.Tags VALUES ('A', N'alpha', NULL), ('B', N'beta', geography::Point(1, 2, 4326)), ('C', N'gamma', NULL);
        """;

    private static readonly IReadOnlyList<ArticleSelection> Tables =
    [
        new("dbo", "Orders") { HasIdentity = true }, // Listed before its parent: the engine orders them.
        new("dbo", "Customers") { HasIdentity = true },
        new("dbo", "Tags"),
    ];

    private static readonly string[] Contents =
    [
        "SELECT Id, Name, City FROM dbo.Customers",
        "SELECT Id, CustomerId, Amount FROM dbo.Orders",
        "SELECT Code, Label, Spot.STAsText() AS Spot FROM dbo.Tags",
    ];

    [Fact]
    public async Task Changes_travel_both_ways_and_never_come_back()
    {
        await using var test = await TwoWayTest.StartAsync(sql, SyncConflictPolicy.SourceWins, memberCount: 1);
        var member = test.Members[0];
        var engine = test.Engine;

        var first = await engine.InitializeAsync(test.Group, member, sql.Servers);
        Assert.True(first.Succeeded, first.Error);
        Assert.Equal(2 + 2 + 3, first.RowsToMember);
        await test.AssertSameAsync(member);

        await test.AtMemberAsync(member,
            """
            INSERT dbo.Customers (Name, City) VALUES (N'Grace', N'Arlington');
            INSERT dbo.Orders (CustomerId, Amount) SELECT Id, 5 FROM dbo.Customers WHERE Name = N'Grace';
            UPDATE dbo.Orders SET Amount = 11 WHERE Id = 1;
            DELETE dbo.Tags WHERE Code = 'C';
            """);
        await test.AtSourceAsync(
            """
            INSERT dbo.Customers (Name, City) VALUES (N'Barbara', NULL);
            UPDATE dbo.Tags SET Label = N'BETA', Spot = geography::Point(3, 4, 4326) WHERE Code = 'B';
            """);

        var run = await engine.SyncAsync(test.Group, member, sql.Servers);
        Assert.True(run.Succeeded, run.Error);
        Assert.Equal(4, run.RowsToSource);
        Assert.Equal(2, run.RowsToMember);
        Assert.Equal(0, run.Conflicts);
        await test.AssertSameAsync(member);

        // Rows inserted at the member got values from its own range, so they never collide with the source's.
        Assert.Equal(MemberOneStart, await test.SourceScalarAsync<int>("SELECT Id FROM dbo.Customers WHERE Name = N'Grace'"));
        Assert.Equal(3, await test.MemberScalarAsync<int>(member, "SELECT Id FROM dbo.Customers WHERE Name = N'Barbara'"));

        // Nothing echoes: what each side received isn't sent back.
        var idle = await engine.SyncAsync(test.Group, member, sql.Servers);
        Assert.True(idle.Succeeded, idle.Error);
        Assert.Equal((0, 0), (idle.RowsToMember, idle.RowsToSource));

        // Values copied in from the other side don't move either side's identity counter.
        Assert.Equal(4, await test.SourceScalarAsync<int>("INSERT dbo.Customers (Name) VALUES (N'Ken'); SELECT CAST(SCOPE_IDENTITY() AS int);"));
        Assert.Equal(MemberOneStart + 1, await test.MemberScalarAsync<int>(member, "INSERT dbo.Customers (Name) VALUES (N'Dennis'); SELECT CAST(SCOPE_IDENTITY() AS int);"));
        var again = await engine.SyncAsync(test.Group, member, sql.Servers);
        Assert.True(again.Succeeded, again.Error);
        Assert.Equal((1, 1), (again.RowsToMember, again.RowsToSource));
        await test.AssertSameAsync(member);
    }

    [Fact]
    public async Task A_two_way_group_moved_to_another_agent_keeps_changes_from_both_sides()
    {
        await using var test = await TwoWayTest.StartAsync(sql, SyncConflictPolicy.SourceWins, memberCount: 1);
        var member = test.Members[0];
        Assert.True((await test.Engine.InitializeAsync(test.Group, member, sql.Servers)).Succeeded);

        await test.AtSourceAsync("INSERT dbo.Customers (Name, City) VALUES (N'Moved at source', NULL);");
        await test.AtMemberAsync(member, "INSERT dbo.Customers (Name, City) VALUES (N'Moved at member', NULL);");
        var moved = member with { Initialization = SyncInitialization.Resume };
        var group = test.Group with { Members = [moved] };
        var engine = new SyncEngine(sql.Connections);
        var resumed = await engine.InitializeAsync(group, moved, sql.Servers);
        Assert.True(resumed.Succeeded, resumed.Error);

        var run = await engine.SyncAsync(group, moved, sql.Servers);
        Assert.True(run.Succeeded, run.Error);
        Assert.Equal((1, 1), (run.RowsToMember, run.RowsToSource));
        await test.AssertSameAsync(member);
    }

    [Fact]
    public async Task Rows_changed_on_both_sides_are_settled_by_the_policy_and_logged()
    {
        await using var test = await TwoWayTest.StartAsync(sql, SyncConflictPolicy.SourceWins, memberCount: 1);
        var member = test.Members[0];
        var engine = test.Engine;
        Assert.True((await engine.InitializeAsync(test.Group, member, sql.Servers)).Succeeded);

        async Task<SyncRunResult> BothChangeAsync(string atSource, string atMember, bool memberFirst = false)
        {
            if (memberFirst)
            {
                await test.AtMemberAsync(member, atMember);
                await Task.Delay(50);
                await test.AtSourceAsync(atSource);
            }
            else
            {
                await test.AtSourceAsync(atSource);
                await Task.Delay(50);
                await test.AtMemberAsync(member, atMember);
            }

            var result = await engine.SyncAsync(test.Group, member, sql.Servers);
            Assert.True(result.Succeeded, result.Error);
            await test.AssertSameAsync(member);
            return result;
        }

        Task<string?> LabelAsync(string code) => test.SourceScalarAsync<string>($"SELECT Label FROM dbo.Tags WHERE Code = '{code}'");

        // The source wins.
        var run = await BothChangeAsync("UPDATE dbo.Tags SET Label = N'source' WHERE Code = 'A';", "UPDATE dbo.Tags SET Label = N'member' WHERE Code = 'A';");
        Assert.Equal(1, run.Conflicts);
        Assert.Equal("source", await LabelAsync("A"));

        // The destination wins.
        test.Group = test.Group with { ConflictPolicy = SyncConflictPolicy.DestinationWins };
        run = await BothChangeAsync("UPDATE dbo.Tags SET Label = N'source 2' WHERE Code = 'A';", "UPDATE dbo.Tags SET Label = N'member 2' WHERE Code = 'A';");
        Assert.Equal(1, run.Conflicts);
        Assert.Equal("member 2", await LabelAsync("A"));

        // The later change wins, whichever side made it.
        test.Group = test.Group with { ConflictPolicy = SyncConflictPolicy.LatestChangeWins };
        await BothChangeAsync("UPDATE dbo.Tags SET Label = N'source 3' WHERE Code = 'A';", "UPDATE dbo.Tags SET Label = N'member 3' WHERE Code = 'A';", memberFirst: true);
        Assert.Equal("source 3", await LabelAsync("A"));
        await BothChangeAsync("UPDATE dbo.Tags SET Label = N'source 4' WHERE Code = 'A';", "UPDATE dbo.Tags SET Label = N'member 4' WHERE Code = 'A';");
        Assert.Equal("member 4", await LabelAsync("A"));

        // A delete against an update: whichever wins decides whether the row stays.
        test.Group = test.Group with { ConflictPolicy = SyncConflictPolicy.SourceWins };
        run = await BothChangeAsync(
            "DELETE dbo.Tags WHERE Code = 'B'; UPDATE dbo.Tags SET Label = N'kept' WHERE Code = 'C';",
            "UPDATE dbo.Tags SET Label = N'lost' WHERE Code = 'B'; DELETE dbo.Tags WHERE Code = 'C';");
        Assert.Equal(2, run.Conflicts);
        Assert.Null(await test.SourceScalarAsync<string>("SELECT Code FROM dbo.Tags WHERE Code = 'B'"));
        Assert.Equal("kept", await LabelAsync("C"));

        // Both sides deleting the same row isn't a conflict.
        run = await BothChangeAsync("DELETE dbo.Tags WHERE Code = 'C';", "DELETE dbo.Tags WHERE Code = 'C';");
        Assert.Equal(0, run.Conflicts);

        // Every losing change is kept in the log at the source.
        var log = await test.SourceRowsAsync(
            "SELECT winner, losing_operation, ISNULL(losing_values, N'-') FROM replicator.sync_conflicts WHERE table_name = N'dbo.Tags' ORDER BY id");
        Assert.Equal(
            [
                "S|U|{\"Code\":\"A\",\"Label\":\"member\",\"Spot\":null}",
                "M|U|{\"Code\":\"A\",\"Label\":\"source 2\",\"Spot\":null}",
                "S|U|{\"Code\":\"A\",\"Label\":\"member 3\",\"Spot\":null}",
                "M|U|{\"Code\":\"A\",\"Label\":\"source 4\",\"Spot\":null}",
                "S|U|{\"Code\":\"B\",\"Label\":\"lost\",\"Spot\":\"5hAAAAEMAAAAAAAA8D8AAAAAAAAAQA==\"}",
                "S|D|-",
            ],
            log);
        Assert.Equal("{\"Code\":\"C\"}", await test.SourceScalarAsync<string>("SELECT TOP (1) row_key FROM replicator.sync_conflicts ORDER BY id DESC"));

        // The app reads the log newest first, and the user can dismiss entries.
        var reader = new SyncConflictReader(sql.Connections);
        var conflicts = await reader.ReadAsync(sql.Server!, test.Source, test.Group.Id);
        Assert.Equal(6, conflicts.Count);
        Assert.True(conflicts[0] is { SourceWon: true, LosingDelete: true, LosingValues: null, Table: "dbo.Tags", RowKey: "{\"Code\":\"C\"}" });
        Assert.True(conflicts[2] is { SourceWon: false, LosingDelete: false });
        Assert.Equal(member.Id, conflicts[2].MemberId);
        Assert.Equal(DateTimeKind.Utc, conflicts[2].DetectedUtc.Kind);
        Assert.Empty(await reader.ReadAsync(sql.Server!, test.Source, Guid.NewGuid()));
        Assert.Equal(1, await reader.DismissAsync(sql.Server!, test.Source, test.Group.Id, [conflicts[0].Id]));
        Assert.Equal(0, await reader.DismissAsync(sql.Server!, test.Source, Guid.NewGuid(), null));
        Assert.Equal(5, await reader.DismissAsync(sql.Server!, test.Source, test.Group.Id, null));
        Assert.Empty(await reader.ReadAsync(sql.Server!, test.Source, test.Group.Id));

        // The same key inserted in two places with different data: one row survives everywhere (here the source's),
        // and the other insert is kept in the log with its values.
        run = await BothChangeAsync("INSERT dbo.Tags (Code, Label) VALUES ('N', N'source new');", "INSERT dbo.Tags (Code, Label) VALUES ('N', N'member new');");
        Assert.Equal(1, run.Conflicts);
        Assert.Equal("source new", await LabelAsync("N"));
        var lost = Assert.Single(await reader.ReadAsync(sql.Server!, test.Source, test.Group.Id));
        Assert.True(lost.SourceWon);
        Assert.Contains("member new", lost.LosingValues);
    }

    [Fact]
    public async Task The_latest_change_wins_by_when_it_was_made_not_by_when_it_was_synced()
    {
        await using var test = await TwoWayTest.StartAsync(sql, SyncConflictPolicy.LatestChangeWins, memberCount: 2);
        var (one, two) = (test.Members[0], test.Members[1]);
        var engine = test.Engine;
        async Task<SyncRunResult> SyncAsync(SyncMember member)
        {
            var run = await engine.SyncAsync(test.Group, member, sql.Servers);
            Assert.True(run.Succeeded, run.Error);
            return run;
        }

        Assert.True((await engine.InitializeAsync(test.Group, one, sql.Servers)).Succeeded);
        Assert.True((await engine.InitializeAsync(test.Group, two, sql.Servers)).Succeeded);

        // One changes the rows before two does, but its changes only reach the source after that.
        await test.AtMemberAsync(one, "UPDATE dbo.Orders SET Amount = 900 WHERE Id = 1; UPDATE dbo.Tags SET Label = N'first' WHERE Code = 'A'; DELETE dbo.Tags WHERE Code = 'C';");
        await Task.Delay(100);
        await test.AtMemberAsync(two, "UPDATE dbo.Orders SET Amount = 1100 WHERE Id = 1; UPDATE dbo.Tags SET Label = N'kept' WHERE Code = 'C';");
        Assert.Equal(0, (await SyncAsync(one)).Conflicts);
        var run = await SyncAsync(two);
        Assert.Equal(2, run.Conflicts);
        Assert.Equal(1100m, await test.SourceScalarAsync<decimal>("SELECT Amount FROM dbo.Orders WHERE Id = 1"));
        Assert.Equal("kept", await test.SourceScalarAsync<string>("SELECT Label FROM dbo.Tags WHERE Code = 'C'"));
        await test.AssertSameAsync(two);
        await SyncAsync(one);
        await test.AssertSameAsync(one);

        // A change at the source after one from a member counts from when it was made there.
        await test.AtMemberAsync(one, "UPDATE dbo.Tags SET Label = N'from one' WHERE Code = 'A';");
        await SyncAsync(one);
        await test.AtMemberAsync(two, "UPDATE dbo.Tags SET Label = N'from two' WHERE Code = 'A';");
        await Task.Delay(100);
        await test.AtSourceAsync("UPDATE dbo.Tags SET Label = N'from the source' WHERE Code = 'A';");
        Assert.Equal(1, (await SyncAsync(two)).Conflicts);
        Assert.Equal("from the source", await test.SourceScalarAsync<string>("SELECT Label FROM dbo.Tags WHERE Code = 'A'"));
        await test.AssertSameAsync(two);
    }

    [Fact]
    public async Task Changes_from_one_member_reach_the_others()
    {
        await using var test = await TwoWayTest.StartAsync(sql, SyncConflictPolicy.SourceWins, memberCount: 2);
        var (one, two) = (test.Members[0], test.Members[1]);
        var engine = test.Engine;
        Assert.True((await engine.InitializeAsync(test.Group, one, sql.Servers)).Succeeded);
        Assert.True((await engine.InitializeAsync(test.Group, two, sql.Servers)).Succeeded);

        Assert.Equal(MemberOneStart, await test.MemberScalarAsync<int>(one, "INSERT dbo.Customers (Name) VALUES (N'From one'); SELECT CAST(SCOPE_IDENTITY() AS int);"));
        Assert.Equal(MemberTwoStart, await test.MemberScalarAsync<int>(two, "INSERT dbo.Customers (Name) VALUES (N'From two'); SELECT CAST(SCOPE_IDENTITY() AS int);"));

        async Task SyncAsync(SyncMember member, long toMember, long toSource)
        {
            var result = await engine.SyncAsync(test.Group, member, sql.Servers);
            Assert.True(result.Succeeded, result.Error);
            Assert.Equal((toMember, toSource), (result.RowsToMember, result.RowsToSource));
        }

        await SyncAsync(one, toMember: 0, toSource: 1);
        await SyncAsync(two, toMember: 1, toSource: 1);
        await SyncAsync(one, toMember: 1, toSource: 0);
        await SyncAsync(two, toMember: 0, toSource: 0);
        await test.AssertSameAsync(one);
        await test.AssertSameAsync(two);
        Assert.Equal(3, await test.SourceScalarAsync<int>("INSERT dbo.Customers (Name) VALUES (N'At source'); SELECT CAST(SCOPE_IDENTITY() AS int);"));

        // Removing a member forgets its progress on both sides; its data stays.
        var memberServer = sql.Servers[two.ServerId];
        await sql.RunAsync(new ReplicationScript("Remove member", SyncScriptBuilder.RemoveMember(
            test.Group.Id, two, ScriptTarget.For(memberServer), sql.Target, test.Source, SyncDirection.TwoWay)));
        Assert.Equal(0, await test.MemberScalarAsync<int>(two, $"SELECT COUNT(*) FROM replicator.sync_state WHERE member_id = '{two.Id}'"));
        Assert.Equal(1, await test.SourceScalarAsync<int>("SELECT COUNT(*) FROM replicator.sync_state"));
        Assert.Equal(4, await test.MemberScalarAsync<int>(two, "SELECT COUNT(*) FROM dbo.Customers"));
    }

    /// <summary>A source database and its members, dropped again when the test ends.</summary>
    private sealed class TwoWayTest : IAsyncDisposable
    {
        private readonly SqlServerFixture _sql;
        private readonly List<(ServerRegistration Server, string Database)> _databases = [];

        private TwoWayTest(SqlServerFixture sql, string source)
        {
            _sql = sql;
            Source = source;
            Engine = new SyncEngine(sql.Connections);
        }

        public string Source { get; }
        public SyncEngine Engine { get; }
        public SyncGroup Group { get; set; } = null!;
        public IReadOnlyList<SyncMember> Members => Group.Members;

        public static async Task<TwoWayTest> StartAsync(SqlServerFixture sql, SyncConflictPolicy policy, int memberCount)
        {
            sql.RequireServer();
            var test = new TwoWayTest(sql, $"ReplTest_TwoWay_{Guid.NewGuid().ToString("N")[..6]}");
            try
            {
                await test.CreateAsync(policy, memberCount);
                return test;
            }
            catch
            {
                await test.DisposeAsync();
                throw;
            }
        }

        private async Task CreateAsync(SyncConflictPolicy policy, int memberCount)
        {
            var sql = _sql;
            var test = this;
            _databases.Add((sql.Server!, Source));
            await sql.ExecAsync($"CREATE DATABASE {TSql.QuoteName(test.Source)};");
            await sql.ExecAsync(SourceSchema, test.Source);
            await sql.RunAsync(new ReplicationScript("Prepare source", SyncScriptBuilder.PrepareSource(new SyncSourceRequest
            {
                Server = sql.Target,
                Database = test.Source,
                Tables = Tables,
                Direction = SyncDirection.TwoWay,
            })));

            IReadOnlyList<SyncTableSchema> schemas;
            await using (var connection = sql.Connections.Create(sql.Server!, test.Source))
            {
                await connection.OpenAsync();
                schemas = await SyncSchemaReader.ReadAsync(connection, Tables.Select(t => (t.Schema, t.Table)).ToList());
            }

            var members = new List<SyncMember>();
            for (var index = 1; index <= memberCount; index++)
            {
                // The first member is on the second server when there is one.
                var server = index == 1 && sql.Server2 is not null ? sql.Server2 : sql.Server!;
                var member = new SyncMember { ServerId = server.Id, Database = $"{test.Source}_M{index}", Index = index };
                _databases.Add((server, member.Database));
                await sql.RunAsync(new ReplicationScript("Prepare member", SyncScriptBuilder.PrepareDestination(new SyncDestinationRequest
                {
                    Server = ScriptTarget.For(server),
                    Database = member.Database,
                    CreateDatabase = true,
                    Direction = SyncDirection.TwoWay,
                    Tables = Tables.Select(t => new SyncDestinationTable(schemas.Single(s => t.IsSameTable(s.Schema, s.Name)), t)).ToList(),
                })));
                members.Add(member);
            }

            test.Group = new SyncGroup
            {
                Name = "Two-way test",
                Direction = SyncDirection.TwoWay,
                ConflictPolicy = policy,
                SourceServerId = sql.Server!.Id,
                SourceDatabase = test.Source,
                Tables = Tables,
                Members = members,
            };
        }

        public Task AtSourceAsync(string statements) => _sql.ExecAsync(statements, Source);

        public Task AtMemberAsync(SyncMember member, string statements) => _sql.ExecAsync(statements, member.Database, _sql.Servers[member.ServerId]);

        public Task<T?> SourceScalarAsync<T>(string query) => _sql.ScalarAsync<T>(query, Source);

        public Task<T?> MemberScalarAsync<T>(SyncMember member, string query) => _sql.ScalarAsync<T>(query, member.Database, _sql.Servers[member.ServerId]);

        public Task<IReadOnlyList<string>> SourceRowsAsync(string query) => RowsAsync(_sql.Server!, Source, query);

        /// <summary>Asserts the member's tables hold exactly the source's rows.</summary>
        public async Task AssertSameAsync(SyncMember member)
        {
            foreach (var query in Contents)
            {
                var expected = await RowsAsync(_sql.Server!, Source, query);
                var actual = await RowsAsync(_sql.Servers[member.ServerId], member.Database, query);
                Assert.True(expected.SequenceEqual(actual),
                    $"{query} differs in {member.Database}.\nSource:\n{string.Join("\n", expected)}\nMember:\n{string.Join("\n", actual)}");
            }
        }

        private async Task<IReadOnlyList<string>> RowsAsync(ServerRegistration server, string database, string query)
        {
            await using var connection = _sql.Connections.Create(server, database);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = query;
            await using var reader = await command.ExecuteReaderAsync();
            var rows = new List<string>();
            while (await reader.ReadAsync())
            {
                rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "NULL" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
            }

            return query.Contains("ORDER BY", StringComparison.OrdinalIgnoreCase) ? rows : rows.Order(StringComparer.Ordinal).ToList();
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var (server, database) in Enumerable.Reverse(_databases))
            {
                await _sql.DropDatabaseAsync(database, server);
            }
        }
    }
}
