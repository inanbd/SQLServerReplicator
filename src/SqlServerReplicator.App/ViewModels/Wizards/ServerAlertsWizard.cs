using System.Globalization;
using SqlServerReplicator.Core.Alerts;
using SqlServerReplicator.Core.Capabilities;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.App.ViewModels.Wizards;

/// <summary>
/// Sets up SQL Server Agent on one or more servers to email replication alerts through Database
/// Mail, so alerts arrive even when this app isn't running.
/// </summary>
public sealed class ServerAlertsWizard : WizardViewModel
{
    private readonly WizardContext _context;
    private readonly AlertServersStep _servers;
    private readonly AlertMailStep _mail;
    private readonly AlertRecipientsStep _recipients;
    private readonly ReviewStep _review;

    public ServerAlertsWizard(WizardContext context, ServerRegistration? server, EmailSettings appEmail)
        : base("Email alerts from SQL Server", "SQL Server Agent emails you when replication needs attention, even when this app isn't running.")
    {
        _context = context;
        _servers = new AlertServersStep(context, server);
        _mail = new AlertMailStep(_servers, appEmail);
        _recipients = new AlertRecipientsStep(appEmail);
        _review = new ReviewStep("Set up email alerts", BuildAsync, context.Dialogs);
        var execution = new ExecutionStep(context.Execution, () => _review.Script,
            "Email alerts are set up",
            "SQL Server Agent emails the addresses you entered when the chosen alerts are raised. If you asked for a test email, check that it arrived.");
        Initialize(_servers, _mail, _recipients, _review, execution);
    }

    private async Task<ReviewContent> BuildAsync()
    {
        var selected = _servers.Selected.ToList();
        var checks = new List<PrerequisiteCheck>();
        var requests = new List<ServerAlertRequest>();
        foreach (var choice in selected)
        {
            var info = await _context.Catalog.InspectAsync(choice.Server);
            var distribution = info.Distributor.IsInstalled && info.IsOwnDistributor
                ? (await Task.Run(() => _context.Inspector.GetDistributorDetailsAsync(choice.Server))).DistributionDatabases.ToList()
                : [];
            var request = new ServerAlertRequest
            {
                Server = ScriptTarget.For(choice.Server),
                ExistingAgentProfile = choice.State.AgentSendsMail ? choice.State.AgentMailProfile : null,
                Account = choice.State.AgentSendsMail ? null : _mail.ToAccount(),
                OperatorName = _recipients.OperatorName.Trim(),
                OperatorEmail = _recipients.Email,
                Alerts = _recipients.SelectedAlerts,
                DistributionDatabases = distribution,
                SendTestEmail = _recipients.SendTestEmail,
            };
            requests.Add(request);
            checks.AddRange(ServerAlertsChecks.For(choice.Server.EffectiveName, info, request));
        }

        var blocked = checks.Any(c => c.Severity == CheckSeverity.Blocker);
        var script = blocked ? new ReplicationScript("Set up email alerts") : ServerAlertScriptBuilder.Build(requests);
        var newProfiles = selected.Where(s => !s.State.AgentSendsMail).Select(s => s.Name).ToList();
        var kept = selected.Where(s => s.State.AgentSendsMail).Select(s => $"{s.Name} ('{s.State.AgentMailProfile}')").ToList();
        var summary = new List<SummaryItem>
        {
            new("Servers", string.Join(", ", selected.Select(s => s.Name))),
            new("Recipients", string.Join(", ", EmailSettings.SplitAddresses(_recipients.Email))),
            new("Alerts", string.Join(", ", ServerAlertCatalog.All.Where(a => _recipients.SelectedAlerts.Contains(a.Kind)).Select(a => a.Title.ToLowerInvariant()))),
        };
        if (newProfiles.Count > 0)
        {
            summary.Add(new("New mail profile", $"'{ServerAlertRequest.DefaultProfileName}' via {_mail.MailServer.Trim()}:{_mail.Port.Trim()}, on {string.Join(", ", newProfiles)}"));
        }

        if (kept.Count > 0)
        {
            summary.Add(new("Existing mail profile", string.Join(", ", kept)));
        }

        summary.Add(new("Test email", _recipients.SendTestEmail ? "Sent from every server" : "No"));
        return new ReviewContent(summary, script, checks);
    }
}

