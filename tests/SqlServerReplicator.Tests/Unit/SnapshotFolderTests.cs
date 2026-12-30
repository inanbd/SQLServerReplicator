using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Scripting;
using SqlServerReplicator.SqlServer;

namespace SqlServerReplicator.Tests.Unit;

public class SnapshotFolderTests
{
    private const string ReplData = @"C:\Program Files\Microsoft SQL Server\MSSQL17.MSSQLSERVER\MSSQL\ReplData";

    [Fact]
    public void The_check_writes_where_the_snapshot_agent_does_and_cleans_up()
    {
        var id = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
        var command = SnapshotFolderAccess.CheckCommand(ReplData + @"\", id);

        var probe = $@"{ReplData}\unc\replicator-check-0f8fad5bd9cb469fa16570867728950e";
        Assert.Equal($"cmd.exe /c md \"{probe}\" && echo ok> \"{probe}\\check.txt\" && rd /s /q \"{probe}\"", command);
    }

    [Fact]
    public void Servers_without_the_host_info_view_can_be_asked_too()
    {
        // SQL Server 2016 doesn't have the view and refuses a statement that names it, even in a branch it won't take.
        // So the name may only stand inside text: in OBJECT_ID and in the batch that runs when the view is there.
        var outsideText = System.Text.RegularExpressions.Regex.Replace(SnapshotFolderChecker.ReadServerSql, "N'[^']*'", "N''");

        Assert.Contains("sys.dm_os_host_info", SnapshotFolderChecker.ReadServerSql);
        Assert.DoesNotContain("dm_os_host_info", outsideText);
        Assert.Contains("EXEC sys.sp_executesql N''", outsideText);
    }

    [Theory]
    [InlineData(@"C:\Repl""Data")]
    [InlineData(@"C:\Repl%TEMP%")]
    [InlineData(@"C:\A & B")]
    [InlineData(@"C:\A|B")]
    [InlineData("  ")]
    public void Folders_that_cannot_go_into_a_command_are_not_checked(string folder)
    {
        Assert.NotNull(SnapshotFolderAccess.Unsupported(folder));
        Assert.Throws<ArgumentException>(() => SnapshotFolderAccess.CheckCommand(folder, Guid.NewGuid()));
    }

    [Theory]
    [InlineData(ReplData, @"""C:\Program Files\Microsoft SQL Server\MSSQL17.MSSQLSERVER\MSSQL\ReplData"" /grant ""NT Service\SQLSERVERAGENT:(OI)(CI)M""")]
    [InlineData(ReplData + @"\", @"""C:\Program Files\Microsoft SQL Server\MSSQL17.MSSQLSERVER\MSSQL\ReplData"" /grant ""NT Service\SQLSERVERAGENT:(OI)(CI)M""")]
    [InlineData(@"D:\", @"""D:\."" /grant ""NT Service\SQLSERVERAGENT:(OI)(CI)M""")]
    public void Access_is_given_to_the_folder_and_everything_in_it(string folder, string expected)
    {
        Assert.Equal(expected, SnapshotFolderAccess.GrantArguments(folder, @"NT Service\SQLSERVERAGENT"));
        Assert.Equal("icacls " + expected, SnapshotFolderAccess.GrantCommand(folder, @"NT Service\SQLSERVERAGENT"));
    }

    [Theory]
    [InlineData(ReplData, true)]
    [InlineData(@"d:/repl", true)]
    [InlineData(@"\\fileserver\repl", false)]
    [InlineData("ReplData", false)]
    public void Only_drive_paths_can_be_fixed_on_this_computer(string folder, bool local)
    {
        Assert.Equal(local, SnapshotFolderAccess.IsLocalPath(folder));
    }

    [Theory]
    [InlineData("Executed as user: NT Service\\SQLSERVERAGENT. Access is denied.  Process Exit Code 1.  The step failed.", "Access is denied.")]
    [InlineData("Executed as user: NT Service\\SQLSERVERAGENT. The system cannot find the path specified.  Process Exit Code 1.  The step failed.", "The system cannot find the path specified.")]
    [InlineData(null, "no reason given.")]
    public void Windows_reason_is_taken_from_the_job_message(string? message, string expected)
    {
        Assert.Equal(expected, SnapshotFolderChecker.Reason(message));
    }

    [Fact]
    public void A_denied_snapshot_folder_is_explained_once()
    {
        const string message = @"Access to the path 'C:\Program Files\Microsoft SQL Server\MSSQL17.MSSQLSERVER\MSSQL\ReplData\unc\SQL01_SHOP_SHOP_PUB\20261215015526\' is denied.";

        var explained = AgentErrorHints.Explain(message)!;
        Assert.StartsWith(AgentErrorHints.SnapshotFolderDenied, explained);
        Assert.EndsWith(message, explained);
        Assert.Equal(explained, AgentErrorHints.Explain(explained));
        Assert.Equal("The process could not connect to Distributor 'SQL01'.", AgentErrorHints.Explain("The process could not connect to Distributor 'SQL01'."));
        Assert.Null(AgentErrorHints.Explain(null));
    }
}
