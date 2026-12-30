using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using SqlServerReplicator.Core.Updates;
using Velopack;
using Velopack.Sources;

namespace SqlServerReplicator.App.Services;

public enum UpdateState
{
    /// <summary>Running from a build folder or a copy, not from Setup.exe: Velopack can't update it.</summary>
    NotInstalled,
    NoSource,
    Idle,
    Checking,
    UpToDate,
    Downloading,
    Ready,
    Failed,
}

/// <summary>
/// Finds, downloads and applies new versions of the app with Velopack. Releases come from the web address or
/// folder in Settings, or the one the installer was built with. Only the changes since the installed version
/// are downloaded when the release has them.
/// </summary>
public sealed partial class UpdateService : ObservableObject
{
    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(12);

    private readonly AppSettings _settings;
    private readonly ToastService _toasts;
    private readonly ScriptExecutionService _execution;
    private UpdateManager? _readyManager;
    private VelopackAsset? _ready;
    private CancellationTokenSource? _automatic;

    public UpdateService(AppSettings settings, ToastService toasts, ScriptExecutionService execution)
    {
        _settings = settings;
        _toasts = toasts;
        _execution = execution;
        try
        {
            // Any source does for these: they read the installed app, not the releases.
            var manager = new UpdateManager(new SimpleFileSource(new DirectoryInfo(AppContext.BaseDirectory)), null, null);
            IsInstalled = manager.IsInstalled;
            if (IsInstalled && manager.UpdatePendingRestart is { } pending)
            {
                _readyManager = manager;
                _ready = pending;
                AvailableVersion = pending.Version.ToString();
            }
        }
        catch (Exception)
        {
            IsInstalled = false;
        }

        _state = InitialState();
    }

    /// <summary>Raised when the app should close so the downloaded update can be applied and the app started again.</summary>
    public event EventHandler? ExitRequested;