/// <summary>What the review page points out for one server.</summary>
internal static class ServerAlertsChecks
{
    public static IEnumerable<PrerequisiteCheck> For(string name, ServerInfo info, ServerAlertRequest request)
    {
        if (ReplicationCapabilities.CanEmailAlerts(info) is { IsSupported: false } capability)
        {
            yield return new PrerequisiteCheck(CheckSeverity.Blocker, $"{name} can't send alerts", capability.Reason!);
            yield break;
        }

        if (!info.IsSysAdmin)
        {
            yield return new PrerequisiteCheck(CheckSeverity.Blocker, $"{name}: sysadmin is needed",
                "Turning on Database Mail and changing SQL Server Agent's settings needs the sysadmin role. Sign in with an administrator login.");
        }

        if (info.AgentState == AgentServiceState.Stopped)
        {
            yield return new PrerequisiteCheck(CheckSeverity.Warning, $"{name}: SQL Server Agent isn't running",
                "Alerts are raised by SQL Server Agent, so none are sent while it's stopped. Start the SQL Server Agent service and set it to start automatically.");
        }

        if (request.ExistingAgentProfile is null)
        {
            yield return new PrerequisiteCheck(CheckSeverity.Info, $"{name}: restart SQL Server Agent afterwards",
                $"SQL Server Agent starts using the new mail profile '{request.ProfileName}' after it restarts. Alerts raised before then are logged but not emailed. " +
                "Restart the SQL Server Agent service when convenient; replication agents set to run continuously start again with it.");
        }

        if (request.DistributionDatabases.Count == 0 &&
            request.Alerts.Any(ServerAlertScriptBuilder.NeedsThreshold))
        {
            yield return new PrerequisiteCheck(CheckSeverity.Info, $"{name} isn't a distributor",
                "Delay, expiration and slow merge warnings are raised by distributors. On this server only agent alerts apply, for example those of pull subscriptions.");
        }
    }
}

/// <summary>A server in the list, with what it can do about alerts.</summary>
public sealed partial class AlertServerChoice(ServerRegistration server) : ObservableObject
{
    public ServerRegistration Server { get; } = server;
    public string Name => Server.EffectiveName;

    /// <summary>What screen readers hear for it in its list.</summary>
    public override string ToString() => Name;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isAvailable;

    [ObservableProperty]
    private string _status = "Checking…";

    public ServerAlertState State { get; set; } = ServerAlertState.Unknown;
    public bool IsDistributor { get; set; }
}

public sealed partial class AlertServersStep : WizardStep
{
    private readonly WizardContext _context;
    private readonly Guid? _initial;
    private bool _loaded;

    public AlertServersStep(WizardContext context, ServerRegistration? server)
    {
        _context = context;
        _initial = server?.Id;
    }

    public override string Title => "Servers";
    public override string Description => "Choose the servers that should email alerts. Replication agents run on distributors, and on subscribers for pull subscriptions.";

    public ObservableCollection<AlertServerChoice> Servers { get; } = [];

    public IEnumerable<AlertServerChoice> Selected => Servers.Where(s => s.IsSelected && s.IsAvailable);

    /// <summary>Selected servers that need a new mail profile (SQL Server Agent doesn't send mail yet).</summary>
    public bool NeedsMailAccount => Selected.Any(s => !s.State.AgentSendsMail);

    public override async Task OnEnterAsync()
    {
        if (_loaded)
        {
            return;
        }

        await LoadAsync("Checking your servers…", async () =>
        {
            var choices = _context.Catalog.Servers.Select(s => new AlertServerChoice(s)).ToList();
            foreach (var choice in choices)
            {
                choice.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(AlertServerChoice.IsSelected))
                    {
                        Validate();
                    }
                };
                Servers.Add(choice);
            }

            await Task.WhenAll(choices.Select(CheckAsync));
            _loaded = true;
        });
    }

    private async Task CheckAsync(AlertServerChoice choice)
    {
        try
        {
            var info = await _context.Catalog.InspectAsync(choice.Server);
            choice.IsDistributor = info.IsOwnDistributor;
            if (ReplicationCapabilities.CanEmailAlerts(info) is { IsSupported: false } capability)
            {
                choice.Status = capability.Reason!;
                return;
            }

            choice.State = await Task.Run(() => _context.Inspector.GetServerAlertStateAsync(choice.Server));
            choice.IsAvailable = true;
            choice.Status = Describe(info, choice.State);
            choice.IsSelected = _initial is { } id ? choice.Server.Id == id : info.IsOwnDistributor;
        }
        catch (Exception ex)
        {
            choice.Status = SqlErrorTranslator.ToFriendlyMessage(ex);
        }
    }

    private static string Describe(ServerInfo info, ServerAlertState state)
    {
        var parts = new List<string> { info.IsOwnDistributor ? "Distributor" : "Not a distributor" };
        parts.Add(state.AgentSendsMail ? $"Agent sends mail with '{state.AgentMailProfile}'" : "Agent doesn't send mail yet");
        var emailed = ServerAlertCatalog.All.Count(a => a.Messages.Any(m => state.EmailedReplicationMessages.Contains(m.MessageId)));
        if (emailed > 0)
        {
            parts.Add(emailed == 1 ? "1 replication alert already emailed" : $"{emailed} replication alerts already emailed");
        }

        if (info.AgentState == AgentServiceState.Stopped)
        {
            parts.Add("SQL Server Agent is stopped");
        }

        return string.Join(" · ", parts);
    }

    protected override string? GetProblem() =>
        Servers.Count == 0 ? "Register a server on the Servers page first." :
        !Selected.Any() ? "Choose at least one server." : null;
}

public sealed partial class AlertMailStep : WizardStep
{
    private readonly AlertServersStep _servers;
    private readonly EmailSettings _appEmail;

