using Doorman.Core;

namespace Doorman.Storage.Tests;

public sealed class SqliteClientRepositoryTests : IDisposable
{
    private readonly TestDatabase _test = new();
    private readonly SqliteClientRepository _repository;

    public SqliteClientRepositoryTests()
    {
        _repository = new SqliteClientRepository(_test.Database);
    }

    public void Dispose() => _test.Dispose();

    [Fact]
    public void SaveThenGetById_RoundTripsIncludingAllowedConnectionIds()
    {
        var allowed = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var client = TestData.Client("Cursor") with
        {
            Kind = AiClientKind.Cursor,
            IsEnabled = false,
            AllowedConnectionIds = allowed,
            LastSeenAt = TestData.Now,
        };

        _repository.Save(client);
        var loaded = _repository.GetById(client.Id);

        Assert.NotNull(loaded);
        Assert.Equal("Cursor", loaded.Name);
        Assert.Equal(AiClientKind.Cursor, loaded.Kind);
        Assert.Equal(new byte[] { 9, 8, 7, 6 }, loaded.TokenHash);
        Assert.Equal("dmn_ab12", loaded.TokenPrefix);
        Assert.False(loaded.IsEnabled);
        Assert.Equal(allowed, loaded.AllowedConnectionIds);
        Assert.Equal(TestData.Now, loaded.CreatedAt);
        Assert.Equal(TestData.Now, loaded.LastSeenAt);
    }

    [Fact]
    public void AllowedConnectionIds_StoredAsLowercaseGuidStrings()
    {
        var id = Guid.Parse("ABCDEF01-2345-6789-ABCD-EF0123456789");
        _repository.Save(TestData.Client() with { AllowedConnectionIds = [id] });

        var json = (string)_test.Scalar("SELECT allowed_connections_json FROM ai_clients")!;

        Assert.Equal("[\"abcdef01-2345-6789-abcd-ef0123456789\"]", json);
    }

    [Fact]
    public void GetAll_OrderedByName()
    {
        _repository.Save(TestData.Client("zeta", tokenHash: [1]));
        _repository.Save(TestData.Client("Alpha", tokenHash: [2]));

        Assert.Equal(new[] { "Alpha", "zeta" }, _repository.GetAll().Select(client => client.Name));
    }

    [Fact]
    public void FindByTokenHash_FindsMatchingClient()
    {
        var client = TestData.Client(tokenHash: [1, 2, 3, 4, 5]);
        _repository.Save(client);
        _repository.Save(TestData.Client("Other", tokenHash: [5, 4, 3, 2, 1]));

        Assert.Equal(client.Id, _repository.FindByTokenHash([1, 2, 3, 4, 5])?.Id);
    }

    [Fact]
    public void FindByTokenHash_NotFound_ReturnsNull()
    {
        _repository.Save(TestData.Client(tokenHash: [1, 2, 3]));

        Assert.Null(_repository.FindByTokenHash([1, 2]));
        Assert.Null(_repository.FindByTokenHash([1, 2, 3, 4]));
    }

    [Fact]
    public void TouchLastSeen_PersistsAndDoesNotRaiseChanged()
    {
        var client = TestData.Client();
        _repository.Save(client);
        var raised = 0;
        _repository.Changed += (_, _) => raised++;
        var when = TestData.Now.AddMinutes(2);

        _repository.TouchLastSeen(client.Id, when);

        Assert.Equal(0, raised);
        Assert.Equal(when, _repository.GetById(client.Id)?.LastSeenAt);
    }

    [Fact]
    public void Save_Update_KeepsLastSeenAt()
    {
        var client = TestData.Client();
        _repository.Save(client);
        _repository.TouchLastSeen(client.Id, TestData.Now.AddMinutes(1));

        _repository.Save(client with { Name = "Renamed" });

        var loaded = _repository.GetById(client.Id);
        Assert.Equal("Renamed", loaded?.Name);
        Assert.Equal(TestData.Now.AddMinutes(1), loaded?.LastSeenAt);
    }

    [Fact]
    public void Delete_RemovesClient()
    {
        var client = TestData.Client();
        _repository.Save(client);

        _repository.Delete(client.Id);

        Assert.Null(_repository.GetById(client.Id));
    }

    [Fact]
    public void Changed_RaisedOnSaveAndDeleteOnly()
    {
        var raised = 0;
        _repository.Changed += (_, _) => raised++;
        var client = TestData.Client();

        _repository.Save(client);
        Assert.Equal(1, raised);

        _repository.TouchLastSeen(client.Id, TestData.Now);
        Assert.Equal(1, raised);

        _repository.Delete(client.Id);
        Assert.Equal(2, raised);
    }
}
