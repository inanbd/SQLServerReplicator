using System.Text.Json;
using Microsoft.Data.SqlClient;
using SqlServerReplicator.Core.Alerts;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.SqlServer;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.Sync.Control;

/// <summary>
/// An agent on another server as one console sees it: its row in the control database, the
/// settings consoles wrote for it, and its status with those settings filled in, so a change shows
/// at once even before the agent picked it up.
/// </summary>
public sealed record RemoteAgentSnapshot(ControlAgentRow Row, AgentConfig? Config, AgentStatus Status)
{
    /// <summary>The agent hasn't applied the newest settings yet.</summary>
    public bool IsApplying => Config is not null && Row.Report is { } report && report.AppliedRevision < Config.Revision;

    public bool HasReported => Row.Report is not null;

    /// <summary>
    /// Why the stored settings can't be used (they don't carry the agent's signature); null when they
    /// can. The status then shows what the agent last reported, and <see cref="ControlAgentClient.ResetAsync"/>
    /// writes new settings.
    /// </summary>
    public string? SettingsProblem { get; init; }

    /// <summary>What the agent itself last reported; null when it never did or the report can't be read. Reports aren't signed.</summary>
    public AgentStatus? Reported { get; init; }

    /// <summary>The latest requests sent to the agent, newest first.</summary>
    public IReadOnlyList<SentRequest> Requests { get; init; } = [];

    /// <summary>
    /// The latest request for a destination (or its whole group), when the agent refused it or never got it in time.
    /// Asking again settles an older refusal.
    /// </summary>
    public SentRequest? FindRefused(Guid groupId, Guid memberId) =>
        Requests.FirstOrDefault(r => r.GroupId == groupId && (r.MemberId is null || r.MemberId == memberId)) is { Refusal.Length: > 0 } latest ? latest : null;
}

