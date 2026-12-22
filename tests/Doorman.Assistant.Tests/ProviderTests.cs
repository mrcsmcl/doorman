using System.Net;
using Doorman.Core;

namespace Doorman.Assistant.Tests;

/// <summary>Both providers over fake HTTP: request, streaming, errors, timeouts and cancellation.</summary>
public sealed class ProviderTests : IDisposable
{
    private readonly AssistantFixture _fx = new();

    public void Dispose() => _fx.Dispose();

    private void UseOpenAi(string address = "http://localhost:11434", string model = "modelo-local", string? key = null)
    {
        _fx.Change(s => s with { AssistantProvider = AssistantProvider.OpenAiCompatible, AssistantAddress = address, AssistantModel = model });
        if (key is not null)
        {
            _fx.Keys.Save(_fx.Settings.Load(), key);
        }
    }

    private static string OpenAiAnswer(string text, string finish = "stop") => FakeHttp.Events(
        """{"choices":[{"delta":{"role":"assistant","content":""},"finish_reason":null}]}""",
        $$$"""{"choices":[{"delta":{"content":"{{{text}}}"},"finish_reason":null}]}""",
        $$$"""{"choices":[{"delta":{},"finish_reason":"{{{finish}}}"}]}""",
        """{"choices":[],"usage":{"prompt_tokens":10,"completion_tokens":5}}""",
        "[DONE]");

    [Fact]
    public async Task Anthropic_gets_the_documented_request_with_exactly_the_text_shown()
    {
        var prepared = await _fx.PrepareAsync();
        var answer = await _fx.Service.SendAsync(prepared, null, CancellationToken.None);

        Assert.Equal("ok", answer.Text);
        Assert.False(answer.IsTruncated);
        var sent = Assert.Single(_fx.Http.Requests);
        Assert.Equal("https://api.anthropic.com/v1/messages", sent.Uri.ToString());
        Assert.Equal(AssistantFixture.ApiKey, sent.Headers["x-api-key"]);
        Assert.Equal("2026-10-21", sent.Headers["anthropic-version"]);
        Assert.False(sent.Headers.ContainsKey("Authorization"));

        var body = sent.Json;
        Assert.Equal(["max_tokens", "messages", "model", "stream", "system"], body.Select(p => p.Key).Order());
        Assert.Equal("claude-sonnet-5-5", (string?)body["model"]);
        Assert.True((bool)body["stream"]!);
        Assert.Equal(prepared.SystemText, (string?)body["system"]);
        var message = Assert.Single(body["messages"]!.AsArray())!;
        Assert.Equal("user", (string?)message["role"]);
        Assert.Equal(prepared.UserText, (string?)message["content"]);
    }

    [Fact]
    public async Task Suggestions_use_the_fast_model_with_low_effort()
    {
        var prepared = await _fx.PrepareAsync(_fx.Request(task: AssistantTask.Suggest) with { CursorPosition = 6 });
        await _fx.Service.SendAsync(prepared, null, CancellationToken.None);

        var body = _fx.Http.Requests[0].Json;
        Assert.Equal("claude-haiku-5-5", (string?)body["model"]);
        Assert.Equal("low", (string?)body["output_config"]!["effort"]);
    }

    [Fact]
    public async Task An_unknown_model_gets_no_effort_option()
    {
        _fx.Change(s => s with { AssistantFastModel = "claude-haiku-4-5" });

        await _fx.Service.SendAsync(await _fx.PrepareAsync(_fx.Request(task: AssistantTask.Suggest)), null, CancellationToken.None);

        Assert.False(_fx.Http.Requests[0].Json.ContainsKey("output_config"));
    }

