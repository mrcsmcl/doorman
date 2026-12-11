using System.Text;
using Doorman.Core;
using Microsoft.Data.Sqlite;

namespace Doorman.Storage.Tests;

/// <summary>Migration 3: tns alias, write user, extra options, config targets, estimates and saved queries.</summary>
public sealed class SchemaV3Tests : IDisposable
{
    private readonly TestDatabase _test = new();

    public void Dispose() => _test.Dispose();

    /// <summary>Removes everything migration 3 added, turning the file into a version 2 database.</summary>
    internal static void DropVersion3(TestDatabase test)
    {
        test.Execute("ALTER TABLE connections DROP COLUMN tns_alias");
        test.Execute("ALTER TABLE connections DROP COLUMN write_username");
        test.Execute("ALTER TABLE connections DROP COLUMN write_password");
        test.Execute("ALTER TABLE connections DROP COLUMN extra_options");
        test.Execute("ALTER TABLE ai_clients DROP COLUMN config_targets");
        test.Execute("ALTER TABLE history DROP COLUMN estimated_rows");
        test.Execute("ALTER TABLE history DROP COLUMN via_grant");
        test.Execute("DROP TABLE saved_queries");
    }

    [Fact]
    public void FreshDatabase_IsAtVersionThree()
    {
        Assert.Equal(3L, _test.Scalar("SELECT version FROM schema_version"));
    }

    [Fact]
    public void Connection_NewFields_RoundTrip()
    {
        var repository = new SqliteConnectionRepository(_test.Database);
        var profile = TestData.Connection() with
        {
            TnsAlias = "VENDAS_DEV",
            WriteUsername = "doorman_writer",
            EncryptedWritePassword = [5, 6, 7],
            ExtraOptions = "Encrypt=false;TrustServerCertificate=true",
            Rules = new ConnectionRules
            {
                MaskedValueKinds = SensitiveValueKind.Cpf | SensitiveValueKind.Email,
                MaxEstimatedRows = 1_000_000,
                EstimateFailureAction = EstimateFailureAction.AskApproval,
            },
        };

        repository.Save(profile);
        var loaded = repository.GetById(profile.Id)!;

        Assert.Equal("VENDAS_DEV", loaded.TnsAlias);
        Assert.Equal("doorman_writer", loaded.WriteUsername);
        Assert.Equal(new byte[] { 5, 6, 7 }, loaded.EncryptedWritePassword);
        Assert.Equal("Encrypt=false;TrustServerCertificate=true", loaded.ExtraOptions);
        Assert.Equal(SensitiveValueKind.Cpf | SensitiveValueKind.Email, loaded.Rules.MaskedValueKinds);
        Assert.Equal(1_000_000L, loaded.Rules.MaxEstimatedRows);
        Assert.Equal(EstimateFailureAction.AskApproval, loaded.Rules.EstimateFailureAction);
    }

    [Fact]
    public void Connection_Defaults_RoundTrip()
    {
        var repository = new SqliteConnectionRepository(_test.Database);
        var profile = TestData.Connection();

        repository.Save(profile);
        var loaded = repository.GetById(profile.Id)!;

        Assert.Null(loaded.TnsAlias);
        Assert.Null(loaded.WriteUsername);
        Assert.Null(loaded.EncryptedWritePassword);
        Assert.Equal("", loaded.ExtraOptions);
        Assert.Equal(SensitiveValueKind.None, loaded.Rules.MaskedValueKinds);
        Assert.Null(loaded.Rules.MaxEstimatedRows);
        Assert.Equal(EstimateFailureAction.Run, loaded.Rules.EstimateFailureAction);
    }

    [Fact]
    public void ClearEncryptedPasswords_AlsoClearsTheWritePassword()
    {
        var repository = new SqliteConnectionRepository(_test.Database);
        var profile = TestData.Connection() with { EncryptedWritePassword = [1] };
        repository.Save(profile);

        repository.ClearEncryptedPasswords();

        var loaded = repository.GetById(profile.Id)!;
        Assert.Null(loaded.EncryptedPassword);
        Assert.Null(loaded.EncryptedWritePassword);
    }

    [Fact]
    public void Client_ConfigTargets_RoundTrip()
    {
        var repository = new SqliteClientRepository(_test.Database);
        var written = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var client = TestData.Client() with
        {
            ConfigTargets = [new ClientConfigTarget("ClaudeCode", "C:\\Temp\\config.json", written)],
        };

        repository.Save(client);
        var loaded = repository.GetById(client.Id)!;

        var target = Assert.Single(loaded.ConfigTargets);
        Assert.Equal("ClaudeCode", target.Tool);
        Assert.Equal("C:\\Temp\\config.json", target.FilePath);
        Assert.Equal(written, target.WrittenAt);
    }

