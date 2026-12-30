using SqlServerReplicator.App.Services;
using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.SqlServer;
using SqlServerReplicator.Sync.Control;

namespace SqlServerReplicator.App.ViewModels.Wizards;

/// <summary>
/// Sets up a Sync Agent on another server: a control database that this app and the agent both
/// reach, a sign-in for the agent that may only read its settings and report back, and the agent's
/// key. The agent's package, saved afterwards, installs it on its server.
/// </summary>
public sealed class RemoteAgentWizard : WizardViewModel
{
    private readonly WizardContext _context;
    private readonly AgentDirectory _agents;
    private readonly AppSettings _settings;
    private readonly ISqlConnectionFactory _connections;
    private readonly Func<RemoteAgentHandle, Task> _savePackage;
    private readonly Guid _agentId = Guid.NewGuid();
    private readonly string _key = AgentKey.Generate().ToBase64();
    private readonly string _password = ControlScriptBuilder.GeneratePassword();
    private readonly ControlDatabaseStep _database;
    private readonly ControlSignInStep _signIn;
    private readonly ReviewStep _review;
    private RemoteAgentHandle? _added;

    public RemoteAgentWizard(
        WizardContext context, AgentDirectory agents, AppSettings settings, ISqlConnectionFactory connections, Func<RemoteAgentHandle, Task> savePackage)
        : base("Add a Sync Agent on another server",
            "Run sync groups on a server of your choice and manage them from here, through a small control database. No new network ports are needed.")
    {
        _context = context;
        _agents = agents;
        _settings = settings;
        _connections = connections;
        _savePackage = savePackage;
        _database = new ControlDatabaseStep(context, agents);
        _signIn = new ControlSignInStep(_database, settings.Alerts.Email.Problem is null);
        _review = new ReviewStep("Set up the agent", BuildAsync, context.Dialogs);
        var execution = new ExecutionStep(context.Execution, () => _review.Script,
            "The agent is set up",
            "Next, save its package, copy it to the server the agent should run on, and run Install.cmd there as an administrator.",
            Register);
        Initialize(_database, _signIn, _review, execution);
    }

    public override string? FollowUpText => "Save the agent's package…";

    protected override Task OnFollowUpAsync() => _added is null ? Task.CompletedTask : _savePackage(_added);

    private RemoteAgentRegistration Registration => new()
    {
        Id = _agentId,
        Name = _database.AgentName.Trim(),
        ControlServerId = _database.SelectedServer!.Id,
        ControlDatabase = _database.Database,
        AgentAddress = string.Equals(_signIn.AgentAddress.Trim(), _database.SelectedServer.Address, StringComparison.OrdinalIgnoreCase)
            ? null
            : _signIn.AgentAddress.Trim(),
        SignIn = _signIn.SignIn,
        Principal = _signIn.Principal,
        Password = _signIn.UsesPassword ? _password : null,
        Key = _key,
        EmailAlerts = _signIn.EmailAlerts,
    };

    private FinalAction Register()
    {
        var registration = Registration;
        return new FinalAction(
            $"Add '{registration.Name}' to this app and write its first settings",
            $"{registration.ControlDatabase} on {_database.SelectedServer!.EffectiveName}",
            async cancellationToken =>
            {
                // Saved first: the app must never lose the key of an agent it set up.
                var agent = await _agents.AddAsync(registration);
                _added = agent;
                await agent.ControlClient.InitializeAsync(cancellationToken);
                if (registration.EmailAlerts)
                {
                    await agent.ControlClient.SetAlertsAsync(_settings.Alerts, cancellationToken);
                }

                await agent.RefreshAsync(cancellationToken);
            },
            "The agent is in the list under Settings, Sync Agents on other servers. Save its package from there; its settings are written the first time you give it a sync group.");
    }

