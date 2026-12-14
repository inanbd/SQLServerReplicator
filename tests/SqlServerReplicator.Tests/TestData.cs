using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;

namespace SqlServerReplicator.Tests;

internal static class TestData
{
    public static ScriptTarget Target(string name = "SQL01") => new(Guid.NewGuid(), name, name);

    public static ServerInfo Server(
        EngineEdition edition = EngineEdition.Enterprise,
        string name = "SQL01",
        int major = 16,
        bool sysAdmin = true,
        AgentServiceState agent = AgentServiceState.Running,
        DistributorInfo? distributor = null,
        params DatabaseInfo[] databases) => new()
    {
        ServerName = name,
        PropertyServerName = name,
        ProductVersion = $"{major}.0.1000.0",
        MajorVersion = major,
        Edition = ProductNames.ForEdition(edition),
        EngineEdition = edition,
        IsSysAdmin = sysAdmin,
        AgentState = agent,
        ReplicationInstalled = true,
        Distributor = distributor ?? DistributorInfo.None,
        Databases = databases,
    };

    public static DatabaseInfo Database(string name, string recovery = "FULL", bool published = false, bool ownerValid = true) =>
        new(name, 5, false, "ONLINE", recovery, false, published, false, false, false, ownerValid, 160);

    public static TableInfo Table(string schema, string name, bool primaryKey = true) =>
        new(schema, name, primaryKey, 10, false, false, false, false, false, false);

    public static ArticleSelection Article(string schema, string table) => new(schema, table);
}
