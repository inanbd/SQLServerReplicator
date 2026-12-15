using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SqlServerReplicator.Core.Alerts;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;

namespace SqlServerReplicator.Core.Setup;

/// <summary>
/// What a setup file carries: servers, Sync Agents on other servers, the sync groups of the agent on
/// the exporting computer and the alert settings. Passwords and agent keys are only there when the
/// file was saved and opened with a passphrase; otherwise they're null (agent keys: empty).
/// </summary>
public sealed record SetupContent
{
    public IReadOnlyList<ServerRegistration> Servers { get; init; } = [];
    public IReadOnlyList<RemoteAgentRegistration> RemoteAgents { get; init; } = [];
    public IReadOnlyList<SyncGroup> SyncGroups { get; init; } = [];
    public AlertPreferences? Alerts { get; init; }

    /// <summary>The file's passwords and keys were included and opened.</summary>
    public bool HasSecrets { get; init; }
}

/// <summary>A setup file's summary, read without its passphrase.</summary>
public sealed record SetupFileSummary(
    DateTimeOffset ExportedUtc, string ExportedFrom, string AppVersion, bool HasSecrets, int Servers, int RemoteAgents, int SyncGroups, bool HasAlerts);

/// <summary>A setup file that can't be read, or a wrong passphrase. The message never quotes the file.</summary>
public sealed class SetupFileException(string message) : Exception(message);

/// <summary>
/// Saves and reads setup files: JSON a person can look at, with every password and agent key
/// encrypted together under a passphrase (PBKDF2-SHA256, then AES-256-GCM).
/// </summary>
public static class SetupFile
{
    public const string Format = "sql-server-replicator-setup";
    public const int CurrentVersion = 1;
    public const int Iterations = 600_000;
    public const int MinimumPassphraseLength = 10;
    public const string Extension = ".replicator.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    private static byte[] AssociatedData => Encoding.UTF8.GetBytes($"{Format}/{CurrentVersion}");

    /// <summary>Why a passphrase can't be used, or null.</summary>
    public static string? PassphraseProblem(string? passphrase, string? repeated)
    {
        if (string.IsNullOrEmpty(passphrase) || passphrase.Length < MinimumPassphraseLength)
        {
            return $"Choose a passphrase of at least {MinimumPassphraseLength} characters. A few unrelated words are easy to type and hard to guess.";
        }

        return passphrase == repeated ? null : "The two passphrases aren't the same.";
    }

    /// <summary>The file's text. With a passphrase, the passwords and keys go in, encrypted; without one they're left out.</summary>
    public static string Write(SetupContent content, string? passphrase, string exportedFrom, string appVersion, DateTimeOffset? now = null)
    {
        var document = new Document
        {
            Format = Format,
            Version = CurrentVersion,
            ExportedUtc = now ?? DateTimeOffset.UtcNow,
            ExportedFrom = exportedFrom,
            AppVersion = appVersion,
            Servers = content.Servers.Select(ServerEntry.From).ToList(),
            RemoteAgents = content.RemoteAgents.Select(a => a with { Key = string.Empty, Password = null }).ToList(),
            SyncGroups = content.SyncGroups.ToList(),
            Alerts = content.Alerts is { } alerts ? AlertsEntry.Create(alerts) : null,
        };

        if (passphrase is not null)
        {
            var secrets = new Secrets
            {
                ServerPasswords = content.Servers.Where(s => !string.IsNullOrEmpty(s.Password)).ToDictionary(s => s.Id, s => s.Password!),
                AgentKeys = content.RemoteAgents.Where(a => a.Key.Length > 0).ToDictionary(a => a.Id, a => a.Key),
                AgentPasswords = content.RemoteAgents.Where(a => !string.IsNullOrEmpty(a.Password)).ToDictionary(a => a.Id, a => a.Password!),
                EmailPassword = string.IsNullOrEmpty(content.Alerts?.Email.Password) ? null : content.Alerts.Email.Password,
            };
            document = document with { Secrets = Seal(JsonSerializer.SerializeToUtf8Bytes(secrets, Json), passphrase) };
        }

        return JsonSerializer.Serialize(document, Json);
    }