    private async Task<ReviewContent> BuildAsync()
    {
        var server = _database.SelectedServer!;
        var info = _database.Info!;
        var database = _database.Database;
        var exists = _database.DatabaseExists;
        var signIn = _signIn.SignIn;
        var principal = _signIn.Principal;
        var checks = new List<PrerequisiteCheck>();

        try
        {
            var probe = await WizardHelpers.OffUiThread(() =>
                ControlDatabase.ProbeAsync(_connections, server, database, exists, info.IsAzureSqlDatabase, principal));
            checks.AddRange(ProbeChecks(probe, server, database, signIn, principal));
        }
        catch (Exception ex)
        {
            checks.Add(new PrerequisiteCheck(CheckSeverity.Warning, $"{database} couldn't be checked", SqlErrorTranslator.ToFriendlyMessage(ex)));
        }

        var target = ScriptTarget.For(server);
        var registration = Registration;
        var script = new ReplicationScript($"Set up the Sync Agent '{registration.Name}'",
        [
            .. ControlScriptBuilder.PrepareDatabase(new ControlDatabaseRequest { Server = target, Database = database, CreateDatabase = !exists }),
            .. ControlScriptBuilder.AddAgent(new ControlAgentRequest
            {
                Server = target,
                Database = database,
                AgentId = _agentId,
                Name = registration.Name,
                SignIn = signIn,
                Principal = principal,
                Password = registration.Password,
            }),
        ]);

        var summary = new List<SummaryItem>
        {
            new("Agent", registration.Name),
            new("Control database", exists ? $"{database} on {server.EffectiveName}" : $"{database} on {server.EffectiveName}, created now"),
            new("The agent signs in as", signIn switch
            {
                ControlSignIn.WindowsAccount => $"The Windows account {principal}",
                ControlSignIn.SqlLogin => $"The SQL Server login {principal}, with a new random password",
                _ => $"The user {principal} in {database}, with a new random password",
            }),
            new("The agent reaches the server at", _signIn.AgentAddress.Trim()),
            new("Email alerts", registration.EmailAlerts
                ? "The agent emails its own alerts, with this app's email settings"
                : "Off. This app shows the agent's problems while it runs."),
            new("Next", "Save the agent's package and run Install.cmd on the server the agent should run on"),
        };
        return new ReviewContent(summary, script, checks);
    }

    private IEnumerable<PrerequisiteCheck> ProbeChecks(ControlDatabaseProbe probe, ServerRegistration server, string database, ControlSignIn signIn, string principal)
    {
        if (probe.WindowsSignInOnly && signIn == ControlSignIn.SqlLogin)
        {
            yield return new PrerequisiteCheck(CheckSeverity.Blocker, $"{server.EffectiveName} only accepts Windows sign-ins",
                "Switch the server to SQL Server and Windows Authentication mode (and restart it), or go back and let the agent sign in with its server's computer account.");
        }

        if (signIn == ControlSignIn.SqlLogin && probe.LoginExists)
        {
            yield return new PrerequisiteCheck(CheckSeverity.Warning, $"The login {principal} exists already",
                "It gets a new password. Anything else that signs in as it stops working; go back and choose another name to keep it as it is.");
        }
        else if (signIn == ControlSignIn.ContainedUser && probe.UserExists)
        {
            yield return new PrerequisiteCheck(CheckSeverity.Warning, $"The user {principal} exists already in {database}",
                "It gets a new password. Anything else that signs in as it stops working; go back and choose another name to keep it as it is.");
        }

        if (signIn != ControlSignIn.ContainedUser && !probe.LoginExists && probe.CanCreateLogins == false)
        {
            yield return new PrerequisiteCheck(CheckSeverity.Warning, "You may not be allowed to create the agent's login",
                $"Your sign-in to {server.EffectiveName} lacks the ALTER ANY LOGIN permission. Ask an administrator to run the script below, or sign in as one.");
        }

        if (probe.Agents.FirstOrDefault(a => a.Id != _agentId && string.Equals(a.Name, _database.AgentName.Trim(), StringComparison.OrdinalIgnoreCase)) is { Name: { } taken })
        {
            yield return new PrerequisiteCheck(CheckSeverity.Warning, $"{database} already has an agent called '{taken}'",
                "It may be managed from another computer. Go back and choose another name, so the two can be told apart.");
        }

        if (probe.HasTables && _agents.Remote.All(a => a.Registration.ControlDatabase != database || a.ControlServer?.Id != server.Id) && probe.Agents.Count > 0)
        {
            yield return new PrerequisiteCheck(CheckSeverity.Info, $"{database} is used by {probe.Agents.Count} other agent(s) already",
                "They keep working. Each agent only sees its own settings.");
        }
    }
}

/// <summary>The agent's name and where its control database is.</summary>
public sealed partial class ControlDatabaseStep : WizardStep
{
    private readonly WizardContext _context;
    private readonly AgentDirectory _agents;

    public ControlDatabaseStep(WizardContext context, AgentDirectory agents)
    {
        _context = context;
        _agents = agents;

        // Most people keep every agent in one control database: start from the one already in use.
        if (agents.Remote.FirstOrDefault(a => a.ControlServer is not null) is { } other)
        {
            _selectedServer = other.ControlServer;
            _databaseName = other.Registration.ControlDatabase;
        }
        else if (context.Catalog.Servers is { Count: 1 } servers)
        {
            _selectedServer = servers[0];
        }
    }

