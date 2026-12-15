using System.Security.Cryptography;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.Core.Sync;

/// <summary>How a Sync Agent on another server signs in to the control database.</summary>
public enum ControlSignIn
{
    /// <summary>The agent's Windows account, e.g. the server's computer account CONTOSO\SQL01$.</summary>
    WindowsAccount,

    /// <summary>A SQL Server login made for the agent, with a generated password.</summary>
    SqlLogin,

    /// <summary>A user with a password in the control database itself (Azure SQL Database and contained databases).</summary>
    ContainedUser,
}

/// <summary>Creates the control database's tables and roles.</summary>
public sealed record ControlDatabaseRequest
{
    public required ScriptTarget Server { get; init; }
    public required string Database { get; init; }

    /// <summary>Create the database when it's missing (not possible on Azure SQL Database).</summary>
    public bool CreateDatabase { get; init; }
}

/// <summary>Registers an agent in the control database and gives it a way to sign in.</summary>
public sealed record ControlAgentRequest
{
    public required ScriptTarget Server { get; init; }
    public required string Database { get; init; }
    public required Guid AgentId { get; init; }
    public required string Name { get; init; }
    public required ControlSignIn SignIn { get; init; }

    /// <summary>The Windows account (DOMAIN\NAME$ or DOMAIN\account) or the login / user name to create.</summary>
    public required string Principal { get; init; }

    /// <summary>For <see cref="ControlSignIn.SqlLogin"/> and <see cref="ControlSignIn.ContainedUser"/>.</summary>
    public string? Password { get; init; }
}

/// <summary>
/// The control database that agents on other servers are managed through. Consoles write each
/// agent's signed settings and commands there; agents read them and write back their status, a
/// heartbeat and their recent runs. Agents only get the permissions they need for that
/// (<c>replicator_agent</c>); other people who manage agents need <c>replicator_console</c>.
/// </summary>
public static class ControlScriptBuilder
{
    public const string Schema = "replicator";
    public const string AgentsTable = "[replicator].[agents]";
    public const string StatusTable = "[replicator].[agent_status]";
    public const string CommandsTable = "[replicator].[agent_commands]";
    public const string RunsTable = "[replicator].[agent_runs]";
    public const string AgentRole = "replicator_agent";
    public const string ConsoleRole = "replicator_console";
    public const string DefaultDatabase = "ReplicatorControl";

    public static IReadOnlyList<ScriptStep> PrepareDatabase(ControlDatabaseRequest request)
    {
        var steps = new List<ScriptStep>();
        if (request.CreateDatabase)
        {
            steps.Add(SubscriptionScriptBuilder.CreateDatabaseIfMissing(request.Server, request.Database));
        }

        steps.Add(StepFactory.Sql(request.Server, request.Database, $"Create the control tables in {request.Database}", CreateTables));
        steps.Add(StepFactory.Sql(request.Server, request.Database, $"Create the roles for agents and consoles in {request.Database}", CreateRoles));
        return steps;
    }

