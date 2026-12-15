using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using SqlServerReplicator.Core.Alerts;

namespace SqlServerReplicator.Sync.Mail;

/// <summary>Sends alert emails.</summary>
public interface IEmailSender
{
    Task SendAsync(EmailSettings settings, AlertEmail email, CancellationToken cancellationToken = default);
}

/// <summary>Sends alert emails through the person's own mail server.</summary>
public sealed class EmailSender : IEmailSender
{
    public async Task SendAsync(EmailSettings settings, AlertEmail email, CancellationToken cancellationToken = default)
    {
        if (settings.Problem is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        var message = new MimeMessage();
        message.From.Add(new MailboxAddress("SQL Server Replicator", settings.From.Trim()));
        foreach (var recipient in settings.Recipients)
        {
            message.To.Add(MailboxAddress.Parse(recipient));
        }

        message.Subject = email.Subject;
        message.Body = new TextPart("plain") { Text = email.Body };

        using var client = new SmtpClient { Timeout = 30_000 };
        await client.ConnectAsync(settings.Host.Trim(), settings.Port, settings.Security switch
        {
            EmailSecurity.StartTls => SecureSocketOptions.StartTls,
            EmailSecurity.SslOnConnect => SecureSocketOptions.SslOnConnect,
            EmailSecurity.None => SecureSocketOptions.None,
            _ => SecureSocketOptions.Auto,
        }, cancellationToken);
        if (settings.SignsIn)
        {
            await client.AuthenticateAsync(settings.UserName!.Trim(), settings.Password ?? string.Empty, cancellationToken);
        }

        await client.SendAsync(new MailKit.SendRequest(message), cancellationToken);
        await client.DisconnectAsync(true, cancellationToken);
    }

    /// <summary>A plain-language reason for a failed send.</summary>
    public static string Describe(Exception ex) => ex switch
    {
        AuthenticationException => "The mail server didn't accept the user name or password.",
        SslHandshakeException => "The secure connection to the mail server failed. Check the port and the security setting.",
        SmtpCommandException command => $"The mail server refused the email: {command.Message}",
        SmtpProtocolException => "The mail server ended the conversation unexpectedly. Check the port and the security setting.",
        System.Net.Sockets.SocketException => "The mail server can't be reached. Check its name and port, and that this computer may connect to it.",
        NotSupportedException when ex.Message.Contains("STARTTLS", StringComparison.OrdinalIgnoreCase) =>
            "The mail server doesn't offer encryption (STARTTLS) on this port. Check the port, or set security to Automatic.",
        NotSupportedException when ex.Message.Contains("authentication", StringComparison.OrdinalIgnoreCase) =>
            "The mail server doesn't let anyone sign in on this port. Clear the user name to send without signing in, or check the port.",
        OperationCanceledException or TimeoutException => "The mail server didn't answer in time.",
        _ => ex.Message,
    };
}
