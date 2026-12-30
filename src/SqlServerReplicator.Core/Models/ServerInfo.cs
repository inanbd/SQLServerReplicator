namespace SqlServerReplicator.Core.Models;

/// <summary>Values of <c>SERVERPROPERTY('EngineEdition')</c>.</summary>
public enum EngineEdition
{
    Unknown = 0,
    Personal = 1,
    Standard = 2,
    /// <summary>Enterprise, Developer and Evaluation editions.</summary>
    Enterprise = 3,
    Express = 4,
    AzureSqlDatabase = 5,
    AzureSynapse = 6,
    AzureManagedInstance = 8,
    AzureSqlEdge = 9,
    AzureSynapseServerless = 11,
}

public enum AgentServiceState
{
    Unknown,
    Running,
    Stopped,
    /// <summary>The edition has no SQL Server Agent (Express, Azure SQL Database).</summary>
    NotAvailable,
}

/// <summary>Result of <c>sp_get_distributor</c> plus the distribution databases hosted locally.</summary>
public sealed record DistributorInfo(
    bool IsInstalled,
    string? DistributorServer,
    bool HasDistributionDatabase,
    bool IsDistributionPublisher,
    bool HasRemotePublishers,
    IReadOnlyList<string> LocalDistributionDatabases)
{
    public static DistributorInfo None { get; } = new(false, null, false, false, false, []);
}

public sealed record DatabaseInfo(
    string Name,
    int DatabaseId,
    bool IsSystem,
    string State,
    string RecoveryModel,
    bool IsReadOnly,
    bool IsPublished,
    bool IsMergePublished,
    bool IsSubscribed,
    bool IsDistributor,
    bool OwnerIsValid,
    int CompatibilityLevel)
{
    public bool IsOnline => string.Equals(State, "ONLINE", StringComparison.OrdinalIgnoreCase);
    public bool IsUserDatabase => !IsSystem && !IsDistributor;
    public bool HasAnyPublication => IsPublished || IsMergePublished;

    /// <summary>What a screen reader says for the database in a list: what the row shows.</summary>
    public override string ToString() =>
        Name + (HasAnyPublication ? ", published" : string.Empty) + (IsSubscribed ? ", subscriber" : string.Empty) + $", {RecoveryModel}, {State}";
}

/// <summary>Everything the app learns about a SQL Server instance when it connects.</summary>
public sealed record ServerInfo
{
    /// <summary><c>@@SERVERNAME</c> — the name replication uses for this instance.</summary>
    public required string ServerName { get; init; }

    /// <summary><c>SERVERPROPERTY('ServerName')</c> — the actual machine\instance name.</summary>
    public required string PropertyServerName { get; init; }
    public required string ProductVersion { get; init; }
    public required int MajorVersion { get; init; }
    public string ProductLevel { get; init; } = string.Empty;
    public string? ProductUpdateLevel { get; init; }
    public required string Edition { get; init; }
    public required EngineEdition EngineEdition { get; init; }
    public bool IsSysAdmin { get; init; }
    public AgentServiceState AgentState { get; init; }

    /// <summary>Whether the replication feature is installed; <c>null</c> when it couldn't be determined.</summary>
    public bool? ReplicationInstalled { get; init; }
    public DistributorInfo Distributor { get; init; } = DistributorInfo.None;
    public IReadOnlyList<DatabaseInfo> Databases { get; init; } = [];
    public string? DefaultDataPath { get; init; }
    public string? HostPlatform { get; init; }

    public string VersionName => ProductNames.ForMajorVersion(MajorVersion);

    public bool IsAzureSqlDatabase => EngineEdition == EngineEdition.AzureSqlDatabase;

    /// <summary>The instance is its own distributor.</summary>
    public bool IsOwnDistributor =>
        Distributor.IsInstalled &&
        string.Equals(Distributor.DistributorServer, ServerName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The instance can't publish until distribution is set up: it has no distributor, or it's its own and a setup
    /// that stopped halfway left out the distribution database or the permission to publish through it.
    /// </summary>
    public bool NeedsDistribution =>
        !Distributor.IsInstalled || (IsOwnDistributor && !(Distributor.HasDistributionDatabase && Distributor.IsDistributionPublisher));

    /// <summary>The instance publishes through a distributor on another server.</summary>
    public bool UsesRemoteDistributor =>
        Distributor.IsInstalled && !IsOwnDistributor && !string.IsNullOrEmpty(Distributor.DistributorServer);

    public bool ServerNameMismatch =>
        !string.Equals(ServerName, PropertyServerName, StringComparison.OrdinalIgnoreCase);

    public DatabaseInfo? FindDatabase(string name) =>
        Databases.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));
}

public static class ProductNames
{
    public static string ForMajorVersion(int major) => major switch
    {
        <= 0 => "SQL Server",
        10 => "SQL Server 2008",
        11 => "SQL Server 2012",
        12 => "SQL Server 2014",
        13 => "SQL Server 2016",
        14 => "SQL Server 2017",
        15 => "SQL Server 2019",
        16 => "SQL Server 2022",
        17 => "SQL Server 2025",
        _ => $"SQL Server (version {major})",
    };

    public static string ForEdition(EngineEdition edition) => edition switch
    {
        EngineEdition.Standard => "Standard",
        EngineEdition.Enterprise => "Enterprise / Developer",
        EngineEdition.Express => "Express",
        EngineEdition.AzureSqlDatabase => "Azure SQL Database",
        EngineEdition.AzureManagedInstance => "Azure SQL Managed Instance",
        EngineEdition.AzureSynapse => "Azure Synapse Analytics",
        EngineEdition.AzureSqlEdge => "Azure SQL Edge",
        EngineEdition.AzureSynapseServerless => "Azure Synapse serverless",
        EngineEdition.Personal => "Personal / Desktop",
        _ => "Unknown edition",
    };
}
