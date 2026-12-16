using Doorman.Core;

namespace Doorman.Providers.IntegrationTests;

public sealed class SqlServerCatalogSearchLocalDbTests
{
    private static readonly SqlServerProvider Provider = new();

    private static ConnectionProfile Profile(TempDatabase db) => new()
    {
        Name = "LOCALDB_TEST",
        Kind = DatabaseKind.SqlServer,
        DataSource = LocalDb.Instance,
        Database = db.Name,
        UseWindowsAuthentication = true,
    };

    [LocalDbFact]
    public async Task FindColumns_MatchesByNameWithTypeAndHonorsSchemaAndLimit()
    {
        await using var db = await TempDatabase.CreateAsync();
        await db.RunAsync("CREATE SCHEMA SALES");
        await db.RunAsync("CREATE TABLE SALES.CUSTOMERS (ID INT PRIMARY KEY, TAX_ID NVARCHAR(14) NULL, BALANCE DECIMAL(10,2) NULL)");
        await db.RunAsync("CREATE TABLE dbo.SUPPLIERS (ID INT PRIMARY KEY, TAX_ID VARCHAR(20) NULL)");

        var all = await Provider.FindColumnsAsync(Profile(db), null, "%TAX_ID%", null, 100, CancellationToken.None);
        var sales = await Provider.FindColumnsAsync(Profile(db), null, "%tax%", "SALES", 100, CancellationToken.None);
        var one = await Provider.FindColumnsAsync(Profile(db), null, "%TAX_ID%", null, 1, CancellationToken.None);
        var money = await Provider.FindColumnsAsync(Profile(db), null, "BALANCE", null, 10, CancellationToken.None);

        Assert.Equal(["dbo.SUPPLIERS", "SALES.CUSTOMERS"], all.Select(m => $"{m.Schema}.{m.Table}"));
        Assert.Equal("varchar(20)", all[0].DataType);
        var customer = Assert.Single(sales);
        Assert.Equal(new ColumnMatch("SALES", "CUSTOMERS", "TAX_ID", "nvarchar(14)"), customer);
        Assert.Single(one);
        Assert.Equal("decimal(10,2)", Assert.Single(money).DataType);
    }

    [LocalDbFact]
    public async Task FindColumns_IncludesViewColumns()
    {
        await using var db = await TempDatabase.CreateAsync();
        await db.RunAsync("CREATE VIEW dbo.V_ITEMS AS SELECT ID, NAME AS ITEM_LABEL FROM dbo.ITEMS");

        var found = await Provider.FindColumnsAsync(Profile(db), null, "%LABEL%", null, 10, CancellationToken.None);

        Assert.Equal("V_ITEMS", Assert.Single(found).Table);
    }

    [LocalDbFact]
    public async Task GetSource_ReadsViewAndProcedureAndResolvesTheDefaultSchema()
    {
        await using var db = await TempDatabase.CreateAsync();
        await db.RunAsync("CREATE VIEW dbo.V_ITEMS AS\r\nSELECT ID, NAME\r\nFROM dbo.ITEMS");
        await db.RunAsync("CREATE PROCEDURE dbo.P_COUNT AS\r\nBEGIN\r\n  SELECT COUNT(*) FROM dbo.ITEMS;\r\nEND");

        var view = await Provider.GetSourceAsync(Profile(db), null, "V_ITEMS", CancellationToken.None);
        var procedure = await Provider.GetSourceAsync(Profile(db), null, "dbo.P_COUNT", CancellationToken.None);

        Assert.NotNull(view);
        Assert.Equal("VIEW", view.Type);
        Assert.Equal("dbo", view.Schema);
        Assert.False(view.IsEncrypted);
        Assert.Equal(3, view.Lines.Count);
        Assert.Contains("FROM dbo.ITEMS", view.Lines[2]);
        Assert.NotNull(procedure);
        Assert.Equal("PROCEDURE", procedure.Type);
        Assert.Equal(4, procedure.Lines.Count);
    }

    [LocalDbFact]
    public async Task GetSource_ReportsEncryptedModulesAndMissingObjects()
    {
        await using var db = await TempDatabase.CreateAsync();
        await db.RunAsync("CREATE PROCEDURE dbo.P_SECRET WITH ENCRYPTION AS SELECT 1");

        var encrypted = await Provider.GetSourceAsync(Profile(db), null, "P_SECRET", CancellationToken.None);
        var missing = await Provider.GetSourceAsync(Profile(db), null, "P_NOPE", CancellationToken.None);
        var table = await Provider.GetSourceAsync(Profile(db), null, "ITEMS", CancellationToken.None);

        Assert.NotNull(encrypted);
        Assert.True(encrypted.IsEncrypted);
        Assert.Empty(encrypted.Lines);
        Assert.Null(missing);
        Assert.Null(table);
    }
}