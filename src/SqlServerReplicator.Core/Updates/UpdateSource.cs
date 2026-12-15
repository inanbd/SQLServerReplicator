using System.Text.RegularExpressions;

namespace SqlServerReplicator.Core.Updates;

public enum UpdateSourceKind
{
    None,
    Web,
    Folder,
}

/// <summary>
/// Where new versions of the app are published: an https web address, or a folder (usually a file share)
/// holding the files the release build makes.
/// </summary>
public static partial class UpdateSource
{
    public const string Example = @"https://downloads.example.com/replicator or \\fileserver\share\Replicator";

    public static UpdateSourceKind KindOf(string? source)
    {
        source = source?.Trim();
        if (string.IsNullOrEmpty(source))
        {
            return UpdateSourceKind.None;
        }

        return IsFolder(source) ? UpdateSourceKind.Folder : UpdateSourceKind.Web;
    }

    /// <summary>Why the text can't be used as an update location, or null when it can (or when it's empty: no location).</summary>
    public static string? Problem(string? source)
    {
        source = source?.Trim();
        if (string.IsNullOrEmpty(source))
        {
            return null;
        }

        if (IsFolder(source))
        {
            return source.IndexOfAny(['*', '?', '"', '<', '>', '|']) >= 0 ? "A folder path can't contain * ? \" < > or |." : null;
        }

        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.IsFile || uri.IsUnc)
        {
            return "Enter a web address that starts with https://, or a full folder path such as \\\\fileserver\\share\\Replicator.";
        }

        if (uri.Scheme == Uri.UriSchemeHttp)
        {
            return "Use an https:// address or a file share, so updates can't be changed on their way to this computer.";
        }

        if (uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(uri.Host))
        {
            return "Enter a web address that starts with https://, or a full folder path such as \\\\fileserver\\share\\Replicator.";
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return "Leave the user name and password out of the address: the app keeps it in plain sight in Settings.";
        }

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            return "Enter the address of the folder the release files are in, without ? or #.";
        }

        return null;
    }

    /// <summary>A drive path (C:\Releases) or a share (\\server\share\...); forward slashes count too.</summary>
    private static bool IsFolder(string source) => FolderPattern().IsMatch(source);

    [GeneratedRegex(@"^([A-Za-z]:[\\/]|[\\/]{2}[^\\/]+[\\/][^\\/]+)")]
    private static partial Regex FolderPattern();
}
