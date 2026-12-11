using System.Text.Json;
using System.Text.Json.Serialization;
using Doorman.Core;

namespace Doorman.Storage;

/// <summary>JSON used in the storage columns and the settings blob: camelCase names, enums by name.</summary>
internal static class StorageJson
{
    public static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string SerializeRules(ConnectionRules rules) =>
        JsonSerializer.Serialize(rules, Options);

    public static ConnectionRules DeserializeRules(string json) =>
        JsonSerializer.Deserialize<ConnectionRules>(json, Options) ?? new ConnectionRules();

    /// <summary>Object keyed by <see cref="SqlPermission"/> name; only entries present in the set are written.</summary>
    public static string SerializePermissions(PermissionSet permissions)
    {
        var map = new Dictionary<string, PermissionRule>();
        foreach (var (permission, rule) in permissions.Rules.OrderBy(entry => entry.Key))
        {
            map[SqliteValues.FormatEnum(permission)] = rule;
        }

        return JsonSerializer.Serialize(map, Options);
    }

    /// <summary>Unknown permission names are ignored so older or newer files still load.</summary>
    public static PermissionSet DeserializePermissions(string json)
    {
        var map = JsonSerializer.Deserialize<Dictionary<string, PermissionRule>>(json, Options)
            ?? new Dictionary<string, PermissionRule>();
        var rules = new Dictionary<SqlPermission, PermissionRule>();
        foreach (var (name, rule) in map)
        {
            if (rule is not null && Enum.TryParse<SqlPermission>(name, out var permission))
            {
                rules[permission] = rule;
            }
        }

        return new PermissionSet { Rules = rules };
    }

    public static string SerializeConfigTargets(IReadOnlyList<ClientConfigTarget> targets) =>
        JsonSerializer.Serialize(targets, Options);

    public static IReadOnlyList<ClientConfigTarget> DeserializeConfigTargets(string json) =>
        JsonSerializer.Deserialize<List<ClientConfigTarget>>(json, Options) ?? [];

    public static string SerializeSavedQueryParameters(IReadOnlyList<SavedQueryParameter> parameters) =>
        JsonSerializer.Serialize(parameters, Options);

    public static IReadOnlyList<SavedQueryParameter> DeserializeSavedQueryParameters(string json) =>
        JsonSerializer.Deserialize<List<SavedQueryParameter>>(json, Options) ?? [];

    public static string SerializeConnectionIds(IEnumerable<Guid> ids) =>
        JsonSerializer.Serialize(ids.Select(SqliteValues.FormatGuid).ToArray(), Options);

    public static IReadOnlyList<Guid> DeserializeConnectionIds(string json) =>
        (JsonSerializer.Deserialize<string[]>(json, Options) ?? Array.Empty<string>())
            .Select(SqliteValues.ParseGuid)
            .ToList();
}
