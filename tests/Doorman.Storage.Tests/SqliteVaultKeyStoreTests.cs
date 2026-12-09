using Doorman.Core;

namespace Doorman.Storage.Tests;

public sealed class SqliteVaultKeyStoreTests : IDisposable
{
    private readonly TestDatabase _test = new();
    private readonly SqliteVaultKeyStore _store;

    public SqliteVaultKeyStoreTests()
    {
        _store = new SqliteVaultKeyStore(_test.Database);
    }

    public void Dispose() => _test.Dispose();

    [Fact]
    public void Load_WhenEmpty_ReturnsNull()
    {
        Assert.Null(_store.Load());
    }

    [Fact]
    public void SaveThenLoad_RoundTripsBothWraps()
    {
        var material = new VaultKeyMaterial
        {
            Salt = [1, 2, 3, 4, 5, 6, 7, 8],
            Iterations = 600_000,
            PasswordWrappedKey = [10, 11, 12],
            WindowsWrappedKey = [20, 21],
            CreatedAt = TestData.Now,
        };

        _store.Save(material);
        var loaded = _store.Load();

        Assert.NotNull(loaded);
        Assert.Equal(material.Salt, loaded.Salt);
        Assert.Equal(600_000, loaded.Iterations);
        Assert.Equal(material.PasswordWrappedKey, loaded.PasswordWrappedKey);
        Assert.Equal(material.WindowsWrappedKey, loaded.WindowsWrappedKey);
        Assert.Equal(TestData.Now, loaded.CreatedAt);
    }

    [Fact]
    public void SaveThenLoad_RoundTripsNullWraps()
    {
        _store.Save(new VaultKeyMaterial
        {
            Salt = [1],
            Iterations = 1,
            PasswordWrappedKey = null,
            WindowsWrappedKey = null,
            CreatedAt = TestData.Now,
        });

        var loaded = _store.Load();

        Assert.NotNull(loaded);
        Assert.Null(loaded.PasswordWrappedKey);
        Assert.Null(loaded.WindowsWrappedKey);
    }

    [Fact]
    public void Save_Again_ReplacesTheSingleRow()
    {
        _store.Save(new VaultKeyMaterial { Salt = [1], Iterations = 1, CreatedAt = TestData.Now });
        _store.Save(new VaultKeyMaterial { Salt = [2], Iterations = 2, WindowsWrappedKey = [3], CreatedAt = TestData.Now });

        var loaded = _store.Load();

        Assert.Equal(new byte[] { 2 }, loaded?.Salt);
        Assert.Equal(2, loaded?.Iterations);
        Assert.Equal(1L, _test.Scalar("SELECT COUNT(*) FROM vault"));
    }

    [Fact]
    public void Delete_RemovesKeyMaterial()
    {
        _store.Save(new VaultKeyMaterial { Salt = [1], Iterations = 1, CreatedAt = TestData.Now });

        _store.Delete();

        Assert.Null(_store.Load());
    }
}
