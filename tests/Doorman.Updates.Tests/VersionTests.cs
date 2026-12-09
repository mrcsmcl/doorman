namespace Doorman.Updates.Tests;

public sealed class VersionTests
{
    [Theory]
    [InlineData("v0.2.0", "0.2.0")]
    [InlineData("0.2.0", "0.2.0")]
    [InlineData("V1.10.3", "1.10.3")]
    [InlineData("v0.2", "0.2.0")]
    [InlineData("1.2.3-beta.1", "1.2.3")]
    [InlineData("1.2.3+abc123", "1.2.3")]
    [InlineData("1.2.3.4", "1.2.3")]
    [InlineData(" v2.0.1 ", "2.0.1")]
    public void Parses_tags_and_ignores_suffixes(string text, string expected)
    {
        Assert.True(UpdateAssets.TryParseVersion(text, out var version));
        Assert.Equal(expected, UpdateAssets.Format(version));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("latest")]
    [InlineData("v")]
    [InlineData("1")]
    [InlineData("1..2")]
    [InlineData("1.2.x")]
    [InlineData("1.2.3.4.5")]
    [InlineData("-1.2.3")]
    [InlineData("99999999999.1.1")]
    public void Rejects_text_that_is_not_a_version(string text) =>
        Assert.False(UpdateAssets.TryParseVersion(text, out _));

    [Fact]
    public void Rejects_null() => Assert.False(UpdateAssets.TryParseVersion(null, out _));

    [Theory]
    [InlineData("0.2.0", "0.1.0", true)]
    [InlineData("0.1.1", "0.1.0", true)]
    [InlineData("1.0.0", "0.9.9", true)]
    [InlineData("0.10.0", "0.9.0", true)]
    [InlineData("0.1.0", "0.1.0", false)]
    [InlineData("0.1.0", "0.2.0", false)]
    [InlineData("0.1", "0.1.0", false)]
    public void Compares_on_major_minor_build(string candidate, string current, bool newer)
    {
        Assert.True(UpdateAssets.TryParseVersion(candidate, out var a));
        Assert.True(UpdateAssets.TryParseVersion(current, out var b));
        Assert.Equal(newer, UpdateAssets.IsNewer(a, b));
    }

    [Fact]
    public void Running_version_with_four_parts_is_compared_on_three()
    {
        var current = new Version(0, 1, 0, 7);
        Assert.False(UpdateAssets.IsNewer(new Version(0, 1, 0), current));
        Assert.True(UpdateAssets.IsNewer(new Version(0, 1, 1), current));
    }

    [Fact]
    public void Asset_names_follow_the_release_contract()
    {
        var version = new Version(0, 2, 0);
        Assert.Equal("Doorman-0.2.0.msi", UpdateAssets.MsiName(version));
        Assert.Equal("Doorman-0.2.0.msi.sha256", UpdateAssets.ChecksumName(version));
        Assert.Equal("Doorman-0.2.0.msi", UpdateAssets.MsiName(new Version(0, 2)));
    }

    [Theory]
    [InlineData("https://github.com/owner/repo/releases/download/v1/a.msi", true)]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset/1/a.msi?x=1", true)]
    [InlineData("https://release-assets.githubusercontent.com/a", true)]
    [InlineData("http://github.com/owner/repo/a.msi", false)]
    [InlineData("https://example.com/a.msi", false)]
    [InlineData("https://github.com.evil.example/a.msi", false)]
    [InlineData("https://evilgithub.com/a.msi", false)]
    [InlineData("https://githubusercontent.com/a.msi", false)]
    [InlineData("https://notgithubusercontent.com/a.msi", false)]
    [InlineData("https://user:pw@github.com/a.msi", false)]
    [InlineData("https://github.com:8443/a.msi", false)]
    [InlineData("ftp://github.com/a.msi", false)]
    [InlineData("file:///C:/a.msi", false)]
    public void Only_https_on_github_hosts_is_allowed(string url, bool allowed) =>
        Assert.Equal(allowed, UpdateAssets.IsAllowedDownloadUrl(new Uri(url)));

    [Fact]
    public void Relative_or_null_url_is_not_allowed()
    {
        Assert.False(UpdateAssets.IsAllowedDownloadUrl(null));
        Assert.False(UpdateAssets.IsAllowedDownloadUrl(new Uri("/a.msi", UriKind.Relative)));
    }
}
