using Doorman.Core;

namespace Doorman.SqlAnalysis.Tests;

/// <summary>
/// Statements in the Console editor, per dialect, with the analyzer's own splitter: spans, "the statement under the cursor",
/// what F5/Ctrl+Enter run, and where a database error lands in the editor.
/// </summary>
public sealed class StatementLocatorTests
{
    private static string[] Texts(string sql, DatabaseKind dialect) =>
        StatementLocator.Split(sql, dialect).Select(span => sql.Substring(span.Start, span.Length)).ToArray();

    private static string? Current(string sqlWithCursor, DatabaseKind dialect)
    {
        var cursor = sqlWithCursor.IndexOf('|', StringComparison.Ordinal);
        var sql = sqlWithCursor.Remove(cursor, 1);
        return StatementLocator.ForRun(sql, dialect, cursor, cursor, cursor, currentOnly: true)?.Text;
    }

    [Fact]
    public void Oracle_splits_on_semicolons_and_slash_lines_and_keeps_blocks_whole()
    {
        const string sql = """
            SELECT 1 FROM DUAL;
            UPDATE T SET A = ';' WHERE B = 1
            /
            BEGIN
              X := 1;
              Y := 2;
            END;
            /
            SELECT 'a;b' FROM DUAL
            """;

        Assert.Equal(
            ["SELECT 1 FROM DUAL", "UPDATE T SET A = ';' WHERE B = 1", "BEGIN\n  X := 1;\n  Y := 2;\nEND;", "SELECT 'a;b' FROM DUAL"],
            Texts(sql.ReplaceLineEndings("\n"), DatabaseKind.Oracle));
    }

    [Fact]
    public void Sql_server_splits_on_semicolons_and_GO_and_keeps_procedural_batches_whole()
    {
        const string sql = "SELECT 1;\nSELECT [a;b] FROM T\nGO\nDECLARE @x INT = 1;\nSELECT @x;\nGO\nUPDATE T SET A = 1";

        Assert.Equal(
            ["SELECT 1", "SELECT [a;b] FROM T", "DECLARE @x INT = 1;\nSELECT @x;", "UPDATE T SET A = 1"],
            Texts(sql, DatabaseKind.SqlServer));
    }

    [Fact]
    public void PostgreSql_keeps_dollar_quoted_bodies_whole()
    {
        const string sql = "SELECT 1;\nDO $$ BEGIN PERFORM 1; PERFORM 2; END $$;\nSELECT E'a\\';b'";

        Assert.Equal(
            ["SELECT 1", "DO $$ BEGIN PERFORM 1; PERFORM 2; END $$", "SELECT E'a\\';b'"],
            Texts(sql, DatabaseKind.PostgreSql));
    }

    [Theory]
    [InlineData(DatabaseKind.Oracle, "SELECT 1 FROM DUAL;\nSELECT 2| FROM DUAL;\nSELECT 3 FROM DUAL", "SELECT 2 FROM DUAL")]
    [InlineData(DatabaseKind.Oracle, "SELECT 1 FROM DUAL;|\nSELECT 2 FROM DUAL", "SELECT 1 FROM DUAL")]
    [InlineData(DatabaseKind.Oracle, "|SELECT 1 FROM DUAL;\nSELECT 2 FROM DUAL", "SELECT 1 FROM DUAL")]
    [InlineData(DatabaseKind.Oracle, "BEGIN\n  X := 1;|\n  Y := 2;\nEND;\n/\nSELECT 1 FROM DUAL", "BEGIN\n  X := 1;\n  Y := 2;\nEND;")]
    [InlineData(DatabaseKind.SqlServer, "SELECT 1\nGO\nSELECT| 2\nGO", "SELECT 2")]
    [InlineData(DatabaseKind.SqlServer, "SELECT 1;\nSELECT 2;\n|", "SELECT 2")]
    [InlineData(DatabaseKind.SqlServer, "DECLARE @x INT;\nSET @x = 1;|\nSELECT @x", "DECLARE @x INT;\nSET @x = 1;\nSELECT @x")]
    [InlineData(DatabaseKind.PostgreSql, "SELECT 1;\n\n|\n\nSELECT 2;", "SELECT 2")]
    [InlineData(DatabaseKind.PostgreSql, "SELECT 'x;|y'; SELECT 2", "SELECT 'x;y'")]
    [InlineData(DatabaseKind.PostgreSql, "SELECT 1;\nSELECT 2;\n\n\n|", "SELECT 2")]
    public void Statement_under_the_cursor(DatabaseKind dialect, string sqlWithCursor, string expected)
    {
        Assert.Equal(expected, Current(sqlWithCursor, dialect));
    }

