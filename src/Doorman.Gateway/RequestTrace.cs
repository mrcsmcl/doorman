namespace Doorman.Gateway;

using Doorman.Core;
using Microsoft.Extensions.Logging;

/// <summary>Collects what a single MCP call did and writes exactly one history entry when it completes.</summary>
internal sealed class RequestTrace
{
    private readonly TimeProvider _timeProvider;
    private readonly IHistoryRepository _history;
    private readonly IVault _vault;
    private readonly ILogger _logger;
    private readonly DateTimeOffset _startedAt;
    private readonly long _startTimestamp;
    private bool _completed;

    /// <summary>Starts the trace for one call of <paramref name="tool"/>.</summary>
    public RequestTrace(
        string tool,
        ClientContext client,
        TimeProvider timeProvider,
        IHistoryRepository history,
        IVault vault,
        ILogger logger)
    {
        Tool = tool;
        Client = client;
        _timeProvider = timeProvider;
        _history = history;
        _vault = vault;
        _logger = logger;
        _startedAt = timeProvider.GetUtcNow();
        _startTimestamp = timeProvider.GetTimestamp();
    }

    /// <summary>MCP tool name.</summary>
    public string Tool { get; }

    /// <summary>Caller identity.</summary>
    public ClientContext Client { get; }

    /// <summary>Connection id, when the connection was resolved.</summary>
    public Guid? ConnectionId { get; private set; }

    /// <summary>Connection name, when the connection was resolved.</summary>
    public string? ConnectionName { get; private set; }

    /// <summary>SQL text received from the AI (encrypted into the history).</summary>
    public string? Sql { get; set; }

    /// <summary>Comma-separated distinct statement kinds.</summary>
    public string Operations { get; private set; } = "";

    /// <summary>Total rows returned, when the call returned rows.</summary>
    public int? RowCount { get; set; }

    /// <summary>Total rows affected, when the call ran DML.</summary>
    public int? AffectedRows { get; set; }

    /// <summary>Rows the optimizer expects the read to return, when the connection limits them and it gave an estimate.</summary>
    public long? EstimatedRows { get; set; }

    /// <summary>The approval step was skipped because an active grant covered the request.</summary>
    public bool ViaGrant { get; set; }

    /// <summary>Who started the request: an AI (default) or the owner in the Console.</summary>
    public RequestOrigin Origin { get; init; } = RequestOrigin.Ai;

    /// <summary>Records the connection once it is known.</summary>
    public void UseConnection(ConnectionProfile profile)
    {
        ConnectionId = profile.Id;
        ConnectionName = profile.Name;
    }

    /// <summary>Records the distinct statement kinds of the analysis.</summary>
    public void SetStatements(SqlAnalysis analysis)
    {
        Operations = string.Join(",", analysis.Statements.Select(statement => statement.Kind.ToString()).Distinct());
    }

    /// <summary>Writes the history entry. Only the first call has any effect. Never throws.</summary>
    public void Complete(RequestOutcome outcome, BlockReason? reason = null, string? detail = null, string? databaseMessage = null)
    {
        if (_completed)
        {
            return;
        }

        _completed = true;

        try
        {
            var duration = _timeProvider.GetElapsedTime(_startTimestamp);
            _history.Add(new HistoryEntry
            {
                Timestamp = _startedAt,
                ClientId = Client.ClientId,
                ClientName = Client.Name,
                ConnectionId = ConnectionId,
                ConnectionName = ConnectionName,
                Tool = Tool,
                Operations = Operations,
                EncryptedSql = Encrypt(Sql),
                DurationMs = (long)duration.TotalMilliseconds,
                RowCount = RowCount,
                AffectedRows = AffectedRows,
                Outcome = outcome,
                Reason = reason,
                ReasonDetail = detail,
                EncryptedError = Encrypt(databaseMessage),
                EstimatedRows = EstimatedRows,
                ViaGrant = ViaGrant,
                Origin = Origin,
            });

            _logger.LogDebug("{Tool} finished: {Outcome} {Reason}.", Tool, outcome, reason);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not write the history entry for {Tool}.", Tool);
        }
    }

    private byte[]? Encrypt(string? text)
    {
        if (text is null || _vault.State != VaultState.Unlocked)
        {
            return null;
        }

        try
        {
            return _vault.Encrypt(text);
        }
        catch (VaultLockedException)
        {
            return null;
        }
    }
}
