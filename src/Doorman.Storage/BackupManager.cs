using Doorman.Core;
using Microsoft.Data.Sqlite;

namespace Doorman.Storage;

/// <summary>
/// Moves everything Doorman stores in and out of a <see cref="FullBackup"/> (docs/ROADMAP.md, phase 3.3).
/// <see cref="Collect"/> decrypts passwords with the vault; <see cref="Restore"/> re-encrypts them with the current
/// vault key and replaces connections, clients, saved queries and settings in one transaction, so a failure leaves
/// the previous data untouched. History and events are never read or changed. Both need an unlocked vault.
/// </summary>
public sealed class BackupManager
{
    private readonly DoormanDatabase _database;
    private readonly IVault _vault;
    private readonly SqliteConnectionRepository _connections;
    private readonly SqliteClientRepository _clients;
    private readonly SqliteSavedQueryRepository _savedQueries;
    private readonly SqliteSettingsStore _settings;

    public BackupManager(
        DoormanDatabase database,
        IVault vault,
        SqliteConnectionRepository connections,
        SqliteClientRepository clients,
        SqliteSavedQueryRepository savedQueries,
        SqliteSettingsStore settings)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(vault);
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(clients);
        ArgumentNullException.ThrowIfNull(savedQueries);
        ArgumentNullException.ThrowIfNull(settings);
        _database = database;
        _vault = vault;
        _connections = connections;
        _clients = clients;
        _savedQueries = savedQueries;
        _settings = settings;
    }

    /// <summary>
    /// Reads everything that goes into a backup. Passwords come out as plain text, in memory only. Throws
    /// <see cref="VaultLockedException"/> when the vault is locked.
    /// </summary>
    public FullBackup Collect(DateTimeOffset now)
    {
        RequireUnlocked();

        var connections = _connections.GetAll()
            .Select(profile => new ConnectionPackageItem(
                profile with { EncryptedPassword = null, EncryptedWritePassword = null },
                profile.EncryptedPassword is null ? null : _vault.Decrypt(profile.EncryptedPassword),
                profile.EncryptedWritePassword is null ? null : _vault.Decrypt(profile.EncryptedWritePassword)))
            .ToList();

        // The configuration files written for each client belong to this machine and stay out.
        var clients = _clients.GetAll()
            .Select(client => client with { ConfigTargets = [] })
            .ToList();

        using var database = _database.OpenConnection();
        var assistantKey = SqliteAssistantStore.ReadKey(database) is { } encryptedKey ? AssistantKey.Decrypt(_vault, encryptedKey) : null;

        return new FullBackup(connections, clients, _savedQueries.List(), _settings.Load(), now) { AssistantKey = assistantKey };
    }

    /// <summary>
    /// True when the database holds any connection, client or saved query. Counted in SQL: after an erased vault
    /// the rows are still there although nothing can be decrypted.
    /// </summary>
    public bool HasData()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT (SELECT COUNT(*) FROM connections)
                 + (SELECT COUNT(*) FROM ai_clients)
                 + (SELECT COUNT(*) FROM saved_queries)
            """;
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0;
    }

    /// <summary>
    /// Replaces connections, clients, saved queries and settings with the backup's. Connections come back disabled;
    /// client token hashes are kept byte for byte. Saved queries whose connection is not in the backup are dropped.
    /// A backup without an assistant key keeps the current one. The caller is responsible for asking the person to
    /// confirm first.
    /// </summary>
    public void Restore(FullBackup backup)
    {
        ArgumentNullException.ThrowIfNull(backup);
        RequireUnlocked();

        // Everything that can fail on its own (encryption) happens before the database is touched.
        var connections = backup.Connections.Select(item => item.Profile with
        {
            EncryptedPassword = item.Password is null ? null : _vault.Encrypt(item.Password),
            EncryptedWritePassword = item.WritePassword is null ? null : _vault.Encrypt(item.WritePassword),
            IsEnabled = false,
            EnabledUntil = null,
        }).ToList();
        var connectionIds = connections.Select(profile => profile.Id).ToHashSet();
        var queries = backup.SavedQueries
            .Where(query => connectionIds.Contains(query.ConnectionId))
            .Select(query => (Query: query, EncryptedSql: _vault.Encrypt(query.Sql)))
            .ToList();
        var assistantKey = backup.AssistantKey?.Encrypt(_vault);

        using (var connection = _database.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            using (var wipe = connection.CreateCommand())
            {
                wipe.Transaction = transaction;
                wipe.CommandText = "DELETE FROM saved_queries; DELETE FROM connections; DELETE FROM ai_clients;";
                wipe.ExecuteNonQuery();
            }

            foreach (var profile in connections)
            {
                SqliteConnectionRepository.Upsert(connection, transaction, profile);
            }

            foreach (var client in backup.Clients)
            {
                SqliteClientRepository.Upsert(connection, transaction, client with { ConfigTargets = [] });
            }

            foreach (var (query, encryptedSql) in queries)
            {
                SqliteSavedQueryRepository.Upsert(connection, transaction, query, encryptedSql);
            }

            SqliteSettingsStore.Write(connection, transaction, backup.Settings);
            if (assistantKey is not null)
            {
                SqliteAssistantStore.WriteKey(connection, transaction, assistantKey);
            }

            transaction.Commit();
        }

        _connections.NotifyChanged();
        _clients.NotifyChanged();
        _savedQueries.NotifyChanged();
        _settings.NotifyChanged();
    }

    private void RequireUnlocked()
    {
        if (_vault.State != VaultState.Unlocked)
        {
            throw new VaultLockedException();
        }
    }
}
