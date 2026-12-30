using SqlServerReplicator.Core.Alerts;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.Tests.Unit;

public class AlertMonitorTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);

    private static SubscriptionStatus Subscription(AgentRunState state, int warnings = 0, string subscriber = "SUB", string? error = null) => new()
    {
        DistributorServerId = Guid.Empty,
        DistributionDatabase = "distribution",
        Publisher = "PUB",
        PublisherDatabase = "Sales",
        Publication = "SalesPub",
        Type = ReplicationType.Transactional,
        Subscriber = subscriber,
        SubscriberDatabase = "Sales_Copy",
        Status = state,
        WarningFlags = warnings,
        LastMessage = error is null ? null : new AgentMessage("agent", state, null, "The process could not connect.", error),
    };

    private static ReplicationOverview Overview(params SubscriptionStatus[] subscriptions) => new([], subscriptions, [], Start);

    private static ReplicationOverview Unreachable(string server) => new([], [], [new MonitorProblem(Guid.Empty, server, "The server can't be reached.")], Start);

    [Fact]
    public void First_overview_reports_existing_failures_only()
    {
        var monitor = new AlertMonitor();

        var alerts = monitor.Process(Overview(Subscription(AgentRunState.Failed, error: "Login failed"), Subscription(AgentRunState.Idle, subscriber: "OK")), new AlertOptions(), Start);

        var alert = Assert.Single(alerts);
        Assert.Equal(AlertLevel.Error, alert.Level);
        Assert.Equal("Subscription SUB.Sales_Copy to 'SalesPub' has a problem", alert.Title);
        Assert.Equal("Login failed", alert.Message);
    }

    [Fact]
    public void Sync_destinations_and_the_sync_agent_are_watched_too()
    {
        var monitor = new AlertMonitor();
        var options = new AlertOptions();
        var (group, member) = (Guid.NewGuid(), Guid.NewGuid());
        ReplicationOverview Sync(HealthLevel health, string? error = null, SyncAgentHealth? agent = null) => new([], [], [], Start)
        {
            Syncs = [new SyncDestinationStatus(group, member, "Orders", "SQL01.Shop", "SQL02.ShopCopy", health, "Up to date", error)],
            SyncAgent = agent ?? new SyncAgentHealth(HealthLevel.Healthy, "Running"),
        };

        Assert.Empty(monitor.Process(Sync(HealthLevel.Healthy), options, Start));
        var failed = Assert.Single(monitor.Process(Sync(HealthLevel.Error, "Login failed"), options, Start.AddMinutes(1)));
        Assert.Equal("Sync 'Orders' to SQL02.ShopCopy has a problem", failed.Title);
        Assert.Equal("Login failed", failed.Message);
        Assert.Equal(AlertLevel.Recovered, Assert.Single(monitor.Process(Sync(HealthLevel.Healthy), options, Start.AddMinutes(2))).Level);

        var stopped = Assert.Single(monitor.Process(Sync(HealthLevel.Unknown, agent: new SyncAgentHealth(HealthLevel.Error, "The service is stopped.")), options, Start.AddMinutes(3)));
        Assert.Equal("The Sync Agent isn't working", stopped.Title);
        Assert.Equal("The service is stopped.", stopped.Message);
    }

    [Fact]
    public void A_failed_backup_and_its_recovery_are_reported()
    {
        var monitor = new AlertMonitor();
        var options = new AlertOptions();
        var (plan, target) = (Guid.NewGuid(), Guid.NewGuid());
        ReplicationOverview Backup(HealthLevel health, string? message = null) => new([], [], [], Start)
        {
            Backups = [new DatabaseBackupStatus(plan, target, "Nightly", "SQL01", "Shop", health, "Backed up", message)],
        };

        Assert.Empty(monitor.Process(Backup(HealthLevel.Unknown), options, Start));
        var failed = Assert.Single(monitor.Process(Backup(HealthLevel.Error, "The disk is full."), options, Start.AddMinutes(1)));
        Assert.Equal("Shop on SQL01 couldn't be backed up", failed.Title);
        Assert.Equal("The disk is full.", failed.Message);
        var email = AlertText.ForEmail([failed], "PC1");
        Assert.Equal("Backups: Shop on SQL01 couldn't be backed up", email.Subject);
        Assert.StartsWith("SQL Server Replicator noticed a change in backups:", email.Body);

        var recovered = Assert.Single(monitor.Process(Backup(HealthLevel.Healthy), options, Start.AddMinutes(2)));
        Assert.Equal("Shop on SQL01 is backed up again", recovered.Title);
        Assert.Equal(1, Backup(HealthLevel.Error).Summarize().Errors);
    }

    [Fact]
    public void Pausing_a_failing_destination_doesnt_say_it_works_again()
    {
        var monitor = new AlertMonitor();
        var options = new AlertOptions();
        var (group, member) = (Guid.NewGuid(), Guid.NewGuid());
        ReplicationOverview Sync(HealthLevel health) => new([], [], [], Start)
        {
            Syncs = [new SyncDestinationStatus(group, member, "Orders", "SQL01.Shop", "SQL02.ShopCopy", health, "Up to date", null)],
            SyncAgent = new SyncAgentHealth(HealthLevel.Healthy, "Running"),
        };

        Assert.Single(monitor.Process(Sync(HealthLevel.Error), options, Start));
        Assert.Empty(monitor.Process(Sync(HealthLevel.Paused), options, Start.AddMinutes(1)));
        Assert.Equal(AlertLevel.Recovered, Assert.Single(monitor.Process(Sync(HealthLevel.Healthy), options, Start.AddMinutes(2))).Level);
    }

    [Fact]
    public void A_failure_is_reported_once_and_its_recovery_once()
    {
        var monitor = new AlertMonitor();
        var options = new AlertOptions();
        monitor.Process(Overview(Subscription(AgentRunState.Idle)), options, Start);

        Assert.Single(monitor.Process(Overview(Subscription(AgentRunState.Failed)), options, Start.AddMinutes(1)));
        Assert.Empty(monitor.Process(Overview(Subscription(AgentRunState.Failed)), options, Start.AddMinutes(2)));
        var recovered = Assert.Single(monitor.Process(Overview(Subscription(AgentRunState.Idle)), options, Start.AddMinutes(3)));
        Assert.Equal(AlertLevel.Recovered, recovered.Level);
        Assert.EndsWith("works again", recovered.Title);
        Assert.Empty(monitor.Process(Overview(Subscription(AgentRunState.Idle)), options, Start.AddMinutes(4)));
    }

    [Fact]
    public void A_failure_that_comes_back_and_lasts_is_reported_when_the_quiet_period_ends()
    {
        var monitor = new AlertMonitor();
        var options = new AlertOptions();
        var reported = new List<(double Minute, AlertLevel Level)>();
        void At(double minute, AgentRunState state) =>
            reported.AddRange(monitor.Process(Overview(Subscription(state)), options, Start.AddMinutes(minute)).Select(a => (minute, a.Level)));

        At(0, AgentRunState.Failed);
        At(2, AgentRunState.Idle);
        for (var minute = 5; minute <= 600; minute++)
        {
            At(minute, AgentRunState.Failed);
        }

        At(601, AgentRunState.Idle);
        Assert.Equal([(0, AlertLevel.Error), (2, AlertLevel.Recovered), (15, AlertLevel.Error), (601, AlertLevel.Recovered)], reported);
    }

    [Fact]
    public void A_warning_that_got_worse_unreported_still_reports_its_recovery()
    {
        var monitor = new AlertMonitor();
        var options = new AlertOptions { IncludeWarnings = true };
        var (failed, warning, working) = (Overview(Subscription(AgentRunState.Failed)), Overview(Subscription(AgentRunState.Idle, warnings: 2)), Overview(Subscription(AgentRunState.Idle)));

        Assert.Equal(AlertLevel.Error, Assert.Single(monitor.Process(failed, options, Start)).Level);
        Assert.Equal(AlertLevel.Recovered, Assert.Single(monitor.Process(working, options, Start.AddMinutes(1))).Level);
        Assert.Equal(AlertLevel.Warning, Assert.Single(monitor.Process(warning, options, Start.AddMinutes(2))).Level);
        Assert.Empty(monitor.Process(failed, options, Start.AddMinutes(3))); // Too soon after the first failure.
        Assert.Equal(AlertLevel.Recovered, Assert.Single(monitor.Process(working, options, Start.AddMinutes(4))).Level);
    }

    [Fact]
    public void A_clock_that_is_set_back_does_not_keep_a_failure_quiet()
    {
        var monitor = new AlertMonitor();
        var options = new AlertOptions();
        Assert.Single(monitor.Process(Overview(Subscription(AgentRunState.Failed)), options, Start.AddDays(1)));
        Assert.Single(monitor.Process(Overview(Subscription(AgentRunState.Idle)), options, Start.AddDays(1).AddMinutes(1)));

        Assert.Equal(AlertLevel.Error, Assert.Single(monitor.Process(Overview(Subscription(AgentRunState.Failed)), options, Start)).Level);
    }

    [Fact]
    public void Warnings_are_reported_only_when_asked_for()
    {
        var latency = Subscription(AgentRunState.Idle, warnings: 2);

        Assert.Empty(new AlertMonitor().Process(Overview(latency), new AlertOptions(), Start));
        var alert = Assert.Single(new AlertMonitor().Process(Overview(latency), new AlertOptions { IncludeWarnings = true }, Start));
        Assert.Equal(AlertLevel.Warning, alert.Level);
        Assert.Equal("Latency is above the threshold.", alert.Message);
    }

    [Fact]
    public void A_warning_that_becomes_a_failure_is_reported_again()
    {
        var monitor = new AlertMonitor();
        var options = new AlertOptions { IncludeWarnings = true };

        Assert.Equal(AlertLevel.Warning, Assert.Single(monitor.Process(Overview(Subscription(AgentRunState.Idle, warnings: 2)), options, Start)).Level);
        Assert.Equal(AlertLevel.Error, Assert.Single(monitor.Process(Overview(Subscription(AgentRunState.Failed)), options, Start.AddMinutes(1))).Level);
        Assert.Empty(monitor.Process(Overview(Subscription(AgentRunState.Idle, warnings: 2)), options, Start.AddMinutes(2)));
        Assert.Equal(AlertLevel.Error, Assert.Single(monitor.Process(Overview(Subscription(AgentRunState.Failed)), options, Start.AddMinutes(20))).Level);
    }

    [Fact]
    public void An_agent_still_retrying_at_the_next_refresh_is_a_problem()
    {
        var monitor = new AlertMonitor();
        var options = new AlertOptions();
        var retrying = Subscription(AgentRunState.Retrying, error: "The subscriber can't be reached.");

        Assert.Empty(monitor.Process(Overview(retrying), options, Start));
        var alert = Assert.Single(monitor.Process(Overview(retrying), options, Start.AddSeconds(30)));
        Assert.Equal(AlertLevel.Error, alert.Level);
        Assert.Equal("The subscriber can't be reached.", alert.Message);
        Assert.Equal(AlertLevel.Recovered, Assert.Single(monitor.Process(Overview(Subscription(AgentRunState.Idle)), options, Start.AddMinutes(1))).Level);
    }

    [Fact]
    public void A_brief_retry_is_not_reported()
    {
        var monitor = new AlertMonitor();
        var options = new AlertOptions();

        Assert.Empty(monitor.Process(Overview(Subscription(AgentRunState.Retrying)), options, Start));
        Assert.Empty(monitor.Process(Overview(Subscription(AgentRunState.Idle)), options, Start.AddSeconds(30)));
    }

    [Fact]
    public void A_flapping_agent_stays_quiet_within_the_quiet_period()
    {
        var monitor = new AlertMonitor();
        var options = new AlertOptions { QuietPeriod = TimeSpan.FromMinutes(15) };

        Assert.Single(monitor.Process(Overview(Subscription(AgentRunState.Failed)), options, Start));
        Assert.Single(monitor.Process(Overview(Subscription(AgentRunState.Idle)), options, Start.AddMinutes(1)));
        Assert.Empty(monitor.Process(Overview(Subscription(AgentRunState.Failed)), options, Start.AddMinutes(2)));
        Assert.Empty(monitor.Process(Overview(Subscription(AgentRunState.Idle)), options, Start.AddMinutes(3)));
        Assert.Single(monitor.Process(Overview(Subscription(AgentRunState.Failed)), options, Start.AddMinutes(20)));
    }

    [Fact]
    public void Recoveries_can_be_left_out()
    {
        var monitor = new AlertMonitor();
        var options = new AlertOptions { IncludeRecoveries = false };
        monitor.Process(Overview(Subscription(AgentRunState.Failed)), options, Start);

        Assert.Empty(monitor.Process(Overview(Subscription(AgentRunState.Idle)), options, Start.AddMinutes(1)));
    }

    [Fact]
    public void Unknown_state_neither_reports_nor_clears()
    {
        var monitor = new AlertMonitor();
        var options = new AlertOptions();
        monitor.Process(Overview(Subscription(AgentRunState.Failed)), options, Start);

        Assert.Empty(monitor.Process(Overview(Subscription(AgentRunState.Unknown)), options, Start.AddMinutes(1)));
        Assert.Equal(AlertLevel.Recovered, Assert.Single(monitor.Process(Overview(Subscription(AgentRunState.Idle)), options, Start.AddMinutes(2))).Level);
    }

    [Fact]
    public void Unreachable_server_is_reported_and_its_return_too()
    {
        var monitor = new AlertMonitor();
        var options = new AlertOptions();

        var down = Assert.Single(monitor.Process(Unreachable("SQL01"), options, Start));
        Assert.Equal("Can't reach SQL01", down.Title);
        Assert.Equal("The server can't be reached.", down.Message);
        var back = Assert.Single(monitor.Process(Overview(), options, Start.AddMinutes(1)));
        Assert.Equal(AlertLevel.Recovered, back.Level);
        Assert.Equal("SQL01 can be reached again", back.Title);
    }

    [Fact]
    public void Empty_overview_before_the_first_refresh_is_ignored()
    {
        Assert.Empty(new AlertMonitor().Process(ReplicationOverview.Empty, new AlertOptions(), Start));
    }

    [Fact]
    public void Failed_publication_uses_its_agents_error()
    {
        var publication = new PublicationStatus
        {
            DistributorServerId = Guid.Empty,
            DistributionDatabase = "distribution",
            Publisher = "PUB",
            PublisherDatabase = "Sales",
            Publication = "SalesPub",
            Type = ReplicationType.Transactional,
            Status = AgentRunState.Failed,
            LogReaderAgentMessage = new AgentMessage("logreader", AgentRunState.Failed, null, "Failed", "The log reader can't read the log."),
        };

        var alert = Assert.Single(new AlertMonitor().Process(new ReplicationOverview([publication], [], [], Start), new AlertOptions(), Start));

        Assert.Equal("Publication 'SalesPub' (PUB.Sales) has a problem", alert.Title);
        Assert.Equal("The log reader can't read the log.", alert.Message);
    }
}

