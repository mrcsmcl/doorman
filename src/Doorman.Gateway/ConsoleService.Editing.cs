namespace Doorman.Gateway;

using System.Data.Common;
using System.Globalization;
using Doorman.Core;
using Microsoft.Extensions.Logging;

/// <summary>
/// Editing in the grid (phase 4.2). <see cref="PrepareEditAsync"/> describes the table a single-table result reads (as the
/// main user) and says which columns the grid may edit; <see cref="SaveEditsAsync"/> runs the statements built by
/// <see cref="ConsoleEditSql.Build"/> in one transaction, as the write user when the connection has one, after the production
/// confirmation, and commits only when every statement affected exactly one row.
/// </summary>
public sealed partial class ConsoleService
{
    /// <summary>Most catalog rows read for the identity and computed flags of one table.</summary>
    private const int MaxFlagRows = 5_000;

    /// <summary>
    /// The edit plan of <paramref name="result"/>, read from <paramref name="source"/> (a plain SELECT of one table, as the
    /// analyzer judged it). Describes the table and reads its identity and computed flags; not recorded in the history (it
    /// reads only the catalog). A refusal says why the grid stays read-only. Never throws, except for a token cancelled
    /// before any work started.
    /// </summary>
    public async Task<ConsoleEditPlan> PrepareEditAsync(
        Guid connectionId, ConsoleEditSource source, QueryResult result, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(result);
        cancellationToken.ThrowIfCancellationRequested();

        if (_vault.State != VaultState.Unlocked)
        {
            return ConsoleEditPlan.Refused(connectionId, default, ConsoleEditRefusal.VaultLocked);
        }

        if (_connections.GetById(connectionId) is not { } profile)
        {
            return ConsoleEditPlan.Refused(connectionId, default, ConsoleEditRefusal.UnknownConnection);
        }

        if (profile.Kind is not (DatabaseKind.Oracle or DatabaseKind.SqlServer or DatabaseKind.PostgreSql or DatabaseKind.MySql))
        {
            return ConsoleEditPlan.Refused(connectionId, profile.Kind, ConsoleEditRefusal.UnsupportedEngine);
        }

        try
        {
            if (StructureChangedIn(connectionId))
            {
                return ConsoleEditPlan.Refused(connectionId, profile.Kind, ConsoleEditRefusal.StructureChanged);
            }

            var timeoutSeconds = CatalogTimeout(connectionId, Math.Max(1, _settings.Load().ConsoleTimeoutSeconds));
            var reads = ConnectionCredentials.ForReads(profile);
            var (described, failure, _) = await RunAsync(
                profile,
                reads,
                timeoutSeconds,
                async (provider, target, password, token) =>
                    new Described(await provider.DescribeTableAsync(target, password, source.Table, token).ConfigureAwait(false)),
                cancellationToken).ConfigureAwait(false);
            if (failure is not null || described is null)
            {
                return ConsoleEditPlan.Refused(connectionId, profile.Kind, ConsoleEditRefusal.MetadataFailed);
            }

            if (described.Table is not { } table)
            {
                return ConsoleEditPlan.Refused(connectionId, profile.Kind, ConsoleEditRefusal.TableNotFound);
            }

            var flags = await ReadFlagsAsync(profile, reads, table, timeoutSeconds, cancellationToken).ConfigureAwait(false);
            return ConsoleEditPlanner.Plan(connectionId, profile.Kind, source, table, flags, result);
        }
        catch (ArgumentException)
        {
            // A name the provider's parser does not take (three parts, stray quotes).
            return ConsoleEditPlan.Refused(connectionId, profile.Kind, ConsoleEditRefusal.TableNotFound);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return ConsoleEditPlan.Refused(connectionId, profile.Kind, ConsoleEditRefusal.MetadataFailed);
        }
        catch (Exception ex)
        {
            _logger.LogError("Unexpected {ExceptionType} describing a table in the Console.", ex.GetType().FullName);
            return ConsoleEditPlan.Refused(connectionId, profile.Kind, ConsoleEditRefusal.MetadataFailed);
        }
    }

    /// <summary>
    /// Saves the grid's changes: on a production connection the owner confirms first (the SQL is shown) and nothing runs
    /// otherwise; then every statement runs in one transaction as the write user when there is one, and the transaction
    /// commits only when each statement affected exactly one row; otherwise everything is rolled back and
    /// <see cref="ConsoleSaveResult.FailedChange"/> points at the change. Recorded in the history like any Console execution:
    /// the SQL with its placeholders, never the values. Never throws, except for a token cancelled before any work started.
    /// With a manual transaction open on the connection it joins it, and in the manual mode (<paramref name="manual"/>) it opens
    /// one: the same rule of one row holds, undoing only these changes, and nothing is committed until the owner's commit.
    /// </summary>
    public async Task<ConsoleSaveResult> SaveEditsAsync(
        ConsoleEditPlan plan, ConsoleEditBatch batch, CancellationToken cancellationToken, bool manual = false)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(batch);
        cancellationToken.ThrowIfCancellationRequested();

