namespace Doorman.Core;

/// <summary>
/// Capabilities beyond plain reads. Reads (SELECT/WITH) are always allowed and have no entry here.
/// See docs/PLAN.md section 7 for exactly which SQL each one covers.
/// </summary>
public enum SqlPermission
{
    Insert,
    Update,
    Delete,
    Merge,

    /// <summary>CREATE, ALTER, DROP, TRUNCATE, RENAME, GRANT, REVOKE, COMMENT, and SQL Server SELECT ... INTO.</summary>
    Ddl,

    /// <summary>PL/SQL blocks, T-SQL batches with control flow, EXEC/EXECUTE/CALL.</summary>
    ProceduralCode,

    /// <summary>More than one statement in a single call.</summary>
    MultipleStatements,

    /// <summary>SELECT ... FOR UPDATE, LOCK TABLE, UPDLOCK/XLOCK/HOLDLOCK/TABLOCKX hints.</summary>
    RowLocking,

    /// <summary>Oracle database links, SQL Server four-part names and OPENQUERY/OPENROWSET/OPENDATASOURCE.</summary>
    RemoteObjects,
}

public sealed record PermissionRule(bool IsAllowed, bool RequiresApproval)
{
    public static PermissionRule Denied { get; } = new(false, true);
}

/// <summary>Immutable set of permission rules for one connection. Missing entries mean denied.</summary>
public sealed record PermissionSet
{
    public static PermissionSet ReadOnly { get; } = new();

    public IReadOnlyDictionary<SqlPermission, PermissionRule> Rules { get; init; } =
        new Dictionary<SqlPermission, PermissionRule>();

    public PermissionRule Get(SqlPermission permission) =>
        Rules.TryGetValue(permission, out var rule) ? rule : PermissionRule.Denied;

    public PermissionSet With(SqlPermission permission, PermissionRule rule)
    {
        var copy = new Dictionary<SqlPermission, PermissionRule>(Rules) { [permission] = rule };
        return this with { Rules = copy };
    }

    public IEnumerable<SqlPermission> Allowed =>
        Enum.GetValues<SqlPermission>().Where(p => Get(p).IsAllowed);
}
