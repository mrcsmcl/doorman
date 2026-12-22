using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Doorman.Core;

namespace Doorman.Security.Tests;

/// <summary>
/// The full backup file: round trip (with a reflection guard against format drift), wrong password, a file changed
/// after it was written, and files that are not backups.
/// </summary>
public sealed class BackupServiceTests
{
    private const int TestIterations = 1000;
    private const string FilePassword = "senha-do-arquivo";

    /// <summary>
    /// Properties that intentionally do not travel. Everything else must survive a backup and a read unchanged.
    /// Add a property to the format (nothing to do for the Core records, which are serialized as they are) or to
    /// this list with the reason.
    /// </summary>
    private static readonly HashSet<string> Exclusions =
    [
        $"{nameof(ConnectionProfile)}.{nameof(ConnectionProfile.EncryptedPassword)}",
        $"{nameof(ConnectionProfile)}.{nameof(ConnectionProfile.EncryptedWritePassword)}",
        $"{nameof(AiClient)}.{nameof(AiClient.ConfigTargets)}",
    ];

    private static readonly BackupService Service = new(TestIterations);

    [Fact]
    public void Every_property_of_the_stored_types_survives_a_backup_and_a_read()
    {
        var connectionId = Guid.NewGuid();
        var profile = (ConnectionProfile)FormatSamples.Mutated(typeof(ConnectionProfile), Exclusions) with
        {
            Id = connectionId,
            Name = "VENDAS_DEV",
        };
        var client = (AiClient)FormatSamples.Mutated(typeof(AiClient), Exclusions);
        var query = (SavedQuery)FormatSamples.Mutated(typeof(SavedQuery), Exclusions) with { ConnectionId = connectionId };
        var settings = (AppSettings)FormatSamples.Mutated(typeof(AppSettings), Exclusions);
        var original = new FullBackup(
            [new ConnectionPackageItem(profile, "senha-leitura", "senha-escrita")],
            [client],
            [query],
            settings,
            new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero))
        {
            AssistantKey = new AssistantKey(AssistantProvider.OpenAiCompatible, "https://ia.example.com", "chave-do-assistente"),
        };

        var content = Service.Create(original, FilePassword);
        var read = Service.Read(content, FilePassword);

