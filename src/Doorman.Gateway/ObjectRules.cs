namespace Doorman.Gateway;

using Doorman.Core;

/// <summary>Schema and blocked-table rules (docs/PLAN.md section 8, steps 9 and list/describe filters).</summary>
internal static class ObjectRules
{
    /// <summary>
    /// Checks one object name ("N", "S.N" or "D.S.N"). Returns <see cref="BlockReason.SchemaNotAllowed"/>,
    /// <see cref="BlockReason.TableBlocked"/> or null when allowed. Names without a schema part pass the schema rule.
    /// </summary>
    public static BlockReason? Check(ConnectionRules rules, string objectName)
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
            if (WildcardMatcher.MatchesTail(pattern, parts))
            {
                return BlockReason.TableBlocked;
            }
        }

        return null;
    }
}
