using System.Net.Mail;

namespace SqlServerReplicator.Core.Alerts;

/// <summary>How the connection to the mail server is protected.</summary>
public enum EmailSecurity
{
    /// <summary>Encrypt when the server offers it (port 465 means encrypted from the start).</summary>
    Auto,

    /// <summary>Connect, then switch to encryption (STARTTLS); usually port 587.</summary>
    StartTls,

    /// <summary>Encrypted from the start; usually port 465.</summary>
    SslOnConnect,

    /// <summary>No encryption. Only for a relay on a trusted network.</summary>
    None,
}

/// <summary>The mail server and addresses the app sends alert emails with.</summary>
public sealed record EmailSettings
{
    public string Host { get; init; } = string.Empty;
    public int Port { get; init; } = 587;
    public EmailSecurity Security { get; init; } = EmailSecurity.Auto;

    /// <summary>Empty to send without signing in (a relay that trusts this computer).</summary>
    public string? UserName { get; init; }

    public string? Password { get; init; }
    public string From { get; init; } = string.Empty;

    /// <summary>One or more addresses, separated by semicolons or commas.</summary>
    public string To { get; init; } = string.Empty;

    public bool SignsIn => !string.IsNullOrWhiteSpace(UserName);
    public IReadOnlyList<string> Recipients => SplitAddresses(To);

    /// <summary>What still has to be filled in or fixed, or null when the settings can be used.</summary>
    public string? Problem
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Host))
            {
                return "Enter the mail server.";
            }

            if (Port is < 1 or > 65535)
            {
                return "The port must be a number from 1 to 65535.";
            }

            if (!IsValidAddress(From))
            {
                return "Enter the address the emails are sent from.";
            }

            var recipients = Recipients;
            if (recipients.Count == 0)
            {
                return "Enter at least one address to send alerts to.";
            }

            if (recipients.FirstOrDefault(r => !IsValidAddress(r)) is { } invalid)
            {
                return $"'{invalid}' isn't an email address.";
            }

            return SignsIn && string.IsNullOrEmpty(Password) ? "Enter the password for the mail server, or clear the user name to send without signing in." : null;
        }
    }

    public static IReadOnlyList<string> SplitAddresses(string? text) =>
        (text ?? string.Empty)
        .Split([';', ',', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    /// <summary>A plain address such as name@example.com (no display name).</summary>
    public static bool IsValidAddress(string? address) =>
        !string.IsNullOrWhiteSpace(address) &&
        MailAddress.TryCreate(address.Trim(), out var parsed) &&
        string.Equals(parsed.Address, address.Trim(), StringComparison.OrdinalIgnoreCase) &&
        parsed.Host.Contains('.', StringComparison.Ordinal);
}
