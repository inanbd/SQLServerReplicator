using SqlServerReplicator.Core.Updates;

namespace SqlServerReplicator.Tests.Unit;

public class UpdateSourceTests
{
    [Theory]
    [InlineData("https://downloads.example.com/replicator", UpdateSourceKind.Web)]
    [InlineData("https://downloads.example.com:8443/replicator/", UpdateSourceKind.Web)]
    [InlineData(@"\\fileserver\share\Replicator", UpdateSourceKind.Folder)]
    [InlineData(@"\\fileserver\share", UpdateSourceKind.Folder)]
    [InlineData(@"D:\Releases\Replicator", UpdateSourceKind.Folder)]
    [InlineData("D:/Releases", UpdateSourceKind.Folder)]
    [InlineData("  https://downloads.example.com  ", UpdateSourceKind.Web)]
    public void Accepts_https_addresses_and_full_folder_paths(string source, UpdateSourceKind kind)
    {
        Assert.Null(UpdateSource.Problem(source));
        Assert.Equal(kind, UpdateSource.KindOf(source));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_means_no_location(string? source)
    {
        Assert.Null(UpdateSource.Problem(source));
        Assert.Equal(UpdateSourceKind.None, UpdateSource.KindOf(source));
    }

    [Theory]
    [InlineData("http://downloads.example.com/replicator", "https://")]
    [InlineData("ftp://downloads.example.com/replicator", "https://")]
    [InlineData("file:///C:/Releases", "https://")]
    [InlineData("downloads.example.com/replicator", "https://")]
    [InlineData(@"Releases\Replicator", "https://")]
    [InlineData(@"\\fileserver", "https://")]
    [InlineData("https://user:secret@downloads.example.com/replicator", "user name and password")]
    [InlineData("https://downloads.example.com/replicator?token=1", "without ? or #")]
    [InlineData(@"\\fileserver\share\Rel*ases", "can't contain")]
    public void Refuses_locations_updates_could_not_safely_come_from(string source, string expected)
    {
        var problem = UpdateSource.Problem(source);
        Assert.NotNull(problem);
        Assert.Contains(expected, problem);
        Assert.DoesNotContain("secret", problem);
    }
}