        var item = Assert.Single(read.Connections);
        Assert.Equal("senha-leitura", item.Password);
        Assert.Equal("senha-escrita", item.WritePassword);
        FormatSamples.AssertSurvives(profile, item.Profile, Exclusions);
        FormatSamples.AssertSurvives(profile.Rules, item.Profile.Rules, Exclusions);
        FormatSamples.AssertSurvives(client, Assert.Single(read.Clients), Exclusions);
        FormatSamples.AssertSurvives(query, Assert.Single(read.SavedQueries), Exclusions);
        FormatSamples.AssertSurvives(settings, read.Settings, Exclusions);
        Assert.Equal(original.CreatedAt, read.CreatedAt);
        Assert.Equal(original.AssistantKey, read.AssistantKey);
        Assert.DoesNotContain("chave-do-assistente", content);
    }

    [Fact]
    public void The_exclusion_list_only_names_existing_properties()
    {
        foreach (var entry in Exclusions)
        {
            var parts = entry.Split('.');
            var type = typeof(FullBackup).Assembly.GetType($"Doorman.Core.{parts[0]}")!;
            Assert.NotNull(type.GetProperty(parts[1]));
        }
    }

    [Fact]
    public void Client_tokens_are_kept_byte_for_byte_and_configuration_files_stay_out()
    {
        var client = new AiClient
        {
            Name = "Claude Code",
            TokenHash = [1, 2, 3, 250, 251],
            TokenPrefix = "dmn_ab12",
            ConfigTargets = [new ClientConfigTarget("Claude Code", @"C:\Users\someone\.claude.json", DateTimeOffset.UtcNow)],
        };

        var read = Service.Read(Service.Create(Backup(clients: [client]), FilePassword), FilePassword);

        var restored = Assert.Single(read.Clients);
        Assert.Equal(client.TokenHash, restored.TokenHash);
        Assert.Equal("dmn_ab12", restored.TokenPrefix);
        Assert.Empty(restored.ConfigTargets);
    }

    [Fact]
    public void The_file_shows_nothing_but_its_header()
    {
        var content = Service.Create(
            Backup(
                [new ConnectionPackageItem(Profile("VENDAS_DEV"), "senha-leitura", null)],
                [new AiClient { Name = "Claude Code", TokenHash = [1, 2, 3], TokenPrefix = "dmn_ab12" }],
                [new SavedQuery { Name = "pedidos", Sql = "SELECT 1 FROM PEDIDOS", ConnectionId = Guid.NewGuid() }]),
            FilePassword);

        foreach (var secret in new[] { "VENDAS_DEV", "senha-leitura", "Claude Code", "dmn_ab12", "pedidos", "PEDIDOS", "db.local" })
        {
            Assert.DoesNotContain(secret, content);
        }

        using var document = JsonDocument.Parse(content);
        Assert.Equal("doorman-backup", document.RootElement.GetProperty("format").GetString());
        Assert.Equal(1, document.RootElement.GetProperty("version").GetInt32());
    }

    [Fact]
    public void A_wrong_password_is_reported_as_such()
    {
        var content = Service.Create(Backup(), FilePassword);

        Assert.Throws<PackagePasswordException>(() => Service.Read(content, "outra-senha-qualquer"));
        Assert.Throws<PackagePasswordException>(() => Service.Read(content, ""));
    }

    [Fact]
    public void A_short_password_is_refused_on_create()
    {
        Assert.Throws<ArgumentException>(() => Service.Create(Backup(), "curta"));
    }

    [Fact]
    public void A_file_changed_after_it_was_written_is_refused()
    {
        var content = Service.Create(
            Backup([new ConnectionPackageItem(Profile("VENDAS_DEV"), "senha", null)]),
            FilePassword);
        var node = JsonNode.Parse(content)!;
        var data = Convert.FromBase64String(node["data"]!.GetValue<string>());
        data[data.Length / 2] ^= 0x01;
        node["data"] = Convert.ToBase64String(data);

        var error = Assert.Throws<InvalidDataException>(() => Service.Read(node.ToJsonString(), FilePassword));

        Assert.Contains("damaged or was changed", error.Message);
    }

    [Fact]
    public void A_file_with_a_cut_body_is_refused()
    {
        var content = Service.Create(Backup(), FilePassword);
        var node = JsonNode.Parse(content)!;
        var data = Convert.FromBase64String(node["data"]!.GetValue<string>());
        node["data"] = Convert.ToBase64String(data[..^3]);

        Assert.Throws<InvalidDataException>(() => Service.Read(node.ToJsonString(), FilePassword));
    }

    [Fact]
    public void A_changed_protection_block_looks_like_a_wrong_password()
    {
        var node = JsonNode.Parse(Service.Create(Backup(), FilePassword))!;
        node["protection"]!["iterations"] = TestIterations + 1;

        Assert.Throws<PackagePasswordException>(() => Service.Read(node.ToJsonString(), FilePassword));
    }

    [Fact]
    public void A_connections_file_is_not_a_backup()
    {
        const string connections = "{\"format\": \"doorman-connections\", \"version\": 1, \"protection\": null, \"connections\": []}";

        var error = Assert.Throws<InvalidDataException>(() => Service.Read(connections, FilePassword));

        Assert.Contains("not a Doorman backup", error.Message);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("[]")]
    [InlineData("{\"format\": \"doorman-backup\"}")]
    [InlineData("{\"format\": \"doorman-backup\", \"version\": 1}")]
    [InlineData("{\"format\": \"doorman-backup\", \"version\": 1, \"protection\": {\"kdf\": \"PBKDF2-SHA256\", \"iterations\": 1, \"salt\": \"!!\", \"check\": \"\"}, \"data\": \"\"}")]
    public void Malformed_files_are_refused(string content)
    {
        Assert.Throws<InvalidDataException>(() => Service.Read(content, FilePassword));
    }

    [Fact]
    public void A_newer_version_is_refused_with_a_clear_message()
    {
        var node = JsonNode.Parse(Service.Create(Backup(), FilePassword))!;
        node["version"] = 2;

        var error = Assert.Throws<InvalidDataException>(() => Service.Read(node.ToJsonString(), FilePassword));

        Assert.Contains("newer version", error.Message);
    }

    [Fact]
    public void Repeated_names_and_kinds_without_a_provider_are_refused()
    {
        var twice = Backup([
            new ConnectionPackageItem(Profile("VENDAS_DEV"), null, null),
            new ConnectionPackageItem(Profile("vendas_dev"), null, null)]);
        var unknown = Backup([new ConnectionPackageItem(Profile("X") with { Kind = (DatabaseKind)99 }, null, null)]);

        Assert.Throws<InvalidDataException>(() => Service.Read(Service.Create(twice, FilePassword), FilePassword));
        var error = Assert.Throws<InvalidDataException>(() => Service.Read(Service.Create(unknown, FilePassword), FilePassword));
        Assert.Contains("does not support yet", error.Message);
    }

    [Theory]
    [InlineData(DatabaseKind.PostgreSql)]
    [InlineData(DatabaseKind.MySql)]
    public void PostgreSql_and_MySql_connections_round_trip(DatabaseKind kind)
    {
        var saved = Profile("PG") with { Kind = kind, DataSource = "db.local:5432", Database = "sales" };

        var read = Service.Read(Service.Create(Backup([new ConnectionPackageItem(saved, null, null)]), FilePassword), FilePassword);

        var profile = Assert.Single(read.Connections).Profile;
        Assert.Equal(kind, profile.Kind);
        Assert.Equal("sales", profile.Database);
    }

    [Fact]
    public void An_empty_backup_round_trips()
    {
        var read = Service.Read(Service.Create(Backup(), FilePassword), FilePassword);

        Assert.Empty(read.Connections);
        Assert.Empty(read.Clients);
        Assert.Empty(read.SavedQueries);
        Assert.Equal(new AppSettings(), read.Settings);
    }

    private static ConnectionProfile Profile(string name) => new() { Name = name, DataSource = "db.local:1521/svc" };

    private static FullBackup Backup(
        IReadOnlyList<ConnectionPackageItem>? connections = null,
        IReadOnlyList<AiClient>? clients = null,
        IReadOnlyList<SavedQuery>? queries = null) =>
        new(connections ?? [], clients ?? [], queries ?? [], new AppSettings(), DateTimeOffset.UtcNow);
}

