namespace Doorman.Gateway.Tests;

using System.Globalization;
using Doorman.Core;

/// <summary>
/// Editing in the Console grid (phase 4.2), without a database: which columns can be edited and why not, the SQL generated
/// per dialect (composite keys, quoting, NULL, typed pt-BR values, parameters only), the checks before saving and
/// "Copiar como INSERT".
/// </summary>
public sealed class ConsoleEditTests
{
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");
    private static readonly Guid ConnectionId = Guid.NewGuid();

    private static ColumnDescription Column(string name, string type, int? length = null, int? scale = null) =>
        new() { Name = name, DataType = type, Length = length, Scale = scale, IsNullable = true };

    /// <summary>ITENS(PEDIDO, LINHA, PRODUTO, QTD, PRECO, ENTREGA, ATIVO, OBS) with a two-column key, per dialect.</summary>
    private static TableDescription Items(DatabaseKind kind) => kind switch
    {
        DatabaseKind.SqlServer => new TableDescription
        {
            Schema = "dbo",
            Name = "Itens]X",
            Type = "TABLE",
            Columns =
            [
                Column("PEDIDO", "int"), Column("LINHA", "smallint"), Column("PRODUTO", "nvarchar", 50), Column("QTD", "int"),
                Column("PRECO", "decimal"), Column("ENTREGA", "datetime2"), Column("ATIVO", "bit"), Column("OBS", "nvarchar", -1),
            ],
            PrimaryKey = ["PEDIDO", "LINHA"],
        },
        DatabaseKind.PostgreSql => new TableDescription
        {
            Schema = "vendas",
            Name = "itens",
            Type = "TABLE",
            Columns =
            [
                Column("pedido", "uuid"), Column("linha", "integer"), Column("produto", "character varying(50)"), Column("qtd", "integer"),
                Column("preco", "numeric(10,2)"), Column("entrega", "timestamp without time zone"), Column("ativo", "boolean"), Column("obs", "bytea"),
            ],
            PrimaryKey = ["pedido", "linha"],
        },
        _ => new TableDescription
        {
            Schema = "VENDAS",
            Name = "ITENS",
            Type = "TABLE",
            Columns =
            [
                Column("PEDIDO", "NUMBER", scale: 0), Column("LINHA", "NUMBER", scale: 0), Column("PRODUTO", "VARCHAR2", 50), Column("QTD", "NUMBER", scale: 0),
                Column("PRECO", "NUMBER", scale: 2), Column("ENTREGA", "DATE"), Column("ATIVO", "NUMBER", scale: 0), Column("OBS", "CLOB"),
            ],
            PrimaryKey = ["PEDIDO", "LINHA"],
        },
    };

    private static QueryResult Result(TableDescription table, params object?[][] rows) => new()
    {
        Columns = table.Columns.Select(column => new ColumnInfo(column.Name, column.DataType)).ToArray(),
        Rows = rows,
    };

    private static readonly ConsoleEditSource Star = new("ITENS", [ConsoleEditSourceItem.Star]);

    private static ConsoleEditPlan Plan(
        DatabaseKind kind,
        QueryResult result,
        ConsoleEditSource? source = null,
        TableDescription? table = null,
        IReadOnlyDictionary<string, ConsoleColumnFlags>? flags = null) =>
        ConsoleEditPlanner.Plan(
            ConnectionId, kind, source ?? Star, table ?? Items(kind), flags ?? new Dictionary<string, ConsoleColumnFlags>(), result);

    private static object?[] OracleRow(long pedido, long linha, string produto) =>
        [(decimal)pedido, (decimal)linha, produto, 2m, 10.5m, new DateTime(2026, 1, 31, 10, 0, 0), 1m, "obs"];