        var trace = NewTrace(ExecuteTool);
        trace.Sql = batch.Sql;
        trace.SetStatements(new SqlAnalysis { Statements = batch.Statements });
        try
        {
            if (_vault.State != VaultState.Unlocked)
            {
                return Refuse(trace, RequestOutcome.Blocked, BlockReason.VaultLocked);
            }

            if (_connections.GetById(plan.ConnectionId) is not { } profile || profile.Kind != plan.Kind)
            {
                return Refuse(trace, RequestOutcome.Blocked, BlockReason.UnknownConnection);
            }

            trace.UseConnection(profile);
            if (!plan.CanEdit || batch.Statements.Count == 0)
            {
                return Refuse(trace, RequestOutcome.Blocked, BlockReason.StatementNotAllowed);
            }

            var (route, refusal) = RouteFor(profile, manual, readOnly: false);
            if (refusal != ConsoleTransactionNote.None)
            {
                return Refuse(trace, RequestOutcome.Blocked, BlockReason.StatementNotAllowed) with { Transaction = refusal };
            }

            if (profile.Environment == EnvironmentKind.Production)
            {
                var confirmation = new ConsoleWriteConfirmation
                {
                    ConnectionName = profile.Name,
                    Environment = profile.Environment,
                    Sql = batch.Sql,
                    Operations = batch.Statements.Select(statement => statement.Kind).Distinct().ToArray(),
                };
                if (!await _confirmer.ConfirmWriteAsync(confirmation, cancellationToken).ConfigureAwait(false))
                {
                    return Refuse(trace, RequestOutcome.Denied, BlockReason.ApprovalDenied);
                }
            }

            var timeoutSeconds = Math.Max(1, _settings.Load().ConsoleTimeoutSeconds);
            var request = new ExecutionRequest
            {
                Statements = batch.Statements,
                ReadOnly = false,
                MaxRows = 1,
                TimeoutSeconds = timeoutSeconds,
                Parameters = batch.Parameters,
                MaxAffectedRows = int.MaxValue,
            };

            int? failedStatement = null;
            int? failedRows = null;
            bool OneRowEach(ExecutionResult executed)
            {
                for (var i = 0; i < executed.Statements.Count; i++)
                {
                    if (executed.Statements[i].AffectedRows != 1)
                    {
                        failedStatement = i;
                        failedRows = executed.Statements[i].AffectedRows;
                        return false;
                    }
                }

                return executed.Statements.Count == batch.Statements.Count;
            }

            ExecutionResult? result;
            Denial? failure;
            ErrorPlace place;
            bool saved;
            var inTransaction = false;
            var note = ConsoleTransactionNote.None;
            if (route is null)
            {
                (result, failure, place) = await RunAsync(
                    profile,
                    ConnectionCredentials.ForWrites(profile),
                    timeoutSeconds,
                    (provider, target, password, token) => provider.ExecuteWithConfirmationAsync(
                        target, password, request, (executed, _) => Task.FromResult(OneRowEach(executed)), token),
                    cancellationToken).ConfigureAwait(false);
                saved = result?.Committed == true;
            }
            else
            {
                var ran = await RunInTransactionAsync(profile, route, request, OneRowEach, cancellationToken).ConfigureAwait(false);
                (result, failure, place, note) = (ran.Run?.Result, ran.Failure, ran.Place, ran.Note);
                saved = ran.Run?.Accepted == true && note != ConsoleTransactionNote.Ended;
                inTransaction = saved || route.Joined is not null || note == ConsoleTransactionNote.Ended;
            }

            if (failure is not null || result is null)
            {
                var denial = failure ?? new Denial(RequestOutcome.Failed, BlockReason.DatabaseError, GatewayMessages.Unexpected);
                trace.Complete(denial.Outcome, denial.Reason, denial.Detail, denial.DatabaseMessage);
                return new ConsoleSaveResult
                {
                    Outcome = denial.Outcome,
                    Reason = denial.Reason,
                    Detail = denial.DatabaseMessage ?? denial.Detail,
                    FailedChange = place.Statement is { } index && index >= 0 && index < batch.Changes.Count ? batch.Changes[index] : null,
                    InTransaction = inTransaction,
                    Transaction = note,
                };
            }

            if (note == ConsoleTransactionNote.Ended)
            {
                trace.Complete(RequestOutcome.Failed, BlockReason.DatabaseError, "The transaction ended.");
                return new ConsoleSaveResult { Outcome = RequestOutcome.Failed, Reason = BlockReason.DatabaseError, InTransaction = true, Transaction = note };
            }

            if (!saved)
            {
                // Rolled back: a statement found no row (changed or deleted by someone else) or more than one.
                var index = failedStatement ?? 0;
                trace.Complete(
                    RequestOutcome.Failed,
                    BlockReason.DatabaseError,
                    string.Create(CultureInfo.InvariantCulture, $"Statement {index + 1} affected {failedRows?.ToString(CultureInfo.InvariantCulture) ?? "no"} rows instead of 1; the changes were rolled back."));
                return new ConsoleSaveResult
                {
                    Outcome = RequestOutcome.Failed,
                    Reason = BlockReason.DatabaseError,
                    FailedChange = index < batch.Changes.Count ? batch.Changes[index] : null,
                    FailedRows = failedRows,
                    InTransaction = inTransaction,
                    Transaction = note,
                };
            }

            trace.AffectedRows = result.Statements.Sum(statement => statement.AffectedRows ?? 0);
            trace.Complete(RequestOutcome.Executed);
            return new ConsoleSaveResult { Outcome = RequestOutcome.Executed, InTransaction = inTransaction, Transaction = note };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Refuse(trace, RequestOutcome.Cancelled, BlockReason.CancelledByUser);
        }
        catch (Exception ex)
        {
            _logger.LogError("Unexpected {ExceptionType} saving Console edits.", ex.GetType().FullName);
            return Refuse(trace, RequestOutcome.Failed, BlockReason.DatabaseError);
        }
    }

    /// <summary>
    /// Identity and computed columns, from the catalog of the dialect, as the main user. Empty when the catalog cannot be read
    /// (an old server, missing rights): the columns are then only judged by their types.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, ConsoleColumnFlags>> ReadFlagsAsync(
        ConnectionProfile profile, ConnectionProfile reads, TableDescription table, int timeoutSeconds, CancellationToken cancellationToken)
    {
        var empty = new Dictionary<string, ConsoleColumnFlags>(StringComparer.Ordinal);
        var (sql, parameters) = ConsoleColumnFlagsQuery.For(profile.Kind, table.Schema, table.Name);
        var request = new ExecutionRequest
        {
            Statements = [new SqlStatement { Text = sql, Kind = StatementKind.Select }],
            ReadOnly = true,
            MaxRows = MaxFlagRows,
            TimeoutSeconds = timeoutSeconds,
            Parameters = parameters,
        };

        var (result, failure, _) = await RunAsync(
            profile,
            reads,
            timeoutSeconds,
            (provider, target, password, token) => provider.ExecuteAsync(target, password, request, token),
            cancellationToken).ConfigureAwait(false);
        if (failure is not null || result?.Statements.FirstOrDefault()?.Result is not { } rows)
        {
            if (failure?.Outcome == RequestOutcome.Cancelled)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            return empty;
        }

        foreach (var row in rows.Rows)
        {
            if (row.Length >= 3 && row[0] is string name)
            {
                empty[name] = new ConsoleColumnFlags(IsTrue(row[1]), IsTrue(row[2]));
            }
        }

        return empty;
    }

    private static bool IsTrue(object? value) => value switch
    {
        bool flag => flag,
        long number => number != 0,
        decimal number => number != 0,
        string text => text.Equals("YES", StringComparison.OrdinalIgnoreCase) || text == "1" || text.Equals("true", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    /// <summary>A describe that ran: the table, or null when it does not exist.</summary>
    private sealed record Described(TableDescription? Table);

    private static ConsoleSaveResult Refuse(RequestTrace trace, RequestOutcome outcome, BlockReason reason)
    {
        trace.Complete(outcome, reason);
        return new ConsoleSaveResult { Outcome = outcome, Reason = reason };
    }
}

/// <summary>The catalog query of each dialect for the identity and computed flags of one table's columns.</summary>
internal static class ConsoleColumnFlagsQuery
{
    /// <summary>Rows of (column name, is identity, is computed), with the parameters to bind.</summary>
    public static (string Sql, IReadOnlyDictionary<string, object?> Parameters) For(DatabaseKind kind, string schema, string table) => kind switch
    {
        DatabaseKind.SqlServer => (
            "SELECT c.name, c.is_identity, c.is_computed FROM sys.columns c WHERE c.object_id = OBJECT_ID(@doorman_table)",
            new Dictionary<string, object?> { ["doorman_table"] = ConsoleEditSql.TableName(kind, schema, table) }),
        DatabaseKind.Oracle => (
            "SELECT column_name, identity_column, virtual_column FROM all_tab_cols WHERE owner = :doorman_owner AND table_name = :doorman_table",
            new Dictionary<string, object?> { ["doorman_owner"] = schema, ["doorman_table"] = table }),
        DatabaseKind.MySql => (
            "SELECT COLUMN_NAME, EXTRA LIKE '%auto_increment%', " +
            "EXTRA LIKE '%VIRTUAL%' OR EXTRA LIKE '%STORED GENERATED%' OR EXTRA LIKE '%PERSISTENT%' " +
            "FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = @doorman_schema AND TABLE_NAME = @doorman_table",
            new Dictionary<string, object?> { ["doorman_schema"] = schema, ["doorman_table"] = table }),
        _ => (
            "SELECT a.attname, a.attidentity <> '', a.attgenerated <> '' FROM pg_catalog.pg_attribute a " +
            "WHERE a.attrelid = CAST(@doorman_table AS regclass) AND a.attnum > 0 AND NOT a.attisdropped",
            new Dictionary<string, object?> { ["doorman_table"] = ConsoleEditSql.TableName(kind, schema, table) }),
    };
}