    public static IReadOnlyList<ScriptStep> AddAgent(ControlAgentRequest request)
    {
        var name = request.Name.Trim();
        var principal = request.Principal.Trim();
        if (name.Length is 0 or > 128)
        {
            throw new ArgumentException("The agent's name must be 1 to 128 characters long.", nameof(request));
        }

        if (principal.Length is 0 or > 128)
        {
            throw new ArgumentException("The account name must be 1 to 128 characters long.", nameof(request));
        }

        if (request.SignIn != ControlSignIn.WindowsAccount && string.IsNullOrEmpty(request.Password))
        {
            throw new ArgumentException("A SQL login or contained user needs a password.", nameof(request));
        }

        var steps = new List<ScriptStep>();
        var quoted = TSql.QuoteName(principal);
        var literal = TSql.Literal(principal);
        switch (request.SignIn)
        {
            case ControlSignIn.WindowsAccount:
                steps.Add(StepFactory.Sql(request.Server, "master", $"Let {principal} sign in to {request.Server.DisplayName}",
                    $"IF SUSER_ID({literal}) IS NULL\n    CREATE LOGIN {quoted} FROM WINDOWS;"));
                break;
            case ControlSignIn.SqlLogin:
                // CREATE LOGIN takes no variables, so the password goes in through QUOTENAME: it stays a
                // parameter in the script and is never written into its text.
                steps.Add(StepFactory.Build(request.Server, "master", $"Create the SQL Server login {principal} for the agent",
                [
                    $"""
                    DECLARE @sql nvarchar(max) =
                        CASE WHEN SUSER_ID({literal}) IS NULL
                             THEN N'CREATE LOGIN {quoted.Replace("'", "''")} WITH PASSWORD = ' + QUOTENAME(@password, '''') + N', CHECK_POLICY = ON, CHECK_EXPIRATION = OFF'
                             ELSE N'ALTER LOGIN {quoted.Replace("'", "''")} WITH PASSWORD = ' + QUOTENAME(@password, '''') END;
                    EXEC (@sql);
                    """,
                ], secrets: [new ScriptSecret("@password", request.Password!, $"password of {principal}")]));
                break;
        }

        var createUser = request.SignIn switch
        {
            ControlSignIn.ContainedUser =>
                $"""
                DECLARE @sql nvarchar(max) =
                    CASE WHEN DATABASE_PRINCIPAL_ID({literal}) IS NULL
                         THEN N'CREATE USER {quoted.Replace("'", "''")} WITH PASSWORD = ' + QUOTENAME(@password, '''')
                         ELSE N'ALTER USER {quoted.Replace("'", "''")} WITH PASSWORD = ' + QUOTENAME(@password, '''') END;
                EXEC (@sql);
                """,
            _ => $"IF DATABASE_PRINCIPAL_ID({literal}) IS NULL\n    CREATE USER {quoted} FOR LOGIN {quoted};",
        };
        steps.Add(StepFactory.Build(request.Server, request.Database, $"Let {principal} use {request.Database} as an agent",
        [
            createUser,
            $"""
            IF IS_ROLEMEMBER(N'{AgentRole}', {literal}) = 0 OR IS_ROLEMEMBER(N'{AgentRole}', {literal}) IS NULL
                ALTER ROLE [{AgentRole}] ADD MEMBER {quoted};
            """,
        ], secrets: request.SignIn == ControlSignIn.ContainedUser ? [new ScriptSecret("@password", request.Password!, $"password of {principal}")] : null));

        steps.Add(StepFactory.Sql(request.Server, request.Database, $"Register the agent '{name}'",
            $"""
            IF EXISTS (SELECT 1 FROM {AgentsTable} WHERE agent_id = '{request.AgentId}')
                UPDATE {AgentsTable} SET name = {TSql.Literal(name)} WHERE agent_id = '{request.AgentId}';
            ELSE
                INSERT INTO {AgentsTable} (agent_id, name) VALUES ('{request.AgentId}', {TSql.Literal(name)});
            """));
        return steps;
    }

