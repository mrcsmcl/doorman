using Doorman.Core;
using Microsoft.Data.Sqlite;

namespace Doorman.Storage.Tests;

/// <summary>Migration 2: AI instructions and wallet per connection, read-only clients, preview rule.</summary>
public sealed class SchemaV2Tests : IDisposable
{
    private readonly TestDatabase _test = new();

    public void Dispose() => _test.Dispose();

    [Fact]
    public void FreshDatabase_IsAtCurrentVersion()
    {
        Assert.Equal(3L, _test.Scalar("SELECT version FROM schema_version"));
    }

    [Fact]
    public void Connection_NewFields_RoundTrip()
    {
        var repository = new SqliteConnectionRepository(_test.Database);
        var profile = TestData.Connection() with
        {
            AiInstructions = "Tabelas de pedidos começam com PED_.",
            UseWallet = true,
            Rules = new ConnectionRules { PreviewWritesBeforeApproval = true },
        };

        repository.Save(profile);
        var loaded = repository.GetById(profile.Id)!;

        Assert.Equal("Tabelas de pedidos começam com PED_.", loaded.AiInstructions);
        Assert.True(loaded.UseWallet);
        Assert.True(loaded.Rules.PreviewWritesBeforeApproval);
    }

    [Fact]
    public void Client_ReadOnly_RoundTrips()
    {
        var repository = new SqliteClientRepository(_test.Database);
        var client = TestData.Client() with { ReadOnly = true };

        repository.Save(client);

        Assert.True(repository.GetById(client.Id)!.ReadOnly);
    }

    [Fact]
    public void Rules_WithoutPreviewKey_DefaultToOff()
    {
        var repository = new SqliteConnectionRepository(_test.Database);
        var profile = TestData.Connection();
        repository.Save(profile);
        _test.Execute(
            $"UPDATE connections SET rules_json = '{{\"maxRows\":20}}' WHERE id = '{profile.Id.ToString("D").ToLowerInvariant()}'");

        var loaded = repository.GetById(profile.Id)!;

        Assert.Equal(20, loaded.Rules.MaxRows);
        Assert.False(loaded.Rules.PreviewWritesBeforeApproval);
    }

    [Fact]
    public void VersionOneDatabase_UpgradesKeepingData()
    {
        var connections = new SqliteConnectionRepository(_test.Database);
        var clients = new SqliteClientRepository(_test.Database);
        var profile = TestData.Connection("VENDAS Dev");
        var client = TestData.Client("Claude Code");
        connections.Save(profile);
        clients.Save(client);

        // Turn the file back into a version 1 database: same rows, no new columns.
        _test.Execute("ALTER TABLE connections DROP COLUMN ai_instructions");
        _test.Execute("ALTER TABLE connections DROP COLUMN use_wallet");
        _test.Execute("ALTER TABLE ai_clients DROP COLUMN read_only");
        SchemaV3Tests.DropVersion3(_test);
        _test.Execute("UPDATE schema_version SET version = 1");
        SqliteConnection.ClearAllPools();

        var reopened = new DoormanDatabase(_test.Database.Path);
        reopened.Initialize();

        Assert.Equal(3L, _test.Scalar("SELECT version FROM schema_version"));
        var loadedProfile = new SqliteConnectionRepository(reopened).GetById(profile.Id)!;
        Assert.Equal("VENDAS Dev", loadedProfile.Name);
        Assert.Equal(profile.DataSource, loadedProfile.DataSource);
        Assert.Equal(profile.EncryptedPassword, loadedProfile.EncryptedPassword);
        Assert.Equal("", loadedProfile.AiInstructions);
        Assert.False(loadedProfile.UseWallet);
        var loadedClient = new SqliteClientRepository(reopened).GetById(client.Id)!;
        Assert.Equal("Claude Code", loadedClient.Name);
        Assert.False(loadedClient.ReadOnly);
    }
}
