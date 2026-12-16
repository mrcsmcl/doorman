using System.Globalization;
using Doorman.Core;
using Doorman.Gateway;
using Doorman.SqlAnalysis;

namespace Doorman.Providers.IntegrationTests;

/// <summary>
/// Editing in the Console grid (phase 4.2) end to end on LocalDB: the single-table reader, the plan from the real table
/// (identity, computed and rowversion columns found in the catalog), UPDATE/INSERT/DELETE saved in one transaction, a row
/// changed by someone else before saving rolls everything back, and a denied production confirmation runs nothing.
/// </summary>
public sealed partial class ConsoleLocalDbTests
{
    private const string PeopleTable =
        "CREATE TABLE PEOPLE (ID INT IDENTITY PRIMARY KEY, NAME NVARCHAR(50) NULL, BORN DATE NULL, " +
        "AMOUNT DECIMAL(10,2) NULL, DOUBLED AS (AMOUNT * 2), VER ROWVERSION, NOTES NVARCHAR(MAX) NULL);" +
        "SET IDENTITY_INSERT PEOPLE ON;" +
        "INSERT INTO PEOPLE (ID, NAME, BORN, AMOUNT) VALUES (1, N'Ana', '2000-01-31', 10.50), (2, N'Bia', NULL, 20), (3, N'Caio', NULL, NULL);" +
        "SET IDENTITY_INSERT PEOPLE OFF;";

    private const string LinesTable =
        "CREATE TABLE [ORDER LINES] ([ORDER] INT NOT NULL, LINE INT NOT NULL, QTY INT NOT NULL, PRIMARY KEY ([ORDER], LINE));" +
        "INSERT INTO [ORDER LINES] VALUES (1, 1, 5), (1, 2, 6), (2, 1, 7);";

    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    /// <summary>Runs <paramref name="sql"/> and prepares the edit the way the Console page does.</summary>
    private static async Task<(ConsoleEditPlan Plan, QueryResult Data)> PrepareAsync(Harness harness, ConnectionProfile profile, string sql)
    {
        var run = await harness.Run(profile, sql);
        Assert.True(run.IsSuccess, run.Detail);
        var data = Assert.Single(run.Execution!.Statements).Result!;

        var shape = SelectSourceReader.Read(sql, DatabaseKind.SqlServer);
        Assert.True(shape.IsSingleTable, shape.Refusal.ToString());
        var source = new ConsoleEditSource(
            shape.Table!,
            shape.Items
                .Select(item => item.Kind switch
                {
                    SelectItemKind.Star => ConsoleEditSourceItem.Star,
                    SelectItemKind.Column => new ConsoleEditSourceItem(false, item.Column, item.Quoted, item.Alias),
                    _ => ConsoleEditSourceItem.Expression with { Alias = item.Alias },
                })
                .ToArray());
        return (await harness.Service.PrepareEditAsync(profile.Id, source, data, default), data);
    }

    private static int RowOf(QueryResult data, long id) =>
        data.Rows.Select((row, index) => (row, index)).Single(pair => Convert.ToInt64(pair.row[0], CultureInfo.InvariantCulture) == id).index;

    [LocalDbFact]
    public async Task Grid_edits_update_insert_and_delete_in_one_transaction()
    {
        await using var db = await TempDatabase.CreateAsync();
        await db.RunAsync(PeopleTable);
        var harness = new Harness();
        var profile = harness.Add(db);
        var (plan, data) = await PrepareAsync(harness, profile, "SELECT * FROM dbo.PEOPLE p ORDER BY ID");

        Assert.True(plan.CanEdit, plan.Refusal.ToString());
        Assert.Equal([0], plan.Key);
        Assert.Equal(
            [
                ConsoleColumnLock.Identity, ConsoleColumnLock.None, ConsoleColumnLock.None, ConsoleColumnLock.None,
                ConsoleColumnLock.Computed, ConsoleColumnLock.RowVersion, ConsoleColumnLock.Lob,
            ],
            plan.Columns.Select(column => column.Lock));
        Assert.Equal(ConsoleValueKind.Date, plan.Columns[2].ValueKind);

        var build = ConsoleEditSql.Build(
            plan,
            data,
            [
                new ConsoleRowChange(ConsoleChangeKind.Update, RowOf(data, 1), [new(1, "Ana Maria"), new(2, null), new(3, "1.234,56".Replace(".", ""))]),
                new ConsoleRowChange(ConsoleChangeKind.Delete, RowOf(data, 3), []),
                new ConsoleRowChange(ConsoleChangeKind.Insert, 0, [new(1, "Duda"), new(2, "15/03/1999")]),
            ],
            PtBr);
        Assert.True(build.IsValid, string.Join(", ", build.Errors));
        Assert.Contains("INSERT INTO [dbo].[PEOPLE] ([NAME], [BORN]) VALUES (@p", build.Batch!.Sql, StringComparison.Ordinal);

        var saved = await harness.Service.SaveEditsAsync(plan, build.Batch, default);

        Assert.True(saved.IsSuccess, saved.Detail);
        Assert.Equal(
            ["1|Ana Maria|NULL|1234.56|2469.12", "2|Bia|NULL|20.00|40.00", "4|Duda|03/15/1999 00:00:00|NULL|NULL"],
            await db.RowsAsync("SELECT ID, NAME, BORN, AMOUNT, DOUBLED FROM PEOPLE ORDER BY ID"));
        var entry = harness.History.Entries[^1];
        Assert.Equal(RequestOrigin.Console, entry.Origin);
        Assert.Equal(3, entry.AffectedRows);
    }