    /// <summary>
    /// Forgets an agent: its settings, status, commands and runs. With <paramref name="databaseUser"/>,
    /// its database user is removed too (pass it only when no other agent signs in as that user), and
    /// with <paramref name="dropSqlLogin"/> the SQL login made for it.
    /// </summary>
    public static IReadOnlyList<ScriptStep> RemoveAgent(ScriptTarget server, string database, Guid agentId, string? databaseUser, bool dropSqlLogin)
    {
        var steps = new List<ScriptStep>
        {
            StepFactory.Sql(server, database, "Remove the agent's settings, status and history",
                $"""
                DELETE FROM {RunsTable} WHERE agent_id = '{agentId}';
                DELETE FROM {CommandsTable} WHERE agent_id = '{agentId}';
                DELETE FROM {StatusTable} WHERE agent_id = '{agentId}';
                DELETE FROM {AgentsTable} WHERE agent_id = '{agentId}';
                """),
        };

        if (!string.IsNullOrWhiteSpace(databaseUser))
        {
            var literal = TSql.Literal(databaseUser.Trim());
            steps.Add(StepFactory.Sql(server, database, $"Remove the database user {databaseUser.Trim()}",
                $"""
                IF DATABASE_PRINCIPAL_ID({literal}) IS NOT NULL
                    DROP USER {TSql.QuoteName(databaseUser.Trim())};
                """, continueOnError: true));
            if (dropSqlLogin)
            {
                steps.Add(StepFactory.Sql(server, "master", $"Remove the SQL Server login {databaseUser.Trim()}",
                    $"""
                    IF SUSER_ID({literal}) IS NOT NULL
                        DROP LOGIN {TSql.QuoteName(databaseUser.Trim())};
                    """, continueOnError: true));
            }
        }

        return steps;
    }

