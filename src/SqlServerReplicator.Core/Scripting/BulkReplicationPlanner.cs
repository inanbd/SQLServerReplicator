using SqlServerReplicator.Core.Models;

namespace SqlServerReplicator.Core.Scripting;

/// <summary>One source database in a bulk replication run.</summary>
public sealed record BulkDatabaseItem
{
    public required string Database { get; init; }
    public required IReadOnlyList<ArticleSelection> Articles { get; init; }
    public required string PublicationName { get; init; }
    public bool EnableDatabaseForPublishing { get; init; } = true;
    public bool CreateLogReaderAgent { get; init; } = true;
}

/// <summary>A server that receives a copy of every selected database.</summary>
public sealed record BulkSubscriber
{
    public required ScriptTarget Server { get; init; }
    public required string ReplicationName { get; init; }

    /// <summary>Destination database name pattern, e.g. "{Database}" or "{Database}_Copy".</summary>
    public string DatabaseNamePattern { get; init; } = "{Database}";
    public bool CreateDatabases { get; init; } = true;
    public ConnectionCredential Connection { get; init; } = ConnectionCredential.Impersonate;
}

public sealed record BulkReplicationRequest
{
    public required ScriptTarget Publisher { get; init; }
    public required string PublisherReplicationName { get; init; }
    public ReplicationType Type { get; init; } = ReplicationType.Transactional;
    public required IReadOnlyList<BulkDatabaseItem> Databases { get; init; }
    public required IReadOnlyList<BulkSubscriber> Subscribers { get; init; }
    public AgentSecurity AgentSecurity { get; init; } = AgentSecurity.ServiceAccount;
    public AgentSchedule SnapshotSchedule { get; init; } = AgentSchedule.OnDemand;
    public AgentSchedule DistributionSchedule { get; init; } = AgentSchedule.Continuous;
    public bool StartSnapshots { get; init; } = true;

    /// <summary>Distribution setup steps to run first, when the publisher isn't a distributor yet.</summary>
    public ReplicationScript? DistributionSetup { get; init; }
}

/// <summary>
/// Plans replication of many databases in one run: a publication per database, a push
/// subscription per database and subscriber, then the initial snapshots.
/// </summary>
public static class BulkReplicationPlanner
{
    public static ReplicationScript Build(BulkReplicationRequest request)
    {
        var errors = Validate(request);
        if (errors.Count > 0)
        {
            throw new ArgumentException(string.Join(Environment.NewLine, errors), nameof(request));
        }

        var script = new ReplicationScript(
            $"Replicate {request.Databases.Count} database(s) from {request.Publisher.DisplayName} to {request.Subscribers.Count} server(s)");

        if (request.DistributionSetup is not null)
        {
            script.AddRange(request.DistributionSetup.Steps);
        }

        foreach (var item in request.Databases)
        {
            script.AddRange(PublicationScriptBuilder.BuildSteps(new PublicationRequest
            {
                Publisher = request.Publisher,
                Database = item.Database,
                PublicationName = item.PublicationName,
                Type = request.Type,
                Articles = item.Articles,
                EnableDatabaseForPublishing = item.EnableDatabaseForPublishing,
                CreateLogReaderAgent = item.CreateLogReaderAgent,
                AgentSecurity = request.AgentSecurity,
                SnapshotSchedule = request.SnapshotSchedule,
                StartSnapshotNow = false,
            }));

            foreach (var subscriber in request.Subscribers)
            {
                script.AddRange(SubscriptionScriptBuilder.BuildSteps(new SubscriptionRequest
                {
                    Publisher = request.Publisher,
                    PublisherReplicationName = request.PublisherReplicationName,
                    PublisherDatabase = item.Database,
                    Publication = item.PublicationName,
                    PublicationType = request.Type,
                    Subscriber = subscriber.Server,
                    SubscriberReplicationName = subscriber.ReplicationName,
                    SubscriberDatabase = NameRules.ApplyPattern(subscriber.DatabaseNamePattern, item.Database),
                    CreateSubscriberDatabase = subscriber.CreateDatabases,
                    Kind = SubscriptionKind.Push,
                    AgentSecurity = request.AgentSecurity,
                    Schedule = request.DistributionSchedule,
                    SubscriberConnection = subscriber.Connection,
                }));
            }
        }

        if (request.StartSnapshots)
        {
            foreach (var item in request.Databases)
            {
                script.Add(PublicationScriptBuilder.StartSnapshot(request.Publisher, item.Database, item.PublicationName));
            }
        }

        return script;
    }

    /// <summary>Checks the plan and returns readable problems (empty when the plan is valid).</summary>
    public static IReadOnlyList<string> Validate(BulkReplicationRequest request)
    {
        var errors = new List<string>();
        if (request.Databases.Count == 0)
        {
            errors.Add("Choose at least one database to replicate.");
        }

        if (request.Subscribers.Count == 0)
        {
            errors.Add("Choose at least one destination server.");
        }

        foreach (var item in request.Databases)
        {
            if (item.Articles.Count == 0)
            {
                errors.Add($"Database '{item.Database}' has no tables that can be replicated.");
            }

            var nameError = NameRules.ValidatePublicationName(item.PublicationName);
            if (nameError is not null)
            {
                errors.Add($"{item.Database}: {nameError}");
            }
        }

        foreach (var subscriber in request.Subscribers)
        {
            if (!subscriber.DatabaseNamePattern.Contains("{Database}", StringComparison.OrdinalIgnoreCase) && request.Databases.Count > 1)
            {
                errors.Add($"The destination name for {subscriber.Server.DisplayName} must include {{Database}} so each database gets its own copy.");
            }

            var sameServer = subscriber.Server.ServerId == request.Publisher.ServerId ||
                             string.Equals(subscriber.ReplicationName, request.PublisherReplicationName, StringComparison.OrdinalIgnoreCase);
            if (!sameServer)
            {
                continue;
            }

            foreach (var item in request.Databases)
            {
                var destination = NameRules.ApplyPattern(subscriber.DatabaseNamePattern, item.Database);
                if (string.Equals(destination, item.Database, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"'{item.Database}' can't be replicated into itself. Use a different destination name such as {{Database}}_Copy for {subscriber.Server.DisplayName}.");
                }
            }
        }

        return errors;
    }
}
