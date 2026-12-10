using System.Text.Json;
using System.Text.Json.Nodes;
using Doorman.Core;

namespace Doorman.Security.Tests;

public sealed class ConnectionPackageServiceTests
{
    private const int TestIterations = 1000;
    private const string FilePassword = "senha-do-arquivo";
    private static readonly DateTimeOffset FixedNow = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

    private static (Vault Vault, ConnectionPackageService Service) CreateService()
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations);
        vault.Initialize("senha-forte");
        var service = new ConnectionPackageService(vault, new FixedTimeProvider(FixedNow), TestIterations);
        return (vault, service);
    }

    private static ConnectionProfile CreateProfile(IVault vault, string name, string? password = null) => new()
    {
        Name = name,
        Description = "Base de produção — leitura",
        Kind = DatabaseKind.Oracle,
        Environment = EnvironmentKind.Production,
        DataSource = "//db.exemplo.local:1521/prod",
        Database = null,
        Username = "IA_LEITURA",
        UseWindowsAuthentication = false,
        EncryptedPassword = password is null ? null : vault.Encrypt(password),
        IsEnabled = true,
        EnabledUntil = FixedNow.AddHours(1),
        LastUsedAt = FixedNow.AddDays(-1),
        Rules = new ConnectionRules
        {
            MaxRows = 50,
            TimeoutSeconds = 12,
            MaxRequestsPerMinute = 5,
            MaxAffectedRows = 7,
            RequireApprovalForReads = true,
            AllowedSchemas = ["HR", "SALES"],
            BlockedTables = ["HR.SALARIOS", "*SECRETO*"],
            MaskedColumnPatterns = ["*CPF*"],
        },
        Permissions = PermissionSet.ReadOnly
            .With(SqlPermission.Insert, new PermissionRule(true, true))
            .With(SqlPermission.Ddl, new PermissionRule(false, true)),
    };

    [Fact]
    public void RoundTrip_WithoutPasswords_RestoresDefinitionRulesAndPermissions()
    {
        var (vault, service) = CreateService();
        ConnectionProfile original = CreateProfile(vault, "VENDAS_DEV", password: "x");

        string content = service.Export([original], packagePassword: null);
        ConnectionPackage package = service.Read(content, packagePassword: null);

        Assert.False(package.PasswordsIncluded);
        Assert.Equal(FixedNow, package.ExportedAt);
        ConnectionPackageItem item = Assert.Single(package.Items);
        ConnectionProfile actual = item.Profile;

        Assert.Null(item.Password);
        Assert.Equal(original.Name, actual.Name);
        Assert.Equal(original.Description, actual.Description);
        Assert.Equal(original.Kind, actual.Kind);
        Assert.Equal(original.Environment, actual.Environment);
        Assert.Equal(original.DataSource, actual.DataSource);
        Assert.Equal(original.Database, actual.Database);
        Assert.Equal(original.Username, actual.Username);
        Assert.Equal(original.UseWindowsAuthentication, actual.UseWindowsAuthentication);

        Assert.Equal(original.Rules.MaxRows, actual.Rules.MaxRows);
        Assert.Equal(original.Rules.TimeoutSeconds, actual.Rules.TimeoutSeconds);
        Assert.Equal(original.Rules.MaxRequestsPerMinute, actual.Rules.MaxRequestsPerMinute);
        Assert.Equal(original.Rules.MaxAffectedRows, actual.Rules.MaxAffectedRows);
        Assert.Equal(original.Rules.RequireApprovalForReads, actual.Rules.RequireApprovalForReads);
        Assert.Equal(original.Rules.AllowedSchemas, actual.Rules.AllowedSchemas);
        Assert.Equal(original.Rules.BlockedTables, actual.Rules.BlockedTables);
        Assert.Equal(original.Rules.MaskedColumnPatterns, actual.Rules.MaskedColumnPatterns);

        Assert.Equal(original.Permissions.Rules.Count, actual.Permissions.Rules.Count);
        foreach (var (permission, rule) in original.Permissions.Rules)
        {
            Assert.Equal(rule, actual.Permissions.Get(permission));
        }

        Assert.NotEqual(original.Id, actual.Id);
        Assert.False(actual.IsEnabled);
        Assert.Null(actual.EnabledUntil);
        Assert.Null(actual.LastUsedAt);
        Assert.Null(actual.EncryptedPassword);
        Assert.Equal(FixedNow, actual.CreatedAt);
        Assert.Equal(FixedNow, actual.UpdatedAt);
    }

    [Fact]
    public void RoundTrip_WithPassword_RecoversPlainPasswords()
    {
        var (vault, service) = CreateService();
        var withPassword = CreateProfile(vault, "COM_SENHA", password: "s3cr3t-Ç");
        var withoutPassword = CreateProfile(vault, "SEM_SENHA");

        string content = service.Export([withPassword, withoutPassword], FilePassword);
        ConnectionPackage package = service.Read(content, FilePassword);

        Assert.True(package.PasswordsIncluded);
        Assert.Equal(2, package.Items.Count);
        Assert.Equal("s3cr3t-Ç", package.Items[0].Password);
        Assert.Null(package.Items[1].Password);
        Assert.Equal("COM_SENHA", package.Items[0].Profile.Name);
        Assert.Null(package.Items[0].Profile.EncryptedPassword);
    }

    [Fact]
    public void ExportedJson_HasNoInternalFieldsOrPlainPasswords()
    {
        var (vault, service) = CreateService();
        var profile = CreateProfile(vault, "VENDAS_DEV", password: "segredo-em-claro");

        string content = service.Export([profile], FilePassword);

        Assert.DoesNotContain("segredo-em-claro", content);
        Assert.Contains("\n  ", content);
        using JsonDocument document = JsonDocument.Parse(content);
        JsonElement root = document.RootElement;
        Assert.Equal("doorman-connections", root.GetProperty("format").GetString());
        Assert.Equal(1, root.GetProperty("version").GetInt32());
        Assert.Equal("PBKDF2-SHA256", root.GetProperty("protection").GetProperty("kdf").GetString());

        var names = new HashSet<string>();
        CollectPropertyNames(root, names);
        foreach (string forbidden in new[] { "id", "isEnabled", "enabledUntil", "lastUsedAt", "createdAt", "updatedAt", "encryptedPassword" })
        {
            Assert.DoesNotContain(forbidden, names);
        }
    }

    [Fact]
    public void Export_WithoutPassword_WritesNullProtectionAndNullPasswords()
    {
        var (vault, service) = CreateService();
        var profile = CreateProfile(vault, "VENDAS_DEV", password: "segredo");

        using JsonDocument document = JsonDocument.Parse(service.Export([profile], packagePassword: null));
        JsonElement root = document.RootElement;

        Assert.Equal(JsonValueKind.Null, root.GetProperty("protection").ValueKind);
        JsonElement connection = root.GetProperty("connections")[0];
        Assert.Equal(JsonValueKind.Null, connection.GetProperty("password").ValueKind);
        Assert.Equal("Production", connection.GetProperty("environment").GetString());
        Assert.Equal("Oracle", connection.GetProperty("kind").GetString());
        Assert.Equal(
            JsonValueKind.Object,
            connection.GetProperty("permissions").GetProperty("Insert").ValueKind);
        Assert.False(connection.GetProperty("permissions").TryGetProperty("Update", out _));
    }

    [Fact]
    public void Export_ShortPassword_ThrowsArgumentException()
    {
        var (vault, service) = CreateService();
        var profile = CreateProfile(vault, "VENDAS_DEV");

        Assert.Throws<ArgumentException>(() => service.Export([profile], "1234567"));
        Assert.Throws<ArgumentException>(() => service.Export([profile], string.Empty));
    }

    [Fact]
    public void Read_WrongPassword_ThrowsPackagePasswordException()
    {
        var (vault, service) = CreateService();
        string content = service.Export([CreateProfile(vault, "VENDAS_DEV", password: "x")], FilePassword);

        Assert.Throws<PackagePasswordException>(() => service.Read(content, "senha-errada-123"));
    }

    [Fact]
    public void Read_MissingPassword_ThrowsPackagePasswordException()
    {
        var (vault, service) = CreateService();
        string content = service.Export([CreateProfile(vault, "VENDAS_DEV", password: "x")], FilePassword);

        Assert.Throws<PackagePasswordException>(() => service.Read(content, null));
    }

    [Fact]
    public void RequiresPassword_ReflectsProtection()
    {
        var (vault, service) = CreateService();
        var profile = CreateProfile(vault, "VENDAS_DEV", password: "x");

        Assert.True(service.RequiresPassword(service.Export([profile], FilePassword)));
        Assert.False(service.RequiresPassword(service.Export([profile], null)));
    }

    [Theory]
    [InlineData("{\"hello\": 1}")]
    [InlineData("[1, 2, 3]")]
    [InlineData("{\"format\": \"outro\", \"version\": 1, \"connections\": []}")]
    [InlineData("{\"version\": 1, \"connections\": []}")]
    public void NotAPackage_ThrowsInvalidDataException(string content)
    {
        var (_, service) = CreateService();

        Assert.Throws<InvalidDataException>(() => service.Read(content, null));
        Assert.Throws<InvalidDataException>(() => service.RequiresPassword(content));
    }

    [Fact]
    public void MalformedJson_ThrowsInvalidDataException()
    {
        var (_, service) = CreateService();

        Assert.Throws<InvalidDataException>(() => service.Read("{\"format\": \"doorman-connections\", \"version\":", null));
        Assert.Throws<InvalidDataException>(() => service.RequiresPassword("não é json"));
    }

    [Fact]
    public void Version2_ThrowsInvalidDataExceptionWithClearMessage()
    {
        var (_, service) = CreateService();
        const string content = "{\"format\": \"doorman-connections\", \"version\": 2, \"protection\": null, \"connections\": []}";

        var ex = Assert.Throws<InvalidDataException>(() => service.Read(content, null));

        Assert.Contains("newer version of Doorman", ex.Message);
    }

    [Fact]
    public void MoreThan1000Connections_ThrowsInvalidDataException()
    {
        var (_, service) = CreateService();
        string connections = string.Join(
            ",",
            Enumerable.Range(0, 1001).Select(i => $"{{\"name\": \"c{i}\", \"kind\": \"Oracle\", \"dataSource\": \"x\"}}"));
        string content =
            "{\"format\": \"doorman-connections\", \"version\": 1, \"protection\": null, \"connections\": [" + connections + "]}";

        Assert.Throws<InvalidDataException>(() => service.Read(content, null));
    }

    [Fact]
    public void FileLargerThan5MB_ThrowsInvalidDataException()
    {
        var (_, service) = CreateService();
        string padding = new string('a', 5 * 1024 * 1024);
        string content =
            "{\"format\": \"doorman-connections\", \"version\": 1, \"padding\": \"" + padding + "\", \"protection\": null, \"connections\": []}";

        Assert.Throws<InvalidDataException>(() => service.Read(content, null));
    }

    [Fact]
    public void MissingRequiredField_ThrowsInvalidDataException()
    {
        var (_, service) = CreateService();
        const string content =
            "{\"format\": \"doorman-connections\", \"version\": 1, \"protection\": null, " +
            "\"connections\": [{\"name\": \"VENDAS_DEV\", \"kind\": \"Oracle\"}]}";

        Assert.Throws<InvalidDataException>(() => service.Read(content, null));
    }

    [Fact]
    public void MissingOptionalSections_UseDefaultsAndUnknownPropertiesAreIgnored()
    {
        var (_, service) = CreateService();
        const string content =
            "{\"format\": \"doorman-connections\", \"version\": 1, \"futuro\": true, \"protection\": null, " +
            "\"connections\": [{\"name\": \"MIN\", \"kind\": \"SqlServer\", \"dataSource\": \"srv\", \"campoNovo\": 5}]}";

        ConnectionPackage package = service.Read(content, null);

        ConnectionProfile profile = Assert.Single(package.Items).Profile;
        Assert.Equal(DatabaseKind.SqlServer, profile.Kind);
        Assert.Equal(EnvironmentKind.Development, profile.Environment);
        Assert.Equal("", profile.Description);
        Assert.Equal(new ConnectionRules().MaxRows, profile.Rules.MaxRows);
        Assert.Equal(ConnectionRules.DefaultMaskedColumnPatterns, profile.Rules.MaskedColumnPatterns);
        Assert.Empty(profile.Permissions.Rules);
    }

    [Fact]
    public void TamperedEncryptedPassword_ThrowsInvalidDataException()
    {
        var (vault, service) = CreateService();
        string content = service.Export([CreateProfile(vault, "VENDAS_DEV", password: "s3cr3t")], FilePassword);

        JsonObject root = JsonNode.Parse(content)!.AsObject();
        JsonObject connection = root["connections"]!.AsArray()[0]!.AsObject();
        byte[] blob = Convert.FromBase64String(connection["password"]!.GetValue<string>());
        blob[13] ^= 0x01; // first ciphertext byte
        connection["password"] = Convert.ToBase64String(blob);
        string tampered = root.ToJsonString();

        Assert.Throws<InvalidDataException>(() => service.Read(tampered, FilePassword));
    }

    [Fact]
    public void NonAsciiNamesAndDescriptions_SurviveRoundTrip()
    {
        var (vault, service) = CreateService();
        var profile = CreateProfile(vault, "Produção — leitura", password: "senha-ação-日本");

        foreach (string? password in new string?[] { null, FilePassword })
        {
            string content = service.Export([profile], password);
            ConnectionProfile actual = Assert.Single(service.Read(content, password).Items).Profile;

            Assert.Equal("Produção — leitura", actual.Name);
            Assert.Equal("Base de produção — leitura", actual.Description);
        }

        ConnectionPackageItem protectedItem = Assert.Single(
            service.Read(service.Export([profile], FilePassword), FilePassword).Items);
        Assert.Equal("senha-ação-日本", protectedItem.Password);
    }

    [Fact]
    public void Version02Fields_RoundTrip()
    {
        var (vault, service) = CreateService();
        var profile = CreateProfile(vault, "VENDAS_DEV") with
        {
            AiInstructions = "Use o schema VENDAS.",
            UseWallet = true,
            Rules = new ConnectionRules { PreviewWritesBeforeApproval = true },
        };

        ConnectionProfile actual = Assert.Single(service.Read(service.Export([profile], null), null).Items).Profile;

        Assert.Equal("Use o schema VENDAS.", actual.AiInstructions);
        Assert.True(actual.UseWallet);
        Assert.True(actual.Rules.PreviewWritesBeforeApproval);
    }

    [Fact]
    public void Version01File_WithoutNewFields_TakesDefaults()
    {
        var (_, service) = CreateService();
        const string content = """
            {"format":"doorman-connections","version":1,"exportedAt":"2026-11-27T13:05:00+00:00",
             "connections":[{"name":"VENDAS_DEV","kind":"Oracle","dataSource":"//db.local:1521/dev",
             "rules":{"maxRows":20}}]}
            """;

        ConnectionProfile actual = Assert.Single(service.Read(content, null).Items).Profile;

        Assert.Equal("", actual.AiInstructions);
        Assert.False(actual.UseWallet);
        Assert.False(actual.Rules.PreviewWritesBeforeApproval);
        Assert.Equal(20, actual.Rules.MaxRows);
    }

    private static void CollectPropertyNames(JsonElement element, HashSet<string> names)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    names.Add(property.Name);
                    CollectPropertyNames(property.Value, names);
                }

                break;
            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    CollectPropertyNames(item, names);
                }

                break;
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