public class AlertTextTests
{
    private static ReplicationAlert Alert(AlertLevel level, string title, string message = "Details.") =>
        new(level, title, title, message, new DateTimeOffset(2026, 12, 14, 9, 30, 0, TimeSpan.Zero));

    [Fact]
    public void A_few_alerts_become_one_notification_each()
    {
        var notifications = AlertText.ForDesktop([Alert(AlertLevel.Error, "A"), Alert(AlertLevel.Recovered, "B")]);

        Assert.Equal(["A", "B"], notifications.Select(n => n.Title));
    }

    [Fact]
    public void Many_alerts_become_one_summary_with_the_worst_first()
    {
        var alerts = new[]
        {
            Alert(AlertLevel.Recovered, "Fixed one"),
            Alert(AlertLevel.Error, "Broken one"),
            Alert(AlertLevel.Error, "Broken two"),
            Alert(AlertLevel.Warning, "Slow one"),
            Alert(AlertLevel.Error, "Broken three"),
        };

        var summary = Assert.Single(AlertText.ForDesktop(alerts));

        Assert.Equal(AlertLevel.Error, summary.Level);
        Assert.Equal("Replication: 3 problems, 1 warning, 1 fixed", summary.Title);
        Assert.StartsWith("• Broken one\n• Broken two\n• Broken three\n…and 2 more.", summary.Message);
    }

