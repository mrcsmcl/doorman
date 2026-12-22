using System.Collections;
using System.Reflection;
using Doorman.Core;

namespace Doorman.Security.Tests;

/// <summary>
/// Guards the ".doorman" format against drift: a property added to <see cref="ConnectionProfile"/> or
/// <see cref="ConnectionRules"/> must either travel in the file or be listed below as intentionally local.
/// </summary>
public sealed class ConnectionPackageFormatTests
{
    private const int TestIterations = 1000;
    private const string FilePassword = "senha-do-arquivo";

    /// <summary>
    /// ConnectionProfile properties that intentionally do not travel in the file. Everything else must survive
    /// an export and import unchanged. Add a property to the format, or to this list with the reason.
    /// </summary>
    private static readonly Dictionary<string, string> ProfileExclusions = new()
    {
        [nameof(ConnectionProfile.Id)] = "A new id is generated on import.",
        [nameof(ConnectionProfile.IsEnabled)] = "Local state: imported connections always start disabled.",
        [nameof(ConnectionProfile.EnabledUntil)] = "Local state: imported connections always start disabled.",
        [nameof(ConnectionProfile.LastUsedAt)] = "Local state: not shared.",
        [nameof(ConnectionProfile.CreatedAt)] = "Set to the import time.",
        [nameof(ConnectionProfile.UpdatedAt)] = "Set to the import time.",
        [nameof(ConnectionProfile.EncryptedPassword)] = "Travels as plain text inside the protected package (ConnectionPackageItem.Password) and is re-encrypted by the importer's vault.",
        [nameof(ConnectionProfile.EncryptedWritePassword)] = "Travels as plain text inside the protected package (ConnectionPackageItem.WritePassword) and is re-encrypted by the importer's vault.",
    };

    /// <summary>ConnectionRules properties that intentionally do not travel in the file. Currently none.</summary>
    private static readonly Dictionary<string, string> RulesExclusions = new();

