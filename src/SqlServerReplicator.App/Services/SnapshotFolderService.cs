using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using SqlServerReplicator.App.ViewModels.Wizards;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.App.Services;

/// <summary>Snapshots would fail; the message says why and how to fix it.</summary>
public sealed class SnapshotFolderException(string message) : Exception(message);

/// <summary>
/// Makes sure the Snapshot Agent can write to a distributor's snapshot folder (see <see cref="SnapshotFolderAccess"/>).
/// When it can't and the distributor is this computer, it offers to give SQL Server Agent's account access, with one
/// administrator prompt; for another server it gives the command to run there.
/// </summary>
public sealed class SnapshotFolderService(SnapshotFolderChecker checker, DialogService dialogs)
{
    private const string DefaultAgentAccount = @"NT Service\SQLSERVERAGENT";

    /// <summary>Folders found writable this session, so each is checked once.</summary>
    private readonly ConcurrentDictionary<(Guid Server, string Folder), bool> _writable = new();

    /// <summary>The check as the last step of a wizard that sets up distribution or makes a snapshot.</summary>
    public FinalAction Action(ServerRegistration distributor, ServerInfo info, string folder) => new(
        "Check that SQL Server Agent can write to the snapshot folder",
        distributor.EffectiveName,
        async cancellationToken => await EnsureAsync(distributor, info, folder, cancellationToken),
        "Everything else is in place; only snapshots need this. Once it's fixed, check again from the Servers page (Check snapshot folder).");

    /// <summary>
    /// Checks the folder and fixes it when it can. Returns what was found or done; throws
    /// <see cref="SnapshotFolderException"/> when snapshots would still fail.
    /// </summary>
    public async Task<string> EnsureAsync(ServerRegistration distributor, ServerInfo info, string folder, CancellationToken cancellationToken = default)
    {
        var key = (distributor.Id, folder.Trim().ToUpperInvariant());
        if (_writable.ContainsKey(key))
        {
            return $"SQL Server Agent can write to {folder}.";
        }

        var check = await Task.Run(() => checker.CheckAsync(distributor, folder, cancellationToken), cancellationToken);
        if (check.State == SnapshotFolderState.Writable)
        {
            _writable[key] = true;
        }

        if (check.State != SnapshotFolderState.NotWritable)
        {
            return check.Message;
        }

        var account = check.Account ?? DefaultAgentAccount;
        if (!IsThisComputer(info) || !SnapshotFolderAccess.IsLocalPath(folder))
        {
            throw new SnapshotFolderException(SnapshotFolderAccess.IsLocalPath(folder)
                ? $"{check.Message} On {info.ServerName}, run this in a Command Prompt opened as an administrator: {SnapshotFolderAccess.GrantCommand(folder, account)}"
                : $"{check.Message} Give {account} (or, over the network, the server's computer account) permission to change files in that share and folder.");
        }

        if (!dialogs.Choose("Let SQL Server Agent write snapshots",
                $"{check.Message}\n\nGive {account} permission to change files in {folder}? Windows asks for administrator permission.",
                "Give access", "Not now"))
        {
            throw new SnapshotFolderException(
                $"{check.Message} To fix it, run this in a Command Prompt opened as an administrator: {SnapshotFolderAccess.GrantCommand(folder, account)}");
        }

        await GrantAsync(folder, account);
        var again = await Task.Run(() => checker.CheckAsync(distributor, folder, cancellationToken), cancellationToken);
        if (again.State == SnapshotFolderState.NotWritable)
        {
            throw new SnapshotFolderException($"Access was given, but {again.Message}");
        }

        _writable[key] = true;
        return $"{account} can now write to {folder}.";
    }

    /// <summary>Whether the SQL Server runs on this computer, judged by the machine part of its server name.</summary>
    public static bool IsThisComputer(ServerInfo info)
    {
        var name = string.IsNullOrEmpty(info.PropertyServerName) ? info.ServerName : info.PropertyServerName;
        var machine = name.Split('\\')[0];
        return string.Equals(machine, Environment.MachineName, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task GrantAsync(string folder, string account)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "icacls.exe"), SnapshotFolderAccess.GrantArguments(folder, account))
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        try
        {
            using var process = Process.Start(start) ?? throw new SnapshotFolderException("Windows didn't start icacls.exe.");
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
            {
                throw new SnapshotFolderException($"Windows couldn't change the folder's permissions (icacls.exe ended with code {process.ExitCode}).");
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new SnapshotFolderException("Windows didn't get administrator permission, so the folder wasn't changed.");
        }
    }
}
