using SqlServerReplicator.Core.Models;

namespace SqlServerReplicator.Core.Scripting;

/// <summary>Which registered server a script step runs on.</summary>
public sealed record ScriptTarget(Guid ServerId, string DisplayName, string Address)
{
    public static ScriptTarget For(ServerRegistration server) => new(server.Id, server.EffectiveName, server.Address);
}
