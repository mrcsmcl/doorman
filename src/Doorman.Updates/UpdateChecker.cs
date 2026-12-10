using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Doorman.Updates;

/// <summary>
/// Asks GitHub for the latest release of the repository and tells whether it is newer than the running version.
/// Never throws (except for cancellation): every problem becomes a Failed result with a reason that is also logged.
/// </summary>
public sealed partial class UpdateChecker
{
    private const int MaximumResponseBytes = 2 * 1024 * 1024;
    private const int MaximumNotesLength = 8000;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly string _repository;
    private readonly ILogger _logger;

    /// <param name="http">Must not follow redirects on its own (see <see cref="UpdateHttp.CreateClient"/>).</param>
    /// <param name="repository">"owner/repo".</param>
    public UpdateChecker(HttpClient http, string repository, ILogger logger)
    {
        if (!RepositoryPattern().IsMatch(repository))
        {
            throw new ArgumentException("Repository must be owner/repo.", nameof(repository));
        }

        _http = http;
        _repository = repository;
        _logger = logger;
    }

    public async Task<UpdateCheckResult> CheckAsync(Version current, CancellationToken cancellationToken = default)
    {
        var url = $"https://api.github.com/repos/{_repository}/releases/latest";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Doorman-Updater", null));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return Fail($"{url} answered {(int)response.StatusCode} {response.StatusCode}");
            }

            await response.Content.LoadIntoBufferAsync(MaximumResponseBytes, timeout.Token).ConfigureAwait(false);
            var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            return Evaluate(json, current);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Fail($"{url} timed out");
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or IOException or UriFormatException)
        {
            return Fail($"{url} failed: {ex.Message}");
        }
    }

    /// <summary>Reads the release JSON and decides. No network.</summary>
    internal UpdateCheckResult Evaluate(string json, Version current)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Fail("Release answer is not an object");
            }

            if (Flag(root, "draft") || Flag(root, "prerelease"))
            {
                return Fail("Latest release is a draft or pre-release");
            }

            var tag = Text(root, "tag_name");
            if (!UpdateAssets.TryParseVersion(tag, out var version))
            {
                return Fail($"Release tag '{Truncate(tag, 40)}' is not a version");
            }

            if (!UpdateAssets.IsNewer(version, current))
            {
                _logger.LogInformation("Update check: {Current} is up to date (latest release {Tag})", UpdateAssets.Format(current), Truncate(tag, 40));
                return UpdateCheckResult.UpToDate;
            }

            var msiName = UpdateAssets.MsiName(version);
            var checksumName = UpdateAssets.ChecksumName(version);
            Uri? msi = null;
            Uri? checksum = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    if (asset.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var name = Text(asset, "name");
                    var link = Text(asset, "browser_download_url");
                    if (name.Equals(msiName, StringComparison.OrdinalIgnoreCase))
                    {
                        msi = ParseUrl(link);
                    }
                    else if (name.Equals(checksumName, StringComparison.OrdinalIgnoreCase))
                    {
                        checksum = ParseUrl(link);
                    }
                }
            }

            if (msi is null || checksum is null)
            {
                return Fail($"Release {Truncate(tag, 40)} has no valid {msiName} and {checksumName} assets");
            }

            var release = new ReleaseInfo(version, tag, Text(root, "name"), Truncate(Text(root, "body"), MaximumNotesLength), msi, checksum);
            _logger.LogInformation("Update check: version {Version} is available ({Url})", UpdateAssets.Format(version), msi);
            return UpdateCheckResult.Found(release);
        }
        catch (JsonException ex)
        {
            return Fail($"Release answer is not valid JSON: {ex.Message}");
        }
    }

    private UpdateCheckResult Fail(string reason)
    {
        _logger.LogWarning("Update check skipped: {Reason}", reason);
        return UpdateCheckResult.Failure(reason);
    }

    private static Uri? ParseUrl(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var url) && UpdateAssets.IsAllowedDownloadUrl(url) ? url : null;

    private static bool Flag(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static string Truncate(string text, int length) => text.Length <= length ? text : text[..length];

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]*/[A-Za-z0-9][A-Za-z0-9._-]*$")]
    private static partial Regex RepositoryPattern();
}