    /// <summary>The update location built into this copy with -p:UpdateSource=..., if any.</summary>
    public static string? BuiltInSource =>
        Assembly.GetEntryAssembly()?.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "UpdateSource")?.Value is { Length: > 0 } source
            ? source
            : null;

    public bool IsInstalled { get; }

    public string CurrentVersion => SetupService.AppVersion;

    /// <summary>The location in use: the one saved in Settings, or else the built-in one.</summary>
    public string? Source => _settings.UpdateSource ?? BuiltInSource;

    public bool UsesBuiltInSource => _settings.UpdateSource is null && BuiltInSource is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Headline), nameof(IsBusy), nameof(CanCheck), nameof(IsReady), nameof(IsDownloading))]
    private UpdateState _state;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Headline))]
    private string? _availableVersion;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Headline))]
    private int _progress;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Headline))]
    private string? _error;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Headline))]
    private DateTimeOffset? _lastChecked;

    public bool IsBusy => State is UpdateState.Checking or UpdateState.Downloading;

    public bool IsDownloading => State == UpdateState.Downloading;

    public bool IsReady => State == UpdateState.Ready;

    public bool CanCheck => IsInstalled && Source is not null && !IsBusy && State != UpdateState.Ready;

    public string Headline => State switch
    {
        UpdateState.NotInstalled => "This copy wasn't installed with Setup.exe, so it can't update itself. Install it with Setup.exe to get updates.",
        UpdateState.NoSource => "Enter the web address or shared folder your releases are published to, and the app keeps itself up to date.",
        UpdateState.Checking => "Checking for updates…",
        UpdateState.UpToDate => $"You have the latest version. Checked at {LastChecked?.ToLocalTime():t}.",
        UpdateState.Downloading => $"Downloading version {AvailableVersion}… {Progress}%",
        UpdateState.Ready => $"Version {AvailableVersion} is ready. Restart the app to finish updating. Otherwise it's applied when you open the app after exiting it.",
        UpdateState.Failed => $"Couldn't check for updates. {Error}",
        _ => _settings.CheckForUpdatesAutomatically ? "The app checks for updates shortly after it starts, then twice a day." : "Automatic checks are off.",
    };

    /// <summary>Starts, or stops, the checks the app makes on its own: shortly after it starts, then every 12 hours.</summary>
    public void StartAutomaticChecks()
    {
        _automatic?.Cancel();
        _automatic = null;
        if (!_settings.CheckForUpdatesAutomatically || !IsInstalled)
        {
            return;
        }

        var cancel = _automatic = new CancellationTokenSource();
        _ = RunAutomaticChecksAsync(cancel.Token);
    }

    private async Task RunAutomaticChecksAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(FirstCheckDelay, cancellationToken);
            while (!cancellationToken.IsCancellationRequested)
            {
                await CheckAsync(quiet: true);
                await Task.Delay(CheckInterval, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Looks for a newer version and downloads it. Quiet checks say nothing when there's nothing new or the location can't be reached.</summary>
    public async Task CheckAsync(bool quiet)
    {
        if (!IsInstalled || Source is not { } source || IsBusy || State == UpdateState.Ready)
        {
            return;
        }

        if (UpdateSource.Problem(source) is { } problem)
        {
            Error = problem;
            State = UpdateState.Failed;
            return;
        }

        State = UpdateState.Checking;
        Error = null;
        try
        {
            var manager = new UpdateManager(source, null, null);
            var found = await manager.CheckForUpdatesAsync();
            LastChecked = DateTimeOffset.Now;
            if (found is null)
            {
                State = UpdateState.UpToDate;
                if (!quiet)
                {
                    _toasts.Show("No updates", $"Version {CurrentVersion} is the latest.", ToastKind.Info);
                }

                return;
            }

            AvailableVersion = found.TargetFullRelease.Version.ToString();
            Progress = 0;
            State = UpdateState.Downloading;
            var dispatcher = Application.Current?.Dispatcher;
            await manager.DownloadUpdatesAsync(found, percent =>
            {
                if (dispatcher is null || dispatcher.CheckAccess())
                {
                    Progress = percent;
                }
                else
                {
                    dispatcher.BeginInvoke(() => Progress = percent);
                }
            });

            _readyManager = manager;
            _ready = found.TargetFullRelease;
            State = UpdateState.Ready;
            _toasts.Show("An update is ready", $"Version {AvailableVersion} has been downloaded. Restart the app from Settings to finish. Otherwise it's applied when you open the app after exiting it.", ToastKind.Info);
        }
        catch (Exception ex)
        {
            Error = Describe(ex, UpdateSource.KindOf(source));
            State = UpdateState.Failed;
            if (!quiet)
            {
                _toasts.Show("Couldn't check for updates", Error, ToastKind.Warning);
            }
        }
    }

    /// <summary>
    /// Hands the downloaded update to Velopack, which applies it once the app has closed and then starts it again. Returns
    /// false, and does nothing, while the app is making changes on a server.
    /// </summary>
    public bool RestartToUpdate()
    {
        if (_readyManager is null || _ready is null)
        {
            return true;
        }

        // Before Velopack hears of it: its updater waits a minute for the app to close, and then closes it itself.
        if (_execution.IsBusy)
        {
            return false;
        }

        _readyManager.WaitExitThenApplyUpdates(_ready, silent: false, restart: true, []);
        ExitRequested?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public async Task SetSourceAsync(string? source)
    {
        await _settings.SetUpdateSourceAsync(source);
        OnPropertyChanged(nameof(Source));
        OnPropertyChanged(nameof(UsesBuiltInSource));
        if (State != UpdateState.Ready && !IsBusy)
        {
            Error = null;
            State = InitialState();
        }

        OnPropertyChanged(nameof(CanCheck));
    }

    public async Task SetAutomaticAsync(bool automatic)
    {
        await _settings.SetCheckForUpdatesAutomaticallyAsync(automatic);
        StartAutomaticChecks();
        OnPropertyChanged(nameof(Headline));
    }

    private UpdateState InitialState() =>
        !IsInstalled ? UpdateState.NotInstalled
        : _ready is not null ? UpdateState.Ready
        : Source is null ? UpdateState.NoSource
        : UpdateState.Idle;

    private static string Describe(Exception ex, UpdateSourceKind kind) => ex switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } => "No releases were found at that address. Check the update location.",
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => "The web server refused the request. Releases need to be readable without signing in.",
        HttpRequestException http => $"The update server couldn't be reached. {http.Message}",
        TaskCanceledException => "The update server took too long to answer.",
        DirectoryNotFoundException or FileNotFoundException => kind == UpdateSourceKind.Folder
            ? "The update folder, or the release files in it, couldn't be found."
            : "The release files couldn't be found.",
        UnauthorizedAccessException => "You don't have permission to read the update folder.",
        IOException io => $"The release files couldn't be read. {io.Message}",
        _ => ex.Message,
    };
}
