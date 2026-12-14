using Microsoft.Data.Sqlite;
using SqlServerReplicator.Core.Abstractions;
using SqlServerReplicator.Core.Models;
using SqlServerReplicator.Storage;

namespace SqlServerReplicator.Tests.Unit;

public sealed class StorageTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "replicator-tests-" + Guid.NewGuid().ToString("N"));
    private readonly AppDatabase _database;

    public StorageTests()
    {
        _database = new AppDatabase(Path.Combine(_folder, "replicator.db"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }

    /// <summary>Stands in for DPAPI, which only exists on Windows.</summary>
    private sealed class FakeProtector : ICredentialProtector
    {
        public string Protect(string plainText) => "fake:" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(new string(plainText.Reverse().ToArray())));

        public string Unprotect(string protectedText) =>
            protectedText.StartsWith("fake:", StringComparison.Ordinal)
                ? new string(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(protectedText[5..])).Reverse().ToArray())
                : throw new InvalidOperationException("Not protected by this protector.");
    }

    private sealed class BrokenProtector : ICredentialProtector
    {
        public string Protect(string plainText) => "x";

        public string Unprotect(string protectedText) => throw new InvalidOperationException("Key not available.");
    }

    [Fact]
    public async Task Servers_round_trip_with_protected_passwords()
    {
        var repository = new SqliteServerRepository(_database, new FakeProtector());
        var server = new ServerRegistration
        {
            DisplayName = "Production",
            Address = "SQL01",
            Authentication = AuthenticationKind.SqlLogin,
            UserName = "repl_admin",
            Password = "Pa$$w0rd!",
            Encryption = EncryptionMode.Strict,
            TrustServerCertificate = true,
            Group = "Prod",
            Notes = "Main publisher",
        };

        await repository.SaveAsync(server);
        var loaded = Assert.Single(await repository.GetAllAsync());

        Assert.Equal(server.Id, loaded.Id);
        Assert.Equal("Production", loaded.DisplayName);
        Assert.Equal(AuthenticationKind.SqlLogin, loaded.Authentication);
        Assert.Equal(EncryptionMode.Strict, loaded.Encryption);
        Assert.Equal("Pa$$w0rd!", loaded.Password);
        Assert.True(loaded.TrustServerCertificate);
        Assert.Equal("Prod", loaded.Group);

        // The password is never stored in clear text.
        await using var connection = await _database.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT protected_password FROM servers";
        var stored = (string)(await command.ExecuteScalarAsync())!;
        Assert.DoesNotContain("Pa$$w0rd!", stored);
        Assert.StartsWith("fake:", stored);
    }

    [Fact]
    public async Task Saving_again_updates_and_delete_removes()
    {
        var repository = new SqliteServerRepository(_database, new FakeProtector());
        var server = new ServerRegistration { DisplayName = "A", Address = "SQL01" };
        await repository.SaveAsync(server);

        server.DisplayName = "B";
        server.ReplicationName = "SQL01";
        await repository.SaveAsync(server);
        Assert.Equal("B", (await repository.GetAsync(server.Id))!.DisplayName);
        Assert.Equal("SQL01", (await repository.GetAsync(server.Id))!.ReplicationName);

        await repository.DeleteAsync(server.Id);
        Assert.Empty(await repository.GetAllAsync());
    }

    [Fact]
    public async Task A_password_that_cannot_be_decrypted_is_dropped_not_fatal()
    {
        await new SqliteServerRepository(_database, new FakeProtector())
            .SaveAsync(new ServerRegistration { DisplayName = "A", Address = "SQL01", Authentication = AuthenticationKind.SqlLogin, UserName = "u", Password = "p" });

        var loaded = Assert.Single(await new SqliteServerRepository(_database, new BrokenProtector()).GetAllAsync());

        Assert.Null(loaded.Password);
        Assert.Equal("u", loaded.UserName);
    }

    [Fact]
    public async Task Activity_log_keeps_newest_first_and_can_be_cleared()
    {
        var log = new SqliteActivityLog(_database);
        await log.AddAsync(new ActivityEntry { Title = "First", Timestamp = DateTimeOffset.UtcNow.AddMinutes(-5) });
        await log.AddAsync(new ActivityEntry { Title = "Second", Outcome = ActivityOutcome.Failed, Script = "EXEC x;", Servers = "SQL01", Details = "boom" });

        var entries = await log.GetRecentAsync();

        Assert.Equal(["Second", "First"], entries.Select(e => e.Title));
        Assert.Equal(ActivityOutcome.Failed, entries[0].Outcome);
        Assert.Equal("EXEC x;", entries[0].Script);
        Assert.Equal("boom", entries[0].Details);
        Assert.Single(await log.GetRecentAsync(1));

        await log.ClearAsync();
        Assert.Empty(await log.GetRecentAsync());
    }

    [Fact]
    public async Task Settings_store_values_and_null_removes()
    {
        var settings = new SqliteSettingsStore(_database);

        Assert.Null(await settings.GetAsync("theme"));
        await settings.SetAsync("theme", "Dark");
        await settings.SetAsync("theme", "Light");
        Assert.Equal("Light", await settings.GetAsync("theme"));
        await settings.SetAsync("theme", null);
        Assert.Null(await settings.GetAsync("theme"));
    }

    [Fact]
    public async Task Database_can_be_reopened()
    {
        await new SqliteSettingsStore(_database).SetAsync("k", "v");

        var reopened = new AppDatabase(_database.DatabasePath);

        Assert.Equal("v", await new SqliteSettingsStore(reopened).GetAsync("k"));
    }
}
