namespace Doorman.Updates;

public static class UpdateHttp
{
    /// <summary>
    /// HttpClient for the updater. Redirects are off on purpose: the downloader follows them itself so that every hop
    /// is checked against the https/GitHub rules. No overall timeout: callers set their own.
    /// </summary>
    public static HttpClient CreateClient() =>
        new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(20) })
        {
            Timeout = System.Threading.Timeout.InfiniteTimeSpan,
        };
}
