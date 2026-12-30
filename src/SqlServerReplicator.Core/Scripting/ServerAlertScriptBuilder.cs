using SqlServerReplicator.Core.Alerts;

namespace SqlServerReplicator.Core.Scripting;

/// <summary>The replication alerts SQL Server Agent can email, grouped the way a person thinks of them.</summary>
public enum ServerAlertKind
{
    AgentFailure,
    AgentRetry,
    DelayAboveThreshold,
    SubscriptionExpiring,
    ExpiredSubscriptionDropped,
    ValidationFailed,
    SlowMerge,
}

/// <summary>
/// One kind of alert: the error messages that raise it (SQL Server defines the predefined
/// replication alerts by message number) and how to describe it.
/// </summary>
public sealed record ServerAlertDefinition(
    ServerAlertKind Kind,
    IReadOnlyList<(int MessageId, string Name)> Messages,
    string Title,
    string Description,
    bool OnByDefault);

public static class ServerAlertCatalog
{
    public static IReadOnlyList<ServerAlertDefinition> All { get; } =
    [
        new(ServerAlertKind.AgentFailure, [(14151, "Replication: agent failure")],
            "An agent fails", "A Snapshot, Log Reader, Distribution or Merge Agent stopped with an error.", true),
        new(ServerAlertKind.AgentRetry, [(14152, "Replication: agent retry")],
            "An agent retries", "An agent hit an error and is trying again. Can be frequent on unreliable networks.", false),
        new(ServerAlertKind.DelayAboveThreshold, [(14161, "Replication Warning: Transactional replication latency (Threshold: latency)")],
            "Delay is above the threshold", "Changes take longer than the publication's delay threshold (30 seconds unless changed) to reach a subscriber.", true),
        new(ServerAlertKind.SubscriptionExpiring, [(14160, "Replication Warning: Subscription expiration (Threshold: expiration)")],
            "A subscription is about to expire", "A subscriber hasn't synchronized for most of its retention period and will soon need reinitializing.", true),
        new(ServerAlertKind.ExpiredSubscriptionDropped, [(14157, "Replication: expired subscription dropped")],
            "An expired subscription was removed", "A subscriber didn't synchronize within the retention period, so its subscription was removed.", true),
        new(ServerAlertKind.ValidationFailed, [(20574, "Replication: Subscriber has failed data validation")],
            "Data validation failed", "A subscriber's data didn't match the publisher when validated.", true),
        new(ServerAlertKind.SlowMerge,
        [
            (14162, "Replication Warning: Long merge over LAN connection (Threshold: mergefastrunduration)"),
            (14163, "Replication Warning: Long merge over dialup connection (Threshold: mergeslowrunduration)"),
            (14164, "Replication Warning: Slow merge over LAN connection (Threshold: mergefastrunspeed)"),
            (14165, "Replication Warning: Slow merge over dialup connection (Threshold: mergeslowrunspeed)"),
        ], "Merge runs slowly", "A merge that runs on a schedule took longer than its threshold (10 minutes unless changed), or a merge moved rows more slowly than a speed set in Replication Monitor.", false),
    ];

    public static ServerAlertDefinition Get(ServerAlertKind kind) => All.Single(a => a.Kind == kind);
}

/// <summary>The SMTP account SQL Server's Database Mail sends with.</summary>
public sealed record DatabaseMailAccount
{
    public required string MailServer { get; init; }
    public int Port { get; init; } = 587;
    public bool EnableSsl { get; init; } = true;
    public required string FromAddress { get; init; }
    public string DisplayName { get; init; } = "SQL Server replication";

    /// <summary>Empty to send without signing in.</summary>
    public string? UserName { get; init; }

    public string? Password { get; init; }
}

/// <summary>Email alerts from SQL Server Agent on one server.</summary>
public sealed record ServerAlertRequest
{
    public const string DefaultProfileName = "SQL Server Replicator alerts";
    public const string DefaultOperatorName = "Replication administrators";

    public required ScriptTarget Server { get; init; }

    /// <summary>
    /// The Database Mail profile SQL Server Agent already sends with. When set, that profile is
    /// kept and <see cref="Account"/> is not needed; otherwise a profile is created and Agent uses it.
    /// </summary>
    public string? ExistingAgentProfile { get; init; }

