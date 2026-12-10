using System.Globalization;

namespace Doorman.Updates;

/// <summary>Versions, asset names and URL rules shared by the checker and the downloader.</summary>
public static class UpdateAssets
{
    /// <summary>Doorman-&lt;version&gt;.msi (contract with tools/build-installer.ps1).</summary>
    public static string MsiName(Version version) => $"Doorman-{Format(version)}.msi";

    public static string ChecksumName(Version version) => MsiName(version) + ".sha256";

    /// <summary>"0.2.0": Major.Minor.Build, a missing build counts as 0.</summary>
    public static string Format(Version version) =>
        string.Create(CultureInfo.InvariantCulture, $"{version.Major}.{version.Minor}.{Math.Max(version.Build, 0)}");

    /// <summary>
    /// Parses "v0.2.0", "0.2", "1.2.3-beta.1" or "1.2.3+abc" to Major.Minor.Build. Suffixes after '-' or '+' are ignored
    /// and a fourth number is dropped.
    /// </summary>
    public static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var value = text.Trim();
        if (value.Length > 0 && (value[0] == 'v' || value[0] == 'V'))
        {
            value = value[1..];
        }

        var cut = value.IndexOfAny(['-', '+']);
        if (cut >= 0)
        {
            value = value[..cut];
        }

        var parts = value.Split('.');
        if (parts.Length is < 2 or > 4 || parts.Any(p => p.Length == 0 || p.Length > 9 || !p.All(char.IsAsciiDigit)))
        {
            return false;
        }

        var numbers = parts.Select(p => int.Parse(p, CultureInfo.InvariantCulture)).ToArray();
        version = new Version(numbers[0], numbers[1], numbers.Length > 2 ? numbers[2] : 0);
        return true;
    }

    /// <summary>True when <paramref name="candidate"/> is higher than <paramref name="current"/> on Major.Minor.Build.</summary>
    public static bool IsNewer(Version candidate, Version current) =>
        new Version(candidate.Major, candidate.Minor, Math.Max(candidate.Build, 0))
            .CompareTo(new Version(current.Major, current.Minor, Math.Max(current.Build, 0))) > 0;

    /// <summary>
    /// Only https on github.com or *.githubusercontent.com (where release assets are served), no credentials in the URL,
    /// default port.
    /// </summary>
    public static bool IsAllowedDownloadUrl(Uri? url)
    {
        if (url is null || !url.IsAbsoluteUri || url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length > 0 || !url.IsDefaultPort)
        {
            return false;
        }

        var host = url.Host.ToLowerInvariant();
        return host == "github.com" || host.EndsWith(".githubusercontent.com", StringComparison.Ordinal);
    }
}
