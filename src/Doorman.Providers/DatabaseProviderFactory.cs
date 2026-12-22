using Doorman.Core;

namespace Doorman.Providers;

/// <summary>Returns the provider for each database kind.</summary>
public sealed class DatabaseProviderFactory : IDatabaseProviderFactory
{
    private readonly IDatabaseProvider _oracle;
    private readonly IDatabaseProvider _sqlServer;
    private readonly IDatabaseProvider _postgreSql;
    private readonly IDatabaseProvider _mySql;

    /// <summary>Creates the factory with the built-in Oracle, SQL Server, PostgreSQL and MySQL providers.</summary>
    public DatabaseProviderFactory()
        : this(new OracleProvider(), new SqlServerProvider(), new PostgreSqlProvider(), new MySqlProvider())
    {
    }

    /// <summary>Creates the factory with the given providers (one per kind).</summary>
    /// <exception cref="ArgumentException">A provider is missing or reports the wrong kind.</exception>
    public DatabaseProviderFactory(
        IDatabaseProvider oracle, IDatabaseProvider sqlServer, IDatabaseProvider postgreSql, IDatabaseProvider mySql)
    {
        ArgumentNullException.ThrowIfNull(oracle);
        ArgumentNullException.ThrowIfNull(sqlServer);
        ArgumentNullException.ThrowIfNull(postgreSql);
        ArgumentNullException.ThrowIfNull(mySql);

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

        if (mySql.Kind != DatabaseKind.MySql)
        {
            throw new ArgumentException("The MySQL provider must report DatabaseKind.MySql.", nameof(mySql));
        }

        _oracle = oracle;
        _sqlServer = sqlServer;
        _postgreSql = postgreSql;
        _mySql = mySql;
    }

    /// <inheritdoc />
    public IReadOnlyCollection<DatabaseKind> SupportedKinds { get; } =
        [DatabaseKind.Oracle, DatabaseKind.SqlServer, DatabaseKind.PostgreSql, DatabaseKind.MySql];

    /// <inheritdoc />
    public IDatabaseProvider Get(DatabaseKind kind) => kind switch
    {
        DatabaseKind.Oracle => _oracle,
        DatabaseKind.SqlServer => _sqlServer,
        DatabaseKind.PostgreSql => _postgreSql,
        DatabaseKind.MySql => _mySql,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported database kind."),
    };
}