    /// <summary>What's in the file, without opening its secrets.</summary>
    public static SetupFileSummary Summarize(string json)
    {
        var document = Parse(json);
        return new SetupFileSummary(document.ExportedUtc, document.ExportedFrom, document.AppVersion, document.Secrets is not null,
            document.Servers.Count, document.RemoteAgents.Count, document.SyncGroups.Count, document.Alerts is not null);
    }

    /// <summary>
    /// Reads the file. With its passphrase the passwords and keys are filled in; without one
    /// (null) they're left out. A wrong passphrase throws <see cref="SetupFileException"/>.
    /// </summary>
    public static SetupContent Read(string json, string? passphrase)
    {
        var document = Parse(json);
        var secrets = passphrase is not null && document.Secrets is { } sealedSecrets
            ? Open(sealedSecrets, passphrase)
            : new Secrets();

        return new SetupContent
        {
            Servers = document.Servers.Select(s => s.ToServer(secrets.ServerPasswords.GetValueOrDefault(s.Id))).ToList(),
            RemoteAgents = document.RemoteAgents.Select(a => a with
            {
                Key = secrets.AgentKeys.GetValueOrDefault(a.Id) ?? string.Empty,
                Password = secrets.AgentPasswords.GetValueOrDefault(a.Id),
            }).ToList(),
            SyncGroups = document.SyncGroups,
            Alerts = document.Alerts?.ToPreferences(secrets.EmailPassword),
            HasSecrets = passphrase is not null && document.Secrets is not null,
        };
    }

    private static Document Parse(string json)
    {
        Document? document;
        try
        {
            document = JsonSerializer.Deserialize<Document>(json, Json);
        }
        catch (JsonException)
        {
            // Not quoted: the file may hold anything.
            throw new SetupFileException("This isn't a SQL Server Replicator setup file, or it's damaged.");
        }

        if (document is null || document.Format != Format)
        {
            throw new SetupFileException("This isn't a SQL Server Replicator setup file.");
        }

        if (document.Version > CurrentVersion)
        {
            throw new SetupFileException($"The setup file was saved by a newer version of the app ({document.AppVersion}). Update this app to import it.");
        }

        return document;
    }

    private static SealedSecrets Seal(byte[] plain, string passphrase)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(AesGcm.NonceByteSizes.MaxSize);
        var cipher = new byte[plain.Length];
        var tag = new byte[AesGcm.TagByteSizes.MaxSize];
        using (var aes = new AesGcm(DeriveKey(passphrase, salt, Iterations), tag.Length))
        {
            aes.Encrypt(nonce, plain, cipher, tag, AssociatedData);
        }

