namespace Doorman.Gateway.Tests;

using System.Text.Json;
using Doorman.SqlAnalysis.Completion;

/// <summary>The bridge messages of suggestions and marks (phase 4.4).</summary>
public sealed class ConsoleBridgeCompletionTests
{
    [Fact]
    public void A_question_is_accepted_with_its_id()
    {
        Assert.True(ConsoleBridge.TryParse(
            """{"v":1,"type":"complete","id":"c7","payload":{"tab":"t1","offset":14,"auto":true}}""", out var message, out _, out _));
        Assert.Equal(new ConsolePageComplete("c7", "t1", 14, true), message);
    }

    [Theory]
    [InlineData("""{"v":1,"type":"complete","payload":{"tab":"t1","offset":14,"auto":true}}""")]
    [InlineData("""{"v":1,"type":"complete","id":"c7","payload":{"tab":"t1","offset":14}}""")]
    [InlineData("""{"v":1,"type":"complete","id":"c7","payload":{"tab":"t1","offset":14,"auto":"true"}}""")]
    [InlineData("""{"v":1,"type":"complete","id":"c7","payload":{"tab":"t1","offset":14,"auto":null}}""")]
    [InlineData("""{"v":1,"type":"complete","id":"c7","payload":{"tab":"t1","offset":-1,"auto":true}}""")]
    [InlineData("""{"v":1,"type":"complete","id":"c7","payload":{"tab":"t1","offset":99999999,"auto":true}}""")]
    [InlineData("""{"v":1,"type":"complete","id":"c7","payload":{"tab":"t 1","offset":1,"auto":true}}""")]
    [InlineData("""{"v":1,"type":"complete","id":"c7","payload":{"tab":"t1","offset":1,"auto":true,"sql":"x"}}""")]
    public void Malformed_questions_are_refused(string json)
    {
        Assert.False(ConsoleBridge.TryParse(json, out _, out var error, out _));
        Assert.Equal(ConsoleBridge.InvalidMessage, error);
    }

    [Fact]
    public void Answers_have_the_documented_shapes()
    {
        var completions = ConsoleBridge.FitCompletions("c7", new SqlCompletionResult
        {
            Start = 7,
            End = 9,
            Items = [new SqlSuggestion("ID", "ID", SqlSuggestionKind.KeyColumn, "int"), new SqlSuggestion("sel", "SELECT $1", SqlSuggestionKind.Snippet, null, true)],
        });
        Assert.Equal(
            """{"v":1,"type":"completions","id":"c7","payload":{"start":7,"end":9,"incomplete":false,"items":[{"label":"ID","insert":"ID","kind":"key","detail":"int","snippet":false},{"label":"sel","insert":"SELECT $1","kind":"snippet","detail":"","snippet":true}]}}""",
            ConsoleBridge.Serialize(completions));
        Assert.Equal(
            """{"v":1,"type":"problems","id":"v2","payload":{"tab":"t1","items":[{"start":14,"end":18,"kind":"table","text":"X"},{"start":2,"end":3,"kind":"syntax","text":"Y"}]}}""",
            ConsoleBridge.Serialize(ConsoleBridge.FitProblems("v2", "t1", [new(14, 18, true, "X"), new(2, 3, false, "Y")])));
    }

    [Fact]
    public void Every_kind_of_suggestion_has_a_name() =>
        Assert.Equal(Enum.GetValues<SqlSuggestionKind>().Length, ConsoleBridge.CompletionKinds.Distinct().Count());

    [Fact]
    public void The_limits_agree_with_what_is_suggested_and_checked()
    {
        Assert.True(SqlCompletion.MaxItems <= ConsoleBridge.MaxCompletions);
        Assert.True(SqlDiagnostics.MaxProblems <= ConsoleBridge.MaxProblems);
    }

    [Fact]
    public void Long_answers_are_cut_to_one_message_and_say_so()
    {
        // Accents take six characters each in the message.
        var name = new string('ç', 128);
        var answer = ConsoleBridge.FitCompletions("c1", new SqlCompletionResult
        {
            Items = Enumerable.Range(0, 200).Select(i => new SqlSuggestion(name + i, name + i, SqlSuggestionKind.Table, name)).ToArray(),
        });
        var json = ConsoleBridge.Serialize(answer);
        Assert.InRange(json.Length, 40_000, ConsoleBridge.MaxMessageLength);
        Assert.True(answer.IsIncomplete);
        Assert.Equal(name + 0, answer.Items[0].Label);

        var problems = ConsoleBridge.Serialize(ConsoleBridge.FitProblems(
            "v1", "t1", Enumerable.Range(0, 80).Select(i => new ConsoleProblemView(i, i + 1, true, new string('ç', 300)))));
        Assert.InRange(problems.Length, 40_000, ConsoleBridge.MaxMessageLength);
        using var document = JsonDocument.Parse(problems);
        Assert.InRange(document.RootElement.GetProperty("payload").GetProperty("items").GetArrayLength(), 20, ConsoleBridge.MaxProblems);
    }

    [Fact]
    public void A_text_too_long_to_insert_is_left_out_not_cut()
    {
        var answer = ConsoleBridge.FitCompletions("c1", new SqlCompletionResult
        {
            Items = [new SqlSuggestion("a", new string('a', ConsoleBridge.MaxTextLength + 1), SqlSuggestionKind.Join), new SqlSuggestion("b", "b", SqlSuggestionKind.Join)],
        });
        Assert.Equal("b", Assert.Single(answer.Items).Insert);
        Assert.True(answer.IsIncomplete);
    }

    [Fact]
    public void Invalid_answers_are_not_sent()
    {
        Assert.Throws<ArgumentException>(() => ConsoleBridge.Serialize(new ConsoleHostCompletions("a b", 0, 0, false, [])));
        Assert.Throws<ArgumentException>(() => ConsoleBridge.Serialize(new ConsoleHostCompletions(null!, 0, 0, false, [])));
        Assert.Throws<ArgumentException>(() => ConsoleBridge.Serialize(new ConsoleHostCompletions("c1", 2, 1, false, [])));
        Assert.Throws<ArgumentException>(() => ConsoleBridge.Serialize(new ConsoleHostProblems(null, "t1", [new(2, 1, false, "")])));
        Assert.Throws<ArgumentException>(() => ConsoleBridge.Serialize(new ConsoleHostProblems(null, "t 1", [])));
    }
}
