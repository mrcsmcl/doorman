using System.Security.Cryptography;
using System.Text;

namespace Doorman.Updates.Tests;

public sealed class UpdateDownloaderTests : IDisposable
{
    private readonly string _root = Samples.TempFolder();

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private UpdateDownloader Create(StubHandler handler) => new(new HttpClient(handler), Samples.Quiet, _root);

    private static StubHandler Serving(byte[] msi, string checksumText) => new(request =>
        request.RequestUri!.AbsolutePath.EndsWith(".sha256", StringComparison.Ordinal)
            ? StubHandler.Ok(checksumText)
            : StubHandler.Ok(msi));

    [Fact]
    public async Task Matching_hash_returns_the_msi_in_a_version_folder()
    {
        var msi = Encoding.UTF8.GetBytes("pretend msi");
        var downloader = Create(Serving(msi, $"{Sha(msi)}  Doorman-0.2.0.msi\n"));

        var result = await downloader.DownloadAsync(Samples.Release());

        Assert.Equal(Path.Combine(_root, "0.2.0", "Doorman-0.2.0.msi"), result.MsiPath);
        Assert.Equal(msi, await File.ReadAllBytesAsync(result.MsiPath));
    }

    [Fact]
    public async Task Hash_comparison_ignores_case_and_accepts_binary_marker()
    {
        var msi = Encoding.UTF8.GetBytes("pretend msi");
        var downloader = Create(Serving(msi, $"{Sha(msi).ToUpperInvariant()} *Doorman-0.2.0.msi\r\n"));

        var result = await downloader.DownloadAsync(Samples.Release());

        Assert.True(File.Exists(result.MsiPath));
    }

