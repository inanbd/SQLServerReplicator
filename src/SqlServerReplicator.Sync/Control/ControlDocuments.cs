using System.Text.Json;
using SqlServerReplicator.Core.Alerts;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.Sync.Control;

/// <summary>
/// Everything an agent on another server runs: its groups, the servers they use (passwords sealed
/// with the agent's key) and where to email alerts. Consoles write it as a whole, signed, with a
/// revision that only goes up; the agent applies a revision once and never goes back to an older one.
/// </summary>
public sealed record AgentConfig
{
    public required Guid AgentId { get; init; }
    public required long Revision { get; init; }
    public DateTimeOffset IssuedUtc { get; init; }

    /// <summary>Who wrote this revision, e.g. "CONTOSO\ana on WS042", for the record.</summary>
    public string? IssuedBy { get; init; }
    public IReadOnlyList<SyncGroup> Groups { get; init; } = [];
    public IReadOnlyList<ControlServer> Servers { get; init; } = [];

    /// <summary>Where the agent emails its alerts; null when it doesn't.</summary>
    public ControlAlerts? Alerts { get; init; }

    public static AgentConfig Empty(Guid agentId) => new() { AgentId = agentId, Revision = 0 };

    public SyncGroup? FindGroup(Guid groupId) => Groups.FirstOrDefault(g => g.Id == groupId);
}

/// <summary>A server in an agent's settings, with its password sealed for that agent.</summary>
public sealed record ControlServer
{
    public required Guid Id { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public required string Address { get; init; }
    public AuthenticationKind Authentication { get; init; }
    public string? UserName { get; init; }
    public EncryptionMode Encryption { get; init; } = EncryptionMode.Mandatory;
    public bool TrustServerCertificate { get; init; }
    public string? SealedPassword { get; init; }

    public static ControlServer Create(ServerRegistration server, AgentKey key, Guid agentId) => new()
    {
        Id = server.Id,
        DisplayName = server.EffectiveName,
        Address = server.Address,
        Authentication = server.Authentication,
        UserName = server.UserName,
        Encryption = server.Encryption,
        TrustServerCertificate = server.TrustServerCertificate,
        SealedPassword = string.IsNullOrEmpty(server.Password) ? null : key.Seal(server.Password, Context(agentId, server.Id)),
    };

    public ServerRegistration Open(AgentKey key, Guid agentId) => new()
    {
        Id = Id,
        DisplayName = DisplayName,
        Address = Address,
        Authentication = Authentication,
        UserName = UserName,
        Encryption = Encryption,
        TrustServerCertificate = TrustServerCertificate,
        Password = SealedPassword is null ? null : key.Unseal(SealedPassword, Context(agentId, Id)),
    };

    private static string Context(Guid agentId, Guid serverId) => $"server:{agentId:N}:{serverId:N}";
}

/// <summary>The mail server an agent emails its alerts through, with the password sealed for that agent.</summary>
public sealed record ControlAlerts
{
    public required string Host { get; init; }
    public int Port { get; init; } = 587;
    public EmailSecurity Security { get; init; } = EmailSecurity.Auto;
    public string? UserName { get; init; }
    public string? SealedPassword { get; init; }
    public required string From { get; init; }
    public required string To { get; init; }
    public bool IncludeWarnings { get; init; }
    public bool IncludeRecoveries { get; init; } = true;

    public static ControlAlerts Create(AlertPreferences preferences, AgentKey key, Guid agentId) => new()
    {
        Host = preferences.Email.Host,
        Port = preferences.Email.Port,
        Security = preferences.Email.Security,
        UserName = preferences.Email.UserName,
        SealedPassword = string.IsNullOrEmpty(preferences.Email.Password) ? null : key.Seal(preferences.Email.Password, Context(agentId)),
        From = preferences.Email.From,
        To = preferences.Email.To,
        IncludeWarnings = preferences.IncludeWarnings,
        IncludeRecoveries = preferences.IncludeRecoveries,
    };

