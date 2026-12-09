using System.Reflection;
using Doorman.Core;
using Doorman.Updates;
using Microsoft.Extensions.Logging;

namespace Doorman.App.Services;

/// <summary>
/// Looks for new releases (30 seconds after startup, then every 24 hours, when "Procurar atualizações automaticamente"
/// is on) and keeps the release that was found. Does nothing when this copy is not eligible (local build, portable copy).
/// Events are raised on a worker thread: subscribers marshal to the UI thread.
/// </summary>
public sealed class UpdateService : IDisposable
{
    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);

    private readonly UpdateEligibility _eligibility;
    private readonly ISettingsStore _settings;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _checking = new(1, 1);
    private readonly Lock _gate = new();
    private HttpClient? _http;
    private Timer? _timer;
    private ReleaseInfo? _available;
    private Version? _dismissed;

    public UpdateService(UpdateEligibility eligibility, ISettingsStore settings, ILoggerFactory loggers)
    {
        _eligibility = eligibility;
        _settings = settings;
        _loggers = loggers;
        _logger = loggers.CreateLogger<UpdateService>();
        CurrentVersion = ReadCurrentVersion();
    }

    /// <summary>Raised when the release to offer changes (found, or dismissed).</summary>
    public event EventHandler? AvailableChanged;

    public bool IsEligible => _eligibility.IsEligible;

    public UpdateDisabledReason DisabledReason => _eligibility.Reason;

    public Version CurrentVersion { get; }

    /// <summary>The release to offer in the InfoBar: found and not dismissed during this run.</summary>
    public ReleaseInfo? Offered
    {
        get
        {
            lock (_gate)
            {
                return _available is not null && _available.Version != _dismissed ? _available : null;
            }
        }
    }

    /// <summary>The newest release found, even when its InfoBar was dismissed.</summary>
    public ReleaseInfo? Available
    {
        get
        {
            lock (_gate)
            {
                return _available;
            }
        }
    }

    public void Start() =>
        _timer ??= new Timer(_ => _ = AutomaticCheckAsync(), null, FirstCheckDelay, CheckInterval);

    /// <summary>"Procurar agora": checks regardless of the automatic switch and offers the result again.</summary>
    public async Task<UpdateCheckResult> CheckNowAsync(CancellationToken cancellationToken = default)
    {
        if (!IsEligible)
        {
            return UpdateCheckResult.Failure("Updates are disabled for this copy");
        }

        var result = await RunCheckAsync(cancellationToken).ConfigureAwait(false);
        if (result.Status == UpdateCheckStatus.Available)
        {
            lock (_gate)
            {
                _dismissed = null;
            }

            AvailableChanged?.Invoke(this, EventArgs.Empty);
        }

        return result;
    }

    /// <summary>The InfoBar was closed: do not offer this version again until the app restarts.</summary>
    public void Dismiss(Version version)
    {
        lock (_gate)
        {
            _dismissed = version;
        }

        AvailableChanged?.Invoke(this, EventArgs.Empty);
    }

    public ILogger CreateLogger() => _logger;

    public UpdateDownloader CreateDownloader() => new(Http(), _loggers.CreateLogger<UpdateDownloader>());

    /// <summary>Starts the install of a verified MSI; the caller exits the app right after.</summary>
    public void StartInstall(VerifiedUpdate update) =>
        new UpdateInstaller(_loggers.CreateLogger<UpdateInstaller>())
            .Start(update, _eligibility.ExePath ?? Environment.ProcessPath ?? throw new InvalidOperationException("No exe path."));

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
        _http?.Dispose();
        _checking.Dispose();
    }

    private async Task AutomaticCheckAsync()
    {
        try
        {
            if (!IsEligible || !_settings.Load().CheckForUpdates)
            {
                return;
            }

            var previous = Offered?.Version;
            var result = await RunCheckAsync(CancellationToken.None).ConfigureAwait(false);
            if (result.Status == UpdateCheckStatus.Available && result.Release!.Version != previous)
            {
                AvailableChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Automatic update check failed");
        }
    }

    private async Task<UpdateCheckResult> RunCheckAsync(CancellationToken cancellationToken)
    {
        await _checking.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var checker = new UpdateChecker(Http(), _eligibility.Repository!, _loggers.CreateLogger<UpdateChecker>());
            var result = await checker.CheckAsync(CurrentVersion, cancellationToken).ConfigureAwait(false);
            if (result.Status != UpdateCheckStatus.Failed)
            {
                lock (_gate)
                {
                    _available = result.Release;
                }
            }

            return result;
        }
        finally
        {
            _checking.Release();
        }
    }

    private HttpClient Http() => _http ??= UpdateHttp.CreateClient();

    private static Version ReadCurrentVersion()
    {
        var text = typeof(UpdateService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return UpdateAssets.TryParseVersion(text, out var version) ? version : new Version(0, 0, 0);
    }
}
