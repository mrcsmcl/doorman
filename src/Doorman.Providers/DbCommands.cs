using System.Data.Common;
using System.Globalization;
using System.Text;
using MySqlConnector;
using Npgsql;
using Oracle.ManagedDataAccess.Client;

namespace Doorman.Providers;

/// <summary>Command helpers shared by the execution loop and the metadata queries.</summary>
internal static class DbCommands
{
    /// <summary>Creates a command with its text, timeout and transaction. Oracle commands bind parameters by name.</summary>
    public static DbCommand Create(DbConnection connection, string text, int timeoutSeconds, DbTransaction? transaction = null)
    {
        DbCommand command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = timeoutSeconds;
        command.Transaction = transaction;
        if (command is OracleCommand oracleCommand)
        {
            oracleCommand.BindByName = true;
        }

        return command;
    }

    /// <summary>
    /// Adds a named parameter. Names are given with their engine prefix ("owner" for Oracle, "@owner" for SQL Server);
    /// PostgreSQL parameters are positional ($1, $2...): give an empty name and add them in order.
    /// </summary>
    public static void AddParameter(DbCommand command, string name, object value)
    {
        DbParameter parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    /// <summary>
    /// Binds the request parameters the statement refers to, by name, as real command parameters (never text in
    /// the SQL). Parameters the statement does not mention are left out: Oracle refuses a bound parameter that is
    /// not in the statement. A null value binds SQL NULL.
    /// </summary>
    public static void BindParameters(
        DbCommand command, string statementText, IReadOnlyDictionary<string, object?> parameters)
    {
        if (command is MySqlCommand mySqlCommand)
        {
            MySqlStatements.Prepare(mySqlCommand, statementText, parameters); // even without parameters
            return;
        }

        if (parameters.Count == 0)
        {
            return;
        }

        if (command is NpgsqlCommand)
        {
            BindPostgreSqlParameters(command, statementText, parameters);
            return;
        }

        var oracle = command is OracleCommand;
        var referenced = SqlParameterScanner.FindReferenced(
            statementText, oracle ? Doorman.Core.DatabaseKind.Oracle : Doorman.Core.DatabaseKind.SqlServer);
        if (referenced.Count == 0)
        {
            return;
        }

        foreach (var (name, value) in parameters)
        {
            if (!referenced.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            DbParameter parameter = command.CreateParameter();
            parameter.ParameterName = oracle ? name : "@" + name;
            if (value is DateTime && !oracle)
            {
                parameter.DbType = System.Data.DbType.DateTime2;
            }

            parameter.Value = value ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }
    }

    /// <summary>
    /// PostgreSQL has no named parameters: each @name the statement uses (outside strings, comments and quoted
    /// identifiers) becomes $1, $2... in order of first use, and the values are bound positionally. Only the
    /// placeholders change; every other character of the analyzed text is kept.
    /// </summary>
    private static void BindPostgreSqlParameters(
        DbCommand command, string statementText, IReadOnlyDictionary<string, object?> parameters)
    {
        var lookup = new Dictionary<string, object?>(parameters, StringComparer.OrdinalIgnoreCase);
        var positions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var text = new StringBuilder(statementText.Length);
        var copied = 0;

        foreach (var (start, end, name) in SqlParameterScanner.FindPostgreSqlOccurrences(statementText))
        {
            if (!lookup.TryGetValue(name, out var value))
            {
                continue;
            }

            if (!positions.TryGetValue(name, out var position))
            {
                position = positions.Count + 1;
                positions.Add(name, position);

                DbParameter parameter = command.CreateParameter();
                parameter.Value = value ?? DBNull.Value;
                command.Parameters.Add(parameter);
            }

            text.Append(statementText, copied, start - copied).Append('$').Append(position.ToString(CultureInfo.InvariantCulture));
            copied = end;
        }

        if (positions.Count == 0)
        {
            return;
        }

        text.Append(statementText, copied, statementText.Length - copied);
        command.CommandText = text.ToString();
    }

    /// <summary>Calls <see cref="DbCommand.Cancel"/> when the token is cancelled. Dispose the result when the command ends.</summary>
    public static CancellationTokenRegistration CancelOnCancellation(DbCommand command, CancellationToken ct) =>
        ct.Register(static state => CancelQuietly((DbCommand)state!), command);

    private static void CancelQuietly(DbCommand command)
    {
        try
        {
            command.Cancel();
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            // The command already finished or its connection closed; there is nothing left to cancel.
        }
    }
}