    public DatabaseMailAccount? Account { get; init; }
    public string ProfileName { get; init; } = DefaultProfileName;
    public string OperatorName { get; init; } = DefaultOperatorName;
    public required string OperatorEmail { get; init; }
    public IReadOnlyCollection<ServerAlertKind> Alerts { get; init; } = [];

    /// <summary>
    /// Distribution databases on this server. The delay, expiration and slow merge warnings are raised only
    /// for publications whose threshold is set to alert, so those thresholds are switched on here.
    /// </summary>
    public IReadOnlyList<string> DistributionDatabases { get; init; } = [];

    /// <summary>Agent waits this long before raising the same alert again, so a retrying agent doesn't flood the inbox.</summary>
    public int DelayBetweenResponsesSeconds { get; init; } = 300;

    public bool SendTestEmail { get; init; }

    public string AgentProfile => ExistingAgentProfile ?? ProfileName;
}

/// <summary>
/// Sets up SQL Server Agent to email replication alerts: Database Mail, an operator, and the
/// predefined replication alerts with an email notification. The emails come from the server
/// itself, so they arrive even when this app isn't running.
/// </summary>
public static class ServerAlertScriptBuilder
{
    /// <summary>sysoperators.email_address is nvarchar(100).</summary>
    public const int MaxOperatorEmailLength = 100;

    public static IReadOnlyList<string> Validate(ServerAlertRequest r)
    {
        var errors = new List<string>();
        var recipients = EmailSettings.SplitAddresses(r.OperatorEmail);
        if (recipients.Count == 0)
        {
            errors.Add("Enter at least one address to send alerts to.");
        }
        else if (recipients.FirstOrDefault(a => !EmailSettings.IsValidAddress(a)) is { } invalid)
        {
            errors.Add($"'{invalid}' isn't an email address.");
        }
        else if (OperatorEmail(r).Length > MaxOperatorEmailLength)
        {
            errors.Add($"SQL Server Agent keeps at most {MaxOperatorEmailLength} characters of addresses per operator. Use fewer addresses, or a group address.");
        }

        if (r.Alerts.Count == 0)
        {
            errors.Add("Choose at least one alert.");
        }

        if (string.IsNullOrWhiteSpace(r.OperatorName))
        {
            errors.Add("Enter a name for the operator.");
        }

        if (r.ExistingAgentProfile is null)
        {
            if (r.Account is not { } account)
            {
                errors.Add("Enter the mail server SQL Server sends alerts with.");
            }
            else
            {
                if (string.IsNullOrWhiteSpace(account.MailServer))
                {
                    errors.Add("Enter the mail server.");
                }

                if (account.Port is < 1 or > 65535)
                {
                    errors.Add("The port must be a number from 1 to 65535.");
                }

                if (!EmailSettings.IsValidAddress(account.FromAddress))
                {
                    errors.Add("Enter the address the emails are sent from.");
                }

                if (!string.IsNullOrWhiteSpace(account.UserName) && string.IsNullOrEmpty(account.Password))
                {
                    errors.Add("Enter the password for the mail server, or clear the user name to send without signing in.");
                }
            }
        }

        return errors;
    }

    public static ReplicationScript Build(IEnumerable<ServerAlertRequest> requests)
    {
        var list = requests.ToList();
        return new ReplicationScript(
            list.Count == 1 ? $"Set up email alerts on {list[0].Server.DisplayName}" : $"Set up email alerts on {list.Count} servers",
            list.SelectMany(BuildSteps));
    }