    [Fact]
    public void Email_for_one_alert_names_it_in_the_subject()
    {
        var email = AlertText.ForEmail([Alert(AlertLevel.Error, "Subscription X has a problem", "Login failed\nfor user 'repl'.")], "OPS-PC");

        Assert.Equal("Replication: Subscription X has a problem", email.Subject);
        Assert.Contains("PROBLEM  Subscription X has a problem", email.Body);
        Assert.Contains("         Login failed\n         for user 'repl'.", email.Body.ReplaceLineEndings("\n"));
        Assert.Contains("on OPS-PC", email.Body);
    }

    [Fact]
    public void Email_for_several_alerts_summarizes_the_subject()
    {
        var email = AlertText.ForEmail([Alert(AlertLevel.Recovered, "B works again"), Alert(AlertLevel.Error, "A has a problem")], "OPS-PC");

        Assert.Equal("Replication: 1 problem, 1 fixed", email.Subject);
        Assert.True(email.Body.IndexOf("PROBLEM", StringComparison.Ordinal) < email.Body.IndexOf("FIXED", StringComparison.Ordinal));
    }
}

public class EmailSettingsTests
{
    private static EmailSettings Valid => new() { Host = "smtp.example.com", From = "alerts@example.com", To = "dba@example.com" };

    [Fact]
    public void Complete_settings_have_no_problem()
    {
        Assert.Null(Valid.Problem);
        Assert.Null((Valid with { UserName = "alerts", Password = "secret" }).Problem);
    }

