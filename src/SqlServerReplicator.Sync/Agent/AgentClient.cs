using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using SqlServerReplicator.Core.Backup;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;

namespace SqlServerReplicator.Sync.Agent;

public sealed record AgentClientOptions
{
    public string PipeName { get; init; } = AgentProtocol.PipeName;
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan ReplyTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// On Windows, only talk to a pipe owned by the system or the administrators. Another program could
    /// otherwise open a pipe with the agent's name while the agent is stopped and collect the passwords
    /// sent to it. Tests that host the agent in their own process turn this off.
    /// </summary>
    public bool RequireServiceOwner { get; init; } = OperatingSystem.IsWindows();
}

/// <summary>The agent isn't installed, isn't running or doesn't accept this user.</summary>
public sealed class AgentUnavailableException(string message, Exception? innerException = null) : Exception(message, innerException);

/// <summary>The agent received the request and refused it; the message says why.</summary>
public sealed class AgentRequestException(string message) : Exception(message);

/// <summary>Talks to the Sync Agent on this computer.</summary>
public sealed class AgentClient(AgentClientOptions? options = null) : ISyncAgentClient, IBackupClient
{
    private readonly AgentClientOptions _options = options ?? new AgentClientOptions();

    public Task<AgentInfo> HelloAsync(CancellationToken cancellationToken = default) =>
        SendAsync<AgentInfo>(AgentProtocol.Operations.Hello, null, cancellationToken);

    public Task<AgentStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        SendAsync<AgentStatus>(AgentProtocol.Operations.Status, null, cancellationToken);

    /// <summary>Creates or replaces a group and starts syncing it.</summary>
    public Task<SyncGroup> SaveGroupAsync(
        SyncGroup group, IEnumerable<ServerRegistration> servers, CancellationToken cancellationToken = default, SyncGroup? editedFrom = null) =>
        SendAsync<SyncGroup>(AgentProtocol.Operations.SaveGroup, new SaveGroupRequest(group, servers.ToList(), editedFrom), cancellationToken);

    /// <summary>Stops syncing a group and forgets it. The databases are left as they are.</summary>
    public Task DeleteGroupAsync(Guid groupId, CancellationToken cancellationToken = default) =>
        SendAsync<bool>(AgentProtocol.Operations.DeleteGroup, new GroupRequest(groupId), cancellationToken);

    /// <summary>Runs a group's destinations (or one of them) now instead of waiting for the next run.</summary>
    public Task SyncNowAsync(Guid groupId, Guid? memberId = null, CancellationToken cancellationToken = default) =>
        SendAsync<bool>(AgentProtocol.Operations.SyncNow, new SyncNowRequest(groupId, memberId), cancellationToken);

    /// <summary>Copies all the data to a destination again on its next run.</summary>
    public Task ReinitializeAsync(Guid groupId, Guid memberId, bool recreateTables, CancellationToken cancellationToken = default) =>
        SendAsync<bool>(AgentProtocol.Operations.Reinitialize, new ReinitializeRequest(groupId, memberId, recreateTables), cancellationToken);

    public Task SetPausedAsync(Guid groupId, bool paused, CancellationToken cancellationToken = default) =>
        SendAsync<bool>(AgentProtocol.Operations.SetPaused, new SetPausedRequest(groupId, paused), cancellationToken);

    /// <summary>The latest runs that copied data, moved changes or failed, newest first.</summary>
    public Task<IReadOnlyList<SyncRunResult>> GetHistoryAsync(Guid groupId, Guid? memberId = null, int count = 50, CancellationToken cancellationToken = default) =>
        SendAsync<IReadOnlyList<SyncRunResult>>(AgentProtocol.Operations.History, new HistoryRequest(groupId, memberId, count), cancellationToken);

    /// <summary>Updates the sign-in details of a server the agent uses (after the user changed them in the app).</summary>
    public Task UpdateServerAsync(ServerRegistration server, CancellationToken cancellationToken = default) =>
        SendAsync<bool>(AgentProtocol.Operations.UpdateServer, server, cancellationToken);

