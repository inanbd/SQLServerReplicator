using System.IO;
using Microsoft.Extensions.DependencyInjection;
using SqlServerReplicator.App.ViewModels;
using SqlServerReplicator.App.ViewModels.Wizards;
using SqlServerReplicator.Core.Backup;
using SqlServerReplicator.Core.Setup;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.App.Services;

/// <summary>Opens the wizards and dialogs that change servers, so every page starts them the same way.</summary>
public sealed class WizardLauncher(IServiceProvider services)
{
    private WizardContext Context => new(
        services.GetRequiredService<ServerCatalog>(),
        services.GetRequiredService<ServerInspector>(),
        services.GetRequiredService<ScriptExecutionService>(),
        services.GetRequiredService<DialogService>(),
        this,
        services.GetRequiredService<SnapshotFolderService>());

    private DialogService Dialogs => services.GetRequiredService<DialogService>();

    /// <summary>The server a wizard starts with: the one it was opened for, or the only server there is, so nobody has to pick it.</summary>
    private ServerRegistration? OrOnly(ServerRegistration? server) =>
        server ?? (services.GetRequiredService<ServerCatalog>().Servers is { Count: 1 } servers ? servers[0] : null);

    /// <summary>Opens the server editor for a new server. Returns the saved server, or null.</summary>
    public Task<ServerRegistration?> AddServerAsync() => EditServerAsync(null);

    public Task<ServerRegistration?> EditServerAsync(ServerRegistration? existing)
    {
        var editor = new ServerEditorViewModel(services.GetRequiredService<ServerCatalog>(), existing);
        return Task.FromResult(Dialogs.ShowServerEditor(editor) ? editor.Saved : null);
    }

    public Task<bool> SetUpDistributionAsync(ServerRegistration? server = null) =>
        ShowAsync(new DistributionWizard(Context, OrOnly(server)));

    /// <summary>Email alerts from SQL Server Agent (Database Mail) on one or more servers.</summary>
    public Task<bool> SetUpServerAlertsAsync(ServerRegistration? server = null) =>
        ShowAsync(new ServerAlertsWizard(Context, OrOnly(server), services.GetRequiredService<AppSettings>().Alerts.Email));

    public Task<bool> NewPublicationAsync(ServerRegistration? server = null, string? database = null) =>
        ShowAsync(new PublicationWizard(Context, OrOnly(server), database));

    public Task<bool> NewPeerToPeerAsync(ServerRegistration? server = null, string? database = null) =>
        ShowAsync(new PeerToPeerWizard(Context, OrOnly(server), database));

    /// <summary>Adds nodes to the peer-to-peer topology of a publication.</summary>
    public Task<bool> AddPeerNodesAsync(ServerRegistration publisher, string database, string publication) =>
        ShowAsync(new PeerToPeerWizard(Context, publisher, database, publication));

    public Task<bool> NewSubscriptionAsync(ServerRegistration? publisher = null, string? database = null, string? publication = null) =>
        ShowAsync(new SubscriptionWizard(Context, OrOnly(publisher), database, publication));

    public Task<bool> EditPublicationAsync(ServerRegistration publisher, string database, string publication, ReplicationType type) =>
        ShowAsync(new EditPublicationWizard(Context, publisher, database, publication, type));

    public Task<bool> ReplicateDatabasesAsync(ServerRegistration? source = null) =>
        ShowAsync(new BulkReplicationWizard(Context, Agents, OrOnly(source)) { ShowSyncPage = ShowSyncPageAsync });

    /// <summary>A new Sync Engine group, optionally from a given source database.</summary>
    public Task<bool> NewSyncGroupAsync(ServerRegistration? server = null, string? database = null) =>
        ShowAsync(new SyncWizard(Context, Agents, OrOnly(server), database) { ShowSyncPage = ShowSyncPageAsync });

    /// <summary>More destinations for a sync group, run by <paramref name="agent"/>.</summary>
    public Task<bool> AddSyncDestinationsAsync(SyncGroup group, ISyncAgentHandle agent)
    {
        if (services.GetRequiredService<ServerCatalog>().Find(group.SourceServerId) is not { } source)
        {
            Dialogs.ShowMessage("The source server isn't in your server list",
                "This group's source server was removed from the Servers page. Add it again to set up more destinations.", MessageKind.Warning);
            return Task.FromResult(false);
        }

        return ShowAsync(new SyncWizard(Context, Agents, agent, group, source) { ShowSyncPage = ShowSyncPageAsync });
    }

    /// <summary>Changes which procedures, views, triggers and other objects a sync group copies.</summary>
    public Task<bool> ChangeSyncObjectsAsync(SyncGroup group, ISyncAgentHandle agent)
    {
        if (services.GetRequiredService<ServerCatalog>().Find(group.SourceServerId) is not { } source)
        {
            Dialogs.ShowMessage("The source server isn't in your server list",
                "The objects are read from the group's source database. Add its server on the Servers page again to choose them.", MessageKind.Warning);
            return Task.FromResult(false);
        }

        return ShowAsync(new SyncObjectsWizard(Context, agent, group, source) { ShowSyncPage = ShowSyncPageAsync });
    }

    /// <summary>Changes a sync group's settings, tables and filters.</summary>
    public Task<bool> EditSyncGroupAsync(SyncGroup group, ISyncAgentHandle agent) =>
        WithSourceAsync(group, "The tables are read from the group's source database. Add its server on the Servers page again to change them.",
            source => ShowAsync(new EditSyncGroupWizard(Context, agent, group, source) { ShowSyncPage = ShowSyncPageAsync }));

