using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.Tests.Unit;

public class SqlErrorTranslatorTests
{
    [Theory]
    [InlineData("SQLServerAgent is not currently running so it cannot be notified of this action.", "SQL Server Agent isn't running")]
    [InlineData("SQLServerAgent Error: Request to run job X (from User sa) refused because the job is already running from a request by User sa.", "already running or about to start")]
    [InlineData("SQLServerAgent Error: Request to run job X (from User sa) refused because the job already has a pending request from User sa.", "already running or about to start")]
    [InlineData("SQLServerAgent Error: Request to stop job X (from User sa) refused because the job is not currently running.", "nothing to stop")]
    public void Agent_refusals_are_explained_by_what_actually_happened(string message, string expected)
    {
        Assert.Contains(expected, SqlErrorTranslator.AgentHint(message));
    }

    [Fact]
    public void Unknown_agent_errors_keep_the_original_message()
    {
        Assert.Null(SqlErrorTranslator.AgentHint("SQLServerAgent Error: something new."));
    }

    [Fact]
    public void Cancellation_is_reported_plainly()
    {
        Assert.Equal("The operation was cancelled.", SqlErrorTranslator.ToFriendlyMessage(new OperationCanceledException()));
    }

    [Fact]
    public void An_untrusted_certificate_is_recognized_and_explained()
    {
        // What SqlClient reports for a SQL Server with its own self-signed certificate.
        var error = new InvalidOperationException("A connection was successfully established with the server, but then an error occurred during the login process.",
            new System.Security.Authentication.AuthenticationException("The remote certificate was rejected by the provided RemoteCertificateValidationCallback."));

        Assert.True(SqlErrorTranslator.IsUntrustedCertificate(error));
        Assert.Contains("Trust the server certificate", SqlErrorTranslator.ToFriendlyMessage(error));
        Assert.False(SqlErrorTranslator.IsUntrustedCertificate(new InvalidOperationException("Login failed for user 'sync'.")));
    }
}
