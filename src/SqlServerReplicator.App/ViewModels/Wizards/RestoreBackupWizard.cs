using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Backup;
using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.App.ViewModels.Wizards;

/// <summary>Restores a backup as a new database, next to the original. Nothing that is there is overwritten.</summary>
public sealed class RestoreBackupWizard : WizardViewModel
{
    private readonly WizardContext _context;
    private readonly BackupReader _reader;
    private readonly RestoreSourceStep _source;
    private readonly RestoreNameStep _name;

    public RestoreBackupWizard(WizardContext context, BackupReader reader, RestoreSourceStep source, string title)
        : base(title, "The backup becomes a new database. Nothing that is there is overwritten.")
    {
        _context = context;
        _reader = reader;
        _source = source;
        _name = new RestoreNameStep(context, reader, source);
        var review = new ReviewStep("Restore", BuildAsync, context.Dialogs);
        var execution = new ExecutionStep(context.Execution, () => review.Script,
            "The database is restored",
            "It's next to the original, under its new name. It isn't part of any backup plan, sync group or publication.")
        {
            FailureAdvice = () => $"If a database named {_name.DatabaseName.Trim()} is there now and shows as restoring, delete it before you try again.",
        };
        Initialize(source, _name, review, execution);
    }

    private async Task<ReviewContent> BuildAsync()
    {
        var server = _name.SelectedServer!;
        var point = _source.Point!;
        var name = _name.DatabaseName.Trim();
        var checks = new List<PrerequisiteCheck>();
        if (await WizardHelpers.OffUiThread(() => _reader.DatabaseExistsAsync(server, name)))
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"{server.EffectiveName} already has a database named {name}", "Go back and choose another name."));
        }

        // Reading what's in the files also shows whether the server gets at them.
        var full = await WizardHelpers.OffUiThread(() => _reader.GetFileListAsync(server, point.Full));
        var differential = point.Differential is { } later ? await WizardHelpers.OffUiThread(() => _reader.GetFileListAsync(server, later)) : [];
        var files = (point.Differential is null ? full : differential).ToList();
        var size = files.Sum(f => f.SizeBytes);
        checks.Add(new PrerequisiteCheck(CheckSeverity.Info, $"The new database takes {BackupText.Size(size)} on the server",
            "As much as the original had, also where its files were empty. The files go to the server's own data and log folders."));

        var script = BackupSql.Restore(ScriptTarget.For(server), point, name, full, differential);
        var summary = new List<SummaryItem>
        {
            new("Restore", $"{point.Latest.Database}, as it was on {point.Latest.StartedUtc.ToLocalTime():f}"),
            new("As", $"{name} on {server.EffectiveName}"),
            new("From", string.Join("\n", point.Files.Select(f => $"{f.Kind.Describe()}: {f.Path}"))),
        };
        return new ReviewContent(summary, script, checks);
    }
}

/// <summary>What to restore: ends in a restore point.</summary>
public abstract class RestoreSourceStep : WizardStep
{
    public override string Title => "Backup";

    /// <summary>The chosen backup.</summary>
    public abstract RestorePoint? Point { get; }

    /// <summary>The server whose backup it is, or that sees the file.</summary>
    public abstract ServerRegistration? Server { get; }

    /// <summary>The files are where other servers can get at them too.</summary>
    public bool IsShared => Point?.Full.Storage is not BackupStorage.ServerFolder;
}

/// <summary>A moment a database can go back to.</summary>
public sealed class RestorePointItem(RestorePoint point)
{
    public RestorePoint Point { get; } = point;
    public string Title { get; } = $"{point.Latest.StartedUtc.ToLocalTime():f}";
    public string Detail { get; } =
        (point.Differential is null
            ? $"Full backup, {BackupText.Size(point.Full.SizeBytes)}"
            : $"Differential backup, {BackupText.Size(point.Differential.SizeBytes)}, on top of the full one of {point.Full.StartedUtc.ToLocalTime():g}, {BackupText.Size(point.Full.SizeBytes)}") +
        (point.Files.All(f => f.IsVerified) ? " · checked" : string.Empty);

