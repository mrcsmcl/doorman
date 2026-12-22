namespace Doorman.Gateway;

using Doorman.Core;

/// <summary>Schema and blocked-table rules (docs/PLAN.md section 8, steps 9 and list/describe filters).</summary>
internal static class ObjectRules
{
    /// <summary>
    /// Checks one object name ("N", "S.N" or "D.S.N"). Returns <see cref="BlockReason.SchemaNotAllowed"/>,
    /// <see cref="BlockReason.TableBlocked"/> or null when allowed. Names without a schema part pass the schema rule.
    /// A blocked table written with more parts than the name ("S.N" for "N" or "D..N") blocks it: the missing part could be
    /// that one.
    /// </summary>
    public static BlockReason? Check(ConnectionRules rules, string objectName) => Check(rules, objectName, unknownMatches: true);

    /// <summary>
    /// As <see cref="Check(ConnectionRules, string)"/> for a name the database is about to complete: a missing schema is no
    /// reason to refuse yet. The name the database returns must be checked after.
    /// </summary>
    public static BlockReason? CheckBeforeLookup(ConnectionRules rules, string objectName) =>
        Check(rules, objectName, unknownMatches: false);

    private static BlockReason? Check(ConnectionRules rules, string objectName, bool unknownMatches)
    {
        var parts = objectName.Split('.');

        if (parts.Length >= 2 && rules.AllowedSchemas.Count > 0)
        {
            var schema = parts[^2];
            if (!rules.AllowedSchemas.Any(pattern => WildcardMatcher.IsMatch(pattern, schema)))
            {
                return BlockReason.SchemaNotAllowed;
            }
        }

        foreach (var pattern in rules.BlockedTables)
        {
            if (WildcardMatcher.MatchesTail(pattern, parts, unknownMatches && !IsDual(pattern, objectName)))
            {
                return BlockReason.TableBlocked;
            }
        }

        return null;
    }

    /// <summary>
    /// Oracle's DUAL, needed by any SELECT without a table, is not refused by a rule for a whole schema ("S.*").
    /// </summary>
    private static bool IsDual(string pattern, string objectName) =>
        objectName == "DUAL" && pattern[(pattern.LastIndexOf('.') + 1)..].Contains('*', StringComparison.Ordinal);
}
