namespace SqlServerReplicator.Core.Models;

/// <summary>What a server's network address says about it, whichever way it was typed.</summary>
public static class ServerAddress
{
    /// <summary>Azure SQL Database's own domain in the public and the national clouds.</summary>
    private static readonly string[] AzureSqlDatabaseDomains =
    [
        ".database.windows.net",
        ".database.chinacloudapi.cn",
        ".database.usgovcloudapi.net",
        ".database.cloudapi.de",
    ];

    /// <summary>The address without <c>tcp:</c> and without the port: <c>host</c> or <c>host\instance</c>.</summary>
    public static string WithoutPort(string address)
    {
        var text = address.Trim();
        if (text.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
        {
            text = text[4..];
        }

        return text.Split(',')[0].Trim();
    }

    /// <summary>
    /// True for an address of Azure SQL Database (<c>server.database.windows.net</c>). A Managed Instance has one more
    /// part in its name (<c>instance.zone.database.windows.net</c>) and works like SQL Server.
    /// </summary>
    public static bool IsAzureSqlDatabase(string address)
    {
        var host = WithoutPort(address);
        return AzureSqlDatabaseDomains.Any(domain =>
            host.EndsWith(domain, StringComparison.OrdinalIgnoreCase) && host.IndexOf('.') == host.Length - domain.Length);
    }

    /// <summary>
    /// The name replication has to use for a subscriber: the agents connect to exactly this name. That is
    /// <c>@@SERVERNAME</c>, except at Azure SQL Database, which reports only the first part of its name; nothing outside
    /// Azure can find the server by that, so it goes by its full address.
    /// </summary>
    public static string SubscriberName(ServerRegistration server, ServerInfo info) =>
        info.IsAzureSqlDatabase ? WithoutPort(server.Address) : info.ServerName;
}
