using System.Security.Authentication;
using Microsoft.Data.SqlClient;

namespace SqlServerReplicator.SqlServer;

/// <summary>Turns SQL Server and network errors into messages a non-specialist can act on.</summary>
public static class SqlErrorTranslator
{
    public static string ToFriendlyMessage(Exception exception)
    {
        if (exception is OperationCanceledException)
        {
            return "The operation was cancelled.";
        }

        var message = exception.Message;
        if (exception is SqlException sql)
        {
            var hint = HintFor(sql);
            return hint is null ? message : $"{hint}\n\nDetails: {message}";
        }

        if (IsUntrustedCertificate(exception))
        {
            return $"{CertificateHint}\n\nDetails: {message}";
        }

        return message;
    }

    /// <summary>
    /// The connection is encrypted but this computer doesn't trust the server's certificate: typical of a server with
    /// its own self-signed certificate, such as a new SQL Server on a developer's computer.
    /// </summary>
    public static bool IsUntrustedCertificate(Exception exception) =>
        exception is AuthenticationException ||
        exception.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase) ||
        (exception.InnerException is { } inner && IsUntrustedCertificate(inner));

    private const string CertificateHint =
        "The server's security certificate isn't trusted by this computer. Turn on \"Trust the server certificate\" in the server's connection security settings, or install a certificate from a trusted authority on the server.";

    private const string NetworkHint =
        "Couldn't reach the server. Check the server name, that SQL Server is running, that TCP/IP is enabled, and that the firewall allows the connection (port 1433 by default).";

    private static string? HintFor(SqlException sql)
    {
        if (sql.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase))
        {
            return CertificateHint;
        }

        if (sql.Message.Contains("network-related or instance-specific", StringComparison.OrdinalIgnoreCase))
        {
            return NetworkHint;
        }

        return sql.Number switch
        {
            18456 => "Login failed. Check the user name and password, or that your Windows account has a login on this server.",
            18452 => "This login is from an untrusted domain. Use a SQL Server login, or connect from a computer in a trusted domain.",
            4060 => "The database couldn't be opened. It may not exist, or your login may not have access to it.",
            1205 => "SQL Server stopped this to end a deadlock: another session needed the same data at the same moment. Nothing is wrong with your setup. Try again.",
            -2 => "The server didn't respond in time. It may be busy, or a firewall may be dropping the connection.",
            2 or 35 or 53 or 26 or 40 or 10060 or 10061 or 11001 or -1 => NetworkHint,
            229 or 230 or 262 or 297 or 300 or 15247 or 15151 =>
                "Your login doesn't have permission for this. Ask an administrator for the required role (usually sysadmin for distribution, db_owner for publishing).",
            14262 => "The SQL Server Agent job wasn't found. The agent may have been removed, or it runs on a different server.",
            22022 => AgentHint(sql.Message),
            20036 or 20028 or 14071 or 14114 =>
                "This server isn't set up for replication yet (no distributor). Run \"Set up distribution\" first.",
            14013 or 14012 => "This database isn't enabled for publishing.",
            14016 => "A publication with this name already exists in the database. Choose another name.",
            14058 => "This subscription already exists.",
            3201 or 3202 or 3203 or 3271 or 3078 or 22048 or 22049 => BackupHint(sql.Message),
            21010 => "Replication can't connect because the server name doesn't match @@SERVERNAME. Register the server with its real name (not an IP address or alias).",
            _ => null,
        };
    }

    /// <summary>Why SQL Server couldn't write or read a backup file: the reason is in the Windows error that comes with it.</summary>
    internal static string? BackupHint(string message)
    {
        // "Operating system error 5(Access is denied.)" from BACKUP, "returned error 5, 'Access is denied.'" from the folder procedures.
        bool Has(string text) => message.Contains(text, StringComparison.OrdinalIgnoreCase);
        bool Code(params ReadOnlySpan<int> codes)
        {
            foreach (var code in codes)
            {
                if (Has($"error {code}(") || Has($"error {code},"))
                {
                    return true;
                }
            }

            return false;
        }

        return true switch
        {
            _ when Code(5, 65, 1326) =>
                @"SQL Server isn't allowed to use this folder. It's SQL Server's own Windows account that needs to read and write there, not yours: usually NT SERVICE\MSSQLSERVER for a folder on the server, and the server's computer account (DOMAIN\SERVER$) for a network folder.",
            _ when Code(51, 53, 64, 67) =>
                "The server can't reach the network folder. Check its name, and that the other computer is on and reachable from the server.",
            _ when Code(3, 21) => "The folder doesn't exist on the server.",
            _ when Code(161) => "The folder's name isn't valid.",
            _ when Code(2) => "The backup file isn't there any more.",
            _ when Code(112) => "The disk with the backup folder is full. Free some space, or keep backups for fewer days.",
            _ when Code(86) || Has("(403)") || Has("credential") =>
                "The cloud storage didn't accept the key the server has for it. It may be missing, expired or without permission to write. Save a new key by editing the backup plan.",
            _ when Has("(404)") => "The container, bucket or file isn't there.",
            _ => null,
        };
    }

    /// <summary>Error 22022 covers every refusal from SQL Server Agent; the message says which one.</summary>
    internal static string? AgentHint(string message)
    {
        if (message.Contains("SQLServerAgent is not currently running", StringComparison.OrdinalIgnoreCase))
        {
            return "SQL Server Agent isn't running on this server. Start the \"SQL Server Agent\" service and try again.";
        }

        if (message.Contains("already running", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("pending request", StringComparison.OrdinalIgnoreCase))
        {
            return "This agent is already running or about to start. Refresh to see its latest status.";
        }

        if (message.Contains("not currently running", StringComparison.OrdinalIgnoreCase))
        {
            return "This agent isn't running, so there's nothing to stop. Refresh to see its latest status.";
        }

        return null;
    }
}