    [LocalDbFact]
    public async Task Grid_edits_with_a_composite_quoted_key()
    {
        await using var db = await TempDatabase.CreateAsync();
        await db.RunAsync(LinesTable);
        var harness = new Harness();
        var profile = harness.Add(db);
        var (plan, data) = await PrepareAsync(harness, profile, "SELECT QTY, LINE, [ORDER] FROM [ORDER LINES] WHERE [ORDER] = 1 ORDER BY LINE");

        Assert.True(plan.CanEdit, plan.Refusal.ToString());
        Assert.Equal([2, 1], plan.Key);
        var build = ConsoleEditSql.Build(plan, data, [new ConsoleRowChange(ConsoleChangeKind.Update, 1, [new(0, "60")])], PtBr);
        Assert.Equal(
            "UPDATE [dbo].[ORDER LINES] SET [QTY] = @p1 WHERE [ORDER] = @p2 AND [LINE] = @p3",
            Assert.Single(build.Batch!.Statements).Text);

        var saved = await harness.Service.SaveEditsAsync(plan, build.Batch, default);

        Assert.True(saved.IsSuccess, saved.Detail);
        Assert.Equal(["1|1|5", "1|2|60", "2|1|7"], await db.RowsAsync("SELECT [ORDER], LINE, QTY FROM [ORDER LINES] ORDER BY 1, 2"));
    }

    [LocalDbFact]
    public async Task A_row_removed_by_someone_else_before_saving_rolls_everything_back()
    {
        await using var db = await TempDatabase.CreateAsync();
        await db.RunAsync(PeopleTable);
        var harness = new Harness();
        var profile = harness.Add(db);
        var (plan, data) = await PrepareAsync(harness, profile, "SELECT ID, NAME FROM PEOPLE ORDER BY ID");
        var build = ConsoleEditSql.Build(
            plan,
            data,
            [
                new ConsoleRowChange(ConsoleChangeKind.Update, RowOf(data, 1), [new(1, "x")]),
                new ConsoleRowChange(ConsoleChangeKind.Update, RowOf(data, 2), [new(1, "y")]),
            ],
            PtBr);

        // Another session deletes row 2 after the grid read it.
        await db.RunAsync("DELETE FROM PEOPLE WHERE ID = 2");
        var saved = await harness.Service.SaveEditsAsync(plan, build.Batch!, default);

        Assert.False(saved.IsSuccess);
        Assert.Equal(1, saved.FailedChange);
        Assert.Equal(0, saved.FailedRows);
        Assert.Equal(["1|Ana", "3|Caio"], await db.RowsAsync("SELECT ID, NAME FROM PEOPLE ORDER BY ID"));
        Assert.Equal(RequestOutcome.Failed, harness.History.Entries[^1].Outcome);
    }

    [LocalDbFact]
    public async Task Production_edits_wait_for_the_confirmation_and_a_denial_runs_nothing()
    {
        await using var db = await TempDatabase.CreateAsync();
        await db.RunAsync(PeopleTable);
        var harness = new Harness();
        var profile = harness.Add(db, EnvironmentKind.Production);
        var (plan, data) = await PrepareAsync(harness, profile, "SELECT ID, NAME FROM PEOPLE");
        var build = ConsoleEditSql.Build(plan, data, [new ConsoleRowChange(ConsoleChangeKind.Delete, RowOf(data, 1), [])], PtBr);
        harness.Confirmer.Answer = false;

        var saved = await harness.Service.SaveEditsAsync(plan, build.Batch!, default);

        Assert.Equal(BlockReason.ApprovalDenied, saved.Reason);
        Assert.Equal(1, harness.Confirmer.Asked);
        Assert.Equal(["1|Ana", "2|Bia", "3|Caio"], await db.RowsAsync("SELECT ID, NAME FROM PEOPLE ORDER BY ID"));
    }

    [LocalDbFact]
    public async Task Views_joins_and_tables_without_a_key_are_read_only()
    {
        await using var db = await TempDatabase.CreateAsync();
        await db.RunAsync(PeopleTable);
        await db.RunAsync("CREATE TABLE LOOSE (A INT, B INT); INSERT INTO LOOSE VALUES (1, 2);");
        await db.RunAsync("CREATE VIEW PEOPLE_VIEW AS SELECT ID, NAME FROM PEOPLE");
        var harness = new Harness();
        var profile = harness.Add(db);

        Assert.Equal(ConsoleEditRefusal.NoPrimaryKey, (await PrepareAsync(harness, profile, "SELECT * FROM LOOSE")).Plan.Refusal);
        Assert.Equal(ConsoleEditRefusal.View, (await PrepareAsync(harness, profile, "SELECT * FROM PEOPLE_VIEW")).Plan.Refusal);
        Assert.Equal(ConsoleEditRefusal.KeyNotInResult, (await PrepareAsync(harness, profile, "SELECT NAME FROM PEOPLE")).Plan.Refusal);
        Assert.Equal(SelectSourceRefusal.Join, SelectSourceReader.Read("SELECT * FROM PEOPLE p JOIN LOOSE l ON l.A = p.ID", DatabaseKind.SqlServer).Refusal);
    }
}
