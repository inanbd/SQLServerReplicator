using SqlServerReplicator.Core.Models;

namespace SqlServerReplicator.Tests.Unit;

public class ServerAddressTests
{
    [Theory]
    [InlineData("SQL01", "SQL01")]
    [InlineData(" tcp:SQL01.corp.example.com,1433 ", "SQL01.corp.example.com")]
    [InlineData("TCP:shop.database.windows.net , 1433", "shop.database.windows.net")]
    [InlineData(@"SQL01\INST,1450", @"SQL01\INST")]
    public void Protocol_and_port_are_not_part_of_the_name(string address, string expected) =>
        Assert.Equal(expected, ServerAddress.WithoutPort(address));

    [Theory]
    [InlineData("shop.database.windows.net", true)]
    [InlineData("tcp:Shop.Database.Windows.Net,1433", true)]
    [InlineData("shop.database.chinacloudapi.cn", true)]
    [InlineData("shop.database.usgovcloudapi.net", true)]
    [InlineData("instance.a1b2c3.database.windows.net", false)] // Managed Instance
    [InlineData("instance.public.a1b2c3.database.windows.net,3342", false)]
    [InlineData("SQL01", false)]
    [InlineData("sql01.example.com", false)]
    [InlineData("database.windows.net", false)]
    public void Azure_sql_database_is_recognized_by_its_address(string address, bool expected) =>
        Assert.Equal(expected, ServerAddress.IsAzureSqlDatabase(address));

    [Theory]
    [InlineData("shop.database.windows.net", "shop.database.windows.net")]
    [InlineData("tcp:shop.database.windows.net,1433", "shop.database.windows.net")]
    public void A_subscriber_in_azure_goes_by_its_full_address(string address, string expected)
    {
        var info = TestData.Server() with { ServerName = "shop", EngineEdition = EngineEdition.AzureSqlDatabase };

        Assert.Equal(expected, ServerAddress.SubscriberName(new ServerRegistration { DisplayName = "Shop", Address = address }, info));
    }

    [Fact]
    public void Another_subscriber_goes_by_the_name_sql_server_has_for_itself()
    {
        var info = TestData.Server() with { ServerName = @"SQL02\SALES" };

        Assert.Equal(@"SQL02\SALES", ServerAddress.SubscriberName(new ServerRegistration { DisplayName = "Sales", Address = "tcp:sql02.example.com,1450" }, info));
    }
}