    public EmailSettings OpenEmail(AgentKey key, Guid agentId) => new()
    {
        Host = Host,
        Port = Port,
        Security = Security,
        UserName = UserName,
        Password = SealedPassword is null ? null : key.Unseal(SealedPassword, Context(agentId)),
        From = From,
        To = To,
    };

    public AlertOptions Options => new() { IncludeWarnings = IncludeWarnings, IncludeRecoveries = IncludeRecoveries };

    private static string Context(Guid agentId) => $"mail:{agentId:N}";
}

public enum AgentCommandKind
{
    SyncNow,
    Reinitialize,
}

/// <summary>
/// A one-off request to an agent, such as "sync now". Signed like the settings; the agent refuses
/// commands that are old, from the future, or already carried out, and writes why next to the command.
/// </summary>
public sealed record AgentCommand
{
    /// <summary>How long a command stays valid; the clocks of the console and the agent may differ by up to this much.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    /// <summary>What the agent answers to a command it carried out before; nothing went wrong then.</summary>
    public const string AlreadyDone = "The agent already carried out this request.";

    public required Guid AgentId { get; init; }
    public Guid Id { get; init; } = Guid.NewGuid();
    public required DateTimeOffset IssuedUtc { get; init; }
    public required AgentCommandKind Kind { get; init; }
    public required Guid GroupId { get; init; }
    public Guid? MemberId { get; init; }
    public bool RecreateTables { get; init; }

    public bool IsCurrent(DateTimeOffset now) => IssuedUtc > now - Lifetime && IssuedUtc < now + Lifetime;
}

/// <summary>
/// A request sent to an agent and what became of it. Requests travel through the control database, so the agent's answer
/// comes after the app said it was sent.
/// </summary>
/// <param name="Refusal">Why the agent didn't carry it out; null when it did, or still can.</param>
public sealed record SentRequest(AgentCommandKind Kind, Guid GroupId, Guid? MemberId, DateTimeOffset SentUtc, string? Refusal)
{
    /// <summary>Reads the commands of the control database. The ones without the agent's signature aren't from an app, and are left out.</summary>
    public static IReadOnlyList<SentRequest> Read(IEnumerable<ControlCommandOutcome> commands, AgentKey key, Guid agentId)
    {
        var requests = new List<SentRequest>();
        foreach (var row in commands)
        {
            AgentCommand command;
            try
            {
                command = ControlDocument.Open<AgentCommand>(row.Command.Command, row.Command.Signature, key);
            }
            catch (Exception ex) when (ex is ControlSecurityException or JsonException)
            {
                continue;
            }

            if (command.AgentId == agentId)
            {
                requests.Add(new SentRequest(command.Kind, command.GroupId, command.MemberId, row.CreatedUtc, RefusalOf(row)));
            }
        }

        return requests;
    }

    private static string? RefusalOf(ControlCommandOutcome row) =>
        row.IsDone ? row.Error == AgentCommand.AlreadyDone ? null : row.Error
        : row.Age > AgentCommand.Lifetime
            ? "The agent didn't pick up the request in time, so it won't be carried out any more. " +
              "Check that the agent's server is on and can reach the control database, then ask again."
        : null;
}

/// <summary>Signs documents with an agent's key and checks them before they are used.</summary>
public static class ControlDocument
{
    public static (string Json, byte[] Signature) Sign<T>(T document, AgentKey key)
    {
        var json = JsonSerializer.Serialize(document, AgentProtocol.Json);
        return (json, key.Sign(json));
    }

    /// <summary>Checks the signature, then reads the document. Nothing unsigned is ever parsed.</summary>
    public static T Open<T>(string json, byte[]? signature, AgentKey key)
    {
        if (!key.Verify(json, signature))
        {
            throw new ControlSecurityException("The signature doesn't match: the document was changed, or signed with another agent's key.");
        }

        return JsonSerializer.Deserialize<T>(json, AgentProtocol.Json)
               ?? throw new ControlSecurityException("The document is empty.");
    }
}