    public static IReadOnlyList<ScriptStep> BuildSteps(ServerAlertRequest r)
    {
        if (Validate(r) is { Count: > 0 } errors)
        {
            throw new ArgumentException(string.Join(" ", errors), nameof(r));
        }

        var steps = new List<ScriptStep>
        {
            StepFactory.Sql(r.Server, "master", "Turn on Database Mail", EnableDatabaseMail),
        };

        if (r.ExistingAgentProfile is null)
        {
            steps.Add(MailAccountStep(r));
            steps.Add(AgentProfileStep(r));
        }

        steps.Add(StepFactory.Sql(r.Server, "msdb", $"Create the operator '{r.OperatorName}' ({OperatorEmail(r)})", OperatorSql(r)));
        steps.Add(StepFactory.Sql(r.Server, "msdb", $"Email {DescribeCount(r.Alerts.Count)} to '{r.OperatorName}'", AlertsSql(r)));

        foreach (var database in r.Alerts.Any(NeedsThreshold) ? r.DistributionDatabases : [])
        {
            // One publication SQL Server refuses must not keep the other servers from getting their alerts.
            steps.Add(StepFactory.Sql(r.Server, database, $"Raise the {DescribeThresholds(r.Alerts)} for every publication in {database}",
                ThresholdsSql(r.Alerts), continueOnError: true));
        }

        if (r.SendTestEmail)
        {
            steps.Add(StepFactory.Exec(r.Server, "msdb", $"Send a test email to {OperatorEmail(r)}",
                new ProcCall("dbo.sp_send_dbmail")
                    .Arg("profile_name", r.AgentProfile)
                    .Arg("recipients", OperatorEmail(r))
                    .Arg("subject", $"Replication alerts from {r.Server.DisplayName} are set up")
                    .Arg("body", $"This is a test from SQL Server Database Mail on {r.Server.DisplayName}, sent while setting up replication alerts with SQL Server Replicator.\n\n" +
                                 "If you can read it, SQL Server Agent can email you when replication needs attention.")));
        }

        return steps;
    }

    /// <summary>Stops emailing replication alerts from a server: the operator and its notifications are removed. Database Mail stays as it is.</summary>
    public static ReplicationScript Remove(ScriptTarget server, string operatorName = ServerAlertRequest.DefaultOperatorName) =>
        new($"Stop email alerts on {server.DisplayName}",
        [
            StepFactory.Sql(server, "msdb", $"Remove the operator '{operatorName}' and its alert notifications",
                $"IF EXISTS (SELECT 1 FROM dbo.sysoperators WHERE name = {TSql.Literal(operatorName)})\n" +
                $"    EXEC dbo.sp_delete_operator @name = {TSql.Literal(operatorName)};\n" +
                "ELSE\n" +
                "    PRINT N'The operator was already removed.';"),
        ]);

    /// <summary>The addresses as SQL Server Agent stores them: separated by semicolons.</summary>
    public static string OperatorEmail(ServerAlertRequest r) => string.Join(";", EmailSettings.SplitAddresses(r.OperatorEmail));

    /// <summary>Turns on the Database Mail extended procedures, showing advanced options only for as long as needed.</summary>
    private const string EnableDatabaseMail =
        "IF (SELECT CONVERT(int, value_in_use) FROM sys.configurations WHERE name = N'Database Mail XPs') = 0\n" +
        "BEGIN\n" +
        "    DECLARE @advanced int = (SELECT CONVERT(int, value_in_use) FROM sys.configurations WHERE name = N'show advanced options');\n" +
        "    IF @advanced = 0\n" +
        "    BEGIN\n" +
        "        EXEC sys.sp_configure N'show advanced options', 1;\n" +
        "        RECONFIGURE;\n" +
        "    END\n" +
        "    EXEC sys.sp_configure N'Database Mail XPs', 1;\n" +
        "    RECONFIGURE;\n" +
        "    IF @advanced = 0\n" +
        "    BEGIN\n" +
        "        EXEC sys.sp_configure N'show advanced options', 0;\n" +
        "        RECONFIGURE;\n" +
        "    END\n" +
        "END\n" +
        "ELSE\n" +
        "    PRINT N'Database Mail is already on.';";

