namespace Doorman.Updates;

/// <summary>A published release that is newer than the running version and has both files the updater needs.</summary>
/// <param name="Version">Version from the tag, three numbers.</param>
/// <param name="Tag">Tag as published, e.g. v0.2.0.</param>
/// <param name="Name">Release title (may be empty).</param>
/// <param name="Notes">Release notes, plain text as written (Markdown source).</param>
/// <param name="MsiUrl">Download URL of Doorman-&lt;version&gt;.msi.</param>
/// <param name="ChecksumUrl">Download URL of Doorman-&lt;version&gt;.msi.sha256.</param>
public sealed record ReleaseInfo(Version Version, string Tag, string Name, string Notes, Uri MsiUrl, Uri ChecksumUrl)
{
    public string MsiFileName => UpdateAssets.MsiName(Version);
}

public enum UpdateCheckStatus
{
    /// <summary>The running version is the latest one (or newer).</summary>
    UpToDate,

    /// <summary>A newer release with both assets exists.</summary>
    Available,

    /// <summary>The check could not be completed (network, rate limit, bad answer, missing assets...).</summary>
    Failed,
}

public sealed record UpdateCheckResult(UpdateCheckStatus Status, ReleaseInfo? Release, string Reason)
{
    public static UpdateCheckResult UpToDate { get; } = new(UpdateCheckStatus.UpToDate, null, "");

    public static UpdateCheckResult Found(ReleaseInfo release) => new(UpdateCheckStatus.Available, release, "");

    public static UpdateCheckResult Failure(string reason) => new(UpdateCheckStatus.Failed, null, reason);
}

/// <summary>Bytes received so far and the total when the server said it (null otherwise).</summary>
public readonly record struct DownloadProgress(long BytesReceived, long? TotalBytes);

public enum UpdateFailure
{
    /// <summary>The URL is not https or not on a GitHub host.</summary>
    UnsafeUrl,

    /// <summary>The download failed (network, status code, size).</summary>
    Download,

    /// <summary>The .sha256 file is not in sha256sum format for this MSI.</summary>
    ChecksumFormat,

    /// <summary>The MSI hash differs from the published one. The MSI was deleted.</summary>
    ChecksumMismatch,
}

/// <summary>A download that must not be installed. <see cref="Failure"/> tells the UI which message to show.</summary>
public sealed class UpdateException : Exception
{
    public UpdateException(UpdateFailure failure, string message, Exception? inner = null) : base(message, inner) =>
        Failure = failure;

    public UpdateFailure Failure { get; }
}

/// <summary>An MSI that was downloaded and whose SHA-256 matched the published one.</summary>
public sealed record VerifiedUpdate(string MsiPath, Version Version);
