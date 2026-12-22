using System.Text;
using Doorman.Core;

namespace Doorman.Assistant.Tests;

/// <summary>Refusals, the daily limit, the key and what the history keeps.</summary>
public sealed class AssistantServiceTests : IDisposable
{
    private readonly AssistantFixture _fx = new();

    public void Dispose() => _fx.Dispose();

    [Fact]
    public void The_assistant_is_off_by_default_and_the_defaults_match()
    {
        var settings = new AppSettings();

        Assert.False(settings.AssistantEnabled);
        Assert.False(settings.AssistantSendSamples);
        Assert.Equal(AssistantModels.DefaultMain, settings.AssistantModel);
        Assert.Equal(AssistantModels.DefaultFast, settings.AssistantFastModel);
    }

    [Theory]
    [InlineData(AssistantError.Disabled)]
    [InlineData(AssistantError.VaultLocked)]
    [InlineData(AssistantError.ConnectionNotFound)]
    [InlineData(AssistantError.ConnectionNotAllowed)]
    [InlineData(AssistantError.DailyLimitReached)]
    [InlineData(AssistantError.InvalidAddress)]
    [InlineData(AssistantError.KeyMissing)]
    [InlineData(AssistantError.ModelMissing)]
    public async Task Every_refusal_happens_before_anything_is_read_or_sent(AssistantError expected)
    {
        var request = _fx.Request();
        var prepared = await _fx.PrepareAsync();
        _fx.Structure.Asked.Clear();
        switch (expected)
        {
            case AssistantError.Disabled: _fx.Change(s => s with { AssistantEnabled = false }); break;
            case AssistantError.VaultLocked: _fx.Vault.Lock(); break;
            case AssistantError.ConnectionNotFound: _fx.Connections.Delete(_fx.Connection.Id); break;
            case AssistantError.ConnectionNotAllowed: _fx.ChangeConnection(c => c with { AssistantAllowed = false }); break;
            case AssistantError.DailyLimitReached: _fx.Change(s => s with { AssistantDailyLimit = 0 }); break;
            case AssistantError.InvalidAddress: _fx.Change(s => s with { AssistantAddress = "http://ia.example.com" }); break;
            case AssistantError.KeyMissing: _fx.Keys.Remove(); break;
            case AssistantError.ModelMissing: _fx.Change(s => s with { AssistantModel = " " }); break;
        }

        Assert.Equal(expected, _fx.Service.GetBlock(request.ConnectionId, request.Task));
        Assert.Equal(expected, await AssistantFixture.ErrorOf(() => _fx.PrepareAsync(request)));
        Assert.Equal(expected, await AssistantFixture.ErrorOf(() => _fx.Service.SendAsync(prepared, null, CancellationToken.None)));
        Assert.Empty(_fx.Structure.Asked);
        Assert.Empty(_fx.Http.Requests);
        Assert.Empty(_fx.Entries);
        Assert.Equal(0, _fx.Service.CallsToday);
    }

    [Theory]
    [InlineData(EnvironmentKind.Development, null, true)]
    [InlineData(EnvironmentKind.Staging, null, false)]
    [InlineData(EnvironmentKind.Production, null, false)]
    [InlineData(EnvironmentKind.Production, true, true)]
    [InlineData(EnvironmentKind.Development, false, false)]
    public void Each_environment_has_its_default(EnvironmentKind environment, bool? choice, bool expected)
    {
        _fx.ChangeConnection(c => c with { Environment = environment, AssistantAllowed = choice });

        Assert.Equal(expected ? null : AssistantError.ConnectionNotAllowed, _fx.Service.GetBlock(_fx.Connection.Id, AssistantTask.Review));
    }

    [Fact]
    public async Task What_was_shown_is_not_sent_after_something_changed()
    {
        var prepared = await _fx.PrepareAsync();

        _fx.Change(s => s with { AssistantModel = "claude-opus-5-6" });
        Assert.Equal(AssistantError.Changed, await AssistantFixture.ErrorOf(() => _fx.Service.SendAsync(prepared, null, CancellationToken.None)));

        _fx.Change(s => s with { AssistantModel = "claude-sonnet-5-5" });
        _fx.ChangeConnection(c => c with { UpdatedAt = c.UpdatedAt.AddMinutes(1) });
        Assert.Equal(AssistantError.Changed, await AssistantFixture.ErrorOf(() => _fx.Service.SendAsync(prepared, null, CancellationToken.None)));
        Assert.Empty(_fx.Http.Requests);
    }

