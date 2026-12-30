namespace SqlServerReplicator.Core.Monitoring;

/// <summary>
/// Runs a refresh once at a time without losing requests: one asked for while another runs is done after it,
/// because the running one may already have read what has changed since. Several such requests share one refresh.
/// Not thread-safe: use it from one thread, such as the UI's.
/// </summary>
public sealed class SharedRefresh(Func<Task> refresh)
{
    private Task _running = Task.CompletedTask;
    private Task? _next;

    public bool IsRunning => !_running.IsCompleted;

    /// <summary>Completes when a refresh that started after this call has finished.</summary>
    public Task RunAsync() => IsRunning || _next is not null ? _next ??= RunAfterAsync(_running) : _running = refresh();

    private async Task RunAfterAsync(Task running)
    {
        // Its own caller hears about a failure; this request still gets its refresh.
        await running.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        _next = null;
        await (_running = refresh());
    }
}
