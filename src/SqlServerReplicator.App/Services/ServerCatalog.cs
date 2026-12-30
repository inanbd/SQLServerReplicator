using System.Collections.Concurrent;
using SqlServerReplicator.Core.Abstractions;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.App.Services;

/// <summary>
/// The registered servers, shared by every page, plus the most recent facts read from each server.
/// </summary>
public sealed class ServerCatalog(IServerRepository repository, ServerInspector inspector)
{
    private readonly ConcurrentDictionary<Guid, ServerInfo> _info = new();

    public ObservableCollection<ServerRegistration> Servers { get; } = [];

    /// <summary>Raised after servers are added, changed or removed.</summary>
    public event EventHandler? Changed;

    /// <summary>Raised after a server is added or changed, with its new details.</summary>
    public event EventHandler<ServerRegistration>? Saved;

    public async Task LoadAsync()
    {
        var servers = await repository.GetAllAsync();
        Servers.Clear();
        foreach (var server in servers)
        {
            Servers.Add(server);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task SaveAsync(ServerRegistration server)
    {
        await repository.SaveAsync(server);
        var index = IndexOf(server.Id);
        if (index >= 0)
        {
            Servers[index] = server;
        }
        else
        {
            Servers.Add(server);
        }

        _info.TryRemove(server.Id, out _);
        Changed?.Invoke(this, EventArgs.Empty);
        Saved?.Invoke(this, server);
    }

    public async Task RemoveAsync(ServerRegistration server)
    {
        await repository.DeleteAsync(server.Id);
        var index = IndexOf(server.Id);
        if (index >= 0)
        {
            Servers.RemoveAt(index);
        }

        _info.TryRemove(server.Id, out _);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public ServerRegistration? Find(Guid id) => Servers.FirstOrDefault(s => s.Id == id);

    /// <summary>
    /// Finds a server by the name replication uses for it: <c>@@SERVERNAME</c>, or its address (which is also how
    /// Azure SQL Database is subscribed).
    /// </summary>
    public ServerRegistration? FindByName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        return Servers.FirstOrDefault(s => string.Equals(s.ReplicationName, name, StringComparison.OrdinalIgnoreCase))
               ?? Servers.FirstOrDefault(s => string.Equals(s.Address, name, StringComparison.OrdinalIgnoreCase))
               ?? Servers.FirstOrDefault(s => string.Equals(ServerAddress.WithoutPort(s.Address), name, StringComparison.OrdinalIgnoreCase));
    }

    public ServerInfo? GetCachedInfo(Guid id) => _info.TryGetValue(id, out var info) ? info : null;

    /// <summary>Connects to the server, refreshes its cached facts and stores them.</summary>
    public async Task<ServerInfo> InspectAsync(ServerRegistration server, CancellationToken cancellationToken = default)
    {
        var registered = Find(server.Id);
        var info = await Task.Run(() => inspector.InspectAsync(server, cancellationToken), cancellationToken);
        if (registered is not null && !ReferenceEquals(Find(server.Id), registered))
        {
            // Changed or removed while the server answered. Its facts belong to the old address and sign-in, and saving
            // them would bring those back.
            return info;
        }

        _info[server.Id] = info;

        var changed = server.ReplicationName != info.ServerName
                      || server.VersionText != info.VersionName
                      || server.EditionText != info.Edition;
        server.ReplicationName = info.ServerName;
        server.VersionText = info.VersionName;
        server.EditionText = info.Edition;
        server.LastConnectedUtc = DateTimeOffset.UtcNow;
        if (IndexOf(server.Id) >= 0)
        {
            await repository.SaveAsync(server);
            if (changed)
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }

        return info;
    }

    /// <summary>Returns cached facts, or connects when nothing is cached yet.</summary>
    public async Task<ServerInfo> GetInfoAsync(ServerRegistration server, CancellationToken cancellationToken = default) =>
        GetCachedInfo(server.Id) ?? await InspectAsync(server, cancellationToken);

    public void Invalidate(Guid id) => _info.TryRemove(id, out _);

    public IReadOnlyDictionary<Guid, ServerRegistration> AsDictionary() => Servers.ToDictionary(s => s.Id);

    private int IndexOf(Guid id)
    {
        for (var i = 0; i < Servers.Count; i++)
        {
            if (Servers[i].Id == id)
            {
                return i;
            }
        }

        return -1;
    }
}
