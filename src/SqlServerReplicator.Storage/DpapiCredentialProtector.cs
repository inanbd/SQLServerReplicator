using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using SqlServerReplicator.Core.Abstractions;

namespace SqlServerReplicator.Storage;

/// <summary>
/// Encrypts saved passwords with Windows DPAPI for the current user, so only the same Windows
/// account on the same computer can read them. The Sync Agent runs as Local System, so its
/// passwords can only be read by processes running as Local System.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiCredentialProtector : ICredentialProtector
{
    private const string Prefix = "dpapi:";
    public const string AppPurpose = "SQLServerReplicator/credentials/v1";
    public const string AgentPurpose = "SQLServerReplicator/agent-credentials/v1";

    private readonly byte[] _entropy;

    public DpapiCredentialProtector()
        : this(AppPurpose)
    {
    }

    /// <param name="purpose">Mixed into the encryption, so values saved for one purpose can't be read as another's.</param>
    public DpapiCredentialProtector(string purpose) => _entropy = Encoding.UTF8.GetBytes(purpose);

    public string Protect(string plainText)
    {
        var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(plainText), _entropy, DataProtectionScope.CurrentUser);
        return Prefix + Convert.ToBase64String(bytes);
    }

    public string Unprotect(string protectedText)
    {
        if (!protectedText.StartsWith(Prefix, StringComparison.Ordinal))
        {
            throw new CryptographicException("Unknown credential format.");
        }

        var bytes = ProtectedData.Unprotect(Convert.FromBase64String(protectedText[Prefix.Length..]), _entropy, DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(bytes);
    }
}