    [Fact]
    public async Task Hash_mismatch_deletes_the_msi_and_fails()
    {
        var msi = Encoding.UTF8.GetBytes("tampered");
        var downloader = Create(Serving(msi, $"{Sha(Encoding.UTF8.GetBytes("original"))}  Doorman-0.2.0.msi"));

        var ex = await Assert.ThrowsAsync<UpdateException>(() => downloader.DownloadAsync(Samples.Release()));

        Assert.Equal(UpdateFailure.ChecksumMismatch, ex.Failure);
        Assert.False(File.Exists(Path.Combine(_root, "0.2.0", "Doorman-0.2.0.msi")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a checksum")]
    [InlineData("abc  Doorman-0.2.0.msi")]
    public async Task Bad_checksum_file_fails_before_downloading_the_msi(string checksumText)
    {
        var handler = Serving([1, 2, 3], checksumText);
        var downloader = Create(handler);

        var ex = await Assert.ThrowsAsync<UpdateException>(() => downloader.DownloadAsync(Samples.Release()));

        Assert.Equal(UpdateFailure.ChecksumFormat, ex.Failure);
        Assert.DoesNotContain(handler.Requests, r => r.RequestUri!.AbsolutePath.EndsWith(".msi", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Checksum_for_another_file_name_is_rejected()
    {
        var msi = new byte[] { 1, 2, 3 };
        var downloader = Create(Serving(msi, $"{Sha(msi)}  Other.msi"));

        var ex = await Assert.ThrowsAsync<UpdateException>(() => downloader.DownloadAsync(Samples.Release()));

        Assert.Equal(UpdateFailure.ChecksumFormat, ex.Failure);
    }

    [Theory]
    [InlineData("http://github.com/owner/repo/releases/download/v0.2.0/Doorman-0.2.0.msi", Samples.ChecksumUrl)]
    [InlineData("https://example.com/Doorman-0.2.0.msi", Samples.ChecksumUrl)]
    [InlineData(Samples.MsiUrl, "http://github.com/x.sha256")]
    [InlineData(Samples.MsiUrl, "https://evil.example/x.sha256")]
    public async Task Non_https_or_foreign_urls_are_refused_without_any_request(string msiUrl, string checksumUrl)
    {
        var handler = Serving([1], "");
        var downloader = Create(handler);

        var ex = await Assert.ThrowsAsync<UpdateException>(() => downloader.DownloadAsync(Samples.Release(msiUrl, checksumUrl)));

        Assert.Equal(UpdateFailure.UnsafeUrl, ex.Failure);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("http://objects.githubusercontent.com/a")]
    [InlineData("https://example.com/a")]
    public async Task Redirect_off_github_or_to_http_is_refused(string target)
    {
        var handler = new StubHandler(request =>
            request.RequestUri!.Host == "github.com" ? StubHandler.Redirect(target) : StubHandler.Ok("x"));
        var downloader = Create(handler);

        var ex = await Assert.ThrowsAsync<UpdateException>(() => downloader.DownloadAsync(Samples.Release()));

        Assert.Equal(UpdateFailure.UnsafeUrl, ex.Failure);
        Assert.DoesNotContain(handler.Requests, r => r.RequestUri!.Host == "example.com");
    }

    [Fact]
    public async Task Redirect_to_githubusercontent_is_followed()
    {
        var msi = Encoding.UTF8.GetBytes("via cdn");
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.Host == "github.com")
            {
                return StubHandler.Redirect("https://objects.githubusercontent.com/asset?name=" + Path.GetFileName(request.RequestUri.AbsolutePath));
            }

            return request.RequestUri.Query.EndsWith(".sha256", StringComparison.Ordinal)
                ? StubHandler.Ok($"{Sha(msi)}  Doorman-0.2.0.msi")
                : StubHandler.Ok(msi);
        });

        var result = await Create(handler).DownloadAsync(Samples.Release());

        Assert.Equal(msi, await File.ReadAllBytesAsync(result.MsiPath));
        Assert.All(handler.Requests, r => Assert.Equal("Doorman-Updater", r.Headers.UserAgent.ToString()));
    }

    [Fact]
    public async Task Server_error_is_a_download_failure_and_leaves_no_msi()
    {
        var downloader = Create(new StubHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)));

        var ex = await Assert.ThrowsAsync<UpdateException>(() => downloader.DownloadAsync(Samples.Release()));

        Assert.Equal(UpdateFailure.Download, ex.Failure);
    }

    [Fact]
    public async Task Reports_progress_up_to_the_full_size()
    {
        var msi = new byte[200_000];
        Random.Shared.NextBytes(msi);
        var reports = new List<DownloadProgress>();
        var progress = new SyncProgress(reports.Add);

        await Create(Serving(msi, $"{Sha(msi)}  Doorman-0.2.0.msi")).DownloadAsync(Samples.Release(), progress);

        Assert.NotEmpty(reports);
        Assert.Equal(msi.Length, reports[^1].BytesReceived);
        Assert.True(reports.Zip(reports.Skip(1)).All(p => p.Second.BytesReceived >= p.First.BytesReceived));
    }

    [Fact]
    public async Task Cancellation_stops_and_removes_the_partial_file()
    {
        using var cts = new CancellationTokenSource();
        var msi = new byte[1000];
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(".sha256", StringComparison.Ordinal))
            {
                return StubHandler.Ok($"{Sha(msi)}  Doorman-0.2.0.msi");
            }

            cts.Cancel();
            return StubHandler.Ok(msi);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Create(handler).DownloadAsync(Samples.Release(), null, cts.Token));

        Assert.False(File.Exists(Path.Combine(_root, "0.2.0", "Doorman-0.2.0.msi")));
    }

    [Fact]
    public async Task Starts_from_a_fresh_folder()
    {
        var folder = Path.Combine(_root, "0.2.0");
        Directory.CreateDirectory(folder);
        var stale = Path.Combine(folder, "old.txt");
        await File.WriteAllTextAsync(stale, "old");
        var msi = new byte[] { 9 };

        await Create(Serving(msi, $"{Sha(msi)}  Doorman-0.2.0.msi")).DownloadAsync(Samples.Release());

        Assert.False(File.Exists(stale));
    }

    private sealed class SyncProgress(Action<DownloadProgress> report) : IProgress<DownloadProgress>
    {
        public void Report(DownloadProgress value) => report(value);
    }
}
