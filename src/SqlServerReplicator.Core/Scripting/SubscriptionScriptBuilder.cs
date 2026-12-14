using SqlServerReplicator.Core.Models;

namespace SqlServerReplicator.Core.Scripting;

public enum InitializationMode
{
    /// <summary>Copy schema and data from the snapshot (default).</summary>
    Snapshot,
    /// <summary>The subscriber already has the schema and data; only add replication objects.</summary>
    ReplicationSupportOnly,
}

public sealed record SubscriptionRequest
{
    public required ScriptTarget Publisher { get; init; }

    /// <summary>The publisher's <c>@@SERVERNAME</c> (used by pull subscriptions).</summary>
    public required string PublisherReplicationName { get; init; }
    public required string PublisherDatabase { get; init; }
    public required string Publication { get; init; }
    public ReplicationType PublicationType { get; init; } = ReplicationType.Transactional;

    /// <summary>Only needed when a step runs on the subscriber (create database, pull subscription).</summary>
    public ScriptTarget? Subscriber { get; init; }

    /// <summary>The name the publisher uses for the subscriber: its <c>@@SERVERNAME</c>, or the FQDN for Azure SQL Database.</summary>
    public required string SubscriberReplicationName { get; init; }
    public required string SubscriberDatabase { get; init; }
    public bool CreateSubscriberDatabase { get; init; }
    public SubscriptionKind Kind { get; init; } = SubscriptionKind.Push;
    public InitializationMode Initialization { get; init; } = InitializationMode.Snapshot;
    public AgentSecurity AgentSecurity { get; init; } = AgentSecurity.ServiceAccount;
    public AgentSchedule Schedule { get; init; } = AgentSchedule.Continuous;

    /// <summary>How a push agent connects to the subscriber.</summary>
    public ConnectionCredential SubscriberConnection { get; init; } = ConnectionCredential.Impersonate;

    /// <summary>Pull only: the distributor's <c>@@SERVERNAME</c>.</summary>
    public string? DistributorReplicationName { get; init; }

    /// <summary>Pull only: how the subscriber's agent connects to the distributor.</summary>
    public ConnectionCredential DistributorConnection { get; init; } = ConnectionCredential.Impersonate;

    /// <summary>
    /// Merge pull only: how the subscriber's Merge Agent connects to the publisher. Null uses
    /// <see cref="DistributorConnection"/> (the publisher is usually its own distributor).
    /// </summary>
    public ConnectionCredential? PublisherConnection { get; init; }

    /// <summary>Pull only: must match the publication's immediate_sync setting.</summary>
    public bool PublicationImmediateSync { get; init; } = true;
}

/// <summary>Creates push and pull subscriptions to snapshot, transactional and merge publications.</summary>
public static class SubscriptionScriptBuilder
{
    public static ReplicationScript Build(SubscriptionRequest request)
    {
        var script = new ReplicationScript(
            $"Subscribe {request.SubscriberReplicationName}.{request.SubscriberDatabase} to '{request.Publication}'");
        script.AddRange(BuildSteps(request));
        return script;
    }

    public static IEnumerable<ScriptStep> BuildSteps(SubscriptionRequest request)
    {
        if (!request.PublicationType.IsSetupSupported())
        {
            throw new NotSupportedException($"Subscriptions to {request.PublicationType.DisplayName()} publications can't be created by this version yet.");
        }

        var nameError = NameRules.ValidateDatabaseName(request.SubscriberDatabase);
        if (nameError is not null)
        {
            throw new ArgumentException(nameError, nameof(request));
        }

        if ((request.CreateSubscriberDatabase || request.Kind == SubscriptionKind.Pull) && request.Subscriber is null)
        {
            throw new ArgumentException("The subscriber server must be registered for this kind of subscription.", nameof(request));
        }

        if (request.Kind == SubscriptionKind.Pull && string.IsNullOrWhiteSpace(request.DistributorReplicationName))
        {
            throw new ArgumentException("Pull subscriptions need the distributor's name.", nameof(request));
        }

        var steps = new List<ScriptStep>();
        if (request.CreateSubscriberDatabase)
        {
            steps.Add(CreateDatabaseIfMissing(request.Subscriber!, request.SubscriberDatabase));
        }

        steps.AddRange(request.PublicationType == ReplicationType.Merge
            ? request.Kind == SubscriptionKind.Push ? MergeScriptBuilder.PushSubscriptionSteps(request) : MergeScriptBuilder.PullSubscriptionSteps(request)
            : request.Kind == SubscriptionKind.Push ? PushSteps(request) : PullSteps(request));
        return steps;
    }

    public static ScriptStep CreateDatabaseIfMissing(ScriptTarget server, string database) =>
        StepFactory.Sql(server, "master", $"Create database '{database}' on {server.DisplayName} if it doesn't exist",
            $"IF DB_ID({TSql.Literal(database)}) IS NULL\n    CREATE DATABASE {TSql.QuoteName(database)};");

