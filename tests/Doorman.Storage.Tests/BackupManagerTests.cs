using Doorman.Core;
using Doorman.Security;

namespace Doorman.Storage.Tests;

/// <summary>
/// Full backup against real SQLite files and the real vault (few PBKDF2 iterations): collect, file round trip,
/// restore into a fresh vault, tokens kept, everything re-encrypted, and an all-or-nothing restore.
/// </summary>
public sealed class BackupManagerTests : IDisposable
{
    private const string FilePassword = "senha-do-arquivo";

    private readonly List<TestDatabase> _databases = [];
    private readonly BackupService _files = new(1000);

    public void Dispose()
    {
        foreach (var database in _databases)
        {
            database.Dispose();
        }
    }

    [Fact]
    public void A_backup_restored_into_a_fresh_vault_keeps_everything_and_encrypts_again()
    {
        var source = NewStore("senha-origem");
        var profile = source.AddConnection("VENDAS_DEV", "senha-leitura", "senha-escrita");
        var other = source.AddConnection("ESTOQUE_HML", null, null);
        var token = new byte[] { 9, 8, 7, 6, 5, 4 };
        source.Clients.Save(new AiClient
        {
            Name = "Claude Code",
            TokenHash = token,
            TokenPrefix = "dmn_ab12",
            ReadOnly = true,
            AllowedConnectionIds = [profile.Id],
            ConfigTargets = [new ClientConfigTarget("Claude Code", @"C:\Temp\config.json", TestData.Now)],
        });
        source.Queries.Save(new SavedQuery { Name = "pedidos", Sql = "SELECT 1 FROM PEDIDOS", ConnectionId = profile.Id, SkipApproval = true });
        source.Settings.Save(new AppSettings { Port = 7455, AutoBackupKeep = 3, Theme = AppTheme.Dark });
        var content = _files.Create(source.Manager.Collect(TestData.Now), FilePassword);

        var target = NewStore("outra-senha-mestra");
        target.Manager.Restore(_files.Read(content, FilePassword));

        var connections = target.Connections.GetAll().ToDictionary(c => c.Name);
        Assert.Equal(2, connections.Count);
        var restored = connections["VENDAS_DEV"];
        Assert.Equal(profile.Id, restored.Id);
        Assert.False(restored.IsEnabled);
        Assert.Null(restored.EnabledUntil);
        Assert.Equal("senha-leitura", target.Vault.Decrypt(restored.EncryptedPassword!));
        Assert.Equal("senha-escrita", target.Vault.Decrypt(restored.EncryptedWritePassword!));
        Assert.Null(connections["ESTOQUE_HML"].EncryptedPassword);
        Assert.Equal(other.Id, connections["ESTOQUE_HML"].Id);

        var client = Assert.Single(target.Clients.GetAll());
        Assert.Equal(token, client.TokenHash);
        Assert.Equal(client.Id, target.Clients.FindByTokenHash(token)?.Id);
        Assert.True(client.ReadOnly);
        Assert.Equal([profile.Id], client.AllowedConnectionIds);
        Assert.Empty(client.ConfigTargets);

        var query = Assert.Single(target.Queries.List());
        Assert.Equal("SELECT 1 FROM PEDIDOS", query.Sql);
        Assert.Equal(profile.Id, query.ConnectionId);
        Assert.True(query.SkipApproval);

        var settings = target.Settings.Load();
        Assert.Equal(7455, settings.Port);
        Assert.Equal(AppTheme.Dark, settings.Theme);
    }

    [Fact]
    public void The_backup_carries_neither_history_nor_the_machine_files()
    {
        var store = NewStore("senha-forte");
        store.AddConnection("VENDAS_DEV", "senha", null);
        store.Clients.Save(TestData.Client() with { ConfigTargets = [new ClientConfigTarget("x", "y", TestData.Now)] });

        var backup = store.Manager.Collect(TestData.Now);

        Assert.All(backup.Clients, client => Assert.Empty(client.ConfigTargets));
        Assert.All(backup.Connections, item => Assert.Null(item.Profile.EncryptedPassword));
    }

    [Fact]
    public void Restoring_replaces_what_was_there_and_raises_the_change_events()
    {
        var store = NewStore("senha-forte");
        store.AddConnection("ANTIGA", "x", null);
        store.Clients.Save(TestData.Client("Antigo"));
        var backup = new FullBackup(
            [new ConnectionPackageItem(Profile("NOVA"), "nova", null)], [], [], new AppSettings { Port = 7500 }, TestData.Now);
        var raised = new List<string>();
        store.Connections.Changed += (_, _) => raised.Add("connections");
        store.Clients.Changed += (_, _) => raised.Add("clients");
        store.Queries.Changed += (_, _) => raised.Add("queries");
        store.Settings.Changed += (_, _) => raised.Add("settings");

        store.Manager.Restore(backup);

        Assert.Equal("NOVA", Assert.Single(store.Connections.GetAll()).Name);
        Assert.Empty(store.Clients.GetAll());
        Assert.Equal(7500, store.Settings.Load().Port);
        Assert.Equal(["clients", "connections", "queries", "settings"], raised.Order());
    }