    public override string Title => "Control database";

    public override string Description =>
        "This app and the agent meet in a small database on a SQL Server that both can reach. Several agents can share one.";

    [ObservableProperty]
    private string _agentName = string.Empty;

    public ObservableCollection<ServerRegistration> Servers => _context.Catalog.Servers;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DatabaseNote))]
    private ServerRegistration? _selectedServer;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DatabaseNote), nameof(DatabaseExists))]
    private string _databaseName = ControlScriptBuilder.DefaultDatabase;

    public ObservableCollection<PrerequisiteCheck> Checks { get; } = [];

    public ServerInfo? Info { get; private set; }

    public string Database => DatabaseName.Trim();

    public bool DatabaseExists => Info?.FindDatabase(Database) is not null;

    public string DatabaseNote =>
        Info is null || Database.Length == 0 ? string.Empty
        : DatabaseExists ? $"{Database} is there already. The app adds its tables if they're missing; other data in it isn't touched."
        : Info.IsAzureSqlDatabase ? string.Empty
        : $"{Database} doesn't exist yet. The app creates it.";

    public override async Task OnEnterAsync()
    {
        if (SelectedServer is not null && Info is null)
        {
            await LoadServerAsync();
        }
    }

    async partial void OnSelectedServerChanged(ServerRegistration? value) => await LoadServerAsync();

    partial void OnDatabaseNameChanged(string value) => RefreshChecks();

    private async Task LoadServerAsync()
    {
        Info = null;
        Checks.Clear();
        OnPropertyChanged(nameof(DatabaseNote));
        var server = SelectedServer;
        if (server is null)
        {
            return;
        }

        await LoadAsync($"Connecting to {server.EffectiveName}…", async () =>
        {
            var info = await _context.Catalog.InspectAsync(server);
            if (SelectedServer != server)
            {
                return;
            }

            Info = info;
            OnPropertyChanged(nameof(DatabaseNote));
            OnPropertyChanged(nameof(DatabaseExists));
            RefreshChecks();
        });
    }

    private void RefreshChecks()
    {
        Checks.Clear();
        if (Info is null || Database.Length == 0)
        {
            return;
        }

        if (Info.IsAzureSqlDatabase && !DatabaseExists)
        {
            Checks.Add(new PrerequisiteCheck(CheckSeverity.Blocker, $"Create {Database} first",
                "Databases in Azure SQL Database are made in the Azure portal (the smallest size is plenty). Create it there, then choose the server again."));
        }

        if (!Info.IsSysAdmin && !Info.IsAzureSqlDatabase)
        {
            Checks.Add(new PrerequisiteCheck(CheckSeverity.Warning, "You may not be allowed to set up the control database",
                "Your sign-in isn't a sysadmin. Creating the database, its tables and the agent's login needs CREATE DATABASE and ALTER ANY LOGIN, " +
                "or ownership of an existing database. If the script fails, ask an administrator to run it."));
        }

        Validate();
    }

    protected override string? GetProblem()
    {
        var name = AgentName.Trim();
        if (name.Length == 0)
        {
            return "Name the agent, for example after the server or the office it runs in.";
        }

        if (name.Length > 128)
        {
            return "Use a shorter name (up to 128 characters).";
        }

        if (_agents.Remote.Any(a => string.Equals(a.Name, name, StringComparison.CurrentCultureIgnoreCase)))
        {
            return $"There's an agent called '{name}' already. Choose another name.";
        }

        if (SelectedServer is null)
        {
            return "Choose the server for the control database.";
        }

        if (Error is not null)
        {
            return "The server couldn't be reached.";
        }

        if (Info is null)
        {
            return "Connecting…";
        }

        if (Database.Length == 0)
        {
            return "Enter the control database's name.";
        }

        if (Database.Length > 123)
        {
            return "Use a shorter database name.";
        }

        return Checks.Any(c => c.IsBlocking) ? "This server isn't ready; see the items marked in red." : null;
    }
}

/// <summary>How the agent signs in to the control database, and the address it uses.</summary>
public sealed partial class ControlSignInStep : WizardStep
{
    private readonly ControlDatabaseStep _database;
    private string? _suggestedLogin;
    private ServerRegistration? _addressFor;

    public ControlSignInStep(ControlDatabaseStep database, bool emailReady)
    {
        _database = database;
        EmailReady = emailReady;
        _emailAlerts = emailReady;
    }

