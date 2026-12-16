using Doorman.Core;
using Doorman.Gateway;
using Doorman.Gateway.Tests.Fakes;
using Doorman.SqlAnalysis;
using Microsoft.Extensions.Logging.Abstractions;

namespace Doorman.Providers.IntegrationTests;

/// <summary>
/// Write-preview sample on LocalDB (phase 3.12): OUTPUT deleted.*/inserted.* on UPDATE and DELETE, the fallback to the
/// count only (a table with a trigger, a computed column OUTPUT refuses, a CLR-typed column, a login without SELECT),
/// and proof that the sample never changes the count, the effect, the limit or the rollback. Oracle has no database
/// here; its SQL is covered by the unit tests.
/// </summary>
public sealed class SqlServerSampleLocalDbTests
{
    private const string AllRows = "SELECT ID, NAME FROM ITEMS ORDER BY ID";

    /// <summary>What a masked value looks like.</summary>
    private const string MaskedText = "***";

    private static readonly SqlServerProvider Provider = new();

    private static ConnectionProfile Profile(TempDatabase db) => new()
    {
        Name = "LOCALDB_TEST",
        Kind = DatabaseKind.SqlServer,
        DataSource = LocalDb.Instance,
        Database = db.Name,
        UseWindowsAuthentication = true,
    };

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
        TempDatabase db, ExecutionRequest request, bool approve)
    {
        ExecutionResult? seen = null;
        var final = await Provider.ExecuteWithConfirmationAsync(
            Profile(db), null, request, (executed, _) =>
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

    /// <summary>An audit table and an AFTER UPDATE, DELETE trigger on ITEMS that writes one audit row per statement.</summary>
    private static async Task AddTriggerAsync(TempDatabase db)
    {
        await db.RunAsync("CREATE TABLE AUDIT (ID INT IDENTITY PRIMARY KEY, CHANGED INT NOT NULL)");
        await db.RunAsync(
            "CREATE TRIGGER ITEMS_AUDIT ON ITEMS AFTER UPDATE, DELETE AS " +
            "BEGIN SET NOCOUNT ON; INSERT INTO AUDIT (CHANGED) SELECT COUNT(*) FROM deleted; END");
    }

    [LocalDbFact]
    public async Task Update_shows_the_rows_before_and_after_and_commits_on_approval()
    {
        await using var db = await TempDatabase.CreateAsync();

        var (seen, final) = await PreviewAsync(
            db, Request("UPDATE ITEMS SET NAME = N'z' WHERE ID = 1", StatementKind.Update), approve: true);

        var statement = Assert.Single(seen.Statements);
        Assert.Equal(1, statement.AffectedRows);
        var sample = Assert.IsType<PreviewSample>(statement.Sample);
        Assert.Equal(["ID", "NAME"], sample.Columns.Select(column => column.Name));
        AssertRows([Row(1, "a")], sample.Before);
        AssertRows([Row(1, "z")], sample.After);
        Assert.False(sample.Truncated);
        Assert.True(final.Committed);
        Assert.Equal("z", await db.NameAsync(1));
    }

    [LocalDbFact]
    public async Task More_rows_than_the_sample_are_counted_and_marked_truncated()
    {
        await using var db = await TempDatabase.CreateAsync();

        var (seen, final) = await PreviewAsync(
            db, Request("UPDATE ITEMS SET NAME = NAME + N'x'", StatementKind.Update, sampleRows: 2), approve: false);

        var statement = Assert.Single(seen.Statements);
        Assert.Equal(3, statement.AffectedRows);
        var sample = Assert.IsType<PreviewSample>(statement.Sample);
        Assert.Equal(2, sample.Before.Count);
        Assert.Equal(2, sample.After.Count);
        Assert.True(sample.Truncated);
        Assert.False(final.Committed);
        Assert.Equal(["1|a", "2|b", "3|c"], await db.RowsAsync(AllRows));
    }

    [LocalDbFact]
    public async Task Delete_shows_the_rows_before_and_none_after_and_rolls_back_on_denial()
    {
        await using var db = await TempDatabase.CreateAsync();

        var (seen, final) = await PreviewAsync(
            db, Request("DELETE FROM ITEMS WHERE ID >= 2", StatementKind.Delete), approve: false);

        var statement = Assert.Single(seen.Statements);
        Assert.Equal(2, statement.AffectedRows);
        var sample = Assert.IsType<PreviewSample>(statement.Sample);
        AssertRows([Row(2, "b"), Row(3, "c")], sample.Before.OrderBy(row => Convert.ToInt64(row[0])).ToArray());
        Assert.Empty(sample.After);
        Assert.False(sample.Truncated);
        Assert.False(final.Committed);
        Assert.Equal(3, await db.CountAsync());
    }

    [LocalDbFact]
    public async Task Parameters_are_bound_in_the_sampled_statement()
    {
        await using var db = await TempDatabase.CreateAsync();
        var parameters = new Dictionary<string, object?> { ["name"] = "w", ["id"] = 2L };

        var (seen, final) = await PreviewAsync(
            db,
            Request("UPDATE ITEMS SET NAME = @name WHERE ID = @id", StatementKind.Update, parameters: parameters),
            approve: true);

        var sample = Assert.IsType<PreviewSample>(Assert.Single(seen.Statements).Sample);
        AssertRows([Row(2, "b")], sample.Before);
        AssertRows([Row(2, "w")], sample.After);
        Assert.True(final.Committed);
        Assert.Equal("w", await db.NameAsync(2));
    }

    [LocalDbFact]
    public async Task Table_with_a_trigger_keeps_the_count_only_and_runs_the_statement_once()
    {
        await using var db = await TempDatabase.CreateAsync();
        await AddTriggerAsync(db);

        var (seen, final) = await PreviewAsync(
            db, Request("UPDATE ITEMS SET NAME = N'z' WHERE ID = 1", StatementKind.Update), approve: true);

        var statement = Assert.Single(seen.Statements);
        Assert.Equal(1, statement.AffectedRows);
        Assert.Null(statement.Sample);
        Assert.True(final.Committed);
        Assert.Equal("z", await db.NameAsync(1));
        Assert.Equal(["1"], await db.RowsAsync("SELECT CHANGED FROM AUDIT"));
    }

    [LocalDbFact]
    public async Task Trigger_the_check_cannot_see_falls_back_after_the_refusal_and_runs_the_statement_once()
    {
        await using var db = await TempDatabase.CreateAsync();
        await AddTriggerAsync(db);

        // Through an alias the target does not resolve, so OUTPUT is tried and refused (error 334) before any row
        // changes; the savepoint keeps the transaction usable and the statement runs plain.
        var (seen, final) = await PreviewAsync(
            db,
            Request("UPDATE i SET NAME = N'z' FROM ITEMS i WHERE i.ID = 1", StatementKind.Update),
            approve: true);

        var statement = Assert.Single(seen.Statements);
        Assert.Equal(1, statement.AffectedRows);
        Assert.Null(statement.Sample);
        Assert.True(final.Committed);
        Assert.Equal("z", await db.NameAsync(1));
        Assert.Equal(["1"], await db.RowsAsync("SELECT CHANGED FROM AUDIT"));
    }

    [LocalDbFact]
    public async Task Denial_after_the_fallback_still_rolls_everything_back()
    {
        await using var db = await TempDatabase.CreateAsync();
        await AddTriggerAsync(db);

        var (_, final) = await PreviewAsync(
            db, Request("DELETE i FROM ITEMS i WHERE i.ID = 1", StatementKind.Delete), approve: false);

        Assert.False(final.Committed);
        Assert.Equal(3, await db.CountAsync());
        Assert.Empty(await db.RowsAsync("SELECT CHANGED FROM AUDIT"));
    }

    /// <summary>
    /// What ITEMS gets before the run: nothing ("plain"), the audit trigger, a computed column through a scalar
    /// function that is not schema-bound (OUTPUT refuses it), or a CLR-typed column the client cannot read.
    /// </summary>
    private static async Task SetUpAsync(TempDatabase db, string setup)
    {
        switch (setup)
        {
            case "trigger":
                await AddTriggerAsync(db);
                break;
            case "function":
                await db.RunAsync("CREATE FUNCTION dbo.LOUD (@v NVARCHAR(50)) RETURNS NVARCHAR(60) AS BEGIN RETURN @v + N'!' END");
                await db.RunAsync("ALTER TABLE ITEMS ADD LOUD_NAME AS dbo.LOUD(NAME)");
                break;
            case "clr":
                await db.RunAsync("ALTER TABLE ITEMS ADD NODE hierarchyid NULL");
                await db.RunAsync("UPDATE ITEMS SET NODE = hierarchyid::GetRoot()");
                break;
        }
    }

    public static TheoryData<string, StatementKind, string> Statements => new()
    {
        { "UPDATE ITEMS SET NAME = N'z' WHERE ID = 1", StatementKind.Update, "plain" },
        { "UPDATE ITEMS SET NAME = NAME + N'!'", StatementKind.Update, "plain" },
        { "DELETE FROM ITEMS WHERE ID = 3", StatementKind.Delete, "plain" },
        { "UPDATE ITEMS SET NAME = N'none' WHERE ID = 99", StatementKind.Update, "plain" },
        { "INSERT INTO ITEMS (ID, NAME) VALUES (4, N'd')", StatementKind.Insert, "plain" },
        { "UPDATE ITEMS SET NAME = N'z' WHERE ID = 1", StatementKind.Update, "trigger" },
        { "UPDATE i SET NAME = N'z' FROM ITEMS i WHERE i.ID < 3", StatementKind.Update, "trigger" },
        { "DELETE FROM ITEMS WHERE ID = 3", StatementKind.Delete, "trigger" },
        { "UPDATE ITEMS SET NAME = N'z' WHERE ID = 1", StatementKind.Update, "function" },
        { "DELETE FROM ITEMS WHERE ID = 3", StatementKind.Delete, "function" },
        { "UPDATE ITEMS SET NAME = N'z' WHERE ID = 1", StatementKind.Update, "clr" },
        { "DELETE FROM ITEMS WHERE ID = 3", StatementKind.Delete, "clr" },
    };

    [LocalDbTheory]
    [MemberData(nameof(Statements))]
    public async Task The_sample_changes_neither_the_count_nor_the_effect(string sql, StatementKind kind, string setup)
    {
        async Task<(int? Affected, bool Committed, List<string> Rows, List<string> Audit)> RunAsync(int sampleRows)
        {
            await using var db = await TempDatabase.CreateAsync();
            await SetUpAsync(db, setup);

            var (seen, final) = await PreviewAsync(db, Request(sql, kind, sampleRows), approve: true);
            var audit = setup == "trigger" ? await db.RowsAsync("SELECT CHANGED FROM AUDIT ORDER BY ID") : [];
            return (Assert.Single(seen.Statements).AffectedRows, final.Committed, await db.RowsAsync(AllRows), audit);
        }

        var without = await RunAsync(sampleRows: 0);
        var with = await RunAsync(sampleRows: 5);

        Assert.Equal(without.Affected, with.Affected);
        Assert.Equal(without.Committed, with.Committed);
        Assert.Equal(without.Rows, with.Rows);
        Assert.Equal(without.Audit, with.Audit);
    }

    [LocalDbTheory]
    [InlineData("function")]
    [InlineData("clr")]
    public async Task Columns_that_output_cannot_carry_give_the_count_only(string setup)
    {
        await using var db = await TempDatabase.CreateAsync();
        await SetUpAsync(db, setup);

        var (seen, final) = await PreviewAsync(
            db, Request("UPDATE ITEMS SET NAME = N'z' WHERE ID = 1", StatementKind.Update), approve: true);

        var statement = Assert.Single(seen.Statements);
        Assert.Equal(1, statement.AffectedRows);
        Assert.Null(statement.Sample);
        Assert.True(final.Committed);
        Assert.Equal("z", await db.NameAsync(1));
    }

    [LocalDbSqlLoginFact]
    public async Task A_login_that_cannot_read_the_table_gets_the_count_only_and_its_write()
    {
        await using var db = await TempDatabase.CreateAsync();
        await using var logins = await SqlLoginPair.CreateAsync(db);
        await db.RunAsync($"DENY SELECT ON ITEMS TO [{logins.Writer}]");
        var profile = Profile(db) with { UseWindowsAuthentication = false, Username = logins.Writer };

        foreach (var sampleRows in new[] { 0, 5 })
        {
            ExecutionResult? seen = null;
            var final = await Provider.ExecuteWithConfirmationAsync(
                profile,
                logins.WriterPassword,
                Request("UPDATE ITEMS SET NAME = N'w" + sampleRows + "'", StatementKind.Update, sampleRows),
                (executed, _) =>
                {
                    seen = executed;
                    return Task.FromResult(true);
                },
                CancellationToken.None);

            var statement = Assert.Single(seen!.Statements);
            Assert.Equal(3, statement.AffectedRows);
            Assert.Null(statement.Sample);
            Assert.True(final.Committed);
            Assert.Equal(["1|w" + sampleRows, "2|w" + sampleRows, "3|w" + sampleRows], await db.RowsAsync(AllRows));
        }
    }

    [LocalDbFact]
    public async Task The_affected_rows_limit_still_applies_before_confirm()
    {
        await using var db = await TempDatabase.CreateAsync();
        var confirmed = false;

        var ex = await Assert.ThrowsAsync<AffectedRowsLimitExceededException>(() =>
            Provider.ExecuteWithConfirmationAsync(
                Profile(db), null, Request("DELETE FROM ITEMS", StatementKind.Delete, maxAffected: 2), (_, _) =>
                {
                    confirmed = true;
                    return Task.FromResult(true);
                }, CancellationToken.None));

        Assert.Equal(3, ex.Actual);
        Assert.False(confirmed);
        Assert.Equal(3, await db.CountAsync());
    }

    [LocalDbFact]
    public async Task The_gateway_shows_the_sample_masked_and_keeps_it_from_the_ai_and_the_history()
    {
        await using var db = await TempDatabase.CreateAsync();
        var history = new FakeHistory();
        var approvals = new ApprovalBroker(TimeProvider.System);
        var connections = new FakeConnectionRepository();
        connections.Add(Profile(db) with
        {
            IsEnabled = true,
            Permissions = PermissionSet.ReadOnly.With(SqlPermission.Update, new PermissionRule(true, true)),
            Rules = new ConnectionRules
            {
                PreviewWritesBeforeApproval = true,
                MaskedColumnPatterns = ["NAME"],
            },
        });
        var gateway = new QueryGateway(
            new FakeVault(),
            new GatewayControl(),
            connections,
            new SqlAnalyzer(),
            new SqlServerOnly(),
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
            client, "LOCALDB_TEST", "UPDATE ITEMS SET NAME = N'segredo' WHERE ID = 2;", null, default);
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

    private sealed class SqlServerOnly : IDatabaseProviderFactory
    {
        public IReadOnlyCollection<DatabaseKind> SupportedKinds { get; } = [DatabaseKind.SqlServer];

        public IDatabaseProvider Get(DatabaseKind kind) =>
            kind == DatabaseKind.SqlServer ? Provider : throw new NotSupportedException();
    }
}
