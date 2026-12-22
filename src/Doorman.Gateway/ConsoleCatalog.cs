namespace Doorman.Gateway;

using Doorman.Core;
using Doorman.SqlAnalysis.Completion;
using Microsoft.Extensions.Logging;

/// <summary>What happened to the names of a connection.</summary>
public enum ConsoleCatalogState
{
    /// <summary>More names are there: what was checked before may be checked again.</summary>
    Updated,

    /// <summary>Everything that is loaded ahead is loaded.</summary>
    Loaded,

    /// <summary>The names could not be read. Nothing is tried again by itself, except by <see cref="ConsoleCatalog.Reload"/>.</summary>
    Failed,
}

/// <param name="Asked">The owner asked for it (<see cref="ConsoleCatalog.Reload"/>).</param>
public sealed record ConsoleCatalogChange(Guid ConnectionId, ConsoleCatalogState State, bool Asked);

/// <summary>
/// The names of the databases the owner writes SQL for in the Console, and what is answered with them: suggestions and
/// marks. Only names and types are kept, never values, only in memory, and only while the vault is unlocked.
/// <para>
/// Loading runs in the background as the main user, read-only, each request on its own connection: never in the manual
/// transaction, whose pending DDL would make a catalog read wait (nothing is loaded while there is any). First the names of
/// the search path, then the ones of the other schemas, up to <see cref="MaxNames"/> each time; a schema named in the text
/// that did not fit is loaded alone. Columns and keys come only for the tables the text names, <see cref="BatchSize"/> at a
/// time. A failure is quiet and is not retried on its own, so that a wrong password does not lock the user out.
/// </para>
/// Thread-safe. Nothing here is recorded in the history: it reads nothing but the catalog.
/// </summary>
public sealed class ConsoleCatalog : IDisposable
{
    /// <summary>Names read at once.</summary>
    public const int MaxNames = 20_000;

    /// <summary>Tables described by one request.</summary>
    public const int BatchSize = 20;

    /// <summary>Connections kept; the least recently used one is dropped.</summary>
    public const int MaxConnections = 5;

    /// <summary>Tables described ahead of the questions, for one text.</summary>
    private const int MaxAhead = 60;

    /// <summary>Unknown tables confirmed with the database for one text; the others are not marked.</summary>
    private const int MaxConfirmed = 10;

    /// <summary>Column rows read at once: more than <see cref="BatchSize"/> tables can have.</summary>
    private const int MaxShapeRows = 30_000;

    private const int TimeoutSeconds = 15;

    /// <summary>Seconds the driver gets to give up by itself before the call is cancelled.</summary>
    private const int GraceSeconds = 5;

    /// <summary>How long a suggestion waits for columns that are not loaded; after that it answers with what there is.</summary>
    internal static readonly TimeSpan ColumnWait = TimeSpan.FromMilliseconds(1500);

