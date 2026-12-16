using Doorman.Core;

namespace Doorman.Providers;

/// <summary>Returns the provider for each database kind.</summary>
public sealed class DatabaseProviderFactory : IDatabaseProviderFactory
{
    private readonly IDatabaseProvider _oracle;
    private readonly IDatabaseProvider _sqlServer;
    private readonly IDatabaseProvider _postgreSql;

    /// <summary>Creates the factory with the built-in Oracle, SQL Server and PostgreSQL providers.</summary>
    public DatabaseProviderFactory()
        : this(new OracleProvider(), new SqlServerProvider(), new PostgreSqlProvider())
    {
    }

    /// <summary>Creates the factory with the given providers (one per kind).</summary>
    /// <exception cref="ArgumentException">A provider is missing or reports the wrong kind.</exception>
    public DatabaseProviderFactory(IDatabaseProvider oracle, IDatabaseProvider sqlServer, IDatabaseProvider postgreSql)
    {
        ArgumentNullException.ThrowIfNull(oracle);
        ArgumentNullException.ThrowIfNull(sqlServer);
        ArgumentNullException.ThrowIfNull(postgreSql);

        if (oracle.Kind != DatabaseKind.Oracle)
        {
            throw new ArgumentException("The Oracle provider must report DatabaseKind.Oracle.", nameof(oracle));
        }

        if (sqlServer.Kind != DatabaseKind.SqlServer)
        {
            throw new ArgumentException("The SQL Server provider must report DatabaseKind.SqlServer.", nameof(sqlServer));
        }

        if (postgreSql.Kind != DatabaseKind.PostgreSql)
        {
            throw new ArgumentException("The PostgreSQL provider must report DatabaseKind.PostgreSql.", nameof(postgreSql));
        }

        _oracle = oracle;
        _sqlServer = sqlServer;
        _postgreSql = postgreSql;
    }

    /// <inheritdoc />
    public IReadOnlyCollection<DatabaseKind> SupportedKinds { get; } =
        [DatabaseKind.Oracle, DatabaseKind.SqlServer, DatabaseKind.PostgreSql];

    /// <inheritdoc />
    public IDatabaseProvider Get(DatabaseKind kind) => kind switch
    {
        DatabaseKind.Oracle => _oracle,
        DatabaseKind.SqlServer => _sqlServer,
        DatabaseKind.PostgreSql => _postgreSql,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported database kind."),
    };
}
