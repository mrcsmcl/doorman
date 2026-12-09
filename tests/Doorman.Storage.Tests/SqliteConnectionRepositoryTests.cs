using Doorman.Core;

namespace Doorman.Storage.Tests;

public sealed class SqliteConnectionRepositoryTests : IDisposable
{
    private readonly TestDatabase _test = new();
    private readonly SqliteConnectionRepository _repository;

    public SqliteConnectionRepositoryTests()
    {
        _repository = new SqliteConnectionRepository(_test.Database);
    }

    public void Dispose() => _test.Dispose();

    [Fact]
    public void SaveThenGetById_RoundTripsFields()
    {
        var profile = TestData.Connection("VENDAS Dev") with
        {
            Description = "Dev",
            Kind = DatabaseKind.SqlServer,
            Environment = EnvironmentKind.Staging,
            DataSource = @"server\instance,1433",
            Database = "VENDAS",
            Username = "reader",
            UseWindowsAuthentication = true,
            EncryptedPassword = [0, 255, 128],
            IsEnabled = false,
            EnabledUntil = TestData.Now.AddHours(1),
            LastUsedAt = TestData.Now.AddMinutes(-5),
        };

        _repository.Save(profile);
        var loaded = _repository.GetById(profile.Id);

        Assert.NotNull(loaded);
        Assert.Equal(profile.Id, loaded.Id);
        Assert.Equal("VENDAS Dev", loaded.Name);
        Assert.Equal("Dev", loaded.Description);
        Assert.Equal(DatabaseKind.SqlServer, loaded.Kind);
        Assert.Equal(EnvironmentKind.Staging, loaded.Environment);
        Assert.Equal(@"server\instance,1433", loaded.DataSource);
        Assert.Equal("VENDAS", loaded.Database);
        Assert.Equal("reader", loaded.Username);
        Assert.True(loaded.UseWindowsAuthentication);
        Assert.Equal(new byte[] { 0, 255, 128 }, loaded.EncryptedPassword);
        Assert.False(loaded.IsEnabled);
        Assert.Equal(TestData.Now.AddHours(1), loaded.EnabledUntil);
        Assert.Equal(TestData.Now.AddMinutes(-5), loaded.LastUsedAt);
        Assert.Equal(TestData.Now, loaded.CreatedAt);
    }

    [Fact]
    public void GetByName_IsCaseInsensitive()
    {
        var profile = TestData.Connection("VENDAS Dev");
        _repository.Save(profile);

        Assert.Equal(profile.Id, _repository.GetByName("vendas dev")?.Id);
        Assert.Equal(profile.Id, _repository.GetByName("VENDAS DEV")?.Id);
        Assert.Null(_repository.GetByName("VENDAS"));
    }

    [Fact]
    public void GetById_Unknown_ReturnsNull()
    {
        Assert.Null(_repository.GetById(Guid.NewGuid()));
    }

    [Fact]
    public void Save_Update_KeepsIdAndChangesFields()
    {
        var profile = TestData.Connection("VENDAS Dev");
        _repository.Save(profile);

        _repository.Save(profile with { Description = "Changed", DataSource = "//other:1521/x", IsEnabled = false });

        var all = _repository.GetAll();
        var single = Assert.Single(all);
        Assert.Equal(profile.Id, single.Id);
        Assert.Equal("Changed", single.Description);
        Assert.Equal("//other:1521/x", single.DataSource);
        Assert.False(single.IsEnabled);
    }

    [Fact]
    public void Save_Update_DoesNotRollBackLastUsedAt()
    {
        var profile = TestData.Connection();
        _repository.Save(profile);
        _repository.TouchLastUsed(profile.Id, TestData.Now.AddMinutes(10));

        _repository.Save(profile with { Description = "Edited" });

        Assert.Equal(TestData.Now.AddMinutes(10), _repository.GetById(profile.Id)?.LastUsedAt);
    }

    [Fact]
    public void RulesAndPermissions_RoundTrip()
    {
        var rules = new ConnectionRules
        {
            MaxRows = 50,
            TimeoutSeconds = 12,
            MaxRequestsPerMinute = 7,
            MaxAffectedRows = 3,
            RequireApprovalForReads = true,
            AllowedSchemas = ["VENDAS", "SAUDE"],
            BlockedTables = ["VENDAS.SENHA", "AUDIT*"],
            MaskedColumnPatterns = ["*CPF*", "SALARIO"],
        };
        var permissions = PermissionSet.ReadOnly
            .With(SqlPermission.Update, new PermissionRule(IsAllowed: true, RequiresApproval: true))
            .With(SqlPermission.Ddl, new PermissionRule(IsAllowed: true, RequiresApproval: false));
        var profile = TestData.Connection() with { Rules = rules, Permissions = permissions };

        _repository.Save(profile);
        var loaded = _repository.GetById(profile.Id)!;

        Assert.Equal(50, loaded.Rules.MaxRows);
        Assert.Equal(12, loaded.Rules.TimeoutSeconds);
        Assert.Equal(7, loaded.Rules.MaxRequestsPerMinute);
        Assert.Equal(3, loaded.Rules.MaxAffectedRows);
        Assert.True(loaded.Rules.RequireApprovalForReads);
        Assert.Equal(new[] { "VENDAS", "SAUDE" }, loaded.Rules.AllowedSchemas);
        Assert.Equal(new[] { "VENDAS.SENHA", "AUDIT*" }, loaded.Rules.BlockedTables);
        Assert.Equal(new[] { "*CPF*", "SALARIO" }, loaded.Rules.MaskedColumnPatterns);

        Assert.Equal(new PermissionRule(true, true), loaded.Permissions.Get(SqlPermission.Update));
        Assert.Equal(new PermissionRule(true, false), loaded.Permissions.Get(SqlPermission.Ddl));
        Assert.Equal(PermissionRule.Denied, loaded.Permissions.Get(SqlPermission.Delete));
        Assert.Equal(2, loaded.Permissions.Allowed.Count());
    }

