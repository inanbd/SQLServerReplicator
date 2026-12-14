using SqlServerReplicator.Core.Models;

namespace SqlServerReplicator.Core.Abstractions;

/// <summary>Encrypts secrets before they are stored on disk.</summary>
public interface ICredentialProtector
{
    string Protect(string plainText);
    string Unprotect(string protectedText);
}

/// <summary>The list of registered servers.</summary>
public interface IServerRepository
{
    Task<IReadOnlyList<ServerRegistration>> GetAllAsync(CancellationToken cancellationToken = default);
    Task<ServerRegistration?> GetAsync(Guid id, CancellationToken cancellationToken = default);
    Task SaveAsync(ServerRegistration server, CancellationToken cancellationToken = default);
    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}

/// <summary>History of the changes the app made.</summary>
public interface IActivityLog
{
    Task<long> AddAsync(ActivityEntry entry, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ActivityEntry>> GetRecentAsync(int count = 200, CancellationToken cancellationToken = default);
    Task ClearAsync(CancellationToken cancellationToken = default);
}

/// <summary>Simple key/value app settings.</summary>
public interface ISettingsStore
{
    Task<string?> GetAsync(string key, CancellationToken cancellationToken = default);
    Task SetAsync(string key, string? value, CancellationToken cancellationToken = default);
}
