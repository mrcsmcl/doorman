using System.Text;
using Doorman.Core;
using Microsoft.Extensions.Logging;

namespace Doorman.Assistant;

/// <summary>Values the app hands to <see cref="AssistantService"/>.</summary>
/// <param name="ClientName">Name the history shows for the assistant (from the app's resources).</param>
public sealed record AssistantServiceOptions(string ClientName);

/// <summary>
/// The only way to the AI assistant: checks, prepares the text, sends it and records the call. It belongs to the
/// owner and is never offered over MCP. The answer is text; nothing here runs it. One attempt per call, no retries.
/// </summary>
/// <remarks>
/// Failures are <see cref="AssistantException"/>; a cancelled call throws <see cref="OperationCanceledException"/>.
/// Refusals before sending are not recorded and do not count; every call that is sent counts, also when it fails.
/// </remarks>
public sealed class AssistantService : IDisposable
{
    private readonly IVault _vault;
    private readonly ISettingsStore _settings;
    private readonly IConnectionRepository _connections;
    private readonly IHistoryRepository _history;
    private readonly IAssistantStore _store;
    private readonly AssistantKeys _keys;
    private readonly AssistantServiceOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<AssistantService> _logger;
    private readonly HttpClient _http;
    private readonly AssistantContextBuilder _context;
    private readonly IAssistantProviderClient[] _clients;

    public AssistantService(
        IVault vault,
        ISettingsStore settings,
        IConnectionRepository connections,
        IHistoryRepository history,
        IAssistantStore store,
        AssistantKeys keys,
        ISqlAnalyzer analyzer,
        IDatabaseProviderFactory providers,
        AssistantServiceOptions options,
        TimeProvider time,
        ILogger<AssistantService> logger)
        : this(vault, settings, connections, history, store, keys, analyzer, providers, options, time, logger, ProviderHttp.CreateClient())
    {
    }

    internal AssistantService(
        IVault vault,
        ISettingsStore settings,
        IConnectionRepository connections,
        IHistoryRepository history,
        IAssistantStore store,
        AssistantKeys keys,
        ISqlAnalyzer analyzer,
        IDatabaseProviderFactory providers,
        AssistantServiceOptions options,
        TimeProvider time,
        ILogger<AssistantService> logger,
        HttpClient http)
    {
        _vault = vault;
        _settings = settings;
        _connections = connections;
        _history = history;
        _store = store;
        _keys = keys;
        _options = options;
        _time = time;
        _logger = logger;
        _http = http;
        _context = new AssistantContextBuilder(vault, analyzer, providers, time);
        _clients = [new AnthropicClient(http), new OpenAiCompatibleClient(http)];
    }

    /// <summary>Calls made today, for the counter of the settings.</summary>
    public int CallsToday => _store.GetCallCount(Today);

    private DateOnly Today => DateOnly.FromDateTime(_time.GetLocalNow().DateTime);

    /// <summary>
    /// Why this task cannot be done with this connection now, or null when it can. Cheap: for enabling buttons.
    /// </summary>
    public AssistantError? GetBlock(Guid connectionId, AssistantTask task)
    {
        try
        {
            var settings = _settings.Load();
            Check(settings, connectionId);
            ModelFor(settings, task);
            return null;
        }
        catch (AssistantException ex)
        {
            return ex.Error;
        }
    }

    /// <summary>
    /// Checks everything and builds the exact text to send. Reads the structure of the tables from the database, but
    /// sends nothing to the provider.
    /// </summary>
    public async Task<AssistantPreparedRequest> PrepareAsync(AssistantRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Task == AssistantTask.Test)
        {
            throw new ArgumentException("The test has its own method.", nameof(request));
        }

