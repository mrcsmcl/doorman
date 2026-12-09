using Doorman.Core;
using Microsoft.Extensions.Logging;

namespace Doorman.App.Services;

/// <summary>Deletes history older than the retention setting, shortly after startup and every 6 hours.</summary>
internal sealed class HistoryJanitor : IDisposable
{
    private readonly IHistoryRepository _history;
    private readonly ISettingsStore _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<HistoryJanitor> _logger;
    private Timer? _timer;

    public HistoryJanitor(IHistoryRepository history, ISettingsStore settings, TimeProvider time, ILogger<HistoryJanitor> logger)
    {
        _history = history;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    public void Start() =>
        _timer ??= new Timer(_ => Purge(), null, TimeSpan.FromMinutes(1), TimeSpan.FromHours(6));

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
    }

    private void Purge()
    {
        try
        {
            var days = _settings.Load().HistoryRetentionDays;
            if (days <= 0)
            {
                return;
            }

            var removed = _history.PurgeOlderThan(_time.GetUtcNow().AddDays(-days));
            if (removed > 0)
            {
                _logger.LogInformation("Removed {Count} history entries older than {Days} days", removed, days);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "History purge failed");
        }
    }
}