    private static ScriptStep MailAccountStep(ServerAlertRequest r)
    {
        var a = r.Account!;
        var signsIn = !string.IsNullOrWhiteSpace(a.UserName);
        ProcCall Account(string procedure, bool update)
        {
            var call = new ProcCall(procedure);
            if (update)
            {
                call.Raw("account_id", "@account_id");
            }

            call.Arg("account_name", r.ProfileName)
                .Arg("email_address", a.FromAddress.Trim())
                .Arg("display_name", a.DisplayName)
                .Arg("description", "Sends replication alerts from SQL Server Agent. Set up by SQL Server Replicator.")
                .Arg("mailserver_name", a.MailServer.Trim());
            if (update)
            {
                call.Arg("mailserver_type", "SMTP");
            }

            call.Arg("port", a.Port)
                .Arg("username", signsIn ? a.UserName!.Trim() : null)
                .Secret("password", signsIn ? a.Password : null, "mail server password")
                .Bit("use_default_credentials", false)
                .Bit("enable_ssl", a.EnableSsl);
            return call;
        }

        var profile = TSql.Literal(r.ProfileName);
        return StepFactory.Build(r.Server, "msdb", $"Create the Database Mail profile '{r.ProfileName}' ({a.MailServer.Trim()}:{a.Port})",
        [
            $"DECLARE @account_id int = (SELECT account_id FROM dbo.sysmail_account WHERE name = {profile});\n" +
            "IF @account_id IS NULL",
            Account("dbo.sysmail_add_account_sp", update: false),
            "ELSE",
            Account("dbo.sysmail_update_account_sp", update: true),
            $"IF NOT EXISTS (SELECT 1 FROM dbo.sysmail_profile WHERE name = {profile})\n" +
            $"    EXEC dbo.sysmail_add_profile_sp @profile_name = {profile}, @description = N'Replication alerts from SQL Server Agent. Set up by SQL Server Replicator.';\n" +
            "IF NOT EXISTS (SELECT 1 FROM dbo.sysmail_profileaccount AS pa\n" +
            "               JOIN dbo.sysmail_profile AS p ON p.profile_id = pa.profile_id\n" +
            "               JOIN dbo.sysmail_account AS a ON a.account_id = pa.account_id\n" +
            $"               WHERE p.name = {profile} AND a.name = {profile})\n" +
            $"    EXEC dbo.sysmail_add_profileaccount_sp @profile_name = {profile}, @account_name = {profile}, @sequence_number = 1;",
        ]);
    }

    /// <summary>
    /// Points SQL Server Agent at the profile. On Windows Agent keeps it in the registry, which
    /// <c>sp_set_sqlagent_properties</c> writes; SQL Server on Linux reads it from mssql.conf instead
    /// (and fails on the procedure), so there the step says which command to run.
    /// </summary>
    private static ScriptStep AgentProfileStep(ServerAlertRequest r) =>
        StepFactory.Build(r.Server, "msdb", $"Have SQL Server Agent send mail with '{r.ProfileName}'",
        [
            "DECLARE @platform nvarchar(256) = N'Windows';\n" +
            "IF OBJECT_ID(N'sys.dm_os_host_info') IS NOT NULL\n" +
            "    EXEC sys.sp_executesql N'SELECT @p = host_platform FROM sys.dm_os_host_info;', N'@p nvarchar(256) OUTPUT', @p = @platform OUTPUT;\n" +
            "IF @platform = N'Windows'",
            new ProcCall("dbo.sp_set_sqlagent_properties")
                .Bit("email_save_in_sent_folder", true)
                .Bit("use_databasemail", true)
                .Arg("databasemail_profile", r.ProfileName),
            "ELSE\n" +
            $"    PRINT N'SQL Server on Linux reads this setting from mssql.conf. Run: sudo /opt/mssql/bin/mssql-conf set sqlagent.databasemailprofile \"{r.ProfileName.Replace("'", "''")}\", then restart SQL Server.';",
        ]);

    private static string OperatorSql(ServerAlertRequest r)
    {
        var name = TSql.Literal(r.OperatorName.Trim());
        var email = TSql.Literal(OperatorEmail(r));
        return $"IF EXISTS (SELECT 1 FROM dbo.sysoperators WHERE name = {name})\n" +
               $"    EXEC dbo.sp_update_operator @name = {name}, @enabled = 1, @email_address = {email};\n" +
               "ELSE\n" +
               $"    EXEC dbo.sp_add_operator @name = {name}, @enabled = 1, @email_address = {email};";
    }

