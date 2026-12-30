using System.Runtime.InteropServices;

namespace SqlServerReplicator.App.Services;

/// <summary>
/// One copy of the app per Windows sign-in, so there's one icon in the notification area. Starting the
/// app again brings the running copy's window forward instead.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private const string Name = "SqlServerReplicator.App";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _showRequested;
    private RegisteredWaitHandle? _wait;

    private SingleInstance(Mutex mutex, EventWaitHandle showRequested, bool isFirst)
    {
        _mutex = mutex;
        _showRequested = showRequested;
        IsFirst = isFirst;
    }

    /// <summary>Whether this is the only copy running for this Windows sign-in.</summary>
    public bool IsFirst { get; }

    /// <summary>Whether a copy runs for this Windows sign-in, without taking its place.</summary>
    public static bool IsRunning()
    {
        if (!Mutex.TryOpenExisting($@"Local\{Name}", out var mutex))
        {
            return false;
        }

        mutex.Dispose();
        return true;
    }

    public static SingleInstance Acquire()
    {
        // "Local\" names are per sign-in session: other people signed in to the same computer get their own copy.
        var mutex = new Mutex(initiallyOwned: true, $@"Local\{Name}", out var createdNew);
        var showRequested = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{Name}.Show");
        return new SingleInstance(mutex, showRequested, createdNew);
    }

    /// <summary>Asks the copy that's already running to show its window.</summary>
    public void ShowRunningCopy()
    {
        // This copy was just started by the person, so Windows lets it hand the right to come to the front to the other copy.
        AllowSetForegroundWindow(AnyProcess);
        _showRequested.Set();
    }

    /// <summary>Calls back, on a thread-pool thread, each time another copy asks this one to show its window.</summary>
    public void OnShowRequested(Action callback)
    {
        _wait?.Unregister(null);
        _wait = ThreadPool.RegisterWaitForSingleObject(_showRequested, (_, _) => callback(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    private const int AnyProcess = -1;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);

    public void Dispose()
    {
        _wait?.Unregister(null);
        _showRequested.Dispose();
        if (IsFirst)
        {
            _mutex.ReleaseMutex();
        }

        _mutex.Dispose();
    }
}