    public override string ToString() => $"{Title}, {Detail}";
}

/// <summary>One of the backups the Sync Agent made of a database.</summary>
public sealed partial class RestorePointStep(SyncAgentService agent, ServerRegistration server, BackupPlan plan, BackupTarget target) : RestoreSourceStep
{
    public override string Description => $"Choose the moment {target.Database} goes back to.";

    public ObservableCollection<RestorePointItem> Points { get; } = [];

    [ObservableProperty]
    private RestorePointItem? _selected;

    public override RestorePoint? Point => Selected?.Point;
    public override ServerRegistration Server => server;

    public override Task OnEnterAsync() => Points.Count > 0
        ? Task.CompletedTask
        : LoadAsync("Reading the backups…", async () =>
        {
            var details = await agent.Client.GetBackupDetailsAsync(plan.Id, target.Id, 1);
            foreach (var point in RestorePoint.From(details.Files))
            {
                Points.Add(new RestorePointItem(point));
            }

            Selected = Points.FirstOrDefault();
        });

    protected override string? GetProblem() =>
        Error is not null ? "The list of backups couldn't be read."
        : Points.Count == 0 ? "There is no backup of this database yet."
        : Selected is null ? "Choose a backup."
        : null;
}

/// <summary>A backup file someone knows the path of: another tool's, or one whose plan is gone.</summary>
public sealed partial class RestoreFileStep : RestoreSourceStep
{
    private readonly WizardContext _context;
    private readonly BackupReader _reader;
    private RestorePoint? _point;

    public RestoreFileStep(WizardContext context, BackupReader reader, ServerRegistration? server)
    {
        _context = context;
        _reader = reader;
        _selectedServer = server;
    }

    public override string Description => "Any SQL Server backup file works, whichever tool made it.";

    public ObservableCollection<ServerRegistration> Servers => _context.Catalog.Servers;

    [ObservableProperty]
    private ServerRegistration? _selectedServer;

    [ObservableProperty]
    private string? _fullPath;

    [ObservableProperty]
    private string? _differentialPath;

    /// <summary>Only for a bucket that isn't in us-east-1.</summary>
    [ObservableProperty]
    private string? _region;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFound))]
    private string? _found;

    public bool HasFound => Found is not null;
    public bool IsS3 => LocationOf(FullPath).Storage == BackupStorage.S3;

    public override RestorePoint? Point => _point;
    public override ServerRegistration? Server => SelectedServer;

    public override async Task<bool> OnLeavingAsync()
    {
        _point = null;
        return await LoadAsync("Reading the backup…", async () =>
        {
            var server = SelectedServer!;
            var full = await ReadAsync(server, FullPath!);
            if (full.Kind != BackupKind.Full)
            {
                throw new InvalidOperationException($"The first file is a {full.Kind.Describe().ToLowerInvariant()} backup. Choose the full backup it builds on.");
            }

            BackupFile? differential = null;
            if (!string.IsNullOrWhiteSpace(DifferentialPath))
            {
                differential = await ReadAsync(server, DifferentialPath);
                if (differential.Kind != BackupKind.Differential)
                {
                    throw new InvalidOperationException($"The second file is a {differential.Kind.Describe().ToLowerInvariant()} backup, not a differential one.");
                }

                if (differential.BaseSetId != full.SetId)
                {
                    throw new InvalidOperationException("The differential backup builds on another full backup than the first file. The two only work together when it was the last full backup before it.");
                }
            }

            _point = new RestorePoint(full, differential);
            Found = $"{full.Database}, {_point.Latest.StartedUtc.ToLocalTime():f}";
        });
    }

    private Task<BackupFile> ReadAsync(ServerRegistration server, string path) =>
        WizardHelpers.OffUiThread(async () => (await _reader.GetHeaderAsync(server, LocationOf(path), path.Trim().Trim('"'))).File);

    /// <summary>The address says what kind of place it is.</summary>
    private BackupLocation LocationOf(string? path)
    {
        var text = path?.Trim().Trim('"') ?? string.Empty;
        return text.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? new BackupLocation { Storage = BackupStorage.AzureBlob }
            : text.StartsWith("s3://", StringComparison.OrdinalIgnoreCase) ? new BackupLocation { Storage = BackupStorage.S3, Region = string.IsNullOrWhiteSpace(Region) ? null : Region.Trim() }
            : text.StartsWith(@"\\", StringComparison.Ordinal) ? new BackupLocation { Storage = BackupStorage.SharedFolder }
            : new BackupLocation { Storage = BackupStorage.ServerFolder };
    }

    partial void OnFullPathChanged(string? value)
    {
        Error = null;
        OnPropertyChanged(nameof(IsS3));
    }

    partial void OnDifferentialPathChanged(string? value) => Error = null;
    partial void OnSelectedServerChanged(ServerRegistration? value) => Error = null;
    partial void OnRegionChanged(string? value) => Error = null;

    protected override string? GetProblem() =>
        SelectedServer is null ? "Choose the server that restores it."
        : string.IsNullOrWhiteSpace(FullPath) ? "Enter the path of the full backup."
        : null;
}