    [Fact]
    public async Task A_local_server_needs_no_key_and_gets_the_chat_completions_request()
    {
        UseOpenAi();
        _fx.Http.Answer(OpenAiAnswer("SELECT 1"));

        var prepared = await _fx.PrepareAsync();
        var answer = await _fx.Service.SendAsync(prepared, null, CancellationToken.None);

        Assert.Equal("SELECT 1", answer.Text);
        Assert.Null(answer.EstimatedCostUsd);
        var sent = Assert.Single(_fx.Http.Requests);
        Assert.Equal("http://localhost:11434/v1/chat/completions", sent.Uri.ToString());
        Assert.False(sent.Headers.ContainsKey("Authorization"));
        Assert.DoesNotContain(AssistantFixture.ApiKey, string.Join(' ', sent.Headers.Values));
        var body = sent.Json;
        Assert.Equal(["max_tokens", "messages", "model", "stream"], body.Select(p => p.Key).Order());
        var messages = body["messages"]!.AsArray();
        Assert.Equal(["system", "user"], messages.Select(m => (string?)m!["role"]));
        Assert.Equal([prepared.SystemText, prepared.UserText], messages.Select(m => (string?)m!["content"]));
    }

    [Theory]
    [InlineData("", "https://api.openai.com/v1/chat/completions")]
    [InlineData("https://recurso.openai.azure.com", "https://recurso.openai.azure.com/openai/v1/chat/completions")]
    public async Task OpenAI_and_Azure_get_the_key_and_the_new_token_limit(string address, string expected)
    {
        UseOpenAi(address, "modelo", "outra-chave");
        _fx.Http.Answer(OpenAiAnswer("x"));

        await _fx.SendAsync();

        var sent = Assert.Single(_fx.Http.Requests);
        Assert.Equal(expected, sent.Uri.ToString());
        Assert.Equal("Bearer outra-chave", sent.Headers["Authorization"]);
        Assert.True(sent.Json.ContainsKey("max_completion_tokens"));
        Assert.False(sent.Json.ContainsKey("max_tokens"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Text_arrives_in_pieces_even_with_characters_split_between_reads(bool anthropic)
    {
        if (!anthropic)
        {
            UseOpenAi();
        }

        var events = anthropic
            ? FakeHttp.Events(
                """{"type":"message_start","message":{"usage":{"input_tokens":1}}}""",
                """{"type":"content_block_delta","delta":{"type":"text_delta","text":"Seleção "}}""",
                """{"type":"content_block_delta","delta":{"type":"text_delta","text":"concluída"}}""",
                """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":2}}""",
                """{"type":"message_stop"}""")
            : FakeHttp.Events(
                """{"choices":[{"delta":{"content":"Seleção "}}]}""",
                """{"choices":[{"delta":{"content":"concluída"},"finish_reason":"stop"}]}""",
                "[DONE]");
        _fx.Http.Respond = _ => Task.FromResult(FakeHttp.Response(new SlowStream(events)));
        var progress = new AssistantFixture.ListProgress();

        var answer = await _fx.SendAsync(progress);

        Assert.Equal(["Seleção ", "concluída"], progress.Items);
        Assert.Equal("Seleção concluída", answer.Text);
    }

    [Fact]
    public async Task A_server_that_closes_without_the_marker_is_fine_after_the_finish_reason()
    {
        UseOpenAi();
        _fx.Http.Answer(FakeHttp.Events("""{"choices":[{"delta":{"content":"x"},"finish_reason":"stop"}]}"""));

        Assert.Equal("x", (await _fx.SendAsync()).Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stopping_at_the_size_limit_is_reported(bool anthropic)
    {
        if (!anthropic)
        {
            UseOpenAi();
        }

        _fx.Http.Answer(anthropic ? FakeHttp.Anthropic("x", "max_tokens") : OpenAiAnswer("x", "length"));

        Assert.True((await _fx.SendAsync()).IsTruncated);
    }

    [Theory]
    [InlineData(401, "authentication_error", AssistantError.InvalidKey)]
    [InlineData(403, "permission_error", AssistantError.InvalidKey)]
    [InlineData(402, "billing_error", AssistantError.NoCredit)]
    [InlineData(404, "not_found_error", AssistantError.ModelNotFound)]
    [InlineData(413, "request_too_large", AssistantError.TooLarge)]
    [InlineData(429, "rate_limit_error", AssistantError.RateLimited)]
    [InlineData(400, "invalid_request_error", AssistantError.RequestRejected)]
    [InlineData(500, "api_error", AssistantError.ServerError)]
    [InlineData(504, "timeout_error", AssistantError.Timeout)]
    [InlineData(529, "overloaded_error", AssistantError.Overloaded)]
    [InlineData(529, "", AssistantError.Overloaded)]
    [InlineData(302, "", AssistantError.InvalidResponse)]
    public async Task Anthropic_errors_become_a_reason_and_are_not_retried(int status, string type, AssistantError expected)
    {
        _fx.Http.Answer(
            type.Length == 0 ? "<html>" : $$$"""{"type":"error","error":{"type":"{{{type}}}","message":"key {{{AssistantFixture.ApiKey}}}"}}""",
            (HttpStatusCode)status);

        var error = await Assert.ThrowsAsync<AssistantException>(() => _fx.SendAsync());

        Assert.Equal(expected, error.Error);
        Assert.Single(_fx.Http.Requests);
        Assert.DoesNotContain(AssistantFixture.ApiKey, error.ToString() + string.Concat(_fx.Logger.Lines));
    }

    [Fact]
    public async Task A_spend_limit_is_no_credit_and_not_a_rate_limit()
    {
        _fx.Http.Answer(
            """{"type":"error","error":{"type":"rate_limit_error","details":{"error_code":"enforced_spend_limit_reached"}}}""",
            HttpStatusCode.TooManyRequests);

        Assert.Equal(AssistantError.NoCredit, await AssistantFixture.ErrorOf(() => _fx.SendAsync()));
    }

    [Theory]
    [InlineData(401, "invalid_api_key", AssistantError.InvalidKey)]
    [InlineData(401, "", AssistantError.InvalidKey)]
    [InlineData(429, "insufficient_quota", AssistantError.NoCredit)]
    [InlineData(429, "rate_limit_exceeded", AssistantError.RateLimited)]
    [InlineData(400, "context_length_exceeded", AssistantError.TooLarge)]
    [InlineData(404, "", AssistantError.ModelNotFound)]
    [InlineData(503, "", AssistantError.Overloaded)]
    [InlineData(500, "", AssistantError.ServerError)]
    [InlineData(422, "", AssistantError.RequestRejected)]
    public async Task OpenAI_errors_become_a_reason(int status, string code, AssistantError expected)
    {
        UseOpenAi();
        _fx.Http.Answer(code.Length == 0 ? "{}" : $$$"""{"error":{"code":"{{{code}}}","message":"x"}}""", (HttpStatusCode)status);

        Assert.Equal(expected, await AssistantFixture.ErrorOf(() => _fx.SendAsync()));
        Assert.Single(_fx.Http.Requests);
    }

    [Fact]
    public async Task Being_offline_has_its_own_reason()
    {
        _fx.Http.Respond = _ => throw new HttpRequestException("no such host");

        Assert.Equal(AssistantError.Offline, await AssistantFixture.ErrorOf(() => _fx.SendAsync()));
        Assert.Single(_fx.Http.Requests);
    }

    [Fact]
    public async Task A_refusal_and_an_error_in_the_middle_are_failures()
    {
        _fx.Http.Answer(FakeHttp.Anthropic("", "refusal"));
        Assert.Equal(AssistantError.Refused, await AssistantFixture.ErrorOf(() => _fx.SendAsync()));

        _fx.Http.Answer(FakeHttp.Events("""{"type":"error","error":{"type":"overloaded_error"}}"""));
        Assert.Equal(AssistantError.Overloaded, await AssistantFixture.ErrorOf(() => _fx.SendAsync()));

        UseOpenAi();
        _fx.Http.Answer(FakeHttp.Events("""{"error":{"message":"x"}}"""));
        Assert.Equal(AssistantError.ServerError, await AssistantFixture.ErrorOf(() => _fx.SendAsync()));
    }

    [Fact]
    public async Task A_cut_answer_never_passes_for_a_whole_one()
    {
        var piece = FakeHttp.Events("""{"type":"content_block_delta","delta":{"type":"text_delta","text":"DELETE FROM X"}}""");
        _fx.Http.Answer(piece);
        Assert.Equal(AssistantError.Interrupted, await AssistantFixture.ErrorOf(() => _fx.SendAsync()));

        _fx.Http.Respond = _ => Task.FromResult(FakeHttp.Response(new SlowStream(piece, SlowStream.End.Fail)));
        Assert.Equal(AssistantError.Interrupted, await AssistantFixture.ErrorOf(() => _fx.SendAsync()));

        _fx.Http.Answer("<html>login</html>");
        Assert.Equal(AssistantError.InvalidResponse, await AssistantFixture.ErrorOf(() => _fx.SendAsync()));

        _fx.Http.Answer(FakeHttp.Events("not json"));
        Assert.Equal(AssistantError.InvalidResponse, await AssistantFixture.ErrorOf(() => _fx.SendAsync()));
    }

    [Fact]
    public async Task A_silent_server_times_out()
    {
        var stream = new SlowStream(FakeHttp.Events("""{"type":"ping"}"""), SlowStream.End.Hang);
        _fx.Http.Respond = _ => Task.FromResult(FakeHttp.Response(stream));

        var call = _fx.SendAsync();
        await stream.Drained.Task;
        _fx.Time.Advance(TimeSpan.FromMinutes(3));

        Assert.Equal(AssistantError.Timeout, await AssistantFixture.ErrorOf(() => call));
        Assert.Equal(RequestOutcome.Failed, _fx.Entries[0].Outcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelling_stops_the_call_and_is_not_an_error(bool anthropic)
    {
        if (!anthropic)
        {
            UseOpenAi();
        }

        using var cancel = new CancellationTokenSource();
        var piece = anthropic
            ? """{"type":"content_block_delta","delta":{"type":"text_delta","text":"abc"}}"""
            : """{"choices":[{"delta":{"content":"abc"}}]}""";
        _fx.Http.Respond = _ => Task.FromResult(FakeHttp.Response(new SlowStream(FakeHttp.Events(piece), SlowStream.End.Hang)));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _fx.SendAsync(new AssistantFixture.ListProgress(_ => cancel.Cancel()), cancel.Token));

        var entry = Assert.Single(_fx.Entries);
        Assert.Equal(RequestOutcome.Cancelled, entry.Outcome);
        Assert.Equal(3, entry.Assistant!.OutputChars);
        Assert.Equal(1, _fx.Service.CallsToday);
    }

    [Theory]
    [InlineData("https://ia.example.com", true)]
    [InlineData("https://ia.example.com:8443/base", true)]
    [InlineData("http://localhost:1234/v1", true)]
    [InlineData("http://127.0.0.1:1234", true)]
    [InlineData("http://[::1]:1234", true)]
    [InlineData("http://ia.example.com", false)]
    [InlineData("http://192.168.0.10:11434", false)]
    [InlineData("http://localhost.example.com", false)]
    [InlineData("https://user:pw@ia.example.com", false)]
    [InlineData("https://ia.example.com/?key=1", false)]
    [InlineData("file://localhost/c$/x", false)]
    [InlineData("ftp://localhost", false)]
    [InlineData("ia.example.com", false)]
    public void Only_https_or_this_computer_is_accepted(string address, bool isValid)
    {
        Assert.Equal(isValid, AssistantEndpoint.TryCreate(AssistantProvider.OpenAiCompatible, address) is not null);
        Assert.Equal(isValid, AssistantEndpoint.TryCreate(AssistantProvider.Anthropic, address) is not null);
    }

    [Fact]
    public void The_real_client_does_not_follow_redirects()
    {
        using var client = ProviderHttp.CreateClient();
        var handler = typeof(HttpMessageInvoker)
            .GetField("_handler", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(client);

        Assert.False(Assert.IsType<SocketsHttpHandler>(handler).AllowAutoRedirect);
    }
}
