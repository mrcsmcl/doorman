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
        ProcedureResultSets: false,
        Sampler: OracleWriteSampler.Instance);

    /// <inheritdoc />
    public DatabaseKind Kind => DatabaseKind.Oracle;

    /// <summary>
    /// Builds the connection string with the builder, so the password and the TNS descriptor are escaped correctly.
    /// </summary>
    public string BuildConnectionString(ConnectionProfile profile, string? password) =>
        BuildConnectionString(profile, password, alias => TnsLocator.FindFolder(alias));

    /// <summary>
    /// Folder of the tnsnames.ora that defines the alias, or null when the data source is not a bare alias or
    /// no searched folder defines it. The editor uses it to validate wallet connections.
    /// </summary>
    public static string? FindTnsFolder(string? dataSource) =>
        TnsLocator.IsAlias(dataSource) ? TnsLocator.FindFolder(dataSource!.Trim()) : null;

    internal static string BuildConnectionString(
        ConnectionProfile profile, string? password, Func<string, string?> findTnsFolder)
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
        var tnsFolder = TnsLocator.IsAlias(profile.DataSource) ? findTnsFolder(profile.DataSource.Trim()) : null;
        if (tnsFolder is not null)
        {
            builder["Tns_Admin"] = tnsFolder;
        }

        if (profile.UseWallet)
        {
            // External authentication: the credential comes from the wallet named by WALLET_LOCATION in the
            // sqlnet.ora of the Tns_Admin folder. No user name and no password are ever sent from here.
            if (tnsFolder is null)
            {
                throw new InvalidOperationException(
                    "A wallet connection needs a TNS alias that is defined in a tnsnames.ora the driver can find.");
            }

            builder.UserID = "/";
            ConnectionOptions.Apply(builder, profile.ExtraOptions);
            return builder.ConnectionString;
        }

        if (!string.IsNullOrEmpty(profile.Username))
        {
            builder.UserID = profile.Username;
        }

        if (password is not null)
        {
            builder.Password = password;
        }

        ConnectionOptions.Apply(builder, profile.ExtraOptions);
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
