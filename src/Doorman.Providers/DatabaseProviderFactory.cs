using Doorman.Core;

namespace Doorman.Providers;

/// <summary>Returns the provider for each database kind.</summary>
public sealed class DatabaseProviderFactory : IDatabaseProviderFactory
{
    private readonly IDatabaseProvider _oracle;
    private readonly IDatabaseProvider _sqlServer;

    /// <summary>Creates the factory with the built-in Oracle and SQL Server providers.</summary>
    public DatabaseProviderFactory()
        : this(new OracleProvider(), new SqlServerProvider())
    {
    }

    /// <summary>Creates the factory with the given providers (one per kind).</summary>
    /// <exception cref="ArgumentException">A provider is missing or reports the wrong kind.</exception>
    public DatabaseProviderFactory(IDatabaseProvider oracle, IDatabaseProvider sqlServer)
    {
        ArgumentNullException.ThrowIfNull(oracle);
        ArgumentNullException.ThrowIfNull(sqlServer);

        if (oracle.Kind != DatabaseKind.Oracle)
        {
            throw new ArgumentException("The Oracle provider must report DatabaseKind.Oracle.", nameof(oracle));
        }

        if (sqlServer.Kind != DatabaseKind.SqlServer)
        {
            throw new ArgumentException("The SQL Server provider must report DatabaseKind.SqlServer.", nameof(sqlServer));
        }

        _oracle = oracle;
        _sqlServer = sqlServer;
    }

    /// <inheritdoc />
    public IReadOnlyCollection<DatabaseKind> SupportedKinds { get; } = [DatabaseKind.Oracle, DatabaseKind.SqlServer];

    /// <inheritdoc />
    public IDatabaseProvider Get(DatabaseKind kind) => kind switch
    {
        DatabaseKind.Oracle => _oracle,
        DatabaseKind.SqlServer => _sqlServer,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported database kind."),
    };
}