    public override string Title => "Sign-in";

    public override string Description =>
        "Choose how the agent signs in to the control database. It may only read its own settings and report back; it gets no other permissions there.";

    public ObservableCollection<Choice<ControlSignIn>> Options { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWindows), nameof(UsesPassword), nameof(PrincipalLabel))]
    private ControlSignIn _signIn = ControlSignIn.SqlLogin;

    [ObservableProperty]
    private string _loginName = string.Empty;

    [ObservableProperty]
    private string _windowsAccount = string.Empty;

    [ObservableProperty]
    private string _agentAddress = string.Empty;

    [ObservableProperty]
    private bool _emailAlerts;

    /// <summary>This app's email settings are complete, so an agent can use them.</summary>
    public bool EmailReady { get; }

    public bool IsWindows => SignIn == ControlSignIn.WindowsAccount;

    public bool UsesPassword => !IsWindows;

    public string PrincipalLabel => SignIn == ControlSignIn.ContainedUser ? "User name" : "Login name";

    public string Principal => IsWindows ? WindowsAccount.Trim() : LoginName.Trim();

    public string AddressHint => _database.SelectedServer is { } server && !string.Equals(SuggestAddress(server.Address), server.Address.Trim(), StringComparison.OrdinalIgnoreCase)
        ? $"'{server.Address}' only works on this computer, so the agent gets this computer's name instead. Change it if its server reaches SQL Server another way."
        : "Change it when the agent's server reaches SQL Server by another name, address or port.";

    public override Task OnEnterAsync()
    {
        var azure = _database.Info?.IsAzureSqlDatabase == true;
        Options.Clear();
        if (azure)
        {
            Options.Add(new(ControlSignIn.ContainedUser, "A user in the control database",
                "The app makes a user with a long random password that only exists in the control database, and puts the password in the agent's package."));
        }
        else
        {
            Options.Add(new(ControlSignIn.SqlLogin, "A SQL Server login (recommended)",
                "The app makes a login with a long random password and puts it in the agent's package. Works whatever domain the agent's server is in."));
            Options.Add(new(ControlSignIn.WindowsAccount, "The computer account of the agent's server",
                "No password to keep. The agent runs as its server's system account, which SQL Server sees as DOMAIN\\SERVER$. Both servers must be in the same or trusted domains."));
        }

        if (Options.All(o => o.Value != SignIn))
        {
            SignIn = Options[0].Value;
        }

        // Follow the agent's name until the user types their own login name.
        var suggestion = ControlScriptBuilder.SuggestLogin(_database.AgentName.Trim());
        if (LoginName.Length == 0 || LoginName == _suggestedLogin)
        {
            LoginName = suggestion;
        }

        _suggestedLogin = suggestion;

        if (_database.SelectedServer is { } server && (AgentAddress.Length == 0 || !ReferenceEquals(server, _addressFor)))
        {
            AgentAddress = SuggestAddress(server.Address);
            _addressFor = server;
        }

        OnPropertyChanged(nameof(AddressHint));
        return Task.CompletedTask;
    }

    private static string SuggestAddress(string address) => ControlScriptBuilder.SuggestAgentAddress(address, Environment.MachineName);

    protected override string? GetProblem()
    {
        if (IsWindows)
        {
            var account = WindowsAccount.Trim();
            if (account.Length == 0)
            {
                return "Enter the computer account of the agent's server, for example CONTOSO\\APPSRV01$.";
            }

            if (account.IndexOf('\\') is <= 0 || account.EndsWith('\\') || account.Length > 128)
            {
                return "Enter the account as DOMAIN\\NAME, for example CONTOSO\\APPSRV01$.";
            }

            if (account.StartsWith("NT AUTHORITY\\", StringComparison.OrdinalIgnoreCase) || account.StartsWith("BUILTIN\\", StringComparison.OrdinalIgnoreCase))
            {
                return "Those accounts only exist on each computer. Enter the server's domain computer account, for example CONTOSO\\APPSRV01$.";
            }
        }
        else
        {
            var login = LoginName.Trim();
            if (login.Length == 0)
            {
                return $"Enter a {PrincipalLabel.ToLowerInvariant()} for the agent.";
            }

            if (login.Length > 128)
            {
                return "Use a shorter name (up to 128 characters).";
            }

            if (login.Contains('\\'))
            {
                return "A SQL Server login or user name can't contain a backslash.";
            }
        }

        return AgentAddress.Trim().Length == 0 ? "Enter the address the agent uses to reach the server." : null;
    }
}