    /// <summary>Changes one destination's own settings: paused, schedule, row filters, objects.</summary>
    public Task<bool> EditSyncDestinationAsync(SyncGroup group, SyncMember member, ISyncAgentHandle agent, string memberName) =>
        WithSourceAsync(group, "Row filters and objects are read from the group's source database. Add its server on the Servers page again to change them.",
            source => ShowAsync(new EditSyncDestinationWizard(Context, agent, group, member, source, memberName) { ShowSyncPage = ShowSyncPageAsync }));

    /// <summary>Moves one destination to another database, which gets the data from then on.</summary>
    public Task<bool> MoveSyncDestinationAsync(SyncGroup group, SyncMember member, ISyncAgentHandle agent, string memberName) =>
        WithSourceAsync(group, "The new database's tables are made from the source's. Add the source server on the Servers page again to move a destination.",
            source => ShowAsync(new SyncWizard(Context, Agents, agent, group, source, member, memberName) { ShowSyncPage = ShowSyncPageAsync }));

    private Task<bool> WithSourceAsync(SyncGroup group, string why, Func<ServerRegistration, Task<bool>> show)
    {
        if (services.GetRequiredService<ServerCatalog>().Find(group.SourceServerId) is not { } source)
        {
            Dialogs.ShowMessage("The source server isn't in your server list", why, MessageKind.Warning);
            return Task.FromResult(false);
        }

        return show(source);
    }

    /// <summary>A Sync Agent on another server, managed through a control database.</summary>
    public Task<bool> AddRemoteAgentAsync()
    {
        var packages = services.GetRequiredService<AgentPackageService>();
        return ShowAsync(new RemoteAgentWizard(Context, Agents, services.GetRequiredService<AppSettings>(),
            services.GetRequiredService<ISqlConnectionFactory>(), async agent => await packages.SaveAsync(agent)));
    }

    /// <summary>Asks for a setup file and imports what the user chooses from it.</summary>
    public async Task<bool> ImportSetupAsync()
    {
        if (Dialogs.AskOpenFile(SetupService.FileFilter) is not { } path)
        {
            return false;
        }

        string json;
        SetupFileSummary summary;
        try
        {
            if (new FileInfo(path).Length > MaxSetupFileBytes)
            {
                throw new SetupFileException("The file is far too large to be a setup file.");
            }

            json = await File.ReadAllTextAsync(path);
            summary = SetupFile.Summarize(json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SetupFileException)
        {
            Dialogs.ShowError("The setup can't be imported", ex.Message);
            return false;
        }

        return await ShowAsync(new ImportSetupWizard(Context, path, json, summary, services.GetRequiredService<SetupService>(), Agents,
            services.GetRequiredService<AppSettings>()), needsServers: false);
    }

    private const long MaxSetupFileBytes = 64L * 1024 * 1024;

    private AgentDirectory Agents => services.GetRequiredService<AgentDirectory>();

    private Task ShowSyncPageAsync()
    {
        services.GetRequiredService<NavigationService>().NavigateTo(PageKind.Sync);
        return Task.CompletedTask;
    }

    /// <summary>A new backup plan, with <paramref name="server"/> on top when one is given.</summary>
    public Task<bool> NewBackupPlanAsync(ServerRegistration? server = null) => ShowAsync(BackupPlan(server, null));

    public Task<bool> EditBackupPlanAsync(BackupPlan plan) => ShowAsync(BackupPlan(null, plan));

    private BackupPlanWizard BackupPlan(ServerRegistration? server, BackupPlan? existing) =>
        new(Context, services.GetRequiredService<SyncAgentService>(), services.GetRequiredService<BackupReader>(), server, existing) { ShowBackupsPage = ShowBackupsPageAsync };

    /// <summary>Restores one of the backups a plan made of a database, as a new database.</summary>
    public Task<bool> RestoreBackupAsync(BackupPlan plan, BackupTarget target)
    {
        if (services.GetRequiredService<ServerCatalog>().Find(target.ServerId) is not { } server)
        {
            Dialogs.ShowMessage("The server isn't in your server list",
                "It was taken off the Servers page, and this app restores with the sign-in there. Add it again, copy the paths of the files from this database's history, and use “Restore from a file”.", MessageKind.Warning);
            return Task.FromResult(false);
        }

        var reader = services.GetRequiredService<BackupReader>();
        return ShowAsync(new RestoreBackupWizard(Context, reader,
            new RestorePointStep(services.GetRequiredService<SyncAgentService>(), server, plan, target), $"Restore {target.Database}"));
    }

    /// <summary>Restores a backup file by its path.</summary>
    public Task<bool> RestoreBackupFileAsync()
    {
        var (context, reader) = (Context, services.GetRequiredService<BackupReader>());
        return ShowAsync(new RestoreBackupWizard(context, reader, new RestoreFileStep(context, reader, OrOnly(null)), "Restore from a file"));
    }

    private Task ShowBackupsPageAsync()
    {
        services.GetRequiredService<NavigationService>().NavigateTo(PageKind.Backups);
        return Task.CompletedTask;
    }

    /// <summary>Opens the conflict viewer of a merge publication.</summary>
    public void ShowConflicts(ServerRegistration publisher, string database, string publication) =>
        Dialogs.ShowConflicts(new ConflictsViewModel(
            services.GetRequiredService<MergeConflictReader>(),
            services.GetRequiredService<QuickActions>(),
            publisher, database, publication));

    private async Task<bool> ShowAsync(WizardViewModel wizard, bool needsServers = true)
    {
        if (needsServers && services.GetRequiredService<ServerCatalog>().Servers.Count == 0)
        {
            Dialogs.ShowMessage("Add a server first", "Register at least one SQL Server instance on the Servers page before setting anything up.");
            return false;
        }

        var changed = Dialogs.ShowWizard(wizard);
        if (changed)
        {
            await services.GetRequiredService<OverviewState>().RefreshAsync();
        }

        return changed;
    }
}