        CryptographicOperations.ZeroMemory(plain);
        return new SealedSecrets
        {
            Kdf = "PBKDF2-SHA256",
            Iterations = Iterations,
            Salt = Convert.ToBase64String(salt),
            Cipher = "AES-256-GCM",
            Nonce = Convert.ToBase64String(nonce),
            CipherText = Convert.ToBase64String(cipher),
            Tag = Convert.ToBase64String(tag),
        };
    }

    private static Secrets Open(SealedSecrets sealedSecrets, string passphrase)
    {
        // A file could ask for a huge number of rounds to stall the app, or very few to be easy to guess.
        if (sealedSecrets.Kdf != "PBKDF2-SHA256" || sealedSecrets.Cipher != "AES-256-GCM" ||
            sealedSecrets.Iterations is < 100_000 or > 10_000_000)
        {
            throw new SetupFileException("The passwords in this setup file are protected in a way this app doesn't know.");
        }

        byte[] plain;
        try
        {
            var cipher = Convert.FromBase64String(sealedSecrets.CipherText);
            var tag = Convert.FromBase64String(sealedSecrets.Tag);
            plain = new byte[cipher.Length];
            using var aes = new AesGcm(DeriveKey(passphrase, Convert.FromBase64String(sealedSecrets.Salt), sealedSecrets.Iterations), tag.Length);
            aes.Decrypt(Convert.FromBase64String(sealedSecrets.Nonce), cipher, tag, plain, AssociatedData);
        }
        catch (CryptographicException)
        {
            throw new SetupFileException("The passphrase isn't right.");
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            throw new SetupFileException("The passwords in this setup file are damaged.");
        }

        try
        {
            return JsonSerializer.Deserialize<Secrets>(plain, Json) ?? new Secrets();
        }
        catch (JsonException)
        {
            throw new SetupFileException("The passwords in this setup file are damaged.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static byte[] DeriveKey(string passphrase, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passphrase.Normalize(NormalizationForm.FormC)), salt, iterations, HashAlgorithmName.SHA256, 32);

    private sealed record Document
    {
        public string Format { get; init; } = string.Empty;
        public int Version { get; init; }
        public DateTimeOffset ExportedUtc { get; init; }
        public string ExportedFrom { get; init; } = string.Empty;
        public string AppVersion { get; init; } = string.Empty;
        public List<ServerEntry> Servers { get; init; } = [];
        public List<RemoteAgentRegistration> RemoteAgents { get; init; } = [];
        public List<SyncGroup> SyncGroups { get; init; } = [];
        public AlertsEntry? Alerts { get; init; }
        public SealedSecrets? Secrets { get; init; }
    }

    private sealed record ServerEntry
    {
        public Guid Id { get; init; }
        public string DisplayName { get; init; } = string.Empty;
        public string Address { get; init; } = string.Empty;
        public AuthenticationKind Authentication { get; init; }
        public string? UserName { get; init; }
        public EncryptionMode Encryption { get; init; } = EncryptionMode.Mandatory;
        public bool TrustServerCertificate { get; init; }
        public string? Group { get; init; }
        public string? Notes { get; init; }
        public string? ReplicationName { get; init; }

        public static ServerEntry From(ServerRegistration server) => new()
        {
            Id = server.Id,
            DisplayName = server.DisplayName,
            Address = server.Address,
            Authentication = server.Authentication,
            UserName = server.UserName,
            Encryption = server.Encryption,
            TrustServerCertificate = server.TrustServerCertificate,
            Group = server.Group,
            Notes = server.Notes,
            ReplicationName = server.ReplicationName,
        };

        public ServerRegistration ToServer(string? password) => new()
        {
            Id = Id,
            DisplayName = DisplayName,
            Address = Address,
            Authentication = Authentication,
            UserName = UserName,
            Password = password,
            Encryption = Encryption,
            TrustServerCertificate = TrustServerCertificate,
            Group = Group,
            Notes = Notes,
            ReplicationName = ReplicationName,
        };
    }

    private sealed record AlertsEntry
    {
        public bool DesktopNotifications { get; init; }
        public bool IncludeWarnings { get; init; }
        public bool IncludeRecoveries { get; init; }
        public bool SendEmail { get; init; }
        public string Host { get; init; } = string.Empty;
        public int Port { get; init; }
        public EmailSecurity Security { get; init; }
        public string? UserName { get; init; }
        public string From { get; init; } = string.Empty;
        public string To { get; init; } = string.Empty;

        public static AlertsEntry Create(AlertPreferences alerts) => new()
        {
            DesktopNotifications = alerts.DesktopNotifications,
            IncludeWarnings = alerts.IncludeWarnings,
            IncludeRecoveries = alerts.IncludeRecoveries,
            SendEmail = alerts.SendEmail,
            Host = alerts.Email.Host,
            Port = alerts.Email.Port,
            Security = alerts.Email.Security,
            UserName = alerts.Email.UserName,
            From = alerts.Email.From,
            To = alerts.Email.To,
        };

        public AlertPreferences ToPreferences(string? password) => new()
        {
            DesktopNotifications = DesktopNotifications,
            IncludeWarnings = IncludeWarnings,
            IncludeRecoveries = IncludeRecoveries,
            SendEmail = SendEmail,
            Email = new EmailSettings
            {
                Host = Host,
                Port = Port,
                Security = Security,
                UserName = UserName,
                Password = password,
                From = From,
                To = To,
            },
        };
    }

    private sealed record SealedSecrets
    {
        public string Kdf { get; init; } = string.Empty;
        public int Iterations { get; init; }
        public string Salt { get; init; } = string.Empty;
        public string Cipher { get; init; } = string.Empty;
        public string Nonce { get; init; } = string.Empty;
        public string CipherText { get; init; } = string.Empty;
        public string Tag { get; init; } = string.Empty;
    }

    private sealed record Secrets
    {
        public Dictionary<Guid, string> ServerPasswords { get; init; } = [];
        public Dictionary<Guid, string> AgentKeys { get; init; } = [];
        public Dictionary<Guid, string> AgentPasswords { get; init; } = [];
        public string? EmailPassword { get; init; }
    }
}
