using System.IO.Compression;
using Microsoft.Data.Sqlite;
using SqlServerReplicator.Core.Abstractions;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Core.Sync;
using SqlServerReplicator.Storage;
using SqlServerReplicator.Sync.Control;

namespace SqlServerReplicator.Tests.Unit;

public sealed class RemoteAgentTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "replicator-tests-" + Guid.NewGuid().ToString("N"));

    public RemoteAgentTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }

    private sealed class FakeProtector : ICredentialProtector
    {
        public string Protect(string plainText) => "fake:" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(plainText));

        public string Unprotect(string protectedText) => System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(protectedText[5..]));
    }

    private static RemoteAgentRegistration Registration(ControlSignIn signIn = ControlSignIn.SqlLogin, string? agentAddress = null) => new()
    {
        Name = "Berlin office",
        ControlServerId = Guid.NewGuid(),
        ControlDatabase = "ReplicatorControl",
        AgentAddress = agentAddress,
        SignIn = signIn,
        Principal = signIn == ControlSignIn.WindowsAccount ? @"CONTOSO\APPSRV01$" : "replicator_agent_Berlinoffice",
        Password = signIn == ControlSignIn.WindowsAccount ? null : ControlScriptBuilder.GeneratePassword(),
        Key = AgentKey.Generate().ToBase64(),
        EmailAlerts = true,
    };

    private static ServerRegistration ControlServer() => new()
    {
        DisplayName = "Control",
        Address = "sql01.contoso.com",
        Authentication = AuthenticationKind.Windows,
        Encryption = EncryptionMode.Strict,
        TrustServerCertificate = true,
    };

    [Fact]
    public void Generated_passwords_are_long_varied_and_safe_to_quote()
    {
        var passwords = Enumerable.Range(0, 50).Select(_ => ControlScriptBuilder.GeneratePassword()).ToList();
        Assert.Equal(50, passwords.Distinct().Count());
        foreach (var password in passwords)
        {
            Assert.Equal(32, password.Length);
            Assert.Contains(password, char.IsAsciiLetterLower);
            Assert.Contains(password, char.IsAsciiLetterUpper);
            Assert.Contains(password, char.IsAsciiDigit);
            Assert.Contains(password, c => !char.IsAsciiLetterOrDigit(c));
            Assert.DoesNotContain(password, c => c is '\'' or '"' or ';' or '{' or '}' or '=' or '[' or ']' or ' ');
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => ControlScriptBuilder.GeneratePassword(8));
    }

    [Theory]
    [InlineData("localhost", "WS042")]
    [InlineData(".", "WS042")]
    [InlineData("(local)", "WS042")]
    [InlineData(@".\SQLEXPRESS", @"WS042\SQLEXPRESS")]
    [InlineData("tcp:localhost,14330", "tcp:WS042,14330")]
    [InlineData("127.0.0.1,1433", "WS042,1433")]
    [InlineData("sql01.contoso.com", "sql01.contoso.com")]
    [InlineData(@" SQL01\PROD ", @"SQL01\PROD")]
    [InlineData("myserver.database.windows.net", "myserver.database.windows.net")]
    public void Addresses_that_only_work_here_become_this_computers_name(string address, string expected) =>
        Assert.Equal(expected, ControlScriptBuilder.SuggestAgentAddress(address, "WS042"));

    [Fact]
    public void The_join_file_signs_in_with_the_login_made_for_the_agent()
    {
        var registration = Registration();
        var join = AgentPackage.CreateJoin(registration, ControlServer());

        Assert.Null(join.Problem);
        Assert.Equal(registration.Id, join.AgentId);
        Assert.Equal("sql01.contoso.com", join.Address);
        Assert.Equal("ReplicatorControl", join.Database);
        Assert.Equal(AuthenticationKind.SqlLogin, join.Authentication);
        Assert.Equal(registration.Principal, join.UserName);
        Assert.Equal(registration.Password, join.Password);
        Assert.Equal(EncryptionMode.Strict, join.Encryption);
        Assert.True(join.TrustServerCertificate);
        Assert.Equal(registration.Key, join.Key);
    }

    [Fact]
    public void The_join_file_uses_Windows_sign_in_and_the_agents_own_address()
    {
        var join = AgentPackage.CreateJoin(Registration(ControlSignIn.WindowsAccount, agentAddress: "10.0.0.5,1433"), ControlServer());

        Assert.Null(join.Problem);
        Assert.Equal("10.0.0.5,1433", join.Address);
        Assert.Equal(AuthenticationKind.Windows, join.Authentication);
        Assert.Null(join.UserName);
        Assert.Null(join.Password);
    }

    [Fact]
    public void The_package_holds_the_agent_the_join_file_and_the_scripts()
    {
        var agent = Path.Combine(_folder, "Agent");
        Directory.CreateDirectory(Path.Combine(agent, "runtimes", "win"));
        File.WriteAllText(Path.Combine(agent, "SqlServerReplicator.Agent.exe"), "exe");
        File.WriteAllText(Path.Combine(agent, "SqlServerReplicator.Agent.pdb"), "symbols");
        File.WriteAllText(Path.Combine(agent, "runtimes", "win", "native.dll"), "dll");
        var join = AgentPackage.CreateJoin(Registration(), ControlServer());
        var path = Path.Combine(_folder, "package.zip");
        File.WriteAllText(path, "an older package");

        AgentPackage.Write(path, agent, join);

        Assert.False(File.Exists(path + ".partial"));
        using var zip = ZipFile.OpenRead(path);
        var names = zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(
        [
            "Agent/SqlServerReplicator.Agent.exe",
            "Agent/runtimes/win/native.dll",
            "Install.cmd",
            "README.txt",
            "Uninstall.cmd",
            "join.json",
        ], names);

        var copied = AgentJoin.Parse(Read(zip, "join.json"));
        Assert.Equal(join.AgentId, copied.AgentId);
        Assert.Equal(join.Password, copied.Password);
        Assert.Equal(join.Key, copied.Key);

        var install = Read(zip, "Install.cmd");
        Assert.Contains("\r\n", install);
        Assert.Contains(@"""%~dp0Agent\SqlServerReplicator.Agent.exe"" install --join ""%~dp0join.json"" %*", install);
        Assert.Contains("uninstall --remove-data", Read(zip, "Uninstall.cmd"));

        var readMe = Read(zip, "README.txt");
        Assert.Contains("Berlin office", readMe);
        Assert.Contains(".NET 10 Runtime", readMe); // The test agent folder has no runtime of its own.
        Assert.DoesNotContain(join.Password!, readMe);
    }

    [Fact]
    public void A_self_contained_agent_needs_no_runtime_note()
    {
        var join = AgentPackage.CreateJoin(Registration(), ControlServer());
        Assert.DoesNotContain(".NET 10 Runtime", AgentPackage.ReadMe(join, selfContained: true));
    }

    [Fact]
    public async Task Registrations_round_trip_with_their_secrets_protected()
    {
        var database = new AppDatabase(Path.Combine(_folder, "replicator.db"));
        var repository = new SqliteRemoteAgentRepository(database, new FakeProtector());
        var sqlLogin = Registration();
        var windows = Registration(ControlSignIn.WindowsAccount) with { Name = "Amsterdam", AgentAddress = "10.0.0.5" };

        await repository.SaveAsync(sqlLogin);
        await repository.SaveAsync(windows);
        await repository.SaveAsync(sqlLogin with { EmailAlerts = false });

        var loaded = await repository.GetAllAsync();
        Assert.Equal(["Amsterdam", "Berlin office"], loaded.Select(a => a.Name));
        Assert.Equal(windows, loaded[0]);
        Assert.Equal(sqlLogin with { EmailAlerts = false }, loaded[1]);

        // The key and the password aren't in the readable JSON.
        await using (var connection = await database.OpenAsync())
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT json FROM remote_agents;";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var json = reader.GetString(0);
                Assert.DoesNotContain(sqlLogin.Key, json);
                Assert.DoesNotContain(sqlLogin.Password!, json);
                Assert.DoesNotContain(windows.Key, json);
            }
        }

        await repository.DeleteAsync(windows.Id);
        Assert.Equal("Berlin office", Assert.Single(await repository.GetAllAsync()).Name);
    }

    private static string Read(ZipArchive zip, string name)
    {
        using var reader = new StreamReader(zip.GetEntry(name)!.Open());
        return reader.ReadToEnd();
    }
}