    [Fact]
    public async Task The_daily_limit_counts_every_call_sent_and_restarts_at_local_midnight()
    {
        _fx.Change(s => s with { AssistantDailyLimit = 2 });
        await _fx.SendAsync();
        _fx.Http.Respond = _ => throw new HttpRequestException();
        await AssistantFixture.ErrorOf(() => _fx.SendAsync());
        Assert.Equal(2, _fx.Service.CallsToday);

        // 02:59 UTC of the next day is still 23:59 here.
        _fx.Time.Advance(TimeSpan.FromHours(12) - TimeSpan.FromMinutes(1));
        Assert.Equal(AssistantError.DailyLimitReached, await AssistantFixture.ErrorOf(() => _fx.SendAsync()));
        Assert.Equal(2, _fx.Http.Requests.Count);

        _fx.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(0, _fx.Service.CallsToday);
        _fx.Http.Respond = _ => Task.FromResult(FakeHttp.AnthropicAnswer("ok"));
        await _fx.SendAsync();
        Assert.Equal(1, _fx.Service.CallsToday);
    }

    [Fact]
    public async Task Calls_at_the_same_time_never_pass_the_limit()
    {
        var prepared = await _fx.PrepareAsync();
        _fx.Http.Respond = _ => Task.FromResult(FakeHttp.AnthropicAnswer("ok"));

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(async () =>
        {
            try
            {
                await _fx.Service.SendAsync(prepared, null, CancellationToken.None);
                return true;
            }
            catch (AssistantException ex) when (ex.Error == AssistantError.DailyLimitReached)
            {
                return false;
            }
        })));

        Assert.Equal(5, results.Count(sent => sent));
        Assert.Equal(5, _fx.Service.CallsToday);
    }

    [Fact]
    public async Task The_test_sends_a_fixed_text_counts_and_works_with_the_assistant_off()
    {
        _fx.Change(s => s with { AssistantEnabled = false });

        await _fx.Service.TestAsync(CancellationToken.None);

        var sent = Assert.Single(_fx.Http.Requests);
        Assert.DoesNotContain("PEDIDOS", sent.Body);
        Assert.DoesNotContain(_fx.Connection.Name, sent.Body);
        Assert.Equal(1, _fx.Service.CallsToday);
        var entry = Assert.Single(_fx.Entries);
        Assert.Equal("assistant_test", entry.Tool);
        Assert.Null(entry.ConnectionId);
    }

    [Fact]
    public async Task The_history_keeps_who_how_much_and_the_cost_but_never_the_content()
    {
        _fx.Http.Answer(FakeHttp.Anthropic("RESPOSTA-DO-MODELO", input: 1_000_000, output: 100_000));

        var prepared = await _fx.PrepareAsync();
        var answer = await _fx.Service.SendAsync(prepared, null, CancellationToken.None);

        // 1M x $2 + 0.1M x $10.
        Assert.Equal(3m, answer.EstimatedCostUsd);
        var entry = Assert.Single(_fx.Entries);
        Assert.Equal(RequestOrigin.Assistant, entry.Origin);
        Assert.Equal("assistant_review", entry.Tool);
        Assert.Equal("Assistente", entry.ClientName);
        Assert.Equal(_fx.Connection.Name, entry.ConnectionName);
        Assert.Equal(RequestOutcome.Executed, entry.Outcome);
        Assert.Equal(
            new AssistantUsage(
                AssistantProvider.Anthropic, "claude-sonnet-5-5", prepared.SystemText.Length + prepared.UserText.Length, 18, 3m),
            entry.Assistant);
        Assert.Null(entry.EncryptedSql);
        Assert.Null(entry.EncryptedError);
        Assert.DoesNotContain("PEDIDOS", entry.ToString());
        Assert.DoesNotContain("RESPOSTA", entry.ToString());
    }

    [Fact]
    public async Task A_failure_is_recorded_by_its_reason_only()
    {
        _fx.Http.Answer("""{"error":{"type":"authentication_error","message":"SELECT segredo"}}""", System.Net.HttpStatusCode.Unauthorized);

        await AssistantFixture.ErrorOf(() => _fx.SendAsync());

        var entry = Assert.Single(_fx.Entries);
        Assert.Equal(RequestOutcome.Failed, entry.Outcome);
        Assert.Equal(nameof(AssistantError.InvalidKey), entry.ReasonDetail);
        Assert.Null(entry.Assistant!.EstimatedCostUsd);
        Assert.All(_fx.Logger.Lines, line => Assert.DoesNotContain("segredo", line));
    }

    [Theory]
    [InlineData("claude-haiku-5-5", 100_000, 1_000_000, "0.51")]
    [InlineData("claude-haiku-5-5", 200_000, 1_000_000, "2.6")]
    [InlineData("claude-opus-5-6", 1_000_000, 0, "4")]
    [InlineData("claude-sonnet-5-5-20260101", 1000, 1000, null)]
    [InlineData("outro-modelo", 1000, 1000, null)]
    public void The_cost_is_estimated_only_for_known_prices(string model, long input, long output, string? expected)
    {
        var usage = new TokenUsage(input, output);
        var price = expected is null ? (decimal?)null : decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture);

        Assert.Equal(price, AssistantModels.EstimateCost(AssistantEndpoint.TryCreate(AssistantProvider.Anthropic, "")!, model, usage));
        Assert.Null(AssistantModels.EstimateCost(
            AssistantEndpoint.TryCreate(AssistantProvider.Anthropic, "https://proxy.example.com")!, model, usage));
    }

    [Fact]
    public void The_key_is_stored_encrypted_and_no_text_form_shows_it()
    {
        var stored = _fx.Store.LoadEncryptedKey()!;

        Assert.DoesNotContain(AssistantFixture.ApiKey, Encoding.UTF8.GetString(stored));
        var key = AssistantKey.Decrypt(_fx.Vault, stored);
        Assert.Equal(AssistantFixture.ApiKey, key.Key);
        Assert.DoesNotContain(AssistantFixture.ApiKey, key.ToString());
        Assert.DoesNotContain(AssistantFixture.ApiKey, _fx.Settings.Load().ToString());
        Assert.Throws<VaultLockedException>(() =>
        {
            _fx.Vault.Lock();
            _fx.Keys.Save(_fx.Settings.Load(), "outra");
        });
        Assert.Equal(AssistantKeyState.Saved, _fx.Keys.GetState(_fx.Settings.Load()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("com espaço")]
    [InlineData("com\nlinha")]
    public void A_text_that_is_not_a_key_is_refused_without_quoting_it(string key)
    {
        var error = Assert.Throws<AssistantException>(() => _fx.Keys.Save(_fx.Settings.Load(), key));

        Assert.Equal(AssistantError.InvalidKey, error.Error);
        Assert.Equal(AssistantFixture.ApiKey, _fx.Keys.Peek());
    }

    [Theory]
    [InlineData(AssistantProvider.Anthropic, "https://outro.example.com")]
    [InlineData(AssistantProvider.OpenAiCompatible, "https://api.anthropic.com")]
    [InlineData(AssistantProvider.Anthropic, "https://api.anthropic.com:8443")]
    public async Task The_key_never_goes_to_a_server_it_was_not_typed_for(AssistantProvider provider, string address)
    {
        // As a restored backup would do: the settings change without passing by the settings screen.
        _fx.Change(s => s with { AssistantProvider = provider, AssistantAddress = address });

        Assert.Equal(AssistantKeyState.ForAnotherAddress, _fx.Keys.GetState(_fx.Settings.Load()));
        Assert.Equal(AssistantError.KeyForAnotherAddress, await AssistantFixture.ErrorOf(() => _fx.SendAsync()));
        Assert.Empty(_fx.Http.Requests);
    }

    [Fact]
    public async Task Nothing_about_the_call_reaches_the_log()
    {
        await _fx.SendAsync();
        _fx.Http.Respond = _ => throw new HttpRequestException(AssistantFixture.ApiKey + AssistantFixture.Sql);
        await AssistantFixture.ErrorOf(() => _fx.SendAsync());

        var log = string.Concat(_fx.Logger.Lines);
        Assert.Contains("Offline", log);
        foreach (var secret in new[] { AssistantFixture.ApiKey, AssistantFixture.Password, "PEDIDOS", "example.com" })
        {
            Assert.DoesNotContain(secret, log);
        }
    }

    [Fact]
    public void The_mcp_server_knows_nothing_about_the_assistant()
    {
        // The build output can be outside the repository: the test source is the second place to start from.
        var root = FindRepository(AppContext.BaseDirectory) ?? FindRepository(SourceFolder())
            ?? throw new InvalidOperationException("Repository not found.");

        foreach (var project in new[] { "Doorman.Mcp", "Doorman.Bridge", "Doorman.Gateway" })
        {
            Assert.DoesNotContain("Doorman.Assistant\\", File.ReadAllText(Path.Combine(root, "src", project, project + ".csproj")));
        }
    }

    private static string SourceFolder([System.Runtime.CompilerServices.CallerFilePath] string path = "") => Path.GetDirectoryName(path) ?? "";

    private static string? FindRepository(string start)
    {
        for (var folder = start; !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder))
        {
            if (File.Exists(Path.Combine(folder, "Doorman.slnx")))
            {
                return folder;
            }
        }

        return null;
    }
}
