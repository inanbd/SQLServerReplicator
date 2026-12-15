using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SqlServerReplicator.Agent;
using SqlServerReplicator.Core.Abstractions;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.Tests;

/// <summary>Runs the Sync Agent inside the test process, on its own pipe and data folder.</summary>
internal sealed class AgentTestHost : IAsyncDisposable
{
    private readonly IHost _host;

    private AgentTestHost(IHost host, string pipeName)
    {
        _host = host;
        Client = new AgentClient(new AgentClientOptions { PipeName = pipeName, RequireServiceOwner = false, ConnectTimeout = TimeSpan.FromSeconds(5) });
    }

    public AgentClient Client { get; }

    public IServiceProvider Services => _host.Services;

    /// <summary>The stand-in for DPAPI the test agents encrypt with.</summary>
    public static ICredentialProtector Protector { get; } = new ReversingProtector();

    public static async Task<AgentTestHost> StartAsync(
        string dataFolder, string pipeName, ConcurrentQueue<string> log, Func<AgentOptions, AgentOptions>? configure = null,
        Action<IServiceCollection>? services = null)
    {
        var options = new AgentOptions { DataFolder = dataFolder, PipeName = pipeName };
        options = configure?.Invoke(options) ?? options;
        var host = AgentHost.Build(options, Protector, logging: builder =>
        {
            builder.ClearProviders();
            builder.SetMinimumLevel(LogLevel.Debug);
            builder.AddProvider(new QueueLoggerProvider(log));
        }, services: services);
        await host.StartAsync();
        await ((SyncAgent)host.Services.GetService(typeof(SyncAgent))!).Ready;
        return new AgentTestHost(host, pipeName);
    }

    public static string NewPipeName() => $"SQLServerReplicator.Test.{Guid.NewGuid():N}";

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();

        // SQLite keeps pooled connections open after the agent stops. Windows can't delete an open file, so
        // without this the test can't remove the agent's data folder. (The service itself exits before its folder is removed.)
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    /// <summary>Stands in for DPAPI off Windows: enough to show the password isn't stored as written.</summary>
    private sealed class ReversingProtector : ICredentialProtector
    {
        public string Protect(string plainText) => "test:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(plainText).Reverse().ToArray());

        public string Unprotect(string protectedText) =>
            Encoding.UTF8.GetString(Convert.FromBase64String(protectedText["test:".Length..]).Reverse().ToArray());
    }

    private sealed class QueueLoggerProvider(ConcurrentQueue<string> log) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new QueueLogger(log);

        public void Dispose()
        {
        }

        private sealed class QueueLogger(ConcurrentQueue<string> log) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                log.Enqueue($"{logLevel}: {formatter(state, exception)} {exception}");
        }
    }
}

internal static class ServerRegistrationTestExtensions
{
    /// <summary>A copy without the password, as the app sends a server whose password the agent already has.</summary>
    public static ServerRegistration WithoutPassword(this ServerRegistration server)
    {
        var copy = server.Clone();
        copy.Password = null;
        return copy;
    }
}
