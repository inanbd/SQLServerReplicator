using SqlServerReplicator.App.Services;
using SqlServerReplicator.App.ViewModels.Wizards;
using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.App.ViewModels;

/// <summary>Adds or edits a registered server, with a "Test connection" button.</summary>
public sealed partial class ServerEditorViewModel : ObservableObject
{
    private readonly ServerCatalog _catalog;
    private readonly ServerRegistration? _existing;

    public ServerEditorViewModel(ServerCatalog catalog, ServerRegistration? existing)
    {
        _catalog = catalog;
        _existing = existing;
        if (existing is not null)
        {
            _displayName = existing.DisplayName;
            _address = existing.Address;
            _authentication = existing.Authentication;
            _userName = existing.UserName;
            _password = existing.Password;
            _encryption = existing.Encryption;
            _trustServerCertificate = existing.TrustServerCertificate;
            _group = existing.Group;
            _notes = existing.Notes;
        }

        Groups = catalog.Servers.Select(s => s.Group).Where(g => !string.IsNullOrWhiteSpace(g)).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToList()!;
    }

    public bool IsNew => _existing is null;
    public string WindowTitle => IsNew ? "Add a server" : $"Edit {_existing!.EffectiveName}";
    public IReadOnlyList<string> Groups { get; }

    public IReadOnlyList<Choice<AuthenticationKind>> AuthenticationOptions { get; } =
    [
        new(AuthenticationKind.Windows, "Windows authentication", "Sign in as your current Windows account."),
        new(AuthenticationKind.SqlLogin, "SQL Server login", "A login and password defined in SQL Server."),
        new(AuthenticationKind.EntraInteractive, "Microsoft Entra ID (interactive)", "Sign in with your work account in a browser window. For Azure SQL."),
        new(AuthenticationKind.EntraIntegrated, "Microsoft Entra ID (integrated)", "Use the Entra identity of your Windows sign-in."),
        new(AuthenticationKind.EntraPassword, "Microsoft Entra ID (password)", "Entra user name and password. Not available when MFA is required."),
    ];

    public IReadOnlyList<Choice<EncryptionMode>> EncryptionOptions { get; } =
    [
        new(EncryptionMode.Mandatory, "Required (recommended)", "Always encrypt the connection."),
        new(EncryptionMode.Strict, "Strict (TDS 8.0)", "Strongest; needs SQL Server 2022 or later and a trusted certificate."),
        new(EncryptionMode.Optional, "Optional", "Encrypt only if the server requires it."),
    ];

