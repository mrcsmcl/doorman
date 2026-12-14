using Doorman.Storage;
using Microsoft.Extensions.Logging;

namespace Doorman.App.Services;

/// <summary>
/// Calls <see cref="AutoBackupService.RunIfDue"/> shortly after startup and then every hour, so the daily copy is made
/// when the app opens and, if it stays open past midnight, the next day. The service decides whether a copy is due.
/// </summary>
internal sealed class AutoBackupScheduler : IDisposable
{
    private readonly AutoBackupService _service;
    private readonly ILogger<AutoBackupScheduler> _logger;
    private Timer? _timer;

    public AutoBackupScheduler(AutoBackupService service, ILogger<AutoBackupScheduler> logger)
    {
        _service = service;
        _logger = logger;
    }

    public void Start() =>
        _timer ??= new Timer(_ => Tick(), null, TimeSpan.FromSeconds(15), TimeSpan.FromHours(1));

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
    }

    private void Tick()
    {
        try
        {
            _service.RunIfDue();
        }
        catch (Exception ex)
        {
            // I/O problems come back as a result and an event; anything else must not kill the timer thread.
            _logger.LogWarning(ex, "Automatic backup check failed");
        }
    }
}