    /// <summary>How long "this table does not exist" is believed, and how long until something that failed may be tried again.</summary>
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);

    private readonly IVault _vault;
    private readonly IConnectionRepository _connections;
    private readonly IDatabaseProviderFactory _providers;
    private readonly ConsoleService _console;
    private readonly TimeProvider _clock;
    private readonly ILogger<ConsoleCatalog> _logger;
    private readonly Lock _sync = new();
    private readonly Dictionary<Guid, Entry> _entries = [];
    private long _uses;
    private bool _disposed;

    public ConsoleCatalog(
        IVault vault,
        IConnectionRepository connections,
        IDatabaseProviderFactory providers,
        ConsoleService console,
        TimeProvider timeProvider,
        ILogger<ConsoleCatalog> logger)
    {
        ArgumentNullException.ThrowIfNull(vault);
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _vault = vault;
        _connections = connections;
        _providers = providers;
        _console = console;
        _clock = timeProvider;
        _logger = logger;
        _vault.StateChanged += OnVaultStateChanged;
        _console.StructureChanged += OnStructureChanged;
        _console.TransactionEnded += OnTransactionEnded;
    }

    /// <summary>Raised on any thread.</summary>
    public event EventHandler<ConsoleCatalogChange>? Changed;

    /// <summary>Starts loading the names of a connection, unless they are there or on their way. Returns at once.</summary>
    public void Prepare(Guid connectionId) => _ = Task.Run(() => Open(connectionId, retry: true));

    /// <summary>Loads everything again. What is known stays in use until the new names arrive. Returns at once.</summary>
    public void Reload(Guid connectionId) => _ = Task.Run(() => Restart(connectionId, asked: true));

    /// <summary>
    /// Suggestions for a place of the text. Answers without the database when it can; otherwise waits a little for the columns.
    /// Never throws, except for a cancelled token.
    /// </summary>
    public Task<SqlCompletionResult> CompleteAsync(
        Guid connectionId, string sql, int offset, bool automatic, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sql);
        return Task.Run(
            async () =>
            {
                if (Open(connectionId, retry: false) is not { } entry)
                {
                    return SqlCompletionResult.None;
                }

                var result = SqlCompletion.Complete(sql, offset, entry.Profile.Kind, entry.Catalog, automatic);
                var wanted = LoadSchemas(entry, sql);
                if (result.Missing.Count > 0)
                {
                    wanted = Task.WhenAll(wanted, LoadShapes(entry, result.Missing));
                }

                if (!wanted.IsCompleted)
                {
                    try
                    {
                        await wanted.WaitAsync(ColumnWait, _clock, cancellationToken).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        // The answer says it is incomplete, so the next letter asks again.
                    }

                    result = SqlCompletion.Complete(sql, offset, entry.Profile.Kind, entry.Catalog, automatic);
                }

                cancellationToken.ThrowIfCancellationRequested();
                return result with { IsIncomplete = result.IsIncomplete || entry.IsLoading };
            },
            cancellationToken);
    }

    /// <summary>
    /// What to underline in the text. Also loads ahead what the text names. A table is reported only when the names loaded
    /// say it does not exist and the database itself, asked by name, says the same. Never throws, except for a cancelled token.
    /// </summary>
    public Task<IReadOnlyList<SqlProblem>> CheckAsync(Guid connectionId, string sql, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sql);
        return Task.Run<IReadOnlyList<SqlProblem>>(
            async () =>
            {
                if (Open(connectionId, retry: false) is not { } entry)
                {
                    return [];
                }

                // With DDL pending in the transaction, the catalog seen from outside is not the one the text will run on; and in
                // a transaction of the write user, reads run as that user too, who may see other tables.
                var catalog = _console.StructureChangedIn(connectionId) || _console.RunsAsWriteUser(connectionId) ? null : entry.Catalog;
                var problems = SqlDiagnostics.Check(
                    sql, entry.Profile.Kind, catalog, skipWrites: entry.HasWriteUser);
                if (catalog is null)
                {
                    return problems;
                }

                _ = LoadSchemas(entry, sql);
                _ = LoadShapes(entry, SqlCompletion.FindUnloaded(sql, entry.Profile.Kind, catalog, MaxAhead));
                HashSet<string> missing;
                try
                {
                    missing = await ConfirmMissingAsync(entry, problems, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    missing = []; // the names started over meanwhile: no mark now, and a new check when they arrive
                }

                cancellationToken.ThrowIfCancellationRequested();
                return problems.Where(problem => problem.Kind != SqlProblemKind.UnknownTable || missing.Contains(Key(problem.Parts!))).ToArray();
            },
            cancellationToken);
    }

    public void Dispose()
    {
        _vault.StateChanged -= OnVaultStateChanged;
        _console.StructureChanged -= OnStructureChanged;
        _console.TransactionEnded -= OnTransactionEnded;
        lock (_sync)
        {
            _disposed = true;
        }

        Clear();
    }

    /// <summary>The names loaded for a connection; null when there are none.</summary>
    internal SqlCatalog? Peek(Guid connectionId)
    {
        lock (_sync)
        {
            return _entries.GetValueOrDefault(connectionId)?.Catalog;
        }
    }

    private static string Key(IReadOnlyList<string> parts) => string.Join('\0', parts);

    private void OnVaultStateChanged(object? sender, EventArgs e)
    {
        if (_vault.State != VaultState.Unlocked)
        {
            Clear();
        }
    }

    private void OnStructureChanged(object? sender, ConsoleStructureChange change)
    {
        if (change.IsCertain)
        {
            _ = Task.Run(() => Restart(change.ConnectionId, asked: false));
            return;
        }

        lock (_sync)
        {
            _entries.GetValueOrDefault(change.ConnectionId)?.Lookups.Clear();
        }
    }

    /// <summary>What waited for the transaction can be loaded, and the text checked, now.</summary>
    private void OnTransactionEnded(object? sender, ConsoleTransactionEnd end)
    {
        var id = end.Transaction.ConnectionId;
        Entry? entry;
        lock (_sync)
        {
            entry = _entries.GetValueOrDefault(id);
        }

        if (entry is { Waiting: true })
        {
            _ = Task.Run(() => Restart(id, entry.Asked));
        }
        else if (entry is not null)
        {
            Raise(entry, ConsoleCatalogState.Updated);
        }
    }

    private void Clear()
    {
        Entry[] dropped;
        lock (_sync)
        {
            dropped = _entries.Values.ToArray();
            _entries.Clear();
        }

        foreach (var entry in dropped)
        {
            entry.Drop();
        }
    }

    /// <summary>The entry of the connection, created (and loading) when there is none. Null: locked, unknown or unsupported.</summary>
    private Entry? Open(Guid connectionId, bool retry)
    {
        try
        {
            if (_vault.State != VaultState.Unlocked)
            {
                return null;
            }

            var profile = _connections.GetById(connectionId);
            if (profile is null || ConsoleCatalogQueries.For(profile.Kind) is not { } queries)
            {
                Remove(connectionId);
                return null;
            }

            Entry? dropped = null;
            Entry entry;
            lock (_sync)
            {
                if (_disposed || _vault.State != VaultState.Unlocked)
                {
                    return null;
                }

                if (_entries.TryGetValue(connectionId, out var known))
                {
                    known.LastUse = ++_uses;
                    if (known.IsSameDatabase(profile) && !(retry && known.FailedAt is { } failed && _clock.GetUtcNow() - failed >= RetryAfter))
                    {
                        return known;
                    }

                    dropped = known;
                }
                else if (_entries.Count >= MaxConnections)
                {
                    dropped = _entries.Values.MinBy(other => other.LastUse)!;
                    _entries.Remove(dropped.Profile.Id);
                }

                entry = new Entry(profile, queries) { LastUse = ++_uses };
                _entries[connectionId] = entry;
            }

            dropped?.Drop();
            _ = LoadNamesAsync(entry);
            return entry;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("The Console catalog could not start ({ExceptionType}).", ex.GetType().Name);
            return null;
        }
    }

    private void Remove(Guid connectionId)
    {
        Entry? entry;
        lock (_sync)
        {
            _entries.Remove(connectionId, out entry);
        }

        entry?.Drop();
    }

    private void Restart(Guid connectionId, bool asked)
    {
        try
        {
            if (_connections.GetById(connectionId) is not { } profile)
            {
                Remove(connectionId);
                return;
            }

            Entry? old;
            Entry entry;
            lock (_sync)
            {
                old = _entries.GetValueOrDefault(connectionId);
                if (_disposed || _vault.State != VaultState.Unlocked || (old is null && !asked)
                    || ConsoleCatalogQueries.For(profile.Kind) is not { } queries)
                {
                    return;
                }

                entry = new Entry(profile, queries)
                {
                    LastUse = ++_uses,
                    Asked = asked,
                    Catalog = old is not null && old.IsSameDatabase(profile) ? old.Catalog : null,
                };
                _entries[connectionId] = entry;
            }

            old?.Drop();
            _ = LoadNamesAsync(entry);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("The Console catalog could not start ({ExceptionType}).", ex.GetType().Name);
        }
    }

    // ---------------------------------------------------------------- loading

    private async Task LoadNamesAsync(Entry entry)
    {
        try
        {
            if (_console.StructureChangedIn(entry.Profile.Id))
            {
                entry.Waiting = true; // OnTransactionEnded starts over
                return;
            }

            entry.IsLoading = true;
            var queries = entry.Queries;
            string[] first = queries.Members is { } members
                ? [queries.Path, queries.Schemas, queries.PathNames, members]
                : [queries.Path, queries.Schemas, queries.PathNames];
            if (await ReadAsync(entry, first, null, MaxNames).ConfigureAwait(false) is not { } own)
            {
                Fail(entry);
                return;
            }

            var path = own[0].Rows.Select(row => Text(row, 0)).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            var schemas = own[1].Rows.Select(row => Text(row, 0)).OfType<string>().Concat(path).ToArray();
            var relations = new List<SqlRelation>();
            var routines = new List<SqlRoutine>();
            var complete = ReadNames(own[2], relations, routines) ? path : [];
            if (own.Count > 3)
            {
                // The catalog does not say cheaply whether a member is a procedure or a function.
                routines.AddRange(own[3].Rows.Where(row => Text(row, 2) is not null).Select(row =>
                    new SqlRoutine(Text(row, 0)!, Text(row, 2)!, SqlRoutineKind.Procedure, Text(row, 1))));
            }

            entry.Catalog = new SqlCatalog(path, schemas, relations, routines, complete);
            Raise(entry, ConsoleCatalogState.Updated);

            if (await ReadAsync(entry, [queries.OtherNames], null, MaxNames).ConfigureAwait(false) is not { } others)
            {
                Fail(entry);
                return;
            }

            var isComplete = ReadNames(others[0], relations, routines);
            lock (_sync)
            {
                // A schema loaded alone in the meantime stays.
                if (entry.Catalog is not { } now)
                {
                    return; // dropped
                }

                entry.Catalog = new SqlCatalog(
                    path,
                    schemas,
                    now.Relations.Concat(relations),
                    now.Routines.Concat(routines),
                    now.CompleteSchemas.Concat(isComplete ? schemas.Except(path) : []));
            }

            entry.IsLoading = false;
            Raise(entry, ConsoleCatalogState.Loaded);
        }
        catch (OperationCanceledException)
        {
            // Dropped: the vault locked, or something newer took its place.
        }
        catch (Exception ex)
        {
            _logger.LogWarning("The Console catalog could not be loaded ({ExceptionType}).", ex.GetType().Name);
            Fail(entry);
        }
    }

    private void Fail(Entry entry)
    {
        entry.IsLoading = false;
        lock (_sync)
        {
            entry.FailedAt = _clock.GetUtcNow();
        }

        Raise(entry, ConsoleCatalogState.Failed);
    }

    /// <summary>Reads (schema, name, kind, target schema, target name) rows. False when some relation may be missing.</summary>
    private static bool ReadNames(QueryResult names, List<SqlRelation> relations, List<SqlRoutine> routines)
    {
        string? kind = null;
        foreach (var row in names.Rows)
        {
            if (Text(row, 0) is not { } schema || Text(row, 1) is not { } name)
            {
                continue;
            }

            kind = Text(row, 2);
            switch (kind)
            {
                case ConsoleCatalogQueries.Table:
                    relations.Add(new SqlRelation(schema, name, SqlRelationKind.Table));
                    break;
                case ConsoleCatalogQueries.View:
                    relations.Add(new SqlRelation(schema, name, SqlRelationKind.View));
                    break;
                case ConsoleCatalogQueries.Synonym:
                    relations.Add(new SqlRelation(schema, name, SqlRelationKind.Synonym, Text(row, 3), Text(row, 4)));
                    break;
                case ConsoleCatalogQueries.Procedure:
                    routines.Add(new SqlRoutine(schema, name, SqlRoutineKind.Procedure));
                    break;
                case ConsoleCatalogQueries.Function:
                    routines.Add(new SqlRoutine(schema, name, SqlRoutineKind.Function));
                    break;
                case ConsoleCatalogQueries.TableFunction:
                    routines.Add(new SqlRoutine(schema, name, SqlRoutineKind.TableFunction));
                    break;
                case ConsoleCatalogQueries.Package:
                    routines.Add(new SqlRoutine(schema, name, SqlRoutineKind.Package));
                    break;
            }
        }

        // Relations come first: once a routine is there, the limit only cut routines.
        return !names.Truncated
            || kind is not (ConsoleCatalogQueries.Table or ConsoleCatalogQueries.View or ConsoleCatalogQueries.Synonym or null);
    }

    /// <summary>Loads the schemas the text names and that did not fit in the first load, each once.</summary>
    private Task LoadSchemas(Entry entry, string sql)
    {
        if (entry.Catalog is not { } catalog || entry.IsLoading || _console.StructureChangedIn(entry.Profile.Id))
        {
            return Task.CompletedTask;
        }

        var tasks = new List<Task>();
        foreach (var schema in SqlCompletion.FindIncompleteSchemas(sql, entry.Profile.Kind, catalog, 5))
        {
            lock (_sync)
            {
                if (!entry.SchemaLoads.TryGetValue(schema, out var load))
                {
                    load = LoadSchemaAsync(entry, schema);
                    entry.SchemaLoads[schema] = load;
                }

                tasks.Add(load);
            }
        }

        return Task.WhenAll(tasks);
    }

    private async Task LoadSchemaAsync(Entry entry, string schema)
    {
        await Task.Yield(); // the caller holds the lock
        try
        {
            var (sql, parameters) = entry.Queries.SchemaNames(schema);
            if (await ReadAsync(entry, [sql], parameters, MaxNames).ConfigureAwait(false) is not { } names)
            {
                return;
            }

            var relations = new List<SqlRelation>();
            var routines = new List<SqlRoutine>();
            var isComplete = ReadNames(names[0], relations, routines);
            lock (_sync)
            {
                if (entry.Catalog is not { } now)
                {
                    return;
                }

                entry.Catalog = new SqlCatalog(
                    now.Path,
                    now.Schemas,
                    now.Relations.Concat(relations),
                    now.Routines.Concat(routines),
                    isComplete ? now.CompleteSchemas.Append(schema) : now.CompleteSchemas);
            }

            Raise(entry, ConsoleCatalogState.Updated);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Loads the columns and keys of the relations that have none, sharing what is already on its way.</summary>
    private Task LoadShapes(Entry entry, IReadOnlyList<SqlRelation> relations)
    {
        if (relations.Count == 0 || _console.StructureChangedIn(entry.Profile.Id))
        {
            return Task.CompletedTask;
        }

        var tasks = new HashSet<Task>();
        lock (_sync)
        {
            var now = _clock.GetUtcNow();
            var wanted = new List<SqlRelation>();
            foreach (var relation in relations)
            {
                if (relation.Shape is not null || (entry.FailedShapes.TryGetValue(relation, out var failed) && now - failed < RetryAfter))
                {
                    continue;
                }

                if (entry.ShapeLoads.TryGetValue(relation, out var load))
                {
                    tasks.Add(load);
                }
                else
                {
                    wanted.Add(relation);
                }
            }

            foreach (var batch in wanted.Chunk(BatchSize))
            {
                var load = LoadShapesAsync(entry, batch);
                tasks.Add(load);
                foreach (var relation in batch)
                {
                    entry.ShapeLoads[relation] = load;
                }
            }
        }

        return Task.WhenAll(tasks);
    }

    private async Task LoadShapesAsync(Entry entry, SqlRelation[] batch)
    {
        await Task.Yield(); // the caller holds the lock
        try
        {
            var (sql, parameters) = entry.Queries.Shapes(batch.Select(relation => (relation.Schema, relation.Name)).ToArray());
            var read = await ReadAsync(entry, sql, parameters, MaxShapeRows).ConfigureAwait(false);
            if (read is null || read.Any(result => result.Truncated))
            {
                Forget(failed: true);
                return;
            }

            var keys = read[1].Rows.Select(row => (Text(row, 0), Text(row, 1), Text(row, 2))).ToHashSet();
            var columns = read[0].Rows.ToLookup(
                row => (Text(row, 0), Text(row, 1)),
                row => new SqlColumn(Text(row, 2) ?? "", Text(row, 3) ?? "", keys.Contains((Text(row, 0), Text(row, 1), Text(row, 2)))));
            var foreignKeys = read[2].Rows.ToLookup(row => (Text(row, 0), Text(row, 1)));
            foreach (var relation in batch)
            {
                var key = ((string?)relation.Schema, (string?)relation.Name);
                relation.Shape = new SqlTableShape(
                    columns[key].ToArray(),
                    foreignKeys[key]
                        .GroupBy(row => Text(row, 2))
                        .Select(rows => new SqlForeignKey(
                            rows.Select(row => Text(row, 3) ?? "").ToArray(),
                            Text(rows.First(), 4) ?? "",
                            Text(rows.First(), 5) ?? "",
                            rows.Select(row => Text(row, 6) ?? "").ToArray()))
                        .ToArray());
            }

            Forget(failed: false);
        }
        catch (OperationCanceledException)
        {
            Forget(failed: false);
        }

        void Forget(bool failed)
        {
            lock (_sync)
            {
                foreach (var relation in batch)
                {
                    entry.ShapeLoads.Remove(relation);
                    if (failed)
                    {
                        entry.FailedShapes[relation] = _clock.GetUtcNow();
                    }
                }
            }
        }
    }

    /// <summary>The unknown tables of <paramref name="problems"/> that the database does not find either.</summary>
    private async Task<HashSet<string>> ConfirmMissingAsync(Entry entry, IReadOnlyList<SqlProblem> problems, CancellationToken cancellationToken)
    {
        var missing = new HashSet<string>(StringComparer.Ordinal);
        var names = problems.Where(problem => problem is { Kind: SqlProblemKind.UnknownTable, Parts: not null })
            .Select(problem => problem.Parts!)
            .DistinctBy(Key)
            .Take(MaxConfirmed);
        foreach (var parts in names)
        {
            var key = Key(parts);
            Lookup? lookup;
            lock (_sync)
            {
                if (entry.Lookups.TryGetValue(key, out lookup) && !lookup.Exists && _clock.GetUtcNow() - lookup.At >= RetryAfter)
                {
                    lookup = null;
                }
            }

            if (lookup is null)
            {
                var (sql, parameters) = entry.Queries.Exists(parts);
                if (await ReadAsync(entry, [sql], parameters, 1, cancellationToken).ConfigureAwait(false) is not { } found)
                {
                    return missing; // no answer, no mark; the next check tries again
                }

                lookup = new Lookup(found[0].Rows.Count > 0, _clock.GetUtcNow());
                lock (_sync)
                {
                    entry.Lookups[key] = lookup;
                }
            }

            if (!lookup.Exists)
            {
                missing.Add(key);
            }
        }

        return missing;
    }

    private static string? Text(object?[] row, int index) => index < row.Length ? row[index]?.ToString() : null;

    /// <summary>
    /// Runs catalog queries as the main user on a connection of their own, read-only. Null when the database refused them or took
    /// too long; throws <see cref="OperationCanceledException"/> when the entry was dropped or the caller gave up.
    /// </summary>
    private async Task<IReadOnlyList<QueryResult>?> ReadAsync(
        Entry entry,
        IReadOnlyList<string> queries,
        IReadOnlyDictionary<string, object?>? parameters,
        int maxRows,
        CancellationToken callerToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(entry.Token, callerToken);
        await entry.Gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            var target = ConnectionCredentials.ForReads(entry.Profile);
            var timeoutSeconds = _console.CatalogTimeout(target.Id, TimeoutSeconds);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds + GraceSeconds), _clock);
            using var any = CancellationTokenSource.CreateLinkedTokenSource(linked.Token, timeout.Token);
            var request = new ExecutionRequest
            {
                Statements = queries.Select(sql => new SqlStatement { Text = sql, Kind = StatementKind.Select }).ToArray(),
                ReadOnly = true,
                MaxRows = maxRows,
                TimeoutSeconds = timeoutSeconds,
                Parameters = parameters ?? new Dictionary<string, object?>(),
            };
            try
            {
                var password = target.UseWallet || target.EncryptedPassword is null ? null : _vault.Decrypt(target.EncryptedPassword);
                var result = await _providers.Get(target.Kind).ExecuteAsync(target, password, request, any.Token).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
                var results = result.Statements.OrderBy(statement => statement.Index).Select(statement => statement.Result).OfType<QueryResult>().ToArray();
                return results.Length == queries.Count ? results : null;
            }
            catch (Exception) when (linked.IsCancellationRequested)
            {
                throw new OperationCanceledException(linked.Token);
            }
            catch (Exception ex)
            {
                // Only the type: the message may name things of the database.
                _logger.LogInformation("A read of the Console catalog failed ({ExceptionType}).", ex.GetType().Name);
                return null;
            }
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    private void Raise(Entry entry, ConsoleCatalogState state)
    {
        lock (_sync)
        {
            if (_entries.GetValueOrDefault(entry.Profile.Id) != entry)
            {
                return;
            }
        }

        try
        {
            Changed?.Invoke(this, new ConsoleCatalogChange(entry.Profile.Id, state, entry.Asked));
        }
        catch (Exception ex)
        {
            _logger.LogError("Unexpected {ExceptionType} in a listener of the Console catalog.", ex.GetType().FullName);
        }
    }

    private sealed record Lookup(bool Exists, DateTimeOffset At);

    /// <summary>One connection. The collections are used under the lock of the owner.</summary>
    private sealed class Entry
    {
        private readonly CancellationTokenSource _cancellation = new();
        private volatile SqlCatalog? _catalog;
        private volatile bool _isLoading;

        public Entry(ConnectionProfile profile, ConsoleCatalogQueries queries)
        {
            Profile = profile;
            Queries = queries;
            HasWriteUser = ConnectionCredentials.HasWriteUser(profile);
            Token = _cancellation.Token;
        }

        public ConnectionProfile Profile { get; }

        public ConsoleCatalogQueries Queries { get; }

        public bool HasWriteUser { get; }

        public CancellationToken Token { get; }

        /// <summary>The owner may type while the other schemas load: two requests at once, no more.</summary>
        public SemaphoreSlim Gate { get; } = new(2, 2);

        public SqlCatalog? Catalog
        {
            get => _catalog;
            set => _catalog = value;
        }

        public bool IsLoading
        {
            get => _isLoading;
            set => _isLoading = value;
        }

        /// <summary>Not started because of DDL pending in the manual transaction.</summary>
        public bool Waiting { get; set; }

        public bool Asked { get; init; }

        public DateTimeOffset? FailedAt { get; set; }

        public long LastUse { get; set; }

        public Dictionary<string, Lookup> Lookups { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, Task> SchemaLoads { get; } = new(StringComparer.Ordinal);

        public Dictionary<SqlRelation, Task> ShapeLoads { get; } = [];

        public Dictionary<SqlRelation, DateTimeOffset> FailedShapes { get; } = [];

        /// <summary>False when the profile now points somewhere else, or logs in as somebody else.</summary>
        public bool IsSameDatabase(ConnectionProfile other) =>
            Profile.Kind == other.Kind && Profile.DataSource == other.DataSource && Profile.Database == other.Database
            && Profile.TnsAlias == other.TnsAlias && Profile.ExtraOptions == other.ExtraOptions && Profile.Username == other.Username
            && Profile.UseWallet == other.UseWallet && Profile.UseWindowsAuthentication == other.UseWindowsAuthentication
            && HasWriteUser == ConnectionCredentials.HasWriteUser(other)
            && (Profile.EncryptedPassword ?? []).AsSpan().SequenceEqual(other.EncryptedPassword ?? []);

        /// <summary>Stops what is loading and lets go of the names.</summary>
        public void Drop()
        {
            _cancellation.Cancel();
            _catalog = null;
        }
    }
}
