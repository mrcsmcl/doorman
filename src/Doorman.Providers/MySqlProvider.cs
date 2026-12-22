using System.Data.Common;
using System.Globalization;
using Doorman.Core;
using MySqlConnector;

namespace Doorman.Providers;

/// <summary>
/// MySQL and MariaDB provider on MySqlConnector. Opens one connection per call (from the driver's pool, which resets the
/// session when a connection is reused). Never logs SQL, passwords, connection strings or row values.
/// </summary>
/// <remarks>
/// <para>
/// Every connection sets its sql_mode right after opening: no ANSI_QUOTES, NO_BACKSLASH_ESCAPES or IGNORE_SPACE, the
/// rules the analyzer reads strings, names and function calls with, whatever the server's default is.
/// </para>
/// <para>Statements go to the server as <see cref="MySqlStatements"/> describes: one at a time, values never in the text.</para>
/// </remarks>
public sealed partial class MySqlProvider : IDatabaseProvider
{
    private const int ConnectTimeoutSeconds = 15;

    /// <summary>
    /// What the analyzer assumes about the session, plus strict writes. The other checks of the MySQL default mode
    /// (ONLY_FULL_GROUP_BY, NO_ZERO_DATE...) are not turned on.
    /// </summary>
    internal const string SessionStatement = "SET SESSION sql_mode = 'STRICT_TRANS_TABLES,NO_ENGINE_SUBSTITUTION'";

    /// <summary>
    /// START TRANSACTION READ ONLY ends the (still empty) transaction the driver has just opened; the driver's rollback
    /// then ends this one. It does not stop DDL by itself: see <see cref="ReadOnlySessionStatement"/>.
    /// </summary>
    internal const string ReadOnlyStatement = "START TRANSACTION READ ONLY";

    /// <summary>
    /// Run on every connection opened to read. DDL commits the open transaction before the server checks whether it is
    /// read-only, and what follows takes the mode of the session: with this one it is refused too. The driver resets the
    /// session before the connection is reused, so a later write does not inherit it.
    /// </summary>
    internal const string ReadOnlySessionStatement = "SET SESSION TRANSACTION READ ONLY";

    private static readonly ExecutionDialect Dialect = new(
        ReadOnlyStatement: ReadOnlyStatement,
        ReadCell: MySqlValues.ReadCell,
        ProcedureResultSets: true);