    [Theory]
    [InlineData("", "alerts@example.com", "dba@example.com", "mail server")]
    [InlineData("smtp.example.com", "alerts", "dba@example.com", "sent from")]
    [InlineData("smtp.example.com", "alerts@example.com", "", "at least one")]
    [InlineData("smtp.example.com", "alerts@example.com", "dba@example.com; nope", "'nope'")]
    public void Missing_or_invalid_values_are_explained(string host, string from, string to, string expected)
    {
        Assert.Contains(expected, (Valid with { Host = host, From = from, To = to }).Problem);
    }

    [Fact]
    public void Signing_in_needs_a_password()
    {
        Assert.Contains("password", (Valid with { UserName = "alerts" }).Problem);
    }

    [Fact]
    public void Recipients_split_on_semicolons_commas_and_lines()
    {
        Assert.Equal(["a@example.com", "b@example.com", "c@example.com"],
            (Valid with { To = "a@example.com; b@example.com,c@example.com\nA@example.com" }).Recipients);
    }

    [Theory]
    [InlineData("dba@example.com", true)]
    [InlineData("Ops <dba@example.com>", false)]
    [InlineData("dba@localhost", false)]
    [InlineData("dba", false)]
    public void Addresses_are_plain_and_have_a_domain(string address, bool valid)
    {
        Assert.Equal(valid, EmailSettings.IsValidAddress(address));
    }
}