    private static IEnumerable<ScriptStep> PushSteps(SubscriptionRequest r)
    {
        yield return StepFactory.Exec(r.Publisher, r.PublisherDatabase,
            $"Register subscriber {r.SubscriberReplicationName}.{r.SubscriberDatabase} on publication '{r.Publication}'",
            new ProcCall("sys.sp_addsubscription")
                .Arg("publication", r.Publication)
                .Arg("subscriber", r.SubscriberReplicationName)
                .Arg("destination_db", r.SubscriberDatabase)
                .Arg("subscription_type", "Push")
                .Arg("sync_type", SyncType(r.Initialization))
                .Arg("article", "all")
                .Arg("update_mode", "read only")
                .Arg("subscriber_type", 0));

        var agent = new ProcCall("sys.sp_addpushsubscription_agent")
            .Arg("publication", r.Publication)
            .Arg("subscriber", r.SubscriberReplicationName)
            .Arg("subscriber_db", r.SubscriberDatabase)
            .Arg("job_login", r.AgentSecurity.JobLogin)
            .Secret("job_password", r.AgentSecurity.JobPassword, r.AgentSecurity.PasswordLabel)
            .Arg("subscriber_security_mode", r.SubscriberConnection.SecurityMode);
        if (r.SubscriberConnection.Mode == ConnectionCredentialMode.SqlLogin)
        {
            agent.Arg("subscriber_login", r.SubscriberConnection.SqlLoginName)
                .Secret("subscriber_password", r.SubscriberConnection.SqlPassword,
                    $"Password for SQL login '{r.SubscriberConnection.Login}' on subscriber {r.SubscriberReplicationName}");
        }

        r.Schedule.ApplyTo(agent, onDemandType: 2);
        agent.Arg("dts_package_location", "Distributor");

        yield return StepFactory.Exec(r.Publisher, r.PublisherDatabase,
            $"Create the Distribution Agent for {r.SubscriberReplicationName} ({r.Schedule.Describe().ToLowerInvariant()})", agent);
    }

    private static IEnumerable<ScriptStep> PullSteps(SubscriptionRequest r)
    {
        var subscriber = r.Subscriber!;

        yield return StepFactory.Exec(subscriber, r.SubscriberDatabase,
            $"Create the pull subscription in '{r.SubscriberDatabase}'",
            new ProcCall("sys.sp_addpullsubscription")
                .Arg("publisher", r.PublisherReplicationName)
                .Arg("publisher_db", r.PublisherDatabase)
                .Arg("publication", r.Publication)
                .TrueFalse("independent_agent", true)
                .Arg("subscription_type", "pull")
                .Arg("update_mode", "read only")
                .Bit("immediate_sync", r.PublicationImmediateSync));

        if (r.DistributorConnection.Mode == ConnectionCredentialMode.SqlLogin)
        {
            // The distributor password is stored in the subscriber database; Microsoft recommends a master key there.
            yield return DistributionScriptBuilder.CreateMasterKeyStep(subscriber, r.SubscriberDatabase);
        }

        var agent = new ProcCall("sys.sp_addpullsubscription_agent")
            .Arg("publisher", r.PublisherReplicationName)
            .Arg("publisher_db", r.PublisherDatabase)
            .Arg("publication", r.Publication)
            .Arg("distributor", r.DistributorReplicationName)
            .Arg("distributor_security_mode", r.DistributorConnection.SecurityMode);
        if (r.DistributorConnection.Mode == ConnectionCredentialMode.SqlLogin)
        {
            agent.Arg("distributor_login", r.DistributorConnection.SqlLoginName)
                .Secret("distributor_password", r.DistributorConnection.SqlPassword,
                    $"Password for SQL login '{r.DistributorConnection.Login}' on distributor {r.DistributorReplicationName}");
        }

        agent.TrueFalse("enabled_for_syncmgr", false);
        r.Schedule.ApplyTo(agent, onDemandType: 2);
        agent
            .Arg("job_login", r.AgentSecurity.JobLogin)
            .Secret("job_password", r.AgentSecurity.JobPassword, r.AgentSecurity.PasswordLabel)
            .Arg("publication_type", r.PublicationType == ReplicationType.Snapshot ? 1 : 0);

        yield return StepFactory.Exec(subscriber, r.SubscriberDatabase,
            $"Create the Distribution Agent on {subscriber.DisplayName} ({r.Schedule.Describe().ToLowerInvariant()})", agent);

        yield return StepFactory.Exec(r.Publisher, r.PublisherDatabase,
            $"Register the pull subscription on publication '{r.Publication}'",
            new ProcCall("sys.sp_addsubscription")
                .Arg("publication", r.Publication)
                .Arg("subscriber", r.SubscriberReplicationName)
                .Arg("destination_db", r.SubscriberDatabase)
                .Arg("subscription_type", "pull")
                .Arg("sync_type", SyncType(r.Initialization))
                .Arg("article", "all")
                .Arg("update_mode", "read only")
                .Arg("subscriber_type", 0));
    }

    private static string SyncType(InitializationMode mode) =>
        mode == InitializationMode.ReplicationSupportOnly ? "replication support only" : "automatic";
}
