using SqlServerReplicator.Core.Sync;

namespace SqlServerReplicator.App.Services;

/// <summary>Facts about the computer the app runs on, as SQL Servers see it.</summary>
public static class ThisComputer
{
    /// <summary>Whether the SQL Server runs on this computer, judged by the machine part of its server name.</summary>
    public static bool Hosts(ServerInfo info)
    {
        var name = string.IsNullOrEmpty(info.PropertyServerName) ? info.ServerName : info.PropertyServerName;
        return string.Equals(name.Split('\\')[0], Environment.MachineName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The account a SQL Server sees when the Sync Agent on this computer (a service running as the system account)
    /// signs in with Windows sign-in: NT AUTHORITY\SYSTEM on this computer, the computer's domain account on others,
    /// and none at all on other computers when this one isn't in a domain.
    /// </summary>
    public static string? AgentAccountFor(ServerInfo info) =>
        Hosts(info) ? SyncScriptBuilder.LocalSystemAccount
        : ComputerDomain.Name is { } domain ? $@"{domain}\{Environment.MachineName}$"
        : null;
}
