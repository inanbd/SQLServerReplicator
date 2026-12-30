using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.Tests.Integration;

[Collection(SqlServerFixture.Collection)]
public sealed class ServerAlertIntegrationTests(SqlServerFixture sql)
{
    private const string AgentKey = @"N'HKEY_LOCAL_MACHINE', N'SOFTWARE\Microsoft\MSSQLServer\SQLServerAgent', N'DatabaseMailProfile'";

    [Fact]
    public async Task Email_alerts_are_set_up_repeatably_and_removed()
    {
        sql.RequireServer();
        var ct = TestContext.Current.CancellationToken;
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var profile = $"ReplTest alerts {suffix}";
        var operatorName = $"ReplTest operator {suffix}";
        // SQL Server on Linux keeps Agent's mail profile in mssql.conf, out of reach of T-SQL.
        var windows = !string.Equals(sql.Info.HostPlatform, "Linux", StringComparison.OrdinalIgnoreCase);
        var distribution = (await sql.Inspector.GetDistributorDetailsAsync(sql.Server!, ct)).DistributionDatabases.ToList();
        Assert.NotEmpty(distribution);

        // Everything the script changes outside its own objects, so it can be put back afterwards.
        var mailWasOn = await sql.ScalarAsync<int>("SELECT CONVERT(int, value_in_use) FROM sys.configurations WHERE name = N'Database Mail XPs'") == 1;
        var agentProfile = await sql.ScalarAsync<string>(
            $"DECLARE @p nvarchar(256); EXEC master.dbo.xp_instance_regread {AgentKey}, @p OUTPUT, N'no_output'; SELECT @p;");
        var restoreAlerts = await sql.ScalarAsync<string>(
            """
            SELECT STRING_AGG(CONVERT(nvarchar(max), N'EXEC msdb.dbo.sp_update_alert @name = N' + QUOTENAME(name, '''') +
                N', @enabled = ' + CONVERT(nvarchar(10), enabled) +
                N', @delay_between_responses = ' + CONVERT(nvarchar(10), delay_between_responses) +
                N', @include_event_description_in = ' + CONVERT(nvarchar(10), include_event_description) + N';'), CHAR(10))
            FROM msdb.dbo.sysalerts WHERE message_id IN (14151, 14160, 14161);
            """);
        var restoreThresholds = await ReadThresholdsAsync(distribution[0]);

        var request = new ServerAlertRequest
        {
            Server = sql.Target,
            ProfileName = profile,
            OperatorName = operatorName,
            OperatorEmail = "dba@example.com; oncall@example.com",
            Account = new DatabaseMailAccount { MailServer = "smtp.example.invalid", Port = 587, FromAddress = "sql@example.com", UserName = "sql", Password = "not-a-real-password" },
            Alerts = [ServerAlertKind.AgentFailure, ServerAlertKind.SubscriptionExpiring, ServerAlertKind.DelayAboveThreshold],
            DistributionDatabases = distribution,
            SendTestEmail = true,
        };
        try
        {
            await sql.RunAsync(ServerAlertScriptBuilder.Build([request]));

            var state = await sql.Inspector.GetServerAlertStateAsync(sql.Server!, ct);
            Assert.True(state.DatabaseMailEnabled);
            if (windows)
            {
                Assert.Equal(profile, state.AgentMailProfile);
                Assert.True(state.AgentSendsMail);
            }

            Assert.Contains(profile, state.MailProfiles);
            Assert.Contains(operatorName, state.Operators);
            Assert.Contains(14151, state.EmailedReplicationMessages);
            Assert.Contains(14161, state.EmailedReplicationMessages);
            Assert.Equal("dba@example.com;oncall@example.com",
                await sql.ScalarAsync<string>($"SELECT email_address FROM msdb.dbo.sysoperators WHERE name = {TSql.Literal(operatorName)}"));
            Assert.Equal(300, await sql.ScalarAsync<int>("SELECT delay_between_responses FROM msdb.dbo.sysalerts WHERE message_id = 14151"));
            Assert.Equal("smtp.example.invalid", await sql.ScalarAsync<string>(
                $"SELECT s.servername FROM msdb.dbo.sysmail_server AS s JOIN msdb.dbo.sysmail_account AS a ON a.account_id = s.account_id WHERE a.name = {TSql.Literal(profile)}"));
            Assert.Equal(1, await sql.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM msdb.dbo.sysmail_allitems WHERE profile_id = (SELECT profile_id FROM msdb.dbo.sysmail_profile WHERE name = {TSql.Literal(profile)})"));

            // Delay and expiration warnings are raised only for publications whose thresholds alert.
            Assert.Equal(0, await sql.ScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.MSpublicationthresholds AS t JOIN dbo.MSpublications AS p ON p.publication_id = t.publication_id " +
                "WHERE (t.metric_id = 2 AND p.publication_type = 0 OR t.metric_id = CASE p.publication_type WHEN 2 THEN 4 ELSE 1 END) AND t.shouldalert = 0", distribution[0]));

            // Running it again updates what exists instead of failing: a new mail server, one address.
            await sql.RunAsync(ServerAlertScriptBuilder.Build(
            [
                request with
                {
                    OperatorEmail = "dba@example.com",
                    Account = request.Account with { MailServer = "smtp2.example.invalid", UserName = null, Password = null },
                    SendTestEmail = false,
                },
            ]));
            Assert.Equal("dba@example.com", await sql.ScalarAsync<string>($"SELECT email_address FROM msdb.dbo.sysoperators WHERE name = {TSql.Literal(operatorName)}"));
            Assert.Equal("smtp2.example.invalid", await sql.ScalarAsync<string>(
                $"SELECT s.servername FROM msdb.dbo.sysmail_server AS s JOIN msdb.dbo.sysmail_account AS a ON a.account_id = s.account_id WHERE a.name = {TSql.Literal(profile)}"));
            Assert.Equal(1, await sql.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM msdb.dbo.sysnotifications AS n JOIN msdb.dbo.sysoperators AS o ON o.id = n.operator_id JOIN msdb.dbo.sysalerts AS a ON a.id = n.alert_id " +
                $"WHERE o.name = {TSql.Literal(operatorName)} AND a.message_id = 14151"));

            // Stopping removes the operator and its notifications; removing twice is harmless.
            await sql.RunAsync(ServerAlertScriptBuilder.Remove(sql.Target, operatorName));
            await sql.RunAsync(ServerAlertScriptBuilder.Remove(sql.Target, operatorName));
            state = await sql.Inspector.GetServerAlertStateAsync(sql.Server!, ct);
            Assert.DoesNotContain(operatorName, state.Operators);
        }
        finally
        {
            var name = TSql.Literal(operatorName);
            var profileName = TSql.Literal(profile);
            await sql.ExecAsync(
                $"IF EXISTS (SELECT 1 FROM dbo.sysoperators WHERE name = {name}) EXEC dbo.sp_delete_operator @name = {name};\n" +
                (!windows ? string.Empty
                    : agentProfile is null
                        ? $"EXEC master.dbo.xp_instance_regdeletevalue {AgentKey};\n"
                        : $"EXEC dbo.sp_set_sqlagent_properties @databasemail_profile = {TSql.Literal(agentProfile)};\n") +
                $"IF EXISTS (SELECT 1 FROM dbo.sysmail_profile WHERE name = {profileName}) EXEC dbo.sysmail_delete_profile_sp @profile_name = {profileName};\n" +
                $"IF EXISTS (SELECT 1 FROM dbo.sysmail_account WHERE name = {profileName}) EXEC dbo.sysmail_delete_account_sp @account_name = {profileName};\n" +
                (restoreAlerts ?? string.Empty),
                "msdb");
            await RestoreThresholdsAsync(restoreThresholds, distribution[0]);
            if (!mailWasOn)
            {
                await sql.ExecAsync(
                    "EXEC sys.sp_configure N'show advanced options', 1; RECONFIGURE; EXEC sys.sp_configure N'Database Mail XPs', 0; RECONFIGURE; " +
                    "EXEC sys.sp_configure N'show advanced options', 0; RECONFIGURE;");
            }
        }
    }

    [Fact]
    public async Task Merge_publications_warn_about_expiration_and_slow_runs()
    {
        sql.RequireServer();
        var ct = TestContext.Current.CancellationToken;
        var name = sql.Info.ServerName;
        var distribution = (await sql.Inspector.GetDistributorDetailsAsync(sql.Server!, ct)).DistributionDatabases[0];
        var restoreThresholds = await ReadThresholdsAsync(distribution);

        // One publication whose Merge Agent starts and finishes, and one whose agent never stops.
        var scheduled = $"ReplTest_Slow_{Guid.NewGuid().ToString("N")[..6]}";
        var continuous = $"ReplTest_SlowC_{Guid.NewGuid().ToString("N")[..6]}";
        try
        {
            foreach (var (source, schedule) in new[] { (scheduled, AgentSchedule.OnDemand), (continuous, AgentSchedule.Continuous) })
            {
                await sql.CreateSourceDatabaseAsync(source);
                var script = new ReplicationScript("Merge publish and subscribe");
                script.AddRange(PublicationScriptBuilder.BuildSteps(new PublicationRequest
                {
                    Publisher = sql.Target,
                    Database = source,
                    PublicationName = source + "_Pub",
                    Type = ReplicationType.Merge,
                    Articles = await sql.EligibleArticlesAsync(source, ReplicationType.Merge),
                }));
                script.AddRange(SubscriptionScriptBuilder.BuildSteps(new SubscriptionRequest
                {
                    Publisher = sql.Target,
                    PublisherReplicationName = name,
                    PublisherDatabase = source,
                    Publication = source + "_Pub",
                    PublicationType = ReplicationType.Merge,
                    Subscriber = sql.Target,
                    SubscriberReplicationName = name,
                    SubscriberDatabase = source + "_Copy",
                    CreateSubscriberDatabase = true,
                    Schedule = schedule,
                }));
                await sql.RunAsync(script, allowWarnings: true);
            }

            // Somebody chose a speed for the second one.
            await sql.ExecAsync(
                $"EXEC sys.sp_replmonitorchangepublicationthreshold @publisher = {TSql.Literal(name)}, @publisher_db = {TSql.Literal(continuous)}, " +
                $"@publication = {TSql.Literal(continuous + "_Pub")}, @metric_id = 7, @value = 25, @shouldalert = 0;", distribution);

            var thresholds = ServerAlertScriptBuilder.BuildSteps(new ServerAlertRequest
            {
                Server = sql.Target,
                ExistingAgentProfile = "not used here",
                OperatorEmail = "dba@example.com",
                Alerts = [ServerAlertKind.SubscriptionExpiring, ServerAlertKind.DelayAboveThreshold, ServerAlertKind.SlowMerge],
                DistributionDatabases = [distribution],
            }).Single(s => s.Sql.Contains("sp_replmonitorchangepublicationthreshold"));
            await sql.RunAsync(new ReplicationScript("Switch the warnings on", [thresholds]));

            // 4 = expiration, 5 and 6 = length of a run in seconds on slow and fast connections, 7 = rows a second.
            Assert.Equal("4=80 5=1800 6=600", await WarningsAsync(scheduled));
            Assert.Equal("4=80 7=25", await WarningsAsync(continuous));
            Assert.Equal(0, await sql.ScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.MSpublicationthresholds AS t JOIN dbo.MSpublications AS p ON p.publication_id = t.publication_id " +
                "WHERE t.metric_id = 1 AND p.publication_type <> 2 AND t.shouldalert = 0", distribution));

            Task<string?> WarningsAsync(string database) => sql.ScalarAsync<string>(
                $"""
                SELECT STRING_AGG(CONCAT(t.metric_id, N'=', CONVERT(int, t.value)), N' ') WITHIN GROUP (ORDER BY t.metric_id)
                FROM dbo.MSpublicationthresholds AS t JOIN dbo.MSpublications AS p ON p.publication_id = t.publication_id
                WHERE p.publisher_db = {TSql.Literal(database)} AND t.isenabled = 1 AND t.shouldalert = 1
                """, distribution);
        }
        finally
        {
            foreach (var source in new[] { scheduled, continuous })
            {
                await sql.DropDatabaseAsync(source + "_Copy");
                await sql.DropDatabaseAsync(source);
            }

            await RestoreThresholdsAsync(restoreThresholds, distribution);
        }
    }

    /// <summary>Statements that put every publication's thresholds back as they are now; null when there are none.</summary>
    private Task<string?> ReadThresholdsAsync(string distribution) => sql.ScalarAsync<string>(
        """
        SELECT STRING_AGG(CONVERT(nvarchar(max), CONCAT(N'UPDATE dbo.MSpublicationthresholds SET value = ', ISNULL(CONVERT(nvarchar(20), CONVERT(int, value)), N'NULL'),
            N', isenabled = ', isenabled, N', shouldalert = ', shouldalert, N' WHERE publication_id = ', publication_id, N' AND metric_id = ', metric_id, N';')), CHAR(10))
        FROM dbo.MSpublicationthresholds;
        """, distribution);

    private async Task RestoreThresholdsAsync(string? statements, string distribution)
    {
        if (statements is not null)
        {
            await sql.ExecAsync(statements, distribution);
        }
    }
}
