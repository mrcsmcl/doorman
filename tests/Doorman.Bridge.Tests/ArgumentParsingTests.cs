using Doorman.Bridge;

namespace Doorman.Bridge.Tests;

public sealed class ArgumentParsingTests
{
    [Fact]
    public void NoArguments_UsesDefaults()
    {
        var result = BridgeArguments.Parse([]);

        Assert.Null(result.Error);
        Assert.False(result.ShowHelp);
        Assert.NotNull(result.Options);
        Assert.Equal("http://127.0.0.1:7410/mcp", result.Options.Url.ToString());
        Assert.Equal("DOORMAN_TOKEN", result.Options.TokenEnvironmentVariable);
        Assert.False(result.Options.Verbose);
    }

    [Fact]
    public void UrlAndTokenEnv_AreRead_InBothForms()
    {
        var separate = BridgeArguments.Parse(["--url", "http://localhost:9000/mcp", "--token-env", "MY_TOKEN"]);
        Assert.Null(separate.Error);
        Assert.Equal("http://localhost:9000/mcp", separate.Options!.Url.ToString());
        Assert.Equal("MY_TOKEN", separate.Options.TokenEnvironmentVariable);

        var joined = BridgeArguments.Parse(["--url=https://127.0.0.1:7443/mcp", "--token-env=OTHER_TOKEN"]);
        Assert.Null(joined.Error);
        Assert.Equal("https://127.0.0.1:7443/mcp", joined.Options!.Url.ToString());
        Assert.Equal("OTHER_TOKEN", joined.Options.TokenEnvironmentVariable);
    }

    [Fact]
    public void Verbose_IsSet()
    {
        var result = BridgeArguments.Parse(["--verbose"]);

        Assert.Null(result.Error);
        Assert.True(result.Options!.Verbose);
    }

    [Fact]
    public void Help_ReturnsHelpWithoutOptions()
    {
        var result = BridgeArguments.Parse(["--help"]);

        Assert.True(result.ShowHelp);
        Assert.Null(result.Options);
        Assert.Null(result.Error);
    }

    [Theory]
    [InlineData("--url")]
    [InlineData("--token-env")]
    public void MissingValue_IsAnError(string option)
    {
        var result = BridgeArguments.Parse([option]);

        Assert.NotNull(result.Error);
        Assert.Null(result.Options);
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("127.0.0.1:7410/mcp")]
    [InlineData("ftp://127.0.0.1/mcp")]
    public void UrlThatIsNotAbsoluteHttp_IsAnError(string url)
    {
        var result = BridgeArguments.Parse(["--url", url]);

        Assert.NotNull(result.Error);
        Assert.Null(result.Options);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1BAD")]
    [InlineData("HAS-DASH")]
    [InlineData("HAS SPACE")]
    public void TokenEnvThatIsNotAVariableName_IsAnError(string name)
    {
        var result = BridgeArguments.Parse(["--token-env", name]);

        Assert.NotNull(result.Error);
        Assert.Null(result.Options);
    }

    [Theory]
    [InlineData("--unknown")]
    [InlineData("stray")]
    [InlineData("--verbose=yes")]
    [InlineData("--help=1")]
    public void UnknownOrMalformedArgument_IsAnError(string argument)
    {
        var result = BridgeArguments.Parse([argument]);

        Assert.NotNull(result.Error);
        Assert.Null(result.Options);
    }

    [Fact]
    public void ValueThatLooksLikeAnOption_IsTreatedAsMissing()
    {
        var result = BridgeArguments.Parse(["--url", "--verbose"]);

        Assert.NotNull(result.Error);
    }
}
