using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Sync.Agent;
using Ops = SqlServerReplicator.Sync.Agent.AgentProtocol.Operations;

namespace SqlServerReplicator.Agent;

/// <summary>
/// Answers the app on a local named pipe. On Windows the pipe admits the system, the administrators,
/// the agent's own account and the users the installer allowed, and refuses clients from the network.
/// </summary>
public sealed class AgentPipeServer(SyncAgent agent, BackupAgent backups, AgentOptions options, ILogger<AgentPipeServer> logger) : BackgroundService
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        NamedPipeServerStream pipe;
        try
        {
            pipe = CreatePipe(first: true);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            logger.LogCritical(ex,
                "Another program already holds the Sync Agent's pipe {Pipe}, so the agent can't take requests. Stop that program and start the agent again.",
                options.PipeName);
            throw;
        }

        // There is always an instance waiting: the next one is made before a connection is handed off. Otherwise a
        // request answered at once closes the last instance, which drops clients connecting at that moment (on Linux,
        // the listening socket goes with it) and leaves the name free for another program to take.
        while (true)
        {
            try
            {
                await pipe.WaitForConnectionAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                await pipe.DisposeAsync();
                return;
            }
            catch (IOException)
            {
                // The client went away before it was accepted; the instance can't be used again.
                var broken = pipe;
                pipe = CreatePipe(first: false);
                await broken.DisposeAsync();
                continue;
            }

            var connected = pipe;
            pipe = CreatePipe(first: false);
            _ = Task.Run(() => HandleAsync(connected, stoppingToken), CancellationToken.None);
        }
    }

    private NamedPipeServerStream CreatePipe(bool first)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new NamedPipeServerStream(options.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        }

        // The first instance must be new: if a pipe with this name already exists, someone else made it.
        return NamedPipeServerStreamAcl.Create(options.PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None), 0, 0, Security());
    }

    [SupportedOSPlatform("windows")]
    private PipeSecurity Security()
    {
        var security = new PipeSecurity();
        var use = PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize;
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), use, AccessControlType.Allow));
        using (var self = WindowsIdentity.GetCurrent())
        {
            security.AddAccessRule(new PipeAccessRule(self.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        }

        foreach (var sid in options.AllowedUserSids)
        {
            try
            {
                security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(sid), use, AccessControlType.Allow));
            }
            catch (ArgumentException)
            {
                logger.LogWarning("Ignoring {Sid} in the agent's settings: it isn't a Windows account ID.", sid);
            }
        }

        return security;
    }

    private async Task HandleAsync(NamedPipeServerStream pipe, CancellationToken stoppingToken)
    {
        await using (pipe)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(RequestTimeout);
            AgentResponse response;
            try
            {
                var request = await AgentWire.ReadAsync<AgentRequest>(pipe, timeout.Token);
                if (request is null)
                {
                    return;
                }

                response = await DispatchAsync(request, timeout.Token);
            }
            catch (InvalidDataException ex)
            {
                response = new AgentResponse(false, ex.Message);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                return;
            }

            try
            {
                await AgentWire.WriteAsync(pipe, response, timeout.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // The app went away; nothing to tell it.
            }
        }
    }

    private async Task<AgentResponse> DispatchAsync(AgentRequest request, CancellationToken cancellationToken)
    {
        try
        {
            if (options.Control is { } control && request.Operation is Ops.SaveGroup or Ops.DeleteGroup or Ops.SetPaused or Ops.UpdateServer)
            {
                throw new AgentRequestException(
                    $"This agent is managed through the control database {control.Description}. Change its sync groups in the app that manages it.");
            }

            if (options.Control is not null && request.Operation == Ops.SaveBackupPlan)
            {
                throw new AgentRequestException("This agent is managed through a control database, which doesn't carry backup plans. Make them on a computer whose agent is managed by the app there.");
            }

            object? result = request.Operation switch
            {
                Ops.Hello => agent.Info,
                Ops.Status => await agent.GetStatusAsync(cancellationToken) with { Backups = await backups.GetStatusAsync(cancellationToken) },
                Ops.SaveGroup => await agent.SaveGroupAsync(Payload<SaveGroupRequest>(request), cancellationToken),
                Ops.DeleteGroup => await Done(agent.DeleteGroupAsync(Payload<GroupRequest>(request).GroupId, cancellationToken)),
                Ops.SyncNow => await Done(agent.SyncNowAsync(Payload<SyncNowRequest>(request), cancellationToken)),
                Ops.Reinitialize => await Done(agent.ReinitializeAsync(Payload<ReinitializeRequest>(request), cancellationToken)),
                Ops.SetPaused => await Done(agent.SetPausedAsync(Payload<SetPausedRequest>(request), cancellationToken)),
                Ops.History => await agent.GetHistoryAsync(Payload<HistoryRequest>(request), cancellationToken),
                Ops.UpdateServer => await Done(UpdateServerAsync(Payload<ServerRegistration>(request), cancellationToken)),
                Ops.SaveBackupPlan => await backups.SavePlanAsync(Payload<SaveBackupPlanRequest>(request), cancellationToken),
                Ops.DeleteBackupPlan => await Done(backups.DeletePlanAsync(Payload<BackupPlanRequest>(request).PlanId, cancellationToken)),
                Ops.SetBackupPaused => await Done(backups.SetPausedAsync(Payload<SetBackupPausedRequest>(request), cancellationToken)),
                Ops.BackUpNow => await Done(backups.BackUpNowAsync(Payload<BackUpNowRequest>(request), cancellationToken)),
                Ops.BackupDetails => await backups.GetDetailsAsync(Payload<BackupDetailsRequest>(request), cancellationToken),
                _ => throw new AgentRequestException($"The agent doesn't know the request \"{request.Operation}\". Update the agent to the app's version."),
            };
            return new AgentResponse(true, null, JsonSerializer.SerializeToElement(result, AgentProtocol.Json));
        }
        catch (AgentRequestException ex)
        {
            return new AgentResponse(false, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The Sync Agent failed to answer a {Operation} request.", request.Operation);
            return new AgentResponse(false, $"The Sync Agent couldn't do that: {ex.Message}");
        }
    }

    private async Task UpdateServerAsync(ServerRegistration server, CancellationToken cancellationToken)
    {
        await agent.UpdateServerAsync(server, cancellationToken);
        await backups.RetryAsync(server.Id, cancellationToken);
    }

    private static async Task<object?> Done(Task task)
    {
        await task;
        return true;
    }

    private static T Payload<T>(AgentRequest request)
    {
        try
        {
            return request.Payload is { } payload && payload.Deserialize<T>(AgentProtocol.Json) is { } value
                ? value
                : throw new AgentRequestException("The request is missing its details.");
        }
        catch (JsonException ex)
        {
            // The payload itself isn't quoted: it may carry passwords.
            throw new AgentRequestException($"The request's details aren't valid ({ex.Path}). The app and the agent may be different versions.");
        }
    }
}
