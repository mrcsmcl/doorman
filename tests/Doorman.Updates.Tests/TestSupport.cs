using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Doorman.Updates.Tests;

/// <summary>HttpMessageHandler that answers from a function and records the requests.</summary>
internal sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Requests.Add(request);
        return Task.FromResult(respond(request));
    }

    public static HttpResponseMessage Ok(string text) =>
        new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8) };

    public static HttpResponseMessage Ok(byte[] bytes) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    public static HttpResponseMessage Redirect(string location) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(location, UriKind.RelativeOrAbsolute) } };
}

internal sealed class ListLogger : ILogger
{
    public List<string> Messages { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Messages.Add($"{logLevel}: {formatter(state, exception)}");
}

internal static class Samples
{
    public static ILogger Quiet => NullLogger.Instance;

    public const string MsiUrl = "https://github.com/owner/repo/releases/download/v0.2.0/Doorman-0.2.0.msi";
    public const string ChecksumUrl = "https://github.com/owner/repo/releases/download/v0.2.0/Doorman-0.2.0.msi.sha256";

    /// <summary>Release JSON as the GitHub API returns it, reduced to the fields the updater reads.</summary>
    public static string ReleaseJson(
        string tag = "v0.2.0",
        string[]? assetNames = null,
        bool draft = false,
        bool prerelease = false,
        string body = "Notes",
        string urlPrefix = "https://github.com/owner/repo/releases/download/v0.2.0/")
    {
        assetNames ??= ["Doorman-0.2.0.msi", "Doorman-0.2.0.msi.sha256"];
        var assets = string.Join(",", assetNames.Select(n => $$"""{"name":"{{n}}","browser_download_url":"{{urlPrefix}}{{n}}"}"""));
        return $$"""{"tag_name":"{{tag}}","name":"Doorman {{tag}}","draft":{{draft.ToString().ToLowerInvariant()}},"prerelease":{{prerelease.ToString().ToLowerInvariant()}},"body":"{{body}}","assets":[{{assets}}]}""";
    }

    public static ReleaseInfo Release(string msiUrl = MsiUrl, string checksumUrl = ChecksumUrl) =>
        new(new Version(0, 2, 0), "v0.2.0", "Doorman v0.2.0", "Notes", new Uri(msiUrl), new Uri(checksumUrl));

    public static string TempFolder() => Path.Combine(Path.GetTempPath(), "doorman-updates-tests", Guid.NewGuid().ToString("N"));
}