/// <summary>The new database's server and name.</summary>
public sealed partial class RestoreNameStep(WizardContext context, BackupReader reader, RestoreSourceStep source) : WizardStep
{
    private RestorePoint? _for;

    public override string Title => "New database";
    public override string Description => "The original stays as it is. Compare the two, copy back what you need, or rename them to swap.";

    /// <summary>A file on a server's own disk can only be restored there. Others can be, wherever they are reachable.</summary>
    public IReadOnlyList<ServerRegistration> Servers => source.IsShared || source.Server is null ? context.Catalog.Servers.ToList() : [source.Server];
    public bool CanChooseServer => Servers.Count > 1;
    public string ServerHint => source.IsShared
        ? "Another server works too, if it gets at the files and isn't an older version than the one the backup came from."
        : "The backup is in a folder on this server, so it's restored here.";

    [ObservableProperty]
    private ServerRegistration? _selectedServer;

    [ObservableProperty]
    private string _databaseName = string.Empty;

    public override async Task OnEnterAsync()
    {
        OnPropertyChanged(nameof(Servers));
        OnPropertyChanged(nameof(CanChooseServer));
        OnPropertyChanged(nameof(ServerHint));
        if (SelectedServer is null || !Servers.Contains(SelectedServer))
        {
            SelectedServer = source.Server;
        }

        if (_for == source.Point || source.Point is not { } point || SelectedServer is not { } server)
        {
            return;
        }

        _for = point;
        await LoadAsync("Looking for a free name…", async () =>
        {
            var name = $"{point.Latest.Database}_restored";
            var free = name;
            for (var n = 2; n < 100 && await WizardHelpers.OffUiThread(() => reader.DatabaseExistsAsync(server, free)); n++)
            {
                free = $"{name}_{n}";
            }

            DatabaseName = free;
        });
    }

    protected override string? GetProblem()
    {
        var name = DatabaseName.Trim();
        return SelectedServer is null ? "Choose a server."
            : name.Length is 0 or > 128 ? "Enter a name of up to 128 characters for the new database."
            : string.Equals(name, source.Point?.Latest.Database, StringComparison.OrdinalIgnoreCase) && SelectedServer == source.Server ? "Choose another name than the original's."
            : null;
    }

    /// <summary>Asks the server whether the name is free, so nobody has to come back from Review for it.</summary>
    public override async Task<bool> OnLeavingAsync()
    {
        var (server, name) = (SelectedServer!, DatabaseName.Trim());
        return await LoadAsync("Checking the name…", async () =>
        {
            if (await WizardHelpers.OffUiThread(() => reader.DatabaseExistsAsync(server, name)))
            {
                throw new InvalidOperationException($"{server.EffectiveName} already has a database named {name}. Choose another name.");
            }
        });
    }
}