        var settings = _settings.Load();
        var target = Check(settings, request.ConnectionId);
        var model = ModelFor(settings, request.Task);
        try
        {
            var context = await _context
                .BuildAsync(request, target.Connection!, _keys.Peek(), settings.AssistantSendSamples, cancellationToken)
                .ConfigureAwait(false);
            return new AssistantPreparedRequest
            {
                Task = request.Task,
                Provider = target.Endpoint.Provider,
                Origin = target.Endpoint.Origin,
                Model = model,
                SystemText = context.SystemText,
                UserText = context.UserText,
                Tables = context.Tables,
                OmittedTables = context.OmittedTables,
                IncludesSample = context.IncludesSample,
                Connection = target.Connection,
            };
        }
        catch (VaultLockedException)
        {
            throw new AssistantException(AssistantError.VaultLocked);
        }
    }

    /// <summary>
    /// Sends a prepared request, exactly as shown, and returns the answer. Everything is checked again, because time
    /// passed since the text was prepared. <paramref name="text"/> receives each new piece as it arrives.
    /// </summary>
    public Task<AssistantAnswer> SendAsync(
        AssistantPreparedRequest request, IProgress<string>? text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendCoreAsync(request, text, cancellationToken);
    }

    /// <summary>
    /// The "Testar" button: a fixed text to the main model, without any connection or database. Counts like any call
    /// and works with the assistant still turned off.
    /// </summary>
    public async Task TestAsync(CancellationToken cancellationToken)
    {
        var settings = _settings.Load();
        var target = Check(settings, connectionId: null);
        await SendCoreAsync(
            new AssistantPreparedRequest
            {
                Task = AssistantTask.Test,
                Provider = target.Endpoint.Provider,
                Origin = target.Endpoint.Origin,
                Model = ModelFor(settings, AssistantTask.Test),
                SystemText = AssistantPrompts.TestSystemText,
                UserText = AssistantPrompts.TestUserText,
            },
            null,
            cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => _http.Dispose();

    private static string ModelFor(AppSettings settings, AssistantTask task)
    {
        var model = (task == AssistantTask.Suggest ? settings.AssistantFastModel : settings.AssistantModel).Trim();
        return model.Length > 0 ? model : throw new AssistantException(AssistantError.ModelMissing);
    }

    /// <summary>Every reason to refuse, before any database or provider is touched. Null connection: the test.</summary>
    private Target Check(AppSettings settings, Guid? connectionId)
    {
        if (connectionId is not null && !settings.AssistantEnabled)
        {
            throw new AssistantException(AssistantError.Disabled);
        }

        if (_vault.State != VaultState.Unlocked)
        {
            throw new AssistantException(AssistantError.VaultLocked);
        }

        ConnectionProfile? connection = null;
        if (connectionId is { } id)
        {
            connection = _connections.GetById(id) ?? throw new AssistantException(AssistantError.ConnectionNotFound);
            if (!connection.AllowsAssistant())
            {
                throw new AssistantException(AssistantError.ConnectionNotAllowed);
            }
        }

        if (_store.GetCallCount(Today) >= settings.AssistantDailyLimit)
        {
            throw new AssistantException(AssistantError.DailyLimitReached);
        }

        var endpoint = AssistantEndpoint.TryCreate(settings.AssistantProvider, settings.AssistantAddress)
            ?? throw new AssistantException(AssistantError.InvalidAddress);
        try
        {
            return new Target(connection, endpoint, _keys.Resolve(endpoint));
        }
        catch (VaultLockedException)
        {
            throw new AssistantException(AssistantError.VaultLocked);
        }
    }

    private async Task<AssistantAnswer> SendCoreAsync(
        AssistantPreparedRequest request, IProgress<string>? text, CancellationToken cancellationToken)
    {
        var settings = _settings.Load();
        var target = Check(settings, request.Connection?.Id);
        if (target.Endpoint.Provider != request.Provider
            || target.Endpoint.Origin != request.Origin
            || ModelFor(settings, request.Task) != request.Model
            || target.Connection?.UpdatedAt != request.Connection?.UpdatedAt
            || (request.IncludesSample && !settings.AssistantSendSamples))
        {
            throw new AssistantException(AssistantError.Changed);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!_store.TryCountCall(Today, settings.AssistantDailyLimit))
        {
            throw new AssistantException(AssistantError.DailyLimitReached);
        }

        var isQuick = request.Task is AssistantTask.Suggest or AssistantTask.Test;
        var completion = new CompletionRequest
        {
            Endpoint = target.Endpoint,
            Key = target.Key,
            Model = request.Model,
            SystemText = request.SystemText,
            UserText = request.UserText,
            MaxTokens = isQuick ? 2_000 : 16_000,
            LowEffort = isQuick,
        };

        var startedAt = _time.GetUtcNow();
        var started = _time.GetTimestamp();
        var answer = new StringBuilder();
        var outcome = RequestOutcome.Failed;
        AssistantError? error = null;
        decimal? cost = null;
        try
        {
            var end = await StreamAsync(completion, request.Task, answer, text, cancellationToken).ConfigureAwait(false);
            cost = AssistantModels.EstimateCost(target.Endpoint, request.Model, end.Usage);
            outcome = RequestOutcome.Executed;
            return new AssistantAnswer(answer.ToString(), end.IsTruncated, cost);
        }
        catch (AssistantException ex)
        {
            error = ex.Error;
            _logger.LogWarning("The assistant call failed: {Error}", ex.Error);
            throw;
        }
        catch (OperationCanceledException)
        {
            outcome = RequestOutcome.Cancelled;
            throw;
        }
        finally
        {
            Record(request, startedAt, started, answer.Length, outcome, error, cost);
        }
    }

    private async Task<CompletionEvent> StreamAsync(
        CompletionRequest request, AssistantTask task, StringBuilder answer, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        // Local servers load the model on the first call, and large models think before the first word.
        var (idle, total) = task switch
        {
            AssistantTask.Suggest => (TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)),
            AssistantTask.Test => (TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60)),
            _ => (TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)),
        };
        using var totalTimeout = new CancellationTokenSource(total, _time);
        using var idleTimeout = new CancellationTokenSource(idle, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, totalTimeout.Token, idleTimeout.Token);
        try
        {
            var client = _clients.Single(candidate => candidate.Provider == request.Endpoint.Provider);
            await foreach (var item in client.StreamAsync(request, linked.Token).ConfigureAwait(false))
            {
                if (item.IsEnd)
                {
                    return item;
                }

                idleTimeout.CancelAfter(idle);
                if (item.Text.Length > 0)
                {
                    answer.Append(item.Text);
                    progress?.Report(item.Text);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AssistantException(AssistantError.Timeout);
        }

        // Closed without saying it was complete: a cut answer must not pass for a whole one.
        throw new AssistantException(answer.Length > 0 ? AssistantError.Interrupted : AssistantError.InvalidResponse);
    }

    /// <summary>Who answered, how much and at what cost; never the SQL nor the answer.</summary>
    private void Record(
        AssistantPreparedRequest request, DateTimeOffset startedAt, long started, int outputLength,
        RequestOutcome outcome, AssistantError? error, decimal? cost)
    {
        try
        {
            _history.Add(new HistoryEntry
            {
                Timestamp = startedAt,
                ClientName = _options.ClientName,
                ConnectionId = request.Connection?.Id,
                ConnectionName = request.Connection?.Name,
                Tool = "assistant_" + request.Task.ToString().ToLowerInvariant(),
                DurationMs = (long)_time.GetElapsedTime(started).TotalMilliseconds,
                Outcome = outcome,
                ReasonDetail = error?.ToString(),
                Origin = RequestOrigin.Assistant,
                Assistant = new AssistantUsage(
                    request.Provider, request.Model, request.SystemText.Length + request.UserText.Length, outputLength, cost),
            });
        }
        catch (Exception ex)
        {
            // The answer was already paid for: a history failure must not hide it.
            _logger.LogError(ex, "Could not record the assistant call");
        }
    }

    private sealed class Target(ConnectionProfile? connection, AssistantEndpoint endpoint, string? key)
    {
        public ConnectionProfile? Connection { get; } = connection;
        public AssistantEndpoint Endpoint { get; } = endpoint;
        public string? Key { get; } = key;
    }
}