public class ServerAlertScriptTests
{
    private static ServerAlertRequest Request => new()
    {
        Server = TestData.Target(),
        OperatorEmail = "dba@example.com; oncall@example.com",
        Alerts = [ServerAlertKind.AgentFailure, ServerAlertKind.DelayAboveThreshold],
        Account = new DatabaseMailAccount { MailServer = "smtp.example.com", FromAddress = "sql@example.com", UserName = "sql", Password = "p@ss'word" },
        DistributionDatabases = ["distribution"],
    };

    [Fact]
    public void New_profile_is_created_and_given_to_sql_server_agent()
    {
        var steps = ServerAlertScriptBuilder.BuildSteps(Request);

        Assert.Equal(
        [
            "Turn on Database Mail",
            "Create the Database Mail profile 'SQL Server Replicator alerts' (smtp.example.com:587)",
            "Have SQL Server Agent send mail with 'SQL Server Replicator alerts'",
            "Create the operator 'Replication administrators' (dba@example.com;oncall@example.com)",
            "Email 2 kinds of replication alerts to 'Replication administrators'",
            "Raise the delay warning for every publication in distribution",
        ], steps.Select(s => s.Description));
        Assert.Equal(["master", "msdb", "msdb", "msdb", "msdb", "distribution"], steps.Select(s => s.Database));
        Assert.Contains("@databasemail_profile = N'SQL Server Replicator alerts'", steps[2].Sql);
        Assert.Contains("IF @platform = N'Windows'\nEXEC dbo.sp_set_sqlagent_properties", steps[2].Sql);
        Assert.Contains("mssql-conf set sqlagent.databasemailprofile \"SQL Server Replicator alerts\"", steps[2].Sql);
    }

