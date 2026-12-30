using System.IO;
using System.Text;
using System.Windows;
using Microsoft.Win32;
using SqlServerReplicator.App.ViewModels;
using SqlServerReplicator.App.ViewModels.Wizards;
using SqlServerReplicator.App.Views;

namespace SqlServerReplicator.App.Services;

public enum MessageKind
{
    Info,
    Warning,
    Error,
    Question,
}

/// <summary>Opens dialogs and windows on behalf of view models.</summary>
public sealed class DialogService
{
    private static Window? Owner =>
        Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current?.MainWindow;

    /// <summary>Asks the user to confirm an action. Returns true when they click the confirm button.</summary>
    public bool Confirm(string title, string message, string confirmText, bool destructive = false) =>
        MessageWindow.Show(Owner, title, message, MessageKind.Question, confirmText, "Cancel", destructive);

    /// <summary>Asks a question with two named answers. Returns true for the first.</summary>
    public bool Choose(string title, string message, string yesText, string noText, bool destructive = false) =>
        MessageWindow.Show(Owner, title, message, MessageKind.Question, yesText, noText, destructive);

    public void ShowMessage(string title, string message, MessageKind kind = MessageKind.Info) =>
        MessageWindow.Show(Owner, title, message, kind, "OK", null, false);

    public void ShowError(string title, string message) => ShowMessage(title, message, MessageKind.Error);

    public string? AskOpenFile(string filter)
    {
        var dialog = new OpenFileDialog { Filter = filter, CheckFileExists = true };
        return dialog.ShowDialog(Owner) == true ? dialog.FileName : null;
    }

    public string? AskSaveFile(string defaultName, string filter)
    {
        var dialog = new SaveFileDialog { FileName = defaultName, Filter = filter, AddExtension = true };
        return dialog.ShowDialog(Owner) == true ? dialog.FileName : null;
    }

    /// <summary>
    /// Asks where to save a T-SQL script and writes it. With the byte order mark: sqlcmd takes a file without one for
    /// the computer's old character set, and "Müller" would become another name on the server.
    /// </summary>
    public void SaveScript(string defaultName, string script)
    {
        if (AskSaveFile(defaultName, "SQL script (*.sql)|*.sql|All files (*.*)|*.*") is not { } path)
        {
            return;
        }

        try
        {
            File.WriteAllText(path, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowError("The script wasn't saved", ex.Message);
        }
    }

    public bool ShowWizard(WizardViewModel wizard)
    {
        var window = new WizardWindow(wizard) { Owner = Owner };
        window.ShowDialog();
        return window.Succeeded;
    }

    public void ShowConflicts(ConflictsViewModel conflicts)
    {
        var window = new ConflictsWindow(conflicts) { Owner = Owner };
        window.ShowDialog();
    }

    public void ShowSyncConflicts(SyncConflictsViewModel conflicts)
    {
        var window = new SyncConflictsWindow(conflicts) { Owner = Owner };
        window.ShowDialog();
    }

    public bool ShowServerEditor(ServerEditorViewModel editor)
    {
        var window = new ServerEditorWindow(editor) { Owner = Owner };
        return window.ShowDialog() == true;
    }
}