    [ObservableProperty]
    private string _displayName = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private string _address = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUserName), nameof(ShowPassword), nameof(CanSave))]
    private AuthenticationKind _authentication = AuthenticationKind.Windows;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private string? _userName;

    [ObservableProperty]
    private string? _password;

    [ObservableProperty]
    private EncryptionMode _encryption = EncryptionMode.Mandatory;

    [ObservableProperty]
    private bool _trustServerCertificate;

    [ObservableProperty]
    private string? _group;

    [ObservableProperty]
    private string? _notes;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestConnectionCommand), nameof(SaveCommand), nameof(TrustCertificateAndTestCommand))]
    private bool _isTesting;

    [ObservableProperty]
    private bool? _testSucceeded;

    [ObservableProperty]
    private string? _testTitle;

    [ObservableProperty]
    private string? _testMessage;

    /// <summary>The last test failed only because the server's certificate isn't trusted, which trusting it would fix.</summary>
    [ObservableProperty]
    private bool _canTrustCertificate;

    public bool ShowUserName => Authentication is AuthenticationKind.SqlLogin or AuthenticationKind.EntraPassword or AuthenticationKind.EntraInteractive;
    public bool ShowPassword => Authentication is AuthenticationKind.SqlLogin or AuthenticationKind.EntraPassword;

    public bool CanSave =>
        !string.IsNullOrWhiteSpace(Address) &&
        (!(Authentication is AuthenticationKind.SqlLogin or AuthenticationKind.EntraPassword) || !string.IsNullOrWhiteSpace(UserName));

    public ServerRegistration? Saved { get; private set; }

    public event EventHandler<bool>? CloseRequested;

    private ServerRegistration BuildRegistration()
    {
        var server = _existing?.Clone() ?? new ServerRegistration();
        server.DisplayName = string.IsNullOrWhiteSpace(DisplayName) ? Address.Trim() : DisplayName.Trim();
        server.Address = Address.Trim();
        server.Authentication = Authentication;
        server.UserName = ShowUserName ? UserName?.Trim() : null;
        server.Password = ShowPassword ? Password : null;
        server.Encryption = Encryption;
        server.TrustServerCertificate = TrustServerCertificate;
        server.Group = string.IsNullOrWhiteSpace(Group) ? null : Group.Trim();
        server.Notes = string.IsNullOrWhiteSpace(Notes) ? null : Notes.Trim();
        return server;
    }

    private bool CanTest() => !IsTesting && CanSave;

    [RelayCommand(CanExecute = nameof(CanTest))]
    private async Task TestConnectionAsync()
    {
        IsTesting = true;
        TestSucceeded = null;
        TestTitle = "Connecting…";
        TestMessage = null;
        CanTrustCertificate = false;
        try
        {
            var probe = BuildRegistration();
            probe.Id = Guid.NewGuid(); // never touch the stored copy while testing
            var info = await _catalog.InspectAsync(probe);
            TestSucceeded = true;
            TestTitle = $"Connected to {info.VersionName}";
            TestMessage = DescribeRoles(info);
            if (string.IsNullOrWhiteSpace(DisplayName))
            {
                DisplayName = info.ServerName;
            }
        }
        catch (Exception ex)
        {
            TestSucceeded = false;
            TestTitle = "Couldn't connect";
            TestMessage = SqlErrorTranslator.ToFriendlyMessage(ex);

            // Strict encryption checks the certificate whatever this says, so offering it there wouldn't help.
            CanTrustCertificate = !TrustServerCertificate && Encryption != EncryptionMode.Strict && SqlErrorTranslator.IsUntrustedCertificate(ex);
        }
        finally
        {
            IsTesting = false;
        }
    }

    /// <summary>The usual fix for a server with a self-signed certificate, offered right where the test failed.</summary>
    [RelayCommand(CanExecute = nameof(CanTest))]
    private async Task TrustCertificateAndTestAsync()
    {
        TrustServerCertificate = true;
        await TestConnectionAsync();
    }

    internal static string DescribeRoles(ServerInfo info, bool includeVersion = true)
    {
        var lines = new List<string>();
        if (includeVersion)
        {
            lines.Add($"{info.Edition}, version {info.ProductVersion}. Replication name: {info.ServerName}.");
        }

        var publish = ReplicationCapabilities.CanPublish(info, ReplicationType.Transactional);
        lines.Add(publish.IsSupported ? "✓ Can publish data (be a source)." : $"✗ Can't publish: {publish.Reason}");
        var subscribe = ReplicationCapabilities.CanSubscribe(info, ReplicationType.Transactional, SubscriptionKind.Push);
        lines.Add(subscribe.IsSupported ? "✓ Can receive data (be a destination)." : $"✗ Can't receive data: {subscribe.Reason}");
        lines.Add(info.AgentState switch
        {
            AgentServiceState.Running => "✓ SQL Server Agent is running.",
            AgentServiceState.Stopped => "✗ SQL Server Agent is stopped. Start it before setting up replication on this server.",
            AgentServiceState.NotAvailable => "• No SQL Server Agent on this edition (agents for it run on the distributor).",
            _ => "• SQL Server Agent status couldn't be checked.",
        });
        if (info.Distributor.IsInstalled)
        {
            lines.Add(info.IsOwnDistributor ? "• This server is its own distributor." : $"• Uses the distributor on {info.Distributor.DistributorServer}.");
        }

        return string.Join(Environment.NewLine, lines);
    }

    [RelayCommand(CanExecute = nameof(CanTest))]
    private async Task SaveAsync()
    {
        var server = BuildRegistration();
        await _catalog.SaveAsync(server);
        Saved = server;
        CloseRequested?.Invoke(this, true);

        // Fill in version, edition and replication name in the background.
        try
        {
            await _catalog.InspectAsync(server);
        }
        catch (Exception)
        {
            // The Servers page shows the connection problem.
        }
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, false);

    partial void OnAddressChanged(string value)
    {
        SaveCommand.NotifyCanExecuteChanged();
        TestConnectionCommand.NotifyCanExecuteChanged();
    }

    partial void OnUserNameChanged(string? value)
    {
        SaveCommand.NotifyCanExecuteChanged();
        TestConnectionCommand.NotifyCanExecuteChanged();
    }

    partial void OnAuthenticationChanged(AuthenticationKind value)
    {
        SaveCommand.NotifyCanExecuteChanged();
        TestConnectionCommand.NotifyCanExecuteChanged();
    }
}