    [Fact]
    public void Every_ConnectionProfile_property_survives_an_export_and_import()
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations);
        vault.Initialize("senha-forte");
        var service = new ConnectionPackageService(vault, iterations: TestIterations);
        var original = (ConnectionProfile)Mutated(typeof(ConnectionProfile), "profile");
        original = original with
        {
            Name = "VENDAS_DEV",
            EncryptedPassword = vault.Encrypt("senha-leitura"),
            EncryptedWritePassword = vault.Encrypt("senha-escrita"),
        };

        var package = service.Read(service.Export([original], FilePassword), FilePassword);

        var item = Assert.Single(package.Items);
        AssertSurvives(typeof(ConnectionProfile), original, item.Profile, ProfileExclusions);
        AssertSurvives(typeof(ConnectionRules), original.Rules, item.Profile.Rules, RulesExclusions);
        Assert.Equal("senha-leitura", item.Password);
        Assert.Equal("senha-escrita", item.WritePassword);
    }

    [Fact]
    public void Passwords_are_left_out_when_the_file_is_not_protected()
    {
        var vault = new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations);
        vault.Initialize("senha-forte");
        var service = new ConnectionPackageService(vault, iterations: TestIterations);
        var profile = ((ConnectionProfile)Mutated(typeof(ConnectionProfile), "profile")) with
        {
            Name = "VENDAS_DEV",
            EncryptedPassword = vault.Encrypt("senha-leitura"),
            EncryptedWritePassword = vault.Encrypt("senha-escrita"),
        };

        var content = service.Export([profile], null);
        var item = Assert.Single(service.Read(content, null).Items);

        Assert.DoesNotContain("senha-leitura", content);
        Assert.DoesNotContain("senha-escrita", content);
        Assert.Null(item.Password);
        Assert.Null(item.WritePassword);
        Assert.Equal(profile.WriteUsername, item.Profile.WriteUsername);
        Assert.Equal(profile.TnsAlias, item.Profile.TnsAlias);
        Assert.Equal(profile.ExtraOptions, item.Profile.ExtraOptions);
    }

    [Fact]
    public void The_exclusion_lists_only_name_existing_properties()
    {
        foreach (var name in ProfileExclusions.Keys)
        {
            Assert.NotNull(typeof(ConnectionProfile).GetProperty(name));
        }

        foreach (var name in RulesExclusions.Keys)
        {
            Assert.NotNull(typeof(ConnectionRules).GetProperty(name));
        }
    }

    [Theory]
    [InlineData("MySql")]
    public void Importing_a_kind_without_a_provider_fails_with_a_clear_message(string kind)
    {
        var service = new ConnectionPackageService(new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations), iterations: TestIterations);
        var content =
            "{\"format\": \"doorman-connections\", \"version\": 1, \"protection\": null, " +
            $"\"connections\": [{{\"name\": \"X\", \"kind\": \"{kind}\", \"dataSource\": \"db.local\"}}]}}";

        var error = Assert.Throws<InvalidDataException>(() => service.Read(content, null));

        Assert.Contains("does not support yet", error.Message);
        Assert.Contains(kind, error.Message);
    }

    [Fact]
    public void PostgreSql_connections_are_imported()
    {
        var service = new ConnectionPackageService(new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations), iterations: TestIterations);
        const string content =
            "{\"format\": \"doorman-connections\", \"version\": 1, \"protection\": null, " +
            "\"connections\": [{\"name\": \"PG\", \"kind\": \"PostgreSql\", \"dataSource\": \"db.local:5432\", " +
            "\"database\": \"sales\", \"extraOptions\": \"SSL Mode=Require\"}]}";

        var profile = Assert.Single(service.Read(content, null).Items).Profile;

        Assert.Equal(DatabaseKind.PostgreSql, profile.Kind);
        Assert.Equal("db.local:5432", profile.DataSource);
        Assert.Equal("sales", profile.Database);
        Assert.Equal("SSL Mode=Require", profile.ExtraOptions);
    }

    [Fact]
    public void Files_from_before_these_fields_read_with_defaults()
    {
        var service = new ConnectionPackageService(new Vault(new InMemoryVaultKeyStore(), iterations: TestIterations), iterations: TestIterations);
        const string content =
            "{\"format\": \"doorman-connections\", \"version\": 1, \"protection\": null, " +
            "\"connections\": [{\"name\": \"X\", \"kind\": \"Oracle\", \"dataSource\": \"db.local\", " +
            "\"rules\": {\"maxRows\": 10}}]}";

        var profile = Assert.Single(service.Read(content, null).Items).Profile;

        Assert.Null(profile.TnsAlias);
        Assert.Null(profile.AssistantAllowed);
        Assert.True(profile.AllowsAssistant());
        Assert.False((profile with { Environment = EnvironmentKind.Production }).AllowsAssistant());
        Assert.Null(profile.WriteUsername);
        Assert.Equal("", profile.ExtraOptions);
        Assert.Equal(SensitiveValueKind.None, profile.Rules.MaskedValueKinds);
        Assert.Null(profile.Rules.MaxEstimatedRows);
        Assert.Equal(EstimateFailureAction.Run, profile.Rules.EstimateFailureAction);
    }

    private static void AssertSurvives(Type type, object original, object imported, Dictionary<string, string> exclusions)
    {
        var defaults = NewDefault(type);
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            // The rules are compared property by property in their own call.
            if (exclusions.ContainsKey(property.Name) || property.PropertyType == typeof(ConnectionRules))
            {
                continue;
            }

            var before = property.GetValue(original);

            // The test value must differ from the default, or a property missing from the format would go unnoticed.
            Assert.False(
                Same(property.GetValue(defaults), before),
                $"{type.Name}.{property.Name}: the test value equals the default; fix the test value generator.");
            Assert.True(
                Same(before, property.GetValue(imported)),
                $"{type.Name}.{property.Name} does not survive export and import. Add it to the .doorman format " +
                "(ConnectionPackageFormat.cs, ConnectionPackageService.cs) or to the exclusion list with a reason.");
        }
    }

    private static object NewDefault(Type type) =>
        type == typeof(ConnectionProfile)
            ? new ConnectionProfile { Name = "x", DataSource = "db.local" }
            : Activator.CreateInstance(type)!;

    /// <summary>An instance of <paramref name="type"/> whose every settable property differs from its default.</summary>
    private static object Mutated(Type type, string path)
    {
        var instance = NewDefault(type);
        var defaults = NewDefault(type);

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanWrite)
            {
                continue;
            }

            var value = ValueDifferentFromDefault(property, property.GetValue(defaults), $"{path}.{property.Name}");
            property.SetValue(instance, value);
        }

        return instance;
    }

    private static object? ValueDifferentFromDefault(PropertyInfo property, object? current, string path)
    {
        var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;

        if (type == typeof(ConnectionRules))
        {
            return Mutated(type, path);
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

        if (type == typeof(Guid) || type == typeof(DateTimeOffset) || type == typeof(byte[]))
        {
            return type == typeof(Guid) ? Guid.NewGuid()
                : type == typeof(byte[]) ? new byte[] { 1, 2, 3 }
                : new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
        }

        if (type == typeof(IReadOnlyList<string>))
        {
            return new List<string> { "alpha", "beta" };
        }

        if (type.IsEnum)
        {
            // Pick a defined value that differs from the default. Flags enums combine the first two flags.
            var values = Enum.GetValues(type).Cast<object>()
                .Where(value => !value.Equals(current ?? Activator.CreateInstance(type)))
                .Where(value => !(type == typeof(DatabaseKind) && IsKindWithoutProvider((DatabaseKind)value)))
                .ToList();
            if (type.IsDefined(typeof(FlagsAttribute), inherit: false) && values.Count >= 2)
            {
                return Enum.ToObject(type, Convert.ToInt64(values[0]) | Convert.ToInt64(values[1]));
            }

            return values.First();
        }

        throw new NotSupportedException(
            $"{path} has type {property.PropertyType.Name}, which the format drift test does not know how to fill. " +
            "Teach ValueDifferentFromDefault about it and make sure the .doorman format carries the property.");
    }

    private static bool IsKindWithoutProvider(DatabaseKind kind) => kind is not (DatabaseKind.Oracle or DatabaseKind.SqlServer);

    /// <summary>Value equality for the property types the profile and the rules use.</summary>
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
