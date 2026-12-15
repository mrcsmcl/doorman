using System.Data.Common;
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

    /// <summary>Adds a named parameter. Names are given with their engine prefix ("owner" for Oracle, "@owner" for SQL Server).</summary>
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
        if (parameters.Count == 0)
        {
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
