using Microsoft.Data.SqlClient;
using SqlServerReplicator.Core.Models;

namespace SqlServerReplicator.SqlServer;

public interface ISqlConnectionFactory
{
    SqlConnection Create(ServerRegistration server, string? database = null);
}

/// <summary>Builds SqlClient connections from a server registration.</summary>
public sealed class SqlConnectionFactory : ISqlConnectionFactory
{
    public const string ApplicationName = "SQL Server Replicator";

    public SqlConnection Create(ServerRegistration server, string? database = null) =>
        new(BuildConnectionString(server, database));

    public static string BuildConnectionString(ServerRegistration server, string? database = null, int connectTimeoutSeconds = 15)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = server.Address.Trim(),
            InitialCatalog = string.IsNullOrWhiteSpace(database) ? "master" : database,
            ApplicationName = ApplicationName,
            ConnectTimeout = connectTimeoutSeconds,
            TrustServerCertificate = server.TrustServerCertificate,
            Encrypt = server.Encryption switch
            {
                EncryptionMode.Optional => SqlConnectionEncryptOption.Optional,
                EncryptionMode.Strict => SqlConnectionEncryptOption.Strict,
                _ => SqlConnectionEncryptOption.Mandatory,
            },
            Pooling = true,
        };

        switch (server.Authentication)
        {
            case AuthenticationKind.Windows:
                builder.IntegratedSecurity = true;
                break;
            case AuthenticationKind.SqlLogin:
                builder.UserID = server.UserName ?? string.Empty;
                builder.Password = server.Password ?? string.Empty;
                break;
            case AuthenticationKind.EntraInteractive:
                builder.Authentication = SqlAuthenticationMethod.ActiveDirectoryInteractive;
                if (!string.IsNullOrWhiteSpace(server.UserName))
                {
                    builder.UserID = server.UserName;
                }

                break;
            case AuthenticationKind.EntraIntegrated:
                builder.Authentication = SqlAuthenticationMethod.ActiveDirectoryIntegrated;
                break;
            case AuthenticationKind.EntraPassword:
#pragma warning disable CS0618 // Still supported by SqlClient; Microsoft recommends interactive or integrated where possible.
                builder.Authentication = SqlAuthenticationMethod.ActiveDirectoryPassword;
#pragma warning restore CS0618
                builder.UserID = server.UserName ?? string.Empty;
                builder.Password = server.Password ?? string.Empty;
                break;
        }

        return builder.ConnectionString;
    }
}
