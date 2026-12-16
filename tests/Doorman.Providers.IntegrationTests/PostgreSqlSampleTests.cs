using Doorman.Core;
using Doorman.Gateway;
using Doorman.Gateway.Tests.Fakes;
using Doorman.SqlAnalysis;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Doorman.Providers.IntegrationTests;

/// <summary>
/// Write-preview sample on PostgreSQL (DOORMAN_TEST_POSTGRES): the rows before (read with the statement's condition)
/// and after (read again by primary key) an UPDATE or DELETE, the fallback to the count only (no primary key, a SET
/// that assigns the key, a view, inheritance, a role without SELECT), and proof that the sample never changes the
/// count, the effect, the limit or the rollback, and that a failed read does not abort the transaction.
/// </summary>
public sealed class PostgreSqlSampleTests
{
    private const string AllRows = "SELECT id, name FROM items ORDER BY id";

    /// <summary>What a masked value looks like.</summary>
    private const string MaskedText = "***";

    private static readonly PostgreSqlProvider Provider = new();

    private static ConnectionProfile Profile(TempPgDatabase db) => PostgreSqlServer.Profile(db.Name);

    private static string? Password => PostgreSqlServer.AdminPassword;

    private static ExecutionRequest Request(
        string sql, StatementKind kind, int sampleRows = 5, int maxAffected = 10,
        IReadOnlyDictionary<string, object?>? parameters = null) => new()
    {
        MaxAffectedRows = maxAffected,
        SampleRows = sampleRows,
        Statements = [new SqlStatement { Text = sql, Kind = kind }],
        Parameters = parameters ?? new Dictionary<string, object?>(),
    };

    /// <summary>Runs the request in preview, keeps what confirm saw and answers with <paramref name="approve"/>.</summary>
    private static async Task<(ExecutionResult Seen, ExecutionResult Final)> PreviewAsync(
        TempPgDatabase db, ExecutionRequest request, bool approve, ConnectionProfile? profile = null, string? password = null)
    {
        ExecutionResult? seen = null;
        var final = await Provider.ExecuteWithConfirmationAsync(
            profile ?? Profile(db), password ?? Password, request, (executed, _) =>
            {
                seen = executed;
                return Task.FromResult(approve);
            }, CancellationToken.None);
        return (seen!, final);
    }

    private static object?[] Row(long id, string name) => [id, name];