    [Fact]
    public void A_restore_that_fails_leaves_the_previous_data_untouched()
    {
        var store = NewStore("senha-forte");
        store.AddConnection("ANTIGA", "x", null);
        var duplicated = new FullBackup(
            [new ConnectionPackageItem(Profile("IGUAL"), null, null), new ConnectionPackageItem(Profile("igual"), null, null)],
            [], [], new AppSettings { Port = 7500 }, TestData.Now);

        Assert.Throws<InvalidOperationException>(() => store.Manager.Restore(duplicated));

        Assert.Equal("ANTIGA", Assert.Single(store.Connections.GetAll()).Name);
        Assert.Equal(7410, store.Settings.Load().Port);
    }

    [Fact]
    public void Saved_queries_of_a_connection_that_is_not_in_the_backup_are_dropped()
    {
        var store = NewStore("senha-forte");
        var profile = Profile("VENDAS_DEV");
        var backup = new FullBackup(
            [new ConnectionPackageItem(profile, null, null)],
            [],
            [
                new SavedQuery { Name = "boa", Sql = "SELECT 1", ConnectionId = profile.Id },
                new SavedQuery { Name = "orfa", Sql = "SELECT 2", ConnectionId = Guid.NewGuid() },
            ],
            new AppSettings(),
            TestData.Now);

        store.Manager.Restore(backup);

        Assert.Equal("boa", Assert.Single(store.Queries.List()).Name);
    }

    [Fact]
    public void The_assistant_key_travels_encrypted_in_the_full_backup_and_is_encrypted_again()
    {
        var key = new AssistantKey(AssistantProvider.Anthropic, "https://api.anthropic.com", "sk-chave-secreta-123");
        var source = NewStore("senha-origem");
        source.Assistant.SaveEncryptedKey(key.Encrypt(source.Vault));
        var backup = source.Manager.Collect(TestData.Now);
        var content = _files.Create(backup, FilePassword);
        Assert.DoesNotContain(key.Key, content);
        Assert.DoesNotContain(key.Key, backup.ToString());

        var target = NewStore("outra-senha-mestra");
        target.Manager.Restore(_files.Read(content, FilePassword));

        Assert.Equal(key, AssistantKey.Decrypt(target.Vault, target.Assistant.LoadEncryptedKey()!));
        Assert.NotEqual(source.Assistant.LoadEncryptedKey(), target.Assistant.LoadEncryptedKey());
    }

    [Fact]
    public void A_backup_without_an_assistant_key_keeps_the_current_one()
    {
        var target = NewStore("senha-forte");
        target.Assistant.SaveEncryptedKey([1, 2, 3]);

        target.Manager.Restore(new FullBackup([], [], [], new AppSettings(), TestData.Now));

        Assert.Equal([1, 2, 3], target.Assistant.LoadEncryptedKey());
    }

    [Fact]
    public void A_locked_vault_blocks_collect_and_restore()
    {
        var store = NewStore("senha-forte");
        store.Vault.Lock();

        Assert.Throws<VaultLockedException>(() => store.Manager.Collect(TestData.Now));
        Assert.Throws<VaultLockedException>(() => store.Manager.Restore(
            new FullBackup([], [], [], new AppSettings(), TestData.Now)));
    }

    [Fact]
    public void HasData_counts_rows_even_after_the_vault_was_erased()
    {
        var store = NewStore("senha-forte");
        Assert.False(store.Manager.HasData());
        store.AddConnection("VENDAS_DEV", "senha", null);
        Assert.True(store.Manager.HasData());

        store.Vault.Erase();

        Assert.True(store.Manager.HasData());
    }

    private static ConnectionProfile Profile(string name) => TestData.Connection(name) with
    {
        EncryptedPassword = null,
    };

    private Store NewStore(string masterPassword)
    {
        var test = new TestDatabase();
        _databases.Add(test);
        var vault = new Vault(new SqliteVaultKeyStore(test.Database), iterations: 1000);
        vault.Initialize(masterPassword);
        return new Store(test.Database, vault);
    }

    private sealed class Store
    {
        public Store(DoormanDatabase database, Vault vault)
        {
            Vault = vault;
            Connections = new SqliteConnectionRepository(database);
            Clients = new SqliteClientRepository(database);
            Queries = new SqliteSavedQueryRepository(database, vault);
            Settings = new SqliteSettingsStore(database);
            Assistant = new SqliteAssistantStore(database);
            Manager = new BackupManager(database, vault, Connections, Clients, Queries, Settings);
        }

        public Vault Vault { get; }
        public SqliteConnectionRepository Connections { get; }
        public SqliteClientRepository Clients { get; }
        public SqliteSavedQueryRepository Queries { get; }
        public SqliteSettingsStore Settings { get; }
        public SqliteAssistantStore Assistant { get; }
        public BackupManager Manager { get; }

        public ConnectionProfile AddConnection(string name, string? password, string? writePassword)
        {
            var profile = TestData.Connection(name) with
            {
                EncryptedPassword = password is null ? null : Vault.Encrypt(password),
                EncryptedWritePassword = writePassword is null ? null : Vault.Encrypt(writePassword),
                WriteUsername = writePassword is null ? null : "doorman_writer",
            };
            Connections.Save(profile);
            return profile;
        }
    }
}