    [Fact]
    public void RulesJson_UsesCamelCaseAndEnumNames()
    {
        _repository.Save(TestData.Connection() with
        {
            Environment = EnvironmentKind.Production,
            Permissions = PermissionSet.ReadOnly.With(SqlPermission.Insert, new PermissionRule(true, true)),
        });

        var rules = _test.Scalar("SELECT rules_json FROM connections");
        var permissions = _test.Scalar("SELECT permissions_json FROM connections");
        var environment = _test.Scalar("SELECT environment FROM connections");

        Assert.Contains("\"maxRows\"", (string)rules!);
        Assert.Equal("Production", environment);
        Assert.Equal("{\"Insert\":{\"isAllowed\":true,\"requiresApproval\":true}}", permissions);
    }

    [Fact]
    public void Save_DuplicateNameDifferentCase_Throws()
    {
        _repository.Save(TestData.Connection("VENDAS Dev"));

        var error = Assert.Throws<InvalidOperationException>(() => _repository.Save(TestData.Connection("vendas dev")));

        Assert.Equal("A connection with this name already exists.", error.Message);
    }

    [Fact]
    public void Save_RenameToExistingName_Throws()
    {
        _repository.Save(TestData.Connection("First"));
        var second = TestData.Connection("Second");
        _repository.Save(second);

        Assert.Throws<InvalidOperationException>(() => _repository.Save(second with { Name = "FIRST" }));
    }

    [Fact]
    public void Delete_RemovesConnection()
    {
        var profile = TestData.Connection();
        _repository.Save(profile);

        _repository.Delete(profile.Id);

        Assert.Null(_repository.GetById(profile.Id));
        Assert.Empty(_repository.GetAll());
    }

    [Fact]
    public void GetAll_OrderedByNameCaseInsensitive()
    {
        _repository.Save(TestData.Connection("charlie"));
        _repository.Save(TestData.Connection("Alpha"));
        _repository.Save(TestData.Connection("bravo"));

        var names = _repository.GetAll().Select(profile => profile.Name).ToList();

        Assert.Equal(new[] { "Alpha", "bravo", "charlie" }, names);
    }

    [Fact]
    public void TouchLastUsed_PersistsAndDoesNotRaiseChanged()
    {
        var profile = TestData.Connection();
        _repository.Save(profile);
        var raised = 0;
        _repository.Changed += (_, _) => raised++;
        var when = TestData.Now.AddSeconds(30);

        _repository.TouchLastUsed(profile.Id, when);

        Assert.Equal(0, raised);
        Assert.Equal(when, _repository.GetById(profile.Id)?.LastUsedAt);
    }

    [Fact]
    public void ClearEncryptedPasswords_NullsPasswordsAndRaisesChanged()
    {
        var first = TestData.Connection("A");
        var second = TestData.Connection("B") with { EncryptedPassword = null };
        _repository.Save(first);
        _repository.Save(second);
        var raised = 0;
        _repository.Changed += (_, _) => raised++;

        _repository.ClearEncryptedPasswords();

        Assert.Equal(1, raised);
        Assert.All(_repository.GetAll(), profile => Assert.Null(profile.EncryptedPassword));
    }

    [Fact]
    public void Changed_RaisedOnSaveAndDelete()
    {
        var raised = 0;
        _repository.Changed += (_, _) => raised++;
        var profile = TestData.Connection();

        _repository.Save(profile);
        Assert.Equal(1, raised);

        _repository.Save(profile with { Description = "again" });
        Assert.Equal(2, raised);

        _repository.Delete(profile.Id);
        Assert.Equal(3, raised);
    }

    [Fact]
    public void Changed_NotRaisedWhenSaveFails()
    {
        _repository.Save(TestData.Connection("Taken"));
        var raised = 0;
        _repository.Changed += (_, _) => raised++;

        Assert.Throws<InvalidOperationException>(() => _repository.Save(TestData.Connection("taken")));

        Assert.Equal(0, raised);
    }
}
