namespace SqlServerReplicator.Tests;

/// <summary>Files of the repository itself, for tests that check them.</summary>
internal static class Repository
{
    public static string Root { get; } = FindRoot();

    public static string PathOf(params string[] parts) => Path.Combine([Root, .. parts]);

    private static string FindRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "SqlServerReplicator.slnx")))
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException("The repository root (SqlServerReplicator.slnx) wasn't found above the test folder.");
    }
}