/// <summary>
/// Manages an agent on another server through the control database. Settings are read, changed
/// and written back as a whole, signed with the agent's key; a write that raced another console's
/// is repeated on the newer settings. Commands are signed one by one.
/// </summary>
public sealed class ControlAgentClient(ControlDatabase control, Guid agentId, AgentKey key, string? issuedBy = null, TimeProvider? time = null)
    : ISyncAgentClient
{
    private const int MaxAttempts = 5;

    /// <summary>Requests are only kept to look back at; the agent refuses them after minutes.</summary>
    private static readonly TimeSpan CommandRetention = TimeSpan.FromDays(30);
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public Guid AgentId { get; } = agentId;
    public ControlDatabase Control { get; } = control;

    public Task<RemoteAgentSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
        CallAsync(async () =>
        {
            var row = await Control.GetAgentAsync(AgentId, cancellationToken)
                      ?? throw new AgentUnavailableException("This agent isn't in the control database any more. Someone may have removed it.");
            AgentConfig? config = null;
            string? problem = null;
            try
            {
                config = OpenConfig(row.ConfigRevision, row.Config, row.ConfigSignature);
            }
            catch (AgentRequestException ex)
            {
                problem = ex.Message;
            }

            var reported = ReadReport(row);
            var commands = await Control.GetRecentCommandsAsync(AgentId, cancellationToken);
            return new RemoteAgentSnapshot(row, config, Merge(row, config, reported))
            {
                SettingsProblem = problem,
                Reported = reported,
                Requests = SentRequest.Read(commands, key, AgentId),
            };
        });

    /// <summary>The status the agent wrote; an unreadable one counts as none.</summary>
    private static AgentStatus? ReadReport(ControlAgentRow row)
    {
        if (row.Report?.Status is not { } json)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<AgentStatus>(json, AgentProtocol.Json) is { Agent: not null, Groups: not null, Servers: not null } status &&
                   status.Groups.All(g => g is { Group: not null, Members: not null })
                ? status
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<AgentStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        (await GetSnapshotAsync(cancellationToken)).Status;

    public Task<SyncGroup> SaveGroupAsync(
        SyncGroup group, IEnumerable<ServerRegistration> servers, CancellationToken cancellationToken = default, SyncGroup? editedFrom = null)
    {
        SyncGroupRules.Validate(group);
        var sent = servers.ToList();
        foreach (var server in sent)
        {
            SyncGroupRules.CheckSignIn(server);
        }

        return CallAsync(async () =>
        {
            var saved = group;
            await ChangeAsync(config =>
            {
                var current = config.FindGroup(group.Id);
                if (editedFrom is not null)
                {
                    // On the settings as they are now, which may hold what another console changed since the edit started.
                    saved = SyncGroupMerge.Merge(editedFrom, group, current);
                    SyncGroupRules.Validate(saved);
                }

                SyncGroupRules.CheckChange(current, saved);
                var known = config.Servers.ToDictionary(s => s.Id);
                foreach (var server in sent)
                {
                    known[server.Id] = Seal(server, known.GetValueOrDefault(server.Id));
                }

                foreach (var id in saved.Members.Select(m => m.ServerId).Append(saved.SourceServerId))
                {
                    if (!known.ContainsKey(id))
                    {
                        throw new AgentRequestException("The group uses a server the agent doesn't know. Send the server with the group.");
                    }
                }

                var groups = config.Groups.Where(g => g.Id != saved.Id).Append(saved).ToList();
                return config with { Groups = groups, Servers = UsedServers(groups, known.Values) };
            }, cancellationToken);
            return saved;
        });
    }

    public Task DeleteGroupAsync(Guid groupId, CancellationToken cancellationToken = default) =>
        CallAsync(() => ChangeAsync(config =>
        {
            _ = FindGroup(config, groupId);
            var groups = config.Groups.Where(g => g.Id != groupId).ToList();
            return config with { Groups = groups, Servers = UsedServers(groups, config.Servers) };
        }, cancellationToken));

    public Task SetPausedAsync(Guid groupId, bool paused, CancellationToken cancellationToken = default) =>
        CallAsync(() => ChangeAsync(config =>
        {
            var group = FindGroup(config, groupId);
            return config with { Groups = config.Groups.Select(g => g.Id == groupId ? group with { IsPaused = paused } : g).ToList() };
        }, cancellationToken));

    public Task UpdateServerAsync(ServerRegistration server, CancellationToken cancellationToken = default)
    {
        SyncGroupRules.CheckSignIn(server);
        return CallAsync(() => ChangeAsync(config =>
        {
            var existing = config.Servers.FirstOrDefault(s => s.Id == server.Id)
                           ?? throw new AgentRequestException("No sync group uses that server.");
            return config with { Servers = config.Servers.Select(s => s.Id == server.Id ? Seal(server, existing) : s).ToList() };
        }, cancellationToken));
    }

    /// <summary>Sets or clears where the agent emails its alerts.</summary>
    public Task SetAlertsAsync(AlertPreferences? preferences, CancellationToken cancellationToken = default) =>
        CallAsync(() => ChangeAsync(config => config with
        {
            Alerts = preferences is null ? null : ControlAlerts.Create(preferences, key, AgentId),
        }, cancellationToken));

    public Task SyncNowAsync(Guid groupId, Guid? memberId = null, CancellationToken cancellationToken = default) =>
        SendCommandAsync(groupId, memberId, AgentCommandKind.SyncNow, false, cancellationToken);

    public Task ReinitializeAsync(Guid groupId, Guid memberId, bool recreateTables, CancellationToken cancellationToken = default) =>
        SendCommandAsync(groupId, memberId, AgentCommandKind.Reinitialize, recreateTables, cancellationToken);

    public Task<IReadOnlyList<SyncRunResult>> GetHistoryAsync(Guid groupId, Guid? memberId = null, int count = 50, CancellationToken cancellationToken = default) =>
        CallAsync(() => Control.GetRunsAsync(AgentId, groupId, memberId, count, cancellationToken));

    /// <summary>
    /// Writes new settings without reading the stored ones: for an agent whose stored settings don't
    /// carry its signature any more. Servers sent without a password keep the one the agent has.
    /// </summary>
    public Task ResetAsync(IReadOnlyList<SyncGroup> groups, IEnumerable<ServerRegistration> servers, AlertPreferences? alerts, CancellationToken cancellationToken = default)
    {
        foreach (var group in groups)
        {
            SyncGroupRules.Validate(group);
        }

        var sealedServers = servers.Select(s => ControlServer.Create(s, key, AgentId)).ToList();
        foreach (var id in groups.SelectMany(g => g.Members.Select(m => m.ServerId).Append(g.SourceServerId)))
        {
            if (sealedServers.All(s => s.Id != id))
            {
                throw new AgentRequestException("A group uses a server that wasn't sent with it.");
            }
        }

        var config = new AgentConfig
        {
            AgentId = AgentId,
            Revision = 0,
            Groups = groups,
            Servers = UsedServers(groups, sealedServers),
            Alerts = alerts is null ? null : ControlAlerts.Create(alerts, key, AgentId),
        };
        return CallAsync(() => ChangeAsync(_ => config, cancellationToken, readCurrent: false));
    }

    /// <summary>Writes the agent's first, empty settings, so it has something signed to start from.</summary>
    public Task InitializeAsync(CancellationToken cancellationToken = default) => CallAsync(() => ChangeAsync(config => config, cancellationToken));

    private Task SendCommandAsync(Guid groupId, Guid? memberId, AgentCommandKind kind, bool recreateTables, CancellationToken cancellationToken) =>
        CallAsync(async () =>
        {
            var row = await Control.GetAgentAsync(AgentId, cancellationToken)
                      ?? throw new AgentUnavailableException("This agent isn't in the control database any more. Someone may have removed it.");
            var config = OpenConfig(row.ConfigRevision, row.Config, row.ConfigSignature);
            var group = FindGroup(config, groupId);
            if (kind == AgentCommandKind.SyncNow && group.IsPaused)
            {
                throw new AgentRequestException($"{group.Name} is paused. Resume it to sync.");
            }

            if (memberId is { } id && group.FindMember(id) is null)
            {
                throw new AgentRequestException("That destination isn't in the group any more.");
            }

            if (kind == AgentCommandKind.SyncNow && memberId is { } paused && group.FindMember(paused) is { IsPaused: true } pausedMember)
            {
                throw new AgentRequestException($"{pausedMember.Database} is paused. Resume it to sync.");
            }

            // The agent would refuse this later, when nobody is waiting for the answer any more.
            if (kind == AgentCommandKind.SyncNow && memberId is { } stopped && group.FindMember(stopped) is { } stoppedMember &&
                ReadReport(row)?.Groups.FirstOrDefault(g => g.Group.Id == groupId)?.Members.FirstOrDefault(m => m.MemberId == stopped)
                    is { State: SyncMemberState.NeedsReinitialization })
            {
                throw new AgentRequestException($"{stoppedMember.Database} must be copied again before it can sync. Choose \"Copy the data again\".");
            }

            var command = new AgentCommand
            {
                AgentId = AgentId,
                IssuedUtc = _time.GetUtcNow(),
                Kind = kind,
                GroupId = groupId,
                MemberId = memberId,
                RecreateTables = recreateTables,
            };
            var (json, signature) = ControlDocument.Sign(command, key);
            await Control.AddCommandAsync(AgentId, json, signature, cancellationToken);
            try
            {
                // Only consoles may delete, and this is the only time one writes here.
                await Control.PruneCommandsAsync(AgentId, _time.GetUtcNow() - CommandRetention, cancellationToken);
            }
            catch (SqlException)
            {
                // The request is sent; old ones go another time.
            }
        });

    private async Task<AgentConfig> ChangeAsync(Func<AgentConfig, AgentConfig> change, CancellationToken cancellationToken, bool readCurrent = true)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var row = await Control.GetConfigAsync(AgentId, cancellationToken)
                      ?? throw new AgentUnavailableException("This agent isn't in the control database any more. Someone may have removed it.");
            var current = readCurrent ? OpenConfig(row.Revision, row.Config, row.Signature) : AgentConfig.Empty(AgentId);
            var next = change(current) with
            {
                AgentId = AgentId,

                // Past what the agent already applied too, in case the control database was restored from a backup.
                Revision = Math.Max(row.Revision, row.AppliedRevision ?? 0) + 1,
                IssuedUtc = _time.GetUtcNow(),
                IssuedBy = issuedBy,
            };
            var (json, signature) = ControlDocument.Sign(next, key);
            if (await Control.WriteConfigAsync(AgentId, row.Revision, next.Revision, json, signature, cancellationToken))
            {
                return next;
            }
        }

        throw new AgentRequestException("Someone else keeps changing this agent's settings at the same moment. Try again.");
    }

    /// <summary>Checks the stored settings are this agent's, signed with its key, and the revision the row says.</summary>
    private AgentConfig OpenConfig(long revision, string? json, byte[]? signature)
    {
        if (json is null)
        {
            return revision == 0
                ? AgentConfig.Empty(AgentId)
                : throw new AgentRequestException(Tampered);
        }

        AgentConfig config;
        try
        {
            config = ControlDocument.Open<AgentConfig>(json, signature, key);
        }
        catch (Exception ex) when (ex is ControlSecurityException or JsonException)
        {
            throw new AgentRequestException(Tampered);
        }

        return config.AgentId == AgentId && config.Revision == revision ? config : throw new AgentRequestException(Tampered);
    }

    public const string Tampered =
        "This agent's settings in the control database don't carry a valid signature from its key. They were changed outside the app, " +
        "or this app has the wrong key for the agent. Nothing was changed.";

    private ControlServer Seal(ServerRegistration server, ControlServer? existing)
    {
        // A server sent without its password keeps the one the agent already has, if the sign-in is the same.
        if (string.IsNullOrEmpty(server.Password) && existing is { SealedPassword: not null } &&
            existing.Authentication == server.Authentication && string.Equals(existing.UserName, server.UserName, StringComparison.OrdinalIgnoreCase))
        {
            return ControlServer.Create(server, key, AgentId) with { SealedPassword = existing.SealedPassword };
        }

        return ControlServer.Create(server, key, AgentId);
    }

    private static IReadOnlyList<ControlServer> UsedServers(IReadOnlyList<SyncGroup> groups, IEnumerable<ControlServer> servers)
    {
        var used = groups.SelectMany(g => g.Members.Select(m => m.ServerId).Append(g.SourceServerId)).ToHashSet();
        return servers.Where(s => used.Contains(s.Id)).OrderBy(s => s.Id).ToList();
    }

    private static SyncGroup FindGroup(AgentConfig config, Guid groupId) =>
        config.FindGroup(groupId) ?? throw new AgentRequestException("That sync group isn't on this agent any more.");

    /// <summary>The settings' groups and servers, with each destination's state as the agent last reported it.</summary>
    private static AgentStatus Merge(ControlAgentRow row, AgentConfig? config, AgentStatus? reported)
    {
        var info = reported?.Agent ?? new AgentInfo
        {
            Version = row.Report?.Version ?? string.Empty,
            ProtocolVersion = row.Report?.ProtocolVersion ?? AgentProtocol.Version,
            MachineName = row.Report?.MachineName ?? string.Empty,
            Account = row.Report?.Account ?? string.Empty,
            StartedUtc = row.Report?.StartedUtc ?? DateTimeOffset.MinValue,
        };
        if (config is null)
        {
            // Settings that can't be trusted: show only what the agent itself says it runs.
            return reported ?? new AgentStatus(info, [], []);
        }

        var groups = config.Groups
            .OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(group =>
            {
                var reportedGroup = reported?.Groups.FirstOrDefault(g => g.Group.Id == group.Id);
                var members = group.Members.Select(member =>
                        reportedGroup?.Members.FirstOrDefault(m => m.MemberId == member.Id) ??
                        new AgentMemberStatus { MemberId = member.Id, State = SyncMemberState.Initializing, Activity = "Waiting for the agent to pick up the change" })
                    .ToList();
                var withStates = group with
                {
                    Members = group.Members.Select(m => m with { State = members.First(s => s.MemberId == m.Id).State }).ToList(),
                };
                return new AgentGroupStatus(withStates, members);
            })
            .ToList();
        var servers = config.Servers.Select(s => new AgentServer(s.Id, s.DisplayName, s.Address, s.Authentication, s.UserName)).ToList();
        return new AgentStatus(info, groups, servers);
    }

    /// <summary>Turns connection failures into the errors every agent client raises.</summary>
    private static async Task<T> CallAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (SqlException ex)
        {
            throw new AgentUnavailableException($"Couldn't use the control database: {SqlErrorTranslator.ToFriendlyMessage(ex)}", ex);
        }
    }

    private static async Task CallAsync(Func<Task> action) => await CallAsync(async () =>
    {
        await action();
        return true;
    });
}