    public Task<BackupPlan> SaveBackupPlanAsync(BackupPlan plan, IEnumerable<ServerRegistration> servers, bool startNow, CancellationToken cancellationToken = default) =>
        SendAsync<BackupPlan>(AgentProtocol.Operations.SaveBackupPlan, new SaveBackupPlanRequest(plan, servers.ToList(), startNow), cancellationToken);

    public Task DeleteBackupPlanAsync(Guid planId, CancellationToken cancellationToken = default) =>
        SendAsync<bool>(AgentProtocol.Operations.DeleteBackupPlan, new BackupPlanRequest(planId), cancellationToken);

    public Task SetBackupPausedAsync(Guid planId, bool paused, CancellationToken cancellationToken = default) =>
        SendAsync<bool>(AgentProtocol.Operations.SetBackupPaused, new SetBackupPausedRequest(planId, paused), cancellationToken);

    public Task BackUpNowAsync(Guid planId, Guid? targetId = null, bool full = false, CancellationToken cancellationToken = default) =>
        SendAsync<bool>(AgentProtocol.Operations.BackUpNow, new BackUpNowRequest(planId, targetId, full), cancellationToken);

    public Task<BackupDetails> GetBackupDetailsAsync(Guid planId, Guid targetId, int runs = 50, CancellationToken cancellationToken = default) =>
        SendAsync<BackupDetails>(AgentProtocol.Operations.BackupDetails, new BackupDetailsRequest(planId, targetId, runs), cancellationToken);

    private async Task<T> SendAsync<T>(string operation, object? payload, CancellationToken cancellationToken)
    {
        await using var pipe = new NamedPipeClientStream(".", _options.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(_options.ConnectTimeout, cancellationToken);
        }
        catch (TimeoutException ex)
        {
            throw new AgentUnavailableException("The Sync Agent isn't running on this computer.", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new AgentUnavailableException(
                "This Windows account isn't allowed to use the Sync Agent. Run the app as the user who installed the agent, or as an administrator.", ex);
        }
        catch (IOException ex)
        {
            throw new AgentUnavailableException($"Couldn't reach the Sync Agent: {ex.Message}", ex);
        }

        if (_options.RequireServiceOwner && OperatingSystem.IsWindows())
        {
            CheckOwner(pipe);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.ReplyTimeout);
        AgentResponse? response;
        try
        {
            var request = new AgentRequest(operation, payload is null ? null : JsonSerializer.SerializeToElement(payload, AgentProtocol.Json));
            await AgentWire.WriteAsync(pipe, request, timeout.Token);
            response = await AgentWire.ReadAsync<AgentResponse>(pipe, timeout.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AgentUnavailableException("The Sync Agent didn't answer in time.", ex);
        }
        catch (IOException ex)
        {
            throw new AgentUnavailableException($"The connection to the Sync Agent broke: {ex.Message}", ex);
        }

        if (response is null)
        {
            throw new AgentUnavailableException("The Sync Agent closed the connection without answering.");
        }

        if (!response.Ok)
        {
            throw new AgentRequestException(response.Error ?? "The Sync Agent refused the request.");
        }

        if (response.Payload is not { } result)
        {
            return default!;
        }

        return result.Deserialize<T>(AgentProtocol.Json)!;
    }

    [SupportedOSPlatform("windows")]
    private static void CheckOwner(NamedPipeClientStream pipe)
    {
        SecurityIdentifier? owner;
        try
        {
            owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PrivilegeNotHeldException)
        {
            throw new AgentUnavailableException("Couldn't check that the Sync Agent is the program answering. Nothing was sent.", ex);
        }

        if (owner is null ||
            !(owner.IsWellKnown(WellKnownSidType.LocalSystemSid) || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)))
        {
            throw new AgentUnavailableException(
                $"Another program is answering in place of the Sync Agent (its owner is {Describe(owner)}). Nothing was sent to it. Restart the agent, and if this happens again, check the computer for unwanted software.");
        }
    }

    [SupportedOSPlatform("windows")]
    private static string Describe(SecurityIdentifier? sid)
    {
        if (sid is null)
        {
            return "unknown";
        }

        try
        {
            return sid.Translate(typeof(NTAccount)).Value;
        }
        catch (IdentityNotMappedException)
        {
            return sid.Value;
        }
    }
}
