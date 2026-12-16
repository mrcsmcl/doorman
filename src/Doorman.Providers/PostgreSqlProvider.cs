using System.Data.Common;
using Doorman.Core;
using Npgsql;

namespace Doorman.Providers;

/// <summary>
/// PostgreSQL provider on Npgsql. Opens one connection per call (from Npgsql's pool, which resets the session when a
/// connection is returned). Never logs SQL, passwords, connection strings or row values.
/// </summary>
/// <remarks>
/// <para>
/// Npgsql's SQL rewriting is turned off for the process: the text the analyzer approved is sent as it is, one
/// statement per command, and the server refuses a command that holds more than one statement. Parameters are
/// therefore positional ($1, $2...); saved-query @name placeholders are converted by <see cref="DbCommands"/>.
/// </para>
/// <para>
/// Every connection runs with standard_conforming_strings on, the rule the analyzer reads strings with ('\' is an
/// ordinary character outside E'' strings).
/// </para>
/// </remarks>
public sealed partial class PostgreSqlProvider : IDatabaseProvider
{
    private const int ConnectTimeoutSeconds = 15;

    private const string StandardStringsStatement = "SET standard_conforming_strings = on";

    private static readonly ExecutionDialect Dialect = new(
        ReadOnlyStatement: "SET TRANSACTION READ ONLY",
        ReadCell: PostgreSqlValues.ReadCell,
        ProcedureResultSets: true,
        CancelTruncatedReads: false,
        Sampler: PostgreSqlWriteSampler.Instance);

    /// <summary>Options with their own field: the address (DataSource is "host[:port]") and the credentials.</summary>
    internal static readonly HashSet<string> OwnFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Port",
    };

    /// <summary>
    /// Options that would keep secrets outside the vault (password file, key password) or keep session state
    /// between requests (a pooled connection that is not reset).
    /// </summary>
    internal static readonly HashSet<string> NotAllowed = new(StringComparer.OrdinalIgnoreCase)
    {
        "Passfile", "SSL Password", "No Reset On Close",
    };

    static PostgreSqlProvider()
    {
        // Read once by NpgsqlCommand's static constructor: set before any command is created.
        AppContext.SetSwitch("Npgsql.EnableSqlRewriting", false);
    }

    /// <inheritdoc />
    public DatabaseKind Kind => DatabaseKind.PostgreSql;

    /// <summary>
    /// Builds the connection string with the builder. DataSource is "host", "host:port", "[ipv6]:port" or a
    /// comma-separated list of them; SSL and the rest go in ExtraOptions ("SSL Mode=Require").
    /// </summary>
    public string BuildConnectionString(ConnectionProfile profile, string? password)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = profile.DataSource,
            ApplicationName = "Doorman",
            Timeout = ConnectTimeoutSeconds,

            // Arrays of value types holding NULL come back as int?[] instead of failing the read.
            ArrayNullabilityMode = ArrayNullabilityMode.PerInstance,
        };

        if (!string.IsNullOrWhiteSpace(profile.Database))
        {
            builder.Database = profile.Database;
        }

        if (!string.IsNullOrEmpty(profile.Username))
        {
            builder.Username = profile.Username;
        }

        if (password is not null)
        {
            builder.Password = password;
        }

        ConnectionOptions.Apply(builder, profile.ExtraOptions, OwnFields, NotAllowed);
        return builder.ConnectionString;
    }

    /// <inheritdoc />
    public async Task<string> TestConnectionAsync(
        ConnectionProfile profile, string? password, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(profile, password, cancellationToken);
        return connection.ServerVersion;
    }

    /// <inheritdoc />
    public async Task<ExecutionResult> ExecuteAsync(
        ConnectionProfile profile, string? password, ExecutionRequest request, CancellationToken cancellationToken)
    {
        ExecutionRunner.Validate(request);
        await using var connection = await OpenAsync(profile, password, cancellationToken);
        return await ExecutionRunner.RunAsync(connection, request, Dialect, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ExecutionResult> ExecuteWithConfirmationAsync(
        ConnectionProfile profile, string? password, ExecutionRequest request,
        Func<ExecutionResult, CancellationToken, Task<bool>> confirm, CancellationToken cancellationToken)
    {
        ExecutionRunner.ValidateWriteOnly(request);
        ArgumentNullException.ThrowIfNull(confirm);
        await using var connection = await OpenAsync(profile, password, cancellationToken);
        return await ExecutionRunner.RunWithConfirmationAsync(connection, request, Dialect, confirm, cancellationToken);
    }

    /// <summary>
    /// Opens a connection and turns standard_conforming_strings on. The SET is always sent: a pooled connection is
    /// reset (DISCARD ALL) only together with its next command, so the value Npgsql last saw may be stale.
    /// </summary>
    private async Task<NpgsqlConnection> OpenAsync(
        ConnectionProfile profile, string? password, CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(BuildConnectionString(profile, password));
        try
        {
            await connection.OpenAsync(cancellationToken);
            await ExecuteSetupAsync(connection, null, StandardStringsStatement, ConnectTimeoutSeconds, cancellationToken);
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
