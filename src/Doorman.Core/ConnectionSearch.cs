using System.Globalization;
using System.Text;

namespace Doorman.Core;

/// <summary>What the Conexões screen filters by. A null filter, or an empty query, lets everything through.</summary>
public sealed record ConnectionFilter
{
    /// <summary>Words to look for in the name, description and address. Every word must be found somewhere.</summary>
    public string Query { get; init; } = "";

    public EnvironmentKind? Environment { get; init; }

    public DatabaseKind? Kind { get; init; }

    /// <summary>True: only active connections. False: only inactive ones. Null: both.</summary>
    public bool? Active { get; init; }

    /// <summary>True when nothing is filtered.</summary>
    public bool IsEmpty => string.IsNullOrWhiteSpace(Query) && Environment is null && Kind is null && Active is null;
}

/// <summary>
/// Search of the Conexões screen: name, description and address (data source, TNS alias, database), ignoring case
/// and accents, plus the environment, kind and state filters. Pure: no I/O, the clock comes from the caller.
/// </summary>
public static class ConnectionSearch
{
    /// <summary>Profiles that pass the filter, in their original order.</summary>
    public static IReadOnlyList<ConnectionProfile> Filter(
        IEnumerable<ConnectionProfile> profiles, ConnectionFilter filter, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(filter);
        var terms = Terms(filter.Query);
        return profiles.Where(profile => Matches(profile, filter, terms, now)).ToList();
    }

    public static bool Matches(ConnectionProfile profile, ConnectionFilter filter, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(filter);
        return Matches(profile, filter, Terms(filter.Query), now);
    }

    /// <summary>Upper case without accents ("Produção" → "PRODUCAO"), so comparisons ignore both.</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        var decomposed = text.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
            {
                builder.Append(char.ToUpperInvariant(character));
            }
        }

        return builder.ToString().Normalize(NormalizationForm.FormC);
    }

    private static bool Matches(ConnectionProfile profile, ConnectionFilter filter, string[] terms, DateTimeOffset now)
    {
        if (filter.Environment is { } environment && profile.Environment != environment)
        {
            return false;
        }

        if (filter.Kind is { } kind && profile.Kind != kind)
        {
            return false;
        }

        if (filter.Active is { } active && profile.IsActiveAt(now) != active)
        {
            return false;
        }

        if (terms.Length == 0)
        {
            return true;
        }

        var fields = new[]
        {
            Normalize(profile.Name),
            Normalize(profile.Description),
            Normalize(profile.DataSource),
            Normalize(profile.TnsAlias),
            Normalize(profile.Database),
        };
        return terms.All(term => fields.Any(field => field.Contains(term, StringComparison.Ordinal)));
    }

    private static string[] Terms(string? query) =>
        Normalize(query).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
}