    private static void AssertRows(IReadOnlyList<object?[]> expected, IReadOnlyList<object?[]> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal(Convert.ToInt64(expected[i][0]), Convert.ToInt64(actual[i][0]));
            Assert.Equal(expected[i][1], actual[i][1]);
        }
    }

    [PostgreSqlFact]
    public async Task Update_shows_the_rows_before_and_after_and_commits_on_approval()
    {
        await using var db = await TempPgDatabase.CreateAsync();

        var (seen, final) = await PreviewAsync(
            db, Request("UPDATE items SET name = 'z' WHERE id = 1", StatementKind.Update), approve: true);

        var statement = Assert.Single(seen.Statements);
        Assert.Equal(1, statement.AffectedRows);
        var sample = Assert.IsType<PreviewSample>(statement.Sample);
        Assert.Equal(["id", "name"], sample.Columns.Select(column => column.Name));
        AssertRows([Row(1, "a")], sample.Before);
        AssertRows([Row(1, "z")], sample.After);
        Assert.False(sample.Truncated);
        Assert.True(final.Committed);
        Assert.Equal("z", await db.NameAsync(1));
    }

    [PostgreSqlFact]
    public async Task More_rows_than_the_sample_are_counted_marked_truncated_and_paired_by_key()
    {
        await using var db = await TempPgDatabase.CreateAsync();

        var (seen, final) = await PreviewAsync(
            db, Request("UPDATE items AS i SET name = i.name || 'x'", StatementKind.Update, sampleRows: 2), approve: false);

        var statement = Assert.Single(seen.Statements);
        Assert.Equal(3, statement.AffectedRows);
        var sample = Assert.IsType<PreviewSample>(statement.Sample);
        Assert.Equal(2, sample.Before.Count);
        Assert.Equal(2, sample.After.Count);
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(sample.Before[i][0], sample.After[i][0]);
            Assert.Equal((string)sample.Before[i][1]! + "x", sample.After[i][1]);
        }

        Assert.True(sample.Truncated);
        Assert.False(final.Committed);
        Assert.Equal(["1|a", "2|b", "3|c"], await db.RowsAsync(AllRows));
    }

    [PostgreSqlFact]
    public async Task Delete_shows_the_rows_before_and_none_after_and_rolls_back_on_denial()
    {
        await using var db = await TempPgDatabase.CreateAsync();

        var (seen, final) = await PreviewAsync(
            db, Request("DELETE FROM items WHERE id >= 2", StatementKind.Delete), approve: false);

        var statement = Assert.Single(seen.Statements);
        Assert.Equal(2, statement.AffectedRows);
        var sample = Assert.IsType<PreviewSample>(statement.Sample);
        AssertRows([Row(2, "b"), Row(3, "c")], sample.Before.OrderBy(row => Convert.ToInt64(row[0])).ToArray());
        Assert.Empty(sample.After);
        Assert.False(sample.Truncated);
        Assert.False(final.Committed);
        Assert.Equal(3, await db.CountAsync());
    }

    [PostgreSqlFact]
    public async Task Parameters_are_bound_in_the_sample_reads()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        var parameters = new Dictionary<string, object?> { ["name"] = "w", ["id"] = 2 };

        var (seen, final) = await PreviewAsync(
            db,
            Request("UPDATE items SET name = @name WHERE id = @id", StatementKind.Update, parameters: parameters),
            approve: true);

        var sample = Assert.IsType<PreviewSample>(Assert.Single(seen.Statements).Sample);
        AssertRows([Row(2, "b")], sample.Before);
        AssertRows([Row(2, "w")], sample.After);
        Assert.True(final.Committed);
        Assert.Equal("w", await db.NameAsync(2));
    }

    [PostgreSqlFact]
    public async Task Composite_text_keys_are_read_again()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        await db.RunAsync("CREATE TABLE \"Pairs\" (\"Kind\" text, n integer, v text, PRIMARY KEY (\"Kind\", n))");
        await db.RunAsync("INSERT INTO \"Pairs\" VALUES ('a''b', 1, 'x'), ('c', 2, 'y')");

        var (seen, _) = await PreviewAsync(
            db, Request("UPDATE \"Pairs\" SET v = upper(v)", StatementKind.Update), approve: false);

        var sample = Assert.IsType<PreviewSample>(Assert.Single(seen.Statements).Sample);
        Assert.Equal(["Kind", "n", "v"], sample.Columns.Select(column => column.Name));
        Assert.Equal(2, sample.After.Count);
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(sample.Before[i][0], sample.After[i][0]);
            Assert.Equal(((string)sample.Before[i][2]!).ToUpperInvariant(), sample.After[i][2]);
        }
    }

    [PostgreSqlFact]
    public async Task Fixed_length_keys_keep_their_length_when_read_again()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        await db.RunAsync("CREATE TABLE codes (code char(3) PRIMARY KEY, bits bit(4) NOT NULL, v text)");
        await db.RunAsync("INSERT INTO codes VALUES ('AB ', B'1010', 'x'), ('ABC', B'0101', 'y')");
        await db.RunAsync("CREATE TABLE flags (bits bit(4) PRIMARY KEY, v text)");
        await db.RunAsync("INSERT INTO flags VALUES (B'1010', 'x'), (B'0101', 'y')");

        foreach (var table in new[] { "codes", "flags" })
        {
            var (seen, _) = await PreviewAsync(
                db, Request($"UPDATE {table} SET v = v || '!'", StatementKind.Update), approve: false);

            var sample = Assert.IsType<PreviewSample>(Assert.Single(seen.Statements).Sample);
            var last = sample.Columns.Count - 1;
            Assert.Equal(2, sample.Before.Count);
            Assert.Equal(2, sample.After.Count);
            for (var i = 0; i < 2; i++)
            {
                Assert.Equal(sample.Before[i][0], sample.After[i][0]);
                Assert.Equal((string)sample.Before[i][last]! + "!", sample.After[i][last]);
            }
        }
    }

    [PostgreSqlFact]
    public async Task Without_a_primary_key_an_update_keeps_the_count_only_and_a_delete_is_sampled()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        await db.RunAsync("CREATE TABLE loose (id integer, name text)");
        await db.RunAsync("INSERT INTO loose VALUES (1, 'a'), (2, 'b')");

        var (update, _) = await PreviewAsync(
            db, Request("UPDATE loose SET name = 'z' WHERE id = 1", StatementKind.Update), approve: false);
        var (delete, _) = await PreviewAsync(
            db, Request("DELETE FROM loose WHERE id = 1", StatementKind.Delete), approve: false);

        Assert.Equal(1, Assert.Single(update.Statements).AffectedRows);
        Assert.Null(update.Statements[0].Sample);
        var sample = Assert.IsType<PreviewSample>(Assert.Single(delete.Statements).Sample);
        AssertRows([Row(1, "a")], sample.Before);
    }

    [PostgreSqlFact]
    public async Task An_update_that_assigns_the_key_keeps_the_count_only()
    {
        await using var db = await TempPgDatabase.CreateAsync();

        var (seen, final) = await PreviewAsync(
            db, Request("UPDATE items SET id = id + 10 WHERE id = 3", StatementKind.Update), approve: true);

        var statement = Assert.Single(seen.Statements);
        Assert.Equal(1, statement.AffectedRows);
        Assert.Null(statement.Sample);
        Assert.True(final.Committed);
        Assert.Equal(["1|a", "2|b", "13|c"], await db.RowsAsync(AllRows));
    }

    [PostgreSqlFact]
    public async Task Views_and_inheritance_keep_the_count_only()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        await db.RunAsync("CREATE TABLE parent (id integer PRIMARY KEY, name text)");
        await db.RunAsync("CREATE TABLE child () INHERITS (parent)");
        await db.RunAsync("INSERT INTO parent VALUES (1, 'p')");
        await db.RunAsync("INSERT INTO child VALUES (1, 'c')");

        var (view, _) = await PreviewAsync(
            db, Request("UPDATE item_names SET name = 'v' WHERE name = 'a'", StatementKind.Update), approve: false);
        var (inherited, _) = await PreviewAsync(
            db, Request("UPDATE parent SET name = 'x' WHERE id = 1", StatementKind.Update), approve: false);

        Assert.Equal(1, Assert.Single(view.Statements).AffectedRows);
        Assert.Null(view.Statements[0].Sample);
        Assert.Equal(2, Assert.Single(inherited.Statements).AffectedRows);
        Assert.Null(inherited.Statements[0].Sample);
    }

    [PostgreSqlFact]
    public async Task What_a_function_in_the_condition_writes_during_the_sample_is_undone()
    {
        async Task<List<string>> HitsAsync(int sampleRows)
        {
            await using var db = await TempPgDatabase.CreateAsync();
            await db.RunAsync("CREATE TABLE hits (id integer)");
            await db.RunAsync(
                "CREATE FUNCTION hit(x integer) RETURNS boolean LANGUAGE sql VOLATILE AS " +
                "$$ INSERT INTO hits VALUES (x); SELECT true $$");

            var (seen, final) = await PreviewAsync(
                db, Request("UPDATE items SET name = 'h' WHERE hit(id)", StatementKind.Update, sampleRows), approve: true);

            Assert.Equal(3, Assert.Single(seen.Statements).AffectedRows);
            Assert.Equal(sampleRows > 0, seen.Statements[0].Sample is not null);
            Assert.True(final.Committed);
            return await db.RowsAsync("SELECT id FROM hits ORDER BY id");
        }

        Assert.Equal(["1", "2", "3"], await HitsAsync(sampleRows: 0));
        Assert.Equal(["1", "2", "3"], await HitsAsync(sampleRows: 5));
    }

    public static TheoryData<string, StatementKind> Statements => new()
    {
        { "UPDATE items SET name = 'z' WHERE id = 1", StatementKind.Update },
        { "UPDATE items SET name = name || '!'", StatementKind.Update },
        { "UPDATE items SET id = id + 10 WHERE id > 1", StatementKind.Update },
        { "UPDATE items SET name = 'none' WHERE id = 99", StatementKind.Update },
        { "UPDATE items SET name = 'r' WHERE id = 1 RETURNING id", StatementKind.Update },
        { "DELETE FROM items WHERE id = 3", StatementKind.Delete },
        { "DELETE FROM ONLY items WHERE id = 3", StatementKind.Delete },
        { "INSERT INTO items (id, name) VALUES (4, 'd')", StatementKind.Insert },
    };

    [PostgreSqlTheory]
    [MemberData(nameof(Statements))]
    public async Task The_sample_changes_neither_the_count_nor_the_effect(string sql, StatementKind kind)
    {
        async Task<(int? Affected, bool Committed, List<string> Rows)> RunAsync(int sampleRows)
        {
            await using var db = await TempPgDatabase.CreateAsync();
            var (seen, final) = await PreviewAsync(db, Request(sql, kind, sampleRows), approve: true);
            return (Assert.Single(seen.Statements).AffectedRows, final.Committed, await db.RowsAsync(AllRows));
        }

        var without = await RunAsync(sampleRows: 0);
        var with = await RunAsync(sampleRows: 5);

        Assert.Equal(without.Affected, with.Affected);
        Assert.Equal(without.Committed, with.Committed);
        Assert.Equal(without.Rows, with.Rows);
    }

    [PostgreSqlFact]
    public async Task A_role_that_cannot_read_the_table_gets_the_count_only_and_its_write()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        var role = "doorman_it_u_" + Guid.NewGuid().ToString("N")[..12];
        var password = "Up" + Guid.NewGuid().ToString("N");
        var admin = PostgreSqlServer.Admin.Database ?? "postgres";
        await TempPgDatabase.RunOnAsync(admin, $"CREATE ROLE {role} LOGIN PASSWORD '{password}'");
        try
        {
            await db.RunAsync($"GRANT UPDATE ON items TO {role}");
            var profile = PostgreSqlServer.Profile(db.Name, role);

            foreach (var sampleRows in new[] { 0, 5 })
            {
                // No WHERE: UPDATE alone is enough for the statement, while the sample read needs SELECT and fails;
                // the savepoint keeps the transaction usable for the statement.
                var (seen, final) = await PreviewAsync(
                    db,
                    Request("UPDATE items SET name = 'w" + sampleRows + "'", StatementKind.Update, sampleRows),
                    approve: true,
                    profile,
                    password);

                var statement = Assert.Single(seen.Statements);
                Assert.Equal(3, statement.AffectedRows);
                Assert.Null(statement.Sample);
                Assert.True(final.Committed);
                Assert.Equal(["1|w" + sampleRows, "2|w" + sampleRows, "3|w" + sampleRows], await db.RowsAsync(AllRows));
            }
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await db.RunAsync($"DROP OWNED BY {role}");
            await TempPgDatabase.RunOnAsync(admin, $"DROP ROLE IF EXISTS {role}");
        }
    }

    [PostgreSqlFact]
    public async Task The_affected_rows_limit_still_applies_before_confirm()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        var confirmed = false;

        var ex = await Assert.ThrowsAsync<AffectedRowsLimitExceededException>(() =>
            Provider.ExecuteWithConfirmationAsync(
                Profile(db), Password, Request("UPDATE items SET name = 'q'", StatementKind.Update, maxAffected: 2),
                (_, _) =>
                {
                    confirmed = true;
                    return Task.FromResult(true);
                }, CancellationToken.None));

        Assert.Equal(3, ex.Actual);
        Assert.False(confirmed);
        Assert.Equal(["1|a", "2|b", "3|c"], await db.RowsAsync(AllRows));
    }

    [PostgreSqlFact]
    public async Task The_gateway_shows_the_sample_masked_and_keeps_it_from_the_ai_and_the_history()
    {
        await using var db = await TempPgDatabase.CreateAsync();
        var vault = new FakeVault();
        var history = new FakeHistory();
        var approvals = new ApprovalBroker(TimeProvider.System);
        var connections = new FakeConnectionRepository();
        connections.Add(Profile(db) with
        {
            EncryptedPassword = Password is null ? null : vault.Encrypt(Password),
            IsEnabled = true,
            Permissions = PermissionSet.ReadOnly.With(SqlPermission.Update, new PermissionRule(true, true)),
            Rules = new ConnectionRules
            {
                PreviewWritesBeforeApproval = true,
                MaskedColumnPatterns = ["NAME"],
            },
        });
        var gateway = new QueryGateway(
            vault,
            new GatewayControl(),
            connections,
            new SqlAnalyzer(),
            new PostgreSqlOnly(),
            approvals,
            new ActivityMonitor(TimeProvider.System),
            history,
            new FakeSavedQueries(),
            new FakeSettings(),
            TimeProvider.System,
            NullLogger<QueryGateway>.Instance);
        var requested = new TaskCompletionSource<ApprovalRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        approvals.Requested += (_, request) => requested.TrySetResult(request);
        var client = new ClientContext { ClientId = Guid.NewGuid(), Name = "Claude Code" };

        var pending = gateway.ExecuteSqlAsync(
            client, "PG_TEST", "UPDATE items SET name = 'segredo' WHERE id = 2;", null, default);
        var approval = await requested.Task.WaitAsync(TimeSpan.FromSeconds(60));
        approvals.Resolve(approval.Id, approved: true);
        var result = await pending;

        var sample = Assert.IsType<PreviewSample>(approval.Sample);
        Assert.Equal(1, approval.PreviewAffectedRows);
        Assert.Equal(2L, Convert.ToInt64(Assert.Single(sample.Before)[0]));
        Assert.Equal(MaskedText, Assert.Single(sample.Before)[1]);
        Assert.Equal(MaskedText, Assert.Single(sample.After)[1]);
        Assert.True(result.IsSuccess, result.Message);
        Assert.True(result.Value!.Committed);
        Assert.Null(Assert.Single(result.Value.Statements).Sample);
        Assert.Equal("segredo", await db.NameAsync(2));
        var entry = Assert.Single(history.Entries);
        Assert.Equal(1, entry.AffectedRows);
        Assert.DoesNotContain("segredo", string.Join("|", entry.ReasonDetail, entry.Operations, entry.ConnectionName));
    }

    private sealed class PostgreSqlOnly : IDatabaseProviderFactory
    {
        public IReadOnlyCollection<DatabaseKind> SupportedKinds { get; } = [DatabaseKind.PostgreSql];

        public IDatabaseProvider Get(DatabaseKind kind) =>
            kind == DatabaseKind.PostgreSql ? Provider : throw new NotSupportedException();
    }
}
