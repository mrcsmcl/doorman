using System.Net;

namespace Doorman.Updates.Tests;

public sealed class UpdateCheckerTests
{
    private static readonly Version Current = new(0, 1, 0);

    private static (UpdateChecker Checker, StubHandler Handler, ListLogger Log) Create(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var handler = new StubHandler(respond);
        var log = new ListLogger();
        return (new UpdateChecker(new HttpClient(handler), "owner/repo", log), handler, log);
    }

    [Fact]
    public async Task Finds_newer_release_with_both_assets()
    {
        var (checker, handler, _) = Create(_ => StubHandler.Ok(Samples.ReleaseJson(body: "Line one\\nLine two")));

        var result = await checker.CheckAsync(Current);

        Assert.Equal(UpdateCheckStatus.Available, result.Status);
        var release = result.Release!;
        Assert.Equal(new Version(0, 2, 0), release.Version);
        Assert.Equal("v0.2.0", release.Tag);
        Assert.Equal("Line one\nLine two", release.Notes);
        Assert.Equal(Samples.MsiUrl, release.MsiUrl.ToString());
        Assert.Equal(Samples.ChecksumUrl, release.ChecksumUrl.ToString());

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://api.github.com/repos/owner/repo/releases/latest", request.RequestUri!.ToString());
        Assert.Equal("Doorman-Updater", request.Headers.UserAgent.ToString());
        Assert.Equal("application/vnd.github+json", request.Headers.Accept.ToString());
        Assert.Null(request.Headers.Authorization);
    }

    [Theory]
    [InlineData("v0.1.0")]
    [InlineData("v0.0.9")]
    public async Task Same_or_older_release_is_up_to_date(string tag)
    {
        var (checker, _, _) = Create(_ => StubHandler.Ok(Samples.ReleaseJson(tag: tag)));

        var result = await checker.CheckAsync(Current);

        Assert.Equal(UpdateCheckStatus.UpToDate, result.Status);
        Assert.Null(result.Release);
    }

    [Fact]
    public async Task Running_version_with_prerelease_suffix_is_compared_without_it()
    {
        Assert.True(UpdateAssets.TryParseVersion("0.2.0-beta.3+sha", out var running));
        var (checker, _, _) = Create(_ => StubHandler.Ok(Samples.ReleaseJson(tag: "v0.2.0")));

        Assert.Equal(UpdateCheckStatus.UpToDate, (await checker.CheckAsync(running)).Status);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Draft_and_prerelease_are_ignored(bool draft, bool prerelease)
    {
        var (checker, _, log) = Create(_ => StubHandler.Ok(Samples.ReleaseJson(draft: draft, prerelease: prerelease)));

        var result = await checker.CheckAsync(Current);

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Contains(log.Messages, m => m.Contains("draft or pre-release"));
    }

    [Theory]
    [InlineData("Doorman-0.2.0.msi")]
    [InlineData("Doorman-0.2.0.msi.sha256")]
    public async Task Release_missing_an_asset_is_not_an_update(string missing)
    {
        string[] all = ["Doorman-0.2.0.msi", "Doorman-0.2.0.msi.sha256"];
        var (checker, _, log) = Create(_ => StubHandler.Ok(Samples.ReleaseJson(assetNames: all.Where(a => a != missing).ToArray())));

        var result = await checker.CheckAsync(Current);

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Null(result.Release);
        Assert.Contains(log.Messages, m => m.Contains(missing));
    }

    [Fact]
    public async Task Assets_of_another_version_do_not_count()
    {
        var (checker, _, _) = Create(_ => StubHandler.Ok(Samples.ReleaseJson(assetNames: ["Doorman-0.1.5.msi", "Doorman-0.1.5.msi.sha256", "notes.txt"])));

        Assert.Equal(UpdateCheckStatus.Failed, (await checker.CheckAsync(Current)).Status);
    }

    [Fact]
    public async Task Release_without_assets_property_is_not_an_update()
    {
        var (checker, _, _) = Create(_ => StubHandler.Ok("""{"tag_name":"v0.2.0","draft":false,"prerelease":false}"""));

        Assert.Equal(UpdateCheckStatus.Failed, (await checker.CheckAsync(Current)).Status);
    }

    [Fact]
    public async Task Asset_on_a_foreign_host_is_not_an_update()
    {
        var (checker, _, _) = Create(_ => StubHandler.Ok(Samples.ReleaseJson(urlPrefix: "https://example.com/")));

        Assert.Equal(UpdateCheckStatus.Failed, (await checker.CheckAsync(Current)).Status);
    }

    [Fact]
    public async Task Asset_over_http_is_not_an_update()
    {
        var (checker, _, _) = Create(_ => StubHandler.Ok(Samples.ReleaseJson(urlPrefix: "http://github.com/owner/repo/releases/download/v0.2.0/")));

        Assert.Equal(UpdateCheckStatus.Failed, (await checker.CheckAsync(Current)).Status);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("""{"tag_name":42}""")]
    [InlineData("""{"tag_name":"nightly","assets":[]}""")]
    [InlineData("""{"tag_name":"v0.2.0","assets":"x"}""")]
    [InlineData("""{"tag_name":"v0.2.0","assets":[1,null,"a"]}""")]
    public async Task Malformed_json_means_no_update_and_does_not_throw(string body)
    {
        var (checker, _, log) = Create(_ => StubHandler.Ok(body));

        var result = await checker.CheckAsync(Current);

        Assert.NotEqual(UpdateCheckStatus.Available, result.Status);
        Assert.Null(result.Release);
        Assert.NotEmpty(log.Messages);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.MovedPermanently)]
    public async Task Error_status_means_no_update_with_logged_reason(HttpStatusCode status)
    {
        var (checker, _, log) = Create(_ => new HttpResponseMessage(status));

        var result = await checker.CheckAsync(Current);

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Contains(((int)status).ToString(), result.Reason);
        Assert.Contains(log.Messages, m => m.StartsWith("Warning"));
    }

    [Fact]
    public async Task Network_error_means_no_update()
    {
        var (checker, _, log) = Create(_ => throw new HttpRequestException("no route"));

        var result = await checker.CheckAsync(Current);

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Contains(log.Messages, m => m.Contains("no route"));
    }

    [Fact]
    public async Task Cancellation_is_passed_on()
    {
        var (checker, _, _) = Create(_ => StubHandler.Ok(Samples.ReleaseJson()));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => checker.CheckAsync(Current, cts.Token));
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("owner/repo/extra")]
    [InlineData("../repo")]
    [InlineData("owner/re po")]
    [InlineData("")]
    public void Rejects_a_repository_that_is_not_owner_slash_repo(string repository) =>
        Assert.Throws<ArgumentException>(() => new UpdateChecker(new HttpClient(), repository, Samples.Quiet));
}
