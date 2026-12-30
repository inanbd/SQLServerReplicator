using System.Globalization;
using System.Text;

namespace SqlServerReplicator.Core.Alerts;

/// <summary>One desktop notification.</summary>
public sealed record AlertNotification(AlertLevel Level, string Title, string Message);

/// <summary>An email ready to send.</summary>
public sealed record AlertEmail(string Subject, string Body);

/// <summary>Turns alerts into desktop notifications and emails.</summary>
public static class AlertText
{
    /// <summary>
    /// At most <paramref name="max"/> notifications; a larger batch (for example when the app starts
    /// with several problems) becomes one summary, so it doesn't bury the screen.
    /// </summary>
    public static IReadOnlyList<AlertNotification> ForDesktop(IReadOnlyList<ReplicationAlert> alerts, int max = 3)
    {
        if (alerts.Count <= max)
        {
            return alerts.Select(a => new AlertNotification(a.Level, a.Title, a.Message)).ToList();
        }

        var shown = alerts.OrderByDescending(a => a.Level).Take(max).Select(a => "• " + a.Title);
        return
        [
            new AlertNotification(alerts.Max(a => a.Level), $"{Subject(alerts)}: {Headline(alerts)}",
                string.Join("\n", shown) + $"\n…and {alerts.Count - max} more. Open SQL Server Replicator for details."),
        ];
    }

    /// <summary>For example "2 problems, 1 fixed".</summary>
    public static string Headline(IReadOnlyCollection<ReplicationAlert> alerts)
    {
        var parts = new List<string>();
        Add(alerts.Count(a => a.Level == AlertLevel.Error), "problem", "problems");
        Add(alerts.Count(a => a.Level == AlertLevel.Warning), "warning", "warnings");
        Add(alerts.Count(a => a.Level == AlertLevel.Recovered), "fixed", "fixed");
        return string.Join(", ", parts);

        void Add(int count, string one, string many)
        {
            if (count > 0)
            {
                parts.Add($"{count} {(count == 1 ? one : many)}");
            }
        }
    }

    /// <param name="footer">The last line; by default it points to the app on <paramref name="computerName"/>.</param>
    public static AlertEmail ForEmail(IReadOnlyList<ReplicationAlert> alerts, string computerName, string? footer = null)
    {
        if (alerts.Count == 0)
        {
            throw new ArgumentException("There is nothing to send.", nameof(alerts));
        }

        var about = Subject(alerts);
        var subject = $"{about}: {(alerts.Count == 1 ? alerts[0].Title : Headline(alerts))}";
        var body = new StringBuilder();
        body.AppendLine($"SQL Server Replicator noticed {(alerts.Count == 1 ? "a change" : "these changes")} in {about.ToLowerInvariant()}:");
        foreach (var alert in alerts.OrderByDescending(a => a.Level).ThenBy(a => a.Time))
        {
            body.AppendLine();
            body.Append(Label(alert.Level)).Append("  ").AppendLine(alert.Title);
            if (!string.IsNullOrWhiteSpace(alert.Message))
            {
                body.Append("         ").AppendLine(alert.Message.ReplaceLineEndings("\n         "));
            }

            body.Append("         ").AppendLine(alert.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
        }

        body.AppendLine();
        body.AppendLine(footer ?? $"Open SQL Server Replicator on {computerName} for details and actions.");
        return new AlertEmail(subject, body.ToString());
    }

    /// <summary>What the alerts are about, together.</summary>
    private static string Subject(IReadOnlyList<ReplicationAlert> alerts)
    {
        var backups = alerts.Count(a => AlertMonitor.IsBackup(a.Key));
        return backups == 0 ? "Replication" : backups == alerts.Count ? "Backups" : "Replication and backups";
    }

    /// <summary>The email "Send test email" sends.</summary>
    public static AlertEmail TestEmail(string computerName) => new(
        "Replication: test email from SQL Server Replicator",
        $"This is a test from SQL Server Replicator on {computerName}.\n\n" +
        "If you can read it, replication alerts will reach you at this address.\n");

    private static string Label(AlertLevel level) => level switch
    {
        AlertLevel.Error => "PROBLEM",
        AlertLevel.Warning => "WARNING",
        _ => "FIXED  ",
    };
}