    public AlertMailStep(AlertServersStep servers, EmailSettings appEmail)
    {
        _servers = servers;
        _appEmail = appEmail;
        CanCopyAppSettings = !string.IsNullOrWhiteSpace(appEmail.Host);
    }

    public override string Title => "Mail server";
    public override string Description => "Database Mail sends through an SMTP server. These settings are stored on each server, in msdb.";

    [ObservableProperty]
    private bool _needsAccount;

    [ObservableProperty]
    private string? _profilesText;

    [ObservableProperty]
    private string _mailServer = string.Empty;

    [ObservableProperty]
    private string _port = "587";

    [ObservableProperty]
    private bool _enableSsl = true;

    [ObservableProperty]
    private string? _userName;

    [ObservableProperty]
    private string? _password;

    [ObservableProperty]
    private string _fromAddress = string.Empty;

    [ObservableProperty]
    private string _displayName = "SQL Server replication";

    public bool CanCopyAppSettings { get; }

    public override Task OnEnterAsync()
    {
        NeedsAccount = _servers.NeedsMailAccount;
        var kept = _servers.Selected.Where(s => s.State.AgentSendsMail).Select(s => $"{s.Name} ('{s.State.AgentMailProfile}')").ToList();
        var created = _servers.Selected.Where(s => !s.State.AgentSendsMail).Select(s => s.Name).ToList();
        ProfilesText = (kept.Count > 0 ? $"Already sending mail, so their profile is kept: {string.Join(", ", kept)}. " : string.Empty) +
                       (created.Count > 0 ? $"A new profile is created with the settings below on: {string.Join(", ", created)}." : "Nothing to set up on this page.");
        return Task.CompletedTask;
    }

    [RelayCommand]
    private void CopyAppSettings()
    {
        MailServer = _appEmail.Host;
        Port = _appEmail.Port.ToString(CultureInfo.CurrentCulture);
        EnableSsl = _appEmail.Security != EmailSecurity.None;
        UserName = _appEmail.UserName;
        Password = _appEmail.Password;
        FromAddress = _appEmail.From;
    }

    public DatabaseMailAccount ToAccount() => new()
    {
        MailServer = MailServer.Trim(),
        Port = int.TryParse(Port, NumberStyles.Integer, CultureInfo.CurrentCulture, out var port) ? port : 0,
        EnableSsl = EnableSsl,
        FromAddress = FromAddress.Trim(),
        DisplayName = string.IsNullOrWhiteSpace(DisplayName) ? "SQL Server replication" : DisplayName.Trim(),
        UserName = string.IsNullOrWhiteSpace(UserName) ? null : UserName.Trim(),
        Password = Password,
    };

    protected override string? GetProblem()
    {
        if (!NeedsAccount)
        {
            return null;
        }

        var account = ToAccount();
        if (string.IsNullOrWhiteSpace(account.MailServer))
        {
            return "Enter the mail server.";
        }

        if (account.Port is < 1 or > 65535)
        {
            return "The port must be a number from 1 to 65535.";
        }

        if (!EmailSettings.IsValidAddress(account.FromAddress))
        {
            return "Enter the address the emails are sent from.";
        }

        return account.UserName is not null && string.IsNullOrEmpty(account.Password)
            ? "Enter the password for the mail server, or clear the user name to send without signing in."
            : null;
    }
}

/// <summary>An alert the person can choose.</summary>
public sealed partial class AlertChoice(ServerAlertDefinition definition) : ObservableObject
{
    public ServerAlertDefinition Definition { get; } = definition;
    public string Title => Definition.Title;
    public string Description => Definition.Description;

    /// <summary>What screen readers hear for it in its list.</summary>
    public override string ToString() => Title;

    [ObservableProperty]
    private bool _isSelected = definition.OnByDefault;
}

public sealed partial class AlertRecipientsStep : WizardStep
{
    public AlertRecipientsStep(EmailSettings appEmail)
    {
        _email = appEmail.To;
        Alerts = ServerAlertCatalog.All.Select(a => new AlertChoice(a)).ToList();
        foreach (var alert in Alerts)
        {
            alert.PropertyChanged += (_, _) => Validate();
        }
    }

    public override string Title => "Recipients";
    public override string Description => "SQL Server Agent emails an operator: a name with one or more addresses.";

    public IReadOnlyList<AlertChoice> Alerts { get; }

    public IReadOnlyCollection<ServerAlertKind> SelectedAlerts => Alerts.Where(a => a.IsSelected).Select(a => a.Definition.Kind).ToList();

    [ObservableProperty]
    private string _email;

    [ObservableProperty]
    private string _operatorName = ServerAlertRequest.DefaultOperatorName;

    [ObservableProperty]
    private bool _sendTestEmail = true;

    protected override string? GetProblem()
    {
        var errors = ServerAlertScriptBuilder.Validate(new ServerAlertRequest
        {
            Server = new ScriptTarget(Guid.Empty, string.Empty, string.Empty),
            ExistingAgentProfile = "checked on the mail server page",
            OperatorName = OperatorName,
            OperatorEmail = Email,
            Alerts = SelectedAlerts,
        });
        return errors.Count > 0 ? errors[0] : null;
    }
}