    [Fact]
    public void A_selection_runs_as_it_is_and_F5_runs_everything()
    {
        const string sql = "SELECT 1;\nSELECT 2;\nSELECT 3";
        var start = sql.IndexOf("SELECT 2", StringComparison.Ordinal);

        var selection = StatementLocator.ForRun(sql, DatabaseKind.PostgreSql, start, start + 8, start, currentOnly: true)!;
        var all = StatementLocator.ForRun(sql, DatabaseKind.PostgreSql, 3, 3, 3, currentOnly: false)!;
        var reversed = StatementLocator.ForRun(sql, DatabaseKind.PostgreSql, start + 8, start, start, currentOnly: false)!;

        Assert.Equal(("SELECT 2", start), (selection.Text, selection.Offset));
        Assert.Equal((sql, 0), (all.Text, all.Offset));
        Assert.Equal("SELECT 2", reversed.Text);
        Assert.Null(StatementLocator.ForRun("  \n ", DatabaseKind.Oracle, 0, 0, 0, currentOnly: false));
    }

    [Fact]
    public void Text_that_cannot_be_split_runs_whole_so_the_analyzer_reports_it()
    {
        const string sql = "SELECT 'unterminated FROM T";

        Assert.Empty(StatementLocator.Split(sql, DatabaseKind.Oracle));
        Assert.Equal(sql, StatementLocator.ForRun(sql, DatabaseKind.Oracle, 5, 5, 5, currentOnly: true)!.Text);
    }

    [Fact]
    public void Spans_line_up_with_the_analyzer_statements()
    {
        const string sql = "  SELECT 1 FROM DUAL ;\n\n ; \nINSERT INTO T VALUES (1)\n/\n";
        var analysis = new SqlAnalyzer().Analyze(sql, DatabaseKind.Oracle);
        var spans = StatementLocator.Split(sql, DatabaseKind.Oracle);

        Assert.Equal(analysis.Statements.Count, spans.Count);
        for (var i = 0; i < spans.Count; i++)
        {
            Assert.Equal(analysis.Statements[i].Text, sql.Substring(spans[i].Start, spans[i].Length));
        }
    }

    [Fact]
    public void Positions_are_one_based_for_every_line_ending()
    {
        Assert.Equal(new TextPosition(1, 1), StatementLocator.PositionOf("abc", 0));
        Assert.Equal(new TextPosition(2, 2), StatementLocator.PositionOf("a\r\nbc", 4));
        Assert.Equal(new TextPosition(3, 1), StatementLocator.PositionOf("a\nb\rc", 4));
    }

    [Fact]
    public void Database_errors_land_on_the_statement_line_the_database_named()
    {
        const string editor = "-- header\nSELECT 1;\nSELECT\n  X,\n  Y\nFROM T;\nSELECT 3";
        var target = StatementLocator.ForRun(editor, DatabaseKind.SqlServer, 0, 0, 0, currentOnly: false)!;

        // Second statement, its third line ("  Y").
        Assert.Equal(new TextPosition(5, 1), StatementLocator.LocateError(editor, target, DatabaseKind.SqlServer, 1, 3, null));

        // A line past the end of the statement stays on its last line.
        Assert.Equal(new TextPosition(6, 1), StatementLocator.LocateError(editor, target, DatabaseKind.SqlServer, 1, 40, null));

        // PostgreSQL gives a character position within the statement.
        Assert.Equal(new TextPosition(4, 3), StatementLocator.LocateError(editor, target, DatabaseKind.PostgreSql, 1, null, 10));

        // Nothing said: the start of the statement; no statement: the start of what ran.
        Assert.Equal(new TextPosition(7, 1), StatementLocator.LocateError(editor, target, DatabaseKind.SqlServer, 2, null, null));
        Assert.Equal(new TextPosition(1, 1), StatementLocator.LocateError(editor, target, DatabaseKind.SqlServer, null, null, null));
    }

    [Fact]
    public void Errors_of_the_statement_under_the_cursor_are_placed_relative_to_it()
    {
        const string editor = "SELECT 1;\n\nSELECT\n  BAD\nFROM T;";
        var cursor = editor.IndexOf("BAD", StringComparison.Ordinal);
        var target = StatementLocator.ForRun(editor, DatabaseKind.SqlServer, cursor, cursor, cursor, currentOnly: true)!;

        Assert.Equal("SELECT\n  BAD\nFROM T", target.Text);
        Assert.Equal(new TextPosition(4, 1), StatementLocator.LocateError(editor, target, DatabaseKind.SqlServer, 0, 2, null));
    }
}