    [Fact]
    public void Mail_password_is_a_parameter_never_a_literal()
    {
        var account = ServerAlertScriptBuilder.BuildSteps(Request)[1];

        Assert.DoesNotContain("p@ss", account.Sql);
        Assert.Equal(2, account.Secrets.Count);
        Assert.All(account.Secrets, s => Assert.Equal("p@ss'word", s.Value));
        Assert.Contains("EXEC dbo.sysmail_add_account_sp", account.Sql);
        Assert.Contains("EXEC dbo.sysmail_update_account_sp\n    @account_id = @account_id", account.Sql);
        Assert.Contains("@enable_ssl = 1", account.Sql);
    }

    [Fact]
    public void Sending_without_signing_in_passes_no_credentials()
    {
        var account = ServerAlertScriptBuilder.BuildSteps(Request with { Account = Request.Account! with { UserName = null, Password = null } })[1];

        Assert.Contains("@username = NULL", account.Sql);
        Assert.Contains("@password = NULL", account.Sql);
        Assert.Empty(account.Secrets);
    }

    [Fact]
    public void Existing_agent_profile_is_kept()
    {
        var steps = ServerAlertScriptBuilder.BuildSteps(Request with { ExistingAgentProfile = "DBA mail", Account = null, SendTestEmail = true });

        Assert.DoesNotContain(steps, s => s.Sql.Contains("sysmail_add_account_sp") || s.Sql.Contains("sp_set_sqlagent_properties"));
        Assert.Contains("@profile_name = N'DBA mail'", steps[^1].Sql);
        Assert.Contains("@recipients = N'dba@example.com;oncall@example.com'", steps[^1].Sql);
    }

    [Fact]
    public void Alerts_are_found_by_message_number_and_notify_by_email()
    {
        var sql = ServerAlertScriptBuilder.BuildSteps(Request)[4].Sql;

        Assert.Contains("WHERE message_id = 14151", sql);
        Assert.Contains("WHERE message_id = 14161", sql);
        Assert.DoesNotContain("14152", sql);
        Assert.Contains("@delay_between_responses = 300", sql);
        Assert.Contains("EXEC dbo.sp_add_notification @alert_name = @alert, @operator_name = N'Replication administrators', @notification_method = 1;", sql);
        Assert.Contains("SET @method = @method | 1;", sql);
    }

    [Fact]
    public void Slow_merge_covers_its_four_messages()
    {
        var sql = ServerAlertScriptBuilder.BuildSteps(Request with { Alerts = [ServerAlertKind.SlowMerge] })[4].Sql;

        Assert.Equal(4, sql.Split("SET @alert = (SELECT TOP (1) name").Length - 1);
    }

    [Fact]
    public void Thresholds_are_switched_on_only_for_the_chosen_warnings()
    {
        var both = ServerAlertScriptBuilder.BuildSteps(Request with { Alerts = [ServerAlertKind.DelayAboveThreshold, ServerAlertKind.SubscriptionExpiring] });
        var none = ServerAlertScriptBuilder.BuildSteps(Request with { Alerts = [ServerAlertKind.AgentFailure] });

        Assert.Contains("@metric_id = 1, @shouldalert = 1", both[^1].Sql);
        Assert.Matches(@"IF @type = 0\n +EXEC sys\.sp_replmonitorchangepublicationthreshold [^;]*@metric_id = 2, @shouldalert = 1;", both[^1].Sql);
        Assert.Contains("delay and expiration warnings", both[^1].Description);
        Assert.DoesNotContain("@metric_id = 6", both[^1].Sql);
        Assert.DoesNotContain(none, s => s.Sql.Contains("sp_replmonitorchangepublicationthreshold"));
    }

    [Fact]
    public void Merge_publications_have_an_expiration_threshold_of_their_own()
    {
        var sql = ServerAlertScriptBuilder.BuildSteps(Request with { Alerts = [ServerAlertKind.SubscriptionExpiring] })[^1].Sql;

        // SQL Server refuses metric 1 for a merge publication, and metric 4 for any other.
        Assert.Matches(@"IF @type = 2\n +EXEC [^;]*@metric_id = 4, @shouldalert = 1;\n +ELSE\n +EXEC [^;]*@metric_id = 1, @shouldalert = 1;", sql);
    }

