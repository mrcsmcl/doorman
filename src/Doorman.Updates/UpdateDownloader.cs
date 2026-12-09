using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Doorman.Updates;

/// <summary>
/// Downloads the MSI and its .sha256 into a fresh folder under %TEMP%\Doorman-update\&lt;version&gt; and checks the hash.
/// https only, GitHub hosts only (every redirect hop is checked). An MSI that does not match is deleted and never returned.
/// </summary>
public sealed partial class UpdateDownloader
{
    private const long MaximumMsiBytes = 500L * 1024 * 1024;
    private const int MaximumChecksumBytes = 4096;
    private const int MaximumRedirects = 5;
    private static readonly TimeSpan ChecksumTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MsiTimeout = TimeSpan.FromMinutes(30);

    private readonly HttpClient _http;
    private readonly ILogger _logger;
    private readonly string _rootFolder;

    /// <param name="http">Must not follow redirects on its own (see <see cref="UpdateHttp.CreateClient"/>).</param>
    /// <param name="rootFolder">Parent of the per-version folders. Default: %TEMP%\Doorman-update.</param>
    public UpdateDownloader(HttpClient http, ILogger logger, string? rootFolder = null)
    {
        _http = http;
        _logger = logger;
        _rootFolder = rootFolder ?? Path.Combine(Path.GetTempPath(), "Doorman-update");
    }

    /// <exception cref="UpdateException">The update must not be installed.</exception>
    public async Task<VerifiedUpdate> DownloadAsync(
        ReleaseInfo release,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!UpdateAssets.IsAllowedDownloadUrl(release.MsiUrl) || !UpdateAssets.IsAllowedDownloadUrl(release.ChecksumUrl))
        {
            throw new UpdateException(UpdateFailure.UnsafeUrl, "Update URLs must be https on GitHub hosts.");
        }

        var folder = Path.Combine(_rootFolder, UpdateAssets.Format(release.Version));
        var msiPath = Path.Combine(folder, release.MsiFileName);
        try
        {
            PrepareFolder(folder);

            _logger.LogInformation("Downloading update checksum {Url}", release.ChecksumUrl);
            var expected = ParseChecksum(await ReadChecksumAsync(release.ChecksumUrl, cancellationToken).ConfigureAwait(false), release.MsiFileName);

            _logger.LogInformation("Downloading update {Url}", release.MsiUrl);
            await DownloadMsiAsync(release.MsiUrl, msiPath, progress, cancellationToken).ConfigureAwait(false);

            string actual;
            await using (var stream = new FileStream(msiPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
            }

            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogError("Update {Version} rejected: SHA-256 does not match the published one", UpdateAssets.Format(release.Version));
                throw new UpdateException(UpdateFailure.ChecksumMismatch, "The downloaded file does not match the published SHA-256.");
            }

            _logger.LogInformation("Update {Version} downloaded and verified", UpdateAssets.Format(release.Version));
            return new VerifiedUpdate(msiPath, release.Version);
        }
        catch
        {
            TryDelete(msiPath);
            throw;
        }
    }

    /// <summary>Reads "&lt;hex&gt;  &lt;file name&gt;" (sha256sum output) and returns the hex. The name must be the MSI's.</summary>
    internal static string ParseChecksum(string text, string msiFileName)
    {
        var line = text.TrimStart('﻿').Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.Length > 0);
        var match = line is null ? null : ChecksumLine().Match(line);
        if (match is null || !match.Success || !match.Groups[2].Value.Equals(msiFileName, StringComparison.OrdinalIgnoreCase))
        {
            throw new UpdateException(UpdateFailure.ChecksumFormat, "The .sha256 file is not in sha256sum format for this MSI.");
        }

        return match.Groups[1].Value.ToLowerInvariant();
    }

    private async Task<string> ReadChecksumAsync(Uri url, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ChecksumTimeout);
        try
        {
            using var response = await GetAsync(url, timeout.Token).ConfigureAwait(false);
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var buffer = new byte[MaximumChecksumBytes + 1];
            var total = 0;
            int read;
            while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), timeout.Token).ConfigureAwait(false)) > 0)
            {
                total += read;
            }

            if (total > MaximumChecksumBytes)
            {
                throw new UpdateException(UpdateFailure.ChecksumFormat, "The .sha256 file is too large.");
            }

            return Encoding.UTF8.GetString(buffer, 0, total);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new UpdateException(UpdateFailure.Download, "Timed out downloading the .sha256 file.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new UpdateException(UpdateFailure.Download, "Could not download the .sha256 file.", ex);
        }
    }

    private async Task DownloadMsiAsync(Uri url, string path, IProgress<DownloadProgress>? progress, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(MsiTimeout);
        try
        {
            using var response = await GetAsync(url, timeout.Token).ConfigureAwait(false);
            var total = response.Content.Headers.ContentLength;
            if (total > MaximumMsiBytes)
            {
                throw new UpdateException(UpdateFailure.Download, "The update file is too large.");
            }

            await using var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            var buffer = new byte[81920];
            long received = 0;
            progress?.Report(new DownloadProgress(0, total));
            int read;
            while ((read = await source.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
            {
                received += read;
                if (received > MaximumMsiBytes)
                {
                    throw new UpdateException(UpdateFailure.Download, "The update file is too large.");
                }

                await target.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
                progress?.Report(new DownloadProgress(received, total));
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new UpdateException(UpdateFailure.Download, "Timed out downloading the update.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new UpdateException(UpdateFailure.Download, "Could not download the update.", ex);
        }
    }

    /// <summary>GET that follows redirects by hand, accepting only allowed URLs at every hop. Returns a 200 response.</summary>
    private async Task<HttpResponseMessage> GetAsync(Uri url, CancellationToken cancellationToken)
    {
        var current = url;
        for (var hop = 0; hop <= MaximumRedirects; hop++)
        {
            if (!UpdateAssets.IsAllowedDownloadUrl(current))
            {
                throw new UpdateException(UpdateFailure.UnsafeUrl, "A redirect left https/GitHub.");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Doorman-Updater", null));
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                return response;
            }

            var location = response.Headers.Location;
            var status = response.StatusCode;
            response.Dispose();
            if (status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect && location is not null)
            {
                current = location.IsAbsoluteUri ? location : new Uri(current, location);
                continue;
            }

            throw new UpdateException(UpdateFailure.Download, $"The server answered {(int)status}.");
        }

        throw new UpdateException(UpdateFailure.Download, "Too many redirects.");
    }

    private static void PrepareFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }

            Directory.CreateDirectory(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UpdateException(UpdateFailure.Download, "Could not prepare the download folder.", ex);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: the file was never handed to the installer.
        }
    }

    [GeneratedRegex(@"^([0-9a-fA-F]{64}) [ *](.+)$")]
    private static partial Regex ChecksumLine();
}
