using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SqlServerReplicator.Core.Backup;

/// <summary>Where a backup file goes and what it's called: a folder per server and database, the kind and the time in the name.</summary>
public static class BackupPaths
{
    /// <summary>The most characters SQL Server takes for a backup file's path or address.</summary>
    public const int MaxLength = 259;

    /// <summary>Why a place for backups can't be used, in plain words; null when it looks right.</summary>
    public static string? Problem(BackupLocation location)
    {
        var path = location.Path?.Trim() ?? string.Empty;
        switch (location.Storage)
        {
            case BackupStorage.ServerFolder:
                return path.Length == 0 || IsLocalFolder(path) ? null
                    : path.StartsWith(@"\\", StringComparison.Ordinal) ? "That's a network folder. Choose “A shared network folder” for it."
                    : @"Enter a full folder path as the server sees it, such as D:\Backups.";
            case BackupStorage.SharedFolder:
                return IsShare(path) ? null : @"Enter the network folder with its server, such as \\nas01\backups.";
            case BackupStorage.AzureBlob:
                return Uri.TryCreate(path, UriKind.Absolute, out var azure) && azure.Scheme == Uri.UriSchemeHttps && azure.Host.Contains('.') &&
                       azure.AbsolutePath.Trim('/').Length > 0 && azure.Query.Length == 0
                    ? null
                    : azure is { Query.Length: > 0 }
                        ? "Leave out what follows the question mark: the access key goes in the box below."
                        : "Enter an address such as https://myaccount.blob.core.windows.net/backups.";
            default:
                return Uri.TryCreate(path, UriKind.Absolute, out var s3) && string.Equals(s3.Scheme, "s3", StringComparison.OrdinalIgnoreCase) && s3.Host.Contains('.') && s3.Query.Length == 0
                    ? null
                    : "Enter the bucket's address, such as s3://my-bucket.s3.eu-west-1.amazonaws.com.";
        }
    }

    private static bool IsLocalFolder(string path) =>
        (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/') || (path.Length > 1 && path[0] == '/' && path[1] != '/');

    private static bool IsShare(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) && path[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries).Length >= 2;

    /// <summary>
    /// The folder of one database's backups. Places that several servers share get a folder per server as well. SQL
    /// Server on Linux has forward slashes, and so does the cloud.
    /// </summary>
    /// <param name="root">The plan's place, or the server's default backup folder.</param>
    public static string Folder(BackupLocation location, string root, string serverName, string database)
    {
        var separator = location.IsCloud || (root.StartsWith('/') && !root.StartsWith("//", StringComparison.Ordinal)) ? '/' : '\\';
        var parts = new List<string> { (separator == '/' ? root : root.Replace('/', '\\')).TrimEnd('/', '\\') };
        if (location.Storage != BackupStorage.ServerFolder)
        {
            parts.Add(Name(serverName));
        }

        parts.Add(Name(database));
        return string.Join(separator, parts);
    }

    public static string File(string folder, string database, BackupKind kind, DateTimeOffset localTime)
    {
        var separator = folder.Contains('/') ? '/' : '\\';
        var stamp = localTime.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        return $"{folder}{separator}{Name(database)}_{kind.Describe().ToLowerInvariant()}_{stamp}{(kind == BackupKind.Log ? ".trn" : ".bak")}";
    }

    /// <summary>
    /// A name that's fine in a folder and in a web address. Names that only differ in the characters that had to go get
    /// a few letters of their own, or two databases would write to the same files.
    /// </summary>
    public static string Name(string name)
    {
        var safe = new string(name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray());
        if (safe.Length > 60)
        {
            safe = safe[..60];
        }

        return safe == name ? safe : $"{safe}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name.ToUpperInvariant())))[..6].ToLowerInvariant()}";
    }
}