    /// <summary>
    /// Turns each alert on and adds an email notification. Alerts are found by message number,
    /// because their names depend on the server's language; a missing one is created.
    /// </summary>
    private static string AlertsSql(ServerAlertRequest r)
    {
        var op = TSql.Literal(r.OperatorName.Trim());
        var delay = r.DelayBetweenResponsesSeconds;
        var sql = new System.Text.StringBuilder("DECLARE @alert sysname, @method tinyint;\n");
        foreach (var (messageId, defaultName) in ServerAlertCatalog.All.Where(a => r.Alerts.Contains(a.Kind)).SelectMany(a => a.Messages))
        {
            sql.Append(
                $"\n-- {defaultName}\n" +
                $"SET @alert = (SELECT TOP (1) name FROM dbo.sysalerts WHERE message_id = {messageId} ORDER BY id);\n" +
                "IF @alert IS NULL\n" +
                "BEGIN\n" +
                $"    SET @alert = {TSql.Literal(defaultName)};\n" +
                $"    EXEC dbo.sp_add_alert @name = @alert, @message_id = {messageId}, @enabled = 1, @delay_between_responses = {delay}, @include_event_description_in = 1;\n" +
                "END\n" +
                "ELSE\n" +
                $"    EXEC dbo.sp_update_alert @name = @alert, @enabled = 1, @delay_between_responses = {delay}, @include_event_description_in = 1;\n" +
                "SET @method = (SELECT n.notification_method FROM dbo.sysnotifications AS n\n" +
                "               JOIN dbo.sysalerts AS a ON a.id = n.alert_id\n" +
                "               JOIN dbo.sysoperators AS o ON o.id = n.operator_id\n" +
                $"               WHERE a.name = @alert AND o.name = {op});\n" +
                "IF @method IS NULL\n" +
                $"    EXEC dbo.sp_add_notification @alert_name = @alert, @operator_name = {op}, @notification_method = 1;\n" +
                "ELSE IF @method & 1 = 0\n" +
                "BEGIN\n" +
                "    SET @method = @method | 1;\n" +
                $"    EXEC dbo.sp_update_notification @alert_name = @alert, @operator_name = {op}, @notification_method = @method;\n" +
                "END\n");
        }

        return sql.ToString().TrimEnd();
    }

    /// <summary>How long a merge may take before it counts as slow, unless someone chose a time in Replication Monitor.</summary>
    public const int SlowMergeSeconds = 600;

    /// <summary>The same for subscribers on a slow connection (dial-up, in SQL Server's words).</summary>
    public const int SlowMergeSecondsOnSlowConnections = 1800;

    /// <summary>These alerts are raised only for publications whose threshold says so, at the distributor.</summary>
    public static bool NeedsThreshold(ServerAlertKind kind) =>
        kind is ServerAlertKind.DelayAboveThreshold or ServerAlertKind.SubscriptionExpiring or ServerAlertKind.SlowMerge;