    [Fact]
    public void History_EstimatedRowsAndViaGrant_RoundTrip()
    {
        var repository = new SqliteHistoryRepository(_test.Database);
        repository.Add(TestData.Entry(TestData.Now) with { EstimatedRows = 1234, ViaGrant = true });
        repository.Add(TestData.Entry(TestData.Now.AddMinutes(1)));

        var items = repository.Query(new HistoryFilter()).Items;

        var plain = items[0];
        var granted = items[1];
        Assert.Null(plain.EstimatedRows);
        Assert.False(plain.ViaGrant);
        Assert.Equal(1234L, granted.EstimatedRows);
        Assert.True(granted.ViaGrant);
    }

    [Fact]
    public void Stats_NewLists_AreEmpty()
    {
        var repository = new SqliteHistoryRepository(_test.Database);
        repository.Add(TestData.Entry(TestData.Now, RequestOutcome.Blocked));

        var stats = repository.GetStats(TestData.Now.AddHours(-1), TestData.Now.AddHours(1));

        Assert.Empty(stats.SlowestToday);
        Assert.Empty(stats.BlockedByClient);
    }

    [Fact]
    public void SavedQuery_RoundTrips_AndTheSqlIsStoredEncrypted()
    {
        var connection = TestData.Connection();
        var repository = new SqliteSavedQueryRepository(_test.Database, new MarkerVault());
        var query = NewQuery(connection.Id, "pedidos_por_cliente") with
        {
            Description = "Pedidos de um cliente",
            Parameters =
            [
                new SavedQueryParameter { Name = "cliente", Type = SavedQueryParameterType.Number },
                new SavedQueryParameter { Name = "desde", Type = SavedQueryParameterType.Date, Required = false, DefaultValue = "2026-01-01" },
            ],
            SkipApproval = true,
            ApprovedSqlHash = [1, 2, 3],
        };

        repository.Save(query);
        var loaded = repository.Get("PEDIDOS_POR_CLIENTE")!;

        Assert.Equal(query.Id, loaded.Id);
        Assert.Equal("SELECT * FROM PEDIDOS WHERE CLIENTE = :cliente", loaded.Sql);
        Assert.Equal("Pedidos de um cliente", loaded.Description);
        Assert.Equal(connection.Id, loaded.ConnectionId);
        Assert.Equal(2, loaded.Parameters.Count);
        Assert.Equal(SavedQueryParameterType.Number, loaded.Parameters[0].Type);
        Assert.True(loaded.Parameters[0].Required);
        Assert.Equal("2026-01-01", loaded.Parameters[1].DefaultValue);
        Assert.False(loaded.Parameters[1].Required);
        Assert.True(loaded.SkipApproval);
        Assert.Equal(new byte[] { 1, 2, 3 }, loaded.ApprovedSqlHash);
        Assert.Equal(query.CreatedAt, loaded.CreatedAt);

        var stored = (byte[])_test.Scalar("SELECT encrypted_sql FROM saved_queries")!;
        Assert.DoesNotContain("PEDIDOS", Encoding.UTF8.GetString(stored));
    }

    [Fact]
    public void SavedQuery_SaveTwice_UpdatesAndKeepsOneRow()
    {
        var repository = new SqliteSavedQueryRepository(_test.Database, new MarkerVault());
        var query = NewQuery(Guid.NewGuid(), "a");
        repository.Save(query);

        repository.Save(query with { Sql = "SELECT 2 FROM DUAL" });

        Assert.Equal(1L, _test.Scalar("SELECT COUNT(*) FROM saved_queries"));
        Assert.Equal("SELECT 2 FROM DUAL", repository.Get("a")!.Sql);
    }

    [Fact]
    public void SavedQuery_DuplicateName_Throws_AndListIsOrderedByName()
    {
        var repository = new SqliteSavedQueryRepository(_test.Database, new MarkerVault());
        repository.Save(NewQuery(Guid.NewGuid(), "b"));
        repository.Save(NewQuery(Guid.NewGuid(), "a"));

        Assert.Throws<InvalidOperationException>(() => repository.Save(NewQuery(Guid.NewGuid(), "A")));
        Assert.Equal(["a", "b"], repository.List().Select(query => query.Name).ToArray());
    }

    [Fact]
    public void SavedQuery_WhenVaultIsLocked_SaveThrows()
    {
        var repository = new SqliteSavedQueryRepository(_test.Database, new MarkerVault { Locked = true });

        Assert.Throws<VaultLockedException>(() => repository.Save(NewQuery(Guid.NewGuid(), "a")));
    }

    [Fact]
    public void SavedQuery_Delete_RaisesChanged()
    {
        var repository = new SqliteSavedQueryRepository(_test.Database, new MarkerVault());
        var query = NewQuery(Guid.NewGuid(), "a");
        repository.Save(query);
        var changes = 0;
        repository.Changed += (_, _) => changes++;

        repository.Delete(query.Id);

        Assert.Empty(repository.List());
        Assert.Equal(1, changes);
    }

