using System.Data.Common;
using Doorman.Core;
using Microsoft.Data.SqlClient;

namespace Doorman.Providers;

/// <summary>
/// SQL Server provider on Microsoft.Data.SqlClient. Opens one new connection per call. Never logs SQL,
/// passwords, connection strings or row values.
/// </summary>
public sealed partial class SqlServerProvider : IDatabaseProvider
{
    private const int ConnectTimeoutSeconds = 15;

    private static readonly ExecutionDialect Dialect = new(
        ReadOnlyStatement: null,
        ReadCell: ResultReader.ReadDefaultCell,
        ProcedureResultSets: true,
        Sampler: SqlServerWriteSampler.Instance);

    /// <inheritdoc />
    public DatabaseKind Kind => DatabaseKind.SqlServer;

    /// <summary>
    /// Builds the connection string with the builder. Internal servers use self-signed certificates,
    /// so the certificate is trusted and encryption is optional.
    /// </summary>
    public string BuildConnectionString(ConnectionProfile profile, string? password)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var builder = new SqlConnectionStringBuilder
        {
            DataSource = profile.DataSource,
            ApplicationName = "Doorman",
            ConnectTimeout = ConnectTimeoutSeconds,
            Encrypt = SqlConnectionEncryptOption.Optional,
            TrustServerCertificate = true,
        };

        if (!string.IsNullOrWhiteSpace(profile.Database))
        {
            builder.InitialCatalog = profile.Database;
        }

        if (profile.UseWindowsAuthentication)
        {
            builder.IntegratedSecurity = true;
        }
        else
        {
            if (!string.IsNullOrEmpty(profile.Username))
            {
                builder.UserID = profile.Username;
            }

            if (password is not null)
            {
                builder.Password = password;
            }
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

    private async Task<SqlConnection> OpenAsync(
        ConnectionProfile profile, string? password, CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(BuildConnectionString(profile, password));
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
