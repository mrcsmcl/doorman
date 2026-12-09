using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Doorman.Core;

namespace Doorman.Security.Tests;

public sealed partial class ClientTokenServiceTests
{
    private readonly ClientTokenService _service = new();

    [Fact]
    public void Generate_TokenHasPrefixAndLength47()
    {
        GeneratedToken generated = _service.Generate();

        Assert.StartsWith("dmn_", generated.Token);
        Assert.Equal(47, generated.Token.Length);
    }

    [Fact]
    public void Generate_TokenUsesUrlSafeCharactersOnly()
    {
        GeneratedToken generated = _service.Generate();

        Assert.Matches(UrlSafeTokenPattern(), generated.Token);
    }

    [Fact]
    public void Generate_HundredCalls_ProduceUniqueTokens()
    {
        var tokens = new HashSet<string>();
        for (int i = 0; i < 100; i++)
        {
            tokens.Add(_service.Generate().Token);
        }

        Assert.Equal(100, tokens.Count);
    }

    [Fact]
    public void Hash_IsDeterministicAndIsSha256OfUtf8Token()
    {
        const string token = "dmn_exemplo";

        byte[] first = _service.Hash(token);
        byte[] second = _service.Hash(token);

        Assert.Equal(first, second);
        Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes(token)), first);
    }

    [Fact]
    public void Generate_HashMatchesHashOfToken()
    {
        GeneratedToken generated = _service.Generate();

        Assert.Equal(_service.Hash(generated.Token), generated.Hash);
    }

    [Fact]
    public void Generate_PrefixIsFirstEightCharacters()
    {
        GeneratedToken generated = _service.Generate();

        Assert.Equal(generated.Token[..8], generated.Prefix);
        Assert.Equal(8, generated.Prefix.Length);
    }

    [GeneratedRegex("^dmn_[A-Za-z0-9_-]{43}$")]
    private static partial Regex UrlSafeTokenPattern();
}
