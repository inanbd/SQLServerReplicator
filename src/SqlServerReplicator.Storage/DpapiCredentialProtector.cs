using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using SqlServerReplicator.Core.Abstractions;

namespace SqlServerReplicator.Storage;

/// <summary>
/// Encrypts saved passwords with Windows DPAPI for the current user, so only the same Windows
/// account on the same computer can read them.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiCredentialProtector : ICredentialProtector
{
    private const string Prefix = "dpapi:";
    private static readonly byte[] Entropy = "SQLServerReplicator/credentials/v1"u8.ToArray();

    public string Protect(string plainText)
    {
        var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(plainText), Entropy, DataProtectionScope.CurrentUser);
        return Prefix + Convert.ToBase64String(bytes);
    }

    public string Unprotect(string protectedText)
    {
        if (!protectedText.StartsWith(Prefix, StringComparison.Ordinal))
        {
            throw new CryptographicException("Unknown credential format.");
        }

        var bytes = ProtectedData.Unprotect(Convert.FromBase64String(protectedText[Prefix.Length..]), Entropy, DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(bytes);
    }
}