    /// <summary>
    /// A random password for an agent's SQL login or contained user. It meets SQL Server's and Azure
    /// SQL Database's complexity rules and avoids quotes, semicolons and braces, which are awkward in
    /// connection strings and scripts. Nobody types it: it travels in the agent's package.
    /// </summary>
    public static string GeneratePassword(int length = 32)
    {
        const string lower = "abcdefghijkmnopqrstuvwxyz";
        const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string digits = "23456789";
        const string symbols = "!#%*+-?@^_~";
        const string all = lower + upper + digits + symbols;
        if (length < 12)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "Use at least 12 characters.");
        }

        var chars = new char[length];
        chars[0] = lower[RandomNumberGenerator.GetInt32(lower.Length)];
        chars[1] = upper[RandomNumberGenerator.GetInt32(upper.Length)];
        chars[2] = digits[RandomNumberGenerator.GetInt32(digits.Length)];
        chars[3] = symbols[RandomNumberGenerator.GetInt32(symbols.Length)];
        for (var i = 4; i < length; i++)
        {
            chars[i] = all[RandomNumberGenerator.GetInt32(all.Length)];
        }

        RandomNumberGenerator.Shuffle(chars.AsSpan());
        return new string(chars);
    }

    /// <summary>
    /// The address an agent on another server should use for a server this app reaches at
    /// <paramref name="address"/>: "localhost", "." and the like only work on this computer, so they
    /// become <paramref name="machineName"/>, keeping the instance name and port.
    /// </summary>
    public static string SuggestAgentAddress(string address, string machineName)
    {
        var text = address.Trim();
        var prefix = text.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase) ? text[..4] : string.Empty;
        var rest = text[prefix.Length..];
        var end = rest.IndexOfAny(['\\', ',']);
        var host = end < 0 ? rest : rest[..end];
        return host.ToLowerInvariant() is "localhost" or "." or "(local)" or "127.0.0.1" or "::1"
            ? prefix + machineName + (end < 0 ? string.Empty : rest[end..])
            : text;
    }

    /// <summary>A login name for an agent: letters, digits and underscores from its name.</summary>
    public static string SuggestLogin(string agentName)
    {
        var cleaned = new string(agentName.Where(c => char.IsAsciiLetterOrDigit(c) || c == '_').ToArray());
        return "replicator_agent_" + (cleaned.Length == 0 ? "1" : cleaned[..Math.Min(cleaned.Length, 64)]);
    }

    public const string CreateTables =
        $"""
        IF SCHEMA_ID(N'{Schema}') IS NULL EXEC (N'CREATE SCHEMA [{Schema}] AUTHORIZATION [dbo]');

        IF OBJECT_ID(N'{AgentsTable}', N'U') IS NULL
            CREATE TABLE {AgentsTable}
            (
                agent_id uniqueidentifier NOT NULL CONSTRAINT PK_agents PRIMARY KEY,
                name nvarchar(128) NOT NULL,
                created_utc datetime2(3) NOT NULL CONSTRAINT DF_agents_created DEFAULT SYSUTCDATETIME(),
                config_revision bigint NOT NULL CONSTRAINT DF_agents_revision DEFAULT 0,
                config nvarchar(max) NULL,
                config_signature varbinary(32) NULL,
                config_updated_utc datetime2(3) NULL
            );

        IF OBJECT_ID(N'{StatusTable}', N'U') IS NULL
            CREATE TABLE {StatusTable}
            (
                agent_id uniqueidentifier NOT NULL CONSTRAINT PK_agent_status PRIMARY KEY,
                machine_name nvarchar(128) NOT NULL,
                version nvarchar(64) NOT NULL,
                protocol_version int NOT NULL,
                account nvarchar(256) NOT NULL,
                started_utc datetime2(3) NOT NULL,
                heartbeat_utc datetime2(3) NOT NULL,
                applied_revision bigint NOT NULL,
                config_error nvarchar(max) NULL,
                status nvarchar(max) NULL
            );

        IF OBJECT_ID(N'{CommandsTable}', N'U') IS NULL
        BEGIN
            CREATE TABLE {CommandsTable}
            (
                id bigint IDENTITY NOT NULL CONSTRAINT PK_agent_commands PRIMARY KEY,
                agent_id uniqueidentifier NOT NULL,
                command nvarchar(max) NOT NULL,
                signature varbinary(32) NOT NULL,
                created_utc datetime2(3) NOT NULL CONSTRAINT DF_agent_commands_created DEFAULT SYSUTCDATETIME(),
                done_utc datetime2(3) NULL,
                error nvarchar(max) NULL
            );
            CREATE INDEX IX_agent_commands_pending ON {CommandsTable} (agent_id, done_utc, id);
        END;

        IF OBJECT_ID(N'{RunsTable}', N'U') IS NULL
        BEGIN
            CREATE TABLE {RunsTable}
            (
                id bigint IDENTITY NOT NULL CONSTRAINT PK_agent_runs PRIMARY KEY,
                agent_id uniqueidentifier NOT NULL,
                group_id uniqueidentifier NOT NULL,
                member_id uniqueidentifier NOT NULL,
                finished_utc datetime2(3) NOT NULL,
                run nvarchar(max) NOT NULL
            );
            CREATE INDEX IX_agent_runs_member ON {RunsTable} (agent_id, group_id, member_id, id DESC);
        END;
        """;

    public const string CreateRoles =
        $"""
        IF DATABASE_PRINCIPAL_ID(N'{AgentRole}') IS NULL CREATE ROLE [{AgentRole}];
        IF DATABASE_PRINCIPAL_ID(N'{ConsoleRole}') IS NULL CREATE ROLE [{ConsoleRole}];

        -- Agents read their settings and commands, and write their status, the commands' outcome and their runs.
        GRANT SELECT ON {AgentsTable} TO [{AgentRole}];
        GRANT SELECT, INSERT, UPDATE ON {StatusTable} TO [{AgentRole}];
        GRANT SELECT ON {CommandsTable} TO [{AgentRole}];
        GRANT UPDATE (done_utc, error) ON {CommandsTable} TO [{AgentRole}];
        GRANT SELECT, INSERT, DELETE ON {RunsTable} TO [{AgentRole}];

        -- Consoles (people who manage agents in the app) read and write everything.
        GRANT SELECT, INSERT, UPDATE, DELETE ON {AgentsTable} TO [{ConsoleRole}];
        GRANT SELECT, INSERT, UPDATE, DELETE ON {StatusTable} TO [{ConsoleRole}];
        GRANT SELECT, INSERT, UPDATE, DELETE ON {CommandsTable} TO [{ConsoleRole}];
        GRANT SELECT, INSERT, UPDATE, DELETE ON {RunsTable} TO [{ConsoleRole}];
        """;
}