    /// <summary>
    /// Sets "alert" on the thresholds of every publication in the distribution database. Which ones a
    /// publication has depends on its type (msdb.dbo.MSreplmonthresholdmetrics), and SQL Server refuses the others:
    /// 1 expiration and 2 latency for transactional (only 1 for snapshot); 4 expiration, 5 and 6 run time on slow and
    /// fast connections, 7 and 8 rows per second on fast and slow connections for merge. Publishers are named
    /// through MSreplservers where it exists (newer versions) and sys.servers otherwise.
    /// </summary>
    private static string ThresholdsSql(IReadOnlyCollection<ServerAlertKind> alerts)
    {
        static string Change(int metric, string value = "") =>
            "EXEC sys.sp_replmonitorchangepublicationthreshold @publisher = @publisher, @publisher_db = @publisher_db, @publication = @publication, " +
            $"@metric_id = {metric}, {value}@shouldalert = 1;\n";

        var calls = new System.Text.StringBuilder();
        if (alerts.Contains(ServerAlertKind.SubscriptionExpiring))
        {
            calls.Append(
                "        IF @type = 2\n" +
                "            " + Change(4) +
                "        ELSE\n" +
                "            " + Change(1));
        }

        if (alerts.Contains(ServerAlertKind.DelayAboveThreshold))
        {
            calls.Append(
                "        IF @type = 0\n" +
                "            " + Change(2));
        }

        if (alerts.Contains(ServerAlertKind.SlowMerge))
        {
            // SQL Server has no values of its own for these. The time is a safe choice only for Merge Agents that
            // start and finish: a continuous one counts as a single run that never ends, so it would always be "slow".
            // (Jobs of pull subscriptions are at the subscriber, where this can't see them.) A good speed depends on
            // the rows and the network, so only one that somebody chose is used.
            string UseValue(int metric, int? seconds) =>
                $"            SET @value = (SELECT CONVERT(int, value) FROM dbo.MSpublicationthresholds WHERE publication_id = @id AND metric_id = {metric});\n" +
                (seconds is null ? string.Empty : $"            IF @value IS NULL AND @scheduled = 1 SET @value = {seconds};\n") +
                "            IF @value IS NOT NULL\n" +
                "                " + Change(metric, "@value = @value, ");

            calls.Append(
                "        IF @type = 2\n" +
                "        BEGIN\n" +
                "            SELECT @scheduled = CASE WHEN COUNT(*) > 0 AND COUNT(*) = SUM(CASE WHEN s.command NOT LIKE N'%-Continuous%' THEN 1 ELSE 0 END) THEN 1 ELSE 0 END\n" +
                "            FROM @publications AS p\n" +
                "            JOIN dbo.MSmerge_agents AS a ON a.publisher_id = p.publisher_id AND a.publisher_db = p.publisher_db AND a.publication = p.publication\n" +
                "            LEFT JOIN msdb.dbo.sysjobsteps AS s ON s.job_id = a.job_id AND s.subsystem = N'Merge'\n" +
                "            WHERE p.publication_id = @id;\n" +
                UseValue(6, SlowMergeSeconds) +
                UseValue(5, SlowMergeSecondsOnSlowConnections) +
                UseValue(7, null) +
                UseValue(8, null) +
                "            IF NOT EXISTS (SELECT 1 FROM dbo.MSpublicationthresholds WHERE publication_id = @id AND metric_id BETWEEN 5 AND 8 AND isenabled = 1 AND shouldalert = 1)\n" +
                "                PRINT N'No slow merge warning for ' + @publication + N': it has no Merge Agents on a schedule, or some run continuously or at the subscriber, and then the length of a run says nothing. Set a merge speed for it in Replication Monitor, then set up the alerts again.';\n" +
                "        END;\n");
        }

        return
            "DECLARE @publications TABLE (publication_id int, publisher_id int, publisher sysname, publisher_db sysname, publication sysname, publication_type int);\n" +
            "IF OBJECT_ID(N'dbo.MSreplservers') IS NOT NULL\n" +
            "    INSERT @publications SELECT p.publication_id, p.publisher_id, s.srvname, p.publisher_db, p.publication, p.publication_type\n" +
            "    FROM dbo.MSpublications AS p JOIN dbo.MSreplservers AS s ON s.srvid = p.publisher_id;\n" +
            "ELSE\n" +
            "    INSERT @publications SELECT p.publication_id, p.publisher_id, s.name, p.publisher_db, p.publication, p.publication_type\n" +
            "    FROM dbo.MSpublications AS p JOIN sys.servers AS s ON s.server_id = p.publisher_id;\n" +
            "DECLARE @id int, @publisher sysname, @publisher_db sysname, @publication sysname, @type int, @value int, @scheduled bit, @refused nvarchar(1500);\n" +
            "DECLARE publications CURSOR LOCAL FAST_FORWARD FOR SELECT publication_id, publisher, publisher_db, publication, publication_type FROM @publications;\n" +
            "OPEN publications;\n" +
            "FETCH NEXT FROM publications INTO @id, @publisher, @publisher_db, @publication, @type;\n" +
            "WHILE @@FETCH_STATUS = 0\n" +
            "BEGIN\n" +
            "    BEGIN TRY\n" +
            calls +
            "    END TRY\n" +
            "    BEGIN CATCH\n" +
            "        SET @refused = CONCAT(@refused + N' ', @publication, N' (', @publisher_db, N'): ', ERROR_MESSAGE());\n" +
            "    END CATCH;\n" +
            "    FETCH NEXT FROM publications INTO @id, @publisher, @publisher_db, @publication, @type;\n" +
            "END\n" +
            "CLOSE publications;\n" +
            "DEALLOCATE publications;\n" +
            "IF @refused IS NOT NULL\n" +
            "    RAISERROR(N'These publications raise no warning yet; the others do. %s', 16, 1, @refused);";
    }

    private static string DescribeCount(int count) => count == 1 ? "1 kind of replication alert" : $"{count} kinds of replication alerts";

    private static string DescribeThresholds(IReadOnlyCollection<ServerAlertKind> alerts)
    {
        var names = new[]
            {
                (Kind: ServerAlertKind.DelayAboveThreshold, Name: "delay"),
                (Kind: ServerAlertKind.SubscriptionExpiring, Name: "expiration"),
                (Kind: ServerAlertKind.SlowMerge, Name: "slow merge"),
            }
            .Where(t => alerts.Contains(t.Kind))
            .Select(t => t.Name)
            .ToList();
        return names.Count == 1 ? $"{names[0]} warning" : $"{string.Join(", ", names.SkipLast(1))} and {names[^1]} warnings";
    }
}