    [Fact]
    public void DeletingAConnection_DeletesItsSavedQueriesOnly()
    {
        var connections = new SqliteConnectionRepository(_test.Database);
        var queries = new SqliteSavedQueryRepository(_test.Database, new MarkerVault());
        var first = TestData.Connection("Primeira");
        var second = TestData.Connection("Segunda");
        connections.Save(first);
        connections.Save(second);
        queries.Save(NewQuery(first.Id, "da-primeira"));
        queries.Save(NewQuery(second.Id, "da-segunda"));

        connections.Delete(first.Id);

        var remaining = Assert.Single(queries.List());
        Assert.Equal("da-segunda", remaining.Name);
    }

    [Fact]
    public void VersionTwoDatabase_UpgradesToThreeKeepingData()
    {
        var connections = new SqliteConnectionRepository(_test.Database);
        var clients = new SqliteClientRepository(_test.Database);
        var history = new SqliteHistoryRepository(_test.Database);
        var profile = TestData.Connection("VENDAS Dev") with { AiInstructions = "Prefixo PED_.", UseWallet = true };
        var client = TestData.Client("Claude Code") with { ReadOnly = true };
        connections.Save(profile);
        clients.Save(client);
        history.Add(TestData.Entry(TestData.Now, durationMs: 42));

        // Turn the file back into a version 2 database: same rows, none of the version 3 columns or tables.
        DropVersion3(_test);
        _test.Execute("UPDATE schema_version SET version = 2");
        SqliteConnection.ClearAllPools();

        var reopened = new DoormanDatabase(_test.Database.Path);
        reopened.Initialize();

        Assert.Equal(3L, _test.Scalar("SELECT version FROM schema_version"));
        var loadedProfile = new SqliteConnectionRepository(reopened).GetById(profile.Id)!;
        Assert.Equal("VENDAS Dev", loadedProfile.Name);
        Assert.Equal(profile.DataSource, loadedProfile.DataSource);
        Assert.Equal(profile.EncryptedPassword, loadedProfile.EncryptedPassword);
        Assert.Equal("Prefixo PED_.", loadedProfile.AiInstructions);
        Assert.True(loadedProfile.UseWallet);
        Assert.Null(loadedProfile.TnsAlias);
        Assert.Null(loadedProfile.WriteUsername);
        Assert.Null(loadedProfile.EncryptedWritePassword);
        Assert.Equal("", loadedProfile.ExtraOptions);
        var loadedClient = new SqliteClientRepository(reopened).GetById(client.Id)!;
        Assert.Equal("Claude Code", loadedClient.Name);
        Assert.True(loadedClient.ReadOnly);
        Assert.Empty(loadedClient.ConfigTargets);
        var entry = Assert.Single(new SqliteHistoryRepository(reopened).Query(new HistoryFilter()).Items);
        Assert.Equal(42L, entry.DurationMs);
        Assert.Null(entry.EstimatedRows);
        Assert.False(entry.ViaGrant);
        Assert.Equal(0L, _test.Scalar("SELECT COUNT(*) FROM saved_queries"));
    }

    private static SavedQuery NewQuery(Guid connectionId, string name) => new()
    {
        Name = name,
        ConnectionId = connectionId,
        Sql = "SELECT * FROM PEDIDOS WHERE CLIENTE = :cliente",
        CreatedAt = TestData.Now,
        UpdatedAt = TestData.Now,
    };

    /// <summary>Reversible "encryption" (prefix + reversed bytes) that honors a locked flag.</summary>
    private sealed class MarkerVault : IVault
    {
        private static readonly byte[] Marker = [0xAA, 0xBB];

        public bool Locked { get; init; }

        public VaultState State => Locked ? VaultState.Locked : VaultState.Unlocked;

        public bool HasMasterPassword => true;

        public bool UnlocksWithWindows => false;

        public event EventHandler? StateChanged
        {
            add { }
            remove { }
        }

        public void Initialize(string? masterPassword) => throw new NotSupportedException();

        public bool TryUnlock(string masterPassword) => throw new NotSupportedException();

        public bool TryUnlockWithWindows() => throw new NotSupportedException();

        public bool VerifyMasterPassword(string masterPassword) => throw new NotSupportedException();

        public void Lock() => throw new NotSupportedException();

        public bool SetMasterPassword(string? currentPassword, string newPassword) => throw new NotSupportedException();

        public void SetUnlockWithWindows(bool enabled) => throw new NotSupportedException();

        public byte[] Encrypt(string plaintext)
        {
            if (Locked)
            {
                throw new VaultLockedException();
            }

            var bytes = Encoding.UTF8.GetBytes(plaintext);
            Array.Reverse(bytes);
            return [.. Marker, .. bytes];
        }

        public string Decrypt(byte[] ciphertext)
        {
            if (Locked)
            {
                throw new VaultLockedException();
            }

            var bytes = ciphertext[Marker.Length..];
            Array.Reverse(bytes);
            return Encoding.UTF8.GetString(bytes);
        }

        public void Erase() => throw new NotSupportedException();
    }
}
