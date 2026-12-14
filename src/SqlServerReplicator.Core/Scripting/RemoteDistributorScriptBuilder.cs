namespace SqlServerReplicator.Core.Scripting;

/// <summary>Connects a publisher to a distributor on another server.</summary>
public sealed record RemoteDistributorRequest
{
    public required ScriptTarget Publisher { get; init; }

    /// <summary>The publisher's <c>@@SERVERNAME</c>.</summary>
    public required string PublisherReplicationName { get; init; }

    public required ScriptTarget Distributor { get; init; }

    /// <summary>The distributor's <c>@@SERVERNAME</c>.</summary>
    public required string DistributorReplicationName { get; init; }

    /// <summary>Set up distribution on the distributor first, because it isn't a distributor yet.</summary>
    public DistributionSetupRequest? DistributorSetup { get; init; }

    /// <summary>The distribution database on the distributor that stores this publisher's changes.</summary>
    public required string DistributionDatabase { get; init; }

    /// <summary>Where the Snapshot Agent writes this publisher's snapshots, as a path the distributor can reach.</summary>
    public required string SnapshotFolder { get; init; }

    /// <summary>
    /// The distributor's administrative password: the password of its <c>distributor_admin</c> login,
    /// which the publisher uses to connect to the distributor.
    /// </summary>
    public required string AdministratorPassword { get; init; }

    /// <summary>
    /// Set <see cref="AdministratorPassword"/> on the distributor first. Only safe when no other publisher
    /// uses the distributor, because those publishers keep using the old password. Always done when
    /// <see cref="DistributorSetup"/> is set, because a new distributor gets a random password.
    /// </summary>
    public bool SetAdministratorPassword { get; init; }

    /// <summary>Register the publisher at the distributor. False when the distributor already lists it.</summary>
    public bool RegisterPublisher { get; init; } = true;

    /// <summary>How agents at the distributor sign in to the publisher.</summary>
    public ConnectionCredential PublisherConnection { get; init; } = ConnectionCredential.Impersonate;

    /// <summary>
    /// Whether the publisher trusts the distributor's certificate without validating it. SQL Server 2025
    /// encrypts the connection to the distributor and validates the certificate by default, which fails for
    /// the self-signed certificate of a new installation. Null when the publisher's version has no such option.
    /// </summary>
    public bool? TrustDistributorCertificate { get; init; }
}

/// <summary>
/// Scripts for a publisher that uses a distributor on another server. Microsoft recommends a remote
/// distributor for busy publishers, because the agents then run on the distributor instead of the publisher,
/// and several publishers can share one distributor.
/// </summary>
public static class RemoteDistributorScriptBuilder
{
    public static ReplicationScript Build(RemoteDistributorRequest request)
    {
        Validate(request);
        var p = request.Publisher;
        var d = request.Distributor;
        var script = new ReplicationScript($"Connect {p.DisplayName} to the distributor on {d.DisplayName}");

        if (request.DistributorSetup is { } setup)
        {
            script.AddRange(DistributionScriptBuilder.Build(setup).Steps);
        }

        var passwordLabel = $"Administrative password of distributor {request.DistributorReplicationName}";
        if (request.SetAdministratorPassword || request.DistributorSetup is not null)
        {
            script.Add(StepFactory.Exec(d, "master", $"Set the administrative password of the distributor on {d.DisplayName}",
                new ProcCall("sys.sp_changedistributor_password")
                    .Secret("password", request.AdministratorPassword, passwordLabel)));
        }

        if (request.RegisterPublisher)
        {
            var addPublisher = new ProcCall("sys.sp_adddistpublisher")
                .Arg("publisher", request.PublisherReplicationName)
                .Arg("distribution_db", request.DistributionDatabase)
                .Arg("security_mode", request.PublisherConnection.SecurityMode);
            if (request.PublisherConnection.Mode == ConnectionCredentialMode.SqlLogin)
            {
                addPublisher
                    .Arg("login", request.PublisherConnection.SqlLoginName)
                    .Secret("password", request.PublisherConnection.SqlPassword,
                        $"Password for SQL login '{request.PublisherConnection.Login}' on publisher {request.PublisherReplicationName}");
            }

            addPublisher
                .Arg("working_directory", request.SnapshotFolder)
                .TrueFalse("trusted", false)
                .Arg("thirdparty_flag", 0)
                .Arg("publisher_type", "MSSQLSERVER");
            script.Add(StepFactory.Exec(d, "master", $"Allow {p.DisplayName} to publish through the distributor on {d.DisplayName}", addPublisher));
        }

        // The distributor must know the publisher before this runs: sp_adddistributor asks it for the
        // publisher's distribution database over the new link.
        var useDistributor = new ProcCall("sys.sp_adddistributor")
            .Arg("distributor", request.DistributorReplicationName)
            .Secret("password", request.AdministratorPassword, passwordLabel);
        if (request.TrustDistributorCertificate is { } trust)
        {
            useDistributor.Arg("trust_distributor_certificate", trust ? "yes" : "no");
        }

        script.Add(StepFactory.Exec(p, "master", $"Make {p.DisplayName} use the distributor on {d.DisplayName}", useDistributor));
        return script;
    }

    public static void Validate(RemoteDistributorRequest request)
    {
        if (string.Equals(request.PublisherReplicationName, request.DistributorReplicationName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The distributor must be a different server than the publisher.", nameof(request));
        }

        if (string.IsNullOrEmpty(request.AdministratorPassword))
        {
            throw new ArgumentException("Enter the distributor's administrative password.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.DistributionDatabase))
        {
            throw new ArgumentException("Choose a distribution database.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.SnapshotFolder))
        {
            throw new ArgumentException("Enter a snapshot folder.", nameof(request));
        }

        if (request.DistributorSetup is { } setup &&
            !string.Equals(setup.DistributionDatabase, request.DistributionDatabase, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The new distributor's distribution database must be the one the publisher uses.", nameof(request));
        }
    }

    /// <summary>
    /// Stops a publisher from using its remote distributor: removes the setting at the publisher, then the
    /// publisher's entry at the distributor (when the distributor is registered in the app). The publisher
    /// must not have publications left.
    /// </summary>
    public static ReplicationScript Disconnect(ScriptTarget publisher, string publisherReplicationName, ScriptTarget? distributor, string distributorReplicationName)
    {
        var script = new ReplicationScript($"Stop using the distributor on {distributorReplicationName} for {publisher.DisplayName}");
        script.Add(StepFactory.Exec(publisher, "master", $"Stop {publisher.DisplayName} from using the distributor on {distributorReplicationName}",
            new ProcCall("sys.sp_dropdistributor")));
        if (distributor is not null)
        {
            script.Add(StepFactory.Exec(distributor, "master", $"Remove {publisherReplicationName} from the publishers of the distributor on {distributor.DisplayName}",
                new ProcCall("sys.sp_dropdistpublisher").Arg("publisher", publisherReplicationName)));
        }

        return script;
    }

    /// <summary>
    /// A distributor must run the same or a later major version of SQL Server than its publishers.
    /// </summary>
    public static bool IsVersionCompatible(int distributorMajorVersion, int publisherMajorVersion) =>
        distributorMajorVersion >= publisherMajorVersion;

    /// <summary>A strong random password for a new distributor's administrative login.</summary>
    public static string GeneratePassword()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(24);
        // The prefix guarantees every character class, so the password meets Windows complexity rules.
        return "Aa1!" + new string(bytes.Select(b => alphabet[b % alphabet.Length]).ToArray());
    }
}
