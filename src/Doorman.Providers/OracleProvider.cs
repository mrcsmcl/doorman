using System.Data.Common;
using Doorman.Core;
using Oracle.ManagedDataAccess.Client;

namespace Doorman.Providers;

/// <summary>
/// Oracle provider on Oracle.ManagedDataAccess. Opens one new connection per call. Never logs SQL,
/// passwords, connection strings or row values.
/// </summary>
public sealed partial class OracleProvider : IDatabaseProvider
{
    private const int ConnectionTimeoutSeconds = 15;

    private static readonly ExecutionDialect Dialect = new(
        ReadOnlyStatement: "SET TRANSACTION READ ONLY",
        ReadCell: OracleValues.ReadCell,
        ProcedureResultSets: false);

    /// <inheritdoc />
    public DatabaseKind Kind => DatabaseKind.Oracle;

    /// <summary>
    /// Builds the connection string with the builder, so the password and the TNS descriptor are escaped correctly.
    /// </summary>
    public string BuildConnectionString(ConnectionProfile profile, string? password)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var builder = new OracleConnectionStringBuilder
        {
            DataSource = profile.DataSource,
            ConnectionTimeout = ConnectionTimeoutSeconds,
            Pooling = true,
        };

        // A bare TNS alias needs the folder of the tnsnames.ora that defines it (the managed driver does not
        // read the installed Oracle Client configuration).
        if (TnsLocator.IsAlias(profile.DataSource) && TnsLocator.FindFolder(profile.DataSource.Trim()) is { } tnsFolder)
        {
            builder["Tns_Admin"] = tnsFolder;
        }

        if (!string.IsNullOrEmpty(profile.Username))
        {
            builder.UserID = profile.Username;
        }

        if (password is not null)
        {
            builder.Password = password;
        }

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
    public Task<QueryResult> ExplainAsync(
        ConnectionProfile profile, string? password, SqlStatement statement, int timeoutSeconds,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("Execution plans arrive in a later version.");

    /// <inheritdoc />
    public Task<ExecutionResult> ExecuteWithConfirmationAsync(
        ConnectionProfile profile, string? password, ExecutionRequest request,
        Func<ExecutionResult, CancellationToken, Task<bool>> confirm, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Write previews arrive in a later version.");

    private async Task<OracleConnection> OpenAsync(
        ConnectionProfile profile, string? password, CancellationToken cancellationToken)
    {
        var connection = new OracleConnection(BuildConnectionString(profile, password));
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