    /// <summary>Options with their own field: the address (DataSource is "host[:port]") and the credentials.</summary>
    internal static readonly HashSet<string> OwnFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "Server", "Port",
    };

    /// <summary>
    /// Options fixed by the provider (what the analyzer and the statement rules rely on), options that would keep session
    /// state between requests, and secrets outside the vault.
    /// </summary>
    internal static readonly HashSet<string> NotAllowed = new(StringComparer.OrdinalIgnoreCase)
    {
        "Allow Load Local Infile", "Allow User Variables", "Allow Zero DateTime", "Certificate Password", "Connection Reset",
        "Convert Zero DateTime", "Defer Connection Reset", "GUID Format", "Ignore Prepare", "No Backslash Escapes", "Old Guids",
        "Persist Security Info", "Treat Tiny As Boolean", "Use Affected Rows",
    };

    /// <inheritdoc />
    public DatabaseKind Kind => DatabaseKind.MySql;

    /// <summary>
    /// Builds the connection string with the builder. DataSource is "host", "host:port", "[ipv6]:port" or a comma-separated
    /// list with one port; SSL and the rest go in ExtraOptions ("SSL Mode=Required").
    /// </summary>
    public string BuildConnectionString(ConnectionProfile profile, string? password)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var (server, port) = SplitAddress(profile.DataSource);
        var builder = new MySqlConnectionStringBuilder { Server = server, ConnectionTimeout = ConnectTimeoutSeconds };
        if (port is { } value)
        {
            builder.Port = value;
        }

        if (!string.IsNullOrWhiteSpace(profile.Database))
        {
            builder.Database = profile.Database;
        }

        if (!string.IsNullOrEmpty(profile.Username))
        {
            builder.UserID = profile.Username;
        }

        if (password is not null)
        {
            builder.Password = password;
        }

        builder.ApplicationName = "Doorman";
        ConnectionOptions.Apply(builder, profile.ExtraOptions, OwnFields, NotAllowed);

        builder.AllowLoadLocalInfile = false;
        builder.NoBackslashEscapes = false;
        builder.IgnorePrepare = false;
        builder.ConnectionReset = true;

        // The count must be of the rows the statement reached, not only of those whose values changed.
        builder.UseAffectedRows = false;

        // Only so that DDL can name an account (DEFINER = `user`@`host`): MySqlStatements refuses a @name without a value.
        builder.AllowUserVariables = true;

        // Values as the column's type: TINYINT(1) is a number, CHAR(36) a text, '0000-00-00' does not fail the read.
        builder.TreatTinyAsBoolean = false;
        builder.GuidFormat = MySqlGuidFormat.None;
        builder.AllowZeroDateTime = true;
        return builder.ConnectionString;
    }

    /// <summary>"host[:port][,host[:port]...]" → the driver's server list and its single port (null: the default).</summary>
    internal static (string Server, uint? Port) SplitAddress(string dataSource)
    {
        var servers = new List<string>();
        var ports = new HashSet<uint?>();
        foreach (var item in dataSource.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var close = item.StartsWith('[') ? item.IndexOf(']') : -1;
            var colon = item.LastIndexOf(':');
            var host = item;
            uint? port = null;
            if (colon > close && (close >= 0 || item.IndexOf(':') == colon))
            {
                if (!uint.TryParse(item.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                    || number is 0 or > 65535)
                {
                    throw new InvalidOperationException("The port of the server address is not valid.");
                }

                host = item[..colon];
                port = number;
            }

            servers.Add(close > 0 && host.EndsWith(']') ? host[1..^1] : host);
            ports.Add(port);
        }

        if (ports.Count > 1)
        {
            throw new InvalidOperationException("Every server of the list must use the same port.");
        }

        return (string.Join(',', servers), ports.SingleOrDefault());
    }

    /// <inheritdoc />
    public async Task<string> TestConnectionAsync(
        ConnectionProfile profile, string? password, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(profile, password, readOnly: true, cancellationToken);
        return connection.ServerVersion;
    }

    /// <inheritdoc />
    public async Task<ExecutionResult> ExecuteAsync(
        ConnectionProfile profile, string? password, ExecutionRequest request, CancellationToken cancellationToken)
    {
        ExecutionRunner.Validate(request);
        await using var connection = await OpenAsync(profile, password, request.ReadOnly, cancellationToken);
        await RequireTransactionalTargetsAsync(connection, null, request, cancellationToken);
        return await ExecutionRunner.RunAsync(connection, request, Dialect, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ExecutionResult> ExecuteWithConfirmationAsync(
        ConnectionProfile profile, string? password, ExecutionRequest request,
        Func<ExecutionResult, CancellationToken, Task<bool>> confirm, CancellationToken cancellationToken)
    {
        ExecutionRunner.ValidateWriteOnly(request);
        ArgumentNullException.ThrowIfNull(confirm);
        await using var connection = await OpenAsync(profile, password, readOnly: false, cancellationToken);
        await RequireTransactionalTargetsAsync(connection, null, request, cancellationToken);
        return await ExecutionRunner.RunWithConfirmationAsync(connection, request, Dialect, confirm, cancellationToken);
    }

    /// <summary>
    /// The affected-rows limit and the write preview undo a write by rolling it back, which does nothing on a table whose
    /// engine has no transactions (MyISAM, MEMORY, Aria...): such a write is refused before it runs. A view does not tell
    /// the engine of its tables, so a write through one is not checked.
    /// </summary>
    private static async Task RequireTransactionalTargetsAsync(
        DbConnection connection, DbTransaction? transaction, ExecutionRequest request, CancellationToken cancellationToken)
    {
        if (request.ReadOnly)
        {
            return;
        }

        var names = request.Statements
            .Where(statement => ExecutionRunner.CountsAsAffected(statement.Kind))
            .SelectMany(statement => statement.Kind == StatementKind.Insert
                ? statement.ReferencedObjects.Take(1)
                : statement.ReferencedObjects)
            .Distinct(StringComparer.Ordinal);
        foreach (var name in names)
        {
            TableName table;
            try
            {
                table = TableNameParser.Parse(name, DatabaseKind.MySql);
            }
            catch (ArgumentException)
            {
                throw new MySqlRefusalException($"Could not check the table {name} before writing to it.");
            }

            var engines = await MetadataQuery.ListAsync(
                connection,
                """
                SELECT t.ENGINE
                FROM information_schema.TABLES t
                JOIN information_schema.ENGINES e ON e.ENGINE = t.ENGINE
                WHERE t.TABLE_SCHEMA = COALESCE(@schema, DATABASE()) AND t.TABLE_NAME = @name AND e.TRANSACTIONS <> 'YES'
                """,
                [("@schema", table.Schema), ("@name", table.Name)],
                r => r.GetString(0),
                cancellationToken,
                PrepareCommand,
                transaction);
            if (engines.Count > 0)
            {
                throw new MySqlRefusalException(
                    $"The table {name} uses the {engines[0]} engine, which has no transactions: the change could not be undone, so it was not run.");
            }
        }
    }

    /// <summary>Metadata queries are prepared too, so their values travel apart from the text.</summary>
    private static void PrepareCommand(DbCommand command) => command.Prepare();

    private async Task<MySqlConnection> OpenAsync(
        ConnectionProfile profile, string? password, bool readOnly, CancellationToken cancellationToken)
    {
        var connection = new MySqlConnection(BuildConnectionString(profile, password));
        try
        {
            await connection.OpenAsync(cancellationToken);
            await ExecuteSetupAsync(connection, null, SessionStatement, ConnectTimeoutSeconds, cancellationToken);
            if (readOnly)
            {
                await ExecuteSetupAsync(connection, null, ReadOnlySessionStatement, ConnectTimeoutSeconds, cancellationToken);
            }

            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task ExecuteSetupAsync(
        DbConnection connection, DbTransaction? transaction, string text, int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        using DbCommand command = DbCommands.Create(connection, text, timeoutSeconds, transaction);
        using var registration = DbCommands.CancelOnCancellation(command, cancellationToken);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