/// <summary>Builds instances whose every property differs from its default, and compares them after a round trip.</summary>
internal static class FormatSamples
{
    public static object Mutated(Type type, ISet<string> exclusions)
    {
        var instance = NewDefault(type);
        var defaults = NewDefault(type);
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanWrite || exclusions.Contains($"{type.Name}.{property.Name}"))
            {
                continue;
            }

            property.SetValue(instance, ValueDifferentFromDefault(property, property.GetValue(defaults), exclusions));
        }

        return instance;
    }

    /// <param name="format">Where a missing property must be added, for the failure message.</param>
    public static void AssertSurvives(object original, object restored, ISet<string> exclusions, string format = "BackupService")
    {
        var type = original.GetType();
        var defaults = NewDefault(type);
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (exclusions.Contains($"{type.Name}.{property.Name}") || property.PropertyType == typeof(ConnectionRules))
            {
                continue;
            }

            var before = property.GetValue(original);
            Assert.False(
                Same(property.GetValue(defaults), before),
                $"{type.Name}.{property.Name}: the test value equals the default; fix the test value generator.");
            Assert.True(
                Same(before, property.GetValue(restored)),
                $"{type.Name}.{property.Name} does not survive a write and a read. Make sure {format} carries it " +
                "or add it to the exclusion list with a reason.");
        }
    }

    private static object NewDefault(Type type) =>
        type == typeof(ConnectionProfile) ? new ConnectionProfile { Name = "x", DataSource = "db.local" }
        : type == typeof(AiClient) ? new AiClient { Name = "x", TokenHash = [0], TokenPrefix = "x" }
        : type == typeof(SavedQuery) ? new SavedQuery { Name = "x", Sql = "x" }
        : type == typeof(SavedQueryParameter) ? new SavedQueryParameter { Name = "x" }
        : Activator.CreateInstance(type)!;

    private static object? ValueDifferentFromDefault(PropertyInfo property, object? current, ISet<string> exclusions)
    {
        var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;

        if (type == typeof(ConnectionRules))
        {
            return Mutated(type, exclusions);
        }

        if (type == typeof(PermissionSet))
        {
            return PermissionSet.ReadOnly
                .With(SqlPermission.Insert, new PermissionRule(true, true))
                .With(SqlPermission.Delete, new PermissionRule(true, false))
                .With(SqlPermission.Ddl, new PermissionRule(false, true));
        }

        if (type == typeof(string))
        {
            return property.Name == nameof(ConnectionProfile.DataSource) ? "other.local:1521/svc" : $"value-of-{property.Name}";
        }

        if (type == typeof(bool))
        {
            return current is not true;
        }

        if (type == typeof(int))
        {
            return (int)current! + 7;
        }

        if (type == typeof(long))
        {
            return 123_456L;
        }

        if (type == typeof(Guid))
        {
            return Guid.NewGuid();
        }

        if (type == typeof(DateTimeOffset))
        {
            return new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
        }

        if (type == typeof(byte[]))
        {
            return new byte[] { 1, 2, 3 };
        }

        if (type == typeof(IReadOnlyList<string>))
        {
            return new List<string> { "alpha", "beta" };
        }

        if (type == typeof(IReadOnlyList<Guid>))
        {
            return new List<Guid> { Guid.NewGuid(), Guid.NewGuid() };
        }

        if (type == typeof(IReadOnlyList<SavedQueryParameter>))
        {
            return new List<SavedQueryParameter>
            {
                new() { Name = "from", Type = SavedQueryParameterType.Date, Required = false, DefaultValue = "2026-01-01" },
                new() { Name = "limit", Type = SavedQueryParameterType.Number },
            };
        }

        if (type.IsEnum)
        {
            var values = Enum.GetValues(type).Cast<object>()
                .Where(value => !value.Equals(current ?? Activator.CreateInstance(type)))
                .Where(value => !(type == typeof(DatabaseKind) && (DatabaseKind)value is not (DatabaseKind.Oracle or DatabaseKind.SqlServer)))
                .ToList();
            if (type.IsDefined(typeof(FlagsAttribute), inherit: false) && values.Count >= 2)
            {
                return Enum.ToObject(type, Convert.ToInt64(values[0]) | Convert.ToInt64(values[1]));
            }

            return values.First();
        }

        throw new NotSupportedException(
            $"{type.Name}.{property.Name} has type {property.PropertyType.Name}, which the format drift test does not know " +
            "how to fill. Teach ValueDifferentFromDefault about it and make sure the backup format carries the property.");
    }

    private static bool Same(object? left, object? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        if (left is PermissionSet leftSet && right is PermissionSet rightSet)
        {
            return leftSet.Rules.Count == rightSet.Rules.Count
                && leftSet.Rules.All(entry => rightSet.Rules.TryGetValue(entry.Key, out var other) && other == entry.Value);
        }

        if (left is string || left.GetType().IsValueType)
        {
            return left.Equals(right);
        }

        if (left is IEnumerable leftItems && right is IEnumerable rightItems)
        {
            return leftItems.Cast<object?>().SequenceEqual(rightItems.Cast<object?>());
        }

        return left.Equals(right);
    }
}