    [Fact]
    public void Oracle_update_insert_delete_with_a_composite_key()
    {
        var table = Items(DatabaseKind.Oracle);
        var data = Result(table, OracleRow(7, 1, "caneta"), OracleRow(7, 2, "lápis"), OracleRow(8, 1, "borracha"));
        var plan = Plan(DatabaseKind.Oracle, data);
        Assert.True(plan.CanEdit, plan.Refusal.ToString());
        Assert.Equal([0, 1], plan.Key);

        var build = ConsoleEditSql.Build(
            plan,
            data,
            [
                new ConsoleRowChange(ConsoleChangeKind.Insert, 0, [new(0, "9"), new(1, "1"), new(2, "régua"), new(4, "1234,5")]),
                new ConsoleRowChange(ConsoleChangeKind.Update, 1, [new(2, "lápis 2B"), new(4, null), new(5, "01/02/2026 08:30")]),
                new ConsoleRowChange(ConsoleChangeKind.Delete, 2, []),
            ],
            PtBr);

        Assert.True(build.IsValid, string.Join(", ", build.Errors));
        var batch = build.Batch!;
        Assert.Equal(
            [
                "DELETE FROM \"VENDAS\".\"ITENS\" WHERE \"PEDIDO\" = :p1 AND \"LINHA\" = :p2",
                "UPDATE \"VENDAS\".\"ITENS\" SET \"PRODUTO\" = :p3, \"PRECO\" = :p4, \"ENTREGA\" = :p5 WHERE \"PEDIDO\" = :p6 AND \"LINHA\" = :p7",
                "INSERT INTO \"VENDAS\".\"ITENS\" (\"PEDIDO\", \"LINHA\", \"PRODUTO\", \"PRECO\") VALUES (:p8, :p9, :p10, :p11)",
            ],
            batch.Statements.Select(statement => statement.Text));
        Assert.Equal([StatementKind.Delete, StatementKind.Update, StatementKind.Insert], batch.Statements.Select(statement => statement.Kind));

        // Deletes, then updates, then inserts; each statement knows its change.
        Assert.Equal([2, 1, 0], batch.Changes);
        Assert.Equal((1, 1, 1), (batch.Updates, batch.Inserts, batch.Deletes));

        // Keys from the result held by the app, values typed: never text in the SQL.
        Assert.Equal(8m, batch.Parameters["p1"]);
        Assert.Equal(1m, batch.Parameters["p2"]);
        Assert.Equal("lápis 2B", batch.Parameters["p3"]);
        Assert.Null(batch.Parameters["p4"]);
        Assert.Equal(new DateTime(2026, 2, 1, 8, 30, 0), batch.Parameters["p5"]);
        Assert.Equal(7m, batch.Parameters["p6"]);
        Assert.Equal(2m, batch.Parameters["p7"]);
        Assert.Equal(9L, batch.Parameters["p8"]);
        Assert.Equal(1234.5m, batch.Parameters["p11"]);
        Assert.DoesNotContain("régua", batch.Sql, StringComparison.Ordinal);
        Assert.EndsWith(";", batch.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Sql_server_quotes_with_brackets_and_doubles_the_closing_one()
    {
        var table = Items(DatabaseKind.SqlServer);
        var data = Result(table, [3L, 1L, "caneta", 2L, 1.5m, new DateTime(2026, 1, 1), true, "x"]);
        var plan = Plan(DatabaseKind.SqlServer, data);

        var build = ConsoleEditSql.Build(plan, data, [new ConsoleRowChange(ConsoleChangeKind.Update, 0, [new(6, "false"), new(3, null)])], PtBr);

        Assert.True(build.IsValid, string.Join(", ", build.Errors));
        var statement = Assert.Single(build.Batch!.Statements);
        Assert.Equal("UPDATE [dbo].[Itens]]X] SET [QTD] = @p1, [ATIVO] = @p2 WHERE [PEDIDO] = @p3 AND [LINHA] = @p4", statement.Text);
        Assert.Equal(false, build.Batch.Parameters["p2"]);
        Assert.Equal(3L, build.Batch.Parameters["p3"]);
    }

    [Fact]
    public void Empty_text_in_a_number_column_is_refused_and_only_text_keeps_it()
    {
        Assert.False(ConsoleEditValues.TryParse("", ConsoleValueKind.Integer, PtBr, out _, out var problem));
        Assert.Equal(ConsoleEditErrorKind.InvalidInteger, problem);
        Assert.True(ConsoleEditValues.TryParse("", ConsoleValueKind.Text, PtBr, out var empty, out _));
        Assert.Equal("", empty);
        Assert.True(ConsoleEditValues.TryParse(null, ConsoleValueKind.Integer, PtBr, out var none, out _));
        Assert.Null(none);
    }

    [Fact]
    public void PostgreSql_casts_text_bound_to_other_types_and_quotes_with_double_quotes()
    {
        var table = Items(DatabaseKind.PostgreSql);
        var id = "0f8fad5b-d9cb-469f-a165-70867728950e";
        var data = Result(table, [id, 1L, "caneta", 2L, 3.5m, new DateTime(2026, 1, 1), true, "<binary 3 bytes>"]);
        var plan = Plan(DatabaseKind.PostgreSql, data);
        Assert.True(plan.CanEdit, plan.Refusal.ToString());
        Assert.Equal(ConsoleColumnLock.Binary, plan.Columns[7].Lock);

        var build = ConsoleEditSql.Build(
            plan,
            data,
            [
                new ConsoleRowChange(ConsoleChangeKind.Update, 0, [new(4, "7,25")]),
                new ConsoleRowChange(ConsoleChangeKind.Insert, 0, [new(0, "1b4e28ba-2fa1-11d2-883f-0016d3cca427"), new(1, "2"), new(6, "1")]),
            ],
            PtBr);

        Assert.True(build.IsValid, string.Join(", ", build.Errors));
        Assert.Equal(
            [
                "UPDATE \"vendas\".\"itens\" SET \"preco\" = @p1 WHERE \"pedido\" = CAST(@p2 AS uuid) AND \"linha\" = @p3",
                "INSERT INTO \"vendas\".\"itens\" (\"pedido\", \"linha\", \"ativo\") VALUES (CAST(@p4 AS uuid), @p5, @p6)",
            ],
            build.Batch!.Statements.Select(statement => statement.Text));
        Assert.Equal(7.25m, build.Batch.Parameters["p1"]);
        Assert.Equal(id, build.Batch.Parameters["p2"]);
        Assert.Equal(true, build.Batch.Parameters["p6"]);
    }

    [Fact]
    public void Values_are_typed_in_pt_br_before_saving()
    {
        Assert.True(ConsoleEditValues.TryParse("31/12/2026 23:59:58,5".Replace(',', '.'), ConsoleValueKind.DateTime, PtBr, out var moment, out _));
        Assert.Equal(new DateTime(2026, 12, 31, 23, 59, 58, 500), moment);
        Assert.True(ConsoleEditValues.TryParse("31/12/2026 00:00:00", ConsoleValueKind.Date, PtBr, out var day, out _));
        Assert.Equal(new DateTime(2026, 12, 31), day);
        Assert.True(ConsoleEditValues.TryParse("2026-12-31 10:00:00", ConsoleValueKind.DateTimeUtc, PtBr, out var utc, out _));
        Assert.Equal(DateTimeKind.Utc, ((DateTime)utc!).Kind);
        Assert.True(ConsoleEditValues.TryParse("31/12/2026 10:00:00 -03:00", ConsoleValueKind.DateTimeOffset, PtBr, out var offset, out _));
        Assert.Equal(TimeSpan.FromHours(-3), ((DateTimeOffset)offset!).Offset);
        Assert.True(ConsoleEditValues.TryParse("-12,75", ConsoleValueKind.Decimal, PtBr, out var number, out _));
        Assert.Equal(-12.75m, number);
        Assert.True(ConsoleEditValues.TryParse("12.75", ConsoleValueKind.Decimal, PtBr, out number, out _));
        Assert.Equal(12.75m, number);
        Assert.True(ConsoleEditValues.TryParse("1,5E3", ConsoleValueKind.Float, PtBr, out var real, out _));
        Assert.Equal(1500d, real);
        Assert.True(ConsoleEditValues.TryParse("99999999999999999999", ConsoleValueKind.Integer, PtBr, out var big, out _));
        Assert.Equal(99999999999999999999m, big);
        Assert.True(ConsoleEditValues.TryParse("08:30", ConsoleValueKind.Time, PtBr, out var time, out _));
        Assert.Equal(new TimeSpan(8, 30, 0), time);

        Assert.False(ConsoleEditValues.TryParse("1.234,5", ConsoleValueKind.Integer, PtBr, out _, out var problem));
        Assert.Equal(ConsoleEditErrorKind.InvalidInteger, problem);
        Assert.False(ConsoleEditValues.TryParse("1.234,5", ConsoleValueKind.Decimal, PtBr, out _, out problem));
        Assert.Equal(ConsoleEditErrorKind.InvalidNumber, problem);
        Assert.False(ConsoleEditValues.TryParse("31/02/2026", ConsoleValueKind.DateTime, PtBr, out _, out problem));
        Assert.Equal(ConsoleEditErrorKind.InvalidDate, problem);
        Assert.False(ConsoleEditValues.TryParse("31/12/2026 10:00", ConsoleValueKind.Date, PtBr, out _, out problem));
        Assert.Equal(ConsoleEditErrorKind.InvalidDate, problem);
        Assert.False(ConsoleEditValues.TryParse("sim", ConsoleValueKind.Boolean, PtBr, out _, out problem));
        Assert.Equal(ConsoleEditErrorKind.InvalidBoolean, problem);
        Assert.False(ConsoleEditValues.TryParse("25:00", ConsoleValueKind.Time, PtBr, out _, out problem));
        Assert.Equal(ConsoleEditErrorKind.InvalidTime, problem);
    }

    [Fact]
    public void Bad_changes_are_refused_with_the_change_and_column()
    {
        var table = Items(DatabaseKind.Oracle);
        var data = Result(table, OracleRow(7, 1, new string('x', 1_200)), OracleRow(7, 2, "a\nb"));
        var plan = Plan(DatabaseKind.Oracle, data);

        var build = ConsoleEditSql.Build(
            plan,
            data,
            [
                new ConsoleRowChange(ConsoleChangeKind.Update, 0, [new(3, "dois"), new(7, "texto")]),
                new ConsoleRowChange(ConsoleChangeKind.Update, 0, [new(2, "x")]),
                new ConsoleRowChange(ConsoleChangeKind.Delete, 5, []),
                new ConsoleRowChange(ConsoleChangeKind.Insert, 0, []),
                new ConsoleRowChange(ConsoleChangeKind.Update, 1, [new(2, "ab"), new(5, "ontem")]),
            ],
            PtBr);

        Assert.False(build.IsValid);
        Assert.Null(build.Batch);
        Assert.Equal(
            [
                new ConsoleEditError(0, 3, ConsoleEditErrorKind.InvalidInteger),
                new ConsoleEditError(0, 7, ConsoleEditErrorKind.NotEditable),
                new ConsoleEditError(1, -1, ConsoleEditErrorKind.DuplicateChange),
                new ConsoleEditError(2, -1, ConsoleEditErrorKind.RowNotFound),
                new ConsoleEditError(3, -1, ConsoleEditErrorKind.EmptyInsert),
                new ConsoleEditError(4, 2, ConsoleEditErrorKind.LongValue),
                new ConsoleEditError(4, 5, ConsoleEditErrorKind.InvalidDate),
            ],
            build.Errors);
    }

    [Fact]
    public void A_cell_cut_on_screen_is_not_edited_from_its_display()
    {
        var table = Items(DatabaseKind.Oracle);
        var data = Result(table, OracleRow(7, 1, new string('x', ConsoleBridge.MaxCellDisplay + 1)));
        var plan = Plan(DatabaseKind.Oracle, data);

        var build = ConsoleEditSql.Build(plan, data, [new ConsoleRowChange(ConsoleChangeKind.Update, 0, [new(2, "curto")])], PtBr);

        Assert.Equal(new ConsoleEditError(0, 2, ConsoleEditErrorKind.LongValue), Assert.Single(build.Errors));
    }

    [Fact]
    public void Nothing_is_built_when_the_plan_refuses()
    {
        var table = Items(DatabaseKind.Oracle) with { PrimaryKey = [] };
        var data = Result(table, OracleRow(7, 1, "a"));
        var plan = Plan(DatabaseKind.Oracle, data, table: table);

        var build = ConsoleEditSql.Build(plan, data, [new ConsoleRowChange(ConsoleChangeKind.Delete, 0, [])], PtBr);

        Assert.Equal(ConsoleEditRefusal.NoPrimaryKey, plan.Refusal);
        Assert.Equal(ConsoleEditErrorKind.NotEditable, Assert.Single(build.Errors).Kind);
    }

    [Fact]
    public void Refuses_without_the_whole_key_in_the_result()
    {
        var table = Items(DatabaseKind.Oracle);
        var data = new QueryResult
        {
            Columns = [new ColumnInfo("PEDIDO", "NUMBER"), new ColumnInfo("PRODUTO", "VARCHAR2")],
            Rows = [[7m, "a"]],
        };

        var plan = Plan(DatabaseKind.Oracle, data, new ConsoleEditSource("ITENS", [Bare("PEDIDO"), Bare("produto")]));

        Assert.Equal(ConsoleEditRefusal.KeyNotInResult, plan.Refusal);
        Assert.Equal("LINHA", plan.RefusalColumn);
        Assert.False(plan.CanEdit);
        Assert.True(plan.CanCopyInsert);
        Assert.Equal("PRODUTO", plan.Columns[1].BaseName);
    }

    [Fact]
    public void A_key_only_reached_through_an_alias_of_something_else_is_not_trusted()
    {
        var table = Items(DatabaseKind.Oracle);
        var data = new QueryResult
        {
            Columns = [new ColumnInfo("PEDIDO", "NUMBER"), new ColumnInfo("LINHA", "NUMBER")],
            Rows = [[7m, 1m]],
        };

        // SELECT QTD AS PEDIDO, LINHA: the result has a column named PEDIDO, but it holds QTD.
        var plan = Plan(DatabaseKind.Oracle, data, new ConsoleEditSource("ITENS", [Bare("QTD", alias: "PEDIDO"), Bare("LINHA")]));

        Assert.Equal(ConsoleEditRefusal.KeyNotInResult, plan.Refusal);
        Assert.Equal("PEDIDO", plan.RefusalColumn);
        Assert.Equal("QTD", plan.Columns[0].BaseName);

        // SELECT PEDIDO + 0 AS PEDIDO, LINHA: an expression.
        plan = Plan(DatabaseKind.Oracle, data, new ConsoleEditSource("ITENS", [ConsoleEditSourceItem.Expression with { Alias = "PEDIDO" }, Bare("LINHA")]));
        Assert.Equal(ConsoleEditRefusal.KeyNotInResult, plan.Refusal);
        Assert.Equal(ConsoleColumnLock.Expression, plan.Columns[0].Lock);
    }

    [Fact]
    public void A_masked_key_needs_a_reveal_and_masked_columns_are_locked()
    {
        var table = Items(DatabaseKind.Oracle);
        var data = Result(table, OracleRow(7, 1, "a")) with { MaskedColumns = ["PRODUTO"] };
        var plan = Plan(DatabaseKind.Oracle, data);
        Assert.True(plan.CanEdit);
        Assert.Equal(ConsoleColumnLock.Masked, plan.Columns[2].Lock);

        var build = ConsoleEditSql.Build(plan, data, [new ConsoleRowChange(ConsoleChangeKind.Update, 0, [new(2, "***")])], PtBr);
        Assert.Equal(new ConsoleEditError(0, 2, ConsoleEditErrorKind.NotEditable), Assert.Single(build.Errors));

        plan = Plan(DatabaseKind.Oracle, data with { MaskedColumns = ["LINHA"] });
        Assert.Equal(ConsoleEditRefusal.KeyMasked, plan.Refusal);
        Assert.Equal("LINHA", plan.RefusalColumn);
    }

    [Fact]
    public void Types_and_catalog_flags_lock_columns()
    {
        var table = new TableDescription
        {
            Schema = "dbo",
            Name = "T",
            Type = "TABLE",
            Columns =
            [
                Column("ID", "int"), Column("TOTAL", "decimal"), Column("VERSAO", "timestamp"), Column("FOTO", "varbinary", -1),
                Column("HASH", "binary", 16), Column("TEXTO", "nvarchar", -1), Column("LUGAR", "geography"), Column("CODIGO", "uniqueidentifier"),
            ],
            PrimaryKey = ["ID"],
        };
        var data = Result(table, [1L, 2m, "<binary 8 bytes>", "<binary 3 bytes>", "<binary 16 bytes>", "t", "POINT", "x"]);
        var flags = new Dictionary<string, ConsoleColumnFlags>
        {
            ["ID"] = new(IsIdentity: true, IsComputed: false),
            ["TOTAL"] = new(IsIdentity: false, IsComputed: true),
        };

        var plan = Plan(DatabaseKind.SqlServer, data, new ConsoleEditSource("T", [ConsoleEditSourceItem.Star]), table, flags);

        Assert.True(plan.CanEdit, plan.Refusal.ToString());
        Assert.Equal(
            [
                ConsoleColumnLock.Identity, ConsoleColumnLock.Computed, ConsoleColumnLock.RowVersion, ConsoleColumnLock.Lob,
                ConsoleColumnLock.Binary, ConsoleColumnLock.Lob, ConsoleColumnLock.UnsupportedType, ConsoleColumnLock.None,
            ],
            plan.Columns.Select(column => column.Lock));
        Assert.Equal([true, true, true, false, false, false, false, false], plan.Columns.Select(column => column.Generated));

        // Identity left to the database: the INSERT has only the columns typed, and the identity cannot be typed.
        var build = ConsoleEditSql.Build(plan, data, [new ConsoleRowChange(ConsoleChangeKind.Insert, 0, [new(0, "5"), new(7, "x")])], PtBr);
        Assert.Equal(new ConsoleEditError(0, 0, ConsoleEditErrorKind.NotEditable), Assert.Single(build.Errors));
        build = ConsoleEditSql.Build(plan, data, [new ConsoleRowChange(ConsoleChangeKind.Insert, 0, [new(7, "0f8fad5b-d9cb-469f-a165-70867728950e")])], PtBr);
        Assert.Equal("INSERT INTO [dbo].[T] ([CODIGO]) VALUES (@p1)", Assert.Single(build.Batch!.Statements).Text);
    }

    [Fact]
    public void Views_floating_keys_and_misaligned_columns_are_refused()
    {
        var table = Items(DatabaseKind.Oracle);
        var data = Result(table, OracleRow(7, 1, "a"));
        Assert.Equal(ConsoleEditRefusal.View, Plan(DatabaseKind.Oracle, data, table: table with { Type = "VIEW" }).Refusal);

        var floating = table with { Columns = [Column("PEDIDO", "BINARY_DOUBLE"), .. table.Columns.Skip(1)] };
        var plan = Plan(DatabaseKind.Oracle, data, table: floating);
        Assert.Equal(ConsoleEditRefusal.KeyType, plan.Refusal);

        var narrow = data with { Columns = data.Columns.Take(3).ToArray() };
        Assert.Equal(ConsoleEditRefusal.ColumnsMismatch, Plan(DatabaseKind.Oracle, narrow).Refusal);
    }

    [Fact]
    public void MySql_quotes_with_backticks_and_keeps_generated_columns_out()
    {
        var table = new TableDescription
        {
            Schema = "vendas",
            Name = "it`ens",
            Type = "TABLE",
            Columns =
            [
                Column("Id", "bigint unsigned"), Column("produto", "varchar(50)"), Column("preco", "decimal(10,2) unsigned"),
                Column("entrega", "datetime(6)"), Column("duracao", "time"), Column("total", "decimal(12,2)"), Column("obs", "longtext"),
                Column("foto", "blob"), Column("tipo", "enum('a','b')"), Column("local", "point"),
            ],
            PrimaryKey = ["Id"],
        };
        var data = Result(
            table,
            [7L, "d'\\água", 1.5m, new DateTime(2026, 1, 2, 3, 4, 5).AddTicks(1234567), new TimeSpan(-26, -3, -4), 3m, "x", "<binary 1 bytes>", "a", "<binary 9 bytes>"]);
        var flags = new Dictionary<string, ConsoleColumnFlags> { ["Id"] = new(true, false), ["total"] = new(false, true) };

        // Names ignore case, quoted or not.
        var source = new ConsoleEditSource("it", [.. table.Columns.Select(column => Bare(column.Name.ToUpperInvariant(), quoted: true))]);
        var plan = Plan(DatabaseKind.MySql, data, source, table, flags);

        Assert.True(plan.CanEdit, plan.Refusal.ToString());
        Assert.Equal(ConsoleColumnLock.Identity, plan.Columns[0].Lock);
        Assert.Equal(ConsoleColumnLock.Computed, plan.Columns[5].Lock);
        Assert.Equal(ConsoleColumnLock.Lob, plan.Columns[6].Lock);
        Assert.Equal(ConsoleColumnLock.Lob, plan.Columns[7].Lock);
        Assert.Equal(ConsoleColumnLock.None, plan.Columns[8].Lock);
        Assert.Equal(ConsoleColumnLock.UnsupportedType, plan.Columns[9].Lock);

        var build = ConsoleEditSql.Build(plan, data, [new ConsoleRowChange(ConsoleChangeKind.Update, 0, [new(2, "7,25")])], PtBr);
        Assert.True(build.IsValid, string.Join(", ", build.Errors));
        var statement = Assert.Single(build.Batch!.Statements);
        Assert.Equal("UPDATE `vendas`.`it``ens` SET `preco` = @p1 WHERE `Id` = @p2", statement.Text);

        Assert.Equal(
            "INSERT INTO `vendas`.`it``ens` (`produto`, `preco`, `entrega`, `duracao`, `tipo`) " +
            "VALUES ('d''\\\\água', 1.5, TIMESTAMP '2026-01-02 03:04:05.123456', '-26:03:04', 'a');\r\n",
            ConsoleEditSql.CopyAsInsert(plan, data, 0, 0));
    }

    [Fact]
    public void Unquoted_names_are_folded_like_the_server()
    {
        var pg = Items(DatabaseKind.PostgreSql);
        var data = new QueryResult
        {
            Columns = [new ColumnInfo("pedido", "uuid"), new ColumnInfo("linha", "int4"), new ColumnInfo("Qtd", "int4")],
            Rows = [["x", 1L, 2L]],
        };

        var plan = Plan(DatabaseKind.PostgreSql, data, new ConsoleEditSource("itens", [Bare("PEDIDO"), Bare("Linha"), Bare("qtd", alias: "Qtd", quoted: false)]), pg);
        Assert.True(plan.CanEdit, plan.Refusal.ToString());

        // A quoted name keeps its case: "Linha" is not the column linha.
        plan = Plan(DatabaseKind.PostgreSql, data, new ConsoleEditSource("itens", [Bare("pedido"), Bare("Linha", quoted: true), Bare("qtd")]), pg);
        Assert.Equal(ConsoleEditRefusal.KeyNotInResult, plan.Refusal);
    }

    [Fact]
    public void Copy_as_insert_writes_literals_per_dialect()
    {
        var oracle = Items(DatabaseKind.Oracle);
        var data = Result(oracle, [7m, 1m, "d'água", 2m, 10.5m, new DateTime(2026, 1, 31, 10, 0, 0), null, "obs"]) with { MaskedColumns = ["QTD"] };
        var plan = Plan(DatabaseKind.Oracle, data);

        Assert.Equal(
            "INSERT INTO \"VENDAS\".\"ITENS\" (\"PEDIDO\", \"LINHA\", \"PRODUTO\", \"PRECO\", \"ENTREGA\", \"ATIVO\") " +
            "VALUES (7, 1, 'd''água', 10.5, TIMESTAMP '2026-01-31 10:00:00', NULL);\r\n",
            ConsoleEditSql.CopyAsInsert(plan, data, 0, 0));

        var sqlServer = Items(DatabaseKind.SqlServer);
        var rows = Result(sqlServer, [3L, 1L, "caneta", 2L, 1.5m, new DateTime(2026, 1, 1, 0, 0, 0, 250), true, "x"], [4L, 1L, "lápis", 1L, 2m, null, false, null]);
        var text = ConsoleEditSql.CopyAsInsert(Plan(DatabaseKind.SqlServer, rows), rows, 0, 1);
        Assert.Equal(
            "INSERT INTO [dbo].[Itens]]X] ([PEDIDO], [LINHA], [PRODUTO], [QTD], [PRECO], [ENTREGA], [ATIVO]) VALUES (3, 1, N'caneta', 2, 1.5, '2026-01-01T00:00:00.25', 1);\r\n" +
            "INSERT INTO [dbo].[Itens]]X] ([PEDIDO], [LINHA], [PRODUTO], [QTD], [PRECO], [ENTREGA], [ATIVO]) VALUES (4, 1, N'lápis', 1, 2, NULL, 0);\r\n",
            text);

        var pg = Items(DatabaseKind.PostgreSql);
        var pgRows = Result(pg, ["0f8fad5b-d9cb-469f-a165-70867728950e", 1L, "x", 1L, 1m, new DateTime(2026, 1, 1), true, "<binary 1 bytes>"]);
        Assert.Equal(
            "INSERT INTO \"vendas\".\"itens\" (\"pedido\", \"linha\", \"produto\", \"qtd\", \"preco\", \"entrega\", \"ativo\") " +
            "VALUES ('0f8fad5b-d9cb-469f-a165-70867728950e', 1, 'x', 1, 1, TIMESTAMP '2026-01-01 00:00:00', TRUE);\r\n",
            ConsoleEditSql.CopyAsInsert(Plan(DatabaseKind.PostgreSql, pgRows), pgRows, 0, 0));
    }

    private static ConsoleEditSourceItem Bare(string column, string? alias = null, bool quoted = false) => new(false, column, quoted, alias);
}
