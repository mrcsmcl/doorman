using System.Security.Cryptography;
using Doorman.Core;
using Microsoft.Data.Sqlite;

namespace Doorman.Storage;

/// <summary>
/// SQLite implementation of <see cref="ISavedQueryRepository"/> over the <c>saved_queries</c> table. The SQL is
/// stored encrypted by the vault (like the history), so reading needs an unlocked vault.
/// </summary>
public sealed class SqliteSavedQueryRepository : ISavedQueryRepository
{
    private const string ColumnList =
        "id, name, description, connection_id, encrypted_sql, parameters, skip_approval, approved_sql_hash, " +
        "created_at, updated_at";

    private const string UpsertSql = """
        INSERT INTO saved_queries (id, name, description, connection_id, encrypted_sql, parameters, skip_approval,
            approved_sql_hash, created_at, updated_at)
        VALUES (@id, @name, @description, @connectionId, @encryptedSql, @parameters, @skipApproval,
            @approvedSqlHash, @createdAt, @updatedAt)
        ON CONFLICT(id) DO UPDATE SET
            name = excluded.name,
            description = excluded.description,
            connection_id = excluded.connection_id,
            encrypted_sql = excluded.encrypted_sql,
            parameters = excluded.parameters,
            skip_approval = excluded.skip_approval,
            approved_sql_hash = excluded.approved_sql_hash,
            created_at = excluded.created_at,
            updated_at = excluded.updated_at
        """;

    private readonly DoormanDatabase _database;
    private readonly IVault _vault;

    /// <summary>Creates a repository over an initialized database.</summary>
    public SqliteSavedQueryRepository(DoormanDatabase database, IVault vault)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(vault);
        _database = database;
        _vault = vault;
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    /// <remarks>Rows whose SQL cannot be decrypted (key of a vault that was erased) are skipped.</remarks>
    public IReadOnlyList<SavedQuery> List()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {ColumnList} FROM saved_queries ORDER BY name COLLATE NOCASE";
        return ReadAll(command);
    }

    /// <inheritdoc />
    public SavedQuery? Get(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {ColumnList} FROM saved_queries WHERE name = @name COLLATE NOCASE";
        command.WithParameter("@name", name);
        return ReadAll(command).FirstOrDefault();
    }

    /// <inheritdoc />
    public void Save(SavedQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);

        var encryptedSql = _vault.Encrypt(query.Sql);
        using (var connection = _database.OpenConnection())
        {
            Upsert(connection, null, query, encryptedSql);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raises <see cref="Changed"/> after a bulk change made outside the repository (backup restore).</summary>
    internal void NotifyChanged() => Changed?.Invoke(this, EventArgs.Empty);

    /// <summary>Insert or update on the given connection, inside <paramref name="transaction"/> when one is given.</summary>
    internal static void Upsert(SqliteConnection connection, SqliteTransaction? transaction, SavedQuery query, byte[] encryptedSql)
    {
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = UpsertSql;
            command
                .WithParameter("@id", SqliteValues.FormatGuid(query.Id))
                .WithParameter("@name", query.Name)
                .WithParameter("@description", query.Description)
                .WithParameter("@connectionId", SqliteValues.FormatGuid(query.ConnectionId))
                .WithParameter("@encryptedSql", encryptedSql)
                .WithParameter("@parameters", StorageJson.SerializeSavedQueryParameters(query.Parameters))
                .WithParameter("@skipApproval", SqliteValues.FormatBool(query.SkipApproval))
                .WithParameter("@approvedSqlHash", query.ApprovedSqlHash)
                .WithParameter("@createdAt", SqliteValues.FormatTimestamp(query.CreatedAt))
                .WithParameter("@updatedAt", SqliteValues.FormatTimestamp(query.UpdatedAt));

            try
            {
                command.ExecuteNonQuery();
            }
            catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == SqliteValues.UniqueConstraintErrorCode)
            {
                // The only UNIQUE column is name: the id conflict is handled by the upsert.
                throw new InvalidOperationException("A saved query with this name already exists.", ex);
            }
        }
    }

    /// <inheritdoc />
    public void Delete(Guid id)
    {
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DELETE FROM saved_queries WHERE id = @id";
            command.WithParameter("@id", SqliteValues.FormatGuid(id));
            command.ExecuteNonQuery();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private List<SavedQuery> ReadAll(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var queries = new List<SavedQuery>();
        while (reader.Read())
        {
            string sql;
            try
            {
                sql = _vault.Decrypt(reader.GetFieldValue<byte[]>(4));
            }
            catch (CryptographicException)
            {
                continue;
            }

            queries.Add(new SavedQuery
            {
                Id = SqliteValues.ParseGuid(reader.GetString(0)),
                Name = reader.GetString(1),
                Description = reader.GetString(2),
                ConnectionId = SqliteValues.ParseGuid(reader.GetString(3)),
                Sql = sql,
                Parameters = StorageJson.DeserializeSavedQueryParameters(reader.GetString(5)),
                SkipApproval = reader.GetInt64(6) != 0,
                ApprovedSqlHash = reader.GetBytesOrNull(7),
                CreatedAt = SqliteValues.ParseTimestamp(reader.GetString(8)),
                UpdatedAt = SqliteValues.ParseTimestamp(reader.GetString(9)),
            });
        }

        return queries;
    }
}