    [Fact]
    public void Slow_merge_switches_on_the_merge_thresholds()
    {
        var step = ServerAlertScriptBuilder.BuildSteps(Request with { Alerts = [ServerAlertKind.SlowMerge] })[^1];

        Assert.Equal("Raise the slow merge warning for every publication in distribution", step.Description);
        Assert.DoesNotContain("@metric_id = 1,", step.Sql);
        foreach (var metric in new[] { 5, 6, 7, 8 })
        {
            Assert.Contains($"@metric_id = {metric}, @value = @value, @shouldalert = 1;", step.Sql);
        }

        // A run time is only assumed for agents on a schedule; a speed never is.
        Assert.Contains("IF @value IS NULL AND @scheduled = 1 SET @value = 600;", step.Sql);
        Assert.Contains("IF @value IS NULL AND @scheduled = 1 SET @value = 1800;", step.Sql);
        Assert.Equal(2, step.Sql.Split("@scheduled = 1 SET").Length - 1);
        Assert.Contains("NOT LIKE N'%-Continuous%'", step.Sql);
    }

    [Fact]
    public void A_refused_threshold_does_not_stop_the_other_publications_or_servers()
    {
        var steps = ServerAlertScriptBuilder.BuildSteps(Request with { SendTestEmail = true });

        var thresholds = Assert.Single(steps, s => s.Sql.Contains("sp_replmonitorchangepublicationthreshold"));
        Assert.True(thresholds.ContinueOnError);
        Assert.Contains("END CATCH", thresholds.Sql);
        Assert.EndsWith("16, 1, @refused);", thresholds.Sql);
        Assert.Contains("sp_send_dbmail", steps[^1].Sql);
        Assert.All(steps.Where(s => s != thresholds), s => Assert.False(s.ContinueOnError));
    }

    [Fact]
    public void Invalid_requests_are_explained()
    {
        var errors = ServerAlertScriptBuilder.Validate(Request with
        {
            OperatorEmail = "dba",
            Alerts = [],
            Account = Request.Account! with { FromAddress = "", Password = null },
        });

        Assert.Contains(errors, e => e.Contains("'dba'"));
        Assert.Contains(errors, e => e.Contains("at least one alert"));
        Assert.Contains(errors, e => e.Contains("sent from"));
        Assert.Contains(errors, e => e.Contains("password"));
        Assert.Throws<ArgumentException>(() => ServerAlertScriptBuilder.BuildSteps(Request with { Alerts = [] }));
    }

    [Fact]
    public void Operator_addresses_must_fit_in_one_hundred_characters()
    {
        var many = string.Join(";", Enumerable.Range(1, 8).Select(i => $"person{i}@example.com"));

        Assert.Contains(ServerAlertScriptBuilder.Validate(Request with { OperatorEmail = many }), e => e.Contains("100 characters"));
    }

    [Fact]
    public void Removing_deletes_the_operator_only_when_it_exists()
    {
        var sql = Assert.Single(ServerAlertScriptBuilder.Remove(TestData.Target()).Steps).Sql;

        Assert.Contains("IF EXISTS (SELECT 1 FROM dbo.sysoperators WHERE name = N'Replication administrators')", sql);
        Assert.Contains("EXEC dbo.sp_delete_operator", sql);
    }
}

public class ServerAlertCapabilityTests
{
    [Fact]
    public void Windows_server_with_agent_can_email_alerts()
    {
        Assert.True(Core.Capabilities.ReplicationCapabilities.CanEmailAlerts(TestData.Server() with { HostPlatform = "Windows" }).IsSupported);
    }

    [Fact]
    public void Linux_and_editions_without_agent_cannot()
    {
        var linux = Core.Capabilities.ReplicationCapabilities.CanEmailAlerts(TestData.Server() with { HostPlatform = "Linux" });
        var express = Core.Capabilities.ReplicationCapabilities.CanEmailAlerts(TestData.Server(EngineEdition.Express) with { AgentState = AgentServiceState.NotAvailable });

        Assert.False(linux.IsSupported);
        Assert.Contains("Linux", linux.Reason);
        Assert.False(express.IsSupported);
        Assert.Contains("no SQL Server Agent", express.Reason);
    }
}
