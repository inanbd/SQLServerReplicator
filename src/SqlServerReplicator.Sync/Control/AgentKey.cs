using System.Security.Cryptography;
using System.Text;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.Sync.Agent;

namespace SqlServerReplicator.Sync.Control;

/// <summary>A signature or sealed value didn't check out: it was changed, or made with another key.</summary>
public sealed class ControlSecurityException(string message) : Exception(message);

/// <summary>
/// The secret an agent on another server shares with the consoles that manage it. The app makes it
/// when the agent is added and hands it over in the agent's setup package. It signs everything the
/// agent acts on (its settings and its commands), so someone who can only write to the control
/// database can't steer the agent, and it encrypts the passwords the agent is given.
/// </summary>
public sealed class AgentKey
{
    public const int Length = 32;
    private const string SealPrefix = "v1.";
    private const int NonceLength = 12;
    private const int TagLength = 16;

    private readonly byte[] _secret;
    private readonly byte[] _macKey;
    private readonly byte[] _encryptionKey;

    private AgentKey(byte[] secret)
    {
        if (secret.Length != Length)
        {
            throw new ControlSecurityException("An agent key is 32 bytes long.");
        }

        _secret = secret;
        _macKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, info: Encoding.UTF8.GetBytes("SQLServerReplicator agent signing v1"));
        _encryptionKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, info: Encoding.UTF8.GetBytes("SQLServerReplicator agent encryption v1"));
    }

    public static AgentKey Generate() => new(RandomNumberGenerator.GetBytes(Length));

    public static AgentKey FromBase64(string text)
    {
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(text.Trim());
        }
        catch (FormatException)
        {
            throw new ControlSecurityException("The agent key isn't valid.");
        }

        return new AgentKey(bytes);
    }

    /// <summary>A registered agent's key. Without it nothing can be signed for the agent, so the message says how to get it back.</summary>
    public static AgentKey Of(RemoteAgentRegistration agent)
    {
        try
        {
            return FromBase64(agent.Key);
        }
        catch (ControlSecurityException ex)
        {
            throw new AgentUnavailableException(
                $"The key of '{agent.Name}' can't be read: it was saved by another Windows account or on another computer. The agent keeps running its " +
                "sync groups. To manage it from here again, open a setup file that has its key, or remove the agent and add it again.", ex);
        }
    }

    public string ToBase64() => Convert.ToBase64String(_secret);

    /// <summary>A short, non-secret fingerprint to compare keys by eye, e.g. "3F2A-91C0-7B44".</summary>
    public string Fingerprint
    {
        get
        {
            var hash = SHA256.HashData(_macKey);
            return $"{Convert.ToHexString(hash, 0, 2)}-{Convert.ToHexString(hash, 2, 2)}-{Convert.ToHexString(hash, 4, 2)}";
        }
    }

    public byte[] Sign(string text) => HMACSHA256.HashData(_macKey, Encoding.UTF8.GetBytes(text));

    public bool Verify(string text, byte[]? signature) =>
        signature is { Length: 32 } && CryptographicOperations.FixedTimeEquals(Sign(text), signature);

    /// <summary>
    /// Encrypts a secret with AES-GCM. <paramref name="context"/> binds it to its place (for example
    /// which agent and which server), so a sealed value can't be moved somewhere else.
    /// </summary>
    public string Seal(string plainText, string context)
    {
        var plain = Encoding.UTF8.GetBytes(plainText);
        var output = new byte[NonceLength + plain.Length + TagLength];
        var nonce = output.AsSpan(0, NonceLength);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_encryptionKey, TagLength);
        aes.Encrypt(nonce, plain, output.AsSpan(NonceLength, plain.Length), output.AsSpan(NonceLength + plain.Length, TagLength), Encoding.UTF8.GetBytes(context));
        return SealPrefix + Convert.ToBase64String(output);
    }

    public string Unseal(string sealedText, string context)
    {
        byte[] input;
        try
        {
            input = sealedText.StartsWith(SealPrefix, StringComparison.Ordinal)
                ? Convert.FromBase64String(sealedText[SealPrefix.Length..])
                : throw new FormatException();
        }
        catch (FormatException)
        {
            throw new ControlSecurityException("A saved password isn't in a format this version understands.");
        }

        if (input.Length < NonceLength + TagLength)
        {
            throw new ControlSecurityException("A saved password is damaged.");
        }

        var length = input.Length - NonceLength - TagLength;
        var plain = new byte[length];
        try
        {
            using var aes = new AesGcm(_encryptionKey, TagLength);
            aes.Decrypt(input.AsSpan(0, NonceLength), input.AsSpan(NonceLength, length), input.AsSpan(NonceLength + length, TagLength), plain,
                Encoding.UTF8.GetBytes(context));
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new ControlSecurityException("A saved password was changed, or was encrypted with another agent's key.");
        }

        return Encoding.UTF8.GetString(plain);
    }
}
